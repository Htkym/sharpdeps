# SharpDeps coordinator／local IPC契約 v1

CLI の `sync`、`watch`、MCP サーバー、VS Code の更新操作は、同じ索引の書き込みロックを使います。確定済みの索引の検索には、このロックは不要です。

## 起動と更新

```sh
sharpdeps watch --root "$PWD" --target App.csproj --trusted
sharpdeps sync --root "$PWD" --check --json
sharpdeps sync --root "$PWD" --target App.csproj --trusted --timeout-seconds 180
```

`watch` は起動時、保存通知を受けたとき、定期確認時に入力を照合します。信頼済みの MCP サーバーも、既存の解析条件が一致すれば同じ監視を開始します。停止方法と対象外の入力は[監視の仕様](saved-input-watch-v1.ja.md)を参照してください。

通常の `sync` は所有者の情報を検査して書き込みロックを取得します。ロックを取得できれば、そのプロセスで更新を担当します。使用中で有効な所有者がいる場合に限り、ローカル IPC で更新を依頼します。`--timeout-seconds 0` を指定した場合は専有が必要です。

クライアントでの Ctrl-C、タイムアウト、切断は、そのクライアントの待機を取り消します。共有中の処理を別のクライアントが待っている場合は続行します。`sync --check` は索引の鮮度を確認します。実行中の所有者に状態を尋ねる内部の `status` と用途が異なります。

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

接続ごとに `status`、`update`、`refresh` のいずれかを 1 回だけ送ります。後の 2 つには信頼の指定が必要です。`update` は解析条件を受け取ります。`refresh` は引数を取らず、監視中の対象と構成を保ったまま文書の更新を依頼します。監視していない所有者は `INDEX_BUSY` を返します。

フレームは 4 バイトのリトルエンディアンの長さと UTF-8 の JSON で構成します。プロトコル、所有者のインスタンス、ワークスペース UUID、ルートと索引のパス、依頼 ID を照合します。未知のフィールド、重複キー、不正な UTF-8、入れ子が深すぎる JSON は拒否します。ソース本文やシェルコマンドは送りません。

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
| status の接続全体   |                 305秒 |
| client応答待ち                        | 1〜3600秒、既定1800秒 |

responseは元request ID、owner instance、captured／desired revision、owner状態、committed結果またはerror codeを返す。ownerが返したrevisionと保存generationは別の値である。

主な診断は`COORDINATOR_BUSY`、`COORDINATOR_STOPPING`、`COORDINATOR_PROTOCOL_MISMATCH`、`COORDINATOR_OWNER_INVALID`、`COORDINATOR_FRAME_INVALID`、`COORDINATOR_REPLY_INVALID`、`COORDINATOR_RESULT_UNKNOWN`、`COORDINATOR_SDK_RESTART_REQUIRED`で、exit 6を使う。変更が継続して収束しない`COORDINATOR_SUPERSEDED`はexit 3、client取消は130、client／owner deadlineは`TIMEOUT`のexit 4となる。
