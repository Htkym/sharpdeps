# 変更の影響を調べる

[English](changes.md) · [CLI と MCP](mcp.ja.md) · [VS Code](guide.ja.md)

信頼できる作業ディレクトリで依存関係を復元し、リポジトリごとに同期してください。比較コマンドは保存済みの索引とローカルの入力を読みます。復元、チェックアウト、ビルドは行いません。

## 変更箇所と呼び出し元をまとめて確認する

[Blazor のサンプル](https://github.com/Htkym/sharpdeps/tree/main/comparison/fixture-v1)で `dotnet restore Demo.slnx` と `sharpdeps sync --trusted` を実行してから試せます。

```sh
sharpdeps context-pack IDraftService.SaveAsync --trusted
sharpdeps context-pack /editor --trusted
sharpdeps context-pack BrowserDraftService --trusted --edge-kind calls_endpoint --edge-kind maps_route --edge-kind uses_hub_context
```

`impact` は根拠の一覧を返します。`context-pack` にはソースの抜粋も入ります。最初の例ではインターフェイスの宣言、実装、呼び出し元を確認できます。最後の例では、クライアントから `POST /api/drafts` を経て、`DisplayHub` の宣言と `/display` の登録箇所までたどれます。エンドポイントが分かっていれば、`sharpdeps context-pack /api/drafts --trusted --edge-kind uses_hub_context` でハブを調べられます。

シンボル名、ドキュメント ID、作業ディレクトリからの相対パス、結果の `canonicalKey` を指定できます。オーバーロードの候補が複数ある場合は、JSON の `errors[0].choices` から目的の ID を選んでください。`--project` と `--tfm` で範囲を絞れます。`locate` で得た番号は `sharpdeps context-pack "#27" --trusted` や `sharpdeps impact "#27" --trusted` のように、引用符で囲んで直接渡せます。番号は手元の索引の同じ世代でのみ有効です。同期した後は `locate` で取り直してください。

結果が空でも `generations` と `completeness` を確認してください。索引が最新でも解析できなかった範囲が残ることがあります。`partialReasons`、`unresolved`、`excludedProjects`、`truncatedCounts` に理由と範囲が入ります。`retry` が `ANALYSIS_GENERATION_CHANGED` なら、照会中に世代が変わったので最初から照会し直します。

`--max-chars` は JSON の項目一覧に対する文字数の上限です。既定は 16,000 文字、最大は 100,000 文字です。鮮度や未解決の範囲は別枠で返します。変更と宣言、直接の利用箇所、テストとベンチマーク、確認候補、文書の順に並びます。抜粋では重複する行をまとめ、各箇所で最大 12 行を表示します。続きは `completeness.nextOffset` を `--offset` に渡し、前のページと世代が一致することを確認してください。前後の行を読むには `read` を使います。

## 変更前後や対象フレームワークを比較する

```sh
sharpdeps snapshot before --trusted
# コードを変更して索引を更新します。
sharpdeps sync --trusted
sharpdeps diff --from before --trusted
sharpdeps snapshot after --trusted
sharpdeps diff --from before --to after --trusted --json
sharpdeps context-pack IDraftService --from before --trusted
```

スナップショットは `.sharpdeps/snapshots/` に保存します。世代や HEAD が変わったら新しいラベルを使います。ラベルは英数字で始め、半角英数字、ピリオド、ハイフン、アンダースコアを合わせて 64 文字以内で指定します。初回コミット前から保存できます。HEAD があればコミット欄に記録し、比較には同期済みの未コミット変更も含めます。ファイルにはシグネチャやソースの位置が入るので、公開範囲に注意してください。

公開 API、呼び出し、DI 登録、ルート、循環依存の差を調べます。行の移動だけでは差分は出ません。`relatedDocuments` は見直し候補の文書です。本文にシンボル名があるだけでは記述の誤りとは判定できません。各一覧の既定の上限は 200 件です。`--limit` で変更できます。

複数のフレームワークを対象とするプロジェクトでは、両方を同期した後で `sharpdeps diff --tfm net10.0..net11.0 --trusted --json` を実行します。`notApplicable` は単一ターゲット、`notAnalyzed` は比較に必要な解析結果が欠けていることを表します。生成コードはシンボル名や生成ファイルのパスから元の部分宣言をたどれます。同期時に Roslyn が Interceptor の対応を確認できた箇所には、呼び出しと置換先を結ぶ `intercepted_by` が付きます。`relations`、`impact`、`context-pack` に `--edge-kind intercepted_by` を付けると、保存済みの関係を調べられます。Interceptor の照会にプロジェクトの再コンパイルは不要です。

MCP の `context_pack` では、`items[i].evidenceSpan` が同じページの先行項目を参照する場合があります。`fileIndex` があれば `items[fileIndex].evidenceSpan.filePath`、`keyIndex` があれば `items[keyIndex].evidenceSpan.canonicalKey` を使ってください。どちらも 0 から始まり、別々の項目を指すことがあります。CLI は各範囲に `filePath` と `canonicalKey` を返します。

## パッケージの公開前に利用側への影響を調べる

最初の 2 件はライブラリ側で実行します。パスは同期済みで信頼できる利用側の絶対パスに置き換えてください。最後の例は、更新候補のパッケージを利用側の作業ディレクトリ内に置いて実行します。

```sh
sharpdeps diff --package MyLibrary --repo app=/work/App --repo tests=/work/Tests --trusted
sharpdeps context-pack 'M:MyLibrary.Reader.Read(System.String)' --repo app=/work/App --tfm net11.0 --trusted
sharpdeps diff --package MyLibrary --candidate artifacts/MyLibrary.3.0.0.nupkg --trusted --json
```

利用側は最大 3 件まで登録できます。`--repos app,tests` で対象を選べます。利用側が解決したコンパイル用アセンブリとそのハッシュを確認し、フレームワークごとに API の利用箇所を照合します。パッケージを指定した場合は互換性のある参照アセンブリかライブラリを使います。手元のソースを指定した場合は未公開の候補として扱います。

パッケージの差分には、利用箇所が確認できた API の変更が出ます。`currentResolved`、`candidateApi`、`sourceCompatibility`、`binaryCompatibility` を確認してください。省略可能な引数の既定値を変えると、再コンパイルした利用側だけ動作が変わることがあります。API の削除はソースと既存のバイナリの両方に影響し得ます。`review` は互換性の確認が必要な項目です。削除したオーバーロードを絞り込むには、`impact` に変更前のドキュメント ID と同じパッケージの指定を渡します。

同じ API の変更を複数の呼び出しが参照する場合、`impact` と `context-pack` は詳細をページ内で共有します。`changeIndex` がある項目では、同じ応答の `items[changeIndex].change` にある参照パッケージと互換性を確認してください。添字は 0 から始まります。古いオーバーロードが消えても別のオーバーロードで再コンパイルできる可能性がある場合、ソース互換性は `review` になります。

## コード例と新しい依存違反を検査する

作業ディレクトリに `rules.json` を作り、プロジェクト、フレームワーク、依存元と依存先を置き換えます。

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

`sharpdeps check --policy rules.json --trusted --json` を実行します。`examples` と `forbid` は片方だけでも使えます。禁止依存は既定で直接参照を検査します。許容する既存の違反の `key` を `baseline` に加えると、一覧には残しつつ新規違反の判定から外せます。

`cs`、`csharp`、`c#` のコードフェンスは、例を実行せずにコンパイルします。例には、選択した対象フレームワークのプロジェクト参照、暗黙の using、プロジェクトの外から参照できる `global using` 宣言を引き継ぎます。`VerifiedStatic` のコンパイルエラーには、リストや引用内の例でも Markdown 原文の見出しと行が付きます。フェンスのない文書は再解析しません。本文で名前が一致した箇所は検索で確認できます。

OKF ノートでは、出典ごとに一意の文字列を `sources[].id` に指定します。`[^id]` が大文字と小文字まで一致すれば、本文の脚注定義は不要です。未定義や重複の場合には `LMD031` の警告が残ります。

終了コード 0 は新規違反なし、1 は新規違反あり、2 は引数の誤り、3 は索引なし、4 は解析不完全、5 は信頼設定の不足を表します。

## 変更履歴や実行時の観測を加える

履歴や観測結果は CLI で指定します。MCP の `relations` は Git の履歴やトレースを読み込まず、保存した根拠から結果を返します。

```sh
sharpdeps impact OrderStore.Save --history HEAD~20..HEAD --scope src --trusted
sharpdeps impact OrderStore.Save --trace .sharpdeps/observations.json --trusted
```

履歴では指定した期間とディレクトリで同時に変わったファイルと根拠のコミットを候補に加えます。空白だけの変更、一括移動、大規模な変更は除外します。指定したディレクトリ内のコミットを最大 500 件調べ、上限を超えた場合は未調査の範囲があることを示します。

EventPipe または OpenTelemetry の観測を次の JSON 形式にまとめます。作業ツリーに変更がない状態でビルドした、索引と同じプロジェクトの出力を使ってください。コミット、MVID、メソッドの ID は実測値に置き換えます。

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

`source` は `OTel` か `EventPipe` です。出力先、アセンブリ名、フレームワーク、埋め込まれたコミット、MVID を照合し、同じビルドと確認できなければ照会を止めます。`RuntimeObserved` には観測範囲が付きます。サンプル数から呼び出し回数は確定できません。観測されなかった静的な経路も結果に残ります。
