using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenCvSharp;
using ReportDiff.Pdf;
using UglyToad.PdfPig;

namespace ReportDiff.Equivalence;

[SupportedOSPlatform("windows")]
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macOS")]
internal static partial class Program
{
    private const int PdfCompareDpi = 150;

    internal static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length == 0)
        {
            Console.Error.WriteLine("使い方: compare <baselineDir> <candidateDir> [--baseline-root <p>] [--candidate-root <p>] [--diff-only] | self-test <runDir>");
            return 2;
        }
        try
        {
            return args[0] switch
            {
                "compare" => RunCompare(args[1..]),
                "self-test" => RunSelfTest(args[1..]),
                _ => throw new ArgumentException($"不明なコマンドです: {args[0]}")
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[equivalence] エラー: {ex.Message}");
            return 1;
        }
    }

    private static int RunCompare(string[] args)
    {
        if (args.Length < 2) throw new ArgumentException("compare には <baselineDir> <candidateDir> が必要です。");
        var baselineDir = Path.GetFullPath(args[0]);
        var candidateDir = Path.GetFullPath(args[1]);
        var baselineRoot = baselineDir;
        var candidateRoot = candidateDir;
        var diffOnly = false;
        for (var i = 2; i < args.Length; i++)
        {
            if (args[i] == "--baseline-root" && i + 1 < args.Length) baselineRoot = Path.GetFullPath(args[++i]);
            else if (args[i] == "--candidate-root" && i + 1 < args.Length) candidateRoot = Path.GetFullPath(args[++i]);
            else if (args[i] == "--diff-only") diffOnly = true;
            else throw new ArgumentException($"不明なオプションです: {args[i]}");
        }
        var errors = CompareDirectories(baselineDir, candidateDir, baselineRoot, candidateRoot, diffOnly);
        if (errors.Count == 0)
        {
            Console.WriteLine($"[equivalence] OK: {Path.GetFileName(baselineDir)}");
            return 0;
        }
        foreach (var err in errors) Console.Error.WriteLine($"[equivalence] FAIL: {err}");
        return 1;
    }

    internal static List<string> CompareDirectories(string baselineDir, string candidateDir,
        string baselineRoot, string candidateRoot, bool diffOnly)
    {
        var errors = new List<string>();
        if (!Directory.Exists(baselineDir)) { errors.Add($"基準ディレクトリがありません: {baselineDir}"); return errors; }
        if (!Directory.Exists(candidateDir)) { errors.Add($"候補ディレクトリがありません: {candidateDir}"); return errors; }

        var baseFiles = ListRelativeFiles(baselineDir);
        var candFiles = ListRelativeFiles(candidateDir);
        foreach (var missing in baseFiles.Except(candFiles, StringComparer.Ordinal))
            errors.Add($"出力ファイルが欠落しています: {missing}");
        foreach (var extra in candFiles.Except(baseFiles, StringComparer.Ordinal))
            errors.Add($"余剰な出力ファイルがあります: {extra}");
        if (errors.Count > 0) return errors;

        foreach (var rel in baseFiles)
        {
            var basePath = Path.Combine(baselineDir, rel.Replace('/', Path.DirectorySeparatorChar));
            var candPath = Path.Combine(candidateDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (rel == "run-meta.json")
            {
                CompareRunMeta(basePath, candPath, baselineRoot, candidateRoot, errors);
                continue;
            }
            var ext = Path.GetExtension(rel).ToLowerInvariant();
            switch (ext)
            {
                case ".json":
                    CompareJsonFile(rel, basePath, candPath, baselineRoot, candidateRoot, errors);
                    break;
                case ".html":
                    CompareHtmlFile(rel, basePath, candPath, baselineRoot, candidateRoot, errors);
                    break;
                case ".png":
                    ComparePngFile(rel, basePath, candPath, errors);
                    break;
                case ".pdf":
                    ComparePdfFile(rel, basePath, candPath, diffOnly, errors);
                    break;
                default:
                    if (!File.ReadAllBytes(basePath).AsSpan().SequenceEqual(File.ReadAllBytes(candPath)))
                        errors.Add($"バイナリ不一致: {rel}");
                    break;
            }
        }
        return errors;
    }

    private static string[] ListRelativeFiles(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

    private static void CompareRunMeta(string basePath, string candPath, string baselineRoot, string candidateRoot, List<string> errors)
    {
        var a = JsonNode.Parse(File.ReadAllText(basePath, Encoding.UTF8))!.AsObject();
        var b = JsonNode.Parse(File.ReadAllText(candPath, Encoding.UTF8))!.AsObject();
        if (a["exit_code"]?.GetValue<int>() != b["exit_code"]?.GetValue<int>())
            errors.Add($"終了コード不一致: baseline={a["exit_code"]}, candidate={b["exit_code"]}");
        var outA = NormalizePlainText(a["stdout"]?.GetValue<string>() ?? "", baselineRoot);
        var outB = NormalizePlainText(b["stdout"]?.GetValue<string>() ?? "", candidateRoot);
        if (outA != outB) errors.Add($"stdout 不一致:\n--- baseline ---\n{outA}\n--- candidate ---\n{outB}");
        var errA = NormalizePlainText(a["stderr"]?.GetValue<string>() ?? "", baselineRoot);
        var errB = NormalizePlainText(b["stderr"]?.GetValue<string>() ?? "", candidateRoot);
        if (errA != errB) errors.Add($"stderr 不一致:\n--- baseline ---\n{errA}\n--- candidate ---\n{errB}");
    }

    private static void CompareJsonFile(string rel, string basePath, string candPath, string baselineRoot, string candidateRoot, List<string> errors)
    {
        var a = NormalizeJsonNode(JsonNode.Parse(File.ReadAllText(basePath, Encoding.UTF8)), baselineRoot);
        var b = NormalizeJsonNode(JsonNode.Parse(File.ReadAllText(candPath, Encoding.UTF8)), candidateRoot);
        if (!JsonNode.DeepEquals(a, b))
            errors.Add($"JSON 構造不一致: {rel}");
    }

    private static void CompareHtmlFile(string rel, string basePath, string candPath, string baselineRoot, string candidateRoot, List<string> errors)
    {
        var rawA = File.ReadAllText(basePath, Encoding.UTF8);
        var rawB = File.ReadAllText(candPath, Encoding.UTF8);

        CheckOfflineHtml(rel, rawB, errors);

        var (outerA, embeddedA) = SplitEmbeddedJson(rawA);
        var (outerB, embeddedB) = SplitEmbeddedJson(rawB);
        if ((embeddedA is null) != (embeddedB is null))
        {
            errors.Add($"HTML 埋め込み JSON の有無が不一致: {rel}");
            return;
        }
        if (embeddedA is not null && embeddedB is not null)
        {
            var jsonA = NormalizeJsonNode(JsonNode.Parse(embeddedA), baselineRoot);
            var jsonB = NormalizeJsonNode(JsonNode.Parse(embeddedB), candidateRoot);
            if (!JsonNode.DeepEquals(jsonA, jsonB))
                errors.Add($"HTML 埋め込み JSON 不一致: {rel}");
        }
        var normA = NormalizeHtmlOuter(outerA, baselineRoot);
        var normB = NormalizeHtmlOuter(outerB, candidateRoot);
        if (normA != normB)
        {
            var diffIdx = FirstDiffIndex(normA, normB);
            var snipA = normA.Substring(Math.Max(0, diffIdx - 40), Math.Min(120, normA.Length - Math.Max(0, diffIdx - 40)));
            var snipB = normB.Substring(Math.Max(0, diffIdx - 40), Math.Min(120, normB.Length - Math.Max(0, diffIdx - 40)));
            errors.Add($"HTML マークアップ不一致 ({rel} offset={diffIdx}):\n  baseline : {snipA}\n  candidate: {snipB}");
        }
    }

    private static void CheckOfflineHtml(string rel, string html, List<string> errors)
    {
        if (!html.Contains("Content-Security-Policy", StringComparison.Ordinal))
            errors.Add($"HTML に Content-Security-Policy がありません: {rel}");
        var (outer, _) = SplitEmbeddedJson(html);
        if (ExternalUrlPattern().IsMatch(outer))
            errors.Add($"HTML に外部 URL 参照が混入しています: {rel}");
    }

    private static (string Outer, string? EmbeddedJson) SplitEmbeddedJson(string html)
    {
        const string startTag = "<script type=\"application/json\" id=\"result\">";
        var start = html.IndexOf(startTag, StringComparison.Ordinal);
        if (start < 0) return (html, null);
        var jsonStart = start + startTag.Length;
        var end = html.IndexOf("</script>", jsonStart, StringComparison.Ordinal);
        if (end < 0) throw new InvalidDataException("埋め込み JSON の終了タグが見つかりません。");
        return (html[..jsonStart] + "<EMBEDDED_JSON>" + html[end..], html[jsonStart..end]);
    }

    private static string NormalizeHtmlOuter(string html, string root)
    {
        var text = ReplaceRootVariants(html, root);
        text = HtmlTimestampPattern().Replace(text, "<GENERATED_AT>");
        return text;
    }

    private static string NormalizePlainText(string text, string root)
    {
        var result = ReplaceRootVariants(text, root);
        result = result.Replace("\r\n", "\n", StringComparison.Ordinal);
        return result;
    }

    private static string ReplaceRootVariants(string text, string root)
    {
        var full = Path.GetFullPath(root);
        var slash = full.Replace('\\', '/');
        var variants = new[]
        {
            WebUtility.HtmlEncode(full).Replace("/", "&#47;", StringComparison.Ordinal),
            WebUtility.HtmlEncode(slash).Replace("/", "&#47;", StringComparison.Ordinal),
            WebUtility.HtmlEncode(full),
            WebUtility.HtmlEncode(slash),
            full.Replace("\\", "\\\\", StringComparison.Ordinal),
            full,
            slash,
        }.Distinct(StringComparer.Ordinal).OrderByDescending(v => v.Length);

        var result = text;
        foreach (var v in variants)
            if (v.Length > 0)
                result = result.Replace(v, "<ROOT>", StringComparison.Ordinal);
        return result;
    }

    private static JsonNode? NormalizeJsonNode(JsonNode? node, string root)
    {
        if (node is null) return null;
        if (node is JsonObject obj)
        {
            var copy = new JsonObject();
            foreach (var kv in obj)
            {
                if (kv.Key == "generated_at") copy[kv.Key] = "<GENERATED_AT>";
                else copy[kv.Key] = NormalizeJsonNode(kv.Value, root);
            }
            return copy;
        }
        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr) copy.Add(NormalizeJsonNode(item, root));
            return copy;
        }
        if (node is JsonValue val && val.TryGetValue<string>(out var str))
            return JsonValue.Create(ReplaceRootVariants(str, root));
        return node.DeepClone();
    }

    private static void ComparePngFile(string rel, string basePath, string candPath, List<string> errors)
    {
        using var a = Cv2.ImDecode(File.ReadAllBytes(basePath), ImreadModes.Unchanged);
        using var b = Cv2.ImDecode(File.ReadAllBytes(candPath), ImreadModes.Unchanged);
        if (a.Empty() || b.Empty()) { errors.Add($"PNG 復号失敗: {rel}"); return; }
        if (a.Size() != b.Size() || a.Type() != b.Type())
        {
            errors.Add($"PNG 寸法/形式不一致 ({rel}): baseline={a.Width}x{a.Height}/{a.Type()}, candidate={b.Width}x{b.Height}/{b.Type()}");
            return;
        }
        var maxDiff = Cv2.Norm(a, b, NormTypes.INF);
        if (maxDiff != 0)
            errors.Add($"PNG 画素不一致 ({rel}): max_diff={maxDiff}");
    }

    private static void ComparePdfFile(string rel, string basePath, string candPath, bool diffOnly, List<string> errors)
    {
        using (var sa = File.OpenRead(basePath))
        using (var sb = File.OpenRead(candPath))
        using (var docA = PdfDocument.Open(sa))
        using (var docB = PdfDocument.Open(sb))
        {
            if (docA.NumberOfPages != docB.NumberOfPages)
            {
                errors.Add($"PDF ページ数不一致 ({rel}): baseline={docA.NumberOfPages}, candidate={docB.NumberOfPages}");
                return;
            }
            for (var p = 1; p <= docA.NumberOfPages; p++)
            {
                var pa = docA.GetPage(p);
                var pb = docB.GetPage(p);
                if (Math.Abs(pa.Width - pb.Width) > 0.05 || Math.Abs(pa.Height - pb.Height) > 0.05)
                    errors.Add($"PDF 寸法不一致 ({rel} p{p}): baseline={pa.Width:F2}x{pa.Height:F2}, candidate={pb.Width:F2}x{pb.Height:F2}");
                var textA = diffOnly ? pa.Text : PdfHeaderTimestampPattern().Replace(pa.Text, "<PDF_DATE>");
                var textB = diffOnly ? pb.Text : PdfHeaderTimestampPattern().Replace(pb.Text, "<PDF_DATE>");
                if (textA != textB)
                    errors.Add($"PDF 抽出テキスト不一致 ({rel} p{p}):\n  baseline : {textA}\n  candidate: {textB}");
            }
        }

        using var readerA = PdfReader.Open(basePath);
        using var readerB = PdfReader.Open(candPath);
        if (readerA.PageCount != readerB.PageCount)
        {
            errors.Add($"PDFium ページ数不一致 ({rel}): baseline={readerA.PageCount}, candidate={readerB.PageCount}");
            return;
        }
        for (var p = 1; p <= readerA.PageCount; p++)
        {
            using var imgA = readerA.ReadPage(p, PdfCompareDpi);
            using var imgB = readerB.ReadPage(p, PdfCompareDpi);
            if (imgA.Pixels.Size() != imgB.Pixels.Size())
            {
                errors.Add($"PDF 描画サイズ不一致 ({rel} p{p}): baseline={imgA.Pixels.Width}x{imgA.Pixels.Height}, candidate={imgB.Pixels.Width}x{imgB.Pixels.Height}");
                continue;
            }
            using var matA = imgA.Pixels.Clone();
            using var matB = imgB.Pixels.Clone();
            if (!diffOnly)
            {
                // PdfPaper.cs:51 右上ヘッダの日時表示（Margin=37pt, y=37..57pt, 右端幅約 105pt）のみ最小矩形マスク。
                var scale = PdfCompareDpi / 72.0;
                var maskW = (int)Math.Ceiling(110 * scale);
                var maskH = (int)Math.Ceiling(22 * scale);
                var x = Math.Max(0, matA.Width - (int)Math.Ceiling(35 * scale) - maskW);
                var y = Math.Max(0, (int)Math.Floor(35 * scale));
                var rect = new Rect(x, y, Math.Min(maskW, matA.Width - x), Math.Min(maskH, matA.Height - y));
                Cv2.Rectangle(matA, rect, Scalar.White, -1);
                Cv2.Rectangle(matB, rect, Scalar.White, -1);
            }
            var maxDiff = Cv2.Norm(matA, matB, NormTypes.INF);
            if (maxDiff != 0)
                errors.Add($"PDF 描画画素不一致 ({rel} p{p}): max_diff={maxDiff}");
        }
    }

    private static int RunSelfTest(string[] args)
    {
        if (args.Length < 1) throw new ArgumentException("self-test には正常な出力ディレクトリ <runDir> が必要です。");
        var sourceDir = Path.GetFullPath(args[0]);
        var workRoot = Path.Combine(Path.GetTempPath(), "reportdiff-equiv-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);
        try
        {
            var baseDir = Path.Combine(workRoot, "base");
            CopyDirectory(sourceDir, baseDir);

            // 陽性対照: generated_at とルートパスだけ変えても同値合格すること
            var benignDir = Path.Combine(workRoot, "benign");
            CopyDirectory(sourceDir, benignDir);
            MutateFileText(Path.Combine(benignDir, "result.json"), s => JsonTimestampPattern().Replace(s, "\"generated_at\": \"2099-01-01T00:00:00+09:00\""));
            MutateFileText(Path.Combine(benignDir, "report.html"), s => HtmlTimestampPattern().Replace(s, "2099-01-01 00:00:00 +09:00"));
            var benignErrors = CompareDirectories(baseDir, benignDir, baseDir, benignDir, false);
            if (benignErrors.Count != 0)
                throw new InvalidOperationException("陽性対照（日時変更のみ）が誤失敗しました: " + string.Join("; ", benignErrors));

            var checks = new (string Name, Action<string> Corrupt)[]
            {
                ("JSON クラスタ改ざん（削除＋複製・画素数改変で件数一致）", dir =>
                {
                    var p = Path.Combine(dir, "result.json");
                    var doc = JsonNode.Parse(File.ReadAllText(p, Encoding.UTF8))!.AsObject();
                    var page = doc["pages"]!.AsArray().First(x => x!["clusters"]!.AsArray().Count > 0)!.AsObject();
                    var clusters = page["clusters"]!.AsArray();
                    if (clusters.Count >= 2)
                    {
                        var clone = clusters[0]!.DeepClone();
                        clusters.RemoveAt(1);
                        clusters.Add(clone);
                    }
                    else
                    {
                        clusters[0]!["pixels"] = clusters[0]!["pixels"]!.GetValue<int>() + 1;
                    }
                    File.WriteAllText(p, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
                }),
                ("PNG 1px 改変", dir =>
                {
                    var png = Directory.EnumerateFiles(dir, "*.png", SearchOption.AllDirectories).First();
                    using var mat = Cv2.ImDecode(File.ReadAllBytes(png), ImreadModes.Color);
                    var v = mat.At<Vec3b>(0, 0);
                    mat.Set(0, 0, new Vec3b((byte)(v.Item0 ^ 1), v.Item1, v.Item2));
                    Cv2.ImEncode(".png", mat, out var encoded);
                    File.WriteAllBytes(png, encoded);
                }),
                ("HTML アンカー参照改変", dir =>
                {
                    var p = Path.Combine(dir, "report.html");
                    MutateFileText(p, s => s.Replace("href=\"#pages\"", "href=\"#broken-anchor\"", StringComparison.Ordinal));
                }),
                ("HTML 外部 URL 混入", dir =>
                {
                    var p = Path.Combine(dir, "report.html");
                    MutateFileText(p, s => s.Replace("</main>", "<img src=\"https://example.invalid/x.png\"></main>", StringComparison.Ordinal));
                }),
                ("PDF 破損（別内容置換）", dir =>
                {
                    var pdf = Directory.EnumerateFiles(dir, "*.pdf", SearchOption.AllDirectories).First();
                    var bytes = File.ReadAllBytes(pdf);
                    // PDF 内の最終ページ末尾付近ではなく文字ストリーム／ヘッダを変えて検証させる
                    var alt = Path.Combine(dir, "corrupt-tmp.pdf");
                    using (var fs = File.Create(alt))
                    using (var doc = SkiaSharp.SKDocument.CreatePdf(fs))
                    {
                        using var canvas = doc.BeginPage(595, 842);
                        canvas.Clear(SkiaSharp.SKColors.White);
                        doc.EndPage();
                        doc.Close();
                    }
                    File.Copy(alt, pdf, overwrite: true);
                    File.Delete(alt);
                }),
                ("終了コード不一致", dir =>
                {
                    var p = Path.Combine(dir, "run-meta.json");
                    var obj = JsonNode.Parse(File.ReadAllText(p, Encoding.UTF8))!.AsObject();
                    obj["exit_code"] = (obj["exit_code"]?.GetValue<int>() ?? 0) + 1;
                    File.WriteAllText(p, obj.ToJsonString(), Encoding.UTF8);
                }),
            };

            foreach (var (name, corrupt) in checks)
            {
                var candDir = Path.Combine(workRoot, "fault-" + Guid.NewGuid().ToString("N"));
                CopyDirectory(sourceDir, candDir);
                corrupt(candDir);
                var errs = CompareDirectories(baseDir, candDir, baseDir, candDir, false);
                if (errs.Count == 0)
                    throw new InvalidOperationException($"故障注入テストで見逃しが発生しました: {name}");
                Console.WriteLine($"[equivalence self-test] 検出OK: {name} -> {errs[0]}");
            }
            Console.WriteLine($"[equivalence self-test] 全 {checks.Length + 1} 件成功");
            return 0;
        }
        finally
        {
            if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
        }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file);
            var target = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void MutateFileText(string path, Func<string, string> transform) =>
        File.WriteAllText(path, transform(File.ReadAllText(path, Encoding.UTF8)), Encoding.UTF8);

    private static int FirstDiffIndex(string a, string b)
    {
        var len = Math.Min(a.Length, b.Length);
        for (var i = 0; i < len; i++) if (a[i] != b[i]) return i;
        return len;
    }

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} [+-]\d{2}:\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTimestampPattern();

    [GeneratedRegex(@"""generated_at""\s*:\s*""[^""]+""", RegexOptions.CultureInvariant)]
    private static partial Regex JsonTimestampPattern();

    [GeneratedRegex(@"\d{4}/\d{2}/\d{2}\s+\d{2}:\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex PdfHeaderTimestampPattern();

    [GeneratedRegex(@"(?:https?://|(?:src|href)\s*=\s*[""']//)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExternalUrlPattern();
}
