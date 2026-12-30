# SharpDeps 2.3 documentation · ドキュメント一覧

[English README](../README.md) · [日本語 README](../README.ja.md) · [Release notes / 変更履歴](../CHANGELOG.md) · [AI guide](../llms.txt)

SharpDeps indexes C#, Razor and Markdown locally. Use the same workspace root for the CLI, MCP server and VS Code extension. For a feature name or route, start with `locate`. For a known C# symbol, start with `inspect`. In a trusted change review, start with `relations` and `{"mode":"context_pack","symbol":"IDraftService.SaveAsync"}`.

CLI、MCP サーバー、VS Code 拡張機能で同じワークスペースのルートを指定します。機能名やルートから探す場合は `locate`、C# のシンボル名が分かる場合は `inspect` を使います。信頼済みの索引で変更の根拠をまとめて調べる場合は、まず `relations` の `context_pack` を使います。

## Start here · 目的別ガイド

| Task | English | 日本語 |
| --- | --- | --- |
| Installation | [Install and sync](mcp.md#create-a-saved-index) | [導入と初回同期](mcp.ja.md) |
| Migration | [Upgrade to SharpDeps 2.3](mcp.md#upgrade-to-sharpdeps-23) | [旧版からの移行](mcp.ja.md#旧版からの移行) |
| Change analysis | [Compare snapshots and consumers](changes.md) | [変更の影響を調べる](changes.ja.md) |
| AI clients | [Connect MCP](mcp.md#connect-the-mcp-server) | [MCP クライアントの接続](mcp.ja.md#mcp-サーバーを接続する) |
| Agent instructions | [Bundled skill](../skills/sharpdeps-query/SKILL.md) | [同梱スキル](../skills/sharpdeps-query/SKILL.ja.md) |
| Changed code | [Impact and test selection](mcp.md#select-tests-after-an-edit) | [変更後のテスト選択](mcp.ja.md#変更後に実行するテストを選ぶ) |
| VS Code | [Open the dependency map](guide.md) | [依存関係マップ](guide.ja.md) |
| Git | [Worktree overlays](mcp.md#linked-git-worktrees) | [リンクされた作業ツリー](mcp.ja.md#リンクされた-git-作業ツリー) |

## Contracts · 実装仕様

The numbers in contract filenames identify individual formats or document series. SharpDeps 2.3 uses SQLite schema 6, graph JSON version 2 and VS Code export JSON version 1.

ファイル名の版は各形式や文書の系列を示します。製品の版とは別に、SQLite のスキーマ、グラフ JSON、VS Code の出力形式を管理します。

| Area | References |
| --- | --- |
| CLI and MCP | [操作とツールの対応](contracts/cli-skill-v1.ja.md) · [stdio と権限](contracts/mcp-stdio-v2.ja.md) · [Graph queries](contracts/symbol-investigation.md) |
| Search | [検索の起点](contracts/query-context-v1.ja.md) · [グラフの識別子](contracts/harness-v1.ja.md) · [型とメンバー](contracts/member-graph-v1.ja.md) |
| Index | [保存形式](contracts/index-storage-v2.ja.md) · [差分同期](contracts/incremental-update-v2.ja.md) · [SDK reuse](contracts/sdk-reuse-profiles.md) |
| Ownership | [ローカル IPC](contracts/coordinator-ipc-v1.ja.md) · [保存時の監視](contracts/saved-input-watch-v1.ja.md) |
| Markdown | [解析とリンク](contracts/markdown-graph-v1.ja.md) · [文書と節の識別](contracts/markdown-identity-mentions-v1.ja.md) · [Runtime pin](contracts/markdown-runtime-pin.json) |
| VS Code | [索引の読み取り](contracts/saved-query-provider-v1.ja.md) · [更新と信頼](contracts/saved-primary-action-v1.ja.md) · [ソースからの復帰](contracts/saved-source-return-v1.ja.md) · [出力](contracts/saved-query-export-v1.ja.md) |

## Verification · 検証と制約

- [SharpDeps 2.1 measurements](../comparison/v2/sharpdeps-2.1.md) · [日本語](../comparison/v2/sharpdeps-2.1.ja.md) · [Measurement history](../comparison/v2/README.md). The reports separate first calls, standalone CLI runs and resident sessions.
- [Phase diagnostics](metrics.md) and [Windows process observation](process-observation.md) explain how to collect evidence and interpret missing data.
- [OpenCode context reuse](context-reuse.md) describes an optional experiment outside the distributed tool.

## Archive · 旧版の記録

The following studies preserve the commands and results from their original runs. 旧版のコマンドと実測値を当時のまま収録しています。現行版の導入手順は上のガイドを参照してください。

[Multihop study](multihop-comparison-results.md) · [Forced verification](forced-verification-results.md) · [MCP 比較手順](../comparison/connected-queries.ja.md) · [MCP 比較結果](../comparison/connected-query-results.ja.md) · [Native AOT 比較](../comparison/native-graph-benchmark.ja.md)
