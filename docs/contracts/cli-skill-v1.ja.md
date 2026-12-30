# SharpDeps 2.3 の CLI とエージェントの操作

[CLI と MCP の操作ガイド](../mcp.ja.md)に導入手順、[MCP の仕様](mcp-stdio-v2.ja.md)にツールの権限と入力制限があります。

| 操作 | CLI | MCP |
| --- | --- | --- |
| 鮮度の確認 | `sync --check --json` | `sync` に `{"checkOnly":true}` |
| 変更の根拠をまとめて取得 | `context-pack IDraftService.SaveAsync --trusted` | 信頼済みの `relations` に `{"mode":"context_pack","symbol":"IDraftService.SaveAsync"}` |
| Interceptor の置換先 | `relations App.Setup --edge-kind intercepted_by` | `relations` に `{"symbol":"App.Setup","edgeKinds":["intercepted_by"]}` |
| 変更履歴や実行時の観測を追加 | `impact OrderStore.Save --history HEAD~20..HEAD --scope src --trusted` または `--trace` を指定 | CLI 専用 |
| 機能名から検索 | `locate 保存 --scope docs` | `locate` に `{"queries":["保存"],"scope":"docs"}` |
| 宣言と実装 | `inspect IDraftService` | `inspect` に `{"queries":["IDraftService"]}` |
| 同期前の診断 | `inspect OrderStore.Save --include-diagnostics --trusted` | 信頼済みの `inspect` に `{"queries":["OrderStore.Save"],"includeDiagnostics":true}` |
| 呼び出し元 | `relations IDraftService.SaveAsync --direction incoming --edge-kind calls` | `relations` に `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}` |
| 変更の影響 | `relations --impact Drafts.cs` | `relations` に `{"mode":"impact","symbols":["Drafts.cs"]}` |
| Git の差分の影響 | `relations --impact --git-diff` | 信頼済みの `relations` に `{"mode":"impact","gitDiff":"HEAD"}` |
| ソースの照合 | `read LayoutEditor.SaveDraft --trusted` | 信頼済みの `read` に `{"targets":["LayoutEditor.SaveDraft"]}` |
| 文書のリンクをたどる | `relations "#42" --edge-kind links_doc` | `relations` に `{"symbol":"#42","edgeKinds":["links_doc"]}` |
| 一部のパスを除いて文書を検査する | `check-docs --exclude-prefix drafts/` | `check_docs` に `{"excludePrefixes":["drafts/"]}` |
| 文書、循環依存、DI、ルートの検査 | `check` | `check_docs` に `{"checks":["docs","cycles","di","routes"]}` |

`relations --impact` は既定で JSON を返します。引用する場合は対象の世代とファイルを確認し、世代が変わったら検索し直します。

[差分同期](incremental-update-v2.ja.md) · [保存形式](index-storage-v2.ja.md) · [スキルの導入](../mcp.ja.md#skills-over-mcp-に未対応の場合)

## 変更の確認

`snapshot <label>` で保存し、`diff --from <label>` で現在の世代と比較します。`diff --tfm net10.0..net11.0` は同じ世代の対象フレームワークを比較します。`impact` は根拠の一覧、`context-pack` は抜粋も含む一覧を返します。`check --policy <相対パス>` はコード例と禁止依存を検査します。いずれも `--trusted` が必要です。[引数と出力](../changes.ja.md)を参照してください。
