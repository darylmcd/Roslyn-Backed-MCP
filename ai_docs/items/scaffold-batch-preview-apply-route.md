# scaffold-batch-preview-apply-route — Redeem scaffold tokens in their store

**row:** `scaffold-batch-preview-apply-route` · **pri:** `Medium` · **size:** `M` · **deps:** `preview-store-explicit-internal-state`

## Anchors

- `src/RoslynMcp.Roslyn/Services/BatchTestScaffolder.cs:236`
- `src/RoslynMcp.Host.Stdio/Tools/OrchestrationTools.cs:94-114`
- `src/RoslynMcp.Host.Stdio/Tools/ScaffoldingTools.cs:62-67`
- `src/RoslynMcp.Host.Stdio/Tools/ScaffoldingTools.cs:314-336`
- `tests/RoslynMcp.Tests/ToolDispatchTests.cs`

## Acceptance

- [ ] `scaffold_test_batch_preview` advertises `scaffold_test_apply`, which redeems its token from the correct store and persists the complete generated-file set.
- [ ] Preserve explicit per-file truncation, producer provenance and generation safety through preview creation and apply; reject unsafe previews before file effects. Atomic preview safety is a prerequisite.
- [ ] The wrong composite apply tool gives the typed `scaffold_test_apply` correction without consuming the token, calling the apply service or falsely reporting reload.
- [ ] Red-first wire tests apply through the advertised route, verify generated files and encoding, and retain exact public-refusal and service-not-called assertions across all affected route-binding tests.
- [ ] Re-vet after both preview safety and the shared refusal guard land; pin the refusal inventory decrease and run the required full producer and cold review.

## Evidence

- Parent `preview-token-store-mismatch-false-stale`: BatchTestScaffolder stores in `IPreviewStore` while `apply_composite` looks in `ICompositePreviewStore`.

- The previous `apply_composite_preview` spelling belongs to the [pre-v5 binding](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/8073746cd9ca2e92d95d62bc848371da1a217094/src/RoslynMcp.Host.Stdio/Tools/OrchestrationTools.cs). ADR 0011 documents its replacement.

## Context

- Distinct from descriptions of other producers, fork replay, and consumed-token lifecycle.

2026-10-09 source re-vet at 1dd9a62c63e4277ac02ae793415436552ac668a5:
- `BatchTestScaffolder.cs:232-236` computes display changes, then stores through the untagged overload. The proposed changes-aware overload is insufficient for per-file truncation.
- `DiffGenerator.cs:85,98-113` retains the omitted-hunk marker but returns only a string; `SolutionDiffHelper.cs:99,57-64` can accept that short string below the aggregate cap.
- `PreviewStore.cs:166` uses `diffTruncated: ContainsTruncatedSentinel(changes)`; lines169-178 check only `change.FilePath` against `SolutionDiffHelper.TruncatedSentinelFilePath`. Per-file-only omission therefore stores false; `RefactoringService.cs:339-341,356-363` can persist the complete unseen snapshot.
- Require existing `preview-store-explicit-internal-state` before the complete route fix; no marker scanning, safety defaults, dropping interface shim or duplicated generation logic.
- Require existing `tool-refusal-public-message-guard` for its planned inventory asset. Remove only the converted shared-refusal record when that guard is present; re-vet after both predecessors land.
- Same-mechanism test companions: `ExtractionApplyRouteBindingTests.cs:61,166-167`, `PreviewRouteBindingEditingTests.cs:46,106`, `PreviewRouteBindingFileOpsTests.cs:69,156`. Keep exact public refusal assertions and service-not-called checks; preserve BCL mapping-exhaustiveness checks.
- Static source/semantic evidence only; no runtime regression, build or full gate claimed for scaffolding.

## Notes

Surface audit 2026-11-20 (server 5.1.1): scaffold_test_batch_preview's description says "apply via apply_composite", but its token was redeemed by preview_multi_file_edit_apply (3 files applied, compile clean). apply_composite was not tried with that token.
