using OpenCvSharp;
using ReportDiff.Core;
using Xunit;

namespace ReportDiff.Tests;

internal static class MovementTestHelper
{
    internal static void AssertDetectionUnchanged(Mat a, Mat b, ComparisonParameters p, PageComparison result, bool kinds = false)
    {
        using var baseline = PageComparer.Compare(a, b, p with { Move = p.Move with { SearchMm = 0 } });
        Assert.Equal(baseline.Status, result.Status);
        Assert.Equal(baseline.RawPixels, result.RawPixels);
        Assert.Equal(baseline.NoiseDropped, result.NoiseDropped);
        Assert.Equal(baseline.AbsorbedGroups, result.AbsorbedGroups);
        Assert.Equal(baseline.MaxShiftPx, result.MaxShiftPx);
        Assert.Equal(baseline.Warnings, result.Warnings);
        Assert.Equal(baseline.Clusters.Select(c => (c.Id, c.Bounds, c.Pixels)), result.Clusters.Select(c => (c.Id, c.Bounds, c.Pixels)));
        if (kinds) Assert.Equal(baseline.Clusters.Select(c => c.Kind), result.Clusters.Select(c => c.Kind));
        Assert.Equal(0, Cv2.Norm(baseline.RawMask, result.RawMask, NormTypes.INF));
        Assert.Equal(0, Cv2.Norm(baseline.LabelMask, result.LabelMask, NormTypes.INF));
        Assert.Equal(baseline.RemovalMask is null, result.RemovalMask is null);
        if (baseline.RemovalMask is not null) Assert.Equal(0, Cv2.Norm(baseline.RemovalMask, result.RemovalMask!, NormTypes.INF));
    }

    internal static void Draw(Mat image, Point origin, Scalar? color = null)
    {
        var ink = color ?? Scalar.All(0);
        Cv2.Rectangle(image, new Rect(origin.X, origin.Y, 6, 22), ink, -1);
        Cv2.Rectangle(image, new Rect(origin.X, origin.Y + 16, 18, 6), ink, -1);
        Cv2.Rectangle(image, new Rect(origin.X + 12, origin.Y, 6, 5), ink, -1);
    }
}
