---
name: sharpdeps-query
description: Use SharpDeps to trace C# callers, interface implementations, DI registrations, HTTP routes and linked Markdown across .NET projects.
---

# SharpDeps

- Known symbol → `inspect`. Follow `impl_bridge` to registrations. Check `calls_via_interface` before ruling out callers.
- Keyword, route or Japanese text → `locate`. Follow document links to code. Reuse a returned `#ID` only within its index epoch.
- Callers or paths → `relations`. Filter by `edgeKinds`. For paths, set `to` and check arrow direction. Use `includeTests` for test callers.
- Evidence → `read` for trusted source lines, `check_docs` for broken links. Cite paths and lines.

Check freshness with `sync` and `{"checkOnly":true}`. Flag worktree differences. Ask before building.

[Interface example](references/interface-contracts.md) · [日本語](SKILL.ja.md)
