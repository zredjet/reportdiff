using ReportDiff.Report;
using SkiaSharp;
using UglyToad.PdfPig;
using Xunit;

namespace ReportDiff.Tests;

public sealed class PdfReportCliTests
{
    [Fact]
    public async Task PortraitWithoutHtmlKeepsDifferenceAndCrops()
    {
        using var files = new DirectoryTestFiles();
        var a = files.Image("A/旧.png");
        var b = files.Image("B/新.png", changed: true);
        var result = await CliProcess.Run("compare", a, b, "--out", files.Output,
            "--profile", "strict", "--no-html", "--pdf", "portrait");

        if (VerifiedMissingFont(files, result)) return;
        Assert.Equal(1, result.Code);
        Assert.Contains("report.pdf", result.Output);
        Assert.True(File.Exists(Path.Combine(files.Output, "result.json")));
        Assert.False(File.Exists(Path.Combine(files.Output, "report.html")));
        AssertA4(Path.Combine(files.Output, "report.pdf"), landscape: false, crops: true);
    }

    [Fact]
    public async Task LandscapeAppliesToDirectoryIndexAndChildAlongsideHtml()
    {
        using var files = new DirectoryTestFiles();
        files.Image("A/帳票.png");
        files.Image("B/帳票.png");
        var result = await files.Run("--pdf", "landscape");

        if (VerifiedMissingFont(files, result)) return;
        Assert.Equal(0, result.Code);
        Assert.Contains("index.pdf", result.Output);
        Assert.True(File.Exists(Path.Combine(files.Output, "index.html")));
        var child = Assert.Single(files.Read().Files);
        var html = Path.Combine(files.Output, child.Html!);
        Assert.True(File.Exists(html));
        AssertA4(Path.Combine(files.Output, "index.pdf"), landscape: true);
        AssertA4(Path.ChangeExtension(html, ".pdf"), landscape: true);
    }

    [Fact]
    public void DensePageKeepsBothSidesAndGroupsWarningsWithoutDroppingDetails()
    {
        using var files = new DirectoryTestFiles();
        var example = HtmlReportTests.Example();
        var page = example.Pages[0];
        var clusters = Enumerable.Range(1, 41).Select(i => page.Clusters[0] with { Id = i }).ToArray();
        var report = example with
        {
            Summary = example.Summary with { Clusters = clusters.Length },
            Pages = [page with { Clusters = clusters, SizePx = new(64, 64) }],
            Warnings = [new("NON_EMBEDDED_FONT", "A の書体"), new("NON_EMBEDDED_FONT", "B の書体")]
        };
        var html = HtmlReportWriter.Render(report);
        Assert.Contains("表示環境による違いにご注意ください。（2 件）", html);
        Assert.Contains("<li>A の書体</li><li>B の書体</li>", html);
        Assert.Contains("page-1-cluster-41", html);

        // 判定画像 2 枚だけで確認できる。切り出し 123 枚の生成・読み込みは不要。
        files.Image(Path.Combine(files.Output, page.Images.A!));
        files.Image(Path.Combine(files.Output, page.Images.B!), changed: true);
        void Write() => PdfReportWriter.Write(files.Output, report, PdfOrientation.Portrait);
        if (MissingFont())
        {
            Assert.Throws<ReportWriteException>(Write);
            Assert.Empty(Directory.GetFiles(files.Output));
            return;
        }
        Write();
        using var stream = File.OpenRead(Path.Combine(files.Output, "report.pdf"));
        using var pdf = PdfDocument.Open(stream);
        Assert.Equal(2, pdf.NumberOfPages);
        Assert.All(pdf.GetPages(), p => Assert.Equal(1, p.NumberOfImages));
    }

    [Fact]
    public async Task InvalidOrientationIsRejectedBeforeComparison()
    {
        using var files = new DirectoryTestFiles();
        var result = await files.Run("--pdf", "diagonal");
        Assert.Equal(2, result.Code);
        Assert.Contains("--pdf", result.Error);
        Assert.False(Directory.Exists(files.Output));
    }

    private static bool MissingFont()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var face = SKFontManager.Default.MatchCharacter('帳');
        using var font = face is null ? null : new SKFont(face, 10);
        return font?.ContainsGlyph('あ') != true;
    }

    internal static bool VerifiedMissingFont(DirectoryTestFiles files, CliResult result)
    {
        // 日本語フォント未導入の Windows でも、失敗時に一部のファイルだけを公開しない。
        if (!MissingFont()) return false;
        Assert.Equal(2, result.Code);
        Assert.Contains("日本語フォント", result.Error);
        Assert.False(Directory.Exists(files.Output));
        return true;
    }

    internal static void AssertA4(string path, bool landscape, bool crops = false, int? expectedImages = null)
    {
        using var stream = File.OpenRead(path);
        using var pdf = PdfDocument.Open(stream);
        Assert.Equal(1, pdf.NumberOfPages);
        var page = pdf.GetPage(1);
        // PDF の単位は 1/72 インチ。A4 の 210 × 297 mm に対し、整数への丸めを許容する。
        Assert.InRange(page.Width, landscape ? 841 : 595, landscape ? 842 : 596);
        Assert.InRange(page.Height, landscape ? 595 : 841, landscape ? 596 : 842);
        if (crops) Assert.True(page.NumberOfImages >= 3);
        if (expectedImages is int count) Assert.Equal(count, page.NumberOfImages);
    }
}
