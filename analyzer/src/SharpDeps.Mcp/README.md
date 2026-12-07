# SharpDeps.Mcp

Give your AI coding assistant a local Model Context Protocol (MCP) server for exploring C# code. Ask which methods call a service, what a handler calls across projects, or where a type is declared. SharpDeps can return the matching source lines so you can check the answer in your editor.

## Connect your assistant

Install 0.7.0 from a directory that selects the .NET 11 SDK. On Windows x64, `dotnet tool install` selects the Native AOT package (`SharpDeps.Mcp.win-x64`) for read queries; enabling `--allow-mutations` uses the bundled managed helper with the .NET 11 runtime on `PATH`. Other platforms use the portable CoreCLR package (`SharpDeps.Mcp.any`), which requires the .NET 11 runtime. If you also use `SharpDeps.Cli`, upgrade it to the same release and reconnect your MCP client.

```sh
dotnet tool install --global SharpDeps.Mcp --version 0.7.0
```

To index a .NET 10 or .NET 11 solution, use the SDK selected for that solution and run `dotnet restore Shop.sln` from its directory first. The target can select SDK 10 even when the server runs on Runtime 11. Reading a saved Schema 4 index does not need the target SDK; indexes created with 0.6.0 or earlier (Schema 1–3) must be rebuilt.

Add `sharpdeps-mcp` as a stdio server in your assistant's MCP settings. For clients that use `mcpServers`, replace the path below with the absolute path to your solution folder.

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

Use this configuration for a workspace you trust. `--trusted` permits the assistant to read source. Adding `--allow-mutations` lets it create and update the index, which can execute the project's build logic and source generators. For read-only exploration of an existing index, omit `--allow-mutations`. On Windows x64, `dotnet tool install` registers `sharpdeps-mcp.cmd` for the Native AOT executable; if your MCP client launches commands without a shell, set `command` to `sharpdeps-mcp.cmd` or the full path to `sharpdeps-mcp.exe`. You can also create the index from a terminal with the [SharpDeps CLI](https://www.nuget.org/packages/SharpDeps.Cli).

## Ask about your code

Reconnect your client and try these prompts. Substitute a method from your solution for `OrderStore.Save`.

> Use SharpDeps to index Shop.sln in Release.

> What calls OrderStore.Save? Show the source file and line for the calls you find.

Use `find_symbols` with `{"query":"OrderStore.Save"}`, then pass the returned ID to `relations` with `direction: "incoming"` to find its indexed callers and related documents.

After changing code, ask the assistant to update the index with the same solution and configuration. The `index` and `update` tools also accept a `.slnf` as `target`. Use the same `projects` and `targetFramework` when you supplied them for indexing. A filtered or project-scoped index reports `unverified` freshness and cannot satisfy `require-fresh`.

[CLI and MCP guide](https://github.com/Htkym/sharpdeps/blob/main/docs/mcp.md) · [Dependency map for VS Code](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps)
