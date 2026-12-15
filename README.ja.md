# SharpDeps

[English](https://github.com/Htkym/sharpdeps/blob/main/README.md) · [MCP サーバー（NuGet）](https://www.nuget.org/packages/SharpDeps) · [VS Code 拡張機能](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps)

SharpDeps は C# のコード検索と依存関係の調査に使えるローカルの MCP（Model Context Protocol）サーバーです。AI アシスタントは .NET のプロジェクトをまたいでメソッドの呼び出し元や呼び出し先をたどり、該当するファイルと行番号を回答に添えられます。VS Code 拡張機能ではプロジェクト間の参照から個々の型の依存関係まで、マップを見ながら調べられます。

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

概念やルートを探すには `locate` を使います。インターフェイスを `inspect` に渡すと、`impl_bridge` に実装先が表示されます。最短経路を調べるには `relations` に `{"symbol":"OrderStore","to":"SharedLog"}` を渡してください。

ソースの読み取りと Markdown の自動更新を許可する場合は、サーバーの引数に `--trusted` を加えます。ビルドも許可する場合は `--allow-mutations` を追加してください。

Schema 5 では索引を作り直す必要があります。以前の DB を残すには、同期時と照会時の両方で `--index .sharpdeps/v5.sqlite` を指定してください。[CLI と MCP の操作ガイド](docs/mcp.ja.md)に詳しい手順があります。

## VS Code で依存関係をたどる

VS Code 1.149 以降に [Visual Studio Marketplace の SharpDeps](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) をインストールします。拡張機能は MCP サーバーとは独立して動作します。

1. 信頼できるソリューションフォルダーを開きます。エクスプローラーで `.sln`、`.slnx`、`.slnf`、または `.csproj` ファイルを右クリックし、「SharpDeps: Show Dependency Map」を選びます。
2. プロジェクト参照を見渡すには「クイック」を使います。C# の呼び出しや型参照を調べるには、ソリューションのパッケージを復元してから「セマンティック」を選び、「解析」を押します。
3. マップ上の接続線を選びます。「詳細」に出た参照の横にある「エディターで開く」を押すと、該当するソース行に移動します。

![VS Code で OrderStore から Order への依存関係を選ぶと、詳細欄に OrderStore.cs の参照箇所が表示される](images/evidence-ja.png)

選択中の文脈を AI アシスタントに渡したいときは、「エージェント用にコピー」でクリップボードへコピーできます。クイックモードには .NET 11 ランタイムが必要で、必要に応じて拡張機能が取得できます。セマンティックモードではソリューションの SDK と復元済みの依存パッケージも必要です。アップグレード後に古い report v2 を report v3 へ置き換えるには、元の対象を開いて「解析」を実行してください。[VS Code 操作ガイド](docs/guide.ja.md)

[MIT ライセンス](https://github.com/Htkym/sharpdeps/blob/main/LICENSE) · [サードパーティーのライセンス](THIRD-PARTY-NOTICES.md)
