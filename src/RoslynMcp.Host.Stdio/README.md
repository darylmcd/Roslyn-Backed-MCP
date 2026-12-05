<!-- mcp-name: io.github.sight-picture/roslyn-mcp -->

# Darylmcd.RoslynMcp

A production-usable **Model Context Protocol (MCP) server** providing semantic C# analysis powered by Roslyn — designed for AI coding agents to navigate, analyze, and refactor real C# solutions without requiring Visual Studio.

This package installs `roslynmcp`, a global .NET tool that runs the MCP server over stdio.

> Source code, contributing guide, deep-dive design notes, and the full audit-driven backlog live on GitHub: **<https://github.com/sight-picture/Roslyn-Backed-MCP>**

## Install

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet tool install -g Darylmcd.RoslynMcp
```

This puts `roslynmcp` on your `PATH`. The CLI command is intentionally `roslynmcp` (not `darylmcd-roslyn-mcp`) so existing MCP client config keeps working — only the package id is author-prefixed because the unprefixed `RoslynMcp` id is owned by another publisher on nuget.org.

To update later:

```bash
dotnet tool update -g Darylmcd.RoslynMcp
```

## Use it with an MCP client

The server speaks MCP over **stdio**. Point any stdio-capable MCP client at the `roslynmcp` command.

> **Set a filesystem boundary.** An unset `ROSLYNMCP_SANCTIONED_ROOTS` is fail-closed: every path-taking tool rejects its input. The snippets below set it to `.`, which resolves against the server process's working directory (chosen by your MCP client); use an absolute path to pin it. Multiple roots use `;` on Windows and `:` on macOS/Linux.

### Cursor

Add to `.cursor/mcp.json` (project) or your user MCP settings:

```json
{
  "mcpServers": {
    "roslyn-mcp": {
      "command": "roslynmcp",
      "env": { "ROSLYNMCP_SANCTIONED_ROOTS": "." }
    }
  }
}
```

### Claude Code (manual MCP config)

Add to your Claude Code MCP settings:

```json
{
  "mcpServers": {
    "roslyn-mcp": {
      "command": "roslynmcp",
      "env": { "ROSLYNMCP_SANCTIONED_ROOTS": "." }
    }
  }
}
```

### Claude Code (plugin — recommended)

Claude Code also supports installing this server as a **plugin** with curated skills and safety hooks. The plugin launches the release-matched `Darylmcd.RoslynMcp` package through `dnx` (no global `roslynmcp` shim needed; .NET 10 SDK 10.0.100+ and NuGet access on first launch):

```
/plugin marketplace add sight-picture/Roslyn-Backed-MCP
/plugin install roslyn-mcp@roslyn-mcp-marketplace
```

No further configuration is required; the plugin ships `ROSLYNMCP_SANCTIONED_ROOTS="."` and the server starts with the defaults listed in [Configuration](#configuration). To tune any `ROSLYNMCP_*` value, drop a project-scope `.mcp.json` at your repo root with literal `env` values — see [`docs/mcp-json-examples/`](https://github.com/sight-picture/Roslyn-Backed-MCP/tree/main/docs/mcp-json-examples) for copy-ready templates.

The plugin adds **32 bundled agent skills** — including `/roslyn-mcp:analyze`, `/roslyn-mcp:refactor`, `/roslyn-mcp:review`, `/roslyn-mcp:security`, `/roslyn-mcp:dead-code`, `/roslyn-mcp:test-coverage`, `/roslyn-mcp:migrate-package`, `/roslyn-mcp:explain-error`, `/roslyn-mcp:complexity`, `/roslyn-mcp:document`, `/roslyn-mcp:impact-assessment`, `/roslyn-mcp:refactor-loop`, `/roslyn-mcp:modernize`, `/roslyn-mcp:trace-flow`, `/roslyn-mcp:inheritance-explorer`, and more — plus advisory post-apply hooks that remind the agent to run a compile check after `*_apply` calls (preview-token enforcement itself is server-side). See the [plugin setup guide](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/docs/setup.md#claude-code-plugin) for the full skill catalogue.

### VS Code (and other stdio MCP clients)

Any stdio-capable MCP client uses the same command (VS Code's `.vscode/mcp.json` uses a top-level `"servers"` key instead of `"mcpServers"`):

```json
{
  "mcpServers": {
    "roslyn-mcp": {
      "command": "roslynmcp",
      "env": { "ROSLYNMCP_SANCTIONED_ROOTS": "." }
    }
  }
}
```

## What's in the box

Catalog `2026.04` ships **171 tools** (110 stable / 61 experimental), **14 resources** (9 stable / 5 experimental), and **20 prompts** (all experimental). Use `server_info` and `roslyn://server/catalog` for the authoritative live surface; the categories below are a quick orientation.

| Family | Highlights |
|---|---|
| **Workspace** | `workspace_load`, `workspace_status`, `workspace_readiness_report`, `workspace_support_bundle`, `workspace_list`, `project_graph`, source-generated documents — workspace tools default to lean summary/readiness payloads and offer `verbose=true` opt-in on status/load for the full per-project tree. |
| **Symbol navigation** | `find_references`, `find_implementations`, `find_overrides`, `goto_definition`, `symbol_search`, `find_consumers`, `find_type_usages`, `type_hierarchy`, `callers_callees`, `impact_analysis`. Major semantic tools accept a `symbolHandle` from prior search/info calls — pass it instead of file/line to disambiguate overloads and partial classes. |
| **Diagnostics** | `project_diagnostics`, `compile_check` (in-memory, with optional emit validation), `diagnostic_details`, `security_diagnostics`, `nuget_vulnerability_scan`, `list_analyzers`. |
| **Refactoring (preview / apply)** | `rename_*`, `extract_interface_*`, `extract_type_*`, `move_type_to_file_*`, `bulk_replace_type_*`, `code_fix_*`, `fix_all_*`, `format_document_*`, `organize_usings_*`, `split_class_*`, dead-code removal. |
| **Build / test** | `build_workspace`, `build_project`, `test_discover`, `test_run`, `test_related`, `test_related_files`, `test_coverage`. |
| **Cohesion / complexity** | `get_cohesion_metrics` (LCOM4, source-gen aware), `get_complexity_metrics`, `find_unused_symbols`, `find_type_mutations` (with `MutationScopes` for IO/Network/Process/Database side effects; compound mutations report every applicable scope). |
| **Flow analysis** | `analyze_data_flow`, `analyze_control_flow` — supports both statement-bodied and `=> expr` expression-bodied members. |
| **Snippets / scripting** | `analyze_snippet`, `evaluate_csharp` (with configurable script timeout). |
| **Resources** | `roslyn://server/catalog`, `roslyn://workspaces`, `roslyn://workspace/{id}/status` (lean summary defaults; `/verbose` siblings for full payloads), `roslyn://workspace/{id}/projects`, `roslyn://workspace/{id}/diagnostics`, `roslyn://workspace/{id}/file/{filePath}`. |

Every reader and writer response carries `_meta.elapsedMs`, `_meta.queuedMs`, and `_meta.heldMs` so concurrency audits can compute speedup ratios from inside the agent loop without external instrumentation.

## Configuration

Apart from `ROSLYNMCP_SANCTIONED_ROOTS` (empty default = deny all path access; see above), all variables below are **optional**: the server starts with the defaults listed when no value is set. Override by adding an `env` block to a project-scope `.mcp.json` at your repo root (see [`docs/mcp-json-examples/with-overrides.mcp.json`](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/docs/mcp-json-examples/with-overrides.mcp.json) for a copy-ready template) or to your MCP client's server config.

| Variable | Default | Purpose |
|---|---|---|
| `ROSLYNMCP_MAX_WORKSPACES` | `16` | Maximum concurrent workspace sessions |
| `ROSLYNMCP_BUILD_TIMEOUT_SECONDS` | `300` | Build operation timeout |
| `ROSLYNMCP_RESTORE_TIMEOUT_SECONDS` | `90` | `workspace_load`/`workspace_reload` `autoRestore` budget (also clamped to the remaining request timeout minus a 30s reload reserve) |
| `ROSLYNMCP_TEST_TIMEOUT_SECONDS` | `600` | Test run timeout |
| `ROSLYNMCP_VULN_SCAN_TIMEOUT_SECONDS` | `300` | NuGet vulnerability scan timeout |
| `ROSLYNMCP_PREVIEW_MAX_ENTRIES` | `20` | Preview store entries per store |
| `ROSLYNMCP_PREVIEW_TTL_MINUTES` | `5` | Preview store entry lifetime |
| `ROSLYNMCP_RATE_LIMIT_MAX_REQUESTS` | `120` | Per-window request count |
| `ROSLYNMCP_RATE_LIMIT_WINDOW_SECONDS` | `60` | Rate limit window |
| `ROSLYNMCP_REQUEST_TIMEOUT_SECONDS` | `120` | Per-request timeout |
| `ROSLYNMCP_SCRIPT_TIMEOUT_SECONDS` | `10` | `evaluate_csharp` budget |
| `ROSLYNMCP_SCRIPT_HEARTBEAT_MS` | `2000` | Progress heartbeat interval in milliseconds |
| `ROSLYNMCP_SCRIPT_STUCK_WARNING_SECONDS` | `5` | Elapsed time before the slow-script warning |
| `ROSLYNMCP_SCRIPT_WATCHDOG_GRACE_SECONDS` | `10` | Grace after budget before isolated-worker termination |
| `ROSLYNMCP_SCRIPT_MAX_CONCURRENT` | `4` | Concurrent script-evaluation slots |
| `ROSLYNMCP_SCRIPT_SLOT_WAIT_SECONDS` | `5` | Capacity-slot acquisition timeout |
| `ROSLYNMCP_SCRIPT_MAX_ABANDONED` | `8` | Fail-fast limit for worker processes the OS could not terminate |
| `ROSLYNMCP_OBSERVABILITY_SINK` | `file` | Diagnostics sink: bounded local JSON-lines files with `file` (the default when unset), secret-safe structured unexpected failures on `stderr`, or `disabled` to opt out of log files |

Example MCP client config with overrides:

```json
{
  "mcpServers": {
    "roslyn-mcp": {
      "command": "roslynmcp",
      "env": {
        "ROSLYNMCP_SANCTIONED_ROOTS": ".",
        "ROSLYNMCP_MAX_WORKSPACES": "4",
        "ROSLYNMCP_BUILD_TIMEOUT_SECONDS": "120"
      }
    }
  }
}
```

## Security

**This server executes MSBuild evaluation when loading `.sln` and `.csproj` files.** MSBuild project files can contain arbitrary build targets, tasks, and imports that run native code during evaluation:

- **Only load solutions you trust.** A malicious `.csproj` can execute arbitrary code with the permissions of the server process.
- **Run in a sandbox for untrusted code.** If you need to analyze untrusted repositories, run the server inside a container, VM, or other isolation boundary.
- Path validation is enforced solely against the operator-configured `ROSLYNMCP_SANCTIONED_ROOTS` boundary (client-advertised MCP Roots are ignored; run one server process per trust context for per-workspace isolation), including symlink/junction resolution — but this is defense-in-depth, not a substitute for trusting the workspace content.

See [SECURITY.md](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/SECURITY.md) for the vulnerability disclosure policy.

## Privacy

This server runs entirely on your local machine and does not transmit or store telemetry, analytics, or personal data.

- **Data processed:** `.sln`, `.csproj`, and `.cs` files from workspaces you explicitly load. All analysis happens in-process via Roslyn.
- **Network access:** None from the server itself. `dotnet build` / `dotnet test` child processes may download NuGet packages as part of normal SDK behavior.
- **Data retention:** Workspace state is in-memory only; preview tokens expire after 5 minutes. On disk the server writes a small `host-process.json` metadata file (previous-process PID, exit time and recycle reason) and, by default, a bounded diagnostic log (see Logging below), both under `%LOCALAPPDATA%\roslyn-mcp` on Windows or `$XDG_STATE_HOME/roslyn-mcp` elsewhere, plus the optional preview-persist directory when `ROSLYNMCP_PREVIEW_PERSIST_DIR` is set. `dotnet build`/`test` produce their own output as usual.
- **Logging:** Operational logs use local stderr and never the MCP protocol stream. `ROSLYNMCP_OBSERVABILITY_SINK=stderr` unexpected-failure events contain only correlation, exception-type topology, and stack-frame counts; exception messages and user-code content are excluded.
- **Default file sink:** unless `ROSLYNMCP_OBSERVABILITY_SINK=disabled` is set, the server writes the full enabled `ILogger` stream as bounded, rotated JSON-lines files (at most about 20 MiB per running host; files of finished hosts are pruned at the next start by age and a 64 MiB total cap) under `%LOCALAPPDATA%\roslyn-mcp\logs` on Windows or `$XDG_STATE_HOME/roslyn-mcp/logs` elsewhere. These records can contain absolute local paths, for example a workspace path the server resolved or rejected. They never leave the machine: nothing is sent to external services. `server_info.observability` reports the resolved sink and log path. Set `ROSLYNMCP_OBSERVABILITY_SINK=disabled` to opt out.
- **Third-party sharing:** No data is shared with Anthropic, any third party, or any external service.

## Cross-platform notes

Runs on Windows, macOS, and Linux wherever the .NET 10 SDK is available.

- **MSBuild locator:** Uses `Microsoft.Build.Locator` to find the SDK. On Linux/macOS, ensure `dotnet` is on `PATH` or set `DOTNET_ROOT`.
- **File watchers:** `FileSystemWatcher` reliability varies by OS and filesystem. NFS and some container-mounted volumes may not emit change events.
- **Process management:** `dotnet build` and `dotnet test` child processes use `Process.Kill(entireProcessTree: true)` on cancellation, which requires `SIGKILL` support on Unix (available on all modern distributions).
- **Symlinks:** Path validation resolves symlinks and junctions before comparison; behavior varies between NTFS junctions on Windows and POSIX symlinks on Unix.

## Links

- **Source code, contributing, design notes:** <https://github.com/sight-picture/Roslyn-Backed-MCP>
- **Bug reports & feature requests:** <https://github.com/sight-picture/Roslyn-Backed-MCP/issues>
- **Changelog:** <https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/CHANGELOG.md>
- **Security disclosure:** <https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/SECURITY.md>

## License

MIT — see [LICENSE](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/LICENSE).
