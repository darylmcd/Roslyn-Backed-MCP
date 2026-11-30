---
category: Changed
---

- **Changed:** NuGet publish now proves release evidence instead of re-running the test suite: `eng/verify-release-evidence.ps1` requires a green unsharded `verify-release-base` run (new `.github/workflows/verify-release-base.yml`, Network tests included) on the bump's exact base commit, a release diff limited to the seven version files, `CHANGELOG.md` additions and consumed fragment deletions, and a green full-route PR `validate` run on the merged release PR head whose tree equals the release commit. `verify-release.ps1 -ReleaseEvidencePath` keeps every non-test gate, the clean build and publish/hash, and the publish job adds an installed-tool `initialize` smoke of the packed version. Rules: `CI_POLICY.md` § Release Evidence.
