using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using static ReportDiff.Report.ReportPresentation;

namespace ReportDiff.Report;

/// <summary>個別結果への安全な相対リンクを持つ、スクリプト不要の一覧。</summary>
public static class DirectoryReportWriter
{
    public static void Write(string output, DirectoryReportDocument report, bool noHtml, bool diffOnly = false)
    {
        try
        {
            Directory.CreateDirectory(output);
            using (var stream = new FileStream(Path.Combine(output, "index.json"), FileMode.CreateNew))
                JsonSerializer.Serialize(stream, report, ReportJson.Options);
            if (!noHtml)
            {
                using var stream = new FileStream(Path.Combine(output, "index.html"), FileMode.CreateNew);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                if (diffOnly) HtmlReportWriter.WriteDiffList(writer, report);
                else writer.Write(Render(report));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new ReportWriteException("一覧レポートを保存できません。出力先・アクセス権・空き容量を確認してください。", ex); }
    }

    private static readonly string Styles = ReadStyles();

    private static string ReadStyles()
    {
        using var stream = typeof(DirectoryReportWriter).Assembly.GetManifestResourceStream("ReportDiff.Report.DirectoryReportStyles.css")!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static string Render(DirectoryReportDocument report)
    {
        var s = report.Summary;
        var config = report.Configuration;
        var html = new StringBuilder($"""
            <!doctype html><html lang="ja"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <title>フォルダ比較 — ReportDiff</title><style>{Styles}</style></head>
            <body><main><header>
            <h1>フォルダ比較 <span class="badge {E(s.Status)}">{FileStatus(s.Status)}</span></h1>
            <p class="muted">{report.GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)} · {E(report.Tool.Name)} {E(report.Tool.Version)}</p>
            </header>
            <dl class="inputs"><dt>A · 基準</dt><dd class="path">{E(report.Inputs.A)}</dd>
            <dt>B · 比較</dt><dd class="path">{E(report.Inputs.B)}</dd></dl>
            """);
        if (config.Cli.Pages is { } pages) html.Append($"<p class=\"attention\">比較対象を指定ページに限定（{E(pages)}）</p>");
        if (config.Cli.NoRegions) html.Append("<p class=\"attention\">領域設定と除外を無効にした監査比較です。</p>");
        html.Append("<dl class=\"counts\" aria-label=\"ファイル集計\">");
        foreach (var (label, count) in new[] { ("全対象", s.Total), ("比較成功", s.Compared), ("相違なし", s.Same), ("比較で相違", s.Different),
            ("A のみ", s.OnlyInA), ("B のみ", s.OnlyInB), ("エラー", s.Error), ("対象外", s.Ignored) })
            html.Append($"<div class=\"count\"><dt>{label}</dt><dd>{count}</dd></div>");
        html.Append("</dl>");
        foreach (var warning in report.Warnings) html.Append($"<p class=\"error\">{E(warning.Message)}（{E(warning.Code)}）</p>");
        if (report.Files.Count > 0) html.Append("<h2>ファイルごとの結果</h2>");
        if (s.OnlyInA + s.OnlyInB > 0) html.Append("<p class=\"muted\">片側のみのファイルは存在の差分です。内容は検査していません。</p>");
        // 確認が必要な項目を先に示し、各グループ内では一覧 JSON の順序と ID を維持する。
        foreach (var file in report.Files.OrderBy(f => f.Status == "same" && f.WarningCount == 0))
        {
            html.Append($"<article class=\"file\" id=\"{E(file.Id)}\"><span class=\"badge {E(file.Status)}\">{FileStatus(file.Status)}</span>");
            html.Append($"<div class=\"name\"><h3 class=\"path\">{E(file.RelativePath)}</h3>");
            // 代表名と同じ表記は繰り返さず、大小文字・正規化などで異なる元の表記だけを添える。
            if (file.RelativePathA is { } a && a != file.RelativePath) html.Append($"<p class=\"muted path\">A の表記　{E(a)}</p>");
            if (file.RelativePathB is { } b && b != file.RelativePath) html.Append($"<p class=\"muted path\">B の表記　{E(b)}</p>");
            if (file.SelectedRule is { } rule) html.Append($"<p class=\"muted\">規則 {rule.Index}</p>");
            else if (file.Error?.Code == "CONFIG_RULE_AMBIGUOUS") html.Append("<p class=\"muted\">設定未確定</p>");
            else if (config.Rules is not null && file.Status is not ("only_in_a" or "only_in_b"))
                html.Append("<p class=\"muted\">共通設定</p>");
            html.Append("</div><div class=\"result\">");
            if (file.Comparison is { } comparison) AppendComparison(html, comparison, file.WarningCount);
            else html.Append("<strong>未比較</strong>（ページ数・警告数は未検査）");
            if (file.Error is { } error)
            {
                html.Append($"<p class=\"error\">{E(error.Message)} <span class=\"muted\">{E(error.Code)}</span></p>");
                foreach (var match in error.MatchedRules) html.Append($"<p class=\"path\">一致した規則 {match.Index}　{E(match.Pattern)} → {E(match.Config)}</p>");
            }
            html.Append("</div>");
            if (file.Json is not null || file.Html is not null)
            {
                html.Append($"<nav class=\"links\" aria-label=\"{E(file.RelativePath)} の個別結果\">");
                if (file.Html is not null) Link(file.Html, "個別レポートを開く");
                if (file.Json is not null) Link(file.Json, "個別 JSON");
                html.Append("</nav>");
            }
            html.Append("</article>");
        }
        html.Append("<section class=\"configuration\"><h2>比較設定</h2><dl class=\"settings\">");
        html.Append($"<dt>共通設定</dt><dd class=\"path\">{E(config.Common?.Path ?? "既定値")}</dd>");
        if (config.Rules is { } rules) html.Append($"<dt>選択定義</dt><dd class=\"path\">{E(rules.Path)}</dd>");
        foreach (var rule in report.Files.Select(f => f.SelectedRule).OfType<DirectorySelectedRule>().DistinctBy(r => r.Index).OrderBy(r => r.Index))
            html.Append($"<dt>規則 {rule.Index}</dt><dd class=\"path\">{E(rule.Pattern)} → {E(rule.Config)}</dd>");
        if (config.Cli.Profile is { } profile) html.Append($"<dt>プロファイル</dt><dd>{E(profile)}</dd>");
        if (config.Cli.Dpi is { } dpi) html.Append($"<dt>解像度</dt><dd>{dpi} dpi</dd>");
        html.Append("</dl></section>");
        if (report.Ignored.Count > 0)
        {
            html.Append($"<details><summary>対象外ファイル（{report.Ignored.Count} 件）</summary><ul>");
            foreach (var ignored in report.Ignored) html.Append($"<li>{E(ignored.Side)}　{E(ignored.RelativePath)} — {E(ignored.Reason)}</li>");
            html.Append("</ul></details>");
        }
        html.Append("<footer><a href=\"index.json\">一覧 JSON</a> · 警告の詳細と実効設定は個別レポートで確認できます。</footer></main></body></html>");
        return html.ToString();

        void Link(string path, string label)
        {
            ValidateLink(path);
            html.Append($"<a href=\"{E(path)}\">{label}</a>");
        }
    }

    internal static void ValidateLink(string path)
    {
        // 呼び出し元の文書でも任意の URL をリンクにしない。製品の出力 ID は ASCII 固定。
        if (!System.Text.RegularExpressions.Regex.IsMatch(path, @"\Afiles/f[0-9]{6,}/(report\.html|result\.json)\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new ArgumentException("個別結果への相対リンクが不正です。");
    }

    private static void AppendComparison(StringBuilder html, ReportSummary comparison, int? warningCount)
    {
        if (comparison.Status == "different" && comparison.PagesDifferent == 0)
            html.Append("<p class=\"attention\">入力のページ数が異なります。</p>");
        if (!comparison.DifferenceCountComplete)
            html.Append("<p class=\"attention\">未比較ページまたは比較上限あり。件数は検出分のみ。</p>");
        else if (comparison.AggregatedDifferenceCountComplete == false)
            html.Append("<p class=\"attention\">集約件数は対象範囲のみ。</p>");
        var count = comparison.AggregatedDifferenceCount is int aggregate
            ? $"集約後 {aggregate} 箇所（ページ別内訳 {comparison.DifferenceCount} 箇所）"
            : !comparison.DifferenceCountComplete && comparison.DifferenceCount == 0 ? "箇所数は未集計" : $"{comparison.DifferenceCount} 箇所";
        var structure = comparison.StructuralChangeCount > 0
            ? $"（{comparison.StructuralChangeCounts.Description} を含む）" : "";
        html.Append($"<p><strong>{count}{structure}</strong>");
        if (comparison.StructuralChangeCount > 0) html.Append($" · 内容差分 {comparison.Clusters} 件");
        html.Append("</p>");
        var warningLabel = warningCount > 0 ? $" · <span class=\"attention\">警告・補正記録 {warningCount} 件</span>" : "";
        html.Append($"<p class=\"muted\">比較 {comparison.PagesCompared} ページ · 相違 {comparison.PagesDifferent} ページ{warningLabel}</p>");
    }

    private static string E(string value) => WebUtility.HtmlEncode(value);
}
