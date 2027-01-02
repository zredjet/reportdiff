using ReportDiff.Core;
using SkiaSharp;
using static ReportDiff.Report.ReportPresentation;

namespace ReportDiff.Report;

public enum PdfOrientation { Portrait, Landscape }

/// <summary>比較済みの結果と保存済みの画像から、持ち出し可能な A4 の確認票を作成する。</summary>
public static class PdfReportWriter
{
    public static void Write(string outputDirectory, ReportDocument report, PdfOrientation orientation, bool diffOnly = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (diffOnly)
            WritePdf(outputDirectory, "report.pdf", orientation, report.GeneratedAt, DiffList.Title,
                "", paper => DiffComparison(paper, report));
        else
            WritePdf(outputDirectory, "report.pdf", orientation, report.GeneratedAt, "帳票比較",
                Status(report.Summary.Status), paper => Comparison(paper, report));
    }

    public static void Write(string outputDirectory, DirectoryReportDocument report, PdfOrientation orientation, bool diffOnly = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (diffOnly)
            WritePdf(outputDirectory, "index.pdf", orientation, report.GeneratedAt, DiffList.Title,
                "", paper => DiffIndex(paper, report));
        else
            WritePdf(outputDirectory, "index.pdf", orientation, report.GeneratedAt, "フォルダ比較",
                FileStatus(report.Summary.Status), paper => Index(paper, report));
    }

    internal static SKTypeface? FindJapaneseTypeface()
    {
        // 英語環境の macOS では「帳」だけで探すと、かなを持たないフォントが選ばれる。
        var manager = SKFontManager.Default;
        return CheckGlyphs(manager.MatchCharacter(null, ["ja"], 'あ')) ?? CheckGlyphs(manager.MatchCharacter('帳'));

        static SKTypeface? CheckGlyphs(SKTypeface? face)
        {
            if (face is null) return null;
            using var font = new SKFont(face, 10);
            if (font.ContainsGlyphs("あ帳")) return face;
            face.Dispose();
            return null;
        }
    }

    private static void WritePdf(string output, string name, PdfOrientation orientation, DateTimeOffset when,
        string title, string status, Action<PdfPaper> draw)
    {
        if (!Enum.IsDefined(orientation)) throw new ArgumentOutOfRangeException(nameof(orientation));
        try
        {
            ReportFile.WriteNew(output, name, stream =>
            {
                using var face = FindJapaneseTypeface();
                if (face is null)
                    throw new ReportWriteException("印刷用 PDF の作成には日本語フォントが必要です。");
                WriteDocument(stream, output, orientation, when, title, status, draw, face);
            });
        }
        catch (Exception ex) when (ex is not (ReportWriteException or OutOfMemoryException))
        {
            throw new ReportWriteException($"{name} を作成できません。画像・出力先・空き容量を確認してください。", ex);
        }
    }

    internal static void WriteDocument(Stream destination, string output, PdfOrientation orientation, DateTimeOffset when,
        string title, string status, Action<PdfPaper> draw, SKTypeface face)
    {
        if (!PdfFontSubset.CanSubset(face))
        {
            Render(destination, null);
            return;
        }

        // 画像を何枚含む PDF でも、全ページ分をメモリに溜めず 1 回だけ描画する。
        using var original = new FileStream(Path.Combine(output, Path.GetRandomFileName()), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
        var glyphs = new HashSet<ushort>();
        Render(original, glyphs);
        PdfFontEmbedding.Write(original, destination, face, glyphs);

        void Render(Stream stream, HashSet<ushort>? used)
        {
            using var pdf = SKDocument.CreatePdf(stream, new SKDocumentPdfMetadata
            {
                Creator = "ReportDiff", Title = title, Creation = when.UtcDateTime, Modified = when.UtcDateTime,
                EncodingQuality = 101 // 判定用 PNG の色を JPEG 圧縮で変えない。
            }) ?? throw new ReportWriteException("印刷用 PDF を作成できません。");
            using var paper = new PdfPaper(pdf, face, orientation, output, title, status, when, used);
            draw(paper);
            paper.Finish();
            pdf.Close();
        }
    }

    private static void DiffComparison(PdfPaper paper, ReportDocument report)
    {
        paper.DiffInputs(report.Inputs.A.Path, report.Inputs.B.Path, DiffList.Notes(report));
        var dpi = report.Inputs.A.Type == "pdf" ? report.Config.Dpi : report.Config.ImageDpi;
        foreach (var section in DiffList.Sections(report))
        {
            if (section.Rows.Length == 0)
            {
                paper.Line(section.Heading, 11, bold: true);
                continue;
            }
            paper.DiffTable(section);
            foreach (var row in section.Rows)
            {
                if (row.Images is { } images) paper.DiffPictures(row.Number, row.Label, images, row.Composite, dpi, row.Emphasis);
                else paper.TextRow(row.Number + "\n" + row.Label, Body(row.TextA), Body(row.TextB));
            }
        }
    }

    private static void DiffIndex(PdfPaper paper, DirectoryReportDocument report)
    {
        paper.DiffInputs(report.Inputs.A, report.Inputs.B, DiffList.Notes(report));
        paper.TextTable("個別結果", "ファイル", "差分");
        foreach (var file in DiffList.Files(report))
            paper.TextRow(file.Comparison is null ? "—" : file.Id, file.RelativePath, DiffList.FileResult(file));
    }

    private static string Count(ReportSummary s)
    {
        var partial = !s.DifferenceCountComplete || s.AggregatedDifferenceCountComplete == false;
        var count = s.AggregatedDifferenceCount ?? s.DifferenceCount;
        if (partial && count == 0) return "未集計";
        var value = s.AggregatedDifferenceCount.HasValue ? $"集約後 {count} 箇所（ページ別 {s.DifferenceCount} 箇所）" : $"{count} 箇所";
        return partial ? value + "・一部のみ" : value;
    }

    // 切り出しで紙面が何十枚にもなる場合は、全体に対する差分の位置を優先する。
    private static bool Overview(ReportPage page) =>
        (page.Clusters.Count > 40 || page.Status == "too_different") &&
        page.Images.A is not null && page.Images.B is not null && page.RowAlignment.Status != "applied"
        && page.ContentDisplay is null && page.ContentReferences is not { Count: > 0 } && page.StructuralChangeCount == 0;

    private static void Comparison(PdfPaper paper, ReportDocument report)
    {
        var s = report.Summary;
        paper.Inputs(report.Inputs.A.Path, report.Inputs.B.Path);
        var pages = report.Pages.Count == 1 ? "対象 1 ページ" : $"対象 {report.Pages.Count} ページ中 {s.PagesDifferent} ページに相違";
        paper.Line($"相違 {Count(s)}　　{pages}", 11, bold: true);
        if (report.Pages.Count < Math.Max(report.Inputs.A.Pages, report.Inputs.B.Pages))
            paper.Line($"指定ページのみ　{PageRanges(report.Pages)}");
        if (report.Config.RegionAudit is not null) paper.Line("監査比較　領域設定と除外を無効化");
        var notes = new List<string>();
        void Note(string label, long n) { if (n > 0) notes.Add($"{label} {n}"); }
        Note("位置ずれ吸収", s.AbsorbedGroups);
        Note("除外ノイズ", report.Pages.Sum(p => (long)p.NoiseDropped));
        Note("除外領域", report.Config.Exclude.Count + (report.Config.Regions?.Count(r => r.Mode == "exclude") ?? 0));
        Note("条件指定領域", report.Config.Regions?.Count(r => r.Mode != "exclude") ?? 0);
        Note("領域内で抑制した箇所", report.Pages.Sum(p => p.Regions?.SuppressedComponents ?? 0L));
        Note("除外した行操作", report.Pages.Sum(p => p.RowAlignment.StructuralChanges.Count(c => c.Excluded)));
        Note("サイズ差の余白補完ページ", report.Pages.Count(p => p.SizeMismatch));
        Note("全体補正ページ", report.Pages.Count(p => p.GlobalShiftPx is not null));
        Note("行整列ページ", report.Pages.Count(p => p.RowAlignment.Status == "applied"));
        if (notes.Count > 0) paper.Line(string.Join("　", notes));
        var warnings = report.Warnings.Where(w => w.Code is not ("GLOBAL_SHIFT_APPLIED" or "ROW_ALIGNMENT_APPLIED"));
        foreach (var (message, _) in WarningGroups(warnings)) paper.Line("注意　" + message);
        if (report.Pages.Any(p => p.Clusters.Count > 0 && !Overview(p))) paper.Line("差分画像　緑は A のみのインク、赤はその他の差分");
        var dpi = report.Inputs.A.Type == "pdf" ? report.Config.Dpi : report.Config.ImageDpi;
        foreach (var page in report.Pages)
        {
            var label = $"P{page.Page}";
            if (Overview(page))
            {
                var count = page.Status == "too_different" ? "比較上限のため箇所数は未集計"
                    : $"相違 {page.Clusters.Count} 箇所" + (page.DifferenceCountComplete ? "" : "・一部のみ");
                paper.Overview($"{label}　{count}", page);
                continue;
            }
            if (page.Clusters.Count > 0 || page.ContentReferences?.Count > 0)
            {
                paper.ImageTable(label, page.Clusters.Count + (page.ContentReferences?.Count ?? 0));
                foreach (var c in page.Clusters)
                {
                    var xy = FormattableString.Invariant($"X {c.BboxMm.X:0.#}  Y {c.BboxMm.Y:0.#} mm");
                    paper.Crops($"C{c.Id}　{Kind(c.Kind)}", xy + Movement(c.ShiftPx, dpi), c.Crops);
                }
                foreach (var r in page.ContentReferences ?? [])
                    paper.Crops($"P{r.OwnerPage}-C{r.OwnerClusterId}", "参照・加算なし", r.Crops, check: false);
            }
            if (page.StructuralChangeCount > 0)
            {
                paper.TextTable(label + "　行の変化", "A　基準の本文", "B　比較の本文");
                foreach (var c in page.RowAlignment.StructuralChanges.Where(c => !c.Excluded))
                {
                    var position = FormattableString.Invariant($"Y {c.BboxMm.Y:0.#} mm");
                    paper.TextRow($"S{c.Id}　{StructureKind(c.Kind)}\n{position}{Movement(c.DisplacementPx, dpi)}", Body(c.TextA), Body(c.TextB));
                }
            }
            if (!page.DifferenceCountComplete || page.Status is "only_in_a" or "only_in_b" or "too_different")
            {
                var reason = page.Status switch
                {
                    "only_in_a" => "A のみ・内容未比較",
                    "only_in_b" => "B のみ・内容未比較",
                    "too_different" => "比較上限により相違箇所の抽出を省略",
                    _ => "比較上限により一部の相違のみ掲載"
                };
                paper.Evidence(label + "　" + reason, page.Images.Overlay ?? page.Images.A ?? page.Images.B);
            }
        }
    }

    private static string Movement(PixelShift? shift, int dpi)
    {
        if (shift is null) return "";
        var parts = new List<string>();
        string Distance(int px) => FormattableString.Invariant($"{Units.PixelsToMm(Math.Abs((long)px), dpi):0.##} mm");
        if (shift.Dx != 0) parts.Add((shift.Dx > 0 ? "右 " : "左 ") + Distance(shift.Dx));
        if (shift.Dy != 0) parts.Add((shift.Dy > 0 ? "下 " : "上 ") + Distance(shift.Dy));
        return parts.Count == 0 ? "" : "\n" + string.Join("　", parts);
    }

    private static string Body(string? text) => text switch { null => "本文情報なし", "" => "—", _ => text };

    private static void Index(PdfPaper paper, DirectoryReportDocument report)
    {
        var s = report.Summary;
        paper.Inputs(report.Inputs.A, report.Inputs.B);
        paper.Line($"全 {s.Total} 件　　相違なし {s.Same}　　相違あり {s.Different}　　A のみ {s.OnlyInA}　　B のみ {s.OnlyInB}　　エラー {s.Error}", 11, bold: true);
        if (report.Configuration.Cli.Pages is { } pages) paper.Line("指定ページのみ　" + pages);
        if (s.Ignored > 0) paper.Line($"対象外ファイル {s.Ignored} 件");
        foreach (var warning in report.Warnings) paper.Line("注意　" + warning.Message);
        paper.TextTable("判定", "ファイル", "結果");
        foreach (var file in report.Files.OrderBy(f => f.Status == "same" && f.WarningCount == 0))
        {
            var path = file.RelativePath;
            if (file.RelativePathA is { } a && a != path) path += "\nA　" + a;
            if (file.RelativePathB is { } b && b != path) path += "\nB　" + b;
            var result = file.Comparison is { } comparison
                ? $"{Count(comparison)}　比較 {comparison.PagesCompared} ページ"
                : file.Error?.Code switch
                {
                    null => "内容未比較",
                    "CONFIG_RULE_AMBIGUOUS" => "帳票別設定が重複",
                    _ => "比較失敗（詳細は index.json）"
                };
            if (file.WarningCount > 0) result += $"\n警告・補正記録 {file.WarningCount} 件";
            var id = file.Comparison is null ? "" : "\n" + file.Id;
            paper.TextRow(FileStatus(file.Status) + id, path, result);
        }
    }
}
