# install-layer-verifier-missing-cache-manifest — Require the installed cache manifest

**row:** `install-layer-verifier-missing-cache-manifest` · **pri:** `Medium` · **size:** `S` · **verified:** `bfb8ab63bdce9ea6840fc4792b14275673a63b0a`

## Anchors

- `eng/verify-install-layers.ps1:115–130`
- `tests/RoslynMcp.Tests/InstallLayerRefreshContractTests.cs`
- `.claude/skills/release-cut/SKILL.md:60`

## Acceptance

- [ ] The release verifier reports the Layer 2 manifest as missing or unverifiable and exits nonzero when an expected-version directory cannot prove its installed manifest version. Retain genuine matching, stale-tool, stale-cache, and failed-tool-query controls and diagnostics.
- [ ] An isolated real-script regression starts with a disposable matching directory and no manifest, observes the old false success, then observes the expected failure. Also qualify manifest path that is not a file and read/parse/version failures, keeping independent Layer 1 evidence where applicable.

## Evidence

- L1, pre-existing, P2. On exact `99474fbf79baef179956977650eea2ade9a5d49f`, a new scratch cache containing only an empty `5.2.0/` directory, supplied to the actual verifier with `-ExpectedVersion 5.2.0 -Layer1Version 5.2.0`, exited 0 and printed `Install layers current at 5.2.0: Layer 1 (global tool) and Layer 2 (plugin cache).` Release-cut Step 6 treats exit 0 as proof to skip refresh. No real installed plugin or tool was used or changed.
- Independent from the updater’s stale-cache prune race. This is maintainer release verification and has no MCP wire surface.
