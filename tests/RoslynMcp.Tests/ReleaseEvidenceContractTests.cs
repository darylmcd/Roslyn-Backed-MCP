using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Executes eng/verify-release-evidence.ps1 against throwaway Git repositories and a fake
/// <c>gh api</c>, so every refusal the publish path relies on (operator decision D8-B,
/// conditions C1, C2 and C4) is proven to fire, and a valid release is proven to pass.
/// </summary>
[TestClass]
public sealed class ReleaseEvidenceContractTests
{
    private const string Repository = "owner/repo";
    private const int PullRequestNumber = 7;
    private const string HeadBranch = "release/v1.1.0";
    private const string MarketplacePath = ".claude-plugin/marketplace.json";
    private const long BaseRunId = 501;
    private const long ValidateRunId = 601;

    private static readonly string[] VersionFiles =
    [
        "Directory.Build.props",
        ".claude-plugin/plugin.json",
        MarketplacePath,
        "manifest.json",
        ".claude-plugin/mcp.json",
        ".claude-plugin/server.json",
    ];

    [TestMethod]
    [TestCategory("Process")]
    public async Task ReleaseDiff_AcceptsOnlyAVersionAndConsumedFragmentBumpAsync()
    {
        var cases = new DiffCase[]
        {
            new("valid bump", _ => { }, null),
            new("extra source edit", work => File.AppendAllText(Path.Combine(work, "src", "Code.cs"), "// edit\n"), "M src/Code.cs"),
            new("added file", work => File.WriteAllText(Path.Combine(work, "src", "New.cs"), "class New {}\n"), "A src/New.cs"),
            new(
                "fragment renamed instead of deleted",
                work => File.WriteAllText(Path.Combine(work, "changelog.d", "fix-a-renamed.md"), FragmentText),
                "renames and copies are not release edits"),
            new(
                "version file edited beyond its version field",
                work => File.WriteAllText(
                    Path.Combine(work, "manifest.json"),
                    File.ReadAllText(Path.Combine(work, "manifest.json")).Replace("\"description\": \"d\"", "\"description\": \"e\"", StringComparison.Ordinal)),
                "edits manifest.json beyond its version fields"),
            new(
                "changelog line rewritten",
                work => File.WriteAllText(
                    Path.Combine(work, "CHANGELOG.md"),
                    File.ReadAllText(Path.Combine(work, "CHANGELOG.md")).Replace("- old entry", "- rewritten entry", StringComparison.Ordinal)),
                "removes or rewrites existing CHANGELOG.md lines"),
            new(
                "version file left unbumped",
                work => File.WriteAllText(
                    Path.Combine(work, ".claude-plugin", "plugin.json"),
                    File.ReadAllText(Path.Combine(work, ".claude-plugin", "plugin.json")).Replace("1.1.0", "1.0.0", StringComparison.Ordinal)),
                "missing version edit: .claude-plugin/plugin.json"),
            new("fragment README deleted", work => File.Delete(Path.Combine(work, "changelog.d", "README.md")), "D changelog.d/README.md"),
        };

        foreach (var testCase in cases)
        {
            var repo = await CreateRepositoryAsync(testCase.MutateRelease);
            try
            {
                var result = await RunEvidenceAsync(repo, null, "-Check", "ReleaseDiff", "-BaseSha", repo.BaseSha, "-ReleaseSha", repo.HeadSha);
                AssertOutcome(testCase.Name, result, testCase.ExpectedRefusal);
            }
            finally
            {
                TestFixtureFileSystem.DeleteDirectoryIfExists(repo.Root);
            }
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    [DataRow("spaced checkout", null)]
    [DataRow("CRLF normalized", "edits .claude-plugin/marketplace.json beyond its version fields")]
    [DataRow("blank line removed", "edits .claude-plugin/marketplace.json beyond its version fields")]
    [DataRow("final newline added", "edits .claude-plugin/marketplace.json beyond its version fields")]
    [DataRow("BOM removed", "edits .claude-plugin/marketplace.json beyond its version fields")]
    [DataRow("canonically equivalent Unicode edit", "edits .claude-plugin/marketplace.json beyond its version fields")]
    [DataRow("malformed UTF-8", "is not valid UTF-8")]
    public async Task ReleaseDiff_ComparesExactUtf8GitBlobsAsync(string scenario, string? expectedRefusal)
    {
        const string BaseText = "\uFEFF{\r\n\r\n  \"plugins\": [{ \"name\": \"caf\u00E9\", \"version\": \"1.0.0\" }]\r\n}";
        var releaseText = BaseText.Replace("1.0.0", "1.1.0", StringComparison.Ordinal);
        releaseText = scenario switch
        {
            "CRLF normalized" => releaseText.Replace("\r\n", "\n", StringComparison.Ordinal),
            "blank line removed" => releaseText.Replace("\r\n\r\n", "\r\n", StringComparison.Ordinal),
            "final newline added" => releaseText + "\r\n",
            "BOM removed" => releaseText[1..],
            "canonically equivalent Unicode edit" => releaseText.Replace("\u00E9", "e\u0301", StringComparison.Ordinal),
            _ => releaseText,
        };
        var baseBytes = Encoding.UTF8.GetBytes(BaseText);
        var releaseBytes = Encoding.UTF8.GetBytes(releaseText);
        if (scenario == "malformed UTF-8")
        {
            baseBytes = [.. baseBytes, 0xFF];
            releaseBytes = [.. releaseBytes, 0xFF];
        }

        var repo = await CreateRepositoryAsync(
            _ => { },
            marketplace: new MarketplaceBlobs(baseBytes, releaseBytes, UseSpacedCheckout: scenario == "spaced checkout"));
        try
        {
            var result = await RunEvidenceAsync(repo, null, "-Check", "ReleaseDiff", "-BaseSha", repo.BaseSha, "-ReleaseSha", repo.HeadSha);
            AssertOutcome(scenario, result, expectedRefusal);
            if (scenario == "malformed UTF-8")
            {
                StringAssert.Contains(Collapse(result.AllOutput), $"{repo.BaseSha}:{MarketplacePath}");
            }
            if (expectedRefusal is null)
            {
                StringAssert.Contains(result.AllOutput, "is release-only: 1.0.0 -> 1.1.0, 1 consumed fragment(s).");
            }
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(repo.Root);
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task ReleaseDiff_RefusesAVersionThatDoesNotAdvanceAsync()
    {
        var repo = await CreateRepositoryAsync(_ => { });
        try
        {
            // Reversed: the "release" is the older version.
            var result = await RunEvidenceAsync(repo, null, "-Check", "ReleaseDiff", "-BaseSha", repo.HeadSha, "-ReleaseSha", repo.BaseSha);
            AssertOutcome("reversed range", result, "does not descend from base");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(repo.Root);
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task Publication_RequiresEveryPieceOfTrustedEvidenceAsync()
    {
        var cases = new PublicationCase[]
        {
            new("valid release", null),
            new("valid release with matching tag", null, Tag: "v1.1.0"),
            new("tag peels to another commit", "peels to", Tag: "v1.1.0", TagBase: true),
            new("tag names another version", "does not name release version", Tag: "v1.2.0"),
            new("base run from another workflow", "No trusted green verify-release-base run",
                Api: api => api.BaseRun["path"] = ".github/workflows/ci.yml"),
            new("base run from a fork", "No trusted green verify-release-base run",
                Api: api => api.BaseRun["head_repository"] = new JsonObject { ["full_name"] = "fork/repo" }),
            new("base run for another SHA", "No trusted green verify-release-base run",
                Api: api => api.BaseRun["head_sha"] = new string('a', 40)),
            new("base run on a feature branch", "No trusted green verify-release-base run",
                Api: api => api.BaseRun["head_branch"] = "feature"),
            new("base run from a pull request", "No trusted green verify-release-base run",
                Api: api => api.BaseRun["event"] = "pull_request"),
            new("base run failed", "No trusted green verify-release-base run",
                Api: api => api.BaseRun["conclusion"] = "failure"),
            new("base suite skipped because already proven elsewhere", "No trusted green verify-release-base run",
                Api: api => api.BaseJob["conclusion"] = "skipped"),
            new("base verify step did not pass", "No trusted green verify-release-base run",
                Api: api => api.BaseStep["conclusion"] = "skipped"),
            new("base proof missing", "No trusted green verify-release-base run",
                Api: api => api.BaseRuns.Clear()),
            new("validate failed", "No trusted green full-route ci.yml validate run",
                Api: api => api.Job("validate")["conclusion"] = "failure"),
            new("validate ran the docs route", "No trusted green full-route ci.yml validate run",
                Api: api => api.Job("quality")["conclusion"] = "skipped"),
            new("validate leg failed", "No trusted green full-route ci.yml validate run",
                Api: api => api.Job("validate-leg (linux-1-of-5)")["conclusion"] = "failure"),
            new("validate from another workflow", "No trusted green full-route ci.yml validate run",
                Api: api => api.ValidateRun["path"] = ".github/workflows/evil.yml"),
            new("validate on another branch", "No trusted green full-route ci.yml validate run",
                Api: api => api.ValidateRun["head_branch"] = "other"),
            new("validate missing", "No trusted green full-route ci.yml validate run",
                Api: api => api.ValidateRuns.Clear()),
            new("pull request from a fork", "same-repository pull request",
                Api: api => api.Pull["head"]!["repo"] = new JsonObject { ["full_name"] = "fork/repo" }),
            new("pull request not merged", "same-repository pull request",
                Api: api => api.Pull["merged_at"] = null),
            new("pull request merged elsewhere", "same-repository pull request",
                Api: api => api.Pull["merge_commit_sha"] = new string('b', 40)),
            new("pull request title is not the release", "is not 'release: v1.1.0'",
                Api: api => api.Pull["title"] = "chore: something"),
            new("reviewed head moved after review", "head moved",
                Api: api => api.Pull["head"]!["sha"] = new string('c', 40)),
            new("merged tree differs from the reviewed head", "differs from reviewed pull request", DivergentHead: true),
            new("release commit not on main", "is not on origin/main", OffMain: true),
        };

        foreach (var testCase in cases)
        {
            var repo = await CreateRepositoryAsync(_ => { }, testCase.DivergentHead, testCase.OffMain);
            try
            {
                if (testCase.Tag is not null)
                {
                    await GitAsync(repo.Work, "tag", testCase.Tag, testCase.TagBase ? repo.BaseSha : repo.ReleaseSha);
                }

                var api = FakeApi.Create(repo);
                testCase.Api?.Invoke(api);
                var evidencePath = Path.Combine(repo.Root, "evidence.json");
                var arguments = new List<string>
                {
                    "-Check", "Publication", "-Repository", Repository, "-ReleaseSha", repo.ReleaseSha, "-EvidencePath", evidencePath,
                };
                if (testCase.Tag is not null)
                {
                    arguments.AddRange(["-ReleaseTag", testCase.Tag]);
                }

                var result = await RunEvidenceAsync(repo, api, [.. arguments]);
                AssertOutcome(testCase.Name, result, testCase.ExpectedRefusal);
                if (testCase.ExpectedRefusal is null)
                {
                    var record = JsonNode.Parse(await File.ReadAllTextAsync(evidencePath))!;
                    Assert.AreEqual("roslyn-mcp-release-evidence/1", (string?)record["schema"], testCase.Name);
                    Assert.AreEqual(repo.ReleaseSha, (string?)record["releaseSha"], testCase.Name);
                    Assert.AreEqual(await GitLineAsync(repo.Work, "rev-parse", repo.ReleaseSha + "^{tree}"), (string?)record["releaseTree"], testCase.Name);
                    Assert.AreEqual(repo.BaseSha, (string?)record["baseSha"], testCase.Name);
                    Assert.AreEqual("1.1.0", (string?)record["releaseVersion"], testCase.Name);
                    Assert.AreEqual(ValidateRunId, (long?)record["validateRunId"], testCase.Name);
                    Assert.AreEqual(BaseRunId, (long?)record["baseRunId"], testCase.Name);
                }
                else
                {
                    Assert.IsFalse(File.Exists(evidencePath), $"{testCase.Name}: a refused release must not leave a proof record.");
                }
            }
            finally
            {
                TestFixtureFileSystem.DeleteDirectoryIfExists(repo.Root);
            }
        }
    }

    [TestMethod]
    public void BaseWorkflow_RunsTheUnshardedPublishShapeOnceAndOnlyOnMain()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var workflow = ReadNormalized(Path.Combine(repositoryRoot, ".github", "workflows", "verify-release-base.yml"));
        var script = ReadNormalized(Path.Combine(repositoryRoot, "eng", "verify-release-evidence.ps1"));

        // Triggers: the schedule and explicit dispatch only; never pull_request or push.
        var triggers = workflow[workflow.IndexOf("\non:\n", StringComparison.Ordinal)..workflow.IndexOf("\nconcurrency:", StringComparison.Ordinal)];
        StringAssert.Contains(triggers, "  schedule:\n");
        StringAssert.Contains(triggers, "  workflow_dispatch:\n");
        Assert.IsFalse(triggers.Contains("pull_request", StringComparison.Ordinal) || triggers.Contains("push", StringComparison.Ordinal));

        StringAssert.Contains(workflow, "if [ \"$RUN_REF\" != \"refs/heads/main\" ]; then");
        StringAssert.Contains(workflow, "./eng/verify-release-evidence.ps1 -Check BaseRun -BaseSha $env:GITHUB_SHA");
        StringAssert.Contains(workflow, "    needs: existing-proof\n    if: needs.existing-proof.outputs.proven != 'true'\n");

        // The evidence reader looks for this exact job and step; a rename would make every
        // base unprovable, so both names are pinned on both sides.
        StringAssert.Contains(script, "$script:BaseJobName = 'verify-release-base'");
        StringAssert.Contains(workflow, "  verify-release-base:\n    name: verify-release-base\n");
        const string StepName = "Verify release build (unsharded, no coverage, network)";
        StringAssert.Contains(script, $"$script:BaseStepName = '{StepName}'");
        var step = GetStep(workflow, StepName);
        StringAssert.Contains(step, "run: ./eng/verify-release.ps1 -Configuration Release -NoCoverage\n");
        foreach (var excluded in new[] { "ExcludeNetworkTests", "RequireConsumedFragments", "TestShard", "DocsTier" })
        {
            Assert.IsFalse(step.Contains(excluded, StringComparison.Ordinal), $"The base run must not pass {excluded}.");
        }
    }

    private const string FragmentText = "---\ncategory: Fixed\n---\n\n- **Fixed:** a.\n";

    private static async Task<FixtureRepository> CreateRepositoryAsync(
        Action<string> mutateRelease,
        bool divergentHead = false,
        bool offMain = false,
        MarketplaceBlobs? marketplace = null)
    {
        var root = Path.Combine(TestTempRoot.Current, nameof(ReleaseEvidenceContractTests), Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, marketplace?.UseSpacedCheckout == true ? "work with spaces" : "work");
        var origin = Path.Combine(root, "origin.git");
        Directory.CreateDirectory(work);
        await GitAsync(root, "init", "--quiet", "--bare", origin);
        await GitAsync(root, "init", "--quiet", "-b", "main", work);

        // Hosted Windows temp roots are deep enough that loose objects written during a push or
        // fetch (objects/tmp_objdir-incoming-*/xx/<38 hex>) pass MAX_PATH; both repositories need
        // long-path support because the receiving side writes those objects.
        await GitAsync(root, "--git-dir", origin, "config", "core.longpaths", "true");
        await GitAsync(work, "config", "core.longpaths", "true");
        await GitAsync(work, "config", "user.email", "fixture@example.invalid");
        await GitAsync(work, "config", "user.name", "fixture");
        await GitAsync(work, "config", "commit.gpgsign", "false");
        await GitAsync(work, "config", "core.autocrlf", "false");
        await GitAsync(work, "remote", "add", "origin", origin);

        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        Directory.CreateDirectory(Path.Combine(work, "eng"));
        File.Copy(Path.Combine(repositoryRoot, "eng", "verify-release-evidence.ps1"), Path.Combine(work, "eng", "verify-release-evidence.ps1"));
        WriteBaseFiles(work, marketplace?.Base);
        await CommitAllAsync(work, "base");
        var baseSha = await GitLineAsync(work, "rev-parse", "HEAD");
        if (marketplace is not null)
        {
            await AssertCommittedMarketplaceAsync(work, baseSha);
        }

        await GitAsync(work, "checkout", "--quiet", "-b", HeadBranch);
        Bump(work, marketplace?.Release);
        mutateRelease(work);
        await CommitAllAsync(work, "release: v1.1.0");
        var headSha = await GitLineAsync(work, "rev-parse", "HEAD");
        if (marketplace is not null)
        {
            await AssertCommittedMarketplaceAsync(work, headSha);
        }

        await GitAsync(work, "checkout", "--quiet", "main");
        await GitAsync(work, "merge", "--quiet", "--squash", HeadBranch);
        if (divergentHead)
        {
            File.AppendAllText(Path.Combine(work, "CHANGELOG.md"), "- added while merging\n");
        }
        await CommitAllAsync(work, $"release: v1.1.0 (#{PullRequestNumber})");
        var releaseSha = await GitLineAsync(work, "rev-parse", "HEAD");

        await GitAsync(work, "push", "--quiet", "origin", $"{headSha}:refs/pull/{PullRequestNumber}/head");
        await GitAsync(work, "push", "--quiet", "origin", (offMain ? baseSha : releaseSha) + ":refs/heads/main");
        await GitAsync(work, "fetch", "--quiet", "origin");
        return new FixtureRepository(root, work, baseSha, headSha, releaseSha);
    }

    private static void WriteBaseFiles(string work, byte[]? marketplace)
    {
        void Write(string relative, string text)
        {
            var path = Path.Combine(work, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        Write("Directory.Build.props", "<Project>\n  <PropertyGroup>\n    <Version>1.0.0</Version>\n  </PropertyGroup>\n</Project>\n");
        Write(".claude-plugin/plugin.json", "{\n  \"name\": \"x\",\n  \"version\": \"1.0.0\",\n  \"description\": \"d\"\n}\n");
        if (marketplace is null)
        {
            Write(MarketplacePath, "{\n  \"plugins\": [\n    {\n      \"name\": \"x\",\n      \"version\": \"1.0.0\"\n    }\n  ]\n}\n");
        }
        else
        {
            File.WriteAllBytes(Path.Combine(work, MarketplacePath), marketplace);
        }
        Write("manifest.json", "{\n  \"name\": \"x\",\n  \"version\": \"1.0.0\",\n  \"description\": \"d\"\n}\n");
        Write(".claude-plugin/mcp.json", "{\n  \"args\": [\n    \"Darylmcd.RoslynMcp@1.0.0\",\n    \"--source\"\n  ]\n}\n");
        Write(".claude-plugin/server.json", "{\n  \"version\": \"1.0.0\",\n  \"packages\": [\n    {\n      \"version\": \"1.0.0\"\n    }\n  ]\n}\n");
        Write("CHANGELOG.md", "# Changelog\n\n## [Unreleased]\n\n## [1.0.0] - 2026-01-01\n\n- old entry\n");
        Write("changelog.d/README.md", "# fragments\n");
        Write("changelog.d/fix-a.md", FragmentText);
        Write("src/Code.cs", "class Code {}\n");
    }

    private static void Bump(string work, byte[]? marketplace)
    {
        foreach (var relative in VersionFiles)
        {
            var path = Path.Combine(work, relative.Replace('/', Path.DirectorySeparatorChar));
            if (relative == MarketplacePath && marketplace is not null)
            {
                File.WriteAllBytes(path, marketplace);
            }
            else
            {
                File.WriteAllText(path, File.ReadAllText(path).Replace("1.0.0", "1.1.0", StringComparison.Ordinal));
            }
        }

        var changelog = Path.Combine(work, "CHANGELOG.md");
        File.WriteAllText(changelog, File.ReadAllText(changelog).Replace(
            "## [Unreleased]\n\n",
            "## [Unreleased]\n\n## [1.1.0] - 2026-02-01\n\n### Fixed\n\n- **Fixed:** a.\n\n",
            StringComparison.Ordinal));
        File.Delete(Path.Combine(work, "changelog.d", "fix-a.md"));
    }

    private static async Task AssertCommittedMarketplaceAsync(string work, string commit)
    {
        var workingBlob = await GitLineAsync(work, "hash-object", "--no-filters", MarketplacePath);
        var committedBlob = await GitLineAsync(work, "rev-parse", $"{commit}:{MarketplacePath}");
        Assert.AreEqual(workingBlob, committedBlob, $"Fixture must commit the exact bytes of {MarketplacePath}.");
    }

    private static async Task CommitAllAsync(string work, string message)
    {
        await GitAsync(work, "add", "-A");
        await GitAsync(work, "commit", "--quiet", "-m", message);
    }

    private static async Task GitAsync(string workingDirectory, params string[] arguments)
    {
        var result = await PwshScriptRunner.RunExecutableAsync("git", arguments, environment: null, workingDirectory, TimeSpan.FromSeconds(30), description: "git");
        Assert.AreEqual(0, result.ExitCode, $"git {string.Join(' ', arguments)}: {result.StdOut}{result.StdErr}");
    }

    private static async Task<string> GitLineAsync(string workingDirectory, params string[] arguments)
    {
        var result = await PwshScriptRunner.RunExecutableAsync("git", arguments, environment: null, workingDirectory, TimeSpan.FromSeconds(30), description: "git");
        Assert.AreEqual(0, result.ExitCode, $"git {string.Join(' ', arguments)}: {result.StdErr}");
        return result.StdOut.Trim();
    }

    private static async Task<PwshScriptResult> RunEvidenceAsync(FixtureRepository repo, FakeApi? api, params string[] arguments)
    {
        var mapPath = Path.Combine(repo.Root, "gh-map.json");
        var responses = new JsonObject();
        if (api is not null)
        {
            foreach (var (endpoint, body) in api.Responses())
            {
                var file = Path.Combine(repo.Root, $"gh-{responses.Count}.json");
                await File.WriteAllTextAsync(file, body.ToJsonString());
                responses[endpoint] = file;
            }
        }
        await File.WriteAllTextAsync(mapPath, responses.ToJsonString());

        // A global function shadows the real gh for the child script; endpoints outside the
        // map answer like a GitHub 404.
        var wrapper = Path.Combine(repo.Root, "run-evidence.ps1");
        await File.WriteAllTextAsync(wrapper, """
            function global:gh {
                $map = Get-Content -LiteralPath $env:FAKE_GH_MAP -Raw | ConvertFrom-Json -AsHashtable
                $endpoint = [string]$args[1]
                if ($args[0] -ceq 'api' -and $map.ContainsKey($endpoint)) {
                    $global:LASTEXITCODE = 0
                    return (Get-Content -LiteralPath $map[$endpoint] -Raw)
                }
                $global:LASTEXITCODE = 1
                return "gh: Not Found (HTTP 404) $endpoint"
            }
            & (Join-Path $env:FAKE_REPO 'eng/verify-release-evidence.ps1') @args
            """);
        return await PwshScriptRunner.RunAsync(
            ["-NoProfile", "-File", wrapper, .. arguments],
            workingDirectory: repo.Work,
            environment: new Dictionary<string, string?>
            {
                ["FAKE_GH_MAP"] = mapPath,
                ["FAKE_REPO"] = repo.Work,
                ["GITHUB_REPOSITORY"] = null,
            },
            timeout: TimeSpan.FromSeconds(60),
            description: "verify-release-evidence fixture");
    }

    private static void AssertOutcome(string name, PwshScriptResult result, string? expectedRefusal)
    {
        var output = result.AllOutput.ReplaceLineEndings(" ");
        var diagnostic = $"{name}: exit={result.ExitCode} output={output}";
        if (expectedRefusal is null)
        {
            Assert.AreEqual(0, result.ExitCode, diagnostic);
            return;
        }

        Assert.AreNotEqual(0, result.ExitCode, diagnostic);
        // PowerShell wraps long error text; compare with whitespace collapsed.
        StringAssert.Contains(Collapse(output), Collapse(expectedRefusal), diagnostic);
    }

    private static string Collapse(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string ReadNormalized(string path) => File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string GetStep(string workflow, string stepName)
    {
        var marker = $"      - name: {stepName}\n";
        var start = workflow.IndexOf(marker, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0, $"Workflow step '{stepName}' was not found.");
        var next = workflow.IndexOf("\n      - name:", start + marker.Length, StringComparison.Ordinal);
        return workflow[start..(next >= 0 ? next : workflow.Length)];
    }

    private sealed record FixtureRepository(string Root, string Work, string BaseSha, string HeadSha, string ReleaseSha);

    private sealed record MarketplaceBlobs(byte[] Base, byte[] Release, bool UseSpacedCheckout);

    private sealed record DiffCase(string Name, Action<string> MutateRelease, string? ExpectedRefusal);

    private sealed record PublicationCase(
        string Name,
        string? ExpectedRefusal,
        string? Tag = null,
        bool TagBase = false,
        bool DivergentHead = false,
        bool OffMain = false,
        Action<FakeApi>? Api = null);

    /// <summary>The four GitHub API reads the publication check makes, as editable JSON.</summary>
    private sealed class FakeApi
    {
        private FixtureRepository _repo = null!;

        public JsonArray BaseRuns { get; private set; } = new();
        public JsonObject BaseRun { get; private set; } = new();
        public JsonObject BaseJob { get; private set; } = new();
        public JsonObject BaseStep { get; private set; } = new();
        public JsonArray ValidateRuns { get; private set; } = new();
        public JsonObject ValidateRun { get; private set; } = new();
        public JsonArray ValidateJobs { get; private set; } = new();
        public JsonObject Pull { get; private set; } = new();

        public JsonObject Job(string name) =>
            ValidateJobs.OfType<JsonObject>().Single(job => (string?)job["name"] == name);

        public static FakeApi Create(FixtureRepository repo)
        {
            var api = new FakeApi { _repo = repo };
            api.BaseStep = new JsonObject { ["name"] = "Verify release build (unsharded, no coverage, network)", ["conclusion"] = "success" };
            api.BaseJob = new JsonObject { ["name"] = "verify-release-base", ["conclusion"] = "success", ["steps"] = new JsonArray(api.BaseStep) };
            api.BaseRun = Run(BaseRunId, ".github/workflows/verify-release-base.yml", repo.BaseSha, "main", "workflow_dispatch");
            api.BaseRuns = [api.BaseRun];
            api.ValidateRun = Run(ValidateRunId, ".github/workflows/ci.yml", repo.HeadSha, HeadBranch, "pull_request");
            api.ValidateRuns = [api.ValidateRun];
            api.ValidateJobs = new JsonArray(
                [.. new[] { "Route validation", "quality", "sdk-floor (11.0.100)", "validate-leg (linux-1-of-5)", "validate-leg (windows-hosted-1-of-6)", "validate" }
                    .Select(name => (JsonNode)new JsonObject { ["name"] = name, ["conclusion"] = "success" })]);
            api.Pull = new JsonObject
            {
                ["number"] = PullRequestNumber,
                ["title"] = "release: v1.1.0",
                ["merged_at"] = "2026-02-01T00:00:00Z",
                ["merge_commit_sha"] = repo.ReleaseSha,
                ["base"] = new JsonObject { ["ref"] = "main", ["repo"] = new JsonObject { ["full_name"] = Repository } },
                ["head"] = new JsonObject { ["sha"] = repo.HeadSha, ["ref"] = HeadBranch, ["repo"] = new JsonObject { ["full_name"] = Repository } },
            };
            return api;
        }

        public IEnumerable<(string Endpoint, JsonNode Body)> Responses()
        {
            yield return ($"repos/{Repository}/actions/workflows/verify-release-base.yml/runs?head_sha={_repo.BaseSha}&per_page=100",
                new JsonObject { ["workflow_runs"] = BaseRuns.DeepClone() });
            yield return ($"repos/{Repository}/actions/runs/{BaseRunId}/attempts/1/jobs?per_page=100",
                new JsonObject { ["jobs"] = new JsonArray(BaseJob.DeepClone()) });
            yield return ($"repos/{Repository}/actions/runs?head_sha={_repo.HeadSha}&event=pull_request&per_page=100",
                new JsonObject { ["workflow_runs"] = ValidateRuns.DeepClone() });
            yield return ($"repos/{Repository}/actions/runs/{ValidateRunId}/attempts/1/jobs?per_page=100",
                new JsonObject { ["jobs"] = ValidateJobs.DeepClone() });
            yield return ($"repos/{Repository}/commits/{_repo.ReleaseSha}/pulls?per_page=100", new JsonArray(Pull.DeepClone()));
        }

        private static JsonObject Run(long id, string path, string sha, string branch, string eventName) => new()
        {
            ["id"] = id,
            ["run_attempt"] = 1,
            ["path"] = path,
            ["head_sha"] = sha,
            ["head_branch"] = branch,
            ["event"] = eventName,
            ["status"] = "completed",
            ["conclusion"] = "success",
            ["repository"] = new JsonObject { ["full_name"] = Repository },
            ["head_repository"] = new JsonObject { ["full_name"] = Repository },
        };
    }
}
