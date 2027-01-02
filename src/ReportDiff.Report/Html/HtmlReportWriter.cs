using System.Globalization;
using System.Net;
using System.Text;
using static ReportDiff.Report.ReportPresentation;

namespace ReportDiff.Report;

/// <summary>Complete 済みの結果と同じディレクトリへ、オフライン用 HTML を追加する。</summary>
public static partial class HtmlReportWriter
{
    private static readonly string Styles = ReadResource("ReportStyles.css");
    private static readonly string Interactions = ReadResource("ReportInteractions.js");

    private static void AppendReport(StringBuilder html, ReportDocument report, StreamWriter writer)
    {
        var summary = report.Summary;
        var incomplete = !summary.DifferenceCountComplete || summary.AggregatedDifferenceCountComplete == false;
        var pdf = report.Inputs.A.Type == "pdf" || report.Inputs.B.Type == "pdf";
        var count = summary.AggregatedDifferenceCount ?? summary.DifferenceCount;
        var countLabel = summary.AggregatedDifferenceCount.HasValue ? "相違箇所（集約後）" : "相違箇所";
        html.Append($$"""
            <!doctype html>
            <html lang="ja">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src 'self' file:; style-src 'unsafe-inline'; script-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <title>比較結果 — ReportDiff</title>
            <style>{{Styles}}</style>
            </head>
            <body>
            <a class="skip-link" href="#pages">ページ別の結果へ</a>
            <main>
            <header>
            <h1>帳票の比較結果 <span class="status {{(summary.Status == "same" ? "same" : "different")}}">{{Status(summary.Status)}}</span></h1>
            <span class="muted">{{H(report.GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture))}} · {{H(report.Tool.Name)}} {{H(report.Tool.Version)}}</span>
            </header>
            <section aria-label="要約" class="card overview">
            <div class="inputs">
            {{Input("A · 基準", report.Inputs.A)}}
            {{Input("B · 比較", report.Inputs.B)}}
            </div>
            <dl class="metrics summary-metrics">
            {{Metric(countLabel, !summary.DifferenceCountComplete && count == 0 ? "未集計" : N(count))}}
            {{Metric("相違のあるページ", summary.PagesDifferent)}}
            {{Metric("比較したページ", summary.PagesCompared)}}
            {{Metric("位置ずれを吸収した数", summary.AbsorbedGroups)}}
            </dl>
            """);
        if (summary.AggregatedDifferenceCount.HasValue || summary.StructuralChangeCount > 0)
        {
            html.Append($"<p class=\"breakdown\">ページ別内訳 {summary.DifferenceCount} 箇所（内容 {summary.Clusters}、行の構造変化 {summary.StructuralChangeCount}）");
            if (report.PageFlow is { } flow)
                html.Append(flow.Status != "applied" ? " · ページ送りの採用見送り" :
                    flow.Aggregation.Status == "grouped" ? " · ページ送りを原因ごとに集約" : " · ページ送りの原因集約は見送り");
            html.Append("</p>");
        }
        if (report.Pages.Count < Math.Max(report.Inputs.A.Pages, report.Inputs.B.Pages))
            html.Append($"<p class=\"notice\">選択ページのみを対象にしています（元のページ番号 {PageRanges(report.Pages)}）。</p>");
        if (incomplete)
        {
            var cause = report.Pages.Any(p => p.Status is "only_in_a" or "only_in_b")
                ? "片側だけのページは相違に含め、内容は未比較です。"
                : !summary.DifferenceCountComplete ? "比較上限に達したページがあります。" : "集約の対象は選択範囲のみです。";
            html.Append($"<p class=\"notice\"><strong>件数は一部です。</strong> {cause} この件数だけでは相違を網羅できません。</p>");
        }
        if (report.Config.RegionAudit is not null)
            html.Append("<p class=\"notice\">領域設定と除外を無効にした監査比較です。</p>");
        else if (report.Config.Exclude.Count > 0 || report.Config.Regions is { Count: > 0 })
        {
            var regions = report.Config.Regions;
            var exclusions = report.Config.Exclude.Count + (regions?.Count(r => r.Mode == "exclude") ?? 0);
            html.Append($"<p class=\"breakdown\">除外領域 {exclusions} 件 · 比較条件を指定した領域 {regions?.Count(r => r.Mode != "exclude") ?? 0} 件</p>");
        }
        html.Append("</section>");
        // 補正の適用記録は各ページに明記し、要確認の警告とは分ける。
        var records = report.Warnings.ToLookup(w => w.Code is "ROW_ALIGNMENT_APPLIED" or "GLOBAL_SHIFT_APPLIED");
        var warnings = records[false];
        var warningCount = warnings.Count();
        if (warningCount > 0)
        {
            html.Append($"<section class=\"warnings\" aria-labelledby=\"warnings-title\"><h2 id=\"warnings-title\">警告 {warningCount} 件</h2><ul>");
            foreach (var (message, details) in WarningGroups(warnings))
            {
                html.Append($"<li>{H(message)} <code>{H(details[0].Code)}</code>");
                if (details.Length > 1 || message != details[0].Message)
                {
                    html.Append("<details><summary>対象と詳細</summary><ul>");
                    foreach (var warning in details) html.Append($"<li>{H(warning.Message)}</li>");
                    html.Append("</ul></details>");
                }
                html.Append("</li>");
            }
            html.Append("</ul></section>");
        }
        if (report.PageFlow is not null)
        {
            html.Append("<details class=\"card supporting\"><summary>ページ送りと文書集約の根拠</summary>");
            AppendPageFlow(html, report);
            AppendAnchoredAudit(html, report);
            html.Append("</details>");
        }
        html.Append("<section id=\"pages\" aria-label=\"ページ別の結果\">");
        if (summary.Clusters > 0)
        {
            html.Append("<p class=\"legend\">差分画像の緑は A だけのインク、赤は B だけ・両方のインクやその他の差分です。");
            if (pdf) html.Append("画像下の文字は元 PDF の補足情報です。");
            html.Append("</p>");
        }
        var pageDpi = report.Inputs.A.Type == "pdf" ? report.Config.Dpi : report.Config.ImageDpi;
        // 要確認のページを先に並べ、それぞれの中では元のページ順を保つ。
        foreach (var page in report.Pages.OrderBy(p => p.Status == "same"))
        {
            AppendPage(html, page, report, pageDpi, pdf);
            writer.Write(html);
            html.Clear();
        }
        html.Append("</section><details class=\"card guide\"><summary>判定の見方・次回の除外方法</summary>");
        html.Append("<p>重ね描きの赤は差分・輪郭・番号、黄色は除外領域です。画像を選ぶと原寸で開きます。</p><p>分類はインクの有無から推定します。背景・塗りや判定が明確でない差は「変更」とします。位置を変えると内容が一致し、対応が一意な場合は「移動（推定）」とします。移動の向きは A→B です。移動も相違として数えます。</p>");
        html.Append("<p>PDF テキストは元の文字情報です。画像の文字認識結果ではなく、不可視の文字や変更前後で共通の部分を含むことがあります。画像と併せて確認してください。</p>");
        if (report.Config.Align.Enabled)
            html.Append("<p>全体補正は B→A、クラスタの移動は補正後に残った A→B の移動です。補正前 B はページ画像から確認できます。</p>");
        html.Append("<p>各行の「除外 YAML」を設定の <code>exclude:</code> の下に半角スペース 2 個分下げて貼り付け、再比較してください。対象は指定ページの A／補正後 B の座標です。行整列時は各断片を元の A 座標に戻します。</p></details>");
        if (warningCount < report.Warnings.Count)
        {
            html.Append($"<details class=\"card adjustments\"><summary>適用した補正・行整列の記録（{report.Warnings.Count - warningCount} 件）</summary><ul>");
            foreach (var warning in records[true])
                html.Append($"<li>{H(warning.Message)} <code>{H(warning.Code)}</code></li>");
            html.Append("</ul></details>");
        }
        AppendSettings(html, report.Config);
        html.Append("</main>");
    }

    private static string Input(string label, ReportInput input) => $"""
        <div><h2>{label}</h2><span class="input-path">{H(input.Path)}</span><span class="muted">{H(input.Type.ToUpperInvariant())} · {input.Pages} ページ</span></div>
        """;

    private static void AppendSettings(StringBuilder html, ReportConfiguration config)
    {
        html.Append("<details class=\"card settings\"><summary>使った設定・除外領域</summary><dl class=\"settings-grid\">");
        html.Append(Metric("PDF の描画解像度", $"{config.Dpi} dpi"));
        html.Append(Metric("画像の換算解像度", $"{config.ImageDpi} dpi"));
        html.Append(Metric("位置ずれの許容幅", $"{N(config.Diff.MaxShiftMm)} mm"));
        html.Append(Metric("色の差のしきい値", config.Diff.ColorThreshold));
        html.Append(Metric("コントラスト比例の許容係数", N(config.Diff.EdgeTolerance)));
        html.Append(Metric("インクの局所背景半径", $"{N(config.Ink.BackgroundRadiusMm)} mm"));
        html.Append(Metric("インクの明度差のしきい値", N(config.Ink.ContrastThreshold)));
        html.Append(Metric("クラスタの結合距離・横", $"{N(config.Cluster.MergeXMm)} mm"));
        html.Append(Metric("クラスタの結合距離・縦", $"{N(config.Cluster.MergeYMm)} mm"));
        html.Append(Metric("クラスタの最小画素数", config.Cluster.MinPixels));
        html.Append(Metric("ページのクラスタ数上限", config.Cluster.MaxClustersPerPage));
        html.Append(Metric("差分の割合の上限", N(config.Cluster.MaxDiffRatio)));
        html.Append(Metric("クラスタの読み順の帯幅", $"{N(config.Cluster.ReadingBandMm)} mm"));
        html.Append(Metric("移動の探索距離（各軸）", $"{N(config.Move.SearchMm)} mm"));
        html.Append(Metric("移動の一致度の下限", N(config.Move.MinScore)));
        html.Append(Metric("移動候補の次点との差", N(config.Move.MinScoreGap)));
        html.Append(Metric("移動テンプレートの余白", $"{N(config.Move.TemplateMarginMm)} mm"));
        html.Append(Metric("全体補正", config.Align.Enabled ? "有効" : "無効"));
        html.Append(Metric("全体補正の探索距離（各軸）", $"{N(config.Align.MaxShiftMm)} mm"));
        html.Append(Metric("全体補正の一致度の下限", N(config.Align.MinScore)));
        html.Append(Metric("全体補正の次点との差", N(config.Align.MinScoreGap)));
        html.Append(Metric("全体補正の改善量の下限", N(config.Align.MinImprovement)));
        html.Append(Metric("全体補正の粗い格子の長辺上限", $"{config.Align.CoarseMaxSideSamples} 要素"));
        html.Append(Metric("全体補正の復元段階の探索半径", $"{config.Align.RefineRadiusSamples} 要素"));
        html.Append(Metric("全体補正の支持区画数の下限", config.Align.MinSupportCells));
        html.Append(Metric("全体補正の支持行数の下限", config.Align.MinSupportRows));
        html.Append(Metric("全体補正の支持列数の下限", config.Align.MinSupportColumns));
        html.Append(Metric("全体補正の区画内の黒換算面積", $"{N(config.Align.MinInkAreaMm2)} mm²"));
        html.Append(Metric("PDF 注釈の文字要素数上限（ページ・片側）", config.Text.MaxLettersPerPage));
        html.Append(Metric("PDF 注釈の単語数上限（ページ・片側）", config.Text.MaxWordsPerPage));
        html.Append(Metric("PDF 注釈の本文上限（クラスタ・片側）", $"{config.Text.MaxRunesPerCluster} Unicode 文字"));
        html.Append(Metric("PDF 注釈の行の重なり率の下限", N(config.Text.MinLineOverlap)));
        html.Append(Metric("切り出し画像の余白", $"{N(config.Report.CropMarginMm)} mm"));
        html.Append(Metric("除外 YAML の余白", $"{N(config.Report.SnippetMarginMm)} mm"));
        html.Append(Metric("確認用オーバーレイ（補正前）", config.Report.RawOverlay ? "有効" : "無効"));
        html.Append(Metric("確認用オーバーレイの共通色", config.Report.RawOverlayCommonColor));
        html.Append("</dl><h3>除外領域</h3>");
        if (config.Exclude.Count == 0) html.Append("<p>除外領域はありません。</p>");
        else
        {
            html.Append("<div class=\"table-scroll\" role=\"region\" aria-label=\"除外領域の一覧\" tabindex=\"0\"><table><caption>左上を原点とする位置と大きさ（mm）</caption><thead><tr><th scope=\"col\">ページ</th><th scope=\"col\">X</th><th scope=\"col\">Y</th><th scope=\"col\">幅</th><th scope=\"col\">高さ</th><th scope=\"col\">メモ</th></tr></thead><tbody>");
            foreach (var exclusion in config.Exclude)
                html.Append($"<tr><td>{(exclusion.Page is null ? "すべて" : N(exclusion.Page.Value))}</td><td>{N(exclusion.X)}</td><td>{N(exclusion.Y)}</td><td>{N(exclusion.W)}</td><td>{N(exclusion.H)}</td><td>{H(exclusion.Note)}</td></tr>");
            html.Append("</tbody></table></div>");
        }
        AppendRegionSettings(html, config);
        AppendRowSettings(html, config);
        html.Append("</details>");
    }

    private static void AppendPage(StringBuilder html, ReportPage page, ReportDocument report, int dpi, bool pdf)
    {
        var snippetMarginMm = report.Config.Report.SnippetMarginMm;
        var same = page.Status == "same";
        var unpaired = page.Status is "only_in_a" or "only_in_b";
        var needsImage = unpaired || !page.DifferenceCountComplete || page.Status == "too_different";
        var count = page.Status switch
        {
            "only_in_a" or "only_in_b" => "内容未比較",
            "too_different" => "箇所の抽出を省略",
            "same" => "",
            _ when !page.DifferenceCountComplete => $"一部のみ表示 · {page.DifferenceCount} 箇所",
            _ => $"{page.DifferenceCount} 箇所"
        };
        html.Append($"<details class=\"card page\" id=\"page-{page.Page}\"{(same ? "" : " open")}><summary><span>{page.Page} ページ</span> <span class=\"status {(same ? "same" : "different")}\">{Status(page.Status)}</span> {count}");
        if (page.GlobalShiftPx is { } applied) html.Append($"<span class=\"adjusted\"> · 全体補正あり（B→A {Direction(applied.Dx, applied.Dy)}）</span>");
        if (page.RowAlignment.Status == "applied") html.Append("<span class=\"adjusted\"> · 行整列あり</span>");
        if (page.Regions is { SuppressedPixels: > 0 } regions) html.Append($"<span class=\"suppressed\"> · 領域で抑制 {regions.SuppressedPixels} 画素</span>");
        if (page.Regions is { ExcludedPixels: > 0 } excluded) html.Append($"<span class=\"suppressed\"> · 領域で除外 {excluded.ExcludedPixels} 画素</span>");
        if (page.ContentDisplay is { ReferenceCount: > 0 } display) html.Append($" · 別ページの参照 {display.ReferenceCount} 件（加算なし）");
        html.Append("</summary>");
        if (page.SizeMismatch) html.Append("<p class=\"notice\">画像サイズが異なるため、右と下を白で埋めて比較しました。</p>");
        AppendRows(html, page);
        AppendClusters(html, page, dpi, snippetMarginMm, pdf);
        AppendAnchoredPage(html, page, report, dpi, snippetMarginMm);
        var imageTitle = page.ContentDisplay is null ? "ページ画像" : $"物理ページ {page.Page} · D 判定表示／O 元画像";
        if (page.Images.A is not null || page.Images.B is not null || page.Images.Overlay is not null || page.Images.BOriginal is not null)
        {
            html.Append($"<details class=\"page-view\"{(needsImage ? " open" : "")}><summary>{imageTitle}{(unpaired ? "" : " · A / B / 重ね描き")}</summary>");
            AppendViewer(html, page);
            html.Append("</details>");
        }
        else html.Append("<p class=\"muted\">相違のないページの画像は保存されていません。</p>");
        if (needsImage && (page.Images.Overlay ?? page.Images.A ?? page.Images.B) is { } path)
        {
            // 画面で別画像へ切り替えた後も、未比較・省略のページは判定時の画像を印刷する。
            html.Append($"<img class=\"print-evidence\" src=\"{path}\" alt=\"{page.Page} ページ・{(unpaired ? "片側の画像" : "判定の重ね描き")}\">");
        }
        if (page.RawEvidence is { } evidence)
        {
            html.Append("<details class=\"raw-view\"><summary>確認用オーバーレイ（補正前）</summary>");
            AppendRawEvidence(html, page.Page, evidence);
            html.Append("</details>");
        }
        html.Append("<details class=\"diagnostics\"><summary>比較の詳細");
        if (page.Regions is not null) html.Append("・領域設定の影響");
        html.Append("</summary>");
        html.Append("<dl class=\"metrics page-metrics\">");
        html.Append(Metric("画像サイズ", $"{page.SizePx.W} × {page.SizePx.H} px"));
        html.Append(Metric("生の差分の画素数", page.RawPixels));
        html.Append(Metric("除外したノイズの数", page.NoiseDropped));
        html.Append(Metric("位置ずれを吸収した数", page.AbsorbedGroups));
        html.Append(Metric("吸収に使った最大ずれ", $"{page.MaxShiftPx} px"));
        html.Append("</dl>");
        AppendAlignment(html, page);
        AppendRowDiagnostics(html, page);
        AppendPageRegions(html, page);
        html.Append("</details></details>");
    }

    private static void AppendClusters(StringBuilder html, ReportPage page, int dpi, double snippetMarginMm, bool pdf)
    {
        if (page.Clusters.Count > 0)
        {
            html.Append($"""
                <div class="table-scroll" role="region" aria-label="{page.Page} ページの相違箇所" tabindex="0">
                <table class="clusters"><caption class="{(page.StructuralChangeCount > 0 ? "" : "sr-only")}">内容の差分 {page.Clusters.Count} 件</caption>
                <thead><tr><th scope="col"><span class="print-label">P{page.Page}　</span>番号・分類</th><th scope="col">左上・寸法（mm）</th><th scope="col">画素数</th><th scope="col">A · 基準</th><th scope="col">B · 比較</th><th scope="col">差分</th></tr></thead><tbody>
                """);
            foreach (var cluster in page.Clusters)
            {
                var box = cluster.BboxMm;
                html.Append($"<tr id=\"page-{page.Page}-cluster-{cluster.Id}\"><th scope=\"row\">{(cluster.ContentRef is null ? cluster.Id.ToString() : $"内容差分 P{page.Page}-C{cluster.Id}（{page.Page}ページで計上）")}<br><span class=\"kind\">{H(Kind(cluster.Kind))}</span>{Movement(page, cluster)}</th><td class=\"bounds\">X {Mm(box.X)} · Y {Mm(box.Y)}<br>幅 {Mm(box.W)} × 高さ {Mm(box.H)}");
                var snippetId = $"exclusion-{page.Page}-{cluster.Id}";
                html.Append($"<details class=\"exclusion-snippet\"><summary>除外 YAML</summary><label for=\"{snippetId}\">{page.Page} ページ・相違 {cluster.Id}</label><textarea id=\"{snippetId}\" readonly rows=\"4\" spellcheck=\"false\" aria-label=\"{page.Page} ページ・相違 {cluster.Id}の除外 YAML\">{H(ExclusionSnippet.Create(page, cluster, dpi, snippetMarginMm))}</textarea><button type=\"button\" class=\"select-yaml\" hidden>YAML を選択</button></details></td><td>{cluster.Pixels}</td>");
                AppendCrop(html, cluster.Crops.A, $"{page.Page} ページ・相違 {cluster.Id}・A の切り出し", pdf, cluster.TextA);
                AppendCrop(html, cluster.Crops.B, $"{page.Page} ページ・相違 {cluster.Id}・B の切り出し", pdf, cluster.TextB);
                AppendCrop(html, cluster.Crops.Diff, $"{page.Page} ページ・相違 {cluster.Id}・差分の切り出し");
                html.Append("</tr>");
            }
            html.Append("</tbody></table></div>");
        }
        else if (page.RowAlignment.Status != "applied" || page.Status == "too_different") html.Append($"<p class=\"muted\">{page.Status switch
        {
            "too_different" => "差分の割合が上限を超えたため、相違箇所のクラスタ化を省略しました。",
            "only_in_a" or "only_in_b" => "対応するページがないため、画素の比較と相違箇所の切り出しは行っていません。",
            _ => "相違箇所はありません。"
        }}</p>");
    }

    private static void AppendViewer(StringBuilder html, ReportPage page)
    {
        var views = new List<(string Label, string? Path)> { ("A · 基準", page.Images.A),
            (page.GlobalShiftPx is null ? "B · 比較" : "B · 補正後", page.Images.B) };
        if (page.Images.BOriginal is not null) views.Add(("B · 補正前", page.Images.BOriginal));
        views.Add(("重ね描き", page.Images.Overlay));
        foreach (var view in views) if (view.Path is not null) ValidateImagePath(view.Path);
        var initial = views.Last(v => v.Path is not null);
        html.Append("<noscript><p class=\"image-links\">");
        foreach (var view in views.Where(v => v.Path is not null)) html.Append($"<a href=\"{view.Path}\">{view.Label}</a>　");
        html.Append("</p></noscript>");
        html.Append($"<figure class=\"viewer\"><figcaption class=\"viewer-toolbar\"><div class=\"image-switch\" role=\"group\" aria-label=\"{page.Page} ページの表示画像\" hidden>");
        foreach (var view in views)
        {
            var alt = $"{page.Page} ページ・{view.Label}";
            html.Append($"<button type=\"button\" aria-pressed=\"{(view.Path == initial.Path ? "true" : "false")}\" data-src=\"{view.Path}\" data-label=\"{H(alt)}\"{(view.Path is null ? " disabled" : "")}>{view.Label}</button>");
        }
        html.Append($"</div><span class=\"viewer-label\" aria-live=\"polite\">{page.Page} ページ・{initial.Label}</span></figcaption><a class=\"page-image-link\" href=\"{initial.Path}\"><img class=\"page-image\" src=\"{initial.Path}\" alt=\"{page.Page} ページ・{initial.Label}\" loading=\"lazy\" width=\"{page.SizePx.W}\" height=\"{page.SizePx.H}\"></a></figure>");
    }

    private static void AppendRawEvidence(StringBuilder html, int page, RawEvidence evidence)
    {
        var views = new[] { (Label: "確認用オーバーレイ（補正前）", Path: evidence.Overlay),
            (Label: evidence.A.Missing ? "元 A（欠落・白）" : "元 A（補正前）", Path: evidence.A.Image),
            (Label: evidence.B.Missing ? "元 B（欠落・白）" : "元 B（補正前）", Path: evidence.B.Image) };
        foreach (var view in views) ValidateImagePath(view.Path);
        html.Append("<section class=\"raw-evidence\"><h3>確認用オーバーレイ（補正前）</h3><p class=\"muted\">判定から独立した元画像の重ね合わせです。左上を合わせ、右・下だけ白で埋めています。位置補正・除外・差分判定は反映しません。判定表示や相違箇所の座標と異なる場合があります。</p>");
        html.Append($"<p class=\"raw-legend\"><span class=\"raw-a\">赤：A のみ</span> · <span class=\"raw-b\">青：B のみ</span> · <span><span aria-hidden=\"true\" style=\"display:inline-block;width:.8em;height:.8em;border:1px solid #888;background:{evidence.CommonColor}\"></span> 共通：{evidence.CommonColor}</span></p><p class=\"muted\">濃淡をグレーに変換して重ねています。同じグレー値になる色相の違いは見えません。色は元 A/B で確認してください。</p>");
        html.Append($"<p class=\"muted\">{evidence.Dpi} dpi · 白埋め後 {evidence.CanvasSizePx.W} × {evidence.CanvasSizePx.H} px<br>{Source("A", evidence.A)}<br>{Source("B", evidence.B)}</p>");
        var initial = views[0];
        html.Append($"<figure class=\"viewer\"><figcaption class=\"viewer-toolbar\"><div class=\"image-switch\" role=\"group\" aria-label=\"{page} ページの確認用画像\" hidden>");
        foreach (var view in views)
            html.Append($"<button type=\"button\" aria-pressed=\"{(view == initial ? "true" : "false")}\" data-src=\"{view.Path}\" data-label=\"{page} ページ・{view.Label}\">{view.Label}</button>");
        html.Append($"</div><span class=\"viewer-label\" aria-live=\"polite\">{page} ページ・{initial.Label}</span></figcaption><a class=\"page-image-link\" href=\"{initial.Path}\"><img class=\"page-image\" src=\"{initial.Path}\" alt=\"{page} ページ・{initial.Label}\" loading=\"lazy\" width=\"{evidence.CanvasSizePx.W}\" height=\"{evidence.CanvasSizePx.H}\"></a></figure><nav class=\"raw-links\" aria-label=\"{page} ページの確認用 PNG\">");
        foreach (var view in views) html.Append($"<a href=\"{view.Path}\">{view.Label} PNG</a>");
        html.Append("</nav></section>");

        static string Source(string side, RawEvidenceSource source) => source.Missing ? $"{side}：ページ欠落（白で表示）"
            : $"{side} 元サイズ {source.OriginalSizePx!.W} × {source.OriginalSizePx.H} px · 白埋め 右 {source.PaddingPx!.Right} / 下 {source.PaddingPx.Bottom} px";
    }

    private static void AppendCrop(StringBuilder html, string path, string alt, bool annotate = false, string? text = null)
    {
        ValidateImagePath(path);
        html.Append($"<td><a href=\"{path}\"><img class=\"crop\" src=\"{path}\" alt=\"{H(alt)}\" loading=\"lazy\"></a>");
        if (annotate)
        {
            var display = text switch { null => "テキスト注釈なし", "" => "該当テキストなし", _ => text };
            html.Append($"<div class=\"pdf-text\"><div class=\"text-value\" tabindex=\"0\" role=\"region\" aria-label=\"{H(alt)}の PDF テキスト\">{H(display)}</div></div>");
        }
        html.Append("</td>");
    }

    private static void AppendAlignment(StringBuilder html, ReportPage page)
    {
        var alignment = page.Alignment;
        if (alignment.Status == "disabled") return;
        var reason = alignment.Reason switch
        {
            "applied" => "全体補正を適用しました。",
            "size_mismatch" => "元のページサイズが異なるため、全体補正は行っていません。",
            "unpaired_page" => "対応するページがないため、全体補正は行っていません。",
            "zero_range" => "探索距離が整数 px 未満のため、全体補正は行っていません。",
            "insufficient_area" => "評価できる領域が不足するため、全体補正は行っていません。",
            "insufficient_information" => "画像の情報が不足するため、全体補正は行っていません。",
            "no_shift" => "全体補正が必要なずれは推定されませんでした。",
            "low_score" => "補正候補の一致度が不足するため、全体補正は行っていません。",
            "low_improvement" => "補正による改善が不足するため、全体補正は行っていません。",
            "ambiguous" => "補正候補が曖昧なため、全体補正は行っていません。",
            "insufficient_support" => "複数箇所の一致を確認できないため、全体補正は行っていません。",
            "edge_content" => "ページ端の内容が切れるため、全体補正は行っていません。",
            _ => "全体補正は行っていません。"
        };
        html.Append($"<section class=\"alignment\" aria-label=\"{page.Page} ページの全体補正\"><h3>全体補正</h3><p class=\"notice\">{reason}</p><dl class=\"settings-grid\">");
        html.Append(Metric("適用した補正（B→A）", page.GlobalShiftPx is { } applied ? Direction(applied.Dx, applied.Dy) : "なし"));
        html.Append(Metric("推定候補（B→A）", alignment.EstimatedShiftPx is { } estimated ? Direction(estimated.Dx, estimated.Dy) : "未計算"));
        html.Append(Metric("補正前の一致度", ScoreValue(alignment.ScoreBefore)));
        html.Append(Metric("候補で補正した場合の一致度", ScoreValue(alignment.ScoreAfter)));
        html.Append(Metric("元解像度の次点との差", ScoreValue(alignment.ScoreGap)));
        html.Append(Metric("縮小画像の別ピークとの差", ScoreValue(alignment.CoarseScoreGap)));
        html.Append(Metric("補正を支持する区画数", alignment.SupportCells?.ToString(CultureInfo.InvariantCulture) ?? "未計算"));
        html.Append("</dl></section>");
    }

    private static string ScoreValue(double? value) => value?.ToString("F4", CultureInfo.InvariantCulture) ?? "未計算";
    private static string Direction(int dx, int dy) => $"{(dx < 0 ? "左" : "右")} {Math.Abs((long)dx)} px、{(dy < 0 ? "上" : "下")} {Math.Abs((long)dy)} px";

    private static string Movement(ReportPage page, ReportCluster cluster)
    {
        if (cluster.Kind != "moved" || cluster.ShiftPx is not { } shift) return "";
        var directions = new List<string>();
        if (shift.Dx != 0) directions.Add($"{(shift.Dx > 0 ? "右" : "左")} {Math.Abs((long)shift.Dx)} px");
        if (shift.Dy != 0) directions.Add($"{(shift.Dy > 0 ? "下" : "上")} {Math.Abs((long)shift.Dy)} px");
        var html = new StringBuilder($"<span class=\"movement\">{string.Join("、", directions)}</span>");
        var related = cluster.RelatedClusterIds.Where(id => id != cluster.Id && page.Clusters.Any(c => c.Id == id)).Distinct().Order().ToArray();
        if (related.Length > 0)
        {
            html.Append("<span class=\"movement\">関連：");
            html.Append(string.Join("、", related.Select(id => $"<a href=\"#page-{page.Page}-cluster-{id}\">{id}</a>")));
            html.Append("</span>");
        }
        return html.ToString();
    }

    private static string Metric(string label, object value) => $"<div><dt>{label}</dt><dd>{H(Convert.ToString(value, CultureInfo.InvariantCulture)!)}</dd></div>";
    private static string N(double value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Mm(double value) => value.ToString("F2", CultureInfo.InvariantCulture);
    private static string H(string value) => WebUtility.HtmlEncode(value).Replace("/", "&#47;", StringComparison.Ordinal);
    private static string ReadResource(string name)
    {
        using var stream = typeof(HtmlReportWriter).Assembly.GetManifestResourceStream("ReportDiff.Report." + name)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
