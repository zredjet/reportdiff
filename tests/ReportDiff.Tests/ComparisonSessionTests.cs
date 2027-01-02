using System.Runtime.Versioning;
using ReportDiff.Cli;
using ReportDiff.Core;
using ReportDiff.Pdf;
using Xunit;

namespace ReportDiff.Tests;

[SupportedOSPlatform("windows")]
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macOS")]
public sealed class ComparisonSessionTests
{
    [Fact]
    public void Create_failure_on_missing_second_input_disposes_first_pdf_input()
    {
        using var dir = new TempTestDir();
        var pdfA = Path.Combine(dir.Path, "a.pdf");
        var missingB = Path.Combine(dir.Path, "missing.pdf");
        File.Copy(FixturePdf(), pdfA);

        var cmd = MakeCommand(pdfA, missingB, Path.Combine(dir.Path, "out"));
        Assert.Throws<CommandLineException>(() => ComparisonSession.Create(cmd, new AppSettings()));

        // InputA の PdfReader / FileStream が確実に解放され、排他アクセス・削除可能であること
        using (var exclusive = new FileStream(pdfA, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.True(exclusive.Length > 0);
        File.Delete(pdfA);
        Assert.False(File.Exists(pdfA));
    }

    [Fact]
    public void Create_failure_on_invalid_text_options_disposes_already_opened_pdf_reader()
    {
        using var dir = new TempTestDir();
        var pdfA = Path.Combine(dir.Path, "a.pdf");
        var pdfB = Path.Combine(dir.Path, "b.pdf");
        File.Copy(FixturePdf(), pdfA);
        File.Copy(FixturePdf(), pdfB);

        var badSettings = new AppSettings { Text = new TextOptions { MaxLettersPerPage = 0 } };
        var cmd = MakeCommand(pdfA, pdfB, Path.Combine(dir.Path, "out"));
        Assert.Throws<ArgumentException>(() => ComparisonSession.Create(cmd, badSettings));

        // PdfTextReader コンストラクタ例外時にも直前に開いた PdfReader ハンドルがリークしないこと
        using (var exclusive = new FileStream(pdfA, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.True(exclusive.Length > 0);
    }

    [Fact]
    public void Create_failure_on_dpi_mismatch_and_invalid_pages_disposes_both_inputs()
    {
        using var dir = new TempTestDir();
        var pdfA = Path.Combine(dir.Path, "a.pdf");
        var pngB = Path.Combine(dir.Path, "b.png");
        File.Copy(FixturePdf(), pdfA);
        File.Copy(Path.Combine(GoldenData.DirectoryPath, "I01_a.png"), pngB);

        var mismatchSettings = new AppSettings { Dpi = 300, ImageDpi = 150 };
        var cmdMismatch = MakeCommand(pdfA, pngB, Path.Combine(dir.Path, "out1"));
        var ex = Assert.Throws<CommandLineException>(() => ComparisonSession.Create(cmdMismatch, mismatchSettings));
        Assert.Contains("dpi", ex.Message, StringComparison.OrdinalIgnoreCase);

        // ページ指定不正でも両 PDF が解放されること
        var pdfB = Path.Combine(dir.Path, "b.pdf");
        File.Copy(FixturePdf(), pdfB);
        var cmdPages = MakeCommand(pdfA, pdfB, Path.Combine(dir.Path, "out2")) with { Pages = "99" };
        Assert.Throws<PageSelectionException>(() => ComparisonSession.Create(cmdPages, new AppSettings()));

        using (var lockA = new FileStream(pdfA, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var lockB = new FileStream(pdfB, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(lockA.Length > 0);
            Assert.True(lockB.Length > 0);
        }
    }

    [Fact]
    public void Dispose_is_idempotent_guards_post_dispose_calls_and_releases_handles()
    {
        using var dir = new TempTestDir();
        var pdfA = Path.Combine(dir.Path, "a.pdf");
        var pdfB = Path.Combine(dir.Path, "b.pdf");
        File.Copy(FixturePdf(), pdfA);
        File.Copy(FixturePdf(), pdfB);

        var cmd = MakeCommand(pdfA, pdfB, Path.Combine(dir.Path, "out"));
        var session = ComparisonSession.Create(cmd, new AppSettings());
        try
        {
            Assert.Null(session.Flow);
            Assert.Null(session.CompleteFlow());
        }
        finally
        {
            session.Dispose();
            session.Dispose(); // 二重破棄しても例外にならないこと
        }

        Assert.Throws<ObjectDisposedException>(() => session.VerifyInputsUnchangedIfFlowActive());
        Assert.Throws<ObjectDisposedException>(() => session.CompleteFlow());
        Assert.Throws<ObjectDisposedException>(() => session.TrySaveAnchored(cmd, Path.Combine(dir.Path, "out"), null));

        // 破棄後は元ファイルへ排他アクセスできること
        using (var lockA = new FileStream(pdfA, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var lockB = new FileStream(pdfB, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(lockA.Length > 0);
            Assert.True(lockB.Length > 0);
        }
    }

    [Fact]
    public void VerifyInputsUnchangedIfFlowActive_skips_when_carry_disabled_and_detects_change_when_enabled_on_all_os()
    {
        // PNG 入力はファイルロックを保持しないため、Windows を含む全 OS で改変検知と Flow 非活性ガードの両方を実検証できる。
        using var dir = new TempTestDir();
        var pngA = Path.Combine(dir.Path, "a.png");
        var pngB = Path.Combine(dir.Path, "b.png");
        var otherPng = Path.Combine(dir.Path, "other.png");
        File.Copy(Path.Combine(GoldenData.DirectoryPath, "I01_a.png"), pngA);
        File.Copy(Path.Combine(GoldenData.DirectoryPath, "I01_b.png"), pngB);
        File.Copy(Path.Combine(GoldenData.DirectoryPath, "D01_b.png"), otherPng);

        // 1. CarryEnabled=false（Flow == null）: B を書き換えても再ハッシュしない契約を検証
        var cmdOff = MakeCommand(pngA, pngB, Path.Combine(dir.Path, "out-off"));
        using (var sessionOff = ComparisonSession.Create(cmdOff, new AppSettings()))
        {
            Assert.Null(sessionOff.Flow);
            File.Copy(otherPng, pngB, overwrite: true);
            sessionOff.VerifyInputsUnchangedIfFlowActive(); // Flow is null のため例外にならない
        }

        // 2. CarryEnabled=true（Flow != null, 非PDFは skipped 状態）: B を書き換えると全 OS で改ざん検知すること
        File.Copy(Path.Combine(GoldenData.DirectoryPath, "I01_b.png"), pngB, overwrite: true);
        var settingsOn = new AppSettings { Rows = new RowOptions { Enabled = true, CarryEnabled = true } };
        var cmdOn = MakeCommand(pngA, pngB, Path.Combine(dir.Path, "out-on"));
        using (var sessionOn = ComparisonSession.Create(cmdOn, settingsOn))
        {
            Assert.NotNull(sessionOn.Flow);
            Assert.NotNull(sessionOn.CompleteFlow());
            File.Copy(otherPng, pngB, overwrite: true);
            var ex = Assert.Throws<CommandLineException>(() => sessionOn.VerifyInputsUnchangedIfFlowActive());
            Assert.Contains("入力ファイルが変わりました", ex.Message);
        }
    }

    [Fact]
    public void VerifyInputsUnchangedIfFlowActive_detects_modified_pdf_input_on_unix_and_passes_unchanged_pdf()
    {
        using var dir = new TempTestDir();
        var pdfA = Path.Combine(dir.Path, "a.pdf");
        var pdfB = Path.Combine(dir.Path, "b.pdf");
        var otherPdf = Path.Combine(dir.Path, "other.pdf");
        File.Copy(FixturePdf(), pdfA);
        File.Copy(FixturePdf(), pdfB);
        File.WriteAllBytes(otherPdf, File.ReadAllBytes(pdfA).Concat("% changed\n"u8.ToArray()).ToArray());

        var settings = new AppSettings { Rows = new RowOptions { Enabled = true, CarryEnabled = true } };
        var cmd = MakeCommand(pdfA, pdfB, Path.Combine(dir.Path, "out"));
        using var session = ComparisonSession.Create(cmd, settings);
        Assert.NotNull(session.Flow);
        session.VerifyInputsUnchangedIfFlowActive();

        if (!OperatingSystem.IsWindows())
        {
            File.Move(otherPdf, pdfB, overwrite: true);
            var ex = Assert.Throws<CommandLineException>(() => session.VerifyInputsUnchangedIfFlowActive());
            Assert.Contains("入力ファイルが変わりました", ex.Message);
        }
    }

    private static string FixturePdf() =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "page-flow", "R10", "a.pdf");

    private static CompareCommand MakeCommand(string inputA, string inputB, string output) =>
        new(inputA, inputB, output, null, null, null, null, false, false, false, false);

    private sealed class TempTestDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "reportdiff-session-" + Guid.NewGuid().ToString("N"));
        public TempTestDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
