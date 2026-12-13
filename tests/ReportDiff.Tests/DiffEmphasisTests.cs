using ReportDiff.Report;
using Xunit;

namespace ReportDiff.Tests;

public sealed class DiffEmphasisTests
{
    [Fact]
    public void ValuesKeepUnchangedDigitsAndUnitsBetweenEdits()
    {
        var amount = Assert.IsType<DiffEmphasis>(DiffEmphasis.Create("123,456円", "128,490円"));
        Assert.Equal("12[3],4[56]円", Marked(amount.Before));
        Assert.Equal("12[8],4[90]円", Marked(amount.After));
        var date = Assert.IsType<DiffEmphasis>(DiffEmphasis.Create("2026/12/18", "2026/12/21"));
        Assert.Equal("2026/12/[18]", Marked(date.Before));
        Assert.Equal("2026/12/[21]", Marked(date.After));
    }

    [Fact]
    public void InsertionsDeletionsAndGraphemesKeepTheOriginalText()
    {
        var added = Assert.IsType<DiffEmphasis>(DiffEmphasis.Create("10箱", "120箱"));
        Assert.Equal("10箱", Marked(added.Before));
        Assert.Equal("1[2]0箱", Marked(added.After));
        var removed = Assert.IsType<DiffEmphasis>(DiffEmphasis.Create("発注予定日", "発注日"));
        Assert.Equal("発注[予定]日", Marked(removed.Before));
        Assert.Equal("発注日", Marked(removed.After));
        var prefix = new string('項', 30);
        var kana = Assert.IsType<DiffEmphasis>(DiffEmphasis.Create(prefix + "か\u3099𠮷", prefix + "か𠮷"));
        Assert.Equal(prefix + "[か\u3099]𠮷", Marked(kana.Before));
        Assert.Equal(prefix + "[か]𠮷", Marked(kana.After));
    }

    [Fact]
    public void MissingAmbiguousOrLongAnnotationsLeaveOnlyImages()
    {
        foreach (var value in new[] { null, "", " ", "12", "1 2", "13…", "1\n2", "1\t3", "1\uFFFD", new string('9', 33) })
        {
            Assert.Null(DiffEmphasis.Create("12", value));
            Assert.Null(DiffEmphasis.Create(value, "12"));
        }
    }

    private static string Marked(IReadOnlyList<DiffTextRun> runs) =>
        string.Concat(runs.Select(run => run.Changed ? $"[{run.Text}]" : run.Text));
}
