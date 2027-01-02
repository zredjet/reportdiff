namespace ReportDiff.Core;

public sealed record TextAnnotationWarning(string Code, string Message);

public sealed record PageTextAnnotations(IReadOnlyDictionary<int, string> TextByCluster,
    IReadOnlyList<TextAnnotationWarning> Warnings)
{
    public IReadOnlySet<int>? SuppressedHighlights { get; init; }
}

public sealed record PdfFontWarning(string Code, string Message);
