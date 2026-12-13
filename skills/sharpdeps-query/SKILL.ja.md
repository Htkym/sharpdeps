# SharpDeps の照会

名前が分かっている場合は `inspect` の `queries` に指定します。`impl_bridge` は実装と DI 登録を、`calls_via_interface` はインターフェイス経由の呼び出しを示します。名前が分からない場合は `locate` で日本語やルートを検索し、同じ世代の `#sid` で候補を選びます。

`relations` の `symbol` と `to` に起点と終点を指定して経路を調べます。既定では双方向に探索するため、呼び出し方向は矢印で確認してください。`read` でソース、`check_docs` でリンクを確認します。`sync` の `checkOnly` で鮮度を確認し、ビルドは許可を得た場合だけ実行します。
