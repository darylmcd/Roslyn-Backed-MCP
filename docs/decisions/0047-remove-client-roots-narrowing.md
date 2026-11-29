# ADR 0047 — Remove client-advertised MCP Roots narrowing from path validation

- **Status:** Accepted (2026-11-29)
- **Supersedes:** ADR 0002 Decision 3 (client-advertised `roots/list` and request `narrowingRootPaths` narrowing)
- **Related:** ADR 0002, ADR 0011, ADR 0030

## Context

Under [ADR 0002](0002-configured-sanctioned-root-boundary.md) Decision 3, `ClientRootPathValidator` called `server.RequestRootsAsync` via `LegacyClientRootsNarrowingAdapter` to intersect client-advertised MCP `roots/list` entries with the operator-configured `ROSLYNMCP_SANCTIONED_ROOTS` boundary, and accepted optional `narrowingRootPaths`.

Three issues make client-advertised Roots unsuitable as a server narrowing boundary:

1. **Multi-window / multi-workspace host mismatches:** Hosts that open multiple projects or maintain an unaligned workspace root advertise an unrelated folder over `roots/list`. Valid calls targeting paths inside `ROSLYNMCP_SANCTIONED_ROOTS` were refused with `InvalidArgument` ("The requested path is outside the configured sanctioned-root boundary.").
2. **Protocol deprecation:** The MCP `roots/list` capability is deprecated in protocol `2026-07-28`, and `McpServer.RequestRootsAsync` is marked `[Experimental]` (`MCP9005`) in the ModelContextProtocol SDK.
3. **Reliability and latency:** Querying `roots/list` on path-taking requests added a client RPC round-trip and surfaced `InvalidOperation` transport failures (`Client-roots RPC failure`) even when the configured boundary was valid.

## Decision

1. **`ROSLYNMCP_SANCTIONED_ROOTS` is the sole authoritative path boundary.** `ClientRootPathValidator` validates canonicalized request paths solely against `ConfiguredRootBoundary.GetCanonicalRoots` (and the dual-opt-in `expandSanctionedRoots` sibling-worktree expansion when enabled by both operator configuration and the request).
2. **Remove client-roots and request-narrowing code paths.** Remove `LegacyClientRootsNarrowingAdapter`, `RequestRootsAsync` calls in `src/`, `narrowingRootPaths`, `legacyClientRootPaths`, and `ConfiguredRootBoundary.GetCanonicalNarrowingRoots`. Client-advertised MCP Roots capabilities and `roots/list` responses are ignored on all protocol eras.
3. **Retire the client-roots RPC error row.** Retire the `client-roots RPC failure` fault clause in [docs/product-contract.md](../product-contract.md) (originally introduced in [ADR 0011](0011-v5-major-release-contract.md)). Configured-root canonicalization faults retain `category: "InvalidOperation"`.
4. **Per-workspace isolation model.** Operators who want distinct filesystem boundaries per repository run one server process per trust context with its own `ROSLYNMCP_SANCTIONED_ROOTS`.

## Consequences

- Requests targeting paths inside `ROSLYNMCP_SANCTIONED_ROOTS` succeed even when the connecting MCP client advertises a different workspace folder, no roots, or fails `roots/list`.
- Paths outside `ROSLYNMCP_SANCTIONED_ROOTS` continue to fail closed with `category: "InvalidArgument"`.
- Zero `MCP9005` experimental suppressions for Roots remain in `src/`.
- No fallback, flag, or compatibility shim re-enables client `roots/list` narrowing.
