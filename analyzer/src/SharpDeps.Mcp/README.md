# SharpDeps 2.0 MCP server for .NET

The `SharpDeps` .NET tool hosts this stdio server. Start it in a workspace with a [schema 6 index](../../../docs/mcp.md#create-a-saved-index).

```sh
sharpdeps mcp --root "/path/to/workspace"
```

Clients can discover the tools and load the bundled `sharpdeps-query` skill before the workspace has an index. On a saved index, check `sync` with `{"checkOnly":true}`. Use `locate` for a concept, `inspect` for a known interface, `relations` for callers, paths or impact, and `check_docs` for documentation errors.

Use `check_docs` with `{"checks":["cycles","di","routes"]}` to review architecture. In a trusted workspace, pass `{"mode":"impact","gitDiff":"HEAD"}` to `relations` to select tests from a Git diff. To diagnose a saved C# edit before syncing, pass `{"queries":["OrderStore.Save"],"includeDiagnostics":true}` to `inspect`.

`read` needs `--trusted`. That switch also permits automatic updates of a compatible index, which can run build logic. Explicit builds require both `--trusted` and `--allow-mutations`.

[Client configuration](../../../docs/mcp.md#connect-the-mcp-server) · [Tool arguments](../../../docs/mcp.md#query-tools) · [stdio contract](../../../docs/contracts/mcp-stdio-v2.ja.md)
