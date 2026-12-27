using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TacticalDisplay.App.Services;

/// <summary>An opened PDF file.</summary>
public interface IPdfPages : IDisposable
{
    int PageCount { get; }

    /// <param name="pageIndex">The first page is 0.</param>
    /// <returns>The page as a PNG image.</returns>
    Task<byte[]> RenderAsync(int pageIndex, CancellationToken cancellationToken);
}

/// <param name="Version">Changes when the image does.</param>
public sealed record PdfPageImage(byte[] Png, int PageNumber, int PageCount, string Version);

/// <summary>Turns the pages of a briefing into images. One image serves both the desktop and the tablet.</summary>
public sealed class PdfBriefing(Func<byte[], CancellationToken, Task<IPdfPages>> open) : IDisposable
{
    private const long MaxFileBytes = 200 * 1024 * 1024;
    private const int CachedPages = 6;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly List<PdfPageImage> _rendered = [];
    private IPdfPages? _pages;
    private string _openFile = string.Empty;

    /// <param name="pageNumber">The first page is 1. A number past the end gives the last page.</param>
    public async Task<PdfPageImage> GetPageAsync(string path, int pageNumber, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) throw new FileNotFoundException("The PDF was not found.", path);
            if (file.Length > MaxFileBytes) throw new IOException("The PDF is too large.");
            // The briefing may be replaced by a newer one with the same name.
            var identity = $"{path}|{file.LastWriteTimeUtc.Ticks}|{file.Length}";
            if (_pages is null || identity != _openFile)
            {
                Close();
                // Read whole, so that the file can still be replaced or deleted while it is shown.
                var bytes = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
                var pages = await open(bytes, cancellationToken).ConfigureAwait(false);
                if (pages.PageCount < 1)
                {
                    pages.Dispose();
                    throw new InvalidDataException("The PDF has no pages.");
                }

                (_pages, _openFile) = (pages, identity);
            }

            pageNumber = Math.Clamp(pageNumber, 1, _pages.PageCount);
            if (_rendered.FirstOrDefault(page => page.PageNumber == pageNumber) is { } ready) return ready;

            var png = await _pages.RenderAsync(pageNumber - 1, cancellationToken).ConfigureAwait(false);
            var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{identity}|{pageNumber}")), 0, 8);
            var image = new PdfPageImage(png, pageNumber, _pages.PageCount, version);
            if (_rendered.Count >= CachedPages) _rendered.RemoveAt(0);
            _rendered.Add(image);
            return image;
        }
        finally
        {
            _lock.Release();
        }
    }

    public static string Describe(Exception error) => error switch
    {
        FileNotFoundException or DirectoryNotFoundException => "The PDF was not found. It may have been moved or deleted.",
        InvalidDataException => error.Message,
        IOException or UnauthorizedAccessException => $"The PDF could not be read. {error.Message}",
        _ => "The PDF could not be opened. It may be damaged or protected with a password."
    };

    private static async Task<byte[]> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return memory.ToArray();
    }

    private void Close()
    {
        _rendered.Clear();
        _pages?.Dispose();
        _pages = null;
    }

    public void Dispose()
    {
        // A page that is being drawn still needs the file; the process is about to end anyway.
        if (!_lock.Wait(0)) return;
        Close();
    }
}
