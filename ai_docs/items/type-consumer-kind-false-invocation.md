# type-consumer-kind-false-invocation — Distinguish actual calls from static member access

**row:** `type-consumer-kind-false-invocation` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TypeConsumersService.cs:14-17`
- `src/RoslynMcp.Roslyn/Services/TypeConsumersService.cs:174-214`
- `src/RoslynMcp.Core/Models/TypeConsumersResultDto.cs:15-17`
- `tests/RoslynMcp.Tests/TypeConsumersServiceTests.cs`

## Acceptance

- [ ] Prove red first for static field and property references that currently produce `invocation`. Reserve that classification for real calls and cover qualified or nested supported receiver forms without changing unrelated classification or counts.
- [ ] Keep existing valid invocation controls, sorted deduplicated kinds, total and capped file ordering, item shape, and unrelated refusal results. Qualify the exact classification changes in both supported protocol eras.
- [ ] Bring service and DTO kind comments into agreement with actual output after the corrections.

## Evidence

- L0, pre-existing, P2 / I5. In exact 2158520d source, every MemberAccessExpressionSyntax encountered by ClassifyKind returns invocation. The 5.2.0 live probe found only an Indented field on RoslynMcp.Host.Stdio.JsonDefaults, then reported WorkspaceWarmTools.cs:50 as invocation for reading that field in the argument to JsonSerializer.Serialize. No method on JsonDefaults is called there.
- Independent of pre-limit total and pagination metadata. G2-F6 from the 2026-11-20 surface audit, confirmed again by both cold plan reviewers of the pagination pair. Both kinds documentation lists omit the already emitted invocation value.
