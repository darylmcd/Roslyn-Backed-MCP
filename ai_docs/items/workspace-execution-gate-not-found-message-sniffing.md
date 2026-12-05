# workspace-execution-gate-not-found-message-sniffing — Classify stale-document errors with a typed marker, not an exception message substring

**row:** `workspace-execution-gate-not-found-message-sniffing` · **pri:** `Defer` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceExecutionGate.cs`

## Acceptance

- [ ] `IsNotFoundError` (:459–465) decides the stale-snapshot retry from a typed exception or marker, not by sniffing `ex.Message` for "Document not found"; every thrower of that condition is found (grep with `file:line`) and migrated.
- [ ] Red-first test: changing a thrower's message text does not change the retry decision; a plain unrelated InvalidOperationException containing the substring does not trigger a retry.

## Evidence

- Code-action preview planning review (2026-11-10): the gate's retry depends on message text, so any message-only correction of a "Document not found" refusal silently breaks it. `CrossProjectRefactoringService.cs:~41,~231` and `ClassSplitOrchestrator.cs:~36` throw the same plain message.

## Context

- The original planning review assumed internal classification would be wire-neutral if categories and messages stayed fixed. The exact-base retry metadata below established a next-major release requirement.

## Notes

Current-major screen on exact `aa820662fffc46c68c46ccb9c059a66f671020d3` supersedes the prior assumption of wire neutrality. The stable `bulk_replace_type_preview` raw response in both supported eras projects `retriedAfterReload=true` and `reloadConfirmedNotFound=true` if a divergent linked preview uses the valid basename `Document not found.cs` during a real watcher-triggered auto-reload. A stale neutral basename and fresh marker basename omit both fields. The basename is interpolated at `SolutionDiffHelper.cs:116`; `WorkspaceExecutionGate.cs:459–465` matches its ordinary exception prose. Replacing that false-positive inference changes public metadata even with unchanged existing category/message handling. Next operator-approved major: preserve genuine missing-document retry while leaving unrelated failures out, account for the independent NotFound category migration, and prove migration behavior in both eras with an ADR and release migration note.
