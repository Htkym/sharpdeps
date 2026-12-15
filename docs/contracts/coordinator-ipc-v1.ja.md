# SharpDeps coordinator／local IPC契約 v1

CLI の `sync` と `watch` は同じ索引の書き込みロックを使います。MCP から更新する場合も CLI を経由します。保存済みの索引に対する照会と Quick／Semantic の解析は別に実行します。現在の索引形式は[保存契約](index-storage-v2.ja.md)、MCP の入口は [MCP 契約](mcp-stdio-v2.ja.md)を参照してください。

## 起動と保存読取り

```text
sharpdeps watch --root ROOT_ABS --target App.csproj --trusted
sharpdeps coordinator-status --root ROOT_ABS --quiet
sharpdeps sync --root ROOT_ABS --target App.csproj --trusted --timeout-seconds 180
```

`watch` は起動時に保存済みの入力を照合し、以後は通知を受けたときと前の処理が終わってから 30 秒後に差分を確認します。自動で対象を一つに絞れない場合は `--target` で指定します。すべての入力を解析し直すには `sync --trusted --full` を使います。監視の条件と対象外の入力は[監視の仕様](saved-input-watch-v1.ja.md)を参照してください。

書き込みには各クライアントで `--trusted` が必要です。`coordinator-status` は更新を管理するプロセスの状態を、`status` は保存済みの索引の状態を返します。`watch` を終了すると監視は停止します。更新を依頼したクライアントでの Ctrl-C、タイムアウト、接続断は、そのクライアントの応答待ちを取り消します。

`sync` で更新を共有するときは、所有者の情報があれば検証し、OS の書き込みロックの取得を試みる。VS Code の `index` と `update` もこの手順を使う。ロックを取得できれば、そのプロセスで更新する。前の所有者の接続先が残っていても、そこへ更新は送らない。ロックが使用中で有効な所有者の情報があるときだけ、専用の IPC で更新を依頼する。更新のために起動した所有者は、他のクライアントからすでに受け付けた依頼を処理してから終了する。

保存済みの索引に対するクエリは所有者を起動せず、確定済みの世代を固定して読み取る。更新後のクエリは新しいリーダーを開く。既存のリーダーやカーソルが参照する世代は途中で置き換えない。

更新の状態は `idle`、`dirty`、`updating`、`degraded`、`stopping` で表します。`idle` でも現在の入力と索引の一致は保証されません。状態を照会したときの `configurationProof` は `unverified` です。

信頼済みの `verify-query` は保存済みのスナップショット ID と世代を照合し、直近の更新で得た情報を使って入力の集合、設定、バリアント、参照、SDK を再評価します。照合の前後で所有者が同じリビジョンの `idle` にあり、照合に必要な情報がそろって結果が一致し、応答が 64 KiB に収まる場合だけ、照会用の入力一覧を返します。接続が切れるとその検査だけを取り消します。保存済みの索引を読む際に `refresh` を指定しても自動では更新せず、`UPDATE_REQUIRED` を返します。

監視中も同じ状態名と通信形式を使います。OS の通知を使えない場合は定期確認を続け、待機中の状態を `degraded` として表示します。監視中の失敗は `errorCode` に記録し、次に監視からの更新が成功したときに消します。入力検査や SDK の選択に失敗した場合も、停止後も、確定済みの世代は読み取れます。VS Code で自動反映を有効にしても、拡張機能は監視を起動しません。CLI に対する信頼を取り消すには監視を停止します。制約は[主操作の契約](saved-primary-action-v1.ja.md)を参照してください。

## 所有と回復

既存IndexWriterの`.writer.lock`を抽出前からowner終了まで保持する。所有権の根拠はOS leaseだけであり、PID、起動時刻、JSONの存在や古さから所有権を奪わない。lockを削除しない。

別の`INDEX.owner.json`にprotocol、workspace UUID、canonical root/index、random owner instance、endpoint、PID、process起動時刻を記録する。bounded JSONを一時fileからatomic replaceし、Unixでは所有userだけのread/writeにする。cursor key、source本文、request本文を含めない。終了後のdescriptorは診断用に残す。新ownerはOS leaseの取得後に新しいinstanceとendpointへ置き換える。

ownerが異常終了した場合はOSがleaseを解放する。次の明示更新でleaseを取得し、既存UUIDと最新committed snapshotを保持して再開する。DB／WAL／SHMを削除しない。既存IndexWriterのschema、workspace、sidecar検査を使い、回復条件を満たさない場合は`INDEX_RECOVERY_REQUIRED`を保持する。

応答を受け取る前に接続が切れた場合は`COORDINATOR_RESULT_UNKNOWN`とし、commitの成否を推測しない。保存Queryでcommitted generationを確認する。応答喪失時に自動再送しない。protocol不一致や応答しないownerは診断し、killやlock unlinkをしない。

## request、取消、世代

対象、構成、プラットフォーム、プロジェクトの選択、TFM、`--full` の有無、計測結果の保存先が同じ待機中の依頼は一つにまとめます。依頼 ID、`--quiet`、応答の待ち時間は解析条件に含めません。実行中に届いた依頼は次の処理に回し、開始時点で確定済みの最新の世代を参照します。

pending batch受理でdesired revisionを増やし、抽出開始時にcaptureする。公開時は同じgateの内側でrevision照合からIndexWriter.Commit完了まで行う。既知の新revisionや公開guardでの入力変更には一回だけ再抽出を試みる。同じ条件のpending batchがあればwaiterを統合する。変更が続く場合はdegradedと原因を返す。request数やrevisionをDB generationとして保存しない。

監視の通知を受けると、所有者のロックを待つ前に監視用のリビジョンを進めます。監視からの更新には専用の待ち合わせと検査を使い、通常のクライアントの依頼とはまとめません。書き込み時にリビジョンが変わっていた場合や入力の照合に失敗した場合は、新しい世代を公開しません。定期確認の時刻が来ただけでは、処理中の結果を破棄しません。更新成功の応答はコミット後に返します。

監視対象はルート内の保存済みの入力です。ルート外の設定ファイルや参照先の変更をすべて検出できる保証はありません。対象範囲や照合結果に応じて `Partial` と `unverified` を維持します。登録済みの SDK を変更する場合は再起動が必要です。リンクや入力上限を超えるツリーでは監視に失敗することがあります。

各clientの取消はそのwaiterだけを外す。他clientの共有更新tokenへ接続しない。受理済みの共有更新はownerの3600秒deadline、owner終了要求、公開guardで中断できる。すべてのclientが取消された未開始batchは抽出しない。短命ownerは自分のclient完了／取消後に新規更新の受理を閉じ、受理済みの処理を終える。

`sync --trusted --timeout-seconds 0` で書き込みが必要な場合は、共有処理に参加せず、同じ OS のロックを専有して更新します。既存の所有者からロックは奪いません。この指定を IPC で送った場合や `watch` で使った場合は `ARGUMENT_UNSUPPORTED` になります。

SDK登録はprocess全体に固定される。ownerは実SDK path/versionに固定し、同じSDKを使う別target directoryの依頼を受ける。各buildではtarget directoryから祖先のglobal.json集合とraw bytes、SDK探索に関係する環境を照合する。登録による環境初期化後のstampを使い、公開直前にも同じtargetのstampを検査する。公開guardは全dotnet設置先の候補を照合し、選択SDKが登録済みSDKと合わない場合やSDKが見つからなくなった場合は`COORDINATOR_SDK_RESTART_REQUIRED`を返す。旧SDKで新設定を公開しない。利用者がownerを停止して新processで起動する。複数のdotnet設置先がある環境では、意図したSDKの設置先を`DOTNET_ROOT`等で明示して起動する必要がある。ownerが任意root／SDKを同じprocessで再登録する機能はない。

## IPC境界と予算

local .NET named pipeを`CurrentUserOnly`で使用する。Windowsはlocal named pipe、Unixは.NETのlocal pipe実装を使う。TCPやremote shellを開かない。endpointは固定prefixとowner instanceから作り、descriptor中の任意command／URLを実行しない。

一connectionにつき`status`、`update`、trustedな`verify-query`のいずれかを一回送る。frameは4-byte little-endian lengthとstrict UTF-8 JSON。protocol、owner instance、workspace UUID、root/index、request IDを照合する。未知field、duplicate key、不正UTF-8、深すぎるJSONを拒否する。updateは解析条件とtrustだけを受け取り、本文やshell commandを受け取らない。client cancelはconnection closeで伝える。

| 上限                                  |                    値 |
| ------------------------------------- | --------------------: |
| frame                                 |          65,536 bytes |
| descriptor                            |           8,192 bytes |
| JSON depth                            |                     8 |
| 同時connection                        |                    32 |
| pending batch                         |                    16 |
| pending waiter                        |                    64 |
| handshake                             |                   3秒 |
| ownerの一抽出                         |                3600秒 |
| 更新connection全体（queue待ちを含む） |     handshake後3605秒 |
| status／verify-query connection全体   |                 305秒 |
| client応答待ち                        | 1〜3600秒、既定1800秒 |

responseは元request ID、owner instance、captured／desired revision、owner状態、committed結果またはerror codeを返す。ownerが返したrevisionと保存generationは別の値である。

主な診断は`COORDINATOR_BUSY`、`COORDINATOR_STOPPING`、`COORDINATOR_PROTOCOL_MISMATCH`、`COORDINATOR_OWNER_INVALID`、`COORDINATOR_FRAME_INVALID`、`COORDINATOR_REPLY_INVALID`、`COORDINATOR_RESULT_UNKNOWN`、`COORDINATOR_SDK_RESTART_REQUIRED`で、exit 6を使う。変更が継続して収束しない`COORDINATOR_SUPERSEDED`はexit 3、client取消は130、client／owner deadlineは`TIMEOUT`のexit 4となる。
