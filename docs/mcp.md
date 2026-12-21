# SharpDeps CLI and MCP

[日本語](mcp.ja.md) · [Upgrade from 0.x](#upgrade-from-sharpdeps-0x) · [Without Skills over MCP](#use-sharpdeps-without-skills-over-mcp) · [Tool arguments](#query-tools)

## Create a saved index

Install the tool with the .NET 11 SDK. Restore your solution with its target SDK before the first sync. Replace `Shop.slnx` with your solution or project. Use `--trusted` only for projects you trust. Sync can run build targets and source generators.

C# and Razor indexing loads Roslyn from `dotnet-format` in the .NET 11 SDK. Keep that SDK available to the same `dotnet` host even if the solution pins another SDK. The tool supports x64 and Arm64 on Windows, Linux (including musl), and macOS.

```sh
dotnet tool install --global SharpDeps --version 1.0.1
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps locate OrderStore Save
sharpdeps inspect IOrderStore
sharpdeps relations OrderStore --to SharedLog
sharpdeps status
```

Use `inspect` to see implementations, registrations and callers together. If a name is ambiguous, use a quoted ID from `locate`, such as `sharpdeps read "#42" --trusted`. Reuse an ID only within the same index epoch.

### Connect the MCP server

Start the client in the indexed workspace. For [Codex](https://developers.openai.com/codex/mcp/), run `codex mcp add sharpdeps -- sharpdeps mcp` once. For clients that use `mcpServers`, add this stdio entry instead.

```json
{"mcpServers":{"sharpdeps":{"command":"sharpdeps","args":["mcp"]}}}
```

You can also select `SharpDeps` in the NuGet MCP server catalog and enter the absolute path to your indexed workspace. Version 1.0.1 includes the launch manifest. To start the server without a global install, use `dnx SharpDeps@1.0.1 --yes -- mcp --root "/path/to/workspace"`.

Clients that support [Skills over MCP](https://modelcontextprotocol.io/extensions/skills/overview) can load `sharpdeps-query` directly from the server. With the configuration above, try `/sharpdeps:sharpdeps-query Trace implementations and callers of IDraftService` in Claude Code.

`skills/list` and `skills/get` return the description and each file’s URI, byte count and SHA-256 digest. Use `resources/read` to fetch `skill://sharpdeps-query/SKILL.md` or the English and Japanese references. The server only serves bundled files. Loading the skill requires no index or `--trusted` flag.

Use `locate` for a concept or route. Ask `inspect` about an interface to see its `impl_bridge`. Pass `{"symbol":"OrderStore","to":"SharedLog"}` to `relations` for a shortest path. To allow source reads and Markdown refreshes, append `--trusted` to the server arguments. To allow builds, also append `--allow-mutations`.

The first tool call starts a local query process. After eight seconds of inactivity, SharpDeps releases the process and its caches while keeping the MCP connection open. The next request can take longer while the index reopens. If the process exits unexpectedly, reconnect and check the index epoch before repeating a sync.

## Use SharpDeps without Skills over MCP

**MCP tools only.** Keep the stdio configuration above. Ask the assistant to call `inspect` with `{"queries":["IDraftService"]}`. Look for `impl_bridge` and the registration site. For direct callers, use `relations` with `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}`. Replace the example names with your own. The [six tools](#query-tools) work independently of skill loading.

**Local Agent Skills.** If your client loads skills from disk, install the same instructions locally.

1. Download `sharpdeps-query-1.0.1.zip` and `SHA256SUMS` from [SharpDeps v1.0.1](https://github.com/Htkym/sharpdeps/releases/tag/v1.0.1). Check the ZIP’s SHA-256 against its entry. You can also copy [the skill directory](https://github.com/Htkym/sharpdeps/tree/v1.0.1/skills/sharpdeps-query) from the matching source release.
2. Inspect the files. Extract the ZIP into the skills directory for your client. Keep `references/` beside `SKILL.md`. Back up an existing skill of the same name before replacing it.
3. Reopen the client in the indexed workspace. Check the skill picker and try the example below.

| Client | Project-local path after extraction | Example |
| --- | --- | --- |
| [Codex](https://developers.openai.com/codex/skills/) | `.agents/skills/sharpdeps-query/SKILL.md` | `$sharpdeps-query Find callers of IDraftService.SaveAsync` |
| [Claude Code](https://code.claude.com/docs/en/skills) | `.claude/skills/sharpdeps-query/SKILL.md` | `/sharpdeps-query Find callers of IDraftService.SaveAsync` |

The ZIP contains guidance only. Keep the SharpDeps tool and MCP connection configured. Update the local copy when upgrading the server. If the client starts loading the server skill, remove your local copy to avoid duplicate entries.

**CLI only.** In a checkout of SharpDeps, use the included sample to trace a save operation from Blazor to a SignalR hub. Set the root explicitly to keep the sample index separate from the repository index.

```sh
cd comparison/fixture-v1
dotnet restore Demo.slnx
sharpdeps sync --trusted --root "$PWD" --target Demo.slnx
sharpdeps inspect IDraftService --root "$PWD"
sharpdeps relations IDraftService.SaveAsync --direction incoming --edge-kind calls --root "$PWD"
sharpdeps relations LayoutEditor --to DisplayHub --root "$PWD"
```

## Upgrade from SharpDeps 0.x

Stop older watchers and MCP servers. Run `dotnet tool list --global`. The previous `SharpDeps.Cli` package owns the same `sharpdeps` command. If listed, remove it with `dotnet tool uninstall --global SharpDeps.Cli` before installing `SharpDeps`. Replace `sharpdeps-mcp` in client settings with `sharpdeps` and prepend `mcp` to the arguments. Once all clients have switched, you can uninstall the old `SharpDeps.Mcp` tool. Use the same build for every process sharing an index. Schema 5 requires a fresh index. To retain the old database, choose a new path and use it consistently.

```sh
sharpdeps sync --trusted --target Shop.slnx --index .sharpdeps/v5.sqlite
sharpdeps status --index .sharpdeps/v5.sqlite
sharpdeps mcp --index .sharpdeps/v5.sqlite
```

Put `["mcp","--index",".sharpdeps/v5.sqlite"]` in the client’s `args` for this example. The [VS Code saved-index reader](guide.md#read-a-saved-index) uses only `.sharpdeps/index.sqlite`. Use a separate checkout to keep an old default index intact.

| Earlier command or tool | SharpDeps 1.0 |
| --- | --- |
| `sharpdeps-mcp` | `sharpdeps mcp` |
| `index`, `update` | `sync` for initial indexing and subsequent edits |
| `lookup`, `find-symbols` | `locate` for candidates, then `inspect` for a symbol and its relationships |
| `read-symbols` | `read` with trusted source access |

## Incremental indexing performance

The [README measurements](../README.md#how-long-does-it-take-to-index-a-net-solution) show two Windows CLI runs per operation on a restored .NET solution. The development build used the compression settings selected for 1.0. The measurements exclude package restore. Query latency and VS Code rendering are outside the measurement.

Run `sharpdeps sync --trusted --target Shop.slnx --json` after each edit and check `syncMode`. Unchanged inputs can return `noop`. Markdown edits can use `markdown-delta`. If the public API hash stays the same, `tier1a-local` can skip dependent projects. API changes can trigger `tier1b-cascade`. Changes to build inputs or an unusable cache can require `tier2-full`. Use `--full` to force a new analysis.

In a separate test, appending an already resolved `string.Replace` call to a return expression cut median sync time from 3,711 ms to 789 ms over three runs per build. SharpDeps could reuse the binding and adjust reference positions. A new overload may require recompilation. During consecutive edits, adding and removing a public property took 17.59 s and 18.47 s respectively.

## Keep the index current

Repeat the same `sync` command after edits. Use `--full` for a clean analysis. Check indexed files with `sync --check-only` or `status`. Use `watch --trusted` for repeated edits. CLI queries print compact text by default. Append `--json` for machine-readable output.

On Windows and Linux, `watch` reserves the index until the command stops. After ten minutes without an update, the analysis process exits. The parent keeps the writer lock. A file change or a coordinator request starts a new analysis process. A check every 30 seconds catches missed notifications. If Linux cannot register the idle file watches, the analysis process stays running. The first edit after a long pause can take longer while the compiler reloads.

When you omit `--root`, SharpDeps searches parent directories for an index, Git checkout or solution. In a linked Git worktree without an index, queries use the main checkout in `worktree-readonly` mode. Run `sharpdeps sync --trusted --local-index` to create a separate index.

## Query tools

| MCP tool | Example arguments | Result |
| --- | --- | --- |
| `locate` | `{"queries":["OrderStore","保存"]}` | Ranked names, routes and Markdown sections |
| `inspect` | `{"queries":["IOrderStore"]}` | Declarations, callers, implementations and linked docs for up to eight symbols |
| `relations` | `{"symbol":"OrderStore","direction":"incoming","edgeKinds":["calls"]}` | Named edges, counts and locations |
| `relations` | `{"mode":"impact","symbols":["OrderStore.Save","src/Orders.cs"]}` | Test classes, routes and Markdown files affected by a change |
| `read` | `{"targets":["#42"],"startLine":6,"endLine":12}` | Verified source lines in a trusted workspace |
| `check_docs` | `{"pathPrefix":"docs/"}` | Broken links and unresolved explicit symbol references |
| `sync` | `{"checkOnly":true}` | Index epoch, freshness and database size |

For an interface, `inspect` shows up to four implementations in `impl_bridge` and reports how many more it found. Use `relations` with `edgeKinds:["implements"]` to list them. Other filters include `binds_options`, `calls_js`, `serializes_polymorphic` and `persists_entity`.

If an `inspect` response would exceed `maxChars`, SharpDeps shortens related member names to `Type.Member` where possible. Each link keeps its symbol ID and source location. The main declaration keeps its full name. If the response still exceeds the limit, use `read` or `relations` with the symbol ID.

Check `[stale-lines]` before citing a saved location. In trusted workspaces, `read` and `inspect` can locate an edited C# or Razor declaration. The `dirty-remapped` header means the source lines are current but callers still reflect the saved index. If the declaration is ambiguous or missing, sync before citing it.

### Select tests after an edit

Run `sharpdeps relations --impact OrderStore.Save src/Orders.cs` or use the MCP example above. SharpDeps follows dependencies back up to eight hops from the named symbols, IDs or workspace-relative paths. Use each class in `affectedTests` with `--filter-class`, starting with the closest. Check `affectedEndpoints` for routes to exercise and `affectedDocs` for documents to review. The default JSON response fits in 2 KB. If `truncated` is true, narrow the inputs or set `limit` to request up to 256 results per category.

Other queries omit tests by default. Use `includeTests` for test callers. A missing edge does not prove the absence of a dependency. Project selection, generated code and dynamic routing can limit the graph.
