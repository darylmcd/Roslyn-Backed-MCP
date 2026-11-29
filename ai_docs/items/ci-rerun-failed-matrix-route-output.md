# ci-rerun-failed-matrix-route-output — Investigate zero-job CI failure on rerun and fresh dispatch

**row:** `ci-rerun-failed-matrix-route-output` · **pri:** `Medium` · **size:** `M`

## Anchors

- `.github/workflows/ci.yml:39`
- `.github/workflows/ci.yml:107`

## Acceptance

- [ ] Diagnose why workflow run `46218206989` attempts 2 and 3 (plus fresh PR #2248 runs `46219012395` and `46219268110`, and PR #2247 reopened run `46219181899`) completed in ~50s with `total_count: 0` jobs and `"This run likely failed because of a workflow file issue"`, determining whether the root cause is the GitHub Actions incident (`Correlation ID: 2c133b83-dbca-469f-9d19-e1485c7ebc4e`) alone or an additional `--failed` dynamic-matrix interaction (`ci.yml:39,107`).
- [ ] Once `ci.yml` recovers, test a normal rerun; if both fresh runs and reruns succeed without workflow changes, close this row as not-a-defect with hosted evidence; otherwise fix the workflow-side issue and verify.

## Evidence

- L1, origin unknown (`.github/` unchanged on `main` since `#2172`; `46216628212` succeeded at `02:36:57Z`), P2, I5.
- GitHub-side outage confirmed (table seq 433): the run page for `46219268110` (evidence-only PR `#2248` branched directly from `main`) displays `'Internal server error. Correlation ID: 2c133b83-dbca-469f-9d19-e1485c7ebc4e'`, while `CodeQL` dynamic scans continued running cleanly.
- Run `46218206989` (PR #2247, head `5d07d249d963cda91ad1a4ac9e57a1e5b65bdb9b`) attempts & related runs:
  - Attempt 1 (`02:58:20Z`): `Route validation` (`141207038837`), `sdk-floor (11.0.100)`, and `quality` succeeded; all 11 `validate-leg` shards were cancelled simultaneously at `03:02:34Z` with `"GitHub Actions has encountered an internal error when running your job."`.
  - Attempt 2 (`gh run rerun 46218206989 --failed`, `03:04:06Z`, `check_suite 125025814832`): `status: completed`, `conclusion: failure`, `total_count: 0` jobs (`jobs: []`), `"This run likely failed because of a workflow file issue."`.
  - Attempt 3 (full rerun `gh run rerun 46218206989`, `03:07:01Z`): `status: completed`, `conclusion: failure`, `total_count: 0` jobs (`jobs: []`), `"This run likely failed because of a workflow file issue."`.
  - PR #2247 close/reopen run `46219181899` (`03:11:01Z`, unchanged `5d07d249`): `status: completed`, `conclusion: failure`, `total_count: 0` jobs (`jobs: []`), `"This run likely failed because of a workflow file issue."`.
- Clean-`main` evidence-only control runs on PR `#2248` (`46219012395` at `03:08:48Z` and `46219268110` at `03:12:08Z`) ALSO exited `completed/failure` in ~50s with `total_count: 0` jobs and `"This run likely failed because of a workflow file issue."` (carrying `Correlation ID: 2c133b83-dbca-469f-9d19-e1485c7ebc4e`).
- Because full reruns, PR reopen, and fresh `main`-derived PR runs all hit the same GitHub internal error since `02:58Z`, `--failed` (`ci.yml:39,107`) is retained only as an unverified hypothesis alongside the confirmed GitHub Actions outage.
