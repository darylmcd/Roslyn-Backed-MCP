# record-field-impact-inferred-consumer-documents — Find inferred record consumers across documents

**row:** `record-field-impact-inferred-consumer-documents` · **pri:** `Medium` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/RecordFieldAdditionService.cs:207-225`
- `tests/RoslynMcp.Tests/RecordFieldAddSatelliteTests.cs`

## Acceptance

- [ ] Report relevant inferred record deconstruction and with sites in a separate file that obtains the value from a factory. Preserve stable deduplication and cancellation behavior.

## Evidence

- Source review at `34a87d9c`. The inferred scan visits only documents already returned by explicit type-reference discovery, which excludes factory-only consumer files.

## Notes

5.x plan parked before production or test edits after repeated cold-plan blockers. The combined scope must preserve compiler-bound affected identity, linked projections, and safe edit suggestions for quoted calls and consumed deconstruction. Last reviewed example: a derived record member can bind base.Deconstruct to an inherited synthesized method before adding the field and to another overload afterward. Guidance cannot cast the base keyword. Prove original, naive post-change and guided selection for an explicit cast of this to the correct synthesized-method owner. The clean planning branch is based on c8dff1d7 and its six-path plan has no overlap through 4213d6de.
