using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using OpenCvSharp;
using ReportDiff.Core;
using ReportDiff.Pdf;

namespace ReportDiff.Report;

/// <summary>画像をページごとに保存し、Complete で result.json を確定する。入力 Mat は所有しない。</summary>
public sealed partial class ReportWriter
{
    private readonly string outputDirectory;
    private readonly ReportInputs inputs;
    private readonly ReportConfiguration config;
    private readonly bool saveAllPages;
    private readonly DateTimeOffset generatedAt;
    private readonly PageImageExecution imageExecution;
    private readonly List<ReportPage> pages = [];
    private readonly List<ReportWarning> warnings = [];
    private bool completed;
    private bool faulted;

    public ReportWriter(string outputDirectory, ReportInputs inputs, ReportConfiguration config,
        bool saveAllPages = false, DateTimeOffset? generatedAt = null)
        : this(outputDirectory, inputs, config, saveAllPages, generatedAt, new()) { }

    internal ReportWriter(string outputDirectory, ReportInputs inputs, ReportConfiguration config,
        bool saveAllPages, DateTimeOffset? generatedAt, PageImageExecution imageExecution)
    {
        if (inputs.A.Pages < 1 || inputs.B.Pages < 1) throw new ArgumentException("入力のページ数は 1 以上にしてください。");
        if (!double.IsFinite(config.Report.CropMarginMm) || config.Report.CropMarginMm < 0)
            throw new ArgumentException("切り出し余白は 0 以上の有限の mm 値にしてください。");
        if (!double.IsFinite(config.Report.SnippetMarginMm) || config.Report.SnippetMarginMm is < 0 or > 20)
            throw new ArgumentException("除外 YAML の余白は 0〜20 の有限の mm 値にしてください。");
        this.outputDirectory = Path.GetFullPath(outputDirectory);
        this.inputs = inputs;
        this.config = config with { Exclude = Array.AsReadOnly(config.Exclude.ToArray()),
            Regions = config.Regions is null ? null : Array.AsReadOnly(config.Regions.ToArray()) };
        this.saveAllPages = saveAllPages;
        this.generatedAt = generatedAt ?? DateTimeOffset.Now;
        this.imageExecution = imageExecution;
        ExecuteWrite(() =>
        {
            if (Directory.Exists(this.outputDirectory) && Directory.EnumerateFileSystemEntries(this.outputDirectory).Any())
                throw new ReportWriteException("出力先は空のディレクトリを指定してください。");
            Directory.CreateDirectory(this.outputDirectory);
        });
        if (inputs.A.Pages != inputs.B.Pages)
            warnings.Add(new("PAGE_COUNT_MISMATCH", $"ページ数が異なります（A: {inputs.A.Pages}、B: {inputs.B.Pages}）。片側だけのページも相違として扱います。"));
        if (inputs.A.Type != inputs.B.Type)
            warnings.Add(new("MIXED_INPUT_TYPES", $"入力形式が異なります（A: {inputs.A.Type}、B: {inputs.B.Type}）。"));
    }

    public ReportPage AddComparedPage(int page, NormalizedPagePair images, PageComparison comparison, int dpi,
        PageTextAnnotations? textA = null, PageTextAnnotations? textB = null, AlignmentResult? alignment = null, Mat? correctedB = null,
        RowReportContext? rows = null)
    {
        CheckPage(page);
        if (page > Math.Min(inputs.A.Pages, inputs.B.Pages)) throw new ArgumentException("両方の入力にあるページを指定してください。");
        if (dpi is < 72 or > 1200) throw new ArgumentException("DPI は 72〜1200 にしてください。");
        ValidateImage(images.A); ValidateImage(images.B);
        alignment ??= AlignmentResult.Disabled;
        var shift = alignment.Status == "applied" ? alignment.EstimatedShiftPx : null;
        if ((shift is not null) != (correctedB is not null) || (alignment.Status == "applied" && shift is null))
            throw new ArgumentException("補正画像と適用した補正量を一緒に指定してください。");
        var rowApplied = rows?.Display is not null;
        if (rowApplied != (rows?.DisplayA is not null && rows.DisplayB is not null)
            || rowApplied && !ReferenceEquals(comparison, rows!.Display!.Comparison))
            throw new ArgumentException("採用した行整列の表示結果とA/B画像を一緒に指定してください。");
        var comparisonA = rows?.DisplayA ?? images.A;
        var comparisonB = rows?.DisplayB ?? correctedB ?? images.B;
        ValidateImage(comparisonA); ValidateImage(comparisonB);
        var size = comparisonA.Size();
        if (images.B.Size() != images.A.Size() || correctedB is not null && correctedB.Size() != images.A.Size()
            || comparisonB.Size() != size || comparison.RawMask.Size() != size || comparison.LabelMask.Size() != size
            || (comparison.RemovalMask is { } removal && (removal.Size() != size || removal.Type() != MatType.CV_8UC1))
            || comparison.RawMask.Type() != MatType.CV_8UC1 || comparison.LabelMask.Type() != MatType.CV_8UC1)
            throw new ArgumentException("画像と差分マスクのサイズ・画素形式が一致していません。");
        if (comparison.Status is not ("same" or "different" or "too_different")) throw new ArgumentException("比較結果の状態が不正です。");
        if (comparison.Clusters.Select(c => c.Id).Distinct().Count() != comparison.Clusters.Count
            || comparison.Clusters.Any(c => c.Id < 1 || c.Bounds.X < 0 || c.Bounds.Y < 0 || c.Bounds.Width < 1 || c.Bounds.Height < 1
                || (long)c.Bounds.X + c.Bounds.Width > size.Width || (long)c.Bounds.Y + c.Bounds.Height > size.Height))
            throw new ArgumentException("クラスタの番号・矩形が不正です。");

        PageImages paths = new(null, null, null);
        RawEvidence? rawEvidence = null;
        var clusters = new List<ReportCluster>();
        ExecuteWrite(() =>
        {
            if (comparison.Status != "same" || saveAllPages || shift is not null || comparison.Regional is not null || rowApplied)
            {
                var prefix = "pages/" + PageStem(page);
                paths = new(prefix + "_a.png", prefix + "_b.png", prefix + "_overlay.png");
                PageImageWriteSchedule.Create(size.Width, size.Height, imageExecution).Run(side =>
                    WritePng(side == 0 ? paths.A! : paths.B!, side == 0 ? comparisonA : comparisonB));
                if (shift is not null)
                {
                    paths = paths with { BOriginal = prefix + "_b_original.png" };
                    WritePng(paths.BOriginal, images.B);
                }
                if (rowApplied)
                {
                    paths = paths with { ContentA = prefix + "_content_a.png", ContentB = prefix + "_content_b.png" };
                    WritePng(paths.ContentA, rows!.ContentA!); WritePng(paths.ContentB, rows.ContentB!);
                }
                using var overlay = rowApplied ? ReportImages.RowOverlay(comparisonB, rows!.Display!, dpi)
                    : ReportImages.Overlay(comparisonB, comparison, config.Exclude.Concat((config.Regions ?? []).Where(r => r.Mode == "exclude")
                    .Select(r => new ReportExclusion(r.Page, r.X, r.Y, r.W, r.H, r.Name)))
                    .Where(e => e.Page is null || e.Page == page), dpi);
                WritePng(paths.Overlay!, overlay);
            }
            if (config.Report.RawOverlay)
                rawEvidence = WriteRawEvidence(page, images.A, images.B, images.OriginalSizeA, images.OriginalSizeB,
                    dpi, rowApplied ? null : paths.A, rowApplied ? paths.BOriginal : shift is null ? paths.B : paths.BOriginal);
            // エンコード済みの判定画像をその場で照合用に記録し、出力ファイルを読み直さない。
            using var digest = SaveDiffCrops && GroupRepeats && Math.Min(inputs.A.Pages, inputs.B.Pages) > 1
                && comparison.Clusters.Count > 0 && comparison.Status == "different" && !images.SizeMismatch
                && !comparison.Warnings.Contains("CLUSTER_LIMIT") && !rowApplied && shift is null
                ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            foreach (var cluster in comparison.Clusters)
            {
                var bounds = cluster.Bounds;
                var crop = ReportImages.CropBounds(bounds, size, config.Report.CropMarginMm, dpi);
                var prefix = "crops/" + PageStem(page) + "_c" + cluster.Id.ToString("D3", CultureInfo.InvariantCulture);
                var crops = new ClusterCrops(prefix + "_a.png", prefix + "_b.png", prefix + "_diff.png");
                using var a = new Mat(comparisonA, crop);
                using var b = new Mat(comparisonB, crop);
                using var diff = ReportImages.DifferenceCrop(comparisonB, comparison.RawMask, crop, comparison.RemovalMask);
                WritePng(crops.A, a, digest); WritePng(crops.B, b, digest); WritePng(crops.Diff, diff, digest);
                var mm = PageMap.CanvasMillimeters(bounds, dpi);
                var before = textA?.TextByCluster.GetValueOrDefault(cluster.Id);
                var after = textB?.TextByCluster.GetValueOrDefault(cluster.Id);
                var showText = SaveDiffCrops && HighlightText && !rowApplied && !images.SizeMismatch
                    && inputs.A.Type == "pdf" && inputs.B.Type == "pdf" && cluster.Kind == "changed"
                    && textA?.SuppressedHighlights?.Contains(cluster.Id) != true
                    && textB?.SuppressedHighlights?.Contains(cluster.Id) != true;
                clusters.Add(ReportRows.Project(new(cluster.Id, new(bounds.X, bounds.Y, bounds.Width, bounds.Height),
                    new(mm.X, mm.Y, mm.W, mm.H),
                    cluster.Pixels, cluster.FillRatio, cluster.Kind,
                    cluster.ShiftPx is { } movement ? new PixelShift(movement.Dx, movement.Dy) : null,
                    before, after, crops)
                    {
                        RelatedClusterIds = Array.AsReadOnly(cluster.RelatedClusterIds.ToArray()),
                        Emphasis = showText ? DiffEmphasis.Create(before, after) : null,
                        RepeatHash = digest is null ? null : Convert.ToHexString(digest.GetHashAndReset())
                    }, cluster, dpi));
            }
        });
        var rowAlignment = ReportRows.Create(rows, config, inputs, images, dpi);
        var counts = StructureCounts.From(rowAlignment.StructuralChanges);
        var result = new ReportPage(page, comparison.Status, new(size.Width, size.Height), images.SizeMismatch,
            comparison.RawPixels, comparison.NoiseDropped, comparison.AbsorbedGroups, comparison.MaxShiftPx,
            paths, Array.AsReadOnly(clusters.ToArray()))
            { Alignment = alignment, GlobalShiftPx = shift is null ? null : new(shift.Dx, shift.Dy), RawEvidence = rawEvidence,
                Regions = PageRegions.Create(config.Regions, page, dpi, new(size.Width, size.Height), comparison.Regional),
                RowAlignment = rowAlignment, StructuralChangeCount = counts.Total, StructuralChangeCounts = counts,
                DifferenceCountComplete = comparison.Status != "too_different" && !comparison.Warnings.Contains("CLUSTER_LIMIT") };
        if (SaveDiffCrops) result = WithDiffCrops(result, comparisonA, comparisonB, dpi);
        pages.Add(result);
        if (rowApplied)
            warnings.Add(new("ROW_ALIGNMENT_APPLIED", $"{page} ページ: 行整列を採用しました（追加 B→A の縦ずれ: {string.Join("、", rowAlignment.Segments.Where(s => s.AdditionalDyPx is not null).Select(s => s.AdditionalDyPx).Distinct())} px）。構造変化 {counts.Total} 件を相違に含めています。"));
        else if (rows?.Alignment.Suspected == true)
            warnings.Add(new("ROW_SHIFT_SUSPECTED", $"{page} ページ: 行ずれの手がかりがありますが、安全条件を満たさないため行整列を見送りました（{rowAlignment.Reason}）。"));
        if (shift is not null)
            warnings.Add(new("GLOBAL_SHIFT_APPLIED", $"{page} ページ: B 全体を A に合わせて補正しました（B→A: 横 {shift.Dx}px、縦 {shift.Dy}px。右・下が正）。補正前 B も保存しています。"));
        foreach (var (side, annotations) in new[] { ("A", textA), ("B", textB), ("A・構造変化", rows?.StructuralTextA), ("B・構造変化", rows?.StructuralTextB) })
            if (annotations is not null)
                foreach (var warning in annotations.Warnings)
                    warnings.Add(new(warning.Code, $"{side}・{page} ページ: {warning.Message}"));
        if (images.SizeMismatch)
            warnings.Add(new("SIZE_MISMATCH", $"{page} ページ: サイズが異なります（A: {images.OriginalSizeA.Width}×{images.OriginalSizeA.Height}px、B: {images.OriginalSizeB.Width}×{images.OriginalSizeB.Height}px）。右と下を白で埋めました。"));
        foreach (var code in comparison.Warnings)
        {
            var message = code switch
            {
                "TOO_DIFFERENT" => "差分の割合が上限を超えたため、クラスタ化を省略しました。",
                "CLUSTER_LIMIT" => "クラスタ数が上限を超えたため、画素数の多いクラスタだけを残しました。",
                _ => $"比較処理の警告: {code}"
            };
            warnings.Add(new(code, $"{page} ページ: {message}"));
        }
        return result;
    }

    public ReportPage AddUnpairedPage(int page, Mat image)
    {
        CheckPage(page);
        ValidateImage(image);
        if (page <= Math.Min(inputs.A.Pages, inputs.B.Pages)) throw new ArgumentException("片方だけにあるページを指定してください。");
        var onlyA = page <= inputs.A.Pages;
        var path = "pages/" + PageStem(page) + (onlyA ? "_a.png" : "_b.png");
        RawEvidence? rawEvidence = null;
        ExecuteWrite(() =>
        {
            WritePng(path, image);
            if (config.Report.RawOverlay)
            {
                using var white = new Mat(image.Size(), MatType.CV_8UC3, Scalar.All(255));
                var dpi = (onlyA ? inputs.A.Type : inputs.B.Type) == "pdf" ? config.Dpi : config.ImageDpi;
                rawEvidence = WriteRawEvidence(page, onlyA ? image : white, onlyA ? white : image,
                    onlyA ? image.Size() : null, onlyA ? null : image.Size(), dpi,
                    onlyA ? path : null, onlyA ? null : path);
            }
        });
        var result = new ReportPage(page, onlyA ? "only_in_a" : "only_in_b", new(image.Width, image.Height),
            false, 0, 0, 0, 0, new(onlyA ? path : null, onlyA ? null : path, null), [])
            { Alignment = config.Align.Enabled ? AlignmentResult.Skipped("unpaired_page") : AlignmentResult.Disabled,
                RawEvidence = rawEvidence, RowAlignment = ReportRowAlignment.Skipped(config.Rows.Enabled ? "not_compared" : "disabled",
                    inputs.A.Type == "pdf" && inputs.B.Type == "pdf" ? "pdf_text" : null, config.Rows.Enabled),
                Regions = PageRegions.Create(config.Regions, page,
                    (onlyA ? inputs.A.Type : inputs.B.Type) == "pdf" ? config.Dpi : config.ImageDpi, new(image.Width, image.Height), null) };
        pages.Add(result);
        return result;
    }

    private RawEvidence WriteRawEvidence(int page, Mat a, Mat b, Size? originalA, Size? originalB,
        int dpi, string? pathA, string? pathB)
    {
        var prefix = "pages/" + PageStem(page) + "_raw";
        var sourceA = Source(a, originalA, pathA, prefix + "_a.png");
        var sourceB = Source(b, originalB, pathB, prefix + "_b.png");
        var overlayPath = prefix + "_overlay.png";
        using var overlay = RawOverlay.Create(a, b, config.Report.RawOverlayCommonColor);
        WritePng(overlayPath, overlay);
        return new(RawOverlay.Method, "original_top_left", dpi, new(a.Width, a.Height), sourceA, sourceB, overlayPath)
            { CommonColor = config.Report.RawOverlayCommonColor };

        RawEvidenceSource Source(Mat image, Size? original, string? sharedPath, string newPath)
        {
            if (sharedPath is null) WritePng(newPath, image);
            return new(original is null, original is { } size ? new(size.Width, size.Height) : null,
                original is { } source ? new(image.Width - source.Width, image.Height - source.Height) : null,
                sharedPath ?? newPath);
        }
    }

    public string AddFlowBand(int link, bool source, Mat original, PageFlowBand band)
    {
        CheckWritable(); ValidateImage(original);
        if (link < 1 || band.Bottom > original.Height) throw new ArgumentException("送り帯の参照が元画像内にありません。");
        var path = $"pages/flow_l{link:D3}_{(source ? "source" : "target")}.png";
        ExecuteWrite(() =>
        {
            using var crop = new Mat(original, new Rect(0, band.Top, original.Width, band.Height)); WritePng(path, crop);
        });
        return path;
    }

    public void AddFontWarnings(int page, string side, IReadOnlyList<PdfFontWarning> fontWarnings)
    {
        CheckWritable();
        if (side is not ("A" or "B") || page < 1 || page > (side == "A" ? inputs.A.Pages : inputs.B.Pages)
            || !pages.Any(p => p.Page == page))
            throw new ArgumentException("出力済みのページと存在する入力 A/B を指定してください。");
        foreach (var warning in fontWarnings)
            warnings.Add(new(warning.Code, $"{side}・{page} ページ: {warning.Message}"));
    }

    public ReportDocument Complete(ReportPageFlow? pageFlow = null)
    {
        CheckWritable();
        if (pages.Count == 0) throw new ReportWriteException("結果に出力するページがありません。");
        var sorted = pages.OrderBy(p => p.Page).ToArray();
        var different = sorted.Count(p => p.Status != "same");
        var summary = new ReportSummary(different > 0 || inputs.A.Pages != inputs.B.Pages ? "different" : "same",
            sorted.Count(p => p.Status is not ("only_in_a" or "only_in_b")), different,
            sorted.Sum(p => p.Clusters.Count), sorted.Sum(p => p.AbsorbedGroups))
        {
            StructuralChangeCount = sorted.Sum(p => p.StructuralChangeCount),
            StructuralChangeCounts = new(sorted.Sum(p => p.StructuralChangeCounts.Inserted), sorted.Sum(p => p.StructuralChangeCounts.Deleted),
                sorted.Sum(p => p.StructuralChangeCounts.BlockMoved)),
            DifferenceCountComplete = sorted.All(p => p.DifferenceCountComplete),
            AggregatedDifferenceCount = pageFlow?.Aggregation.AggregatedDifferenceCount,
            AggregatedDifferenceCountComplete = pageFlow?.Aggregation.AggregatedDifferenceCountComplete
        };
        if (pageFlow is not null && (pageFlow.Aggregation.DifferenceCount != summary.DifferenceCount
            || pageFlow.Aggregation.AggregatedDifferenceCount is not int aggregate || aggregate < 0 || aggregate > summary.DifferenceCount
            || pageFlow.Aggregation.AggregatedDifferenceCountComplete == true && !summary.DifferenceCountComplete))
            throw new ReportWriteException("送り集約の件数・網羅性がページ別の比較結果と一致しません。");
        var result = new ReportDocument(1, ReportTool.Current, generatedAt, inputs, config, summary,
            Array.AsReadOnly(warnings.ToArray()), Array.AsReadOnly(sorted))
        {
            PageFlow = pageFlow,
            Groups = GroupRepeats && SaveDiffCrops ? DiffGroups.Create(sorted) : null
        };
        ExecuteWrite(() =>
        {
            using var stream = new FileStream(Path.Combine(outputDirectory, "result.json"), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(stream, result, ReportJson.Options);
        });
        completed = true;
        return result;
    }

    private void WritePng(string relativePath, Mat image, IncrementalHash? digest = null)
    {
        if (!Cv2.ImEncode(".png", image, out var bytes)) throw new ReportWriteException("PNG 画像を作成できません。");
        digest?.AppendData(bytes);
        var path = Path.Combine(outputDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        stream.Write(bytes);
    }

    private static string PageStem(int page) => "p" + page.ToString("D3", CultureInfo.InvariantCulture);
    private void CheckPage(int page)
    {
        CheckWritable();
        if (page < 1 || page > Math.Max(inputs.A.Pages, inputs.B.Pages)) throw new ArgumentException("出力するページ番号が範囲外です。");
        if (pages.Any(p => p.Page == page)) throw new ArgumentException("同じページは 2 回出力できません。");
    }
    private void CheckWritable()
    {
        if (completed || faulted) throw new ReportWriteException("この出力処理は完了または失敗しているため、続行できません。");
    }
    private static void ValidateImage(Mat image)
    {
        if (image.IsDisposed || image.Empty() || image.Type() != MatType.CV_8UC3)
            throw new ArgumentException("出力には空でない BGR 8bit 画像を指定してください。");
    }
    private void ExecuteWrite(Action write)
    {
        try { write(); }
        catch (Exception ex)
        {
            faulted = true;
            if (ex is IOException or UnauthorizedAccessException or OpenCVException or JsonException)
                throw new ReportWriteException("結果ファイルを書き込めません。出力先と空き容量を確認してください。", ex);
            throw;
        }
    }
}

public sealed class ReportWriteException(string message, Exception? inner = null) : Exception(message, inner);
