# SharpDeps — C# code search and dependency analysis for .NET

[日本語](README.ja.md) · [NuGet](https://www.nuget.org/packages/SharpDeps) · [VS Code](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) · [Release notes](CHANGELOG.md)

SharpDeps is a local **Model Context Protocol (MCP) server and CLI for C#**. It uses Roslyn to index a .NET solution in SQLite. You and your AI coding assistant can search the same index for method callers, interface implementations, dependency injection (DI) registrations, HTTP routes and related Markdown.

**What happens when a user clicks Save?** In the [sample Blazor app](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1), `sharpdeps inspect IDraftService` connects four pieces of evidence in one result.

| Question | What SharpDeps finds |
| --- | --- |
| Who calls `SaveAsync`? | `LayoutEditor.SaveDraft` in `LayoutEditor.razor.cs:5` |
| Which class implements the interface? | `BrowserDraftService` in `Drafts.cs:10`, registered as scoped in `Endpoints.cs:14` |
| Which ASP.NET Core endpoint does it call? | `POST /api/drafts` in `Drafts.cs:12` |
| Where is the feature documented? | The Japanese section “下書き保存” in `drafts.md:8` |

## What's new in SharpDeps 1.0

- **Incremental indexing.** Run `sharpdeps sync --trusted` after an edit or use `sharpdeps watch --trusted`. SharpDeps reuses compiler inputs and checks public API hashes to limit reanalysis. Markdown-only edits can update links and search results without loading the full code graph.
- **One .NET tool for CLI and MCP.** Search Japanese and English text, trace a path from Razor to SignalR, or open the source lines behind a result. A linked Git worktree can read the main checkout’s index.
- **Skills over MCP.** The server ships the `sharpdeps-query` skill with its six tools. Compatible clients fetch the instructions on demand. A standalone skill ZIP is available for other clients.

### How long does it take to index a .NET solution?

| .NET solution with 41 projects and 2,436 inputs | Run 1 | Run 2 |
| --- | ---: | ---: |
| First sync after restore | 15.02 s | 16.04 s |
| No changes | 112 ms | 109 ms |
| Markdown edit | 155 ms | 161 ms |
| C# method body edit | 431 ms | 419 ms |
| Add a public property | 1.72 s | 1.92 s |

These are two local Windows runs during 1.0 development with .NET SDK 11.0.101. Edit history matters. Adding the property after a body edit that changed the text length took 17.59 s. [Measurement details](docs/mcp.md#incremental-indexing-performance)

## Install and index a .NET solution

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0). Run these commands from the workspace root. Replace `Shop.slnx` with your solution or project. Use `--trusted` only for code you trust. Sync can run MSBuild targets and source generators.

```sh
dotnet tool install --global SharpDeps --version 1.0.1
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps status
```

**Upgrading from 0.x?** The new `SharpDeps` package replaces `SharpDeps.Cli` and `SharpDeps.Mcp`. Check for a command conflict before installation and rebuild the index for Schema 5. [Migration guide](docs/mcp.md#upgrade-from-sharpdeps-0x)

## Connect an AI coding assistant over MCP

Start the client in your workspace. For clients that use `mcpServers`, add this stdio configuration.

```json
{"mcpServers":{"sharpdeps":{"command":"sharpdeps","args":["mcp"]}}}
```

You can also select `SharpDeps` in the NuGet MCP server catalog and enter the absolute path to your indexed workspace. Version 1.0.1 includes the launch manifest. To start the server without a global install, use `dnx SharpDeps@1.0.1 --yes -- mcp --root "/path/to/workspace"`.

**With [Skills over MCP](https://modelcontextprotocol.io/extensions/skills/overview)**, try `/sharpdeps:sharpdeps-query Trace implementations and callers of IDraftService` in Claude Code. No separate skill installation is required.

**Without Skills over MCP**, keep the same server configuration. Ask your assistant to use `inspect` with `{"queries":["IDraftService"]}`, then `relations` with `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}`. For a reusable local skill, extract `sharpdeps-query-1.0.1.zip` from [GitHub Releases](https://github.com/Htkym/sharpdeps/releases/tag/v1.0.1) into your client’s skills directory. [Setup for Codex and Claude Code](docs/mcp.md#use-sharpdeps-without-skills-over-mcp)

The default server can query a saved index. Add `--trusted` for source reads and Markdown refreshes. To permit builds through MCP, also add `--allow-mutations`.

## Search C# without an MCP client

Use these commands in the indexed [sample](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1) or substitute names from your own code.

```sh
sharpdeps locate 保存 --scope docs
sharpdeps inspect IDraftService
sharpdeps relations IDraftService.SaveAsync --direction incoming --edge-kind calls
sharpdeps relations LayoutEditor --to DisplayHub
sharpdeps sync --check-only --json
```

Use `--include-tests` to include test callers. Follow the arrows in a path. A path can cross an implementation or registration in either direction. [CLI and MCP guide](docs/mcp.md)

## Explore the dependency map in VS Code

Install [SharpDeps from the Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=htkym.sharpdeps) in VS Code 1.149 or later. The extension works independently of the MCP server.

1. Open a solution folder you trust. In Explorer, right-click a `.sln`, `.slnx`, `.slnf` or `.csproj` file and choose **SharpDeps: Show Dependency Map**.
2. Use **Quick** for an overview of project references. To inspect C# calls and type references, restore the solution, select **Semantic**, then choose **Analyze**.
3. Select a connection on the map. In **Details**, choose **Open in editor** beside a reference to jump to the source line.

![The OrderStore to Order dependency selected in VS Code, with the reference in OrderStore.cs visible in Details](images/evidence-en.png)

Use **Copy for agent** to put the selected context on the clipboard when you want to discuss it with your assistant. Quick mode needs the .NET 11 runtime, which the extension can obtain for you. Semantic mode also needs the solution's SDK and restored dependencies. After upgrading, choose **Analyze** on the original target to replace an old report v2 with report v3. [VS Code guide](docs/guide.md)

[MIT license](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)
