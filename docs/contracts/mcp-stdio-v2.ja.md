# MCP stdio の照会仕様

## Skills over MCP

`server/discover`（2026-07-28）と従来の `initialize` は `capabilities.resources` と `capabilities.extensions["io.modelcontextprotocol/skills"]` を返します。`directoryRead` は `true` です。スキルの読み取りには索引や `--trusted` は必要ありません。

| メソッド | 入力と結果 |
| --- | --- |
| `skills/list` | `sharpdeps-query` の説明と配信する全ファイルの URI、バイト数、SHA-256 を返す |
| `skills/get` | `uri` に `skill://sharpdeps-query/SKILL.md` を指定すると、一覧と同じスキル情報を返す |
| `resources/list` | 同梱した Markdown ファイルを列挙する |
| `resources/read` | `uri` に一覧のファイルを指定すると本文を返す |
| `resources/directory/read` | `skill://sharpdeps-query` またはその `/references` の直下を列挙する |
| `resources/templates/list` | テンプレートは空配列を返す |

未公開の URI やメソッドに合わない URI は `-32602` で拒否します。プロジェクト内の同名ファイルは配信しません。[手動でスキルを導入する場合](../mcp.ja.md#skills-over-mcp-に未対応の場合)も、以下のツールと権限は共通です。

## 検索と同期

`{"command":"sharpdeps","args":["mcp"]}` で起動します。引数を省略すると、作業ディレクトリから親をたどって索引や Git のルートを探します。応答の本文はテキストです。行番号は 1 から始まり、終了行を含みます。

| ツール | 必須引数 | 任意の引数 |
| --- | --- | --- |
| `locate` | `queries` 1～16 件 | `scope` は `all`、`code`、`docs`。`includeTests`、`limit`（既定 10） |
| `inspect` | `queries` 1～4 件 | `includeBody`、`includeTests`、`maxChars`（既定 5000） |
| `relations` | `symbol` | `direction`、`edgeKinds`、`depth`（1 または 2）、`to`、`includeTests`、`limit`（既定 50） |
| `read` | `targets` 1～8 件 | `startLine`、`endLine`、`includeGenerated`、`maxChars`（既定 8000） |
| `check_docs` | なし | `pathPrefix`、`checkUnlinkedPublicTypes` |
| `sync` | なし | `full`、`checkOnly` |

`inspect` の `facets` は関係の種類ごとの件数です。実装先が 1～3 件の場合は `impl_bridge` に実装先と DI 登録を表示します。実装型から調べるときは `calls_via_interface` でインターフェイス経由の呼び出しを確認できます。`relations` の `to` に到達先を指定すると、最大 8 辺の経路を検索します。既定は双方向の探索です。

`inspect` の応答が `maxChars` に収まらない場合は、関連するメンバーの名前を `型名.メンバー名` に短縮します。照会した宣言の完全修飾名、シンボル ID、参照箇所は短縮しません。それでも収まらない場合は末尾に省略を示す案内が出ます。`#sid` を使って `read` または `relations` で続きを確認できます。

ソースを読むには `--trusted` が必要です。この指定があると `check_docs` と `locate` の `scope=docs` は変更された Markdown を同期します。ビルドを伴う同期には `--allow-mutations` も必要です。メインの索引を借りている Git 作業ツリーでは更新できません。作業ツリーに専用の索引を作るには CLI で `sharpdeps sync --trusted --local-index` を実行します。
