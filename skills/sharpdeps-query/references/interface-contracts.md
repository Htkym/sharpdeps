# Trace an interface in SharpDeps 2.2

Use the Blazor sample to answer “Where does the editor save a draft?”

1. `locate` with `{"queries":["保存"]}` links the section at `drafts.md:8` to `IDraftService`.
2. `inspect` with `{"queries":["IDraftService"]}` shows `BrowserDraftService` and the registration site in `impl_bridge`.
3. `relations` with `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}` finds the caller `LayoutEditor.SaveDraft`.
4. In a trusted workspace, verify the cited lines with `read` and `{"targets":["LayoutEditor.SaveDraft"]}`.

Report the call site separately from the registered implementation. A DI registration alone cannot prove which instance ran.

For a registered consumer, call `relations` with `{"mode":"context_pack","symbol":"IStore.Save","tfm":"net11.0","repos":"app"}`. Check a proposed update with `{"mode":"diff","package":"MyLibrary","repos":"app"}`. Match the resolved binary, framework and candidate contract to the actual call site. Report name-only candidates separately.
