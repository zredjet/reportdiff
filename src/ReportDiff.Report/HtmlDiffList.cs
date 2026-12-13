using static ReportDiff.Report.ReportPresentation;

namespace ReportDiff.Report;

public static partial class HtmlReportWriter
{
    private static readonly Lazy<string> DiffStyles = new(() => ReadResource("DiffStyles.css"));

    private static void DiffHeader(TextWriter writer, string a, string b, IEnumerable<string> notes)
    {
        var names = InputNames(a, b);
        writer.Write($"""
            <!doctype html><html lang="ja"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src 'self' file:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <title>{DiffList.Title} — ReportDiff</title><style>{DiffStyles.Value}</style></head>
            <body><main><header><h1>{DiffList.Title}</h1>
            <p class="names"><bdi>{H(names.A)}</bdi>　→　<bdi>{H(names.B)}</bdi></p></header>
            """);
        foreach (var note in notes) writer.Write($"<p>{H(note)}</p>");
    }

    private static void WriteDiffList(TextWriter writer, ReportDocument report)
    {
        DiffHeader(writer, report.Inputs.A.Path, report.Inputs.B.Path, DiffList.Notes(report));
        foreach (var section in DiffList.Sections(report))
        {
            var heading = H(section.Heading);
            if (section.Rows.Length == 0)
            {
                writer.Write($"<p>{heading}</p>");
                continue;
            }
            writer.Write($"""
                <table aria-label="{heading}"><colgroup><col class="label"><col><col></colgroup>
                <thead><tr><th colspan="3">{heading}</th></tr>
                <tr><th scope="col">{section.Label}</th><th scope="col" class="before">{DiffList.Before}</th>
                <th scope="col" class="after">{DiffList.After}</th></tr></thead><tbody>
                """);
            foreach (var row in section.Rows)
            {
                var label = H(row.Label).Replace("（推定）", "<small>（推定）</small>", StringComparison.Ordinal);
                writer.Write($"<tr><th scope=\"row\"><span>{H(row.Number)}</span>{label}</th>");
                Cell(row.Images?.Before, row.TextA, "変更前", row.Emphasis?.Before);
                Cell(row.Images?.After, row.TextB, "変更後", row.Emphasis?.After);
                writer.Write("</tr>");
            }
            writer.Write("</tbody></table>");
        }
        writer.Write("</main></body></html>");

        void Cell(string? image, string? text, string side, IReadOnlyList<DiffTextRun>? caption)
        {
            if (image is null)
            {
                writer.Write(string.IsNullOrEmpty(text) ? "<td>—</td>" : $"<td class=\"body\">{H(text)}</td>");
                return;
            }
            ValidateImagePath(image);
            writer.Write($"<td><a href=\"{image}\"><img src=\"{image}\" alt=\"{side}\"></a>");
            if (caption is not null)
            {
                writer.Write("<bdi class=\"caption\">");
                foreach (var run in caption)
                    writer.Write(run.Changed ? $"<mark>{H(run.Text)}</mark>" : H(run.Text));
                writer.Write("</bdi>");
            }
            writer.Write("</td>");
        }
    }

    internal static void WriteDiffList(TextWriter writer, DirectoryReportDocument report)
    {
        DiffHeader(writer, report.Inputs.A, report.Inputs.B, DiffList.Notes(report));
        var open = false;
        foreach (var file in DiffList.Files(report))
        {
            if (!open)
            {
                writer.Write("<table class=\"files\"><thead><tr><th>ファイル</th><th>差分</th></tr></thead><tbody>");
                open = true;
            }
            var name = H(file.RelativePath);
            if (file.Html is { } link)
            {
                DirectoryReportWriter.ValidateLink(link);
                name = $"<a href=\"{link}\">{name}</a>";
            }
            writer.Write($"<tr><th scope=\"row\">{name}</th><td>{DiffList.FileResult(file)}</td></tr>");
        }
        if (open) writer.Write("</tbody></table>");
        writer.Write("</main></body></html>");
    }
}
