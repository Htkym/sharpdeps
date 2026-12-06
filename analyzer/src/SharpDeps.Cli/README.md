# SharpDeps.Cli

Search C# symbols and trace .NET dependencies from your terminal. SharpDeps saves a local index of your solution so you can look up a method, find its callers and inspect the source. AI assistants can explore the same index through [SharpDeps.Mcp](https://www.nuget.org/packages/SharpDeps.Mcp).

## Index a solution

Install 0.6.0 from a directory that selects the .NET 11 SDK. Running the tool requires the .NET 11 runtime. Indexing .NET 10 or .NET 11 projects also requires the SDK selected for the target and its restored dependencies. The target can select SDK 10 even though the CLI runs on Runtime 11.

```sh
dotnet tool install --global SharpDeps.Cli --version 0.6.0
cd /absolute/path/to/Shop
dotnet restore Shop.sln
sharpdeps index --root /absolute/path/to/Shop --target Shop.sln --configuration Release --trusted
```

Replace the path and solution name with your own. Index workspaces you trust because indexing can run build logic and source generators. The default index is `.sharpdeps/index.sqlite` inside the workspace. Use `--target` with a `.slnf` to index a solution filter, and use `--tfm` to choose a target framework for a multi-targeted project. A filtered index has `unverified` freshness and cannot satisfy `require-fresh`.

## Find a declaration and its callers

Use a method name from your solution. For example, to inspect `OrderStore.Save` and its indexed relationships, run:

```sh
sharpdeps explore --root /absolute/path/to/Shop --term "OrderStore.Save" --trusted --format agent
```

The result can include the declaration, related symbols and source locations. If several projects or target frameworks match, select the one you want. Partial coverage means other relationships may fall outside the index.

For a list of callers for an exact method, search by name and copy the matching result's `id`. Replace `ID_FROM_SEARCH` in the second command with that value.

```sh
sharpdeps search --root /absolute/path/to/Shop --term Save
sharpdeps callers --root /absolute/path/to/Shop --id ID_FROM_SEARCH --edge-kind calls
```

After changing code, refresh the index with the same target and configuration:

```sh
sharpdeps update --root /absolute/path/to/Shop --target Shop.sln --configuration Release --trusted
```

The 0.6.0 reader can query an existing 0.5.1 SQLite index without the target SDK. Update or rebuild with the target SDK to collect new analysis facts, such as C# 15 union cases and extension indexer references. For rollback, keep a separate copy of the old workspace and index before writing with the new tool.

[CLI and MCP guide](https://github.com/Htkym/sharpdeps/blob/main/docs/mcp.md) · [Dependency map for VS Code](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps)
