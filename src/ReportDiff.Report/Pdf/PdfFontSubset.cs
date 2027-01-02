using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace ReportDiff.Report;

/// <summary>印刷用に選んだフォントから、PDF が参照する字形番号を保った単独の TrueType を作る。</summary>
internal static class PdfFontSubset
{
    private const uint Glyf = 0x676C7966, Fvar = 0x66766172, Os2 = 0x4F532F32;

    internal static bool CanSubset(SKTypeface face) =>
        face.GetTableSize(Glyf) > 0 && face.GetTableSize(Fvar) == 0 &&
        face.TryGetTableData(Os2, out var table) && PermitsSubset(table);

    // OS/2.fsType。埋め込み可・印刷用・編集可のいずれかで、部分埋め込み禁止や
    // ビットマップ限定等の追加制限がないフォントに限る。判別できない場合も元の出力を保つ。
    internal static bool PermitsSubset(ReadOnlySpan<byte> table) =>
        table.Length >= 10 && BinaryPrimitives.ReadUInt16BigEndian(table[8..]) is 0 or 4 or 8;

    internal static byte[]? Create(SKTypeface face, IReadOnlyCollection<ushort> glyphs)
    {
        if (glyphs.Count == 0 || !CanSubset(face)) return null;
        using var stream = face.OpenStream(out var index);
        if (stream is null || index < 0 || !stream.HasLength || stream.Length <= 0) return null;
        using var data = stream.GetData() ?? SKData.Create(stream, stream.Length);
        if (data is null || data.Size != stream.Length) return null;
        try
        {
            return Subset(data, (uint)index, face.GlyphCount, glyphs);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    private static byte[]? Subset(SKData data, uint index, int glyphCount, IReadOnlyCollection<ushort> glyphs)
    {
        const int readOnly = 1; // HB_MEMORY_MODE_READONLY。呼び出し側で SKData を解放まで保持する。
        const uint retainGids = 0x02, notdefOutline = 0x40;
        nint blob = 0, source = 0, input = 0, subset = 0, result = 0;
        try
        {
            blob = hb_blob_create_or_fail(data.Data, checked((uint)data.Size), readOnly, 0, 0);
            if (blob == 0 || index >= hb_face_count(blob)) return null;
            source = hb_face_create(blob, index);
            if (source == 0 || glyphCount <= 0 || hb_face_get_glyph_count(source) != glyphCount) return null;
            input = hb_subset_input_create_or_fail();
            if (input == 0) return null;
            hb_subset_input_set_flags(input, retainGids | notdefOutline);
            var set = hb_subset_input_glyph_set(input); // input が所有する。
            if (set == 0) return null;
            foreach (var glyph in glyphs)
            {
                if (glyph >= glyphCount) return null;
                hb_set_add(set, glyph);
            }
            if (hb_set_allocation_successful(set) == 0) throw new OutOfMemoryException();

            subset = hb_subset_or_fail(source, input);
            if (subset == 0) return null;
            result = hb_face_reference_blob(subset);
            if (result == 0) return null;
            var bytes = hb_blob_get_data(result, out var length);
            if (bytes == 0 || length == 0 || length >= data.Size) return null;
            var buffer = new byte[(int)length];
            Marshal.Copy(bytes, buffer, 0, buffer.Length);
            return buffer;
        }
        finally
        {
            if (result != 0) hb_blob_destroy(result);
            if (subset != 0) hb_face_destroy(subset);
            if (input != 0) hb_subset_input_destroy(input);
            if (source != 0) hb_face_destroy(source);
            if (blob != 0) hb_blob_destroy(blob);
        }
    }

    // HarfBuzzSharp.NativeAssets が公開する HarfBuzz の C API。パスや文字列は渡さない。
    private const string Library = "libHarfBuzzSharp";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_blob_create_or_fail(nint data, uint length, int mode, nint userData, nint destroy);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void hb_blob_destroy(nint blob);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_blob_get_data(nint blob, out uint length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint hb_face_count(nint blob);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_face_create(nint blob, uint index);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint hb_face_get_glyph_count(nint face);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void hb_face_destroy(nint face);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_face_reference_blob(nint face);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_subset_input_create_or_fail();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void hb_subset_input_destroy(nint input);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void hb_subset_input_set_flags(nint input, uint flags);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_subset_input_glyph_set(nint input);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void hb_set_add(nint set, uint value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int hb_set_allocation_successful(nint set);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_subset_or_fail(nint face, nint input);
}
