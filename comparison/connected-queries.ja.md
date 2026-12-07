# 接続済み MCP の比較を再現する

Orleans v9.0.0 の型・メソッドと、Markdown で参照された型の宣言を同じ位置情報で検証する。各ツールの索引作成とエージェント実行は別々に行う。通常の計測では外部のモデルを呼び出さない。

## コーパスとツール

Orleans の対象はコミット `cea079a8d289c6384c03a65a69f98cb0ac8510e9`。ソースは原本と同じバイト列で用意する。下記は SharpDeps のルートから実行する例である。既存の索引データを使う場合は、新規コーパスの作成を省略できる。

```powershell
git -c core.autocrlf=false clone --depth 1 --branch v9.0.0 https://github.com/dotnet/orleans.git work/orleans
python comparison/stage_connected_corpora.py work/orleans work
```

ステージングでは6プロジェクトの C# 590ファイルを SHA-256 で検証し、CodeGraph 用コピーと文書照合用コピー2組を作る。文書は成果物に含まれる [reference-invocation.md](connected-query-fixture/docs/reference-invocation.md) を使う。各課題の検索語・宣言位置・ソースハッシュは [connected-query-workload.json](connected-query-workload.json) にある。

- SharpDeps は基準版 `7cbd69c` と比較する版を個別に native publish する。[発行手順](../docs/mcp.ja.md)
- CodeGraph は公式配布の `@colbymchenry/codegraph@1.6.7`、Graphify は `graphifyy==0.9.127` を使う。[CodeGraph の配布情報](https://github.com/colbymchenry/codegraph/releases/tag/v1.6.7)・[Graphify のソース](https://github.com/Graphify-Labs/graphify/tree/da1245e367935c31d41d6ec99d9d9b6f6f213134)
- Python の計測環境に `tiktoken==0.14.0` を入れる。トークン数の比較には `o200k_base` を使う。

次の例では基準版の CLI を `sharpdeps` として呼び出す。両方の SharpDeps に同じ索引パスを設定する。Windows で `codegraph` が PowerShell スクリプトの場合、設定ファイルの起動コマンドには同梱の node.exe、公式ランチャーの起動オプション、codegraph.js の順に指定する。SharpDeps の実行ファイルには .exe を付ける。

```powershell
dotnet restore work/orleans/src/Orleans.Core/Orleans.Core.csproj
sharpdeps index --root (Resolve-Path work/orleans) --target src/Orleans.Core/Orleans.Core.csproj --trusted
dotnet restore work/docs-sharpdeps/ReferenceSlice.csproj
sharpdeps index --root (Resolve-Path work/docs-sharpdeps) --target ReferenceSlice.csproj --trusted
codegraph init work/orleans-codegraph --yes --local-only
Push-Location work/docs-graphify
graphify update . --no-cluster
Pop-Location
```

## 実行と読み方

[設定例](connected-query-settings.example.json) のルートとコマンドを実際の場所に合わせる。設定の相対パスは設定を生成するプロセスの作業ディレクトリを起点にする。CodeGraph の `CODEGRAPH_MCP_TOOLS=search` は、計測で呼ぶ検索ツールを tools/list に掲載するために指定する。

```powershell
python comparison/prepare_connected_queries.py comparison/connected-query-settings.example.json connected-config.json
python comparison/measure_connected_queries.py connected-config.json connected-results --rounds 7 --repeats 5
```

実行順はラウンドごとに固定シードで入れ替える。新しい接続での最初の照会、同じ接続で初めて使う別の名前、既出の同一照会を区別する。単一課題しかない対照群の `rotating` は同じ課題の2回目である。3型の比較では CodeGraph を逐次・並列で、文書照合では Graphify の2操作を逐次・並列で実行し、1操作の経路探索も検証する。outgoing 関係の ID は事前に保存済み索引から取得し、計測対象の応答に、GrainReference.cs の422行目から IGrainReferenceRuntime.InvokeMethodAsync への解決済み呼び出しが含まれることを検証する。基準版と比較版の従来操作は、同一索引に対する応答 JSON をハッシュで照合する。

`trials.jsonl` にリクエスト、実際の応答テキスト、各 RPC の経過時間、正誤、トークン数を保存する。入力はツール名と引数の JSON、出力はモデルに渡るテキストを数える。ツール定義とサーバー指示は、全件を1セッションにつき1回読み込んだときの推定値として別に示す。通信上の JSON エスケープや重複する structuredContent は加算しない。

モデルを使う比較には、認証済みの Codex CLI と利用枠が必要である。同じ作業ディレクトリと同じ課題を使用し、SharpDeps でソース検証を許可する場合は両版の command に `--trusted` を追加する。結果は独立した出力先に保存する。

```powershell
python comparison/measure_connected_agent.py connected-config.json codegraph agent-codegraph work/neutral
python comparison/measure_connected_agent.py connected-config.json lookup-name agent-lookup work/neutral
```

`work/neutral` は空の作業ディレクトリを用意する。文書課題には `graphify` と `lookup-doc` を指定する。ホストが返した input_tokens には cached_input_tokens を含む。最終回答とツール失敗を transcript.jsonl で照合してから入出力合計を比較する。
