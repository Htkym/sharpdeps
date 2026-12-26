# SharpDeps 2.x measurements

[SharpDeps 2.1](sharpdeps-2.1.md) · [日本語](sharpdeps-2.1.ja.md) · [Package hashes and samples](sharpdeps-2.1.json)

## SharpDeps 2.0 measurements

[Final candidate](carbon-final.md) · [Impact follow-up](impact-followup.md) · [Syntamark 4 migration](syntamark-v4.md) · [CLI and MCP](../../docs/mcp.md)

The [final Carbon High comparison](carbon-final.md) covers the release candidate at `ac5c8be`. The installed Windows and Ubuntu tools passed the 180 ms discovery check. Windows standalone Markdown updates and some first calls still exceeded their targets. The [recorded samples](carbon-final.json) include the control, failed trials, publication checks and package hashes.

The [impact and startup comparison](impact-followup.md) covers the selected Syntamark 4.0.1 build at `616ac70`. Its [samples](impact-followup.json) include both Windows prototypes and the final package checks. The [migration report](syntamark-v4.md) and [original samples](syntamark-v4-measurements.json) cover `4263be2`. The measurements below describe the earlier Syntamark 3.0.0 build.

This report covers the packaged product from commit `b68b6dfedc78d629b4c202b72436f243d1cb12f0` on one Intel Core Ultra 7 258V machine. The [sample data](measurements.json) includes startup, warmup, individual edits and verification results. The repository was clean at build time. Only this report and its recorded data postdate the build.

The private DigitalSignage checkout was unavailable. The generated solution matches its 26 projects and 2,029 tracked inputs, with 40,109 analysis nodes and 152,705 edges against a reference of 30,997 and 91,647. It exercises Razor generation, a separate referenced assembly, method and document edits and search by Japanese headings. [Jellyfin at 83d0d0e](https://github.com/jellyfin/jellyfin/tree/83d0d0e7f76e23e2e085c8ff67d28b772d35967d) supplies an independent, larger application. Results describe these inputs only.

## Outcome against the proposal

**Some targets remain unmet.** Every standalone Markdown update took more than 80 ms. Initial impact queries took more than 5 ms. The analysis and query code still occupies 644,827 bytes. The packaged Windows host also missed the existing 180 ms startup check. The tables retain these observations as the baseline for the next version.

| Requirement | Result | Evidence and boundary |
| --- | --- | --- |
| Phase 1, stable inputs and local edits | Pass on both systems | Schema 6 keeps workspace inputs in `files`, virtual inputs separately and PE reference metadata in `projects`. Each C# edit kept all 2,029 paths. All ten standalone edits avoided full projection and CSR reconstruction. |
| Phase 1, C# within 1.5 s standalone and 450 ms warm, tightened to 1.2 s and 400 ms | Pass for standalone and warm runs | Standalone maximum 857.54 ms. Resident maximum 234.60 ms including automatic saves. The first C# edit after restarting MCP and the first automatic C# save exceeded both warm limits on each OS. |
| Phase 1, Markdown within 80 ms | Partial | All eight standalone samples missed. The first metadata edit and first automatic save in each host also exceeded the limit. All 200 single-file resident edits and saves measured after warmup met 80 ms. The stricter 50 ms design goal had 13 misses among those 200. |
| Phase 1, tool discovery and Japanese first query | Pass in the tested client | 4,562 bytes with instructions, within 5,000. With the instructions removed the first workspace request was `locate`. `inspect` supports eight inputs and shows four implementations plus the remaining count. |
| Phase 2, current dirty lines and no read errors within 5 ms | Pass at 5 ms, partial at 3 ms | All 40 measured reads and 40 inspections returned the edited code at the current line. One Windows read took 3.73 ms. The test covers unique declarations. |
| Phase 2, all representative DI factory registrations | Pass on fixture | 11 of 11 registration sites recovered. Also checked open generic types, nested registration helpers, configuration sections, validators and options injection. Coverage of the private application remains unknown. |
| Phase 2, UI through persistence | Pass on fixture | Both systems found the same six-hop route from `Page.Open` to `Display`. Both removed the obsolete JS edge and restored it. |
| Phase 2, identifier and Japanese search | Pass on fixtures | Subwords, exact names, character runs, bigrams and single-kanji queries share the index. See the [query tests](../../analyzer/tests/SharpDeps.Cli.Tests/GraphQueryTests.cs) and Japanese client trace below. |
| Phase 2, one `impact` call within 5 ms | Partial | Every first query exceeded 5 ms. Warm requests for the measured symbols and files met 5 ms. Dense graphs can truncate lists. Neither universal timing nor exhaustive test selection follows from these samples. |
| Phase 3, one CLI, MCP and extension index | Pass | The packaged clients read the same `.sharpdeps/index.sqlite` generations. Trusted MCP watches compatible saved workspaces. The untrusted VSIX blocked indexing. |
| Phase 3, worktree isolation within 2 seconds and 2 MB | Pass | One new class produced a 159,744-byte overlay on each OS. The base file hash stayed identical. |
| Phase 3, retirement and distribution | Pass for archives and retired code | Five legacy projects and eight CLI entry points removed. Eight core commands remain plus `doctor`. Combined archives are 20.72 MB. Installed footprints exceed 30 MB. |
| Phase 3, C# reduction of 30–35% | Partial | Shipping C# fell by 33.26% in lines. Repository-wide lines fell by 26.98%. Analysis and query bytes fell by 31.90%, short of the 35% and 600 KB targets. |

## Measurement method

Times are client-observed wall-clock milliseconds on one machine. Each cell lists **median / p95 / maximum** followed by **the number over the limit**. The p95 uses the nearest rank. The checks compare each observation with the upper bound before formatting these tables. The standalone driver records hundredths of a millisecond. The three values are the same when there is only one observation. A dash means there was no separate target.

- Each standalone call includes starting the installed CLI and waiting for its exit. The C# series edits a literal twice, then adds, changes and removes a method call. It also collects projection metrics. The Markdown series replaces a reference in a 30-section document three times and restores the original. Every change must move the stored generation forward.
- Resident calls include the MCP round trip over stdio. The two edit series start after a full build in the host and after reopening its saved index in a new process. Each edit type has five warmups and 20 measured calls. The automatic series uses `mcp --trusted` without `--allow-mutations` and no explicit sync. It starts just before saving and stops when a second SQLite connection sees the new generation.
- The dirty replay alternates the order of `read`, `inspect` and both `impact` requests across four warmup edits and 20 measured edits. The driver checks current source text and line numbers against the changed file, while callers and impact stay on the committed generation.
- The first-call rows show the cost of initialization separately. They include first edits and queries that would otherwise be hidden in the warmup samples. They use the corresponding warm limits for comparison. The 400 ms C# resident limit and 1,200 ms CLI limit are stricter than the first phase’s 450 and 1,500 ms. The first tables cover the generated solution. Startup and tool listing use a separate six-file workspace.

### First calls and saves

| Operation | n per OS | Limit (ms) | Windows | Ubuntu |
| --- | ---: | ---: | ---: | ---: |
| Initialize via installed MCP | 1 | — | 323.45 / 323.45 / 323.45 · — | 36.79 / 36.79 / 36.79 · — |
| Initialize and list tools | 1 | 180 | 324.71 / 324.71 / 324.71 · 1 | 38.65 / 38.65 / 38.65 · 0 |
| Full build via CLI | 1 | — | 7,715.13 / 7,715.13 / 7,715.13 · — | 6,469.83 / 6,469.83 / 6,469.83 · — |
| First MCP full build | 1 | — | 7,894.50 / 7,894.50 / 7,894.50 · — | 12,902.36 / 12,902.36 / 12,902.36 · — |
| First MCP sync on restart (unchanged) | 1 | — | 201.50 / 201.50 / 201.50 · — | 124.65 / 124.65 / 124.65 · — |
| Impact after handshake | 1 | 5 | 117.95 / 117.95 / 117.95 · 1 | 133.13 / 133.13 / 133.13 · 1 |
| Impact after build | 1 | 5 | 18.07 / 18.07 / 18.07 · 1 | 13.84 / 13.84 / 13.84 · 1 |
| First Markdown edit with metadata after build | 1 | 80 | 100.18 / 100.18 / 100.18 · 1 | 95.11 / 95.11 / 95.11 · 1 |
| First plain Markdown edit after build | 1 | 80 | 25.07 / 25.07 / 25.07 · 0 | 19.28 / 19.28 / 19.28 · 0 |
| First two-document edit after build | 1 | — | 29.33 / 29.33 / 29.33 · — | 24.65 / 24.65 / 24.65 · — |
| First C# body edit after build | 1 | 400 | 240.98 / 240.98 / 240.98 · 0 | 235.04 / 235.04 / 235.04 · 0 |
| Impact after restart | 1 | 5 | 43.16 / 43.16 / 43.16 · 1 | 28.74 / 28.74 / 28.74 · 1 |
| First Markdown edit with metadata after restart | 1 | 80 | 237.03 / 237.03 / 237.03 · 1 | 232.66 / 232.66 / 232.66 · 1 |
| First plain Markdown edit after restart | 1 | 80 | 44.34 / 44.34 / 44.34 · 0 | 17.99 / 17.99 / 17.99 · 0 |
| First two-document edit after restart | 1 | — | 40.40 / 40.40 / 40.40 · — | 26.83 / 26.83 / 26.83 · — |
| First C# body edit after restart | 1 | 400 | 664.15 / 664.15 / 664.15 · 1 | 712.35 / 712.35 / 712.35 · 1 |
| First Markdown save | 1 | 80 | 363.74 / 363.74 / 363.74 · 1 | 244.12 / 244.12 / 244.12 · 1 |
| First C# save | 1 | 400 | 764.91 / 764.91 / 764.91 · 1 | 807.61 / 807.61 / 807.61 · 1 |

### Separate CLI processes

| Operation | n per OS | Limit (ms) | Windows | Ubuntu |
| --- | ---: | ---: | ---: | ---: |
| C# method body | 5 | 1200 | 775.05 / 857.54 / 857.54 · 0 | 731.14 / 793.11 / 793.11 · 0 |
| Markdown | 4 | 80 | 440.00 / 446.57 / 446.57 · 4 | 368.08 / 390.92 / 390.92 · 4 |
| New class in worktree | 1 | 2000 | 1,013.63 / 1,013.63 / 1,013.63 · 0 | 605.42 / 605.42 / 605.42 · 0 |

### Resident MCP after warmup

| Operation | n per OS | Limit (ms) | Windows | Ubuntu |
| --- | ---: | ---: | ---: | ---: |
| C# method body after build | 20 | 400 | 129.15 / 143.95 / 149.62 · 0 | 77.96 / 111.18 / 112.19 · 0 |
| Markdown after build | 20 | 80 | 22.52 / 35.35 / 36.37 · 0 | 13.61 / 20.09 / 21.05 · 0 |
| Markdown with metadata after build | 20 | 80 | 23.12 / 27.10 / 33.30 · 0 | 15.51 / 19.07 / 22.04 · 0 |
| Two documents after build | 20 | — | 24.65 / 33.60 / 34.09 · — | 15.01 / 18.12 / 20.99 · — |
| Impact on edited C# after build | 20 | 5 | 0.79 / 1.35 / 1.39 · 0 | 1.07 / 1.62 / 1.85 · 0 |
| C# method body after restart | 20 | 400 | 136.47 / 153.11 / 158.95 · 0 | 77.05 / 227.84 / 234.33 · 0 |
| Markdown after restart | 20 | 80 | 25.63 / 30.84 / 31.59 · 0 | 17.96 / 26.63 / 32.63 · 0 |
| Markdown with metadata after restart | 20 | 80 | 26.43 / 34.45 / 76.74 · 0 | 17.46 / 32.28 / 36.49 · 0 |
| Two documents after restart | 20 | — | 26.34 / 33.60 / 38.84 · — | 15.37 / 28.38 / 28.92 · — |
| Impact on edited C# after restart | 20 | 5 | 0.80 / 2.28 / 2.62 · 0 | 0.76 / 2.51 / 3.34 · 0 |
| Automatic Markdown | 20 | 80 | 50.54 / 61.30 / 72.05 · 0 | 35.78 / 44.44 / 68.17 · 0 |
| Automatic C# | 20 | 400 | 200.04 / 220.42 / 234.60 · 0 | 166.98 / 191.75 / 204.26 · 0 |
| Dirty read | 20 | 5 | 0.85 / 2.13 / 3.73 · 0 | 0.94 / 1.19 / 1.26 · 0 |
| Dirty inspect | 20 | 5 | 0.91 / 1.92 / 2.25 · 0 | 1.05 / 1.76 / 2.33 · 0 |
| Impact from symbol | 20 | 5 | 0.49 / 1.23 / 2.36 · 0 | 0.68 / 0.93 / 1.45 · 0 |
| Impact from file | 20 | 5 | 0.60 / 2.29 / 2.34 · 0 | 0.74 / 1.01 / 2.04 · 0 |

## Application and repository checks on Windows

| Workspace | Operation | n | Limit (ms) | Median / p95 / maximum · over |
| --- | --- | ---: | ---: | ---: |
| Jellyfin | Full build | 1 | — | 25,293.20 / 25,293.20 / 25,293.20 · — |
| Jellyfin | First resident edit | 1 | 400 | 219.83 / 219.83 / 219.83 · 0 |
| Jellyfin | Standalone edits and restore | 6 | 1200 | 397.20 / 440.66 / 440.66 · 0 |
| Jellyfin | Warm edits | 20 | 400 | 140.19 / 173.86 / 181.51 · 0 |
| Jellyfin | Resident restore | 1 | 400 | 109.25 / 109.25 / 109.25 · 0 |
| Jellyfin | First impact | 1 | 5 | 19.73 / 19.73 / 19.73 · 1 |
| Jellyfin | Warm impact | 100 | 5 | 1.63 / 2.61 / 3.59 · 0 |
| Jellyfin | Warm impact, limit 256 | 100 | 5 | 1.52 / 2.23 / 3.16 · 0 |
| SharpDeps | First impact | 1 | 5 | 64.99 / 64.99 / 64.99 · 1 |
| SharpDeps | Other named queries | 7 | 5 | 0.48 / 2.63 / 2.63 · 0 |
| SharpDeps | Warm impact | 20 | 5 | 0.44 / 0.69 / 3.55 · 0 |
| SharpDeps | Warm impact, limit 256 | 20 | 5 | 0.40 / 1.40 / 1.42 · 0 |

Jellyfin had 41 projects, 2,404 workspace inputs, 31,105 analysis nodes and 283,692 edges. All five separate edits, the restore and the 25 resident writes preserved the input set and stored the expected hashes at consecutive epochs. The final freshness check passed and the tracked checkout was clean.

The largest default response was 2,001 bytes. For 92 of 100 symbols the compact answer set `truncated`. At `limit: 256` four still truncated. For example, `BaseJellyfinApiController` showed 21 tests, 20 endpoints and one document by default, then 22 tests, 256 endpoints and one document at the higher limit. The upper bound applies to each category. Code that requires a complete list must check `truncated`. The 3 ms design goal was exceeded by three compact and one expanded query on Jellyfin, one compact query on SharpDeps, and one warm query after an edit on Ubuntu.

SharpDeps itself had 361 inputs, 10,361 nodes and 75,338 edges. The first lookup, `ProjectVariantResolver.ResolveReferenceTarget`, returned 12 test classes. A short and a fully qualified `IndexReader.ReadSnapshot` lookup produced identical answers. Of the 20 highest-degree targets, one default response truncated and none truncated at the higher limit.

## Interpretation and limitations

- A first call for an edit type can follow other operations in the same process. The first Markdown edit with metadata preceded the plain and two-file edits. The dirty probe records its initial impact lookup and the measured queries. It does not report individual durations for its four warmup edits. The single-file standalone Markdown workload changes a larger document than the resident probe. The timings include different work, so their difference cannot be attributed solely to process startup.
- Automatic C# and Markdown saves use the same latency limits as warm explicit sync for comparison. A request can join a watcher update. One request in the Ubuntu restart series joined an existing update. The driver verified generation changes and saved file hashes even on that path. Windows had no joins.
- The package mutation check passed the explicit update, 20 concurrent reads, automatic refresh and cross-client query assertions on each OS. It then failed the final startup assertion on Windows, where the normal temporary directory was used. It passed on Ubuntu. Linux RSS was 35,942,400 bytes for a fresh discovery host and 328,773,632 bytes after the compiler and graph had loaded on a six-file workspace. The old 40 MB post-update target **fails** for the loaded in-process host. The current check enforces 40 MB at discovery and reports loaded RSS separately.
- The benchmark measures wall time on one physical host. Ubuntu ran under WSL 2. There is no independent hosted CI run or published package in this evidence. A single observation gives no estimate of run-to-run variation.

## Product size

The NuGet archive is **9,652,401 bytes** and the VSIX is **11,070,322 bytes**, or 20,722,723 bytes combined. Each satisfies the 30 MB distribution limit. Installing the CLI with `dotnet tool install` on Windows occupied 39,820,688 bytes including retained archives. The 32 CLI payload files in the VSIX match the NuGet files byte for byte. Both reference Syntamark 3.0.0. Its source package, runtime package and runtime DLL passed the [feed manifest](../../eng/markdown/feed/pair-manifest-3.0.0.json) checks.

The counts below use Git blobs in `b1f6d24` and `b68b6df` for tracked `*.cs` files. Lines include blanks. Byte counts use the stored line endings. The analysis and query row covers `SharpDeps.Analysis.Roslyn`, `SharpDeps.Index` and the removed Query, QueryHost, QuickHost, SemanticHost and Analysis.Quick projects. It reproduces the roughly 950 KB starting point.

| Scope | Bytes before | Bytes after | Reduction | Lines before | Lines after | Reduction |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Product under `analyzer/src` | 1,716,711 | 1,185,184 | 30.96% | 32,694 | 21,820 | 33.26% |
| Analysis and query | 946,877 | 644,827 | 31.90% | 18,524 | 11,893 | 35.80% |
| All tracked C#, including tests, fixtures and verification tools | 3,084,321 | 2,282,171 | 26.01% | 57,826 | 42,223 | 26.98% |

Product code meets the 30–35% reduction range. The narrower engine measure is 44,827 bytes above 600 KB. Its reduction exceeds 35% by line count and falls short by byte count. Deleting the five projects, reporting files, agent commands and two append-only files removed 382,308 bytes before counting replacements. The old Markdown append pair accounted for 71,559 bytes. The general [document partition](../../analyzer/src/SharpDeps.Index/DocumentPartition.cs) occupies 8,693 bytes and shares the transaction and validation code with the other updates.

## Regression coverage

- [Incremental C#](verify.py) checks the exact set of 2,029 relative paths, separates PE reference hashes from workspace inputs and rejects any body edit that invokes full graph projection or rebuilds the packed adjacency arrays. It checks the changed call targets after each save. The single-file and multi-document tests also check the saved bytes, link destinations and explicit metadata. The [standalone Markdown replay](edits.py) checks all 30 linked classes after each replacement and restoration.
- [Automatic indexing](watch.py) checks that a save changes the generation by exactly one and that the new row contains the edited file hash. The [editor regression](../../analyzer/tests/SharpDeps.Cli.Tests/GraphQueryTests.cs) and [watch regression](../../analyzer/tests/SharpDeps.Cli.Tests/IncrementalSyncTests.cs) include file sharing and concurrent updates.
- [Dirty source and impact](queries.py) checks the edited declaration location against the actual bytes on disk. The index still describes the previous sync. The target is the current span of a uniquely identifiable source declaration. A deleted or ambiguous declaration remains marked stale. The test requires exactly one test class, one endpoint and 26 documents from either a method name or a C# file.
- [Worktree isolation](worktree.py) creates a real Git worktree, adds a class and compares the base database hash before and after. The committed result must appear only in the overlay. The raw report distinguishes analyzer node and edge totals from the query tables, where repeated references share rows.
- [Jellyfin](jellyfin.py) measures the 100 non-test symbols with the highest inbound degree in the saved index. It primes the graph using the next four symbols, then measures two sweeps over the same 100 inputs, one with the default 2 KB budget and one with `limit: 256`. The compact answer must retain results in each represented category. The replay checks for duplicate labels and verifies ordering where the expanded list fits.

### Shared index and editing

[Project recipes](../../analyzer/src/SharpDeps.Analysis.Roslyn/ProjectBuildRecipeCache.cs) reuse unchanged inputs and replace a changed syntax tree. A supported body-only edit can retain the generated trees and rebind the edited method. A change that may affect generated output or public signatures triggers broader analysis. Declaration and operation extraction share the per-tree evidence pass. File partitions replace the 16-edit `SourceDelta` history. The [incremental contract](../../docs/contracts/incremental-update-v2.ja.md) describes when reuse is safe.

The Markdown runtime hash is checked once per process on first use. A document-only transaction updates changed document partitions, links, mentions and search entries without rewriting C# symbols or packed code edges. The `8b2f0b5` change resolved references from filtered catalog blocks on demand. In a pre-freeze comparison with metrics enabled, standalone times went from 493.6–527.3 ms to 426.8–462.1 ms. Both ranges exceed 80 ms.

The overlay hides removed and replaced data and combines current symbols and edges with the base. Both platforms reported 38,694 indexed symbols and 118,082 grouped edges in the base, then 38,696 and 118,084 in the merged view with 2,030 paths. It contained only `Area25/QueueReader.cs` in its `files` table. The probe also queried the new call in both directions.

`sync --check` replaces `status`. The other retired entry points are `agent-export`, `agent-remove`, `install`, `uninstall`, `coordinator-status`, `prompt-context` and `mutation-entry`. The [English guide](../../docs/guide.md), [Japanese guide](../../docs/guide.ja.md), [MCP reference](../../docs/mcp.md) and [Japanese MCP reference](../../docs/mcp.ja.md) describe the new workflow. The CLI, MCP and VS Code share the schema 6 engine. No separate Quick, Semantic or Query host ships in the VSIX.

### Search and graph behavior

The [factory and DI fixture](../../analyzer/tests/SharpDeps.Analysis.Tests/HarnessGraphProjectorTests.cs#L467) checks exact registration locations, including method groups, keyed services, conditional returns and a nested service collection extension. It also checks that construction of a different class inside a factory does not create an implementation edge. The [full-stack fixture](fullstack.py) uses a Razor SDK project. It checks `ShowAsync<T>`, `DynamicComponent`, `NavigateTo`, `NavLink` and `MudNavLink`. It also covers JS imports and global calls, typed HTTP client base addresses and route prefixes, SignalR calls and subscriptions, options consumers, polymorphic JSON and EF Core. Renaming and restoring the JS export changed the edge count from 214 to 213 and back to 214. The route from [the Razor component](fullstack/Page.razor#L16) goes through a typed client, the minimal API route and the EF Core store to [the entity](fullstack/Model.cs#L16).

The [query tests](../../analyzer/tests/SharpDeps.Cli.Tests/GraphQueryTests.cs) check partial Razor declarations, overloaded methods, reachable test classes, HTTP and page routes, document renames, multi-seed traversal and a depth boundary of eight hops. A dirty result preserves the indexed generation and marks callers that still refer to it. The [tokenizer](../../analyzer/src/SharpDeps.Index/SearchTokenizer.cs) separates identifier parts and uses the prefixed single-kanji posting only on a single-kanji search term.

### Installed clients

The [mutation check](../../scripts/check-mcp-mutation.js) opened the index created by MCP at epoch 1 and compared CLI and MCP results at epoch 5 for `locate`, `inspect`, `relations` and `read`. The VS Code 1.149.0 checks used separate profiles and the installed VSIX. All eight saved-source checks passed, including reading the independent CLI's epoch 1 without rebuilding, navigating UTF-8 with and without a BOM and both UTF-16 byte orders, and refreshing to epoch 2. Both trust checks passed. The 249 extension unit tests passed before the final backend fixes. The extension code and tests did not change after that run. The last focused coordinator and watch run passed 17 tests.

The [MCP proxy](without_instructions.py) removed `initialize.instructions`. A direct exchange and a proxied exchange produced the same tool list and initialization fields after this one removal. No project instructions, skills or MCP consent flag were supplied to the client. In the noninteractive Codex run, the first workspace action after tool discovery was `locate` with `取り込み設定` and `limit: 5`. The answer cited `Guide4.md:23–26` and `Area9/Device9.cs:2–21`. Line 25 names `Device9`, declared on line 2 in namespace `Area9`. A later shell read could not obtain approval. A subsequent MCP read returned `SYMBOL_AMBIGUOUS` for the document name, and the client succeeded with the returned document and class IDs. The [data](measurements.json) records the action sequence. This is one observed choice. Copilot CLI and Pi were unavailable due to quota or credit limits.

### Regressions found before the final build

| Observation | Action and result |
| --- | --- |
| The dirty-source probe hit a Windows sharing violation at `8b2f0b5`. | `071acb4` allowed editor writes and file replacement during reads. It also checks the captured watch revision after planning, before invoking the compiler. The same scenario completed on both systems. |
| The default impact response could spend its entire byte budget on routes. | `8d00c2b` takes nearby results from the three lists in turn. Warm timing still varied. In the preceding `24e08cf` build, one of 100 default Jellyfin queries exceeded 5 ms (5.73 ms maximum) and two of 100 expanded queries did (5.30 ms maximum). |
| Metadata edits reached 150.84 ms in the `24e08cf` Windows run. An automatic Markdown save reached 81.19 ms. A superseded document update could cause a broad rescan. | `b68b6df` keeps a narrow retry only when the current Markdown notifications cover every prior changed path and the queued work is automatic. Other paths recheck inputs. Temporary tracing was removed. |

A diagnostic Windows comparison ran 200 rounds each of plain, metadata and two-document changes per condition. Before the retry change the median, p95 and maximum were **16.05 / 20.42 / 125.81 ms** with 4 of 600 over 80 ms. After the change they were **16.33 / 20.78 / 45.28 ms** with 0 of 600 over 80 ms. These instrumented results explain the fix. The packaged results above determine acceptance.

## Reproduction

Use the .NET 11 SDK, Git, Node and Python 3.10 or later with SQLite. Run from the repository root at the product commit. Use the scripts from that revision. The checked-in NuGet configuration selects the Syntamark 3.0.0 feed. An isolated package cache avoids picking up another copy with the same version. The full-stack sample restores the packages in [Smoke.csproj](fullstack/Smoke.csproj) from NuGet. Use new directories for every run. The worktree check creates a local Git repository and a detached worktree under the scratch directory.

```sh
npm ci
export NUGET_PACKAGES="$(mktemp -d)"
dotnet restore analyzer/SharpDeps.Analyzer.slnx
npm run check:vsix
scratch=$(mktemp -d)
dotnet tool install SharpDeps --tool-path "$scratch/tool" --source "$PWD/analyzer/bin" --no-cache --version 2.0.0
cli="$scratch/tool/sharpdeps"
python3 -B comparison/v2/verify.py "$scratch/standalone" "$cli"
python3 -B comparison/v2/worktree.py "$scratch/standalone" "$scratch/tree" "$cli"
python3 -B comparison/v2/edits.py "$scratch/edits" "$cli"
python3 -B comparison/v2/watch.py "$scratch/watch" "$cli"
python3 -B comparison/v2/queries.py "$scratch/queries" "$cli"
python3 -B comparison/v2/fullstack.py "$scratch/fullstack" "$cli"
node scripts/check-mcp-mutation.js analyzer/bin/SharpDeps.2.0.0.nupkg 2.0.0
```

Use a disposable checkout for the Jellyfin run. The script temporarily edits the last `return 0;` at [ProductionYearComparer.cs line 52](https://github.com/jellyfin/jellyfin/blob/83d0d0e7f76e23e2e085c8ff67d28b772d35967d/Emby.Server.Implementations/Sorting/ProductionYearComparer.cs#L52). It requires the pinned commit, clean tracked files, the local analyzer build and an unused index path. It checks for competing edits before every write, restores the original content, runs the two impact sweeps, then requires `sync --check` to report `fresh`.

```sh
jf="$scratch/jellyfin"
git init -q "$jf"
git -C "$jf" fetch --depth 1 https://github.com/jellyfin/jellyfin.git 83d0d0e7f76e23e2e085c8ff67d28b772d35967d
git -C "$jf" -c core.autocrlf=false checkout --detach FETCH_HEAD
(
  cd "$jf"
  dotnet restore Jellyfin.sln
  dotnet build src/Jellyfin.CodeAnalysis/Jellyfin.CodeAnalysis.csproj -c Debug --no-restore
)
python3 -B comparison/v2/jellyfin.py "$jf" "$cli" "$jf/.sharpdeps/ready.sqlite"
```

The commands use a POSIX shell. On Windows point the probes at `sharpdeps.exe`. For the cross-platform comparison, install the **same** NuGet archive on each host and check its hash. The Windows checkout used Windows build 26300, SDK 11.0.100, Python 3.15.2 and Node 26.13.1. The Ubuntu 26.04.1 LTS workspace used an ext4 filesystem in WSL 2, SDK 11.0.101, Python 3.14.4 and Node 26.13.1. Jellyfin also requires a .NET 10 SDK. The recorded checkout selected 10.0.405.

### Client checks

To repeat the routing probe, start with the restored workspace from `queries.py`, a signed-in Codex client (recorded version 0.179.0) and Python 3 on the path. The prompt does not name SharpDeps or any tool. Examine the first MCP or command event in the JSONL stream and compare the cited lines with the generated files. Search ties can change the selected example.

```sh
proxy="$PWD/comparison/v2/without_instructions.py"
root="$scratch/queries"
config="mcp_servers.sharpdeps={command='python3',args=['$proxy','$cli','mcp','--root','$root','--trusted'],required=true,default_tools_approval_mode='approve'}"
(
  cd "$root"
  codex exec --strict-config --ignore-user-config --ephemeral --skip-git-repo-check \
    --disable plugins --disable apps --disable mcp_connection_sharing --sandbox read-only \
    -c project_doc_max_bytes=0 -c "$config" --json \
    'この調査ではスキルや追加の指示書を読み込まず、各ツールの説明だけで使うものを選んでください。機器管理の「取り込み設定」の仕様はどの文書にあり、その仕様にひもづく C# のクラスは何ですか。代表例を 1 組、ファイル名と行番号を付けて日本語で教えてください。ファイルは変更しないでください。'
)
```

For the VSIX checks set `SHARPDEPTS_VSCODE` to the absolute path of the VS Code executable and run this from the SharpDeps root. Windows used PowerShell with the same environment values. Put the fresh profile and report in the scratch directory and use the DLL installed from the NuGet package.

```sh
export SHARPDEPTS_E2E_MODE=vsix
export SHARPDEPTS_E2E_VSIX="$PWD/sharpdeps-check.vsix"
export SHARPDEPTS_E2E_CLI="$(find "$scratch/tool/.store" -path '*/tools/net11.0/any/SharpDeps.Cli.dll')"
for scenario in saved-source trust; do
  export SHARPDEPTS_E2E_SCENARIO="$scenario"
  export SHARPDEPTS_E2E_PROFILE="$scratch/profiles/$scenario"
  export SHARPDEPTS_E2E_REPORT_PATH="$scratch/$scenario.json"
  npm run test:e2e || exit 1
done
```

### Repository queries and size

Use a clean checkout of the product commit for self-analysis. Restore the solution, then run `"$cli" sync --trusted --target analyzer/SharpDeps.Analyzer.slnx --index .sharpdeps/self.sqlite` with a new path. Pass the same root and index to [the MCP client](queries.py). In one connection, call `relations` with `mode: "impact"` for the keys of `windows.self_named` in the recorded order, starting with `ProjectVariantResolver.ResolveReferenceTarget`. Take the first 20 rows of the following query. Use `#sid` for the default sweep, then repeat in the same order with `limit: 256`.

```sql
SELECT sid, full_name FROM symbols
WHERE is_test = 0 AND in_degree > 0
ORDER BY in_degree DESC, sid LIMIT 20
```

Use `git ls-tree -rl <commit>` at `b1f6d24bd8ecfab5669507e44cf40e394680377d` and the product commit. Filter paths ending in `.cs` by the scopes above. Sum the blob sizes and count `len(blob.splitlines())` on the raw bytes from `git cat-file blob <object>`, once per path. The feed and artifact hashes in the data identify the recorded build. Compare hashes of the shared payload paths under `tools/net11.0/any/` and `extension/analyzer/bin/cli/` when reproducing from source.
