# SharpDeps 2.0 — .NET の C# コード検索、呼び出し関係と変更影響の分析

[English](README.md) · [NuGet](https://www.nuget.org/packages/SharpDeps) · [VS Code](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) · [CLI と MCP](docs/mcp.ja.md) · [変更履歴](CHANGELOG.md)

SharpDeps は、開発者と AI コーディングエージェントがローカルで使える **MCP（Model Context Protocol）サーバー、CLI、VS Code 拡張機能**です。Roslyn で C# と Razor を解析し、呼び出し元、インターフェイスの実装、依存性注入（DI）の登録、ASP.NET Core のルート、Blazor コンポーネント、EF Core のエンティティ、Markdown 文書の関係を一つの SQLite 索引に保存します。

**「この画面で下書きを保存すると、どの処理が動く？」** [Blazor のサンプル](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1)では、`locate` で「保存」を検索すると、`drafts.md:8` の「下書き保存」から `IDraftService` が見つかります。`inspect IDraftService` を実行すると、画面から API までのつながりを確認できます。

| 確認できること | 根拠 |
| --- | --- |
| `LayoutEditor.SaveDraft` が `SaveAsync` を呼ぶ | `LayoutEditor.razor.cs:5` |
| `BrowserDraftService` が `IDraftService` を実装する | `Drafts.cs:10` |
| アプリが実装をスコープ単位で DI に登録する | `Endpoints.cs:14` |
| HTTP クライアントが `POST /api/drafts` を送る | `Drafts.cs:12` |

## インストールして索引を作る

[.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) と、対象のソリューションが指定する SDK を用意します。復元や索引の作成に先立ち、プロジェクトの内容を確認してください。`--trusted` を指定すると、MSBuild のターゲットやソースジェネレーターが実行されることがあります。

NuGet から新規に導入する場合は、ワークスペースのルートで次のコマンドを実行します。`Shop.slnx` は対象のソリューションかプロジェクトに置き換えてください。

```sh
dotnet tool install --global SharpDeps --version 2.0.0
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps sync --check
```

**旧版から更新する場合**、2.0 では Schema 6 の索引が必要です。従来のデータベースと付随ファイルを一緒に保管し、別のチェックアウトで新しい索引を作ります。CLI と MCP では、毎回 `--index .sharpdeps/v6.sqlite` を指定して併用する方法もあります。VS Code は `.sharpdeps/index.sqlite` を使います。Syntamark 3 で作ったプレビュー版の Schema 6 は、元の設定で一度同期してから `sharpdeps check-docs` を実行してください。[移行手順](docs/mcp.ja.md#旧版からの移行)

## MCP で AI エージェントを接続する

`mcpServers` に対応するクライアントでは、次の設定で保存済み索引の検索と鮮度の確認ができます。パスは索引を作ったワークスペースの絶対パスに置き換えてください。

```json
{
  "mcpServers": {
    "sharpdeps": {
      "command": "sharpdeps",
      "args": ["mcp", "--root", "/path/to/workspace"]
    }
  }
}
```

Codex では `codex mcp add sharpdeps -- sharpdeps mcp --root "/path/to/workspace"` で登録できます。グローバルにインストールせずに起動する場合は `dnx SharpDeps@2.0.0 --yes -- mcp --root "/path/to/workspace"` を使います。Skills over MCP 対応のクライアントは、サーバーから `sharpdeps-query` を読み込めます。

`--trusted` を追加すると、ソースを読めるようになり、条件を満たす索引は自動で更新されます。ファイルを保存したときにプロジェクトのコードが実行される場合があります。エージェントからもビルドを要求できるようにする場合だけ、さらに `--allow-mutations` を追加します。[接続と権限](docs/mcp.ja.md#mcp-サーバーを接続する)

## 目的に合わせて MCP ツールを選ぶ

| 調べたいこと | ツール | 引数の例 |
| --- | --- | --- |
| 索引は最新か | `sync` | `{"checkOnly":true}` |
| 機能名やルートから調べたい | `locate` | `{"queries":["保存"]}` |
| どのクラスが実装しているか | `inspect` | `{"queries":["IDraftService"]}` |
| このメソッドをどこから呼ぶか | `relations` | `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}` |
| 画面から SignalR ハブまでどうつながるか | `relations` | `{"symbol":"LayoutEditor","to":"DisplayHub"}` |
| どのテスト、ルート、文書に影響するか | `relations` | `{"mode":"impact","symbols":["IDraftService.SaveAsync","Drafts.cs"]}` |
| ソースの該当行を確認したい | `read` | `{"targets":["LayoutEditor.SaveDraft"]}` |
| どのリンクや明示的なシンボル参照が切れているか | `check_docs` | `{"pathPrefix":"docs/"}` |

AI に調査を依頼するときは、根拠となるファイル名と行番号、索引の鮮度、結果の省略の有無も尋ねてください。`dirty-remapped` は宣言の位置を現在のファイルで確認した印です。呼び出し元は前回の同期時点の情報です。[引数と制限](docs/mcp.ja.md#照会の例)

## CLI で下書き保存の処理を追う

内容を確認した SharpDeps のリポジトリで、PowerShell または POSIX シェルから実行します。`--root` を指定して、サンプル用の索引をリポジトリ全体の索引と分けます。

```sh
cd comparison/fixture-v1
dotnet restore Demo.slnx
sharpdeps sync --trusted --root "$PWD" --target Demo.slnx
sharpdeps locate 保存 --scope docs --root "$PWD"
sharpdeps inspect IDraftService --root "$PWD"
sharpdeps relations IDraftService.SaveAsync --direction incoming --edge-kind calls --root "$PWD"
sharpdeps relations LayoutEditor --to DisplayHub --root "$PWD"
sharpdeps relations --impact IDraftService.SaveAsync Drafts.cs --root "$PWD"
```

最後のコマンドは `GET /editor` と `drafts.md` を返します。この例では影響を受けるテストクラスはありません。通常の呼び出し元検索でテストを含めるには `--include-tests` を指定します。実行時に決まる依存関係は検出できないことがあるため、実行するテストを絞る前に解析範囲と `truncated` を確認してください。

## VS Code で依存関係を開く

VS Code 1.149 以降と .NET 11 ランタイムを用意し、[SharpDeps 拡張機能](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps)をインストールします。CLI は同梱されています。索引があるフォルダーで **SharpDeps: Show Dependency Map** を実行します。接続を選び、**Details** の **Open in editor** で参照元の行を確認できます。

信頼済みのフォルダーでは **SharpDeps: Update Saved Index** で索引を作成・更新できます。別のクライアントで更新した後は **SharpDeps: Refresh Dependency Map** を実行してください。Git のリンクされた作業ツリーでは、メインの索引を維持したまま差分を作業ツリー側に保存できます。

[VS Code ガイド](docs/guide.ja.md) · [Git 作業ツリー](docs/mcp.ja.md#リンクされた-git-作業ツリー) · [V2 の実測値と制約](https://github.com/Htkym/sharpdeps/blob/main/comparison/v2/carbon-final.md) · [文書一覧](https://github.com/Htkym/sharpdeps/blob/main/docs/README.md) · [MIT ライセンス](LICENSE) · [第三者のライセンス](THIRD-PARTY-NOTICES.md)
