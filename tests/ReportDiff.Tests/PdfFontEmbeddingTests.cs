using System.Runtime.Versioning;
using OpenCvSharp;
using ReportDiff.Pdf;
using ReportDiff.Report;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Tokens;
using Xunit;

namespace ReportDiff.Tests;

[SupportedOSPlatform("windows")]
[SupportedOSPlatform("macOS")]
public sealed class PdfFontEmbeddingTests
{
    [Fact]
    public void UnknownOrRestrictedEmbeddingRightsPreventSubsetting()
    {
        var table = new byte[10];
        Assert.False(PdfFontSubset.PermitsSubset(table.AsSpan(0, 9)));
        foreach (var value in new ushort[] { 0, 4, 8, 2, 0x100, 0x104, 0x208, 0x8000 })
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(8), value);
            Assert.Equal(value is 0 or 4 or 8, PdfFontSubset.PermitsSubset(table));
        }
    }

    [Fact]
    public void SubsetPreservesGlyphNumbersAndCompositeCharacters()
    {
        using var face = SKTypeface.FromFamilyName("Arial");
        Assert.True(PdfFontSubset.CanSubset(face));
        using var font = new SKFont(face, 10);
        const string text = "Café 867 — Ω";
        var glyphs = font.GetGlyphs(text);
        Assert.DoesNotContain((ushort)0, glyphs);
        var bytes = PdfFontSubset.Create(face, glyphs);
        Assert.NotNull(bytes);
        using var data = SKData.CreateCopy(bytes);
        using var reduced = SKTypeface.FromData(data);
        using var after = new SKFont(reduced, 10);
        Assert.Equal(glyphs, after.GetGlyphs(text));
        Assert.False(after.ContainsGlyphs("Z"));
    }

    [Fact]
    public void EmptyOrInvalidGlyphSetDoesNotProduceASubset()
    {
        using var face = SKTypeface.FromFamilyName("Arial");
        Assert.Null(PdfFontSubset.Create(face, []));
        Assert.Null(PdfFontSubset.Create(face, [ushort.MaxValue]));
    }

    [Fact]
    public void UnknownStructureKeepsOriginalBytes()
    {
        using var face = SKTypeface.FromFamilyName("Arial");
        using var original = new MemoryStream("%PDF-1.4\n%%EOF"u8.ToArray());
        using var result = new MemoryStream();
        PdfFontEmbedding.Write(original, result, face, [1]);
        Assert.Equal(original.ToArray(), result.ToArray());
    }

    [Fact]
    public void WriteFailureRemovesTemporaryDocument()
    {
        using var files = new DirectoryTestFiles();
        using var face = SKTypeface.FromFamilyName("Arial");
        using var output = new MemoryStream();
        Assert.Throws<IOException>(() => PdfReportWriter.WriteDocument(output, files.A, PdfOrientation.Portrait,
            DateTimeOffset.UnixEpoch, "Report", "", _ => throw new IOException(), face));
        Assert.Empty(Directory.GetFiles(files.A));
        Assert.Empty(output.ToArray());
    }

    [Fact]
    public void AllPagesShareOneFontWhileTextAndPrintedPixelsStayIdentical()
    {
        using var files = new DirectoryTestFiles();
        files.Image("A/crops/p001_c001_a.png", true);
        using var face = SKTypeface.FromFamilyName("Arial");
        var when = DateTimeOffset.UnixEpoch;
        const string title = "Diff List";
        static void Draw(PdfPaper paper)
        {
            paper.DiffInputs("before.png", "after.png", ["A B C"]);
            paper.Evidence("Café 1234", "crops/p001_c001_a.png");
            for (var i = 0; i < 36; i++) paper.Line($"row {i}");
            paper.Line("Last page only: Ω");
        }

        using var raw = new MemoryStream();
        using (var document = SKDocument.CreatePdf(raw, new SKDocumentPdfMetadata { EncodingQuality = 101 }))
        using (var paper = new PdfPaper(document, face, PdfOrientation.Landscape, files.A, title, "", when))
        {
            Draw(paper);
            paper.Finish();
            document.Close();
        }
        using var compact = new MemoryStream();
        PdfReportWriter.WriteDocument(compact, files.A, PdfOrientation.Landscape, when, title, "", Draw, face);
        Assert.True(compact.Length * 2 < raw.Length, $"original={raw.Length}, optimized={compact.Length}");
        Assert.Empty(Directory.GetFiles(files.A));
        var pathA = files.Bytes("original.pdf", raw.ToArray());
        var pathB = files.Bytes("optimized.pdf", compact.ToArray());
        using var pdf = PdfDocument.Open(compact.ToArray(), ParsingOptions.LenientParsingOff);
        using var reference = PdfDocument.Open(raw.ToArray());
        var fonts = pdf.Structure.CrossReferenceTable.ObjectOffsets.Keys
            .Select(id => pdf.Structure.GetObject(id).Data).OfType<DictionaryToken>()
            .Where(d => d.ContainsKey(NameToken.FontFile2))
            .Select(d => ((IndirectReferenceToken)d.Data["FontFile2"]).Data);
        Assert.Single(fonts.Distinct());
        Assert.Equal(2, pdf.NumberOfPages);
        Assert.Equal(1, pdf.GetPage(1).NumberOfImages);
        Assert.Contains("Café 1234", pdf.GetPage(1).Text);
        Assert.Contains("Ω", pdf.GetPage(2).Text);
        using var before = PdfReader.Open(pathA);
        using var after = PdfReader.Open(pathB);
        for (var i = 1; i <= pdf.NumberOfPages; i++)
        {
            Assert.Equal(reference.GetPage(i).Text, pdf.GetPage(i).Text);
            using var a = before.ReadPage(i, 144);
            using var b = after.ReadPage(i, 144);
            Assert.Equal(0, Cv2.Norm(a.Pixels, b.Pixels));
        }
    }
}
