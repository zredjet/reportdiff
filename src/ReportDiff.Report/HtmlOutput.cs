using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace ReportDiff.Report;

public static partial class HtmlReportWriter
{
    private static readonly JsonSerializerOptions EmbeddedJson = CreateEmbeddedJsonOptions();

    public static void Write(string outputDirectory, ReportDocument report, bool diffOnly = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        try
        {
            ReportFile.WriteNew(outputDirectory, "report.html", stream => WriteTo(stream, report, diffOnly));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ReportWriteException("HTML を書き込めません。出力先・空き容量と report.html が既に存在しないかを確認してください。", ex);
        }
    }

    public static string Render(ReportDocument report, bool diffOnly = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        using var stream = new MemoryStream();
        WriteTo(stream, report, diffOnly);
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, checked((int)stream.Length));
    }

    private static void WriteTo(Stream stream, ReportDocument report, bool diffOnly)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        if (diffOnly)
        {
            WriteDiffList(writer, report);
            return;
        }
        var html = new StringBuilder();
        AppendReport(html, report, writer);
        writer.Write(html);
        writer.Write("<script type=\"application/json\" id=\"result\">");
        // 同じストリームへ JSON を直接書く前に、HTML のバッファを空にする。
        writer.Flush();
        JsonSerializer.Serialize(stream, report, EmbeddedJson);
        writer.Write("</script><script>");
        writer.Write(Interactions);
        writer.Write("</script></body></html>");
    }

    private static JsonSerializerOptions CreateEmbeddedJsonOptions()
    {
        // 既定の HTML 向けエスケープに加え、URL のスラッシュも従来どおり \u002F にする。
        var settings = new TextEncoderSettings(UnicodeRanges.BasicLatin);
        settings.ForbidCharacter('/');
        return new(ReportJson.Options) { Encoder = JavaScriptEncoder.Create(settings) };
    }
}
