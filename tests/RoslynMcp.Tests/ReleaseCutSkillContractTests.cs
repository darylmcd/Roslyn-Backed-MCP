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

        var bumpResolveIndex = skill.IndexOf("incomplete release before bumping", StringComparison.Ordinal);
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
    }

    [GeneratedRegex(@"git\b[^\r\n]*\btag\s+-a\b[^\r\n]*")]
    private static partial Regex GitTagAnnotatedRegex();
}
