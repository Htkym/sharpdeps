# SharpDeps release notes

## 2.3.0

### English

- Refresh schema 6 indexes with `sharpdeps sync --trusted --full` and the original settings. Sync now stores API contracts and Roslyn-confirmed `intercepted_by` edges. Cycle detection includes these edges.
- [Review changes](docs/changes.md) across snapshots, target frameworks and registered consumers. Compare a proposed NuGet package with the API used at each call site.
- Use `context-pack` to gather source, callers and gaps in one request. MCP `context_pack` can refer to earlier paths and keys on the same page. [Read the response](docs/mcp.md#query-tools).
- Query trusted saved indexes after native MCP discovery on Windows x64 and glibc Linux x64. Use the CLI to add Git history or runtime evidence.
- Check dependency rules against a baseline and compile Markdown examples with project imports. Syntamark 4.1.0 maps errors to the original code fences and recognizes unique OKF source IDs.

### 日本語

- スキーマ 6 の索引は、以前と同じ設定で `sharpdeps sync --trusted --full` を実行して更新してください。同期時に API の契約と Roslyn が確認した `intercepted_by` を保存し、循環依存の検出にも使います。
- [変更の影響](docs/changes.ja.md)を、スナップショット、対象フレームワーク、登録済みリポジトリをまたいで調べられます。NuGet パッケージの更新候補と実際に呼び出している API を比較できます。
- `context-pack` で原文、呼び出し元、未解決の箇所をまとめて取得できます。MCP の `context_pack` では同じページの先行項目にあるパスとキーを参照する場合があります。[応答の読み方](docs/mcp.ja.md#照会の例)
- Windows x64 と Linux x64（glibc）のネイティブ版では、信頼済みの既存索引の準備に先立って MCP のツール一覧を取得できます。Git 履歴や実行時の観測は CLI で追加します。
- 禁止依存をベースラインと照合し、プロジェクトの using を引き継いで Markdown の例をコンパイルできます。Syntamark 4.1.0 でエラーを原稿の行に対応付け、OKF の一意な出典 ID を認識します。

## 2.2.0

- Follow Markdown links to documents and headings with `links_doc` in `inspect` and `relations`. Impact and cycle checks skip these edges.
- Match `Type.Member` in inline code and `sharpdeps.symbols`, including nested and generic types, during full and incremental sync.
- Resolve root-relative links inside OKF bundles. Documentation checks skip each bundle’s `raw/` and `archive/` by default. Use `--path-prefix` to check either directory or repeat `--exclude-prefix` to omit more paths.
- Keep nonstructural footnote diagnostics without blocking indexing. `--require-complete` requires complete C# analysis and Markdown section structure. Run `check-docs` to check references.
- Update to Syntamark 4.0.2 for titled callouts. Run `sharpdeps sync --trusted` once with the original settings to update schema 6 indexes.

## 2.1.0

- Select tests, endpoints and Markdown from Git changes with `relations --impact --git-diff`. Results include the minimum hop count for each target.
- Run `sharpdeps check` for documentation, dependency cycles, service lifetimes and undocumented routes. The six MCP tools include these checks in `check_docs`.
- Use `inspect --include-diagnostics --trusted` to check saved C# edits and compare outgoing calls without updating the index.
- Search declarations and Markdown before restore. Require complete coverage in CI, diagnose setup with `doctor` and archive earlier schemas with `sync --upgrade`.
- Open existing schema 6 indexes. New indexes cache graph traversal data. Trusted sessions share startup discovery and release idle compilations.
- Explore impact, shortest paths and cycles in VS Code. The extension queries the displayed scope, follows unsaved cursors and refreshes the displayed folder in multi-root workspaces.

## 2.0.0

### English

**Migration required.** The CLI, MCP server and VS Code map share SQLite schema 6. Stop older owners, keep the old database with its sidecars and build a fresh index. `--full` cannot convert an older schema. The Quick, Semantic and Query report hosts have been retired. [Migration guide](docs/mcp.md#upgrade-to-sharpdeps-23)

- Install `SharpDeps` with the .NET 11 SDK. Windows x64 and Linux x64 with glibc have a native launcher for standalone Markdown updates. [Offline package list](docs/mcp.md#create-a-saved-index)
- Use `sync --check` for freshness and `sync --trusted` for creation and incremental updates. Linked Git worktrees can store changes in an overlay. Trusted MCP sessions can update a compatible index after saves.
- Start with `locate` for C# name fragments, routes or Japanese terms. Inspect up to eight symbols and trace DI factories, options, Blazor navigation, JS interop, SignalR and EF Core. Use `relations --impact` to select test classes, endpoints and documentation for review.
- Verify moved declarations with trusted `read` or `inspect`. Sync before relying on changed callers. Syntamark 4.0.1 supplies heading IDs and inline code spans. Sync a schema 6 preview index created with Syntamark 3 once, then run `check-docs` for case-sensitive links.
- Review [measured limits](https://github.com/Htkym/sharpdeps/blob/main/comparison/v2/carbon-final.md) for Windows standalone saves, first calls and high-degree impact queries.

### 日本語

**移行が必要です。** CLI、MCP サーバー、VS Code のマップは SQLite のスキーマ 6 を共有します。旧版の監視を停止し、従来のデータベースと付随ファイルを保管してから新しい索引を作成します。`--full` では旧スキーマを変換できません。Quick、Semantic、Query の各レポート用ホストは廃止しました。[移行手順](docs/mcp.ja.md#旧版からの移行)

- .NET 11 SDK で `SharpDeps` を導入します。Windows x64 と Linux x64（glibc）では単独の Markdown 更新にネイティブの起動プログラムを使います。[オフラインで必要なパッケージ](docs/mcp.ja.md)
- 索引の鮮度は `sync --check`、作成と差分更新は `sync --trusted` で行います。Git のリンクされた作業ツリーには差分を保存できます。信頼済みの MCP サーバーは、条件の合う既存の索引を保存時に自動で更新します。
- `locate` で C# の名前の一部、ルート、日本語の用語を検索できます。`inspect` で一度に 8 件まで調べ、DI ファクトリ、Options、Blazor の画面遷移、JS 連携、SignalR、EF Core の関係をたどれます。テスト、ルート、文書への影響は `relations --impact` で確認します。
- 宣言の移動は信頼済みの `read` や `inspect` で確認できます。呼び出し関係の変更は同期後に確認してください。見出し ID とインラインコードの取得には Syntamark 4.0.1 を使います。Syntamark 3 で作ったプレビュー版のスキーマ 6 は、一度同期してから `check-docs` でリンクの大文字と小文字を確認します。
- Windows の単独同期、初回の照会、参照元が多いシンボルの影響調査については、[実測値と未達項目](https://github.com/Htkym/sharpdeps/blob/main/comparison/v2/carbon-final.md)を参照してください。

## 1.0.1

### English

- Restore MCP discovery for the unified `SharpDeps` NuGet package. It now declares both `DotnetTool` and `McpServer` and includes `.mcp/server.json` to launch `sharpdeps mcp` over stdio with the selected workspace.
- Update with `dotnet tool update --global SharpDeps --version 1.0.1`. Existing `sharpdeps mcp` configurations and Schema 5 indexes still work.

### 日本語

- 統合版の `SharpDeps` を NuGet で MCP サーバーとして検索できるようにしました。`DotnetTool` と `McpServer` の両方を宣言し、指定した作業ディレクトリで `sharpdeps mcp` を起動する `.mcp/server.json` を同梱しました。
- `dotnet tool update --global SharpDeps --version 1.0.1` で更新できます。既存の `sharpdeps mcp` の設定と Schema 5 の索引はそのまま使えます。

## 1.0.0

### English

SharpDeps 1.0 brings local C# code search, incremental indexing and a Model Context Protocol (MCP) server to one .NET tool. Install it with the .NET 11 SDK using `dotnet tool install --global SharpDeps --version 1.0.0`.

- Find callers, interface implementations, DI registrations and linked Markdown with `inspect`. Use `locate` for Japanese text, symbols and routes. Use `relations` to trace a path across projects.
- Run `sync` after edits or `watch --trusted` while developing. SharpDeps reuses compiler inputs, checks public API hashes and updates Markdown without loading the entire graph for supported edits.
- On a restored .NET solution with 41 projects and 2,436 inputs, two Windows development runs took 15.02–16.04 s for initial sync and 419–431 ms for a method body edit. Consecutive edits can require broader analysis. [Measurement details](https://github.com/Htkym/sharpdeps/blob/v1.0.0/docs/mcp.md#incremental-indexing-performance)
- Start `sharpdeps mcp` to serve the six tools and `sharpdeps-query` through Skills over MCP. For clients without this extension, use the tools directly or extract the attached `sharpdeps-query-1.0.0.zip` into the client’s skills directory. Verify the ZIP against `SHA256SUMS`.

**Breaking changes.** `SharpDeps` replaces `SharpDeps.Cli` and `SharpDeps.Mcp`. Remove the older CLI if it owns the `sharpdeps` command. Replace `sharpdeps-mcp` with `sharpdeps mcp`. Rebuild Schema 1–4 indexes for Schema 5. Use the same build for all processes sharing an index. In VS Code, rerun **Analyze** to replace report v2 with v3. [Upgrade instructions](https://github.com/Htkym/sharpdeps/blob/v1.0.0/docs/mcp.md#upgrade-from-sharpdeps-0x)

### 日本語

SharpDeps 1.0 では、C# のコード検索、差分同期、MCP サーバーを一つの .NET ツールにまとめました。.NET 11 SDK で `dotnet tool install --global SharpDeps --version 1.0.0` を実行して導入できます。

- `inspect` で呼び出し元、実装先、DI 登録、関連する Markdown をまとめて確認できます。日本語やシンボル名、ルートから探すには `locate`、プロジェクトをまたぐ経路を調べるには `relations` を使います。
- 編集後は `sync` で同期し、開発中は `watch --trusted` で保存を監視できます。コンパイラ入力を再利用し、公開 API のハッシュで再解析の範囲を絞ります。Markdown の段落や見出しの更新では、依存関係全体の読み込みを省けます。
- 41 プロジェクト、入力 2,436 件の .NET ソリューションを復元し、Windows で開発版を 2 回測定しました。初回同期は 15.02～16.04 秒、メソッド本体の編集後は 419～431 ms でした。連続編集では再解析の範囲が広がる場合があります。[測定条件](https://github.com/Htkym/sharpdeps/blob/v1.0.0/docs/mcp.ja.md#差分更新の性能)
- `sharpdeps mcp` で6つのツールと `sharpdeps-query` を配信します。Skills over MCP に未対応でもツールを直接呼び出せます。スキルを手動で導入する場合は、添付の `sharpdeps-query-1.0.0.zip` を `SHA256SUMS` と照合してから、クライアントのスキル用フォルダーに展開してください。

**互換性に関する変更**　`SharpDeps.Cli` と `SharpDeps.Mcp` は `SharpDeps` に統合しました。旧 CLI が `sharpdeps` コマンドを登録している場合は、先に旧 CLI をアンインストールしてください。サーバーの起動コマンドは `sharpdeps-mcp` から `sharpdeps mcp` に変更します。Schema 1～4 の索引は Schema 5 で作り直し、同じ索引を使うプロセスではビルドをそろえてください。VS Code の旧レポートは「解析」を再実行して v3 に更新します。[移行手順](https://github.com/Htkym/sharpdeps/blob/v1.0.0/docs/mcp.ja.md#旧版からの移行)

## 0.7.0

### English

- Introduce SQLite index Schema 4 and a unified workspace-wide graph combining C# declarations, call and type relations, and workspace Markdown documents and symbol references. Indexes created with Schema 1 through 3 must be rebuilt (`sharpdeps index` or MCP `index`); pass `--index` to keep an earlier index file alongside the new one.
- Replace the v1 exploration surface with focused v2 CLI commands and MCP tools: `lookup` (multi-term exact C# lookup and Markdown document-to-symbol lookup), `find-symbols` / `find_symbols`, `read-symbols` / `read_symbols`, `relations`, and `check-docs` / `check_docs`.
- Distribute `SharpDeps.Cli` and `SharpDeps.Mcp` as hybrid RID-specific .NET tools. On Windows x64, `dotnet tool install` and `dnx` select the Native AOT packages (`SharpDeps.Cli.win-x64` and `SharpDeps.Mcp.win-x64`) for fast graph queries while delegating `index`, `update`, and administration to the bundled `managed/` assemblies (`.NET 11` runtime required on `PATH`). Other platforms use the portable CoreCLR packages (`SharpDeps.Cli.any` and `SharpDeps.Mcp.any`).
- Reuse validated saved query answers in a connected Windows MCP server when workspace and index identity match, the WAL is empty, and the filesystem supports oplocks, releasing the handle automatically when a conflicting update or index replacement occurs.

### 日本語

- SQLite 索引スキーマ 4 を導入し、C# の宣言・呼び出し・型参照とワークスペース内の Markdown 文書・シンボル参照を統合したワークスペース横断グラフに対応しました。スキーマ 1〜3 の既存索引は再作成が必要です（`sharpdeps index` または MCP の `index` を実行してください。旧索引を残す場合は `--index` で別パスを指定します）。
- CLI と MCP の照会操作を v2 契約へ整理し、`lookup`（複数語の一括完全一致検索および Markdown 文書からのシンボル参照確認）、`find-symbols` / `find_symbols`、`read-symbols` / `read_symbols`、`relations`、`check-docs` / `check_docs` を提供します。
- `SharpDeps.Cli` と `SharpDeps.Mcp` を RID 別の .NET ツールパッケージとして配布します。Windows x64 では `dotnet tool install` や `dnx` により Native AOT パッケージ（`SharpDeps.Cli.win-x64` / `SharpDeps.Mcp.win-x64`）が自動で選ばれ、グラフ照会をネイティブ実行しつつ、`index`・`update`・管理コマンドでは同梱の `managed/` と PATH 上の .NET 11 ランタイムを使います。その他のプラットフォームではポータブル CoreCLR パッケージ（`SharpDeps.Cli.any` / `SharpDeps.Mcp.any`）が使われます。
- Windows の接続済み MCP サーバーで、ワークスペースと索引の同一性が保たれ、WAL が空で、ファイルシステムが oplock に対応している間は保存済み照会結果を再利用します。索引の更新や置換が起きた場合は通知を受けてハンドルを解放します。

## 0.6.0

### English

- Run SharpDeps on the .NET 11 runtime and use VS Code 1.149 or later for the extension. Semantic analysis supports .NET 10 and .NET 11 C# projects, including mixed solutions, and uses the SDK selected for the target. Quick and saved-index queries do not need the target SDK.
- Select `.slnf` solution filters explicitly in VS Code or pass them to CLI/MCP indexing and updates. The filter limits which projects can be selected; their required references are still loaded. Filtered indexes report `unverified` freshness, and `require-fresh` cannot certify them.
- Recognize C# 15 named unions in Quick and Semantic. Semantic records union case dependencies and links extension indexer reads and writes to their declarations. Quick and Semantic emit report v3 with streamed UTF-8 JSON Lines for declaration and relation evidence. Re-analyze the original target to replace report v2.
- Keep SQLite index schema compatibility. Existing 0.5.1 indexes remain readable; update or rebuild to collect the new facts. Incremental updates reuse analysis only when input and toolchain checks pass, and otherwise re-analyze. Failed updates retain the previous generation.
- Update Markdown analysis to Syntamark 3.0.0 and the stdio server to MCP SDK 2.4.0. Improve saved-index validation, cursor verification and search tokenization for names containing supplementary Unicode letters. See the [upgrade guide](https://github.com/Htkym/sharpdeps/blob/v0.6.0/docs/mcp.md#upgrade-from-051) before updating the tools and extension.

### Known issues

- On Windows without the .NET 11 runtime, the .NET Install Tool can fail with `Cannot connect to C: resolve failed` if Git for Windows tar comes before System32 tar on `PATH`. [Install the runtime manually or change the `PATH` order](https://github.com/Htkym/sharpdeps/blob/v0.6.0/docs/guide.md#windows-automatic-net-11-runtime-installation-fails).

### 日本語

- SharpDeps の実行基盤を .NET 11 ランタイムへ移行し、VS Code 拡張機能の対応バージョンを VS Code 1.149 以降に更新しました。セマンティック解析は .NET 10 と .NET 11 の C# プロジェクト（混在ソリューションを含む）に対応し、対象で選択された SDK を使います。クイック解析と保存済み索引の照会には対象 SDK は不要です。
- VS Code で `.slnf` ソリューションフィルターを明示的に選択でき、CLI／MCP の索引作成や更新にも渡せるようになりました。フィルターは選択可能なプロジェクトを絞り込みますが、必要な参照先は引き続き読み込みます。絞り込んだ索引の鮮度は `unverified` となり、`require-fresh` では最新性を証明できません。
- クイックとセマンティックで C# 15 の名前付きユニオンを認識します。セマンティックはユニオンのケース型への依存を記録し、拡張インデクサーの読み書きを宣言へ関連付けます。クイックとセマンティックは、宣言と関係の根拠を UTF-8 の JSON Lines でストリーム出力する report v3 を出力します。古い report v2 を置き換えるには、元の対象を再解析してください。
- SQLite 索引のスキーマ互換性を維持しています。既存の 0.5.1 索引は引き続き読み取れますが、新しい解析結果を集めるには更新または再構築が必要です。差分更新は入力とツールチェーンの検査を通過した場合のみ解析を再利用し、それ以外は再解析します。更新に失敗しても直前の世代を保持します。
- Markdown 解析を Syntamark 3.0.0 へ、stdio サーバーを MCP SDK 2.4.0 へ更新しました。保存済み索引の検証、カーソルの署名検証、Unicode 補助面の文字を含む名前の検索トークン化を改善しています。ツールと拡張機能を更新する前に[移行手順](https://github.com/Htkym/sharpdeps/blob/v0.6.0/docs/mcp.ja.md#051-からの移行)を確認してください。
- 既知の問題（Windows）: .NET 11 ランタイムがない環境で `PATH` 上に System32 の `tar` より Git for Windows の `tar` が先にあると、.NET Install Tool が `Cannot connect to C: resolve failed` で失敗することがあります（上流の `dotnet/install-scripts#750`）。[ランタイムの手動インストールまたは `PATH` の順序変更](https://github.com/Htkym/sharpdeps/blob/v0.6.0/docs/guide.ja.md#windows-net-11-ランタイムの自動インストールに失敗する)で回避できます。

## 0.5.1

- Index the C# projects you want to investigate in a large solution. Repeat `--project` in the CLI, or pass `target`, `projects` and `configuration` to the MCP `index` and `update` tools. Select both ends of a cross-project call to see its source locations. The existing MCP `arguments` array is also supported.
- Project-scoped indexing reads the selected compilations and their required references. Unused package caches and workspace Markdown are outside that scope. Scoped queries report `unverified` freshness, and `require-fresh` declines to return source when it cannot establish a closed input set. Use a separate `--index` path to keep a whole-workspace index alongside a scoped one.
- Failed index builds and updates keep the previous generation. The CLI and MCP now report the failed stage, which input limit was reached, or the affected project, target framework and a representative diagnostic when available.
- Discover `SharpDeps.Mcp` as an MCP server on NuGet and configure its workspace root through the packaged server manifest. The [MCP guide](https://github.com/Htkym/sharpdeps/blob/v0.5.1/docs/mcp.md) covers setup and project selection. The [VS Code guide](https://github.com/Htkym/sharpdeps/blob/v0.5.1/docs/guide.md) covers the visual dependency map.

## 0.5.0

- Add explicit project-bound agent package export/removal for portable Codex/Copilot packages, Claude Code and OpenCode V2. Routing-only is the default; MCP bundling and source trust are separate choices. Activation remains host-specific and explicit, existing profiles are not edited, and removal preserves an adjacent backup of unchanged owned files. Experimental request-context reuse is never enabled by export.
- Add bounded kind and saved-location hints to ambiguous non-Overview agent candidates without changing ranking or selecting a root. Saved spans are not current-source proof or line numbers. If the hints exceed the existing output budget, restore the previous rows before dropping existing information.
- Record limited natural-task observations and a two-task, four-session follow-up in the [evidence notes](https://github.com/Htkym/sharpdeps/blob/v0.5.0/eng/host-neutral-evidence/candidate-location-real-ai.json). The follow-up retained both answers' fixed-rubric quality with lower observed aggregate tokens and estimated cost; one trial per condition does not establish causality or general savings. Experimental request-context reuse remains opt-in and was disabled in this follow-up.
- Add an experimental, explicitly enabled `prompt-context` CLI entry for bounded source evidence before model exploration. It uses a fixed trusted workspace and existing index, preserves coverage/freshness limits, skips unsupported or failed requests, and never installs hooks or blocks read/search. The documented Claude-style context format is not a universal host hook contract. Later retrieval may duplicate this context and increase tokens; token savings are unverified.
- Separate exploration preparation and query budgets across CLI, MCP and the Query API. Preparation defaults to 30,000 ms and query-only time to 1,000 ms; both accept 10–30,000 ms and reject zero. Timeouts and caller cancellation return no source. Cancellation is cooperative, and process startup and transport are outside these computation limits.
- Discover unscoped names and paths in separate project/variant groups under one saved snapshot. Use `--scope-policy unique` or MCP `scopePolicy: "unique"` for the previous unscoped selection behavior. Explicit scopes and the typed Query API retain unique selection by default.
- Present verified source before optional metadata, report source outcomes, and return complete saved member ranges when a type range exceeds the output budget. CLI exploration also accepts one positional query and defaults its omitted root to the current directory without searching ancestors or creating an index.
- Retain one validated MCP generation by default with a five-minute idle timeout. Windows reuses it only when physical-identity and same-connection validation succeed; unsupported proof and Unix use fresh full validation. One-shot CLI reads remain fresh, and no general latency or memory limit is promised.
- Make SharpDeps an optional source of indexed .NET structural evidence when needed. Reuse evidence already available, allow ordinary reads/search for known locations, and stop when the task has sufficient evidence. Initialization, tool descriptions and new dedicated setup carry the workflow; it is model guidance, not host-enforced tool ordering. Existing owned guidance is not silently upgraded, and user opt-out remains available. Align flat MCP arguments and recoverable input errors. Dedicated setup preserves existing user edits. Update VS Code saved-source encoding handling and provide a separate saved-index update reply timeout.
- Add opt-in overview/evidence/detail retrieval modes independently of agent/audit formatting. Overview defers source bodies and retains bounded saved pointers; known selectors can go directly to evidence, and detail adds related bodies only when requested. Omitted mode preserves existing retrieval. Keep scope, trust, freshness and global wire limits unchanged. Agent output shares file-path mappings and index-wide diagnostics instead of repeating them; token and latency benefits have not been established.
- Keep MCP tool schemas as portable top-level objects so Claude Code does not discard `explore`; conditional argument constraints remain enforced by server validation.
- Refine host-neutral MCP evidence retrieval: opt-in agent overview/evidence outputs defer verbose surrounding metadata, and oversized requested types may return complete contained member ranges without claiming the whole type. Optional saved-selection guards support explicit exact re-fetch across connections while retaining snapshot, scope, hash/span, trust and freshness checks. They are not proof of retained model context; the individual effect of these guards on real-model tokens, cost and quality has not been established.
- Adopt Syntamark 2.0.0 with native YAML parsing and invalid-frontmatter rejection. Preserve the legacy Markdown profile. Incremental Markdown sessions remain an explicit development opt-in, not the default tool behavior.
- Upgrade CLI, MCP and the VS Code extension together to 0.5.0, then reconnect MCP clients. The existing `maxMilliseconds` field now measures query-only time; choose a separate finite preparation budget when needed. Index schemas 1/2/3 remain supported. See the [upgrade guide](https://github.com/Htkym/sharpdeps/blob/v0.5.0/docs/mcp.md#upgrade-from-040) for migration and parser-stamp handling.

## 0.4.0

- Update the extension's bundled Quick, Semantic, and saved Query hosts, including namespace representative files, generated-document identity and registration diagnostics, and readers for index schemas 1/2/3. The old 0.2.1 extension cannot read schema-3 indexes; updating an external CLI does not replace its bundled reader.
- Add agent/audit exploration formats, bounded member overviews and saved call witnesses, and explicit Debug-preference scope selection while preserving scope, uncertainty, and output limits.
- Retain verified source-generated and package-derived compilation bodies with explicit provenance. Reject missing or inconsistent restore, archive, extracted-source, or compilation evidence; validate lock evidence when required or selected.
- Capture direct member relationships and bounded registration, extension-binding, and HttpGet declaration facts. Look up captured HttpGet templates by exact literal without inferring effective routes.
- Reduce repeated snapshot preparation, catalog scans, SQLite insert setup, and duplicate graph-header storage while preserving structural validation, full source verification, cancellation, and publication guards.
- Add recoverable CLI/MCP setup commands, support explicit zero computation timeouts, and fix Unix IPC listener replacement. Report saved-source provenance without falsely marking complete query results as truncated.
- Adopt the verified Syntamark 1.2.0 runtime/source pair. Reuse immutable Markdown facts and CodeSpan evidence, bind both new parse options, and retain conservative symbol certainty and the legacy profile.
- Create new indexes with schema 3 while retaining readers for schemas 1/2/3. Generated bodies require schema 2 or later and package-derived bodies require schema 3; incompatible writes fail without an in-place migration. Keep previous indexes and use a fresh path to collect the new facts. The 0.3.0 tools cannot read schema-3 indexes. See [upgrade instructions](https://github.com/Htkym/sharpdeps/blob/v0.4.0/docs/mcp.md#upgrade-from-030).
- Package the extension, SharpDeps.Cli, and SharpDeps.Mcp together as 0.4.0 for Visual Studio Marketplace, NuGet.org, and GitHub Release assets with checksums. Open VSX publication is not included. Reject missing required credentials for the selected marketplaces before publication. Check each registry or release page for actual availability.

## 0.3.0

- Add shared CLI/MCP `explore` queries for scoped Roslyn symbols, related names, exact identities, and source paths. Return bounded saved source ranges with hashes, UTF-16 spans, semantic certainty, freshness, and explicit omissions.
- Replace the separate MCP query tools with one typed `explore` tool and one text result. Existing CLI query commands remain available; trusted MCP indexing and updates still require host-side opt-in.
- Track field and event declarations through Roslyn extraction and saved-index publication. Retain Markdown links, Partial coverage, and source verification.
- Rebuild selected targets into a new index when upgrading from 0.2.3. Do not rely on automatic migration or reuse of older semantic extraction proofs. See [upgrade instructions](https://github.com/Htkym/sharpdeps/blob/v0.3.0/docs/mcp.md#upgrade-from-023).
- Exploration may still require additional source reads; fewer tool calls or lower model-context usage are not guaranteed.
- Publish only the NuGet tools as 0.3.0, retaining Syntamark 1.0.0. The Visual Studio Marketplace extension remains at 0.2.1; no new VSIX or Open VSX publication is included.

## 0.2.3

- Fix root indexing when Markdown has a partial decoded-text mapping but complete raw source positions. Preserve Partial coverage, section identities, and parser diagnostics.
- Resolve Markdown symbol links using code catalog coverage independently of document coverage, and report actionable CLI indexing errors.
- Publish only the NuGet tools as 0.2.3. The Visual Studio Marketplace extension remains at 0.2.1. This release includes no new VSIX and does not publish an extension to Open VSX.

## 0.2.2

- Add the existing VS Code extension icon to the SharpDeps.Cli and SharpDeps.Mcp NuGet packages.
- Publish only the NuGet tools as 0.2.2. The Visual Studio Marketplace extension remains at 0.2.1. This release includes no new VSIX and does not publish an extension to Open VSX.

## 0.2.1 (2026-10-17)

- Read freshness-proof files with at most four workers while preserving full byte hashing, path/link checks, byte budgets, deterministic proof ordering, and cancellation.
- In a fixed three-project Windows comparison with Syntamark 1.0.0, the packaged CLI's verified-current context median decreased from 15.35 seconds to 8.36 seconds, with three measured samples per version. SDK size, filesystem caches, and host load still affect latency; the existing 30-second query maximum is unchanged.
- Generate GitHub release notes from the selected version's changelog section rather than copying the full release history.

## 0.2.0 (2026-10-17)

- Publish the VSIX, SharpDeps.Cli, and optional SharpDeps.Mcp together as version 0.2.0.
- Add saved-index CLI queries and context output with explicit freshness and trust boundaries and incremental reuse for supported closed inputs.
- Add an optional stdio MCP adapter for status, search, symbol, callers, callees, impact, and context. Mutations require explicit host-side opt-in and workspace trust.
- Follow newly committed saved-index generations in the editor, preserve namespace navigation, and improve keyboard selection and evidence navigation.
- Use the verified Syntamark 1.0.0 runtime/source pair. Reuse hashing buffers and avoid duplicate graph deserialization.
- Freshness-proof buffer reuse reduces allocations, not full input verification. Large SDK inputs can still make require-fresh queries slow, and the existing query timeout still applies.

## 0.1.0

- Interactive SVG graph and table views at project, namespace, and type granularity, with hierarchy navigation, search, filters, and cycle detection.
- Quick analysis without an SDK, and explicit MSBuild/Roslyn Semantic analysis with configuration and target-framework selection.
- Dependency evidence and declarations that open in the editor, including generated documents.
- Horizontal/vertical layout, zoom, spacing, resizable panes, keyboard navigation, and saved view state.
- English/Japanese UI with a top-menu language switch.
- English and Japanese user guides with screenshots of the current workbench.
- Mermaid, JSON, SVG, PNG, and evidence-backed clipboard exports of the current selection.
- Cancelled or failed analyses preserve the last successful result; stale results identify changed inputs.
- Correct project-kind detection in Semantic mode and SDK import recognition in Quick mode.
- Removed the unused Mermaid renderer and graph prototype from the build and package.
