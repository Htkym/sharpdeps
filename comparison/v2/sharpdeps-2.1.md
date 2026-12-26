# SharpDeps 2.1.0 measurements

[日本語](sharpdeps-2.1.ja.md) · [Raw samples and hashes](sharpdeps-2.1.json) · [2.0.0 report](carbon-final.md)

The paired benchmarks and package checks met the 2.1 performance targets. We compared local 2.1.0 packages against the published 2.0.0 release on the same machine. A separate test found that saving C# immediately after launch, before the initial sync, can still take over 400 ms. We also saw a tool list take 245.19 ms in a follow-up comparison.

## Windows standalone Markdown sync

| Condition | Workspace | 2.0.0 Median | 2.1.0 Median | 2.1.0 p95 | 2.1.0 over 80 ms |
| --- | --- | --- | --- | --- | --- |
| `standalone.py` | Git | 86.07 | 51.66 | 62.88 | 0/8 |
| `standalone.py` | No Git | 84.32 | 50.29 | 58.55 | 0/8 |
| `idle_pairs.py` | Git | 86.20 | 51.61 | 54.44 | 0/8 |
| `idle_pairs.py` | No Git | 80.29 | 50.17 | 54.00 | 0/8 |

The targets are a median of at most 55 ms and p95 at most 80 ms for each workspace, with no observation above 80 ms in 16 edits. The direct [standalone.py](standalone.py) run passed. The second run, with a CPU check before each pair, also passed.

The Windows sync reads one committed input list and verifies retained files while preparing the Markdown patch. It checks content hashes even when lengths and timestamps match. A watcher event or a mismatch prevents reuse of the earlier verification. The process releases the writer lease and exits after sync.

## First impact query on a saved index

| OS | Workspace | 2.0.0 p95 | 2.1.0 Median | 2.1.0 p95 | 2.1.0 over 5 ms |
| --- | --- | --- | --- | --- | --- |
| Windows | Git | 4.48 | 1.20 | 1.96 | 0/8 |
| Windows | No Git | 4.35 | 1.46 | 2.19 | 0/8 |
| Ubuntu | Git | 4.54 | 1.43 | 2.22 | 0/8 |
| Ubuntu | No Git | 5.39 | 1.53 | 1.95 | 0/8 |

The target is p95 at most 3.5 ms, with no call over 5 ms. This interval begins after tool discovery. The startup table below includes the time spent preparing the index before discovery finishes.

## High-degree symbols in Jellyfin

| Snapshot | Limit | 2.0.0 p99 | 2.1.0 p99 | 2.1.0 Max | 2.1.0 over 5 ms |
| --- | --- | --- | --- | --- | --- |
| Saved | Default | 5.71 | 1.78 | 2.49 | 0/800 |
| Saved | 256 | 4.85 | 2.69 | 5.93 | 1/800 |
| After edit | Default | 2.71 | 1.66 | 6.11 | 1/800 |
| After edit | 256 | 3.07 | 3.49 | 5.72 | 4/800 |

The target is p99 at most 5 ms across 800 calls in each condition. [impact_pairs.py](impact_pairs.py) and [edited_impact.py](edited_impact.py) check both the saved index and the index after a C# edit. The eight-hop search ranks the nearest results first.

The 2,048-byte response truncated 92 of the 100 queries. It retained 506 of the 610 direct hits counted from SQLite edges. The 256-result response retained all 610 ahead of more distant matches. Treat `truncated` as a signal to increase the limit before choosing a test set.

## C# edits and idle memory

| OS | Run | Samples | Median | p95 | Max |
| --- | --- | --- | --- | --- | --- |
| Windows | 2.0.0 MCP | 8 | 520.56 | 533.56 | 533.56 |
| Windows | 2.1.0 MCP | 8 | 237.79 | 267.97 | 267.97 |
| Windows | 2.1.0 `watch` | 8 | 259.82 | 269.33 | 269.33 |
| Windows | 2.1.0 MCP subsequent saves | 20 | 90.03 | 102.50 | 102.93 |
| Ubuntu | 2.0.0 MCP | 8 | 630.91 | 652.10 | 652.10 |
| Ubuntu | 2.1.0 MCP | 8 | 209.02 | 228.61 | 228.61 |
| Ubuntu | 2.1.0 `watch` | 8 | 217.99 | 236.49 | 236.49 |
| Ubuntu | 2.1.0 MCP subsequent saves | 20 | 71.79 | 79.88 | 88.24 |

First edits have a p95 target of 350 ms and a hard limit of 400 ms. Each CLI watch trial starts a fresh owner and verifies a no-op sync, a Markdown edit and restore, then a C# edit and restore. It checks the file hash and the changed call target and waits for a clean shutdown. The automatic MCP watch recorded its first C# save at 289.28 ms on Windows and 313.50 ms on Ubuntu. The subsequent-save rows cover the last 20 of 25 C# saves in this session.

### A C# save immediately after launch

A separate Windows test opened a saved index in a new trusted MCP process. After seven impact queries, we saved C# without first syncing or updating Markdown. We checked the file hash and changed call, then restored the file. The first-edit targets did not hold in this startup window.

| How we detected the update | Starts | Median ms | Max ms | Over 400 ms |
| --- | --- | --- | --- | --- |
| Read the epoch from SQLite | 6 | 402.39 | 458.34 | 4 |
| Call impact continuously until the epoch changes | 6 | 413.69 | 436.97 | 6 |
| Read SQLite during a separate GC and compiler startup comparison | 6 | 385.16 | 791.16 | 2 |

The last row includes only the unmodified release build. In the slowest trial, the tool list also took 245.19 ms. We did not establish the cause. An initial stress run recorded 442.68 ms for the first save (561 impact calls) and 133.97 ms for the restore (139 calls). See `immediate_edits` and `active_user_edits` in the [data file](sharpdeps-2.1.json).

### Idle memory after edits

| OS | Initial idle MB | 0 s MB | 119 s MB | 120 s MB | 121 s MB | 125 s MB | Swap at 120 s MB |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Windows | 5.57 | 252.53 | 237.34 | 1.02 | 24.97 | 25.20 | — |
| Ubuntu | 50.75 | 318.93 | 80.82 | 63.73 | 82.92 | 81.21 | 74.69 |

The initial idle column is the maximum resident size 1.5 seconds after four impact queries in three separate sessions. Subsequent columns sample the same process after the final edit. The targets are under 85 MB after startup and at most 95 MB after 120 idle seconds. The Windows trace also contains working-set readings from [observe-process.ps1](../../scripts/observe-process.ps1).

The session keeps project headers and references, and expires its cached compilations after 120 seconds without edits. It also asks [Windows](https://learn.microsoft.com/en-us/windows/win32/api/psapi/nf-psapi-emptyworkingset) or [Linux](https://man7.org/linux/man-pages/man2/madvise.2.html) to reclaim idle pages. RSS excludes swapped pages. Pages can return to memory on the next request, and the cost depends on the OS and available swap.

## MCP discovery and installed size

| OS | Initialize max | Discovery max | Tools | Schema and instructions (B) | Installed (B) |
| --- | --- | --- | --- | --- | --- |
| Windows | 27.09 | 115.79 | 6 | 4,810 | 38,996,679 |
| Ubuntu | 7.89 | 87.79 | 6 | 4,810 | 39,965,385 |

The initialization target is under 70 ms. The complete discovery target is 180 ms from process launch, including opening the saved index. The six tool definitions occupy 4,246 UTF-8 bytes. The tools/list object adds 10 bytes around the array. The instructions add 554 bytes, for a total of 4,810 out of 5,000 bytes. The installed limit is 40,000,000 bytes per OS.

The table covers the paired runs and installed-package checks. The three additional memory probes had maximum initialization and discovery times of 14.26 and 107.11 ms on Windows, and 26.00 and 162.18 ms on Ubuntu.

An earlier candidate (`65a9b93`) had one Windows startup at 184.41 ms and a first impact query at 11.89 ms. The new candidate prepares the watcher and the graph in parallel. The local endpoint can serve reads while directory registration finishes. A later trial on Ubuntu took 214.19 ms when discovery waited for that registration. For a matching trusted index with no competing writer, all three startup probes on each OS verified the owner's process ID and index path at discovery.

In a separate Windows test we held a copy of the index under an exclusive SQLite lock and confirmed a competing read returned `SQLITE_BUSY`. We released the lock 60, 80, 65 and 70 ms after initialization, alternating the order of the two builds. Discovery took 96.19–253.04 ms on the earlier candidate and 109.97–131.50 ms on the new one, which now sets the [busy timeout](https://www.sqlite.org/c3ref/busy_timeout.html) when opening the connection. All reads returned the expected epoch. This reproduces the effect of contention. The original slow startup had no trace to identify its cause.

For a trusted index on Linux x64, the native launcher handles the handshake and starts reading the impact data while .NET starts. The managed session opens its own transaction and checks the index again. File reads and [read-ahead hints](https://man7.org/linux/man-pages/man2/posix_fadvise.2.html) are part of the elapsed time. An uncached WSL2 start can be slower than a new MCP process on a running system.

One earlier build took 197.49 ms to return the tool list in the first Ubuntu memory probe. We extended the launcher's read-ahead to include host policy, runtime configuration and the libraries loaded by the coordinator. The first probe for this build took 162.18 ms and recorded 18 major page faults through four queries. It read 70.03 MB. We report this observation separately because OS caches and host activity differ between starts.

On Linux x64, we observed a wait in the kernel when the process expanded its [file descriptor table](https://github.com/torvalds/linux/blob/v6.18/fs/file.c#L233-L249). The launcher now requests space during startup by [duplicating](https://man7.org/linux/man-pages/man2/F_DUPFD.2const.html) standard input once, then closing the copy. With process limits of 127 and 256 descriptors, the installed tool served the expected epoch and retained no extra input descriptor at or above 128.

## Checks on the installed clients

Both package installs served 20 concurrent MCP reads and passed the mutation checks. A separate consumer checked Git impact, architecture findings, access restrictions and the saved-file diagnostics. A deliberate type error produced CS0029 and a call replacement produced both an added and a removed call. The main database hash stayed unchanged during inspection.

The Windows compatibility check opened Schema 6 databases built by each version in both readers. Both writers changed and restored a Markdown reference. The application ID and schema version stayed intact, and SQLite quick checks passed.

The installed VSIX passed 8 saved-source cases and 2 trust cases on VS Code 1.149.0. The release script checked the local packages and VSIX with the proposed tag. No package, tag or extension was published.

## Measurement conditions

The release build came from `110434a6f8d86e03968a75d0869d51b2e127d074` on an Intel Core Ultra 7 258V machine with 32 GiB of memory. Windows 11 build 26300 used a ReFS development volume. Ubuntu 26.04.1 used ext4 on WSL2 with 16 GiB of memory. Both ran .NET SDK 11.0.100. These numbers describe this machine, these file systems and these inputs.

Both installations used the same set of five local NuGet packages. The control used the published SharpDeps 2.0.0 packages. The [data file](sharpdeps-2.1.json) contains hashes, individual timings, the qualifying CPU readings, the earlier measurements and the installed extension checks.

The generated solution has 26 projects, 2,029 inputs, 40,109 nodes and 152,705 edges. [Jellyfin at 83d0d0e](https://github.com/jellyfin/jellyfin/tree/83d0d0e7f76e23e2e085c8ff67d28b772d35967d) has 2,404 inputs, 31,088 nodes and 283,648 edges in the 2.1 index. Both syncs reported `Partial`. The timing runs therefore make no claim about exhaustive coverage of either solution. A separate restored C# project required and achieved `CompleteWithinScope`.

The version comparisons use eight pairs with alternating run order. Percentiles use nearest rank, so p95 is the largest observation in a group of eight. Each Jellyfin distribution contains 100 queries per pair. The default and 256-result limits are measured separately. Times are in milliseconds. MB means 1,000,000 bytes.

For the controlled comparison, [idle_pairs.py](idle_pairs.py) waits for three consecutive one-second readings at or below 25% CPU use before each pair. It reads [GetSystemTimes](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-getsystemtimes) on Windows and [`/proc/stat`](https://man7.org/linux/man-pages/man5/proc_stat.5.html) in Ubuntu. Guest CPU readings cannot rule out contention on the Windows host. The wait happens outside both measurements. Every started pair counts, even if CPU demand rises during the run.

[standalone.py](standalone.py) times a new process from launch through exit, with no resident owner. It checks the document hash, epoch, snapshot, symbol identity, line and resolved link after each edit. [host_pairs.py](host_pairs.py) times the first impact call after tool discovery. Its edit sequence begins with an explicit no-op sync and two Markdown changes. [watch.py](watch.py) measures automatic publication through the trusted MCP owner. It performs 25 saves and a restore for Markdown, then the same for C#. It checks each epoch, file hash and changed call, samples memory through 125 seconds and verifies freshness again.

[session_probes.py](session_probes.py) uses the generated non-Git workspace. Run `python session_probes.py memory PLAIN_ROOT INSTALLED_CLI` for three memory samples and `python session_probes.py watch PLAIN_ROOT INSTALLED_CLI` for eight new CLI owners. The second command edits and restores two files. Use a disposable copy of the benchmark workspace with no active watcher.
