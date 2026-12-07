# SharpDeps CLI and MCP

This guide describes the Schema 4 development branch. For the released 0.6.0 tools, see the [versioned guide](https://github.com/Htkym/sharpdeps/blob/v0.6.0/docs/mcp.md).

## Create a saved index

Restore the target with its own SDK, then index the trusted workspace. Indexing evaluates MSBuild projects and can run source generators. Read-only queries require the SharpDeps runtime and an existing index.

```sh
sharpdeps index --root /absolute/workspace --target Shop.slnx --trusted
sharpdeps update --root /absolute/workspace --target Shop.slnx --trusted
```

Use the same target, configuration, projects and target framework on update. A solution filter or repeated `--project` options select C# compilations. Markdown selection covers the workspace. Git worktrees include tracked files and nonignored untracked files. An index can have partial coverage or unverified freshness. Results refer to the saved generation.

Schema versions 1 through 3 require rebuilding. To retain an earlier index, specify a new file, for example `--index .sharpdeps/shop-v4.sqlite`, on the index command, CLI queries and MCP startup.

## Query the graph

| MCP operation | CLI command | Input and result |
| --- | --- | --- |
| `find_symbols` | `find-symbols` | Supply `query` or `queries`. Each term returns its own ranked matches with IDs and locations. |
| `read_symbols` | `read-symbols` | Supply `ids` to read declarations, documents or sections. The host needs source trust. The reader verifies each requested file against its saved hash. |
| `relations` | `relations` | Supply `ids` and `direction` to find incoming or outgoing edges. Include candidates to see heuristic document mentions. |
| `check_docs` | `check-docs` | Check saved references and links. The CLI exits with 1 when it finds issues. |

```sh
sharpdeps find-symbols --root /absolute/workspace --query-term PublishCsv --query-term PublishResult
sharpdeps relations --root /absolute/workspace --ids SYMBOL_ID --direction incoming --include-candidates
sharpdeps read-symbols --root /absolute/workspace --ids SYMBOL_ID --trusted
sharpdeps check-docs --root /absolute/workspace --path-prefix docs/
```

Line numbers are 1-based and inclusive. A logical symbol ID can span projects or build variants. A physical occurrence ID selects one declaration occurrence. Relations carry their saved certainty and source origin. Use `maxMilliseconds` to set the time budget for one query (default 2000). Use `maxChars` to bound returned source and `maxResults` to limit relations.

## Connect an MCP client

Configure a stdio server using the matching build of SharpDeps.Mcp. The host fixes the root, index and trust level at startup.

```json
{
  "mcpServers": {
    "sharpdeps": {
      "command": "sharpdeps-mcp",
      "args": ["--root", "/absolute/workspace", "--index", ".sharpdeps/index.sqlite", "--trusted"]
    }
  }
}
```

Use `--allow-mutations` together with `--trusted` to expose `index` and `update`. Both accept `target`, `projects`, `configuration`, `platform` and `targetFramework`. Read-only mode exposes the four graph operations.
