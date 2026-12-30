# SharpDeps 2.3 の Markdown 解析とグラフへの反映

文書の保存後に同期し、CLI では `sharpdeps check-docs`、MCP では `check_docs` でリンクを検査します。見出しに移動できないときは、保存された ID の大文字と小文字、重複時の接尾辞、相対パスを確認します。

`SharpDeps.Analysis.Markdown` は、信頼済みワークスペースの原文を受け取り、見出し、リンク、コード、シンボルへの言及をグラフに反映します。[CLI の操作](cli-skill-v1.ja.md)と[文書・節の識別子](markdown-identity-mentions-v1.ja.md)も参照してください。

## 依存関係の復元

CLI、MCP サーバー、VS Code 拡張機能は Syntamark 4.1.0 を使います。`NuGet.Config` は nuget.org を指定し、`packages.lock.json` にはバージョンとハッシュを記録します。

ソリューションを `dotnet restore --locked-mode` で復元します。[復元検査](../../eng/markdown/Verify-ConsumerArtifacts.mjs)がパッケージの取得元、依存関係、ハッシュ、DLL を[配布時の固定値](markdown-runtime-pin.json)と照合します。配布前に CLI と VSIX に入った DLL も検査します。

## 文書ごとの解析

`LithoSharpMarkdownAdapter` は `MarkdownProfile.Documentation`（`syntamark/4`）を使い、YAML フロントマターを有効にします。通常の索引作成では `MarkdownParser.Analyze` を `MarkdownAnalysisParts.AllFacts` で 1 回呼びます。`Prepare` が取得した `Document` を節の照合、グラフへの投影、シンボル解決で共有します。

フロントマターと脚注の構文を含む文書では、先にヘッダーを読み、`sources[].id` に一度だけ現れる空でない文字列を `ExternalFootnoteLabels` に渡します。大文字と小文字を区別します。文書の解析結果には外部 ID を含む設定のハッシュを記録し、索引には全体で共通の要求設定を保存します。

- `ParserVersion` は `SyntamarkInfo.ParserVersion` と一致し、`ContractVersion` は `4.0` です。`ProfileId` と `OptionsHash` も確認します。オプションには入力と出力の上限、構文の深さ、走査量、機能の選択、フロントマターの復旧方法が含まれます。
- キャッシュを再利用するには、ワークスペース、スコープ、ソース ID、版、原文、オプションがすべて一致する必要があります。原文が変わるとその文書の全文を解析します。更新中にキャンセルや保存の失敗が起きた場合、直前の確定済みデータを引き続き使います。
- `LMD031` など本文の脚注に関する診断は、原文の位置がそろっていれば記録したまま節を索引化します。入力、リソース上限、フロントマターの診断がある場合は処理を中止します。
- `LMD003` はリソース上限に達したことを示します。同じ入力を再解析せず、状態、診断、対象外の範囲を返します。原文の構造が不完全な場合、索引を更新しません。
- 原文の構造をすべて取得できても、HTML などの表示テキストを原文に対応付けられないことがあります。この場合は `LMD006` と不明範囲を保持し、グラフの網羅性を `Partial` とします。

## 原文と位置の対応

`SourceSpan` は、元の UTF-16 コード単位で先頭を 0 とする半開区間です。絵文字、改行、BOM を含む元の座標を使います。未知の位置は `null`、既知の空範囲は長さ 0 です。実体参照やエスケープでは `Map` が返す断片と精度を保持します。 `check --policy` は `MarkdownFence.MapContentSpan` でコード例の診断位置を原文に戻します。

`SectionLocalKey` を同じ解析結果の `MarkdownSection.LocalKey` と照合し、リンク、フェンス、本文、インラインコードが属する節を決めます。先頭の見出しより前は `preamble` です。文書の `TextHash` とフェンスの `ContentSpan` のハッシュは別々に保持します。

フロントマターでは `title`、`tags`、`sharpdeps.id`、`sharpdeps.symbols` を読みます。解析に失敗した YAML は属性に使いません。その他のキーは採用しなかったキーの一覧に残します。フロントマターは省略できます。

## リンクの照合

見出しの `Slug` をそのまま保存します。同じ文書内では `ResolveAnchor` で照合します。別文書へのリンクはワークスペース内の相対パスを解決し、対象文書の見出し ID と照合します。パーセント符号化は 1 回だけ復号し、大文字と小文字を区別します。見出し `# Setup` に対して `#setup` は一致し、`#Setup` は `check-docs` がリンク切れとして報告します。

小文字の `index.md` に YAML の文字列として `okf_version: "0.3"` などを指定すると、そのディレクトリをバンドルのルートとします。先頭が `/` のリンクは、リンク元に最も近いルートから解決します。ルートがない場合や `//` で始まる場合は検査を省きます。各ルート直下の `raw/` と `archive/` を検査するには `--path-prefix` で対象を明示します。

対応する文書や見出しが索引にあれば、`links_doc` でリンク元の節からたどれます。自分自身へのリンクではこの関係を作りません。見出しのないリンクの到達先は文書です。

参照定義の解決は、リンク先のファイルが存在することを保証しません。外部 URL をたどったり、HTML、MDX、コード例を実行したりすることはありません。
