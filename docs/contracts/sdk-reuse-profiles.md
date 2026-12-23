# SharpDeps 2.0 SDK and compiler input reuse

Keep the .NET 11 SDK available for the Roslyn assemblies shipped with `dotnet-format`. Restore the target with the SDK it selects. A running owner can use only its registered SDK. Restart it if the project switches SDKs.

The schema 6 index stores a compiler recipe per project variant in `projects.build_cache_blob`. It records source inputs, compiler options, references and generators. Changes to the build manifest, assets, metadata references or generator inputs can invalidate the recipe.

| Evidence at sync | Work performed |
| --- | --- |
| Only Markdown changed | Resolve document changes against saved symbols. |
| Reusable compiler inputs and unchanged API hash | Recompile the affected project and reuse unaffected dependents. |
| Changed public signatures or constants | Reconsider dependent projects. |
| Missing or incompatible recipe, changed build inputs or `--full` | Reconstruct compiler inputs through a full analysis. |

Use `sharpdeps sync --trusted --target Shop.slnx --json` with the original configuration to inspect `syncMode` and `epoch`. A cache hit alone says nothing about elapsed time. See the [sync contract](incremental-update-v2.ja.md) and [phase diagnostics](../metrics.md).
