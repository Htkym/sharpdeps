# SharpDeps の照会手順

グラフの照会には Schema 4 の索引を使います。以前の索引を開くと `INDEX_SCHEMA_UPGRADE_REQUIRED` が返ります。元の索引を残すには、新しいパスに索引を作成し、照会時にも同じパスを指定します。

| MCP の操作 | CLI の例 |
|---|---|
| `lookup` | `sharpdeps lookup --root ROOT --query-term OrderService --query-term Submit` |
| `find_symbols` | `sharpdeps find-symbols --root ROOT --query-term OrderService --query-term Submit` |
| `read_symbols` | `sharpdeps read-symbols --root ROOT --ids SYMBOL_ID --trusted` |
| `relations` | `sharpdeps relations --root ROOT --ids SYMBOL_ID --direction incoming --include-candidates` |
| `check_docs` | `sharpdeps check-docs --root ROOT --path-prefix docs/` |

ROOT はワークスペースの絶対パス、SYMBOL_ID は検索結果の ID に置き換えます。MCP では `queries`、`ids`、`direction`、`includeCandidates`、`pathPrefix` を指定します。`relations` と `read_symbols` では、`projectId` または `variantId` で対象を絞れます。照会時間の上限は `maxMilliseconds` で、既定値は2000です。根拠となるソースがある場合、開始行と終了行はともに1から数えます。

本文を取得するときは、信頼済みのホストが対象ファイルのハッシュを照合します。CLI の文書検査で不整合が見つかると終了コード1が返ります。索引の作成や更新には、復元済みの対象と信頼済みの実行環境、実行の許可が必要です。
