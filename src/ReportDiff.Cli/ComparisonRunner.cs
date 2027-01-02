using System.Runtime.Versioning;
using ReportDiff.Core;
using ReportDiff.Pdf;
using ReportDiff.Report;

namespace ReportDiff.Cli;

internal static class ComparisonRunner
{
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macOS")]
    public static ReportDocument Compare(CompareCommand command, AppSettings settings, string output, ConsoleProgress? progress = null,
        Action<string, AnchoredContentPlan, string>? anchoredStage = null)
    {
        using var session = ComparisonSession.Create(command, settings, progress);
        if (session.TrySaveAnchored(command, output, progress, anchoredStage) is { } anchoredReport)
            return anchoredReport;

        var writer = new ReportWriter(output, session.Inputs, settings.ToReportConfiguration(), command.SaveAllPages)
            { SaveDiffCrops = command.DiffOnly, GroupRepeats = command.GroupRepeats, HighlightText = command.HighlightText };
        var index = 0;
        foreach (var page in session.Plan.Pages)
        {
            progress?.Page(++index, session.Plan.Pages.Count, page.PageNumber, command.Pages is not null);
            if (page.CanCompare)
                ComparePairedPage(session, writer, command, settings, page.PageNumber);
            else
                CompareUnpairedPage(session, writer, page);

            if (page.HasA) writer.AddFontWarnings(page.PageNumber, "A", session.InputA.InspectFonts(page.PageNumber));
            if (page.HasB) writer.AddFontWarnings(page.PageNumber, "B", session.InputB.InspectFonts(page.PageNumber));
        }

        progress?.Report();
        session.VerifyInputsUnchangedIfFlowActive();
        var report = writer.Complete(session.CompleteFlow());
        WriteReports(command, output, report);
        progress?.EndLine();
        return report;
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macOS")]
    private static void ComparePairedPage(ComparisonSession session, ReportWriter writer, CompareCommand command,
        AppSettings settings, int pageNumber)
    {
        var a = session.InputA;
        var b = session.InputB;
        var flow = session.Flow;

        using var imageA = a.ReadPage(pageNumber);
        using var imageB = b.ReadPage(pageNumber);
        flow?.VerifyAndSave(writer, pageNumber, PageSpace.A, imageA.Pixels);
        flow?.VerifyAndSave(writer, pageNumber, PageSpace.B, imageB.Pixels);
        using var normalized = PageNormalizer.Normalize(imageA.Pixels, imageB.Pixels);
        var parameters = settings.ForPage(pageNumber, session.Dpi);
        var alignment = flow is not null && !normalized.SizeMismatch && flow.TryGetAlignment(pageNumber, out var flowAlignment)
            ? flowAlignment
            : GlobalAligner.Estimate(normalized.A, normalized.B, parameters, settings.Align, normalized.SizeMismatch);
        var appliedShift = alignment.Status == "applied" ? alignment.EstimatedShiftPx : null;
        var map = PageMap.Global(normalized.OriginalSizeA, normalized.OriginalSizeB, normalized.A.Size(), appliedShift);
        using var correctedB = appliedShift is null ? null : map.Render(normalized.B, PageSpace.B);

        RowTextResult? wordsA = null, wordsB = null;
        using var carry = flow?.Applied == true
            ? (flow.TakeComparison(pageNumber) ?? flow.Plan!.Compare(pageNumber, normalized.A, correctedB ?? normalized.B))
            : null;
        if (carry is not null)
            (wordsA, wordsB) = (a.ReadRowWords(pageNumber, map, PageSpace.A), b.ReadRowWords(pageNumber, map, PageSpace.B));
        using var rows = carry is not null ? null : RowComparer.Compare(normalized.A, correctedB ?? normalized.B, parameters, settings.Rows,
            () => (wordsA = a.ReadRowWords(pageNumber, map, PageSpace.A), wordsB = b.ReadRowWords(pageNumber, map, PageSpace.B)),
            pdfPair: session.IsPdfPair, originalSizesEqual: !normalized.SizeMismatch,
            minLineOverlap: settings.Text.MinLineOverlap, globalMap: map, precomputedBaseline: flow?.TakeBaseline(pageNumber));

        var surface = carry is not null ? flow!.Plan!.Pages.Single(p => p.Number == pageNumber).Built!.Surface : rows!.Surface;
        var projection = carry?.Display ?? rows?.Display;
        var comparison = projection?.Comparison ?? rows!.Comparison;
        using var displayA = surface?.DisplayMap.Render(normalized.A, PageSpace.A);
        using var displayB = surface?.DisplayMap.Render(correctedB ?? normalized.B, PageSpace.B);
        var textA = surface is { } surfaceA
            ? RowTextAnnotations.Create(wordsA!, surfaceA.DisplayMap, PageSpace.A, session.Dpi, comparison.Clusters, parameters.Exclude, settings.Text)
            : a.Annotate(pageNumber, map, PageSpace.A, comparison.Clusters, parameters.Exclude, command.HighlightText);
        var textB = surface is { } surfaceB
            ? RowTextAnnotations.Create(wordsB!, surfaceB.DisplayMap, PageSpace.B, session.Dpi, comparison.Clusters, parameters.Exclude, settings.Text)
            : b.Annotate(pageNumber, map, PageSpace.B, comparison.Clusters, parameters.Exclude, command.HighlightText);

        PageTextAnnotations? structureA = null, structureB = null;
        if (projection is { } display)
        {
            var structures = display.StructuralChanges.Select(s => new DifferenceCluster(s.Id, s.DisplayBounds, 0)).ToArray();
            structureA = RowTextAnnotations.Create(wordsA!, surface!.DisplayMap, PageSpace.A, session.Dpi, structures, parameters.Exclude, settings.Text);
            structureB = RowTextAnnotations.Create(wordsB!, surface!.DisplayMap, PageSpace.B, session.Dpi, structures, parameters.Exclude, settings.Text);
        }

        var reportPage = writer.AddComparedPage(pageNumber, normalized, comparison, session.Dpi, textA, textB, alignment, correctedB,
            new(rows, displayA, displayB, structureA, structureB, carry, carry is null ? null : surface, flow?.Adoptions.GetValueOrDefault(pageNumber)));
        flow?.Record(reportPage, carry);
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macOS")]
    private static void CompareUnpairedPage(ComparisonSession session, ReportWriter writer, PagePair page)
    {
        using var image = (page.HasA ? session.InputA : session.InputB).ReadPage(page.PageNumber);
        session.Flow?.VerifyAndSave(writer, page.PageNumber, page.HasA ? PageSpace.A : PageSpace.B, image.Pixels);
        var reportPage = writer.AddUnpairedPage(page.PageNumber, image.Pixels);
        session.Flow?.Record(reportPage);
    }

    internal static void WriteReports(CompareCommand command, string output, ReportDocument report)
    {
        if (!command.NoHtml) HtmlReportWriter.Write(output, report, command.DiffOnly);
        if (command.Pdf is { } orientation) PdfReportWriter.Write(output, report, orientation, command.DiffOnly);
    }
}
