# SharpDeps — C# code search and dependency analysis for .NET

[日本語](README.ja.md) · [NuGet](https://www.nuget.org/packages/SharpDeps) · [VS Code](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) · [Release notes](CHANGELOG.md)

SharpDeps uses Roslyn to index a .NET solution locally. The **CLI, Model Context Protocol (MCP) server and VS Code extension** share one SQLite index. Search it for method callers, interface implementations, dependency injection (DI) registrations, HTTP routes and related Markdown.

**What happens when a user clicks Save?** In the [sample Blazor app](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1), `sharpdeps inspect IDraftService` connects four pieces of evidence in one result.

| Question | What SharpDeps finds |
| --- | --- |
| Who calls `SaveAsync`? | `LayoutEditor.SaveDraft` in `LayoutEditor.razor.cs:5` |
| Which class implements the interface? | `BrowserDraftService` in `Drafts.cs:10`, registered as scoped in `Endpoints.cs:14` |
| Which ASP.NET Core endpoint does it call? | `POST /api/drafts` in `Drafts.cs:12` |
| Where is the feature documented? | The Japanese section “下書き保存” in `drafts.md:8` |

## What changed in 2.0

- Run `sharpdeps relations --impact IDraftService.SaveAsync` to find nearby test classes, endpoints and Markdown files. Use `--to` to follow a call from a Razor component through a typed HTTP client to an EF Core entity.
- Trace DI factories and open generic registrations, options binding, Blazor navigation, JS interop, SignalR and polymorphic DTOs. Search by part of a C# name, a Japanese term or a route.
- A trusted MCP server can keep the index current as you save. Before the next sync, `read` and `inspect` can find a moved C# or Razor declaration. Callers still reflect the last committed index.
- In a linked Git worktree, `sync` saves a local overlay. The main checkout keeps its own index unchanged.

## Install and index a .NET solution

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and the SDK your solution selects. Run these commands in the workspace root, replacing `Shop.slnx` with your solution or project. **Only use `--trusted` for code you trust.** Indexing can execute MSBuild targets and source generators.

```sh
dotnet tool install --global SharpDeps --version 2.0.0
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps sync --check
```

For a schema 6 index created with Syntamark 3, run `sharpdeps sync --trusted` once with the original target and options. Then run `sharpdeps check-docs` to check case-sensitive heading links.

**Upgrading from 1.x or 0.x?** Schema 6 requires a fresh index. Keep the old database and create the new index in a separate checkout or use `--index .sharpdeps/v6.sqlite` consistently in the CLI and MCP. VS Code reads the default `.sharpdeps/index.sqlite`. [Migration guide](docs/mcp.md#upgrade-to-sharpdeps-20)

## Connect an AI coding assistant

Start your MCP client in the workspace. This configuration lets the assistant search a saved index.

```json
{"mcpServers":{"sharpdeps":{"command":"sharpdeps","args":["mcp"]}}}
```

Try asking “Which class handles saving a draft, and where is that behavior documented?” The six tools describe when to use them. Clients that support Skills over MCP can also load the bundled `sharpdeps-query` skill.

Add `--trusted` for source reads and automatic updates of a compatible index. Add `--allow-mutations` as well to let the assistant request an explicit build. [MCP setup, permissions and tool arguments](docs/mcp.md)

## Trace a change from the terminal

The following commands use the [Blazor sample](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1). Run them from the sample directory after restoring and indexing `Demo.slnx` there.

```sh
sharpdeps locate 保存 --scope docs
sharpdeps inspect IDraftService
sharpdeps relations IDraftService.SaveAsync --direction incoming --edge-kind calls
sharpdeps relations LayoutEditor --to DisplayHub
sharpdeps read LayoutEditor.SaveDraft --trusted
sharpdeps relations --impact IDraftService.SaveAsync Drafts.cs
sharpdeps check-docs
```

Use `--include-tests` for test callers. Follow the arrows in a path. The last impact query returns `GET /editor` and `drafts.md`. Check `truncated` and coverage before deciding what to test. [Measurement and reproduction steps](https://github.com/Htkym/sharpdeps/tree/main/comparison/v2)

## Explore the dependency map in VS Code

Install [SharpDeps](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) in VS Code 1.149 or later and install the .NET 11 runtime. The extension includes the CLI.

1. Open the workspace folder and run **SharpDeps: Show Dependency Map**. In a trusted workspace, **SharpDeps: Update Saved Index** can create or update the index.
2. Select a connection. Use **Open in editor** beside a reference in **Details** to jump to its source line.
3. Run **SharpDeps: Refresh Dependency Map** to read the generation published by another client.

[VS Code guide](docs/guide.md) · [MIT license](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)
