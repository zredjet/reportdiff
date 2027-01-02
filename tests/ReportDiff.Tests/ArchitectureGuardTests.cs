using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Versioning;
using System.Text.Json;
using OpenCvSharp;
using PDFtoImage;
using ReportDiff.Cli;
using ReportDiff.Core;
using ReportDiff.Pdf;
using ReportDiff.Report;
using SkiaSharp;
using UglyToad.PdfPig;
using Xunit;

namespace ReportDiff.Tests;

public sealed class ArchitectureGuardTests
{
    private static readonly string[] NativeLibraryNamespaces =
    [
        "OpenCvSharp",
        "SkiaSharp",
        "UglyToad.PdfPig",
        "PDFtoImage",
    ];

    /// <summary>
    /// ネイティブ連携ライブラリに対して System.String 引数を渡してよい非ファイルパス API の明示的許可リスト。
    /// ファイルパスを受け取る新規オーバーロード（Mat.SaveImage / FileStorage / SKCodec.Create 等）は
    /// リスト外のため自動的に禁止される（既定拒否・許可リスト方式）。
    /// </summary>
    private static readonly HashSet<string> AllowedNativeStringSignatures = new(StringComparer.Ordinal)
    {
        // OpenCvSharp: 拡張子指定エンコード・画像内ラベル描画（ファイルパスではない）
        "OpenCvSharp.Cv2::ImEncode(System.String, OpenCvSharp.InputArray, System.Byte[]&, System.Int32[])",
        "OpenCvSharp.Cv2::ImEncode(System.String, OpenCvSharp.InputArray, System.Byte[]&, OpenCvSharp.ImageEncodingParam[])",
        "OpenCvSharp.Cv2::GetTextSize(System.String, OpenCvSharp.HersheyFonts, System.Double, System.Int32, System.Int32&)",
        "OpenCvSharp.Cv2::PutText(OpenCvSharp.InputOutputArray, System.String, OpenCvSharp.Point, OpenCvSharp.HersheyFonts, System.Double, OpenCvSharp.Scalar, System.Int32, OpenCvSharp.LineTypes, System.Boolean)",
        // SkiaSharp: テキスト計測・描画・フォントファミリ／文字検索・メタデータ（ファイルパスではない）
        "SkiaSharp.SKTypeface::FromFamilyName(System.String, SkiaSharp.SKFontStyle)",
        "SkiaSharp.SKTypeface::FromFamilyName(System.String)",
        "SkiaSharp.SKFontManager::MatchCharacter(System.String, System.String[], System.Char)",
        "SkiaSharp.SKFontManager::MatchCharacter(System.String, System.String[], System.Int32)",
        "SkiaSharp.SKCanvas::DrawText(System.String, System.Single, System.Single, SkiaSharp.SKFont, SkiaSharp.SKPaint)",
        "SkiaSharp.SKCanvas::DrawText(System.String, System.Single, System.Single, SkiaSharp.SKTextAlign, SkiaSharp.SKFont, SkiaSharp.SKPaint)",
        "SkiaSharp.SKFont::MeasureText(System.String, SkiaSharp.SKPaint)",
        "SkiaSharp.SKFont::ContainsGlyphs(System.String)",
        "SkiaSharp.SKFont::GetGlyphs(System.String)",
        "SkiaSharp.SKColor::Parse(System.String)",
        "SkiaSharp.SKDocumentPdfMetadata::set_Title(System.String)",
        "SkiaSharp.SKDocumentPdfMetadata::set_Creator(System.String)",
        // PDFtoImage: Stream 先頭 + 任意パスワード（ファイルパスではない）
        "PDFtoImage.Conversion::GetPageCount(System.IO.Stream, System.Boolean, System.String)",
        "PDFtoImage.Conversion::GetPageSize(System.IO.Stream, System.Index, System.Boolean, System.String)",
        "PDFtoImage.Conversion::ToImage(System.IO.Stream, System.Index, System.Boolean, System.String, PDFtoImage.RenderOptions)",
        // PdfPig: 辞書キー・名前トークン検索（ファイルパスではない）
        "UglyToad.PdfPig.Tokens.DictionaryToken::TryGet(UglyToad.PdfPig.Tokens.NameToken, !!0&)",
        "UglyToad.PdfPig.Tokens.NameToken::Create(System.String)",
        "UglyToad.PdfPig.Tokens.DictionaryToken::ContainsKey(System.String)",
        "UglyToad.PdfPig.Tokens.DictionaryToken::TryGet(System.String, UglyToad.PdfPig.Tokens.IToken&)",
    };

    [Fact]
    public void Product_assemblies_never_call_unapproved_native_string_apis()
    {
        var assemblies = new[]
        {
            typeof(PageComparer).Assembly,
            typeof(PdfReader).Assembly,
            typeof(ReportWriter).Assembly,
            typeof(CliApplication).Assembly,
        };

        var violations = new List<string>();
        foreach (var assembly in assemblies)
            violations.AddRange(FindUnapprovedNativeStringCalls(assembly.Location));

        Assert.True(violations.Count == 0, "未承認のネイティブ文字列 API 呼び出しを検出:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Il_scanner_detects_forbidden_native_path_apis_and_allows_safe_overloads()
    {
        // このテストアセンブリ内の意図的なダミー参照メソッド（未実行）を IL 走査して検出力を証明する。
        var hits = FindUnapprovedNativeStringCalls(typeof(ArchitectureGuardTests).Assembly.Location);
        Assert.Contains(hits, h => h.Contains("OpenCvSharp.Cv2::ImRead(System.String", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Contains("OpenCvSharp.Mat::.ctor(System.String", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Contains("OpenCvSharp.Mat::SaveImage(System.String", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Contains("OpenCvSharp.FileStorage::.ctor(System.String", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Contains("UglyToad.PdfPig.PdfDocument::Open(System.String", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Contains("SkiaSharp.SKBitmap::Decode(System.String", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Contains("SkiaSharp.SKFileWStream::.ctor(System.String", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Contains("SkiaSharp.SKFileStream::OpenStream(System.String", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Contains("SkiaSharp.SKCodec::Create(System.String", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Contains("SkiaSharp.SKFontManager::CreateTypeface(System.String", StringComparison.Ordinal));
        // Stream オーバーロード・明示許可した非パス API は誤検出しないこと
        Assert.DoesNotContain(hits, h => h.Contains("PdfDocument::Open(System.IO.Stream", StringComparison.Ordinal));
        Assert.DoesNotContain(hits, h => h.Contains("Conversion::GetPageCount(System.IO.Stream", StringComparison.Ordinal));
        Assert.DoesNotContain(hits, h => h.Contains("SKTypeface::FromFamilyName(System.String", StringComparison.Ordinal));
    }

    [Fact]
    public void Layered_dependency_boundaries_hold_at_assembly_and_project_graph_levels()
    {
        var coreForbidden = new[]
        {
            "ReportDiff.Pdf", "ReportDiff.Report", "reportdiff", "ReportDiff.Cli",
            "PDFtoImage", "bblanchon.PDFium", "UglyToad.PdfPig", "PdfPig", "SkiaSharp", "HarfBuzzSharp", "YamlDotNet"
        };
        var pdfForbidden = new[] { "ReportDiff.Report", "reportdiff", "ReportDiff.Cli", "YamlDotNet" };
        var reportForbidden = new[] { "ReportDiff.Pdf", "PDFtoImage", "bblanchon.PDFium", "reportdiff", "ReportDiff.Cli", "YamlDotNet" };

        AssertNoForbiddenDependencies(typeof(PageComparer).Assembly, "src/ReportDiff.Core", coreForbidden);
        AssertNoForbiddenDependencies(typeof(PdfReader).Assembly, "src/ReportDiff.Pdf", pdfForbidden);
        AssertNoForbiddenDependencies(typeof(ReportWriter).Assembly, "src/ReportDiff.Report", reportForbidden);
    }

    private static void AssertNoForbiddenDependencies(Assembly assembly, string projectDirRel, string[] forbiddenPrefixes)
    {
        var asmRefs = assembly.GetReferencedAssemblies().Select(a => a.Name ?? "").ToArray();
        foreach (var forbidden in forbiddenPrefixes)
            Assert.DoesNotContain(asmRefs, r => MatchesForbidden(r, forbidden));

        // 復元済み依存グラフ（project.assets.json）も検査し、未使用 PackageReference・推移的依存も逃さない。
        var repoRoot = FindRepoRoot();
        var assetsPath = Path.Combine(repoRoot, projectDirRel, "obj", "project.assets.json");
        Assert.True(File.Exists(assetsPath), $"project.assets.json が見つかりません: {assetsPath}");
        using var doc = JsonDocument.Parse(File.ReadAllText(assetsPath));
        var libNames = doc.RootElement.GetProperty("libraries").EnumerateObject()
            .Select(p => p.Name.Split('/')[0])
            .ToArray();
        foreach (var forbidden in forbiddenPrefixes)
            Assert.DoesNotContain(libNames, lib => MatchesForbidden(lib, forbidden));
    }

    private static bool MatchesForbidden(string name, string forbidden) =>
        forbidden.Equals("reportdiff", StringComparison.OrdinalIgnoreCase)
            ? name.Equals("reportdiff", StringComparison.OrdinalIgnoreCase)
            : name.Equals(forbidden, StringComparison.OrdinalIgnoreCase)
              || name.StartsWith(forbidden + ".", StringComparison.OrdinalIgnoreCase);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ReportDiff.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("リポジトリルート (ReportDiff.sln) を特定できませんでした。");
    }

    private static bool IsNativeLibraryType(string fullType) =>
        NativeLibraryNamespaces.Any(ns =>
            fullType.Equals(ns, StringComparison.Ordinal)
            || fullType.StartsWith(ns + ".", StringComparison.Ordinal));

    internal static List<string> FindUnapprovedNativeStringCalls(string assemblyPath)
    {
        var violations = new List<string>();
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var provider = new SimpleTypeProvider();
        var asmName = Path.GetFileName(assemblyPath);

        foreach (var handle in reader.MemberReferences)
        {
            var mr = reader.GetMemberReference(handle);
            if (mr.GetKind() != MemberReferenceKind.Method) continue;
            var parentType = ResolveParentTypeName(reader, mr.Parent);
            if (!IsNativeLibraryType(parentType)) continue;
            var methodName = reader.GetString(mr.Name);
            var sig = mr.DecodeMethodSignature(provider, null);
            if (!sig.ParameterTypes.Any(p => p == "System.String")) continue;
            var signatureKey = $"{parentType}::{methodName}({string.Join(", ", sig.ParameterTypes)})";
            if (!AllowedNativeStringSignatures.Contains(signatureKey))
                violations.Add($"{asmName}: {signatureKey}");
        }
        return violations;
    }

    private static string ResolveParentTypeName(MetadataReader reader, EntityHandle parent)
    {
        if (parent.Kind == HandleKind.TypeReference)
        {
            var tr = reader.GetTypeReference((TypeReferenceHandle)parent);
            var ns = reader.GetString(tr.Namespace);
            var name = reader.GetString(tr.Name);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }
        if (parent.Kind == HandleKind.TypeDefinition)
        {
            var td = reader.GetTypeDefinition((TypeDefinitionHandle)parent);
            var ns = reader.GetString(td.Namespace);
            var name = reader.GetString(td.Name);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }
        return "";
    }

    // 実行はせず、IL MemberRef 検出力の自己テスト用にコンパイル時参照だけを残す。
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macOS")]
    private static void SyntheticForbiddenCallsForSelfTestOnly(string dummyPath, Stream dummyStream)
    {
        if (dummyPath.Length == -1)
        {
            using var _1 = Cv2.ImRead(dummyPath);
            using var _2 = new Mat(dummyPath);
            _ = _2.SaveImage(dummyPath);
            using var _3 = new FileStorage(dummyPath, FileStorage.Modes.Read);
            using var _4 = PdfDocument.Open(dummyPath);
            using var _5 = SKBitmap.Decode(dummyPath);
            using var _6 = new SKFileWStream(dummyPath);
            using var _7 = SKFileStream.OpenStream(dummyPath);
            using var _8 = SKCodec.Create(dummyPath);
            using var _9 = SKFontManager.Default.CreateTypeface(dummyPath);
            // 安全な非パス／ストリーム呼び出し（誤検出されないことを確認）
            using var _10 = PdfDocument.Open(dummyStream);
            var _11 = Conversion.GetPageCount(dummyStream, leaveOpen: true);
            using var _12 = SKTypeface.FromFamilyName(dummyPath);
            _ = (_1, _2, _3, _4, _5, _6, _7, _8, _9, _10, _11, _12);
        }
    }

    private sealed class SimpleTypeProvider : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
        {
            PrimitiveTypeCode.String => "System.String",
            PrimitiveTypeCode.Char => "System.Char",
            PrimitiveTypeCode.Int32 => "System.Int32",
            PrimitiveTypeCode.Single => "System.Single",
            PrimitiveTypeCode.Double => "System.Double",
            PrimitiveTypeCode.Boolean => "System.Boolean",
            PrimitiveTypeCode.Byte => "System.Byte",
            PrimitiveTypeCode.Void => "System.Void",
            _ => typeCode.ToString()
        };
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var td = reader.GetTypeDefinition(handle);
            var ns = reader.GetString(td.Namespace);
            var name = reader.GetString(td.Name);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var tr = reader.GetTypeReference(handle);
            var ns = reader.GetString(tr.Namespace);
            var name = reader.GetString(tr.Name);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[,]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPinnedType(string elementType) => elementType;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
            $"{genericType}<{string.Join(",", typeArguments)}>";
        public string GetGenericMethodParameter(object? genericContext, int index) => $"!!{index}";
        public string GetGenericTypeParameter(object? genericContext, int index) => $"!{index}";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    }
}
