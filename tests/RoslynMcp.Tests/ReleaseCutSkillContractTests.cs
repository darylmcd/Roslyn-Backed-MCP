using System.Text.RegularExpressions;

namespace RoslynMcp.Tests;

/// <summary>
/// Pins the <c>/release-cut</c> maintainer skill against the implicit-HEAD tagging race,
/// post-merge version-bump re-computation bug, and shared-primary-checkout coupling resolved in
/// HANDOFF R1.
/// </summary>
[TestClass]
public sealed partial class ReleaseCutSkillContractTests
{
    [TestMethod]
    public void ReleaseCutSkill_TagsExplicitMergeShaFromWorktreeWithAncestryAndTreeGuards()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var skillPath = Path.Combine(repositoryRoot, ".claude", "skills", "release-cut", "SKILL.md");
        var skill = File.ReadAllText(skillPath);

        StringAssert.Contains(
            skill,
            "RELEASE_HEAD_TREE",
            "Step 4 must record RELEASE_HEAD_TREE from the CI-proven PR head.");
        StringAssert.Contains(
            skill,
            "RELEASE_MERGE_SHA",
            "Step 4 must record RELEASE_MERGE_SHA and Step 5 must anchor tagging and checkpoint probes to it.");
        StringAssert.Contains(
            skill,
            "merge-base --is-ancestor",
            "Step 5 must verify RELEASE_MERGE_SHA is an ancestor of origin/main before tagging.");
        StringAssert.Contains(
            skill,
            "^{tree}",
            "Step 5 must verify RELEASE_MERGE_SHA's tree equals RELEASE_HEAD_TREE before tagging.");
        StringAssert.Contains(
            skill,
            "ls-remote --tags origin \"refs/tags/v${V}^{}\"",
            "Step 5 and its checkpoint must peel the remote tag to RELEASE_MERGE_SHA.");
        StringAssert.Contains(
            skill,
            ".worktrees/release-v",
            "Steps 1-5 must isolate release cuts into a dedicated worktree rather than the primary checkout.");
        StringAssert.Contains(
            skill,
            "local-only",
            "Step 5 resume must handle an interrupted push where local tag already matches RELEASE_MERGE_SHA.");
        StringAssert.Contains(
            skill,
            "remote-only",
            "Step 5 resume must handle fetching a matching remote-only tag locally without failing.");
        StringAssert.Contains(
            skill,
            "Multiple or conflicting release candidates",
            "Step 1 resume must fail closed when multiple/conflicting in-flight release candidates exist.");
        StringAssert.Contains(
            skill,
            "Test-AllowedBumpWorktreeState",
            "Step 1 and Step 4 must enforce cleanliness or the exact /bump file allowlist on resumed worktrees.");
        StringAssert.Contains(
            skill,
            "fetch --no-tags origin main",
            "Step 1 and Step 5 must pass --no-tags when fetching origin/main so tag resume states stay isolated.");
        StringAssert.Contains(
            skill,
            "ls-remote --tags origin \"refs/tags/v$V\" \"refs/tags/v${V}^{}\"",
            "Step 5 must run a single pinned ls-remote query before deciding tag actions.");
        StringAssert.Contains(
            skill,
            "remote tag query failed",
            "Step 5 must fail closed on non-zero ls-remote exit code rather than treating query failure as missing tag.");
        Assert.IsFalse(
            skill.Contains("git -C $WORKTREE add -A", StringComparison.Ordinal),
            "Step 4 must never sweep dirty files with git add -A; only explicit verified /bump paths may be staged.");

        var bumpResolveIndex = skill.IndexOf("incomplete release candidates before bumping", StringComparison.Ordinal);
        var computeBumpIndex = skill.IndexOf("compute `$V` by bumping `$originVersion`", StringComparison.Ordinal);
        Assert.IsTrue(bumpResolveIndex >= 0 && computeBumpIndex > bumpResolveIndex,
            "Step 1 must resolve any open/merged incomplete release checkpoint before computing a new bump from origin/main.");

        Assert.IsFalse(
            skill.Contains("cd \"$(git -C .worktrees", StringComparison.Ordinal),
            "Step 4 must use consistent PowerShell paths without nested .worktrees/... or mixed bash syntax.");

        var tagMatches = GitTagAnnotatedRegex().Matches(skill);
        Assert.IsNotEmpty(tagMatches, "Expected explicit git tag -a invocation in Step 5.");
        foreach (Match match in tagMatches)
        {
            StringAssert.Contains(
                match.Value,
                "RELEASE_MERGE_SHA",
                $"Every `git tag -a` in release-cut SKILL.md must pass $RELEASE_MERGE_SHA explicitly, found: {match.Value}");
        }

        var fetchMatches = GitFetchRegex().Matches(skill);
        Assert.IsNotEmpty(fetchMatches, "Expected git fetch invocations in release-cut SKILL.md.");
        foreach (Match match in fetchMatches)
        {
            StringAssert.Contains(
                match.Value,
                "--no-tags",
                $"Every `git fetch` in release-cut SKILL.md must pass --no-tags so tag resume states stay isolated, found: {match.Value}");
        }
    }

    [TestMethod]
    public void ReleaseCutSkill_GatesBumpMergeAndTagOnReleaseEvidence()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var skill = File.ReadAllText(Path.Combine(repositoryRoot, ".claude", "skills", "release-cut", "SKILL.md"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        int Section(string heading)
        {
            var index = skill.IndexOf(heading, StringComparison.Ordinal);
            Assert.IsTrue(index >= 0, $"Heading '{heading}' was not found.");
            return index;
        }

        var step1 = Section("### Step 1: Preflight");
        var step2 = Section("### Step 2: Bump");
        var step3 = Section("### Step 3: Verify");
        var step4 = Section("### Step 4: Ship");
        var step5 = Section("### Step 5: Tag");
        var step6 = Section("### Step 6: Reinstall");

        // C1: the base proof runs in preflight, before any bump edit.
        var baseRun = skill.IndexOf("-Check BaseRun", step1, StringComparison.Ordinal);
        Assert.IsTrue(baseRun > step1 && baseRun < step2, "Step 1 must prove the release base before Step 2 bumps.");
        StringAssert.Contains(skill[step1..step2], "gh workflow run verify-release-base.yml");

        // C3: consumed fragments are judged on the release tree; the suite is not a release gate.
        var step3Text = skill[step3..step4];
        StringAssert.Contains(step3Text, "eng/verify-breaking-version-bump.ps1 -RequireConsumedFragments");
        StringAssert.Contains(step3Text, "Optional diagnosis only.");

        // C2: the release-only diff and the unmoved base are checked before the merge.
        var step4Text = skill[step4..step5];
        foreach (var block in new[] { step4Text[..step4Text.IndexOf("**Record exact PR head tree", StringComparison.Ordinal)], step4Text[step4Text.IndexOf("fall back to the manual sequence", StringComparison.Ordinal)..] })
        {
            var diff = block.IndexOf("-Check ReleaseDiff -BaseSha $RELEASE_BASE_SHA -ReleaseSha $RELEASE_HEAD_SHA", StringComparison.Ordinal);
            var unmoved = block.IndexOf("-ne $RELEASE_BASE_SHA", StringComparison.Ordinal);
            Assert.IsTrue(diff >= 0 && unmoved > diff, "Each Step 4 path must check the release diff, then that origin/main is still the proven base.");
            var merge = block.IndexOf("gh pr merge $prNumber", StringComparison.Ordinal);
            Assert.IsTrue(merge < 0 || merge > unmoved, "The merge call must follow both evidence gates.");
        }

        // C4: the tag is created only after the checker publish runs accepts the merge commit.
        var publication = skill.IndexOf("-Check Publication -Repository $REPO -ReleaseSha $RELEASE_MERGE_SHA", step5, StringComparison.Ordinal);
        var tagCreate = skill.IndexOf("tag -a \"v$V\" $RELEASE_MERGE_SHA", step5, StringComparison.Ordinal);
        Assert.IsTrue(publication > step5 && tagCreate > publication && tagCreate < step6,
            "Step 5 must prove the publication evidence before creating or pushing the tag.");
    }

    [GeneratedRegex(@"git\b[^\r\n]*\btag\s+-a\b[^\r\n]*")]
    private static partial Regex GitTagAnnotatedRegex();

    [GeneratedRegex(@"git\b[^`\r\n]*\bfetch\b[^`\r\n]*")]
    private static partial Regex GitFetchRegex();
}
