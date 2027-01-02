using System.Globalization;
using System.Text;

namespace ReportDiff.Report;

internal sealed record DiffTextRun(string Text, bool Changed);

/// <summary>画像の下に添える短い PDF 注釈。元の文字列を保ち、書記素の途中では強調を切り替えない。</summary>
internal sealed record DiffEmphasis(IReadOnlyList<DiffTextRun> Before, IReadOnlyList<DiffTextRun> After)
{
    private const int MaxElements = 32;

    internal static DiffEmphasis? Create(string? before, string? after)
    {
        if (before == after || Elements(before) is not { } a || Elements(after) is not { } b) return null;
        var changedA = new bool[a.Length];
        var changedB = new bool[b.Length];
        // 金額・日付の桁が揃っている場合は、同じ数字を別の桁に対応付けない。
        if (a.Length == b.Length && a.Zip(b).All(p => p.First == p.Second ||
            char.IsDigit(p.First, 0) && char.IsDigit(p.Second, 0)))
        {
            for (var i = 0; i < a.Length; i++) changedA[i] = changedB[i] = a[i] != b[i];
        }
        else MarkEdits(a, b, changedA, changedB);

        var runsA = Runs(a, changedA);
        var runsB = Runs(b, changedB);
        if (!runsA.Any(VisibleEdit) && !runsB.Any(VisibleEdit)) return null;
        return new(runsA, runsB);

        static bool VisibleEdit(DiffTextRun run) => run.Changed && !string.IsNullOrWhiteSpace(run.Text);
    }

    private static string[]? Elements(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.EndsWith('…')) return null;
        var elements = new List<string>();
        var iterator = StringInfo.GetTextElementEnumerator(text);
        while (iterator.MoveNext())
        {
            if (elements.Count == MaxElements) return null;
            elements.Add(iterator.GetTextElement());
        }
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (rune == Rune.ReplacementChar ||
                category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ||
                category == UnicodeCategory.Format && rune.Value != 0x200D) return null;
        }
        return elements.ToArray();
    }

    private static void MarkEdits(string[] a, string[] b, bool[] changedA, bool[] changedB)
    {
        // 残りの文字列間の最小編集回数。表は最大 33 × 33、同点なら置換を優先する。
        var cost = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) cost[i, b.Length] = a.Length - i;
        for (var j = 0; j <= b.Length; j++) cost[a.Length, j] = b.Length - j;
        for (var i = a.Length - 1; i >= 0; i--)
        for (var j = b.Length - 1; j >= 0; j--)
            cost[i, j] = a[i] == b[j] ? cost[i + 1, j + 1]
                : 1 + Math.Min(cost[i + 1, j + 1], Math.Min(cost[i + 1, j], cost[i, j + 1]));

        int x = 0, y = 0;
        while (x < a.Length || y < b.Length)
        {
            if (x < a.Length && y < b.Length && a[x] == b[y]) { x++; y++; }
            else if (x < a.Length && y < b.Length && cost[x, y] == 1 + cost[x + 1, y + 1])
                changedA[x++] = changedB[y++] = true;
            else if (x < a.Length && cost[x, y] == 1 + cost[x + 1, y]) changedA[x++] = true;
            else changedB[y++] = true;
        }
    }

    private static List<DiffTextRun> Runs(string[] elements, bool[] changed)
    {
        var runs = new List<DiffTextRun>();
        var start = 0;
        for (var i = 1; i <= elements.Length; i++)
        {
            if (i < elements.Length && changed[i] == changed[start]) continue;
            runs.Add(new(string.Concat(elements[start..i]), changed[start]));
            start = i;
        }
        return runs;
    }
}
