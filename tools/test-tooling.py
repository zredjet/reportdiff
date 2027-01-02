#!/usr/bin/env python3
"""開発・CI 支援ツール群の自動自己テスト（欠落・重複・予期せぬスキップ・文字コード・異常系検知）。"""

from __future__ import annotations

from datetime import date
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]


def load_module(name: str, rel_path: str):
    spec = importlib.util.spec_from_file_location(name, ROOT / rel_path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


sharded = load_module("run_sharded_tests", "tools/run-sharded-tests.py")
guardrails = load_module("check_guardrails", "tools/check-guardrails.py")
smoke = load_module("verify_win_exe_smoke", "tools/verify-win-exe-smoke.py")
continuous_measure = load_module("continuous_measure", "tools/ReportDiff.ContinuousBenchmark/measure.py")
equiv = load_module("verify_report_equivalence", "tools/verify-report-equivalence.py")


def make_manifest(
    shard_index: int,
    shard_count: int,
    os_key: str,
    assigned: dict[str, list[str]],
    xml_files: list[dict[str, str]],
    discovered: list[dict[str, str]] | None = None,
    configuration: str = "Release",
    exit_code: int = 0,
) -> dict[str, object]:
    return {
        "shard_index": shard_index,
        "shard_count": shard_count,
        "configuration": configuration,
        "os": os_key,
        "exit_code": exit_code,
        "duration_sec": 1.0,
        "assigned_classes": assigned,
        "xml_files": xml_files,
        "discovered": discovered or [],
    }


class ShardedTestsSelfTest(unittest.TestCase):
    def test_unescape_single_pass(self):
        self.assertEqual(
            sharded.unescape_xunit_xml_name(r'A.B.M(x: \"hello\", y: \\"z\\")'),
            'A.B.M(x: "hello", y: \\"z\\")',
        )

    def test_split_test_name_handles_generic_methods_and_utf8_params(self):
        cls, method = sharded.split_test_name("ReportDiff.Tests.FooTests.GenericMethod<System.Int32>(x: 1)")
        self.assertEqual((cls, method), ("ReportDiff.Tests.FooTests", "GenericMethod"))
        cls2, method2 = sharded.split_test_name(
            'ReportDiff.Tests.HtmlReportTests.ShowsJapanese(text: "右 59 px、上 24 px", emoji: "A😀…")'
        )
        self.assertEqual((cls2, method2), ("ReportDiff.Tests.HtmlReportTests", "ShowsJapanese"))

    def test_parse_list_tests_validates_counts_and_rejects_broken_output(self):
        sample = "\n".join([
            "Discovering tests from /tmp/A.dll (net10.0|arm64)",
            "",
            "Discovered 3 tests in assembly - /tmp/A.dll (net10.0|arm64)",
            '  ReportDiff.Tests.CliTests.Invalid(args: ["a", ···])',
            '  ReportDiff.Tests.CliTests.Invalid(args: ["a", ···])',
            '  ReportDiff.Tests.DirectoryPlanTests.Normalizes(name: "が", emoji: "A😀…")',
            "",
            "Discovered 3 tests.",
        ])
        parsed = sharded.parse_list_tests_output(sample, "ReportDiff.Tests")
        self.assertEqual(len(parsed), 3)
        self.assertEqual(parsed[2]["type"], "ReportDiff.Tests.DirectoryPlanTests")

        # 件数不一致を検出（フッタ不一致・ヘッダ不一致）
        mismatch = sample.replace("Discovered 3 tests.", "Discovered 4 tests.")
        with self.assertRaises(ValueError):
            sharded.parse_list_tests_output(mismatch, "ReportDiff.Tests")

        header_mismatch = sample.replace("Discovered 3 tests in assembly", "Discovered 4 tests in assembly")
        with self.assertRaises(ValueError):
            sharded.parse_list_tests_output(header_mismatch, "ReportDiff.Tests")

        # .NET 10.0.405 等でフッタ形式が変わっても、ヘッダ件数と全テスト行数が一致すれば正常解析する
        no_legacy_footer = "\n".join([
            "Discovering tests from /tmp/A.dll (net10.0|x64)",
            "",
            "\x1b[32mDiscovered 2 tests in assembly - /tmp/A.dll (net10.0|x64)\x1b[0m",
            "  ReportDiff.Tests.A.M1",
            "  ReportDiff.Tests.A.M2",
            "",
            "Test discovery summary: total: 2",
        ])
        self.assertEqual(len(sharded.parse_list_tests_output(no_legacy_footer, "ReportDiff.Tests")), 2)

        # ヘッダ欠損を検出
        with self.assertRaises(ValueError):
            sharded.parse_list_tests_output("  ReportDiff.Tests.A.B\nDiscovered 1 tests.", "ReportDiff.Tests")

        # 不正なテスト名を検出
        with self.assertRaises(ValueError):
            sharded.split_test_name("NoNamespaceOrMethod")

    def test_multiset_catches_1_missing_out_of_10_identical_display_names(self):
        dup_name = 'ReportDiff.Tests.CliTests.Invalid(args: ["compare", "a", "b", "--out", "out", ···])'
        discovered = [
            {"assembly": "ReportDiff.Tests", "type": "ReportDiff.Tests.CliTests", "method": "Invalid", "name": dup_name}
            for _ in range(10)
        ]
        skips_cfg = {"min_total_tests": 10, "expected_skips": {"macos": []}}
        with tempfile.TemporaryDirectory() as tmp:
            xml_path = Path(tmp) / "s0.xml"
            tests_xml = "\n".join(
                '  <test name="ReportDiff.Tests.CliTests.Invalid(args: [\\&quot;compare\\&quot;, \\&quot;a\\&quot;, \\&quot;b\\&quot;, \\&quot;--out\\&quot;, \\&quot;out\\&quot;, ···])" '
                'type="ReportDiff.Tests.CliTests" method="Invalid" result="Pass" time="0.1" />'
                for _ in range(9)
            )
            xml_path.write_text(f"<assemblies><assembly errors=\"0\"><collection>\n{tests_xml}\n</collection></assembly></assemblies>", encoding="utf-8")
            manifests = [make_manifest(0, 1, "macos", {"ReportDiff.Tests": ["ReportDiff.Tests.CliTests"]}, [{"assembly": "ReportDiff.Tests", "file": str(xml_path)}], discovered)]
            report = sharded.verify_shard_outputs(discovered, manifests, 1, "macos", skips_cfg)
            self.assertFalse(report["ok"])
            self.assertTrue(any("未実行（欠落）テストが 1 件" in e for e in report["errors"]), report["errors"])

    def test_multiset_passes_exact_10_and_catches_unexpected_skip_and_duplicate(self):
        dup_name = 'ReportDiff.Tests.CliTests.Invalid(args: ["a", ···])'
        discovered = [
            {"assembly": "ReportDiff.Tests", "type": "ReportDiff.Tests.CliTests", "method": "Invalid", "name": dup_name}
            for _ in range(10)
        ]
        skips_cfg = {"min_total_tests": 10, "expected_skips": {"macos": []}}
        with tempfile.TemporaryDirectory() as tmp:
            xml_path = Path(tmp) / "s0.xml"
            row = (
                '  <test name="ReportDiff.Tests.CliTests.Invalid(args: [\\&quot;a\\&quot;, ···])" '
                'type="ReportDiff.Tests.CliTests" method="Invalid" result="Pass" time="0.1" />'
            )
            rows = [row for _ in range(10)]
            xml_path.write_text("<assemblies><assembly errors=\"0\"><collection>\n" + "\n".join(rows) + "\n</collection></assembly></assemblies>", encoding="utf-8")
            manifests = [make_manifest(0, 1, "macos", {"ReportDiff.Tests": ["ReportDiff.Tests.CliTests"]}, [{"assembly": "ReportDiff.Tests", "file": str(xml_path)}], discovered)]
            ok_report = sharded.verify_shard_outputs(discovered, manifests, 1, "macos", skips_cfg)
            self.assertTrue(ok_report["ok"], ok_report["errors"])

            # 11 件（1 件重複）はエラー
            xml_path.write_text("<assemblies><assembly errors=\"0\"><collection>\n" + "\n".join(rows + [row]) + "\n</collection></assembly></assemblies>", encoding="utf-8")
            dup_report = sharded.verify_shard_outputs(discovered, manifests, 1, "macos", skips_cfg)
            self.assertFalse(dup_report["ok"])
            self.assertTrue(any("重複" in e for e in dup_report["errors"]), dup_report["errors"])

            # 1 件 Skip は macOS ではエラー
            rows[0] = row.replace('result="Pass"', 'result="Skip"')
            xml_path.write_text("<assemblies><assembly errors=\"0\"><collection>\n" + "\n".join(rows) + "\n</collection></assembly></assemblies>", encoding="utf-8")
            skip_report = sharded.verify_shard_outputs(discovered, manifests, 1, "macos", skips_cfg)
            self.assertFalse(skip_report["ok"])
            self.assertTrue(any("予期しないスキップ" in e for e in skip_report["errors"]), skip_report["errors"])

    def test_windows_and_linux_expected_skips_and_unskipped_detection(self):
        skips_cfg = json.loads((ROOT / "tests/expected-skips.json").read_text(encoding="utf-8"))
        win_skips = skips_cfg["expected_skips"]["windows"]
        linux_skips = skips_cfg["expected_skips"]["linux"]
        self.assertEqual(len(win_skips), 6)
        self.assertEqual(len(linux_skips), 1)
        discovered = list(win_skips)
        skips_cfg["min_total_tests"] = 6

        with tempfile.TemporaryDirectory() as tmp:
            xml_path = Path(tmp) / "s0.xml"
            rows = [
                f'  <test name="{item["name"]}" type="{item["type"]}" method="{item["method"]}" result="Skip" time="0.0" />'
                for item in win_skips
            ]
            xml_path.write_text("<assemblies><assembly errors=\"0\"><collection>\n" + "\n".join(rows) + "\n</collection></assembly></assemblies>", encoding="utf-8")
            manifests = [make_manifest(0, 1, "windows", {"ReportDiff.Tests": ["ReportDiff.Tests.OutputWorkspaceTests"]}, [{"assembly": "ReportDiff.Tests", "file": str(xml_path)}], discovered)]
            win_ok = sharded.verify_shard_outputs(discovered, manifests, 1, "windows", skips_cfg)
            self.assertTrue(win_ok["ok"], win_ok["errors"])

            # 期待スキップ 6 件中 1 件が Pass に変わったら検知する
            rows_one_pass = list(rows)
            rows_one_pass[0] = rows_one_pass[0].replace('result="Skip"', 'result="Pass"')
            xml_path.write_text("<assemblies><assembly errors=\"0\"><collection>\n" + "\n".join(rows_one_pass) + "\n</collection></assembly></assemblies>", encoding="utf-8")
            unskipped = sharded.verify_shard_outputs(discovered, manifests, 1, "windows", skips_cfg)
            self.assertFalse(unskipped["ok"])
            self.assertTrue(any("非スキップ" in e for e in unskipped["errors"]), unskipped["errors"])

            # Linux は 1 件 Skip + 5 件 Pass で成功する
            linux_rows = [rows[0]] + [r.replace('result="Skip"', 'result="Pass"') for r in rows[1:]]
            xml_path.write_text("<assemblies><assembly errors=\"0\"><collection>\n" + "\n".join(linux_rows) + "\n</collection></assembly></assemblies>", encoding="utf-8")
            linux_manifests = [make_manifest(0, 1, "linux", {"ReportDiff.Tests": ["ReportDiff.Tests.OutputWorkspaceTests"]}, [{"assembly": "ReportDiff.Tests", "file": str(xml_path)}], discovered)]
            linux_ok = sharded.verify_shard_outputs(discovered, linux_manifests, 1, "linux", skips_cfg)
            self.assertTrue(linux_ok["ok"], linux_ok["errors"])

    def test_detects_swapped_shard_xmls_and_assembly_errors_and_missing_os(self):
        discovered = [
            {"assembly": "ReportDiff.Tests", "type": "ReportDiff.Tests.A", "method": "M1", "name": "ReportDiff.Tests.A.M1"},
            {"assembly": "ReportDiff.Tests", "type": "ReportDiff.Tests.B", "method": "M2", "name": "ReportDiff.Tests.B.M2"},
        ]
        skips_cfg = {"min_total_tests": 2, "expected_skips": {"macos": []}}
        with tempfile.TemporaryDirectory() as tmp:
            xml_a = Path(tmp) / "a.xml"
            xml_b = Path(tmp) / "b.xml"
            xml_a.write_text('<assemblies><assembly errors="0"><collection><test name="ReportDiff.Tests.A.M1" type="ReportDiff.Tests.A" method="M1" result="Pass" time="0.1" /></collection></assembly></assemblies>', encoding="utf-8")
            xml_b.write_text('<assemblies><assembly errors="0"><collection><test name="ReportDiff.Tests.B.M2" type="ReportDiff.Tests.B" method="M2" result="Pass" time="0.1" /></collection></assembly></assemblies>', encoding="utf-8")

            # XML を入れ替えても確実に検知する
            swapped = [
                make_manifest(0, 2, "macos", {"ReportDiff.Tests": ["ReportDiff.Tests.A"]}, [{"assembly": "ReportDiff.Tests", "file": str(xml_b)}], discovered),
                make_manifest(1, 2, "macos", {"ReportDiff.Tests": ["ReportDiff.Tests.B"]}, [{"assembly": "ReportDiff.Tests", "file": str(xml_a)}], discovered),
            ]
            rep_swap = sharded.verify_shard_outputs(discovered, swapped, 2, "macos", skips_cfg)
            self.assertFalse(rep_swap["ok"])
            self.assertTrue(any("未割当クラス" in e for e in rep_swap["errors"]), rep_swap["errors"])

            # assembly/@errors=1 を見逃さない
            xml_err = Path(tmp) / "err.xml"
            xml_err.write_text('<assemblies><assembly errors="1"><errors><error name="Cleanup"><failure><message>boom</message></failure></error></errors><collection><test name="ReportDiff.Tests.A.M1" type="ReportDiff.Tests.A" method="M1" result="Pass" time="0.1" /></collection></assembly></assemblies>', encoding="utf-8")
            with_err = [
                make_manifest(0, 2, "macos", {"ReportDiff.Tests": ["ReportDiff.Tests.A"]}, [{"assembly": "ReportDiff.Tests", "file": str(xml_err)}], discovered),
                make_manifest(1, 2, "macos", {"ReportDiff.Tests": ["ReportDiff.Tests.B"]}, [{"assembly": "ReportDiff.Tests", "file": str(xml_b)}], discovered),
            ]
            rep_err = sharded.verify_shard_outputs(discovered, with_err, 2, "macos", skips_cfg)
            self.assertFalse(rep_err["ok"])
            self.assertTrue(any("assembly/@errors=1" in e for e in rep_err["errors"]), rep_err["errors"])

            # os 欠損・config 混在を検知
            bad_meta = [
                make_manifest(0, 2, "macos", {"ReportDiff.Tests": ["ReportDiff.Tests.A"]}, [{"assembly": "ReportDiff.Tests", "file": str(xml_a)}], discovered, configuration="Debug"),
                make_manifest(1, 2, "macos", {"ReportDiff.Tests": ["ReportDiff.Tests.B"]}, [{"assembly": "ReportDiff.Tests", "file": str(xml_b)}], discovered, configuration="Release"),
            ]
            del bad_meta[0]["os"]
            rep_meta = sharded.verify_shard_outputs(discovered, bad_meta, 2, "macos", skips_cfg)
            self.assertFalse(rep_meta["ok"])
            self.assertTrue(any("OS が一致しません" in e for e in rep_meta["errors"]), rep_meta["errors"])
            self.assertTrue(any("ビルド構成が混在" in e for e in rep_meta["errors"]), rep_meta["errors"])

    def test_verify_cli_nested_artifact_layout_and_discovered_mismatch(self):
        discovered = [
            {"assembly": "ReportDiff.Tests", "type": "ReportDiff.Tests.A", "method": "M1", "name": "ReportDiff.Tests.A.M1"},
            {"assembly": "ReportDiff.Tests", "type": "ReportDiff.Tests.B", "method": "M2", "name": "ReportDiff.Tests.B.M2"},
        ]
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            skips_path = root / "skips.json"
            skips_path.write_text(json.dumps({"min_total_tests": 2, "expected_skips": {"macos": []}}), encoding="utf-8")

            d0 = root / "shard-results-macos-0"
            d1 = root / "shard-results-macos-1"
            d0.mkdir()
            d1.mkdir()
            (d0 / "ReportDiff.Tests-shard-00.xml").write_text(
                '<assemblies><assembly errors="0"><collection><test name="ReportDiff.Tests.A.M1" type="ReportDiff.Tests.A" method="M1" result="Pass" time="0.1" /></collection></assembly></assemblies>',
                encoding="utf-8",
            )
            (d1 / "ReportDiff.Tests-shard-01.xml").write_text(
                '<assemblies><assembly errors="0"><collection><test name="ReportDiff.Tests.B.M2" type="ReportDiff.Tests.B" method="M2" result="Pass" time="0.1" /></collection></assembly></assemblies>',
                encoding="utf-8",
            )
            (d0 / "shard-00-manifest.json").write_text(
                json.dumps(make_manifest(0, 2, "macos", {"ReportDiff.Tests": ["ReportDiff.Tests.A"]}, [{"assembly": "ReportDiff.Tests", "file": "ReportDiff.Tests-shard-00.xml"}], discovered)),
                encoding="utf-8",
            )
            (d1 / "shard-01-manifest.json").write_text(
                json.dumps(make_manifest(1, 2, "macos", {"ReportDiff.Tests": ["ReportDiff.Tests.B"]}, [{"assembly": "ReportDiff.Tests", "file": "ReportDiff.Tests-shard-01.xml"}], discovered)),
                encoding="utf-8",
            )

            rc = sharded.main(["--verify", "--shard-count", "2", "--os", "macos", "--out-dir", str(root), "--expected-skips", str(skips_path)])
            self.assertEqual(rc, 0)

            # discovered がシャード間で食い違ったら非ゼロ
            (d1 / "shard-01-manifest.json").write_text(
                json.dumps(make_manifest(1, 2, "macos", {"ReportDiff.Tests": ["ReportDiff.Tests.B"]}, [{"assembly": "ReportDiff.Tests", "file": "ReportDiff.Tests-shard-01.xml"}], discovered[:1])),
                encoding="utf-8",
            )
            rc_mismatch = sharded.main(["--verify", "--shard-count", "2", "--os", "macos", "--out-dir", str(root), "--expected-skips", str(skips_path)])
            self.assertEqual(rc_mismatch, 1)

    def test_stale_artifacts_cleaned_and_partial_failure_still_writes_manifest(self):
        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp)
            stale_manifest = out_dir / "shard-00-manifest.json"
            stale_xml = out_dir / "ReportDiff.Tests-shard-00.xml"
            stale_manifest.write_text("{}", encoding="utf-8")
            stale_xml.write_text("<old/>", encoding="utf-8")

            calls = []

            def fake_run(cmd, **kwargs):
                calls.append(cmd)
                # 1 つ目は失敗、2 つ目は XML を書いて成功するシナリオ
                if "ReportDiff.Core.Tests" in " ".join(cmd):
                    return subprocess.CompletedProcess(cmd, 1, stdout="fail", stderr="err")
                res_dir = Path(cmd[cmd.index("--results-directory") + 1])
                xml_name = cmd[cmd.index("--report-xunit-xml-filename") + 1]
                (res_dir / xml_name).write_text('<assemblies><assembly errors="0"><collection /></assembly></assemblies>', encoding="utf-8")
                return subprocess.CompletedProcess(cmd, 0, stdout="ok", stderr="")

            with mock.patch.object(sharded.subprocess, "run", side_effect=fake_run):
                with self.assertRaises(RuntimeError):
                    sharded.run_single_shard(
                        sharded.DEFAULT_PROJECTS,
                        "Release",
                        0,
                        2,
                        {
                            "ReportDiff.Core.Tests": ["ReportDiff.Tests.C1"],
                            "ReportDiff.Tests": ["ReportDiff.Tests.T1"],
                        },
                        out_dir,
                        "5m",
                        [],
                        "macos",
                    )

            # 両アセンブリが起動され、旧 XML は消え、新マニフェストが exit_code != 0 で書かれる
            self.assertEqual(len(calls), 2)
            m = json.loads(stale_manifest.read_text(encoding="utf-8"))
            self.assertEqual(m["exit_code"], 1)
            self.assertEqual(len(m["xml_files"]), 1)
            self.assertEqual(m["xml_files"][0]["assembly"], "ReportDiff.Tests")

    def test_processor_count_guard_checks_flag_and_inherited_env(self):
        with self.assertRaises(ValueError):
            sharded.validate_processor_count_guard(2, False, {})
        with self.assertRaises(ValueError):
            sharded.validate_processor_count_guard(None, False, {"DOTNET_PROCESSOR_COUNT": "3"})
        # 4 以上またはデバッグ許可フラグは通る
        sharded.validate_processor_count_guard(4, False, {})
        sharded.validate_processor_count_guard(None, False, {"DOTNET_PROCESSOR_COUNT": "4"})
        sharded.validate_processor_count_guard(2, True, {})

    def test_utf8_subprocess_decoding_under_windows_style_output(self):
        # 日本語・絵文字・··· を含む UTF-8 出力を subprocess 経由で文字化けなく読めること
        code = (
            'import sys; sys.stdout.buffer.write('
            '"Discovering tests\\n\\nDiscovered 1 tests in assembly - X.dll\\n'
            '  ReportDiff.Tests.HtmlReportTests.Jp(a: \\"右 59 px、上 24 px\\", b: \\"A😀…\\", c: ···)\\n\\n'
            'Discovered 1 tests.\\n".encode("utf-8"))'
        )
        proc = subprocess.run(
            [sys.executable, "-c", code],
            capture_output=True,
            text=True,
            encoding="utf-8",
            check=True,
        )
        items = sharded.parse_list_tests_output(proc.stdout, "ReportDiff.Tests")
        self.assertEqual(len(items), 1)
        self.assertIn("右 59 px、上 24 px", items[0]["name"])
        self.assertIn("A😀…", items[0]["name"])

    def test_plan_shards_is_deterministic_and_disjoint(self):
        discovered = [
            {"assembly": "ReportDiff.Core.Tests", "type": f"ReportDiff.Tests.C{i}", "method": "M", "name": f"ReportDiff.Tests.C{i}.M"}
            for i in range(5)
        ] + [
            {"assembly": "ReportDiff.Tests", "type": f"ReportDiff.Tests.T{i}", "method": "M", "name": f"ReportDiff.Tests.T{i}.M"}
            for i in range(5)
        ]
        timings = {"ReportDiff.Tests:ReportDiff.Tests.T0": 40.0, "ReportDiff.Tests:ReportDiff.Tests.T1": 30.0}
        s1 = sharded.plan_shards(discovered, timings, 4)
        s2 = sharded.plan_shards(discovered, timings, 4)
        self.assertEqual(s1, s2)
        flat = [(a, c) for shard in s1 for a, cs in shard.items() for c in cs]
        self.assertEqual(len(flat), 10)
        self.assertEqual(len(set(flat)), 10)


class GuardrailsSelfTest(unittest.TestCase):
    def test_solution_projects_detects_unregistered_commented_missing_and_no_release_cfg(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "src/A").mkdir(parents=True)
            (root / "src/B").mkdir(parents=True)
            (root / "src/Commented").mkdir(parents=True)
            (root / "tools/experiments/exp1").mkdir(parents=True)
            (root / "src/A/A.csproj").write_text("<Project />", encoding="utf-8")
            (root / "src/B/B.csproj").write_text("<Project />", encoding="utf-8")
            (root / "src/Commented/Commented.csproj").write_text("<Project />", encoding="utf-8")
            # tools/experiments 配下は除外されること
            (root / "tools/experiments/exp1/Exp.csproj").write_text("<Project />", encoding="utf-8")
            (root / "ReportDiff.sln").write_text(
                'Project("{FAE}") = "A", "src\\A\\A.csproj", "{1111}"\n'
                '# Project("{FAE}") = "Commented", "src\\Commented\\Commented.csproj", "{3333}"\n'
                'Project("{FAE}") = "Ghost", "src\\Ghost\\Ghost.csproj", "{2222}"\n'
                'GlobalSection(ProjectConfigurationPlatforms) = postSolution\n'
                '\t{1111}.Debug|Any CPU.Build.0 = Debug|Any CPU\n'
                'EndGlobalSection\n',
                encoding="utf-8",
            )
            errs = guardrails.check_solution_projects(root)
            self.assertTrue(any("src/B/B.csproj" in e for e in errs), errs)
            self.assertTrue(any("src/Commented/Commented.csproj" in e for e in errs), errs)
            self.assertTrue(any("src/Ghost/Ghost.csproj" in e for e in errs), errs)
            self.assertTrue(any("Release ビルド設定がありません" in e and "src/A/A.csproj" in e for e in errs), errs)
            self.assertFalse(any("Exp.csproj" in e for e in errs), errs)

    def test_repo_hygiene_detects_large_json_open_archive_task_bad_date_and_git_failure(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "docs/verification").mkdir(parents=True)
            (root / "docs/verification/dump.json").write_text("x" * (60 * 1024), encoding="utf-8")
            (root / "docs/verification/v0.1.8-release.json").write_text("x" * (60 * 1024), encoding="utf-8")
            (root / "docs/TASKS_ARCHIVE.md").write_text("# Archive\n- [x] done\n- [ ] forgot\n", encoding="utf-8")
            (root / "tools/experiments/old-exp").mkdir(parents=True)
            (root / "tools/experiments/old-exp/README.md").write_text("EXPIRES: 2026-01-01\n", encoding="utf-8")
            (root / "tools/experiments/bad-date").mkdir(parents=True)
            (root / "tools/experiments/bad-date/README.md").write_text("EXPIRES: 2027-02-30\n", encoding="utf-8")
            (root / "tools/experiments/no-readme").mkdir(parents=True)
            (root / "tools/experiments/active-exp").mkdir(parents=True)
            (root / "tools/experiments/active-exp/README.md").write_text("EXPIRES: 2028-12-31\n", encoding="utf-8")

            errs = guardrails.check_repo_hygiene(root, today=date(2027, 1, 2), require_git=True)
            self.assertTrue(any("dump.json" in e for e in errs), errs)
            self.assertFalse(any("v0.1.8-release.json" in e for e in errs), errs)
            self.assertTrue(any("TASKS_ARCHIVE.md:3" in e for e in errs), errs)
            self.assertTrue(any("old-exp" in e for e in errs), errs)
            self.assertTrue(any("EXPIRES 日付が不正" in e and "bad-date" in e for e in errs), errs)
            self.assertTrue(any("no-readme" in e for e in errs), errs)
            self.assertFalse(any("active-exp" in e for e in errs), errs)
            self.assertTrue(any(".git" in e for e in errs), errs)

            # git ls-files が非 0 で失敗した場合も無音通過させない
            (root / ".git").mkdir()
            with mock.patch.object(
                guardrails.subprocess,
                "run",
                return_value=subprocess.CompletedProcess(["git"], 128, stdout="", stderr="dubious ownership"),
            ):
                git_errs = guardrails.check_repo_hygiene(root, today=date(2027, 1, 2), require_git=True)
            self.assertTrue(any("git ls-files" in e and "dubious ownership" in e for e in git_errs), git_errs)

    def test_dependencies_and_licenses_audits_all_layers_xml_quotes_empty_assets_and_nested_src(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "licenses").mkdir()
            (root / "licenses/dependencies.json").write_text(
                json.dumps({"dependencies": {"GoodPkg/1.0.0": "package", "BadLicPkg/1.0.0": "package"}}),
                encoding="utf-8",
            )
            (root / "src/Nested/App/obj").mkdir(parents=True)
            (root / "src/Nested/App/App.csproj").write_text("<Project />", encoding="utf-8")
            (root / "src/Empty/obj").mkdir(parents=True)
            (root / "src/Empty/Empty.csproj").write_text("<Project />", encoding="utf-8")
            (root / "src/Empty/obj/project.assets.json").write_text("{}", encoding="utf-8")
            # 単一引用符と Directory.Build.props の PackageReference も XML 解析で検知する
            (root / "tests/T/obj").mkdir(parents=True)
            (root / "tests/T/T.csproj").write_text(
                "<Project><ItemGroup><PackageReference Include='SixLabors.ImageSharp' Version='3.0.0' /></ItemGroup></Project>",
                encoding="utf-8",
            )
            (root / "Directory.Build.props").write_text(
                "<Project><ItemGroup><PackageReference Update='MuPDFCore' Version='1.0.0' /></ItemGroup></Project>",
                encoding="utf-8",
            )
            pkg_root = root / "pkgs"
            for name, spdx in [
                ("goodpkg/1.0.0", "MIT"),
                ("badlicpkg/1.0.0", "GPL-3.0-only"),
                ("unapproved/1.0.0", "Apache-2.0"),
                ("testgpl/1.0.0", "AGPL-3.0-only"),
            ]:
                pdir = pkg_root / name
                pdir.mkdir(parents=True)
                (pdir / "pkg.nuspec").write_text(
                    f'<package><metadata><license type="expression">{spdx}</license></metadata></package>',
                    encoding="utf-8",
                )
            assets = {
                "project": {"restore": {"projectPath": str(root / "src/Nested/App/App.csproj")}},
                "packageFolders": {str(pkg_root): {}},
                "libraries": {
                    "GoodPkg/1.0.0": {"type": "package", "path": "goodpkg/1.0.0"},
                    "BadLicPkg/1.0.0": {"type": "package", "path": "badlicpkg/1.0.0"},
                    "Unapproved/1.0.0": {"type": "package", "path": "unapproved/1.0.0"},
                },
            }
            (root / "src/Nested/App/obj/project.assets.json").write_text(json.dumps(assets), encoding="utf-8")
            # tests/ 側の AGPL 推移パッケージも検出されること
            test_assets = {
                "project": {"restore": {"projectPath": str(root / "tests/T/T.csproj")}},
                "packageFolders": {str(pkg_root): {}},
                "libraries": {"TestGpl/1.0.0": {"type": "package", "path": "testgpl/1.0.0"}},
            }
            (root / "tests/T/obj/project.assets.json").write_text(json.dumps(test_assets), encoding="utf-8")

            errs = guardrails.check_dependencies_and_licenses(root, require_assets=True)
            self.assertTrue(any("SixLabors.ImageSharp" in e for e in errs), errs)
            self.assertTrue(any("MuPDFCore" in e for e in errs), errs)
            self.assertTrue(any("Unapproved/1.0.0" in e for e in errs), errs)
            self.assertTrue(any("GPL-3.0-only" in e for e in errs), errs)
            self.assertTrue(any("AGPL-3.0-only" in e for e in errs), errs)
            self.assertTrue(any("libraries が空または不正" in e for e in errs), errs)
            self.assertFalse(any("GoodPkg/1.0.0" in e for e in errs), errs)

    def test_markdown_links_fences_percent_encoding_fullwidth_space_refs_and_zip_boundary(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "docs").mkdir()
            (root / "src").mkdir()
            (root / "examples").mkdir()
            (root / "src/Code.cs").write_text("// code", encoding="utf-8")
            (root / "examples/settings.yaml").write_text("dpi: 300\n", encoding="utf-8")
            (root / "examples/readme.txt").write_text("not yaml\n", encoding="utf-8")
            (root / "docs/SPEC.md").write_text(
                "# 仕様書\n\n## 日本語\u3000見出し\n\n## Foo\n\n## Foo-1\n\n## Foo\n",
                encoding="utf-8",
            )
            (root / "README.md").write_text(
                "[ok-fw](docs/SPEC.md#%E6%97%A5%E6%9C%AC%E8%AA%9E%E8%A6%8B%E5%87%BA%E3%81%97)\n"
                "[ok-dup](docs/SPEC.md#foo-2)\n"
                "[ok-yaml](examples/settings.yaml)\n"
                "[bad-example](examples/readme.txt)\n"
                "[bad-anchor](docs/SPEC.md#存在しない見出し)\n"
                "[bad-path](docs/MISSING.md)\n"
                "[outside-zip](src/Code.cs)\n"
                '``[ignored-double-bt](docs/IGNORED.md)``\n'
                "````markdown\n```\n[inside-4bt](docs/INSIDE_FENCE.md)\n````\n"
                "[after-4bt-broken](docs/AFTER_FENCE_MISSING.md)\n"
                "[ref-broken]: docs/REF_MISSING.md\n"
                '<a href="docs/HTML_MISSING.md">x</a>\n',
                encoding="utf-8",
            )
            errs = guardrails.check_markdown_links(root)
            self.assertFalse(any("日本語見出し" in e or "E6%97%A5" in e for e in errs), errs)
            self.assertFalse(any("foo-2" in e for e in errs), errs)
            self.assertFalse(any("settings.yaml" in e for e in errs), errs)
            self.assertFalse(any("IGNORED.md" in e for e in errs), errs)
            self.assertFalse(any("INSIDE_FENCE.md" in e for e in errs), errs)
            self.assertTrue(any("readme.txt" in e and "ZIP 同梱範囲外" in e for e in errs), errs)
            self.assertTrue(any("存在しない見出し" in e for e in errs), errs)
            self.assertTrue(any("MISSING.md" in e for e in errs), errs)
            self.assertTrue(any("src/Code.cs" in e and "ZIP 同梱範囲外" in e for e in errs), errs)
            self.assertTrue(any("AFTER_FENCE_MISSING.md" in e for e in errs), errs)
            self.assertTrue(any("REF_MISSING.md" in e for e in errs), errs)
            self.assertTrue(any("HTML_MISSING.md" in e for e in errs), errs)

    def test_offline_html_static_catches_star_selector_escaped_protocol_relative_and_fake_csp(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            rep = root / "src/ReportDiff.Report"
            rep.mkdir(parents=True)
            (rep / "HtmlReportWriter.cs").write_text(
                'const string Csp = "<meta http-equiv=\\"Content-Security-Policy\\" content=\\"default-src \'none\'\\">";\n'
                'const string Bad = "<script src=\\"//cdn.example/a.js\\"></script>";\n',
                encoding="utf-8",
            )
            # コメント内だけの CSP は無効扱い
            (rep / "HtmlDiffList.cs").write_text(
                "// Content-Security-Policy default-src 'none'\nconst string Html = \"<html>\";\n",
                encoding="utf-8",
            )
            (rep / "DirectoryReportWriter.cs").write_text(
                'const string Csp = "<meta http-equiv=\\"Content-Security-Policy\\" content=\\"default-src *\\">";\n',
                encoding="utf-8",
            )
            # * セレクタ行・インライン /* comment */ 後ろの外部参照も逃さない
            (rep / "ReportStyles.css").write_text(
                "* { background: url(//cdn.example/x.png); }\n"
                '/* ok */ @import url("font.css");\n',
                encoding="utf-8",
            )

            errs = guardrails.check_offline_html_static(root)
            self.assertTrue(any("HtmlReportWriter.cs:2" in e for e in errs), errs)
            self.assertTrue(any("HtmlDiffList.cs" in e and "Content-Security-Policy" in e for e in errs), errs)
            self.assertTrue(any("DirectoryReportWriter.cs" in e and "Content-Security-Policy" in e for e in errs), errs)
            self.assertTrue(any("ReportStyles.css:1" in e for e in errs), errs)
            self.assertTrue(any("ReportStyles.css:2" in e for e in errs), errs)


class WinExeSmokeSelfTest(unittest.TestCase):
    def test_check_pdf_a4_and_minimal_pdf_structure_and_xref_offsets(self):
        with tempfile.TemporaryDirectory() as tmp:
            p = Path(tmp) / "a4p.pdf"
            p.write_bytes(b"%PDF-1.4\n1 0 obj << /Type /Page /MediaBox [0 0 595.28 841.89] >> endobj\n%%EOF\n")
            info = smoke.check_pdf_a4(p, landscape=False)
            self.assertEqual(info["pages"], 1)
            with self.assertRaises(AssertionError):
                smoke.check_pdf_a4(p, landscape=True)

            # 負の座標・別寸法を含む 2 ページ PDF は確実に拒否する
            bad_neg = Path(tmp) / "neg.pdf"
            bad_neg.write_bytes(
                b"%PDF-1.4\n"
                b"1 0 obj << /Type /Page /MediaBox [0 0 595.28 841.89] >> endobj\n"
                b"2 0 obj << /Type /Page /MediaBox [-10 0 590 500] >> endobj\n%%EOF\n"
            )
            with self.assertRaises(AssertionError):
                smoke.check_pdf_a4(bad_neg, landscape=False)

            # /Type /Page が 2 ページなのに /MediaBox が 1 件しか読めない PDF も拒否する
            mismatch = Path(tmp) / "mismatch.pdf"
            mismatch.write_bytes(
                b"%PDF-1.4\n"
                b"1 0 obj << /Type /Page /MediaBox [0 0 595.28 841.89] >> endobj\n"
                b"2 0 obj << /Type /Page >> endobj\n%%EOF\n"
            )
            with self.assertRaises(AssertionError):
                smoke.check_pdf_a4(mismatch, landscape=False)

            l = Path(tmp) / "a4l.pdf"
            l.write_bytes(b"%PDF-1.4\n1 0 obj << /Type /Page /MediaBox [0 0 841.89 595.28] >> endobj\n%%EOF\n")
            self.assertEqual(smoke.check_pdf_a4(l, landscape=True)["pages"], 1)

            # 最小 PDF の /Length と xref オフセットが厳密一致すること
            minimal = smoke.build_minimal_pdf_bytes("ReportDiff 1000")
            self.assertTrue(minimal.startswith(b"%PDF-1.4\n"))
            m_len = smoke.re.search(rb"<< /Length (\d+) >>\nstream\n(.*?)\nendstream", minimal, smoke.re.DOTALL)
            self.assertIsNotNone(m_len)
            self.assertEqual(int(m_len.group(1)), len(m_len.group(2)))
            m_xref = smoke.re.search(rb"startxref\n(\d+)\n%%EOF", minimal)
            self.assertIsNotNone(m_xref)
            xref_off = int(m_xref.group(1))
            self.assertTrue(minimal[xref_off:].startswith(b"xref\n"))
            for idx, off_m in enumerate(smoke.re.finditer(rb"(\d{10}) 00000 n ", minimal[xref_off:]), 1):
                obj_off = int(off_m.group(1))
                self.assertTrue(minimal[obj_off:].startswith(f"{idx} 0 obj\n".encode("ascii")))

    def test_check_offline_html_rejects_comment_csp_permissive_csp_and_protocol_relative_refs(self):
        with tempfile.TemporaryDirectory() as tmp:
            ok_html = Path(tmp) / "ok.html"
            ok_html.write_text(
                '<html><head><meta http-equiv="Content-Security-Policy" content="default-src \'none\'">'
                '</head><body><script type="application/json" id="result">{"url":"https://example.com"}</script></body></html>',
                encoding="utf-8",
            )
            smoke.check_offline_html(ok_html)

            # コメント内・埋め込み JSON 内だけの CSP は拒否する
            comment_csp = Path(tmp) / "comment_csp.html"
            comment_csp.write_text(
                '<html><body><!-- Content-Security-Policy default-src \'none\' -->'
                '<script type="application/json" id="result">{"h":"Content-Security-Policy"}</script></body></html>',
                encoding="utf-8",
            )
            with self.assertRaises(AssertionError):
                smoke.check_offline_html(comment_csp)

            # 緩い CSP (default-src *) やプロトコル相対 URL (unquoted / CSS url) を拒否する
            for name, body in [
                ("permissive.html", '<html><head><meta http-equiv="Content-Security-Policy" content="default-src *"></head></html>'),
                ("unquoted.html", '<html><head><meta http-equiv="Content-Security-Policy" content="default-src \'none\'"></head><script src=//cdn.example/a.js></script></html>'),
                ("css_url.html", '<html><head><meta http-equiv="Content-Security-Policy" content="default-src \'none\'"><style>p{background:url(//cdn.example/x.png)}</style></head></html>'),
            ]:
                p = Path(tmp) / name
                p.write_text(body, encoding="utf-8")
                with self.assertRaises(AssertionError, msg=name):
                    smoke.check_offline_html(p)

    def test_smoke_main_persists_evidence_even_on_failure(self):
        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp) / "ev"
            missing_exe = Path(tmp) / "missing.exe"
            rc = smoke.main(["--exe", str(missing_exe), "--out-dir", str(out_dir)])
            self.assertEqual(rc, 1)
            rep = json.loads((out_dir / "smoke-report.json").read_text(encoding="utf-8"))
            self.assertEqual(rep["status"], "failed")
            self.assertIn("error", rep)
            self.assertTrue((out_dir / "smoke-summary.md").is_file())


class ContinuousBenchmarkSelfTest(unittest.TestCase):
    def test_check_report_scales_difference_count_and_structural_counts(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            a_pdf = root / "2-a.pdf"
            b_pdf = root / "2-b.pdf"
            a_pdf.write_bytes(b"%PDF-1.4\n%%EOF\n")
            b_pdf.write_bytes(b"%PDF-1.4\n%%EOF\n")
            sha_a = continuous_measure.sha256(a_pdf)
            sha_b = continuous_measure.sha256(b_pdf)
            page1 = {"page": 1, "images": {"a": "pages/p001_a.png"}, "clusters": [{"crops": {"a": "crops/p001_c1.png"}}]}
            reference = {
                "schema_version": 1,
                "tool": {"name": "reportdiff"},
                "config": {"dpi": 300},
                "inputs": {
                    "a": {"path": str(a_pdf.resolve()), "type": "pdf", "pages": 1, "sha256": sha_a},
                    "b": {"path": str(b_pdf.resolve()), "type": "pdf", "pages": 1, "sha256": sha_b},
                },
                "summary": {
                    "status": "different",
                    "pages_compared": 1,
                    "pages_different": 1,
                    "clusters": 3,
                    "absorbed_groups": 1,
                    "difference_count": 4,
                    "structural_change_count": 1,
                    "structural_change_counts": {"inserted": 1, "deleted": 0, "block_moved": 0},
                },
                "pages": [page1],
                "warnings": [{"code": "W", "message": "A・1 ページ: warn"}],
            }
            out_dir = root / "run"
            out_dir.mkdir()
            expanded = {
                "schema_version": 1,
                "tool": {"name": "reportdiff"},
                "config": {"dpi": 300},
                "inputs": {
                    "a": {"path": str(a_pdf.resolve()), "type": "pdf", "pages": 2, "sha256": sha_a},
                    "b": {"path": str(b_pdf.resolve()), "type": "pdf", "pages": 2, "sha256": sha_b},
                },
                "summary": {
                    "status": "different",
                    "pages_compared": 2,
                    "pages_different": 2,
                    "clusters": 6,
                    "absorbed_groups": 2,
                    "difference_count": 8,
                    "structural_change_count": 2,
                    "structural_change_counts": {"inserted": 2, "deleted": 0, "block_moved": 0},
                },
                "pages": [continuous_measure.expand_page(page1, 1), continuous_measure.expand_page(page1, 2)],
                "warnings": [
                    {"code": "W", "message": "A・1 ページ: warn"},
                    {"code": "W", "message": "A・2 ページ: warn"},
                ],
            }
            (out_dir / "result.json").write_text(json.dumps(expanded), encoding="utf-8")
            continuous_measure.check_report(out_dir, reference, 2, [a_pdf, b_pdf])


class EquivalenceRunnerSelfTest(unittest.TestCase):
    def test_requires_explicit_baseline_or_self_compare_flag(self):
        rc = equiv.main([])
        self.assertEqual(rc, 2)


if __name__ == "__main__":
    unittest.main()
