using System.IO.Compression;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.Writer;

namespace ReportDiff.Report;

/// <summary>PdfPaper が単一のフォントで生成した PDF 専用。入力帳票には適用しない。</summary>
internal static class PdfFontEmbedding
{
    internal static void Write(Stream original, Stream destination, SKTypeface face, IReadOnlyCollection<ushort> glyphs)
    {
        if (glyphs.Count > 0 && PdfFontSubset.Create(face, glyphs) is { } data)
        {
            var plan = ReadPlan(original, Compress(data));
            if (plan is not null)
            {
                plan.Copy(original, destination);
                if (destination.Position < original.Length) return;
                destination.SetLength(0);
                destination.Position = 0;
            }
        }
        original.Position = 0;
        original.CopyTo(destination);
    }

    private static StreamToken Compress(byte[] data)
    {
        using var compressed = new MemoryStream();
        using (var encoder = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            encoder.Write(data);
        var dictionary = DictionaryToken.Empty.With(NameToken.Length, new NumericToken(compressed.Length))
            .With(NameToken.Length1, new NumericToken(data.Length)).With(NameToken.Filter, NameToken.FlateDecode);
        return new StreamToken(dictionary, compressed.ToArray());
    }

    private static RewritePlan? ReadPlan(Stream original, StreamToken subset)
    {
        original.Position = 0;
        try
        {
            using var pdf = PdfDocument.Open(original, ParsingOptions.LenientParsingOff);
            var structure = pdf.Structure;
            var xref = structure.CrossReferenceTable;
            var trailer = structure.Trailer;
            // 現行 Skia が生成する単一の相互参照表・連番・世代 0 に限定する。
            var objects = xref.ObjectOffsets.OrderBy(pair => pair.Value.Value1).ToArray();
            if (xref.Parts.Count != 1 || trailer.Size != objects.Length + 1 ||
                trailer.Info is not IndirectReferenceToken info || trailer.EncryptionToken is not null ||
                structure.XrefOffset >= original.Length ||
                objects.Any(p => p.Key.Generation != 0 || p.Key.ObjectNumber < 1 || p.Key.ObjectNumber >= trailer.Size ||
                    p.Value.Type != XrefEntryType.File || p.Value.Value1 <= 0 || p.Value.Value1 >= structure.XrefOffset))
                return null;

            // 画像や本文ストリームを展開せず、各ページのフォント辞書だけをたどる。
            var replacements = new Dictionary<IndirectReference, IToken>();
            IndirectReferenceToken? shared = null;
            NameToken? baseFont = null;
            foreach (var font in Fonts(structure))
            {
                if (NameToken.Type3.Equals(font.Data["Subtype"])) continue;
                if (!NameToken.Type0.Equals(font.Data["Subtype"]) || !NameToken.IdentityH.Equals(font.Data["Encoding"]) ||
                    font.Data["BaseFont"] is not NameToken name || (baseFont is not null && !baseFont.Equals(name)) ||
                    font.Data["DescendantFonts"] is not ArrayToken { Data.Count: 1 } children)
                    return null;
                baseFont = name;
                var child = Resolve(structure, children.Data[0]);
                if (!NameToken.CidFontType2.Equals(child.Data["Subtype"]) || !NameToken.Identity.Equals(child.Data["CIDToGIDMap"]) ||
                    child.Data["FontDescriptor"] is not IndirectReferenceToken descriptor) return null;
                var dictionary = Resolve(structure, descriptor);
                if (dictionary.Data["FontFile2"] is not IndirectReferenceToken file ||
                    !xref.ObjectOffsets.ContainsKey(file.Data)) return null;

                // 擬似太字と通常文字の幅・文字対応は別々に残し、フォント本体だけを共有する。
                shared ??= file;
                replacements[shared.Data] = subset;
                if (file.Data != shared.Data)
                {
                    replacements[descriptor.Data] = dictionary.With(NameToken.FontFile2, shared);
                    replacements[file.Data] = NullToken.Instance;
                }
            }
            return shared is null ? null : new RewritePlan(objects, structure.XrefOffset, trailer.Root, info.Data, replacements);
        }
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OutOfMemoryException))
        {
            // ライブラリ更新などで出力形式が変わった場合は元の PDF を使う。
            return null;
        }
    }

    private static DictionaryToken Resolve(Structure structure, IToken token) =>
        (DictionaryToken)(token is IndirectReferenceToken r ? structure.GetObject(r.Data).Data : token);

    private static IEnumerable<DictionaryToken> Fonts(Structure structure)
    {
        var visited = new HashSet<IndirectReference>();
        var pages = new HashSet<IndirectReference>();
        var nodes = new Stack<IToken>();
        nodes.Push(structure.Catalog.CatalogDictionary.Data["Pages"]);
        while (nodes.TryPop(out var item))
        {
            if (item is not IndirectReferenceToken page || !pages.Add(page.Data))
                throw new InvalidOperationException("ページの参照が不正です。");
            var node = Resolve(structure, item);
            if (node.TryGet<ArrayToken>(NameToken.Kids, out var children))
            {
                foreach (var child in children.Data) nodes.Push(child);
                continue;
            }
            var resources = Resolve(structure, node.Data["Resources"]);
            if (!resources.TryGet(NameToken.Font, out var fonts)) continue;
            foreach (var font in Resolve(structure, fonts).Data.Values)
                if (font is not IndirectReferenceToken r || visited.Add(r.Data))
                    yield return Resolve(structure, font);
        }
    }

    private sealed record RewritePlan(KeyValuePair<IndirectReference, XrefLocation>[] Objects, long XrefOffset,
        IndirectReference Root, IndirectReference Info, Dictionary<IndirectReference, IToken> Replacements)
    {
        internal void Copy(Stream source, Stream target)
        {
            var buffer = new byte[65536];
            var offsets = new Dictionary<IndirectReference, long>(Objects.Length);
            source.Position = 0;
            CopyUntil(Objects[0].Value.Value1);
            for (var i = 0; i < Objects.Length; i++)
            {
                var (id, location) = Objects[i];
                var end = i + 1 < Objects.Length ? Objects[i + 1].Value.Value1 : XrefOffset;
                offsets.Add(id, target.Position);
                if (Replacements.TryGetValue(id, out var token))
                {
                    TokenWriter.Instance.WriteToken(new ObjectToken(location, id, token), target);
                    source.Position = end;
                }
                else CopyUntil(end);
            }
            TokenWriter.Instance.WriteCrossReferenceTable(offsets, Root, target, Info, null);

            void CopyUntil(long end)
            {
                while (source.Position < end)
                {
                    var count = (int)Math.Min(end - source.Position, buffer.Length);
                    source.ReadExactly(buffer.AsSpan(0, count));
                    target.Write(buffer, 0, count);
                }
            }
        }
    }
}
