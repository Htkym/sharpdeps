# SharpDeps CLI and MCP

## Create a saved index

Install the tool with the .NET 11 SDK. Restore your solution with its target SDK before the first sync. Replace `Shop.slnx` with your solution or project. Use `--trusted` only for projects you trust. Sync can run build targets and source generators.

C# and Razor indexing loads Roslyn from `dotnet-format` in the .NET 11 SDK. Keep that SDK available to the same `dotnet` host even if the solution pins another SDK. The tool supports x64 and Arm64 on Windows, Linux (including musl), and macOS.

```sh
dotnet tool install --global SharpDeps --version 1.0.0
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps locate OrderStore Save
sharpdeps inspect IOrderStore
sharpdeps relations OrderStore --to SharedLog
sharpdeps status
```

Use `inspect` to see implementations, registrations and callers together. If a name is ambiguous, use a quoted ID from `locate`, such as `sharpdeps read "#42" --trusted`. Reuse an ID only within the same index epoch.

### Connect the MCP server

Start your client in the workspace and add this stdio entry.

```json
{"mcpServers":{"sharpdeps":{"command":"sharpdeps","args":["mcp"]}}}
```

Clients that support [Skills over MCP](https://modelcontextprotocol.io/extensions/skills/overview) can load `sharpdeps-query` directly from the server. With the configuration above, try `/sharpdeps:sharpdeps-query Trace implementations and callers of IOrderStore` in Claude Code.

`skills/list` and `skills/get` return the description and each file’s URI, byte count and SHA-256 digest. Use `resources/read` to fetch `skill://sharpdeps-query/SKILL.md` or the English and Japanese references. The server only serves bundled files. Loading the skill requires no index or `--trusted` flag.

Use `locate` for a concept or route. Ask `inspect` about an interface to see its `impl_bridge`. Pass `{"symbol":"OrderStore","to":"SharedLog"}` to `relations` for a shortest path. To allow source reads and Markdown refreshes, append `--trusted` to the server arguments. To allow builds, also append `--allow-mutations`.

The first tool call starts a local query process. After eight seconds of inactivity, SharpDeps releases the process and its caches while keeping the MCP connection open. The next request can take longer while the index reopens. If the process exits unexpectedly, reconnect and check the index epoch before repeating a sync.

Schema 5 requires a new index. To keep an earlier database, use `--index .sharpdeps/v5.sqlite` for both sync and queries. See the [CLI and MCP guide](../README.md).

## Keep the index current

Repeat the same `sync` command after edits. Use `--full` for a clean analysis. Check indexed files with `sync --check-only` or `status`. Use `watch --trusted` for repeated edits. CLI queries print compact text by default. Append `--json` for machine-readable output.

On Windows and Linux, `watch` reserves the index until the command stops. After ten minutes without an update, the analysis process exits. The parent keeps the writer lock. A file change or a coordinator request starts a new analysis process. A check every 30 seconds catches missed notifications. If Linux cannot register the idle file watches, the analysis process stays running. The first edit after a long pause can take longer while the compiler reloads.

When you omit `--root`, SharpDeps searches parent directories for an index, Git checkout or solution. In a linked Git worktree without an index, queries use the main checkout in `worktree-readonly` mode. Run `sharpdeps sync --trusted --local-index` to create a separate index.

## Query tools

| MCP tool | Example arguments | Result |
| --- | --- | --- |
| `locate` | `{"queries":["OrderStore","保存"]}` | Ranked names, routes and Markdown sections |
| `inspect` | `{"queries":["IOrderStore"]}` | Declaration, callers, implementations and linked docs |
| `relations` | `{"symbol":"OrderStore","direction":"incoming","edgeKinds":["calls"]}` | Named edges, counts and locations |
| `read` | `{"targets":["#42"],"startLine":6,"endLine":12}` | Verified source lines in a trusted workspace |
| `check_docs` | `{"pathPrefix":"docs/"}` | Broken links and unresolved explicit symbol references |
| `sync` | `{"checkOnly":true}` | Index epoch, freshness and database size |

If an `inspect` response would exceed `maxChars`, SharpDeps shortens related member names to `Type.Member` where possible. Each link keeps its symbol ID and source location. The main declaration keeps its full name. If the response still exceeds the limit, use `read` or `relations` with the symbol ID.

By default, queries omit tests. Use `includeTests` for test callers. A missing edge does not prove the absence of a dependency. Project selection, generated code and dynamic routing can limit the graph.
