using System.Globalization;
using System.Text.RegularExpressions;

namespace ReportDiff.Report;

/// <summary>画面と紙面で共通の表示名、ページ範囲、画像の参照先。</summary>
internal static partial class ReportPresentation
{
    internal static (string A, string B) InputNames(string a, string b)
    {
        // 同名なら区別に必要な親フォルダまでを載せる。
        var partsA = Path.TrimEndingDirectorySeparator(a).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var partsB = Path.TrimEndingDirectorySeparator(b).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var common = 0;
        while (common < Math.Min(partsA.Length, partsB.Length) && partsA[^(common + 1)] == partsB[^(common + 1)]) common++;
        var depth = common == partsA.Length && common == partsB.Length ? 1 : common + 1;
        return (string.Join("/", partsA.TakeLast(depth)), string.Join("/", partsB.TakeLast(depth)));
    }

    // 比較結果や入力の欠落に関わる警告は個々に残す。補助情報だけを種類別に要約する。
    internal static IEnumerable<(string Message, ReportWarning[] Details)> WarningGroups(IEnumerable<ReportWarning> warnings)
    {
        foreach (var group in warnings.GroupBy(w => w.Code))
        {
            var message = group.Key switch
            {
                "FONT_INSPECTION_INCOMPLETE" => group.All(w => w.Message.Contains("PDF 注釈・入力フォームの外観", StringComparison.Ordinal))
                    ? "注釈・入力欄のフォントは検査対象外です。" : "フォントを検査できない部分があります。",
                "NON_EMBEDDED_FONT" => "埋め込まれていないフォントがあります。表示環境による違いにご注意ください。",
                "TEXT_ANNOTATION_TRUNCATED" => "長い補足テキストの末尾を省略しました。",
                "TEXT_ANNOTATION_SKIPPED" => "補足テキストを取得できない箇所があります。",
                _ => null
            };
            if (message is null)
            {
                foreach (var warning in group) yield return (warning.Message, [warning]);
            }
            else yield return ($"{message}（{group.Count()} 件）", group.ToArray());
        }
    }

    internal static string PageRanges(IReadOnlyList<ReportPage> pages)
    {
        var ranges = new List<string>();
        for (var i = 0; i < pages.Count; i++)
        {
            var start = pages[i].Page;
            while (i + 1 < pages.Count && pages[i + 1].Page == pages[i].Page + 1) i++;
            ranges.Add(start == pages[i].Page ? start.ToString(CultureInfo.InvariantCulture) : $"{start}–{pages[i].Page}");
        }
        return string.Join("、", ranges);
    }

    internal static string Kind(string? kind) => kind switch
    {
        "added" => "追加（推定）",
        "removed" => "削除（推定）",
        "color_changed" => "色変更（推定）",
        "changed" => "変更",
        "moved" => "移動（推定）",
        null => "未分類",
        _ => kind
    };

    internal static string Status(string value) => value switch
    {
        "same" => "相違なし", "different" => "相違あり", "too_different" => "差分が多すぎます",
        "only_in_a" => "A のみに存在", "only_in_b" => "B のみに存在",
        _ => throw new ReportWriteException("比較結果の状態が不正です。")
    };
    internal static void ValidateImagePath(string path)
    {
        if (!LocalImagePath().IsMatch(path)) throw new ReportWriteException("画像には pages または crops 内の PNG 相対パスを指定してください。");
    }
    [GeneratedRegex(@"\A(?:pages|crops)/[A-Za-z0-9_-]+\.png\z", RegexOptions.CultureInvariant)]
    private static partial Regex LocalImagePath();

    internal static string StructureKind(string kind) => kind switch { "inserted" => "行の挿入", "deleted" => "行の削除", "block_moved" => "ブロック移動", _ => kind };

    internal static string FileStatus(string status) => status switch
    { "same" => "相違なし", "different" => "相違あり", "only_in_a" => "A のみ", "only_in_b" => "B のみ", _ => "エラーあり" };
}
