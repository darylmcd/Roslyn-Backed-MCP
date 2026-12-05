# Product Contract

`roslyn-mcp` ships as a local-first MCP server for developer workstations. The canonical machine-readable contract is the `server_catalog` resource at `roslyn://server/catalog`.

For AI-session operating flow and repository layout, use `AGENTS.md` as the first read.

## Session Operating Contract

The expected execution sequence for agent sessions is:

1. load workspace and keep the returned `workspaceId`
2. use stable tools/resources first
3. use preview/apply for bounded mutation
4. run build/test validation before completion

## Contract Routing Matrix

| Need | Default tier | Escalate when |
|---|---|---|
| workspace/session management, semantic navigation, diagnostics, build/test, bounded refactoring | stable | stable surface cannot express the required operation |
| scaffolding, project mutation, cross-project orchestration, dead-code removal, multi-file edit helpers | experimental | no stable equivalent exists and preview-first constraints are acceptable |
| prompts | experimental | never; prompts are not compatibility-stable API |

## Stable Surface

Stable support is for the local stdio host only. Stable entries follow the compatibility and deprecation rules in `docs/release-policy.md`.

Supported stable tool families:

- `server_info` and `server_heartbeat`
- workspace session management and inspection (`workspace_load`, `workspace_reload`, `workspace_close`, `workspace_list`, `workspace_status`, `workspace_health`, `workspace_readiness_report`, `workspace_support_bundle`, `workspace_changes`, `project_graph`)
- source text and source-generated document reads
- semantic symbol navigation and relationship tools
- syntax-tree inspection (`get_syntax_tree`) and IDE-style operation inspection (`get_operations`)
- diagnostics and impact-analysis tools
- editorconfig / diagnostic-severity configuration (`get_editorconfig_options`, `set_editorconfig_option`, `set_diagnostic_severity`), MSBuild evaluation (`evaluate_msbuild_property`, `evaluate_msbuild_items`, `get_msbuild_properties`), and bounded direct text-edit helpers (`apply_text_edit`, `add_pragma_suppression`, `pragma_scope_widen`)
- apply undo (`revert_last_apply`, `revert_apply_by_sequence`)
- build/test discovery, execution, and coverage collection (`test_discover`, `test_run`, `test_related`, `test_related_files`, `test_coverage`, etc.)
- security diagnostics and vulnerability scanning (`security_diagnostics`, `security_analyzer_status`, `nuget_vulnerability_scan`)
- read-only analysis helpers promoted in v1.6.0: `compile_check`, `list_analyzers`, `find_consumers`, `get_cohesion_metrics`, `find_shared_members`, `analyze_snippet`
- read-only advanced-analysis helpers promoted in v1.8.0: `find_unused_symbols`, `get_di_registrations`, `get_complexity_metrics`, `find_reflection_usages`, `get_namespace_dependencies`, `get_nuget_dependencies`
- promoted in v1.9.0: `semantic_search`, `analyze_data_flow`, `analyze_control_flow`, `evaluate_csharp`
- promoted in v1.11.0: `get_code_actions`, `preview_code_action`, `apply_code_action`
- promoted in v1.12.0: `get_syntax_tree`, `workspace_changes`, `suggest_refactorings`, `get_operations`, `get_editorconfig_options`, `evaluate_msbuild_property`, `evaluate_msbuild_items`
- preview/apply refactoring tools whose complete token-redemption route is stable; the stable-only
  profile omits a preview when its compatible apply route is experimental

Stable resources (9):

- `server_catalog`
- `resource_templates`
- `workspaces`
- `workspaces_verbose`
- `workspace_status`
- `workspace_status_verbose`
- `workspace_projects`
- `workspace_diagnostics`
- `source_file`

### Public command-diagnostic paths

Build and test response fields may retain child-process diagnostics, but they do not expose absolute
filesystem paths. Absolute paths lexically contained by the command working directory are emitted
as `/`-normalized relative paths. Other Windows drive, UNC, and POSIX absolute paths are emitted as
the stable `<external-path>` placeholder. Compiler `(line,column)` and stack `:line N` suffixes are
preserved; URI and ratio-like text is not treated as a filesystem path.

This policy applies to command stdout, stderr, early-kill reasons, test failure messages and stack
traces, and failure-envelope summaries and tails. Internal execution records remain full fidelity.

### Update availability (`server_info.update`)

`server_info` always returns an `update` block. `updateAvailable` is a nullable boolean:

| `updateAvailable` | When |
|---|---|
| `true` | A known registry version is strictly newer than the running build. `latest` and `command` are populated. |
| `false` | Only when `checkStatus` is `succeeded` and the check found no newer stable release. |
| `null` | Unknown: `checkStatus` is `neverChecked`, `pending`, `failed` or `timedOut` and no newer version is known. |

`checkStatus` reports the check outcome (`succeeded`, `neverChecked`, `pending`, `failed`,
`timedOut`) and `lastCheckedAt` records when the most recent check finished. A background refresh can
report `pending` while a newer version found by an earlier check keeps `updateAvailable: true`.
`checkStatus` describes the latest check, not the validity of `updateAvailable`.
Consumers must treat `null` as unknown and must not claim the build is current.

### Tool error envelope

A failed tool call returns `isError: true` and a JSON envelope with `error`, `category`, `tool`, and
`message`. Classified failures also carry `exceptionType`; unexpected failures carry
`category: "InternalError"` and a `correlationId` instead. Optional fields appear only when they
apply: `schemaHint`, `closestMatches`, `blockingDependencies`, and `_meta`. Consumers
must ignore fields they do not recognize. Server-authored public-message refusals report the BCL base name (`ArgumentException` or `InvalidOperationException`) as `exceptionType`, never the internal class name.

An unknown `workspaceId` (never loaded, or lost with a prior process) reports
`category: "WorkspaceNotFound"` and `exceptionType: "WorkspaceNotFoundException"`, on the plain path
and when the miss races an in-call auto-reload (for example, another session closed the workspace).
The envelope carries no `reason` field (4.x added `reason: "WorkspaceNotFound"`; 5.0 dropped it).
Symbol, file, and metadata-name misses stay `NotFound`.
Recover from a workspace miss by calling `workspace_list`, then `workspace_load`; do not re-resolve
the symbol. Workspace-scoped `resources/read` failures use the `WorkspaceNotFound:` category prefix
with the era-correct not-found error code and no `reason` suffix.

An unknown `projectName` (for example `build_project`, `test_run`, `fix_all_preview`,
`evaluate_msbuild_property`) or an unresolvable `symbolHandle` / `metadataName` / source location
(for example `rename_preview`) reports `category: "NotFound"` with `exceptionType:
"KeyNotFoundException"` and no `reason`, never `InvalidOperation`. The message lists the loaded
project names (or the targeting guidance for symbols), never echoes the submitted value, and does
not suggest `workspace_reload`. A syntactically malformed `symbolHandle` stays `InvalidArgument`.

### `workspace_close` process drain

With `drainProcesses: true`, the response keeps `success` and `workspaceId`. It adds an optional
`undrainedProcesses` array only when the drain left a `testhost` / `vstest.console` candidate
running that may hold file locks under the workspace. Each entry has `processName`, `processId`,
and `reason`:

| `reason` | Meaning |
|---|---|
| `access-denied` | The OS refused the executable-path query. The drain never kills a process whose location it cannot confirm. |
| `path-query-failed` | The executable-path query failed for another reason. The process was not killed. |
| `terminate-failed` | The process is under the workspace, but terminating it failed. |
| `drain-cancelled` | The cleanup budget or caller cancellation ended the drain before this in-workspace process was terminated. |

The array is omitted when every candidate was terminated, lay outside the workspace, or had
already exited. Clients must ignore unknown fields, per `docs/release-policy.md`.

### `workspace_load` / `workspace_reload` restore recovery (`nextCall`)

When the returned status reports `restoreRequired: true`, the result adds an optional
`nextCall` object: `{ "tool": "workspace_reload", "arguments": { "workspaceId": "<id>", "autoRestore": true } }`.
It is identical in the lean and `verbose=true` projections and matches the `nextCall` on
`compile_check`'s `restore-required` result. The key is omitted when no restore is required. It is
also present when an `autoRestore` attempt ran but `restoreRequired` is still true, so a client
must not assume that issuing the call will clear the state. The lean `restoreHint` describes
missing or out-of-date package assets. Clients must ignore unknown fields, per `docs/release-policy.md`.

`autoRestore` is a nullable boolean (decision: [ADR 0013](decisions/0013-workspace-load-default-auto-restore.md)):

| `autoRestore` | Behavior |
|---|---|
| omitted | Runs `dotnet restore` plus one reload only when a project that declares package references has no `project.assets.json`. A failed or timed-out restore does not fail the call: `restoreRequired` stays `true`, `nextCall` is kept, and the result adds a path-free `restoreFailureReason` string. Package-version drift alone does not restore. |
| `true` | Restores for any `restoreRequired` (drift included); a failed restore fails the call. |
| `false` | Never restores. |

### 5.0 contract

The 5.0.0 release changes these 4.x behaviors under [ADR 0011](decisions/0011-v5-major-release-contract.md),
which also indexes the nine earlier breaking ADRs (0012, 0015, 0016, 0018, 0019, 0027, 0028, 0029, 0030).
Each row has a migration note in the 5.0.0 changelog.

| Surface | 4.x behavior | 5.0 behavior | Migration |
|---|---|---|---|
| Tools `get_symbol_outline`, `find_duplicated_code`, `get_test_coverage_map`, `apply_composite_preview` | Callable aliases carrying a `deprecation` property | Removed (unknown-tool failure); `deprecation` property removed from catalog entries and responses; `workspace_changes` records `apply_composite` | Call `document_symbols`, `find_duplicated_methods`, `test_coverage`, `apply_composite` |
| `server_info.update.updateAvailable` | `boolean` | `boolean` or `null`; `null` = unknown (see Update availability) | Treat `null` as unknown; widen typed bindings to `bool?` |
| Unknown `projectName`; unresolvable `symbolHandle` in rename | `category: "InvalidOperation"` | `category: "NotFound"`, `exceptionType: "KeyNotFoundException"` | Treat `NotFound` as "named item does not exist" |
| Configured-root canonicalization fault | `category: "InvalidArgument"` | `category: "InvalidOperation"`; caller boundary denials stay `InvalidArgument` | Treat `InvalidOperation` from path tools as a server configuration fault (configured-root canonicalization) |
| Unknown `workspaceId` error | `category: "NotFound"` (`"WorkspaceReloadedDuringCall"` when the miss races an in-call auto-reload), `exceptionType: "KeyNotFoundException"`, `reason: "WorkspaceNotFound"` | `category: "WorkspaceNotFound"` and `exceptionType: "WorkspaceNotFoundException"` on both paths; no `reason` field | Branch on `category`/`exceptionType` (accept `WorkspaceNotFound`), not on `reason` |
| Flat location members of `PropertyWriteDto` (`filePath`, `startLine`, `startColumn`, `endLine`, `endColumn`, `containingMember`, `previewText`) and `MutationCallerDto` (`filePath`, `startLine`, `startColumn`, `containingMember`, `previewText`) | Serialized alongside the nested `location`, never deprecated | Flat members removed; `location` is the sole, always-present representation (`writeKind` / `callerPhase` stay top-level). **Operator exemption from `docs/release-policy.md:38` dated 2026-10-28:** these DTOs never had a deprecation window; removed anyway because both already carry a complete `location` since stage 2, to match the primary DTOs, and to avoid another flat-plus-nested major | Read `location.filePath`, `location.startLine`, `location.startColumn`, `location.endLine`, `location.endColumn`, `location.containingMember` and `location.previewText` |
| Flat location members of `SymbolDto`, `DiagnosticDto` and `TypeUsageDto` (`filePath`, `startLine`, `startColumn`, `endLine`, `endColumn`; `TypeUsageDto` also `containingMember`, `previewText`, `classification`) | Serialized and populated alongside the nested `location`; `[Obsolete]` for in-process C# consumers since 4.4.0. `location` is null when the span is partial (for example a build diagnostic with a start but no end), so the flat members can be the only source of a position | Flat members removed; `location` is the sole representation. `location.endLine` and `location.endColumn` are nullable (both null for a start-only span such as a build diagnostic with no end); `location.filePath`, `startLine` and `startColumn` are always present. `location` is null only when the finding has no file and start position. Diagnostics from `analyze_snippet` and `evaluate_csharp` carry `filePath` `<snippet>` / `<script>`. Exception: `DiagnosticDto.filePath` stays (not obsolete) and is set whenever a file is known, including file-only diagnostics where `location` is null; when both exist they agree | Read `location` first and fall back to the flat members when it is null; do not rely on the flat members other than `DiagnosticDto.filePath` being present after 5.0, and accept a null `endLine`/`endColumn` |

## Experimental Surface

Experimental entries are intentionally discoverable but may evolve faster before a second transport or editor-backed host exists.

Current experimental families:

- selected analysis tools (`symbol_impact_sweep`, `semantic_grep`, `preview_record_field_addition`, `trace_exception_flow`, `find_duplicate_helpers`, `find_dead_locals`, `find_dead_fields`, `find_overloads`, `find_type_consumers`, `probe_position`)
- machine-readable surface helpers beyond the stable summary: the `server_catalog_full`, paginated catalog slice, and `server_catalog_version_diff` resources, plus the `source_file_lines` resource (5 experimental resources in total)
- guided orchestration prompts and `get_prompt_text` / `recommend_workflow`
- multi-file edit tools (`preview_multi_file_edit`, `preview_multi_file_edit_apply`, `apply_multi_file_edit`) and `apply_with_verify`
- workspace file operation apply routes (`create_file_apply`, `delete_file_apply`, `move_file_apply`; their previews are stable)
- project mutation apply routes, including `apply_project_mutation` and central package management mutations
- cross-project semantic refactoring previews, including interface extraction and bounded dependency inversion
- orchestration tools for package migration, class splitting, and extract-and-wire workflows, plus composite apply
- scaffolding tools (all but `scaffold_test_preview`)
- dead-code removal apply and interface-member removal
- refactoring families whose apply route is still experimental (for example extract-method/type/interface apply, `fix_all_*`, bulk type replacement, signature change, restructure)
- workspace validation and fork workflows (`validate_workspace`, `validate_recent_git_changes`, `workspace_fork_apply`, `test_reference_map`, `workspace_warm`, `workspace_drift_check`)
- all prompts

The live catalog (`roslyn://server/catalog`, or `server_catalog_full` for the unpaginated form) is authoritative for exact membership; this list is a family-level orientation.

## Product Boundaries

- The production target is the local stdio host on a developer workstation.
- Workspace state comes from `MSBuildWorkspace` and on-disk files, not unsaved editor buffers.
- HTTP/SSE hosting is a future host tier, not part of the current stable contract.
- Visual Studio or editor-backed live-workspace parity is a separate integration path, not a promise of the current host.
- Destructive operations remain bounded to explicit edit requests or preview/apply flows.

## Claude Code Plugin Surface

The server is also distributed as a Claude Code plugin (`roslyn-mcp`) providing:

- **MCP server**: a release-pinned `dnx Darylmcd.RoslynMcp@<version>` stdio launch declared in `.claude-plugin/mcp.json`, with `ROSLYNMCP_SANCTIONED_ROOTS="."` shipped as its filesystem boundary (no global `roslynmcp` shim required)
- **32 bundled skills** across analysis, refactoring, search, testing, workspace/session, documentation, and release workflows
- **Hooks** (`hooks/hooks.json`, PostToolUse only) provide a server-update notice after `server_info` and a non-blocking reminder to run `compile_check` or another verification tool once after the apply sequence. The reminder covers every tool in the server catalog whose name ends in `_apply`, plus `apply_composite`, under both standalone and plugin prefixes. The server validates the `previewToken` for tools that redeem one. `revert_last_apply` is an undo tool and takes no preview token.

Skills compose multiple Roslyn MCP tools into guided workflows. They are not part of the MCP protocol surface — they are Claude Code-specific orchestration on top of the stable and experimental tool tiers documented above.

Install: `/plugin marketplace add sight-picture/Roslyn-Backed-MCP` then `/plugin install roslyn-mcp@roslyn-mcp-marketplace`

## Agent Guidance

- Load a workspace first and keep using the returned `workspaceId`.
- Prefer stable tools for navigation, diagnostics, validation, and preview-first refactoring flows.
- Treat experimental tools as opt-in accelerators rather than required dependencies.
- Read `server_info` and `server_catalog` at session start when you need to adapt automatically to support tiers.
- Use `roslyn://server/catalog-diff/{fromVersion}/{toVersion}` when comparing supported release surfaces; the first supported pair is `v2.3.1` to the running server version (`toVersion` also accepts the aliases `current` and `latest`).

## Ownership Map By Change Type

- host/tool wrapper and catalog wiring changes: `src/RoslynMcp.Host.Stdio/`
- DTO and boundary contract changes: `src/RoslynMcp.Core/`
- Roslyn semantic/refactoring implementation changes: `src/RoslynMcp.Roslyn/`
- behavior validation and regression checks: `tests/RoslynMcp.Tests/`
