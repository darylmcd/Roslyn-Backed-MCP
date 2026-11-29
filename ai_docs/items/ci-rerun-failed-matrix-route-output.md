# ci-rerun-failed-matrix-route-output — Diagnose failed-jobs CI rerun emitting zero matrix jobs

**row:** `ci-rerun-failed-matrix-route-output` · **pri:** `Medium` · **size:** `M` · **verified:** `6192db054df6d98f3857f74d5fe75d9beb90161a`

## Anchors

- `.github/workflows/ci.yml:39`
- `.github/workflows/ci.yml:107`

## Acceptance

- [ ] Diagnose why `gh run rerun --failed` on a `ci.yml` run whose `route` job succeeded fails with 0 jobs and `"This run likely failed because of a workflow file issue"` (unavailable/empty `needs.route.outputs.runner_matrix` vs dynamic matrix rerun semantics in GitHub Actions).
- [ ] Fix or document the fail-safe recovery path (either preserve matrix state / make `validate` rerunnable on partial `--failed` runs, or replace/guard the partial-rerun coupling consistent with `ci-linux-calibration-sibling-wait-coupling`), and verify with a test or hosted evidence.

## Evidence

- L1, pre-existing (present in `.github/workflows/ci.yml:39,107` at `main` `6192db054df6d98f3857f74d5fe75d9beb90161a`), P2, I5.
- Run `46218206989` attempt 1 (PR #2247, head `5d07d249d963cda91ad1a4ac9e57a1e5b65bdb9b`): `Route validation` (`141207038837`), `sdk-floor (11.0.100)`, and `quality` succeeded; all 11 `validate-leg` shards aborted simultaneously at `2026-11-29T03:02:34Z` (`conclusion: cancelled`) with annotation `"GitHub Actions has encountered an internal error when running your job."`.
- Triggering `gh run rerun 46218206989 --failed` produced attempt 2 (`https://github.com/darylmcd/Roslyn-Backed-MCP/actions/runs/46218206989/attempts/2`, `2026-11-29T03:04:06Z`) with `conclusion: failure`, `jobs: []` (`total_count: 0`), and `gh run view 46218206989 --attempt 2` reporting `"This run likely failed because of a workflow file issue."`.
- Full rerun `gh run rerun 46218206989` (without `--failed`, attempt 3) re-ran `Route validation` and queued the matrix cleanly; exact reason `needs.route.outputs.runner_matrix` is unavailable or rejected during `--failed` remains to be diagnosed before choosing the fix.
