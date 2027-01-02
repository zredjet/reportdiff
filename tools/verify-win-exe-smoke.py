#!/usr/bin/env python3
"""出荷バイナリ（Windows 単一 exe / 展開 ZIP またはローカル CLI）の契約スモーク検証ツール。"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time
import zipfile

ROOT = Path(__file__).resolve().parents[1]
EXTERNAL_URL_RE = re.compile(
    r"""(?:https?://|@import\b|url\(\s*["']?//|(?:src|href)\s*=\s*["']?//)""",
    re.IGNORECASE,
)
MEDIABOX_RE = re.compile(
    rb"/MediaBox\s*\[\s*(-?[0-9.]+)\s+(-?[0-9.]+)\s+(-?[0-9.]+)\s+(-?[0-9.]+)\s*\]"
)
PAGE_OBJ_RE = re.compile(rb"/Type\s*/Page\b(?!s)")
CSP_META_RE = re.compile(
    r"""<meta\b[^>]*http-equiv\s*=\s*["']?Content-Security-Policy["']?[^>]*content\s*=\s*(?:"([^"]+)"|'([^']+)')""",
    re.IGNORECASE,
)
CSP_META_REV_RE = re.compile(
    r"""<meta\b[^>]*content\s*=\s*(?:"([^"]+)"|'([^']+)')[^>]*http-equiv\s*=\s*["']?Content-Security-Policy["']?""",
    re.IGNORECASE,
)
PDF_FAILURE_WARNING_CODES = {
    "FONT_INSPECTION_INCOMPLETE",
    "TEXT_ANNOTATION_FAILED",
    "TEXT_EXTRACTION_FAILED",
}


def configure_stdio_utf8() -> None:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="replace")


def build_minimal_pdf_bytes(text: str = "ReportDiff") -> bytes:
    """外部ファイル非依存で PDFium / PdfPig を起動できる最小の有効な 1 ページ PDF を生成する。"""
    escaped = text.replace("\\", "\\\\").replace("(", "\\(").replace(")", "\\)")
    content = f"BT /F1 18 Tf 20 100 Td ({escaped}) Tj ET".encode("ascii")
    objects = [
        b"1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n",
        b"2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
        b"3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 240 200] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>\nendobj\n",
        b"4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n",
        b"5 0 obj\n<< /Length " + str(len(content)).encode("ascii") + b" >>\nstream\n" + content + b"\nendstream\nendobj\n",
    ]
    out = bytearray(b"%PDF-1.4\n")
    offsets = [0]
    for obj in objects:
        offsets.append(len(out))
        out.extend(obj)
    xref_pos = len(out)
    out.extend(f"xref\n0 {len(objects) + 1}\n0000000000 65535 f \n".encode("ascii"))
    for off in offsets[1:]:
        out.extend(f"{off:010d} 00000 n \n".encode("ascii"))
    out.extend(
        f"trailer\n<< /Size {len(objects) + 1} /Root 1 0 R >>\nstartxref\n{xref_pos}\n%%EOF\n".encode("ascii")
    )
    return bytes(out)


def check_pdf_a4(pdf_path: Path, landscape: bool) -> dict[str, object]:
    data = pdf_path.read_bytes()
    if not data.startswith(b"%PDF-"):
        raise AssertionError(f"PDF ヘッダがありません: {pdf_path}")
    page_objs = PAGE_OBJ_RE.findall(data)
    boxes = MEDIABOX_RE.findall(data)
    if not boxes or not page_objs:
        raise AssertionError(f"PDF に /Type /Page または /MediaBox が見つかりません: {pdf_path}")
    if len(boxes) != len(page_objs):
        raise AssertionError(
            f"PDF のページ数 ({len(page_objs)}) と /MediaBox 件数 ({len(boxes)}) が一致しません: {pdf_path}"
        )
    # A4 = 595.28 x 841.89 pt
    exp_w, exp_h = (841.89, 595.28) if landscape else (595.28, 841.89)
    for x0, y0, x1, y1 in boxes:
        w = float(x1) - float(x0)
        h = float(y1) - float(y0)
        if abs(w - exp_w) > 2.0 or abs(h - exp_h) > 2.0:
            raise AssertionError(
                f"A4 {'横' if landscape else '縦'} 寸法と一致しません ({pdf_path}): {w:.2f}x{h:.2f} pt"
            )
    return {"pages": len(boxes), "size_bytes": len(data)}


def check_offline_html(html_path: Path) -> None:
    text = html_path.read_text(encoding="utf-8")
    # 埋め込み JSON と HTML コメントを先に除外し、本文の CSP・外部参照を厳密検査する
    outer = re.sub(r'<script type="application/json" id="result">.*?</script>', "", text, flags=re.DOTALL)
    outer_no_comments = re.sub(r"<!--.*?-->", "", outer, flags=re.DOTALL)
    m = CSP_META_RE.search(outer_no_comments) or CSP_META_REV_RE.search(outer_no_comments)
    policy = (m.group(1) or m.group(2) or "") if m else ""
    if "default-src 'none'" not in policy.lower():
        raise AssertionError(f"有効な CSP メタタグ (default-src 'none') がありません: {html_path}")
    if EXTERNAL_URL_RE.search(outer_no_comments):
        raise AssertionError(f"HTML に外部参照/@import が含まれています: {html_path}")


def invoke_cli(cmd_prefix: list[str], args: list[str], cwd: Path) -> tuple[int, str, str, float]:
    t0 = time.monotonic()
    proc = subprocess.run(
        [*cmd_prefix, *args],
        cwd=cwd,
        capture_output=True,
        check=False,
    )
    elapsed = round(time.monotonic() - t0, 3)
    try:
        stdout = proc.stdout.decode("utf-8")
        stderr = proc.stderr.decode("utf-8")
    except UnicodeDecodeError as exc:
        raise AssertionError(f"CLI 出力が正当な UTF-8 ではありません ({args}): {exc}") from exc
    return proc.returncode, stdout, stderr, elapsed


def run_smoke_suite(cmd_prefix: list[str], require_pdf: bool, checks_out: list[dict[str, object]]) -> None:
    golden = ROOT / "reference/golden"

    with tempfile.TemporaryDirectory(prefix="reportdiff-smoke-", ignore_cleanup_errors=True) as tmp:
        base = Path(tmp)
        # 日本語＋空白を含むパスでルール 5（ネイティブ層へのパス直渡し禁止）を実動作検証
        in_dir = base / "入力 テスト"
        in_dir.mkdir(parents=True)
        same_a = in_dir / "基準 帳票A.png"
        same_b = in_dir / "比較 帳票B.png"
        diff_a = in_dir / "改訂前 帳票.png"
        diff_b = in_dir / "改訂後 帳票.png"
        shutil.copy2(golden / "I01_a.png", same_a)
        shutil.copy2(golden / "I01_b.png", same_b)
        shutil.copy2(golden / "D01_a.png", diff_a)
        shutil.copy2(golden / "D01_b.png", diff_b)

        # 1. --version 起動時間チェック
        code, out, err, elapsed = invoke_cli(cmd_prefix, ["--version"], base)
        if code != 0 or "reportdiff" not in out.lower():
            raise AssertionError(f"--version が失敗しました: code={code}, out={out!r}, err={err!r}")
        checks_out.append({"name": "version", "ok": True, "elapsed_sec": elapsed, "output": out.strip()})

        # 2. 不正引数 -> 終了コード 2 + 日本語エラーメッセージ（厳密 UTF-8）
        code, out, err, elapsed = invoke_cli(cmd_prefix, ["unknown-command"], base)
        if code != 2 or "エラー:" not in err or "使い方:" not in err:
            raise AssertionError(f"不正引数が期待どおりの日本語終了コード 2 になりませんでした: code={code}, err={err!r}")
        checks_out.append({"name": "invalid_args_exit_2", "ok": True, "elapsed_sec": elapsed})

        # 3. 日本語＋空白パスで一致比較 -> 終了コード 0 + オフライン HTML
        out_same = base / "出力 先" / "一致 結果"
        code, out, err, elapsed = invoke_cli(cmd_prefix, ["compare", str(same_a), str(same_b), "--out", str(out_same)], base)
        if code != 0:
            raise AssertionError(f"一致比較が失敗しました: code={code}, err={err!r}")
        doc_same = json.loads((out_same / "result.json").read_text(encoding="utf-8"))
        if doc_same["summary"]["status"] != "same":
            raise AssertionError(f"status が same ではありません: {doc_same['summary']}")
        check_offline_html(out_same / "report.html")
        checks_out.append({"name": "japanese_path_same", "ok": True, "elapsed_sec": elapsed})

        # 4. 日本語＋空白パスで相違比較＋印刷用 PDF（縦・横）＋diff-only
        out_diff = base / "出力 先" / "相違 結果"
        code, out, err, elapsed = invoke_cli(
            cmd_prefix,
            ["compare", str(diff_a), str(diff_b), "--pdf", "portrait", "--out", str(out_diff)],
            base,
        )
        pdf_status = "verified"
        if code == 2 and "日本語フォント" in err and not require_pdf:
            # 日本語フォント未導入環境: 失敗時に出力を残さない契約 + HTML のみ経路 & --diff-only を独立検証
            pdf_status = "missing_japanese_font"
            if out_diff.exists():
                raise AssertionError(f"フォント未導入エラー時に出力ディレクトリが残りました: {out_diff}")
            out_diff_html = base / "出力 先" / "相違 結果HTML"
            code2, out2, err2, elapsed = invoke_cli(
                cmd_prefix,
                ["compare", str(diff_a), str(diff_b), "--out", str(out_diff_html)],
                base,
            )
            if code2 != 1:
                raise AssertionError(f"相違比較（HTML のみ）が失敗しました: code={code2}, err={err2!r}")
            doc_diff = json.loads((out_diff_html / "result.json").read_text(encoding="utf-8"))
            if doc_diff["summary"]["status"] != "different" or doc_diff["summary"]["clusters"] < 1:
                raise AssertionError(f"相違サマリー（HTML のみ）が不正です: {doc_diff['summary']}")
            check_offline_html(out_diff_html / "report.html")
            checks_out.append({"name": "japanese_path_diff_pdf_portrait", "ok": True, "pdf_status": pdf_status, "elapsed_sec": elapsed})

            out_diff_only = base / "出力 先" / "差分一覧 HTML"
            code_d, out_d, err_d, elapsed_d = invoke_cli(
                cmd_prefix,
                ["compare", str(diff_a), str(diff_b), "--diff-only", "--out", str(out_diff_only)],
                base,
            )
            if code_d != 1:
                raise AssertionError(f"差分一覧（HTML のみ）が失敗しました: code={code_d}, err={err_d!r}")
            check_offline_html(out_diff_only / "report.html")
            checks_out.append({"name": "diff_only_html_fallback", "ok": True, "pdf_status": pdf_status, "elapsed_sec": elapsed_d})
        else:
            if code != 1:
                raise AssertionError(f"相違比較＋PDF縦が失敗しました: code={code}, err={err!r}")
            doc_diff = json.loads((out_diff / "result.json").read_text(encoding="utf-8"))
            if doc_diff["summary"]["status"] != "different" or doc_diff["summary"]["clusters"] < 1:
                raise AssertionError(f"相違サマリーが不正です: {doc_diff['summary']}")
            check_offline_html(out_diff / "report.html")
            pdf_info = check_pdf_a4(out_diff / "report.pdf", landscape=False)
            checks_out.append({"name": "japanese_path_diff_pdf_portrait", "ok": True, "pdf_status": pdf_status, **pdf_info, "elapsed_sec": elapsed})

            # 横向き diff-only
            out_land = base / "出力 先" / "差分一覧 横"
            code_l, out_l, err_l, elapsed_l = invoke_cli(
                cmd_prefix,
                ["compare", str(diff_a), str(diff_b), "--diff-only", "--pdf", "landscape", "--out", str(out_land)],
                base,
            )
            if code_l != 1:
                raise AssertionError(f"差分一覧＋PDF横が失敗しました: code={code_l}, err={err_l!r}")
            check_offline_html(out_land / "report.html")
            pdf_l_info = check_pdf_a4(out_land / "report.pdf", landscape=True)
            checks_out.append({"name": "diff_only_pdf_landscape", "ok": True, **pdf_l_info, "elapsed_sec": elapsed_l})

        # 5. 日本語＋空白パスの PDF 入力比較（文字差分ありで PDFium 描画 + PdfPig 単語抽出・フォント検査を実動作検証）
        pdf_a = in_dir / "入力 帳票A.pdf"
        pdf_b = in_dir / "比較 帳票B.pdf"
        pdf_a.write_bytes(build_minimal_pdf_bytes("ReportDiff 1000"))
        pdf_b.write_bytes(build_minimal_pdf_bytes("ReportDiff 2000"))
        out_pdf_cmp = base / "出力 先" / "PDF 比較結果"
        code, out, err, elapsed = invoke_cli(
            cmd_prefix,
            ["compare", str(pdf_a), str(pdf_b), "--dpi", "150", "--out", str(out_pdf_cmp)],
            base,
        )
        if code != 1:
            raise AssertionError(f"PDF 入力比較が失敗しました: code={code}, err={err!r}")
        doc_pdf = json.loads((out_pdf_cmp / "result.json").read_text(encoding="utf-8"))
        pages = doc_pdf.get("pages", [])
        if doc_pdf["summary"]["status"] != "different" or len(pages) != 1 or doc_pdf["summary"]["clusters"] < 1:
            raise AssertionError(f"PDF 入力比較の要約が不正です: summary={doc_pdf['summary']}, pages={len(pages)}")
        bad_warnings = [w for w in doc_pdf.get("warnings", []) if w.get("code") in PDF_FAILURE_WARNING_CODES]
        if bad_warnings:
            raise AssertionError(f"PDF 入力比較で PdfPig 検査失敗警告が発生しました: {bad_warnings}")
        clusters = pages[0].get("clusters", [])
        texts_a = " ".join((c.get("text_a") or "") for c in clusters)
        texts_b = " ".join((c.get("text_b") or "") for c in clusters)
        if "1000" not in texts_a or "2000" not in texts_b:
            raise AssertionError(f"PdfPig テキスト注釈に期待文字が含まれません: text_a={texts_a!r}, text_b={texts_b!r}")
        check_offline_html(out_pdf_cmp / "report.html")
        checks_out.append({"name": "japanese_path_pdf_input_text", "ok": True, "pages": len(pages), "elapsed_sec": elapsed})

        # 6. compare-dir フォルダ比較
        dir_a = base / "フォルダ A"
        dir_b = base / "フォルダ B"
        dir_a.mkdir()
        dir_b.mkdir()
        shutil.copy2(golden / "I01_a.png", dir_a / "01_一致.png")
        shutil.copy2(golden / "I01_b.png", dir_b / "01_一致.png")
        shutil.copy2(golden / "D01_a.png", dir_a / "02_相違.png")
        shutil.copy2(golden / "D01_b.png", dir_b / "02_相違.png")
        out_dir = base / "出力 先" / "フォルダ比較"
        code, out, err, elapsed = invoke_cli(cmd_prefix, ["compare-dir", str(dir_a), str(dir_b), "--out", str(out_dir)], base)
        if code != 1:
            raise AssertionError(f"compare-dir が失敗しました: code={code}, err={err!r}")
        idx = json.loads((out_dir / "index.json").read_text(encoding="utf-8"))
        if idx["summary"]["same"] != 1 or idx["summary"]["different"] != 1:
            raise AssertionError(f"compare-dir 要約が不正です: {idx['summary']}")
        check_offline_html(out_dir / "index.html")
        checks_out.append({"name": "compare_dir_japanese", "ok": True, "elapsed_sec": elapsed})


def write_evidence(out_dir: Path, evidence: dict[str, object]) -> None:
    out = out_dir.resolve()
    out.mkdir(parents=True, exist_ok=True)
    (out / "smoke-report.json").write_text(json.dumps(evidence, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    lines = [
        "# 出荷契約スモーク検証結果",
        "",
        f"- ステータス: `{evidence.get('status', 'unknown')}`",
        f"- モード: `{evidence.get('mode', 'unknown')}`",
    ]
    if "exe_size_bytes" in evidence:
        lines.append(f"- exe サイズ: {evidence['exe_size_bytes']:,} bytes")
    if "zip_size_bytes" in evidence:
        lines.append(f"- ZIP サイズ: {evidence['zip_size_bytes']:,} bytes")
    if evidence.get("error"):
        lines.append(f"- エラー: `{evidence['error']}`")
    lines.append("")
    lines.append("| 検証項目 | 結果 | 所要時間 |")
    lines.append("| :--- | :--- | ---: |")
    for chk in evidence.get("smoke", {}).get("checks", []):
        status = chk.get("pdf_status", "OK")
        lines.append(f"| `{chk['name']}` | {status} | {chk['elapsed_sec']}s |")
    (out / "smoke-summary.md").write_text("\n".join(lines) + "\n", encoding="utf-8")


def main(argv: list[str] | None = None) -> int:
    configure_stdio_utf8()
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--publish-win", action="store_true", help="win-x64 publish -> package-win.py -> 展開 ZIP の exe を検証")
    parser.add_argument("--exe", type=Path, default=None, help="直接起動する実行ファイル")
    parser.add_argument("--cli-dll", type=Path, default=None, help="dotnet 経由で起動する reportdiff.dll")
    parser.add_argument("--require-pdf", action="store_true", help="日本語フォント不在での PDF スキップを許さず失敗にする")
    parser.add_argument("--out-dir", type=Path, default=None, help="JSON/Markdown 証跡の出力先")
    args = parser.parse_args(argv)

    checks: list[dict[str, object]] = []
    evidence: dict[str, object] = {"status": "failed", "smoke": {"checks": checks}}

    try:
        if args.publish_win:
            evidence["mode"] = "win-x64-packaged-exe"
            with tempfile.TemporaryDirectory(prefix="reportdiff-win-publish-", ignore_cleanup_errors=True) as tmp:
                tmp_path = Path(tmp)
                pub_dir = tmp_path / "publish"
                zip_path = tmp_path / "reportdiff-win-x64.zip"
                extract_dir = tmp_path / "extracted"

                subprocess.run(
                    ["dotnet", "publish", "src/ReportDiff.Cli/ReportDiff.Cli.csproj", "-p:PublishProfile=win-x64", "-o", str(pub_dir)],
                    cwd=ROOT,
                    check=True,
                )
                exe_path = pub_dir / "reportdiff.exe"
                subprocess.run(
                    [sys.executable, str(ROOT / "tools/package-win.py"), str(exe_path), str(zip_path)],
                    cwd=ROOT,
                    check=True,
                )
                with zipfile.ZipFile(zip_path) as zf:
                    zf.extractall(extract_dir)
                unpacked_exe = extract_dir / "reportdiff.exe"
                evidence["exe_size_bytes"] = unpacked_exe.stat().st_size
                evidence["zip_size_bytes"] = zip_path.stat().st_size
                run_smoke_suite([str(unpacked_exe)], require_pdf=args.require_pdf, checks_out=checks)
        elif args.exe is not None:
            evidence["mode"] = "exe"
            evidence["exe_size_bytes"] = args.exe.stat().st_size
            run_smoke_suite([str(args.exe.resolve())], require_pdf=args.require_pdf, checks_out=checks)
        else:
            dll = args.cli_dll or (ROOT / "src/ReportDiff.Cli/bin/Release/net10.0/reportdiff.dll")
            evidence["mode"] = "cli-dll"
            evidence["cli_dll"] = str(dll)
            run_smoke_suite(["dotnet", str(dll.resolve())], require_pdf=args.require_pdf, checks_out=checks)

        evidence["status"] = "passed"
        print(f"[smoke] 全 {len(checks)} 項目合格 ({evidence['mode']})")
        return 0
    except Exception as exc:
        evidence["error"] = f"{type(exc).__name__}: {exc}"
        print(f"[smoke] 失敗 ({evidence.get('mode')}): {evidence['error']}", file=sys.stderr)
        return 1
    finally:
        if args.out_dir is not None:
            write_evidence(args.out_dir, evidence)


if __name__ == "__main__":
    raise SystemExit(main())
