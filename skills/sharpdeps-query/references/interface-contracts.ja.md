# SharpDeps 2.0 で画面から実装をたどる

Blazor サンプルの「下書き保存」を調べる例です。

1. `locate` に `{"queries":["保存"]}` を渡し、`drafts.md:8` の節から `IDraftService` を見つけます。
2. `inspect` に `{"queries":["IDraftService"]}` を渡します。`impl_bridge` に `BrowserDraftService` と DI 登録の位置が表示されます。
3. `relations` に `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}` を渡します。呼び出し元は `LayoutEditor.SaveDraft` です。
4. 信頼済みの場合は `read` に `{"targets":["LayoutEditor.SaveDraft"]}` を渡し、引用する行を確認します。

呼び出し元と登録済みの実装を分けて報告します。実行時にどのインスタンスが使われたかは、DI 登録だけでは確定できません。
