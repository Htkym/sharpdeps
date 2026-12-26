# SharpDeps 2.0 with Syntamark 4

This migration run precedes the [final V2 comparison](carbon-final.md). Follow the [upgrade instructions](../../docs/mcp.md#upgrade-to-sharpdeps-21) for a saved index.

**The Markdown parser meets the migration targets. Several v2 performance targets remain unmet.** In a fresh CLI process on Windows, all 12 ordinary Markdown edits took more than 80 ms. In Ubuntu on WSL 2, all 12 finished within 50 ms. The first impact request on Windows, some high-degree searches and the Windows startup check also exceeded their limits.

This report covers product commit `4263be2141b9f14542fab14e4258832c05f2aa3b`. The [measurements](syntamark-v4-measurements.json) include raw samples, package hashes, failed limits and development comparisons. [The original v2 report](README.md) covers the control at `b68b6dfedc78d629b4c202b72436f243d1cb12f0`. Both tools have version 2.0.0. The table labels v3 and v4 refer to Syntamark. Their binaries, parsers and packaging differ. The paired results measure the entire upgrade.

DigitalSignage was unavailable. The [generated solution](verify.py) has 26 projects and 2,029 tracked inputs, matching the reported count. It has 40,109 graph nodes and 152,705 edges against the private application's reported 30,997 and 91,647. A pinned [Jellyfin checkout](https://github.com/jellyfin/jellyfin/tree/83d0d0e7f76e23e2e085c8ff67d28b772d35967d) supplies a second workload with 41 projects and 2,404 inputs. The 45 Japanese guides below form an independent Markdown corpus. None of these observations establishes performance on the private source.

## Results against the proposal

| Requirement | Outcome | Evidence |
| --- | --- | --- |
| One analysis per changed document | Pass on the measured corpus | 45 preparations for 45 documents. No syntax tree requests, automatic retries or resource diagnostics. Both allocation limits and the selective analysis median passed. |
| Stable inputs and incremental C# edits | Pass for correctness | All 2,029 paths survived every body edit. The project retained its reference length and SHA-256. Adding and removing a method call altered the expected graph edge. The instrumented run skipped both full projection and rebuilding the adjacency table. |
| C# in 1.2 s standalone, 400 ms warm | Partial | Windows missed 4 of 12 ordinary updates and one of 20 warm automatic saves. Ubuntu met both limits in those series. The less strict 1.5 s and 450 ms limits still had one miss each on Windows. Explicit warm sync passed on both systems. |
| One Markdown update in 80 ms | Partial | Ordinary standalone edits passed on Ubuntu only. On each system all 100 warm single-file updates and saves met 80 ms. Of those, 20 on Windows and none on Ubuntu exceeded the 50 ms design target. First saves and edits preserving timestamps have separate results. |
| Current lines in 1–3 ms, no errors at 5 ms | Partial at 3 ms, pass at 5 ms | Every measured dirty read and inspection returned the current text and line numbers. One Windows read took 3.23 ms. No operation in either series exceeded 5 ms. |
| DI factory detection and application paths | Pass on the fixtures | Recovered all 11 expected factory sites. Tests cover open generics, alternate return values, options, validators and nested registrations. The UI-to-entity path spans six hops. Both OS runs removed and restored one JS edge, giving 214, 213 and 214 edges. |
| One impact query within 5 ms | Partial | All ten first calls in newly launched Windows hosts missed. All ten Ubuntu calls met the limit. One warm Ubuntu file query and queries over high-degree symbols exceeded it. The compact response included the test, route and 26 documents in 470 bytes. |
| Worktree overlay in 2 s | Pass on both systems | A new class and its calls appeared in both directions. Each overlay took 159,744 bytes. The base SHA-256 stayed unchanged. The merged view had 2,030 inputs. |
| Shared schema 6 and trusted clients | Pass on the exercised paths | The CLI, MCP and installed VSIX opened the same index. A restricted workspace blocked evaluation and index creation. An actual Japanese client chose `locate` before any shell command or other workspace query. Tool discovery with instructions used 4,562 of 5,000 bytes. |
| One engine and eight core commands | Pass | `sync`, `watch`, `mcp`, `locate`, `inspect`, `relations`, `read` and `check-docs` use one SQLite graph. `doctor` remains available. `sync --check` replaces `status`. Retired hosts, agent setup commands and dedicated append code are absent. |
| Code and distribution size | Depends on the measure | The engine is 35.73% smaller. Product source bytes declined 33.37% and all tracked C# lines declined 30.03%. All tracked C# bytes declined 28.90%. The five CLI packages together fit 30 MB and each tested installation fits 40 MB. The whole cross-platform set plus VSIX exceeds 30 MB. |
| Existing package checks | Windows timing failure | Both hosts passed mutation, concurrent reads and cross-client checks. Windows took 235.20 ms to initialize and list tools against 180 ms. Ubuntu took 42.44 ms. The Windows release check still enforces the limit. |

## Reading the tables

Times are elapsed milliseconds. Each cell gives **median / p95 / maximum · count over the limit**. The sample count is per OS or per build as applicable. For a single observation the three statistics coincide. The median averages the middle pair for even samples. The percentile uses nearest rank. Limits apply before rounding. A partial result retains every overrun, including first use. A dash indicates no threshold.

The machine was an Intel Core Ultra 7 258V. Windows build 26300 used SDK 11.0.100, runtime 11.0.0 and Python 3.15.2. Ubuntu 26.04.1 in WSL 2 used ext4, SDK 11.0.101, runtime 11.0.1, Clang 21.1.8 and Python 3.14.4. Both used Node 26.13.1. These are local results on one machine. Timings varied across workloads, including the control. No hosted workflow, push or publication took place.

## Japanese Markdown corpus

The verification ZIP contains 45 guides, 96,946 UTF-16 code units and 1,810 nonempty lines. [The probe](markdown/Program.cs) verifies 180 headings, 111 links, 45 fences and 45 inline code spans. Projection preserved all headings, links and fences. Inline code contributes mention evidence. It does not create C# calls. The saved index contained 111 links.

Syntamark 4.0.1 came from NuGet.org. The v1 plan referred to an earlier local 4.0.0 package. The [pin](../../docs/contracts/markdown-runtime-pin.json) records the published source commit, package hash and assembly hash. The live projects use one package. Historical feeds remain for old revisions. No active dependency on `Syntamark.Source` is needed.

The [adapter](../../analyzer/src/SharpDeps.Analysis.Markdown/LithoSharpMarkdownAdapter.cs) requests `AllFacts` with `MarkdownProfile.Documentation` and shares the result with projection and symbol resolution. `SectionLocalKey` identifies a section inside a parse. Existing identity matching assigns durable tokens. Tests cover the preamble, source spans, explicit references, duplicate headings, escaped fragments and cross-document links. The [resource limit test](../../analyzer/tests/SharpDeps.Markdown.Tests/MarkdownConformanceTests.cs) forces `LMD003` with a one-item limit. The diagnostic reaches the consumer, the partial result stays out of the committed cache and the prior complete revision is reusable. The analyzer has no syntax-tree retry path.

### Parser work

Five alternating process pairs each ran five warmups and 20 timed passes per operation. Each pass covers all 45 guides. Allocation is the current thread's allocated bytes for that pass.

| Operation | Syntamark | n | ms limit | Time | Byte limit | Allocated bytes |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Prepare all facts | 3.0.0 | 100 | — | 17.46 / 26.72 / 33.71 | 2,500,000 | 9,652,768 / 9,653,504 / 9,657,936 · 100 |
| Prepare all facts | 4.0.1 | 100 | — | 4.04 / 7.24 / 8.17 | 2,500,000 | 1,352,552 / 1,352,808 / 1,352,808 · 0 |
| Headings and links | 3.0.0 | 100 | 3.5 | 6.71 / 8.41 / 15.21 · 100 | 600,000 | 5,321,200 / 5,321,776 / 5,328,784 · 100 |
| Headings and links | 4.0.1 | 100 | 3.5 | 1.86 / 2.47 / 4.21 · 5 | 600,000 | 418,792 / 418,792 / 418,792 · 0 |

Normal preparation has a budget of 2,500,000 bytes. Selective analysis has a budget of 600,000 bytes and a median time limit of 3.5 ms. Five individual selective passes exceeded 3.5 ms. The p95 remained below that limit. A separate full build recorded `markdown.prepare.calls = 45`. Warmup samples remain in the data.

### Installed tool and watched saves

[The end-to-end driver](markdown/compare.py) also ran five pairs with fresh workspaces. It measured wall time and CoreCLR allocations in separate runs. The allocation counter covers the managed process, including its background work. Native launcher, SQLite native allocations and OS memory are outside that counter. The first save in each host is separate from its next five saves. The table shows the median managed allocation in bytes alongside time.

| Operation | n | ms limit | v3 ms | v4 ms | v3 bytes | v4 bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| New index | 5 | — | 2,132.52 / 2,413.17 / 2,413.17 | 1,945.57 / 2,040.81 / 2,040.81 | 85,593,352 | 77,014,872 |
| CLI locate | 5 | — | 290.26 / 590.83 / 590.83 | 273.29 / 285.36 / 285.36 | 1,551,136 | 1,589,848 |
| CLI check-docs | 5 | — | 272.41 / 421.17 / 421.17 | 259.46 / 372.91 / 372.91 | 1,519,032 | 1,568,712 |
| MCP locate | 5 | — | 219.21 / 287.07 / 287.07 | 133.87 / 170.62 / 170.62 | 1,071,200 | 745,664 |
| MCP check_docs | 5 | — | 43.86 / 65.68 / 65.68 | 42.10 / 64.99 / 64.99 | 373,528 | 475,296 |
| First save | 5 | 80 | 351.26 / 406.41 / 406.41 · 5 | 263.81 / 349.48 / 349.48 · 5 | 1,860,064 | 1,677,136 |
| Later saves | 25 | 80 | 53.38 / 91.34 / 127.09 · 3 | 49.36 / 73.33 / 176.05 · 1 | 1,638,624 | 1,476,576 |

The tools agreed on 50 inputs, 526 nodes and 472 edges. Both located `店頭モニターの初期設定` at `guides/guide-00.md:6–62`. CLI and MCP text agreed within each build. Only generated symbol IDs were normalized across builds. The isolated guides refer to 45 files one directory above the corpus and seven image paths absent from the ZIP extract. Both builds reported exactly those 52 issues. Saving a new heading advanced the generation, updated the file hash and made the new heading searchable. Median allocations rose for CLI lookup, CLI link checks and MCP link checks.

## The 2,029-input solution

The [paired comparison](standalone.py) built separate SQLite indexes for the two releases in the same workspace. One tree was committed to Git. The other was outside any repository. Both used the same NuGet cache on each OS. Inputs included a Razor project, 45 generated Japanese documents and a referenced assembly with a stored hash. The control and candidate alternated order. Each CLI measurement started before process creation and ended after exit. No owner, `--metrics-directory` or `--timeout-seconds` was present for these paired syncs.

### Standalone CLI

The document edit alternated `Device22` and `Device44` in a 30-section guide. The probe verified the stored SHA-256, the new epoch and snapshot, the mention on line 93 and a separate CLI lookup. Returning to the original text reproduced the initial path, hash, section and outgoing-edge signature. The C# series used two literal edits, three changes to method calls and a restore. It checked the saved call target or its absence on every update.

| Operation · tree · build | n | ms limit | Windows | Ubuntu |
| --- | ---: | ---: | ---: | ---: |
| Markdown · Git · v3 | 6 | 80 | 659.58 / 675.15 / 675.15 · 6 | 289.92 / 308.42 / 308.42 · 6 |
| Markdown · Git · v4 | 6 | 80 | 150.05 / 157.94 / 157.94 · 6 | 40.88 / 49.06 / 49.06 · 0 |
| Markdown · Non-Git · v3 | 6 | 80 | 671.48 / 778.06 / 778.06 · 6 | 285.51 / 312.37 / 312.37 · 6 |
| Markdown · Non-Git · v4 | 6 | 80 | 139.54 / 226.03 / 226.03 · 6 | 43.03 / 44.70 / 44.70 · 0 |
| C# · Git · v3 | 6 | 1200 | 1,134.28 / 1,735.39 / 1,735.39 · 2 | 539.87 / 634.60 / 634.60 · 0 |
| C# · Git · v4 | 6 | 1200 | 1,101.91 / 1,508.87 / 1,508.87 · 2 | 567.39 / 683.51 / 683.51 · 0 |
| C# · Non-Git · v3 | 6 | 1200 | 1,161.70 / 1,386.62 / 1,386.62 · 2 | 540.36 / 628.46 / 628.46 · 0 |
| C# · Non-Git · v4 | 6 | 1200 | 1,078.68 / 1,259.12 / 1,259.12 · 2 | 555.06 / 645.30 / 645.30 · 0 |

The [additional series](edits.py) below made three successive edits and restored the original guide. The [instrumented C# run](verify.py) used the managed path to verify phase names. Those times include logging. They are separate from the ordinary CLI series.

| Operation | n | ms limit | Windows | Ubuntu |
| --- | ---: | ---: | ---: | ---: |
| C# body with phase logging | 5 | 1200 | 1,284.95 / 1,492.47 / 1,492.47 · 3 | 549.19 / 667.73 / 667.73 · 0 |
| Markdown restore series | 4 | 80 | 164.13 / 167.20 / 167.20 · 4 | 41.04 / 42.33 / 42.33 · 0 |
| New class in worktree | 1 | 2000 | 1,714.60 / 1,714.60 / 1,714.60 · 0 | 497.81 / 497.81 / 497.81 · 0 |

[Worktree verification](worktree.py) added `Area25/QueueReader.cs`. The base contained 38,694 saved symbols and 118,082 grouped edges. The merged view contained 38,696 symbols and 118,084 grouped edges. These storage counts differ from analysis nodes and individual evidence edges. The driver compared the SHA-256 of the base before and after publication.

### Fresh MCP processes

Each trusted MCP host opened an existing index. Discovery runs from spawn through initialization and tool listing. The first `impact` duration starts at the first actual tool request. Total time runs from spawn to that reply. The host prepares the graph before answering discovery, so the first-call reduction includes a shift in when work takes place. The empty-workspace startup check below is an independent measurement.

| Operation · tree · build | n | ms limit | Windows | Ubuntu |
| --- | ---: | ---: | ---: | ---: |
| Discovery · Git · v3 | 5 | 180 | 108.26 / 114.20 / 114.20 · 0 | 31.62 / 32.71 / 32.71 · 0 |
| Discovery · Git · v4 | 5 | 180 | 171.95 / 175.39 / 175.39 · 0 | 87.15 / 91.34 / 91.34 · 0 |
| Discovery · Non-Git · v3 | 5 | 180 | 118.91 / 140.33 / 140.33 · 0 | 29.63 / 30.85 / 30.85 · 0 |
| Discovery · Non-Git · v4 | 5 | 180 | 181.61 / 236.00 / 236.00 · 3 | 77.96 / 94.57 / 94.57 · 0 |
| First impact · Git · v3 | 5 | 5 | 212.53 / 240.00 / 240.00 · 5 | 108.89 / 127.21 / 127.21 · 5 |
| First impact · Git · v4 | 5 | 5 | 7.41 / 8.58 / 8.58 · 5 | 3.57 / 4.34 / 4.34 · 0 |
| First impact · Non-Git · v3 | 5 | 5 | 239.34 / 247.57 / 247.57 · 5 | 111.01 / 119.50 / 119.50 · 5 |
| First impact · Non-Git · v4 | 5 | 5 | 8.76 / 11.89 / 11.89 · 5 | 3.73 / 4.04 / 4.04 · 0 |
| Spawn to reply · Git · v3 | 5 | — | 321.03 / 346.44 / 346.44 | 141.67 / 159.59 / 159.59 |
| Spawn to reply · Git · v4 | 5 | — | 179.50 / 183.30 / 183.30 | 90.49 / 94.98 / 94.98 |
| Spawn to reply · Non-Git · v3 | 5 | — | 363.51 / 388.21 / 388.21 | 141.97 / 150.36 / 150.36 |
| Spawn to reply · Non-Git · v4 | 5 | — | 190.32 / 248.14 / 248.14 | 82.06 / 97.94 / 97.94 |

| RSS after reply | n | Windows working set, bytes | Ubuntu RSS, bytes |
| --- | ---: | ---: | ---: |
| Git · v3 | 5 | 57,364,480 / 57,569,280 / 57,569,280 | 79,319,040 / 79,667,200 / 79,667,200 |
| Git · v4 | 5 | 43,737,088 / 44,281,856 / 44,281,856 | 61,870,080 / 62,058,496 / 62,058,496 |
| Non-Git · v3 | 5 | 57,122,816 / 57,282,560 / 57,282,560 | 79,966,208 / 81,068,032 / 81,068,032 |
| Non-Git · v4 | 5 | 43,577,344 / 44,142,592 / 44,142,592 | 61,849,600 / 62,115,840 / 62,115,840 |

The response named `Area25.DashboardTests`, `GET /dashboard` and the expected 26 guides. The driver checked the generation and the complete result. A 5 ms limit on the request cannot be interpreted as a 5 ms process launch.

### First use by operation

The first-use rows include setup and the first operation of each kind. A row may follow other operations in the same process. For example, the first edit with metadata precedes the plain edit. The startup check installed the package into an empty tool directory. It initialized a trusted host for a six-input workspace without an existing index.

| Operation | n | ms limit | Windows | Ubuntu |
| --- | ---: | ---: | ---: | ---: |
| Initialize via installed MCP | 1 | — | 233.71 / 233.71 / 233.71 | 41.21 / 41.21 / 41.21 |
| Initialize and list tools | 1 | 180 | 235.20 / 235.20 / 235.20 · 1 | 42.44 / 42.44 / 42.44 · 0 |
| Full build via CLI | 1 | — | 11,814.71 / 11,814.71 / 11,814.71 | 6,345.02 / 6,345.02 / 6,345.02 |
| First MCP full build | 1 | — | 11,631.97 / 11,631.97 / 11,631.97 | 7,421.44 / 7,421.44 / 7,421.44 |
| First MCP sync on restart (unchanged) | 1 | — | 267.34 / 267.34 / 267.34 | 53.58 / 53.58 / 53.58 |
| Impact after handshake | 1 | 5 | 7.07 / 7.07 / 7.07 · 1 | 3.55 / 3.55 / 3.55 · 0 |
| Impact after build | 1 | 5 | 4.17 / 4.17 / 4.17 · 0 | 2.17 / 2.17 / 2.17 · 0 |
| First metadata edit after build | 1 | 80 | 113.96 / 113.96 / 113.96 · 1 | 59.80 / 59.80 / 59.80 · 0 |
| First plain Markdown edit after build | 1 | 80 | 35.23 / 35.23 / 35.23 · 0 | 12.40 / 12.40 / 12.40 · 0 |
| First two-document edit after build | 1 | — | 44.08 / 44.08 / 44.08 | 17.27 / 17.27 / 17.27 |
| First C# body edit after build | 1 | 400 | 416.36 / 416.36 / 416.36 · 1 | 166.42 / 166.42 / 166.42 · 0 |
| Impact after restart | 1 | 5 | 4.76 / 4.76 / 4.76 · 0 | 2.10 / 2.10 / 2.10 · 0 |
| First metadata edit after restart | 1 | 80 | 375.61 / 375.61 / 375.61 · 1 | 141.01 / 141.01 / 141.01 · 1 |
| First plain Markdown edit after restart | 1 | 80 | 37.97 / 37.97 / 37.97 · 0 | 25.46 / 25.46 / 25.46 · 0 |
| First two-document edit after restart | 1 | — | 49.75 / 49.75 / 49.75 | 17.28 / 17.28 / 17.28 |
| First C# body edit after restart | 1 | 400 | 896.12 / 896.12 / 896.12 · 1 | 619.92 / 619.92 / 619.92 · 1 |
| First Markdown save | 1 | 80 | 486.95 / 486.95 / 486.95 · 1 | 155.04 / 155.04 / 155.04 · 1 |
| First C# save | 1 | 400 | 1,103.02 / 1,103.02 / 1,103.02 · 1 | 533.11 / 533.11 / 533.11 · 1 |

### Resident MCP

[Explicit sync](edits.py) used five warmups and 20 samples per operation on both a new build and a reopened index. [Automatic saves](watch.py) used five warmups and 20 saves with no explicit update call. The timer stopped when a second SQLite connection saw the new epoch. The driver then checked the hash. One Ubuntu request in the restart series joined an existing update. Windows had no joins.

[Dirty-source queries](queries.py) moved a declaration by one to three lines and changed its body before each read. They verified the new line and text, the remapping marker and the indexed generation. Four warmup edits preceded the measured series. The driver records their count only. Both dirty-source operations passed the 5 ms limit with zero errors. The 3 ms design goal for warm impact had five misses on Windows after explicit edits and two on Ubuntu across symbol and file queries.

| Operation | n | ms limit | Windows | Ubuntu |
| --- | ---: | ---: | ---: | ---: |
| C# method body after build | 20 | 400 | 179.69 / 219.90 / 281.26 · 0 | 54.76 / 71.07 / 72.18 · 0 |
| Markdown after build | 20 | 80 | 32.92 / 39.04 / 40.75 · 0 | 11.96 / 16.60 / 24.45 · 0 |
| Markdown with metadata after build | 20 | 80 | 35.21 / 39.73 / 41.85 · 0 | 12.43 / 16.17 / 21.82 · 0 |
| Two documents after build | 20 | — | 36.06 / 40.86 / 40.99 | 13.07 / 15.47 / 17.41 |
| Impact on edited C# after build | 20 | 5 | 1.73 / 3.99 / 4.75 · 0 | 0.68 / 1.27 / 1.48 · 0 |
| C# method body after restart | 20 | 400 | 217.85 / 247.95 / 251.62 · 0 | 63.77 / 74.56 / 78.83 · 0 |
| Markdown after restart | 20 | 80 | 36.06 / 44.64 / 52.18 · 0 | 10.73 / 14.67 / 15.05 · 0 |
| Markdown with metadata after restart | 20 | 80 | 34.77 / 42.31 / 44.45 · 0 | 10.63 / 20.25 / 23.09 · 0 |
| Two documents after restart | 20 | — | 38.61 / 43.19 / 49.77 | 11.05 / 13.34 / 13.75 |
| Impact on edited C# after restart | 20 | 5 | 1.41 / 3.71 / 4.02 · 0 | 0.66 / 0.70 / 0.73 · 0 |
| Automatic Markdown | 20 | 80 | 63.34 / 69.84 / 70.51 · 0 | 27.78 / 33.39 / 33.76 · 0 |
| Automatic C# | 20 | 400 | 265.63 / 317.65 / 651.07 · 1 | 129.79 / 140.81 / 145.66 · 0 |
| Dirty read | 20 | 3 | 1.99 / 2.51 / 3.23 · 1 | 0.60 / 0.80 / 1.15 · 0 |
| Dirty inspect | 20 | 3 | 2.12 / 2.53 / 2.55 · 0 | 0.71 / 0.97 / 1.31 · 0 |
| Impact from symbol | 20 | 5 | 1.26 / 1.58 / 1.65 · 0 | 0.42 / 0.76 / 4.63 · 0 |
| Impact from file | 20 | 5 | 1.24 / 1.50 / 1.55 · 0 | 0.46 / 0.84 / 7.24 · 1 |

### Edits that preserve size and modification time

Before `d149503`, an equal-length edit with the original modification time could return `fresh` and then `noop` with the old hash. Both the native and managed entry points reproduced the problem. [The planner](../../analyzer/src/SharpDeps.Cli/IncrementalSyncPlanner.cs) now verifies input bytes before accepting a metadata-only no-change decision. [Status and publication](../../analyzer/src/SharpDeps.Index/IndexPaths.cs) share the bounded reader. Stored virtual inputs stay out of filesystem checks. A detected ordinary edit still has its publication guards.

Each tree started at epoch 13 after the paired series. Each changed file kept its length and the exact original timestamp. The normal packaged CLI published the edit. The managed CLI with metrics restored it. The script required exactly one dirty path before each update, the saved hash and a fresh result afterward. Both trees ended at epoch 17, retained 2,029 inputs and returned `noop` without advancing that epoch. The extra hash scan has a cost. Even in Ubuntu both preserved-time Markdown edits exceeded 80 ms.

| Operation | n | ms limit | Windows | Ubuntu |
| --- | ---: | ---: | ---: | ---: |
| Check before publication | 8 | — | 265.56 / 292.08 / 292.08 | 120.57 / 136.39 / 136.39 |
| Check after publication | 8 | — | 273.77 / 323.55 / 323.55 | 117.32 / 126.42 / 126.42 |
| markdown-delta | 2 | 80 | 166.64 / 189.08 / 189.08 · 2 | 82.71 / 85.25 / 85.25 · 2 |
| Markdown restore with metrics | 2 | 80 | 698.38 / 702.26 / 702.26 · 2 | 309.65 / 316.33 / 316.33 · 2 |
| tier1a-local | 2 | 1200 | 1,149.12 / 1,286.52 / 1,286.52 · 1 | 675.99 / 748.67 / 748.67 · 0 |
| C# restore with metrics | 2 | 1200 | 1,441.59 / 1,758.35 / 1,758.35 · 1 | 584.11 / 617.62 / 617.62 · 0 |
| noop | 2 | — | 126.33 / 144.38 / 144.38 | 23.81 / 24.05 / 24.05 |

## Application and repository results

| Workspace | Operation | n | ms limit | Windows |
| --- | --- | ---: | ---: | ---: |
| Jellyfin | Full build | 1 | — | 25,679.12 / 25,679.12 / 25,679.12 |
| Jellyfin | First resident edit | 1 | 400 | 267.31 / 267.31 / 267.31 · 0 |
| Jellyfin | Standalone edits and restore | 6 | 1200 | 427.59 / 472.33 / 472.33 · 0 |
| Jellyfin | Warm edits | 20 | 400 | 250.07 / 328.29 / 342.61 · 0 |
| Jellyfin | Resident restore | 1 | 400 | 327.14 / 327.14 / 327.14 · 0 |
| Jellyfin | First impact | 1 | 5 | 5.37 / 5.37 / 5.37 · 1 |
| Jellyfin | Warm impact | 100 | 5 | 4.10 / 7.84 / 46.42 · 23 |
| Jellyfin | Warm impact, limit 256 | 100 | 5 | 3.49 / 5.11 / 6.10 · 6 |
| SharpDeps | First impact | 1 | 5 | 10.66 / 10.66 / 10.66 · 1 |
| SharpDeps | Other named queries | 7 | 5 | 1.46 / 1.66 / 1.66 · 0 |
| SharpDeps | Warm impact | 20 | 5 | 1.85 / 3.86 / 9.33 · 1 |
| SharpDeps | Warm impact, limit 256 | 20 | 5 | 1.32 / 3.51 / 5.09 · 1 |

Jellyfin produced 31,088 nodes and 283,592 analysis edges. The five edits, restore and 25 resident writes retained all 2,404 input paths. Each update advanced the epoch by one and stored the current hash. The final index was fresh at epoch 32. Tracked files were clean. The storage comparison with the v3 baseline found the same file hashes, project asset hashes and 24,801 symbols by path, kind, name, line range and generated flag. Grouped edges changed from 95,384 to 95,383. Four implicit mentions from raw HTML on [README line 2](https://github.com/jellyfin/jellyfin/blob/83d0d0e7f76e23e2e085c8ff67d28b772d35967d/README.md#L2) disappeared. The mention of `TestType.The` vanished. Three mentions of `Media` or `Software` now start at line 24.

The driver queried the 100 non-test symbols with the most incoming edges in one session after compilation. The largest compact answer was 2,001 bytes. The default truncated 92 answers and `limit: 256` truncated four. For `BaseItem` the default returned 19 tests, 18 endpoints and four documents. Increasing the limit returned 129 tests, 220 endpoints and four documents. Check `truncated` before treating any list as complete. The result does not prove a globally minimal test suite.

The SharpDeps solution had 397 inputs, 11,394 nodes and 85,500 analysis edges. Short and fully qualified `IndexReader.ReadSnapshot` queries returned identical results. Of the 20 non-test symbols with the most incoming edges, one compact result and no expanded results truncated. One expanded answer reached 2,154 bytes. The 2 KB budget applies to the default query.

## Client behavior and migration

- The public package passed `dotnet nuget verify --all` and locked restore. [Consumer verification](../../eng/markdown/Verify-ConsumerArtifacts.mjs) matched commit, length and hashes. The [artifact check](../../eng/verification/matrix/checkers/Check-Syntamark.ps1) matched the restored DLL to the CLI and VSIX. The release check verified `DotnetTool`, `McpServer` and `.mcp/server.json`. A deliberately mismatched portable payload failed the check during development.
- The first v3 index remained at epoch 1 when v4 reported `stale` with zero modified paths. The next sync performed a full rebuild to epoch 2. An uppercase `#Same` fragment that had matched under v3 now reports `broken_link Guide0.md:125 #Same` against slug `same`. The next two edits each prepared one document. A subsequent trusted `check-docs` changed from one issue to zero and back to one after equal-time edits to the fragment, advancing to epochs 5 and 6.
- [The CLI tests](../../analyzer/tests/SharpDeps.Cli.Tests/MarkdownDeltaTests.cs) cover append, middle edits, renames, removal, inbound links, fresh-build equivalence, stale data, duplicate publication and owner changes. [The MCP replay](../../analyzer/tests/SharpDeps.Mcp.Tests/FixedQueryReplayTests.cs) compares link targets and source locations including BOM, CRLF, emoji, entities, empty links and multiline code. The [factory tests](../../analyzer/tests/SharpDeps.Analysis.Tests/HarnessGraphProjectorTests.cs) check registrations at their actual sites. [Application checks](fullstack.py) cover dialogs, dynamic components, navigation, typed HTTP clients, JS modules and globals, options, SignalR, polymorphic serialization and EF Core.
- The [package mutation probe](../../scripts/check-mcp-mutation.js) passed explicit updates, automatic refresh, 20 concurrent reads and cross-client equality on both systems. CLI and MCP agreed at epoch 5 for `locate`, `inspect`, `relations` and `read`. Windows failed its final startup assertion. Ubuntu's discovery-only process used 36,212,736 bytes RSS. The six-input host after loading the compiler and graph used 335,106,048 bytes. The 40 MB discovery check passed. A 40 MB post-load allowance would fail.
- In VS Code 1.149.0 the final installed VSIX passed eight saved-source checks and two trust checks. Earlier windows closed before reports were written. After the user confirmed the interruption, fresh profiles produced both reports. The extension opened the CLI's epoch 1 without re-indexing, navigated UTF-8 with and without BOM and both UTF-16 byte orders, and refreshed to epoch 2. An untrusted workspace blocked evaluation and index creation.
- The [English](../../docs/mcp.md) and [Japanese](../../docs/mcp.ja.md) examples used the same [sample](../fixture-v1). The interface at `Drafts.cs:5–8` resolves to `BrowserDraftService` registered at `Endpoints.cs:14`. The caller is at `LayoutEditor.razor.cs:5`. The seven-hop paths reach `DisplayHub` at `Endpoints.cs:16`. Both clients agreed at the same trust level. Searching for `下書き保存` found `drafts.md:8–10` with the correct interface reference. No link issues remained.
- The [tokenizer](../../analyzer/src/SharpDeps.Index/SearchTokenizer.cs) indexes identifier parts and Japanese terms, including bigrams and single kanji. [The storage tests](../../analyzer/tests/SharpDeps.Index.Tests/IndexStoreTests.cs) verify ranking and search after an edit. `inspect` accepts eight queries. The [implementation bridge](../../analyzer/src/SharpDeps.Index/IndexReader.Graph.cs) shows up to four implementations with a count of additional matches. Impact traverses the reverse graph up to eight hops.
- The [proxy](without_instructions.py) removed server instructions. The noninteractive Codex CLI 0.179.0 had no project instructions, plugins, skills or MCP consent flag supplied by the probe. Its first workspace action after tool discovery was `locate` with two Japanese terms. The compound phrase missed. `取り込み設定` returned `Guide7.md:115–118` and `Area9/Device35.cs:2–21`. A later PowerShell read could not obtain approval. MCP `read` succeeded with the returned IDs. The final answer matched the actual heading, the mention at line 117 and the class at line 2. This is one client observation.

## Size and packaging

The [root package and four runtime packages](../../analyzer/eng/ToolRuntime.targets) together use **23,749,686 bytes**. The VSIX is **8,912,065 bytes**. A client taking the root, one runtime and the VSIX downloads at most 16,748,148 bytes. Keeping all five NuGet archives and the VSIX requires 32,661,751 bytes. These figures use decimal MB. The 30 MB limit holds for the CLI packages and for a single client with the VSIX. The combined offline collection exceeds it. The optional local skill ZIP adds 3,185 bytes and contains all four tracked skill files.

| Package or installation | Bytes | Check |
| --- | ---: | --- |
| `SharpDeps` | 11,092 | Root tool and MCP metadata |
| `SharpDeps.win-x64` | 7,059,605 | Native launcher built on Windows |
| `SharpDeps.linux-x64` | 7,093,345 | Native launcher built on Ubuntu |
| `SharpDeps.linux-musl-x64` | 1,760,653 | Managed launcher and musl SQLite |
| `SharpDeps.any` | 7,824,991 | Portable CLI. All 24 payload files match the VSIX byte for byte. |
| Windows x64 tool directory | 39,600,930 | Includes retained archives and launcher |
| Ubuntu x64 tool directory | 38,226,455 | Includes retained archives and launcher |

The SDK selected the dedicated musl package for `linux-musl-x64` and the portable package for `linux-musl-arm64`, `linux-arm64`, `osx-arm64`, `osx-x64` and `win-arm64` when overriding `DOTNET_RUNTIME_ID` under Ubuntu. The selected archives matched the feed. The musl SQLite dependency was `libc.so`. These are package-selection checks. Native runtime execution was limited to Windows x64 and Ubuntu x64.

The implementation uses [RID-specific tools](https://learn.microsoft.com/en-us/dotnet/core/tools/rid-specific-tools). [Native AOT cross-compilation restrictions](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/cross-compile) require the Windows launcher build on Windows. The [release workflow](../../.github/workflows/release.yml) checks the tag, hashes the Windows archive and checks the hash again on Ubuntu. [Ordinary CI](../../.github/workflows/ci.yml) remains on Ubuntu. Portable and native launchers call the same document preparation, projection and transaction logic. Projects requiring Roslyn, active owners and commands with timing diagnostics use the managed host.

### Source size against v1

| Scope | Old bytes | New bytes | Reduction | Old lines | New lines | Reduction |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Product under `analyzer/src` | 1,716,711 | 1,143,792 | 33.37% | 32,694 | 20,931 | 35.98% |
| Analysis and query | 946,877 | 608,545 | 35.73% | 18,524 | 11,132 | 39.91% |
| All tracked C# including fixtures and tests | 3,084,321 | 2,192,999 | 28.90% | 57,826 | 40,460 | 30.03% |

These are raw Git blobs at `b1f6d24bd8ecfab5669507e44cf40e394680377d` and the product commit. The engine covers `SharpDeps.Analysis.Roslyn`, `SharpDeps.Index` and the retired Query, QueryHost, QuickHost, SemanticHost and Analysis.Quick projects. Its relative reduction meets 35%. It is 594.28 KiB, or 8,545 bytes above a strict 600,000-byte cutoff. The 24 retired files account for 382,308 bytes before replacements. The original Markdown append pair occupied 71,559 bytes. The shared [document partition](../../analyzer/src/SharpDeps.Index/DocumentPartition.cs) uses 8,507 bytes, below one fifth of that amount.

## Decisions and earlier failures

The development measurements are in `development` in the [sample file](syntamark-v4-measurements.json). Their timings include instrumentation where indicated. Only the final installed builds supply the headline results. The source SHA changed after the first package evaluation because of a reproducible freshness defect and a separate impact optimization. The earlier package hashes, failures and statistics remain under `initial_package_run`.

| Investigation | Observation and decision |
| --- | --- |
| Move verification ahead of document processing | An edit through an open handle with the same size and timestamp could escape the proposed early check if notification delivery was lost. The existing publication check caught it. Kept verification inside the transaction, including the final changed-document check. |
| Input reading | A Windows trace of 2,030 inputs with eight workers spent about 53 ms of wall time on verification in Git. Attribute queries, opening and reading dominated hashing. Worker durations overlap. They must not be added to wall time. Use a shared read/write/delete handle, reject reparse points and verify the bounded byte count, hash, encoding and cancellation. An EOF-length shortcut produced a worse maximum. |
| SQLite WAL | Changing the checkpoint to passive, using a page threshold or leaving it to close shifted work to disposal. The medians for total close stayed around 6–7 ms. Kept explicit checkpointing and removed a redundant vacuum setting on existing databases. |
| Ownership | Opening the writer before descriptor validation saved little and raised the maximum. Retained validation and exclusive writer admission. A busy writer falls back to the managed coordinator. Tests cover owner changes, stale staged inputs and publication conflicts. |
| Candidate lookup | Ordering the type entries cut a traced 30-section edit from 29 compressed groups, 3,712 decoded symbols and about 561 KB to two groups, 256 symbols and 40,638 bytes. Both produced 30 hits. All spans come from the current parse. |
| First impact and package size | The instrumented first request had ten generation-zero collections in ten cases before narrowing the watcher's initial metadata read and none afterward. No query-cache invalidation occurred in those traces. The 41 MB speed variant exceeded the installation budget. The selected Windows packaging keeps ReadyToRun for CLI, Index and MCP. |
| Dense impact | Five alternating Windows pairs on a fixed saved graph compared `d149503` and the packed-edge change. The 206 distinct responses agreed across each pair. Median default Jellyfin time fell from 3.40 to 3.00 ms and misses from 25 to 12 out of 500. At 256 the counts fell from nine to one. First-call misses remained. The final post-edit session had 23 default misses in 100, including a 46.42 ms outlier. No sample was removed. |
| Initial package `995ebee` | An explicit Jellyfin sync returned `noop` because the watcher published first. The driver expected `tier1a-local`, then miscounted the restored epoch. Epoch 9 held the original bytes. Only the missing resident series continued. [The driver](jellyfin.py) now verifies the reported epoch, exact path set and SHA-256 even for a watcher win. A separate preserved-time test exposed the product defect fixed in `d149503`. |
| Distribution | A musl x64 SDK initially selected the glibc launcher. The explicit musl package corrects resolution. The VSIX originally re-packed the CLI and diverged from the feed in seven assemblies and one dependency file. It now consumes the verified portable archive and checks every staged payload hash. |

The Windows Release build succeeded with 347 xUnit1051 and two xUnit3003 warnings. Ubuntu packaging reported CS8012 for Microsoft.Build. Selected checks included 39 Markdown tests and an additional focused case during migration, 100 CLI and 55 index tests for freshness, 41 index tests plus a focused CLI replay for packed impact, three DI/options tests and 17 MCP tests. The seven Node.js package checks also passed. Some .NET sets overlap. The packed graph property compares reverse reachability to independent breadth-first distances. No local test count substitutes for hosted CI.

## Reproduction

### Build the local feed

Use clean source at the product SHA on both hosts, the SDKs listed above, Git, Node, Python with SQLite, the Windows x64 C++ developer environment and the Linux Native AOT prerequisites. Run the following in a Visual Studio x64 developer PowerShell. Use a fresh work directory outside the repository.

```powershell
$work = Join-Path $env:TEMP ([guid]::NewGuid().ToString("N"))
$env:NUGET_PACKAGES = Join-Path $work "packages"
dotnet restore analyzer/SharpDeps.Analyzer.slnx --locked-mode --configfile NuGet.Config
dotnet pack analyzer/src/SharpDeps.Cli/SharpDeps.Cli.csproj -c Release -p:RestoreLockedMode=true -p:BuildNativeLauncher=true -p:Version=2.0.0 "-p:SharpDepsStartupDir=$work/startup" --artifacts-path "$work/build" -o "$work/windows"
Get-FileHash "$work/windows/SharpDeps.win-x64.2.0.0.nupkg"
```

The local skill ZIP came from `git archive --worktree-attributes --format=zip` with the product commit time and `HEAD:skills sharpdeps-query` at that revision. The four entries matched their source blobs.

On Ubuntu the recorded run unpacked `git archive 4263be2141b9f14542fab14e4258832c05f2aa3b` onto ext4. It did not use Git metadata inside the archive. The Windows package came from the clean Git checkout. The hashes in the JSON identify these exact local artifacts. Set `win` to the transferred Windows archive and compare its hash before merging.

```sh
scratch=$(mktemp -d)
export NUGET_PACKAGES="$scratch/packages"
npm ci --ignore-scripts --no-audit --no-fund
dotnet restore analyzer/SharpDeps.Analyzer.slnx --locked-mode --configfile NuGet.Config
node eng/markdown/Verify-ConsumerArtifacts.mjs analyzer/src/SharpDeps.Analysis.Markdown/obj/project.assets.json
dotnet pack analyzer/src/SharpDeps.Cli/SharpDeps.Cli.csproj -c Release \
  -p:RestoreLockedMode=true -p:BuildNativeLauncher=true -p:Version=2.0.0 \
  -p:SharpDepsStartupDir="$scratch/startup" --artifacts-path "$scratch/build" -o "$scratch/feed"
sha256sum "$win"
cp "$win" "$scratch/feed/SharpDeps.win-x64.2.0.0.nupkg"
root_package="$scratch/feed/SharpDeps.2.0.0.nupkg"
SHARPDEPS_CLI_PACKAGE="$root_package" npm run check:vsix
node scripts/check-release.js --tag v2.0.0 --cli-package "$root_package" --vsix sharpdeps-check.vsix
```

The release and installation checks use the same feed on each OS. On Windows use `sharpdeps.exe` and an absolute scratch directory. Check the VSIX and root package together with `eng/verification/matrix/checkers/Check-Syntamark.ps1 -CliPackage <root-package> -Vsix <vsix>`. To reproduce alternate package selection, set `DOTNET_RUNTIME_ID` to each RID in `packages.simulated_rid_installs` for one install into a new directory, enable diagnostic logging, then compare the installed package with the feed. Leave the override unset for runtime measurements.

### Compare installed tools

Prepare the original control separately from `b68b6dfedc78d629b4c202b72436f243d1cb12f0`. Its own NuGet configuration uses the checked-in Syntamark 3 feed. From that checkout run `dotnet pack analyzer/src/SharpDeps.Cli/SharpDeps.Cli.csproj -c Release -o <control-feed>`. The recorded control package SHA-256 is `82c9159dfaa4b93dfa094af7b18ebb401875b516590cd92cdb56db80f11458ce`. Return to the product checkout and set `control_feed` to that absolute directory. Use independent tool directories because the version strings match. Keep the NuGet cache fixed throughout each comparison.

```sh
dotnet tool install SharpDeps --version 2.0.0 --source "$control_feed" --tool-path "$scratch/old" --no-cache
dotnet tool install SharpDeps --version 2.0.0 --source "$scratch/feed" --tool-path "$scratch/tool" --no-cache
old="$scratch/old/sharpdeps"
cli="$scratch/tool/sharpdeps"
python3 -B comparison/v2/standalone.py compare "$scratch/pairs" "$old" "$cli" "$scratch/markdown.jsonl"
python3 -B comparison/v2/standalone.py code "$scratch/pairs" "$old" "$cli" "$scratch/body.jsonl"
python3 -B comparison/v2/verify.py "$scratch/standalone" "$cli"
python3 -B comparison/v2/worktree.py "$scratch/standalone" "$scratch/tree" "$cli"
python3 -B comparison/v2/edits.py "$scratch/edits" "$cli"
python3 -B comparison/v2/watch.py "$scratch/watch" "$cli"
python3 -B comparison/v2/queries.py "$scratch/queries" "$cli"
python3 -B comparison/v2/fullstack.py "$scratch/fullstack" "$cli"
node scripts/check-mcp-mutation.js "$root_package" 2.0.0
```

The paired driver creates both trees outside Git and initializes only `pairs/git` as a repository. It writes `git_impact.jsonl` and `plain_impact.jsonl` under `pairs`. For the equal-time case after `code`, use each tree's default index. Replace `Device22` with `Device44` in `Guide0.md`, restore the saved modification time with `os.utime` at nanosecond precision, then run `sync --check --json`, `sync --trusted --quiet --json` and the check again. Restore the bytes with the same timestamp and pass `--metrics-directory` to the restoring sync. Repeat for `value + 100` to `value + 101` in `Area25/Device25.cs`. Compare the file SHA-256 to `files.sha256` on every update. [The regression test](../../analyzer/tests/SharpDeps.Cli.Tests/CliMarkdownInputTests.cs) also covers concurrent changes to C# and Markdown.

For the migration probe, create another corpus with `verify.corpus`, add a `Same` heading on line 124 with a `#Same` link on line 125, and index it with the control. Use the same root, target, environment and index with the new tool. Check freshness before and after sync. Repeat two document edits with phase logging to see one preparation per revision. Change only the fragment case and use `check-docs --trusted` for the final two edits.

### Reproduce the 45-guide comparison

The corpus is the external `Syntamark.4.0.0-verification.zip` with SHA-256 `2f2991534539e0546da08fbb0f16d8f1ad17ccc1b13f76333b8e0aa74e6880d6`. Set `zip` to its absolute path. This input is not in the repository. Windows used `win-x64` for the new assembly directory. In a POSIX shell set `rid` to the installed native RID.

```sh
old_dir="$scratch/old/.store/sharpdeps/2.0.0/sharpdeps/2.0.0/tools/net11.0/any"
new_dir="$scratch/tool/.store/sharpdeps/2.0.0/sharpdeps.$rid/2.0.0/tools/net11.0/$rid"
probe=comparison/v2/markdown/Guides.csproj
dotnet build "$probe" -c Release --artifacts-path "$scratch/v3" -p:ToolDir="$old_dir" -p:Legacy=true
dotnet build "$probe" -c Release --artifacts-path "$scratch/v4" -p:ToolDir="$new_dir" -p:Legacy=false
python3 -B comparison/v2/markdown/compare.py "$zip" "$scratch/guides" "$old" "$cli" \
  "$scratch/v3/bin/Guides/release/Guides.dll" "$scratch/v4/bin/Guides/release/Guides.dll" 5
```

### Verify applications and clients

Use [the Jellyfin setup](README.md#reproduction) at `83d0d0e7f76e23e2e085c8ff67d28b772d35967d` with SDK 10.0.405. Run [jellyfin.py](jellyfin.py) with a new index under the disposable checkout's `.sharpdeps` directory. Use [the repository query and size procedure](README.md#repository-queries-and-size) with the new product commit. The self-query order is in `windows.self_named`. The paired packed-edge comparison used five alternating hosts for each build on an unchanged saved graph, the same 100 dense targets at both limits plus four warmups, and one first query on each of the Git and non-Git fixtures.

Use [the instruction-free client prompt and VSIX procedure](README.md#client-checks) with the new tool, a fresh VS Code profile for each scenario and the installed `tools/net11.0/win-x64/SharpDeps.Cli.dll`. For the guide smoke test, follow the `comparison/fixture-v1` block in either MCP guide on a fresh copy. The [raw data](syntamark-v4-measurements.json) preserves the actual tool arguments, line checks and answers for the example.
