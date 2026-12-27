# SharpDeps 2.2 のシンボルと依存関係の検索

CLI、MCP、VS Code は同じ[保存済み索引](index-storage-v2.ja.md)を読みます。以前の `SharpDeps.Query` と QueryHost は廃止しました。

| 目的 | 操作 |
| --- | --- |
| 名前、仕様の用語、ルートから宣言を探す | `locate` |
| 宣言、呼び出し元、実装、DI 登録、関連文書をまとめて調べる | `inspect` |
| 文書間のリンクをたどる | CLI の `relations --edge-kind links_doc`、MCP の `relations` に `edgeKinds:["links_doc"]` |
| 依存関係や 2 点間の最短経路をたどる | `relations`、最短経路には `to` |
| 影響を受けるテスト、ルート、文書を調べる | CLI の `relations --impact`、MCP の `relations` に `mode:"impact"` |
| Git の変更から影響を調べる | CLI の `relations --impact --git-diff`、信頼済みの MCP で `relations` に `{"mode":"impact","gitDiff":"HEAD"}` |
| 保存した C# の宣言を同期前に診断する | 信頼済みの CLI で `inspect --include-diagnostics`、MCP で `inspect` に `includeDiagnostics:true` |
| 信頼済みのワークスペースで本文を読む | `read` |
| 文書のリンクやシンボル指定を確認する | CLI の `check-docs`、MCP の `check_docs` |
| 循環依存、DI、ルートとオプション型を検査する | CLI の `check --checks cycles,di,routes`、MCP の `check_docs` に `{"checks":["cycles","di","routes"]}` |

各照会は確定済みの世代を使います。世代が変わった後は、名前からシンボル ID を取得し直してください。同期前の変更と、古い行番号を示す表示については [MCP の引数と出力](mcp-stdio-v2.ja.md)を参照してください。

[検索例と引数](../mcp.ja.md#照会の例) · [索引の世代と保存形式](index-storage-v2.ja.md) · [MCP の権限](mcp-stdio-v2.ja.md)
