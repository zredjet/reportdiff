# 調査プローブ・旧ベンチマーク・生検証ログのアーカイブ索引

開発完了済みの調査プローブ・一回限りの移行互換スクリプト・旧個別ベンチマーク・大容量の生検証 JSON ログは、HEAD の検索性と保守性を保つため Git 履歴へ退避しました。

## アーカイブ基点（復元方法）

- **アーカイブ直前コミット SHA（`master` 到達可能）**: `905f90ade01ae2e6e1eb17905759ad47c350232c`
- **ローカルタグ**: `archive/2027-01-probes`
- **復元コマンド例**:
  ```bash
  git worktree add ../reportdiff-archive 905f90ade01ae2e6e1eb17905759ad47c350232c
  # または特定ファイルのみ取り出す場合:
  git show 905f90ade01ae2e6e1eb17905759ad47c350232c:<リポジトリ相対パス>
  ```

---

## 故障パッチ判定試験の結果（削除前の恒久テスト保護確認）

`tools/ReportDiff.PageFlowProbe/`（12,320 行）および `tools/ReportDiff.RowProbe/`（1,726 行）を HEAD から退避するにあたり、主要結論 7 件について製品コードへ一時的な故障パッチを適用し、事前指定した恒久テストが確実に失敗することを確認した（2027-01-02、隔離ワークツリー上で全 7 件実施・保護漏れ 0 件）。

| ID | 検証した調査結論 | 故障パッチ対象（`src/ReportDiff.Core/`） | 検出した恒久テスト | 結果 |
| :--- | :--- | :--- | :--- | :--- |
| FP-1 | 末尾片側ページへ続く共有原因の集約 | `PageFlowTerminalScope.cs` (`Eligible`) | `PageFlowTerminalCoreTests.Terminal_membership_is_all_or_nothing_and_never_completes_the_unpaired_page` | 保護済み |
| FP-2 | 行・送り採用の改善率・支持ゲート | `PageFlowAdoption.cs` (`accepted` 判定) | `PageFlowCliTests.Global_alignment_is_preserved_while_flow_uses_explicit_fallback` ほか | 保護済み |
| FP-3 | 曖昧変位の再検証と同一ページ非送り判定 | `PageFlowAmbiguity.cs` (`FindCore`) | `PageFlowAmbiguityTests.Boundaries_preserve_candidate_ids_and_prove_every_alternative` | 保護済み |
| FP-4 | 数値変更行の完全一致近傍アンカー要件 | `PageFlowNumericRows.cs` (`Find`) | `PageFlowNumericCoreTests.Numeric_proofs_keep_original_text_coordinates_and_budget` | 保護済み |
| FP-5 | 内容面（Anchored）の採用・改善率判定 | `AnchoredAdoption.cs` (`accepted` 判定) | `AnchoredComparisonTests.Higher_improvement_requirement_does_not_hide_the_content_change` ほか | 保護済み |
| FP-6 | Anchored 64 MiB 記述予算上限 | `AnchoredContentBudget.cs` (`TryReserveBytes`) | `AnchoredContentBudgetTests.Growing_a_buffer_accounts_for_old_and_new_capacities_together` ほか | 保護済み |
| FP-7 | 行整列の白帯保持・構造帯除外境界 | `RowComparisonSurface.cs` (`WhiteSpace` 扱い) | `RowComparisonSurfaceTests.White_on_both_sides_must_be_paired_first_and_cannot_be_counted_twice` ほか | 保護済み |

---

## アーカイブ対象一覧と結論・不採用理由の要約

### 1. 調査プローブ群

| 旧パス | 規模 | 目的と結論・不採用理由 | 恒久テスト・後継 |
| :--- | :--- | :--- | :--- |
| `tools/ReportDiff.PageFlowProbe/` | 112 ファイル・12,320 行 | T3-1c のページ送り・共有原因・曖昧変位・数値行・末尾片側ページ・内容面（Anchored）の事前検証とフィクスチャ生成。C/D の差分 0 のみによる送り確定や記述予算超過経路は**不採用**とし、全画素検証と 64 MiB 予算ゲートを採用。フィクスチャ再生成時はコミット `905f90ad` をワークツリー展開して実行可能。 | `PageFlow*CliTests` 8 クラス、`PageFlow*Tests`、`Anchored*Tests` |
| `tools/ReportDiff.RowProbe/` | 17 ファイル・1,726 行 | T3-1b の行整列・内容比較面 C・白帯判定の事前検証。白帯だけの非支持除外は**不採用**とし、純白余白保持と構造帯明示除外を採用。 | `RowComparisonSurfaceTests`、`RowSelectionTests`、`RowAdoptionTests`、`RowCliTests` |

### 2. 旧個別ベンチマーク群（PERF-2a〜2m 完了済み）

| 旧パス | 目的と結論・不採用理由 | 現役の後継 |
| :--- | :--- | :--- |
| `tools/ReportDiff.AlignmentBenchmark/` | T2-4 全体補正の速度計測（完了）。 | `tools/ReportDiff.Benchmark/` |
| `tools/ReportDiff.CandidateBenchmark/` | PERF-2e/2f 初期差分 SIMD・行区間並列の採否調査（行区間並列を採用、追加 SIMD 案は効果不足で**不採用**）。 | `tools/ReportDiff.Benchmark/` |
| `tools/ReportDiff.FeatureBenchmark/` | PERF-2d/2i/2j 特徴量帯並列・条件付き 64 行化の計測（完了）。 | `tools/ReportDiff.Benchmark/` |
| `tools/ReportDiff.PipelineBenchmark/` | PERF-2g パイプライン処理時間内訳の計測（完了）。 | `tools/ReportDiff.ContinuousBenchmark/` |
| `tools/ReportDiff.PngBenchmark/` | PERF-2h PNG 保存 2 並列の計測（100 万画素以上 2 並列を採用、未満は逐次）。 | `PageImageParallelTests` |
| `tools/ReportDiff.RowBenchmark/` | T3-1b 行整列の性能計測（完了）。 | `tools/ReportDiff.Benchmark/` |
| `tools/ReportDiff.SearchBenchmark/` | PERF-2k/2l 大グループ候補内並列の計測（最大 4 worker・1 MiB 制限を採用）。 | `GroupParallelSearchTests` |
| `tools/ReportDiff.TextBenchmark/` | PERF-2m PDF テキスト解析 A/B 並列の評価（効果不足のため追加並列化は**不採用**）。 | `PdfTextTests` |

### 3. 完了済みの一回限り互換・計測スクリプト

| 旧パス | 役割 | 後継 |
| :--- | :--- | :--- |
| `tools/measure-raw-overlay.py` / `tools/measure-regions.py` | T3-6 / T3-4b 導入時の単発計測（完了）。 | `tools/ReportDiff.ContinuousBenchmark/` |
| `tools/probe-periodic-golden.py` | T2-8 図形候補の予備探索（候補選定済み・元候補 R-04 は保留）。再検証用 `tools/verify-periodic-golden.py` は HEAD に保持。 | `tools/verify-periodic-golden.py`、`PeriodicGoldenTests` |
| `tools/verify-directory-cli.py` | T2-6 フォルダ比較の初期実測（完了）。 | `DirectoryCliTests`、`tools/verify-report-equivalence.py` |
| `tools/verify-pagemap-compatibility.py` / `verify-region-compatibility.py` / `verify-row-compatibility.py` | T3-1a / T3-4b / T3-1b 導入時の旧版照合（完了）。 | `tools/verify-report-equivalence.py`（全 5 経路＋PDF＋故障注入自己テスト付き） |

### 4. 生検証ログ JSON（`docs/verification/*.json` 106 件・計約 10.68 MB）

- 各マイルストーンの Markdown 要約（`docs/verification/*.md`）と、公式リリース照合記録 4 件（`docs/verification/v0.1.5-release.json`〜`v0.1.8-release.json`）は HEAD に保持した。
- 機械出力の生ログ・大量ハッシュ一覧・計測生データ JSON（106 件）はコミット `905f90ade01ae2e6e1eb17905759ad47c350232c` へ退避し、今後の自動検証証跡は GitHub Actions の Build Artifact / Release 添付物として保存する運用へ移行した。
