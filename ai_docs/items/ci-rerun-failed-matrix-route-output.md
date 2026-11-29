# ci-rerun-failed-matrix-route-output — Investigate zero-job CI failure on rerun and fresh dispatch

**row:** `ci-rerun-failed-matrix-route-output` · **pri:** `Medium` · **size:** `M`

## Anchors

- `.github/workflows/ci.yml:39`
- `.github/workflows/ci.yml:107`

## Acceptance

- [ ] Diagnose why workflow run `46218206989` attempts 2 and 3 (plus fresh PR #2248 run `46219012395`) completed in ~50s with `total_count: 0` jobs and `"This run likely failed because of a workflow file issue"`, determining whether the root cause is the dynamic `needs.route.outputs.runner_matrix` dependency (`ci.yml:39,107`), `--failed` partial rerun handling, or a GitHub Actions runner/evaluator failure.
- [ ] Apply or document the verified fix/recovery path if workflow-side, and verify with a test or hosted CI evidence.

## Evidence

- L1, origin unknown (workflow `ci.yml:39,107` unchanged on `main` `6192db054df6d98f3857f74d5fe75d9beb90161a` where PR #2246 `46216628212` had passed earlier), P2, I5.
- Run `46218206989` (PR #2247, head `5d07d249d963cda91ad1a4ac9e57a1e5b65bdb9b`) three attempts:
  - Attempt 1 (`02:58:20Z`): `Route validation` (`141207038837`), `sdk-floor (11.0.100)`, and `quality` succeeded; all 11 `validate-leg` shards were cancelled simultaneously at `03:02:34Z` with `"GitHub Actions has encountered an internal error when running your job."`.
  - Attempt 2 (`gh run rerun 46218206989 --failed`, `03:04:06Z`, `check_suite 125025814832`): `status: completed`, `conclusion: failure`, `total_count: 0` jobs (`jobs: []`), `"This run likely failed because of a workflow file issue."`.
  - Attempt 3 (full rerun `gh run rerun 46218206989`, `03:07:01Z`): `status: completed`, `conclusion: failure`, `total_count: 0` jobs (`jobs: []`), `"This run likely failed because of a workflow file issue."`.
- Fresh `pull_request` run `46219012395` on PR #2248 (`03:08:48Z -> 03:09:37Z`, `chore/backlog-add-...` branched directly off `main`) ALSO exited `completed/failure` with `total_count: 0` jobs and `"This run likely failed because of a workflow file issue."`, while CodeQL (`46219011062`) still ran.
- Because both full rerun (attempt 3) and a fresh `pull_request` run (`46219012395`) also failed with 0 jobs, `--failed` skipping `route` is NOT proven as the trigger; the `needs.route.outputs.runner_matrix` dependency (`ci.yml:39,107`) is recorded as a hypothesis to verify, and root cause stays open.
