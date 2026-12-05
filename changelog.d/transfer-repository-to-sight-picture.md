---
category: Changed
---

- **Changed:** Repository transferred from `darylmcd/Roslyn-Backed-MCP` to `sight-picture/Roslyn-Backed-MCP` (ADR 0048, `docs/decisions/0048-transfer-repository-to-sight-picture-org.md`). The NuGet package id `Darylmcd.RoslynMcp`, the CLI `roslynmcp` and the plugin id `roslyn-mcp@roslyn-mcp-marketplace` are unchanged. **Migration:** the MCP registry name is now `io.github.sight-picture/roslyn-mcp` (a new entry; `io.github.darylmcd/roslyn-mcp` is orphaned), so registry-based clients must switch to the new name. Old GitHub URLs and existing plugin installs keep working through GitHub's redirect.
