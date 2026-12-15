# Trace an interface

1. `inspect` → `{"queries":["IDraftService"]}`
2. `relations` → `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}`

Report the call site separately from the registered implementation. A DI registration alone cannot prove which instance ran.
