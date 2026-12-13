# SQLite 索引の保存形式

SharpDeps 1.0 の既定の保存先は `.sharpdeps/index.sqlite` です。`.sharpdeps/workspace.json` の UUID と索引の UUID は一致する必要があります。Schema 5 より古い DB には書き込みません。以前の索引を残す場合は、`sharpdeps sync --trusted --index .sharpdeps/v5.sqlite` を実行し、照会時にも同じ `--index` を指定します。

## 更新と読み取り

書き手は排他ロックを取得してから、SQLite の一つのトランザクションで変更を確定します。`meta.state_epoch` は確定済みの世代です。読み手はトランザクションの開始時に取得した世代を使います。WAL と共有メモリの補助ファイルは SQLite が管理します。更新途中で失敗した場合は直前の世代を参照できます。

| テーブル | 保存する内容 |
| --- | --- |
| `projects` | 対象、API のハッシュ、Brotli で圧縮したコンパイラ入力 |
| `files` | 相対パス、種別、サイズ、更新時刻、SHA-256 |
| `symbols`、`symbol_partials` | 宣言位置、分割宣言、概要、被参照数 |
| `edges` | 参照元、参照先、種類ごとの代表位置、出現回数、確度 |
| `doc_links` | ドキュメントのリンクと明示したシンボルの解決結果 |
| `generated_bodies` | ハッシュをキーにした圧縮済みの生成ソースとパッケージの本文 |
| `exact_catalog`、`search_fts` | 名前の完全一致用の辞書と、日本語や識別子を分割した全文索引 |
| `meta` | 世代、対象範囲、入力一覧、VS Code と差分同期に必要な詳細情報 |

`#sid` はこの索引内の整数 ID です。索引の再作成後は `locate` で ID を確認してください。生成ソースやプロジェクトの情報を含むため、索引を外部に配布する場合は内容を確認してください。
