# ADR 0048 — Transfer the repository to the `sight-picture` GitHub organization

- **Status:** Accepted (2026-12-04)
- **Related:** ADR 0011, `docs/release-policy.md`

## Context

The repository moved from the personal account `darylmcd` to the `sight-picture` organization (transferred 2026-12-04). Three published identities were bound to the old owner:

1. The nuget.org trusted-publishing policy for `Darylmcd.RoslynMcp` (GitHub owner, repo and workflow file).
2. The MCP registry namespace `io.github.darylmcd/roslyn-mcp`. `mcp-publisher login github-oidc` only proves `io.github.<repo owner>/*`.
3. Repository URLs in the plugin, marketplace, package and registry manifests.

## Decision

1. **NuGet package id stays `Darylmcd.RoslynMcp`.** The id belongs to the maintainer's nuget.org account and renaming it would break every `dotnet tool` and `dnx` install. Only the trusted-publishing policy changes: owner `sight-picture`, repo `Roslyn-Backed-MCP`, workflow `publish-nuget.yml`. `NuGet/login` keeps `user: darylmcd` (a nuget.org profile, not a GitHub owner).
2. **MCP registry name becomes `io.github.sight-picture/roslyn-mcp`.** This is a new registry entry. The `io.github.darylmcd/roslyn-mcp` entry is not updated again and is orphaned.
3. **Plugin and marketplace ids are unchanged** (`roslyn-mcp@roslyn-mcp-marketplace`). Manifest and doc URLs point to `sight-picture/Roslyn-Backed-MCP`. GitHub redirects keep old clone URLs and existing marketplace installs working.
4. **Author identity is unchanged:** `Authors`, plugin `author`, `LICENSE` copyright and maintainer detection (`gh api user --jq .login == darylmcd`) still name the maintainer.

## Consequences

- Release after this change is the first publish under the new owner: it needs the new nuget.org policy and verifies the registry OIDC login for `io.github.sight-picture/*`.
- Registry consumers pinned to `io.github.darylmcd/roslyn-mcp` must switch to the new name (see the `CHANGELOG.md` migration note).
- Never create a repository named `Roslyn-Backed-MCP` under `darylmcd`: it would break the GitHub redirect.
