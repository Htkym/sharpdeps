# Review a change with SharpDeps

[日本語](changes.ja.md) · [CLI and MCP](mcp.md) · [VS Code](guide.md)

Start in a trusted workspace with restored dependencies. Sync each repository separately. Comparison commands read saved indexes and local inputs. They never restore packages, check out commits or run builds.

## Get the evidence for one change

Try these commands from [the Blazor example](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1) after running `dotnet restore Demo.slnx` and `sharpdeps sync --trusted`.

```sh
sharpdeps context-pack IDraftService.SaveAsync --trusted
sharpdeps context-pack /editor --trusted
sharpdeps context-pack BrowserDraftService --trusted --edge-kind calls_endpoint --edge-kind maps_route --edge-kind uses_hub_context
```

`impact` lists evidence. `context-pack` adds source excerpts. The first example shows the interface, the implementation and the caller. The last example follows the client through `POST /api/drafts` to the `DisplayHub` declaration and the `/display` mapping. If you already know the endpoint, use `sharpdeps context-pack /api/drafts --trusted --edge-kind uses_hub_context` to find the hub.

Use a symbol, a documentation ID, a workspace-relative path or a returned `canonicalKey`. For overloaded methods, copy the exact ID from `errors[0].choices` in the JSON response. Use `--project` and `--tfm` to narrow the scope. You can pass an ID from `locate` directly to `sharpdeps context-pack "#27" --trusted` or `sharpdeps impact "#27" --trusted`. Quote the ID in your shell. It identifies an item in the current local index generation. Run `locate` again after a sync.

Read `generations` and `completeness` before interpreting a result. A fresh index can have partial coverage. Check `partialReasons`, `unresolved`, `excludedProjects` and `truncatedCounts` even when the result is empty. If `retry` says `ANALYSIS_GENERATION_CHANGED`, repeat the whole query.

`--max-chars` limits the serialized items to 16,000 characters by default, up to 100,000. Coverage stays outside this budget. SharpDeps prioritizes declarations and changes, direct uses, tests and benchmarks, candidates, then documentation. Excerpts share overlapping lines and show up to twelve lines per site. Use `--offset` with `completeness.nextOffset` and compare the generation IDs across pages. Use `read` to expand a location.

## Compare two points in time or two target frameworks

```sh
sharpdeps snapshot before --trusted
# Edit the code, then refresh the index.
sharpdeps sync --trusted
sharpdeps diff --from before --trusted
sharpdeps snapshot after --trusted
sharpdeps diff --from before --to after --trusted --json
sharpdeps context-pack IDraftService --from before --trusted
```

Labels identify immutable files under `.sharpdeps/snapshots/` in this workspace. Start a label with a letter or digit. Use up to 64 ASCII letters, digits, periods, hyphens or underscores. When HEAD exists, the label records that commit alongside any indexed working tree changes. Use a new label when HEAD or the index generation changes. Repositories without a first commit can save snapshots too. Keep the files private because they contain signatures and source locations.

The diff compares public contracts, calls, registrations, routes and cycles. Moving a declaration down a few lines produces no change. `relatedDocuments` identifies text to review. A mention alone cannot prove a documentation error. Use `--limit` to change the per-list limit of 200.

For a project targeting both frameworks, run `sharpdeps diff --tfm net10.0..net11.0 --trusted --json` after syncing both variants. `notApplicable` identifies a single-target project. `notAnalyzed` marks a missing comparison. Inspect generated declarations and their partial declarations by symbol or generated path. Roslyn records `intercepted_by` during sync when it identifies the replacement method for a call site. Query that edge with `--edge-kind intercepted_by` in `relations`, `impact` or `context-pack`. These queries use the saved edge without recompiling the project to discover interceptors.

In an MCP `context_pack` response, `items[i].evidenceSpan` can refer to earlier items on the same page. If `fileIndex` is present, use `items[fileIndex].evidenceSpan.filePath`. For `keyIndex`, use `items[keyIndex].evidenceSpan.canonicalKey`. Both indexes start at zero and may refer to different items. The CLI keeps `filePath` and `canonicalKey` in each span.

## Check consumers before publishing a package

Run the first two commands in the library repository. Replace the paths with absolute paths to trusted, indexed consumers. Run the last command in a consumer with a candidate package under its root.

```sh
sharpdeps diff --package MyLibrary --repo app=/work/App --repo tests=/work/Tests --trusted
sharpdeps context-pack 'M:MyLibrary.Reader.Read(System.String)' --repo app=/work/App --tfm net11.0 --trusted
sharpdeps diff --package MyLibrary --candidate artifacts/MyLibrary.3.0.0.nupkg --trusted --json
```

Register up to three consumers. `--repos app,tests` selects registered aliases. SharpDeps reads each consumer's restored compile assets, verifies the reference binary and matches exact API uses by framework. An archive supplies its nearest reference assembly or library. Local source represents an unpublished candidate.

The package diff reports changed APIs with matching static uses. Check `currentResolved`, `candidateApi`, `sourceCompatibility` and `binaryCompatibility`. A changed optional default can affect recompiled code while an existing binary retains its old value. A removal can break both. `review` requires a compatibility check. Use `impact` with the old documentation ID and the same package options to inspect one removed overload.

When calls share the same package change, `impact` and `context-pack` include the details once per page. If a call has a `changeIndex`, look up `items[changeIndex].change` in the same response. Indexes start at zero. If an overload disappears but another may still bind on recompilation, the source compatibility result is `review`.

## Check examples and new dependency violations

Create `rules.json` under the workspace root. Replace the project, target framework and dependency names with the ones in your solution.

```json
{
  "examples": { "project": "Library/Library.csproj", "tfm": "net11.0" },
  "forbid": [
    { "scope": "namespace", "from": "Domain", "to": "Infrastructure", "transitive": true },
    { "scope": "project", "from": "App", "to": "Data" }
  ],
  "baseline": []
}
```

Run `sharpdeps check --policy rules.json --trusted --json`. You can omit either `examples` or `forbid`. Copy accepted dependency violations’ `key` values into `baseline`. Existing violations stay visible. Direct dependencies are the default.

SharpDeps compiles `cs`, `csharp` and `c#` fences without executing them. Examples use the selected target framework’s project references, implicit imports and `global using` directives that are accessible from outside the project. A `VerifiedStatic` compiler error points to the original heading and line, including examples inside lists or quotes. The policy skips documents without fences and leaves ordinary prose matches in the search index.

For an OKF note, put each source’s unique string ID in `sources[].id`. Only an exact, case-sensitive match allows `[^id]` without a local footnote definition. Missing and ambiguous IDs retain the `LMD031` warning.

Exit 0 means no new verified violations. Exit 1 indicates new violations. Check exit 2 for invalid arguments, 3 for a missing index, 4 for incomplete analysis and 5 for a trust failure.

## Add history or runtime observations

Use the CLI for these optional inputs. MCP `relations` reads saved evidence without invoking Git history or importing traces.

```sh
sharpdeps impact OrderStore.Save --history HEAD~20..HEAD --scope src --trusted
sharpdeps impact OrderStore.Save --trace .sharpdeps/observations.json --trusted
```

History adds co-changed files and supporting commits as candidates. The query ignores whitespace-only changes, moves and large edits. Use an explicit range and directory. SharpDeps considers up to 500 commits in that directory and reports when it reaches the limit.

Supply a normalized EventPipe or OpenTelemetry summary as JSON. Use the indexed project output from a clean Git checkout. Replace the placeholders with the actual commit, module version ID and method ID.

```json
{
  "source": "OTel",
  "scope": "checkout smoke test",
  "commit": "<full Git SHA>",
  "project": "App/App.csproj",
  "tfm": "net11.0",
  "assembly": "App/bin/Debug/net11.0/App.dll",
  "mvid": "<assembly MVID>",
  "observations": [{ "symbol": "M:App.Checkout.Submit", "samples": 3 }]
}
```

The source must be `OTel` or `EventPipe`. SharpDeps checks the output path, assembly, framework, embedded commit and MVID. A mismatched or unverifiable build fails the query. `RuntimeObserved` preserves the observation scope. Sample counts describe observations. Static paths remain visible even when no sample covered them.
