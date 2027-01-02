namespace ReportDiff.Report;

/// <summary>
/// 個別比較レポートの HTML と PDF で共有する、純マネージド・遅延評価の表示判定と集計ヘルパー。
/// HTML 専用の診断節やページ単位の順次書き出しには踏み込まず、両出力で意味が一致すべき規則だけを集約する。
/// </summary>
internal static class ComparisonPresentation
{
    internal const int PdfOverviewClusterThreshold = 40;

    internal static bool IsAdjustmentWarning(ReportWarning warning) =>
        warning.Code is "ROW_ALIGNMENT_APPLIED" or "GLOBAL_SHIFT_APPLIED";

    internal static IEnumerable<ReportWarning> ActionableWarnings(ReportDocument report) =>
        report.Warnings.Where(w => !IsAdjustmentWarning(w));

    internal static (IReadOnlyList<ReportWarning> Actionable, IReadOnlyList<ReportWarning> Adjustments) PartitionWarnings(ReportDocument report)
    {
        var actionable = new List<ReportWarning>();
        var adjustments = new List<ReportWarning>();
        foreach (var warning in report.Warnings)
            (IsAdjustmentWarning(warning) ? adjustments : actionable).Add(warning);
        return (actionable, adjustments);
    }

    internal static int DisplayDpi(ReportDocument report) =>
        report.Inputs.A.Type == "pdf" ? report.Config.Dpi : report.Config.ImageDpi;

    internal static bool IsIncomplete(ReportSummary summary) =>
        !summary.DifferenceCountComplete || summary.AggregatedDifferenceCountComplete == false;

    internal static int PrimaryDifferenceCount(ReportSummary summary) =>
        summary.AggregatedDifferenceCount ?? summary.DifferenceCount;

    internal static bool HasPageSubset(ReportDocument report) =>
        report.Pages.Count < Math.Max(report.Inputs.A.Pages, report.Inputs.B.Pages);

    internal static int ExclusionRegionCount(ReportConfiguration config) =>
        config.Exclude.Count + (config.Regions?.Count(r => r.Mode == "exclude") ?? 0);

    internal static int ConditionRegionCount(ReportConfiguration config) =>
        config.Regions?.Count(r => r.Mode != "exclude") ?? 0;

    internal static bool NeedsEvidenceImage(ReportPage page) =>
        !page.DifferenceCountComplete || page.Status is "only_in_a" or "only_in_b" or "too_different";

    internal static string? EvidenceImagePath(ReportPage page) =>
        page.Images.Overlay ?? page.Images.A ?? page.Images.B;

    internal static IEnumerable<ReportStructuralChange> ActiveStructuralChanges(ReportPage page) =>
        page.RowAlignment.StructuralChanges.Where(s => !s.Excluded);

    /// <summary>
    /// 印刷用 PDF で切り出し一覧の代わりにページ全体図（Overview）へ切り替える 7 条件。
    /// 行整列・内容面・別ページ参照・構造変化を 1 つでも含むページは詳細を落とさないため Overview にしない。
    /// </summary>
    internal static bool UsePdfOverview(ReportPage page) =>
        (page.Clusters.Count > PdfOverviewClusterThreshold || page.Status == "too_different")
        && page.Images.A is not null
        && page.Images.B is not null
        && page.RowAlignment.Status != "applied"
        && page.ContentDisplay is null
        && page.ContentReferences is not { Count: > 0 }
        && page.StructuralChangeCount == 0;

    /// <summary>HTML は要確認ページを先頭に並べ、各グループ内で元のページ順を保つ。</summary>
    internal static IEnumerable<ReportPage> PagesForHtml(ReportDocument report) =>
        report.Pages.OrderBy(p => p.Status == "same");

    /// <summary>PDF は印刷確認のため元のページ順を維持する。</summary>
    internal static IReadOnlyList<ReportPage> PagesForPdf(ReportDocument report) =>
        report.Pages;

    internal static string FormatShiftDirections(int dx, int dy, Func<long, string> formatMagnitude, string separator)
    {
        var parts = new List<string>(2);
        if (dx != 0) parts.Add((dx > 0 ? "右 " : "左 ") + formatMagnitude(Math.Abs((long)dx)));
        if (dy != 0) parts.Add((dy > 0 ? "下 " : "上 ") + formatMagnitude(Math.Abs((long)dy)));
        return string.Join(separator, parts);
    }

    internal static IEnumerable<(string Label, long Count)> PdfSummaryNotes(ReportDocument report)
    {
        var s = report.Summary;
        (string Label, long Count)[] candidates =
        [
            ("位置ずれ吸収", s.AbsorbedGroups),
            ("除外ノイズ", report.Pages.Sum(p => (long)p.NoiseDropped)),
            ("除外領域", ExclusionRegionCount(report.Config)),
            ("条件指定領域", ConditionRegionCount(report.Config)),
            ("領域内で抑制した箇所", report.Pages.Sum(p => p.Regions?.SuppressedComponents ?? 0L)),
            ("除外した行操作", report.Pages.Sum(p => p.RowAlignment.StructuralChanges.Count(c => c.Excluded))),
            ("サイズ差の余白補完ページ", report.Pages.Count(p => p.SizeMismatch)),
            ("全体補正ページ", report.Pages.Count(p => p.GlobalShiftPx is not null)),
            ("行整列ページ", report.Pages.Count(p => p.RowAlignment.Status == "applied")),
        ];
        foreach (var item in candidates)
            if (item.Count > 0) yield return item;
    }
}
