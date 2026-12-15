# SharpDeps の検索

- 名前が分かる → `inspect`。実装と DI 登録は `impl_bridge`、インターフェイス経由の呼び出しは `calls_via_interface` を確認。
- 日本語やルートから探す → `locate`。文書から宣言をたどる。`#ID` は同じ世代でのみ使う。
- 呼び出し元や経路を調べる → `relations`。`edgeKinds` で絞る。経路は `to` を指定し、矢印で方向を確認。テストからの呼び出しは `includeTests` で含める。
- 根拠を示す → 信頼済みのソースは `read`、リンク切れは `check_docs`。パスと行番号を添える。

`sync` に `{"checkOnly":true}` を渡して鮮度を確認。作業ツリーの差異を明示し、ビルド前に許可を得る。

[インターフェイスの追跡例](references/interface-contracts.ja.md)
