using System.Text;
using OpenCvSharp;
using ReportDiff.Core;

namespace ReportDiff.Pdf;

internal sealed record TextWord(string Text, Rect2d Bounds);

internal static class TextAnnotations
{
    internal static PageTextAnnotations Create(IEnumerable<TextWord> words, IReadOnlyList<DifferenceCluster> clusters,
        IReadOnlyList<RectMm> exclusions, int dpi, TextOptions? textOptions = null, IReadOnlyList<Rect2d>? mappedExclusions = null,
        IReadOnlySet<Rect2d>? unreliableBounds = null)
    {
        var options = (textOptions ?? new()).Validated();
        var excluded = mappedExclusions ?? exclusions.Select(e => PageMap.ContinuousPixels(e, dpi)).ToArray();
        var candidates = words.Select(w => w with { Text = TextLineLayout.Clean(w.Text) }).Where(w => w.Text.Length > 0
            && !excluded.Any(e => Intersects(w.Bounds, e))).Distinct().OrderBy(w => w.Bounds.Top).ThenBy(w => w.Bounds.Left)
            .ThenBy(w => w.Text, StringComparer.Ordinal).ToArray();
        var texts = new Dictionary<int, string>();
        var warnings = new List<TextAnnotationWarning>();
        HashSet<int>? suppressed = null;
        Dictionary<Rect2d, int>? owners = unreliableBounds is null ? null : [];
        foreach (var cluster in clusters)
        {
            var bounds = new Rect2d(cluster.Bounds.X, cluster.Bounds.Y, cluster.Bounds.Width, cluster.Bounds.Height);
            var lines = new List<List<TextWord>>();
            foreach (var word in candidates.Where(w => cluster.Row is { } row
                ? row.Parts.Any(p => Intersects(w.Bounds, new(p.DisplayBounds.X, p.DisplayBounds.Y, p.DisplayBounds.Width, p.DisplayBounds.Height)))
                : Intersects(w.Bounds, bounds)))
            {
                if (unreliableBounds is not null && owners is not null)
                {
                    if (unreliableBounds.Contains(word.Bounds)) (suppressed ??= []).Add(cluster.Id);
                    // 同じ単語の両端に別の差分があると、各切り出しに別箇所の変更桁まで強調してしまう。
                    if (!owners.TryAdd(word.Bounds, cluster.Id) && owners[word.Bounds] != cluster.Id)
                    {
                        (suppressed ??= []).Add(owners[word.Bounds]);
                        suppressed.Add(cluster.Id);
                    }
                }
                // 行の先頭語との重なりで決める。連鎖して隣の行まで結合しない。
                var line = lines.FirstOrDefault(line => TextLineLayout.SameLine(line[0].Bounds, word.Bounds, options.MinLineOverlap));
                if (line is null) { line = []; lines.Add(line); }
                line.Add(word);
            }
            var text = string.Join('\n', lines.Select(line => string.Join(' ', line.OrderBy(w => w.Bounds.Left)
                .ThenBy(w => w.Bounds.Top).ThenBy(w => w.Text, StringComparer.Ordinal).Select(w => w.Text))));
            var runes = text.EnumerateRunes().Take(options.MaxRunesPerCluster + 1).ToArray();
            if (runes.Length > options.MaxRunesPerCluster)
            {
                text = string.Concat(runes.Take(options.MaxRunesPerCluster - 1).Select(r => r.ToString())) + "…";
                warnings.Add(new("TEXT_ANNOTATION_TRUNCATED", $"相違 {cluster.Id}: PDF テキストが {options.MaxRunesPerCluster} 文字を超えたため末尾を省略しました。"));
            }
            texts.Add(cluster.Id, text);
        }
        return new(texts, warnings.AsReadOnly()) { SuppressedHighlights = suppressed };
    }

    private static bool Intersects(Rect2d a, Rect2d b) => a.Width > 0 && a.Height > 0 && b.Width > 0 && b.Height > 0
        && a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;
}
