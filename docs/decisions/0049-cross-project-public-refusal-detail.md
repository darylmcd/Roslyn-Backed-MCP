# ADR 0049 — Author direct cross-project preview refusal details

- **Status:** Accepted (2026-12-04)
- **Related:** [ADR 0041](0041-stable-corrections-and-security-exception.md), [release policy](../release-policy.md#corrections-and-security-removals)

## Context

Four experimental cross-project preview tools can echo caller-supplied type names, destination filenames, or registration document paths in public refusals. The request already gives callers that context. The public response needs to identify the failed operation and explain how to correct it.

## Decision

Author corrective messages at the direct refusal sites used by `move_type_to_project_preview`, `extract_interface_cross_project_preview`, `dependency_inversion_preview`, and `extract_and_wire_interface_preview`. Retain resolved project and namespace context for compiled interface-name conflicts, and retain the existing `workspace_status` guidance for unknown projects.

Keep the existing tool names, error category, exception type, result envelope, and preview-store behavior. Keep `Document not found` in the source-document refusal so stale-workspace recovery can reload and retry it. Both supported MCP response eras carry the corrected message through their existing error envelope.

This is a 5.x minor correction to experimental preview messages. The change also meets ADR 0041 Rule 2 for removal of leaked caller input. Shared linked-preview refusal producers have separate tracked follow-ups.

## Migration

Handle these refusals by tool and error category, and display the correction in the response. Retain request values locally when the UI needs to show the original selection. Use `workspace_status` to identify available projects.
