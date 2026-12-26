# Watch startup and semantic cache ownership

Run `spock check --exact --no-config --no-cache eng/verification/properties/CliSemanticSession.spock` with Spock 0.20.0.

The model covers one writer lease, one startup scan, at most one foreground request and up to two total revision changes.
`current` requires the committed revision and the input content to match the latest request and save.
`retained` prevents an idle callback from releasing a compilation during an update.
`fresh_compilation` keeps the published compilation available until its own idle interval has elapsed.

| Action | Implementation |
| --- | --- |
| `init`, `prepare` | `CliCoordinator.StartWatch` starts discovery and `CliSemanticSession.Prepare` loads project headers and references. Once preparation completes, it schedules page reclamation after 500 ms of inactivity. |
| `request`, `save` | `UpdateAsync` and `WatchDirty` advance the desired revision. A content edit touches one file. A membership change forces a fresh inventory. |
| `join` | `Discovery` awaits the shared task. `CoordinatorWatch.ChangesSince` and `Inventory.Refresh` validate its scope. `Acquire` pins the compilation. |
| `discard`, `commit` | `RunBatchesAsync` rejects superseded work before publication. A newer batch can retry. `Adopt` schedules the remaining idle interval after publication. A pinned edit counts from `Acquire`. |
| `idle_interval_passed`, `expire`, `close` | `Expire` rechecks the current deadline under the session lock. A late callback from preparation must respect the 120-second compilation lifetime. The Linux page reclamation request at 60 seconds retains the compilation and leaves the model state unchanged. Owner shutdown drains operations and disposes the session. |

The model starts in discovery. The native watcher is already active while initial reads can defer the inventory task. A save or foreground request ends that delay. The model treats expiration as an event. It checks safety without a fairness assumption.
It excludes clock accuracy, compiler failures, SQL errors, delivery latency and resource limits.
A newer revision can cancel a periodic plan. Only owner shutdown cancels the underlying startup discovery.
The disabled refresh branch in the fixed model is reachable in `bug_skipped_refresh`.

The fixed model covers 260 states. The four expected counterexamples show what each guard prevents.

```mermaid
stateDiagram-v2
    [*] --> Discovering
    Discovering --> Edited: save during startup
    Edited --> OldInputs: join without refreshing the file
    OldInputs --> Stale: publish old content
    Discovering --> Building: join with current inputs
    Building --> Superseded: foreground request
    Superseded --> Stale: publish without checking revision
    Building --> Released: expire while the writer holds the compiler
    Discovering --> Prepared: prepare headers and arm the 500 ms timer
    Prepared --> Compiling: accept an edit
    Compiling --> Fresh: publish the compilation
    Fresh --> ReleasedEarly: old timer skips the 120 s deadline check
```
