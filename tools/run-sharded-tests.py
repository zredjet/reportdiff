#!/usr/bin/env python3
"""クラス別実測時間に基づく自動シャード実行と、多重集合による完全一致照合ツール。"""

from __future__ import annotations

import argparse
from collections import Counter
from concurrent.futures import ThreadPoolExecutor, as_completed
import json
import os
from pathlib import Path
import platform
import re
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
DEFAULT_PROJECTS = [
    "tests/ReportDiff.Core.Tests/ReportDiff.Core.Tests.csproj",
    "tests/ReportDiff.Tests/ReportDiff.Tests.csproj",
]
DEFAULT_TIMINGS_PATH = ROOT / "tests/test-timings.json"
DEFAULT_SKIPS_PATH = ROOT / "tests/expected-skips.json"
DEFAULT_UNKNOWN_CLASS_WEIGHT = 5.0


def configure_stdio_utf8() -> None:
    """Windows の非 TTY パイプ環境 (cp1252/cp932) で日本語出力が例外にならないよう UTF-8 へ統一する。"""
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="replace")


def current_os_key() -> str:
    sys_name = platform.system().lower()
    if sys_name == "darwin":
        return "macos"
    if sys_name == "windows":
        return "windows"
    return "linux"


def unescape_xunit_xml_name(name: str) -> str:
    """xUnit v3 XML の test[@name] にある \\" と \\\\ を単一パスで復元する。"""
    return re.sub(r'\\(["\\])', r"\1", name)


def split_test_name(display_name: str) -> tuple[str, str]:
    """テスト表示名から (完全修飾クラス名, メソッド名) を抽出する。ジェネリック型引数も扱う。"""
    qualified = display_name.split("(", 1)[0]
    qualified = re.sub(r"<.*$", "", qualified)
    if "." not in qualified:
        raise ValueError(f"テスト名からクラス名を抽出できません: {display_name!r}")
    class_name, method_name = qualified.rsplit(".", 1)
    if not class_name or not method_name or "." not in class_name:
        raise ValueError(f"テスト名の形式が不正です: {display_name!r}")
    return class_name, method_name


def parse_list_tests_output(output: str, assembly: str) -> list[dict[str, str]]:
    """DOTNET_CLI_UI_LANGUAGE=en の --list-tests 出力を厳密解析する。"""
    # CI 環境や将来の SDK が ANSI エスケープを付与しても安定解析できるよう除去する
    clean = re.sub(r"\x1b\[[0-9;]*[A-Za-z]", "", output)
    lines = clean.splitlines()
    header_re = re.compile(r"^Discovered\s+(\d+)\s+tests?\s+in\s+assembly\b")
    footer_re = re.compile(r"^Discovered\s+(\d+)\s+tests?(?:\.|\s+\(|$)")

    header_count: int | None = None
    footer_count: int | None = None
    collecting = False
    items: list[dict[str, str]] = []

    for line in lines:
        if not collecting:
            m = header_re.match(line.strip())
            if m:
                header_count = int(m.group(1))
                collecting = True
            continue
        if line.startswith("  ") and not line.startswith("   "):
            display = line[2:].rstrip("\r\n")
            cls, method = split_test_name(display)
            items.append({
                "assembly": assembly,
                "type": cls,
                "method": method,
                "name": display,
            })
        elif line.strip() == "":
            collecting = False
        else:
            m = footer_re.match(line.strip())
            if m and not header_re.match(line.strip()):
                footer_count = int(m.group(1))
                collecting = False

    if footer_count is None:
        for line in reversed(lines):
            stripped = line.strip()
            if header_re.match(stripped):
                continue
            m = footer_re.match(stripped)
            if m:
                footer_count = int(m.group(1))
                break

    if header_count is None:
        raise ValueError(
            f"{assembly} の --list-tests 出力から検出件数ヘッダを読み取れません。\n"
            f"先頭出力:\n" + "\n".join(lines[:15]) + "\n末尾出力:\n" + "\n".join(lines[-15:])
        )
    if len(items) != header_count or (footer_count is not None and footer_count != header_count):
        raise ValueError(
            f"{assembly} のテスト一覧解析件数が不一致です: parsed={len(items)}, "
            f"header={header_count}, footer={footer_count}\n"
            f"末尾出力:\n" + "\n".join(lines[-15:])
        )
    return items


def dotnet_env() -> dict[str, str]:
    env = os.environ.copy()
    env["DOTNET_CLI_UI_LANGUAGE"] = "en"
    env["DOTNET_CLI_FORCE_UTF8_ENCODING"] = "true"
    env["NO_COLOR"] = "1"
    env["DOTNET_NOLOGO"] = "1"
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    env["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1"
    return env


def validate_processor_count_guard(
    explicit_count: int | None,
    allow_reduced: bool,
    env: dict[str, str] | None = None,
) -> None:
    """DOTNET_PROCESSOR_COUNT < 4 による FeatureAdaptiveTests 等の早期 return 素通りを防ぐ。"""
    if allow_reduced:
        return
    if explicit_count is not None and explicit_count < 4:
        raise ValueError(
            "--dotnet-processor-count に 4 未満を指定すると FeatureAdaptiveTests 等が早期 return で素通りします。"
            " 4 以上を指定するか、デバッグ用途でのみ --allow-reduced-parallelism を併用してください。"
        )
    if explicit_count is None:
        source_env = env if env is not None else os.environ
        inherited = source_env.get("DOTNET_PROCESSOR_COUNT")
        if inherited is not None and inherited.strip():
            try:
                val = int(inherited.strip(), 0)
            except ValueError:
                raise ValueError(f"環境変数 DOTNET_PROCESSOR_COUNT が不正です: {inherited!r}")
            if val < 4:
                raise ValueError(
                    f"継承された環境変数 DOTNET_PROCESSOR_COUNT={val} は 4 未満のため並列回帰が素通りします。"
                    " 解除するか --dotnet-processor-count 4 以上を指定してください。"
                )


def discover_project_tests(project_rel: str, configuration: str) -> list[dict[str, str]]:
    project_path = ROOT / project_rel
    assembly = project_path.stem
    cmd = [
        "dotnet", "test",
        "--project", str(project_path),
        "--no-build", "--no-restore",
        "-c", configuration,
        "--list-tests",
    ]
    proc = subprocess.run(
        cmd,
        cwd=ROOT,
        env=dotnet_env(),
        capture_output=True,
        text=True,
        encoding="utf-8",
        check=False,
    )
    if proc.returncode != 0:
        raise RuntimeError(
            f"{assembly} の --list-tests が失敗しました (exit={proc.returncode}):\n"
            f"{proc.stdout}\n{proc.stderr}"
        )
    return parse_list_tests_output(proc.stdout, assembly)


def load_timings(path: Path) -> dict[str, float]:
    if not path.exists():
        return {}
    data = json.loads(path.read_text(encoding="utf-8"))
    raw = data.get("classes", data) if isinstance(data, dict) else {}
    return {str(k): float(v) for k, v in raw.items()}


def plan_shards(
    discovered: list[dict[str, str]],
    timings: dict[str, float],
    shard_count: int,
) -> list[dict[str, list[str]]]:
    """(assembly, class) 単位で LPT 貪欲法により決定的に K シャードへ配分する。"""
    if shard_count < 1:
        raise ValueError("shard_count は 1 以上にしてください。")

    by_class: dict[tuple[str, str], int] = Counter()
    for item in discovered:
        by_class[(item["assembly"], item["type"])] += 1

    weighted: list[tuple[float, str, str]] = []
    for assembly, cls in by_class:
        full_key = f"{assembly}:{cls}"
        weight = timings.get(full_key, timings.get(cls, DEFAULT_UNKNOWN_CLASS_WEIGHT))
        weighted.append((weight, assembly, cls))

    # 重いクラス優先・同率は (assembly, class) 昇順で完全決定的
    weighted.sort(key=lambda x: (-x[0], x[1], x[2]))

    loads = [0.0] * shard_count
    shards: list[dict[str, list[str]]] = [{} for _ in range(shard_count)]
    for weight, assembly, cls in weighted:
        idx = min(range(shard_count), key=lambda i: (loads[i], i))
        loads[idx] += weight
        shards[idx].setdefault(assembly, []).append(cls)

    for shard in shards:
        for assembly in shard:
            shard[assembly].sort()

    # 不変条件: 全クラスが厳密に 1 シャードに割り当てられていること
    assigned: Counter[tuple[str, str]] = Counter()
    for shard in shards:
        for assembly, classes in shard.items():
            for cls in classes:
                assigned[(assembly, cls)] += 1
    if set(assigned.keys()) != set(by_class.keys()) or any(v != 1 for v in assigned.values()):
        raise AssertionError("シャード配分の素集合不変条件に違反しました。")

    return shards


def parse_xunit_xml(xml_path: Path, assembly: str) -> tuple[list[dict[str, object]], list[str]]:
    """xUnit XML を解析し、(テスト一覧, アセンブリ/スイートレベルのエラー一覧) を返す。"""
    tree = ET.parse(xml_path)
    root = tree.getroot()
    assembly_errors: list[str] = []

    for asm in root.iter("assembly"):
        err_cnt = int(asm.attrib.get("errors", "0"))
        if err_cnt > 0:
            assembly_errors.append(
                f"{assembly} ({xml_path.name}): assembly/@errors={err_cnt}"
            )
    for err_node in root.findall(".//errors/error"):
        name = err_node.attrib.get("name", "unknown")
        msg = err_node.findtext("failure/message") or ""
        assembly_errors.append(f"{assembly} ({xml_path.name}): error {name}: {msg.strip()}")

    results: list[dict[str, object]] = []
    for elem in root.iter("test"):
        results.append({
            "assembly": assembly,
            "type": elem.attrib["type"],
            "method": elem.attrib["method"],
            "name": unescape_xunit_xml_name(elem.attrib["name"]),
            "result": elem.attrib["result"],
            "time": float(elem.attrib.get("time", "0")),
        })
    return results, assembly_errors


def test_key(item: dict[str, object]) -> tuple[str, str, str, str]:
    return (
        str(item["assembly"]),
        str(item["type"]),
        str(item["method"]),
        str(item["name"]),
    )


def verify_shard_outputs(
    discovered: list[dict[str, str]],
    shard_manifests: list[dict[str, object]],
    shard_count: int,
    os_key: str,
    skips_config: dict[str, object],
    base_dir: Path | None = None,
) -> dict[str, object]:
    """全シャードの XML 結果を多重集合・担当クラス一致・期待スキップ・アセンブリエラーで厳密照合する。"""
    errors: list[str] = []

    seen_indices = [int(m["shard_index"]) for m in shard_manifests]
    expected_indices = list(range(shard_count))
    if sorted(seen_indices) != expected_indices:
        errors.append(
            f"シャード成果物が不足または重複しています: expected={expected_indices}, actual={sorted(seen_indices)}"
        )

    configs_seen: set[str] = set()
    for m in shard_manifests:
        idx = m.get("shard_index")
        if m.get("os") != os_key:
            errors.append(f"シャード {idx} の OS が一致しません: expected={os_key}, actual={m.get('os')!r}")
        if int(m.get("shard_count", -1)) != shard_count:
            errors.append(
                f"シャード {idx} の shard_count が一致しません: expected={shard_count}, actual={m.get('shard_count')!r}"
            )
        cfg = m.get("configuration")
        if not cfg:
            errors.append(f"シャード {idx} の configuration が欠損しています。")
        else:
            configs_seen.add(str(cfg))
        exit_code = int(m.get("exit_code", 0))
        if exit_code != 0:
            errors.append(f"シャード {idx} は異常終了しています (exit_code={exit_code})。")

    if len(configs_seen) > 1:
        errors.append(f"シャード間でビルド構成が混在しています: {sorted(configs_seen)}")

    # シャード間クラス素集合チェック
    assigned_classes: Counter[tuple[str, str]] = Counter()
    for m in shard_manifests:
        for assembly, classes in m["assigned_classes"].items():
            for cls in classes:
                assigned_classes[(assembly, cls)] += 1
    dup_classes = [k for k, v in assigned_classes.items() if v > 1]
    if dup_classes:
        errors.append(f"複数シャードに重複割り当てされたクラスがあります: {dup_classes[:10]}")

    discovered_classes = {(d["assembly"], d["type"]) for d in discovered}
    missing_classes = sorted(discovered_classes - set(assigned_classes.keys()))
    if missing_classes:
        errors.append(f"どのシャードにも割り当てられなかったクラスがあります: {missing_classes[:10]}")

    discovered_by_class: dict[tuple[str, str], Counter[tuple[str, str, str, str]]] = {}
    for d in discovered:
        discovered_by_class.setdefault((d["assembly"], d["type"]), Counter())[test_key(d)] += 1

    passed_counter: Counter[tuple[str, str, str, str]] = Counter()
    skipped_counter: Counter[tuple[str, str, str, str]] = Counter()
    failed_items: list[dict[str, object]] = []
    class_timings: dict[str, float] = {}

    for m in shard_manifests:
        idx = m["shard_index"]
        expected_shard_counter: Counter[tuple[str, str, str, str]] = Counter()
        shard_allowed_classes: set[tuple[str, str]] = set()
        for assembly, classes in m["assigned_classes"].items():
            for cls in classes:
                shard_allowed_classes.add((assembly, cls))
                expected_shard_counter.update(discovered_by_class.get((assembly, cls), Counter()))

        shard_executed_counter: Counter[tuple[str, str, str, str]] = Counter()
        for entry in m["xml_files"]:
            xml_rel = str(entry["file"])
            xml_path = Path(xml_rel)
            if not xml_path.is_absolute() and base_dir is not None:
                xml_path = base_dir / xml_path
            if not xml_path.exists():
                errors.append(f"シャード {idx} の XML が見つかりません: {xml_path}")
                continue
            assembly = str(entry["assembly"])
            rows, asm_errors = parse_xunit_xml(xml_path, assembly)
            errors.extend(asm_errors)
            for row in rows:
                key = test_key(row)
                pair = (assembly, str(row["type"]))
                if pair not in shard_allowed_classes:
                    errors.append(
                        f"シャード {idx} の XML に未割当クラスが含まれています: {pair[0]}:{pair[1]}"
                    )
                res = str(row["result"])
                full_cls = f"{assembly}:{row['type']}"
                class_timings[full_cls] = class_timings.get(full_cls, 0.0) + float(row["time"])
                if res == "Pass":
                    passed_counter[key] += 1
                    shard_executed_counter[key] += 1
                elif res == "Skip":
                    skipped_counter[key] += 1
                    shard_executed_counter[key] += 1
                else:
                    failed_items.append(row)

        if shard_executed_counter != expected_shard_counter:
            s_missing = expected_shard_counter - shard_executed_counter
            s_extra = shard_executed_counter - expected_shard_counter
            if s_missing:
                errors.append(
                    f"シャード {idx} で担当テストが {sum(s_missing.values())} 件未実行です: "
                    f"{[(k[0], k[3], c) for k, c in list(s_missing.items())[:5]]}"
                )
            if s_extra:
                errors.append(
                    f"シャード {idx} で担当外または重複テストが {sum(s_extra.values())} 件実行されました: "
                    f"{[(k[0], k[3], c) for k, c in list(s_extra.items())[:5]]}"
                )

    if failed_items:
        sample = [f"{r['assembly']}:{r['name']} ({r['result']})" for r in failed_items[:10]]
        errors.append(f"失敗または不正結果のテストが {len(failed_items)} 件あります: {sample}")

    discovered_counter = Counter(test_key(d) for d in discovered)
    executed_counter = passed_counter + skipped_counter

    missing = discovered_counter - executed_counter
    extra = executed_counter - discovered_counter
    if missing:
        sample = [(k[0], k[3], c) for k, c in list(missing.items())[:10]]
        errors.append(f"未実行（欠落）テストが {sum(missing.values())} 件あります: {sample}")
    if extra:
        sample = [(k[0], k[3], c) for k, c in list(extra.items())[:10]]
        errors.append(f"重複または未検出テストが {sum(extra.values())} 件実行されました: {sample}")

    min_total = int(skips_config.get("min_total_tests", 0))
    if sum(discovered_counter.values()) < min_total:
        errors.append(
            f"検出テスト総数が下限を下回っています: discovered={sum(discovered_counter.values())} < min={min_total}"
        )

    expected_skips_map = skips_config.get("expected_skips", {})
    if os_key not in expected_skips_map:
        errors.append(f"expected-skips.json に OS キー '{os_key}' が定義されていません。")
    else:
        expected_skips_counter = Counter(test_key(item) for item in expected_skips_map[os_key])
        unexpected_skips = skipped_counter - expected_skips_counter
        unskipped_expected = expected_skips_counter - skipped_counter
        if unexpected_skips:
            sample = [(k[0], k[3], c) for k, c in list(unexpected_skips.items())[:10]]
            errors.append(f"予期しないスキップが {sum(unexpected_skips.values())} 件あります: {sample}")
        if unskipped_expected:
            sample = [(k[0], k[3], c) for k, c in list(unskipped_expected.items())[:10]]
            errors.append(
                f"期待スキップ定義のうち実行（非スキップ）になったテストが {sum(unskipped_expected.values())} 件あります "
                f"（expected-skips.json を更新してください）: {sample}"
            )

    return {
        "ok": len(errors) == 0,
        "errors": errors,
        "os": os_key,
        "discovered": sum(discovered_counter.values()),
        "passed": sum(passed_counter.values()),
        "skipped": sum(skipped_counter.values()),
        "failed": len(failed_items),
        "class_timings": dict(sorted(class_timings.items(), key=lambda kv: -kv[1])),
    }


def cleanup_stale_shard_artifacts(out_dir: Path, shard_index: int) -> None:
    """再実行時に前回の成功マニフェスト・XML が残って偽合格しないよう開始前に削除する。"""
    manifest = out_dir / f"shard-{shard_index:02d}-manifest.json"
    if manifest.exists():
        manifest.unlink()
    for stale_xml in out_dir.glob(f"*-shard-{shard_index:02d}.xml"):
        stale_xml.unlink()


def run_single_shard(
    projects: list[str],
    configuration: str,
    shard_index: int,
    shard_count: int,
    shard_assignment: dict[str, list[str]],
    out_dir: Path,
    timeout: str,
    discovered: list[dict[str, str]],
    os_key: str,
    dotnet_proc_count: int | None = None,
) -> dict[str, object]:
    out_dir = out_dir.resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    cleanup_stale_shard_artifacts(out_dir, shard_index)

    project_by_assembly = {(ROOT / p).stem: ROOT / p for p in projects}
    xml_files: list[dict[str, str]] = []
    failures: list[str] = []
    exit_code = 0
    started = time.monotonic()

    env = dotnet_env()
    if dotnet_proc_count is not None:
        env["DOTNET_PROCESSOR_COUNT"] = str(dotnet_proc_count)

    for assembly, classes in sorted(shard_assignment.items()):
        if not classes:
            continue
        csproj = project_by_assembly[assembly]
        xml_name = f"{assembly}-shard-{shard_index:02d}.xml"
        xml_path = out_dir / xml_name
        cmd = [
            "dotnet", "test",
            "--project", str(csproj),
            "--no-build", "--no-restore",
            "-c", configuration,
            "--parallel", "none",
            "--timeout", timeout,
            "--report-xunit-xml",
            "--report-xunit-xml-filename", xml_name,
            "--results-directory", str(out_dir),
        ]
        for cls in classes:
            cmd.extend(["--filter-class", cls])

        proc = subprocess.run(
            cmd,
            cwd=ROOT,
            env=env,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        )
        if xml_path.is_file():
            xml_files.append({"assembly": assembly, "file": xml_name})
        elif proc.returncode == 0:
            exit_code = 1
            failures.append(
                f"シャード {shard_index} ({assembly}) は終了コード 0 でしたが XML が生成されませんでした: {xml_path}"
            )
        if proc.returncode != 0:
            exit_code = proc.returncode
            failures.append(
                f"シャード {shard_index} ({assembly}, {len(classes)} クラス) が失敗しました (exit={proc.returncode}):\n"
                f"--- stdout ---\n{proc.stdout[-4000:]}\n--- stderr ---\n{proc.stderr[-2000:]}"
            )

    duration = round(time.monotonic() - started, 3)
    manifest = {
        "shard_index": shard_index,
        "shard_count": shard_count,
        "configuration": configuration,
        "os": os_key,
        "exit_code": exit_code,
        "duration_sec": duration,
        "assigned_classes": shard_assignment,
        "xml_files": xml_files,
        "discovered": discovered,
    }
    manifest_path = out_dir / f"shard-{shard_index:02d}-manifest.json"
    manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    if failures:
        raise RuntimeError("\n".join(failures))
    return manifest


def write_timings_file(path: Path, class_timings: dict[str, float], os_key: str) -> None:
    payload = {
        "os": os_key,
        "total_class_time_sec": round(sum(class_timings.values()), 2),
        "classes": {k: round(v, 3) for k, v in sorted(class_timings.items(), key=lambda kv: (-kv[1], kv[0]))},
    }
    path.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def print_summary(report: dict[str, object], wall_sec: float | None = None) -> None:
    wall_text = f"、実時間 {wall_sec:.1f}s" if wall_sec is not None else ""
    print(
        f"[sharded-tests] OS={report['os']} 検出={report['discovered']} "
        f"成功={report['passed']} スキップ={report['skipped']} 失敗={report['failed']}{wall_text}"
    )
    timings: dict[str, float] = report["class_timings"]
    print("[sharded-tests] 所要時間上位 15 クラス:")
    for cls, sec in list(timings.items())[:15]:
        print(f"  {sec:6.2f}s  {cls}")
    if not report["ok"]:
        print("[sharded-tests] 照合エラー:", file=sys.stderr)
        for err in report["errors"]:
            print(f"  - {err}", file=sys.stderr)


def main(argv: list[str] | None = None) -> int:
    configure_stdio_utf8()
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--projects", nargs="+", default=DEFAULT_PROJECTS)
    parser.add_argument("-c", "--configuration", default="Release")
    parser.add_argument("--timings", type=Path, default=DEFAULT_TIMINGS_PATH)
    parser.add_argument("--expected-skips", type=Path, default=DEFAULT_SKIPS_PATH)
    parser.add_argument("--timeout", default="12m")
    parser.add_argument("--os", dest="os_key", default=current_os_key(), choices=["macos", "windows", "linux"])
    parser.add_argument("--workers", type=int, default=None, help="ローカル並列実行するシャード数")
    parser.add_argument("--shard-index", type=int, default=None, help="CI 単一シャード実行の 0 始まり番号")
    parser.add_argument("--shard-count", type=int, default=None, help="総シャード数")
    parser.add_argument("--out-dir", type=Path, default=None, help="成果物出力先または --verify の検索先")
    parser.add_argument("--verify", action="store_true", help="--out-dir 内の全シャード成果物を照合する")
    parser.add_argument("--update-timings", action="store_true", help="実測時間で --timings ファイルを更新する")
    parser.add_argument("--dotnet-processor-count", type=int, default=None)
    parser.add_argument("--allow-reduced-parallelism", action="store_true")
    args = parser.parse_args(argv)

    if not args.verify:
        try:
            validate_processor_count_guard(args.dotnet_processor_count, args.allow_reduced_parallelism)
        except ValueError as err:
            parser.error(str(err))

    skips_config = json.loads(args.expected_skips.read_text(encoding="utf-8"))

    if args.verify:
        if args.out_dir is None or args.shard_count is None:
            parser.error("--verify には --out-dir と --shard-count が必須です。")
        verify_dir = args.out_dir.resolve()
        manifest_paths = sorted(verify_dir.rglob("shard-*-manifest.json"))
        if not manifest_paths:
            print(f"[sharded-tests] マニフェストが見つかりません: {verify_dir}", file=sys.stderr)
            return 1
        manifests = []
        for mp in manifest_paths:
            m = json.loads(mp.read_text(encoding="utf-8"))
            for entry in m["xml_files"]:
                entry["file"] = str((mp.parent / entry["file"]).resolve())
            manifests.append(m)

        base_discovered = manifests[0]["discovered"]
        base_counter = Counter(test_key(d) for d in base_discovered)
        for m in manifests[1:]:
            if Counter(test_key(d) for d in m["discovered"]) != base_counter:
                print(
                    f"[sharded-tests] シャード {m['shard_index']} の --list-tests 結果がシャード {manifests[0]['shard_index']} と一致しません。",
                    file=sys.stderr,
                )
                return 1

        report = verify_shard_outputs(
            base_discovered,
            manifests,
            args.shard_count,
            args.os_key,
            skips_config,
        )
        print_summary(report)
        if args.update_timings and report["ok"]:
            write_timings_file(args.timings, report["class_timings"], args.os_key)
        return 0 if report["ok"] else 1

    # テスト一覧の取得
    discovered: list[dict[str, str]] = []
    for proj in args.projects:
        discovered.extend(discover_project_tests(proj, args.configuration))

    timings = load_timings(args.timings)

    if args.shard_index is not None:
        if args.shard_count is None or args.out_dir is None:
            parser.error("--shard-index には --shard-count と --out-dir が必須です。")
        if not (0 <= args.shard_index < args.shard_count):
            parser.error("--shard-index は 0 <= index < shard-count にしてください。")
        shards = plan_shards(discovered, timings, args.shard_count)
        manifest = run_single_shard(
            args.projects,
            args.configuration,
            args.shard_index,
            args.shard_count,
            shards[args.shard_index],
            args.out_dir.resolve(),
            args.timeout,
            discovered,
            args.os_key,
            args.dotnet_processor_count,
        )
        total_classes = sum(len(v) for v in shards[args.shard_index].values())
        print(
            f"[sharded-tests] shard {args.shard_index}/{args.shard_count} 完了 "
            f"({total_classes} クラス, {manifest['duration_sec']:.1f}s)"
        )
        return 0

    # ローカル並列実行モード
    cpu = os.cpu_count() or 4
    workers = args.workers if args.workers is not None else min(4, max(2, cpu // 2))
    shards = plan_shards(discovered, timings, workers)
    started = time.monotonic()

    tmp_ctx = None
    if args.out_dir is None:
        tmp_ctx = tempfile.TemporaryDirectory(prefix="reportdiff-shards-")
        run_dir = Path(tmp_ctx.name)
    else:
        run_dir = args.out_dir.resolve()
        run_dir.mkdir(parents=True, exist_ok=True)
        for stale in run_dir.rglob("shard-*-manifest.json"):
            stale.unlink()

    try:
        manifests: list[dict[str, object]] = []
        with ThreadPoolExecutor(max_workers=workers) as pool:
            futures = {
                pool.submit(
                    run_single_shard,
                    args.projects,
                    args.configuration,
                    idx,
                    workers,
                    shards[idx],
                    run_dir / f"shard-{idx:02d}",
                    args.timeout,
                    discovered,
                    args.os_key,
                    args.dotnet_processor_count,
                ): idx
                for idx in range(workers)
            }
            for fut in as_completed(futures):
                m = fut.result()
                idx = int(m["shard_index"])
                for entry in m["xml_files"]:
                    entry["file"] = str((run_dir / f"shard-{idx:02d}" / entry["file"]).resolve())
                manifests.append(m)

        wall_sec = time.monotonic() - started
        report = verify_shard_outputs(
            discovered,
            manifests,
            workers,
            args.os_key,
            skips_config,
        )
        print_summary(report, wall_sec=wall_sec)
        if args.update_timings and report["ok"]:
            write_timings_file(args.timings, report["class_timings"], args.os_key)
            print(f"[sharded-tests] 実測時間を更新しました: {args.timings}")
        return 0 if report["ok"] else 1
    finally:
        if tmp_ctx is not None:
            tmp_ctx.cleanup()


if __name__ == "__main__":
    raise SystemExit(main())
