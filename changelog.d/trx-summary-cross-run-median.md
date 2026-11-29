---
category: Added
---

- **Added:** Added `-CrossRun` mode to `eng/summarize-test-results.ps1` to aggregate single-platform MSTest TRX directories by run and report cross-run medians per run, per `TestCategory`, per class, and per method (separately labelled `Median rows`, `Median per-row s`, and `Median per-run sum` columns, ranked by `Median per-run sum`), preserving the default single-directory output and path-safety rules.
