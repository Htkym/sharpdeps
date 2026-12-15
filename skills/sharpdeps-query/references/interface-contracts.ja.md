# インターフェイスの追跡

1. `inspect` → `{"queries":["IDraftService"]}`
2. `relations` → `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}`

呼び出し箇所と DI に登録された実装を分けて示す。登録だけで実行時のインスタンスは断定できない。
