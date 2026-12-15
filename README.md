# SharpDeps

[日本語](README.ja.md) · [MCP server on NuGet](https://www.nuget.org/packages/SharpDeps) · [VS Code extension](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps)

SharpDeps is a local Model Context Protocol (MCP) server for C# code search and dependency analysis. An AI coding assistant can trace calls across .NET projects and show you the files and lines where one method calls another. The VS Code extension lets you explore the same code visually, from project references down to individual types.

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

Schema 5 requires a new index. To keep an earlier database, use `--index .sharpdeps/v5.sqlite` for both sync and queries. See the [CLI and MCP guide](docs/mcp.md).

## Explore the dependency map in VS Code

Install [SharpDeps from the Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) in VS Code 1.149 or later. The extension works independently of the MCP server.

1. Open a solution folder you trust. In Explorer, right-click a `.sln`, `.slnx`, `.slnf` or `.csproj` file and choose **SharpDeps: Show Dependency Map**.
2. Use **Quick** for an overview of project references. To inspect C# calls and type references, restore the solution, select **Semantic**, then choose **Analyze**.
3. Select a connection on the map. In **Details**, choose **Open in editor** beside a reference to jump to the source line.

![The OrderStore to Order dependency selected in VS Code, with the reference in OrderStore.cs visible in Details](images/evidence-en.png)

Use **Copy for agent** to put the selected context on the clipboard when you want to discuss it with your assistant. Quick mode needs the .NET 11 runtime, which the extension can obtain for you. Semantic mode also needs the solution's SDK and restored dependencies. After upgrading, choose **Analyze** on the original target to replace an old report v2 with report v3. [VS Code guide](docs/guide.md)

[MIT license](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)
