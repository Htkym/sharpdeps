# SharpDeps CLI と MCP

このガイドは SharpDeps 0.7.0（Schema 4）を対象にしています。0.6.0 を使用する場合は、[0.6.0 の操作ガイド](https://github.com/Htkym/sharpdeps/blob/v0.6.0/docs/mcp.ja.md) を参照してください。

## Native AOT 版 CLI と MCP の導入とビルド

`dotnet tool install` や `dnx` で `SharpDeps.Cli` または `SharpDeps.Mcp` を導入すると、Windows x64 では Native AOT パッケージ（`SharpDeps.Cli.win-x64` / `SharpDeps.Mcp.win-x64`）、その他のプラットフォームではポータブル CoreCLR パッケージ（`SharpDeps.Cli.any` / `SharpDeps.Mcp.any`）が自動で選ばれます。Windows x64 のツールでも、グラフ照会はネイティブ実行ファイルで動き、索引作成・更新・管理コマンドは同梱の `managed/` と PATH 上の .NET 11 ランタイムを使います。

ソースから手元で Native AOT 版をビルドする場合は、.NET 11 SDK と C++ リンカーを用意します。Windows x64 では Visual Studio の x64 開発者シェルで次のコマンドを実行してください。

```powershell
dotnet publish analyzer/src/SharpDeps.Cli.Native -c Release -r win-x64 -o artifacts/sharpdeps-native
```

`artifacts/sharpdeps-native/sharpdeps.exe` は通常版と同じ引数を受け取り、グラフ照会をネイティブプロセスで実行します。出力ディレクトリは同梱の `managed/SharpDeps.Cli.dll` と一式で配置し、索引作成・更新・管理コマンドには PATH 上の .NET 11 ランタイムを使ってください。`dotnet SharpDeps.Cli.dll` とポータブルな `any` パッケージはマネージド版を使います。どちらも同じ Schema 4 の索引を扱えます。

MCP サーバーも個別にビルドできます。

```powershell
dotnet publish analyzer/src/SharpDeps.Mcp.Native -c Release -r win-x64 -o artifacts/sharpdeps-mcp-native
```

クライアントの `command` に出力先の `sharpdeps-mcp.exe` の絶対パスを設定します。`--root`、`--index`、信頼設定は通常版と同じです。`--trusted --allow-mutations` を使う場合は、索引作成・更新のために同梱の `managed` ディレクトリと .NET 11 ランタイムが必要です。

## 索引を作成する

対象プロジェクトの SDK で restore してから、信頼済みの作業ツリーを指定します。索引作成時には MSBuild の評価やソースジェネレーターが実行されます。

```sh
sharpdeps index --root /absolute/workspace --target Shop.slnx --trusted
sharpdeps update --root /absolute/workspace --target Shop.slnx --trusted
```

更新時も同じターゲット、構成、プロジェクト、ターゲットフレームワークを指定します。`.slnf` や `--project` で C# の解析範囲を限定しても、作業ツリーの Markdown は索引に含まれます。Git では追跡済みのファイルと、除外されていない未追跡のファイルが対象です。

Schema 1〜3 の索引は再作成が必要です。古い索引を残すには、新しい索引の作成時に `--index .sharpdeps/shop-v4.sqlite` などの別名を指定し、照会でも同じパスを使います。

## シンボルと文書の関係を調べる

| MCP | CLI | 用途 |
| --- | --- | --- |
| `lookup` | `lookup` | 完全一致の C# 名を `query` に、複数の名前を `queries` に渡すと、宣言位置が入力順に返ります。文書の参照先を調べるには `query` に Markdown の相対パスを、必要に応じて `symbol` に型名を渡します。 |
| `find_symbols` | `find-symbols` | 名前を検索し、ID、ファイル名、開始行と終了行を取得します。複数の検索語は `queries` に渡します。 |
| `read_symbols` | `read-symbols` | ID を指定して、宣言や文書セクションの本文を取得します。信頼済みの環境で、対象ファイルのハッシュを照合します。 |
| `relations` | `relations` | 呼び出し元、実装、関連文書をプロジェクト横断で調べます。候補も含めるには `includeCandidates` を指定します。 |
| `check_docs` | `check-docs` | 未解決のシンボル参照とリンク切れを確認します。不整合があると CLI の終了コードは 1 になります。 |

```sh
sharpdeps lookup --root /absolute/workspace --query-term PublishCsv --query-term PublishResult
sharpdeps lookup --root /absolute/workspace --term docs/publishing.md --symbol PublishResult
sharpdeps find-symbols --root /absolute/workspace --query-term PublishCsv --query-term PublishResult
sharpdeps relations --root /absolute/workspace --ids SYMBOL_ID --direction incoming --include-candidates
sharpdeps read-symbols --root /absolute/workspace --ids SYMBOL_ID --trusted
sharpdeps check-docs --root /absolute/workspace --path-prefix docs/
```

行番号は 1 始まりで、終了行も範囲に含みます。照会は保存済みの世代を読みます。コードや文書を変更した後は、索引を更新してから確認してください。`maxMilliseconds` の既定値は 2000 です。

Windows の接続済み MCP は、ワークスペースと索引の同一性を確認でき、WAL が空で、ファイルシステムが oplock に対応している間、保存済みの照会結果を再利用します。索引の更新や置換が起きると Windows が通知し、MCP がハンドルを解放すると競合する操作が進みます。条件を満たさない場合は SQLite から読み取ります。

## MCP クライアントを接続する

stdio サーバーとして `sharpdeps-mcp --root /absolute/workspace --index .sharpdeps/index.sqlite` を登録します。本文の取得を許可する場合は `--trusted`、索引の作成・更新も許可する場合はさらに `--allow-mutations` を付けます。Windows x64 で `dotnet tool install` すると `sharpdeps-mcp.cmd` が作成されるため、シェルを介さず起動するクライアントでは `sharpdeps-mcp.cmd` または `sharpdeps-mcp.exe` のフルパスを指定してください。設定例は[英語ガイド](mcp.md)にあります。
