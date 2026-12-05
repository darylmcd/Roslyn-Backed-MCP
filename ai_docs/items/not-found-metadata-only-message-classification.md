# not-found-metadata-only-message-classification — Classify metadata-only lookup failures from typed evidence

**row:** `not-found-metadata-only-message-classification` · **pri:** `Defer` · **size:** `M`

## Anchors

- `src/RoslynMcp.Host.Stdio/Tools/ToolErrorHandler.cs:549-569`
- `src/RoslynMcp.Roslyn/Services/SymbolNavigationService.cs:93`
- `src/RoslynMcp.Roslyn/Services/TypeConsumersService.cs:52-56`
- `tests/RoslynMcp.Tests/GoToTypeDefinitionTests.cs`

## Acceptance

- [ ] Classify actual metadata-only symbol failures by producer evidence while ordinary misses remain ordinary even when caller text contains the classifier phrase. Preserve the existing safe envelope for actual metadata-only results, and qualify stable callers across the supported protocol eras before deciding release impact.

## Evidence

- Live 5.0.1 find_type_consumers returned generic NotFound for SyntheticMissingTypeScreen and a misleading metadata-only NotFound for SyntheticMissingType-metadata-only-Screen. BuildSafeNotFoundMessage searches the entire KeyNotFoundException message, which can contain caller input. GoToTypeDefinitionTests pin the legitimate metadata-only message.

## Notes

- Release impact uncertain. Re-screen other stable KeyNotFoundException producers before selection. If correcting their observable messages requires a major, include the ADR, migration and both raw-wire eras at the next major.

Operator decision 2026-11-20: corrections are minor. Unparked. Qualify this row against the amended docs/release-policy.md (row release-policy-correction-rule-adr) with before/after wire evidence: same response shape and error categories with an incorrect result made correct ships in 5.x as Fixed; a changed shape, category or published message text re-parks the row as major-only with the evidence quoted.

5.x screen at 44c41b5e: ToolErrorHandler.cs:564–569 selects the published metadata-only guidance by scanning a plain KeyNotFoundException message. Stable symbol_info reaches that classifier through SymbolTools.cs:182 and SymbolLocatorFactory.cs:94–112. Typed producer evidence preserves legitimate metadata-only guidance but changes the published text on a stable misclassified miss. Rule 1 disallows a published message change. Rule 2 does not apply because the old public message contains no caller datum. Reopen at the next operator-approved major with ADR, migration note and both raw protocol eras.

Source-only release screening, no new wire witness: the legacy misclassified stable response says "The resolved symbol is metadata-only and has no source definition." An ordinary miss has "The requested item was not found. Ensure the workspace is loaded and the identifier is correct." The next-major qualification must compare both cases and preserve the legitimate metadata-only case.
