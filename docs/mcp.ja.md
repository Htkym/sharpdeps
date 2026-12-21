# SharpDeps CLI と MCP

[English](mcp.md) · [旧版からの移行](#旧版からの移行) · [スキルの手動導入](#skills-over-mcp-に未対応の場合) · [照会の例](#照会の例)

## .NET のコードを検索する

.NET 11 SDK でツールをインストールします。初回の同期前に、対象の SDK で依存関係を復元してください。`Shop.slnx` は手元のソリューション名かプロジェクト名に置き換えます。同期時にビルド処理やソースジェネレーターが実行されるため、`--trusted` は信頼できるプロジェクトだけに指定してください。

C# と Razor の索引作成には、.NET 11 SDK に含まれる `dotnet-format` の Roslyn を使います。対象プロジェクトが別の SDK に固定されている場合も、同じ `dotnet` から .NET 11 SDK を利用できるようにしてください。対応環境は Windows、Linux（musl を含む）、macOS の x64 と Arm64 です。

```sh
dotnet tool install --global SharpDeps --version 1.0.1
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps locate OrderStore 保存
sharpdeps inspect IOrderStore
sharpdeps relations OrderStore --to SharedLog
sharpdeps status
```

`inspect` では、インターフェイスの実装先、DI の登録箇所、呼び出し元をまとめて確認できます。同名の候補が複数ある場合は、`sharpdeps read "#42" --trusted` のように `locate` の結果にある ID を引用符で囲んで指定します。同期で世代が変わったら、名前から ID を引き直してください。

### MCP サーバーを接続する

索引を作成したディレクトリでクライアントを起動します。[Codex](https://developers.openai.com/codex/mcp/) では `codex mcp add sharpdeps -- sharpdeps mcp` を一度実行してください。`mcpServers` を使うクライアントでは、次の設定を追加します。

```json
{"mcpServers":{"sharpdeps":{"command":"sharpdeps","args":["mcp"]}}}
```

NuGet の MCP サーバー一覧で `SharpDeps` を選び、索引のある作業ディレクトリの絶対パスを指定する方法もあります。1.0.1 からこの起動設定を同梱しています。グローバルにインストールせずに起動する場合は `dnx SharpDeps@1.0.1 --yes -- mcp --root "/path/to/workspace"` を使ってください。

[Skills over MCP](https://modelcontextprotocol.io/extensions/skills/overview) に対応するクライアントでは、`sharpdeps-query` を個別にインストールする必要はありません。上の設定を使うと、Claude Code では `/sharpdeps:sharpdeps-query IDraftService の実装と呼び出し元を調べて` と入力できます。

`skills/list` と `skills/get` は、スキルの説明と各ファイルの URI、バイト数、SHA-256 を返します。配信対象はサーバーに同梱したファイルだけです。`resources/read` で `skill://sharpdeps-query/SKILL.md` や日英の参照資料を取得できます。スキルの取得に索引や `--trusted` は不要です。

概念やルートを探すには `locate` を使います。インターフェイスを `inspect` に渡すと、`impl_bridge` に実装先が表示されます。最短経路を調べるには `relations` に `{"symbol":"OrderStore","to":"SharedLog"}` を渡してください。

ソースの読み取りと Markdown の自動更新を許可する場合は、サーバーの引数に `--trusted` を加えます。ビルドも許可する場合は `--allow-mutations` を追加してください。

## Skills over MCP に未対応の場合

**MCP のツールを直接使う場合**は、上の接続設定をそのまま使えます。次のように AI に依頼してください。スキルのインストールは不要です。

> SharpDeps の `inspect` で `IDraftService` の実装と DI 登録を調べてください。次に `relations` で `IDraftService.SaveAsync` の直接の呼び出し元を調べ、ファイル名と行番号を示してください。

`inspect` の引数は `{"queries":["IDraftService"]}` です。結果の `impl_bridge` に実装先と登録箇所が表示されます。`relations` には `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}` を渡します。手元のコードを調べるときはシンボル名を置き換えてください。

**ローカルの Agent Skills を読み込める場合**は、サーバーが配信する手順と同じものを手動で導入できます。

1. [SharpDeps v1.0.1](https://github.com/Htkym/sharpdeps/releases/tag/v1.0.1) から `sharpdeps-query-1.0.1.zip` と `SHA256SUMS` をダウンロードし、ZIP の SHA-256 を照合します。同じバージョンの[スキルのフォルダー](https://github.com/Htkym/sharpdeps/tree/v1.0.1/skills/sharpdeps-query)をコピーしても構いません。
2. 中身を確認して、クライアントのスキル用フォルダーに ZIP を展開します。`SKILL.md` と同じ階層に `references/` を残してください。既に同名のスキルがある場合は、上書きする前に退避します。
3. 索引を作成したプロジェクトでクライアントを開き直し、スキル一覧に `sharpdeps-query` があることを確認します。

| クライアント | 展開後のプロジェクト内のパス | 呼び出し例 |
| --- | --- | --- |
| [Codex](https://developers.openai.com/codex/skills/) | `.agents/skills/sharpdeps-query/SKILL.md` | `$sharpdeps-query IDraftService.SaveAsync の呼び出し元を調べて` |
| [Claude Code](https://code.claude.com/docs/en/skills) | `.claude/skills/sharpdeps-query/SKILL.md` | `/sharpdeps-query IDraftService.SaveAsync の呼び出し元を調べて` |

ZIP の内容は操作手順と参照資料です。SharpDeps 本体と MCP 接続は別途必要です。サーバーの更新時には手元のスキルも更新してください。サーバーから直接読み込めるようになったら、手動で置いたコピーを外すと重複を防げます。

**MCP 自体を使えない場合**は CLI で検索してください。SharpDeps のリポジトリで次の例を実行すると、Blazor の保存処理と SignalR ハブの関係を確認できます。`--root` でサンプル専用の索引を作成します。

```sh
cd comparison/fixture-v1
dotnet restore Demo.slnx
sharpdeps sync --trusted --root "$PWD" --target Demo.slnx
sharpdeps inspect IDraftService --root "$PWD"
sharpdeps relations IDraftService.SaveAsync --direction incoming --edge-kind calls --root "$PWD"
sharpdeps relations LayoutEditor --to DisplayHub --root "$PWD"
```

## 旧版からの移行

旧版の監視プロセスと MCP サーバーを停止し、`dotnet tool list --global` で導入済みのツールを確認してください。`SharpDeps.Cli` が登録するコマンド名は新版と同じ `sharpdeps` です。一覧にあれば、`dotnet tool uninstall --global SharpDeps.Cli` を実行してから `SharpDeps` をインストールします。

クライアントの起動コマンドを `sharpdeps-mcp` から `sharpdeps` に変更し、引数の先頭に `mcp` を加えます。すべての接続を切り替えたら、旧版の `SharpDeps.Mcp` をアンインストールできます。

Schema 5 の索引は新規に作成します。同じ索引を共有するプロセスでは SharpDeps のビルドをそろえてください。旧 DB を残すには、同期、検索、MCP サーバーの起動時に同じ新しいパスを指定します。

```sh
sharpdeps sync --trusted --target Shop.slnx --index .sharpdeps/v5.sqlite
sharpdeps status --index .sharpdeps/v5.sqlite
sharpdeps mcp --index .sharpdeps/v5.sqlite
```

この例ではクライアントの `args` を `["mcp","--index",".sharpdeps/v5.sqlite"]` にします。[VS Code の保存済み索引](guide.ja.md#保存済み索引を使う)は既定の `.sharpdeps/index.sqlite` だけを読みます。旧索引を残して VS Code でも試す場合は、別の作業コピーを使ってください。

| 旧コマンドやツール | SharpDeps 1.0 |
| --- | --- |
| `sharpdeps-mcp` | `sharpdeps mcp` |
| `index`、`update` | 初回も更新も `sync` |
| `lookup`、`find-symbols` | `locate` で候補を探し、`inspect` で詳細を確認 |
| `read-symbols` | `--trusted` を指定して `read` |

## 差分更新の性能

[README の測定値](../README.ja.md#net-ソリューションの解析にかかる時間)は、復元済みの .NET ソリューションで CLI の同期を操作ごとに 2 回ずつ実行した結果です。開発版の圧縮設定は 1.0 の採用時と同じです。パッケージの復元、検索、VS Code の描画にかかる時間は含みません。

編集後に `sharpdeps sync --trusted --target Shop.slnx --json` を実行すると、`syncMode` で処理の種類を確認できます。変更がない場合は `noop`、Markdown だけを更新した場合は `markdown-delta` です。公開 API のハッシュが同じなら `tier1a-local` で参照元の再解析を省けます。API の変更は `tier1b-cascade`、ビルド設定の変更やキャッシュを再利用できない場合は `tier2-full` になることがあります。全件を解析し直すには `--full` を指定します。

別の測定では、戻り値の式に同じファイルで解決済みの `string.Replace` を追加しました。参照先を再利用して位置を補正する改修により、同期時間の中央値は 3,711 ms から 789 ms に短縮しました（各 3 回）。初めて使うオーバーロードでは再コンパイルが必要になる場合があります。連続編集の測定では、公開プロパティの追加に 17.59 秒、削除に 18.47 秒かかりました。

## 索引の同期

編集後は初回と同じ条件で `sync` を実行します。全体を解析し直すには `--full` を指定してください。`sync --check-only` と `status` で索引内のファイルの変更を確認できます。保存のたびに更新するには `watch --trusted` を使います。CLI は既定でテキストを返します。JSON で受け取るには `--json` を指定します。

`--root` を省略すると、親ディレクトリをたどって索引、Git の管理情報、ソリューションを探します。Git の作業ツリーに索引がない場合、メインの索引を読み取り専用で参照します。作業ツリー専用の索引を作るには `sharpdeps sync --trusted --local-index` を実行してください。

## 照会の例

```sh
sharpdeps locate 保存 --scope docs
sharpdeps relations IOrderStore --direction incoming --edge-kind calls --include-tests
sharpdeps relations --impact OrderStore.Save src/Orders.cs
sharpdeps read "#42" --trusted --start-line 6 --end-line 12
sharpdeps check-docs --path-prefix docs/
sharpdeps sync --check-only --json
```

CLI の `check-docs` は MCP の `check_docs` に対応します。MCP の `sync` に `{"checkOnly":true}` を渡すと、ビルドせずに索引の状態を確認できます。

`inspect` には名前や ID を 8 件まで渡せます。`impl_bridge` には実装先を最大 4 件と、残りの件数を表示します。ほかの実装先を調べるには `relations` に `edgeKinds:["implements"]` を指定してください。

`[stale-lines]` が付いた行番号は引用前に確認してください。信頼済みの作業ディレクトリでは、`read` と `inspect` が編集後の C# や Razor の宣言を探します。`dirty-remapped` が表示された場合、ソースの行番号は現在のものですが、呼び出し元の情報は再同期するまで変わりません。

### 変更後に実行するテストを選ぶ

CLI の `relations --impact` に対応する MCP の引数は `{"mode":"impact","symbols":["OrderStore.Save","src/Orders.cs"]}` です。変更したシンボルやファイルを起点に、最大 8 ホップまで依存関係を逆にたどります。

`affectedTests` には変更箇所に近い順にテストクラスの完全修飾名が並びます。実行対象の指定には `--filter-class` を使えます。確認するルートは `affectedEndpoints`、見直す文書は `affectedDocs` で分かります。既定の応答は 2 KB 以内です。`truncated` が `true` なら起点を絞るか、`limit` で項目ごとの件数を 256 件まで指定してください。

ほかの検索では既定でテストを除外します。対象プロジェクトの選択や動的に構築されるルートによっては、依存関係の一部が表示されません。

[MCP の引数](contracts/mcp-stdio-v2.ja.md) · [差分同期](contracts/incremental-update-v2.ja.md) · [保存形式](contracts/index-storage-v2.ja.md)
