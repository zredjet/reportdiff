# 一時的な調査・実験コードの配置規約（`tools/experiments/`）

新しいアルゴリズム検証・プローブ・一時計測コードを作成する場合は、製品ツールと混在させず、このディレクトリ配下に `tools/experiments/<課題名>/` を切って配置します。

## 必須ファイル

各実験フォルダの直下に `README.md` を置き、先頭に以下のメタデータを記載してください：

```markdown
EXPIRES: YYYY-MM-DD
EXIT_CRITERIA: 採用・不採用の判断条件（例: 恒久テストへ移行して削除）
```

## 自動ガードレール（`tools/check-guardrails.py`）

- `EXPIRES` を過ぎた実験フォルダが残っている場合、CI のガードレール検査が失敗します。
- 調査が完了したら、結論と**不採用にした理由**を `docs/ARCHIVE_INDEX.md` に 1 行〜数行で記録し、必要な合成テストを恒久テストへ移してから実験フォルダを削除してください。
- `tools/experiments/` 外の `.csproj` はすべて `ReportDiff.sln` に登録する必要があります。
