# workspace-close-fixture-launcher-copy-lifetime — Bound launcher copy cleanup

**row:** `workspace-close-fixture-launcher-copy-lifetime` · **pri:** `Medium` · **size:** `S`

## Anchors

- `tests/RoslynMcp.Tests/WorkspaceCloseDrainTests.cs:1309-1346` — CopyLauncherUnder and the unbounded copy wait.

## Acceptance

- [ ] Reproduce a stopped owned copy child with a deterministic fence. Bound the copy separately and observe termination and disposal before releasing its destination fixture.
- [ ] Preserve the original startup or copy failure and any cleanup failure. Keep the out-of-process copy boundary that protects the immediate exec from inherited write descriptors.

## Evidence

- At c705e2e1, the Linux CopyLauncherUnder path runs /bin/cp and calls unbounded copy.WaitForExit(). A stalled copy can hold test startup and its destination indefinitely. This is a source finding from the exec fixture review.

## Context

- Independent of Linux exec image publication. Reuse existing fixture process ownership and cancellation helpers after verifying their current contracts.

## Notes

Cold plan at 2158520dcd0ce686b95ca104964d4f49bda546e8 parked before code. The callers finally delete their destinations, AssemblyCleanup deletes the testhost root, and TestTempRoot scavenging tracks only the testhost identity. An unbounded terminal wait after a failed kill can hang; timing out or faulting the observer leaves no existing owner that can retain both the native child and its destination. Reopen after an existing or separately approved ownership path can report/inhibit deletion in caller, assembly and stale-run cleanup until exact child exit and disposal, with deterministic kill, timeout and observer-fault controls. The test-only change is 5.x compatible.
