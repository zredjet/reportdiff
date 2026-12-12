using OpenCvSharp;
using UglyToad.PdfPig;
using Xunit;

namespace ReportDiff.Tests;

public sealed class DiffOnlyTests
{
    [Theory]
    [InlineData("portrait", 2)]
    [InlineData("landscape", 3)]
    public async Task OnlyLandscapePdfAddsCompositeAtTheSameScale(string orientation, int expectedImages)
    {
        using var files = new DirectoryTestFiles();
        // 同じ行の左側に共通の項目名、右側に形が変わる値を置く。
        using var original = new Mat(80, 180, MatType.CV_8UC3, Scalar.White);
        Cv2.Rectangle(original, new Rect(20, 32, 24, 16), Scalar.Black, -1);
        using var revised = original.Clone();
        Cv2.Rectangle(original, new Rect(125, 32, 10, 16), Scalar.Black, -1);
        Cv2.Rectangle(revised, new Rect(122, 35, 16, 10), Scalar.Black, -1);
        var a = files.Bytes("旧.png", original.ImEncode(".png"));
        var b = files.Bytes("新.png", revised.ImEncode(".png"));
        var result = await CliProcess.Run("compare", a, b, "--out", files.Output,
            "--profile", "strict", "--diff-only", "--pdf", orientation);
        if (PdfReportCliTests.VerifiedMissingFont(files, result)) return;
        Assert.Equal(1, result.Code);
        var path = Path.Combine(files.Output, "report.pdf");
        PdfReportCliTests.AssertA4(path, landscape: orientation == "landscape", expectedImages: expectedImages);
        using var stream = File.OpenRead(path);
        using var pdf = PdfDocument.Open(stream);
        var images = pdf.GetPage(1).GetImages().ToArray();
        // 項目名の左端から値の右端までを含み、画素数と印刷寸法が全列でそろう。
        Assert.True(images[0].WidthInSamples >= 138 - 20);
        Assert.All(images, image =>
        {
            Assert.Equal(images[0].WidthInSamples, image.WidthInSamples);
            Assert.Equal(images[0].HeightInSamples, image.HeightInSamples);
            Assert.Equal(images[0].BoundingBox.Width, image.BoundingBox.Width, 2);
            Assert.Equal(images[0].BoundingBox.Height, image.BoundingBox.Height, 2);
        });

        var html = File.ReadAllText(Path.Combine(files.Output, "report.html"));
        Assert.Contains("差分一覧", html);
        Assert.Contains("変更前", html);
        Assert.Contains("変更後", html);
        var before = html.IndexOf("src=\"crops/p001_c001_line_a.png\"", StringComparison.Ordinal);
        var after = html.IndexOf("src=\"crops/p001_c001_line_b.png\"", StringComparison.Ordinal);
        Assert.True(before >= 0 && before < after);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "<img ").Count);
        Assert.DoesNotContain("差分合成", html);
        Assert.DoesNotContain("_diff.png", html);
        Assert.DoesNotContain("pages/", html);
        Assert.DoesNotContain("比較設定", html);
        Assert.DoesNotContain("application/json", html);
        Assert.DoesNotContain("p001_c001_line_", File.ReadAllText(Path.Combine(files.Output, "result.json")));
        Assert.True(File.Exists(Path.Combine(files.Output, "crops", "p001_c001_a.png")));
        Assert.True(File.Exists(Path.Combine(files.Output, "crops", "p001_c001_diff.png")));
    }

    [Fact]
    public async Task NoHtmlRequiresPdfAndAllowsLandscapeForIdenticalInputs()
    {
        using var files = new DirectoryTestFiles();
        var input = files.Image("同じ.png");
        string[] args = ["compare", input, input, "--out", files.Output, "--diff-only", "--no-html"];
        var invalid = await CliProcess.Run(args);
        Assert.Equal(2, invalid.Code);
        Assert.Contains("--pdf", invalid.Error);
        Assert.False(Directory.Exists(files.Output));

        var result = await CliProcess.Run([.. args, "--pdf", "landscape"]);
        if (PdfReportCliTests.VerifiedMissingFont(files, result)) return;
        Assert.Equal(0, result.Code);
        Assert.False(File.Exists(Path.Combine(files.Output, "report.html")));
        PdfReportCliTests.AssertA4(Path.Combine(files.Output, "report.pdf"), landscape: true, expectedImages: 0);
    }

    [Fact]
    public async Task DirectoryOmitsMatchesFromIndexOnlyAndPreservesUnpairedAndFailedFiles()
    {
        using var files = new DirectoryTestFiles();
        files.Image("A/同じ.png"); files.Image("B/同じ.png");
        files.Image("A/更新.png"); files.Image("B/更新.png", changed: true);
        files.Image("A/片側.png");
        files.Text("A/破損.png", "broken"); files.Image("B/破損.png");
        var result = await files.Run("--diff-only", "--profile", "strict");
        Assert.Equal(2, result.Code);
        var index = File.ReadAllText(Path.Combine(files.Output, "index.html"));
        Assert.DoesNotContain("同じ.png", index);
        Assert.Contains("更新.png", index);
        Assert.Contains("片側.png", index);
        Assert.Contains("破損.png", index);
        Assert.DoesNotContain("比較設定", index);

        var rows = files.Read().Files;
        var same = Assert.Single(rows, f => f.Status == "same");
        var changed = Assert.Single(rows, f => f.Status == "different");
        Assert.Contains($"href=\"{changed.Html}\"", index);
        var changedHtml = File.ReadAllText(Path.Combine(files.Output, changed.Html!));
        Assert.Contains("差分一覧", changedHtml);
        Assert.Contains("crops/p001_c001_b.png", changedHtml);
        Assert.DoesNotContain("crops/p001_c001_a.png", changedHtml);
        var identical = File.ReadAllText(Path.Combine(files.Output, same.Html!));
        Assert.Contains("差分なし", identical);
        Assert.DoesNotContain("<img", identical);
    }

    [Fact]
    public async Task UncountedPageIsNotReportedAsIdentical()
    {
        using var files = new DirectoryTestFiles();
        var a = files.Image("白.png");
        using var black = new Mat(64, 64, MatType.CV_8UC3, Scalar.All(0));
        var b = files.Bytes("黒.png", black.ImEncode(".png"));
        var result = await CliProcess.Run("compare", a, b, "--out", files.Output, "--diff-only");
        Assert.Equal(1, result.Code);
        var html = File.ReadAllText(Path.Combine(files.Output, "report.html"));
        Assert.Contains("上限", html);
        Assert.DoesNotContain("差分なし", html);
    }
}
