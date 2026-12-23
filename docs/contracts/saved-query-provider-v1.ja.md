# SharpDeps 2.0 の保存済み索引を VS Code で読む

SharpDeps 2.0 の拡張機能は、CLI と MCP が使う Schema 6 の索引を読みます。ワークスペースごとに `.sharpdeps/index.sqlite` を参照し、リンクされた Git 作業ツリーではメインの索引に作業ツリーの差分を重ねます。

## 読み込み

拡張機能は同梱の `analyzer/bin/cli/SharpDeps.Cli.dll` を `dotnet` から起動し、`relations --map --json --root ROOT_ABS` を実行します。ワークスペースの信頼がある場合は、互換性のある CLI の絶対パスを `sharpdeps.savedIndexCliPath` に指定できます。

読み取り側はワークスペース、スナップショット、世代、解析範囲を検査してから、宣言・出現箇所・参照を表示します。マップの表示だけではプロジェクトを評価しません。未信頼のワークスペースでは同梱の CLI を使い、ワークスペースによる実行環境の上書きを無視します。

## 更新と移動

`SharpDeps: Update Saved Index` は解析対象と構成を確認し、共通の `sync` を呼び出します。`SharpDeps: Refresh Dependency Map` は確定済みの世代を読み直します。入力や世代が変わった場合に古い参照先を開かないよう、[ソースへの移動](saved-source-return-v1.ja.md)では該当ファイルと位置を照合します。

[自動再読み込み](saved-input-watch-v1.ja.md) · [出力](saved-query-export-v1.ja.md) · [ソースへの移動と復帰](saved-source-return-v1.ja.md)
