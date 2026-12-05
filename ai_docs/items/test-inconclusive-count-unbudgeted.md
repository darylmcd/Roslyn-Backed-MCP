# test-inconclusive-count-unbudgeted — Nothing bounds the inconclusive test count

**row:** `test-inconclusive-count-unbudgeted` · **pri:** `Medium` · **size:** `M`

## Anchors

- `eng/verify-release.ps1`
- `.github/workflows/ci.yml`
- `tests/RoslynMcp.Tests/Support/GitFixtureRunner.cs`

## Acceptance

- [ ] The release and CI test steps count not-executed and inconclusive cases from individual TRX `UnitTestResult` outcomes, check consistency against summary total and executed counts, and fail when the count exceeds a committed per-OS expectation. The OS-only guards are the expected set. Raising the expectation requires a PR to change its file. (`eng/verify-release.ps1` reads `NotExecuted` only to prove each docs-tier consumer class ran; it carries no count budget.)
- [ ] The six fixture-or-product-shape inconclusives become failures or real assertions: `SymbolDisambiguationElicitationTests.cs:119` and `:492`, `Services/WorkspaceDriftServiceTests.cs:171`, `AnalysisToolsTests.cs:310` (its own comment says "fail loudly"), and the two remaining ones the classification finds.
- [x] `Support/GitFixtureRunner.cs` no longer turns every exception into not-run: `RequireAvailableAsync` (lines 44-55) now yields Inconclusive only for a Win32 "git not found" (native error 2 or 3); any other failure propagates.

## Evidence

- `rg -c "Assert\.Inconclusive\(" tests/RoslynMcp.Tests` → 98 (about 95 outside string literals); 0 unconditional; 0 cite a backlog row or issue.
- Guard mix (probe, all 95 read): OS 41, link capability 21, git missing 23, filesystem capability 4, fixture-or-product shape 6.
- `eng/verify-release.ps1` validates that a TRX exists and proves tests executed (:192-228) but applies no bound on not-executed outcomes; `.github/workflows/ci.yml` has no such check either (`rg -i "inconclusive|NotExecuted"` over both: no hit).
- `tests/RoslynMcp.Tests/Support/GitFixtureRunner.cs:52` — `catch (Exception ex)` converted to `false`, which feeds the 23 git inconclusives.
- Found by a read-only syntactic probe of `tests/RoslynMcp.Tests` at 6cf842a8 on 2026-10-09 (ast-grep plus a string/comment mask; no test executed); counts re-derived with `rg` at e52c1241 before filing.

## Context

- regression_shape: a skip path with no ceiling, so lost coverage is invisible.

## Notes

2026-11-20: re-derived at 847d7f94: GitFixtureRunner now only maps git-not-found to Inconclusive (bullet 3 done); no TRX inconclusive budget exists in verify-release.ps1; Assert.Inconclusive lines now 141 (was ~95).

Current test runner evidence from test-only candidate `2de01d5926acb8553af215ff77915e7cf5482a2d`: actual Linux VSTest emitted `total=19 executed=15 passed=15 inconclusive=0 notExecuted=0` in `ResultSummary/Counters`, despite four individual `UnitTestResult` records with `outcome=NotExecuted` and explicit Windows reparse-point unsupported messages. The exact old run counted all 19 as executed/passed. Qualify any future budget against individual case outcomes and consistency with total/executed; a sole `notExecuted` or `inconclusive` counter misses these actual unsupported cases. Evidence from the audited MSTest fixture `AnalyzerShadowSweepPathAuthorityTests` and the real Linux TRX, not a missing-run simulation.
