# SharpDeps で C# のコードと .NET の依存関係を調べる

[English](README.md) · [NuGet](https://www.nuget.org/packages/SharpDeps) · [VS Code](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) · [リリースノート](CHANGELOG.md)

SharpDeps は Roslyn で .NET ソリューションを解析し、結果をローカルの SQLite に保存します。CLI、MCP（Model Context Protocol）サーバー、VS Code 拡張機能が使うのは同じ索引です。メソッドの呼び出し元やインターフェイスの実装、依存性注入（DI）の登録、HTTP ルート、関連する Markdown を調べられます。

「保存ボタンを押すと、どの API が呼ばれる？」 [Blazor のサンプル](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1)で `sharpdeps inspect IDraftService` を実行すると、次の情報が一度に得られます。

| 調べたいこと | SharpDeps の検索結果 |
| --- | --- |
| `SaveAsync` をどこから呼んでいるか | `LayoutEditor.razor.cs:5` の `LayoutEditor.SaveDraft` |
| 実装クラスと DI の登録箇所はどこか | `Drafts.cs:10` の `BrowserDraftService` を `Endpoints.cs:14` でスコープごとに登録 |
| どの ASP.NET Core エンドポイントに送信するか | `Drafts.cs:12` から `POST /api/drafts` に送信 |
| 仕様書のどこに説明があるか | `drafts.md:8` の「下書き保存」 |

## SharpDeps 2.0 の変更点

- `sharpdeps relations --impact IDraftService.SaveAsync` で、変更の影響を受けるテストクラス、ルート、Markdown 文書を調べられます。`--to` では、Razor コンポーネントから型指定された HTTP クライアントを経て EF Core のエンティティに至る経路をたどれます。
- DI のファクトリ登録とオープンジェネリック、Options の設定、Blazor の画面遷移、JavaScript 呼び出し、SignalR、DTO の派生型も追跡できます。検索には C# の名前の一部や日本語の用語、ルートを使えます。
- 信頼済みのワークスペースでは MCP サーバーが保存したファイルを監視します。同期前でも、`read` と `inspect` は移動した C# や Razor の宣言を探せます。呼び出し元は直近の同期時点の情報です。
- Git のリンクされた作業ツリーで `sync` を実行すると、その作業ツリーに差分を保存します。メインの索引は変わりません。

## インストールと初回の同期

[.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) と、対象のソリューションが指定する SDK を用意します。ワークスペースのルートで、`Shop.slnx` を手元のソリューションかプロジェクトに置き換えて実行してください。同期中に MSBuild の処理やソースジェネレーターが動くため、`--trusted` は信頼できるコードにだけ指定します。

```sh
dotnet tool install --global SharpDeps --version 2.0.0
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps sync --check
```

Syntamark 3 で作成した Schema 6 の索引は、以前と同じ対象と設定で `sharpdeps sync --trusted` を一度実行すると更新できます。見出しへのリンクは大文字と小文字を区別するため、更新後に `sharpdeps check-docs` で確認してください。

1.x または 0.x から移行する場合は、Schema 6 の新しい索引が必要です。以前の索引を残す場合は別のチェックアウトを使うか、CLI と MCP の両方で `--index .sharpdeps/v6.sqlite` を指定してください。VS Code は既定の `.sharpdeps/index.sqlite` を読みます。[旧版からの移行手順](docs/mcp.ja.md#旧版からの移行)

## AI コーディングアシスタントから検索する

ワークスペースで MCP クライアントを起動します。保存済みの索引を検索するには、次のように設定します。

```json
{"mcpServers":{"sharpdeps":{"command":"sharpdeps","args":["mcp"]}}}
```

「下書きを保存するクラスはどれですか。仕様書の該当箇所も教えてください」のように尋ねてみてください。6 つのツールには使い分けの説明があります。Skills over MCP に対応するクライアントでは、同梱の `sharpdeps-query` スキルも使えます。

ソースを読み、既存の索引を自動更新するには `--trusted` を追加します。アシスタントが明示的に同期を依頼できるようにするには、さらに `--allow-mutations` を追加します。[MCP の設定と権限](docs/mcp.ja.md)

## CLI で変更の影響を調べる

[Blazor のサンプル](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1)のディレクトリで、`Demo.slnx` の依存関係を復元し、索引を作成してから実行します。

```sh
sharpdeps locate 保存 --scope docs
sharpdeps inspect IDraftService
sharpdeps relations IDraftService.SaveAsync --direction incoming --edge-kind calls
sharpdeps relations LayoutEditor --to DisplayHub
sharpdeps read LayoutEditor.SaveDraft --trusted
sharpdeps relations --impact IDraftService.SaveAsync Drafts.cs
sharpdeps check-docs
```

テストからの呼び出しも調べるには `--include-tests` を追加してください。`--impact` の例では `GET /editor` と `drafts.md` が見つかります。実行するテストを絞るときは、`truncated` と解析範囲も確認してください。[測定条件と再現手順](https://github.com/Htkym/sharpdeps/tree/main/comparison/v2)

## VS Code で依存関係をたどる

VS Code 1.149 以降に [SharpDeps](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) をインストールし、.NET 11 ランタイムを用意します。拡張機能には CLI が付属します。

1. ワークスペースを開き、`SharpDeps: Show Dependency Map` を実行します。信頼済みのフォルダーでは `SharpDeps: Update Saved Index` で索引を作成、更新できます。
2. マップの接続を選び、詳細欄からエディターで該当行を開きます。
3. CLI や MCP が索引を更新したら、`SharpDeps: Refresh Dependency Map` で最新の世代を読み込みます。

[VS Code ガイド](docs/guide.ja.md) · [MIT ライセンス](LICENSE) · [サードパーティーのライセンス](THIRD-PARTY-NOTICES.md)
