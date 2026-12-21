# Saved graph queries

The CLI and MCP server read a committed schema 6 index. See the [tool arguments and examples](../mcp.md#query-tools) and the [upgrade guide](../mcp.md#upgrade-to-sharpdeps-20). The old `lookup`, `find_symbols` and `read_symbols` contracts are retired.

- Start with `locate` for a concept, route, path or ambiguous name. Use a quoted `#ID` only for the epoch that supplied it.
- Use `inspect` for combined declarations and nearby callers, implementations, DI registration sites and documentation. Use `read` with trusted access to check source lines.
- Use `relations` with `edgeKinds` for a neighborhood, `to` for a shortest path or `mode: "impact"` for affected test classes, routes and documents. Paths can traverse member access, implementation and registration edges in either direction. Follow the arrows.
- Check `truncated`, coverage and freshness. A remapped declaration in an edited file does not refresh callers. Rebuild before citing the old call sites.

The [previous query contract](https://github.com/Htkym/sharpdeps/blob/v1.0.1/docs/contracts/symbol-investigation.md) and the [old response schema](https://github.com/Htkym/sharpdeps/blob/v1.0.1/docs/schemas/cli-response-v1.schema.json) describe retired wire formats.
