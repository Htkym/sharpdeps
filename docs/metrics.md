# SharpDeps 2.1 sync and watch diagnostics

Start with `sharpdeps sync --check --json`. Use the reported epoch to match results to the saved index. To investigate an update in a trusted, restored workspace, run the following commands with your solution and original build options.

```sh
sharpdeps sync --trusted --target Shop.slnx --json --metrics-directory "$PWD/.sharpdeps/metrics"
sharpdeps sync --check --json
```

For a resident session, start `sharpdeps watch --trusted --target Shop.slnx --metrics-directory "$PWD/.sharpdeps/metrics"` instead. Keep the owner running while you save a file. Record the initial sync, the first save and subsequent saves separately.

**Measure end-to-end latency separately.** An instrumented sync uses the managed path. Adding `--metrics-directory` or `--timeout-seconds` can bypass native standalone Markdown sync. For release comparisons, time the installed command from launch through exit with neither option and no running owner. Record the package, OS, input set, repository state and cache conditions. See [2.1 results and limitations](https://github.com/Htkym/sharpdeps/blob/main/comparison/v2/sharpdeps-2.1.md).

## Output and privacy

Use an absolute directory under the analyzed workspace’s `.sharpdeps` directory.
Other destinations are refused. The destination must also be disjoint from the
running tool payload, the runtime's entire dotnet tree, NUGET_PACKAGES and default
NuGet package caches. Both ancestor and descendant overlap is refused before
creating directories, even when those dependency trees are inside .sharpdeps.
This protects the current reuse proof's SDK/tool/package inputs from the diagnostic
stream itself. The option is forwarded to the shared owner, and requests with different diagnostic destinations are not coalesced.
The owner emits one uniquely named file per actual extraction attempt, not per
waiting client. Watch reconciliation also emits a separate `watch-cycle` run, even when no extraction owner runs.

Existing files are never replaced. Linked output directories and workspace source
subtrees are refused. Output failures do not change indexing or publication results.
An absent file or a file without `run.end` is missing evidence, not a successful run.
No source text, project paths, query text, environment values or exception messages
are recorded. Labels are fixed identifiers. Normal stdout and saved graph diagnostics
are unchanged. This option does not enter selection/input hashes or reuse proofs.

Each record has a run ID, a monotonically increasing sequence and a payload.
`phase` records report inclusive wall time and time excluding directly measured
children. Exclusive time includes uninstrumented work. Nested/lazy phases must not
be added to their parents. Overlapping direct child intervals are unioned before
subtraction. A parent with unfinished children has a null exclusive value. Span IDs
identify repeated/nested phases without recording project identities. CPU,
allocation and GC deltas are process-wide and may include other requests. They are not per-request resource attribution.

## Find the expensive phase

Use `syncMode` from the CLI response to distinguish a no-op, Markdown delta, local C# edit, cascade, full analysis or worktree overlay. The phase file describes work executed for that attempt. Some paths skip phases.

| Phase | Question it helps answer |
| --- | --- |
| `sync.plan`, `input.capture-read-hash` | How much time went into planning and capturing inputs? |
| `semantic.msbuild-open`, `semantic.compilation-get`, `semantic.api-hash` | Did loading projects, compiling them or checking public APIs dominate? |
| `markdown.prepare`, `markdown.identity-project-merge`, `markdown.mentions` | How much time went into parsing and resolving documentation? |
| `writer.project`, `projection.relations` | What did building the saved graph cost? |
| `writer.verify-selection`, `writer.verify-final`, `writer.commit` | How long did input checks and the transaction commit take? |

A `run.end` record reports the outcome of its own attempt. A completed no-op can retain the same epoch. Check `syncMode` and `epoch` together before reporting a publication. An interrupted attempt can leave an incomplete file. See [sync modes and ownership](mcp.md#keep-the-index-current).

## Read attribution and MSBuild progress

A `read` record reports logical stream positions for an instrumented read. Join it to the phase by span ID. Reads of the same file can occur more than once. Missing positions are unknown. Internal compiler reads, child processes and other uninstrumented streams are outside this measurement. The counters cannot establish physical disk traffic or cache hits.

The cold loader supplies a synchronous `IProgress<ProjectLoadProgress>` reporter
to the existing MSBuildWorkspace open call. `reported-duration` records retain the
producer's `Evaluate`, design-time `Build` and `Resolve` elapsed times individually,
without project paths, framework labels or inferred start times. The reporter binds
the owning run directly, so callbacks need no ambient execution context and cannot
be redirected to a later request. No asynchronous `Progress<T>` posting is used;
after reporter disposal, callbacks are ignored. Missing operation reports are null
with `no-progress-event`, invalid elapsed values with `invalid-elapsed`, and unknown
operations with `unsupported-progress-operation`.

These are reported operation durations, not measured child spans or exclusive
wall time. Parallel projects may overlap; never subtract or add them to
`semantic.msbuild-open` or infer a total evaluation wall interval from their sum.
Failure/cancellation can leave an unreported operation unfinished. A warm semantic
update that does not open MSBuild emits no MSBuild progress, not zero evaluation.

## Watch cycles and external resources

A `watch-cycle` has its own run ID, separate from `index.watch-update` owner runs.
It measures the existing settle, input scan, update wait and idle wait without
changing their order, intervals or cancellation. `watch.reconciliation` identifies
full resync (including startup) versus notification; `watch.notifications` reports
the existing native availability; `watch.wakeup` identifies notification versus
periodic resync. An update-wait interval includes admission/waiting and is not the
exclusive extraction cost. Spans are written when they close, so an unfinished
cycle does not establish an idle interval or a successful reconciliation.

A completed cycle means reconciliation and the following wait finished normally.
Stopping during a successful cycle's idle wait yields cancelled. A preceding
reconciliation failure remains failed if stop then cancels idle. Use the separate
owner result and saved epoch to verify publication. No cycle event
changes watcher revision checks, full-resync policy, owner lease or session expiry.

The opt-in [attach-only observer](process-observation.md) records
process RSS, OS lifetime peak working set, process CPU, process-wide cumulative I/O
and DB/WAL byte-length gauges
outside the product. The sampled interval maximum is not an exact interval peak;
OS peak can include pre-attachment work. Size changes are not cumulative writes:
actual DB/WAL bytes written remain null with a fixed reason. Whole-process I/O
counters include other files and non-disk operations and do not satisfy per-file
DB/WAL write acceptance. The observer can tail
these watch-cycle records or retain explicit caller lifecycle/setup markers. It
never launches restore, starts/stops the product, changes SQLite or infers idle
from a lack of updates. Keep its output outside the workspace and dependency trees.

## Coverage and compatibility

No corpus baseline, watch resource cap, overhead
result or performance adoption follows from these collectors. Setup/restore boundaries
require explicit caller markers. Exact per-file DB/WAL writes and exclusive total
MSBuild evaluation wall time are not available from this instrumentation; do not
substitute byte-length deltas or sums of overlapping progress durations. Missing
stages remain absent or explicitly null with fixed reasons, never zero.
Compilation acquisition includes Roslyn lazy work; no syntax retrieval is moved or
added. Caller manifests must separately record commit/binary/corpus hashes, SDK,
configuration, restore/cache state and parallelism before comparing runs.
