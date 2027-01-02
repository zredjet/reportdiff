using ReportDiff.Core;
using ReportDiff.Report;
using Xunit;

namespace ReportDiff.Tests;

public sealed class ComparisonPresentationTests
{
    [Fact]
    public void Warning_partitioning_separates_adjustment_records_from_actionable_warnings()
    {
        var report = MakeReport(warnings:
        [
            new("GLOBAL_SHIFT_APPLIED", "1 ページ: 全体補正を適用しました。"),
            new("NON_EMBEDDED_FONT", "A・1 ページ: 非埋め込み"),
            new("ROW_ALIGNMENT_APPLIED", "1 ページ: 行整列を適用しました。"),
            new("SIZE_MISMATCH", "1 ページ: サイズ差"),
        ]);

        var (actionable, adjustments) = ComparisonPresentation.PartitionWarnings(report);

        Assert.Equal(["NON_EMBEDDED_FONT", "SIZE_MISMATCH"], actionable.Select(w => w.Code).ToArray());
        Assert.Equal(["GLOBAL_SHIFT_APPLIED", "ROW_ALIGNMENT_APPLIED"], adjustments.Select(w => w.Code).ToArray());
        Assert.Equal(["NON_EMBEDDED_FONT", "SIZE_MISMATCH"],
            ComparisonPresentation.ActionableWarnings(report).Select(w => w.Code).ToArray());
    }

    [Fact]
    public void UsePdfOverview_preserves_all_seven_conditions_including_structural_and_content_references()
    {
        var clusters40 = MakeClusters(40);
        var clusters41 = MakeClusters(41);
        var withImages = new PageImages("pages/p001_a.png", "pages/p001_b.png", "pages/p001_overlay.png");

        // 40 クラスタ以下は Overview にしない
        Assert.False(ComparisonPresentation.UsePdfOverview(MakePage(clusters: clusters40, images: withImages)));
        // 41 クラスタで他条件をすべて満たせば Overview にする
        Assert.True(ComparisonPresentation.UsePdfOverview(MakePage(clusters: clusters41, images: withImages)));
        // too_different で他条件を満たせば Overview にする
        Assert.True(ComparisonPresentation.UsePdfOverview(MakePage(status: "too_different", clusters: [], images: withImages)));

        // 残り 6 条件の 1 つでも崩れたら Overview にしない（詳細を落とさない回帰保証）
        Assert.False(ComparisonPresentation.UsePdfOverview(MakePage(clusters: clusters41, images: new(null, "pages/p001_b.png", null))));
        Assert.False(ComparisonPresentation.UsePdfOverview(MakePage(clusters: clusters41, images: new("pages/p001_a.png", null, null))));
        Assert.False(ComparisonPresentation.UsePdfOverview(MakePage(clusters: clusters41, images: withImages,
            rowAlignment: ReportRowAlignment.Disabled with { Status = "applied" })));
        Assert.False(ComparisonPresentation.UsePdfOverview(MakePage(clusters: clusters41, images: withImages,
            contentDisplay: new("display_top_left", 10, 0))));
        Assert.False(ComparisonPresentation.UsePdfOverview(MakePage(clusters: clusters41, images: withImages,
            contentReferences: [new(new(1, 1), 2, 1, new(0, 0, 10, 10), [], 10, new("crops/a.png", "crops/b.png", "crops/d.png"))])));
        Assert.False(ComparisonPresentation.UsePdfOverview(MakePage(clusters: clusters41, images: withImages,
            structuralChangeCount: 1)));
    }

    [Fact]
    public void Summary_metrics_evidence_selection_and_shift_directions_match_shared_rules()
    {
        var complete = new ReportSummary("different", 2, 1, 3, 1)
        {
            AggregatedDifferenceCount = 2,
            AggregatedDifferenceCountComplete = true,
            StructuralChangeCount = 1,
            DifferenceCountComplete = true,
            StructuralChangeCounts = new(1, 0, 0),
        };
        Assert.False(ComparisonPresentation.IsIncomplete(complete));
        Assert.Equal(2, ComparisonPresentation.PrimaryDifferenceCount(complete));
        Assert.Equal(4, ComparisonPresentation.PrimaryDifferenceCount(complete with { AggregatedDifferenceCount = null }));

        Assert.True(ComparisonPresentation.IsIncomplete(complete with { AggregatedDifferenceCountComplete = false }));
        Assert.True(ComparisonPresentation.IsIncomplete(complete with { DifferenceCountComplete = false }));

        var normalSame = MakePage(status: "same");
        Assert.False(ComparisonPresentation.NeedsEvidenceImage(normalSame));
        Assert.Null(ComparisonPresentation.EvidenceImagePath(normalSame));

        var onlyA = MakePage(status: "only_in_a", images: new("pages/p001_a.png", null, null));
        Assert.True(ComparisonPresentation.NeedsEvidenceImage(onlyA));
        Assert.Equal("pages/p001_a.png", ComparisonPresentation.EvidenceImagePath(onlyA));

        var onlyB = MakePage(status: "only_in_b", images: new(null, "pages/p001_b.png", null));
        Assert.True(ComparisonPresentation.NeedsEvidenceImage(onlyB));
        Assert.Equal("pages/p001_b.png", ComparisonPresentation.EvidenceImagePath(onlyB));

        var partial = MakePage(status: "different", images: new("pages/p001_a.png", "pages/p001_b.png", "pages/p001_overlay.png")) with
        {
            DifferenceCountComplete = false
        };
        Assert.True(ComparisonPresentation.NeedsEvidenceImage(partial));
        Assert.Equal("pages/p001_overlay.png", ComparisonPresentation.EvidenceImagePath(partial));

        Assert.Equal("右 12 px、上 5 px", ComparisonPresentation.FormatShiftDirections(12, -5, px => $"{px} px", "、"));
        Assert.Equal("左 2147483648 px", ComparisonPresentation.FormatShiftDirections(int.MinValue, 0, px => $"{px} px", "、"));
        Assert.Equal("", ComparisonPresentation.FormatShiftDirections(0, 0, px => $"{px} px", "、"));
    }

    [Fact]
    public void DisplayDpi_page_subset_region_counts_structural_filter_and_page_ordering_work()
    {
        var config = new ReportConfiguration(300, 150, new(), new(),
            [new(null, 0, 0, 10, 10, "ex1")], new(3.0))
        {
            Regions =
            [
                new("exclude-zone", null, 0, 0, 10, 10, "exclude", null, null, null),
                new("strict-zone", null, 10, 10, 20, 20, "compare", null, null, null),
                new("loose-zone", null, 30, 30, 20, 20, "compare", null, null, null),
            ]
        };

        var p1Same = MakePage(page: 1, status: "same");
        var p2Diff = MakePage(page: 2, status: "different", rowAlignment: ReportRowAlignment.Disabled with
        {
            StructuralChanges =
            [
                new(1, "inserted", new(0, 0, 10, 10), new(0, 0, 1, 1), null, null, 1, null, false, null, 10, 10, 0, 0, [], "a", "b"),
                new(2, "deleted", new(0, 20, 10, 10), new(0, 2, 1, 1), null, null, 1, null, true, "excluded", 10, 10, 10, 10, [], "c", "d"),
            ]
        });
        var p3Same = MakePage(page: 3, status: "same");
        var p4Diff = MakePage(page: 4, status: "different");

        var pdfReport = MakeReport(config: config, inputTypeA: "pdf", inputPagesA: 5, inputPagesB: 4, pages: [p1Same, p2Diff, p3Same, p4Diff]);
        var imgReport = MakeReport(config: config, inputTypeA: "png", inputPagesA: 4, inputPagesB: 4, pages: [p1Same, p2Diff, p3Same, p4Diff]);

        Assert.Equal(300, ComparisonPresentation.DisplayDpi(pdfReport));
        Assert.Equal(150, ComparisonPresentation.DisplayDpi(imgReport));
        Assert.True(ComparisonPresentation.HasPageSubset(pdfReport));
        Assert.False(ComparisonPresentation.HasPageSubset(imgReport));
        Assert.Equal(2, ComparisonPresentation.ExclusionRegionCount(config));
        Assert.Equal(2, ComparisonPresentation.ConditionRegionCount(config));
        Assert.Equal([1], ComparisonPresentation.ActiveStructuralChanges(p2Diff).Select(s => s.Id).ToArray());
        // HTML は要確認ページを先に並べ、各グループ内のページ順を維持する。PDF は元のページ順を維持する。
        Assert.Equal([2, 4, 1, 3], ComparisonPresentation.PagesForHtml(pdfReport).Select(p => p.Page).ToArray());
        Assert.Equal([1, 2, 3, 4], ComparisonPresentation.PagesForPdf(pdfReport).Select(p => p.Page).ToArray());
    }

    [Fact]
    public void PdfSummaryNotes_preserves_exact_order_labels_and_zero_filtering()
    {
        // 全項目 0 のときは空を返す
        var emptyReport = MakeReport();
        Assert.Empty(ComparisonPresentation.PdfSummaryNotes(emptyReport));

        var config = new ReportConfiguration(300, 300, new(), new(),
            [new(null, 0, 0, 10, 10, "ex")], new(3.0))
        {
            Regions =
            [
                new("ex2", null, 0, 0, 5, 5, "exclude", null, null, null),
                new("cmp", null, 5, 5, 5, 5, "compare", null, null, null),
            ]
        };
        var page1 = MakePage(page: 1, status: "different", noiseDropped: 3, sizeMismatch: true,
            globalShiftPx: new(2, -1),
            regions: new("comparison_top_left", "m", 0, 4, 0, [], []),
            rowAlignment: ReportRowAlignment.Disabled with
            {
                Status = "applied",
                StructuralChanges =
                [
                    new(1, "inserted", new(0, 0, 10, 10), new(0, 0, 1, 1), null, null, 1, null, true, "ex", 0, 0, 10, 10, [], null, null),
                    new(2, "deleted", new(0, 10, 10, 10), new(0, 1, 1, 1), null, null, 1, null, false, null, 10, 10, 0, 0, [], null, null),
                ]
            });
        var page2 = MakePage(page: 2, status: "same", noiseDropped: 5, regions: new("comparison_top_left", "m", 0, 6, 0, [], []));
        var report = MakeReport(config: config, summary: new("different", 2, 1, 1, 7), pages: [page1, page2]);

        var notes = ComparisonPresentation.PdfSummaryNotes(report).ToArray();
        Assert.Equal(
        [
            ("位置ずれ吸収", 7L),
            ("除外ノイズ", 8L),
            ("除外領域", 2L),
            ("条件指定領域", 1L),
            ("領域内で抑制した箇所", 10L),
            ("除外した行操作", 1L),
            ("サイズ差の余白補完ページ", 1L),
            ("全体補正ページ", 1L),
            ("行整列ページ", 1L),
        ], notes);
    }

    [Fact]
    public void DirectoryPresentation_orders_attention_files_first_stably_and_handles_both_alternate_orientations()
    {
        var files = new DirectoryFileResult[]
        {
            new("f000001", "a.pdf", "a.pdf", "A.pdf", "same", null, null, 0, null, null, null),
            new("f000002", "b.pdf", "b.pdf", "b.pdf", "different", null, null, 0, null, null, null),
            new("f000003", "c.pdf", "c.pdf", "c.pdf", "same", null, null, 2, null, null, null),
            new("f000004", "Report.pdf", "report.pdf", "Report.pdf", "same", null, null, null, null, null, null),
            new("f000005", "e.pdf", "e.pdf", "e.pdf", "only_in_a", null, null, null, null, null, null),
            new("f000006", "f.pdf", "f.pdf", "f.pdf", "same", null, null, 0, null, null, null),
        };
        var doc = new DirectoryReportDocument(1, "directory_comparison", ReportTool.Current, DateTimeOffset.UnixEpoch,
            new("/a", "/b"), new(null, null, [], new(null, null, null, false, false, false, false)),
            new("different", 6, 5, 4, 1, 1, 0, 0, 0), files, [], []);

        // WarningCount==null の same も要確認側へ並び、各グループ内の順序が保たれること
        Assert.Equal(["f000002", "f000003", "f000004", "f000005", "f000001", "f000006"],
            DirectoryPresentation.OrderedFiles(doc).Select(f => f.Id).ToArray());

        // B 側だけが異なるケース
        Assert.Null(DirectoryPresentation.AlternatePathA(files[0]));
        Assert.Equal("A.pdf", DirectoryPresentation.AlternatePathB(files[0]));
        // A 側だけが異なるケース
        Assert.Equal("report.pdf", DirectoryPresentation.AlternatePathA(files[3]));
        Assert.Null(DirectoryPresentation.AlternatePathB(files[3]));
    }

    private static ReportCluster[] MakeClusters(int count) =>
        Enumerable.Range(1, count).Select(i => new ReportCluster(i, new(i, 0, 10, 10), new(i, 0, 1, 1), 10, 0.5,
            "changed", null, null, null, new("crops/a.png", "crops/b.png", "crops/d.png"))).ToArray();

    private static ReportPage MakePage(int page = 1, string status = "different", ReportCluster[]? clusters = null,
        PageImages? images = null, ReportRowAlignment? rowAlignment = null,
        ReportContentDisplay? contentDisplay = null, IReadOnlyList<ReportContentReference>? contentReferences = null,
        int structuralChangeCount = 0, int noiseDropped = 0, bool sizeMismatch = false,
        PixelShift? globalShiftPx = null, PageRegions? regions = null) =>
        new(page, status, new(100, 100), sizeMismatch, 0, noiseDropped, 0, 0, images ?? new(null, null, null), clusters ?? [])
        {
            RowAlignment = rowAlignment ?? ReportRowAlignment.Disabled,
            ContentDisplay = contentDisplay,
            ContentReferences = contentReferences,
            StructuralChangeCount = structuralChangeCount,
            GlobalShiftPx = globalShiftPx,
            Regions = regions,
        };

    private static ReportDocument MakeReport(ReportWarning[]? warnings = null, ReportConfiguration? config = null,
        ReportSummary? summary = null, ReportPage[]? pages = null, string inputTypeA = "pdf",
        int inputPagesA = 1, int inputPagesB = 1) =>
        new(1, ReportTool.Current, DateTimeOffset.UnixEpoch,
            new(new("/a." + inputTypeA, inputTypeA, inputPagesA, "0"), new("/b." + inputTypeA, inputTypeA, inputPagesB, "0")),
            config ?? new(300, 300, new(), new(), [], new(3.0)),
            summary ?? new("same", 1, 0, 0, 0),
            warnings ?? [],
            pages ?? [MakePage(status: "same")]);
}
