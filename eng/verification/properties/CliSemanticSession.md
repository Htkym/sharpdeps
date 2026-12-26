# Watch startup and semantic cache ownership

Run `spock check --exact --no-config --no-cache eng/verification/properties/CliSemanticSession.spock` with Spock 0.20.0.

The model covers one writer lease, one startup scan, at most one foreground request and up to two total revision changes.
`current` requires the committed revision and the input content to match the latest request and save.
`retained` prevents an idle callback from releasing a compiler during an update.

| Action | Implementation |
| --- | --- |
| `init`, `prepare` | `CliCoordinator.StartWatch` starts discovery and `CliSemanticSession.Prepare` loads project headers and references. |
| `request`, `save` | `UpdateAsync` and `WatchDirty` advance the desired revision. A content edit touches one file. A membership change forces a fresh inventory. |
| `join` | `Discovery` awaits the shared task. `CoordinatorWatch.ChangesSince` and `Inventory.Refresh` validate its scope. `Acquire` pins the compilation. |
| `discard`, `commit` | `RunBatchesAsync` rejects superseded work before publication. A newer batch can retry. `Adopt` starts the idle timer after publication. |
| `expire`, `close` | `Expire` drops compilations after 120 idle seconds. Owner shutdown drains operations and disposes the session. |

The model treats expiration as an event. It checks safety without a fairness assumption.
It excludes clock accuracy, compiler failures, SQL errors, delivery latency and resource limits.
A newer revision can cancel a periodic plan. Only owner shutdown cancels the underlying startup discovery.
The disabled refresh branch in the fixed model is reachable in `bug_skipped_refresh`.

The three expected counterexamples show what each guard prevents.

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
```
