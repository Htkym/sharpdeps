# シンボルと依存関係の検索

SharpDeps 2.0 では、CLI、MCP、VS Code が同じ[保存済み索引](index-storage-v2.ja.md)を読みます。以前の `SharpDeps.Query` と QueryHost は廃止しました。

| 目的 | 操作 |
| --- | --- |
| 名前、仕様の用語、ルートから宣言を探す | `locate` |
| 宣言、呼び出し元、実装、DI 登録、関連文書をまとめて調べる | `inspect` |
| 依存関係や 2 点間の最短経路をたどる | `relations`、最短経路には `to` |
| 影響を受けるテスト、ルート、文書を調べる | `relations` の `impact` |
| 信頼済みのワークスペースで本文を読む | `read` |
| 文書のリンクやシンボル指定を確認する | CLI の `check-docs`、MCP の `check_docs` |

各照会は確定済みの世代を使います。世代が変わった後は、名前からシンボル ID を取得し直してください。同期前の変更と、古い行番号を示す表示については [MCP の引数と出力](mcp-stdio-v2.ja.md)を参照してください。

[2.0 の使い方](../mcp.ja.md) · [1.0.1 の検索契約](https://github.com/Htkym/sharpdeps/blob/v1.0.1/docs/contracts/query-context-v1.ja.md)
