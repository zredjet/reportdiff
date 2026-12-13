using SkiaSharp;

namespace ReportDiff.Report;

internal sealed partial class PdfPaper
{
    private static readonly SKColor BeforeColor = new(144, 55, 34), AfterColor = new(8, 97, 85);
    private bool diffOnly;
    private string? diffPage;

    internal void DiffInputs(string a, string b, IEnumerable<string> notes)
    {
        diffOnly = true;
        var names = ReportPresentation.InputNames(a, b);
        var pair = names.A + "　→　" + names.B;
        var lines = Wrap(pair, Width - 50, 9);
        footer = lines[0] + (lines.Count > 1 ? "…" : "");
        NewPage();
        Line(pair, 10);
        foreach (var note in notes) Line(note, 11, bold: true);
    }

    private bool HasCompositeColumn => diffPage is not null && headings.Length == 4;

    internal void DiffTable(DiffSection section)
    {
        diffPage = section.Heading;
        cropHeight = section.Rows.Length <= 5 ? 110 : 60;
        // 通常レポートに合成画像のない行操作だけのページは、本文の幅を保つ。
        StartTable(width > height && section.Rows.Any(row => row.Composite is not null)
            ? [section.Label, DiffList.Before, DiffList.After, "差分合成"]
            : [section.Label, DiffList.Before, DiffList.After]);
    }

    private void DiffHeader(string page)
    {
        Text(page, Margin, y + 12, 11, true);
        if (HasCompositeColumn)
            Text("差分合成の緑は変更前のみのインク、赤はその他の差分", width - Margin, y + 12, 9, right: true);
        Bar(Margin, y + 20, Width, .55f, Rule);
        Text(headings[0], Margin, y + 36, 10, true);
        for (var i = 1; i < headings.Length; i++)
        {
            font.Size = 10;
            font.Embolden = true;
            ink.Color = ColumnColor(i);
            Canvas.DrawText(headings[i], Left(i) + Column / 2, y + 36, SKTextAlign.Center, font, ink);
        }
        y += Header;
        Bar(Margin, y, Width, .55f, Rule);
    }

    // 合成画像の赤と緑を、変更前後の列の色と取り違えないようにする。
    private SKColor ColumnColor(int column) => HasCompositeColumn ? Black : column == 1 ? BeforeColor : AfterColor;

    private void EmptyCell(int column, float rowHeight) =>
        Bar(Left(column) + Column / 2 - 6, y + rowHeight / 2, 12, .8f, Gray);

    internal void DiffPictures(string number, string kind, DiffPair images, string? composite, int dpi,
        DiffEmphasis? emphasis)
    {
        using var a = images.Before is null ? null : Image(images.Before);
        using var b = images.After is null ? null : Image(images.After);
        var cell = Column - 2 * Pad;
        var picture = a ?? b ?? throw new ReportWriteException("差分の切り出し画像がありません。");
        // 一桁の変更を列幅いっぱいに拡大しない。大きな行や縦長の図には高さを配分する。
        var desired = Math.Min(cell / picture.Width, Math.Min(1f, 108f / dpi)) * picture.Height;
        var pictureHeight = Math.Min(desired, picture.Height > picture.Width ? 150 : cropHeight);
        // 片側だけの注釈や途中で切れた金額を載せない。画像と合成の倍率・高さは変えない。
        var before = emphasis is null ? 0 : CaptionWidth(emphasis.Before);
        var after = emphasis is null ? 0 : CaptionWidth(emphasis.After);
        var showText = before > 0 && after > 0 && Math.Max(before, after) <= cell;
        var blockHeight = pictureHeight + (showText ? Leading + 2 : 0);
        var h = Math.Max(32, blockHeight);
        var labels = Wrap(number + "\n" + kind, LabelWidth - Pad, 9);
        h = Math.Max(h, labels.Count * Leading);
        var rowHeight = h + 2 * Pad;
        PrepareRow(rowHeight);
        var top = y + (rowHeight - blockHeight) / 2;
        var baseline = y + (rowHeight - labels.Count * Leading) / 2 + 10;
        foreach (var label in labels)
        {
            Text(label, Margin, baseline, 9);
            baseline += Leading;
        }
        Side(a, 1);
        Side(b, 2);
        if (showText && emphasis is not null)
        {
            var textBaseline = top + pictureHeight + 12;
            Caption(emphasis.Before, Left(1) + (Column - before) / 2, textBaseline);
            Caption(emphasis.After, Left(2) + (Column - after) / 2, textBaseline);
        }
        if (HasCompositeColumn)
        {
            using var diff = composite is null ? null : Image(composite);
            if (diff is not null && images.CropOffsetX is int offset && b is not null)
            {
                // 項目名まで広げた行には、通常の差分 PNG を変更後の元位置に等倍で戻す。
                using var surface = SKSurface.Create(new SKImageInfo(b.Width, b.Height, SKColorType.Bgra8888, SKAlphaType.Opaque))
                    ?? throw new ReportWriteException("差分合成用の画像を作成できません。");
                var pixels = new SKSamplingOptions(SKFilterMode.Nearest);
                surface.Canvas.DrawImage(b, 0, 0, pixels);
                surface.Canvas.DrawImage(diff, offset, 0, pixels);
                using var expanded = surface.Snapshot();
                Side(expanded, 3);
            }
            else Side(diff, 3);
        }
        EndRow(rowHeight, false);

        void Side(SKImage? image, int column)
        {
            if (image is null)
            {
                EmptyCell(column, rowHeight);
                return;
            }
            Bar(Left(column) + Pad / 2, y + Pad, 1.1f, h, ColumnColor(column));
            Picture(image, Left(column) + Pad, top, cell, pictureHeight);
        }
    }

    private float CaptionWidth(IReadOnlyList<DiffTextRun> runs)
    {
        font.Size = 10;
        var length = 0f;
        foreach (var run in runs)
        {
            if (!font.ContainsGlyphs(run.Text)) return 0;
            font.Embolden = run.Changed;
            length += font.MeasureText(run.Text);
        }
        return length;
    }

    private void Caption(IReadOnlyList<DiffTextRun> runs, float x, float baseline)
    {
        foreach (var run in runs)
        {
            Text(run.Text, x, baseline, 10, run.Changed);
            var length = font.MeasureText(run.Text);
            if (run.Changed) Bar(x, baseline + 2, length, 1, Black);
            x += length;
        }
    }
}
