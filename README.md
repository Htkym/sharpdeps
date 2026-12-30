# SharpDeps 2.3 — C# code search, call graphs and impact analysis for .NET

[日本語](README.ja.md) · [NuGet](https://www.nuget.org/packages/SharpDeps) · [AI guide](https://github.com/Htkym/sharpdeps/blob/main/llms.txt) · [VS Code](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) · [CLI and MCP reference](docs/mcp.md) · [Release notes](CHANGELOG.md)

SharpDeps is a local **Model Context Protocol (MCP) server, CLI and VS Code extension** for developers and AI coding agents. It uses Roslyn to trace C# and Razor code across a .NET solution. One SQLite index connects callers, interface implementations, dependency injection (DI), ASP.NET Core routes, Blazor components, EF Core entities and Markdown documentation.

| Review task | Assembly tests | Text or syntax search | SharpDeps evidence |
| --- | --- | --- | --- |
| Protect boundaries in a modular monolith | Assert dependencies between types or namespaces | Find imports and project references | Trace forbidden dependencies and distinguish new violations from accepted `baseline` keys |
| Follow a save action | Inspect type and member references | Find handlers and URLs | Connect `.razor`, DI registrations, HTTP endpoints and SignalR hubs to source lines |
| Compare builds | Inspect each compiled assembly | Find generated files and conditional compilation | Compare APIs and calls across target frameworks, including generator origins and `intercepted_by` edges |
| Check Markdown examples | Inspect the referenced API | Locate code fences | Compile C# without running it and report the Markdown heading and line |
| Give an agent evidence | Share test results | Share matches | Request excerpts, callers, unresolved references, exclusions and omissions in one trusted MCP `context_pack` call |

Examples of assembly-based architecture tests include [NetArchTest](https://github.com/BenMorris/NetArchTest) and [ArchUnitNET](https://archunitnet.readthedocs.io/en/latest/). [Tree-sitter queries](https://tree-sitter.github.io/tree-sitter/using-parsers/queries/1-syntax.html) match syntax patterns.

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
dotnet tool install --global SharpDeps --version 2.3.0
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps sync --check
```

**Upgrading?** Refresh a schema 6 index once with `sharpdeps sync --trusted --full` and your original settings. For older schemas, use `sharpdeps sync --trusted --upgrade` to archive and rebuild. [Migration guide](docs/mcp.md#upgrade-to-sharpdeps-23)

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

For Codex, run `codex mcp add sharpdeps -- sharpdeps mcp --root "/path/to/workspace"`. To launch without a global install, use `dnx SharpDeps@2.3.0 --yes -- mcp --root "/path/to/workspace"`. Clients that support Skills over MCP can load `sharpdeps-query` from the server.

Add `--trusted` for source reads and automatic updates of a compatible index. This can run project code on save. Add `--allow-mutations` as well only if the agent should be able to request a build. [Permissions and client setup](docs/mcp.md#connect-the-mcp-server)

## Which MCP tool should I call?

| Question | Tool | Example arguments |
| --- | --- | --- |
| Where should I start a trusted change review? | `relations` | `{"mode":"context_pack","symbol":"IDraftService.SaveAsync"}` |
| Is the index current? | `sync` | `{"checkOnly":true}` |
| I know a term or route. Where should I start? | `locate` | `{"queries":["保存"]}` |
| Which class implements this interface? | `inspect` | `{"queries":["IDraftService"]}` |
| Who calls this method? | `relations` | `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}` |
| How does this component reach a SignalR hub? | `relations` | `{"symbol":"LayoutEditor","to":"DisplayHub"}` |
| Which tests, routes and docs could change? | `relations` | `{"mode":"impact","symbols":["IDraftService.SaveAsync","Drafts.cs"]}` |
| Can I cite the source? | `read` | `{"targets":["LayoutEditor.SaveDraft"]}` |
| Which links or explicit symbol references are broken? | `check_docs` | `{"pathPrefix":"docs/"}` |

For an Open Knowledge Format (OKF) v0.3 vault from knowledge-compiler, check explicit C# references with `sharpdeps check-docs`. Use `relations --impact` to find notes affected by code changes. The [knowledge network guide](https://htkym.github.io/lithosharp/reference/en/knowledge-network/) shows how to publish those notes alongside .NET API pages with LithoSharp.

Ask your agent to cite file names and lines, report index freshness and flag incomplete results. A `dirty-remapped` declaration has current source lines. Its callers still come from the saved index. [Tool arguments and limits](docs/mcp.md#query-tools)

## Review a change

Run `sharpdeps context-pack IDraftService.SaveAsync --trusted` for the declaration, implementation, callers and gaps in one request. Over MCP, call `relations` with `{"mode":"context_pack","symbol":"IDraftService.SaveAsync"}`.

[Review a change](docs/changes.md) shows how to compare snapshots and frameworks, check package consumers, compile Markdown examples and flag new dependency violations.

## Boundaries and non-goals

Static analysis can miss dynamic dispatch, reflection and runtime configuration. Check `completeness` even for empty results. An incomplete `check --policy` returns exit code 4.

SharpDeps compiles examples without executing them. Trusted sync can run MSBuild targets and source generators. Use the CLI for optional Git history and runtime observations.

## Reproduce the Blazor trace in the CLI

From a trusted checkout of SharpDeps, run these commands in a POSIX shell or PowerShell. The explicit root keeps the sample index separate.

```sh
cd comparison/fixture-v1
dotnet restore Demo.slnx
sharpdeps sync --trusted --root "$PWD" --target Demo.slnx
sharpdeps locate 保存 --scope docs --root "$PWD"
sharpdeps inspect IDraftService --root "$PWD"
sharpdeps relations IDraftService.SaveAsync --direction incoming --edge-kind calls --root "$PWD"
sharpdeps relations LayoutEditor --to DisplayHub --root "$PWD"
sharpdeps relations --impact IDraftService.SaveAsync Drafts.cs --root "$PWD"
```

The impact query returns `GET /editor` and `drafts.md`. The sample has no affected test classes. For ordinary caller queries, add `--include-tests` to include test code. Check coverage and `truncated` before choosing tests. Dynamic dispatch and runtime configuration can hide dependencies.

## Explore the dependency map in VS Code

Install [SharpDeps](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) in VS Code 1.149 or later with the .NET 11 runtime. The extension bundles the CLI. Open the indexed folder and run **SharpDeps: Show Dependency Map**. Select a connection, then choose **Open in editor** in **Details** to verify the reference.

In a trusted folder, **SharpDeps: Update Saved Index** can create or update the index. Use **SharpDeps: Refresh Dependency Map** after another client publishes changes. A linked Git worktree can keep its own changes in a local overlay while leaving the main checkout’s index intact.

[VS Code guide](docs/guide.md) · [Worktrees](docs/mcp.md#linked-git-worktrees) · [2.1 measurements and limitations](https://github.com/Htkym/sharpdeps/blob/main/comparison/v2/sharpdeps-2.1.md) · [Documentation index](https://github.com/Htkym/sharpdeps/blob/main/docs/README.md) · [MIT license](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)
