using System.Security.Cryptography;
using OpenCvSharp;
using ReportDiff.Core;

namespace ReportDiff.Report;

public sealed partial class ReportWriter
{
    /// <summary>差分一覧に必要な行の画像だけを、比較画像の解放前に追加保存する。</summary>
    public bool SaveDiffCrops { get; init; }
    public bool GroupRepeats { get; init; }
    public bool HighlightText { get; init; }

    private ReportPage WithDiffCrops(ReportPage page, Mat a, Mat b, int dpi)
    {
        if (page.DifferenceCount == 0) return page;
        var prefix = "crops/" + PageStem(page.Page);
        var margin = (int)Math.Min(a.Width, Math.Ceiling(Units.MmToPixels(config.Report.CropMarginMm, dpi)));
        var clusters = page.Clusters.ToArray();
        var changes = page.RowAlignment.StructuralChanges.ToArray();
        var allowContext = margin > 0 && clusters.Length <= 40 && config.Exclude.Count == 0 &&
            config.Regions is not { Count: > 0 } && page.ContentDisplay is null && changes.Length == 0;
        ExecuteWrite(() =>
        {
            for (var i = 0; i < clusters.Length; i++)
            {
                var c = clusters[i];
                var box = c.BboxPx;
                var crop = ReportImages.CropBounds(new(box.X, box.Y, box.W, box.H), a.Size(), config.Report.CropMarginMm, dpi);
                // 追加・削除は推定。反対側に罫線や文字があれば、その画像も必ず残す。
                if (c.Kind == "added" && Nonwhite(a, crop) == 0)
                    clusters[i] = c with { Preview = new(null, c.Crops.B) };
                else if (c.Kind == "removed" && Nonwhite(b, crop) == 0)
                    clusters[i] = c with { Preview = new(c.Crops.A, null) };
                else if (c.Kind == "changed" && allowContext &&
                    crop.Height <= Units.MmToPixels(15, dpi) && crop.Width < a.Width &&
                    !clusters.Any(other => other.Id != c.Id && other.BboxPx.Y < crop.Bottom && other.BboxPx.Y + other.BboxPx.H > crop.Top))
                {
                    // 例えば日付の末尾だけの変化でも、同じ行の項目名・単位まで収まるなら一緒に見せる。
                    if (LineCrop(a, b, crop, margin, dpi) is { } area)
                    {
                        var stem = $"{prefix}_c{c.Id:D3}_line";
                        // 広げた範囲の項目名や単位が違うときは、同じ数字の変更でもまとめない。
                        using var digest = c.RepeatHash is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        clusters[i] = c with
                        {
                            Preview = new(Save(a, area, stem + "_a", digest), Save(b, area, stem + "_b", digest),
                                CropOffsetX: crop.Left - area.Left),
                            RepeatHash = digest is null ? null : c.RepeatHash + Convert.ToHexString(digest.GetHashAndReset())
                        };
                    }
                }
            }
            for (var i = 0; i < changes.Length; i++)
            {
                var s = changes[i];
                if (s.Excluded) continue;
                // 横長の明細行を縮小すると印刷時に文字が潰れる。本文がそろう時は折り返して載せる。
                if (s.BboxMm.W > 110 && (s.Kind == "inserted" || !string.IsNullOrWhiteSpace(s.TextA))
                    && (s.Kind == "deleted" || !string.IsNullOrWhiteSpace(s.TextB))) continue;
                var box = s.BboxPx;
                var area = new Rect(box.X, box.Y, box.W, box.H);
                var stem = $"{prefix}_s{s.Id:D3}";
                changes[i] = s with { Preview = new(
                    s.Kind == "inserted" ? null : Save(a, area, stem + "_a"),
                    s.Kind == "deleted" ? null : Save(b, area, stem + "_b")) };
            }
        });
        return page with { Clusters = Array.AsReadOnly(clusters),
            RowAlignment = page.RowAlignment with { StructuralChanges = Array.AsReadOnly(changes) } };

        string Save(Mat source, Rect area, string stem, IncrementalHash? digest = null)
        {
            using var image = new Mat(source, area);
            WritePng(stem + ".png", image, digest);
            return stem + ".png";
        }
    }

    // A4 縦の片側にほぼ等倍で入る範囲を優先。長い明細では差分付近の連続した部分だけを抽出する。
    private static Rect? LineCrop(Mat a, Mat b, Rect crop, int margin, int dpi)
    {
        var width = Units.RoundPixels(76, dpi);
        if (crop.Width >= width) return null;
        var band = new Rect(0, crop.Y, a.Width, crop.Height);
        var ink = Rect.Union(Ink(a, band), Ink(b, band));
        if (ink.Width > width)
        {
            var start = Math.Clamp(crop.X + (crop.Width - width) / 2, 0, a.Width - width);
            band = new Rect(start, crop.Y, width, crop.Height);
            ink = Rect.Union(Ink(a, band), Ink(b, band));
            if (ink.Left == 0 || ink.Right == width) return null;
        }
        if (ink.Width == 0) return null;
        var left = Math.Min(crop.Left, Math.Max(band.Left, band.Left + ink.Left - margin));
        var right = Math.Max(crop.Right, Math.Min(band.Right, band.Left + ink.Right + margin));
        return right - left > crop.Width ? new Rect(left, crop.Y, right - left, crop.Height) : null;
    }

    // 表示用の横幅を決める処理。比較マスクや保存済みの切り出し範囲は変えない。
    private static Rect Ink(Mat source, Rect band)
    {
        using var roi = new Mat(source, band);
        using var mask = new Mat();
        Cv2.InRange(roi, Scalar.All(240), Scalar.White, mask);
        Cv2.BitwiseNot(mask, mask);
        return Cv2.BoundingRect(mask);
    }
}
