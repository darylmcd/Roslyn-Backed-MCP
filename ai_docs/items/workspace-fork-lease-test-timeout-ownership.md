# workspace-fork-lease-test-timeout-ownership — Dispose fork lease after a timed-out test acquire

**row:** `workspace-fork-lease-test-timeout-ownership` · **pri:** `Medium` · **size:** `S`

## Anchors

- `tests/RoslynMcp.Tests/WorkspaceForkApplyCancellationTests.cs:121-146`

## Acceptance

- [ ] Deterministically hold completion of the real second lease acquisition after releasing the first lease. Force the existing bounded waiter to time out while the acquire task has not returned. On unchanged code, observe the escaped lease once acquisition resumes, then explicitly dispose it in the probe.
- [ ] Cancel and observe the exact acquire task when the watchdog fires. Cover cancellation before grant and a grant that wins cancellation. Dispose any returned lease and prove eviction and subsequent same-root acquisition.

## Evidence

- L2, pre-existing, P2 / I5. `WorkspaceForkApplyCancellationTests.cs:126–138` starts the second acquire, disposes the first lease, then starts its bounded `WaitAsync`. If the asynchronous acquire has not completed when that watchdog expires, it can return a lease after the test has stopped observing the task. The acquisition token is `CancellationToken.None` and the only second-lease disposal requires the bounded wait to return its result.
- Independent test fixture ownership boundary. Sequenced behind the related Workspace timeout repair to verify the complete teardown with no public wire or production API change.

## Notes

Source and semantic sweep on exact `314c2b35d270be74de05d4b9a6ff349c2ddac7c7` confirms the first lease is disposed before the watchdog observes the second acquire. `WorkspaceForkApplyService.cs:554–578` then resumes via the real semaphore continuation and constructs its lease immediately, with no test-controlled grant boundary. Holding the first lease proves a different order. Holding a wrapper after the production task completed proves a different operation. Interposing a holder makes the observed call third. No copied same-mechanism unowned result wait was found. Leave unresolved until an exact deterministic fixture control can reproduce post-release timeout, both grant/cancel outcomes, and eventual eviction without scheduler timing or a weaker witness. Source-only screen, no changed ownership code or executed regression.
