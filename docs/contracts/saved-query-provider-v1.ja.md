# SharpDeps 2.3 の保存済み索引を VS Code で読む

拡張機能は、CLI と MCP が使う Schema 6 の索引を読みます。ワークスペースごとに `.sharpdeps/index.sqlite` を参照し、リンクされた Git 作業ツリーではメインの索引に作業ツリーの差分を重ねます。

## 読み込み

拡張機能は同梱の `analyzer/bin/cli/SharpDeps.Cli.dll` を `dotnet` から起動し、`relations --serve-query --root ROOT_ABS` で表示に必要な範囲を問い合わせます。信頼済みのワークスペースでは、互換性のある CLI の DLL の絶対パスを `sharpdeps.savedIndexCliPath` に指定できます。

標準入出力では UTF-8 の JSON を 1 行ずつやり取りします。要求の上限は 64 KiB です。最初に送る `Status` の例を示します。

```json
{"requestId":"ready","kind":"Status","scope":{"variantIds":[]}}
```

応答は `requestId` で要求に対応付けます。入力が終了するか、次の入力を 300 秒待つとプロセスは終了します。初期表示の既定値は最大 60 プロジェクト、200 本の依存関係です。

読み取り側はワークスペース、スナップショット、世代、解析範囲を検査してから、宣言・出現箇所・参照を表示します。マップの表示だけではプロジェクトを評価しません。未信頼のワークスペースでは同梱の CLI を使い、ワークスペースによる実行環境の上書きを無視します。

信頼済みのワークスペースでは、`--trusted` で起動したプロセスに `GeneratedSource` と `generated/` で始まる相対パスを渡して生成コードを開けます。索引に保存された生成ファイルだけが対象です。応答の `generatedSource` は UTF-8 で 2 MiB までです。上限を超える場合は本文を返さず、`truncationReasons` に `GENERATED_SOURCE_TOO_LARGE` を入れます。拡張機能はワークスペース ID、スナップショット ID、世代と `contentHash` を照合し、読み取り専用の仮想文書で該当行を選択します。

## 更新と移動

`SharpDeps: Update Saved Index` は解析対象と構成を確認し、共通の `sync` を呼び出します。`SharpDeps: Refresh Dependency Map` は確定済みの世代を読み直します。**Impact** では影響範囲とホップ数、**Shortest path** では 2 点間の経路、**Cycles** では循環依存を確認できます。

未保存の C# ファイルからカーソル位置を調べるときは、信頼済みの環境でエディターの本文と位置をローカルの CLI に渡します。`dirty-remapped` は編集後の位置と索引の宣言を対応付けたことを示します。依存関係は確定済みの世代のままです。入力や世代が変わった場合に古い参照先を開かないよう、[ソースへの移動](saved-source-return-v1.ja.md)では該当ファイルと位置を照合します。

[自動再読み込み](saved-input-watch-v1.ja.md) · [出力](saved-query-export-v1.ja.md) · [ソースへの移動と復帰](saved-source-return-v1.ja.md)
