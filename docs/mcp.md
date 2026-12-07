# SharpDeps CLI and MCP

This guide describes the Schema 4 development branch. For the released 0.6.0 tools, see the [versioned guide](https://github.com/Htkym/sharpdeps/blob/v0.6.0/docs/mcp.md).

## Install or publish the native CLI and MCP server

Installing `SharpDeps.Cli` or `SharpDeps.Mcp` with `dotnet tool install` or `dnx` automatically selects the Native AOT package (`SharpDeps.Cli.win-x64` / `SharpDeps.Mcp.win-x64`) on Windows x64 and the portable CoreCLR package (`SharpDeps.Cli.any` / `SharpDeps.Mcp.any`) on other platforms. On Windows x64, graph queries run in the native executable, while indexing, updates and administration launch the bundled `managed/` assemblies with the .NET 11 runtime on `PATH`.

To build a Native AOT binary locally from source, use the .NET 11 SDK and its native C++ linker. On Windows x64, run the command in a Visual Studio x64 developer shell.

```sh
dotnet publish analyzer/src/SharpDeps.Cli.Native -c Release -r win-x64 -o artifacts/sharpdeps-native
```

Run `artifacts/sharpdeps-native/sharpdeps.exe` with the regular CLI arguments. Keep the publish directory together with `managed/SharpDeps.Cli.dll` and have the .NET 11 runtime on `PATH` for indexing, updates and administration. `dotnet SharpDeps.Cli.dll` and the portable `any` NuGet package use the managed entry point. Both use the same Schema 4 index and query contract.

Use the same runtime identifier to publish the native stdio server.

```sh
dotnet publish analyzer/src/SharpDeps.Mcp.Native -c Release -r win-x64 -o artifacts/sharpdeps-mcp-native
```

Use the absolute path to the resulting `sharpdeps-mcp.exe` as the MCP client's command. Root, index and trust options are the same. For `--trusted --allow-mutations`, keep the server's `managed` directory and a .NET 11 runtime available for indexing and updates.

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
| `lookup` | `lookup` | Pass one exact C# name in `query` or several in `queries` for declaration locations in input order. To read document bindings, pass the relative Markdown path in `query` and an optional exact name in `symbol`. |
| `find_symbols` | `find-symbols` | Supply `query` or `queries`. Each term returns its own ranked matches with IDs and locations. |
| `read_symbols` | `read-symbols` | Supply `ids` to read declarations, documents or sections. The host needs source trust. The reader verifies each requested file against its saved hash. |
| `relations` | `relations` | Supply `ids` and `direction` to find incoming or outgoing edges. Include candidates to see heuristic document mentions. |
| `check_docs` | `check-docs` | Check saved references and links. The CLI exits with 1 when it finds issues. |

```sh
sharpdeps lookup --root /absolute/workspace --query-term PublishCsv --query-term PublishResult
sharpdeps lookup --root /absolute/workspace --term docs/publishing.md --symbol PublishResult
sharpdeps find-symbols --root /absolute/workspace --query-term PublishCsv --query-term PublishResult
sharpdeps relations --root /absolute/workspace --ids SYMBOL_ID --direction incoming --include-candidates
sharpdeps read-symbols --root /absolute/workspace --ids SYMBOL_ID --trusted
sharpdeps check-docs --root /absolute/workspace --path-prefix docs/
```

Line numbers are 1-based and inclusive. A logical symbol ID can span projects or build variants. A physical occurrence ID selects one declaration occurrence. Relations carry their saved certainty and source origin. Use `maxMilliseconds` to set the time budget for one query (default 2000). Use `maxChars` to bound returned source and `maxResults` to limit relations.

On Windows a connected MCP server can reuse saved answers while it verifies workspace and index identity, the WAL is empty, and the filesystem supports oplocks. A conflicting update or replacement can wait for Windows to notify the server and for the server to release its handle. Other reads use SQLite.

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

Use `--allow-mutations` together with `--trusted` to expose `index` and `update`. Both accept `target`, `projects`, `configuration`, `platform` and `targetFramework`. Read-only mode exposes the graph operations above. On Windows x64, `dotnet tool install` registers `sharpdeps-mcp.cmd` for the Native AOT executable; if an MCP client launches commands without a shell, set `command` to `sharpdeps-mcp.cmd` or the full path to `sharpdeps-mcp.exe`.
