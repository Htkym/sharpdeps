# SharpDeps CLI／repo skill契約 v1

この文書は v0.6.0 以前の契約を記録しています。Schema 4 の照会と再索引は[現行の操作ガイド](../mcp.ja.md)を参照してください。

この契約は .NET ツール `SharpDeps.Cli` 0.6.0 に対応する。起動コマンドは `sharpdeps`。CLI と MCP の使い方、旧版からの移行手順は[操作ガイド](../mcp.ja.md)を参照する。

候補packでは基準版に`-ci.<run>.<attempt>`や`-rc.<id>`を付け、helpにも実際のpackage版を表示する。VSIXの基準版とCLIの基準版は一致させる。基準版の設定だけで安定公開済みとは判定しない。固定Syntamark runtime/source pairがpreviewの間は、release tagからの公開を拒否する。

## 起動と取得

保存済み index を読む CLI 本体は .NET 11 runtime を使い、warm query で SDK 探索、restore、build、network 取得を行わない。`dotnet exec SharpDeps.Cli.dll` や tool shim の直接起動は .NET 11 runtime だけで可能だが、local manifest の `dotnet tool run`、tool の install/restore、`dnx` launcher には .NET 11 SDK が必要である。tool の install/restore や初回 `dnx` は package 取得と local cache 更新があり得る。解析の索引作成と更新は `net10.0` と `net11.0` の C# project（混在 solution を含む）に対応し、`global.json` と通常の SDK 解決で対象に選ばれた SDK を使うため、CLI が .NET 11 runtime で動作しつつ対象側で SDK 10 を使える。SDK/runtime 不足で tool 本体が起動できない場合、dotnet host の出力を CLI JSON として parse しない。

次は exact 版指定の例である。実行前に、指定版の提供状況をレジストリまたは GitHub Release で確認する。

```powershell
dnx SharpDeps.Cli@0.6.0 -- status --root 'D:\work\repo' --quiet
```

ローカル feed からの取得例は、利用者が選んだ新しい tool 作業 directory と、正確な nupkg・local-only NuGet.Config を置いた feed を使う。以下の install と manifest 作成は例であり、query 依頼から自動実行しない。

```powershell
Set-Location 'D:\work\sharpdeps-tool'
dotnet new tool-manifest
dotnet tool install SharpDeps.Cli --local --version 0.6.0 --configfile 'D:\work\cli-feed\NuGet.Config'
dotnet tool run sharpdeps -- status --root 'D:\work\repo' --quiet
```

既存manifestや認証設定を上書きしない。latest、wildcard、暗黙の別版fallbackを使わない。インストール後はCLIのhelpで利用中のpackage版を確認する。

## commandsと引数

`help`と`doctor`を除くworkspace commandには絶対local pathの`--root`を指定する。root外、UNC、symlink/junction/reparse pathは受け入れない。`--index`はroot内のindex pathで、省略時は`.sharpdeps/index.sqlite`。index pathを変更して旧indexを上書きする操作をqueryのfallbackにしない。

| command                                                                  | 対象と実行境界                                                                                                                                                                                                                                                         |
| ------------------------------------------------------------------------ | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `index`, `update`                                                        | root 内の `sln`/`slnx`/`slnf`/`csproj` を `--target` で指定し、`--trusted` を明示する。解析・書込み。`update` は[差分更新契約](incremental-update-v1.ja.md)と [SDK 再利用プロファイル](sdk-reuse-profiles.md)に基づき入力とツールチェーンの検査を通過できる場合に project／Markdown の差分を再利用し、それ以外は full rebuild へ戻す |
| `serve`                                                                  | `--trusted`を明示し、root/indexのownerを起動する。更新は専用local IPCで受理する。`--watch --target TARGET`で同ownerに保存入力の監視を接続し、`--watch-resync-seconds`（1〜3600、既定30）で周期full抽出を行う                                                           |
| `coordinator-status`                                                     | ownerの状態を専用IPCで読む。保存Queryのstatusやfreshnessとは別                                                                                                                                                                                                         |
| `status`, `search`, `symbol`, `callers`, `callees`, `impact`, `context`  | committed indexのQuery。untrustedでも保存値の読取りは可能。`--trusted`を指定したcontextだけが検証済みsource snippetを読める                                                                                                                                            |
| `query --kind search\|symbol\|callers\|callees\|impact\|context\|status` | 同じQueryへのalias                                                                                                                                                                                                                                                     |
| `find-symbols`, `read-symbols`, `relations` | 保存索引からシンボル名を探し、特定した宣言や前後1段の関係を取得する。引数と結果は[シンボル照会ツール](symbol-investigation.md)を参照する |
| `explore`                                                                | `--term`を入口に保存済み実装と参照根拠を予算内でまとめる。既定は`--format audit`で、`agent`も選べる。source本文には`--trusted`が必要                                                                                                                                   |
| `install`, `uninstall`                                                   | `--client copilot-cli`の明示設定操作。rootと絶対パスの`--config-file`／`--instructions-file`を指定する。installには既存実行ファイルの`--mcp-command`も必要。`--dry-run`で書込み前に確認できる。既存ファイルは所有する未変更の組だけを扱い、uninstallは隣接backupを残す |
| `agent-export`, `agent-remove`                                           | 導入済み host 向けの project 単位 agent package（`portable`、`claude-code`、`opencode-v2`）の明示出力・削除。`--dry-run` で確認でき、削除は未変更の所有 package を隣接 backup へ移す |
| `prompt-context`                                                         | 既存の固定 index に対して読み取り専用の探索を最大 1 回行う実験的オプトイン入口。標準入力の JSON を読み、条件を満たす場合のみ文脈を返す |
| `doctor`                                                                 | runtimeと実装の境界を表示する。SDK/MSBuildの実probeは行わず、`sdkProbe: "not-run"`を返す                                                                                                                                                                               |
| `help`                                                                   | commandと引数の案内                                                                                                                                                                                                                                                    |

解析の選択は`--configuration`（既定Debug）、`--platform`、繰返し`--project PATH`、`--tfm`で指定する。TFM選択にはproject選択が必要で、曖昧な複数project/TFMを自動確定しない。選択projectもroot内に置く。`--timeout-seconds`は既定1800、最大3600で、通常は共有ownerへの応答待ち期限である。短命ownerは期限後も受理済み処理の終了を待つため、process全体の上限ではない。`--quiet`はstderr progressを止める。`--request-id`は応答との照合に使う。

`--project` を指定すると、選択したコンパイルから C# の宣言と関係を収集する。呼び出し側と呼び出し先の両方を索引に載せるには、各プロジェクトを指定する。ワークスペース全体の Markdown と未使用のキャッシュは走査対象から外れる。`.slnf` を `--target` に指定した場合も常にスコープ限定の索引となる。フィルター内の親 `.sln`/`.slnx` パスはフィルターファイルからの相対パス、プロジェクトパスは親ソリューションからの相対パスであり、SDK の確認とパッケージ復元は親ソリューションのディレクトリで行う。`.slnf` で `--project` を省略するとフィルター内のプロジェクト一覧を使い、フィルター外のプロジェクトを明示指定すると必要な参照先であっても `CLI_PROJECT_OUTSIDE_FILTER`（exit 4）で拒否する。更新時には同じ対象、プロジェクト選択、`--tfm`、構成を渡す。スコープ限定の索引では MSBuild の入力全体を証明できないため、更新のたびに解析をやり直す。鮮度は `unverified` となり、`require-fresh` は `FRESHNESS_REQUIREMENT_NOT_MET`（exit 3）を返してソースを返さない。全体索引と併用する場合は、それぞれに別の `--index` を指定する。

`index`／`update`の`--timeout-seconds 0`は期限のない専有実行を明示する。既存ownerへの接続や共有ownerの起動は行わず、OS writer leaseを取得できなければ`INDEX_BUSY`で終了する。SDK・入力・公開時の検証は通常と同じで、呼出し側の取消を解析とcommitへ渡す。取消は協調的であり、同期処理の即時停止は保証しない。応答は`coordinatorState: "exclusive"`を返す。`serve --watch`とowner IPCは0を受理せず、共有ownerの3600秒期限は変わらない。

watchなしの`serve`には解析選択を付けない。watchの解析期限もownerの3600秒上限を使う。Markdown入力は`.md`／`.markdown`／`.mdx`を扱う。MDXは保存された静的Markdown本文として解析し、式・JSX・importの評価やrenderは行わない。watchの収束はlive Query freshnessを証明せず、保存QueryのPartial／unverifiedと明示更新契約を保持する。範囲と回復方法は[coordinator契約](coordinator-ipc-v1.ja.md)を参照する。

Queryのselectorは次のとおり。`--term`、`--id`、comma区切りの`--ids`を同時指定しない。

`explore`はこの表とは別のtyped探索で、`--project-id`、単一`--variant`、`--path-prefix`、`--scope-policy discover|unique|prefer-debug`を使う。通常の名前／pathでの`--scope-policy`の既定はproject／variantを明示しなければ`discover`、明示した場合は`unique`となる。exactな保存ID、`--path-to`、HttpGet literalでは`unique`を既定とし、`discover`の明示を拒否する。typed Query API自体の既定は`unique`のままである。`explore Service`と`explore --term Service`は同じ入口であり、併用しない。`explore`だけは`--root`を省略でき、その場合は絶対化した現在directoryを使い、祖先directoryを検索しない。indexがなければ選択したroot／indexと回復手順を返し、自動作成しない。

`discover`は同一snapshotからproject／variant別のgroupを最大4件返し、全体で件数・出力・計算の予算を共有する。group間の関係を一つのcall chainへまとめない。aliasはgroup内だけで有効であり、後続要求には対象scopeと保存IDを使う。予算に入らない巨大typeでは、完全に返せる関連memberの保存範囲を候補とし、source返却と省略理由を区別する。

`--query-kind http-get-literal`は保存済みのHttpGet宣言断片との完全一致を調べ、実効URLの一致を保証しない。`--path-to`はsymbol探索で、exactな開始occurrenceから対象occurrenceへの保存済みcall witnessを要求する。`--owner-status`は既存ownerを観測するだけで鮮度の証明ではない。探索形式と根拠の限界は[Exploreの案内](../mcp.ja.md)に従う。

| Query command                  | 必須selector                            |
| ------------------------------ | --------------------------------------- |
| `status`                       | selectorなし                            |
| `search`                       | `--term`のみ                            |
| `symbol`, `callers`, `callees` | `--id`または`--ids`のどちらか一つ       |
| `impact`, `context`            | `--term`、`--id`、`--ids`のいずれか一つ |

`--project-id`、`--path-prefix`、繰返し`--variant`、`--node-kind`でscopeを絞る。statusのscopeは`--variant`だけで、実装されていないproject/path/node-kind filterを拒否する。繰返し`--edge-kind`、`--include-candidates`、`--no-documents`、`--max-edges`、`--max-depth`は`callers`/`callees`/`impact`/`context`で使う。候補の取得と文書関係の除外を明示し、search/symbol/statusにはこれらの探索flagを渡さない。Impactの既定はdependentsで、Impact専用の`--dependencies`は依存先方向を選ぶ。`--page-size`は既定100、`--cursor`は同じquery/世代の次pageへ使う。

`--freshness allow-stale|require-fresh|refresh`、`--require-complete`と、`--max-nodes`/`--max-edges`/`--max-depth`/`--max-milliseconds`/`--max-chars`/`--max-bytes`を使える。Query既定は60nodes、120edges、depth2、1000ms、18000 UTF-16 JSON文字、64000 UTF-8 bytes。`explore`以外のQueryでは`--max-milliseconds 0`が計算期限だけを外し、呼出し側の取消、件数・深さ・出力予算、trustと鮮度の検証を維持する。正の時間枠は10〜30000msで、1〜9は拒否する。`explore` は0を拒否し、次節の準備／探索予算を使う。設定範囲と探索・certainty・cursorの意味は[Query/context契約](query-context-v1.ja.md)に従う。commandに非対応のflagと、繰返し指定を許可したflag以外の重複を拒否する。

### Cold index budgets

`explore` はCLI／MCP／APIで同じsplit-v1契約を使う。準備予算はCLIの`--prepare-max-milliseconds`、MCPのflatな`prepareMaxMilliseconds`、APIの`ExploreRequest.PrepareMaxMilliseconds`で指定し、既定は30000msである。探索だけの予算はCLIの`--max-milliseconds`、MCPの`maxMilliseconds`、APIの`Budget.MaxMilliseconds`で指定し、既定は1000msである。両方とも10〜30000msの有限値で、0・範囲外・不正数・重複は拒否する。両方を省略してもこの既定値を使い、従来の共有期限には戻らない。

準備にはsaved-index readerのopen、全snapshotの読取り／整合性検証／read-only化と、要求に必要な派生index／lexical indexの準備を含む。HttpGet projectionも要求された場合はこの段階で準備する。実在する単一のsaved identityまたはHttpGet literalの要求では、不要なlexical indexの準備を自動で省く。snapshotの検証、構造探索、sourceと鮮度の検証は省略しない。探索の計時はその完了後に始まり、探索、source／鮮度検証、出力に適用する。一つの単調時計を持つrequest ownerが準備をP以内、探索をQ以内、合計をP＋Q以内に制限する。request開始をt0、探索開始をtqとすると、探索期限は`min(tq + Q, t0 + P + Q)`である。caller取消は両段階で有効であり、期限切れより優先する。取消は協調的で、同期処理の即時停止を保証するOS制限ではない。process起動、MCP handshake、transportはこの計算時間に含めない。

準備期限切れは`PREPARATION_TIMEOUT`、探索期限切れは`QUERY_TIMEOUT`、request全体の期限切れは`REQUEST_TIMEOUT`で、いずれもexit 4となる。caller取消は`CANCELLED`でexit 130となる。これらの失敗ではsourceを返さない。MCPの準備hostがWindowsの物理同一性を検査し、pin後の同一connectionの`data_version`が保持値と一致する場合に検証済みsnapshotを再利用する。証明できない場合とUnixでは新しいreaderで全量検証する。このhostは既定で一つの準備済み世代を保持するが、heap byte数の上限は保証しない。独立した準備ownerの既定期限は30000msで、callerが待機を終えても継続できるため、requestのP＋Qはその後のbackground処理全体の上限ではない。one-shot CLIは新しいreaderを使う。

次の2例はどちらも準備30000ms、探索1000msを使う。値を変える場合は、対応CLIのhelpを確認し、用途・indexの規模・負荷・呼出し側の期限に応じて有限budgetを選ぶ。

```text
sharpdeps explore --root /absolute/workspace --term "related names" --format agent
sharpdeps explore --root /absolute/workspace --term "related names" --format agent --prepare-max-milliseconds 30000 --max-milliseconds 1000
```

探索の既定1000msは大きな型の全体取得やすべてのindex・操作の完了を保証しない。失敗時は返されたstageとerrorを確認し、失敗だけを理由に自動再試行や予算の引上げをしない。sourceを読む`--trusted`は別途許可が必要で、選択済み`--index`も保持する。この案内は設定変更・opt-out解除・追加アクセスを許可しない。

移行時には、同じ名前の`maxMilliseconds`／`--max-milliseconds`が準備を含む共有予算から探索だけの予算へ変わる点を確認する。旧版と同じ予算値でも処理時間の範囲が異なる。従来のexploreの0指定は目的に合う有限値へ明示的に変更する。split-v1には対応する同一版のCLI／MCP／API利用側が必要であり、公開済み0.4.0の共有予算契約とは互換性がない。index schema 1／2／3も変更せず、in-place migrationは行わない。

## JSONと終了コード

Query成功・Query内部errorのstdoutは既存`QueryReply.Json`をそのまま一つのJSON objectとして出す。`apiVersion: "1"`、requestId、snapshot、items/candidates/unresolved、budget、truncated/reasons、diagnostics/errors等を保持し、CLI envelopeで包み直さない。command成功は`apiVersion: "1"`、command、requestId、result、空errorsの別envelopeで返す。Query開始前のCLI errorは同じ識別fieldとerrorsを持ち、resultを省略する。stderr progressをstdoutへ混ぜず、stack traceや秘密をJSON/logへ出さない。

`index` と `update` の失敗時には `indexDiagnostic.stage` に失敗した段階を返す。把握できた場合は `lastCompletedStage` も返す。入力上限に達した場合は `reason`（`file-bytes`、`total-bytes`、`walk-entries`）、上限値 `limit`、観測値 `observed` を返す。読み込みに失敗した場合は、取得できた SDK バージョン、プロジェクト名、TFM、代表診断のコードまたは分類、残りの診断件数を返す。段階が不明な場合は `unknown` を返す。

| exit | 意味                                                                                                                  |
| ---: | --------------------------------------------------------------------------------------------------------------------- |
|    0 | 成功。空hitも含む                                                                                                     |
|    2 | 不正引数、曖昧なtarget/選択                                                                                           |
|    3 | index未作成、freshness条件未達                                                                                        |
|    4 | SDK/MSBuild/restore/解析/coverage失敗、index入力の`CLI_ENCODING_UNSUPPORTED`、TIMEOUT、require-completeの打切り・不足 |
|    5 | trust、root containment、source access拒否、保存indexのopen失敗、Query errorの`INVALID_SOURCE_ENCODING`               |
|    6 | lock、schema/protocol、cursor失敗                                                                                     |
|    7 | 内部失敗                                                                                                              |
|  130 | cancellation                                                                                                          |

CLI はSQLiteの`SQLITE_CANTOPEN`（primary code 14、拡張codeを含む）を`INDEX_OPEN_FAILED`（exit 5）として返し、例外本文・stack trace・内部pathは出さない。これはindexまたは必要なfileを開けない状態で、sandbox拒否・OS ACL拒否・TEMP欠落のいずれかをcodeだけで断定しない。まず現在の権限内で選択したindex、既存WAL/SHM、runtimeの一時directoryの欠落・不正path・利用可能性を確認する。欠落や誤った選択はpermission reviewでは修復できず、既に許可された範囲で選択を直せない場合はblockerを報告する。pathが正しく、sandboxのaccess制限を示す根拠があり、その操作と再試行が許可されている場合だけ、clientの通常の対象限定permission reviewを依頼する。codeだけを根拠に審査や再試行をしない。OS ACL制限の確認時や審査拒否時は停止してblockerを報告し、権限変更・sandbox無効化・index複製やcheckpoint・immutable指定で迂回しない。失敗した個別fileが未特定なら未特定と明記し、許可された通常検索へ戻れる。予算延長はaccess問題の解決にならない。未知の例外は従来どおり`INTERNAL_ERROR`（exit 7）を保つ。

exitとJSONのerrorsをともに確認する。candidate/unresolvedやPartialをResolved/Completeへ補完せず、複数TFMのoccurrenceを混ぜない。truncatedなら返却件数を全件数と呼ばない。errorや打切りを、stdoutにJSONがあることだけで成功扱いしない。

`CLI_MARKDOWN_FACTS_INCOMPLETE`（exit 4）は不正、打切り、未対応のMarkdown原文構造を拒否する。index／updateは新世代を公開せず、既存のcommitted snapshotを保持する。原文構造が完全な、対応済みopaque／decoded mappingのPartial factsは索引へ取り込み、Partial coverageを保つ。見出しをdecoded identity keyに使うには、その見出し自体の投影が信頼できる必要がある。errorには長さを制限した復旧案内を含め、parserの例外文字列やsource本文をIPCへ転送しない。入力を黙って除外せず、exact hash、runtime pin、durable section identityの検査を維持する。

[応答schema](../schemas/cli-response-v1.schema.json)はCLI envelopeと実Query DTOのwire構造を記述する。command別result内部は拡張可能なJSON objectで、各commandの成功条件、hash/spanの整合、状態の正しさ、最終JSONのUTF-8 byte予算はschemaだけで証明しない。JSON Schemaの文字長とQueryのUTF-16計測も区別する。

## 鮮度、sourceと権限

trusted更新は[coordinator／IPC契約](coordinator-ipc-v1.ja.md)でownerへ接続する。trusted `require-fresh`は同じ保存世代を明示更新したlive ownerへ入力集合・設定の再照合を依頼する。closed-input proofで内容hash、設定/variant/参照/SDKを再確認できる範囲だけ成功し、owner不在・再起動後の証明なし・別世代・更新中・未知の入力閉包・不一致は条件未達のままとする。Queryはownerを起動せず、ReadSavedの読取りにこの証明を必須としない。Query snapshotの`coordinatorState`は既存の`not-connected`を保持し、一回の入力証明と継続接続の状態を分ける。`refresh`は`UPDATE_REQUIRED`を保持し、mtime/保存bool/ownerの生存だけでverified-currentと称しない。

source snippetはmanifest/evidenceのcontent hashと同じ一回のbounded byte bufferを照合してから、元UTF-16のzero-based半開区間を切る。BOM/CRLFを除去しない。不一致は`SOURCE_CHANGED_SINCE_SNAPSHOT`でsnippetを省略する。unknown/generated spanを実source位置へ推測補完しない。untrusted ReadSavedではsourceを読まない。

index/updateの選択入力はstrict UTF-8と、BOM付きUTF-16 LE/BEを扱う。BOMを含むdecoded本文を保持し、hashとbyte長はraw bytesから計算する。C#の実BOMがRoslyn本文で消費された場合は、実bytesをdecodeした本文とcompilation本文の完全一致を確認して、そのsourceだけUTF-16位置を1つ補正する。SDKが生成する物理fileも同じ検査を通す。不正encoding・decode後のNUL/binary、root外のlinked source、物理fileとして照合できないgenerator sourceは明示的に失敗させ、前のcommitted世代を保つ。root内のMarkdown/configurationを選び、`.git`/`.sharpdeps`/`bin`/`obj`/`node_modules`のdirectory walkを除外する。参照された物理compile fileはobj内でも別途照合する。walkは100,000 entries、入力は64 MiB/file・256 MiB合計、保存search textにもIndexの上限を適用する。

`--trusted`は利用者が許可した解析/sourceアクセスを明示するflagで、repo本文から権限を得る仕組みではない。MSBuild/project/analyzer/generatorが実行し得るコードのsandboxや通信禁止を保証しない。install/restore、解析・更新、外部送信の許可を分け、無許可の自動update/install・全repo scan・無制限grepを行わない。固定Markdown pairの再pack、同版上書き、sourceの公開送信をCLI/skillから自動実行しない。

repo用[sharpdeps-query skill](../../skills/sharpdeps-query/SKILL.md)（日本語補助資料は [SKILL.ja.md](../../skills/sharpdeps-query/SKILL.ja.md)）は、索引範囲内のsymbol・依存関係にはtyped toolと必要箇所のsource読取りを使い、exploreへの自動切替は行わない。exploreは明示的な依頼や手動調査に利用できる。単純な文字列検索や範囲外では通常検索へ戻る。status/search/contextの固定列は要求しない。利用者のopt-outを尊重し、無効化した設定を自動復元しない。導入・無効化は[AI向け設定の案内](../mcp.ja.md#エージェントのルーティングとオプトアウト)に従い、personal skillや既存ユーザー設定を自動変更しない。

新規索引はSQLite schema 3で、現行readerは0.5.1で作成された索引を含めschema 1／2／3を受理する。古い索引をその場で変換せず、新しいC# 15やSyntamark 3.0.0の解析結果を集める場合は、明示的に`update`を実行するか旧DBとsidecarを保持した別パスへ再作成する。生成本文はschema 2以降、パッケージ本文はschema 3が必要である。VS Codeは同梱QueryHostで読むため、外部CLIの更新だけではreaderの互換性は変わらない。[索引保存契約](index-storage-v1.ja.md)と[操作ガイド](../guide.ja.md#保存済み索引を使う)を参照する。
