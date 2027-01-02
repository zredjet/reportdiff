#!/usr/bin/env python3
"""開発・CI 支援ツール群の自動自己テスト（欠落・重複・予期せぬスキップ・文字コード・異常系検知）。"""

from __future__ import annotations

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

        # 件数不一致を検出
        mismatch = sample.replace("Discovered 3 tests.", "Discovered 4 tests.")
        with self.assertRaises(ValueError):
            sharded.parse_list_tests_output(mismatch, "ReportDiff.Tests")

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


if __name__ == "__main__":
    unittest.main()
