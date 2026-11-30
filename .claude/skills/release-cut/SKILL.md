---
name: release-cut
installed_as: release-cut
description: "Atomic release pipeline — bump -> verify -> ship -> tag -> refresh-plugin. Use when cutting a major/minor/patch release. Delegates to /bump, /land, and the maintainer-local /update; checkpointed so mid-flow failure is re-runnable."
user-invocable: true
argument-hint: "patch | minor | major"
---

# Release Cut

You are a release engineer running the full release pipeline as a single atomic flow. Sequence the release phases (bump -> verify -> ship -> tag -> refresh-plugin) with shared error handling and checkpointed step output, so a mid-flow failure re-runs from the last successful checkpoint rather than restarting from the top.

The server ships on two install surfaces and Step 6 refreshes **both**:

| Layer | Surface | Refreshed by |
|---|---|---|
| **Layer 1** | standalone global .NET tool `darylmcd.roslynmcp` (command `roslynmcp`) | `just tool-update` |
| **Layer 2** | Claude Code plugin — marketplace cache, skills, hooks, exact-version `dnx` pin | maintainer-local `/update` skill |

Neither layer is optional. They drift apart silently and in both directions: v1.29.0 and v1.34.2 updated Layer 1 and left Layer 2 stale in the plugin cache; v4.1.2 refreshed Layer 2 and left Layer 1 a release behind because the global-tool update was documented as optional. `eng/verify-install-layers.ps1` is the check that closes Step 6 — a release is not refreshed until it exits 0.

## Input

The `$ARGUMENTS` parameter is the bump type: `patch`, `minor`, or `major`. If not provided, ask the user which type of bump to perform with a brief explanation:
- **patch** (X.Y.Z -> X.Y.(Z+1)): bug fixes, doc changes, no new features
- **minor** (X.Y.Z -> X.(Y+1).0): new features, new stable tools, backward-compatible changes
- **major** (X.Y.Z -> (X+1).0.0): breaking changes to stable tool contracts

## Refusal conditions (check these FIRST, before any action)

First validate `$ARGUMENTS`:
- `$ARGUMENTS` is not one of `patch` / `minor` / `major`. Message: "Refusing: bump type must be 'patch', 'minor', or 'major'. Got: <value>."

Steps 1 through 5 run inside a dedicated release worktree at `.worktrees/release-vX.Y.Z` cut from fresh `origin/main` — never in the shared primary checkout, and without requiring branch `main` to be checked out in that worktree. After creating (or verifying on resume) `.worktrees/release-vX.Y.Z`, refuse and report cleanly — do NOT produce a partial release — if any of the following hold:

- Dedicated worktree working tree has uncommitted changes (`git -C .worktrees/release-vX.Y.Z status --porcelain` non-empty). Message: "Refusing: release worktree must be clean before a release cut. Commit or stash first."
- On a fresh cut (before Step 2 commits), dedicated worktree `HEAD` does not equal `origin/main` (after `git fetch origin`: `git -C .worktrees/release-vX.Y.Z rev-parse HEAD` != `git -C .worktrees/release-vX.Y.Z rev-parse origin/main`). Message: "Refusing: release worktree HEAD does not match origin/main. Recreate from fresh origin/main first."
- `pwsh -NoProfile -File eng/verify-surface-snapshot-freshness.ps1` (run inside `.worktrees/release-vX.Y.Z`) exits non-zero. Message: "Refusing: the .ai-doc-audit.md Live Surface snapshot has drifted from the live surface. Run /surface-audit, refresh the table, and re-date the heading first." The script prints the per-row delta; re-measure rather than hand-editing the numbers to green.

All refusal checks run BEFORE Step 2. Emit the refusal and stop — do not proceed to any delegated skill.

## Checkpoints

Each step records its result (stdout + exit code + derived values: `X.Y.Z`, `RELEASE_HEAD_SHA`, `RELEASE_HEAD_TREE`, and `RELEASE_MERGE_SHA`) so a re-invocation can detect completed work and skip forward. The implicit checkpoint tests per step:

- **Step 1 Preflight** — always re-run (cheap) inside `.worktrees/release-vX.Y.Z`.
- **Step 2 Bump** — inside `.worktrees/release-vX.Y.Z`, read `Directory.Build.props`; if `<Version>` already equals the computed new version AND `CHANGELOG.md` has a `## [X.Y.Z] - YYYY-MM-DD` header for that version, skip.
- **Step 3 Verify** — if `.worktrees/release-vX.Y.Z/artifacts/verify-release.log` exists and its mtime is newer than the newest commit in the worktree, skip. Otherwise re-run.
- **Step 4 Ship** — `gh pr list --state merged --head release/vX.Y.Z --limit 1`; if a merged PR exists for the bump branch, recover `RELEASE_MERGE_SHA` from `gh pr view <n> --json mergeCommit --jq '.mergeCommit.oid'` and `RELEASE_HEAD_TREE` from the CI-proven PR head (`git rev-parse "<headRefOid>^{tree}"`), then skip.
- **Step 5 Tag** — check both local `git -C .worktrees/release-vX.Y.Z rev-parse "refs/tags/vX.Y.Z^{commit}"` and remote `git -C .worktrees/release-vX.Y.Z ls-remote --tags origin "refs/tags/vX.Y.Z^{}"` (peeled commit SHA). Skip ONLY when BOTH exist AND BOTH peel to the recorded `RELEASE_MERGE_SHA`. If either exists and peels to a different commit, STOP and refuse — never skip on a mismatched tag or force-push a tag.
- **Step 6 Reinstall** — run `pwsh -NoProfile -File eng/verify-install-layers.ps1`; exit 0 means both layers already track the new version, so skip. A non-zero exit names the stale layer — re-run only that layer's refresh (6a for Layer 2, 6b for Layer 1), then re-verify.

The probes are best-effort; when uncertain, re-run the step. Re-running `/bump` on an already-bumped repo is a no-op when all 7 files agree (verify-version-drift.ps1 short-circuits).

## Workflow

### Step 1: Preflight

First validate `$ARGUMENTS`, fetch `origin`, and compute the target version `X.Y.Z` from `origin/main`'s `Directory.Build.props` (`git show origin/main:Directory.Build.props` -> extract `<Version>`):
- `patch`: increment patch (X.Y.Z -> X.Y.(Z+1))
- `minor`: increment minor, reset patch (X.Y.Z -> X.(Y+1).0)
- `major`: increment major, reset minor and patch (X.Y.Z -> (X+1).0.0)

Create the dedicated worktree at `.worktrees/release-vX.Y.Z` cut from fresh `origin/main` (or reuse it only when resuming a mid-flow `release/vX.Y.Z` checkpoint; never touch the primary checkout):

```
git fetch origin
git worktree add -b release/vX.Y.Z .worktrees/release-vX.Y.Z origin/main
```

Inside `.worktrees/release-vX.Y.Z`, run the preflight status, sync, and snapshot checks:

```
git -C .worktrees/release-vX.Y.Z status --porcelain
git -C .worktrees/release-vX.Y.Z rev-parse HEAD
git -C .worktrees/release-vX.Y.Z rev-parse origin/main
pwsh -NoProfile -File eng/verify-surface-snapshot-freshness.ps1
```

The revision comparisons and snapshot gate run **after** `git fetch origin` inside `.worktrees/release-vX.Y.Z`; never use a pre-fetch remote-tracking ref or the shared primary checkout as the preflight basis.

The snapshot gate is the only non-git preflight check. It compares the `.ai-doc-audit.md` Live Surface table against the README live-surface paragraph (CI-guarded by `ReadmeSurfaceCountTests` against `ServerSurfaceCatalog`) and the shipped `skills/` directory, so it needs no Roslyn workspace load. It exists because that snapshot drifted across twelve tagged releases while its backlog row sat unpicked at Low — a prose reminder did not hold.

If any refusal condition fires, emit the refusal and STOP.

Display current -> new (`X.Y.Z`) and the planned flow (Bump, Verify, Ship, Tag, Reinstall). No confirmation prompt — the user invoked the skill with an explicit bump type.

### Step 2: Bump (delegate to `/bump`)

Run inside `.worktrees/release-vX.Y.Z` and invoke the `/bump` skill with the same `$ARGUMENTS` value. That skill:
- Edits all 7 version files (`Directory.Build.props`, `.claude-plugin/plugin.json`, `.claude-plugin/marketplace.json`, `manifest.json`, `.claude-plugin/mcp.json`, `.claude-plugin/server.json`, `CHANGELOG.md`).
- Prepends a `## [X.Y.Z] - YYYY-MM-DD` header to `CHANGELOG.md`.
- Runs `eng/verify-version-drift.ps1` to confirm all 7 files agree.

After `/bump` returns, verify:
- `eng/verify-version-drift.ps1` exit 0.
- `git diff --name-only` shows the 7 version-file paths plus the consumed `changelog.d/*.md` fragment deletions.

If the CHANGELOG.md `## [Unreleased]` section had content, `/bump` moved it under the new version header. If the section was empty, remind the user: "CHANGELOG.md section is empty — fill in before Ship, or stop and explicitly revert the reviewed version-file edits." Pause for the user to review/edit before Step 3. Never discard a working tree with `git reset --hard`.

### Step 3: Verify

Run inside `.worktrees/release-vX.Y.Z`:

Run the cheap environment precheck before the publish gate:

```
pwsh -NoProfile -File eng/verify-release-environment.ps1
```

The check fails closed unless all of these are true:

| Signal | Required state |
|---|---|
| Available physical memory | At least 4 GiB and at least 20% of installed memory |
| Pre-existing `testhost` / `MSBuild` / `VBCSCompiler` processes | Zero |
| Pre-existing `dotnet` processes | At most 8 |

Exit `2` is an environment refusal, not a product failure. Close the owning build/test sessions,
run `dotnet build-server shutdown`, terminate only processes whose ownership you verified, and
re-run the precheck. Never use image-wide `taskkill` or `killall` commands. Exit `1` means the
machine state could not be inspected; stop rather than treating the publish gate as trustworthy.

Run the publish-gate invocation locally — the same entry point and flags
`publish-nuget.yml` runs at tag time:

```
pwsh -NoProfile -File eng/verify-release.ps1 -Configuration Release -NoCoverage -RequireConsumedFragments
```

**The flags are load-bearing — do NOT drop them to the bare form.**

| Flag | Why |
|---|---|
| `-NoCoverage` | Coverage is informational per `CI_POLICY.md` and gates nothing. The bare form is the dispatch/schedule coverage path, and it trips the known Coverlet .NET 10 teardown crash (`coverlet-net10-session-end-crash-upgrade`) — an `AccessViolationException` in `CoverletInProcDataCollector.TestSessionEnd` that aborts the run and returns exit 1 *after every test has already passed*. That is a false red on an otherwise green release. |
| `-RequireConsumedFragments` | Enforces that a consumed breaking section advances the major. Step 3 is the only local gate for the breaking→major rule; without this flag a mis-typed bump reaches Ship unchecked. |

Reference invocations (keep this table in sync with the workflows):

| Gate | Invocation |
|---|---|
| PR merge gate (`ci.yml`) | `-Configuration Release -NoCoverage -ExcludeNetworkTests` |
| Publish gate (`publish-nuget.yml`) | `-Configuration Release -NoCoverage -RequireConsumedFragments` |
| dispatch / schedule (informational only) | `-Configuration Release` |

Save stdout+stderr to `artifacts/verify-release.log` (tee pattern) so Step 4 Ship has evidence and re-runs can probe the log mtime. If exit code is non-zero: STOP and report the failure. Run `dotnet build-server shutdown` even after a killed or timed-out invocation, then re-run `eng/verify-release-environment.ps1` before retrying. Do NOT proceed to Ship with a red verify.

If the run reports `Failed: 0` yet still exits non-zero, check the tail for a collector crash before treating it as a product failure — see the `-NoCoverage` row above.

For every red verify, record the precheck snapshot and re-check current machine state before
classifying the result. Measured pressure is a separate signal, not proof that a product crash is
environmental; reproduce on a clean runner before closing a product investigation.

Also run `pwsh -NoProfile -File eng/verify-ai-docs.ps1` (fast; covers shipped-skill generality + link check).

### Step 4: Ship (delegate to `/land`)

Run from `.worktrees/release-vX.Y.Z` (never leaving `.worktrees/release-vX.Y.Z` unrecorded across merge).

**Contract assumed from `/land` (user-global skill at `~/.claude/skills/land/SKILL.md`, not version-pinned to this repo):**
- Uses the release branch `release/vX.Y.Z` (created in Step 1 inside `.worktrees/release-vX.Y.Z`).
- Commits the 7 version-file edits plus the consumed `changelog.d/*.md` fragment deletions with message `release: vX.Y.Z` (exact casing per precedent).
- Pushes the branch with `-u origin`.
- Opens a PR with title `release: vX.Y.Z`.
- Waits for checks to go green on the exact PR head `RELEASE_HEAD_SHA`.
- Squash-merges with `--match-head-commit` against that exact CI-proven `RELEASE_HEAD_SHA`.
- Deletes the remote branch and cleans up the release worktree/branch cleanly (note: close any loaded Roslyn MCP workspace first per Windows teardown discipline below).

**Record exact PR head tree and merge commit (REQUIRED before Step 5):**
1. From the CI-proven PR head (NOT an unreviewed moving `gh` query — confirm `headRefOid` equals the exact SHA passed checks):
   ```powershell
   $RELEASE_HEAD_SHA = git -C .worktrees/release-vX.Y.Z rev-parse HEAD
   # Verify gh pr view <n> --json headRefOid --jq '.headRefOid' equals $RELEASE_HEAD_SHA and passed checks
   $RELEASE_HEAD_TREE = git -C .worktrees/release-vX.Y.Z rev-parse "${RELEASE_HEAD_SHA}^{tree}"
   ```
2. After squash-merge completes, record `RELEASE_MERGE_SHA`:
   ```powershell
   $RELEASE_MERGE_SHA = gh pr view <n> --json mergeCommit --jq '.mergeCommit.oid'
   ```
   Refuse and STOP if `RELEASE_HEAD_TREE` or `RELEASE_MERGE_SHA` is missing or empty.

**Worktree teardown discipline (Windows).** If this release cut runs from a worktree, and the release workspace was loaded into the Roslyn MCP server during the cut, call `workspace_close(workspaceId: <id>, drainProcesses: true)` BEFORE any `git worktree remove` call. The `drainProcesses: true` flag runs `dotnet build-server shutdown` after session disposal, releasing `VBCSCompiler.exe` / `MSBuild.exe` file-system locks that would otherwise cause `Permission denied` on `git worktree remove`. Omit this step only if you are certain no MCP workspace was loaded from the worktree path.

If `/land` is unavailable or its contract has drifted, fall back to the manual sequence: commit and push from `.worktrees/release-vX.Y.Z`, open the PR, wait for checks on `RELEASE_HEAD_SHA`, record `RELEASE_HEAD_TREE`, then run the single `gh pr merge` call from the primary repo root `$(git rev-parse --git-common-dir)/..` (preserving `ai_docs/workflow.md`'s worktree merge discipline so `--delete-branch` never collides with `main` checked out in primary):

```
# Inside .worktrees/release-vX.Y.Z (already on branch release/vX.Y.Z):
# /bump already produced exactly the change set to commit: the 7 version files
# (incl. .claude-plugin/mcp.json and .claude-plugin/server.json) modified + the consumed changelog.d/*.md
# fragment deletions. The worktree was clean before the cut (refusal gate), so
# `git add -A` stages precisely those paths — no hand-maintained list to drift.
git -C .worktrees/release-vX.Y.Z add -A
git -C .worktrees/release-vX.Y.Z commit -m "release: vX.Y.Z"
$RELEASE_HEAD_SHA = git -C .worktrees/release-vX.Y.Z rev-parse HEAD
$RELEASE_HEAD_TREE = git -C .worktrees/release-vX.Y.Z rev-parse "${RELEASE_HEAD_SHA}^{tree}"
git -C .worktrees/release-vX.Y.Z push -u origin release/vX.Y.Z
gh pr create --title "release: vX.Y.Z" --body "Version bump to X.Y.Z. See CHANGELOG.md for details."
# Wait for required checks on exact PR head $RELEASE_HEAD_SHA, then run the single merge call from primary:
cd "$(git -C .worktrees/release-vX.Y.Z rev-parse --git-common-dir)/.." && gh pr merge <n> --squash --match-head-commit "$RELEASE_HEAD_SHA" --delete-branch
$RELEASE_MERGE_SHA = gh pr view <n> --json mergeCommit --jq '.mergeCommit.oid'
```

### Step 5: Tag

Run inside `.worktrees/release-vX.Y.Z` (or recreate a clean worktree from `origin/main` if `/land` already pruned `.worktrees/release-vX.Y.Z`) — never rely on implicit `HEAD` or tag in the shared primary checkout:

1. **Fetch `origin` and assert all pre-tag refusals (STOP on any failure):**
   ```powershell
   git -C .worktrees/release-vX.Y.Z fetch origin
   ```
   - **Missing provenance refusal:** if `RELEASE_MERGE_SHA` or `RELEASE_HEAD_TREE` is empty, STOP and refuse. (On resume, recover `RELEASE_MERGE_SHA` and the CI-proven PR head's `RELEASE_HEAD_TREE` from the merged release PR via `gh pr view`.)
   - **Ancestry refusal:** verify `RELEASE_MERGE_SHA` is reachable on `origin/main`:
     ```powershell
     git -C .worktrees/release-vX.Y.Z merge-base --is-ancestor $RELEASE_MERGE_SHA origin/main
     ```
     If non-zero exit code: STOP and refuse (`"Refusing: RELEASE_MERGE_SHA is not an ancestor of origin/main."`).
   - **Tree-equality refusal:** verify the merge commit's tree equals the CI-proven PR head tree:
     ```powershell
     $actualTree = git -C .worktrees/release-vX.Y.Z rev-parse "${RELEASE_MERGE_SHA}^{tree}"
     ```
     If `$actualTree -ne $RELEASE_HEAD_TREE`: STOP and refuse (`"Refusing: merge commit tree $actualTree differs from verified PR head tree $RELEASE_HEAD_TREE."`).
   - **Existing-tag idempotency check:** inspect `git -C .worktrees/release-vX.Y.Z ls-remote --tags origin "refs/tags/vX.Y.Z^{}"` (and local `git rev-parse --verify "refs/tags/vX.Y.Z^{commit}"`). If already present on `origin` and peeling to `$RELEASE_MERGE_SHA`, skip creation/push; if peeling to any different SHA, STOP and refuse (do NOT force-push a tag).

2. **Create and push the tag anchored explicitly to `$RELEASE_MERGE_SHA` (never implicit `HEAD`):**
   ```powershell
   git -C .worktrees/release-vX.Y.Z tag -a "vX.Y.Z" $RELEASE_MERGE_SHA -m "Release X.Y.Z"
   git -C .worktrees/release-vX.Y.Z push origin "vX.Y.Z"
   ```

3. **Post-push remote peel refusal:** verify the tag pushed to `origin` peels to exact `$RELEASE_MERGE_SHA`:
   ```powershell
   $remotePeeled = (git -C .worktrees/release-vX.Y.Z ls-remote --tags origin "refs/tags/vX.Y.Z^{}").Split("`t")[0]
   ```
   If `[string]::IsNullOrWhiteSpace($remotePeeled)` or `$remotePeeled -ne $RELEASE_MERGE_SHA`: STOP and refuse (`"Refusing: remote tag refs/tags/vX.Y.Z^{} peeled to '$remotePeeled', expected '$RELEASE_MERGE_SHA'."`).

4. If `.worktrees/release-vX.Y.Z` still exists and is no longer needed, remove it cleanly (closing any Roslyn MCP workspace on it first with `workspace_close(..., drainProcesses: true)`).

### Step 6: Reinstall (delegate to the maintainer-local `/update`, NOT the shipped `/roslyn-mcp:update`)

`release-cut` runs from inside the checkout, where `.claude/skills/update/SKILL.md` refreshes the plugin cache agent-executably via `eng/update-claude-plugin.ps1`. The plugin-namespaced shipped form can only instruct the user to run client-side `/plugin` commands. **Do not invoke the namespaced form here.**

**Both layers are refreshed here. Neither is optional** — see the two-layer table at the top of this skill for why.

**6a — Layer 2 (plugin).** Invoke the bare-name form: `Skill: update` (or `/update` interactively). It refreshes the marketplace clone and plugin cache, including the exact `Darylmcd.RoslynMcp@X.Y.Z` launch pin. Inspect the cache and confirm only the new-version directory remains.

**6b — Layer 1 (global tool).** After NuGet publication and indexing complete:

```
just tool-update
```

That resolves `Darylmcd.RoslynMcp` from NuGet.org, so it can only run once the `v X.Y.Z` tag's publish workflow has finished and the package is resolvable. A `dotnet tool update` that reports the old version means indexing has not caught up — wait and retry rather than moving on.

Two failure modes to expect here, both covered in `/update` Step 3: NuGet indexing lag, and a Windows file lock when a Layer 1 process is running (`Access to the path '...\.store\darylmcd.roslynmcp\<old>' is denied`). For the lock, identify the holder by image path under `~/.dotnet/tools/` — never by the `roslynmcp.exe` image name alone, since the plugin's `dnx`-launched Layer 2 server shares that name.

**Identify the lock holder by parentage, not by assumption.** Enumerate the holders and read each one's parent process before deciding anything:

```powershell
Get-CimInstance Win32_Process -Filter "Name='roslynmcp.exe'" |
  Select-Object ProcessId, ExecutablePath, ParentProcessId
```

The holder is whichever agent launched `roslynmcp` from the Layer 1 shim, and that is **not** necessarily this session. Two observed cases:

| Parent | What it means | Resolution |
|---|---|---|
| Claude Code | This session's server came from the shim, not the `dnx` pin (`server_info`'s `stdioPid` matches). Observed on the v4.1.2 cut. | Restart Claude Code (Step 7 asks for that anyway), or stop that PID mid-flow and accept losing Roslyn MCP tools for the rest of the run — nothing after 6b needs them. |
| `codex.exe` (or any other agent) | Another tool holds the store. Observed on the v4.2.0 cut: 3 holders, all parented to one `codex.exe`. | Restarting Claude Code releases **nothing** — its server runs from the Layer 2 `dnx` pin, a different image path that never touches the tool store. Ask the operator before stopping another agent's processes; they respawn on that agent's next use. |

Never assume the Claude Code case. When the parent is another agent, restarting Claude Code is a no-op that wastes a cycle and leaves Layer 1 stale.

**Respawn is a race.** An agent whose server you stop may relaunch it within seconds. Stop the holders and run `dotnet tool update` in a single scripted pass rather than as separate calls, or the update finds a fresh holder and fails again.

`eng/stop-owned-tool-store-process.ps1` is the sanctioned stop: it verifies image name, tool-store image path, and start time (PID-reuse guard), stops exactly one attributable PID, and fails closed naming any holder it cannot attribute. Dot-source it to stop several in one pass. Never stop a PID you have not matched to the tool-store image path, and never use an image-wide `taskkill`.

**6c — Prove both layers.** This is the step that closes Step 6:

```
pwsh -NoProfile -File eng/verify-install-layers.ps1
```

It reads Layer 1 from `dotnet tool list --global` and Layer 2 from the plugin cache (plus the cached `plugin.json`), and fails naming whichever layer is stale. Do not report the release as refreshed until it exits 0.

**6d — Server canary.** Run the pinned `dnx` command from `.claude-plugin/mcp.json` and confirm the startup surface reports the new version.

If the cache check, the layer verifier, or the pinned-package canary fails, STOP and report it; NuGet indexing may require a retry after a short delay.

### Step 7: Report

Display a summary:

```
Release vX.Y.Z cut complete.

Step 1 Preflight   ok (clean worktree .worktrees/release-vX.Y.Z at origin/main)
Step 2 Bump        ok (7 files -> X.Y.Z)
Step 3 Verify      ok (N tests, artifacts/verify-release.log)
Step 4 Ship        ok (PR #<n>, merged at <time>, RELEASE_MERGE_SHA=<sha>, RELEASE_HEAD_TREE=<tree>)
Step 5 Tag         ok (vX.Y.Z -> RELEASE_MERGE_SHA on origin)
Step 6 Refresh     ok (Layer 1 global tool + Layer 2 plugin cache both X.Y.Z; verify-install-layers exit 0; pinned dnx server reports X.Y.Z)

Reminder: restart Claude Code to load the updated server pin, skills, and hooks.
Next: monitor the publish-nuget workflow triggered by the vX.Y.Z tag (if configured).
```

If any step is in a skipped state (re-run from mid-flow failure), annotate it `skipped (already done)` instead of `ok`.

## Example invocation

**Input:** `/release-cut patch`

**What you see:**

```
Current: X.Y.Z
New:     X.Y.(Z+1) (patch)
Plan:    Bump -> Verify -> Ship -> Tag -> Reinstall

Step 1 Preflight... ok (clean worktree .worktrees/release-vX.Y.Z at origin/main)
Step 2 Bump      ... ok (Directory.Build.props, plugin.json, marketplace.json, manifest.json, mcp.json, server.json, CHANGELOG.md -> X.Y.(Z+1))
                   [CHANGELOG.md ## [X.Y.(Z+1)] - YYYY-MM-DD header inserted. Review section content.]
Step 3 Verify    ... ok (N tests pass, artifacts/verify-release.log written)
Step 4 Ship      ... ok (PR #<n> opened, checks green, squash-merged; RELEASE_MERGE_SHA & RELEASE_HEAD_TREE recorded)
Step 5 Tag       ... ok (vX.Y.(Z+1) anchored to RELEASE_MERGE_SHA and pushed to origin)
Step 6 Refresh   ... ok (Layer 2 cache shows only X.Y.(Z+1); Layer 1 global tool X.Y.(Z+1); verify-install-layers exit 0; pinned dnx server X.Y.(Z+1))

Release vX.Y.(Z+1) cut complete.
Reminder: restart Claude Code to load the refreshed pinned server, skills, and hooks.
```

## Non-goals

- **Do NOT edit `ai_docs/backlog.md`** — backlog closures belong in the PR that ships the underlying change, not the release-cut PR.
- **Do NOT publish to NuGet directly** — the `v*` tag push triggers the `publish-nuget` workflow (or manual `eng/publish-nuget.ps1`). This skill stops after the tag.
- **Do NOT re-run `/bump` after Ship** — the bump is part of the release PR; re-running would create a second commit with a redundant version edit.
- **Do NOT merge your own PR in the Ship step if the primary repo root is a worktree** — `gh pr merge` fails inside a worktree (the branch is already used by the worktree). Run ship-related merges from `$(git rev-parse --git-common-dir)/..` (see `ai_docs/workflow.md` Worktree + gh pr merge discipline).

## Distinct from related skills

- **`/bump`**: version-file edits only. Does not verify, ship, tag, or reinstall. Invoked as Step 2 of this skill.
- **`/publish-preflight`**: checklist of validations (version drift, AI docs, build/test, CHANGELOG, security versions). Overlaps Step 3 but does NOT advance past verify. Run `/publish-preflight` ad-hoc to gate readiness; `/release-cut` assumes it has already passed (or runs the superset via `verify-release.ps1`).
- **`/land`**: commit + push + PR + squash-merge. No version bump, no tag, no reinstall. Invoked as Step 4 of this skill.
- **`/update` (maintainer-local override at `.claude/skills/update/`)**: agent-executable Layer 2 plugin-cache refresh via `pwsh eng/update-claude-plugin.ps1`, plus the required Layer 1 global-tool update. **This is what Step 6 invokes.**
- **`/roslyn-mcp:update` (shipped, plugin-namespaced)**: documents the consumer-side `/plugin marketplace update` + `/plugin install` flow and optional global-tool path.
