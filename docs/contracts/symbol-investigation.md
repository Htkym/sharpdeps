# SharpDeps 2.2 graph queries

The CLI and MCP server read a committed schema 6 index. See the [tool arguments and examples](../mcp.md#query-tools) and the [upgrade guide](../mcp.md#upgrade-to-sharpdeps-22). The old `lookup`, `find_symbols` and `read_symbols` contracts are retired.

- Start with `locate` for a concept, route, path or ambiguous name. Use a quoted `#ID` only for the epoch that supplied it.
- Use `inspect` for combined declarations and nearby callers, implementations, DI registration sites and documentation. Use `read` with trusted access to check source lines.
- Use `relations` with `edgeKinds` for a neighborhood, `to` for a shortest path or `mode: "impact"` for affected test classes, routes and documents. Paths can traverse member access, implementation and registration edges in either direction. Follow the arrows.
- Follow document links with `edgeKinds:["links_doc"]`. Impact queries skip these links. Use `check_docs` with `excludePrefixes` to omit selected paths from the report.
- Check `truncated`, coverage and freshness. A remapped declaration in an edited file does not refresh callers. Sync before citing the old call sites.

For saved C# edits, use `inspect` with `includeDiagnostics: true` on a trusted server. The response compares outgoing calls with the saved graph. Use `check_docs` with `{"checks":["cycles","di","routes"]}` to investigate architecture findings.

For a Git change, call `relations` with `{"mode":"impact","gitDiff":"HEAD"}` on a trusted server. Inspect `seeds`, the estimated `changeScope` and the shortest distance in `hops`. The same target can have a different distance from a file and a method in that file.

For impact queries, treat `affectedTests`, `affectedEndpoints` and `affectedDocs` as review candidates. An empty list may reflect coverage. Check the saved epoch again after a sync before reusing a symbol ID.
