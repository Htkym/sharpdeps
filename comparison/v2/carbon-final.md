# SharpDeps 2.0 final Carbon High comparison

[Measurement history](README.md) · [Diagnostic procedure](../../docs/metrics.md) · [Sync modes](../../docs/mcp.md#keep-the-index-current)

**The packaged tool passed the 180 ms startup check on both systems. The complete latency targets remain open.** Windows missed the standalone Markdown deadline in all 16 edits. The worktree cache brought every repeated query below 5 ms. Some first calls and high-degree queries still exceeded that limit.

| Revision | Role |
| --- | --- |
| `616ac7074175046ac7e8af57752c9e3d4c401959` | Installed control from the [previous comparison](impact-followup.md) |
| `d7fbed9cd9e410d726db4dcd4152b1ef844b0fa9` | Review starting point on `feature/sharpdeps-v2-syntamark-v4` |
| `ac5c8beb8d8cd37add036a994a2073a94f9457df` | Final product source and package metadata |
| `bc2b1c0be3833394f42faaf998e1505134686215` | Adds the wrong-workspace WAL regression test. Product sources match `ac5c8be`. |

The [measurement file](carbon-final.json) contains paired samples, limits, hashes, epochs and the rejected trials. This report covers the last Carbon High proposals. The [Syntamark migration](syntamark-v4.md) records the earlier parser, migration and coverage checks. No remote CI run, publication or tag is part of this comparison.

## Release decision by requirement

| Requirement | Result on this candidate |
| --- | --- |
| Fresh installation, discovery within 180 ms, tool descriptions within 5,000 bytes | **Pass** on Windows and Ubuntu. Both returned 4,562 bytes. Existing-index sessions have separate timings below. |
| 2,029 stable inputs | **Pass** on the generated solution. The drivers check publication epochs, hashes, symbol bindings or call edges. A new worktree file increases the merged count to 2,030. |
| C# body update within 1,200 ms standalone and 400 ms resident | **Partial.** All 24 standalone edits passed. The first explicit and automatic C# edits in a new resident session exceeded 400 ms on both systems. |
| One Markdown update within 80 ms | **Partial.** Ubuntu passed all standalone edits. Windows passed none. Both met 80 ms on all 20 measured automatic saves after startup. |
| Current text and line remapping within 3 ms, outer limit 5 ms | **Partial.** The results were correct. One Windows read and one inspection exceeded both thresholds. |
| Worktree update within 2 s and a small overlay | **Pass** for the new-class case. Each overlay stored one new file. Base file hashes stayed unchanged. |
| One `impact` call within 5 ms | **Partial.** All 240 repeated worktree calls and 48 immediate post-save calls on the generated solution passed. Initial Windows calls and some Jellyfin calls missed. |
| DI factories, Blazor, routes and JS | **Pass on the exercised fixtures.** Both packaged tools found the application path. Removing and restoring the JS export removed and restored the edge. The [previous 11-site DI result](syntamark-v4.md#application-and-repository-results) remains scoped to that run. |
| Syntamark 4, one pass and allocation bounds | **Pass on the earlier 45-document probe.** The [parser trials](syntamark-v4.md#parser-work) measured 1,352,552 bytes for all facts and 418,792 bytes for headings and links at the median. The selective median was 1.86 ms against 3.5 ms. This pass checked the public binary and projection again. It did not repeat the allocation probe. |
| Schema 6, one engine and the existing command surface | **Pass on the exercised paths.** CLI, MCP and the VSIX shared the index. The [eight core commands](syntamark-v4.md#results-against-the-proposal) and `doctor` remain available. |
| Source reduction, distribution and installation | **Scope dependent.** Engine bytes fell 35.69% and product C# fell 33.08%. The engine exceeds a strict 600,000-byte cutoff. All NuGet files fit in 30 MB. The combined all-platform download with VSIX and skill exceeds it. Both installed directories fit in 40 MB. |

## Measurement conditions

Tests ran on one Intel Core Ultra 7 258V. Windows build 26300 used SDK 11.0.100. Ubuntu 26.04.1 used WSL 2, ext4, SDK 11.0.101 and Clang 21.1.8. Each pair used installed Release tools, the same SDK and the same NuGet cache.

DigitalSignage was unavailable. The [generated input](verify.py) has 26 projects, 45 Markdown guides, 2,029 inputs, 40,109 analysis nodes and 152,705 edges. The [pinned Jellyfin revision](https://github.com/jellyfin/jellyfin/tree/83d0d0e7f76e23e2e085c8ff67d28b772d35967d) has 41 projects, 2,404 inputs, 31,088 nodes and 283,592 edges in the saved index.

Time cells show **median / p95 / maximum · over limit / observations**, in milliseconds. A dash means there is no threshold for that row. P95 uses nearest rank. The median averages the two central observations for even sample counts. The order alternates by pair. Small samples have the same p95 and maximum. No valid series was repeated to obtain a pass.

## Installation and startup

| Package check | Install bytes | Initialize (ms) | Through tool list (ms) | Limit (ms) |
| --- | ---: | ---: | ---: | ---: |
| Windows staging feed | 39,717,141 | 61.06 | 61.44 | 180 |
| Windows assembled feed | 39,717,070 | 65.71 | 66.74 | 180 |
| Ubuntu assembled feed | 38,431,141 | 39.72 | 40.37 | 180 |

Each row is one new installation. The Windows staging and assembled feeds use the same Windows package. The root and portable archives differ. The [release check](../../scripts/check-mcp-mutation.js) verified cold indexing, incremental changes, 20 concurrent reads and agreement between CLI and MCP for four query tools. The preceding [Windows observation](impact-followup.md) was 297.24 ms on another installation.

Windows now answers discovery in [the native launcher](../../analyzer/src/SharpDeps.Startup/Program.cs) for an empty or untrusted workspace. On the first eligible call it uses the [native hosting API](https://github.com/dotnet/runtime/blob/main/docs/design/features/native-hosting.md) to enter the managed CLI in the same process. It passes the current request and unread bytes. Both paths share framing and authorization. Trusted sessions with an index start the managed host directly.

The installed transition test sent a 65,536-byte call, pipelined requests and a Unicode ID. It saw each response once. The host preserved the protocol version and denied untrusted reads and disabled mutations. The database hash stayed unchanged. The [transport tests](../../analyzer/tests/SharpDeps.Mcp.Tests/McpTests.cs) also cover split UTF-8 and EOF.

### Fresh processes on existing installations

Discovery includes process launch, initialization and listing. The first `impact` row measures only the tool call. Spawn to response includes both phases. Process exit is outside the first-response interval. The rows overlap and cannot be added.

| Operation | Limit | Windows | Ubuntu |
| --- | ---: | ---: | ---: |
| No index, discovery | 180 | 13.98 / 17.69 / 17.69 · 0/6 | 37.65 / 47.91 / 47.91 · 0/6 |
| Git, discovery | 180 | 131.47 / 223.94 / 223.94 · 1/6 | 86.45 / 91.69 / 91.69 · 0/6 |
| Non-Git, discovery | 180 | 134.63 / 143.36 / 143.36 · 0/6 | 100.98 / 172.47 / 172.47 · 0/6 |
| Worktree, discovery | 180 | 117.04 / 136.86 / 136.86 · 0/6 | 91.26 / 100.51 / 100.51 · 0/6 |
| Git, first impact | 5 | 5.08 / 10.30 / 10.30 · 3/6 | 4.21 / 4.48 / 4.48 · 0/6 |
| Non-Git, first impact | 5 | 5.45 / 6.85 / 6.85 · 6/6 | 4.37 / 4.80 / 4.80 · 0/6 |
| Worktree, first impact | 5 | 6.30 / 9.15 / 9.15 · 4/6 | 4.40 / 4.55 / 4.55 · 0/6 |
| Git, spawn to response | — | 136.74 / 230.55 / 230.55 | 90.56 / 95.90 / 95.90 |
| Non-Git, spawn to response | — | 139.86 / 149.84 / 149.84 | 105.20 / 177.37 / 177.37 |
| Worktree, spawn to response | — | 122.00 / 146.17 / 146.17 | 95.46 / 105.12 / 105.12 |

Six runs used a new process per build and case. Windows exceeded 180 ms once with an existing Git index. The Linux launcher still uses the managed MCP path. The measured improvement on a fresh Windows installation does not guarantee a faster first query on an existing index.

## Synchronization and current lines

Standalone timing covers process creation through exit. No owner served these requests. The comparison uses normal `sync --trusted --quiet --json` without diagnostic or timeout flags. Each Markdown pair changes `Device22` to `Device44` and restores it. The same generation cannot count as a successful save.

| Case | Baseline | Candidate | Faster pairs |
| --- | ---: | ---: | ---: |
| Windows Git Markdown, 80 ms | 98.99 / 118.45 / 118.45 · 8/8 | 93.35 / 100.99 / 100.99 · 8/8 | 5/8 |
| Windows non-Git Markdown, 80 ms | 100.16 / 314.68 / 314.68 · 8/8 | 96.21 / 110.89 / 110.89 · 8/8 | 6/8 |
| Windows Git C#, 1,200 ms | 668.86 / 782.34 / 782.34 · 0/6 | 724.97 / 803.43 / 803.43 · 0/6 | 3/6 |
| Windows non-Git C#, 1,200 ms | 702.45 / 790.88 / 790.88 · 0/6 | 700.63 / 764.16 / 764.16 · 0/6 | 5/6 |
| Ubuntu Git Markdown, 80 ms | 44.29 / 157.59 / 157.59 · 1/8 | 43.84 / 47.80 / 47.80 · 0/8 | 5/8 |
| Ubuntu non-Git Markdown, 80 ms | 46.54 / 146.48 / 146.48 · 1/8 | 44.14 / 47.09 / 47.09 · 0/8 | 6/8 |
| Ubuntu Git C#, 1,200 ms | 643.66 / 757.07 / 757.07 · 0/6 | 655.39 / 723.70 / 723.70 · 0/6 | 5/6 |
| Ubuntu non-Git C#, 1,200 ms | 659.09 / 722.78 / 722.78 · 0/6 | 651.16 / 729.14 / 729.14 · 0/6 | 3/6 |

Both binaries missed all 16 Windows Markdown deadlines on this run. The earlier results at `616ac70` came from a different session. Comparing only those absolute numbers would hide the control movement. The C# pairs start from the same saved content. Each series changes a literal twice, changes the call three times and restores the original body. [The samples](carbon-final.json) separate the two literal changes from the four changes to call edges.

### Explicit requests on a resident host

Each non-Git pair opens a new trusted MCP session. After a no-op and a query, the client changes and restores a guide, then changes and restores a C# call. It checks the new epoch and call or binding after each publication. The first edit includes work that the restore may reuse.

| Operation | Limit | Windows | Ubuntu |
| --- | ---: | ---: | ---: |
| Initial no-op | — | 113.63 / 118.85 / 118.85 | 56.97 / 62.39 / 62.39 |
| Impact after no-op | 5 | 2.15 / 2.49 / 2.49 · 0/6 | 1.87 / 1.95 / 1.95 · 0/6 |
| First Markdown edit | 80 | 181.78 / 197.49 / 197.49 · 6/6 | 153.75 / 155.44 / 155.44 · 6/6 |
| Markdown restore | 80 | 28.84 / 29.33 / 29.33 · 0/6 | 27.22 / 30.35 / 30.35 · 0/6 |
| First C# edit | 400 | 567.08 / 582.70 / 582.70 · 6/6 | 643.34 / 661.30 / 661.30 · 6/6 |
| C# restore | 400 | 181.57 / 260.94 / 260.94 · 0/6 | 179.26 / 300.70 / 300.70 · 0/6 |
| Impact immediately after a save | 5 | 0.81 / 1.28 / 1.53 · 0/24 | 0.67 / 1.29 / 1.31 · 0/24 |
| Next impact on the same epoch | 5 | 0.74 / 1.39 / 1.44 · 0/24 | 0.69 / 0.98 / 1.02 · 0/24 |

### Automatic saves

The [watch driver](watch.py) used another fresh solution. Initial full construction took 8.69 s on Windows and 10.57 s on Ubuntu. The driver measures from writing the source through observing the next epoch. It verifies the saved hash and changed call. The first five saves include startup work.

| Operation | Limit | Windows | Ubuntu |
| --- | ---: | ---: | ---: |
| Markdown, first five | 80 | 61.22 / 315.95 / 315.95 · 1/5 | 41.38 / 207.99 / 207.99 · 1/5 |
| Markdown, next 20 | 80 | 47.74 / 55.44 / 58.05 · 0/20 | 33.11 / 39.20 / 45.92 · 0/20 |
| C#, first five | 400 | 221.63 / 822.29 / 822.29 · 1/5 | 170.28 / 658.21 / 658.21 · 1/5 |
| C#, next 20 | 400 | 172.63 / 192.82 / 207.66 · 0/20 | 137.40 / 147.08 / 156.64 · 0/20 |

The very first Markdown save took 315.95 ms on Windows and 207.99 ms on Ubuntu. The first C# save took 822.29 ms and 658.21 ms respectively.

### Queries while the file is dirty

The [query driver](queries.py) changed `Area25/Device25.cs` without synchronizing. It checked the new line, current method body and relation hints. It restored the source and verified that the epoch had not moved. The table covers 20 edits after four preparation edits.

| Operation | Limit | Windows | Ubuntu |
| --- | ---: | ---: | ---: |
| Read | 3 | 1.46 / 2.13 / 9.99 · 1/20 | 0.67 / 1.35 / 1.36 · 0/20 |
| Inspect | 3 | 1.24 / 2.25 / 6.17 · 1/20 | 0.74 / 0.94 / 1.00 · 0/20 |
| Symbol impact | 5 | 0.71 / 1.40 / 4.40 · 0/20 | 0.40 / 0.50 / 0.58 · 0/20 |
| File impact | 5 | 0.76 / 1.17 / 2.15 · 0/20 | 0.44 / 1.01 / 4.04 · 0/20 |

## Worktree impact

[Adding a new class](worktree.py) took 1,137.41 ms on Windows and 554.24 ms on Ubuntu. Each overlay occupied 159,744 bytes. The probe checked both call directions, found the new class and compared the base database hash.

The [paired lookup test](worktree_pairs.py) reused a separately prepared base and overlay. It checked `Area25.Device25.Normalize` 21 times per host, then `Area25.QueueReader.Load` in the overlay. The CLI and MCP returned matching results within each OS. Each host left the base and overlay database hashes unchanged.

| Case | Baseline | Candidate | Faster pairs |
| --- | ---: | ---: | ---: |
| Windows, first | 104.94 / 114.60 / 114.60 · 6/6 | 6.30 / 9.15 / 9.15 · 4/6 | 6/6 |
| Windows, next 20 | 70.24 / 82.85 / 107.19 · 120/120 | 0.67 / 1.15 / 1.49 · 0/120 | — |
| Windows, overlay-only symbol | 70.05 / 126.08 / 126.08 · 6/6 | 0.79 / 0.87 / 0.87 · 0/6 | 6/6 |
| Ubuntu, first | 110.97 / 172.22 / 172.22 · 6/6 | 4.40 / 4.55 / 4.55 · 0/6 | 6/6 |
| Ubuntu, next 20 | 51.36 / 66.46 / 94.71 · 120/120 | 0.51 / 0.74 / 0.93 · 0/120 | — |
| Ubuntu, overlay-only symbol | 51.60 / 62.32 / 62.32 · 6/6 | 0.67 / 0.82 / 0.82 · 0/6 | 6/6 |

The [session](../../analyzer/src/SharpDeps.Index/IndexToolSession.cs) checks out a connection exclusively and ends each read transaction before returning it. It checks file identity, the workspace UUID, both databases and the generation. A changed attachment invalidates the cached views. A stale base still returns `WORKTREE_BASE_CHANGED`. SQLite documents [how data_version works on the same connection](https://www.sqlite.org/pragma.html#pragma_data_version).

Direct lookups by symbol ID avoid sorting the entire merged symbol table. The overlay also avoids scanning hidden base edges when no tombstones exist. Tests cover same-epoch edits, replacement, reader release and changes to the base.

## Jellyfin on Windows

The [saved-index test](impact_pairs.py) started at epoch 32. Each process ran four preparation queries and two 100-symbol sweeps. The [post-edit test](edited_impact.py) changed `ProductionYearComparer.cs` at line 52 and queried the 100 highest-degree symbols immediately after the save. Each side used its own copy of the same database. It restored the input after every edit.

Successive pairs reversed the build order. Both tests balanced which limit ran first. The default omits `limit`. Each limit ran first in half of the pairs. Every compared response matched byte for byte within its pair. The default replies fit in 2,048 bytes. The original database SHA-256 and tracked checkout stayed unchanged.

| Case | Baseline | Candidate | Faster pairs |
| --- | ---: | ---: | ---: |
| Saved, first impact | 5.04 / 7.13 / 7.13 · 4/8 | 4.98 / 6.32 / 6.32 · 4/8 | 5/8 |
| Saved, default | 1.48 / 3.47 / 51.25 · 18/800 | 1.50 / 3.84 / 48.33 · 15/800 | — |
| Saved, limit 256 | 1.54 / 3.19 / 47.09 · 13/800 | 1.56 / 3.25 / 45.75 · 11/800 | — |
| Edited, first impact | 4.13 / 8.83 / 8.83 · 2/6 | 3.81 / 14.09 / 14.09 · 1/6 | 4/6 |
| Edited, default | 1.40 / 2.64 / 15.39 · 3/600 | 1.46 / 1.88 / 6.89 · 2/600 | — |
| Edited, limit 256 | 1.54 / 2.44 / 7.54 · 4/600 | 1.55 / 2.04 / 14.09 · 2/600 | — |
| C# edit, 400 ms | 312.49 / 398.75 / 398.75 · 0/6 | 310.98 / 327.68 / 327.68 · 0/6 | 4/6 |
| C# restore, 400 ms | 155.70 / 215.74 / 215.74 · 0/6 | 146.82 / 155.78 / 155.78 · 0/6 | 3/6 |

The saved first call is the first preparation query. The first post-edit call is part of the first sweep. Do not add these counts. The previous comparison recorded zero misses in the warm sweeps. The current control also had misses. The samples do not establish the cause of the outliers.

## Decisions on the four proposals

The [trial records](carbon-final.json) use short run IDs so the individual package hashes and samples remain easy to find. The early Windows startup experiments did not set the fixture's NuGet cache explicitly. Use those comparisons only for the tested build choices. The final paired trials used the cache from each fixture's restore.

### Windows discovery

- **Kept** the shared native discovery path and the bounded handoff (`1ab3501`). Trial A2 took 68.93 ms on a new installation. The first build used the wrong linker. An early EOF bug produced repeated parse errors. A transport regression test now checks that EOF terminates the reader.
- **Kept** managed ReadyToRun for MCP. B4 restored precompilation and reduced Git first-impact median from 6.10 to 3.77 ms. Its 40,017,745-byte installation exceeded the limit. B6 separated the discovery dispatcher and used size optimization for the Windows [Crossgen2 step](../../analyzer/eng/ToolRuntime.targets). It used 39,921,999 bytes (`940b501`).
- **Rejected** the artificial query in B5. It discarded the prepared cache, and first-impact median reached 13.88 ms on Git. The internal warm-up in B7 increased median worktree launch through response from 116.06 to 125.07 ms. The typed argument validator in B8 increased Git median from 3.70 to 3.85 ms and non-Git from 3.80 to 3.95 ms. The shared schema remains authoritative.

### Session reuse and watch cancellation

**Kept** worktree session reuse (`fcbdf6e`) and cancellation of superseded background planning (`b5d7b14`). The coordinator never cancels foreground publication on behalf of a scan. It still checks the revision and inputs before commit. No-op updates skip redundant query preparation.

W1 compared cancellation with B6. One series saved immediately after discovery. The other required the owner to report `updating` before every edit. Only the second series consistently improved. No first save reached 80 ms.

| Case | Baseline | Candidate | Faster pairs |
| --- | ---: | ---: | ---: |
| Immediate, Git | 269.98 / 1,679.78 / 1,679.78 · 6/6 | 284.75 / 341.31 / 341.31 · 6/6 | 2/6 |
| Immediate, non-Git | 292.70 / 1,448.27 / 1,448.27 · 6/6 | 293.72 / 356.88 / 356.88 · 6/6 | 4/6 |
| Scanning, Git | 295.82 / 375.76 / 375.76 · 6/6 | 258.17 / 291.62 / 291.62 · 6/6 | 6/6 |
| Scanning, non-Git | 296.06 / 338.53 / 338.53 · 6/6 | 230.16 / 255.79 / 255.79 · 6/6 | 6/6 |

Two setup attempts opened the owner metadata during replacement. The timing series had not started. A separate replacement check saw 11 failures in 75 direct probes and none in 75 directory scans. The measured driver observed the directory entry before reading the published owner.

The coordinator regression failed before the fix. The bounded Spock 0.18.0 model also found the previous behavior after one explicit request. Its first liveness check allowed the worker to stay unscheduled forever. Under weak fairness the corrected model explored 23 states, generated 32 and reached depth six. It covered one save and one explicit request in either order. It excludes filesystem failures, other owners, shutdown and an infinite stream of saves.

### Publication and compatibility

- **Kept** one full-publication API (`909462a`). Use `IndexWriter.WriteFull` for a full snapshot and `ApplyDelta` for a patch. `IndexStage`, `IndexWriter.Commit(IndexStage)` and `IndexAlias` are removed. The manifest calculation moved to `SyncInputs`. The writer freezes the full input list. An earlier test mutated that list during publication and caused a false `SOURCE_CHANGED_SINCE_STAGING`.
- **Kept** the symbol mapping only during projection (`a50cc11`). Markdown bindings and search classification consume the projected occurrences. The [graph JSON schema](../../docs/contracts/harness-v1.ja.md) is now 2 and its identity version remains 1. Generate old JSON again from source. [SQLite schema 6](../../docs/contracts/index-storage-v2.ja.md) retains compatible empty lists. Three byte fixtures from the previous writer check valid mappings, duplicate rejection and rebuild advice for unsupported aliases.
- **Kept** path-based target selection (`ac5c8be`). Replace `ProjectVariantSelection` and `SemanticLoadOptions.ProjectVariants` with `TargetFrameworks`, a project-path-to-TFM dictionary. Relative paths resolve from the target directory. A solution filter uses its parent solution directory. In the installed tool, `net11.0` selected only `OnlyEleven`. An unavailable `net9.0` returned `CLI_SELECTED_VARIANT_NOT_AVAILABLE` without advancing the epoch. Switching to `net10.0` published only `OnlyTen` at epoch 2.
- **Rejected** a single read-write SQLite open. The wrong-workspace experiment returned the expected error but changed the database at byte offset 8,196 when the connection closed. The [regression test](../../analyzer/tests/SharpDeps.Index.Tests/IndexStoreTests.cs) leaves a committed WAL beside a database without a live writer. The read-only identity check preserved both files. Catalog validation remains enabled.
- **Retained** full input verification, checks on generated bodies, parent directories and link targets. Size and modification time alone cannot distinguish a same-size edit with a restored timestamp. The [earlier short-read trial](impact-followup.md) did not justify removing the EOF and concurrent-save checks.

### Small-project loading, link checks and worker count

These Windows trials used `ac5c8be` as the control. Each trial changed one policy. The table preserves the first run and all eight alternating pairs.

| Case | Baseline | Candidate | Faster pairs |
| --- | ---: | ---: | ---: |
| E1, 16 C# files and 308 references, 1,200 ms | 1,140.46 / 1,271.81 / 1,271.81 · 3/8 | 1,144.12 / 1,319.95 / 1,319.95 · 3/8 | 5/8 |
| E2, 1,320 local links, 80 ms | 102.61 / 109.30 / 109.30 · 8/8 | 99.20 / 135.04 / 135.04 · 8/8 | 6/8 |
| E3, four workers, Git, 80 ms | 97.10 / 151.15 / 151.15 · 8/8 | 104.09 / 169.18 / 169.18 · 8/8 | 0/8 |
| E3, four workers, non-Git, 80 ms | 101.65 / 124.53 / 124.53 · 8/8 | 103.33 / 108.80 / 108.80 · 8/8 | 3/8 |

- **Rejected E1.** Counting references when choosing parallel loading left three misses on both builds and raised the median and maximum. The standard 75-file project already uses the parallel path.
- **Rejected E2.** The standard input has no document-link rows. A separate 2,029-input solution added 30 links to each of 44 retained guides. The candidate skipped 1,276 resolved anchorless links only when paths, source IDs, file IDs and the root matched. It still checked the other 44 and compared all rows after each edit. The median improved by 3.41 ms but the maximum rose by 25.74 ms. The pinned Jellyfin graph had only one resolved file ID across 339 links.
- **Rejected E3.** Limiting input verification to four workers increased both medians. The prior trace timings did not establish a four-worker advantage.
- The agreed scope excluded persisted reference assemblies, transferring a synchronization plan between runtimes, and an automatically resident process for standalone measurements.

## Packaging and implementation size

The verified local files are in `.local/sm4/finish/release-ac5c8be/`. Its `SHA256SUMS` covers all seven files, including `sharpdeps-2.0.0.vsix`. The assembled feed passed [the release checker](../../scripts/check-release.js) and [the Syntamark checker](../../eng/verification/matrix/checkers/Check-Syntamark.ps1). All 24 shared payload files matched the VSIX. The restored package, CLI and VSIX used the public Syntamark 4.0.1 DLL with SHA-256 `5259097696877c6bf0d9764303a414eed4d6108e86b858f49bdb6619a5c96ae3`.

| Scope | Bytes | Limit |
| --- | ---: | ---: |
| Root and all four runtime packages | 23,802,219 | 30,000,000 |
| VSIX | 8,910,108 | — |
| Query skill ZIP | 3,185 | — |
| All downloads combined | 32,715,512 | Above 30,000,000 |
| Windows installed | 39,717,070 | 40,000,000 |
| Ubuntu installed | 38,431,141 | 40,000,000 |

Resident memory is separate from installed bytes. The Ubuntu idle probe used 35,880,960 bytes before loading a workspace. After a build it used 327,655,424 bytes. On the non-Git solution, median process RSS after a no-op was 56.69 MB on Windows and 80.71 MB on Ubuntu. After editing code it was 184.88 MB and 237.74 MB. A 40 MB ceiling for a loaded host would fail on both systems. The fresh idle probe did not report Windows RSS.

Source counts follow the [original Git blob method](README.md#repository-queries-and-size) against `b1f6d24bd8ecfab5669507e44cf40e394680377d`. The engine includes Roslyn and Index plus the removed Query, QueryHost, QuickHost, SemanticHost and Analysis.Quick projects.

| Scope | v1 bytes | Product bytes | Reduction | v1 lines | Product lines | Reduction |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `analyzer/src` | 1,716,711 | 1,148,848 | 33.08% | 32,694 | 21,099 | 35.47% |
| Analysis and query | 946,877 | 608,925 | 35.69% | 18,524 | 11,160 | 39.75% |
| All C# at `ac5c8be` | 3,084,321 | 2,203,635 | 28.55% | 57,826 | 40,739 | 29.55% |
| All C# including `bc2b1c0` | 3,084,321 | 2,204,945 | 28.51% | 57,826 | 40,765 | 29.50% |

The engine uses 1,591 fewer bytes than `616ac70`. It is 594.65 KiB, or 8,925 bytes above 600,000 decimal bytes. Product code grew by 3,085 bytes during this round. Counting fixtures and tests leaves the overall reduction below 30%.

## Client and regression checks

- **Windows.** The final CLI selection passed 96 tests covering incremental changes, graph commands, invalid arguments and worktree recovery. Other selections included 57 index, 40 MCP, 28 graph and 10 Markdown adapter tests during the migration. The watch selection passed 13 tests. The [test list](carbon-final.json) records the overlapping selections separately.
- **Ubuntu.** Four focused index tests and three worktree tests passed on ext4. The tests exercise the interrupted writer, pinned readers, schema compatibility, replacement and pointer recovery.
- **Extension.** Stable VS Code 1.141.0 rejected the VSIX because the manifest requires `^1.149.0`. Fresh profiles on VS Code 1.149.0 passed eight saved-source checks and two trust checks. They opened the CLI generation without rebuilding, checked four encodings, refreshed after a CLI edit and blocked untrusted project evaluation and index creation.
- **Examples.** The [English](../../docs/mcp.md) and [Japanese](../../docs/mcp.ja.md) command blocks were identical. The installed CLI found the interface at `Drafts.cs:5–8`, its caller at `LayoutEditor.razor.cs:5` and a seven-hop path to `DisplayHub` ending at `Endpoints.cs:16`.
- **Routing.** The [instruction-free probe](README.md#client-checks) used Codex CLI 0.179.0. The first MCP or command event was `locate` for `取り込み設定`. An optional `rg` request was denied because the noninteractive client could not obtain approval. The client continued through `locate` and `read`. The answer matched `Guide1.md:51–54` and `Area13/Device13.cs:2–21`.
- **Local review.** The independent comment check found no added comments or suppressions in 954 inserted lines across 56 C#, JavaScript and Python files through `bc2b1c0`. The Release build succeeded with existing test analyzer warnings. No hosted checks ran.

### Failed setup and corrections

The initial CLI migration incorrectly passed partial snapshots to full publication in two tests. Routing those builds through `Publish` fixed both. All 14 tests in the affected class passed. The first filename filter for the link tests selected no tests. Eight named cases then passed and the final selection used the owning partial class.

Twelve semantic tests failed with a missing SDK. The fixture pins 10.0.404 with roll-forward disabled. All 18 selected loader and filter tests passed using the existing isolated SDK. Machine and repository SDK pins remained unchanged. Ubuntu packaging used the existing isolated Clang installation and Python ZIP extraction.

The first Ubuntu C# control used an old `prior.sqlite`. The control performed a full rebuild and the driver stopped before recording any pair. The unused non-Git control was stale even with zero dirty paths. The driver restored the edited source. A recovery sync left the affected scratch index fresh at epoch 15. Both measured builds then started from copies of the current schema-6 state. The completed Markdown and startup series were preserved.

## Reproduction

Use separate disposable directories for both tools and for the inputs. Keep the NuGet cache used by each fixture restore. Use Git's standard line-ending behavior for the platform. Avoid concurrent builds during latency tests.

1. Follow [the package build instructions](syntamark-v4.md#reproduction) at `ac5c8be`. Use `616ac70` for the control. For the Ubuntu build unpack a Git archive onto ext4. Set `RepositoryType=git`, `RepositoryCommit` and `SourceRevisionId` to the full product SHA where Git metadata is absent.
2. Verify the Windows package hash before copying it into the Ubuntu feed. Run `npm run check:vsix` with `SHARPDEPS_CLI_PACKAGE` pointing to the assembled root. Run the release and Syntamark checkers. Install in separate tool directories. Run `node scripts/check-mcp-mutation.js <root-package> 2.0.0` in each environment.
3. Run the commands below from the comparison checkout. Use absolute paths for `old` and `new`. Use new output names. `standalone.py setup` creates the 26-project fixtures. For a paired upgrade test prepare them with the control first.
4. Follow the [client procedure](README.md#client-checks) on a supported VS Code release. Pass the installed Windows DLL under `tools/net11.0/win-x64`. The CLI executable, DLL, workspace and scratch directory must refer to the same test run.

```sh
export PYTHONPATH="$PWD/comparison/v2"
mkdir -p "$run/empty"
python comparison/v2/standalone.py setup "$run/paired" "$old"
python comparison/v2/host_pairs.py starts "$run/paired" "$old" "$new" "$run/starts.jsonl"
python - "$run/paired" "$old" "$new" "$run/sync.jsonl" <<'PY'
from pathlib import Path
from standalone import rounds
import sys
base, old, new, output = map(Path, sys.argv[1:])
rounds(base, [("baseline", old, None), ("candidate", new, None)], output, pairs=8)
PY
python comparison/v2/host_pairs.py edits "$run/paired/plain" "$old" "$new" "$run/post.jsonl"
python - "$run/paired" <<'PY'
from contextlib import closing
from pathlib import Path
import sqlite3, sys
for kind in ("git", "plain"):
    db = Path(sys.argv[1]).resolve() / kind / ".sharpdeps/index.sqlite"
    prior = db.with_name("prior.sqlite")
    prior.touch(exist_ok=False)
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as a, closing(sqlite3.connect(prior)) as b:
        a.backup(b)
PY
python comparison/v2/standalone.py code "$run/paired" "$old" "$new" "$run/code.jsonl"
python comparison/v2/watch.py "$run/watch" "$new"
python comparison/v2/worktree.py "$run/watch" "$run/tree" "$new"
python comparison/v2/worktree_pairs.py "$run/watch" "$run/tree" "$old" "$new" "$run/tree.jsonl"
python comparison/v2/queries.py "$run/query" "$new"
python comparison/v2/fullstack.py "$run/app" "$new"
```

The recorded run called `queries.measure` on the just-restored watch input before adding the worktree. The worktree pairs used the previous prepared base to compare identical database bytes. The timing drivers omit the extra process-memory sampling after the edits. Use the recorded RSS values for memory comparisons.

For Jellyfin use the clean [disposable checkout procedure](README.md#reproduction) and a separately named index inside its `.sharpdeps` directory. Verify `sync --check` reports fresh. The edited driver creates two new SQLite backups there. It restores the tracked file and retains the backups. Run it only on a disposable checkout.

```sh
python comparison/v2/impact_pairs.py "$index" "$old" "$new" "$run/saved.jsonl"
python comparison/v2/edited_impact.py "$index" "$old" "$new" "$run/edited.jsonl"
```

The local archive `.local/sm4/finish/carbon-replay-ac5c8be.zip` contains the original probes, raw timing logs and trial metadata. Git excludes the archive. Its SHA-256 is `b1746e30f165758889ea043d4fa9c0805d8c35faab9aa92f04f6ac8d059c06ec`. The [committed data](carbon-final.json) includes all final distributions and the hashes of the compared artifacts.
