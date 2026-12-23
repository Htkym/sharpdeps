# SharpDeps 2.0 の検索

- 名前が分からない場合は grep より先に `locate` を使う。日本語の用語やルート、ファイル名から文書と C# の宣言をたどる。`#ID` は同じ世代でのみ使う。
- 名前や ID が分かる場合は `inspect` に 8 件まで渡せる。実装と DI 登録は `impl_bridge`、インターフェイス経由の呼び出しは `calls_via_interface` で確認する。残りの実装は `relations` に `edgeKinds:["implements"]` を指定して調べる。
- 呼び出し元は `relations` の `edgeKinds` で絞る。テストも含めるには `includeTests` を使う。最短経路は `to` で到達先を指定し、矢印で方向を確認する。探索の上限は 8 ホップ。
- 変更の影響を調べるには `relations` に `{"mode":"impact","symbols":["OrderStore.Save","src/Orders.cs"]}` を渡す。`affectedTests` のクラス名を `--filter-class` に使う前に `truncated` を確認する。`affectedEndpoints` と `affectedDocs` も確認する。
- 根拠にはソースのパスと行番号を添える。`[stale-lines]` の行番号は引用前に信頼済みの `read` で確認する。`dirty-remapped` と表示された場合は再同期してから呼び出し元を確認する。リンク切れは `check_docs` で調べる。

`sync` に `{"checkOnly":true}` を渡して鮮度を確認。作業ツリーの差異を明示し、ビルド前に許可を得る。

[インターフェイスの追跡例](references/interface-contracts.ja.md)
