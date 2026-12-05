# linked-preview-diff-refusal-filename — Omit the filename from divergent physical preview refusals

**row:** `linked-preview-diff-refusal-filename` · **pri:** `Defer` · **size:** `S` · **deps:** `workspace-execution-gate-not-found-message-sniffing`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/SolutionDiffHelper.cs:104`
- `tests/RoslynMcp.Tests/SolutionDiffHelperTests.cs:571`

## Acceptance

- [ ] Remove the basename interpolation and add fixed safe correction guidance. Preserve the divergent physical-edit reason, category, BCL exception identity, grouped diff behavior, truncation, and success data.
- [ ] Witness the base refusal through a real stable preview producer with ordinary divergent linked copies. Capture paired raw requests and complete responses on base and head in both supported protocol eras for stable and applicable experimental routes. Include unchanged successful identical-group controls.
- [ ] At the next approved major, record an ADR and migration note for the path redaction and typed retry correction. Preserve the surrounding envelope except the documented retry metadata change for an unrelated refusal. Keep the fix producer-wide.
- [ ] Before reopening, verify the next major release is approved and the typed retry migration is included. Re-run the two-era raw-wire cases for genuine missing-document retries and unrelated filenames, including the stale linked marker case.

## Evidence

- L1, pre-existing, P2, I5. At `58e9ff21`, the physical-group guard interpolates `Path.GetFileName` into a marked public exception whenever valid loaded copies have different before/after pairs. The helper fixture creates that state deterministically.
- Stable `bulk_replace_type_preview` reaches this refusal in both supported protocol eras. `preview_code_action` remains a candidate that needs its own reach check. Cross-project move, interface extraction, dependency inversion and standalone interface extraction also invoke the shared diff helper.

## Notes

Base wire witness at 5cc46089-equivalent production sources (release verifier repair build a275a7e2 changed only eng, tests, and changelog). In both 2025-11-25 and 2026-07-28, a real three-project solution linked the same Shared.cs into two projects with opposite compilation constants. The stable catalog route bulk_replace_type_preview on the default advertised profile returned InvalidOperation / InvalidOperationException, no token or structured content, and named Shared.cs in the divergent preview diff message. Identical conditional selection returned one physical-file preview in both eras. The lean stable-only profile did not advertise this preview route; the default catalog did. This proves base stable caller reach. Before shipping any repair, repeat on its exact head and compare the complete raw envelope, reason, success control, tokens and categories. That witness covered path redaction without auto-reload. The later auto-reload screen below sets the release trigger for the complete fix.

Current-major screen on exact `aa820662fffc46c68c46ccb9c059a66f671020d3`. In 2025-11-25 and 2026-07-28, default-profile stable `bulk_replace_type_preview` loaded a three-project solution with divergent conditional linked copies. An external edit triggered real auto-reload. The valid basename `Document not found.cs` set `retriedAfterReload=true` and `reloadConfirmedNotFound=true`; the neutral basename with the same reload and the fresh marker input set neither. Refusals retained `InvalidOperation` / `InvalidOperationException` and returned no token. An identical linked edit still returned one physical diff and a token. `SolutionDiffHelper.cs:116` interpolates the basename into the same exception used by `WorkspaceExecutionGate.cs:459–465` to decide the retry. Removing that basename changes retry behavior and published metadata beyond the path datum allowed by Rule 2. A complete fix needs the typed retry migration; retaining a false retry solely for redaction parity would preserve the defect. Next operator-approved major: coordinate the typed predicate change and path redaction, record ADR and migration, and prove complete raw envelopes for genuine missing-document retries, unrelated refusals, and stable and experimental linked previews in both eras.
