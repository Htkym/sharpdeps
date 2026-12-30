# SharpDeps 2.3 CLI and MCP

[日本語](mcp.ja.md) · [Upgrade to 2.3](#upgrade-to-sharpdeps-23) · [Without Skills over MCP](#use-sharpdeps-without-skills-over-mcp) · [Tool arguments](#query-tools)

## Create a saved index

Install the tool with the .NET 11 SDK. Restore your solution with its target SDK for full semantic analysis. Replace `Shop.slnx` with your solution or project. Use `--trusted` only for projects you trust. Sync can run build targets and source generators.

C# and Razor indexing loads Roslyn from `dotnet-format` in the .NET 11 SDK. Keep that SDK available to the same `dotnet` host even if the solution pins another SDK. The tool supports x64 and Arm64 on Windows, Linux (including musl), and macOS.

Install `SharpDeps` by name. The SDK selects the runtime package. On Windows x64 and Linux x64 with glibc, the release includes a native launcher for MCP discovery and standalone Markdown updates. Linux x64 with musl and the other supported platforms use the managed CLI. The VS Code extension bundles the portable CLI. All use the same index format.

For an offline feed, copy the five NuGet packages for the same version into one directory. Include `SharpDeps`, `SharpDeps.win-x64`, `SharpDeps.linux-x64`, `SharpDeps.linux-musl-x64` and `SharpDeps.any`. Add `--source <directory>` to the install command.

```sh
dotnet tool install --global SharpDeps --version 2.3.0
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps locate OrderStore Save
sharpdeps inspect IOrderStore
sharpdeps relations OrderStore --to SharedLog
sharpdeps sync --check
```

Use `inspect` to see implementations, registrations and callers together. If a name is ambiguous, use a quoted ID from `locate`, such as `sharpdeps read "#42" --trusted`. Reuse an ID only within the same index epoch.

### Connect the MCP server

Replace `/path/to/workspace` with the absolute directory used as `--root` during sync. On Windows, a JSON path such as `"D:/src/Shop"` works.

For [Codex](https://developers.openai.com/codex/mcp/), run `codex mcp add sharpdeps -- sharpdeps mcp --root "/path/to/workspace"` once. For clients that use `mcpServers`, add this stdio entry instead.

```json
{"mcpServers":{"sharpdeps":{"command":"sharpdeps","args":["mcp","--root","/path/to/workspace"]}}}
```

You can also select `SharpDeps` in the NuGet MCP server catalog and enter the absolute path to your indexed workspace. To start the server without a global install, use `dnx SharpDeps@2.3.0 --yes -- mcp --root "/path/to/workspace"`.

Clients that support [Skills over MCP](https://modelcontextprotocol.io/extensions/skills/overview) can load `sharpdeps-query` directly from the server. With the configuration above, try `/sharpdeps:sharpdeps-query Trace implementations and callers of IDraftService` in Claude Code.

`skills/list` and `skills/get` return the description and each file’s URI, byte count and SHA-256 digest. Use `resources/read` to fetch `skill://sharpdeps-query/SKILL.md` or the English and Japanese references. The server only serves bundled files. Loading the skill requires no index or `--trusted` flag.

Use `locate` for a concept or route. Ask `inspect` about an interface to see its `impl_bridge`. Pass `{"symbol":"OrderStore","to":"SharedLog"}` to `relations` for a shortest path.

For method results, `results[].callerEvidence` shows the saved code graph's `codeCoverage` separately from Markdown coverage. In `inspect` and ordinary `relations`, `directCallers` counts distinct calling members. `interfaceCallers` counts members calling an interface method this method implements. Runtime dispatch may select another implementation. The two sets can overlap. These counts describe incoming calls regardless of traversal direction. `locate` skips the graph traversal and leaves these counts unset.

`dynamicNameMatches` and `unresolvedNameMatches` count invocation sites by method name alone. Check up to three locations in `examples`. Overloads and unrelated receivers can share the name. These sites add no call edges. Test callers are excluded unless you set `includeTests`. Treat missing counts or `unknown` coverage as unavailable evidence. Refresh stale lines before citing them. Zero indexed callers alone cannot prove a method is unused.

| Server arguments | What the server can do |
| --- | --- |
| `mcp` | Discover tools and bundled skills, query a saved index and check freshness. |
| `mcp --trusted` | Also read source and refresh Markdown. When the default target matches the saved settings, the server can own the index and automatically run MSBuild and generators after saves. |
| `mcp --trusted --allow-mutations` | Also accept explicit `sync` requests to create, refresh or fully rebuild the index. |

In a trusted workspace with a matching index, the server prepares the graph and tries to acquire the writer lease in parallel. An existing watcher keeps ownership. When this server takes the lease, clients can read the saved graph as soon as the local endpoint is listening and the graph is ready. Updates wait for the watcher to finish registering directories.

The server keeps compiler and graph data in process. A second client can ask the active watcher to refresh documents. Only trust a workspace after reviewing its build logic. Clients can select tools from their descriptions without loading a skill or server instructions.

On Windows x64 and glibc-based Linux x64, the native launcher answers `initialize` and the first `tools/list` before loading the managed host. With a trusted local index, it can also answer sequential `relations(mode:"impact")` calls during startup. It checks the workspace identity and reads the same saved graph as the managed host. Concurrent calls, Git diffs, shared worktree indexes and writes go through the managed host.

### What stays in memory

A trusted owner prepares project headers and validated assembly references in the background. MCP enables file notifications immediately. If queries are arriving, the initial scan and compiler preparation wait for a 75 ms gap, for at most one second. A save or explicit sync starts this work immediately. The first C# update or diagnostic request creates the project compilation it needs. After 120 idle seconds the owner drops cached compilations and syntax trees. It keeps reusable headers and assembly metadata for the next edit. An update in progress postpones the trim.

After preparing headers and references, SharpDeps waits for 500 ms of inactivity before asking the OS to reclaim cold pages. If an edit starts a compilation, the timer switches to the 120-second idle interval. Each callback checks the current deadline. On Linux it also requests page reclamation after 60 seconds of inactivity while retaining the compilation cache until 120 seconds. [Windows working set trimming](https://learn.microsoft.com/en-us/windows/win32/api/psapi/nf-psapi-emptyworkingset) and [Linux page reclamation](https://man7.org/linux/man-pages/man2/madvise.2.html) can lower resident memory. Linux may move pages to swap. The next query may have to read those pages back. A standalone `sync` exits after it finishes.

## Use SharpDeps without Skills over MCP

**MCP tools only.** Keep the stdio configuration above. Ask the assistant to call `inspect` with `{"queries":["IDraftService"]}`. Look for `impl_bridge` and the registration site. For direct callers, use `relations` with `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}`. Replace the example names with your own. The [six tools](#query-tools) work independently of skill loading.

**Local Agent Skills.** If your client loads skills from disk, install the same instructions locally.

1. Download `sharpdeps-query-2.3.0.zip` and `SHA256SUMS` from [SharpDeps v2.3.0](https://github.com/Htkym/sharpdeps/releases/tag/v2.3.0). Check the ZIP’s SHA-256 against its entry. You can also copy [the skill directory](https://github.com/Htkym/sharpdeps/tree/v2.3.0/skills/sharpdeps-query) from the matching source release.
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

## Check the environment and analysis coverage

Run `sharpdeps doctor --json` to check the .NET 11 SDK, Roslyn assemblies, the nearest `global.json`, Windows tar selection, index schema and owner. Review the suggested commands in `result.actions`.

If restore assets or the target SDK are missing, trusted sync can save a `Partial` index with `cli.fallbackSyntaxOnly`. It includes Markdown, C# declarations and explicit type references. Run `dotnet restore` and then `sharpdeps sync --trusted` to retry semantic analysis. Check `coverage` in the JSON reply. Unresolved code or Markdown references can still limit coverage.

In CI, run `sharpdeps sync --trusted --require-complete --json` to require complete C# analysis and intact Markdown section boundaries. This runs a full analysis with syntax-only fallback disabled. Incomplete C# analysis, invalid YAML or missing raw positions leave the previous generation intact.

The combined graph can still report `coverage: "Partial"` for heuristic mentions, pending link checks or footnotes without a Markdown definition. SharpDeps keeps those diagnostics. Run `sharpdeps check-docs --json` separately. A successful command can report findings. For a clean result, require `truncated: false` and a final `issues: 0` line in `text`.

Check `indexDiagnostic.category` for `RESTORE_REQUIRED`, `COMPILE_ERRORS`, `REFERENCE_RESOLUTION_FAILED` or `GRAPH_PROJECTION_INCOMPLETE`. Inspect `causes` for counts and examples. For an identity collision, compare the locations in `declarationSites`.

The index records a scalar property read in `cli.provenAnonymousDataReads` only when SharpDeps can prove the anonymous type, the property type and the restricted use of a local `List<object>`. Aliasing and mixed shapes prevent this proof. Unbound `dynamic` calls remain unresolved.

### Find gaps in a fresh index

`fresh` means the saved inputs match the workspace. `Partial` means some relationships or document facts remain uncertain. Both can be true.

For details, repeat your trusted CLI sync with the original target and add `--full --json`. A no-op skips extraction. Inspect `indexDiagnostic.reason` and `indexDiagnostic.causes`. Each count covers the selected scope. The project, target framework and 1-based source location identify one example when available. File names omit directories.

| Reason | What to check |
| --- | --- |
| `restore-required` | Restore the selected target. |
| `project-load-failed` or `project-references-unresolved` | Check the SDK, project references and target frameworks. |
| `generator-errors` or `compilation-errors` | Compare the diagnostic ID with the same build configuration. Generator diagnostics depend on the loader. |
| `graph-incomplete` | Verify missing edges at the reported site. One `receiver.Run()` on a dynamic receiver can count twice, for member access and invocation. |
| `markdown-incomplete` | Run `sharpdeps check-docs`. A bracketed range like `[7.25–7.65]` needs a matching definition to become a shortcut link. |

A failed strict sync describes the attempted analysis. Queries still use the last published snapshot. After a normal shutdown, `doctor` ignores the retired coordinator record. If the C# catalog is complete, `doctor` skips the `--require-complete` suggestion for partial Markdown coverage.

## Upgrade to SharpDeps 2.3

Update the CLI and extension together. Stop older watchers and MCP processes for the workspace before switching. SharpDeps 2.0 through 2.3 use SQLite schema 6.

For `INDEX_SCHEMA_UPGRADE_REQUIRED`, run `sharpdeps sync --trusted --upgrade`. SharpDeps moves the old database and any WAL and SHM files to `.sharpdeps/archive/schema-<version>-<UTC>/` under the writer lock. It then builds the new index. To use a different index path, follow the example below.

For a schema 6 index created by 2.0, 2.1 or 2.2, run `sharpdeps sync --trusted --full` once with the original target and settings. This refreshes saved API contracts, interceptor edges and Syntamark 4.1.0 facts. A freshness check alone cannot add this evidence.

Run `sharpdeps check-docs` after the rebuild. Heading links are case-sensitive. For a heading such as `# Setup`, `[start](#setup)` resolves and `[start](#Setup)` is reported as broken. The stored heading ID includes any suffix needed to distinguish duplicate headings. Percent-encoded Japanese fragments are supported.

```sh
dotnet tool update --global SharpDeps --version 2.3.0
dotnet restore Shop.slnx
sharpdeps sync --trusted --full --target Shop.slnx --index .sharpdeps/v6.sqlite
sharpdeps sync --check --index .sharpdeps/v6.sqlite
sharpdeps mcp --index .sharpdeps/v6.sqlite
```

Use the same `--index` for each subsequent command or client. To share the default index with VS Code while keeping the old checkout intact, start in another checkout and omit `--index`. If you used the split 0.x tools, check `dotnet tool list --global` for an existing `sharpdeps` command before installing `SharpDeps`.

| Previous entry point | Replacement |
| --- | --- |
| `status`, `sync --check-only` | `sync --check` |
| `index`, `update` | `sync --trusted`, optionally `--full` |
| `sharpdeps-mcp` | `sharpdeps mcp` |
| `lookup`, `find-symbols`, `read-symbols` | `locate`, `inspect`, `read` |
| `install`, `agent-export` and their removal commands | Configure MCP directly or install the static skill. Manage old local entries in the client that owns them. |

The coordinator status command and the internal prompt and mutation helpers are retired. Use `doctor` for runtime information.

## Keep the index current

Repeat `sync --trusted` with the original target and settings. `sync --check --json` reads tracked files and compares their contents with the saved hashes without building or writing to the index. It detects edits even when the size and modification time stay the same.

Use `watch --trusted --target Shop.slnx` for a dedicated owner, especially when SharpDeps cannot infer the target or you need a specific configuration. A running owner handles CLI sync requests through local IPC. An explicit `--timeout-seconds 0` requires exclusive access.

A sync can return `noop`, `markdown-delta`, `tier1a-local` for a local edit, `tier1b-cascade` when dependent projects need work, or `tier2-full` after a build input changes or a cache becomes unusable. The `files` count covers tracked workspace inputs. External assembly references belong to projects. [Reproduce the measurements](https://github.com/Htkym/sharpdeps/tree/main/comparison/v2)

### Linked Git worktrees

A worktree without a local index reads the main checkout’s default index. Run `sharpdeps sync --trusted` in the worktree to create `.sharpdeps/overlay.sqlite`. It masks removed or replaced files and stores changed symbols and edges. The main database stays read-only. Sync again if the main snapshot changes and you see `WORKTREE_BASE_CHANGED`. Use an absolute directory for `--root` in a nested solution.

To run `watch`, `sync --upgrade` or `sync --require-complete` in a linked worktree, use an independent local index. For example, run `sharpdeps sync --trusted --local-index --require-complete` for a full CI check. To upgrade the shared index, run the upgrade in the main checkout.

For `worktree-overlay`, `nodes` and `edges` count the searchable symbols and grouped relations in the merged view. A local sync counts all analysis nodes and individual edges, including evidence that maps to the same relation. Compare `files` across modes to track changes to workspace inputs.

## Query tools

| MCP tool | Example arguments | Result |
| --- | --- | --- |
| `locate` | `{"queries":["OrderStore","保存"]}` | Ranked names, routes and Markdown sections |
| `inspect` | `{"queries":["IOrderStore"]}` | Declarations, callers, implementations and linked docs for up to eight symbols |
| `inspect` | `{"queries":["OrderStore.Save"],"includeDiagnostics":true}` | Diagnostics and call changes for a saved C# edit in a trusted workspace |
| `relations` | `{"symbol":"OrderStore","direction":"incoming","edgeKinds":["calls"]}` | Named edges, counts and locations |
| `relations` | `{"mode":"impact","symbols":["OrderStore.Save","src/Orders.cs"]}` | Test classes, routes and Markdown files affected by a change |
| `relations` | `{"mode":"impact","gitDiff":"HEAD"}` | Impact of changes since a Git revision in a trusted workspace |
| `read` | `{"targets":["#42"],"startLine":6,"endLine":12}` | Verified source lines in a trusted workspace |
| `check_docs` | `{"pathPrefix":"docs/"}` | Broken links and unresolved explicit symbol references |
| `check_docs` | `{"checks":["cycles","di","routes"]}` | Dependency cycles, service registration issues and gaps in documentation |
| `sync` | `{"checkOnly":true}` | Index epoch, freshness and database size |

For an interface, `inspect` shows up to four implementations in `impl_bridge` and reports how many more it found. Use `relations` with `edgeKinds:["implements"]` to list them. Other filters include `binds_options`, `calls_js`, `serializes_polymorphic` and `persists_entity`.

### Get change evidence in one request

See [Review a change](changes.md) for setup and output fields. These queries require a trusted index. Register trusted consumers at startup with `sharpdeps mcp --trusted --repo app=/work/App`. Pass comma-separated aliases in `repos`. Only the CLI can register paths and save snapshots.

| Tool | Arguments | Result |
| --- | --- | --- |
| `relations` | `{"mode":"context_pack","symbol":"IDraftService","maxChars":8000}` | Source excerpts, implementations, registrations, docs and gaps |
| `relations` | `{"mode":"change_impact","symbol":"Reader.Read","tfm":"net11.0","repos":"app"}` | Uses in one framework |
| `relations` | `{"mode":"diff","from":"before","to":"after"}` | Changes between two labels saved by the CLI |
| `relations` | `{"mode":"diff","tfm":"net10.0..net11.0"}` | Framework differences in one index |
| `relations` | `{"mode":"diff","package":"MyLibrary","candidate":"artifacts/MyLibrary.nupkg"}` | Changes from the resolved assembly to a candidate and matching uses |
| `check_docs` | `{"policy":"rules.json"}` | Example diagnostics and dependency violations |

If `locate` returns several matches, pass the selected local ID to `relations`, for example `{"mode":"context_pack","symbol":"#27"}`. Look up the ID again when the index generation changes.

For `context_pack` or `change_impact`, use `edgeKinds` to filter relations alongside declarations and changes. These modes select the traversal automatically. Use `depth` only for `neighbors`. The `edgeKind` field identifies the relation behind an item. Examples include `calls` for tests, `mentions_symbol` for documentation, `maps_route` for handlers and `uses_hub_context` for SignalR hub declarations.

Roslyn resolves interceptor targets during sync. Use `"edgeKinds":["intercepted_by"]` with `neighbors`, `change_impact` or `context_pack` to query the saved call sites. Use the [CLI for Git history and runtime observations](changes.md#add-history-or-runtime-observations). MCP `relations` rejects `history`, `scope` and `trace`.

For a Markdown heading, a `context_pack` item with `kind: "documents_symbol"` shows the linked declaration. When the result is fresh and contains the source you need, cite the repository-relative path and line in `evidenceSpan`. Use `read` for missing lines.

In an MCP `context_pack` response, `items[i].evidenceSpan` can refer to earlier items on the same page. If `fileIndex` is present, use `items[fileIndex].evidenceSpan.filePath`. For `keyIndex`, use `items[keyIndex].evidenceSpan.canonicalKey`. Both indexes start at zero and may refer to different items. The CLI keeps `filePath` and `canonicalKey` in each span.

Set `limit` to cap items per page. To continue `context_pack` or `change_impact`, pass `completeness.nextOffset` as `offset`. Restart the query if the generation changes. Use `policy` alone. Policy responses with `exitCode` 4 set `isError`.

### Diagnose a C# edit before syncing

Save the file, then run `sharpdeps inspect OrderStore.Save --include-diagnostics --trusted`. Over MCP, set `includeDiagnostics` to `true` on a trusted server. The command reads one declaration from disk and leaves the index unchanged. It needs a saved project compilation recipe. An untrusted request returns `WORKSPACE_UNTRUSTED`.

Read `dirty_diagnostics` for up to 20 errors and warnings in the declaration. `+calls` and `-calls` compare outgoing workspace calls with the saved graph. After loading the compilation, SharpDeps allows 500 ms for diagnostics and the call comparison. `QUERY_TIMEOUT` indicates that the evaluation exceeded this limit. A clean result applies to the selected declaration, so sync before relying on callers or project-wide results.

If an `inspect` response would exceed `maxChars`, SharpDeps shortens related member names to `Type.Member` where possible. Each link keeps its symbol ID and source location. The main declaration keeps its full name. If the response still exceeds the limit, use `read` or `relations` with the symbol ID.

Check `[stale-lines]` before citing a saved location. In trusted workspaces, `read` and `inspect` can locate an edited C# or Razor declaration. The `dirty-remapped` header means the source lines are current but callers still reflect the saved index. If the declaration is ambiguous or missing, sync before citing it.

### Follow Markdown links

Use `sharpdeps relations "#42" --edge-kind links_doc` or pass `{"symbol":"#42","edgeKinds":["links_doc"]}` to MCP `relations`. Replace `#42` with a section ID from `locate`. A link points to a document, or to a section when the URL includes a matching fragment. `inspect` and shortest paths (`--to`) include these links. Impact queries skip them, so a table of contents cannot spread a code change across every note.

Write `OrderStore.SaveAsync` in an inline code span to suggest a match. To check the name, declare it in YAML as `sharpdeps: { symbols: [OrderStore.SaveAsync] }`. A short name can match nested or generic types. Use the full name or a documentation ID to distinguish candidates.

### Check architecture and documentation

Run `sharpdeps check` for all four checks. The CLI command `sharpdeps check-docs` and the MCP tool `check_docs` default to `docs` only. To check cycles and service lifetimes together, run `sharpdeps check --checks cycles,di` or pass `{"checks":["cycles","di"]}` to `check_docs`.

| Check | What to review |
| --- | --- |
| `docs` | `broken_link` and `unresolved_symbol` show the Markdown location and target. |
| `cycles` | `cycle_project` and `cycle_namespace` show a dependency loop. The suggested cut has the fewest references within the component. |
| `di` | `di_captive_dependency` flags singleton or hosted services that directly capture a scoped service. `di_unregistered_interface` flags an injected interface with no indexed registration. |
| `routes` | `unlinked_route` and `unlinked_options` identify routes and bound options types with no indexed Markdown reference. |

An `index.md` file with a nonempty string such as `okf_version: "0.3"` in its YAML front matter defines an OKF bundle root. Within that bundle, `/wiki/orders.md#save` starts at the nearest root. Outside bundles, SharpDeps skips site-root links. It never fetches remote URLs.

By default, `check-docs` skips `raw/` and `archive/` directly under each bundle root. To check source notes, use `sharpdeps check-docs --path-prefix knowledge/raw/` or MCP `{"pathPrefix":"knowledge/raw/"}`. To exclude other paths, repeat `--exclude-prefix` on `check-docs` or `check`, or pass `{"excludePrefixes":["drafts/","legacy/"]}` to `check_docs`. These workspace-relative prefixes filter documentation and route findings. Cycles and DI checks cover the workspace. The index still includes excluded files.

The DI check uses saved registration and injection sites. Verify runtime conditions and service keys before changing a lifetime. The report lists up to 100 findings and counts all matches.

### Select tests after an edit

Run `sharpdeps relations --impact --git-diff` to compare the working tree with `HEAD`, including untracked input files. For a branch comparison, pass `--git-diff main...HEAD`. In a trusted MCP session, use `gitDiff` in place of `symbol` or `symbols`. Review the matched declarations in `seeds` and the estimated `changeScope` (`local`, `cascade` or `docs-only`). The `hops` map gives the shortest distance to each result. Unmatched input files can also set `truncated`.

Run `sharpdeps relations --impact OrderStore.Save src/Orders.cs` or use the MCP example above. SharpDeps follows dependencies back up to eight hops from the named symbols, IDs or workspace-relative paths. Start with the closest class in `affectedTests`. Pass its fully qualified name to `--filter-class` if your test runner supports that option. Check `affectedEndpoints` for routes to exercise and `affectedDocs` for documents to review. The default JSON response fits in 2 KiB. SharpDeps reserves the first result in each nonempty category when it fits. It fills the remaining space in order of increasing hop count across categories. If `truncated` is true, narrow the inputs or set `limit` to request up to 256 results per category.

Other queries omit tests by default. Use `includeTests` for test callers. A missing edge does not prove the absence of a dependency. Project selection, generated code and dynamic routing can limit the graph.

## Verify a result before citing it

- **Only a feature name is known.** Start with `locate` and `{"queries":["保存"]}`. Follow the matching section to a declaration, then use `inspect` for implementations and registrations. Resolve ambiguity with a `#ID` from that epoch.
- **The editor and CLI disagree.** Compare roots, database paths, epochs and project selection. Check saved inputs with `sharpdeps sync --check --json`. Refresh the map after a sync. Use `sharpdeps doctor` to check the runtime environment.
- **A path crosses several layers.** Report the edge kinds and arrow directions. The seven hops from `LayoutEditor` to `DisplayHub` in the sample include injection and containment. A hop count cannot tell you how many calls ran.
- **A documentation link changed.** Run `sharpdeps check-docs` in the CLI or `check_docs` over MCP. Sync after editing and check again.
