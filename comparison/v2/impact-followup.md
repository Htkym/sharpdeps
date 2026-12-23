# Impact queries and Windows startup

This intermediate comparison informs the [final V2 decision](carbon-final.md). See [impact arguments](../../docs/mcp.md#select-tests-after-an-edit) for the shipped interface.

**Keep the graph changes in `616ac7074175046ac7e8af57752c9e3d4c401959`.** On Jellyfin, the median fell in 11 of 12 rounds with the default response budget and in all 12 with `limit=256`. Every one of the 2,400 measured requests in the running host took at most 5 ms. Two of 12 first requests exceeded 5 ms.

The Windows Native AOT MCP prototype improved startup but delayed updates, used more memory and missed the 5 ms limit after a save. The Windows file verification prototype increased both standalone medians. Neither prototype ships.

The [sample file](impact-followup.json) contains the timings, order, target IDs, hashes, thresholds and package checks. The [earlier measurements](syntamark-v4.md) remain the record for `4263be2`. The three trials used Syntamark 4.0.1. Only the graph traversal, impact output collection and their tests changed in the product. The CLI, query contracts and schema remain unchanged.

**The release check still fails on Windows.** Discovery after a fresh installation took 297.24 ms against 180 ms. The selected build also exceeded the standalone Markdown limit on two of 16 edits. See [product checks](#product-checks) for the scope of the remaining gaps.

## Conditions

The Windows tests ran on an Intel Core Ultra 7 258V with Windows build 26300 and .NET SDK 11.0.100. Ubuntu 26.04.1 ran on WSL 2 with ext4 and SDK 11.0.101. Each comparison used Release installations from separate directories, with the same NuGet cache per OS. Times are in milliseconds. The tables use the arithmetic median, nearest-rank p95 and a strict count above each limit. The sample file also includes minima.

The [2,029-input fixture](verify.py) represents the unavailable DigitalSignage solution. It has 26 projects, 40,109 analysis nodes and 152,705 edges. The [Jellyfin revision](https://github.com/jellyfin/jellyfin/tree/83d0d0e7f76e23e2e085c8ff67d28b772d35967d) has 41 projects and 2,404 inputs. We reused its epoch 32 index with 31,088 analysis nodes and 283,592 edges.

## Jellyfin impact

[GraphQuery](../../analyzer/src/SharpDeps.Index/IndexReader.Graph.cs) assigns IDs to unique output labels within each group and generation. The group is part of the key. A bit per label identifies duplicates and a duplicate at the limit does not imply truncation. A fresh query still computes the result order.

[The graph cache](../../analyzer/src/SharpDeps.Index/CsrGraphCache.cs) uses direction flags to skip lookups for vertices without changes. A direct path discovered after an implementation path can expose more implementations, overrides or containing types. The traversal revisits these edges and preserves the member expansion caused by a self-reference. Jellyfin's saved graph had no pending overrides. The [index tests](../../analyzer/tests/SharpDeps.Index.Tests/IndexStoreTests.cs) compare sparse replacements against a compacted graph and cover promotion, cancellation and overlapping traversals.

### First comparison

The initial change became `51c0d7217aced6ef011dd949e6e6b43ab55b617f`. It had a lower default median in seven of eight pairs. The maximum increased by 1.08 ms and neither build had a request over 5 ms in the measured sweeps.

| Build | Limit | Median | p95 | Max | Over 5 ms |
| --- | --- | ---: | ---: | ---: | ---: |
| `4263be2` | Default | 1.40 | 2.00 | 3.91 | 0/800 |
| `4263be2` | 256 | 1.52 | 2.17 | 4.02 | 0/800 |
| `51c0d72` | Default | 1.24 | 1.79 | 4.99 | 0/800 |
| `51c0d72` | 256 | 1.33 | 1.93 | 3.22 | 0/800 |

A separate GC trace covered the first four calls and the first 65 default queries. The eighth ranked query took 4.80 ms. A 2.74 ms suspension overlapped that call. This trace cannot establish the cause of the earlier 46.42 ms sample, which occurred at rank 60 after edits.

### Single revision

The revision reuses the traversal's visited array, about 27 KB per Jellyfin query. Each caller takes exclusive possession and clears the array on completion. A failed traversal drops its buffer. A separate diagnostic run with the same inputs recorded 5,905 KiB allocated and 1.36 ms of GC pauses, down from 7,728 KiB and 3.47 ms. These are process totals with the diagnostic hook.

The product comparison used all six orders of the three builds, twice. Each build ran the default sweep first in six rounds and the extended sweep first in six. Every session started with four requests for ranks 101–104. Both sweeps then visited the top 100 non-test symbols by incoming degree. The driver required identical response text for all 204 inputs across all sessions, including order, epoch, escaping and truncation. The original comparison and the revision produced the same response digest.

| Build | Limit | Median | p95 | Max | Over 5 ms | Rounds with lower median than `4263be2` |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| `4263be2` | Default | 1.41 | 2.08 | 4.09 | 0/1200 | — |
| `4263be2` | 256 | 1.50 | 2.23 | 3.70 | 0/1200 | — |
| `51c0d72` | Default | 1.28 | 1.93 | 6.05 | 3/1200 | 12/12 |
| `51c0d72` | 256 | 1.39 | 2.08 | 6.10 | 2/1200 | 12/12 |
| `616ac70` | Default | 1.28 | 2.02 | 4.53 | 0/1200 | 11/12 |
| `616ac70` | 256 | 1.35 | 2.02 | 3.67 | 0/1200 | 12/12 |

The default maximum increased from 4.09 to 4.53 ms against the control. The revision's default p95 also exceeded the first change's 1.93 ms. We kept the revision for the consistent median gains against the control and the absence of misses in both measured sweeps. The original stricter requirement to improve every maximum and miss count was not met.

Order matters. On the selected build, the default median was 1.34 ms when run first and 1.23 ms when run second. For 256 the values were 1.37 and 1.33 ms. The results do not support attributing the full historical gap to response capacity.

The first request in each session is separate from the 100-symbol sweeps. Total time starts before spawning the process and includes initialization, discovery and the first answer.

| Build | First median | p95 | Max | Over 5 ms | Discovery median | Total median |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `4263be2` | 3.91 | 5.30 | 5.30 | 1/12 | 100.29 | 104.55 |
| `51c0d72` | 3.68 | 4.57 | 4.57 | 0/12 | 101.48 | 105.31 |
| `616ac70` | 3.62 | 5.06 | 5.06 | 2/12 | 103.05 | 106.98 |

The two misses in the selected build took 5.0105 and 5.0622 ms. The earlier [post-edit Jellyfin sweep](syntamark-v4.md#application-and-repository-results) had 23 misses in 100. These repeated sessions used a fixed saved graph. They do not replace that post-edit measurement.

## Windows MCP prototype

The prototype ran `McpHost.RunAsync` in the Windows Native AOT launcher. It used the shared index reader, wrote query JSON with `Utf8JsonWriter` and removed Windows ReadyToRun images for Index and MCP. Impact already used `Utf8JsonWriter`. The original launcher enters `hostfxr_main_startupinfo` once. We found no evidence for two CoreCLR startups.

An empty workspace could defer managed execution until a mutation. An existing trusted index requires [startup reconciliation and continuous monitoring](../../docs/contracts/saved-input-watch-v1.ja.md). The prototype started the existing managed owner for this work. It also delegated dirty source remapping and document refresh. It did not achieve the proposed restriction of loading managed code only for a Roslyn update.

The first packaging attempt passed an empty input list to Crossgen2. The next build failed at `locate` after the first sync. A missing compiler reference caused `FileNotFoundException`, reported as `ROOT_ACCESS_DENIED`. Providing Roslyn references to the native compiler fixed the failure without changing access checks. The comparisons used that corrected package.

### Fresh processes

In six alternating pairs on an empty workspace, discovery fell from 63.49 ms to 11.40 ms. The maxima were 76.14 and 15.71 ms. Neither host created an index during discovery. These runs reused installed tools. The separate installation check appears below.

The next table uses the existing 2,029-input index. The first request asked about `Area25.Device25.Normalize`. Each reply included the expected test class, endpoint and 26 documents. The answer occupied 471 bytes at epoch 17. The Windows pairs compare the selected build with its native MCP prototype. The Ubuntu pairs compare the earlier release candidate with the selected build.

| System | Build | Source | Median | p95 | Max | Over 5 ms | Discovery median | Total median |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Windows | `616ac70` | Git | 3.74 | 5.30 | 5.30 | 1/6 | 97.68 | 101.68 |
| Windows | Native MCP | Git | 0.82 | 1.06 | 1.06 | 0/6 | 25.13 | 26.23 |
| Windows | `616ac70` | Non-Git | 3.80 | 4.52 | 4.52 | 0/6 | 95.97 | 99.76 |
| Windows | Native MCP | Non-Git | 0.85 | 1.40 | 1.40 | 0/6 | 25.82 | 26.89 |
| Ubuntu | `4263be2` | Git | 4.11 | 5.60 | 5.60 | 1/5 | 88.32 | 92.28 |
| Ubuntu | `616ac70` | Git | 3.70 | 4.25 | 4.25 | 0/5 | 87.81 | 91.30 |
| Ubuntu | `4263be2` | Non-Git | 4.44 | 5.46 | 5.46 | 1/5 | 85.14 | 89.67 |
| Ubuntu | `616ac70` | Non-Git | 3.32 | 4.49 | 4.49 | 0/5 | 88.48 | 91.82 |

Process exit took longer with the prototype. From spawn through one answer and shutdown, the Git median rose from 126.66 to 182.04 ms. The non-Git median rose from 126.35 to 186.20 ms. The smaller parent process alone does not capture the cost of the owner.

### Saved edits and memory

Six alternating Windows pairs on the non-Git fixture each started a new trusted host. Each host synchronized once, changed and restored one guide, then changed and restored a method body. Each save checked the epoch, 2,029 files, the saved hash and the expected binding or call. The client queried impact immediately after publication and again on the same generation.

| Operation | Build | Median | p95 | Max | Over limit |
| --- | --- | ---: | ---: | ---: | ---: |
| Initial no-op | `616ac70` | 98.44 | 106.44 | 106.44 | — |
| Initial no-op | Native MCP | 229.84 | 234.31 | 234.31 | — |
| First guide edit (80 ms) | `616ac70` | 175.38 | 189.87 | 189.87 | 6/6 |
| First guide edit (80 ms) | Native MCP | 186.51 | 190.34 | 190.34 | 6/6 |
| Guide restore (80 ms) | `616ac70` | 27.30 | 32.35 | 32.35 | 0/6 |
| Guide restore (80 ms) | Native MCP | 27.60 | 39.20 | 39.20 | 0/6 |
| First C# edit (400 ms) | `616ac70` | 516.58 | 560.78 | 560.78 | 6/6 |
| First C# edit (400 ms) | Native MCP | 565.71 | 689.92 | 689.92 | 6/6 |
| C# restore (400 ms) | `616ac70` | 150.16 | 160.28 | 160.28 | 0/6 |
| C# restore (400 ms) | Native MCP | 160.10 | 328.82 | 328.82 | 0/6 |
| After save (5 ms) | `616ac70` | 0.83 | 1.09 | 1.17 | 0/24 |
| After save (5 ms) | Native MCP | 4.09 | 4.67 | 5.07 | 1/24 |
| Repeat impact (5 ms) | `616ac70` | 0.72 | 1.36 | 1.54 | 0/24 |
| Repeat impact (5 ms) | Native MCP | 0.68 | 0.83 | 0.88 | 0/24 |

The writer prepared its own query cache after a commit. The native reader still had to load the new generation. Median combined working sets after the initial sync rose from 56.60 MB to 80.79 MB. After the C# edits they rose from 186.11 MB to 197.85 MB. These figures sum the two processes where applicable and can include shared pages twice. The installed prototype occupied 39,524,947 bytes. Its startup gains came with higher memory use and slower first queries after publication, including one 5.07 ms response.

## Windows standalone Markdown

Each of eight pairs per tree edited `Guide0.md` and restored its original bytes. The runs alternated the two tools and the order of Git and non-Git trees. The timer covered a new `sharpdeps sync --trusted --quiet --json` process through exit, with no resident owner. Each invocation checked a new epoch and snapshot ID, all 2,029 inputs, SHA-256, the mention on line 93 and a separate CLI relation lookup. Both final manifest and document signatures matched their originals.

The prototype shared directory checks across concurrent batches and stopped walking each relative path at the workspace root. It retained checks above the root and batch-end checks. It requested one extra byte from [ReadFile](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-readfile), handled short reads and checked attributes and length on the same handle with [GetFileInformationByHandle](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getfileinformationbyhandle). The handle retained [FILE_FLAG_OPEN_REPARSE_POINT](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew) and shared read, write and delete access. A diagnostic build detected append and truncation between the read and metadata check. It rejected a directory replaced by a link before batch completion.

| Source | Build | First | Median | p95 | Max | Over 80 ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Git | `616ac70` | 120.99 | 74.20 | 120.99 | 120.99 | 1/8 |
| Git | Input trial | 114.19 | 75.09 | 114.19 | 114.19 | 2/8 |
| Non-Git | `616ac70` | 84.06 | 71.78 | 84.06 | 84.06 | 1/8 |
| Non-Git | Input trial | 73.73 | 74.88 | 84.31 | 84.31 | 1/8 |

The first sample remains in each distribution. The prototype won five of eight Git pairs and three of eight non-Git pairs. Both medians increased and the number of misses rose from two to three. The product retains the existing handle attribute check, EOF read and directory validation. Earlier [length and path trials](syntamark-v4-measurements.json) remain under `development.standalone` as G39 and G44.

The earlier `4263be2` run measured 150.05 and 139.54 ms. The standalone verification code did not change in `616ac70`. The difference between those sessions cannot be attributed to the graph change. Both current medians meet 80 ms, with two first-call misses. No current sample met 50 ms.

## Product checks

| Check | Result |
| --- | --- |
| Windows installation | 39,608,968 bytes from the assembled feed. The [installed mutation check](../../scripts/check-mcp-mutation.js) passed synchronization, 20 concurrent reads and CLI agreement for four tools. Its final discovery assertion failed at 297.24 ms against 180 ms. The rejected native build took 84.90 ms on the same check. |
| Ubuntu installation | 38,231,045 bytes. Discovery took 36.27 ms. The fresh idle host used 36,085,760 bytes. Loaded RSS reached 329,191,424 bytes, above 40 MB if applied after loading. All 20 concurrent reads and the cross-client checks passed. |
| Ubuntu dirty edits | Twenty edits returned the current line and text each time. Maxima were 0.97 ms for read, 1.11 ms for inspect, 0.59 ms for symbol impact and 4.51 ms for file impact. |
| Worktree and VSIX | On Ubuntu, three overlay impact answers matched `4263be2` byte for byte. The base and overlay database hashes stayed unchanged. On Windows the VSIX CLI payload and the installed tool matched the earlier CLI for a symbol, a file and a limited result. Both MCP entry points returned the same three answers. |
| Distribution | The five NuGet packages total 23,753,705 bytes. The VSIX is 8,912,607 bytes. The offline set including the skill ZIP totals 32,669,497 bytes. It exceeds 30 MB if counted as one download. Both OS package checks matched the 24 portable files and the pinned Syntamark assembly. |
| Tests | The selected Windows Release checks passed 57 index tests, four graph CLI tests and 36 MCP and fixed replay tests. The file trial passed 57 index tests, 33 Markdown delta tests and three diagnostic interleavings. The MCP trial also passed its 36 managed tests. Counts overlap. |
| Source size | Against [the v1 baseline](syntamark-v4.md#source-size-against-v1), product C# fell 33.26% to 1,145,763 bytes. Analysis and query code fell 35.52% to 610,516 bytes (596.21 KiB), 10,516 bytes above 600,000. Including tests and fixtures, all tracked C# fell 28.78% by bytes and 29.90% by lines. Both broader measures fall short of 30%. |

The CLI and VSIX checks used the assembled feed with the Windows archive from the paired runs. The Windows staging feed had a different root metadata archive and installed 39,609,177 bytes. Both feeds used the same Windows runtime archive, SHA-256 `dc00ea815b5451b04a9226ffd881bb3e329534235dec2778711a29c705738a64`. The Ubuntu build reported CS8012 for Microsoft.Build. Test builds retained xUnit analyzer warnings.

The previous [migration, guide, DI, full-stack, client and UI evidence](syntamark-v4.md#results-against-the-proposal) remains scoped to its original build. This pass checked the changed graph and packages. It did not rerun the VS Code UI or the instruction-free client. The earlier standalone C# exceptions, preserved-time edits and first-save misses remain open. No hosted workflow ran.

## Reproduction

Build each revision using the [Release packaging steps](syntamark-v4.md#build-the-local-feed). Use independent installation directories and a fixed package cache. The first graph package was built from the source later committed as `51c0d72`. Its NuGet metadata names the then-current HEAD, `406cafc`. The selected Windows package was built at `616ac70`, and Ubuntu used an archive of that commit. The two experimental Windows packages also name `616ac70` in their metadata. Use the runtime archive hashes under `windows_trials` to distinguish them.

Follow the [Jellyfin fixture steps](syntamark-v4.md#verify-applications-and-clients) once to obtain a saved index. Run the following from the reporting checkout. Supply absolute paths to the installed tools and to that same index. Use new output paths.

```sh
python -B comparison/v2/impact_pairs.py "$index" "$control" "$first" initial.jsonl
python -B comparison/v2/impact_pairs.py "$index" "$control" "$selected" revision.jsonl "$first"
```

Here `control` is `4263be2`, `first` is `51c0d72` and `selected` is `616ac70`. The driver checks the pinned revision and every response. Do not combine the distributions from the two experiments.

Use [standalone.py](standalone.py) to prepare a new fixture outside Git. For the standalone trial, call `rounds` with eight pairs. For Ubuntu use `first_impact` on the same index for both builds, then [measure](queries.py) on the non-Git tree. Run `node scripts/check-mcp-mutation.js <root-nupkg> 2.0.0` once per assembled installation check.

The rejected prototypes and their Windows drivers are preserved locally in `.local/sm4/carbon/trials-616ac70.zip`. The sample file records the archive and patch hashes. Apply each patch separately to a disposable copy of `616ac70` and build it on Windows. The native MCP trial uses `M3/trial.patch`. The input trial uses `S1/trial.patch`. Set `PYTHONPATH` to the reporting checkout's `comparison/v2` directory. The drivers accept a fixture, the selected executable, the trial executable and a fresh JSONL path. Use the fixture parent containing `git` and `plain` for `mcp_starts.py` and `standalone_check.py`, and its `plain` child for `mcp_edits.py`. Create an empty sibling named `empty` next to the fixture parent for discovery.
