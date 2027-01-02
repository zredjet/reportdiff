namespace ReportDiff.Report;

/// <summary>同じ帳票の同じ位置で、判定画像・表示画像・注釈まで一致した差分だけを代表表示する。</summary>
internal sealed record DiffGroups(DiffSection Table, HashSet<int> Pages, IReadOnlyList<string> Notes)
{
    internal static DiffGroups? Create(IReadOnlyList<ReportPage> pages)
    {
        if (pages.Count < 2) return null;
        // 集計上限、行操作、別ページ参照などの固有の見出しが必要なページは元の形式で残す。
        var candidates = pages.Where(p => p.Status == "different" && p.DifferenceCountComplete && !p.SizeMismatch
            && p.StructuralChangeCount == 0 && p.ContentReferences is not { Count: > 0 }
            && p.Clusters.Any(c => c.RepeatHash is not null)).ToArray();
        if (candidates.Length < 2) return null;
        var matches = from page in candidates
                      from c in page.Clusters
                      where c.RepeatHash is not null && c.Kind is "changed" or "added" or "removed" or "color_changed"
                          && c.ShiftPx is null && c.RelatedClusterIds.Count == 0 && c.ContentRef is null
                          && c.TextA?.EndsWith('…') != true && c.TextB?.EndsWith('…') != true
                      group (Page: page, Cluster: c) by new
                      {
                          page.SizePx, c.BboxPx, c.Kind, c.Pixels, c.TextA, c.TextB, c.RepeatHash,
                          c.Preview?.CropOffsetX, Highlighted = c.Emphasis is not null
                      };

        var members = new HashSet<(int Page, int Id)>();
        var rows = new List<DiffRow>();
        var notes = new List<string>();
        foreach (var group in matches)
        {
            if (group.Count() < 2) continue;
            var sources = group.Select(item => item.Page).ToArray();
            // 同じページの複数箇所を一つにすることはない。
            if (sources.DistinctBy(p => p.Page).Count() != sources.Length) continue;
            var number = $"共通{rows.Count + 1:D2}";
            var range = ReportPresentation.PageRanges(sources);
            // 飛び飛びの長い範囲は、印刷で折り返せる注記に分けて全ページ番号を残す。
            if (range.Length > 12)
            {
                notes.Add($"{number}　対象ページ　{range}");
                range = $"計 {sources.Length}";
            }
            rows.Add(Entry(range, number, group.First().Cluster));
            foreach (var (page, cluster) in group) members.Add((page.Page, cluster.Id));
        }
        if (rows.Count == 0) return null;
        var commonCount = rows.Count;
        foreach (var page in candidates)
            foreach (var c in page.Clusters)
                if (!members.Contains((page.Page, c.Id)))
                    rows.Add(Entry($"{page.Page}", $"{c.Id:D2}", c));
        var heading = $"共通の差分 {members.Count} か所を {commonCount} 行に集約";
        if (rows.Count > commonCount) heading += $"　個別 {rows.Count - commonCount} か所";
        return new(new(heading, rows.ToArray(), ShowPages: true), candidates.Select(p => p.Page).ToHashSet(), notes);
    }

    private static DiffRow Entry(string pages, string number, ReportCluster c)
    {
        var row = DiffList.Content(c);
        return row with { Number = pages + " ページ", Label = number + " " + row.Label };
    }
}
