---
category: Added
---

- **Added:** Added `-CrossRun` mode to `eng/summarize-test-results.ps1` to aggregate single-platform MSTest TRX directories by run and report cross-run medians per run, per `TestCategory`, per class, and per method (`rows x median per-row s = summed`), preserving the default single-directory output and path-safety rules.
