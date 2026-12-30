# SharpDeps 2.3 で画面から実装をたどる

Blazor サンプルの信頼済み索引では、`relations` に `{"mode":"context_pack","symbol":"下書き保存"}` を渡します。`documents_symbol` の項目がサービスの宣言を指します。結果が最新なら、返された原文を引用できます。

エディターからの呼び出しを順にたどる場合は、次の手順を使います。

1. `locate` に `{"queries":["保存"]}` を渡し、`drafts.md:8` の節から `IDraftService` を見つけます。
2. `inspect` に `{"queries":["IDraftService"]}` を渡します。`impl_bridge` に `BrowserDraftService` と DI 登録の位置が表示されます。
3. `relations` に `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}` を渡します。呼び出し元は `LayoutEditor.SaveDraft` です。
4. 信頼済みの場合は `read` に `{"targets":["LayoutEditor.SaveDraft"]}` を渡し、引用する行を確認します。

呼び出し元と登録済みの実装を分けて報告します。実行時にどのインスタンスが使われたかは、DI 登録だけでは確定できません。

変更後の利用箇所を調べるときは、`relations` に `{"mode":"context_pack","symbol":"IStore.Save","tfm":"net11.0","repos":"app"}` を渡す。`app` は起動時に登録した別名を使う。更新候補は `{"mode":"diff","package":"MyLibrary","repos":"app"}` で調べる。解決済みのバイナリ、対象フレームワーク、候補の API と実際の呼び出し行を照合し、名前が同じだけの候補は分けて報告する。
