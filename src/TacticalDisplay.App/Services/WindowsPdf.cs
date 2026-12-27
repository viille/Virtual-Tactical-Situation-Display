using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace TacticalDisplay.App.Services;

/// <summary>Draws pages with the PDF component of Windows. Only the pages are drawn: links, scripts, and attachments do nothing.</summary>
internal sealed class WindowsPdf : IPdfPages
{
    // About 250 dots per inch on A4, so that the small text of a map is still sharp when it is enlarged.
    private const double LongSidePixels = 3000;

    private readonly InMemoryRandomAccessStream _stream;
    private readonly PdfDocument _document;

    private WindowsPdf(InMemoryRandomAccessStream stream, PdfDocument document) => (_stream, _document) = (stream, document);

    public int PageCount => (int)_document.PageCount;

    public static async Task<IPdfPages> OpenAsync(byte[] pdf, CancellationToken cancellationToken)
    {
        var stream = new InMemoryRandomAccessStream();
        try
        {
            await stream.WriteAsync(pdf.AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
            stream.Seek(0);
            return new WindowsPdf(stream, await PdfDocument.LoadFromStreamAsync(stream).AsTask(cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public async Task<byte[]> RenderAsync(int pageIndex, CancellationToken cancellationToken)
    {
        using var page = _document.GetPage((uint)pageIndex);
        var scale = LongSidePixels / Math.Max(page.Size.Width, page.Size.Height);
        using var image = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(image, new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Max(1, Math.Round(page.Size.Width * scale)),
            DestinationHeight = (uint)Math.Max(1, Math.Round(page.Size.Height * scale)),
            IsIgnoringHighContrast = true
        }).AsTask(cancellationToken).ConfigureAwait(false);
        image.Seek(0);
        using var memory = new MemoryStream();
        await image.AsStreamForRead().CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return memory.ToArray();
    }

    public void Dispose() => _stream.Dispose();
}
