# SharpDeps query reference

Use a Schema 4 index for graph queries. Older indexes return `INDEX_SCHEMA_UPGRADE_REQUIRED`. Rebuild into a new index path to retain an existing index. Use the same root and index when querying.

| MCP operation | CLI example |
|---|---|
| `lookup` | `sharpdeps lookup --root ROOT --query-term OrderService --query-term Submit` |
| `find_symbols` | `sharpdeps find-symbols --root ROOT --query-term OrderService --query-term Submit` |
| `read_symbols` | `sharpdeps read-symbols --root ROOT --ids SYMBOL_ID --trusted` |
| `relations` | `sharpdeps relations --root ROOT --ids SYMBOL_ID --direction incoming --include-candidates` |
| `check_docs` | `sharpdeps check-docs --root ROOT --path-prefix docs/` |

Replace ROOT with the absolute workspace path and SYMBOL_ID with a returned ID. The MCP fields are `queries`, `ids`, `direction`, `includeCandidates` and `pathPrefix`. Use `projectId` or `variantId` to restrict `relations` or `read_symbols` to a build scope. The time limit is `maxMilliseconds` (default 2000). Rows with source evidence carry inclusive 1-based line ranges. Source reads require host trust and verify the saved hash. CLI documentation findings return exit code 1.

Index creation and update need a trusted host, a restored target and authorization. Ordinary graph queries use the saved generation.
