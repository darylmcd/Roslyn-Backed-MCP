# release-evidence-git-blob-byte-fidelity — Preserve Git blob bytes in release evidence

**row:** `release-evidence-git-blob-byte-fidelity` · **pri:** `High` · **size:** `S`

## Anchors

- `eng/verify-release-evidence.ps1:115`
- `eng/verify-release-evidence.ps1:287`
- `tests/RoslynMcp.Tests/ReleaseEvidenceContractTests.cs`

## Acceptance

- [ ] Read committed release files without line reconstruction, truncation, or argument-boundary loss. Preserve all bytes needed for strict UTF-8 and exact release-only comparison, including blank lines, CRLF, a missing terminal newline, a BOM when present, and repo paths containing spaces.
- [ ] Use the existing check path with a real temporary Git repository. Observe a deterministic intended failure on unchanged source, then preserve legitimate version-only changes and reject unrelated changes on the repaired head. Keep all existing trusted-run, title, version and release-only checks.
- [ ] Qualify Linux and Windows behavior. Required hosted CI must pass the exact repair head before refreshing or merging PR #2261.

## Evidence

- L0, pre-existing, P1, I4. PR #2261 Linux shard 2 reported `Publication_RequiresEveryPieceOfTrustedEvidenceAsync` failing on the bad-title fixture before the title check, with `Release diff edits .claude-plugin/marketplace.json beyond its version fields`. Run 47489752045, job 145579570082. The interface diff does not edit the release verifier or test.
- Exact unchanged `e127ac9f` Linux probe using the committed script, Git and PowerShell returned different bytes for committed multiline UTF-8 control text. Expected `68C3A96C6C6F0D0A0D0A6C617374`; observed `68C3A96C6C6F0A6C6173740A`. `Get-FileAtCommit` uses `Start-Process -RedirectStandardOutput`; Unix PowerShell line events reconstruct the emitted text. Fifteen ReleaseDiff checks of the same valid release fixture and 250 reads of its marketplace blobs did not reproduce the exact hosted false refusal. The verified defect and the intermittent hosted symptom remain separate evidence.
