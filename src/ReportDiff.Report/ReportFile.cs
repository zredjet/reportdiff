namespace ReportDiff.Report;

internal static class ReportFile
{
    // 後続ページの検証・保存に失敗した場合は途中のファイルを公開しない。
    internal static void WriteNew(string directory, string name, Action<Stream> write)
    {
        var temporary = Path.Combine(directory, Path.GetRandomFileName());
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (stream) write(stream);
            File.Move(temporary, Path.Combine(directory, name), overwrite: false);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
