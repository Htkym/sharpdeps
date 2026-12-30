# SharpDeps 2.3 — .NET の C# コード検索、呼び出し関係と変更影響の分析

[English](README.md) · [NuGet](https://www.nuget.org/packages/SharpDeps) · [AI 向けガイド](https://github.com/Htkym/sharpdeps/blob/main/llms.txt) · [VS Code](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) · [CLI と MCP](docs/mcp.ja.md) · [変更履歴](CHANGELOG.md)

SharpDeps は、開発者と AI コーディングエージェントがローカルで使える **MCP（Model Context Protocol）サーバー、CLI、VS Code 拡張機能**です。Roslyn で C# と Razor を解析し、呼び出し元、インターフェイスの実装、依存性注入（DI）の登録、ASP.NET Core のルート、Blazor コンポーネント、EF Core のエンティティ、Markdown 文書の関係を一つの SQLite 索引に保存します。

| 調べたいこと | アセンブリの検査 | 文字列・構文の検索 | SharpDeps の結果 |
| --- | --- | --- | --- |
| モジュラーモノリスの境界 | 型や名前空間の依存を検査 | `using` やプロジェクト参照を検索 | 禁止した依存の経路を示し、`baseline` に登録した違反と新規違反を区別 |
| 画面から通信先までの経路 | 型やメソッドの参照を確認 | ハンドラー名や URL を検索 | `.razor`、DI 登録、HTTP エンドポイント、SignalR ハブを原文の行で照合 |
| 生成コードと対象フレームワークの差 | 各ビルドの出力を比較 | 生成ファイルや条件付きコンパイルを検索 | 生成元と `intercepted_by` を記録し、TFM ごとの API と呼び出しを比較 |
| Markdown の C# 例 | 参照先の API を確認 | フェンスを検索 | 例を実行せずにコンパイルし、原稿の見出しと行を報告 |
| AI に渡す根拠 | テスト結果を共有 | 一致した箇所を共有 | 信頼済み MCP で `context_pack` を 1 回呼ぶと、抜粋と呼び出し元に加えて未解決・除外・省略も分かる |

[NetArchTest](https://github.com/BenMorris/NetArchTest) や [ArchUnitNET](https://archunitnet.readthedocs.io/en/latest/) ではアセンブリの依存関係を検査できます。[Tree-sitter](https://tree-sitter.github.io/tree-sitter/using-parsers/queries/1-syntax.html) では構文のパターンから該当箇所を探せます。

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
dotnet tool install --global SharpDeps --version 2.3.0
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps sync --check
```

**旧版からの更新**　スキーマ 6 の既存索引では、元の設定で `sharpdeps sync --trusted --full` を一度実行します。以前のスキーマでは `sharpdeps sync --trusted --upgrade` で旧索引を退避して再構築します。[移行手順](docs/mcp.ja.md#旧版からの移行)

SDK と索引の状態は `sharpdeps doctor` で確認できます。依存関係の復元前でも、Markdown と C# の宣言を `Partial` として保存できます。CI では `sharpdeps sync --trusted --require-complete` で C# の意味解析と Markdown の構造を確認し、続けて `sharpdeps check-docs` を実行します。

**解析範囲が `Partial` になる理由を調べるには**、同じ同期コマンドに `--full --json` を付けます。`indexDiagnostic.causes` に原因別の件数と代表例が表示されます。`dynamic` の呼び出し先は、ビルドが成功しても実行時まで決まらないことがあります。

**呼び出し元が 0 件なら削除できる？** `sharpdeps inspect OrderStore.Save` で、直接の呼び出し元、インターフェイス経由の呼び出し元、同名で呼び出し先が未確定の箇所を分けて確認できます。削除を判断する前に、候補のファイルと行を確認してください。

| 目的 | コマンド |
| --- | --- |
| 変更の影響を受けるテスト・ルート・文書を調べる | `sharpdeps relations --impact --git-diff HEAD --json` |
| 循環依存、DI のライフタイム、文書の記載漏れを検査する | `sharpdeps check` |
| 保存した変更を同期前に診断する | `sharpdeps inspect OrderStore.Save --trusted --include-diagnostics` |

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

Codex では `codex mcp add sharpdeps -- sharpdeps mcp --root "/path/to/workspace"` で登録できます。グローバルにインストールせずに起動する場合は `dnx SharpDeps@2.3.0 --yes -- mcp --root "/path/to/workspace"` を使います。Skills over MCP 対応のクライアントは、サーバーから `sharpdeps-query` を読み込めます。

`--trusted` を追加すると、ソースを読めるようになり、条件を満たす索引は自動で更新されます。ファイルを保存したときにプロジェクトのコードが実行される場合があります。エージェントからもビルドを要求できるようにする場合だけ、さらに `--allow-mutations` を追加します。[接続と権限](docs/mcp.ja.md#mcp-サーバーを接続する)

## 目的に合わせて MCP ツールを選ぶ

| 調べたいこと | ツール | 引数の例 |
| --- | --- | --- |
| 信頼済みの索引で変更の根拠をまとめて読むには | `relations` | `{"mode":"context_pack","symbol":"IDraftService.SaveAsync"}` |
| 索引は最新か | `sync` | `{"checkOnly":true}` |
| 機能名やルートから調べたい | `locate` | `{"queries":["保存"]}` |
| どのクラスが実装しているか | `inspect` | `{"queries":["IDraftService"]}` |
| このメソッドをどこから呼ぶか | `relations` | `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}` |
| 画面から SignalR ハブまでどうつながるか | `relations` | `{"symbol":"LayoutEditor","to":"DisplayHub"}` |
| どのテスト、ルート、文書に影響するか | `relations` | `{"mode":"impact","symbols":["IDraftService.SaveAsync","Drafts.cs"]}` |
| ソースの該当行を確認したい | `read` | `{"targets":["LayoutEditor.SaveDraft"]}` |
| どのリンクや明示的なシンボル参照が切れているか | `check_docs` | `{"pathPrefix":"docs/"}` |

knowledge-compiler などで作った Open Knowledge Format（OKF）v0.3 のノートは、`sharpdeps check-docs` で C# の宣言との整合性を確認できます。コードの変更がどのノートに影響するかは `relations --impact` で調べます。LithoSharp でノートと .NET API リファレンスを一緒に公開する手順は、[連携ガイド](https://htkym.github.io/lithosharp/reference/ja/knowledge-network/)を参照してください。

AI に調査を依頼するときは、根拠となるファイル名と行番号、索引の鮮度、結果の省略の有無も尋ねてください。`dirty-remapped` は宣言の位置を現在のファイルで確認した印です。呼び出し元は前回の同期時点の情報です。[引数と制限](docs/mcp.ja.md#照会の例)

## 変更の影響をまとめて調べる

`sharpdeps context-pack IDraftService.SaveAsync --trusted` で、宣言、実装、呼び出し元と未解決の範囲を一度に確認できます。MCP では `relations` に `{"mode":"context_pack","symbol":"IDraftService.SaveAsync"}` を渡します。

[変更の影響を調べる](docs/changes.ja.md) では、保存した世代の比較、フレームワークごとの差分、パッケージの更新で影響を受ける利用箇所、コード例と禁止依存の検査を扱います。

## 対応範囲と制約

静的解析だけでは `dynamic` やリフレクション、実行時の設定による呼び出し先を確定できません。結果が空でも `completeness` を確認してください。`check --policy` で解析が不完全な場合は終了コード 4 になります。

コード例は実行しません。信頼済みの同期では MSBuild のターゲットやソースジェネレーターが動くことがあります。Git の変更履歴と実行時の観測を重ねるには CLI を使います。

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

[VS Code ガイド](docs/guide.ja.md) · [Git 作業ツリー](docs/mcp.ja.md#リンクされた-git-作業ツリー) · [2.1 の実測値と制約](https://github.com/Htkym/sharpdeps/blob/main/comparison/v2/sharpdeps-2.1.ja.md) · [文書一覧](https://github.com/Htkym/sharpdeps/blob/main/docs/README.md) · [MIT ライセンス](LICENSE) · [第三者のライセンス](THIRD-PARTY-NOTICES.md)
