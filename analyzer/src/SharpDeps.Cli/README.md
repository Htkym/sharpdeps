# SharpDeps

## Search a .NET workspace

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

Use `locate` for a concept or route. Ask `inspect` about an interface to see its `impl_bridge`. Pass `{"symbol":"OrderStore","to":"SharedLog"}` to `relations` for a shortest path. To allow source reads and Markdown refreshes, append `--trusted` to the server arguments. To allow builds, also append `--allow-mutations`.

Schema 5 requires a new index. To keep an earlier database, use `--index .sharpdeps/v5.sqlite` for both sync and queries. See the [CLI and MCP guide](https://github.com/Htkym/sharpdeps/blob/main/docs/mcp.md).
