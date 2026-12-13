# Trace an interface

Call `inspect` with `{"queries":["IOrderStore"]}`. Follow the implementation ID in `impl_bridge`. For direct callers, call `relations` with `{"symbol":"IOrderStore.Save","direction":"incoming","edgeKinds":["calls"]}`. Check the registration site before inferring which implementation runs.
