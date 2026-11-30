---
category: Maintenance
---

- **Maintenance:** Isolate `/release-cut` Steps 1–5 into a dedicated `.worktrees/release-vX.Y.Z` worktree cut from `origin/main`, record `RELEASE_MERGE_SHA` and the CI-proven PR head `RELEASE_HEAD_TREE` in Step 4, and require ancestry, tree-equality, explicit `RELEASE_MERGE_SHA` anchoring, and peeled remote tag verification in Step 5 (`tests/RoslynMcp.Tests/ReleaseCutSkillContractTests.cs`).
