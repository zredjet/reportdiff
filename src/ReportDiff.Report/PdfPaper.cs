using System.Text;
using SkiaSharp;

namespace ReportDiff.Report;

/// <summary>印刷の寸法はすべて PDF のポイント。用紙の向きに合わせて本文と画像の列幅を配分する。</summary>
internal sealed partial class PdfPaper(SKDocument document, SKTypeface face, PdfOrientation orientation,
    string output, string title, string status, DateTimeOffset generatedAt, HashSet<ushort>? glyphs = null) : IDisposable
{
    private const float Short = 210 * 72 / 25.4f, Long = 297 * 72 / 25.4f;
    private const float Margin = 37, Pad = 7, Leading = 14;
    private float LabelWidth => diffOnly ? 90 : 121;
    private float Header => diffPage is null ? 24 : 45;
    private const float TitleHeight = 37, BodySize = 9.5f;
    private readonly float width = orientation == PdfOrientation.Portrait ? Short : Long;
    private readonly float height = orientation == PdfOrientation.Portrait ? Long : Short;
    private readonly SKFont font = new(face, 10) { Hinting = SKFontHinting.None, Subpixel = true };
    private readonly SKPaint ink = new() { IsAntialias = true };
    private static readonly SKColor Black = new(25, 32, 36), Gray = new(66, 78, 84), Rule = new(175, 183, 186);
    private SKCanvas? canvas;
    private SKCanvas Canvas => canvas ?? throw new InvalidOperationException("PDF ページがありません。");
    private float Width => width - 2 * Margin;
    private float Bottom => height - Margin - 15;
    private float y, cropHeight;
    private int number;
    private string[] headings = [];
    private string footer = "ReportDiff";
    private bool needsHeader;
    private float Column => (Width - LabelWidth) / (headings.Length - 1);

    internal void Inputs(string a, string b)
    {
        var (nameA, nameB) = ReportPresentation.InputNames(a, b);
        var names = $"{nameA}   /   {nameB}";
        var lines = Wrap(names, Width - 105, 9);
        footer = "ReportDiff     " + lines[0] + (lines.Count > 1 ? "…" : "");
        NewPage();
        Line("A　基準　　" + nameA, 10);
        Line("B　比較　　" + nameB, 10);
        y += 6;
    }

    private void NewPage()
    {
        Finish();
        canvas = document.BeginPage(width, height);
        number++;
        y = Margin;
        Text(diffOnly ? title : title + "　" + status, Margin, y + 15, 16, true);
        if (!diffOnly)
            Text(generatedAt.ToLocalTime().ToString("yyyy/MM/dd  HH:mm", System.Globalization.CultureInfo.InvariantCulture), width - Margin, y + 14, 9, right: true);
        y += 26;
        Bar(Margin, y, Width, 1.2f, Black);
        y = Margin + TitleHeight;
        needsHeader = true;
    }

    internal void Finish()
    {
        if (canvas is null) return;
        Bar(Margin, Bottom + 7, Width, .55f, Rule);
        Text(footer, Margin, Bottom + 21, 9);
        Text(number.ToString(), width - Margin, Bottom + 21, 9, right: true);
        document.EndPage();
        canvas.Dispose();
        canvas = null;
    }

    private void Bar(float x, float top, float w, float h, SKColor color)
    {
        ink.Color = color;
        Canvas.DrawRect(x, top, w, h, ink);
    }

    private void Text(string value, float x, float baseline, float size = 10, bool bold = false, bool right = false)
    {
        font.Size = size;
        font.Embolden = bold;
        ink.Color = size < 10 ? Gray : Black;
        DrawText(value, x, baseline, right ? SKTextAlign.Right : SKTextAlign.Left);
    }

    private void DrawText(string value, float x, float baseline, SKTextAlign align)
    {
        // 見出し・ページ番号・強調も含め、実際に描く文字だけを集める。
        glyphs?.UnionWith(font.GetGlyphs(value));
        Canvas.DrawText(value, x, baseline, align, font, ink);
    }

    private List<string> Wrap(string value, float limit, float size = 10, bool bold = false)
    {
        font.Size = size;
        font.Embolden = bold;
        var lines = new List<string>();
        var line = new StringBuilder();
        var used = 0f;
        foreach (var rune in value.Normalize().EnumerateRunes())
        {
            if (rune.Value == '\r') continue;
            if (rune.Value == '\n')
            {
                lines.Add(line.ToString());
                line.Clear();
                used = 0;
                continue;
            }
            // OS のフォントにない文字も識別できるようコードポイントを残す。
            var glyph = Rune.IsControl(rune) ? " " : font.ContainsGlyph(rune.Value) ? rune.ToString() : $"[U+{rune.Value:X4}]";
            var advance = font.MeasureText(glyph);
            if (used + advance > limit && line.Length > 0)
            {
                // 明細の金額や品番を途中で割らないよう、行末に近い空白で折り返す。
                var current = line.ToString();
                var space = current.LastIndexOf(' ');
                if (space > 0 && space >= current.Length * 2 / 3 && glyph != " ")
                {
                    lines.Add(current[..space]);
                    line.Remove(0, space + 1);
                    used = font.MeasureText(line.ToString());
                }
                else
                {
                    lines.Add(current);
                    line.Clear();
                    used = 0;
                    if (glyph == " ") continue;
                }
            }
            line.Append(glyph);
            used += advance;
        }
        lines.Add(line.ToString());
        return lines;
    }

    internal void Line(string text, float size = 9, bool bold = false)
    {
        foreach (var line in Wrap(text, Width, size, bold))
        {
            if (y + size + 6 > Bottom) NewPage();
            Text(line, Margin, y + size, size, bold);
            y += size + 6;
        }
    }

    internal void ImageTable(string page, int rows)
    {
        // 少数の差分は大きく、一覧が続く場合は横向きでも標準の行を 8 件載せられる高さに抑える。
        cropHeight = rows <= 5 ? 56 : 40;
        StartTable([page + "　内容の差分", "A　基準", "B　比較", "差分"]);
    }

    internal void TextTable(string label, string a, string b) => StartTable([label, a, b]);

    private void StartTable(string[] columns)
    {
        headings = columns;
        needsHeader = true;
        y += 10;
    }

    // 見出しだけがページの末尾に残らないよう、次の行と一緒に収まるか確認する。
    private void PrepareRow(float rowHeight)
    {
        if (y + (needsHeader ? Header : 0) + rowHeight > Bottom) NewPage();
        if (!needsHeader) return;
        if (diffPage is not null)
        {
            DiffHeader(diffPage);
            needsHeader = false;
            return;
        }
        Bar(Margin, y, Width, Header, new SKColor(236, 240, 241));
        Bar(Margin, y, Width, .9f, Gray);
        for (var i = 0; i < headings.Length; i++) Text(headings[i], Left(i) + Pad, y + 16, 10, true);
        y += Header;
        needsHeader = false;
    }

    private float Left(int i) => i == 0 ? Margin : Margin + LabelWidth + (i - 1) * Column;

    private void CheckBoxAt(float x, float top)
    {
        ink.Color = Gray;
        ink.Style = SKPaintStyle.Stroke;
        ink.StrokeWidth = .8f;
        Canvas.DrawRect(x + Pad, top + 10, 10, 10, ink);
        ink.Style = SKPaintStyle.Fill;
    }

    private void EndRow(float rowHeight, bool check)
    {
        if (!diffOnly)
        {
            if (check) CheckBoxAt(Margin, y);
            for (var i = 1; i < headings.Length; i++) Bar(Left(i), y, .45f, rowHeight, Rule);
        }
        y += rowHeight;
        Bar(Margin, y, Width, .55f, Rule);
    }

    internal void TextRow(string label, string a, string b)
    {
        var indent = diffOnly ? 0 : 15;
        var labels = Wrap(label, LabelWidth - 2 * Pad - indent, 9);
        var left = Wrap(a, Column - 2 * Pad, BodySize);
        var right = Wrap(b, Column - 2 * Pad, BodySize);
        var lines = Math.Max(labels.Count, Math.Max(left.Count, right.Count));
        // 通常の行はまとめて送り、1 枚を超える長文だけを分割する。
        var capacity = (int)((Bottom - Margin - TitleHeight - Header - 16) / Leading);
        for (var start = 0; start < lines; start += capacity)
        {
            var take = Math.Min(capacity, lines - start);
            var rowHeight = Math.Max(labels.Count, take) * Leading + 16;
            PrepareRow(rowHeight);
            for (var i = 0; i < labels.Count; i++) Text(labels[i], Margin + Pad + indent, y + 19 + Leading * i, 9, i == 0);
            for (var i = 0; i < take; i++)
            {
                var baseline = y + 19 + Leading * i;
                if (start + i < left.Count) Text(left[start + i], Left(1) + Pad, baseline, BodySize);
                if (start + i < right.Count) Text(right[start + i], Left(2) + Pad, baseline, BodySize);
            }
            if (HasCompositeColumn) EmptyCell(3, rowHeight);
            EndRow(rowHeight, start == 0);
        }
    }

    private SKImage Image(string path)
    {
        ReportPresentation.ValidateImagePath(path);
        using var stream = File.OpenRead(Path.Combine(output, path));
        return SKImage.FromEncodedData(stream) ?? throw new ReportWriteException("PDF に載せる画像を読み込めません。");
    }

    private SKRect Picture(SKImage image, float x, float top, float w, float h)
    {
        var scale = Math.Min(w / image.Width, h / image.Height);
        var iw = image.Width * scale;
        var ih = image.Height * scale;
        var rect = SKRect.Create(x + (w - iw) / 2, top + (h - ih) / 2, iw, ih);
        Canvas.DrawImage(image, rect, new SKSamplingOptions(SKFilterMode.Linear));
        return rect;
    }

    internal void Crops(string label, string position, ClusterCrops crops, bool check = true)
    {
        using var a = Image(crops.A);
        using var b = Image(crops.B);
        using var diff = Image(crops.Diff);
        var cell = Column - 2 * Pad;
        // 小さな数字の拡大で行高が増えすぎないようにする。縦長の切り出しには余裕を持たせる。
        var labels = Wrap(label, LabelWidth - 2 * Pad - 15, 9, true);
        var positions = Wrap(position, LabelWidth - 2 * Pad, 8.5f);
        var min = 32 + (labels.Count + positions.Count - 2) * Leading;
        var h = Math.Max(min, Math.Min(cell * a.Height / a.Width, a.Height > a.Width * 1.5f ? 88 : cropHeight));
        var rowHeight = h + 2 * Pad;
        PrepareRow(rowHeight);
        var baseline = y + 19;
        foreach (var line in labels)
        {
            Text(line, Margin + Pad + 15, baseline, 9, true);
            baseline += Leading;
        }
        foreach (var line in positions)
        {
            Text(line, Margin + Pad, baseline + 2, 8.5f);
            baseline += Leading;
        }
        Picture(a, Left(1) + Pad, y + Pad, cell, h);
        Picture(b, Left(2) + Pad, y + Pad, cell, h);
        Picture(diff, Left(3) + Pad, y + Pad, cell, h);
        EndRow(rowHeight, check);
    }

    internal void Overview(string label, ReportPage page)
    {
        // 縦横が同じなら A・B を別紙にし、向きが異なる場合は 1 枚に並べる。
        var pair = (width > height) != (page.SizePx.W > page.SizePx.H);
        var beside = pair && width > height;
        var w = beside ? (Width - 12) / 2 : Width;
        var full = Bottom - Margin - TitleHeight;
        var desired = Math.Min(full, (pair && !beside ? 2 : 1) * (w * page.SizePx.H / page.SizePx.W + 48));
        if (Bottom - y < desired * .72f) NewPage();
        var top = y + 5;
        var available = Bottom - y;
        var block = pair && !beside ? available / 2 : available;
        DrawSide("A　基準", page.Images.A!, Margin, top);
        if (!pair) NewPage();
        DrawSide("B　比較", page.Images.B!, beside ? Margin + w + 12 : Margin, pair && !beside ? top + block : top);
        y = Bottom;

        void DrawSide(string side, string path, float x, float start)
        {
            Bar(x, start, w, .8f, Gray);
            CheckBoxAt(x, start);
            Text($"{label}　　{side}", x + Pad + 15, start + 19, 11, true);
            if (page.Clusters.Count > 0)
                Text("枠は相違範囲。各箇所の画像は crops フォルダを参照。", x + Pad, start + 35, 9);
            using var image = Image(path);
            var area = Picture(image, x, start + 41, w, block - 48);
            // 重ね描きの赤い塗りと番号が密集して本文を隠すのを避け、同じ位置に枠だけを引く。
            using var outline = new SKPaint { Color = new SKColor(194, 40, 22, 185),
                Style = SKPaintStyle.Stroke, StrokeWidth = .75f, IsAntialias = true };
            var sx = area.Width / page.SizePx.W;
            var sy = area.Height / page.SizePx.H;
            foreach (var c in page.Clusters)
            {
                var b = c.BboxPx;
                Canvas.DrawRect(area.Left + b.X * sx - 1, area.Top + b.Y * sy - 1, b.W * sx + 2, b.H * sy + 2, outline);
            }
        }
    }

    internal void Evidence(string reason, string? path)
    {
        using var image = path is null ? null : Image(path);
        var h = image is null ? 0 : Math.Min(215, Width * image.Height / image.Width);
        if (y + 35 + h > Bottom) NewPage();
        y += 10;
        Text(reason, Margin, y + 12, 11, true);
        y += 22;
        if (image is not null) Picture(image, Margin, y, Width, h);
        y += h;
    }

    public void Dispose()
    {
        canvas?.Dispose();
        font.Dispose();
        ink.Dispose();
    }
}
