# SharpDeps — C# のコード検索と .NET の依存関係解析

[English](README.md) · [NuGet](https://www.nuget.org/packages/SharpDeps) · [VS Code](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) · [リリースノート](CHANGELOG.md)

SharpDeps は、**C# のコードをローカルで検索できる MCP（Model Context Protocol）サーバー兼 CLI** です。Roslyn で .NET ソリューションを解析し、結果を SQLite に保存します。開発者と AI コーディングアシスタントが同じ索引を使って、メソッドの呼び出し元、インターフェイスの実装、依存性注入（DI）の登録、HTTP ルート、関連する Markdown を調べられます。

**「保存ボタンを押すと、どの API が呼ばれる？」** [Blazor のサンプル](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1)で `sharpdeps inspect IDraftService` を実行すると、次の情報が一度に得られます。

| 調べたいこと | SharpDeps の検索結果 |
| --- | --- |
| `SaveAsync` をどこから呼んでいるか | `LayoutEditor.razor.cs:5` の `LayoutEditor.SaveDraft` |
| 実装クラスと DI の登録箇所はどこか | `Drafts.cs:10` の `BrowserDraftService` を `Endpoints.cs:14` でスコープごとに登録 |
| どの ASP.NET Core エンドポイントに送信するか | `Drafts.cs:12` から `POST /api/drafts` に送信 |
| 仕様書のどこに説明があるか | `drafts.md:8` の「下書き保存」 |

## SharpDeps 1.0 の主な変更

- **編集後の差分更新を高速化しました。** `sharpdeps sync --trusted` で同期するか、`sharpdeps watch --trusted` で保存を監視できます。コンパイラの入力を再利用し、公開 API のハッシュから再解析の範囲を絞ります。Markdown だけを編集した場合は、コードの依存関係をすべて読み込まずにリンクと検索結果を更新できます。
- **CLI と MCP サーバーを一つの .NET ツールに統合しました。** 日本語の仕様書から C# の宣言を探したり、Razor から SignalR までの経路をたどったりできます。Git の作業ツリーからメインの索引を参照することもできます。
- **Skills over MCP に対応しました。** サーバーが6つのツールと一緒に `sharpdeps-query` を配信します。対応クライアントは必要なときにだけ手順を読み込めます。未対応の環境向けに、スキル単体の ZIP も用意しました。

### .NET ソリューションの解析にかかる時間

| .NET ソリューション（41 プロジェクト、入力 2,436 件） | 1 回目 | 2 回目 |
| --- | ---: | ---: |
| 復元後の初回同期 | 15.02 秒 | 16.04 秒 |
| 変更なし | 112 ms | 109 ms |
| Markdown の編集 | 155 ms | 161 ms |
| C# のメソッド本体の編集 | 431 ms | 419 ms |
| 公開プロパティの追加 | 1.72 秒 | 1.92 秒 |

1.0 の開発中に、Windows と .NET SDK 11.0.101 を使ってローカルで測定した結果です。編集の順序でも所要時間が変わります。メソッド本体の文字数を変えてから公開プロパティを追加した場合は 17.59 秒かかりました。[測定条件と差分更新の仕組み](docs/mcp.ja.md#差分更新の性能)

## インストールと初回の索引作成

[.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) をインストールし、作業ディレクトリのルートで次のコマンドを実行します。`Shop.slnx` は対象のソリューション名かプロジェクト名に置き換えてください。同期時に MSBuild のターゲットやソースジェネレーターが実行されるため、`--trusted` は信頼できるプロジェクトだけに指定します。

```sh
dotnet tool install --global SharpDeps --version 1.0.1
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps status
```

**0.x から更新する場合**は、`SharpDeps.Cli` と `SharpDeps.Mcp` を新しい `SharpDeps` に切り替え、Schema 5 の索引を作り直します。インストール前に旧コマンドとの競合を確認してください。[移行手順](docs/mcp.ja.md#旧版からの移行)

## AI コーディングアシスタントから MCP で検索する

作業ディレクトリでクライアントを起動します。`mcpServers` を使うクライアントでは、stdio の設定に次の項目を追加してください。

```json
{"mcpServers":{"sharpdeps":{"command":"sharpdeps","args":["mcp"]}}}
```

NuGet の MCP サーバー一覧で `SharpDeps` を選び、索引のある作業ディレクトリの絶対パスを指定する方法もあります。1.0.1 からこの起動設定を同梱しています。グローバルにインストールせずに起動する場合は `dnx SharpDeps@1.0.1 --yes -- mcp --root "/path/to/workspace"` を使ってください。

**[Skills over MCP](https://modelcontextprotocol.io/extensions/skills/overview) に対応している場合**は、スキルを個別にインストールする必要はありません。Claude Code では `/sharpdeps:sharpdeps-query IDraftService の実装と呼び出し元を調べて` と入力できます。

**Skills over MCP に未対応の場合**も、同じ設定でツールを使えます。AI に「SharpDeps の `inspect` で `IDraftService` の実装を調べ、`relations` で `IDraftService.SaveAsync` の呼び出し元を探して」と依頼してください。スキルを手元に置くには、[GitHub Releases](https://github.com/Htkym/sharpdeps/releases/tag/v1.0.1) の `sharpdeps-query-1.0.1.zip` を展開します。[Codex と Claude Code への導入手順](docs/mcp.ja.md#skills-over-mcp-に未対応の場合)

既定の設定では保存済みの索引を検索できます。ソースの読み取りと Markdown の自動更新を許可する場合は、サーバーの引数に `--trusted` を加えます。MCP 経由のビルドも許可する場合は、さらに `--allow-mutations` を指定してください。

## MCP を使わずに CLI で C# を検索する

次の例は[サンプル](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1)の索引で試せます。自分のプロジェクトで使う場合は、検索語とシンボル名を置き換えてください。

```sh
sharpdeps locate 保存 --scope docs
sharpdeps inspect IDraftService
sharpdeps relations IDraftService.SaveAsync --direction incoming --edge-kind calls
sharpdeps relations LayoutEditor --to DisplayHub
sharpdeps sync --check-only --json
```

テストからの呼び出しも調べるには `--include-tests` を指定します。経路の検索では実装や DI 登録の関係を双方向にたどるため、呼び出しの向きは矢印で確認してください。[CLI と MCP の操作ガイド](docs/mcp.ja.md)

## VS Code で依存関係をたどる

VS Code 1.149 以降に [Visual Studio Marketplace の SharpDeps](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) をインストールします。拡張機能は MCP サーバーとは独立して動作します。

1. 信頼できるソリューションフォルダーを開きます。エクスプローラーで `.sln`、`.slnx`、`.slnf`、または `.csproj` ファイルを右クリックし、「SharpDeps: Show Dependency Map」を選びます。
2. プロジェクト参照を見渡すには「クイック」を使います。C# の呼び出しや型参照を調べるには、ソリューションのパッケージを復元してから「セマンティック」を選び、「解析」を押します。
3. マップ上の接続線を選びます。「詳細」に出た参照の横にある「エディターで開く」を押すと、該当するソース行に移動します。

![VS Code で OrderStore から Order への依存関係を選ぶと、詳細欄に OrderStore.cs の参照箇所が表示される](images/evidence-ja.png)

選択中の文脈を AI アシスタントに渡したいときは、「エージェント用にコピー」でクリップボードへコピーできます。クイックモードには .NET 11 ランタイムが必要で、必要に応じて拡張機能が取得できます。セマンティックモードではソリューションの SDK と復元済みの依存パッケージも必要です。アップグレード後に古い report v2 を report v3 へ置き換えるには、元の対象を開いて「解析」を実行してください。[VS Code 操作ガイド](docs/guide.ja.md)

[MIT ライセンス](https://github.com/Htkym/sharpdeps/blob/main/LICENSE) · [サードパーティーのライセンス](THIRD-PARTY-NOTICES.md)
