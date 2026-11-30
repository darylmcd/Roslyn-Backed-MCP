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

Steps 1 through 5 run inside a dedicated release worktree `$WORKTREE = Join-Path $REPO_ROOT ".worktrees/release-v$V"` cut from fresh `origin/main` (where `$REPO_ROOT = Split-Path -Parent (git rev-parse --path-format=absolute --git-common-dir)`) — never in the shared primary checkout, and without requiring branch `main` to be checked out in `$WORKTREE`. Resolve one unambiguous `$V` via the Step 1 resume checkpoint first, then create or open `$WORKTREE` and refuse — do NOT produce a partial release — if any of the following hold:

- **Multiple or conflicting release candidates** exist across open `release/v*` PRs, existing `.worktrees/release-v*` worktrees, merged-but-incomplete `$originVersion` releases, or `$ARGUMENTS`. Message: "Refusing: ambiguous or conflicting release candidates (<details>). Clean up stale release PRs/worktrees before cutting."
- **Worktree has disallowed dirty state or untracked residue**:
  - On a **fresh cut** (pre-bump) or **resumed post-commit / post-merge** tree (`HEAD` already points to a bumped commit or merged PR): `git -C $WORKTREE status --porcelain` MUST be completely empty (and on a fresh cut, `git -C $WORKTREE rev-parse HEAD` MUST equal `git -C $WORKTREE rev-parse origin/main`). Message: "Refusing: release worktree must be clean (and at origin/main on a fresh cut)."
  - On a **resumed pre-commit bumped tree** (Step 2 `/bump` ran, Step 4 commit has not): EVERY non-empty line in `git -C $WORKTREE status --porcelain` MUST be tracked (`??` untracked entries are always refused) and MUST belong exclusively to the allowed `/bump` change set (`Directory.Build.props`, `.claude-plugin/plugin.json`, `.claude-plugin/marketplace.json`, `manifest.json`, `.claude-plugin/mcp.json`, `.claude-plugin/server.json`, `CHANGELOG.md`, or deletions under `changelog.d/*.md`; note `artifacts/` is `.gitignore`d). Any other modified/deleted/untracked entry -> STOP and refuse: "Refusing: unrelated or untracked files in release worktree (<paths>)."
- **No base proof** (`CI_POLICY.md` § Release Evidence, C1): `eng/verify-release-evidence.ps1 -Check BaseRun -BaseSha $RELEASE_BASE_SHA` still refuses after the Step 1 dispatch-and-wait. Message: "Refusing: no green verify-release-base run proves base <sha>." Publish refuses a release whose base is unproven, so never tag one.
- `pwsh -NoProfile -File eng/verify-surface-snapshot-freshness.ps1` (run inside `$WORKTREE`) exits non-zero. Message: "Refusing: the .ai-doc-audit.md Live Surface snapshot has drifted from the live surface. Run /surface-audit, refresh the table, and re-date the heading first." The script prints the per-row delta; re-measure rather than hand-editing the numbers to green.

All refusal checks run BEFORE Step 2. Emit the refusal and stop — do not proceed to any delegated skill.

## Checkpoints

Each step records its result (stdout + exit code + derived values: `$REPO_ROOT`, `$WORKTREE`, `$V`, `$RELEASE_BASE_SHA`, `$RELEASE_HEAD_SHA`, `$RELEASE_HEAD_TREE`, and `$RELEASE_MERGE_SHA`) so a re-invocation detects completed work and resumes safely even after Step 4 advances `origin/main`. Resolve existing checkpoints **before** computing a new bump from latest `origin/main`:

- **Step 1 Preflight** — resolve `$REPO_ROOT` (`Split-Path -Parent (git rev-parse --path-format=absolute --git-common-dir)`), run `git -C $REPO_ROOT fetch --no-tags origin main`, and gather **all** incomplete release candidates before bumping:
  1. Open PRs matching `^release/v(\d+\.\d+\.\d+)$` (`gh pr list --state open --search "head:release/v" --json number,headRefName,headRefOid --limit 20`);
  2. Existing worktrees under `.worktrees/release-v*` (`git -C $REPO_ROOT worktree list --porcelain`);
  3. Read `$originVersion` from `origin/main:Directory.Build.props` (`git -C $REPO_ROOT show origin/main:Directory.Build.props`): if a merged PR exists for `release/v$originVersion` (`gh pr list --state merged --head "release/v$originVersion" --json number,headRefName,headRefOid,mergeCommit --limit 1`), check both the single `git -C $REPO_ROOT ls-remote --tags origin "refs/tags/v$originVersion" "refs/tags/v${originVersion}^{}"` probe (checking `$LASTEXITCODE -eq 0` — refuse on remote error!) AND local `refs/tags/v$originVersion^{commit}` + `eng/verify-install-layers.ps1`. If either tag completion or Step 6 install refresh is unfinished, include `$originVersion` as an incomplete candidate.
  Deduplicate candidate versions: if more than one distinct version exists -> **STOP and refuse**. If exactly one candidate `$candidateV` exists -> check it does not conflict with `$ARGUMENTS` (when `$candidateV -ne $originVersion`, `$candidateV` must equal `$ARGUMENTS` applied to `$originVersion`), then lock `$V = $candidateV` instead of bumping a second time.
  Only when **zero** incomplete candidates exist does Step 1 compute `$V` by bumping `$originVersion` and create `$WORKTREE` from `origin/main`. Always run the Step 1 worktree cleanliness / allowlist verification on `$WORKTREE` before advancing.
  Recover `$RELEASE_BASE_SHA` on resume: `${RELEASE_MERGE_SHA}^` once merged, else `git -C $WORKTREE merge-base HEAD origin/main`. The base proof is re-checked on every run; it is never skipped from a checkpoint.
- **Step 2 Bump** — inside `$WORKTREE`, read `Directory.Build.props`; if `<Version>` already equals `$V` AND `CHANGELOG.md` has a `## [$V] - YYYY-MM-DD` header AND `eng/verify-version-drift.ps1` passes, skip.
- **Step 3 Verify** — no skip: the release-tree gates are seconds long, so re-run them inside `$WORKTREE`.
- **Step 4 Ship** — `gh pr list --state merged --head "release/v$V" --limit 1`; if a merged PR exists, recover `$RELEASE_HEAD_SHA` (`gh pr view $prNumber --json headRefOid --jq '.headRefOid'`), `$RELEASE_MERGE_SHA` (`gh pr view $prNumber --json mergeCommit --jq '.mergeCommit.oid'`), and `$RELEASE_HEAD_TREE` (`git -C $WORKTREE rev-parse "${RELEASE_HEAD_SHA}^{tree}"`), verify `$WORKTREE` is completely clean, then skip.
- **Step 5 Tag** — run `git -C $WORKTREE fetch --no-tags origin main` (never implicit tag auto-fetch!), inspect local `git -C $WORKTREE rev-parse --verify --quiet "refs/tags/v${V}^{commit}"` and ONE pinned remote query `git -C $WORKTREE ls-remote --tags origin "refs/tags/v$V" "refs/tags/v${V}^{}"` (failing closed if `$LASTEXITCODE -ne 0`). Skip ONLY when BOTH exist AND BOTH peel to `$RELEASE_MERGE_SHA`. Handle **local-only** (interrupted push: skip `git tag -a` and resume push + remote peel check) and **remote-only** (fetch remote tag locally without pushing again). Before creating or pushing any tag, `eng/verify-release-evidence.ps1 -Check Publication -ReleaseSha $RELEASE_MERGE_SHA` must pass, every run. On **drift** (either local or remote exists for `v$V` and peels to any different commit or is non-annotated) or failed `ls-remote`, STOP and refuse — never skip on a mismatched tag, treat a query error as missing, or force-push a tag.
- **Step 6 Reinstall** — run `pwsh -NoProfile -File eng/verify-install-layers.ps1`; exit 0 means both layers already track `$V`, so skip. A non-zero exit names the stale layer — re-run only that layer's refresh (6a for Layer 2, 6b for Layer 1), then re-verify.

The probes are best-effort; when uncertain, re-run the step. Re-running `/bump` on an already-bumped repo is a no-op when all 7 files agree (verify-version-drift.ps1 short-circuits).

## Workflow

Use one consistent shell (`pwsh`) and keep `$REPO_ROOT` + `$WORKTREE` explicit on every command (or enter `$WORKTREE` with `Push-Location $WORKTREE` without nesting `.worktrees/...` beneath it).

### Step 1: Preflight

First validate `$ARGUMENTS`, compute `$REPO_ROOT`, and fetch `origin/main` without auto-fetching tags:

```powershell
$REPO_ROOT = (Split-Path -Parent (git rev-parse --path-format=absolute --git-common-dir)).Trim()
git -C $REPO_ROOT fetch --no-tags origin main
if ($LASTEXITCODE -ne 0) { throw "Refusing: failed to fetch origin/main." }
```

Resolve one unambiguous `$V` via the Step 1 resume check before computing a new bump:

```powershell
$AllowedBumpPaths = @(
    'Directory.Build.props',
    '.claude-plugin/plugin.json',
    '.claude-plugin/marketplace.json',
    'manifest.json',
    '.claude-plugin/mcp.json',
    '.claude-plugin/server.json',
    'CHANGELOG.md'
)

function Test-AllowedBumpWorktreeState {
    param([string] $Worktree, [string] $Version, [bool] $RequireClean)
    $porcelain = @(git -C $Worktree status --porcelain --no-renames | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($LASTEXITCODE -ne 0) { throw "Refusing: git status failed in $Worktree." }
    if ($RequireClean) {
        if ($porcelain.Count -gt 0) {
            throw "Refusing: release worktree must be clean (found: $($porcelain -join '; '))."
        }
        return @()
    }
    if ($porcelain.Count -eq 0) { return @() }

    # Pre-commit resumed dirty tree: only exact /bump version files and deletions of tracked changelog.d/*.md are allowed.
    $stagedPaths = @()
    foreach ($line in $porcelain) {
        $xy = $line.Substring(0, 2)
        $path = $line.Substring(3).Trim().Trim('"')
        if ($xy -eq '??') {
            throw "Refusing: untracked file '$path' is forbidden in release worktree."
        }
        $isDeletedFragment = ($xy -match 'D') -and ($path -match '^changelog\.d/[^/]+\.md$')
        $isAllowedVersionFile = $AllowedBumpPaths -contains $path
        if (-not $isAllowedVersionFile -and -not $isDeletedFragment) {
            throw "Refusing: unrelated dirty path '$path' ($xy) in release worktree."
        }
        $stagedPaths += $path
    }
    return $stagedPaths
}
```

1. Enumerate open `release/v*` PRs (`gh pr list --state open --search "head:release/v" ...`), existing `.worktrees/release-v*` worktrees (`git -C $REPO_ROOT worktree list --porcelain`), and merged-but-incomplete `$originVersion` releases (probing `git -C $REPO_ROOT ls-remote --tags origin "refs/tags/v$originVersion" "refs/tags/v${originVersion}^{}"` and failing immediately if `$LASTEXITCODE -ne 0`).
   - If more than one candidate version exists -> **STOP and refuse** (ambiguous release candidates).
   - If one candidate `$V` exists -> confirm `$ARGUMENTS` does not contradict `$V` against `$originVersion`, reuse (or recreate detached at `origin/main` if post-merge pruned) `$WORKTREE = Join-Path $REPO_ROOT ".worktrees/release-v$V"`, and enforce `Test-AllowedBumpWorktreeState`: require clean (`$RequireClean = $true`) if the PR is already merged or `HEAD` already commits `$V`, otherwise allow only the verified `/bump` allowlist (`$RequireClean = $false`).
2. Otherwise (`0` incomplete candidates) compute `$V` from `origin/main:Directory.Build.props` (`git -C $REPO_ROOT show origin/main:Directory.Build.props` -> extract `<Version>`):
   - `patch`: increment patch (X.Y.Z -> X.Y.(Z+1))
   - `minor`: increment minor, reset patch (X.Y.Z -> X.(Y+1).0)
   - `major`: increment major, reset minor and patch (X.Y.Z -> (X+1).0.0)
   and create the dedicated worktree from fresh `origin/main` (never touch the primary checkout):

```powershell
$WORKTREE = Join-Path $REPO_ROOT ".worktrees/release-v$V"
git -C $REPO_ROOT worktree add -b "release/v$V" $WORKTREE origin/main
Test-AllowedBumpWorktreeState -Worktree $WORKTREE -Version $V -RequireClean $true | Out-Null
$wtHead = (git -C $WORKTREE rev-parse HEAD).Trim()
$orgMain = (git -C $WORKTREE rev-parse origin/main).Trim()
if ($wtHead -ne $orgMain) { throw "Refusing: release worktree HEAD ($wtHead) != origin/main ($orgMain)." }
```

Check the snapshot gate inside `$WORKTREE`:

```powershell
Push-Location $WORKTREE
try {
    pwsh -NoProfile -File eng/verify-surface-snapshot-freshness.ps1
}
finally {
    Pop-Location
}
```

Prove the base (C1, `CI_POLICY.md` § Release Evidence). The release PR must squash onto exactly this commit, and publish re-checks the same proof:

```powershell
$REPO = (gh repo view --json nameWithOwner --jq '.nameWithOwner').Trim()
$RELEASE_BASE_SHA = (git -C $WORKTREE merge-base HEAD origin/main).Trim()
$baseProof = { pwsh -NoProfile -File (Join-Path $WORKTREE 'eng/verify-release-evidence.ps1') -Check BaseRun -Repository $REPO -BaseSha $RELEASE_BASE_SHA -RepoRoot $WORKTREE }
& $baseProof
if ($LASTEXITCODE -ne 0) {
    # Dispatch runs on main's current head; it proves this base only while main has not moved.
    if ((git -C $REPO_ROOT rev-parse origin/main).Trim() -ne $RELEASE_BASE_SHA) {
        throw "Refusing: origin/main moved past release base $RELEASE_BASE_SHA; re-cut from fresh origin/main."
    }
    gh workflow run verify-release-base.yml --repo $REPO --ref main
    if ($LASTEXITCODE -ne 0) { throw "Refusing: could not dispatch verify-release-base." }
    # Find the run for exactly this SHA (list again until it appears), then block on it (~80 min unsharded).
    $runId = (gh run list --repo $REPO --workflow verify-release-base.yml --commit $RELEASE_BASE_SHA --event workflow_dispatch --limit 1 --json databaseId --jq '.[0].databaseId').Trim()
    gh run watch $runId --repo $REPO --exit-status
    & $baseProof
    if ($LASTEXITCODE -ne 0) { throw "Refusing: no green verify-release-base run proves base $RELEASE_BASE_SHA." }
}
```

The daily schedule usually proves `main` already, so the dispatch is the exception. A run that is red is a product failure on `main`: fix it there, never cut a release over it.

The revision comparisons and snapshot gate run **after** `git -C $REPO_ROOT fetch --no-tags origin main` against `$WORKTREE`; never use a pre-fetch remote-tracking ref or the shared primary checkout as the preflight basis.

The snapshot gate is the only non-git preflight check. It compares the `.ai-doc-audit.md` Live Surface table against the README live-surface paragraph (CI-guarded by `ReadmeSurfaceCountTests` against `ServerSurfaceCatalog`) and the shipped `skills/` directory, so it needs no Roslyn workspace load. It exists because that snapshot drifted across twelve tagged releases while its backlog row sat unpicked at Low — a prose reminder did not hold.

If any refusal condition fires, emit the refusal and STOP.

Display current -> new (`$V`) and the planned flow (Bump, Verify, Ship, Tag, Reinstall). No confirmation prompt — the user invoked the skill with an explicit bump type.

### Step 2: Bump (delegate to `/bump`)

Enter `$WORKTREE` (`Push-Location $WORKTREE`) and invoke the `/bump` skill with the same `$ARGUMENTS` value. That skill:
- Edits all 7 version files (`Directory.Build.props`, `.claude-plugin/plugin.json`, `.claude-plugin/marketplace.json`, `manifest.json`, `.claude-plugin/mcp.json`, `.claude-plugin/server.json`, `CHANGELOG.md`).
- Prepends a `## [X.Y.Z] - YYYY-MM-DD` header to `CHANGELOG.md`.
- Runs `eng/verify-version-drift.ps1` to confirm all 7 files agree.

After `/bump` returns, verify:
- `eng/verify-version-drift.ps1` exit 0.
- `git diff --name-only` shows the 7 version-file paths plus the consumed `changelog.d/*.md` fragment deletions.

If the CHANGELOG.md `## [Unreleased]` section had content, `/bump` moved it under the new version header. If the section was empty, remind the user: "CHANGELOG.md section is empty — fill in before Ship, or stop and explicitly revert the reviewed version-file edits." Pause for the user to review/edit before Step 3. Never discard a working tree with `git reset --hard`.

### Step 3: Verify

The suite does not re-run here. `CI_POLICY.md` § Release Evidence splits the proof: the base run (Step 1, C1) covers the tests, the release PR's `validate` covers the reviewed tree (C4), and this step checks what only the bumped release tree can show. Run from `$WORKTREE` (`Push-Location $WORKTREE` .. `Pop-Location` so `pwsh -NoProfile -File eng/...` resolves inside `$WORKTREE`):

```powershell
pwsh -NoProfile -File eng/verify-version-drift.ps1
if ($LASTEXITCODE -ne 0) { throw "Refusing: version files disagree." }
pwsh -NoProfile -File eng/verify-breaking-version-bump.ps1 -RequireConsumedFragments
if ($LASTEXITCODE -ne 0) { throw "Refusing: pending fragments, or a consumed breaking section without a major bump." }
pwsh -NoProfile -File eng/verify-ai-docs.ps1
if ($LASTEXITCODE -ne 0) { throw "Refusing: AI docs gate failed." }
```

| Gate | Why |
|---|---|
| `verify-version-drift.ps1` | All 7 version files name `$V` |
| `verify-breaking-version-bump.ps1 -RequireConsumedFragments` | C3: pending fragments and the breaking-to-major rule can only be judged on the release tree, never on the base |
| `verify-ai-docs.ps1` | Shipped-skill generality and link check |

The exact release-only diff (C2) needs the release commit, so Step 4 checks it before pushing. Publish repeats C2-C4 independently, so a skipped local gate cannot reach NuGet.

**Optional diagnosis only.** The full local publish shape still exists for chasing a failure; it is not a release gate. Run the environment precheck first (`pwsh -NoProfile -File eng/verify-release-environment.ps1`; exit `2` is an environment refusal: close owning build/test sessions, run `dotnet build-server shutdown`, terminate only processes whose ownership you verified, never image-wide `taskkill`/`killall`), then:

```
pwsh -NoProfile -File eng/verify-release.ps1 -Configuration Release -NoCoverage -RequireConsumedFragments
```

Keep `-NoCoverage`: the bare form is the informational coverage path and trips the Coverlet .NET 10 teardown crash (`coverlet-net10-session-end-crash-upgrade`), a false red after every test passed.

Reference invocations (keep this table in sync with the workflows):

| Gate | Invocation |
|---|---|
| PR merge gate (`ci.yml`) | `-Configuration Release -NoCoverage -ExcludeNetworkTests` |
| Release base proof (`verify-release-base.yml`) | `-Configuration Release -NoCoverage` |
| Publish gate (`publish-nuget.yml`) | `-Configuration Release -NoCoverage -RequireConsumedFragments -ReleaseEvidencePath <record>` (proof mode: every non-test gate, no suite) |
| dispatch / schedule (informational only) | `-Configuration Release` |

### Step 4: Ship (delegate to `/land`)

Run `/land` from `$WORKTREE` (`Push-Location $WORKTREE` .. `Pop-Location`; never run `git -C .worktrees/...` inside `$WORKTREE`). Verify `Test-AllowedBumpWorktreeState -Worktree $WORKTREE -Version $V -RequireClean $false` before calling `/land` and pass ONLY those verified `--path` entries (never sweep unrelated dirty/untracked files with `-A`).

**Contract assumed from `/land` (user-global skill at `~/.claude/skills/land/SKILL.md`, not version-pinned to this repo):**
- Uses the release branch `release/v$V` (created in Step 1 for `$WORKTREE`).
- Commits ONLY the verified `/bump` change set (the 7 version-file edits plus the consumed `changelog.d/*.md` fragment deletions, staged via explicit `--path` args — never `git add -A`) with message `release: v$V` (exact casing per precedent).
- Pushes the branch with `-u origin`.
- Opens a PR with title `release: v$V`.
- Waits for checks to go green on the exact PR head `RELEASE_HEAD_SHA`.
- Squash-merges with `--match-head-commit` against that exact CI-proven `RELEASE_HEAD_SHA`.
- Deletes the remote branch and cleans up the release worktree/branch cleanly (close any loaded Roslyn MCP workspace first per Windows teardown discipline below).

**Two evidence gates sit between the release commit and the merge**, so run `/land --open-only` (commit, push, open PR, wait for green), then the gates, then `/land --land=<pr>`:

```powershell
$RELEASE_HEAD_SHA = (git -C $WORKTREE rev-parse HEAD).Trim()
# C2: the release commit differs from the proven base only by version fields, CHANGELOG additions and consumed fragments.
pwsh -NoProfile -File (Join-Path $WORKTREE 'eng/verify-release-evidence.ps1') -Check ReleaseDiff -BaseSha $RELEASE_BASE_SHA -ReleaseSha $RELEASE_HEAD_SHA -RepoRoot $WORKTREE
if ($LASTEXITCODE -ne 0) { throw "Refusing: release diff is not release-only." }
# The squash commit's parent must be the proven base; a merge after main moved would publish an unproven base.
git -C $REPO_ROOT fetch --no-tags origin main
if ($LASTEXITCODE -ne 0) { throw "Refusing: failed to fetch origin/main." }
if ((git -C $REPO_ROOT rev-parse origin/main).Trim() -ne $RELEASE_BASE_SHA) {
    throw "Refusing: origin/main moved past release base $RELEASE_BASE_SHA; close this PR and re-cut."
}
```

**Record exact PR head tree and merge commit (REQUIRED before Step 5):**
1. From the CI-proven PR head (NOT an unreviewed moving `gh` query — confirm `headRefOid` equals the exact SHA passed checks):
   ```powershell
   $RELEASE_HEAD_SHA = (git -C $WORKTREE rev-parse HEAD).Trim()
   $prHead = (gh pr view $prNumber --json headRefOid --jq '.headRefOid').Trim()
   if ($prHead -ne $RELEASE_HEAD_SHA) { throw "PR head $prHead does not match verified local SHA $RELEASE_HEAD_SHA." }
   $RELEASE_HEAD_TREE = (git -C $WORKTREE rev-parse "${RELEASE_HEAD_SHA}^{tree}").Trim()
   ```
2. After squash-merge completes, record `RELEASE_MERGE_SHA`:
   ```powershell
   $RELEASE_MERGE_SHA = (gh pr view $prNumber --json mergeCommit --jq '.mergeCommit.oid').Trim()
   if ([string]::IsNullOrWhiteSpace($RELEASE_HEAD_TREE) -or [string]::IsNullOrWhiteSpace($RELEASE_MERGE_SHA)) {
       throw "Refusing: missing RELEASE_HEAD_TREE or RELEASE_MERGE_SHA."
   }
   ```

**Worktree teardown discipline (Windows).** If this release cut runs from a worktree, and the release workspace was loaded into the Roslyn MCP server during the cut, call `workspace_close(workspaceId: <id>, drainProcesses: true)` BEFORE any `git worktree remove` call. The `drainProcesses: true` flag runs `dotnet build-server shutdown` after session disposal, releasing `VBCSCompiler.exe` / `MSBuild.exe` file-system locks that would otherwise cause `Permission denied` on `git worktree remove`. Omit this step only if you are certain no MCP workspace was loaded from the worktree path.

If `/land` is unavailable or its contract has drifted, fall back to the manual sequence (pure PowerShell using `$WORKTREE` and running the single `gh pr merge` call from `$REPO_ROOT` per `ai_docs/workflow.md` Worktree + `gh pr merge` discipline):

```powershell
# Re-verify that every dirty path belongs exclusively to `/bump` and refuse any untracked or unrelated path.
$explicitBumpPaths = Test-AllowedBumpWorktreeState -Worktree $WORKTREE -Version $V -RequireClean $false
if ($explicitBumpPaths.Count -eq 0) {
    # Resumed after Step 2 was already committed on release/v$V: verify HEAD already contains the bump commit.
    $headProps = git -C $WORKTREE show "HEAD:Directory.Build.props"
    if ($headProps -notmatch "<Version>\s*$([regex]::Escape($V))\s*</Version>") {
        throw "Refusing: no bump edits to commit and HEAD does not match v$V."
    }
} else {
    # Stage only the explicit allowlisted paths (git add -u handles modifications and changelog.d deletions safely).
    git -C $WORKTREE add -u -- @explicitBumpPaths
    if ($LASTEXITCODE -ne 0) { throw "Refusing: explicit staging failed." }
    git -C $WORKTREE commit -m "release: v$V"
    if ($LASTEXITCODE -ne 0) { throw "Refusing: release commit failed." }
}
$RELEASE_HEAD_SHA = (git -C $WORKTREE rev-parse HEAD).Trim()
$RELEASE_HEAD_TREE = (git -C $WORKTREE rev-parse "${RELEASE_HEAD_SHA}^{tree}").Trim()
pwsh -NoProfile -File (Join-Path $WORKTREE 'eng/verify-release-evidence.ps1') -Check ReleaseDiff -BaseSha $RELEASE_BASE_SHA -ReleaseSha $RELEASE_HEAD_SHA -RepoRoot $WORKTREE
if ($LASTEXITCODE -ne 0) { throw "Refusing: release diff is not release-only." }
git -C $WORKTREE push -u origin "release/v$V"
gh pr create --title "release: v$V" --body "Version bump to $V. See CHANGELOG.md for details."
# Wait for required checks on exact PR head $RELEASE_HEAD_SHA; the squash parent must still be the proven base.
git -C $REPO_ROOT fetch --no-tags origin main
if ((git -C $REPO_ROOT rev-parse origin/main).Trim() -ne $RELEASE_BASE_SHA) {
    throw "Refusing: origin/main moved past release base $RELEASE_BASE_SHA; close this PR and re-cut."
}
# Run the single merge call from $REPO_ROOT:
Push-Location $REPO_ROOT
try {
    gh pr merge $prNumber --squash --match-head-commit $RELEASE_HEAD_SHA --delete-branch
    if ($LASTEXITCODE -ne 0) { throw "gh pr merge failed." }
}
finally {
    Pop-Location
}
$RELEASE_MERGE_SHA = (gh pr view $prNumber --json mergeCommit --jq '.mergeCommit.oid').Trim()
if ([string]::IsNullOrWhiteSpace($RELEASE_MERGE_SHA)) { throw "Refusing: missing RELEASE_MERGE_SHA." }
```

### Step 5: Tag

Run in `$WORKTREE` via explicit `git -C $WORKTREE` from `$REPO_ROOT` (recreate a clean detached worktree at `origin/main` first if `/land` already pruned `$WORKTREE`) — never rely on implicit `HEAD` or tag in the shared primary checkout:

1. **Ensure `$WORKTREE` exists, fetch `origin/main` with `--no-tags`, and assert cleanliness + provenance/ancestry/tree refusals:**
   ```powershell
   git -C $REPO_ROOT fetch --no-tags origin main
   if ($LASTEXITCODE -ne 0) { throw "Refusing: failed to fetch origin/main." }
   if (-not (Test-Path $WORKTREE)) {
       git -C $REPO_ROOT worktree add --detach $WORKTREE origin/main
   }
   git -C $WORKTREE fetch --no-tags origin main
   if ($LASTEXITCODE -ne 0) { throw "Refusing: failed to fetch origin/main into worktree." }
   Test-AllowedBumpWorktreeState -Worktree $WORKTREE -Version $V -RequireClean $true | Out-Null
   if ([string]::IsNullOrWhiteSpace($RELEASE_MERGE_SHA) -or [string]::IsNullOrWhiteSpace($RELEASE_HEAD_TREE)) {
       throw "Refusing: RELEASE_MERGE_SHA and RELEASE_HEAD_TREE must be recorded from Step 4."
   }
   git -C $WORKTREE merge-base --is-ancestor $RELEASE_MERGE_SHA origin/main
   if ($LASTEXITCODE -ne 0) {
       throw "Refusing: RELEASE_MERGE_SHA ($RELEASE_MERGE_SHA) is not an ancestor of origin/main."
   }
   $actualTree = (git -C $WORKTREE rev-parse "${RELEASE_MERGE_SHA}^{tree}").Trim()
   if ($LASTEXITCODE -ne 0 -or $actualTree -ne $RELEASE_HEAD_TREE) {
       throw "Refusing: merge commit tree '$actualTree' differs from verified PR head tree '$RELEASE_HEAD_TREE'."
   }
   ```

   Then prove the whole publication contract on the merge commit with the same checker publish runs (`CI_POLICY.md` § Release Evidence: base proof, release-only diff, single parent = base, merged same-repo `release: v$V` PR whose head tree equals the merge tree, green full-route `validate` on that head). A tag the checker would refuse never gets created:
   ```powershell
   pwsh -NoProfile -File (Join-Path $WORKTREE 'eng/verify-release-evidence.ps1') -Check Publication -Repository $REPO -ReleaseSha $RELEASE_MERGE_SHA -RepoRoot $WORKTREE
   if ($LASTEXITCODE -ne 0) { throw "Refusing: release evidence for $RELEASE_MERGE_SHA is incomplete; publish would refuse this tag." }
   ```

2. **Handle all five tag resume/create states (neither, local-only, remote-only, both, drift) from ONE pinned `ls-remote` snapshot:**
   ```powershell
   $localExists = $false
   $localPeeled = ""
   $localObjectType = ""
   $null = git -C $WORKTREE rev-parse --verify --quiet "refs/tags/v$V"
   if ($LASTEXITCODE -eq 0) {
       $localExists = $true
       $localObjectType = (git -C $WORKTREE cat-file -t "refs/tags/v$V").Trim()
       $localPeeled = (git -C $WORKTREE rev-parse --verify --quiet "refs/tags/v${V}^{commit}").Trim()
   }

   # Single pinned remote query: a non-zero exit code is a hard error, never an absent tag.
   $lsRemoteLines = @(git -C $WORKTREE ls-remote --tags origin "refs/tags/v$V" "refs/tags/v${V}^{}")
   if ($LASTEXITCODE -ne 0) {
       throw "Refusing: remote tag query failed for refs/tags/v$V (exit $LASTEXITCODE)."
   }
   $rawRefSuffix = "`trefs/tags/v$V"
   $peeledRefSuffix = "`trefs/tags/v${V}^{}"
   $remoteRawLine = $lsRemoteLines | Where-Object { $_.EndsWith($rawRefSuffix, [System.StringComparison]::Ordinal) } | Select-Object -First 1
   $remotePeeledLine = $lsRemoteLines | Where-Object { $_.EndsWith($peeledRefSuffix, [System.StringComparison]::Ordinal) } | Select-Object -First 1
   $remoteExists = -not [string]::IsNullOrWhiteSpace($remoteRawLine)
   $remotePeeled = if ($remotePeeledLine) { ($remotePeeledLine -split "`t")[0].Trim() } else { "" }

   # Drift refusal: mismatch, or non-annotated local/remote tag
   if ($localExists -and ($localObjectType -ne 'tag' -or $localPeeled -ne $RELEASE_MERGE_SHA)) {
       throw "Refusing: local tag refs/tags/v$V (type=$localObjectType, peeled=$localPeeled) drifts from $RELEASE_MERGE_SHA."
   }
   if ($remoteExists -and ($remotePeeled -ne $RELEASE_MERGE_SHA)) {
       throw "Refusing: remote tag refs/tags/v$V peels to '$remotePeeled', expected '$RELEASE_MERGE_SHA'. Do not force-push a tag."
   }

   if ($localExists -and $remoteExists) {
       # Both exist and both peel to $RELEASE_MERGE_SHA: already complete.
   }
   elseif ($remoteExists) {
       # Remote-only (peels to $RELEASE_MERGE_SHA): fetch exact remote tag object locally without pushing.
       git -C $WORKTREE fetch --no-tags origin "refs/tags/v${V}:refs/tags/v$V"
       if ($LASTEXITCODE -ne 0) { throw "Failed to fetch verified remote tag v$V." }
   }
   elseif ($localExists) {
       # Local-only (interrupted push after explicit local tag): skip tag creation and push existing tag.
       git -C $WORKTREE push origin "refs/tags/v$V"
       if ($LASTEXITCODE -ne 0) { throw "Failed to push existing local tag v$V." }
   }
   else {
       # Neither exists: create explicit-SHA annotated tag and push.
       git -C $WORKTREE tag -a "v$V" $RELEASE_MERGE_SHA -m "Release $V"
       if ($LASTEXITCODE -ne 0) { throw "Failed to create annotated tag v$V at $RELEASE_MERGE_SHA." }
       git -C $WORKTREE push origin "refs/tags/v$V"
       if ($LASTEXITCODE -ne 0) { throw "Failed to push tag v$V to origin." }
   }
   ```

3. **Post-push remote peel refusal:** verify `origin` now peels `refs/tags/v$V^{}` to exact `$RELEASE_MERGE_SHA`:
   ```powershell
   $remoteCheckLines = @(git -C $WORKTREE ls-remote --tags origin "refs/tags/v${V}^{}")
   if ($LASTEXITCODE -ne 0) {
       throw "Refusing: post-push remote tag query failed for refs/tags/v$V (exit $LASTEXITCODE)."
   }
   $remoteCheckLine = $remoteCheckLines | Select-Object -First 1
   $remoteCheckSha = if ($remoteCheckLine) { ($remoteCheckLine -split "`t")[0].Trim() } else { "" }
   if ([string]::IsNullOrWhiteSpace($remoteCheckSha) -or $remoteCheckSha -ne $RELEASE_MERGE_SHA) {
       throw "Refusing: remote tag refs/tags/v${V}^{} peeled to '$remoteCheckSha', expected '$RELEASE_MERGE_SHA'."
   }
   ```

4. If `$WORKTREE` still exists and is no longer needed, remove it cleanly (`git -C $REPO_ROOT worktree remove $WORKTREE` after closing any Roslyn MCP workspace on it with `workspace_close(..., drainProcesses: true)`).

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

Step 1 Preflight   ok (clean worktree .worktrees/release-vX.Y.Z at origin/main; base <sha> proven by verify-release-base run <id>)
Step 2 Bump        ok (7 files -> X.Y.Z)
Step 3 Verify      ok (version drift, consumed fragments, AI docs on the release tree)
Step 4 Ship        ok (PR #<n>, merged at <time>, RELEASE_MERGE_SHA=<sha>, RELEASE_HEAD_TREE=<tree>)
Step 5 Tag         ok (publication evidence proven; vX.Y.Z -> RELEASE_MERGE_SHA on origin)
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

Step 1 Preflight... ok (clean worktree .worktrees/release-vX.Y.Z at origin/main; base proven)
Step 2 Bump      ... ok (Directory.Build.props, plugin.json, marketplace.json, manifest.json, mcp.json, server.json, CHANGELOG.md -> X.Y.(Z+1))
                   [CHANGELOG.md ## [X.Y.(Z+1)] - YYYY-MM-DD header inserted. Review section content.]
Step 3 Verify    ... ok (version drift, consumed fragments and AI docs pass on the release tree)
Step 4 Ship      ... ok (PR #<n> opened, checks green, squash-merged; RELEASE_MERGE_SHA & RELEASE_HEAD_TREE recorded)
Step 5 Tag       ... ok (publication evidence proven; vX.Y.(Z+1) anchored to RELEASE_MERGE_SHA and pushed to origin)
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
- **`/publish-preflight`**: checklist of validations (version drift, AI docs, build/test, CHANGELOG, security versions). Overlaps Step 3 but does NOT advance past verify. Run `/publish-preflight` ad-hoc to gate readiness; `/release-cut` assumes it has already passed (the suite is proven by the base run and the release PR `validate`, not re-run here).
- **`/land`**: commit + push + PR + squash-merge. No version bump, no tag, no reinstall. Invoked as Step 4 of this skill.
- **`/update` (maintainer-local override at `.claude/skills/update/`)**: agent-executable Layer 2 plugin-cache refresh via `pwsh eng/update-claude-plugin.ps1`, plus the required Layer 1 global-tool update. **This is what Step 6 invokes.**
- **`/roslyn-mcp:update` (shipped, plugin-namespaced)**: documents the consumer-side `/plugin marketplace update` + `/plugin install` flow and optional global-tool path.
