using static ReportDiff.Report.ReportPresentation;

namespace ReportDiff.Report;

/// <summary>HTML と PDF の差分一覧で共通の掲載範囲と文言。件数は元ページの内訳に合わせる。</summary>
internal static class DiffList
{
    internal const string Title = "差分一覧";
    internal const string Before = "−　変更前";
    internal const string After = "＋　変更後";
    internal const string Same = "差分なし";

    internal static IEnumerable<string> Notes(ReportDocument report)
    {
        var (a, b) = report.Inputs;
        if (report.Pages.Count < Math.Max(a.Pages, b.Pages))
            yield return $"指定ページのみ　{PageRanges(report.Pages)}";
        if (a.Pages != b.Pages)
            yield return $"ページ数の変更　{a.Pages} → {b.Pages}";
        if (report.Summary.Status == "same") yield return Same;
        if (report.Groups is { } groups)
            foreach (var note in groups.Notes) yield return note;
    }

    internal static IEnumerable<DiffSection> Sections(ReportDocument report)
    {
        if (report.Groups is { } groups) yield return groups.Table;
        // 送り元・送り先として対応が確定した行は、独立した削除・挿入と区別する。
        var carried = new HashSet<ReportFlowReference>();
        if (report.PageFlow is { Status: "applied" } flow)
            foreach (var link in flow.Links.Where(l => l.Status == "carried"))
            {
                if (link.Source is { } source) carried.UnionWith(source.Structures);
                if (link.Target is { } target) carried.UnionWith(target.Structures);
            }
        foreach (var page in report.Pages)
        {
            if (report.Groups?.Pages.Contains(page.Page) == true) continue;
            if (page.Status == "same" && page.DifferenceCount == 0 && page.DifferenceCountComplete
                && page.ContentReferences is not { Count: > 0 }) continue;
            yield return new(PageHeading(page), Rows(page, carried).ToArray());
        }
    }

    private static string PageHeading(ReportPage page)
    {
        var count = page.DifferenceCount;
        var details = page.Status switch
        {
            "only_in_a" => "変更前のみ・内容未比較",
            "only_in_b" => "変更後のみ・内容未比較",
            _ when !page.DifferenceCountComplete || page.Status == "too_different" =>
                count == 0 ? "比較上限のため未集計" : $"比較上限のため一部のみ掲載（{count} か所）",
            _ when count > 0 => $"{count} か所",
            _ when page.ContentReferences is { Count: > 0 } => "参照のみ",
            _ => "差分あり"
        };
        return $"元の {page.Page} ページ目　{details}";
    }

    internal static DiffRow Content(ReportCluster c) =>
        new($"{c.Id:D2}", Kind(c.Kind), c.Preview ?? new(c.Crops.A, c.Crops.B), Composite: c.Crops.Diff, Emphasis: c.Emphasis);

    private static IEnumerable<DiffRow> Rows(ReportPage page, HashSet<ReportFlowReference> carried)
    {
        foreach (var c in page.Clusters)
            yield return Content(c);
        foreach (var s in page.RowAlignment.StructuralChanges.Where(s => !s.Excluded))
        {
            var label = s.Role == "carry" || carried.Contains(new(page.Page, s.Id)) ? "ページ移動" :
                (s.Kind, s.DisplacementPx?.Dy) switch
                {
                    ("block_moved", > 0) => "下へ移動",
                    ("block_moved", < 0) => "上へ移動",
                    _ => StructureKind(s.Kind)
                };
            yield return s.Preview is { } images ? new($"S{s.Id}", label, images)
                : new($"S{s.Id}", label, null, s.TextA, s.TextB);
        }
        // 別ページにまたがる差分の続きも掲載し、所有ページの番号で示す。
        foreach (var r in page.ContentReferences ?? [])
            yield return new($"P{r.OwnerPage}・{r.OwnerClusterId:D2}", "参照", new(r.Crops.A, r.Crops.B), Composite: r.Crops.Diff);
    }

    internal static IEnumerable<string> Notes(DirectoryReportDocument report)
    {
        if (report.Configuration.Cli.Pages is { } pages) yield return "指定ページのみ　" + pages;
        if (report.Files.Count == 0) yield return "比較対象のファイルがありません。";
        else if (report.Summary.Status == "same") yield return Same;
    }

    internal static IEnumerable<DirectoryFileResult> Files(DirectoryReportDocument report) =>
        report.Files.Where(file => file.Status != "same");

    internal static string FileResult(DirectoryFileResult file) => file.Status switch
    {
        "only_in_a" => "変更前のみ・内容未比較",
        "only_in_b" => "変更後のみ・内容未比較",
        "different" when file.Comparison is { DifferenceCountComplete: false } => "未比較ページまたは比較上限あり",
        "different" when file.Comparison is { DifferenceCount: 0 } => "ページ数の変更",
        "different" => "差分あり",
        _ => "比較エラー"
    };
}

internal sealed record DiffPair(string? Before, string? After, int? CropOffsetX = null);
internal sealed record DiffSection(string Heading, DiffRow[] Rows, bool ShowPages = false)
{
    internal string Label => ShowPages ? "元ページ" : "差分";
}
internal sealed record DiffRow(string Number, string Label, DiffPair? Images,
    string? TextA = null, string? TextB = null, string? Composite = null, DiffEmphasis? Emphasis = null);
