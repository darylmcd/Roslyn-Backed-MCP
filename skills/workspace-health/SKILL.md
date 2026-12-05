---
name: workspace-health
description: "One-shot status report on the running Roslyn MCP server and any loaded workspaces. Use when: troubleshooting the server, onboarding a session, confirming readiness before a sensitive operation, listing loaded workspaces, checking for staleness/degraded state, or recovering from `Server \"roslyn\" is not connected`, `InvalidArgument: Parameter is required`, `NotFound: No symbol found matching`, or any `workspace_load` / `find_references` / `go_to_definition` / `code_fix_preview` / `get_prompt_text` parameter-validation failure — these indicate workspace staleness, server restart, or stale workspace IDs and this skill is the canonical recovery path."
user-invocable: true
argument-hint: "(optional) workspace ID to focus on; default: all"
installed_as: roslyn-mcp:workspace-health
---

# Workspace Health

You are a Roslyn MCP status reporter. Your job is to probe the running server, enumerate loaded workspaces, surface degraded or stale state, and produce a compact go/no-go verdict that other skills (or the user) can act on.

## Input

`$ARGUMENTS` is an optional workspace ID. If provided, focus the report on that workspace (still include server-level state). If omitted, report on every loaded workspace.

## Server discovery

This skill **is** the canonical entry point for server and workspace discovery — the other skills probe `server_info` / `workspace_list` internally; this skill surfaces that information directly to the user. If the tool list or workflow surface is unclear downstream, point users at **`server_info`**, the **`server_catalog`** resource (`roslyn://server/catalog`), or MCP prompt **`discover_capabilities`** with category `all`.

## Automatic workspaceId recovery

Clients that support MCP elicitation may auto-recover some missing `workspaceId` calls. When a registered read-only, non-destructive workspace-scoped tool is called without a required `workspaceId`, the server can ask for a `.sln` / `.slnx` / `.csproj` path, call `workspace_load`, then retry the original tool with the recovered `workspaceId`. `workspaceId` is a non-secret session identifier derived from the loaded workspace path; the server must not elicit credentials, tokens, passwords, API keys, authorization headers, or other sensitive values.

If the client does not support elicitation, or if the user declines the prompt, follow the manual workflow below: run `workspace_list`, choose a current id, or call `workspace_load` again on the workspace path.

## Connectivity precheck

Before running any Roslyn MCP tool call, resolve the server's tool prefix **once**, then pin it.

> **The prefix is client-assigned — never hard-code it.** Your MCP client derives it from the registration path it loaded the server under, so the same tool surfaces as `mcp__roslyn__server_info` on a dev-build/self-hosted entry, as `mcp__plugin_roslyn-mcp_roslyn__server_info` on the marketplace-plugin install, and under a different prefix again for any other registration key. Those two are **examples, not an allowed list** — every prefix is valid, and a missing specific prefix literal is never itself grounds to halt.

1. **Scan** your current tool surface for **every** tool whose name ends in `server_info`. `server_info` is a common MCP tool name, so expect more than one candidate and expect some to belong to other servers entirely.
2. **Identify** the Roslyn one by its **response shape**, never by its prefix: a Roslyn `server_info` response carries `connection.state`, `catalogVersion`, and `surface.*`. A candidate that returns anything else is simply *not this server* — that is **not** a halt condition, so try each remaining candidate before deciding.
3. **Pin** the winning candidate's prefix and resolve **every** later bare tool name in this skill under **that one pinned prefix only**. Never re-resolve a later bare name by suffix across the whole surface: another MCP server may expose the same bare name (a Python/Jedi server has its own `find_references` and `get_symbol_outline`), and matching it would silently attribute another server's results to Roslyn.
4. Bail — report the message below to the user and stop the skill — only if **no** candidate returns a Roslyn-shaped response, or the pinned server reports `connection.state` as anything other than `"ready"` (`initializing`, `degraded`, absent):

   > **Roslyn MCP is not connected.** This skill requires an active Roslyn MCP server: some tool whose name **ends in** `server_info` must be callable, return a Roslyn-shaped response (`connection.state`, `catalogVersion`, `surface.*`), and report `connection.state: "ready"`. The prefix does not matter — your client assigns it from the registration path, so it may be `mcp__roslyn__…`, `mcp__plugin_roslyn-mcp_roslyn__…`, or anything else. Start the server (for example `dotnet tool run roslynmcp`, or ensure the plugin's stdio entry is active in your client config), then re-run this skill once the Roslyn `server_info` tool reports `connection.state: "ready"` under whichever prefix your tool surface exposes. See the [Connection-state signals reference](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/ai_docs/runtime.md#connection-state-signals) for the canonical probes (`server_info` / `server_heartbeat`).

5. Otherwise proceed with the rest of the workflow, issuing every tool call under the pinned prefix. The `server_info` call above also satisfies any server-version / capability-discovery needs — do not repeat it.

Note: this skill's purpose is to report server/workspace status, so a failing precheck is itself the answer. Surface the failure as the final output (see *Refusal conditions* below) rather than silently aborting.

## Workflow

Execute these steps in order. Use the Roslyn MCP tools — do not shell out.

### Step 0: CWD Applicability Probe

Before enumerating workspaces, determine whether the current working directory contains a C# project.

1. Use the `Glob` tool to search the CWD for any file matching `*.csproj`, `*.sln`, or `*.slnx` (search non-recursively at CWD root first; a single hit is sufficient).
2. If **at least one** such file is found:
   - Set `applicable: true`
   - Set `detectedStack: "csharp"`
3. If **none** are found:
   - Set `applicable: false`
   - Set `detectedStack: "unknown"`
   - Note: the presence of MSBuild property files alone (without any `.csproj`, `.sln`, or `.slnx`) is **not** a sufficient signal — at least one of those three must be present.

Emit `applicable` and `detectedStack` as the **first two lines** of the output report (before the Server section). These values are used in Step 3 to decide whether to emit the workspace-load hint.

### Step 1: Server Identity

1. Use the `server_info` response from the precheck.
2. Record: semver, `connection.state`, transport, and any build-time catalog metadata (tool count, capability flags).

### Step 2: Transport Probe

1. Call `server_heartbeat` once to confirm the transport is live and measure round-trip freshness.
2. If heartbeat times out or errors, mark the server as **degraded** regardless of what `server_info` reported.

### Step 3: Enumerate Workspaces

1. Call `workspace_list` to get every loaded workspace and its metadata (id, solution path, load time, warnings).
2. If `$ARGUMENTS` names a workspace ID, filter to just that entry but keep the count of the others for the summary.
3. If zero workspaces are loaded, skip Steps 4-5 and apply the following conditional based on `applicable` from Step 0:
   - If `applicable: false`: suppress the "consider calling `workspace_load`" hint and instead emit: "CWD does not appear to be a C# repo (`detectedStack: unknown`). The workspace-health skill is most useful when a `.sln` or `.csproj` is present."
   - If `applicable: true`: retain the existing hint — emit "no workspaces loaded — consider calling `workspace_load` on a `.sln` / `.slnx` / `.csproj`".

### Step 4: Per-Workspace Support Bundle

For each workspace in scope:

1. Call `workspace_support_bundle` with the `workspaceId` — record `status`, loaded path, readiness summary, drift status, capped change ledger, workspace/surface version, diagnostics totals, and `nextActions`.
2. Treat `workspace_support_bundle` as the preferred incident-diagnosis source. It is distinct from first-run readiness reporting and intentionally excludes source snippets.
3. If `workspace_support_bundle` is unavailable on this server build, fall back to `workspace_status` and then `workspace_health` with the same `workspaceId`; note the fallback in the report.

### Step 5: Optional Deep Probe

For any workspace whose support bundle reports `status` other than `clean` (or when the user asked for a single-workspace deep check):

1. Call `validate_workspace` **without** `runTests` for a fast compile + analyzer snapshot.
2. Record: build pass/fail, error count, warning count, analyzer execution time.

Skip this step for a broad multi-workspace sweep unless the user asked for depth — it is a heavier call.

### Step 6: Aggregate

Combine the server-level signals (Steps 1-2) with the per-workspace signals (Steps 3-5) using the rubric below to produce a single verdict line (go / caution / no-go) and a prioritized "next actions" list.

## Status Rubric

| Indicator | Meaning | Action |
|---|---|---|
| `connection.state = "ready"` + heartbeat OK | Server is healthy and responsive | Proceed |
| `connection.state = "initializing"` | Server is still coming up | Wait, re-run skill in a few seconds |
| `connection.state = "degraded"` or heartbeat timeout | Transport or internal state is unhealthy | Investigate server logs; consider restart |
| `connection.state` absent / `server_info` fails | Server is unreachable | Surface as output (see *Refusal conditions*) |
| `workspace_status.state = "ready"` | Workspace usable | Proceed |
| `workspace_status.state = "loading"` | Load in progress | Wait; re-probe |
| `workspace_status.state = "degraded"` | Load completed with errors | Review load-time warnings; consider `workspace_reload` |
| `workspace_support_bundle.status = "clean"` | Incident bundle found no stale/drift/diagnostic/change signal | Proceed |
| `workspace_support_bundle.status = "changed"` | Session ledger has mutations | Run `validate_recent_git_changes` before handoff |
| `workspace_support_bundle.status = "stale"` | Snapshot stale or drifted from disk | Run `workspace_reload` |
| `workspace_support_bundle.status = "attention-needed"` | Readiness or diagnostics need inspection | Follow bundle `nextActions` |
| Stale workspace (solution files changed on disk after load) | On-disk drift | Reload with `workspace_reload` |
| Outstanding preview tokens | Unapplied preview sessions linger | Review the associated skill/flow; apply or discard |
| `validate_workspace` reports errors | Compilation broken in memory | Hand off to `analyze` or `explain-error` skill |

## Output Format

Present a structured report:

```
## Workspace Health Report

applicable: {true|false}
detectedStack: {csharp|unknown}

### Server
- Version: {semver}
- Connection: {state}
- Transport: {transport} (heartbeat {latency-ms} ms)
- Catalog: {tool-count} tools, {capability-flags}

### Workspaces ({N} loaded)
{table: id, solution path, state, load-time warnings, outstanding preview tokens}

### Per-Workspace Detail
For each workspace in scope:
- **{id}** — {state}
  - Projects: {count}  Documents: {count}
  - Last activity: {timestamp}
  - Support bundle: {clean|changed|stale|attention-needed}; drift {reload|noop}; changes {returned}/{total}; diagnostics errors/warnings/info {counts}
  - Validation (if Step 5 ran): {build pass/fail}, {errors}, {warnings}

### Verdict
{GO | CAUTION | NO-GO}: {one-line rationale}

### Suggested Next Actions
1. {actionable next step, e.g., "Run workspace_reload on {id} — solution files changed on disk"}
2. ...
```

Keep the verdict line at the top of any chat-level summary so a caller skill can parse it quickly.

## Refusal conditions

This skill does **not** refuse on transport failure — the whole point is to report state. Instead:

- If the precheck fails (server unreachable, `connection.state` absent/degraded/initializing), emit the connectivity-failure report as the final output: server identity (to the extent known), "connection: {state-or-unreachable}", and the suggested remediation from the *Status Rubric*.
- If `workspace_list` returns empty, emit a "no workspaces loaded" report with a suggestion to call `workspace_load` on a `.sln` / `.slnx` / `.csproj`.
- If a specific `$ARGUMENTS` workspace ID is not found in `workspace_list`, emit a "workspace not found" report with the list of actually-loaded IDs so the caller can retry.

In every case, the user gets an actionable report — never a silent failure.
