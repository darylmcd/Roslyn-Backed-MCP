# project-diagnostics-error-only-aggregate-completeness — Keep diagnostic aggregates complete under Error filtering

**row:** `project-diagnostics-error-only-aggregate-completeness` · **pri:** `Medium` · **size:** `M` · **verified:** `c8dff1d7375b90ac734b54e60cd4d3aefc49c8ec`

## Anchors

- `src/RoslynMcp.Roslyn/Services/DiagnosticProjectAnalyzer.cs`
- `src/RoslynMcp.Roslyn/Services/DiagnosticQueryService.cs`
- `tests/RoslynMcp.Tests/DiagnosticQueryServiceRegressionTests.cs`
- `tests/RoslynMcp.Tests/DiagnosticQueryCacheLifetimeTests.cs`

## Acceptance

- [ ] An Error-only query on a project with Warning- or Info-only analyzer findings returns the right Error rows and the same total counts as an equivalent unfiltered query, in either query order.
- [ ] Diagnostics and raw-cache consumers never reuse an incomplete analyzer population as a complete snapshot. Preserve cancellation, analyzer-load failure reporting, executable analyzer selection, and the existing fast path where complete aggregates are independently available.
- [ ] Prove regressions with independent compiler and analyzer diagnostics on one versioned workspace. Qualify the existing response shape in both supported protocol eras.

## Evidence

- L1, pre-existing, P1, I5. At `44c41b5e`, the Error-only probe at `DiagnosticProjectAnalyzer.cs:51–63` skips analyzers known to produce only lower-severity diagnostics before totals are computed. `DiagnosticQueryService.cs:55–72,165–172` can subsequently serve incomplete cached aggregates. The fixture in `DiagnosticQueryServiceRegressionTests.cs:267` pins the legitimate fast-path behavior when only Error output is relevant.
- Separate from diagnosticId filtering and Fix All occurrence duplication. Scope filters and cancellation remain part of the public contract.
