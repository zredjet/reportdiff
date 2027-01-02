using System.Runtime.Versioning;
using ReportDiff.Core;
using ReportDiff.Pdf;
using ReportDiff.Report;

namespace ReportDiff.Cli;

/// <summary>
/// 比較 1 回分の入力・事前送り解析・内容面試行の所有権と破棄順序を一元管理する。
/// 生成途中で例外が発生した場合は取得済み資源を逆順で確実に解放する。
/// </summary>
[SupportedOSPlatform("windows")]
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macOS")]
internal sealed class ComparisonSession : IDisposable
{
    private const string InputChangedMessage = "送りの検証中に入力ファイルが変わりました。入力を固定して再実行してください。";
    private bool disposed;

    private ComparisonSession(ComparisonInput inputA, ComparisonInput inputB, PagePairingPlan plan,
        ReportInputs inputs, PageFlowRun? flow, AnchoredRun? anchored)
    {
        InputA = inputA;
        InputB = inputB;
        Plan = plan;
        Inputs = inputs;
        Flow = flow;
        Anchored = anchored;
    }

    public ComparisonInput InputA { get; }
    public ComparisonInput InputB { get; }
    public PagePairingPlan Plan { get; }
    public ReportInputs Inputs { get; }
    public PageFlowRun? Flow { get; }
    public AnchoredRun? Anchored { get; }
    public int Dpi => InputA.Dpi;
    public bool IsPdfPair => InputA.Format == InputFormat.Pdf && InputB.Format == InputFormat.Pdf;

    public static ComparisonSession Create(CompareCommand command, AppSettings settings, ConsoleProgress? progress = null)
    {
        ComparisonInput? a = null;
        ComparisonInput? b = null;
        PageFlowRun? flow = null;
        AnchoredRun? anchored = null;
        try
        {
            a = new ComparisonInput(command.InputA, settings);
            b = new ComparisonInput(command.InputB, settings);
            if (a.Dpi != b.Dpi)
                throw new CommandLineException("PDF と画像を混在させる場合は、設定の dpi と image_dpi を同じ値にしてください。");
            var plan = PagePairing.Create(a.PageCount, b.PageCount, command.Pages);
            var inputs = new ReportInputs(a.Describe(), b.Describe());
            // 改ざん検知 1: 入力オープン時の初期ハッシュと Describe() のハッシュ一致を確認
            if (a.InitialSha256 is { } initialA && initialA != inputs.A.Sha256
                || b.InitialSha256 is { } initialB && initialB != inputs.B.Sha256)
                throw new CommandLineException(InputChangedMessage);
            flow = settings.Rows.CarryEnabled
                ? PageFlowRun.Prepare(a, b, plan, settings, command.Pages is not null, progress)
                : null;
            anchored = AnchoredRun.Prepare(a, b, inputs, flow, plan, settings, command.Pages is not null);
            var session = new ComparisonSession(a, b, plan, inputs, flow, anchored);
            a = null; b = null; flow = null; anchored = null;
            return session;
        }
        finally
        {
            DisposeReverse(anchored, flow, b, a);
        }
    }

    public ReportDocument? TrySaveAnchored(CompareCommand command, string output, ConsoleProgress? progress,
        Action<string, AnchoredContentPlan, string>? anchoredStage = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return Anchored?.Save(command, output, progress, anchoredStage);
    }

    /// <summary>改ざん検知 2: ページ送り有効時のみ、全ページ比較完了後に元入力の SHA-256 を再照合する。</summary>
    public void VerifyInputsUnchangedIfFlowActive()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Flow is not null && (InputA.Describe().Sha256 != Inputs.A.Sha256 || InputB.Describe().Sha256 != Inputs.B.Sha256))
            throw new CommandLineException(InputChangedMessage);
    }

    public ReportPageFlow? CompleteFlow()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var completedFlow = Flow?.Complete();
        if (Anchored is not null) completedFlow = completedFlow! with { AnchoredContent = Anchored.Audit() };
        return completedFlow;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        DisposeReverse(Anchored, Flow, InputB, InputA);
    }

    private static void DisposeReverse(IDisposable? fourth, IDisposable? third, IDisposable? second, IDisposable? first)
    {
        try { fourth?.Dispose(); }
        finally
        {
            try { third?.Dispose(); }
            finally
            {
                try { second?.Dispose(); }
                finally { first?.Dispose(); }
            }
        }
    }
}
