using ReportDiff.Cli;
using ReportDiff.Core;
using ReportDiff.Pdf;
using ReportDiff.Report;
using UglyToad.PdfPig;
using Xunit;

namespace ReportDiff.Tests;

public sealed class DiffGroupTests
{
    [Fact]
    public async Task FolderReportGroupsRepeatedPagesAndKeepsExceptionalValuesAndOriginalCounts()
    {
        using var files = new DirectoryTestFiles();
        static string Page(string value) => $"BT /F1 16 Tf 12 45 Td ({value}) Tj ET\n";
        var original = Page("1234");
        var updated = Page("1284");
        files.Bytes("A/order.pdf", PdfFixture.CreateFontReport(contents: [original, original, original]));
        files.Bytes("B/order.pdf", PdfFixture.CreateFontReport(contents: [updated, Page("1254"), updated]));
        var result = await files.Run("--diff-only", "--group-repeats", "--highlight-text", "--dpi", "144");
        Assert.Equal(1, result.Code);
        var item = Assert.Single(files.Read().Files);
        var report = files.Child(item);
        Assert.Equal(3, report.Summary.Clusters);
        Assert.Equal(3, item.Comparison!.DifferenceCount);
        var html = File.ReadAllText(Path.Combine(files.Output, item.Html!));
        Assert.Contains("共通の差分 2 か所を 1 行に集約　個別 1 か所", html);
        Assert.Contains("1、3 ページ", html);
        Assert.Contains("2 ページ", html);
        Assert.Contains("12<mark>8</mark>4", html);
        Assert.Contains("12<mark>5</mark>4", html);
        Assert.DoesNotContain("p003_c", html);
        Assert.True(File.Exists(Path.Combine(files.Output, Path.GetDirectoryName(item.Html!)!, report.Pages[2].Clusters[0].Crops.Diff)));
        var json = File.ReadAllText(Path.Combine(files.Output, item.Json!));
        Assert.DoesNotContain("repeat_hash", json);
        Assert.DoesNotContain("emphasis", json);
    }

    [Fact]
    public async Task PrintedTableKeepsDifferentLabelsEvenWhenOnlyTheSameDigitChanged()
    {
        using var files = new DirectoryTestFiles();
        static byte[] Orders(string value) => PdfFixture.CreateFontReport(contents:
            new[] { "A", "B", "A" }.Select(label => $"BT /F1 16 Tf 8 45 Td ({label}) Tj 42 0 Td ({value}) Tj ET\n").ToArray());
        var a = files.Bytes("old.pdf", Orders("1234"));
        var b = files.Bytes("new.pdf", Orders("1284"));
        var result = await CliProcess.Run("compare", a, b, "--out", files.Output, "--diff-only", "--group-repeats",
            "--highlight-text", "--no-html", "--pdf", "landscape", "--dpi", "144");
        if (PdfReportCliTests.VerifiedMissingFont(files, result)) return;
        Assert.Equal(1, result.Code);
        using var stream = File.OpenRead(Path.Combine(files.Output, "report.pdf"));
        using var pdf = PdfDocument.Open(stream);
        Assert.Equal(1, pdf.NumberOfPages);
        var page = pdf.GetPage(1);
        Assert.Equal(6, page.NumberOfImages);
        Assert.Contains("1234", page.Text);
        Assert.Contains("1284", page.Text);
    }

    [Fact]
    public void InvisibleAndSharedWordsKeepTheirAnnotationButAreNotHighlighted()
    {
        using var files = new DirectoryTestFiles();
        var input = files.Bytes("text.pdf", PdfFixture.CreateFontReport(contents:
            ["BT /F1 12 Tf 20 70 Td (12) Tj 40 0 Td (5678) Tj 3 Tr -40 -40 Td (34) Tj ET\n"]));
        using var reader = new PdfTextReader(input);
        var map = PageMap.Unaligned(new(200, 200), new(200, 200));
        var text = reader.AnnotateMapped(1, map, PageSpace.A, 144,
            [new(1, new(0, 0, 100, 100), 1), new(2, new(0, 100, 200, 100), 1),
             new(3, new(120, 0, 10, 100), 1), new(4, new(160, 0, 10, 100), 1)], [], checkHighlights: true);
        Assert.Equal("12", text.TextByCluster[1]);
        Assert.Equal("34", text.TextByCluster[2]);
        Assert.Equal("5678", text.TextByCluster[3]);
        Assert.Equal("5678", text.TextByCluster[4]);
        Assert.Equal([2, 3, 4], text.SuppressedHighlights!.Order());
    }

    [Fact]
    public void IdenticalPositionAndBothCropsAreRequiredAndLongPageListsAreNotTruncated()
    {
        var sample = HtmlReportTests.Example().Pages[0];
        var cluster = sample.Clusters[0] with { Kind = "changed", RepeatHash = "same" };
        ReportPage Page(int number, ReportCluster c) => sample with { Page = number, SizeMismatch = false, Clusters = [c] };
        var first = Page(1, cluster);
        Assert.Null(DiffGroups.Create([first, Page(2, cluster with { RepeatHash = "other" })]));
        Assert.Null(DiffGroups.Create([first, Page(2, cluster with { BboxPx = cluster.BboxPx with { X = 11 } })]));
        Assert.Null(DiffGroups.Create([first, Page(2, cluster with { TextB = "別の値" })]));
        Assert.Null(DiffGroups.Create([first, Page(2, cluster) with { DifferenceCountComplete = false }]));
        var pages = Enumerable.Range(1, 10).Select(n => Page(2 * n, cluster)).ToArray();
        var groups = Assert.IsType<DiffGroups>(DiffGroups.Create(pages));
        Assert.Single(groups.Table.Rows);
        Assert.Contains("2、4、6、8、10、12、14、16、18、20", Assert.Single(groups.Notes));
    }

    [Fact]
    public void OptionsRequireDiffListAndCanBeUsedIndependently()
    {
        string[] args = ["compare", "A", "B", "--out", "diff"];
        foreach (var option in new[] { "--group-repeats", "--highlight-text" })
        {
            Assert.Throws<CommandLineException>(() => CommandLine.Parse([.. args, option]));
            var command = CommandLine.Parse([.. args, "--diff-only", option]);
            Assert.Equal(option == "--group-repeats", command.GroupRepeats);
            Assert.Equal(option == "--highlight-text", command.HighlightText);
        }
    }
}
