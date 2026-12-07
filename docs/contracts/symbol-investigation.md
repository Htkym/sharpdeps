# Saved graph query contract

The CLI and MCP graph queries operate on one committed Schema 4 generation. The CLI emits the same JSON object as the text content of the MCP tool result. Supply one `maxMilliseconds` per request (1–30000, default 2000). CLI names and options use hyphens.

| MCP operation | Required input | Optional selection and limits |
|---|---|---|
| `lookup` | `query` (exact C# name or relative Markdown path) or `queries` (1–32 C# names) | `kind` (`Type` or `Member` for names), `symbol` (document filter), `maxResults` (default 16, maximum 100) |
| `find_symbols` | `query` or `queries` | `kinds`, `pathPrefix`, `includeTests`, `maxResultsPerQuery` (default 8) |
| `read_symbols` | `ids` | `projectId`, `variantId`, `maxChars` |
| `relations` | `ids` | `direction` (default outgoing), `edgeKinds`, `projectId`, `variantId`, `includeTests`, `includeCandidates`, `maxResults` (default 32) |
| `check_docs` | none | `pathPrefix`, `checkUnlinkedPublicTypes` |

`lookup` returns the saved generation, coverage and declaration locations with 1-based lines. Names are case-sensitive and may be short or fully qualified. For one exact location, `at` is a single `file:line` string. A missing name yields `null`. Ambiguous or unlocated names return `matches` with full names and kinds. For a batch, `at` lists these answers in input order, including repeated names; the cap applies per name. Pass repeated `--query-term` flags on the CLI. A Markdown path returns the bound declarations and each distinct binding as `[kind, certainty, origin, documentLine]`. Unresolved symbol references include their reason and line. The optional `symbol` selects a single name in that document. The result budget counts declaration locations for name searches, or distinct binding locations and unresolved references for documents. A limited response sets `truncated` to true. An absent document sets `missing` to `document-not-indexed`. Paths and lines come from the saved graph. For example, use `sharpdeps lookup --root ROOT --term docs/guide.md --symbol Service`.

`find_symbols` ranks each term independently and returns `results[].matches` with logical IDs and locations. A whitespace-separated `query` splits into terms. Source ranges use inclusive 1-based lines and UTF-16 offsets. Multiple variants at the same declaration share a location.

`read_symbols` accepts logical, occurrence, document and section IDs. It requires source trust and checks the selected source against the saved content hash before returning text. The CLI enables trust with `--trusted`. MCP fixes trust and workspace at startup.

For example, after finding a contract method, pass its returned ID to `relations` with `direction: "incoming"` and `edgeKinds: ["implements_explicitly", "calls", "documents_symbol", "mentions_symbol"]`. The lookup spans indexed projects and variants. Set `includeCandidates: true` to include uncertain relationships. Returned bindings retain variant and occurrence identity. Relationships without source evidence have no source line.

`check_docs` reports unresolved explicit symbols, invalid relative links and missing Markdown anchors. The CLI returns exit code 1 for findings and 0 for a clean result. The MCP response contains the same findings. A failed operation reports an error code such as `QUERY_TIMEOUT` or `INDEX_SCHEMA_UPGRADE_REQUIRED`.

The saved generation can have partial coverage and unverified freshness. For indexing, migration and runnable command examples, see the [CLI and MCP guide](../mcp.md).
