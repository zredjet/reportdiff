using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ReportDiff.Core;
using ReportDiff.Pdf;

namespace ReportDiff.Report;

public sealed record ReportDocument(int SchemaVersion, ReportTool Tool, DateTimeOffset GeneratedAt,
    ReportInputs Inputs, ReportConfiguration Config, ReportSummary Summary,
    IReadOnlyList<ReportWarning> Warnings, IReadOnlyList<ReportPage> Pages)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ReportPageFlow? PageFlow { get; init; }
    [JsonIgnore] internal DiffGroups? Groups { get; init; }
}
public sealed record ReportTool(string Name, string Version)
{
    public static ReportTool Current { get; } = new("reportdiff", "0.1.6");
}
public sealed record ReportInputs(ReportInput A, ReportInput B);
public sealed record ReportInput(string Path, string Type, int Pages, string Sha256)
{
    public static ReportInput FromFile(string path, InputFormat format, int pages)
    {
        if (format == InputFormat.Unknown || !Enum.IsDefined(format) || pages < 1)
            throw new ArgumentException("入力形式とページ数を確認してください。");
        using var stream = File.OpenRead(path);
        return new(path, format.ToString().ToLowerInvariant(), pages, Convert.ToHexStringLower(SHA256.HashData(stream)));
    }
}
public sealed record ReportSummary(string Status, int PagesCompared, int PagesDifferent, int Clusters, int AbsorbedGroups)
{
    public int? AggregatedDifferenceCount { get; init; }
    public bool? AggregatedDifferenceCountComplete { get; init; }
    public int StructuralChangeCount { get; init; }
    public StructureCounts StructuralChangeCounts { get; init; } = new(0, 0, 0);
    public int DifferenceCount => Clusters + StructuralChangeCount;
    public bool DifferenceCountComplete { get; init; } = true;
}
public sealed record ReportWarning(string Code, string Message);
public sealed record PixelSize(int W, int H);
public sealed record PixelBox(int X, int Y, int W, int H);
public sealed record MillimeterBox(double X, double Y, double W, double H);
public sealed record PixelShift(int Dx, int Dy);
public sealed record PageImages(string? A, string? B, string? Overlay)
{
    public string? BOriginal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContentA { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContentB { get; init; }
}
public sealed record ClusterCrops(string A, string B, string Diff);
public sealed record RawEvidencePadding(int Right, int Bottom);
public sealed record RawEvidenceSource(bool Missing, PixelSize? OriginalSizePx, RawEvidencePadding? PaddingPx, string Image);
public sealed record RawEvidence(string Method, string CoordinateSystem, int Dpi, PixelSize CanvasSizePx,
    RawEvidenceSource A, RawEvidenceSource B, string Overlay)
{
    // v1 の結果にはこの項目がなく、従来の共通色は黒。
    private string commonColor = "#000000";
    public string CommonColor { get => commonColor; init => commonColor = ReportColor.Normalize(value); }
}
public sealed record ReportCluster(int Id, PixelBox BboxPx, MillimeterBox BboxMm, int Pixels, double FillRatio,
    string? Kind, PixelShift? ShiftPx, string? TextA, string? TextB, ClusterCrops Crops)
{
    [JsonIgnore] internal DiffPair? Preview { get; init; }
    [JsonIgnore] internal string? RepeatHash { get; init; }
    [JsonIgnore] internal DiffEmphasis? Emphasis { get; init; }
    public IReadOnlyList<int> RelatedClusterIds { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ReportContentKey? ContentRef { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<ReportContentPart>? SourceParts { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<PixelBox>? DisplayPartsPx { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PixelBox? ContentBboxPx { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public MillimeterBox? ContentBboxMm { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? ContentFillRatio { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<ReportRowFragment>? RowParts { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ReportSourceBounds? SourceA { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ReportSourceBounds? SourceB { get; init; }
}
public sealed record ReportPage(int Page, string Status, PixelSize SizePx, bool SizeMismatch, int RawPixels,
    int NoiseDropped, int AbsorbedGroups, int MaxShiftPx, PageImages Images, IReadOnlyList<ReportCluster> Clusters)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<ReportContentReference>? ContentReferences { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ReportContentDisplay? ContentDisplay { get; init; }
    public PixelShift? GlobalShiftPx { get; init; }
    public AlignmentResult Alignment { get; init; } = AlignmentResult.Disabled;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RawEvidence? RawEvidence { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PageRegions? Regions { get; init; }
    public ReportRowAlignment RowAlignment { get; init; } = ReportRowAlignment.Disabled;
    public int StructuralChangeCount { get; init; }
    public StructureCounts StructuralChangeCounts { get; init; } = new(0, 0, 0);
    public int DifferenceCount => Clusters.Count + StructuralChangeCount;
    public bool DifferenceCountComplete { get; init; } = Status is not ("too_different" or "only_in_a" or "only_in_b");
}

// CLI への逆参照を作らず、設定の実効値を出力用の型で受け取る。
public sealed record ReportConfiguration(int Dpi, int ImageDpi, DiffOptions Diff, ClusterOptions Cluster,
    IReadOnlyList<ReportExclusion> Exclude, ReportOutputOptions Report)
{
    public InkOptions Ink { get; init; } = new();
    public MoveOptions Move { get; init; } = new();
    public AlignOptions Align { get; init; } = new();
    public RowOptions Rows { get; init; } = new();
    public TextOptions Text { get; init; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReportRegion>? Regions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RegionAudit? RegionAudit { get; init; }
}
public sealed record ReportOutputOptions(double CropMarginMm)
{
    public double SnippetMarginMm { get; init; } = 1.0;
    public bool RawOverlay { get; init; }
    private string rawOverlayCommonColor = ReportColor.DefaultCommonColor;
    public string RawOverlayCommonColor { get => rawOverlayCommonColor; init => rawOverlayCommonColor = ReportColor.Normalize(value); }
}
public sealed record ReportExclusion(
    [property: JsonConverter(typeof(ExclusionPageConverter))] int? Page,
    double X, double Y, double W, double H, string Note);

public sealed class ExclusionPageConverter : JsonConverter<int?>
{
    public override bool HandleNull => true;
    public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && reader.GetString() == "all") return null;
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var page) && page > 0) return page;
        throw new JsonException("除外領域の page は all または 1 以上の整数である必要があります。");
    }
    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteStringValue("all");
        else writer.WriteNumberValue(value.Value);
    }
}

public static class ReportJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();
    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            WriteIndented = true
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
