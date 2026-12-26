# SharpDeps 2.1 の依存関係マップの出力

[VS Code のマップ](../guide.ja.md)から、現在の表示範囲を共有できます。出力は[保存済み索引](saved-query-provider-v1.ja.md)のスナップショットと画面の選択に結び付いています。

| 操作 | 内容 |
| --- | --- |
| **Copy for agent** | 要約と JSON をクリップボードにコピーします。 |
| **Export** | JSON、Mermaid、SVG、PNG のいずれかで表示範囲を保存します。 |
| **SharpDeps: Copy Mermaid Source** | Mermaid の定義をコピーします。 |

## JSON の形式

`src/export/savedQueryExport.ts` の `SavedQueryExport` は `kind: "sharpdeps.saved-query-export"`、`version: 1` です。製品のバージョンや [SQLite のスキーマ](index-storage-v2.ja.md)とは独立しています。

- `analysisId`、`snapshot`、`selectedVariantId` で解析対象と世代、選択した構成を識別します。応答のワークスペース、スナップショット、世代、構成が一致しない場合は出力を中止します。
- `scope`、`filters`、`includedNodeIds`、`display` には表示範囲と保存済みの ID を記録します。`display.truncated` は画面側の上限を示します。
- `responses` には検索ごとの結果、候補、未解決項目、確度、解析範囲を記録します。各応答の `truncated` と画面の省略は個別に確認します。

## 共有する前に

出力の直前に解析対象と表示が有効か確認します。表示が切り替わった場合は、最新のマップで範囲を選び直してください。JSON はソース本文、ファイルのパス、行や列の位置を省きます。型名、シグネチャ、ラベルに機密情報が含まれる可能性があるため、外部へ渡す前に内容を確認してください。
