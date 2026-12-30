---
name: sharpdeps-query
description: Use SharpDeps to trace C# callers, Blazor components, DI registrations, routes and linked Markdown, and select tests for a change.
---

# SharpDeps 2.3

- For source and impact together in a trusted index, call `relations` with `{"mode":"context_pack","symbol":"OrderStore.Save"}`. Pass a symbol, route, file, exact heading or a local `#ID` from `locate`. Use `change_impact` to omit excerpts. Omit `depth` and `direction` in both modes. Disambiguate overloads with the returned `canonicalKey`.
- Trace HTTP to SignalR from the client with `"edgeKinds":["calls_endpoint","maps_route","uses_hub_context"]`. Check the returned hub declaration and route before requesting more source.
- Use `"edgeKinds":["intercepted_by"]` for interceptor call sites saved during sync. History and runtime observations are CLI-only. Never send `history`, `scope` or `trace` to `relations`.
- For `context_pack`, resolve `evidenceSpan.fileIndex` to `items[fileIndex].evidenceSpan.filePath` and `keyIndex` to `items[keyIndex].evidenceSpan.canonicalKey`. Use zero-based indexes within this page.
- Read `generations` and `completeness` first. Report stale inputs, gaps, exclusions and omissions. Keep candidates separate from confirmed callers. Pass `nextOffset` as `offset` for another page. Restart after a generation change.
- Compare with `relations` using `{"mode":"diff","from":"before"}` or `{"mode":"diff","tfm":"net10.0..net11.0"}`. Use only registered aliases in `repos`. For examples and dependencies, call `check_docs` with `{"policy":"rules.json"}` alone.
- Unknown name → start with `locate` before grep. Search Japanese terms, routes or filenames. Follow Markdown links to C# declarations. Reuse `#ID` only within its index epoch.
- Known symbols → use `inspect` for up to eight names or IDs. Follow `impl_bridge` to registrations and `calls_via_interface` to indirect callers. For more implementations, use `relations` with `edgeKinds:["implements"]`.
- Edited C# → in a trusted workspace, pass `{"queries":["OrderStore.Save"],"includeDiagnostics":true}` to `inspect`. Check `dirty_diagnostics` for errors, warnings and changes to outgoing calls on disk. Saved callers still need a sync.
- Callers or paths → use `relations` with `edgeKinds` to narrow neighbors. Set `to` for a shortest path of up to eight hops. Check arrow direction. Use `includeTests` for test callers.
- Check `callerEvidence` before reporting zero callers. Separate direct callers from possible interface dispatch. Verify dynamic and unresolved name matches at the example locations. A name match alone cannot establish a call.
- Linked notes → use `relations` with `edgeKinds:["links_doc"]`. Impact skips these links. Use `check_docs` with `excludePrefixes` for exclusions or `pathPrefix` to check an OKF bundle’s `raw/` or `archive/` directory.
- Changed code → pass `{"mode":"impact","symbols":["OrderStore.Save","src/Orders.cs"]}` to `relations`. For a trusted Git diff, use `{"mode":"impact","gitDiff":"HEAD"}`. Check `seeds`, `changeScope`, `hops` and `truncated` before using `affectedTests` with `--filter-class`. Review `affectedEndpoints` and `affectedDocs`.
- Architecture → pass `{"checks":["cycles","di","routes"]}` to `check_docs`. Verify the suggested cut, service registration or missing Markdown reference at the reported site.
- Cite fresh `context_pack` excerpts at the repository-relative path and line in `evidenceSpan`. Use trusted `read` for missing lines. A `[stale-lines]` result needs verification. After `dirty-remapped`, refresh the index before relying on saved callers. Use `check_docs` for broken links.

For a partial CLI sync, inspect `indexDiagnostic.causes` for counts and sample locations. Check unresolved calls in source even when the index is fresh.

Check freshness with `sync` and `{"checkOnly":true}`. Flag worktree differences. Ask before building.

[Interface example](references/interface-contracts.md) · [日本語](SKILL.ja.md)
