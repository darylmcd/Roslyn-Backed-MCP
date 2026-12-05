# workspace-fork-paired-task-test-cleanup-ownership — Independently settle fork and writer test tasks

**row:** `workspace-fork-paired-task-test-cleanup-ownership` · **pri:** `Medium` · **size:** `S` · **verified:** `3aaa8544c525c4aa67f29f0cf0b0997294dc432b` · **deps:** `workspace-execution-gate-test-timeout-ownership`

## Anchors

- `tests/RoslynMcp.Tests/Workspace/WorkspaceForkApplyTests.cs:199-225`

## Acceptance

- [ ] Before the fix, inject an observed fork fault while a genuine source writer is admitted and held. Do not strand either task in the baseline probe.
- [ ] Release the owned fork runner and join both exact tasks even if one observation throws. Prove source fixture cleanup starts after writer completion and that original and cleanup failures remain observable.

## Evidence

- L2, pre-existing, P2 / I5. The fork test finally awaits the fork before its separately started writer. A fault from the first join skips the writer join and can leave it using fixture state during disposal. Confirmed by cold plan review at 32b6ca3b.
- Independent test fixture ownership boundary. Sequenced behind the related Workspace timeout repair to verify the complete teardown with no public wire or production API change.
