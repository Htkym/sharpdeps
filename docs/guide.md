# Explore the SharpDeps 2.3 dependency map in VS Code

English · [日本語](guide.ja.md) · [README](../README.md)

SharpDeps 2.3 shows the C# and Markdown relationships saved by the [CLI and MCP server](mcp.md). Open the same workspace folder in each client to use the same index. The extension includes the CLI.

## Where to start

| What you have | First action |
| --- | --- |
| A CLI or MCP index | Open the folder used as `--root` and run **SharpDeps: Show Dependency Map**. |
| A new workspace | Review the project and [create the index](#create-or-update-an-index). |
| A newer generation published by another client | Run **SharpDeps: Refresh Dependency Map**. |
| An index from an earlier release | [Check the schema and migrate](mcp.md#upgrade-to-sharpdeps-23). |

## Read a saved index

Install SharpDeps from the [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) or use **Extensions: Install from VSIX…**. Use VS Code 1.149 or later and install the .NET 11 runtime. Run `dotnet --list-runtimes` to check for `Microsoft.NETCore.App 11.0.x`. If needed, set `sharpdeps.dotnetPath` to the absolute path of the executable.

Open the folder containing `.sharpdeps/index.sqlite` and run **SharpDeps: Show Dependency Map**. In a multi-root workspace, select the folder to inspect. The map opens one committed generation. **SharpDeps: Refresh Dependency Map** rereads the index, including any changes committed by another client.

Reading an index does not evaluate the project. In an untrusted workspace, the extension uses its bundled CLI and ignores workspace overrides of the runtime path. Trust is required to evaluate a project, follow source locations or navigate from the cursor.

## Create or update an index

1. Review the project before trusting the workspace. Indexing can run MSBuild logic and source generators.
2. Install the .NET 11 SDK and the SDK selected by the target's `global.json`. Check `dotnet --version` from the solution or project directory. Restore dependencies first, for example with `dotnet restore App.slnx`.
3. Run **SharpDeps: Update Saved Index** and choose a `.sln`, `.slnx`, `.slnf` or `.csproj` inside the selected workspace. If **Show Dependency Map** finds no index in a trusted folder, **Create Index** starts this same workflow.
4. Enter the build configuration and optional platform. Choose all projects and frameworks, the projects selected by the solution filter, or a single project and framework.
5. Check the generation and coverage after the update. If you cancel an update, refresh to see which generation was committed. Unsaved edits are never indexed.

To create the same index from a terminal, run the following commands from the workspace root with the SharpDeps CLI installed.

```sh
dotnet restore App.slnx
sharpdeps sync --root "$PWD" --target App.slnx --trusted
```

The extension does not restore packages or download a runtime. To use a different compatible CLI for reading and updating a trusted workspace, set `sharpdeps.savedIndexCliPath` to an absolute `SharpDeps.Cli.dll` path. Clear the setting to use the bundled version again.

## Upgrade from an earlier release

The Quick and Semantic report hosts and the `sharpdeps.analysisMode` and `sharpdeps.resultProvider` settings have been retired. SharpDeps 2.3 uses SQLite schema 6. For 2.0, 2.1 or 2.2 indexes, run `sharpdeps sync --trusted --full` once with the original settings. For older schemas, run `sharpdeps sync --trusted --upgrade` to archive and rebuild.

If you used `--index` to create a second database, the map still opens the default `.sharpdeps/index.sqlite`. Use the default path when sharing the index.

## Inspect dependencies and evidence

Choose **Projects**, **Namespaces** or **Symbols** to change the graph level. Select a project or namespace to narrow the view. Use the graph for relationships and the table to scan rows. Search for a symbol, its signature or a source path. The code and documentation filters narrow the displayed results.

In a C# file, place the cursor inside a type and run **SharpDeps: Show Type Dependencies (cursor)** for outgoing references or **SharpDeps: Show Type Dependents (cursor)** for incoming references. In Details, choose a declaration or a relationship's evidence to open the indexed location. Return to the map with VS Code's tab switcher. In narrow windows, close Details with Escape before selecting another row.

A candidate is a possible relationship. Inspect its declaration before relying on it. An unresolved result lacks a confirmed target. A generated or external location may have no workspace file. SharpDeps checks the file contents and source span before opening a location. If they have changed, save the file, update the index and try again.

A blank `sharpdeps.savedIndexVariant` shows saved project variants together. To focus a single build variant, set the exact `hvar_` identifier from the generation's metadata and refresh. Only the selected variant is used for candidate declaration investigation. Choose **Cycles** to highlight cyclic dependencies. **Impact** shows reachable code, tests, routes and Markdown with hop counts. Use **Shortest path** to trace a connection between two symbols.

The map starts with up to 60 projects and 200 edges. A read-only CLI process serves the visible scope and exits after five idle minutes. For unsaved C# changes, the extension sends the editor text and cursor offset locally. A `dirty-remapped` banner marks the result. The request, including JSON encoding, must fit in 64 KiB.

In a trusted workspace, open `vscode://htkym.sharpdeps/reveal?sid=142&mode=impact` or `vscode://htkym.sharpdeps/reveal?sid=142&to=305`. Replace the example IDs with IDs from the current index.

## Open change evidence

In a trusted workspace, select a symbol and run **SharpDeps: Show Change Evidence** from the Command Palette. Choose an overload by signature and framework. Select a location to open a local file verified against the same generation. Save edits before comparing them.

Run **SharpDeps: Compare Snapshots or Target Frameworks** and enter a pair such as `net10.0..net11.0` or [saved labels](changes.md). Leave the second label blank for the current index. Choose a `Read-only preview` to open generated C# at the matching lines. SharpDeps checks the saved generation and the source hash and reads up to 2 MiB from the index. Historical locations show `View only`. In **Show Change Evidence**, choose **Show more results** to continue within the same generation.

## Coverage and freshness

Counts describe the displayed results. **Partial** indicates incomplete index coverage. **Unverified** means that the displayed generation alone does not establish a match with the current files and build settings. If a change makes the view stale, save your edits and update the index. A refresh alone cannot include edits that have never been indexed.

In trusted workspaces, enable `sharpdeps.savedIndexAutoRefresh` to follow new generations for the displayed folder, including in multi-root workspaces. It is off by default. The extension checks the generation before and after loading. If the index changes again, cannot be read or has stale inputs, the existing view stays available. Automatic refresh does not start a build or a watcher.

## View controls and export

Switch direction, adjust node and rank spacing, zoom or fit the graph using the bottom bar. Drag empty space to pan. Drag dividers to resize panes. Use **日本語** or **English** on the top bar to change the interface language. These operations leave the index untouched.

**Export** saves JSON, Mermaid, SVG or PNG for the current view. **SharpDeps: Copy Mermaid Source** copies the diagram. **Copy for agent** puts a summary and JSON on the clipboard. JSON retains snapshot identity, certainty, coverage and truncation details while omitting source locations and bodies. Names and labels can contain private data. Review them before sharing.

## Keyboard shortcuts

Search and view shortcuts apply when you are not typing into an input. Zoom shortcuts require focus in the graph. Escape can still close an open popup or Details.

| Key                          | Action                                                 |
| ---------------------------- | ------------------------------------------------------ |
| `/`                          | Focus search.                                          |
| `g` / `t`                    | Show the graph / table.                                |
| Tab / Shift+Tab              | Move between controls.                                 |
| Enter                        | Select or activate a focused node, connection, or row. |
| Space                        | Select a focused graph node, connection, or table row. |
| Escape                       | Close a popup or Details, or clear selection.   |
| `+` / `−` / `0`              | Zoom in / out / fit the graph.                         |
| Arrow keys on a pane divider | Resize the pane.                                       |

## Settings and troubleshooting

| Setting | Default | Effect |
| --- | --- | --- |
| `sharpdeps.maxProjects` | 60 | Number of projects or namespaces displayed |
| `sharpdeps.maxVisibleTypes` | 100 | Number of displayed symbols |
| `sharpdeps.maxEdges` | 200 | Number of displayed relations |
| `sharpdeps.analysisTimeoutSeconds` | 180 | Time to read an index |
| `sharpdeps.savedIndexUpdateTimeoutSeconds` | 1800 | Time allowed for an explicit update |

If a map is missing, check the selected root, the .NET runtime, the CLI version and the variant. Open **Output → SharpDeps** for the failure code. To inspect a large solution, select a project and a target framework when updating the index. Display limits alone do not change which projects are indexed.
