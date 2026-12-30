# SharpDeps 2.3 CLI と MCP

[English](mcp.md) · [旧版からの移行](#旧版からの移行) · [スキルの手動導入](#skills-over-mcp-に未対応の場合) · [照会の例](#照会の例)

## .NET のコードを検索する

.NET 11 SDK でツールをインストールします。完全な意味解析を行うには、対象の SDK で依存関係を復元してください。`Shop.slnx` は手元のソリューション名かプロジェクト名に置き換えます。同期時にビルド処理やソースジェネレーターが実行されるため、`--trusted` は信頼できるプロジェクトだけに指定してください。

C# と Razor の索引作成には、.NET 11 SDK に含まれる `dotnet-format` の Roslyn を使います。対象プロジェクトが別の SDK に固定されている場合も、同じ `dotnet` から .NET 11 SDK を利用できるようにしてください。対応環境は Windows、Linux（musl を含む）、macOS の x64 と Arm64 です。

インストール時に `SharpDeps` を指定すると、SDK が実行環境に合うパッケージを選びます。Windows x64 と Linux x64（glibc）のリリース版では、MCP のツール一覧の取得や単独の Markdown 更新にネイティブの起動プログラムを使います。Linux x64（musl）など、その他の対応環境では .NET 上で動く CLI を使います。VS Code 拡張機能には汎用版の CLI が付属します。どの環境でも索引の形式は共通です。

オフラインでインストールする場合は、同じバージョンの `SharpDeps`、`SharpDeps.win-x64`、`SharpDeps.linux-x64`、`SharpDeps.linux-musl-x64`、`SharpDeps.any` の 5 パッケージを同じディレクトリに置きます。インストールコマンドに `--source <ディレクトリ>` を追加してください。

```sh
dotnet tool install --global SharpDeps --version 2.3.0
dotnet restore Shop.slnx
sharpdeps sync --trusted --target Shop.slnx
sharpdeps locate OrderStore 保存
sharpdeps inspect IOrderStore
sharpdeps relations OrderStore --to SharedLog
sharpdeps sync --check
```

`inspect` では、インターフェイスの実装先、DI の登録箇所、呼び出し元をまとめて確認できます。同名の候補が複数ある場合は、`sharpdeps read "#42" --trusted` のように `locate` の結果にある ID を引用符で囲んで指定します。同期で世代が変わったら、名前から ID を引き直してください。

### MCP サーバーを接続する

`/path/to/workspace` は、同期時の `--root` と同じ絶対パスに置き換えます。Windows の JSON では `"D:/src/Shop"` のように書けます。

[Codex](https://developers.openai.com/codex/mcp/) では `codex mcp add sharpdeps -- sharpdeps mcp --root "/path/to/workspace"` を一度実行してください。`mcpServers` を使うクライアントでは、次の設定を追加します。

```json
{"mcpServers":{"sharpdeps":{"command":"sharpdeps","args":["mcp","--root","/path/to/workspace"]}}}
```

NuGet の MCP サーバー一覧で `SharpDeps` を選び、索引のある作業ディレクトリの絶対パスを指定する方法もあります。グローバルにインストールせずに起動する場合は `dnx SharpDeps@2.3.0 --yes -- mcp --root "/path/to/workspace"` を使ってください。

[Skills over MCP](https://modelcontextprotocol.io/extensions/skills/overview) に対応するクライアントでは、`sharpdeps-query` を個別にインストールする必要はありません。上の設定を使うと、Claude Code では `/sharpdeps:sharpdeps-query IDraftService の実装と呼び出し元を調べて` と入力できます。

`skills/list` と `skills/get` は、スキルの説明と各ファイルの URI、バイト数、SHA-256 を返します。配信対象はサーバーに同梱したファイルだけです。`resources/read` で `skill://sharpdeps-query/SKILL.md` や日英の参照資料を取得できます。スキルの取得に索引や `--trusted` は不要です。

概念やルートを探すには `locate` を使います。インターフェイスを `inspect` に渡すと、`impl_bridge` に実装先が表示されます。最短経路を調べるには `relations` に `{"symbol":"OrderStore","to":"SharedLog"}` を渡してください。

メソッドの検索結果には `results[].callerEvidence` が付きます。`codeCoverage` は保存したコード全体の解析範囲で、Markdown は含みません。`inspect` と通常の `relations` では、探索の向きにかかわらず、直接呼び出すメンバーの数を `directCallers` に、対応するインターフェイスのメソッドを呼ぶメンバーの数を `interfaceCallers` に示します。両方に含まれるメンバーもあります。実行時にどの実装が選ばれるかは確定できません。`locate` はグラフをたどらず、この 2 項目の集計を省きます。

`dynamicNameMatches` と `unresolvedNameMatches` は名前が一致する呼び出し箇所の数です。`examples` に最大 3 件の位置を示します。別の型やオーバーロードも候補に含まれるため、呼び出し関係には加えません。テストも含める場合は `includeTests` を指定します。件数がない場合や解析範囲が `unknown` の場合は情報が不足しています。行が古い場合は同期してください。呼び出し元が 0 件でも、未使用とは断定できません。

| 起動引数 | 許可する操作 |
| --- | --- |
| `mcp` | ツールとスキルの取得、保存済み索引の検索、鮮度の確認 |
| `mcp --trusted` | 上記に加え、ソースの読み取りと Markdown の更新。自動で選んだ対象と既存の解析条件が一致すると、サーバーが保存を監視し、必要に応じて MSBuild やソースジェネレーターを実行します。 |
| `mcp --trusted --allow-mutations` | 上記に加え、クライアントから `sync` を明示的に呼び出して索引を作成、更新、再構築できます。 |

信頼済みのワークスペースで既存の索引と解析条件が一致すると、サーバーはグラフの準備と並行して書き込み権限の取得を試みます。すでに監視中のプロセスがあれば、そのプロセスが監視を続けます。サーバーが書き込み権限を取得した場合は、ローカル通信の受付とグラフの準備が整い次第、保存済みの索引を照会できます。更新処理は監視対象のディレクトリの登録が終わるまで待ちます。

サーバーは接続中、コンパイラーとグラフのデータを同じプロセスに保持します。別のクライアントが文書を検索した場合は、監視中のプロセスに更新を依頼できます。`--trusted` は対象のビルド処理を確認してから指定してください。

Windows x64 と Linux x64（glibc）では、ネイティブの起動プログラムが .NET ホストの読み込み前に `initialize` と最初の `tools/list` に応答します。信頼済みのローカル索引があれば、起動中でも `relations(mode:"impact")` を 1 件ずつ照会できます。ワークスペースの識別子を確認し、.NET ホストと同じ保存済みグラフを読みます。並行する要求、Git 差分の照会、共有索引を使う作業ツリーの照会、書き込みは .NET ホストが処理します。

### メモリに保持するデータ

信頼済みの索引を所有するプロセスは、プロジェクトのヘッダーと検査済みの参照アセンブリをバックグラウンドで読み込みます。MCP はファイルの変更通知をすぐに有効にします。照会が続いている場合、初期走査とコンパイラの準備は照会が 75 ms 途切れるまで、最長 1 秒待ちます。保存通知や明示的な同期要求が届けば、すぐに開始します。対象プロジェクトのコンパイルは、C# の更新や診断の要求が届いたときに行います。最後の利用から 120 秒が経過すると、コンパイルと構文木のキャッシュを解放し、次の編集に使えるヘッダーと参照メタデータを残します。更新中は解放を延期します。

ヘッダーと参照の準備後、更新が 500 ms 途切れると、使っていないメモリページの回収を OS に依頼します。コンパイルが始まると待機時間を 120 秒に切り替えます。タイマーが発火するたびに現在の期限を確認します。Linux では待機 60 秒の時点でも回収を依頼し、コンパイル結果は 120 秒まで保持します。[Windows のワーキングセット削減](https://learn.microsoft.com/en-us/windows/win32/api/psapi/nf-psapi-emptyworkingset)や [Linux のページ回収](https://man7.org/linux/man-pages/man2/madvise.2.html)で常駐メモリが減ることがあります。Linux では一部のページがスワップに移る場合があります。次の照会時には再読み込みが発生し得ます。単独の `sync` は処理を終えると終了します。

## Skills over MCP に未対応の場合

**MCP のツールを直接使う場合**は、上の接続設定をそのまま使えます。次のように AI に依頼してください。スキルのインストールは不要です。

> SharpDeps の `inspect` で `IDraftService` の実装と DI 登録を調べてください。次に `relations` で `IDraftService.SaveAsync` の直接の呼び出し元を調べ、ファイル名と行番号を示してください。

`inspect` の引数は `{"queries":["IDraftService"]}` です。結果の `impl_bridge` に実装先と登録箇所が表示されます。`relations` には `{"symbol":"IDraftService.SaveAsync","direction":"incoming","edgeKinds":["calls"]}` を渡します。手元のコードを調べるときはシンボル名を置き換えてください。

**ローカルの Agent Skills を読み込める場合**は、サーバーが配信する手順と同じものを手動で導入できます。

1. [SharpDeps v2.3.0](https://github.com/Htkym/sharpdeps/releases/tag/v2.3.0) から `sharpdeps-query-2.3.0.zip` と `SHA256SUMS` をダウンロードし、ZIP の SHA-256 を照合します。同じバージョンの[スキルのフォルダー](https://github.com/Htkym/sharpdeps/tree/v2.3.0/skills/sharpdeps-query)をコピーしても構いません。
2. 中身を確認して、クライアントのスキル用フォルダーに ZIP を展開します。`SKILL.md` と同じ階層に `references/` を残してください。既に同名のスキルがある場合は、上書きする前に退避します。
3. 索引を作成したプロジェクトでクライアントを開き直し、スキル一覧に `sharpdeps-query` があることを確認します。

| クライアント | 展開後のプロジェクト内のパス | 呼び出し例 |
| --- | --- | --- |
| [Codex](https://developers.openai.com/codex/skills/) | `.agents/skills/sharpdeps-query/SKILL.md` | `$sharpdeps-query IDraftService.SaveAsync の呼び出し元を調べて` |
| [Claude Code](https://code.claude.com/docs/en/skills) | `.claude/skills/sharpdeps-query/SKILL.md` | `/sharpdeps-query IDraftService.SaveAsync の呼び出し元を調べて` |

ZIP の内容は操作手順と参照資料です。SharpDeps 本体と MCP 接続は別途必要です。サーバーの更新時には手元のスキルも更新してください。サーバーから直接読み込めるようになったら、手動で置いたコピーを外すと重複を防げます。

**MCP 自体を使えない場合**は CLI で検索してください。SharpDeps のリポジトリで次の例を実行すると、Blazor の保存処理と SignalR ハブの関係を確認できます。`--root` でサンプル専用の索引を作成します。

```sh
cd comparison/fixture-v1
dotnet restore Demo.slnx
sharpdeps sync --trusted --root "$PWD" --target Demo.slnx
sharpdeps inspect IDraftService --root "$PWD"
sharpdeps relations IDraftService.SaveAsync --direction incoming --edge-kind calls --root "$PWD"
sharpdeps relations LayoutEditor --to DisplayHub --root "$PWD"
```

## 環境と解析範囲の確認

`sharpdeps doctor --json` は .NET 11 SDK、Roslyn の DLL、最も近い `global.json`、Windows での tar の優先順、索引のスキーマと所有プロセスを確認します。`result.actions` に対処用のコマンドが表示されます。

復元ファイルや対象の SDK がない場合、`sharpdeps sync --trusted` は Markdown、C# の宣言、明示した型への参照を `Partial` として保存し、`cli.fallbackSyntaxOnly` を返します。`dotnet restore` の後、同じコマンドで同期すると意味解析をやり直します。コードや文書に未解決の参照が残ることがあるため、JSON 応答の `coverage` を確認してください。

CI では `sharpdeps sync --trusted --require-complete --json` で C# の意味解析と Markdown の節の構造を確認します。全件を解析し、C# の意味解析が不完全な場合や、YAML が壊れている場合、原文の位置が欠けている場合は直前の索引を保持します。

同期に成功しても、本文から推測した言及、照合前のリンク、本文に定義がない脚注の診断は残ります。そのため、グラフ全体では `coverage: "Partial"` と表示されることがあります。文書の検査には `sharpdeps check-docs --json` を使います。終了コードが 0 でも指摘がある場合があるので、`truncated` が `false` で、`text` の最終行が `issues: 0` であることも確認してください。

`indexDiagnostic.category` は復元不足を `RESTORE_REQUIRED`、コンパイルや生成の失敗を `COMPILE_ERRORS`、プロジェクト参照の未解決を `REFERENCE_RESOLUTION_FAILED`、グラフの不足を `GRAPH_PROJECTION_INCOMPLETE` として返します。`causes` で件数と代表例を、識別子の衝突時は `declarationSites` で各宣言を確認してください。

ローカルの `List<object>` に同じ構造の匿名型だけを追加し、外部から変更できないことと読み取るプロパティの型を確認できた場合は、値の読み取りを索引の `cli.provenAnonymousDataReads` に記録します。別名経由の変更や不明な型の混在があると、この判定を使いません。呼び出し先が不明な `dynamic` 呼び出しは引き続き未解決です。

### 最新の索引で解析できなかった箇所を調べる

`fresh` は保存した入力と現在のファイルが一致することを示します。呼び出し先や文書内の参照に未解決のものが残ると、最新の索引でも解析範囲は `Partial` になります。

変更がない場合、通常の同期では再解析を省きます。詳しく調べるには、以前と同じ対象と設定で CLI の同期コマンドに `--full --json` を付けてください。`indexDiagnostic.reason` は主な原因、`indexDiagnostic.causes` は原因ごとの集計です。件数は選択範囲全体の合計です。代表例があれば、プロジェクト、対象フレームワーク、ディレクトリを除いたファイル名、1 から始まる行番号を表示します。

| 原因 | 確認すること |
| --- | --- |
| `restore-required` | 対象の依存関係を復元します。 |
| `project-load-failed`、`project-references-unresolved` | SDK、プロジェクト参照、対象フレームワークを確認します。 |
| `generator-errors`、`compilation-errors` | 同じ構成のビルドと診断 ID を照合します。読み込み方式によっては生成器の診断を取得できません。 |
| `graph-incomplete` | 表示された箇所で参照先を確認します。`dynamic` の `receiver.Run()` はメンバー参照と呼び出しで 2 件と数える場合があります。 |
| `markdown-incomplete` | `sharpdeps check-docs` を実行します。`[7.25–7.65]` などの短縮参照は対応する定義がある場合だけリンクになります。 |

厳密同期の失敗時に表示する診断は、今回の解析結果です。検索には直前に保存した索引を使います。正常終了したプロセスの履歴は `doctor` の警告対象から外れます。C# の解析が完了していれば、Markdown の解析範囲が `Partial` でも `doctor` は `--require-complete` の再実行を勧めません。

## 旧版からの移行

対象のワークスペースで動いている旧版の監視と MCP サーバーを停止し、CLI と拡張機能を合わせて更新してください。SharpDeps 2.0 から 2.3 までは SQLite のスキーマ 6 を使います。

`INDEX_SCHEMA_UPGRADE_REQUIRED` が表示されたら、`sharpdeps sync --trusted --upgrade` を実行してください。書き込みロックを取得し、旧データベースと付随する WAL・SHM を `.sharpdeps/archive/schema-<旧バージョン>-<UTC日時>/` に退避してから再構築します。別の場所に索引を作る場合は、以下の例を参照してください。

2.0、2.1、2.2 で作ったスキーマ 6 の索引は、以前と同じ対象と設定で `sharpdeps sync --trusted --full` を一度実行してください。API の契約、Interceptor の呼び出し箇所、Syntamark 4.1.0 の解析結果を保存します。鮮度の確認だけではこの情報は追加されません。

再構築後に `sharpdeps check-docs` でリンク先を確認してください。見出し ID は大文字と小文字を区別します。見出しが `# Setup` の場合、`[開始](#setup)` は一致し、`[開始](#Setup)` はリンク切れになります。同名の見出しを区別する番号も索引に保存します。パーセント符号化した日本語のリンク先にも対応しています。

```sh
dotnet tool update --global SharpDeps --version 2.3.0
dotnet restore Shop.slnx
sharpdeps sync --trusted --full --target Shop.slnx --index .sharpdeps/v6.sqlite
sharpdeps sync --check --index .sharpdeps/v6.sqlite
sharpdeps mcp --index .sharpdeps/v6.sqlite
```

以降のコマンドとクライアントには同じ `--index` を指定します。旧版の作業ディレクトリを残して VS Code と索引を共有するには、別のチェックアウトで `--index` を省いて実行します。0.x の個別ツールを使っていた場合は、`SharpDeps` の導入前に `dotnet tool list --global` で `sharpdeps` コマンドの重複を確認してください。

| 旧版のコマンド | 2.3 での操作 |
| --- | --- |
| `status`、`sync --check-only` | `sync --check` |
| `index`、`update` | `sync --trusted`。すべて再解析する場合は `--full` を追加 |
| `sharpdeps-mcp` | `sharpdeps mcp` |
| `lookup`、`find-symbols`、`read-symbols` | `locate`、`inspect`、`read` |
| `install`、`agent-export` とそれぞれの削除コマンド | MCP を直接設定するか、スキルを手動で導入します。旧設定は該当のクライアントで管理します。 |

更新プロセスの状態を調べる `coordinator-status` と、プロンプトや更新処理の内部コマンドを廃止しました。実行環境の確認には `doctor` を使えます。

## 索引の同期

最初と同じ解析対象と設定で `sync --trusted` を実行してください。`sync --check --json` はビルドや索引の更新をせずに、追跡中のファイルを読み、保存済みのハッシュと照合します。サイズと更新時刻が同じでも、内容の変更を検出できます。

対象を自動で選べない場合や構成を指定したい場合は、`watch --trusted --target Shop.slnx` で監視できます。監視中のプロセスがあれば、CLI はローカル IPC で同期を依頼します。`--timeout-seconds 0` の場合は書き込み権限を単独で取得する必要があります。

同期結果には、変更なしの `noop`、文書だけを更新する `markdown-delta`、対象内の変更に対する `tier1a-local`、依存先の変更が他のプロジェクトに及ぶ `tier1b-cascade`、全体を再解析する `tier2-full` があります。`files` はワークスペース内の追跡対象の件数です。外部アセンブリへの参照はプロジェクトごとに保存します。[測定条件と再現手順](https://github.com/Htkym/sharpdeps/tree/main/comparison/v2)

### リンクされた Git 作業ツリー

専用の索引がない場合、参照先はメインの索引です。作業ツリーで `sharpdeps sync --trusted` を実行すると、その配下の `.sharpdeps/overlay.sqlite` に変更したシンボルと参照を保存します。削除・置換したファイルの古い情報は検索結果から除きます。メインの索引は変更しません。

`worktree-overlay` の `nodes` と `edges` は、差分を重ねた後に検索できるシンボルと、集約した関係の件数です。通常の同期では、解析で得たノードと個々の参照を数えます。作業ツリー間で入力ファイル数を比べるときは `files` を使います。

メイン側の索引が更新され、`WORKTREE_BASE_CHANGED` が返ったときは、作業ツリーでもう一度同期します。入れ子のソリューションを指定する場合は `--root` に絶対パスを渡します。

リンクされた作業ツリーで `watch`、`sync --upgrade`、`sync --require-complete` を使うには、独立した索引が必要です。例えば CI で全件を検査するには、`sharpdeps sync --trusted --local-index --require-complete` を実行します。共有元の索引を移行する場合は、メインの作業ツリーで `--upgrade` を指定してください。

## 照会の例

```sh
sharpdeps locate 保存 --scope docs
sharpdeps relations IOrderStore --direction incoming --edge-kind calls --include-tests
sharpdeps relations --impact OrderStore.Save src/Orders.cs
sharpdeps relations --impact --git-diff HEAD
sharpdeps inspect OrderStore.Save --include-diagnostics --trusted
sharpdeps read "#42" --trusted --start-line 6 --end-line 12
sharpdeps check-docs --path-prefix docs/
sharpdeps sync --check --json
```

CLI の `check-docs` は MCP の `check_docs` に対応します。MCP の `sync` に `{"checkOnly":true}` を渡すと、ビルドせずに索引の状態を確認できます。

`inspect` には名前や ID を 8 件まで渡せます。`impl_bridge` には実装先を最大 4 件と、残りの件数を表示します。ほかの実装先を調べるには `relations` に `edgeKinds:["implements"]` を指定してください。

### 変更の根拠をまとめて取得する

[比較と検査の手順](changes.ja.md)を参照してください。次の照会には信頼済みの索引が必要です。対象を増やす場合はホストの起動時に `sharpdeps mcp --trusted --repo app=/work/App` のように登録します。照会時の `repos` には登録済みの別名をカンマで区切って渡します。パスの追加や世代の保存は MCP からは行えません。

| ツール | 引数の例 | 結果 |
| --- | --- | --- |
| `relations` | `{"mode":"context_pack","symbol":"IDraftService","maxChars":8000}` | 抜粋、実装、登録箇所、関連文書、解析できなかった範囲 |
| `relations` | `{"mode":"change_impact","symbol":"Reader.Read","tfm":"net11.0","repos":"app"}` | フレームワークを絞った利用箇所 |
| `relations` | `{"mode":"diff","from":"before","to":"after"}` | CLI で保存した 2 世代の差分 |
| `relations` | `{"mode":"diff","tfm":"net10.0..net11.0"}` | 同じ索引内のフレームワークの差分 |
| `relations` | `{"mode":"diff","package":"MyLibrary","candidate":"artifacts/MyLibrary.nupkg"}` | 解決済みの参照と候補の差分、利用箇所 |
| `check_docs` | `{"policy":"rules.json"}` | コード例の診断と依存違反 |

`locate` が同名の候補を複数返したときは、目的の番号を選び、`{"mode":"context_pack","symbol":"#27"}` のように `relations` に渡します。索引の世代が変わったら番号を取り直してください。

`context_pack` と `change_impact` では、`edgeKinds` で宣言や差分と一緒に表示する関係を選べます。探索範囲は自動で決まります。`depth` は `neighbors` だけで使います。`edgeKind` には根拠となった関係が入ります。例として、テストの `calls`、文書の `mentions_symbol`、ハンドラーの `maps_route`、SignalR ハブ宣言の `uses_hub_context` があります。

同期時に Roslyn が確認した Interceptor の呼び出し箇所は、`neighbors`、`change_impact`、`context_pack` に `"edgeKinds":["intercepted_by"]` を指定して調べられます。[履歴や実行時の観測](changes.ja.md#変更履歴や実行時の観測を加える)は CLI で指定します。MCP の `relations` は `history`、`scope`、`trace` を受け付けません。

Markdown の見出しを指定すると、`context_pack` の `kind` が `documents_symbol` の項目に、見出しに対応するシンボルの宣言が入ります。結果が最新で必要な原文が含まれていれば、`evidenceSpan` にあるリポジトリからの相対パスと行番号を引用できます。足りない行は `read` で取得してください。

MCP の `context_pack` では、`items[i].evidenceSpan` が同じページの先行項目を参照する場合があります。`fileIndex` があれば `items[fileIndex].evidenceSpan.filePath`、`keyIndex` があれば `items[keyIndex].evidenceSpan.canonicalKey` を使ってください。どちらも 0 から始まり、別々の項目を指すことがあります。CLI は各範囲に `filePath` と `canonicalKey` を返します。

`limit` で 1 ページの件数を絞れます。`context_pack` と `change_impact` の続きは `completeness.nextOffset` を `offset` に渡して取得します。世代が変わった場合は最初から照会し直します。`policy` は単独で使います。`exitCode` が 4 の応答には `isError` が付きます。

### 同期前に C# の編集箇所を診断する

ファイルを保存してから `sharpdeps inspect OrderStore.Save --include-diagnostics --trusted` を実行します。MCP では信頼済みのサーバーで `inspect` に `{"queries":["OrderStore.Save"],"includeDiagnostics":true}` を渡します。診断には、プロジェクトのコンパイル情報が保存された索引が必要です。ディスク上の宣言を読み取り、索引は書き換えません。未信頼の環境では `WORKSPACE_UNTRUSTED` を返します。

`dirty_diagnostics` には対象の宣言にあるエラーと警告が合わせて最大 20 件表示されます。`+calls` と `-calls` は、索引に保存した呼び出し先と比べて増減した作業ディレクトリ内の呼び出しです。コンパイル情報を読み込んだ後、診断と呼び出しの比較が 500 ミリ秒を超えると `QUERY_TIMEOUT` を返します。呼び出し元やプロジェクト全体を確認する前には再同期してください。

`[stale-lines]` が付いた行番号は引用前に確認してください。信頼済みの作業ディレクトリでは、`read` と `inspect` が編集後の C# や Razor の宣言を探します。`dirty-remapped` が表示された場合、ソースの行番号は現在のものですが、呼び出し元の情報は再同期するまで変わりません。

### Markdown のリンクをたどる

`sharpdeps relations "#42" --edge-kind links_doc` を実行するか、MCP の `relations` に `{"symbol":"#42","edgeKinds":["links_doc"]}` を渡します。`#42` は `locate` で取得した節の ID に置き換えてください。リンク先は文書です。URL に見出し ID があれば、該当する節へ移れます。`inspect` と最短経路の探索（`--to`）でもこの関係を確認できます。変更の影響を調べるときは、目次を経由して無関係なノートまで含めないように文書間のリンクをたどりません。

本文のインラインコードに `OrderStore.SaveAsync` と書くと、同名の宣言が候補になります。検査する名前は YAML に `sharpdeps: { symbols: [OrderStore.SaveAsync] }` と明記します。入れ子の型やジェネリック型でも短い名前を使えます。複数の宣言が一致する場合は、完全修飾名やドキュメント ID で絞ります。

### 依存関係と文書を検査する

`sharpdeps check` は 4 項目をすべて検査します。CLI の `sharpdeps check-docs` と MCP の `check_docs` は、既定では `docs` だけを検査します。循環依存と DI の登録をまとめて調べるには、`sharpdeps check --checks cycles,di` を実行するか、MCP の `check_docs` に `{"checks":["cycles","di"]}` を渡してください。

| 検査 | 確認する内容 |
| --- | --- |
| `docs` | `broken_link` と `unresolved_symbol` は、リンク切れや未解決のシンボル参照がある Markdown の位置と参照先を示します。 |
| `cycles` | `cycle_project` と `cycle_namespace` は、循環経路と、その強連結成分の中で参照回数が最も少ない依存関係を示します。 |
| `di` | `di_captive_dependency` は、シングルトンやホステッドサービスがスコープ付きサービスを直接保持する箇所を示します。`di_unregistered_interface` は、注入先があっても索引に登録が見当たらないインターフェイスを示します。 |
| `routes` | `unlinked_route` と `unlinked_options` は、Markdown からの参照が索引にないルートやオプション型を示します。 |

小文字の `index.md` の YAML フロントマターに `okf_version: "0.3"` のように空でない文字列を指定すると、そのディレクトリが OKF バンドルのルートになります。`/wiki/orders.md#save` は、リンク元を含む最も近いルートからのパスです。バンドルの外では `/` で始まるリンクの検査を省きます。外部 URL にはアクセスしません。

各バンドル直下の `raw/` と `archive/` は既定で文書の検査対象から外れます。原資料を検査するには `sharpdeps check-docs --path-prefix knowledge/raw/` を実行するか、MCP で `{"pathPrefix":"knowledge/raw/"}` を指定します。

ほかのパスを除外するには、`check-docs` または `check` に `--exclude-prefix` を必要な数だけ付けます。MCP の `check_docs` には `{"excludePrefixes":["drafts/","legacy/"]}` を渡します。ワークスペースからの相対パスで指定し、文書とルートの検査結果を絞ります。循環依存と DI の検査はワークスペース全体が対象です。除外したファイルも索引には残ります。

DI の検査は、索引に保存した登録箇所と注入箇所を使います。サービスの有効期間を変更する前に、実行時の条件と登録キーを確認してください。検査結果には最大 100 件の指摘と合計件数を表示します。

### 変更後に実行するテストを選ぶ

`sharpdeps relations --impact --git-diff` は、`HEAD` との差分と未追跡の対象ファイルから変更箇所を探します。ブランチを比較する場合は `--git-diff main...HEAD` と指定します。信頼済みの MCP サーバーでは、`relations` に `{"mode":"impact","gitDiff":"HEAD"}` を渡してください。`gitDiff` は `symbol` や `symbols` と併用できません。

`seeds` は起点、`changeScope` は推定した変更範囲（`local`、`cascade`、`docs-only`）、`hops` は各結果までの最短距離です。変更箇所を索引に照合できない場合にも `truncated` が `true` になります。

CLI の `relations --impact` に対応する MCP の引数は `{"mode":"impact","symbols":["OrderStore.Save","src/Orders.cs"]}` です。変更したシンボルやファイルを起点に、最大 8 ホップまで依存関係を逆にたどります。

`affectedTests` には変更箇所に近い順にテストクラスの完全修飾名が並びます。`--filter-class` に対応するテストランナーでは、この名前を指定してください。確認するルートは `affectedEndpoints`、見直す文書は `affectedDocs` で分かります。既定の応答は 2 KiB 以内です。容量の許す範囲で、テスト、ルート、文書からそれぞれ先頭の 1 件を確保し、残りは種類を問わずホップ数が少ない順に選びます。`truncated` が `true` なら起点を絞るか、`limit` で項目ごとの件数を 256 件まで指定してください。

ほかの検索では既定でテストを除外します。対象プロジェクトの選択や動的に構築されるルートによっては、依存関係の一部が表示されません。

[MCP の引数](contracts/mcp-stdio-v2.ja.md) · [差分同期](contracts/incremental-update-v2.ja.md) · [保存形式](contracts/index-storage-v2.ja.md)

## 検索結果を確認する

- **日本語の機能名しか分からないとき**は、まず `locate` に `{"queries":["保存"]}` を渡します。見つかった節から宣言へ移り、`inspect` で実装や登録を確認します。名前が重複する場合は、同じ世代の `#ID` で絞ります。
- **CLI とエディターで結果が違うとき**は、ルート、索引のパス、世代、対象プロジェクトを照合します。`sharpdeps sync --check --json` で保存済みファイルの変更を確認し、同期後はマップを再読み込みします。`sharpdeps doctor` で実行環境を確認できます。
- **経路を報告するとき**は矢印と関係の種類を併記します。サンプルの `LayoutEditor` から `DisplayHub` までの 7 ホップには、DI や包含関係も含まれます。経路の長さから実行時の呼び出し回数は分かりません。
- **文書を更新したとき**は `sharpdeps check-docs` を実行します。MCP のツール名は `check_docs` です。修正後にもう一度同期して結果を確認します。
