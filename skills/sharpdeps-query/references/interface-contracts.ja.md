# インターフェイスの追跡

`inspect` に `{"queries":["IOrderStore"]}` を渡し、`impl_bridge` の実装先をたどります。`relations` に `{"symbol":"IOrderStore.Save","direction":"incoming","edgeKinds":["calls"]}` を渡すと、直接の呼び出し元を調べられます。実行時の実装を判断する前に、DI の登録箇所も確認してください。
