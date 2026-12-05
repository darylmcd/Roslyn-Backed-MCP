# Strategic Roadmap Decisions

<!-- scope: in-repo -->
<!-- artifact: roadmap -->
<!-- status: active -->

This roadmap complements the operating contract in `docs/product-contract.md` and the day-to-day agent playbook in `AGENTS.md`.

## Release 1 Decision

Optimize the product for local stdio deployment on developer workstations.

That means:

- the stable contract is defined around the current stdio host
- destructive operations stay bounded and local
- remote hosting requirements do not block the first production release

## Unsaved Buffer And Live Workspace Parity

Decision: do not claim parity with Visual Studio-backed servers in the current host.

Reason:

- `MSBuildWorkspace` is sourced from on-disk state
- unsaved editor buffers and live IDE diagnostics require a different integration path

Future direction:

- add a separate editor-backed or Visual Studio-backed host if live parity becomes a product requirement

## HTTP/SSE Hosting

Decision: defer to a second host project.

Reason:

- remote deployment needs auth, authorization, observability, policy enforcement, and tenancy boundaries
- mixing those concerns into the current local-first host would slow the release and blur the support story

Future direction:

- keep `Core` and `Roslyn` transport-agnostic
- build an HTTP/SSE host only when the operational requirements are approved and staffed

## Large-Solution Performance Strategy

Decision: ship bounded local behavior now, layer in-process caches and parallelism as concrete hot paths emerge, defer cross-session/persistent indexing until real users need it.

Release-1 strategy:

- per-workspace execution gating
- bounded command output
- bounded related-test scans
- bounded generated-document discovery
- workspace-count cap

Delivered after release-1 (in-process):

- cross-tool compilation cache (`ICompilationCache`) — per-workspace, version-keyed cache for `Compilation` and `CompilationWithAnalyzers` with task-level dedupe; invalidated on `IWorkspaceManager.WorkspaceClosed`
- per-workspace diagnostic cache in `DiagnosticService` — solution-wide diagnostics reused by `GetDiagnosticDetailsAsync` instead of recompiling
- bounded-semaphore parallelism for reference materialization (`ReferenceLocationMaterializer`), reused by `ReferenceService`, `MutationAnalysisService`, and `ConsumerAnalysisService`
- bounded-semaphore parallelism for `UnusedCodeAnalyzer` Phase 2 (`SymbolFinder.FindReferencesAsync` per candidate)
- parallel outer loop in `MutationAnalysisService.FindTypeMutationsAsync` (per mutating member) backed by `ConcurrentDictionary` document caches
- per-workspace `Nito.AsyncEx.AsyncReaderWriterLock` so concurrent reads on the same workspace overlap (bounded only by the global throttle) while writes remain exclusive against in-flight reads
- opt-in warmup for enterprise solutions — the experimental `workspace_warm` tool, and `workspace_load(prewarm: true)` (applied automatically to solutions with more than 50 projects unless `prewarm: false`), prime a workspace's compilations

Post-release candidates:

- persistent (cross-session) symbol/index cache
- incremental background indexing
- separate performance profile for remote hosting

## Claude Code Plugin Distribution

Decision: ship as a Claude Code plugin alongside the existing dotnet global tool and Docker distribution.

Reason:

- plugin bundles curated skills + advisory reminder hooks and launches the release-matched NuGet server through `dnx`
- lowers barrier to entry for Claude Code users (two-command install)
- skills compose the current MCP surface into guided workflows for common tasks
- hooks remind the agent to verify after refactoring (post-apply compile-check); preview-before-apply is enforced server-side by required preview tokens

Delivered:

- `.claude-plugin/plugin.json` and `marketplace.json` for distribution via GitHub
- 32 bundled skills spanning analysis, refactoring, search, testing, workspace/session, documentation, and release workflows
- PostToolUse hooks: compile-check reminder after applies and a server-update notice after `server_info`
- MCP Registry publication as `io.github.sight-picture/roslyn-mcp` (manifest `.claude-plugin/server.json`, republished by the `publish-nuget` workflow on each release tag)

Future direction:

- add skills as the MCP tool surface grows (e.g., architecture analysis, migration planning)

## Execution Tracks And Primary Touchpoints

Use these tracks to quickly identify where to implement follow-up work:

- transport/hosting track:
	- primary: `src/RoslynMcp.Host.Stdio/`
	- future: additional host project for HTTP/SSE
- semantic/refactoring engine track:
	- primary: `src/RoslynMcp.Roslyn/`
- contract/tiering track:
	- primary: `src/RoslynMcp.Core/`, `docs/product-contract.md`, `README.md`
- hardening/release track:
	- primary: `tests/RoslynMcp.Tests/`, `eng/verify-release.ps1`, `docs/release-policy.md`
