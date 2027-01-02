# ReportDiff

業務帳票の PDF や画像を比較し、変わった箇所を切り出して並べる Windows x64 向け CLI。帳票は手元の PC で処理し、結果をオフラインで読める HTML、印刷用の A4 PDF、機械処理用の JSON に出力する。

**[Windows x64 版をダウンロード（v0.1.8・ZIP）](https://github.com/zredjet/reportdiff/releases/download/v0.1.8/reportdiff-0.1.8-win-x64.zip)** · [SHA256SUMS](https://github.com/zredjet/reportdiff/releases/download/v0.1.8/SHA256SUMS) · [リリースノート](https://github.com/zredjet/reportdiff/releases/tag/v0.1.8)

## レポートの確認と印刷

### 差分だけを見比べる

`--diff-only` を付けると、変更前と変更後を元のページごとに並べる。**A4 横の PDF では、内容の差分に「差分合成」が加わる。** 下の架空の発注書では納品希望日と数量が変わり、封筒が削除され、ラベルシールが追加された。合成画像の緑は変更前だけにあるインク、赤はその他の差分を示す。

![発注書の差分一覧。A4 横の PDF で変更前、変更後、差分合成を同じ倍率で比較](docs/images/sample-diff-only-landscape.png)

| 使い方 | 指定するオプション | 発注書の見本 |
| --- | --- | --- |
| 画面で見比べる | `--diff-only` | [HTML の画面（2 列）](docs/images/sample-diff-only.png) |
| 縦に印刷する | `--diff-only --pdf portrait` | [A4 縦 PDF（2 列）](docs/samples/diff-only/portrait.pdf) |
| 差分合成も印刷する | `--diff-only --pdf landscape` | [A4 横 PDF（3 列）](docs/samples/diff-only/landscape.pdf) |

配布 ZIP を展開し、そのフォルダで PowerShell を開く。次の例では、同梱の検査記録 2 枚を比較して `diff/report.html` と `diff/report.pdf` を作る。この例の終了コード `1` は相違が見つかったことを表す。自分の帳票で試すときは、ファイル名を変更前、変更後の順に置き換える。

```powershell
.\reportdiff.exe compare docs/samples/readme/inspection-a.png docs/samples/readme/inspection-b.png --out diff --diff-only --pdf landscape
Start-Process .\diff\report.pdf
```

- PDF の作成には日本語フォントが必要。生成した PDF は単独で開ける。HTML を省くには `--pdf` と向きに加えて `--no-html` を指定する。JSON と画像は引き続き保存される。
- HTML の画像を選ぶと原寸で開ける。移動するときは `crops/` も一緒に移す。上の発注書の [HTML 見本](docs/samples/diff-only/report.html) も ZIP 内の `docs/samples/diff-only/` から開ける。
- 一致ページは省き、すべて一致すれば「差分なし」と表示する。片側のみ、比較上限、ページ指定は明示する。追加・削除は画像からの推定。比較条件・警告・除外の詳細は `result.json` に残る。

<details>
<summary>同じ発注書を HTML で見る</summary>

![HTML の差分一覧。日付と数量の変更、明細の削除と追加を左右に表示](docs/images/sample-diff-only.png)

</details>

### 同じ変更をまとめて、変わった桁を読む

v0.1.7 から `--diff-only` に次のオプションを追加できる。どちらも既定では無効で、個別に指定できる。

- **`--group-repeats`**　同じ場所で同じ内容に変わった箇所を、対象ページを添えて 1 行にまとめる。位置、変更前後の切り出し、差分合成、PDF の注釈が異なる箇所は個別に表示する。
- **`--highlight-text`**　元画像の下に PDF の短い文字列を添え、変わった文字や桁を太字と下線で示す。文字層がない場合や、対応が曖昧な場合は画像で確認する。

```powershell
.\reportdiff.exe compare 旧.pdf 新.pdf --out diff --diff-only --group-repeats --highlight-text --pdf landscape
```

架空の発注書で、全 4 ページの年度変更と、2 ページ目の納品日、4 ページ目の金額変更を比較した例。差分一覧は **6 か所を 3 行** にまとめる。JSON の件数・画像・終了コードは元の比較結果を維持する。

![共通の年度変更と個別の納品日・金額変更。差分一覧で変更した桁を強調](docs/images/sample-grouped-diffs.png)

[A4 縦の見本](docs/samples/grouped-diffs/portrait.pdf) · [A4 横の見本](docs/samples/grouped-diffs/landscape.pdf) · [HTML の見本](docs/samples/grouped-diffs/report.html)（ZIP の `docs/samples/grouped-diffs/` から開く）

`compare-dir` は各ファイルの中で集約する。[集約条件と文字の扱い](docs/SPEC.md#89-繰り返し差分の集約と文字の強調)も参照。

### 詳細を含む通常のレポート

`--diff-only` を省くと、`report.html` で判定、比較したファイル、相違箇所の順に確認できる。相違のあるページが先に並び、番号は元の帳票のまま。

1. **対象と件数を確認する。** ページを指定したときは、要約に元のページ番号が出る。「件数は一部です」「未集計」と表示された場合は、片側のみのページや比較上限の警告も確認する。
2. **A（基準）と B（比較）を見比べる。** 通常の番号は内容の差分、S 番号は行の挿入・削除・移動を表す。ページ送りがある場合は、同じ原因をまとめた件数とページ別の内訳を区別する。別ページの参照表示は加算しない。
3. **必要な箇所を詳しく見る。** 「ページ画像」で重ね描きと A／B を切り替える。「比較の詳細」でノイズや位置ずれの吸収数、「使った設定・除外領域」で設定値を確認できる。

**印刷用 PDF を作るとき**は、 `--pdf portrait`（A4 縦）または `--pdf landscape`（A4 横）を指定する。比較のたびに向きを選べる。差分が多いときは縦、長い明細を左右で見比べるときは横が読みやすい。

```powershell
.\reportdiff.exe compare A.pdf B.pdf --out result-v --pdf portrait
.\reportdiff.exe compare A.pdf B.pdf --out result-h --pdf landscape
```

出力先の `report.pdf` は単独で印刷できる。判定、対象ファイル、確認欄と差分を中心にまとめ、比較設定の詳細は HTML・JSON に残す。ブラウザーは不要。生成する PC に日本語フォントが必要。指定を省くと PDF は作らない。

v0.1.8 から、印刷用 PDF では対応する日本語フォントのうち使った字形だけを埋め込み、重複を省く。追加の指定は不要。通常表示・差分一覧・フォルダ一覧に適用する。画像の解像度と色は維持する。フォントの形式や埋め込み制限、大きな画像の有無によっては容量が変わらないこともある。

通常の内容差分が 1 ページに 41 件以上あるときは、A と B の全体画像に相違範囲を枠で示す。差分率の上限で集計できないときは「未集計」と両画像を載せる。用紙と帳票が同じ向きなら A と B は別紙、向きが違えば 1 枚に並ぶ。個別の切り出しは HTML または `crops/` を参照する。[公開帳票 129 様式での検証結果](docs/verification/public-forms-20261212.md)

**HTML を印刷するとき**は、ブラウザーの印刷で A4 縦を選ぶ。差分の行には手書き用の確認欄が付く。画面で閉じた相違ページも印刷される。設定や操作ボタン、確認用オーバーレイは省き、片側だけのページや上限で省略したページには判定用の画像を添える。

## 差異のサンプル画面

架空の検査記録を既定設定（normal・300dpi）で比較した例。**数値の変更（80 → 85）、`DRAFT COPY` の削除、`CHECKED` の追加**を検出した。差分画像の緑は A だけのインク、赤はその他の差分を示す。

![3箇所の変更・削除・追加を、変更前後の切り出し画像で比較する一覧](docs/images/sample-differences.png)

「ページ画像」を開くと、赤枠の番号から帳票上の位置を確認できる。

![自作帳票の重ね描き。数値の変更、注記の削除、確認印の追加を赤枠と番号で表示](docs/images/sample-overlay.png)

[入力A](docs/samples/readme/inspection-a.png)・[入力B](docs/samples/readme/inspection-b.png)・[生成済みレポート](docs/samples/readme/result/report.html)を配布ZIPにも同梱している。ZIPを展開してレポートを開くか、次のコマンドで再現できる。

```powershell
.\reportdiff.exe compare docs/samples/readme/inspection-a.png docs/samples/readme/inspection-b.png --out sample-result --raw-overlay
Start-Process .\sample-result\report.html
```

帳票のレイアウト・数値・文言はこのプロジェクトで作成したデモデータで、外部帳票・ロゴ・個人情報は使用していない。自作データと生成コードは本リポジトリのMIT Licenseで提供する。[出自・ライセンス・再生成方法](docs/samples/readme/README.md)を参照。

### 日本語PDFの行挿入・削除

架空の「発注明細書」で、**バーコードスキャナーを1行追加し、ラベルプリンターを1行削除**した例。間の6行は、内容を変えずに1行下へ移動する。A4縦の日本語PDFで、明細本文の罫線を省いた一覧形式としている。

下図の赤・緑の枠は、変更箇所を示す説明用ガイド。入力PDFには着色していない。

![日本語の発注明細書の変更前後。明細035のバーコードスキャナーを追加し、明細100のラベルプリンターを削除](docs/images/sample-pdf-rows.png)

行整列を有効にしてnormal・300dpiで比較すると、**行挿入1件・行削除1件・ブロック移動1件の計3箇所、内容の差分0件**となる。次の画像は通常のHTMLレポートの構造変化一覧。S番号で挿入・移動・削除を示し、元PDFの文字情報も確認できる。

![実際の比較レポート。S1はバーコードスキャナーの行挿入、S2は6行のブロック移動、S3はラベルプリンターの行削除](docs/images/sample-pdf-row-changes.png)

[変更前PDF](docs/samples/readme-rows/order-before.pdf)・[変更後PDF](docs/samples/readme-rows/order-after.pdf)を使い、次のコマンドで再現できる。`rows.enabled` は既定では無効のため、行整列の設定を指定する。

```powershell
.\reportdiff.exe compare docs/samples/readme-rows/order-before.pdf docs/samples/readme-rows/order-after.pdf --out row-sample-result --config examples/rows.yaml
Start-Process .\row-sample-result\report.html
```

企業名・住所・取引内容はすべて自作の架空データ。PDFにはBIZ UDGothicを埋め込んでいる。[出自・フォントのライセンス・再生成方法](docs/samples/readme-rows/README.md)を参照。この例はページ内の行整列であり、ページ送りは無効。[行整列の条件と制限](docs/CONFIGURATION.md#pdfの行整列)も参照。

## Windows で使う

配布 ZIP を展開し、そのフォルダで PowerShell を開く。自己完結の `reportdiff.exe` に .NET ランタイムを含めているため、.NET を別途インストールする構成ではない。初回起動時はネイティブ DLL を一時領域に展開する。[動作条件と配布手順](docs/DISTRIBUTION.md)も参照。

```powershell
.\reportdiff.exe --version
.\reportdiff.exe compare "帳票 旧.pdf" "帳票 新.pdf" --out "比較結果"
$LASTEXITCODE
Start-Process ".\比較結果\report.html"
```

cmd でも `reportdiff.exe compare "帳票 旧.pdf" "帳票 新.pdf" --out "比較結果"` の形で実行できる。終了コードは、次の行で `echo %ERRORLEVEL%` を実行して確認する。

| 終了コード | 意味 |
|---|---|
| `0` | 相違なし |
| `1` | 相違あり。ページ数不一致、差分過多も含む |
| `2` | 引数・設定・読み込み・保存などのエラー。標準エラー出力を確認する |

処理中は `処理中 3 / 20 ページ` のように、現在処理しているページの順番と対象数を表示する。`--pages` 指定時は元ページ番号も添える。通常の端末では同じ行を更新し、ログ保存・パイプ・狭い端末では改行して残す。一括比較ではファイル名も表示する。ページ処理後は「レポート出力中」、最後に日本語の結果要約を 1 行表示する。`--quiet` で進捗・要約を抑止できる（エラーは残る）。終了コード `1` は比較が完了して相違が見つかったことを表す。

### 入力と出力

入力は PDF、PNG、JPEG、BMP、TIFF。拡張子だけでなくファイルの先頭バイトで形式を判定する。画像は 1 ページとして扱い、複数ページ TIFF は先頭ページだけを読む。PDF はページ順で対応付け、大きさが違う場合は左上を合わせて右・下を白で埋め、警告を記録する。画像の拡大縮小は行わない。

```text
比較結果/
  result.json                     # 判定・クラスタ・設定・吸収・除外・警告
  report.html                     # 外部通信不要のレポート
  report.pdf                      # --pdf 指定時の印刷用レポート
  pages/p002_a.png                 # A（基準）
  pages/p002_b.png                 # B（比較対象）
  pages/p002_overlay.png           # 差分・輪郭・番号は赤、除外領域は黄色
  crops/p002_c001_a.png            # クラスタ 1 の切り出し
  crops/p002_c001_b.png
  crops/p002_c001_diff.png
```

通常の HTML では A / B / 重ね描きを切り替え、変更位置（mm）・分類・切り出しを確認できる。レポートを移動するときは出力フォルダごとコピーする。相違のないページの PNG は既定で保存しない。ただし全体補正を適用したページは、補正前後の証拠画像を保存する。

分類は A→B のインクの有無に基づく「追加（推定）」「削除（推定）」「色変更（推定）」「変更」。切り出しの緑は A だけのインク、赤はその他の差分を示す。背景や塗り、形状が明確でない差は「変更」に残すため、業務上の意味や文字の内容を断定する分類ではない。JSON の `kind` にも記録する。[分類の仕様](docs/SPEC.md#111-追加削除変更の分類t2-1)を参照。

近くへの移動を一意に確認できた箇所には「移動（推定）」を付け、A→B の方向・px 数・関連箇所へのリンクを表示する。移動元と移動先が別クラスタでも、番号・検出数はそのまま残る。コピーや反復、移動元に別の変更が残る場合などは、元の分類を維持する。移動も相違として扱う。

```yaml
move:
  search_mm: 5.0       # 各軸の探索距離（0〜20mm）。0 で移動の注釈を無効化
  min_score: 0.98
  min_score_gap: 0.02
```

JSON では `kind: moved`、`shift_px: {dx, dy}`（右・下が正）、`related_cluster_ids` に記録する。クラスタ数は移動操作の件数ではない。サブピクセル・回転・拡縮、複合箇所の一部だけの移動は対象外。画像端や単純な長い線、薄い塗りも推定されないことがある。[移動の仕様](docs/SPEC.md#112-移動の注釈t2-2)を参照。

PDF 入力には、差分矩形に重なる単語全文を A/B 別の「PDF テキスト」として添える。JSON の `text_a` / `text_b` にも記録する。OCR ではなく元 PDF の文字情報なので、不可視の文字や変更されていない部分を含むことがある。画像と併せて確認する。

除外領域に触れる単語は省き、本文は既定で片側 2,000 文字まで（text 設定で調整可能）。回転ページ・未対応の座標・抽出失敗は警告とともにその側の注釈だけを省略し、画像比較を続ける。「該当テキストなし」は抽出成功で対象の単語がない場合、「テキスト注釈なし」は片側が画像、注釈の省略・失敗の場合を示す。画像同士の比較では注釈欄を省く。詳しくは [テキスト注釈の仕様](docs/SPEC.md#113-pdf-テキスト層の注釈t2-3)を参照。

### 全体の位置補正

帳票全体の位置ずれを許容する場合は、次の YAML で全体補正を明示的に有効にする。既定では無効。候補が曖昧、情報が少ない、ページサイズが違う、補正で端の内容が切れる場合は元の画像で比較し、理由をレポートに示す。

```yaml
align:
  enabled: true         # 全体移動を許容する場合だけ有効化
  max_shift_mm: 5.0     # 上下左右それぞれの探索上限（0〜20mm）
  min_score: 0.98       # 一致度の下限
  min_score_gap: 0.02   # 次点候補との差の下限
  min_improvement: 0.05 # 補正なしからの改善量の下限
```

補正は B→A の方向で `global_shift_px` と `GLOBAL_SHIFT_APPLIED` に記録する。補正で相違なしになった場合も、HTML で「B · 補正前」と「B · 補正後」を切り替えられる。差分・除外・PDF テキストの座標は A／補正後 B にそろい、クラスタの移動量は補正後に残った A→B の移動となる。意図的な帳票全体の移動と出力環境のずれは画像から区別できず、有効化により判定や終了コードが変わる。[全体補正の仕様](docs/SPEC.md#114-全体のずれの推定補正t2-4)を参照。

### オプション

```powershell
.\reportdiff.exe compare old.pdf new.pdf --out result --config examples/settings.yaml --profile strict --dpi 300 --pages "1-2,5"
```

| オプション | 動作 |
|---|---|
| `--out dir` | 必須。出力先が未作成または空の場合に保存 |
| `--config file.yaml` | YAML 設定を読み込む |
| `--profile normal/strict/loose` | 位置ずれ・エッジ許容のプロファイルを適用 |
| `--dpi n` | PDF の描画 DPI（72〜1200）を指定 |
| `--pages "1-2,5"` | 1 始まりのページ番号を選択。省略時は全ページ |
| `--save-all-pages` | 相違なしのページ画像も保存 |
| `--no-regions` | 領域・除外の設定を外して監査比較し、元の宣言を記録する |
| `--raw-overlay` | 判定から独立した赤青の確認用画像を、選択した全ページに追加 |
| `--diff-only` | HTML・PDF を差分一覧にする。A4 横の個別 PDF には差分合成も表示 |
| `--group-repeats` | 同じ位置の同一差分をページ間で集約（`--diff-only` と併用） |
| `--highlight-text` | PDF の変更文字・数値を強調（`--diff-only` と併用） |
| `--pdf portrait` / `--pdf landscape` | 印刷用 PDF を追加（A4 縦 / 横） |
| `--no-html` | HTML を省略。JSON・画像と、指定した場合は PDF を保存 |
| `--quiet` | 標準出力の要約を抑止。エラーは表示 |
| `--force` | 指定した出力フォルダ全体を置き換える |
| `--version` | バージョンを表示 |

`--force` は出力フォルダ内の他のファイルも置き換えるため、結果専用のフォルダを指定する。単一ファイル比較の処理中の失敗では旧結果を保持するが、電源断やプロセスの強制終了からの自動復旧機能はない。入力・設定ファイル、作業ディレクトリ、実行ファイルの保存先を含む出力先は指定できない。

## 元画像の赤青オーバーレイで確認する

```powershell
.\reportdiff.exe compare old.pdf new.pdf --out result --raw-overlay
```

「確認用オーバーレイ（補正前）」は A のみを赤、B のみを青、共通部分を薄いグレー（既定 `#CCCCCC`）で表示する。位置補正・除外・差分判定を反映せず、元画像を左上で重ねるため、判定で吸収・除外された違いも確認できる。元カラー A/B にも切り替えられる。濃淡への変換で同じグレー値になる色相差は表示できないので、色は元画像で確認する。

同じ自作サンプルの確認用表示。削除した `DRAFT COPY` は赤、追加した `CHECKED` は青、共通の文字や罫線は薄いグレーになる。差分の輪郭・番号・除外色は加えない。

![確認用オーバーレイ。削除したDRAFT COPYは赤、追加したCHECKEDは青、共通部分は薄いグレー](docs/images/sample-raw-overlay.png)

相違なしのページも保存し、`--save-all-pages` は不要。`pages/p001_raw_overlay.png` は単体で開ける。`--no-html` でも PNG と元サイズ・DPI・白埋め量などの JSON を保存する。`report.raw_overlay: true` でも有効化でき、`compare-dir` の帳票別設定にも対応する。既定は無効。詳細は [出力仕様](docs/SPEC.md#84-確認用オーバーレイ補正前)。

共通色は次の YAML で変更できる。`#` をコメントとして扱わせないため、引用符で囲む。`"#000000"` を指定すると旧バージョンの黒／グレー表示を再現できる。色の変更は比較判定に影響しない。

```yaml
report:
  raw_overlay: true
  raw_overlay_common_color: "#CCCCCC"
```

## フォルダを一括比較する

```powershell
.\reportdiff.exe compare-dir old new --out batch-result --config examples/settings.yaml --rules examples/batch/rules.yaml
```

サブフォルダ・隠しフォルダも探索し、PDF / PNG / JPEG / BMP / TIFF を、NFC 正規化・大小文字を区別しない相対パスで対応させる。片側だけのファイルは存在の差分として一覧に表示し、内容は検査しない。その他の拡張子は対象外一覧へ記録する。名前の衝突、リンク・ジャンクション、入力どうしの包含、入力と出力の重なりは開始前エラーになる。

`batch-result/index.html` が全体の一覧、`index.json` が機械処理用の集計。通常の一覧は、相違・片側のみ・エラー・警告のあるファイルを先に並べる。成功したファイル対は `files/f000001/` 等に従来と同じ個別レポートを保存する。`--pdf` で一覧の `index.pdf` と比較に成功した各組の `files/f000001/report.pdf` 等を同じ向きで作成する。`--diff-only` の一覧には相違・片側のみ・エラーのファイルを載せる。判定欄の ID が個別フォルダ名に対応する。`--no-html` は一覧・個別の両方に適用する。`--pages` も各ファイル対へ適用し、範囲外はその対のエラーとなる。

`--rules` は `compare-dir` 専用。[コメント付きの例](examples/batch/rules.yaml)から、帳票の相対パスの正規表現と設定 YAML を指定する。優先順位は **既定値 → 共通 --config → 一致した設定の指定キー → 明示 --profile → CLI**。複数規則に一致した対はエラーにし、ほかの対は続ける。[設定の重ね方](docs/CONFIGURATION.md#フォルダ比較の帳票別設定)を参照。

終了コードは、全一致が **0**、相違または片側のみが **1**、個別エラーまたは対象 0 件が **2**。破損入力等の個別エラーは一覧を保存して終了する。この場合、**`--force` はエラーを含む新しい一覧で旧結果全体を置き換える**。設定不正・列挙不能・出力障害では旧結果を保持する。共通設定・選択定義・すべての参照設定を含む出力先は指定できない。処理中は入力を更新しない。詳細は [フォルダ比較仕様](docs/SPEC.md#116-フォルダ一括比較t2-6)を参照。

## 設定とプロファイル

[設定リファレンス](docs/CONFIGURATION.md)に全キーの既定値・範囲・影響をまとめている。インク判定、読み順、移動の余白、PDF 注釈の上限、全体補正の探索・支持条件も同じ YAML で調整できる。[全項目の設定例](examples/settings.yaml)と[最小例](examples/minimal.yaml)、[厳密比較](examples/strict.yaml)、[JPEG／スキャン](examples/scan.yaml)、[全体補正](examples/align.yaml)を同梱する。入力 YAML は書き戻さず、コメントを保持する。

まずは設定なしの `normal`・300dpi で比較する。コピーして編集できる [設定例](examples/settings.yaml)は既定値と同じで、除外領域は空になっている。

外部定義には `#` のコメントを記載できる UTF-8 の YAML を使う。承認済みの調整パラメータを網羅し、残る固定値の設定化と説明付き設定例を整える作業は [T2-4a](docs/planning/t2-4a-configuration.md) として管理している。

日時などを除外する例：

```yaml
dpi: 300
exclude:
  - {page: all, x: 150, y: 8, w: 50, h: 6, note: 出力日時}
report:
  crop_margin_mm: 2.0
  snippet_margin_mm: 1.0
  raw_overlay: false
```

長さはすべて mm、座標はページ左上が原点。`page` は `all` または 1 始まりの番号。未知のキーや範囲外の値はエラーになる。実際に使った設定と除外領域は JSON・HTML で確認できる。

レポートの相違行で「除外 YAML」を開くと、その箇所の設定をコピーできる。「YAML を選択」を押すか欄を手動で選択し、`exclude:` の下に半角スペース 2 個を付けて貼り付け、同じ入力・比較設定で再実行する。対象は表示中のページだけ。全体補正を使った場合は A／補正後 B の位置になる。候補には既定で 1mm の余白を付け、0.5mm 単位で外側へ丸める。`report.snippet_margin_mm` で余白を 0〜20mm に調整できる。

設定の優先順位は **既定値 → YAML → 明示した `--profile` → `--dpi`**。プロファイルが上書きするのは `diff.max_shift_mm` と `diff.edge_tolerance` で、`move`・`align` は変えない。`image_dpi` を省略すると最終的な `dpi` に追従する。画像入力では埋め込み DPI を使わず `image_dpi` で mm 換算するため、画像を作った解像度に合わせる。PDF と画像を混在させる場合は `dpi` と `image_dpi` をそろえる。不一致はエラーになる。

| プロファイル | 位置ずれの許容 | エッジの許容係数 | 選ぶ場面 |
|---|---:|---:|---|
| `normal`（既定） | 0.15mm | 0.3 | 通常の帳票比較 |
| `strict` | 0mm | 0 | 同じエンジン・同じ環境の回帰確認。微小な描画差も検出したい場合 |
| `loose` | 0.30mm | 0.3 | 現新比較など、位置の揺れが大きい場合 |

`strict` でも色のしきい値や小さなノイズの除去は残るため、ファイルのバイト単位の一致検査ではない。JPEG・スキャン画像では `diff.color_threshold` を 8〜12 に上げる設定を試せるが、小さな色差を見逃しやすくなる。設定の全項目は [SPEC 7 章](docs/SPEC.md#7-設定ファイル)を参照。

## 領域ごとに比較の厳しさを変える

[examples/regions.yaml](examples/regions.yaml) の `regions` で、明細だけ strict、フッターだけ loose、ロゴは除外、といった設定ができます。領域の境界でも相違箇所は分割されません。

```powershell
.\reportdiff.exe compare old.pdf new.pdf --out result --config examples/regions.yaml
# 領域と除外を外した結果も確認する
.\reportdiff.exe compare old.pdf new.pdf --out audit --config examples/regions.yaml --no-regions
```

レポートには領域の実効設定と、ページ既定値では検出されていた差分の抑制量を表示します。青の破線が領域、薄い橙色が抑制した画素です。抑制した箇所数は通常の相違件数とは別に数えます。`--raw-overlay` の確認用画像は領域設定に依存しません。座標・内包・優先順位は [設定リファレンス](docs/CONFIGURATION.md#領域別の設定)を参照してください。

## 既知の限界

小さい文字が多い帳票は 400dpi を検討する。200dpi 以下では「未／末」「ば／ぱ」などを安定して検出できない。細い線の微妙な濃淡差や 1px 以内の長さの変化は通常設定で吸収される場合がある。行整列が無効、または採用されない場合は、行の挿入でずれた後続行がまとめて差分になる。[既知の限界の一覧](docs/SPEC.md#56-既知の限界仕様)を確認する。

フォントを埋め込んでいない PDF は OS の代替フォントにより描画が変わる。使用フォントの非埋め込みは `NON_EMBEDDED_FONT`、解析失敗・注釈や入力フォームの外観などの検査未完了は `FONT_INSPECTION_INCOMPLETE` として JSON / HTML に理由を表示する。警告だけでは比較結果と終了コードは変わらない。A と B は同じマシンの同じ実行で比較する。詳細は [フォント検査](docs/SPEC.md#115-フォント非埋め込みの警告t2-5)を参照。PDF のパスワード指定、文字認識は現在の対象外。[入力仕様](docs/SPEC.md#4-入力の正規化)と [今後の範囲](docs/SPEC.md#11-phase-2-以降の仕様の概要)を参照。

### ページ送りで確認されている制限

[行整列](examples/rows.yaml)と[隣接ページへの送り](examples/page-flow.yaml)は既定で無効。送りを有効にすると、固定部分・本文の対応・送り帯の元画素の一致を確認し、同じ原因による移動をまとめた件数とページ別の内訳を表示する。送りも相違として扱う。条件が成立しない場合は通常のページ比較に戻る。

末尾に新規ページが 1 枚ある場合や、同じ連鎖に複数の原因がある場合の集約には制限がある。片側だけのページは未比較のまま。[設定と対応範囲](docs/CONFIGURATION.md#隣接ページへの送りと文書集約)と[検証記録](docs/verification/t3-1c-anchored-acceptance.md)を参照。

以下の3件は2026-09-27に元の期待を保持して保留した未解消事項。行整列・ページ送りは限定範囲の機能で、一般的な帳票での自動集約・検出を保証する段階にはない。

| 条件 | 現在の結果と確認方法 |
| --- | --- |
| 末尾の片側ページへ続く二原因で、原因の前側支持が1行の固定例（R-01） | 送りを採用できず、ページ別の10件が未集約で残る。HTML／JSONの見送り理由と元ページを確認する。[診断記録](docs/verification/t3-1c-unpaired-local-support.md) |
| A4・24／48行などの固定9条件（R-02） | 同じ文字・描画命令でも、位置による画素差や本文範囲等の条件で送りを採用できない。通常のページ比較を維持する。疎な帳票の成功例とは分けて扱う。[現行バージョンの再現記録](docs/verification/t3-1c-a4-revalidation.md) |
| 薄色の細線を追加した診断画像（R-03） | 幅36px・高さ1px・BGR128の追加線を両方向とも自動検出できなかった。2026-09-26のメモリ画像診断であり、実PDFや現行バージョンでの再実行ではない。[診断記録](docs/verification/t3-1c-anchored-content.md) |

元カラー／[確認用オーバーレイ](#元画像の赤青オーバーレイで確認する)は判定結果から独立した確認材料として使えるが、未検出の線を自動検出できた証拠にはならない。R-03についてstrictや高DPIで解消することは未確認。保留した期待と再開条件は[進捗台帳](docs/PROGRESS.md#残件台帳)に記録している。

## ソースから実行・ビルドする

.NET 10 SDK を用意する。開発・検証環境は Windows x64 と macOS Apple Silicon。Intel Mac は対象外。macOS Apple Silicon は初回に FFmpeg なしのローカルランタイムを生成する。詳細は [ネイティブ依存の準備](docs/NATIVE_RUNTIME.md)。

```bash
# macOS の初回だけ
python3 tools/build-macos-runtime.py

dotnet build -c Release
# 高速な並列シャード実行（ローカル推奨・多重集合と期待スキップを完全照合）
python3 tools/run-sharded-tests.py --workers 4
# 比較コアのみの高速確認（PDF フィクスチャ不要・701 件）
dotnet test --project tests/ReportDiff.Core.Tests/ReportDiff.Core.Tests.csproj --no-build --no-restore -c Release --parallel none
# 全件逐次実行（テストモジュール同士の並列も抑止）
dotnet test --no-build --no-restore -c Release --max-parallel-test-modules 1 --parallel none --timeout 30m --progress on
dotnet run --no-build -c Release --project src/ReportDiff.Cli -- compare old.pdf new.pdf --out out/result
```

CI は Windows x64 と macOS Apple Silicon のそれぞれで Release ビルド後に 4 シャード並列で全回帰を実行し、照合ジョブで全件の多重集合一致と OS 別期待スキップを検証する。ブラウザーの表示・印刷確認と性能計測は開発時に必要な範囲で行う。

Windows では macOS ランタイムの生成は不要。復元前にローカル NuGet ソースの空フォルダ `out/packages` を作る。Windows 用の自己完結 exe と配布 ZIP の生成手順は [配布手順](docs/DISTRIBUTION.md)を参照。

比較コアの計測は `dotnet run --project tools/ReportDiff.Benchmark -c Release -- 3`。37 件の参照結果との一致や合成 A4・300dpi の計測結果は [T1-4 の検証記録](docs/verification/t1-4-core.md)に記載している。

## 開発資料と確認状況

- [v0.1.8 の検証記録](docs/verification/v0.1.8-release.md)と[進捗台帳](docs/PROGRESS.md)で、印刷用 PDF・差分一覧・通常レポートの変更と確認範囲を確認できる。
- [v0.1.5 の配布準備](docs/verification/v0.1.5-release.md)：行整列・限定範囲のページ送り、保留事項、検証・配布範囲
- [v0.1.4 の配布準備](docs/verification/v0.1.4-release.md)：ページ進捗・共通色の設定・サンプル・検証・配布範囲
- [T3-1a の検証記録](docs/verification/t3-1a-pagemap.md)：座標写像の集約、全1,330テストと95ケースの出力一致

- [PERF-2n の調査記録](docs/verification/perf-2n-continuous.md)：100ページ反復・300/400dpiのメモリ、GC、処理時間と単ページ結果との一致
- [PERF-2m の調査記録](docs/verification/perf-2m-pdf-text.md)：PDFテキスト解析の初回負荷とA/B分担の評価。追加の並列化は導入見送り
- [PERF-2l の検証記録](docs/verification/perf-2l-group-inner.md)：大グループの候補内並列化、メモリ予算と逐次復帰、出力一致、時間とメモリ。v0.1.3に含まれる改善
- [PERF-2j の検証記録](docs/verification/perf-2j-adaptive-features.md)：特徴量の条件付き帯分担・Lab再利用、出力一致、時間とメモリ。v0.1.2はここまでの性能改善を含む
- [v0.1.2 の配布準備](docs/verification/v0.1.2-release.md)：自作サンプル・README画面・ローカル検証・配布確認の範囲
- [T2-6 の検証記録](docs/verification/t2-6-directory.md)：フォルダ比較・設定選択・一覧・時間とメモリ・Windows 配布物
- [SPEC](docs/SPEC.md)：アルゴリズム・設定・入出力の正本
- [TASKS](docs/TASKS.md)：完了範囲と Windows 実機確認リスト
- [T2-4 の検証記録](docs/verification/t2-4-alignment.md)：全体補正・元画像の保存・PDF 座標・性能・Windows 配布物
- [T2-4a の計画](docs/planning/t2-4a-configuration.md)：コメント付き YAML による承認済みパラメータの外部設定整備
- [T2-3 の検証記録](docs/verification/t2-3-text.md)：PDF テキスト・座標・失敗時の継続・長文表示・性能・Windows 配布物
- [T2-2 の検証記録](docs/verification/t2-2-movement.md)：移動量・関連 ID・誤判定防止・PDF 結合・多数候補の計測
- [T2-1 の検証記録](docs/verification/t2-1-classification.md)：分類・切り出し・PDF 結合・ブラウザ・時間とメモリ
- [T1-12 の検証記録](docs/verification/t1-12-distribution.md)：publish・バンドル・配布 ZIP の確認結果
- `CLAUDE.md`：開発ルール。`reference/prototype.py` と `reference/golden/`：比較結果の参照実装と 42 ケース
- [サードパーティ通知](THIRD_PARTY_NOTICES.md)：依存一覧と同梱ライセンス。配布時は `licenses/` を含めて保持する

[GitHub Actions](https://github.com/zredjet/reportdiff/actions/workflows/ci.yml) は Windows x64 / macOS Apple Silicon でビルドとテストを実行する。検証結果は [GitHub Releases](https://github.com/zredjet/reportdiff/releases) に記載する。配布 exe は未署名。[Windows 実機での確認項目](docs/TASKS.md#windows-確認リスト人が実機で行う)は自動テストと分けて管理する。

実帳票は `samples/private/` に置き、Git に含めない。テストには合成データだけを使う。

領域別設定の確認結果・A4 測定・Windows の残確認は [T3-4b 検証記録](docs/verification/t3-4b-regions.md)にまとめています。

## ライセンス

ReportDiff 本体は [MIT License](LICENSE)（Copyright (c) 2026 zredjet）。依存ライブラリ・ネイティブ DLL・内蔵データはそれぞれのライセンスに従い、本体の MIT License では置き換えない。特に Intel IPP は独自の許諾条件を持つ。[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) と [licenses/](licenses/) を参照し、再配布時はこれらと本体の `LICENSE` を保持する。
