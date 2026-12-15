---
name: sharpdeps-query
description: Trace C# implementations, callers and related Markdown across projects in a saved SharpDeps index.
---

# SharpDeps query

For a worked example, see [Trace an interface](references/interface-contracts.md). For Japanese guidance, see [SharpDeps の照会](SKILL.ja.md) and [インターフェイスの追跡](references/interface-contracts.ja.md).

Use `inspect` with `{"queries":["IOrderStore"]}` for a known symbol. Check `impl_bridge` for concrete types, DI registration and outgoing calls. For a concrete class, check `calls_via_interface` before concluding that it has no callers.

For unfamiliar code, pass up to 16 names, routes or Japanese terms to `locate`. Use `scope: "docs"` for Markdown and follow linked symbols. Resolve ambiguous names with a returned `#sid` in the same epoch.

Trace a path with `relations` and `{"symbol":"OrderStore","to":"SharedLog"}`. The default traverses both directions. Check arrows before inferring call direction. Narrow by `edgeKinds` or request `depth: 2`. Test code requires `includeTests: true`.

Use `read` for source ranges and `check_docs` for broken links or explicit symbol references. Cite paths and lines. Check freshness with `sync` and `{"checkOnly":true}`. Obtain authorization before running a build. In a read-only worktree, mention any differences from the main checkout.
