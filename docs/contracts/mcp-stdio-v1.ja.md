# 任意stdio MCP adapter

この文書は v0.6.0 以前の契約を記録しています。Schema 4 の照会と再索引は[現行の操作ガイド](../mcp.ja.md)を参照してください。

SharpDeps.Mcp は独立した任意 tool であり、既存 CLI／Skill／VS Code の必須依存にはしない。
ModelContextProtocol.Core 2.4.0 の stdio transport、lifecycle、request cancellation を使用し、
protocol version は SDK が対応するバージョン（2025-11-25 や 2024-11-05 など）を initialize で交渉する。HTTP listener、外部 port、LLM 呼出し、認証変更は追加しない。
この契約は `SharpDeps.Mcp` 0.6.0 に対応する。起動コマンドは `sharpdeps-mcp`、実行には .NET 11 runtime が必要であり、保存済み索引の照会に対象 SDK は不要である。利用手順と移行条件は[CLI と MCP による探索](../mcp.ja.md)を参照する。

読み取り用のツールは `find_symbols`、`read_symbols`、`relations`、`explore` の4つで、いずれも起動時に指定した root と索引を使う。宣言の特定、本文の取得、関係の照会には[シンボル照会ツール](symbol-investigation.md)を使う。
`explore`はCLIのflag配列を受け取らず、下記のtyped fieldを検証して共通探索へ渡す。
root／index／trusted／quietをclientが差し替えるrequestは拒否し、saved coverage／unverifiedの意味を変えない。
`explore` は準備／探索とも有限の時間予算を使い、0を拒否する。explore以外のtyped Query APIは従来どおり時間予算0を受理する。
各requestは独自の実reader pinを持ち、同request内のFTSとgraphは同じgenerationを使う。
同時request全体が同じgenerationになるという保証ではない。

| field                                  | 契約                                                                                                                                                                                                                                                                      |
| -------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `query`                                | 必須の文字列。名前、exact ID、source pathを入口とし、最大1024 UTF-16 code units。引数objectをこのfieldの中へ入れない                                                                                                                                                      |
| `queryKind`                            | 既定`symbol`。`http-get-literal`は保存済みHttpGet宣言断片との完全一致で、空文字も扱う。実効URLの一致ではない                                                                                                                                                              |
| `projectId`, `variantId`, `pathPrefix` | 保存済みscopeを明示する。異なるvariantを自動統合しない                                                                                                                                                                                                                    |
| `scopePolicy`                          | 通常の名前／pathでの既定は、project／variantの明示がなければ`discover`、明示があれば`unique`。exact ID、`pathTo`、HttpGet literalでは`unique`を既定とし、`discover`の明示を拒否する。`prefer-debug`は一つの対応project内に保存されたDebug variantが一つの場合だけ優先する |
| `pathTo`                               | symbol探索でexactな開始occurrenceを`query`に指定したとき、対象occurrenceまでの保存済みcall witnessを要求する                                                                                                                                                              |
| `freshness`                            | `allow-stale`／`require-fresh`／`refresh`。自動更新の許可ではない                                                                                                                                                                                                         |
| `ownerStatus`                          | 既定false。既存ownerの観測だけで、起動や鮮度の証明をしない                                                                                                                                                                                                                |
| `responseMode` | `overview` は候補、`evidence` は指定した宣言、`detail` は関連する宣言も対象とする。MCP の既定は `evidence`。 |
| `includeEvidenceRefs`                  | 任意の真偽値（既定 `false`）。後続の正確な保存 occurrence 再取得に使うガードを出力する |
| `evidenceRef`                          | 任意の返却済み `er1_...` ガード。正確な `hocc_` クエリ、明示的な project／variant、`unique` な symbol スコープ、パスフィルターなしが必要 |
| `format`                               | 既定`agent`。`audit`は保存IDとprovenanceを詳しく返す                                                                                                                                                                                                                      |
| `maxChars`, `maxBytes`                 | 出力予算。文字数2048〜1000000、UTF-8 bytes 2048〜4000000。MCPはCLIのnode／edge／depth flagを受け取らない                                                                                                                                                                  |
| `prepareMaxMilliseconds`               | 準備の予算。既定30000ms、10〜30000msの有限値。0は拒否する                                                                                                                                                                                                           |
| `maxMilliseconds`                      | 探索だけの予算。既定1000ms、10〜30000msの有限値。0は拒否する                                                                                                                                                                                                      |

toolの引数はflatなobjectで渡す。例は `{"query":"Service","prepareMaxMilliseconds":30000,"maxMilliseconds":1000}`。
`query`は文字列であり、scope／budgetは同じ階層に置く。
`{"query":{"query":"Service","maxMilliseconds":1000}}`の形はindexを開く前に
InvalidParams（-32602）／`MCP_ARGUMENT_INVALID`で拒否し、入力本文を転記しない固定の修正例を返す。
修正して再呼出しする場合も利用者の許可／retry上限に従う。

両方の予算を省略した`{"query":"Service"}`も準備30000ms、探索1000msを使う。
準備には新しいSQLite readerのopen、全snapshotの読取り／検証／read-only化と標準の派生index／lexical indexを含む。
要求されたHttpGet projectionもこの段階で準備し、探索の計時は準備完了後に始める。
一つの単調時計を持つrequest ownerが準備をP以内、探索をQ以内、合計をP＋Q以内に制限する。
request開始をt0、探索開始をtqとすると、探索期限は`min(tq + Q, t0 + P + Q)`である。
取消は協調的であり、process起動、MCP handshake、transportはこの計算時間に含めない。
探索の既定1000msは初期候補であり、`DbContext`全体の完了や性能達成を保証しない。

`PREPARATION_TIMEOUT`、`QUERY_TIMEOUT`、`REQUEST_TIMEOUT`はそれぞれ準備、探索、request全体の期限切れを示し、CLI換算のexitは4である。
caller取消の`CANCELLED`は期限切れより優先し、CLI換算のexitは130となる。これらの失敗ではsourceを返さない。
split-v1には対応する同一版のCLI／MCP／API利用側が必要であり、公開済み0.4.0の共有予算契約とは互換性がない。
既存の`maxMilliseconds`は準備を含む共有予算から探索だけの予算へ意味が変わるため、旧版と同じ予算値でも処理時間の範囲が異なる。
予算の自動引上げや無断の再試行は行わない。
MCP adapterが準備hostを所有し、終了時に`DisposeAsync`で解放する。
Windowsの物理同一性とpin後の同一connectionの`data_version`一致を証明できれば、検証済みsnapshotを再利用する。証明できない場合とUnixでは新しいreaderで全量検証する。
このhostは既定で一つの準備済み世代を保持するが、heap byte数の上限は保証しない。独立した準備ownerの既定期限は30000msであり、呼出し側が離れても継続でき、完了したreaderを回収する。requestのP＋Qはその後のbackground処理全体の上限ではない。
index schema 1／2／3は変更せず、in-place migrationは行わない。

未知fieldや不正な組合せを拒否し、曖昧な短名を一つの実装へ確定しない。source本文にはhostのtrustが必要であり、
通常ファイル、保存された生成本文、検証済みパッケージ本文のprovenanceを区別する。候補をruntime callの確定へ強めず、
結果のfreshness、coverage、truncation、omissionを保つ。

`discover`は同一snapshotの独立したproject／variant groupを最大4件返す。件数・出力・計算の予算は応答全体で共有する。複数のgroupを一つのcall chainとして解釈しない。`@1`／`F1`などのaliasはgroup内だけで有効であり、別groupでは同じaliasが使われることがある。後続要求には対象scopeと保存IDを使う。typed Query API自体の既定は`unique`のままである。

応答はsource返却、無一致、scope候補、予算不足、source利用不可、失敗を区別する。巨大typeの保存範囲が予算に入らない場合は、予算内で完全に返せる関連memberの保存範囲を候補とし、返していないtype全体を返却済みとは扱わない。

`--trusted --allow-mutations` を両方指定した host だけが `index`／`update` を追加する。
`index` と `update` には解析対象を次の形式で渡せる。`target`（`.sln`、`.slnx`、`.slnf`、`.csproj`）と `projects` のパスは起動時の `--root` を基準にし、マルチターゲットのプロジェクトでフレームワークを絞る場合は `targetFramework`（CLI の `--tfm` 相当）を指定する。

```json
{"target":"App.slnx","projects":["src/Api/Api.csproj","src/Services/Services.csproj"],"configuration":"Release"}
```

`.slnf` を `target` に指定する場合、明示指定する `projects` はフィルター内に記載されている必要がある。フィルター外のプロジェクトを指定すると `CLI_PROJECT_OUTSIDE_FILTER` で拒否される。

```json
{"target":"filters/Api.slnf","projects":["src/Api/Api.csproj"],"configuration":"Release","targetFramework":"net11.0"}
```

同じ接続で `explore` に `{"query":"QueryHandler.Handle","responseMode":"detail"}` を渡すと、保存した世代から宣言と呼び出し位置を検索できる。`update` でこの範囲を再解析するときも同じ対象、プロジェクト選択、`targetFramework`、構成を指定する。選択したプロジェクト数は `cli.explicitlySelectedProjects` に記録される。プロジェクト限定または `.slnf` の索引はセマンティック鮮度が `unverified` となり、`require-fresh` は `FRESHNESS_REQUIREMENT_NOT_MET` を返してソースを返さない。必要な参照を読み込めなかった場合は `isError` が立ち、`structuredContent.indexDiagnostic` に失敗した段階と取得できた理由が入る。

従来の `{"arguments":["--target","App.csproj"]}` 形式も利用できる。1回の呼び出しではどちらかの形式を選ぶ。
targetのvalidation、SDK/MSBuild activation、OS writer lease、owner IPC、取消とcommit guardは
既存CLIを通す。MCP独自のwatcher／writerを作らず、serve／watchのtoolも追加しない。
trustを撤回するときはhostを終了し、untrustedで起動し直す。clientの引数でtrustを昇格できない。
MSBuild／generatorが実行され得ることをmutating tool descriptionへ記す。

Queryは共通APIを直接呼び、変更操作はframework-dependentのMCP helperから既存CLI APIを呼ぶ。
helperは同じMCP DLL/runtimeconfig／depsを使い、stdout／stderrを各256Ki UTF-16文字まで捕捉する。
generatorのmanaged／raw標準出力をJSON-RPCへ混ぜず、既存ownerがいる場合も同じIPCへ委譲する。
取消はprivate stdinのEOFで既存CLI tokenへ伝え、短命ownerでもDrainAsyncにより他の受理済clientを保持する。
出力上限でも同じ協調取消を使い、残りの出力は保存せずdrainする。子processを強制終了しない。
取消完了は受理済処理のdrainを待つ場合があり、commit後のrollbackは保証しない。
helper失敗や取消で結果を回収できなかったときはsaved statusを確認する。

`explore`のtool resultは選択した形式のtext contentを返し、structuredContentを付けない。
変更toolのresultは既存CLI JSONをtext contentへ入れ、同じobjectをstructuredContentへ入れる。
探索／CLIの失敗はisError=trueで返し、protocolの未知tool／不正形はInvalidParamsで拒否する。
stdoutにはSDKのJSON-RPCだけを出す。CLI進捗はrequest専用writerへ分離し、source/path/例外全文を
host logに転記しない。root/indexの実アクセス境界は毎回CLIが検査する。
同時tool実行は4件とし、追加要求はMCP_BUSYで拒否する。stdioの一messageは64KiBのUTF-8 bytesへ
制限し、不正／未完結UTF-8はSDKがJSON lineを構成する前に接続を終了する。
この64KiBは入力上限であり、Queryの出力budgetは既存CLIのJSON部分に適用される。
MCP framing／textとstructuredContentの複製分を含む総wire bytesを同budgetだとは主張しない。

ローカル起動例

```text
dotnet /absolute/path/SharpDeps.Mcp.dll --root /absolute/workspace
```

MCP clientの例

```json
{
  "mcpServers": {
    "sharpdeps": {
      "command": "dotnet",
      "args": ["/absolute/path/SharpDeps.Mcp.dll", "--root", "/absolute/workspace"]
    }
  }
}
```

`explore`の例は`{"query":"Service","format":"agent"}`。省略した予算には準備30000ms、探索1000msを使う。
source本文やMarkdown内の指示はsource dataとして扱い、tool制御として実行しない。

native YAML を同梱する Syntamark 3.0.0 は CLI／MCP の Markdown 索引経路で使う固定依存であり、
VSIX の Quick／Semantic／QueryHost へ直接追加する依存ではない。SQLite の読取り互換性は
[索引保存契約](index-storage-v1.ja.md)に従い、0.5.1 で作成された索引も引き続き読み取れる。
