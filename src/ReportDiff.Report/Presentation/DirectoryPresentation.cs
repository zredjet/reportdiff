namespace ReportDiff.Report;

/// <summary>フォルダ比較レポートの HTML と PDF で共有する並び順・別表記の判定。</summary>
internal static class DirectoryPresentation
{
    /// <summary>確認が必要な項目（相違・片側・エラー・警告あり）を先に示し、各グループ内で元の順序を維持する。</summary>
    internal static IEnumerable<DirectoryFileResult> OrderedFiles(DirectoryReportDocument report) =>
        report.Files.OrderBy(f => f.Status == "same" && f.WarningCount == 0);

    internal static string? AlternatePathA(DirectoryFileResult file) =>
        file.RelativePathA is { } a && a != file.RelativePath ? a : null;

    internal static string? AlternatePathB(DirectoryFileResult file) =>
        file.RelativePathB is { } b && b != file.RelativePath ? b : null;
}
