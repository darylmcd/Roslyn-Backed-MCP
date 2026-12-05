# Reinstalling the roslyn-mcp Claude Code plugin

The marketplace plugin carries skills, hooks, metadata, and an exact-version
`dnx` launcher. Updating the plugin updates that complete Claude Code contract;
a global `roslynmcp` tool is optional and is only needed for the standalone
Option A install path or local maintainer testing.

After the plugin is updated, **restart Claude Code** so the new launch pin,
skills, and hooks are loaded.

## Optional standalone layer — `roslynmcp` global .NET tool

**Where to run:** any OS terminal (Git Bash, PowerShell, cmd) at the repo root
`<repo-root>` (your clone of this repository). **Not** inside the Claude Code chat input.

**Command:**

```bash
dotnet publish src/RoslynMcp.Host.Stdio -c Release -p:ReinstallTool=true
```

This single command:

1. Restores and builds `RoslynMcp.Host.Stdio` in `Release` configuration.
2. Packs the NuGet package into `nupkg/Darylmcd.RoslynMcp.<version>.nupkg`.
3. Stops one explicitly identified, owned `roslynmcp` process when an ownership identity is supplied; otherwise stops no processes.
4. Uninstalls the existing `roslynmcp` global tool (if any).
5. Reinstalls the freshly built tool from the local `nupkg` source.

After it finishes, `roslynmcp` on your `PATH` points at the new build.

> **Git Bash on Windows note:** use the `-p:` switch form shown above. The
> `/p:ReinstallTool=true` form is also valid MSBuild syntax, but on Git Bash the
> leading `/` is mangled into a path and MSBuild errors out with
> `MSB1008: Only one project can be specified.` PowerShell and cmd accept either
> form.

On Windows, an active global-tool process can lock the install directory. Supply
the PID and round-trip UTC start time only for the server instance owned by this
reinstall operation:

```powershell
$ownedPid = <owned-roslynmcp-pid>
$owned = Get-Process -Id $ownedPid
$ownedStart = $owned.StartTime.ToUniversalTime().ToString('O')
dotnet publish src/RoslynMcp.Host.Stdio -c Release `
  -p:ReinstallTool=true `
  -p:ReinstallToolProcessId=$ownedPid `
  "-p:ReinstallToolProcessStartedAtUtc=$ownedStart"
```

The helper verifies both values and the `roslynmcp` process name before it uses
PID-scoped termination. It never terminates every process with that name. For
`just tool-install-local`, provide the same identity through
`ROSLYNMCP_REINSTALL_PROCESS_ID` and
`ROSLYNMCP_REINSTALL_PROCESS_STARTED_AT_UTC`.

## Claude Code plugin (pinned server launch, skills, hooks, metadata)

There are two ways to do this. **Pick the one that matches your Claude Code
client.**

### Option A — `eng/update-claude-plugin.ps1` (recommended; works everywhere)

**Where to run:** any PowerShell 7+ terminal at the repo root.

**Command:**

```powershell
pwsh ./eng/update-claude-plugin.ps1
```

The script performs the equivalent of `/plugin marketplace update` and
`/plugin install` by directly manipulating the same files those slash commands
write:

1. `git pull` in `~/.claude/plugins/marketplaces/roslyn-mcp-marketplace/` (the
   marketplace clone Claude Code reads from).
2. Wipes and re-syncs the plugin cache directory at
   `~/.claude/plugins/cache/roslyn-mcp-marketplace/roslyn-mcp/<version>/`,
   copying only git-tracked files that match `.claude-plugin/package-allowlist.txt`.
3. Updates `lastUpdated` and `gitCommitSha` in
   `~/.claude/plugins/known_marketplaces.json` and
   `~/.claude/plugins/installed_plugins.json`.

Use this path if your Claude Code client does **not** intercept `/plugin` as a
built-in slash command. You can verify that's the case if typing
`/plugin marketplace update roslyn-mcp-marketplace` into the chat input
produces a normal LLM response (e.g. *"I don't recognize that command"*)
instead of being parsed and executed by the client.

> **Pre-requisite:** you must have installed the plugin at least once via a
> client that supports the slash commands (or by some other means) so the
> marketplace clone and metadata files exist. The script refuses to run on a
> machine that has never had the plugin installed.

### Option B — Slash commands (only if your Claude Code client supports them)

**Where to run:** inside the Claude Code REPL chat input box, the same place
you type prompts to the assistant.

**First-time install:**

```text
/plugin marketplace add sight-picture/Roslyn-Backed-MCP
/plugin install roslyn-mcp@roslyn-mcp-marketplace
```

**Update an already-installed plugin:**

```text
/plugin marketplace update roslyn-mcp-marketplace
/plugin install roslyn-mcp@roslyn-mcp-marketplace
```

What each command does:

- `/plugin marketplace update` re-fetches the marketplace's git repo
  (`sight-picture/Roslyn-Backed-MCP`) into
  `~/.claude/plugins/marketplaces/roslyn-mcp-marketplace/`.
- `/plugin install` re-clones the plugin contents into the cache directory
  and rewrites `~/.claude/plugins/installed_plugins.json` with the new commit
  SHA.

If your client returns an LLM response instead of executing the command, it
doesn't have the plugin slash-command parser. Use **Option A** instead.

## Full sequence after a code change

1. **Push your change to GitHub `main`.** The plugin marketplace only sees commits that are
   on `main` of `sight-picture/Roslyn-Backed-MCP` — local-only changes are invisible
   to the marketplace. Use `/land` (or your normal PR + merge flow) first.
2. **Optional: rebuild the standalone global tool** when you use Option A:

   ```bash
   dotnet publish src/RoslynMcp.Host.Stdio -c Release -p:ReinstallTool=true
   ```

3. **Refresh the plugin** in PowerShell at the repo root:

   ```powershell
   pwsh ./eng/update-claude-plugin.ps1
   ```

   *(Or, if your Claude Code client supports slash commands, run them inside
   the REPL chat input instead — see Option B above.)*

4. **Restart Claude Code.**

## Which layer to update

| Layer | Provides | Updated by |
|---|---|---|
| Standalone global tool | Optional `roslynmcp` executable for Option A and local testing | `dotnet publish ... -p:ReinstallTool=true` |
| Claude Code plugin | Exact-version `dnx` launch config, skill definitions, hooks, marketplace manifest | `eng/update-claude-plugin.ps1` (or `/plugin` slash commands) |

Plugin users need only update the plugin; its release pin selects the matching
NuGet server. Update the optional global tool too only when you use that separate
installation path. A just-published package may take a few minutes to appear on
NuGet; retry the first plugin launch after indexing completes.

## Troubleshooting

- **`MSB1008: Only one project can be specified.`** — You're on Git Bash and
  used `/p:ReinstallTool=true`. Switch to `-p:ReinstallTool=true`.
- **Slash commands like `/plugin install` come back as a normal chat reply.**
  Your Claude Code client doesn't intercept the `/plugin` slash command. Use
  `eng/update-claude-plugin.ps1` instead (plugin Option A).
- **`update-claude-plugin.ps1` fails with "Marketplace clone not found".**
  The plugin has never been installed on this machine. Install it once via a
  client that supports the slash commands, then use the script for updates.
- **`update-claude-plugin.ps1` runs but Claude Code still shows the old
  skills.** Restart Claude Code — skills and hooks are loaded at session
  start, not on the fly.
- **`/plugin install` reports the same version as before** (Option B). The
  marketplace cache is stale. Run `/plugin marketplace update
  roslyn-mcp-marketplace` first, then re-run `/plugin install`.
- **`roslynmcp` command not found after the optional global-tool reinstall.** Confirm
  `%USERPROFILE%\.dotnet\tools` is on your `PATH`. Reinstall with
  `dotnet tool install -g Darylmcd.RoslynMcp` if the publish step skipped install.
  (The unprefixed `RoslynMcp` package id is owned by another publisher on
  nuget.org; the CLI command name remains `roslynmcp`.)
- **The global-tool uninstall reports that files are in use.** Close the owning
  session, or rerun with the exact owned PID and start-time identity shown above.
  Do not use name-wide `taskkill` or `killall`; unrelated MCP sessions may be active.
- **The server rejects a preview token.** Preview-token enforcement is
  server-side for preview-backed apply tools. Run the corresponding preview
  again in the same server session and workspace, then pass the new token to
  the apply tool. The plugin's advisory post-apply hook reminds you to verify
  after the apply sequence. See [`hooks/hooks.json`](../hooks/hooks.json).

## Related docs

- [`../README.md`](../README.md) — primary install instructions and MCP client config
- [`setup.md`](setup.md) — packaging, Docker, CI artifacts
- [`../ai_docs/runtime.md`](../ai_docs/runtime.md) — runtime assumptions for AI
  sessions, including Roslyn MCP client policy
