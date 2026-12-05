# linked-preview-diff-refusal-filename — Omit the filename from divergent physical preview refusals

**row:** `linked-preview-diff-refusal-filename` · **pri:** `Medium` · **size:** `S` · **deps:** `cross-project-public-refusals-echo-input`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/SolutionDiffHelper.cs:104`
- `tests/RoslynMcp.Tests/SolutionDiffHelperTests.cs:571`

## Acceptance

- [ ] Remove the basename interpolation and add fixed safe correction guidance. Preserve the divergent physical-edit reason, category, BCL exception identity, grouped diff behavior, truncation, and success data.
- [ ] Witness the base refusal through a real stable preview producer with ordinary divergent linked copies. Capture paired raw requests and complete responses on base and head in both supported protocol eras for stable and applicable experimental routes. Include unchanged successful identical-group controls.
- [ ] Record a Rule 2 ADR and migration note. Qualify the full change as redaction of the path datum in the existing message, with the surrounding envelope unchanged. Keep the fix producer-wide.
- [ ] Leave the row unselected if the real stable witness or required equivalence cannot be demonstrated. If the complete fix requires a separate stable field, schema, or category change, record the next-approved-major trigger and the evidence before reopening.

## Evidence

- L1, pre-existing, P2, I5. At `58e9ff21`, the physical-group guard interpolates `Path.GetFileName` into a marked public exception whenever valid loaded copies have different before/after pairs. The helper fixture creates that state deterministically.
- `bulk_replace_type_preview` and `preview_code_action` are stable candidate producers; exact public reach remains a qualification check. Cross-project move, interface extraction, dependency inversion and standalone interface extraction also invoke the shared diff helper.
