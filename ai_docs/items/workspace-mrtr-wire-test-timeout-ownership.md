# workspace-mrtr-wire-test-timeout-ownership — Settle timed-out MRTR wire test calls

**row:** `workspace-mrtr-wire-test-timeout-ownership` · **pri:** `Medium` · **size:** `S` · **verified:** `3aaa8544c525c4aa67f29f0cf0b0997294dc432b` · **deps:** `workspace-load-restore-race-test-timeout-ownership`

## Anchors

- `tests/RoslynMcp.Tests/WorkspacePathMrtrWireTests.cs:846-853`
- `tests/RoslynMcp.Tests/WorkspacePathMrtrWireTests.cs:889-894`
- `tests/RoslynMcp.Tests/WorkspacePathMrtrWireTests.cs:960-971`
- `tests/RoslynMcp.Tests/WorkspacePathMrtrWireTests.cs:987-990`
- `tests/RoslynMcp.Tests/WorkspacePathMrtrWireTests.cs:1137-1152`

## Acceptance

- [ ] Reproduce both startup timeout paths before the fix. Hold actual MCP client elicitation entry and synthetic workspace-load entry in separate deterministic cases.
- [ ] Cancel and observe the exact client tool call. Settle the controlled handler and server probe before disposing the transport or resetting shared test state. Observe the original failure and all independent cleanup results.
- [ ] Preserve existing protocol assertions and successful control behavior.

## Evidence

- L2, pre-existing, P2 / I5. The startup waiter can expire before explicit cancellation and await. The elicitation case releases the synthetic handler before harness disposal, and the workspace-load case disposes the transport before resetting state. Neither startup failure joins the exact client call. Confirmed by both cold plan readers on 32b6ca3b.
- Independent test fixture ownership boundary. Sequenced behind the related Workspace timeout repair to verify the complete teardown with no public wire or production API change.
