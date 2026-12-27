using System.Text;
using TacticalDisplay.App.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class PdfBriefingTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"vtsd-{Guid.NewGuid():N}.pdf");
    private readonly List<FakePages> _opened = [];
    private readonly PdfBriefing _briefing;

    public PdfBriefingTests()
    {
        _briefing = new PdfBriefing((bytes, _) =>
        {
            // The number in the file is its number of pages.
            var pages = new FakePages(int.Parse(Encoding.ASCII.GetString(bytes)));
            _opened.Add(pages);
            return Task.FromResult<IPdfPages>(pages);
        });
        File.WriteAllText(_path, "12");
    }

    public void Dispose()
    {
        _briefing.Dispose();
        File.Delete(_path);
    }

    private Task<PdfPageImage> Get(int number) => _briefing.GetPageAsync(_path, number, CancellationToken.None);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(12, 12)]
    [InlineData(40, 12)]
    [InlineData(0, 1)]
    public async Task GivesThePageOrTheNearestOne(int asked, int given)
    {
        var page = await Get(asked);
        Assert.Equal((given, 12), (page.PageNumber, page.PageCount));
        Assert.Equal([(byte)(given - 1)], page.Png);
    }

    [Fact]
    public async Task PageIsDrawnOnceAndTheFileIsOpenedOnce()
    {
        var first = await Get(2);
        await Get(3);
        Assert.Same(first, await Get(2));
        Assert.Equal([1, 2], Assert.Single(_opened).Drawn);
        Assert.NotEqual(first.Version, (await Get(3)).Version);
    }

    [Fact]
    public async Task ReplacedFileIsOpenedAgain()
    {
        var old = await Get(12);
        File.WriteAllText(_path, "5");
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddMinutes(1));
        var page = await Get(12);
        Assert.Equal((5, 5), (page.PageNumber, page.PageCount));
        Assert.NotEqual(old.Version, page.Version);
        Assert.True(_opened[0].IsDisposed);
    }

    [Fact]
    public async Task MissingFileIsExplainedAndTheNextOneWorks()
    {
        var error = await Assert.ThrowsAsync<FileNotFoundException>(() => _briefing.GetPageAsync(_path + ".no", 1, CancellationToken.None));
        Assert.Contains("not found", PdfBriefing.Describe(error));
        Assert.Contains("password", PdfBriefing.Describe(new System.Runtime.InteropServices.COMException()));
        Assert.Equal(1, (await Get(1)).PageNumber);
    }

    [Fact]
    public async Task WindowsDrawsARealPdf()
    {
        // The PDF component is a part of Windows, so this runs in the Windows build only.
        if (!OperatingSystem.IsWindows()) return;
        using var pages = await WindowsPdf.OpenAsync(CreatePdf(), CancellationToken.None);
        Assert.Equal(2, pages.PageCount);
        var png = await pages.RenderAsync(1, CancellationToken.None);
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], png[..4]);
        static int Number(byte[] bytes, int at) => bytes[at] << 24 | bytes[at + 1] << 16 | bytes[at + 2] << 8 | bytes[at + 3];
        var (width, height) = (Number(png, 16), Number(png, 20));
        Assert.True(height >= 3000, $"{width} x {height}");
        Assert.InRange((double)width / height, 0.49, 0.51);
    }

    /// <summary>Two empty pages, twice as high as wide.</summary>
    private static byte[] CreatePdf()
    {
        string[] objects =
        [
            "<</Type/Catalog/Pages 2 0 R>>",
            "<</Type/Pages/Kids[3 0 R 4 0 R]/Count 2>>",
            "<</Type/Page/Parent 2 0 R/MediaBox[0 0 300 600]>>",
            "<</Type/Page/Parent 2 0 R/MediaBox[0 0 300 600]>>"
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj{objects[i]}endobj\n");
        }

        var table = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer<</Size {objects.Length + 1}/Root 1 0 R>>\nstartxref\n{table}\n%%EOF");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    private sealed class FakePages(int count) : IPdfPages
    {
        public List<int> Drawn { get; } = [];
        public bool IsDisposed { get; private set; }
        public int PageCount => count;

        public Task<byte[]> RenderAsync(int pageIndex, CancellationToken cancellationToken)
        {
            Drawn.Add(pageIndex);
            return Task.FromResult(new[] { (byte)pageIndex });
        }

        public void Dispose() => IsDisposed = true;
    }
}
