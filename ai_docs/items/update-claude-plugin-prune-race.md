# update-claude-plugin-prune-race — Plugin refresh aborts before metadata when a stale cache dir vanishes mid-prune

**row:** `update-claude-plugin-prune-race` · **pri:** `Medium` · **size:** `S` · **verified:** `cacf6ec45165def6afb9c6c948f5a102bed53fb4`

## Anchors

- `eng/update-claude-plugin.ps1` (step 4 prune: `Get-ChildItem -Path $pluginCacheRoot -Directory | ... Remove-Item $_.FullName -Recurse -Force` under `$ErrorActionPreference = 'Stop'`; step 5 metadata update runs after it)

## Acceptance

- [ ] A stale cache directory, or a file inside it, that disappears during the prune does not stop the script: a missing-path error during prune is tolerated (the target state, "gone", is reached), and every other error still fails the script.
- [ ] Step 5 (`installed_plugins.json` / `known_marketplaces.json` metadata) is never skipped because a prune of an unrelated stale directory failed. Either the prune runs after the metadata write, or a failed prune is reported after the metadata is written and the script exits non-zero.
- [ ] A test pins both: a stale dir deleted concurrently during the prune still ends with the metadata at the new version, and a prune failure for another reason (for example a locked file) still exits non-zero. The test is red on the current script.

## Evidence

- 2026-11-29, v5.2.0 release-cut Step 6 first run: "Removing stale cache directory: 5.2.0.tmp~68319c97" then `Remove-Item: ... Could not find file '...\roslyn-mcp\5.2.0.tmp~68319c97\eng\verify-skills-are-generic.ps1'` at `eng/update-claude-plugin.ps1:207`. The script exited 1 before "Updating plugin metadata". Afterwards the tmp dir was gone (something else removed it concurrently). The idempotent re-run succeeded: "Plugin 'roslyn-mcp' updated to version 5.2.0".
- Reach: L2. A `<ver>.tmp~*` staging dir is left by the Claude Code client's own plugin installer, which can be cleaning it at the same time.
- Origin: pre-existing.
