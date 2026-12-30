# SharpDeps 2.3 の検索

- 信頼済みの索引で宣言と影響をまとめて調べるときは `relations` に `{"mode":"context_pack","symbol":"OrderStore.Save"}` を渡す。シンボル、ルート、ファイル、見出し、または手元の `locate` で取得した `#ID` を指定できる。抜粋が不要な場合は `change_impact` を使う。両モードでは `depth` と `direction` を省く。オーバーロードは候補の `canonicalKey` で選ぶ。
- HTTP から SignalR までたどるときは、クライアントを起点に `"edgeKinds":["calls_endpoint","maps_route","uses_hub_context"]` を指定する。追加照会の前に、結果内のハブ宣言とルートを確認する。
- 同期時に確認した Interceptor の呼び出し箇所は `"edgeKinds":["intercepted_by"]` で絞る。履歴と実行時の観測は CLI 専用。`relations` に `history`、`scope`、`trace` を渡さない。
- `context_pack` の `evidenceSpan.fileIndex` は `items[fileIndex].evidenceSpan.filePath`、`keyIndex` は `items[keyIndex].evidenceSpan.canonicalKey` を参照する。同じページ内で 0 から数える。
- `generations` と `completeness` を先に確認する。未解析、対象外、鮮度、打ち切りを区別し、候補を確定した呼び出しと混同しない。続きは `nextOffset` を `offset` に渡す。世代が変わったら最初から照会する。
- 世代の差分は `relations` に `{"mode":"diff","from":"before"}`、対象フレームワークの比較は `{"mode":"diff","tfm":"net10.0..net11.0"}` を渡す。横断照会はホストが登録した別名だけを `repos` に指定する。文書と禁止依存の検査は `check_docs` に `{"policy":"rules.json"}` だけを渡す。
- 名前が分からない場合は grep より先に `locate` を使う。日本語の用語やルート、ファイル名から文書と C# の宣言をたどる。`#ID` は同じ世代でのみ使う。
- 名前や ID が分かる場合は `inspect` に 8 件まで渡せる。実装と DI 登録は `impl_bridge`、インターフェイス経由の呼び出しは `calls_via_interface` で確認する。残りの実装は `relations` に `edgeKinds:["implements"]` を指定して調べる。
- 保存後に未同期の C# を調べるには、信頼済みの環境で `inspect` に `{"queries":["OrderStore.Save"],"includeDiagnostics":true}` を渡す。`dirty_diagnostics` にエラー、警告、呼び出し先の増減が表示される。呼び出し元の確認には再同期が必要。
- 呼び出し元は `relations` の `edgeKinds` で絞る。テストも含めるには `includeTests` を使う。最短経路は `to` で到達先を指定し、矢印で方向を確認する。探索の上限は 8 ホップ。
- 呼び出し元が 0 件の場合は `callerEvidence` を確認する。直接の呼び出し元とインターフェイスを介した候補を区別する。動的呼び出しや未解決の呼び出しは例示された箇所を調べ、名前の一致だけで呼び出し先を断定しない。
- 文書間のリンクは `relations` に `edgeKinds:["links_doc"]` を指定してたどる。影響調査ではこのリンクをたどらない。`check_docs` で除外するパスは `excludePrefixes` に、OKF の `raw/` や `archive/` を検査する場合は対象を `pathPrefix` に指定する。
- 変更の影響を調べるには `relations` に `{"mode":"impact","symbols":["OrderStore.Save","src/Orders.cs"]}` を渡す。信頼済みの環境で Git の差分から調べるには `{"mode":"impact","gitDiff":"HEAD"}` を使う。`affectedTests` のクラス名を `--filter-class` に使う前に、`seeds`、`changeScope`、`hops`、`truncated` を確認する。`affectedEndpoints` と `affectedDocs` も確認する。
- `check_docs` に `{"checks":["cycles","di","routes"]}` を渡し、循環を断つ候補、DI 登録、Markdown からの参照がないルートや設定型を表示された箇所で確認する。
- `context_pack` が最新で原文があれば、`evidenceSpan` にあるリポジトリからの相対パスと行番号を引用する。不足する行だけ `read` で取得する。`[stale-lines]` の行番号は引用前に信頼済みの `read` で確認する。`dirty-remapped` と表示された場合は再同期してから呼び出し元を確認する。リンク切れは `check_docs` で調べる。

CLI の同期が `Partial` の場合は、`indexDiagnostic.causes` で件数と代表例を確認する。索引が最新でも未解決の呼び出し先はソースで照合する。

`sync` に `{"checkOnly":true}` を渡して鮮度を確認。作業ツリーの差異を明示し、ビルド前に許可を得る。

[インターフェイスの追跡例](references/interface-contracts.ja.md)
