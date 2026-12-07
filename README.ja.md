# SharpDeps

[English](https://github.com/Htkym/sharpdeps/blob/main/README.md) · [MCP サーバー（NuGet）](https://www.nuget.org/packages/SharpDeps.Mcp) · [VS Code 拡張機能](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps)

SharpDeps は C# のコード検索と依存関係の調査に使えるローカルの MCP（Model Context Protocol）サーバーです。AI アシスタントは .NET のプロジェクトをまたいでメソッドの呼び出し元や呼び出し先をたどり、該当するファイルと行番号を回答に添えられます。VS Code 拡張機能ではプロジェクト間の参照から個々の型の依存関係まで、マップを見ながら調べられます。

## AI アシスタントにコードについて質問する

メソッドを変更する前に、たとえば次のように質問できます。

> SharpDeps で `OrderStore.Save` を調べてください。このメソッドは何を呼び出していますか。呼び出し箇所のファイル名と行番号を示して、呼び出し先のメソッドの宣言も見せてください。

この例では、`find_symbols` で `OrderStore.Save` を検索し、返された ID を `relations` に渡します。呼び出し先は `direction` に `outgoing` を指定して調べます。

宣言位置をまとめて調べるには、`lookup` に `{"queries":["OrderStore.Save","OrderReceipt"]}` のように完全一致の名前を渡します。仕様書と型の関係は、同じツールに `{"query":"docs/orders.md","symbol":"OrderReceipt"}` を渡すと、宣言位置と参照の根拠がある行を一度に確認できます。

### MCP サーバーを接続する

.NET 11 SDK が選ばれるディレクトリで `SharpDeps.Mcp` 0.7.0 をインストールします。Windows x64 では Native AOT パッケージ（`SharpDeps.Mcp.win-x64`）が自動で選ばれ、`--allow-mutations` 時は同梱のマネージド補助プロセスと PATH 上の .NET 11 ランタイムを使います。その他のプラットフォームではポータブル CoreCLR パッケージ（`SharpDeps.Mcp.any`）が使われます。0.6.0 を利用する場合は、[0.6.0 の操作ガイド](https://github.com/Htkym/sharpdeps/blob/v0.6.0/docs/mcp.ja.md) を参照してください。

```sh
dotnet tool install --global SharpDeps.Mcp --version 0.7.0
```

次にソリューションのディレクトリで `dotnet restore Shop.sln` を実行します（`Shop.sln` は実際のソリューションファイル名に置き換えてください）。索引作成は .NET 10 と .NET 11 の C# プロジェクトに対応しています。解析には対象で選択される SDK を使うため、サーバーが .NET 11 ランタイムで動いていても SDK 10 を使えます。作成済みの索引を照会するだけなら、対象 SDK は不要です。

AI アシスタントの MCP 設定に `sharpdeps-mcp` を stdio サーバーとして追加します。`mcpServers` を使うクライアントの設定例は次のとおりです。

```json
{
  "mcpServers": {
    "sharpdeps": {
      "command": "sharpdeps-mcp",
      "args": ["--root", "/absolute/path/to/Shop", "--trusted", "--allow-mutations"]
    }
  }
}
```

パスはソリューションディレクトリの絶対パスに置き換えてください。この設定は信頼できるワークスペースで使います。`--trusted` を指定すると、AI アシスタントがサーバー経由でソースを読めるようになります。`--allow-mutations` を加えると索引の作成と更新も許可され、その際にプロジェクトのビルド処理やソースジェネレーターが実行されることがあります。Windows x64 で `dotnet tool install` すると `sharpdeps-mcp.cmd` が作成されるため、シェルを介さず起動するクライアントでは `sharpdeps-mcp.cmd` または `sharpdeps-mcp.exe` のフルパスを指定してください。

クライアントを再接続したら、「SharpDeps で `Shop.sln` を Release 構成で索引付けしてください」と依頼します。索引作成が終わったら、コードについて質問できます。大きなソリューションで `index` ツールに `projects` 項目がある場合は、呼び出し元と呼び出し先の両方の `.csproj` ファイルを選んでください。コードを編集した後は、同じプロジェクト選択と構成で索引の更新を依頼します。

自分で索引を作る場合は CLI を使い、MCP 設定から `--allow-mutations` を外してください。AI アシスタントは保存済みの索引を読み取り専用で照会できます。[SharpDeps CLI（NuGet）](https://www.nuget.org/packages/SharpDeps.Cli) · [CLI と MCP のガイド](docs/mcp.ja.md)

`Partial` は、見つからなかった呼び出しが索引範囲の外にある可能性を示します。プロジェクト選択や `.slnf` ソリューションフィルターで範囲を絞った索引は、鮮度を `unverified` として返します。ワークスペース内のファイルを引用する前に、サーバーはその内容を保存時のハッシュと照合します。0.6.0 以前の索引（Schema 1〜3）は Schema 4 用に再作成が必要です。手順は[索引を作成する](docs/mcp.ja.md#索引を作成する)を参照してください。

## VS Code で依存関係をたどる

VS Code 1.149 以降に [Visual Studio Marketplace の SharpDeps](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) をインストールします。拡張機能は MCP サーバーとは独立して動作します。

1. 信頼できるソリューションフォルダーを開きます。エクスプローラーで `.sln`、`.slnx`、`.slnf`、または `.csproj` ファイルを右クリックし、「SharpDeps: Show Dependency Map」を選びます。
2. プロジェクト参照を見渡すには「クイック」を使います。C# の呼び出しや型参照を調べるには、ソリューションのパッケージを復元してから「セマンティック」を選び、「解析」を押します。
3. マップ上の接続線を選びます。「詳細」に出た参照の横にある「エディターで開く」を押すと、該当するソース行に移動します。

![VS Code で OrderStore から Order への依存関係を選ぶと、詳細欄に OrderStore.cs の参照箇所が表示される](images/evidence-ja.png)

選択中の文脈を AI アシスタントに渡したいときは、「エージェント用にコピー」でクリップボードへコピーできます。クイックモードには .NET 11 ランタイムが必要で、必要に応じて拡張機能が取得できます。セマンティックモードではソリューションの SDK と復元済みの依存パッケージも必要です。アップグレード後に古い report v2 を report v3 へ置き換えるには、元の対象を開いて「解析」を実行してください。[VS Code 操作ガイド](docs/guide.ja.md)

[MIT ライセンス](https://github.com/Htkym/sharpdeps/blob/main/LICENSE) · [サードパーティーのライセンス](THIRD-PARTY-NOTICES.md)
