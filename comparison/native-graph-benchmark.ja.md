# 旧版の記録 — Native AOT 版の照会時間

> この資料は当時のコマンド、索引、実測値を保存したものです。SharpDeps 2.0 では[現行の操作手順](../docs/mcp.ja.md)と[V2 の測定結果](v2/carbon-final.md)を参照してください。

Windows x64、.NET SDK 11.0.100 で、SharpDeps のコミット `7cbd69c` を新規チェックアウトから発行した。大規模な EF Core 索引では、新しいプロセスから応答を得るまでの中央値が、CLI と MCP の両方で 50 ms を下回った。検索ではそれぞれ 15 回中 1 回が 50 ms を超えた。

接続後の性能については、索引の読み取りを改善した版で、未照会の名前・同じ質問の反復・一括照会を改めて測定した。実際のツール応答とホスト全体のトークン数も比較している。[接続済み MCP の比較結果](connected-query-results.ja.md)

## EF Core

同じ Schema 4 の索引（3,722 ファイル、112,923 ノード、956,853 エッジ、第1世代）に対し、変更前のマネージド版 `8e96e15`、変更後のマネージド版と Native AOT 版を各 15 回、順序を入れ替えて測定した。OS のファイルキャッシュは消去していない。検索語は `DbContext`。文書検査は索引全体に対して行い、相対リンクの問題 6 件を返した。CLI・MCP とも全試行で、JSON 内容の SHA-256 が変更前と一致した。

| 測定対象 | 操作 | 変更前のマネージド版 | 変更後のマネージド版 | Native AOT 版 | Native で 50 ms 以内 |
|---|---|---:|---:|---:|---:|
| CLI 起動〜終了 | find-symbols | 213.66 ms | 184.60 ms | 33.78 ms | 14/15 |
| CLI 起動〜終了 | check-docs | 192.46 ms | 174.50 ms | 35.45 ms | 15/15 |
| MCP 起動〜初回答 | find_symbols | 315.19 ms | 279.92 ms | 34.37 ms | 14/15 |
| MCP 起動〜初回答 | check_docs | 299.93 ms | 285.92 ms | 33.57 ms | 15/15 |

CLI はプロセス作成から出力の受け取りとプロセス終了までを含む。MCP はプロセス作成、initialize、initialized、tools/call の応答受信までを含む。Native CLI 検索の最初の試行は 209.11 ms、残る 14 回はすべて 50 ms 以内だった。Native MCP 検索の最大は 51.15 ms。起動済みの接続で同じ問い合わせを繰り返した場合の中央値は、検索 8.36 ms、文書検査 6.94 ms だった。

各試行の応答と世代を検証しながら時間を測るには次のコマンドを使う。NETROOT は EF Core のワークスペースの絶対パスに置き換える。[発行手順](../docs/mcp.ja.md)

```powershell
python comparison/measure_graph_queries.py --root NETROOT --index .sharpdeps/catalog-v4.sqlite --term DbContext --cli artifacts/sharpdeps-native/sharpdeps.exe --mcp artifacts/sharpdeps-mcp-native/sharpdeps-mcp.exe --runs 15
```

## CodeGraph とのソース探索比較

Orleans の `IGrainReferenceRuntime` を名前で検索し、最上位の結果が `src/Orleans.Core.Abstractions/Runtime/IGrainReferenceRuntime.cs` の宣言（12〜48 行）を指すことを確認した。双方で検索件数の上限を 1 にした。両者が解析した C# 590 ファイルのバイト列はすべて一致する。SharpDeps の索引には追加で生成 C# 16 ファイルと設定・Markdown が入る。CodeGraph は公式 Windows 配布の起動オプションを使い、デーモンと監視を無効にした。MCP の反復は同じ接続を使う。[CodeGraph 1.6.7](https://github.com/colbymchenry/codegraph/releases/tag/v1.6.7)

| Orleans の所要時間の中央値 | SharpDeps Native | CodeGraph |
|---|---:|---:|
| CLI 起動〜結果を出力して終了、各 9 回 | 34.34 ms | 147.03 ms |
| MCP 起動〜初回答、各 9 回 | 33.17 ms | 947.07 ms |
| MCP 初期化後の初回 RPC、各 9 回 | 19.29 ms | 772.94 ms |
| MCP 同一接続での反復、各 36 回 | 8.00 ms | 1.75 ms |

生成物の差を除いた C# 2 ファイルの共通フィクスチャでも正しい宣言行が返った。この場合の CLI は SharpDeps 25.55 ms、CodeGraph 138.81 ms、MCP の反復は SharpDeps 8.87 ms、CodeGraph 1.83 ms だった。

## Graphify との文書照合比較

同じ Markdown と C# から、仕様書に関連する型とその宣言位置を求めた。両者が追跡できるように文書に相対リンクを 1 本加えたフィクスチャを使い、いずれも同じ宣言の 12 行目に到達した。SharpDeps は find_symbols と relations、Graphify は経路探索とノード詳細取得を行った。Graphify はローカル抽出で構築し、外部 LLM は使っていない。[Graphify 0.9.127 の測定対象リビジョン](https://github.com/Graphify-Labs/graphify/tree/da1245e367935c31d41d6ec99d9d9b6f6f213134)

| 1 問・2 操作の所要時間の中央値 | SharpDeps Native | Graphify |
|---|---:|---:|
| CLI を 2 回起動して回答、各 7 回 | 75.34 ms | 1,334.71 ms |
| MCP 起動〜初回答、各 5 回 | 43.99 ms | 1,560.15 ms |
| MCP 初期化・ツール一覧取得後の初回答、各 5 回 | 23.61 ms | 65.86 ms |
| MCP 同一接続での反復、各 7 回 | 14.23 ms | 3.38 ms |

同じ入力からの索引作成は各 1 回で SharpDeps が 3.69 秒、Graphify が 1.27 秒だった。SharpDeps の依存パッケージは事前に復元した。相対リンクを追加する前の文書でも、SharpDeps は frontmatter の `sharpdeps.symbols` から `documents_symbol` の候補を返した。Graphify の今回のローカル抽出条件では、元の文書から型への有向経路は見つからなかった。

## 接続済み MCP の改善後に再計測した CLI と初回応答

Windows x64 でコード版 `2d46421` の CLI と MCP を Release 発行した。EF Core の既存索引に対して各11回、新しいプロセスから `DbContext` の検索と文書診断を実行した。各試行で CLI と MCP の応答内容を照合した。OS のファイルキャッシュは消去していない。

| EF Core | CLI 起動〜終了、中央値 | 50 ms 以内 | MCP 起動〜初回答、中央値 | 50 ms 以内 |
|---|---:|---:|---:|---:|
| シンボル検索 | 37.18 ms | 11 / 11 | 41.46 ms | 10 / 11 |
| 文書診断 | 36.29 ms | 11 / 11 | 36.36 ms | 11 / 11 |

同じ Orleans の宣言と Markdown のフィクスチャを使い、CLI が正しい宣言位置と文書の根拠を出力して終了するまでを各7回、製品の実行順を入れ替えて計測した。CodeGraph は検索結果を1件に絞った。Graphify は経路探索と型の説明を別プロセスで並列に実行した。

| CLI の課題 | SharpDeps `lookup` | 比較対象 |
|---|---:|---:|
| 宣言を1件検索 | 39.60 ms | CodeGraph 204.29 ms |
| Markdown と型の関連・宣言位置 | 36.14 ms | Graphify 672.85 ms |

Orleans の `SerializerGenerator.cs` 1294 行目からの呼び出しを、既存の `relations` で各7回調べた。論理シンボル ID では変更前の 188.46 ms から 32.86 ms、ビルドごとの occurrence ID では 192.03 ms から 33.07 ms になった。いずれも呼び出しの種類・位置・確度を含む応答全体の SHA-256 が変更前と一致した。

CLI 実行ファイルの SHA-256 は `fb1aee7ec5ce9cb4a9e0c7aa67aefb3f20496236801ecf79dffc54407775e1c7`。EF Core の再現には上記の `measure_graph_queries.py` で同じバイナリを指定し、`--runs 11` を使う。
