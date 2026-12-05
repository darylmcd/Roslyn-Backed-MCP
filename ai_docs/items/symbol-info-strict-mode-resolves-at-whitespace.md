# symbol-info-strict-mode-resolves-at-whitespace — Return NotFound from strict symbol_info at a whitespace position

**row:** `symbol-info-strict-mode-resolves-at-whitespace` · **pri:** `Defer` · **size:** `S`

## Anchors

- `src/RoslynMcp.Host.Stdio/Tools/SymbolTools.cs:158`

## Acceptance

- [ ] Red first: `symbol_info(filePath=src/RoslynMcp.Roslyn/Services/ChangeSignatureAddRemovePreviewBuilder.cs, line=14, column=22, allowAdjacent=false)` returns NotFound; `probe_position` reports `tokenKind: Whitespace` at that position.
- [ ] Probe more whitespace shapes (leading indentation, blank line, trailing trivia) before fixing: only one position was tried.
- [ ] `allowAdjacent=true` keeps returning the adjacent symbol.

## Evidence

- Surface audit 2026-11-20 (server 5.1.1), finding G2-F4: 1/1 at the trailing trivia of the `class` keyword.

## Notes

Current-major screen at d287699a with a byte-equivalent 2158520d standalone product host from the full merged-main gate. In 2025-11-25 and 2026-07-28 a typical C# class declaration at the space immediately after class (line 3, column 22) has probe_position tokenKind Whitespace and stable symbol_info(allowAdjacent=false) returns successful Widget data. Leading indentation and blank lines already return NotFound; the ordinary identifier and allowAdjacent=true controls still return symbols. The complete strict correction changes observed successful symbol payloads to the classified NotFound error at SymbolTools.cs:174–183; this is outside Rule 1, which covers unchanged result shape or an existing refusal DTO, and Rule 2 does not apply. Source sweep found SymbolSearchService.cs:218 as the sole explicit strict production caller of shared SymbolResolver.cs:289–305. Preserve lenient and other resolver callers. Reopen at the next operator-approved major release, with ADR, migration note, exhaustive trailing-trivia and unchanged controls, and before/after raw evidence in both supported eras. Do not implement this row in 5.x.
