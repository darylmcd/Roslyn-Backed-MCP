# Copilot Instructions

Implementation quality and safety rules for this repository.
For session bootstrap and workflow, follow `AGENTS.md` first.

The [Standing Engineering Directives](../AGENTS.md#standing-engineering-directives) govern these rules: choose the smallest complete root-cause fix, rederive prior work, surface observed defects and verify current claims. Repository specs and recorded decisions do not authorize a lesser fix; surface conflicts and propose a superseding decision with evidence.

## Code Style (C#)

- **Namespaces:** file-scoped (`namespace Foo;`), not block-scoped — enforced as warning in `.editorconfig`
- **var:** use `var` only when type is apparent; use explicit types elsewhere
- **Braces:** omit only for single-line; use braces when multiline
- **Expression bodies:** prefer for single-line properties and accessors
- **Usings:** System namespaces first; no blank line between using groups; remove unused usings before merge
- **Nullability:** enable nullable reference types; use `??` and null-conditional operators; no unchecked `!` except in tests
- **Async:** all async methods suffixed `Async`; no `async void` except event handlers

## Layering Rules

- `RoslynMcp.Host.Stdio` may depend on `RoslynMcp.Core` and `RoslynMcp.Roslyn`
- `RoslynMcp.Roslyn` may depend on `RoslynMcp.Core`
- `RoslynMcp.Core` has no intra-project dependencies — DTOs and contracts only
- Do NOT let raw Roslyn types (`SyntaxNode`, `ISymbol`, etc.) cross the `RoslynMcp.Core` boundary
- Do NOT put transport-specific logic in `RoslynMcp.Roslyn`
- `stdout` is reserved for MCP protocol traffic — use `stderr` for all operational logging

## Roslyn MCP (AI sessions in this repo)

- Expect the **`roslyn`** MCP server from user/session-scoped client configuration (`roslynmcp` via stdio). Do not add or depend on a repo-local registration; verify liveness with `server_heartbeat` or `server_info` before relying on it.
- **Read-side tools are the default** for every session — including bootstrap
  self-edit on this repo — and are 5–30× faster than `Grep` / `Bash: dotnet build` /
  `Bash: dotnet test`. Specifically: prefer `compile_check` over `dotnet build`,
  `test_related_files` + `test_run --filter` over `dotnet test`, `find_references` /
  `symbol_search` over `Grep`, `document_symbols` over eyeballing. See
  `ai_docs/bootstrap-read-tool-primer.md` for the full pattern→tool table.
- **Write-side on peer repos:** prefer Roslyn MCP refactoring tools over ad hoc
  multi-file text edits when a tool covers the operation (rename, extract/move type,
  code fixes, bulk type replace, etc.) — preview first, then apply.
- **Write-side on THIS repo:** depends on session shape.
  - *Worktree session* (default for remediation worker sessions, `~/.claude/prompts/remediate.md`; running against the
    installed global `roslynmcp` tool): `*_apply` is safe — use it when a Roslyn MCP
    refactor tool covers the operation. Load the worktree's own `RoslynMcp.slnx`;
    `workspace_reload` after apply if a downstream call needs fresh state.
  - *Main-checkout self-edit* (running `dotnet run --project src/RoslynMcp.Host.Stdio`
    against the checkout you're editing): `*_apply` is restricted because the binary
    servicing the call is the binary being edited; use `Edit` / `Write`. `*_preview`
    and all read-side tools remain fully supported.
- Canonical three-part policy: `ai_docs/runtime.md` (*Roslyn MCP client policy*).

## Mutation Safety

- All mutations must go through preview → apply flow
- Pass and propagate `workspaceId` on all workspace-scoped operations
- Apply rebases the preview onto the current workspace state; a workspace reload or close invalidates outstanding preview tokens, so re-preview after either

## Testing Requirements

- New tools and analysis methods need integration test coverage in `tests/RoslynMcp.Tests/`
- Prefer integration tests over unit tests — mock-only tests have previously masked real failures
- Use sample solutions in `samples/` for workspace-level tests
- Validate before declaring work merge-ready with the commands in `CI_POLICY.md` § Local Validation and § Merge Proof
- Do not regress coverage; the baseline and its measurement version live in `docs/coverage-baseline.md`

## Claude Code Plugin

The server ships as a Claude Code plugin with 32 skills and safety hooks. When modifying plugin artifacts:

- **Skills** (`skills/*/SKILL.md`): Reference MCP tools by their tool names. Skills are orchestration prompts, not code — they compose existing tools into workflows.
- **Hooks** (`hooks/hooks.json`): Matchers are regexes over tool names of the form `mcp__(?:plugin_roslyn-mcp_)?roslyn__<tool>` (covers plugin and standalone registrations). The apply-reminder matcher enumerates the tools in `ServerSurfaceCatalog.Tools` whose names end in `_apply`, plus `apply_composite`. `HookConfigurationTests` checks exact catalog membership under both prefixes using the shipped regex directly. Every PostToolUse `type: prompt` hook must set `continueOnBlock: true` (a non-ok evaluator reply otherwise ends the agent turn); reminders are self-contained `type: command` hooks that print `hookSpecificOutput.additionalContext` JSON and exit 0 (no repo-local paths). `hooks/hooks.json` is release-managed (sentinel + changelog fragment).
- **Plugin manifest** (`.claude-plugin/plugin.json`): For skill or hook changes, add a valid `changelog.d/` fragment; `/bump` advances the manifest with every other version source at release-cut time.
- **Marketplace** (`.claude-plugin/marketplace.json`): release-managed; `/bump` keeps `version` aligned with `plugin.json` (do not hand-edit; see `ai_docs/workflow.md` release-managed file guard).

## Safety Guardrails

- Never write to `stdout` from service or domain code — MCP protocol owns that stream
- Never skip the validation `CI_POLICY.md` requires for code changes
- Never merge with failing CI
- Do not add new public stable-surface tools without updating `server_info` surface counts and `roslyn://server/catalog`
- Do not evolve stable-surface DTOs in a breaking way: additive only. Breaking changes need an ADR, a migration note and a major bump (`docs/release-policy.md`), unless a rule in "Corrections And Security Removals" there applies.
- Do not hard-code solution paths or machine-specific paths in source or tests

## Naming Conventions

- MCP tool names: `snake_case` (e.g., `find_references`, `apply_code_action`)
- MCP resource URIs: `roslyn://<scope>/<name>` pattern
- DTO records: PascalCase, `Dto` suffix (a few existing `Request` / `Result` outliers remain; do not add more)
- Service interfaces: `I<Domain>Service` pattern
- Test classes: `<Subject>Tests` suffix

## Security

- Do not log user code or file contents to stderr at Info level — Debug only
- Do not accept arbitrary shell command execution from MCP tool parameters
- Validate every path against the configured `ROSLYNMCP_SANCTIONED_ROOTS` boundary before file I/O (client-advertised MCP Roots are ignored; ADR 0002, ADR 0047)
