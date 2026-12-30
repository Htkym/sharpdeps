# SharpDeps 2.3 の MCP stdio の照会仕様

## 接続と入力

`sharpdeps mcp` は標準入出力で JSON-RPC を扱います。各リクエストは 1 行に収め、UTF-8 で 64 KiB 以内にします。`server/discover` には `2026-07-28` を使います。`initialize` は `2025-11-25` のほか、従来の `2025-06-18`、`2025-03-26`、`2024-11-05` も扱います。

クライアントは応答の ID を要求に対応付けます。ツールの一覧やスキルを取得できても、索引の有無や鮮度は分かりません。`sync` に `{"checkOnly":true}` を渡して確認します。[接続の例](../mcp.ja.md#mcp-サーバーを接続する)も参照してください。 Windows x64 と Linux x64（glibc）のネイティブ版は、信頼済みの既存索引があっても `initialize` と最初の `tools/list` に先に応答します。信頼済みのローカル索引に対する逐次の影響照会は、Git 差分を使わない場合に限り、ホストの準備中にも応答できます。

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
| `inspect` | `queries` 1～8 件 | `includeBody`、`includeDiagnostics`（信頼済みの環境のみ）、`includeTests`、`maxChars`（既定 5000） |
| `relations` | `symbol` | `mode`、`direction`、`edgeKinds`、`depth`（1 または 2）、`to`、`includeTests`、`limit`（既定 50） |
| `relations` による影響調査 | `mode:"impact"` と、`symbol`、`symbols`（1～64 件）、`gitDiff`（1～256 文字、信頼済みの環境のみ）のいずれか 1 つ | `limit`（各項目 1～256 件） |
| `read` | `targets` 1～8 件 | `startLine`、`endLine`、`includeGenerated`、`maxChars`（既定 8000） |
| `check_docs` | なし | `checks` は `docs`、`cycles`、`di`、`routes` から 1～4 件の配列（既定は `["docs"]`）。`pathPrefix`、`excludePrefixes`（各 1～1024 文字の文字列を 1～64 件）、`checkUnlinkedPublicTypes` |
| `sync` | なし | `full`、`checkOnly` |

`inspect` の `facets` は関係の種類ごとの件数です。`impl_bridge` には上位 4 件の実装先と DI 登録が表示され、5 件以上ある場合は残りの件数も分かります。実装型から調べるときは `calls_via_interface` でインターフェイス経由の呼び出しを確認できます。

`relations` の既定の動作は近傍探索（`neighbors`）です。`to` に到達先を指定すると最短経路（`shortest_path`）を双方向に最大 8 ホップまで探索します。`edgeKinds` には `implements`、`binds_options`、`calls_js`、`serializes_polymorphic`、`persists_entity`、`links_doc` などを 1～27 件の配列で指定できます。文書間のリンクをたどるには `{"symbol":"#42","edgeKinds":["links_doc"]}` のように指定します。影響調査では `links_doc` をたどりません。

`includeDiagnostics: true` は、同期前に保存した C# の宣言をディスクから読み、保存済みのコンパイル情報を使って調べます。索引は変更しません。`dirty_diagnostics` はエラーと警告を合わせて最大 20 件、`+calls` と `-calls` は呼び出し先の増減を示します。コンパイル情報を読み込んだ後、診断と比較に 500 ミリ秒を超えると `QUERY_TIMEOUT` を返します。

`impact` はシンボル名、ID、ワークスペースからの相対パスを起点に、依存関係を最大 8 ホップまで逆にたどります。信頼済みのサーバーでは `{"mode":"impact","gitDiff":"HEAD"}` で Git の差分から起点を選べます。未追跡の対象ファイルも含みます。

`seeds` は選んだ起点、`changeScope` は変更範囲の推定（`local`、`cascade`、`docs-only`）、`hops` は各結果への最短距離です。応答の JSON にはテストクラスの完全修飾名（`affectedTests`）、ルート（`affectedEndpoints`）、Markdown のパス（`affectedDocs`）が含まれます。`limit` を省略した場合の影響調査の JSON は 2 KiB 以内です。結果が収まらない場合や差分を起点に対応付けられない場合に `truncated` が `true` になることがあります。

`check_docs` は既定で文書を検査します。`{"checks":["cycles","di","routes"]}` はプロジェクトや名前空間の循環依存、DI の有効期間や未登録のインターフェイス、文書から参照されていないルートとオプション型を調べます。検出件数と最大 100 件の指摘を返します。

`locate` と `inspect` の `[stale-lines]` は保存済みの位置が古い可能性を示します。信頼済みの `read` と `inspect` で `dirty-remapped` が表示された場合、宣言の行番号は編集後の位置です。呼び出し元の位置は再同期後に確認してください。

`inspect` の応答が `maxChars` に収まらない場合は、関連するメンバーの名前を `型名.メンバー名` に短縮します。照会した宣言の完全修飾名、シンボル ID、参照箇所は短縮しません。それでも収まらない場合は末尾に省略を示す案内が出ます。`#sid` を使って `read` または `relations` で続きを確認できます。

ソースを読むには `--trusted` が必要です。この指定があると `check_docs` と `locate` の `scope=docs` は変更された Markdown を同期します。既存の索引と自動選択した解析条件が一致すれば、保存の監視も始まります。監視中はプロジェクトのビルド処理やソースジェネレーターが動く場合があります。

クライアントから `sync` で更新を要求するには `--trusted --allow-mutations` を指定してください。`checkOnly: true` は更新を行いません。メインの索引を参照する Git 作業ツリーでは、明示的な同期で作業ツリー専用の `.sharpdeps/overlay.sqlite` に差分を書き込みます。独立した索引と監視が必要な場合は先に CLI で `sharpdeps sync --trusted --local-index` を実行します。

## 変更の確認

信頼済みの `relations` で `context_pack`、`change_impact`、`diff` を使えます。比較の対象はホストが起動時に登録したリポジトリと現在のルートです。`context_pack` と `change_impact` では `edgeKinds` に `intercepted_by` も指定できます。比較モードに `depth` や `direction` を渡すと、`MCP_ARGUMENT_INVALID` で該当の引数名を返します。履歴と実行時の記録は CLI 専用です。`relations` は `history`、`scope`、`trace` を受け付けません。`check_docs` の `policy` は他の引数と併用できません。比較とポリシーの検査は保存済みの世代を読み、同期や復元を要求しません。[照会の例](../mcp.ja.md)を参照してください。

MCP の `context_pack` では、`items[i].evidenceSpan` が同じページの先行項目を参照する場合があります。`fileIndex` があれば `items[fileIndex].evidenceSpan.filePath`、`keyIndex` があれば `items[keyIndex].evidenceSpan.canonicalKey` を使ってください。どちらも 0 から始まり、別々の項目を指すことがあります。CLI は各範囲に `filePath` と `canonicalKey` を返します。
