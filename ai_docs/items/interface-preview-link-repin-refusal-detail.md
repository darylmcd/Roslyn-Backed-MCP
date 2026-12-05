# interface-preview-link-repin-refusal-detail — Remove request-derived details from interface preview refusals

**row:** `interface-preview-link-repin-refusal-detail` · **pri:** `Medium` · **size:** `M` · **deps:** `cross-project-public-refusals-echo-input`

## Anchors

- `src/RoslynMcp.Roslyn/Services/InterfaceLinkedDocumentReconciler.cs:70`
- `src/RoslynMcp.Roslyn/Helpers/SiblingInterfaceRepin.cs:71`
- `src/RoslynMcp.Roslyn/Helpers/SiblingInterfaceRepin.cs:109`
- `src/RoslynMcp.Roslyn/Helpers/SiblingInterfaceRepin.cs:192`
- `src/RoslynMcp.Roslyn/Helpers/SiblingInterfaceRepin.cs:219`
- `tests/RoslynMcp.Tests/InterfaceSameNameSiblingTests.cs`

## Acceptance

- [ ] Remove physical paths and caller-derived generated interface names from the linked-reconciliation and sibling-repin public refusals. Omit generator hints where the hint may contain path segments.
- [ ] Preserve safe resolved symbols, applicable line numbers, authored remedy, exact category and BCL exception identity. Verify unchanged successful previews and token stores.
- [ ] Exercise actual linked and re-pin producer paths for every reachable interface preview family. Capture paired raw requests and responses on base and head in both supported protocol eras. Compare the full envelope, allowing only the intended public text redaction and established variable metadata.
- [ ] Record the ADR and migration guidance. Keep the row open until the full-envelope checks qualify the complete change for 5.x.

## Evidence

- L1–L2, pre-existing, P2, I5. On `58e9ff21`, linked-snapshot divergent content and sibling rebind/re-pin refusals publish workspace paths or names computed from a request through `PublicInvalidOperationException`.
- `InterfaceExtractionService`, `CrossProjectRefactoringService`, and `ExtractAndWireOrchestrator` call these helpers. Their preview entries are experimental. Distinct compiler project-name formatting remains tracked by `interface-preview-compiler-project-detail`.
