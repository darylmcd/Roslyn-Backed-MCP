# Direct stdio client integration

This doc exists for orchestrators that spawn `roslynmcp` as a child process and speak MCP directly, rather than through a pre-configured Claude Code / Cursor integration.

If you're using Claude Code (via the `/plugin install roslyn-mcp@roslyn-mcp-marketplace` flow) or Cursor's MCP config UI, you don't need this doc — the client handles the protocol for you. Read on only if you're writing your own harness.

## Protocol at a glance

- **Transport:** NDJSON (newline-delimited JSON) on stdin/stdout. Each message is a single JSON object followed by `\n`. **Do not** use LSP-style `Content-Length:` framing — the server ignores headers and treats the first non-JSON byte as a parse error.
- **Stderr** is for operational logging. Do not parse it as protocol traffic.
- **Spec:** [Model Context Protocol](https://modelcontextprotocol.io). The server implements the stdio transport; the public MCP SDKs speak it natively.
- **Protocol eras:** MCP SDK 2.x serves modern `2026-07-28` requests and initialize-capable `2025-11-25` and earlier clients. Prefer an official SDK so discovery and fallback remain correct.

## Connection bootstrap

### Modern `2026-07-28`

1. **Spawn** `roslynmcp`.
2. Optionally send `server/discover` with `_meta.io.modelcontextprotocol/protocolVersion`, client identity, and client capabilities. On stdio, dual-era clients should use this as the compatibility probe.
3. Include the negotiated protocol version, client identity, and capabilities in `_meta` on every request. There is no `initialize` / `notifications/initialized` handshake.

The official C# SDK performs this discovery-first negotiation automatically and falls back to a legacy handshake when the server does not support the modern era.

### Initialize-capable compatibility era

1. **Spawn** `roslynmcp` (installed globally via `dotnet tool install -g Darylmcd.RoslynMcp`, CLI command is `roslynmcp`).
2. Send **`initialize`** request — capability negotiation. Response arrives on stdout with a matching `id`.
3. Send **`notifications/initialized`** — a notification (no `id`) telling the server the handshake is done. **Until this arrives, every `tools/call` will be rejected** with "Server not initialized."
4. Send any tool calls. The server accepts them after step 3.

### Response correlation

RoslynMcp emits no protocol logging frames and workspace load/reload/close do not claim that the static resource catalog changed. Concurrent clients must still correlate responses by request `id`; operational logs remain on stderr. See [Operator observability](#operator-observability) for diagnostic sinks and correlation identifiers.

## Operator observability

`stdout` is reserved for MCP frames. The normal enabled `ILogger` stream goes to `stderr` with UTC
timestamps and request scopes. Configure verbosity with the standard .NET environment keys:
`Logging__LogLevel__Default=Debug` changes the default, while a category override such as
`Logging__LogLevel__RoslynMcp=Debug` narrows the additional volume.

`ROSLYNMCP_OBSERVABILITY_SINK` adds an operator-controlled diagnostic projection without changing
the MCP protocol surface:

| Value | Additional output |
|---|---|
| `file` (default when unset or blank) | The full enabled `ILogger` stream is written as JSON lines under the per-user metadata root's `logs/` directory. Each process owns an active file plus numbered rotated segments (see the retention paragraph below). |
| `stderr` | Secret-safe JSON for unexpected failures is added to `stderr`. |
| `disabled` | The explicit opt-out: no log files and no extra projection. Normal operational logs still go to `stderr`. |

The file sink is on by default because `stderr` is usually swallowed by the MCP host, which would leave a
first failure with no record an agent can reach ([ADR 0042](decisions/0042-default-on-bounded-file-log-sink.md)).
The records are local only and never transmitted, but the full `ILogger` stream includes Information and
Warning messages that carry absolute local paths (for example a workspace path a tool resolved or a path the
sanctioned-root boundary rejected); exception messages and stack text are still never written. Set
`ROSLYNMCP_OBSERVABILITY_SINK=disabled` to opt out.

An agent finds the log without reading docs: `server_info.observability` reports `sink`, `logFile` (this
process's active file) and `logDirectory` as ABSOLUTE per-user paths (null unless the sink is `file`; the whole
block is null on an unbooted host, meaning unknown), and the host logs one `ObservabilitySinkConfigured` record
(event id 1005, fields `sink`, `logFile`, `logDirectory`) at startup to `stderr` and, with the `file` sink, to
the file itself.

The file path is independent of the process working directory:

| Platform/configuration | Log directory |
|---|---|
| Windows default | `%LOCALAPPDATA%/roslyn-mcp/logs/` |
| `XDG_STATE_HOME` set | `$XDG_STATE_HOME/roslyn-mcp/logs/` |
| Other fallback | The platform `LocalApplicationData/roslyn-mcp/logs/` directory; the system temp directory is the last resort when no local-application-data path exists. |

Retention is per process: `roslyn-mcp-{pid}.jsonl` is the active file and
`roslyn-mcp-{pid}.1.jsonl` (newest) through `.N.jsonl` (oldest) are rotated segments.
`ROSLYNMCP_OBSERVABILITY_MAX_SEGMENT_BYTES` (default 5 MiB, minimum 8192) is the rotation threshold:
before a record would push the active file past it, the segments shift up one slot and only the oldest
is deleted. `ROSLYNMCP_OBSERVABILITY_MAX_SEGMENTS` (default 3, range 1 to 100) sets how many rotated
segments are kept, so the default retains the active file plus three segments. Invalid values fail
startup without echoing the value.

A single record larger than the threshold is never appended whole and never evicts earlier evidence.
It is replaced by a valid JSON marker that keeps `ts`, `level`, `category` (truncated to 128
characters), `eventId`, `eventName` and `correlationId` (each truncated to 64 characters), with message
`record truncated: N bytes exceeds segment limit` and `fields` `droppedBytes` and `maxSegmentBytes`.
The threshold is a rotation trigger, not a hard file-size guarantee: a segment is bounded by
`max(threshold, marker size)` for files this process wrote (the 8192-byte floor keeps the marker under the
threshold), and a file left by an earlier process with the same pid or a larger setting can exceed it
until it ages out of the segment set. Per-process disk use is therefore at most
`(MAX_SEGMENTS + 1) x` that bound. Files of other (dead) processes are not pruned by these settings; the
startup sweep below prunes them.

Each `file`-sink host runs one sweep in the background at startup and logs a single
`LogRetentionSweepCompleted` record (`deleted`, `deletedBytes`, `skippedLive`, `skippedHeld`, `failed`),
or one `LogRetentionSweepFailed` warning carrying only the exception type. The sweep only considers file
names this writer can emit (`roslyn-mcp-{pid}.jsonl` and `roslyn-mcp-{pid}.{n}.jsonl`, canonical decimal
pid, `n` at least 1); every other file in the directory is left alone. It first deletes files of other
processes last written more than `ROSLYNMCP_OBSERVABILITY_RETENTION_DAYS` days ago (default 14, range 1 to
3650), then deletes the oldest remaining ones until all sink files in the directory total at most
`ROSLYNMCP_OBSERVABILITY_MAX_TOTAL_BYTES` (default 64 MiB, range 1 MiB to 1 TiB). It never deletes this
process's files, files of a live pid, a file written within the last 60 seconds, or a file another process
holds open. The sweep never rotates or rewrites a file. With the default or `file` sink every host parses the
retention variables at startup, so an invalid value fails startup naming the variable (the value is not
echoed); `disabled` ignores them.

Limits of that protection:

- Held-file detection (an `IOException` on delete means another process holds the file open) works on
  Windows only. On Linux and macOS deleting an open file succeeds, so a file there is protected only by its
  pid being live and by the 60-second write grace.
- Liveness is a pid lookup in the host's own pid namespace. A live host in another namespace (for example a
  container sharing the log directory) can look dead; only the 60-second grace protects the file it is writing.
- Live and own files count toward the cap but are never deleted. A cap smaller than their size makes every
  next start delete a crashed host's older evidence, oldest first.
- A pid reused by an unrelated live process keeps that pid's old files, which over-retains at most
  `MAX_SEGMENTS + 1` files per pid.
- A file whose delete cannot be completed (held open on Windows, or access denied) is skipped and counted in
  `skippedHeld` or `failed`; the next start retries it.

JSON-lines records contain `ts`, `level`, `category`, `eventId`, `message`, `correlationId`,
`eventName`, and `fields`. `eventName` is null when the logger has no named event.
Framework template logs (extension methods and `LoggerMessage.Define`) retain named values in
`fields`: keys use camelCase, numeric and boolean values retain their JSON types, nulls remain null,
and string arrays remain arrays. `{OriginalFormat}` is omitted. Repeated names and camelCase
collisions receive the next available `_2`, `_3`, … suffix in template order; for example,
`{Name} {name} {Name} {name_2}` becomes `name`, `name_2`, `name_3`, `name_2_2`.

Custom state and custom formatters produce empty `fields`; unrendered values are never promoted.
Opaque template values use their type name without invoking formatting or reading properties; exception
fields contain only their type name. The formatted `message` remains caller-owned operator data,
so callers must supply safe messages and safe string representations. Arbitrary state graphs and
opaque scopes are not enumerated. Correlation is read only from safe scalar values (strings, characters, booleans, and numbers)
in admitted template state/scopes; opaque, array, and null values are ignored.
Unexpected-failure records include projected `exceptionTypes`, `stackFrameCount`, and `correlationId`.
Sink formatting, projection, serialization, and file failures are isolated from the MCP response
and trigger at most one fixed, secret-safe stderr warning per provider.

Select timings without parsing message text:

```sh
jq 'select(.eventName == "ToolCompleted") | {tool: .fields.toolName, elapsedMs: .fields.elapsedMs}' roslyn-mcp-1234.jsonl
```
Tool-call completion and failure records carry an outcome and elapsed milliseconds. The same request
correlation identifier appears in public unexpected-error envelopes, so an operator can join a
client-visible failure to local records without exposing exception messages or stack text.

### Correlate one request

Copy the `correlationId` from the unexpected-error payload. The JSON-RPC request `id` matches the
response on the connection. The server's `correlationId` joins records in the local log.

Get the host's active log path from `server_info.observability.logFile`. From that directory, pass
the active file and any existing rotated segments for the same process. This example includes one
rotated segment. Omit its filename if there is no rotated segment, or add the other segment
filenames if present.

```sh
jq -cs --arg id 'example-request-id' 'map(select(.correlationId == $id)) | sort_by(.ts)[]' -- roslyn-mcp-1234.jsonl roslyn-mcp-1234.1.jsonl
```

Replace the example identifier and filenames with your own. The command emits one complete
record per line for each match in the supplied files, ordered by its UTC timestamp.

### Event id catalog

Every `eventId` is unique and owned by one catalog (`LogEvents` in `RoslynMcp.Core`); a drift test compares
this table to it. Ranges per subsystem: 1-99 workspace, 1000-1999 host lifecycle and observability,
2000-2999 tool-call lifecycle, 3000-3999 process and command execution, 4000-4999 Roslyn providers.
Published ids are never renumbered; select on `eventName`, which is stable per event.

| eventId | eventName | subsystem |
|---|---|---|
| 1 | WorkspaceLoaded | workspace |
| 2 | ChangesApplied | workspace |
| 3 | ChangesApplyFailed | workspace |
| 4 | WorkspaceClosed | workspace |
| 5 | SessionNotFound | workspace |
| 6 | WorkspaceLoadCompleted | workspace |
| 1001 | UnexpectedFailure | host |
| 1002 | LogTransportDisconnected | host |
| 1003 | LogRetentionSweepCompleted | host |
| 1004 | LogRetentionSweepFailed | host |
| 1005 | ObservabilitySinkConfigured | host |
| 2101 | ToolCompleted | tool |
| 2102 | ToolCancelled | tool |
| 2103 | ToolInputRequired | tool |
| 2104 | ToolFailed | tool |
| 3001 | LogCommandExecuted | process |
| 3002 | LogProcessTreeKillFailed | process |
| 3003 | CommandProcessCompleted | process |
| 3004 | CommandGateCompleted | process |
| 4001 | LogProviderExecutionFailed | provider |
| 4002 | LogProviderEnumerationFailed | provider |

### Dependency-boundary records

Each subprocess and workspace load emits an `Information` record that joins the tool record by
`correlationId`. Fields are an allowlist: no command arguments, filter text or paths ever appear in them.

| eventName | Emitted by | `fields` |
|---|---|---|
| `CommandProcessCompleted` | every `dotnet` command, once, when the process ends or fails to run | `verb` (first argument when it is a bare verb or option name, else `other`), `targetKind` (`solution`, `project`, `directory`, `other`), `outcome` (`succeeded`, `failed`, `cancelled`, `error`), `exitCode` (null unless the process exited), `durationMs` |
| `CommandGateCompleted` | gated build, test and scan commands, once | `verb`, `targetKind`, `outcome` (`completed`, `timeout`, `cancelled`, `failed`), `queueWaitMs` (time before both gates were held; the whole wait when it never ran), `durationMs` (total including queue wait), `exitCode` |
| `WorkspaceLoadCompleted` | every `LoadAsync` call, once: `workspace_load`, the automatic reload of a stale workspace in tool dispatch, and the fork reload after a fork apply | `outcome` (`succeeded`, `failed`, `cancelled`), `reused` (an existing session for the same path was returned), `projectCount` (null on failure), `durationMs` |

`CommandProcessCompleted.durationMs` is process time; `CommandGateCompleted.durationMs - queueWaitMs`
is the gated work and `queueWaitMs` the time spent waiting for the global and per-workspace gates. A
`timeout` outcome means the total budget (queue wait included) elapsed; the process record for the same
call reports `cancelled` because the runner only sees its token fire.

```sh
jq 'select(.eventName == "CommandGateCompleted" or .eventName == "WorkspaceLoadCompleted") | {event: .eventName, correlationId, fields}' roslyn-mcp-1234.jsonl
```

### Connection health

Call `server_heartbeat` with no tool arguments. Use an unused request `id` on your connection.

Send the following request after [legacy initialization](#initialize-capable-compatibility-era).

```json
{"jsonrpc":"2.0","id":42,"method":"tools/call","params":{"name":"server_heartbeat","arguments":{}}}
```

For [modern `2026-07-28` requests](#modern-2026-07-28), include the protocol and your client metadata as shown below.

```json
{"jsonrpc":"2.0","id":42,"method":"tools/call","params":{"name":"server_heartbeat","arguments":{},"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"example-client","version":"1"},"io.modelcontextprotocol/clientCapabilities":{}}}}
```

In either era, read `result.structuredContent.connection` as a JSON object.

| Field | Meaning |
|---|---|
| `state` | `idle` means the host responded and no workspace is loaded. Call `workspace_load` when you need workspace-scoped tools. `ready` means at least one workspace is loaded. |
| `loadedWorkspaceCount` | Number of loaded sessions. Use `workspace_list` to identify them. |
| `stdioPid`, `serverStartedAt` | Process ID and UTC start timestamp. Compare both with a previous probe to identify the host instance. |

Use `server_info` for the same connection block alongside the version, capabilities, and surface
counts. Both probes work before a workspace has loaded.

## Parameter naming

Every tool-call parameter uses the exact names shown in `tools/list`. A few that tend to trip up custom clients:

- **`workspace_load`** takes `path` (not `solutionPath` / `sln` / `project`).
- Every workspace-scoped tool takes `workspaceId` — the value returned by the `workspace_load` response. Reuse it for the entire session.
- JSON keys are camelCase. Response keys match (e.g. `workspaceId`, `previewToken`, not `WorkspaceId`).

## Minimal legacy Python client

This dependency-free sample intentionally demonstrates the initialize-capable compatibility era. New clients should use an official MCP SDK for `server/discover`, per-request metadata, and automatic fallback.

The server's filesystem boundary is fail-closed: a harness that spawns `roslynmcp` must set `ROSLYNMCP_SANCTIONED_ROOTS` in the child's environment (both samples below do), or `workspace_load` and every other path-taking tool reject their input. See [Configure the filesystem boundary](setup.md#configure-the-filesystem-boundary).

```python
import json
import os
import subprocess
import sys

proc = subprocess.Popen(
    ["roslynmcp"],
    env={**os.environ, "ROSLYNMCP_SANCTIONED_ROOTS": r"C:\path\to"},
    stdin=subprocess.PIPE,
    stdout=subprocess.PIPE,
    stderr=sys.stderr,
    text=True,
    bufsize=1,
)

def send(msg: dict) -> None:
    proc.stdin.write(json.dumps(msg) + "\n")
    proc.stdin.flush()

def read_response(expected_id: int) -> dict:
    # Correlate by id so this remains correct when requests are concurrent.
    for line in proc.stdout:
        if not line.strip():
            continue
        msg = json.loads(line)
        if msg.get("id") == expected_id:
            return msg

# 1. initialize
send({
    "jsonrpc": "2.0", "id": 1, "method": "initialize",
    "params": {
        "protocolVersion": "2025-11-25",
        "capabilities": {},
        "clientInfo": {"name": "my-client", "version": "0.1"},
    },
})
print("init:", read_response(1))

# 2. initialized notification (no id)
send({"jsonrpc": "2.0", "method": "notifications/initialized"})

# 3. load a workspace
send({
    "jsonrpc": "2.0", "id": 2, "method": "tools/call",
    "params": {
        "name": "workspace_load",
        "arguments": {"path": r"C:\path\to\your.sln"},
    },
})
print("load:", read_response(2))
```

For first-run onboarding after `workspace_load`, call `workspace_readiness_report` with the returned `workspaceId`. It reports one compact verdict (`ready`, `restore-needed`, `build-needed`, or `analyzer-limited`), limitations, and next recommended workflows without running tests by default. Keep `workspace_support_bundle` for incident/recovery support on an already-running session.

## Minimal C# client

```csharp
using System.Diagnostics;
using System.Text.Json;

var psi = new ProcessStartInfo("roslynmcp")
{
    RedirectStandardInput = true,
    RedirectStandardOutput = true,
    UseShellExecute = false,
};
// Fail-closed boundary: the workspace path below must live under a sanctioned root.
psi.Environment["ROSLYNMCP_SANCTIONED_ROOTS"] = @"C:\path\to";
using var proc = Process.Start(psi)!;

void Send(object msg)
{
    proc.StandardInput.WriteLine(JsonSerializer.Serialize(msg));
    proc.StandardInput.Flush();
}

JsonElement ReadResponse(int expectedId)
{
    while (proc.StandardOutput.ReadLine() is string line)
    {
        if (string.IsNullOrWhiteSpace(line)) continue;
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement.Clone();
        if (root.TryGetProperty("id", out var id) && id.GetInt32() == expectedId)
            return root;
    }
    throw new InvalidOperationException("Server closed stdout before response.");
}

// 1. initialize
Send(new { jsonrpc = "2.0", id = 1, method = "initialize",
    @params = new {
        protocolVersion = "2025-11-25",
        capabilities = new { },
        clientInfo = new { name = "my-client", version = "0.1" },
    } });
Console.WriteLine(ReadResponse(1));

// 2. initialized notification (no id)
Send(new { jsonrpc = "2.0", method = "notifications/initialized" });

// 3. workspace_load
Send(new { jsonrpc = "2.0", id = 2, method = "tools/call",
    @params = new {
        name = "workspace_load",
        arguments = new { path = @"C:\path\to\your.sln" },
    } });
Console.WriteLine(ReadResponse(2));
```

## Session lifetime

- Sessions live only for the stdio process lifetime — there's **no inactivity TTL**. A `WorkspaceNotFound` error on `workspaceId` means the host died (Cursor/Claude Code may transparently restart it between conversations), `workspace_close` was called, or the concurrent-workspace cap (`ROSLYNMCP_MAX_WORKSPACES`, default 16) evicted the session.
- Recovery: call `workspace_load` again with the same path. It's idempotent — repeat loads of the same path return the existing `workspaceId`.

## When things go wrong

- **"Server not initialized"**: you skipped the `notifications/initialized` step after the `initialize` response.
- **Parse errors on line 1**: you sent LSP `Content-Length:` headers. Drop them — NDJSON is one JSON object per line.
- **`workspaceId` WorkspaceNotFound**: the host restarted; reload with `workspace_load`.
- **No response at all**: check stderr, or the `file` sink (on by default; `server_info.observability.logFile` names it once the server answers). The server logs load errors and per-tool warnings there.

## Next steps

- Read `ai_docs/runtime.md` for environment variables, session lifetime, and the MCP runtime contract.
- Read `roslyn://server/catalog` (resource) or call `server_info` for the authoritative live surface inventory.
