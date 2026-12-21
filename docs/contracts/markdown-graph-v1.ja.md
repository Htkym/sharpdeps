# 固定Markdown packageから文書graphを作る契約

この契約は固定Markdown runtimeのfactsからHarness graphを作る現行adapterを記述します。CLIの索引作成は準備済みfactsを文書・節の照合、投影、mention解決へ渡します。利用手順は[CLI契約](cli-skill-v1.ja.md)、永続IDは[Markdown identity契約](markdown-identity-mentions-v1.ja.md)を参照してください。

`SharpDeps.Analysis.Markdown` は .NET 11 のライブラリです。Contracts と Core、固定した Syntamark を使って、文書から見出し、リンク、シンボルへの言及を取り出します。

## 固定artifactと起動

`Syntamark` と `Syntamark.Source` はどちらも 3.0.0 に固定します。ソースパッケージは照合用に復元し、コンパイルには含めません。YAML の解析には Syntamark の機能を使います。固定値は [markdown-runtime-pin.json](markdown-runtime-pin.json) にあります。

復元後に `Verify-ConsumerArtifacts.mjs` でランタイム、ソース、DLL と依存関係を照合します。実行時は `MarkdownRuntimePin` がロード済み DLL のハッシュを初回だけ検査し、結果をプロセス内で共有します。呼び出し側のパーサーバージョンは毎回検査し、不一致の場合は処理を中止します。

`eng/markdown/feed` の原本を `NuGet.Config` のパッケージソースの対応付けで選択します。CLI、MCP、VS Code の同梱 CLI は同じランタイムを使います。

## 元factsを保持する投影

`LithoSharpMarkdownAdapter.Analyze` は供給本文とopaque scope/source/versionを公開facadeへ渡します。`MarkdownGraphProjection.Facts` とtyped bindingはfrontmatter、heading、section、link、fence、text region、diagnostics、coverageを元の不変DTOとして保持します。raw UTF-16 span、decoded source segments、Atomic/Unknown、`Map` のRawFragmentsを独自の1:1位置へ変換しません。

現行pinはSyntamark 3.0.0、ContractVersion 2.0、legacy profileの`lithosharp-markdown/1`です。`Prepare`はfactsと補助構文木を一度取得し、`Project`と`ResolvePrepared`が同じ入力へ再利用します。補助構文木が不足しても、完全なfactsを不足したfactsへ置き換えません。準備済み入力はworkspace、scope/source/version、原文、parser stampに加え、`MaxInputUtf16`、`MaxOutputItems`、`MaxNestingDepth`、`MaxScanUnits`、`ProfileId`、`OptionsSchemaVersion`、`FrontMatterRecovery`、`InputKind`の8項目へ結び付けます。差異がある入力への流用を拒否します。

document、section、frontmatter、code fence、link target nodeとcontains/markdown-link edgeを新harness envelopeへ投影します。heading本文/level/anchor、section direct/subtree span、link label/target/reference/image、fence info/content/closing stateはtyped bindingから読めます。原文全体のTextHashとfenceの原文ContentSpanのhashを区別します。検索fieldは元のtext projectionを保持します。

frontmatterの意味付けは `title`、`tags`、`sharpdeps.id`、`sharpdeps.symbols` のwhitelistです。これらもsource YAML nodeとして保持し、任意の型生成・include・実行やsymbolの確定に使いません。非採用keyは一覧に記録します。frontmatter AbsentのREADMEをmissing metadata errorにしません。full source factsの保持と検索/graphの属性whitelistは別の責務です。

## identity、位置、未解決

workspace/document UUIDは永続ownerが供給します。parser SourceIdやheading LocalKeyからdurable document/section IDを割り当てません。section tokenは現在のraw TextHashに結び付いたcallerの確定済み対応だけを `hsec` へ写します。未知keyや重複identity、不一致hashを拒否します。対応がないsectionとlink/fence等のfactには `hmdf` のsnapshot-local IDを使い、durable IDとは扱いません。snapshot-local framingはdocument、scope/source/version、snapshot/generation、raw hash、parser/options、fact kind/local keyを含みます。

section所有は開始位置のbinary lookupと親階層で選び、各factでsection全件を走査しません。未知の位置はnull、既知空spanはlength 0のままです。source/version/hashを位置と一緒に保持します。

MarkdownのResolvedReferenceは同一文書のdefinition解決だけです。file/anchor/member targetの確定とは扱わず、graph edgeはCandidateまたはUnresolvedです。relative path/root外判定、broken file/anchor、symbol候補とmove/section matchingは文書・節IDと差分更新のownerが扱います。外部URLをcrawlせず、HTML/MDX/fenceを実行・描画しません。

parse Failedはgraph Failed、Partial/unknown mappingと未完了identity/target解決はgraph Partialです。parser statusとprojection reasonsを別に保持し、空配列で未完了を隠しません。coordinatorのpublish世代、cache、保存/完全graph検証は索引保存、Query、coordinatorの各処理で扱います。

## trust

索引の更新にはワークスペースの信頼が必要です。信頼の指定が外部サービスへの送信を許可することはありません。取り消した処理の結果は返しません。
