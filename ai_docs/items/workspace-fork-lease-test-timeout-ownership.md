# workspace-fork-lease-test-timeout-ownership — Dispose fork lease after a timed-out test acquire

**row:** `workspace-fork-lease-test-timeout-ownership` · **pri:** `Medium` · **size:** `S` · **verified:** `3aaa8544c525c4aa67f29f0cf0b0997294dc432b` · **deps:** `workspace-execution-gate-test-timeout-ownership`

## Anchors

- `tests/RoslynMcp.Tests/WorkspaceForkApplyCancellationTests.cs:121-146`

## Acceptance

- [ ] Force the real second lease acquire to race watchdog cancellation and first-lease release. Observe the problem on unchanged code without leaving an owned lease or fixture behind.
- [ ] Observe the exact acquire task. Dispose the acquired lease if its grant wins the cancellation race and prove there is no stale entry or obstacle to a subsequent acquire.

## Evidence

- L2, pre-existing, P2 / I5. If the bounded waiter times out first, releasing the first lease can grant the unobserved second acquire. The original observer no longer owns the returned lease. Confirmed by cold plan review at 32b6ca3b.
- Independent test fixture ownership boundary. Sequenced behind the related Workspace timeout repair to verify the complete teardown with no public wire or production API change.
