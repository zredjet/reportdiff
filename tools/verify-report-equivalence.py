#!/usr/bin/env python3
"""基準バイナリと候補バイナリの全経路出力（JSON / HTML / PNG / 印刷用 PDF / 終了コード）同値検証ツール。"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
DEFAULT_EQUIV_DLL = ROOT / "tools/ReportDiff.Equivalence/bin/Release/net10.0/ReportDiff.Equivalence.dll"
DEFAULT_CANDIDATE_DLL = ROOT / "src/ReportDiff.Cli/bin/Release/net10.0/reportdiff.dll"


def configure_stdio_utf8() -> None:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="replace")


def run_cli(cli_dll: Path, args: list[str], cwd: Path, out_dir: Path) -> None:
    proc = subprocess.run(
        ["dotnet", str(cli_dll), *args],
        cwd=cwd,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        check=False,
    )
    out_dir.mkdir(parents=True, exist_ok=True)
    meta = {
        "exit_code": proc.returncode,
        "stdout": proc.stdout,
        "stderr": proc.stderr,
    }
    (out_dir / "run-meta.json").write_text(
        json.dumps(meta, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
    )


def prepare_scenarios(stage_root: Path) -> list[dict[str, object]]:
    """合成フィクスチャだけを stage_root 配下へ相対配置し、全 5 経路＋ディレクトリ＋PDF シナリオを組み立てる。"""
    inputs = stage_root / "inputs"
    inputs.mkdir(parents=True, exist_ok=True)

    golden = ROOT / "reference/golden"
    fixtures = ROOT / "tests/ReportDiff.Tests/Fixtures"

    # 1. 通常一致・相違・サイズ差・raw_overlay・印刷用 PDF・diff-only
    shutil.copy2(golden / "I01_a.png", inputs / "same_a.png")
    shutil.copy2(golden / "I01_b.png", inputs / "same_b.png")
    shutil.copy2(golden / "D01_a.png", inputs / "diff_a.png")
    shutil.copy2(golden / "D01_b.png", inputs / "diff_b.png")
    shutil.copy2(golden / "S01_a.png", inputs / "size_a.png")
    shutil.copy2(golden / "S01_b.png", inputs / "size_b.png")

    # 2. 行整列・ページ送り・片側ページ・アンカー統合
    shutil.copy2(fixtures / "page-flow/R10/a.pdf", inputs / "flow_r10_a.pdf")
    shutil.copy2(fixtures / "page-flow/R10/b.pdf", inputs / "flow_r10_b.pdf")
    shutil.copy2(fixtures / "page-flow/R11/a.pdf", inputs / "flow_r11_a.pdf")
    shutil.copy2(fixtures / "page-flow/R11/b.pdf", inputs / "flow_r11_b.pdf")
    shutil.copy2(fixtures / "page-flow-anchored-acceptance/context/a.pdf", inputs / "anchored_a.pdf")
    shutil.copy2(fixtures / "page-flow-anchored-acceptance/context/b.pdf", inputs / "anchored_b.pdf")

    # 3. フォルダ比較用ペア（一致・相違・片側のみ・大文字小文字差異）
    dir_a = inputs / "batch_a"
    dir_b = inputs / "batch_b"
    dir_a.mkdir()
    dir_b.mkdir()
    shutil.copy2(golden / "I01_a.png", dir_a / "01_same.png")
    shutil.copy2(golden / "I01_b.png", dir_b / "01_same.png")
    shutil.copy2(golden / "D01_a.png", dir_a / "02_diff.png")
    shutil.copy2(golden / "D01_b.png", dir_b / "02_diff.png")
    shutil.copy2(golden / "I01_a.png", dir_a / "03_only_a.png")
    shutil.copy2(golden / "I01_a.png", dir_a / "04_case.png")
    shutil.copy2(golden / "I01_b.png", dir_b / "04_Case.png")

    # 設定 YAML 群
    cfg_raw = inputs / "raw.yaml"
    cfg_raw.write_text("report:\n  raw_overlay: true\nalign:\n  enabled: true\n", encoding="utf-8")

    cfg_region = inputs / "regions.yaml"
    cfg_region.write_text(
        "regions:\n"
        "  - name: ignore_header\n"
        "    page: 1\n"
        "    mode: exclude\n"
        "    x: 0\n"
        "    y: 0\n"
        "    w: 20\n"
        "    h: 10\n"
        "  - name: strict_body\n"
        "    page: 1\n"
        "    mode: compare\n"
        "    x: 0\n"
        "    y: 10\n"
        "    w: 150\n"
        "    h: 150\n"
        "    profile: strict\n",
        encoding="utf-8",
    )

    cfg_rows = inputs / "rows.yaml"
    cfg_rows.write_text("rows:\n  enabled: true\n  carry_enabled: false\nreport:\n  raw_overlay: true\n", encoding="utf-8")

    cfg_flow = inputs / "flow.yaml"
    cfg_flow.write_text("rows:\n  enabled: true\n  carry_enabled: true\nreport:\n  raw_overlay: true\n", encoding="utf-8")

    return [
        {
            "name": "normal-same",
            "args": ["compare", "inputs/same_a.png", "inputs/same_b.png", "--out", "{out}"],
            "diff_only": False,
        },
        {
            "name": "normal-diff-pdf-portrait",
            "args": ["compare", "inputs/diff_a.png", "inputs/diff_b.png", "--config", "inputs/raw.yaml", "--pdf", "portrait", "--out", "{out}"],
            "diff_only": False,
        },
        {
            "name": "normal-diff-only-landscape",
            "args": ["compare", "inputs/diff_a.png", "inputs/diff_b.png", "--diff-only", "--group-repeats", "--highlight-text", "--pdf", "landscape", "--out", "{out}"],
            "diff_only": True,
        },
        {
            "name": "size-mismatch",
            "args": ["compare", "inputs/size_a.png", "inputs/size_b.png", "--pdf", "portrait", "--out", "{out}"],
            "diff_only": False,
        },
        {
            "name": "pages-subset-pdf",
            "args": ["compare", "inputs/flow_r10_a.pdf", "inputs/flow_r10_b.pdf", "--pages", "1", "--pdf", "portrait", "--out", "{out}"],
            "diff_only": False,
        },
        {
            "name": "unpaired-pages-pdf",
            "args": ["compare", "inputs/flow_r11_a.pdf", "inputs/flow_r11_b.pdf", "--pdf", "portrait", "--out", "{out}"],
            "diff_only": False,
        },
        {
            "name": "regions-active",
            "args": ["compare", "inputs/diff_a.png", "inputs/diff_b.png", "--config", "inputs/regions.yaml", "--pdf", "portrait", "--out", "{out}"],
            "diff_only": False,
        },
        {
            "name": "regions-audit",
            "args": ["compare", "inputs/diff_a.png", "inputs/diff_b.png", "--config", "inputs/regions.yaml", "--no-regions", "--out", "{out}"],
            "diff_only": False,
        },
        {
            "name": "rows-only",
            "args": ["compare", "inputs/flow_r10_a.pdf", "inputs/flow_r10_b.pdf", "--config", "inputs/rows.yaml", "--pdf", "portrait", "--out", "{out}"],
            "diff_only": False,
        },
        {
            "name": "page-flow",
            "args": ["compare", "inputs/flow_r10_a.pdf", "inputs/flow_r10_b.pdf", "--config", "inputs/flow.yaml", "--pdf", "portrait", "--out", "{out}"],
            "diff_only": False,
        },
        {
            "name": "page-flow-diff-only",
            "args": ["compare", "inputs/flow_r10_a.pdf", "inputs/flow_r10_b.pdf", "--config", "inputs/flow.yaml", "--diff-only", "--group-repeats", "--highlight-text", "--pdf", "landscape", "--out", "{out}"],
            "diff_only": True,
        },
        {
            "name": "anchored",
            "args": ["compare", "inputs/anchored_a.pdf", "inputs/anchored_b.pdf", "--config", "inputs/flow.yaml", "--pdf", "portrait", "--out", "{out}"],
            "diff_only": False,
        },
        {
            "name": "directory-compare",
            "args": ["compare-dir", "inputs/batch_a", "inputs/batch_b", "--pdf", "portrait", "--out", "{out}"],
            "diff_only": False,
        },
    ]


def build_baseline_from_ref(git_ref: str, dest_dir: Path) -> Path:
    wt = dest_dir / "wt"
    subprocess.run(["git", "worktree", "add", "--detach", str(wt), git_ref], cwd=ROOT, check=True)
    try:
        src_pkgs = ROOT / "out/packages"
        dst_pkgs = wt / "out/packages"
        dst_pkgs.parent.mkdir(parents=True, exist_ok=True)
        if src_pkgs.exists():
            shutil.copytree(src_pkgs, dst_pkgs, dirs_exist_ok=True)
        else:
            dst_pkgs.mkdir(parents=True, exist_ok=True)
        subprocess.run(
            ["dotnet", "build", str(wt / "src/ReportDiff.Cli/ReportDiff.Cli.csproj"), "-c", "Release"],
            cwd=wt,
            check=True,
        )
        frozen = dest_dir / "baseline-cli"
        shutil.copytree(wt / "src/ReportDiff.Cli/bin/Release/net10.0", frozen)
        return frozen / "reportdiff.dll"
    finally:
        subprocess.run(["git", "worktree", "remove", "--force", str(wt)], cwd=ROOT, check=False)


def main(argv: list[str] | None = None) -> int:
    configure_stdio_utf8()
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline-cli", type=Path, default=None, help="基準 reportdiff.dll のパス")
    parser.add_argument("--baseline-ref", default=None, help="基準ビルド元の git ref（--baseline-cli 未指定時に使用）")
    parser.add_argument("--self-compare", action="store_true", help="明示的に候補バイナリ同士を比較する（既定では無音自己比較を拒否）")
    parser.add_argument("--candidate-cli", type=Path, default=DEFAULT_CANDIDATE_DLL)
    parser.add_argument("--equivalence-dll", type=Path, default=DEFAULT_EQUIV_DLL)
    parser.add_argument("--skip-self-test", action="store_true")
    args = parser.parse_args(argv)

    if args.baseline_cli is None and not args.baseline_ref and not args.self_compare:
        print(
            "[verify-equiv] --baseline-cli または --baseline-ref を指定してください（自己比較は --self-compare を明示）。",
            file=sys.stderr,
        )
        return 2

    if not args.equivalence_dll.exists():
        print(f"[verify-equiv] Equivalence DLL が見つかりません: {args.equivalence_dll}", file=sys.stderr)
        return 1
    if not args.candidate_cli.exists():
        print(f"[verify-equiv] 候補 CLI DLL が見つかりません: {args.candidate_cli}", file=sys.stderr)
        return 1

    with tempfile.TemporaryDirectory(prefix="reportdiff-equiv-") as tmp:
        tmp_path = Path(tmp)
        baseline_cli = args.baseline_cli
        if baseline_cli is None:
            if args.baseline_ref:
                baseline_cli = build_baseline_from_ref(args.baseline_ref, tmp_path)
            else:
                baseline_cli = args.candidate_cli

        stage_base = tmp_path / "base"
        stage_cand = tmp_path / "cand"
        scenarios = prepare_scenarios(stage_base)
        prepare_scenarios(stage_cand)

        failed = 0
        for sc in scenarios:
            name = str(sc["name"])
            out_base = stage_base / "out" / name
            out_cand = stage_cand / "out" / name
            args_base = [a.format(out=f"out/{name}") for a in sc["args"]]
            args_cand = [a.format(out=f"out/{name}") for a in sc["args"]]
            run_cli(baseline_cli, args_base, stage_base, out_base)
            run_cli(args.candidate_cli, args_cand, stage_cand, out_cand)

            cmp_cmd = [
                "dotnet", str(args.equivalence_dll), "compare",
                str(out_base), str(out_cand),
                "--baseline-root", str(stage_base),
                "--candidate-root", str(stage_cand),
            ]
            if sc["diff_only"]:
                cmp_cmd.append("--diff-only")
            proc = subprocess.run(cmp_cmd, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", check=False)
            if proc.returncode != 0:
                failed += 1
                print(f"[verify-equiv] NG: {name}\n{proc.stderr}", file=sys.stderr)
            else:
                print(proc.stdout.strip())

        if not args.skip_self_test:
            st_cmd = [
                "dotnet", str(args.equivalence_dll), "self-test",
                str(stage_cand / "out" / "normal-diff-pdf-portrait"),
            ]
            proc = subprocess.run(st_cmd, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", check=False)
            if proc.returncode != 0:
                failed += 1
                print(f"[verify-equiv] SELF-TEST NG:\n{proc.stderr}", file=sys.stderr)
            else:
                print(proc.stdout.strip())

        if failed > 0:
            print(f"[verify-equiv] 失敗: {failed} 件", file=sys.stderr)
            return 1
        print(f"[verify-equiv] 全 {len(scenarios)} シナリオ＋故障注入自己テスト合格")
        return 0


if __name__ == "__main__":
    raise SystemExit(main())
