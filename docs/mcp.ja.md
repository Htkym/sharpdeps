# SharpDeps CLI と MCP

## .NET のコードを検索する

.NET 11 SDK でツールをインストールします。初回の同期前に、対象の SDK で依存関係を復元してください。`Shop.slnx` は手元のソリューション名かプロジェクト名に置き換えます。同期時にビルド処理やソースジェネレーターが実行されるため、`--trusted` は信頼できるプロジェクトだけに指定してください。

C# と Razor の索引作成には、.NET 11 SDK に含まれる `dotnet-format` の Roslyn を使います。対象プロジェクトが別の SDK に固定されている場合も、同じ `dotnet` から .NET 11 SDK を利用できるようにしてください。対応環境は Windows、Linux（musl を含む）、macOS の x64 と Arm64 です。

```sh
dotnet tool install --global SharpDeps --version 1.0.0
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps locate OrderStore 保存
sharpdeps inspect IOrderStore
sharpdeps relations OrderStore --to SharedLog
sharpdeps status
```

`inspect` では、インターフェイスの実装先、DI の登録箇所、呼び出し元をまとめて確認できます。同名の候補が複数ある場合は、`sharpdeps read "#42" --trusted` のように `locate` の結果にある ID を引用符で囲んで指定します。同期で世代が変わったら、名前から ID を引き直してください。

### MCP サーバーを接続する

作業ディレクトリでクライアントを起動し、stdio の設定に次の項目を追加します。

```json
{"mcpServers":{"sharpdeps":{"command":"sharpdeps","args":["mcp"]}}}
```

[Skills over MCP](https://modelcontextprotocol.io/extensions/skills/overview) に対応するクライアントでは、`sharpdeps-query` を個別にインストールする必要はありません。上の設定を使うと、Claude Code では `/sharpdeps:sharpdeps-query IOrderStore の実装と呼び出し元を調べて` と入力できます。

`skills/list` と `skills/get` は、スキルの説明と各ファイルの URI、バイト数、SHA-256 を返します。配信対象はサーバーに同梱したファイルだけです。`resources/read` で `skill://sharpdeps-query/SKILL.md` や日英の参照資料を取得できます。スキルの取得に索引や `--trusted` は不要です。

概念やルートを探すには `locate` を使います。インターフェイスを `inspect` に渡すと、`impl_bridge` に実装先が表示されます。最短経路を調べるには `relations` に `{"symbol":"OrderStore","to":"SharedLog"}` を渡してください。

ソースの読み取りと Markdown の自動更新を許可する場合は、サーバーの引数に `--trusted` を加えます。ビルドも許可する場合は `--allow-mutations` を追加してください。

Schema 5 では索引を作り直す必要があります。以前の DB を残すには、同期時と照会時の両方で `--index .sharpdeps/v5.sqlite` を指定してください。[CLI と MCP の操作ガイド](../README.ja.md)に詳しい手順があります。

## 索引の同期

編集後は初回と同じ条件で `sync` を実行します。全体を解析し直すには `--full` を指定してください。`sync --check-only` と `status` で索引内のファイルの変更を確認できます。保存のたびに更新するには `watch --trusted` を使います。CLI は既定でテキストを返します。JSON で受け取るには `--json` を指定します。

`--root` を省略すると、親ディレクトリをたどって索引、Git の管理情報、ソリューションを探します。Git の作業ツリーに索引がない場合、メインの索引を読み取り専用で参照します。作業ツリー専用の索引を作るには `sharpdeps sync --trusted --local-index` を実行してください。

## 照会の例

```sh
sharpdeps locate 保存 --scope docs
sharpdeps relations IOrderStore --direction incoming --edge-kind calls --include-tests
sharpdeps read "#42" --trusted --start-line 6 --end-line 12
sharpdeps check-docs --path-prefix docs/
sharpdeps sync --check-only --json
```

検索結果は既定でテストを除外します。対象プロジェクトの選択や動的に構築されるルートによっては、依存関係の一部が表示されません。

[MCP の引数](contracts/mcp-stdio-v2.ja.md) · [差分同期](contracts/incremental-update-v2.ja.md) · [保存形式](contracts/index-storage-v2.ja.md)
