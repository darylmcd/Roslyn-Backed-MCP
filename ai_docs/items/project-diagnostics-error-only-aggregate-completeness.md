# project-diagnostics-error-only-aggregate-completeness — Keep diagnostic aggregates complete under Error filtering

**row:** `project-diagnostics-error-only-aggregate-completeness` · **pri:** `Medium` · **size:** `M`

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

## Notes

Current-major source screen on exact `314c2b35d270be74de05d4b9a6ff349c2ddac7c7`. A cold Error-only request skips execution of the warning-only analyzer and publishes the raw and aggregate views without its findings. The compilation cache and workspace warm path do not hold independently evaluated lower-severity diagnostics for that cold state. Evaluating the skipped analyzer within the stable read gate could exhaust its deadline and turn the existing success into `Timeout` (`WorkspaceExecutionGate.cs:247–252`, :346–374). This is a source-level compatibility risk, not an observed runtime transition. Leave unselected until an exact both-era slow-analyzer control and the complete candidate establish Rule 1 eligibility, including the documented fast path when a complete independent snapshot is available. Preserve all existing outcomes and tests during qualification.
