---
name: sharpdeps-query
description: Use SharpDeps to trace C# callers, Blazor components, DI registrations, routes and linked Markdown, and select tests for a change.
---

# SharpDeps 2.2

- Unknown name → start with `locate` before grep. Search Japanese terms, routes or filenames. Follow Markdown links to C# declarations. Reuse `#ID` only within its index epoch.
- Known symbols → use `inspect` for up to eight names or IDs. Follow `impl_bridge` to registrations and `calls_via_interface` to indirect callers. For more implementations, use `relations` with `edgeKinds:["implements"]`.
- Edited C# → in a trusted workspace, pass `{"queries":["OrderStore.Save"],"includeDiagnostics":true}` to `inspect`. Check `dirty_diagnostics` for errors, warnings and changes to outgoing calls on disk. Saved callers still need a sync.
- Callers or paths → use `relations` with `edgeKinds` to narrow neighbors. Set `to` for a shortest path of up to eight hops. Check arrow direction. Use `includeTests` for test callers.
- Check `callerEvidence` before reporting zero callers. Separate direct callers from possible interface dispatch. Verify dynamic and unresolved name matches at the example locations. A name match alone cannot establish a call.
- Linked notes → use `relations` with `edgeKinds:["links_doc"]`. Impact skips these links. Use `check_docs` with `excludePrefixes` for exclusions or `pathPrefix` to check an OKF bundle’s `raw/` or `archive/` directory.
- Changed code → pass `{"mode":"impact","symbols":["OrderStore.Save","src/Orders.cs"]}` to `relations`. For a trusted Git diff, use `{"mode":"impact","gitDiff":"HEAD"}`. Check `seeds`, `changeScope`, `hops` and `truncated` before using `affectedTests` with `--filter-class`. Review `affectedEndpoints` and `affectedDocs`.
- Architecture → pass `{"checks":["cycles","di","routes"]}` to `check_docs`. Verify the suggested cut, service registration or missing Markdown reference at the reported site.
- Evidence → cite paths and current lines from trusted `read`. A `[stale-lines]` result needs verification. After `dirty-remapped`, refresh the index before relying on saved callers. Use `check_docs` for broken links.

For a partial CLI sync, inspect `indexDiagnostic.causes` for counts and sample locations. Check unresolved calls in source even when the index is fresh.

Check freshness with `sync` and `{"checkOnly":true}`. Flag worktree differences. Ask before building.

[Interface example](references/interface-contracts.md) · [日本語](SKILL.ja.md)
