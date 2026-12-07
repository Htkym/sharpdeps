# SharpDeps.Cli

Search C# symbols and trace .NET dependencies from your terminal. SharpDeps saves a local index of your solution so you can look up a method, find its callers and inspect the source. AI assistants can explore the same index through [SharpDeps.Mcp](https://www.nuget.org/packages/SharpDeps.Mcp).

## Index a solution

Install 0.7.0 from a directory that selects the .NET 11 SDK. On Windows x64, `dotnet tool install` selects the Native AOT package (`SharpDeps.Cli.win-x64`) for graph queries and uses the bundled managed helper with the .NET 11 runtime on `PATH` for indexing, updates and administration. Other platforms use the portable CoreCLR package (`SharpDeps.Cli.any`), which requires the .NET 11 runtime. Indexing .NET 10 or .NET 11 projects also requires the SDK selected for the target and its restored dependencies. The target can select SDK 10 even though the CLI runs on Runtime 11.

```sh
dotnet tool install --global SharpDeps.Cli --version 0.7.0
cd /absolute/path/to/Shop
dotnet restore Shop.sln
sharpdeps index --root /absolute/path/to/Shop --target Shop.sln --configuration Release --trusted
```

Replace the path and solution name with your own. Index workspaces you trust because indexing can run build logic and source generators. The default index is `.sharpdeps/index.sqlite` inside the workspace. Use `--target` with a `.slnf` to index a solution filter, and use `--tfm` to choose a target framework for a multi-targeted project. A filtered index has `unverified` freshness and cannot satisfy `require-fresh`.

## Find a declaration and its callers

Search once and reuse the returned ID for source or callers across projects.

```sh
sharpdeps find-symbols --root /absolute/path/to/Shop --term OrderStore.Save
sharpdeps relations --root /absolute/path/to/Shop --ids ID_FROM_SEARCH --direction incoming --edge-kind calls
sharpdeps read-symbols --root /absolute/path/to/Shop --ids ID_FROM_SEARCH --trusted
sharpdeps check-docs --root /absolute/path/to/Shop
```

After changing code, refresh the index with the same target and configuration:

```sh
sharpdeps update --root /absolute/path/to/Shop --target Shop.sln --configuration Release --trusted
```

Schema 4 requires a newly built index. Keep the old file and select a fresh path with `--index` when rebuilding.

[CLI and MCP guide](https://github.com/Htkym/sharpdeps/blob/main/docs/mcp.md) · [Dependency map for VS Code](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps)
