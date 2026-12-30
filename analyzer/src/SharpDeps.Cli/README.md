# SharpDeps 2.2 — C# code search, call graphs and impact analysis for .NET

[日本語](https://github.com/Htkym/sharpdeps/blob/main/README.ja.md) · [GitHub](https://github.com/Htkym/sharpdeps) · [VS Code](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) · [CLI and MCP reference](https://github.com/Htkym/sharpdeps/blob/main/docs/mcp.md) · [Release notes](https://github.com/Htkym/sharpdeps/blob/main/CHANGELOG.md)

SharpDeps is a local **Model Context Protocol (MCP) server, CLI and VS Code extension** for developers and AI coding agents. It uses Roslyn to trace C# and Razor code across a .NET solution. One SQLite index connects callers, interface implementations, dependency injection (DI), ASP.NET Core routes, Blazor components, EF Core entities and Markdown documentation.

**“Where does this app save a draft?”** In the [Blazor sample](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1), the only clue you need is the Japanese word `保存` (save). Search for it with `locate`. The section at `drafts.md:8` points to `IDraftService`. Run `inspect IDraftService` to see the rest of the path.

| Evidence | Source |
| --- | --- |
| `LayoutEditor.SaveDraft` calls `SaveAsync` | `LayoutEditor.razor.cs:5` |
| `BrowserDraftService` implements `IDraftService` | `Drafts.cs:10` |
| The app registers that implementation as scoped | `Endpoints.cs:14` |
| The HTTP client sends `POST /api/drafts` | `Drafts.cs:12` |

## Install SharpDeps and create the index

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and the SDK your solution selects. Review the project **before restoring or indexing**. A trusted sync can execute MSBuild targets and source generators.

For a new installation from NuGet, run these commands in the workspace root. Replace `Shop.slnx` with your solution or project.

```sh
dotnet tool install --global SharpDeps --version 2.2.0
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps sync --check
```

**Upgrading?** For a 2.0 or 2.1 index, run `sharpdeps sync --trusted` once with your original settings. For older schemas, run `sharpdeps sync --trusted --upgrade` to archive the old database and rebuild. [Migration guide](https://github.com/Htkym/sharpdeps/blob/main/docs/mcp.md#upgrade-to-sharpdeps-22)

Run `sharpdeps doctor` to check your SDK and index. Without restore assets, trusted sync can save Markdown and C# declarations with `Partial` coverage. In CI, use `sync --trusted --require-complete` for C# analysis and Markdown structure, then run `sharpdeps check-docs`.

**Why is coverage partial?** Run the same trusted sync with `--full --json`. Inspect `indexDiagnostic.causes` for counts and sample locations. A `dynamic` call can remain unresolved after a successful build.

**Does zero callers mean unused?** Run `sharpdeps inspect OrderStore.Save`. It separates direct callers, callers of the interface method and same-name calls that Roslyn could not bind. Check the sample locations before removing a method.

| Task | Command |
| --- | --- |
| Find affected tests, routes and documents | `sharpdeps relations --impact --git-diff HEAD --json` |
| Check cycles, DI lifetimes and documentation gaps | `sharpdeps check` |
| Inspect a saved edit before syncing | `sharpdeps inspect OrderStore.Save --trusted --include-diagnostics` |

## Connect an AI coding agent over MCP

Point your MCP client at the indexed workspace. In clients that use `mcpServers`, replace the absolute path below. This configuration lets the assistant query the saved index and check freshness.

```json
{
  "mcpServers": {
    "sharpdeps": {
      "command": "sharpdeps",
      "args": ["mcp", "--root", "/path/to/workspace"]
    }
  }
}
```

For Codex, run `codex mcp add sharpdeps -- sharpdeps mcp --root "/path/to/workspace"`. To launch without a global install, use `dnx SharpDeps@2.2.0 --yes -- mcp --root "/path/to/workspace"`. Clients that support Skills over MCP can load `sharpdeps-query` from the server.

Add `--trusted` for source reads and automatic updates of a compatible index. This can run project code on save. Add `--allow-mutations` as well only if the agent should be able to request a build. [Permissions and client setup](https://github.com/Htkym/sharpdeps/blob/main/docs/mcp.md#connect-the-mcp-server)

## Which MCP tool should I call?

| Question | Tool | Example arguments |
| --- | --- | --- |
| Is the index current? | `sync` | `{"checkOnly":true}` |
| I know a term or route. Where should I start? | `locate` | `{"queries":["保存"]}` |
| Which class implements this interface? | `inspect` | `{"queries":["IDraftService"]}` |
| What errors or call changes did I save before syncing? | `inspect` | `{"queries":["OrderStore.Save"],"includeDiagnostics":true}` (trusted) |
| Who calls this method? | `relations` | `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}` |
| How does this component reach a SignalR hub? | `relations` | `{"symbol":"LayoutEditor","to":"DisplayHub"}` |
| Which tests, routes and docs could change? | `relations` | `{"mode":"impact","symbols":["IDraftService.SaveAsync","Drafts.cs"]}` |
| What might the Git diff affect? | `relations` | `{"mode":"impact","gitDiff":"HEAD"}` (trusted) |
| Can I cite the source? | `read` | `{"targets":["LayoutEditor.SaveDraft"]}` |
| Which links or explicit symbol references are broken? | `check_docs` | `{"pathPrefix":"docs/"}` |
| Where are dependency cycles, DI issues or undocumented routes? | `check_docs` | `{"checks":["cycles","di","routes"]}` |

For an Open Knowledge Format (OKF) v0.3 vault from knowledge-compiler, check explicit C# references with `sharpdeps check-docs`. Use `relations --impact` to find notes affected by code changes. The [knowledge network guide](https://htkym.github.io/lithosharp/reference/en/knowledge-network/) shows how to publish those notes alongside .NET API pages with LithoSharp.

Ask your agent to cite file names and lines, report index freshness and flag incomplete results. A `dirty-remapped` declaration has current source lines. Its callers still come from the saved index. [Tool arguments and limits](https://github.com/Htkym/sharpdeps/blob/main/docs/mcp.md#query-tools)

## Use the CLI

After syncing, substitute a name from your solution. For the sample commands, index [Demo.slnx](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1) in its own workspace first.

```sh
sharpdeps locate 保存 --scope docs
sharpdeps inspect IDraftService
sharpdeps inspect IDraftService.SaveAsync --include-diagnostics --trusted
sharpdeps relations IDraftService.SaveAsync --direction incoming --edge-kind calls
sharpdeps relations --impact IDraftService.SaveAsync Drafts.cs
sharpdeps relations --impact --git-diff HEAD
sharpdeps check-docs
sharpdeps check --checks cycles,di
```

Run `sharpdeps check` for all four checks. The CLI command `check-docs` and MCP tool `check_docs` default to `docs` only.

For declarations, callers, tests and documentation in one response, run `sharpdeps context-pack IDraftService.SaveAsync --trusted`. With MCP, use `relations` with `{"mode":"context_pack","symbol":"IDraftService.SaveAsync"}`. Check `completeness` for gaps.

[Review a change](https://github.com/Htkym/sharpdeps/blob/main/docs/changes.md) covers saved comparisons, framework differences, package consumers and policy checks.

Install `SharpDeps` by name. The SDK selects the runtime package. An offline feed needs `SharpDeps`, `SharpDeps.win-x64`, `SharpDeps.linux-x64`, `SharpDeps.linux-musl-x64` and `SharpDeps.any` at the same version. Keep the .NET 11 SDK available for Roslyn even when your project selects another SDK.

[Installation and platforms](https://github.com/Htkym/sharpdeps/blob/main/docs/mcp.md#create-a-saved-index) · [VS Code guide](https://github.com/Htkym/sharpdeps/blob/main/docs/guide.md) · [License](https://github.com/Htkym/sharpdeps/blob/main/LICENSE)
