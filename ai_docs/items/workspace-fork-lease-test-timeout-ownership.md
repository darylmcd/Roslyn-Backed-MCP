# workspace-fork-lease-test-timeout-ownership — Dispose fork lease after a timed-out test acquire

**row:** `workspace-fork-lease-test-timeout-ownership` · **pri:** `Medium` · **size:** `S` · **deps:** `workspace-execution-gate-test-timeout-ownership`

## Anchors

- `tests/RoslynMcp.Tests/WorkspaceForkApplyCancellationTests.cs:121-146`

## Acceptance

- [ ] Deterministically hold completion of the real second lease acquisition after releasing the first lease. Force the existing bounded waiter to time out while the acquire task has not returned. On unchanged code, observe the escaped lease once acquisition resumes, then explicitly dispose it in the probe.
- [ ] Cancel and observe the exact acquire task when the watchdog fires. Cover cancellation before grant and a grant that wins cancellation. Dispose any returned lease and prove eviction and subsequent same-root acquisition.

## Evidence

- L2, pre-existing, P2 / I5. `WorkspaceForkApplyCancellationTests.cs:126–138` starts the second acquire, disposes the first lease, then starts its bounded `WaitAsync`. If the asynchronous acquire has not completed when that watchdog expires, it can return a lease after the test has stopped observing the task. The acquisition token is `CancellationToken.None` and the only second-lease disposal requires the bounded wait to return its result.
- Independent test fixture ownership boundary. Sequenced behind the related Workspace timeout repair to verify the complete teardown with no public wire or production API change.
