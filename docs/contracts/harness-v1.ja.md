# SharpDeps 2.0 の識別子 v1 とグラフ JSON v2

[CLI](cli-skill-v1.ja.md) が解析結果をグラフにまとめ、[SQLite 索引](index-storage-v2.ja.md)に保存します。製品のバージョン、グラフの形式、識別子の形式、SQLite のスキーマは独立して管理します。

## グラフと識別子の形式

グラフの `format` は `sharpdeps-harness-graph`、`schemaVersion` は `2` です。識別子の形式は `sharpdeps-harness/1` です。VS Code の[エクスポート用 JSON](saved-query-export-v1.ja.md) は別の形式を使います。

データ型は `Contracts/Harness`、識別子を組み立てる関数は `Core/Identity/HarnessIdentity` にあります。Contracts と Core に Markdown、MSBuild、SQLite、VS Code、Node.js の依存関係を追加しません。表示側は[保存済み索引の読み取り](saved-query-provider-v1.ja.md)に従います。

## 永続識別子

呼び出し側は保存済みの空でない UUID を渡します。ワークスペース ID は `hw_` に小文字の UUID（N 形式）を続けます。同じワークスペースを移動した場合は UUID を維持し、ルートの正規パスを更新します。別のワークスペースには別の UUID を割り当てます。

| 接頭辞 | 識別に使う入力 |
| --- | --- |
| `hpr` | ワークスペース UUID とプロジェクトの相対パスから得た初期値 |
| `hsym` | ワークスペース UUID、永続プロジェクト ID、種類、正規化した完全なシグネチャ |
| `hvar` | ワークスペース UUID、プロジェクト ID、TFM、構成、プラットフォーム、RID |
| `hocc` | ワークスペース UUID、論理シンボル ID、構成の ID |
| `hdoc` | ワークスペース UUID と文書の永続 UUID |
| `hsec` | ワークスペース UUID、文書 ID、確定した節のトークン |

これらの値は SHA-256 の 64 桁のハッシュを使います。識別子の版、接頭辞、各フィールドを順に処理します。`null` は 1 バイトの 0、それ以外は 1 バイトの 1、UTF-8 のバイト数（符号なし 64 ビット、ビッグエンディアン）、厳密な UTF-8 の本文で表します。プラットフォームと RID の空文字や空白だけの値は事前に `null` にそろえます。

プロジェクトの相対パスは区切り文字を統一し、空の要素と `.` を取り除き、大文字と小文字を維持します。絶対パス、コロン、親ディレクトリへの移動は拒否します。リンクの安全性とルート内の権限は別に検査します。移動後に同じ ID を使うには、対応を裏付ける記録が必要です。

シンボルの論理 ID と構成別の出現箇所を分け、構成が違う辺は合算しません。SDK、参照、フラグ、インポート、ジェネレーターなどは解析条件として別に記録します。[書き込み側の検査](coordinator-ipc-v1.ja.md)と[検索時の鮮度確認](query-context-v1.ja.md)で現在の入力との一致を判断します。

文書と節の ID は[Markdown の照合規則](markdown-identity-mentions-v1.ja.md)に従います。パーサーの `SourceId`、見出しのローカルキー、重複した見出し ID だけでは永続 ID を確定できません。

## グラフと原文の位置

`HarnessGraphEnvelope` はシンボル、出現箇所、構成、辺、解析範囲を分けて保持します。辺は論理的な端点を持ち、出現箇所と構成が不明な場合があります。候補や未解決の関係を確定扱いにはしません。[メンバーの依存関係](member-graph-v1.ja.md)と[Markdown の解析](markdown-graph-v1.ja.md)に従います。

原文の位置は UTF-16 の 0 始まりの半開区間です。不明な位置は `null`、既知の空範囲は長さ 0 とします。原文の ID、版、ハッシュを位置と一緒に保持します。Markdown の情報が欠けている場合に、解析済みで結果が空だとは判断できません。

グラフ JSON は `HarnessGraphJsonContext` で読み書きします。プロパティ名は camelCase、列挙値は C# の列挙名です。第2版では `legacyReferences` を廃止しました。解析時にシンボルのキーと出現箇所を対応付け、Markdown の参照解決と検索結果の分類に使います。利用側は論理シンボルの ID と出現箇所の ID を使ってください。第1版のグラフ JSON は読み込めないため、元の入力から生成し直してください。旧ルートの ID を UUID に自動変換したり、旧データを上書きしたりする処理はありません。

## 読み書きの信頼境界

| 操作                                      | trusted | untrusted |
| ----------------------------------------- | ------- | --------- |
| ReadSaved / readSaved                     | 許可    | 許可      |
| Index、Update、Watch、Restore、WriteStore | 許可    | 拒否      |
| 未知の操作                                | 拒否    | 拒否      |

`ReadSaved` は保存済みの結果を読み取るための権限です。ワークスペースのソースを読む操作、解析や更新の実行、索引の作成や移行は含みません。各操作の前に対象のワークスペースと信頼の状態を確認します。

信頼の設定は OS のサンドボックスを提供しません。MSBuild、アナライザー、ジェネレーターはネットワークやルート外のファイルにアクセスできる場合があります。ソースを外部の AI に送信する許可は別に確認してください。

## 読み込みと検証

`HarnessGraphContract.ValidateHeader` は形式、スキーマ、識別子の版、UUID、世代、必須の配列を確認します。パスやノード参照、保存内容の整合性は[索引の保存時](index-storage-v2.ja.md)や[検索時](query-context-v1.ja.md)にも確認します。[識別子とグラフの例](harness-v1.fixtures.json)を参照してください。

`HarnessGraphContract.Read` は必須項目の欠落、ヘッダーの不一致、不正な位置を `JsonException` として拒否します。解析範囲や確度の欠落を `Complete` や `Resolved` で補うことはありません。
