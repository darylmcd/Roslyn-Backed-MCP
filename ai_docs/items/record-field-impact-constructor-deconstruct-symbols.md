# record-field-impact-constructor-deconstruct-symbols — Bind record impact sites to the affected symbols

**row:** `record-field-impact-constructor-deconstruct-symbols` · **pri:** `Medium` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/RecordFieldAdditionService.cs:332-416`
- `tests/RoslynMcp.Tests/RecordFieldAdditionImpactTests.cs`

## Acceptance

- [ ] Report sites that bind to the affected primary constructor or synthesized Deconstruct. Exclude same-arity independent constructors and Deconstruct members, and recognize compiler-bound array and custom foreach sites.

## Evidence

- Source review at `34a87d9c`. Construction classification compares argument count to positional arity. The foreach classification guesses the element type from generic arguments rather than bound deconstruction.

## Notes

5.x plan parked before production or test edits after repeated cold-plan blockers. The combined scope must preserve compiler-bound affected identity, linked projections, and safe edit suggestions for quoted calls and consumed deconstruction. Last reviewed example: a derived record member can bind base.Deconstruct to an inherited synthesized method before adding the field and to another overload afterward. Guidance cannot cast the base keyword. Prove original, naive post-change and guided selection for an explicit cast of this to the correct synthesized-method owner. The clean planning branch is based on c8dff1d7 and its six-path plan has no overlap through 4213d6de.
