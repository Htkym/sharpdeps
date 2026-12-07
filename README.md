# SharpDeps

[日本語](README.ja.md) · [MCP server on NuGet](https://www.nuget.org/packages/SharpDeps.Mcp) · [VS Code extension](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps)

SharpDeps is a local Model Context Protocol (MCP) server for C# code search and dependency analysis. An AI coding assistant can trace calls across .NET projects and show you the files and lines where one method calls another. The VS Code extension lets you explore the same code visually, from project references down to individual types.

## Ask an AI assistant about your code

Before changing a method, try a question like this.

> Use SharpDeps to find `OrderStore.Save`. What does it call? Show me the file and line for each call you find, and open the declaration of the method it calls.

Use `find_symbols` with `{"query":"OrderStore.Save"}`, then pass the returned ID to `relations` with `direction: "outgoing"` to find its indexed callees.

For declaration locations alone, `lookup` accepts several exact names in one call, for example `{"queries":["OrderStore.Save","OrderReceipt"]}`. To check how a specification refers to a type, use `{"query":"docs/orders.md","symbol":"OrderReceipt"}` to get the declaration and the lines supporting the link.

### Connect the MCP server

Install `SharpDeps.Mcp` 0.7.0 from a directory that selects the .NET 11 SDK. On Windows x64, `dotnet tool install` selects the Native AOT package (`SharpDeps.Mcp.win-x64`) for graph queries and uses the bundled managed helper with the .NET 11 runtime on `PATH` for `--allow-mutations`. Other platforms use the portable CoreCLR package (`SharpDeps.Mcp.any`). For packaged 0.6.0 tools, use the [0.6.0 guide](https://github.com/Htkym/sharpdeps/blob/v0.6.0/docs/mcp.md).

```sh
dotnet tool install --global SharpDeps.Mcp --version 0.7.0
```

Then, in your solution directory, run `dotnet restore Shop.sln`, replacing `Shop.sln` with your solution's filename. Indexing supports .NET 10 and .NET 11 C# projects. It uses the SDK selected for the target, which can be SDK 10 even when the server runs on Runtime 11. Querying an existing index does not require the target SDK.

Add `sharpdeps-mcp` as a stdio server in your assistant's MCP settings. The example below is for clients that use `mcpServers`.

```json
{
  "mcpServers": {
    "sharpdeps": {
      "command": "sharpdeps-mcp",
      "args": ["--root", "/absolute/path/to/Shop", "--trusted", "--allow-mutations"]
    }
  }
}
```

Replace the example path with the absolute path to your solution directory. Use these settings for a workspace you trust. `--trusted` allows the assistant to read source through the server. `--allow-mutations` also lets it create and update the index, which can run the project's build logic and source generators. On Windows x64, `dotnet tool install` registers `sharpdeps-mcp.cmd` for the Native AOT executable; if your MCP client launches commands without a shell, set `command` to `sharpdeps-mcp.cmd` or the full path to `sharpdeps-mcp.exe`.

Reconnect the client and ask it to index `Shop.sln` in Release with SharpDeps. Once indexing finishes, ask your question about the code. On a large solution, if the `index` tool offers a `projects` field, select the `.csproj` files for both the caller and the callee. After editing the code, ask the assistant to update the index with the same selection and configuration.

If you prefer to create the index yourself, use the CLI and omit `--allow-mutations` from the MCP settings. Your assistant can then query the saved index in read-only mode. [SharpDeps CLI on NuGet](https://www.nuget.org/packages/SharpDeps.Cli) · [CLI and MCP guide](docs/mcp.md)

`Partial` means that a missing call may be outside the indexed scope. Indexes limited by a project selection or a `.slnf` solution filter report `unverified` freshness. Before quoting a workspace file, the server checks its contents against the saved hash. Schema 4 requires rebuilding indexes created by 0.6.0 or earlier; see [Create a saved index](docs/mcp.md#create-a-saved-index).

## Explore the dependency map in VS Code

Install [SharpDeps from the Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) in VS Code 1.149 or later. The extension works independently of the MCP server.

1. Open a solution folder you trust. In Explorer, right-click a `.sln`, `.slnx`, `.slnf` or `.csproj` file and choose **SharpDeps: Show Dependency Map**.
2. Use **Quick** for an overview of project references. To inspect C# calls and type references, restore the solution, select **Semantic**, then choose **Analyze**.
3. Select a connection on the map. In **Details**, choose **Open in editor** beside a reference to jump to the source line.

![The OrderStore to Order dependency selected in VS Code, with the reference in OrderStore.cs visible in Details](images/evidence-en.png)

Use **Copy for agent** to put the selected context on the clipboard when you want to discuss it with your assistant. Quick mode needs the .NET 11 runtime, which the extension can obtain for you. Semantic mode also needs the solution's SDK and restored dependencies. After upgrading, choose **Analyze** on the original target to replace an old report v2 with report v3. [VS Code guide](docs/guide.md)

[MIT license](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)
