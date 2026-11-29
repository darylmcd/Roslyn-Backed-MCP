---
category: Added
---

- **Added:** `ROSLYNMCP_SANCTIONED_ROOTS` is now the sole enforced filesystem boundary: client-advertised MCP `roots/list` roots and `narrowingRootPaths` no longer narrow configured roots (see ADR 0047). **Migration:** client-advertised MCP Roots are ignored on all protocol eras, and the `client-roots RPC failure` fault case is retired from `docs/product-contract.md` (configured-root canonicalization faults still return `InvalidOperation`). Operators isolating multiple repositories must run one server process per trust context with its own `ROSLYNMCP_SANCTIONED_ROOTS`.
