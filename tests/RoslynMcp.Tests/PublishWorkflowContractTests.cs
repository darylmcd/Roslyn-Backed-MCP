using System.Text.RegularExpressions;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class PublishWorkflowContractTests
{
    [TestMethod]
    public void PublishWorkflow_UsesTypedDryRunTruthTable()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var workflowPath = Path.Combine(repositoryRoot, ".github", "workflows", "publish-nuget.yml");
        var workflow = File.ReadAllText(workflowPath).Replace("\r\n", "\n", StringComparison.Ordinal);

        StringAssert.Contains(workflow, "default: false\n        type: boolean");
        Assert.AreEqual(
            "${{ github.event_name == 'release' || github.event_name == 'push' || !inputs.dry_run }}",
            GetStepCondition(workflow, "Push to NuGet"));
        Assert.AreEqual(
            "${{ github.event_name == 'workflow_dispatch' && inputs.dry_run }}",
            GetStepCondition(workflow, "Dry run notice"));

        var cases = new[]
        {
            new PublishCase("tag push", "push", DryRun: false, ShouldPush: true, ShouldNotice: false),
            new PublishCase("GitHub release", "release", DryRun: false, ShouldPush: true, ShouldNotice: false),
            new PublishCase("manual publish", "workflow_dispatch", DryRun: false, ShouldPush: true, ShouldNotice: false),
            new PublishCase("manual dry run", "workflow_dispatch", DryRun: true, ShouldPush: false, ShouldNotice: true),
        };

        foreach (var testCase in cases)
        {
            var shouldPush = testCase.EventName is "release" or "push" || !testCase.DryRun;
            var shouldNotice = testCase.EventName == "workflow_dispatch" && testCase.DryRun;

            Assert.AreEqual(testCase.ShouldPush, shouldPush, $"{testCase.Name}: push condition");
            Assert.AreEqual(testCase.ShouldNotice, shouldNotice, $"{testCase.Name}: notice condition");
        }
    }

    [TestMethod]
    public void PublishWorkflow_RegistryJobRunsOnTagReleaseOrOptedInDispatch()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var workflow = File.ReadAllText(Path.Combine(repositoryRoot, ".github", "workflows", "publish-nuget.yml"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        StringAssert.Contains(workflow, "      publish_registry:\n");
        StringAssert.Contains(workflow, "default: false\n        type: boolean\n\njobs:");

        var jobStart = workflow.IndexOf("  publish-registry:\n", StringComparison.Ordinal);
        Assert.IsTrue(jobStart >= 0, "publish-registry job was not found.");
        var condition = workflow[jobStart..]
            .Split('\n')
            .Select(line => line.Trim())
            .First(line => line.StartsWith("if: ", StringComparison.Ordinal))[4..];
        Assert.AreEqual(
            "${{ github.event_name == 'push' || github.event_name == 'release' || (github.event_name == 'workflow_dispatch' && inputs.publish_registry && !inputs.dry_run) }}",
            condition);

        foreach (var (eventName, dryRun, publishRegistry, expected) in new[]
        {
            ("push", false, false, true),
            ("release", false, false, true),
            ("workflow_dispatch", false, false, false),
            ("workflow_dispatch", false, true, true),
            ("workflow_dispatch", true, true, false),
        })
        {
            var runs = eventName is "push" or "release"
                || (eventName == "workflow_dispatch" && publishRegistry && !dryRun);
            Assert.AreEqual(expected, runs, $"{eventName} dry_run={dryRun} publish_registry={publishRegistry}");
        }

        StringAssert.Contains(workflow, "elif [ \"$PUBLISH_EVENT_NAME\" = \"workflow_dispatch\" ]; then");
    }

    [TestMethod]
    public void PublishWorkflow_ProvesReleaseEvidenceOnEveryTriggerBeforeBuildPackAndAuthentication()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var workflow = File.ReadAllText(Path.Combine(repositoryRoot, ".github", "workflows", "publish-nuget.yml"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        var publishJob = workflow[workflow.IndexOf("  publish:\n", StringComparison.Ordinal)..workflow.IndexOf("  publish-registry:\n", StringComparison.Ordinal)];

        // Evidence reads need these grants; the OIDC grant for trusted publishing is unchanged.
        StringAssert.Contains(publishJob, "      actions: read");
        StringAssert.Contains(publishJob, "      pull-requests: read");
        StringAssert.Contains(publishJob, "      id-token: write");

        string[] order =
        [
            "Verify release provenance (tag matches canonical version)",
            "Verify release evidence",
            "Verify release gates and build (evidence replaces the suite)",
            "Pack NuGet package",
            "Verify package contents",
            "Smoke the packed server version",
            "Log in to NuGet (trusted publishing)",
            "Push to NuGet",
        ];
        var positions = order.Select(name => publishJob.IndexOf($"      - name: {name}\n", StringComparison.Ordinal)).ToArray();
        for (var i = 0; i < order.Length; i++)
        {
            Assert.IsTrue(positions[i] >= 0, $"Step '{order[i]}' was not found.");
            if (i > 0)
            {
                Assert.IsTrue(positions[i] > positions[i - 1], $"Step '{order[i]}' must follow '{order[i - 1]}'.");
            }
        }

        // No condition: a tag push, a release, a manual publish and a dry run all prove evidence.
        var evidenceStep = GetStepBlock(publishJob, "Verify release evidence");
        Assert.IsFalse(evidenceStep.Split('\n').Any(line => line.Trim().StartsWith("if: ", StringComparison.Ordinal)),
            "Release evidence must run for every trigger.");
        StringAssert.Contains(evidenceStep, "-Check Publication");
        StringAssert.Contains(evidenceStep, "'push' { $env:PUBLISH_REF_NAME }");
        StringAssert.Contains(evidenceStep, "'release' { $env:PUBLISH_RELEASE_TAG }");
        Assert.IsFalse(evidenceStep.Split("run: |")[1].Contains("${{", StringComparison.Ordinal),
            "Event values must reach the script through environment variables only.");

        // The suite is skipped only through the proof record, and only with the publish shape.
        var verifyStep = GetStepBlock(publishJob, "Verify release gates and build (evidence replaces the suite)");
        StringAssert.Contains(verifyStep,
            "./eng/verify-release.ps1 -Configuration Release -NoCoverage -RequireConsumedFragments -ReleaseEvidencePath (Join-Path $env:RUNNER_TEMP 'release-evidence.json')");
        Assert.AreEqual(1, publishJob.Split("./eng/verify-release.ps1", StringSplitOptions.None).Length - 1,
            "The publish job must run the verifier exactly once, in proof mode.");

        var smokeStep = GetStepBlock(publishJob, "Smoke the packed server version");
        StringAssert.Contains(smokeStep, "\"Darylmcd.RoslynMcp.$version.nupkg\"");
        StringAssert.Contains(smokeStep, "--add-source nupkg");
        StringAssert.Contains(smokeStep, "$message.result.serverInfo.version");
    }

    [TestMethod]
    public void PublishWorkflow_RegistryPublisherInstallPinsLinuxReleaseAssets()
    {
        var workflow = ReadPublishWorkflow();
        var install = GetStepBlock(workflow, "Install mcp-publisher");

        Assert.IsFalse(install.Contains("releases/latest", StringComparison.Ordinal),
            "The Registry installer must use a reviewed release tag.");
        StringAssert.Matches(install, new Regex(@"(?m)^\s*publisher_tag=v[0-9]+\.[0-9]+\.[0-9]+$"));
        StringAssert.Contains(install,
            "https://github.com/modelcontextprotocol/registry/releases/download/$publisher_tag/$asset");

        var amd64 = Regex.Match(install,
            @"(?m)^\s*x86_64\)\n\s*asset=mcp-publisher_linux_amd64\.tar\.gz\n\s*expected_sha256=([0-9a-f]{64})$");
        var arm64 = Regex.Match(install,
            @"(?m)^\s*aarch64\)\n\s*asset=mcp-publisher_linux_arm64\.tar\.gz\n\s*expected_sha256=([0-9a-f]{64})$");
        Assert.IsTrue(amd64.Success, "The Linux AMD64 archive must have a complete, checked-in SHA-256 pin.");
        Assert.IsTrue(arm64.Success, "The Linux ARM64 archive must have a complete, checked-in SHA-256 pin.");
        Assert.AreNotEqual(amd64.Groups[1].Value, arm64.Groups[1].Value,
            "The two Linux archives must have their own digest pins.");
    }

    [TestMethod]
    public void PublishWorkflow_RegistryPublisherIntegrityFailureStopsBeforeExtractionAndLogin()
    {
        var workflow = ReadPublishWorkflow();
        var install = GetStepBlock(workflow, "Install mcp-publisher");
        StringAssert.Contains(install, "\n        shell: bash\n");
        const string downloadCommand = "curl --fail --silent --show-error --location --output \"$archive\"";
        const string hashCommand = "actual_sha256=\"$(sha256sum < \"$archive\")\"";
        const string mismatchCondition = "if [[ \"${actual_sha256%% *}\" != \"$expected_sha256\" ]]; then";
        const string extractCommand = "tar --extract --gzip --file \"$archive\" -- mcp-publisher";
        var download = install.IndexOf(downloadCommand, StringComparison.Ordinal);
        var hash = install.IndexOf(hashCommand, StringComparison.Ordinal);
        var mismatch = install.IndexOf(mismatchCondition, StringComparison.Ordinal);
        var extract = install.IndexOf(extractCommand, StringComparison.Ordinal);
        Assert.IsTrue(
            download >= 0 && hash > download && mismatch > hash && extract > mismatch,
            "The installer must finish the download and compare its SHA-256 before extracting the publisher.");
        var endMismatch = install.IndexOf("\n          fi\n", mismatch, StringComparison.Ordinal);
        Assert.IsTrue(endMismatch > mismatch && endMismatch < extract,
            "Extraction must run after the complete mismatch condition.");
        Assert.IsTrue(install[mismatch..endMismatch].EndsWith("\n            exit 1", StringComparison.Ordinal),
            "A checksum mismatch must fail the install step.");
        Assert.AreEqual(1, Regex.Matches(install, @"(?m)^\s*tar\s").Count,
            "Only the checked extraction may invoke tar.");
        Assert.IsFalse(Regex.IsMatch(install, @"\|\s*tar\b"),
            "The installer must never stream an unchecked archive into tar.");

        const string installName = "Install mcp-publisher";
        const string loginName = "Authenticate to MCP Registry (GitHub OIDC)";
        const string publishName = "Publish server to MCP Registry";
        var login = GetStepBlock(workflow, loginName);
        var publish = GetStepBlock(workflow, publishName);
        StringAssert.Contains(login, "run: ./mcp-publisher login github-oidc");
        StringAssert.Contains(publish, "./mcp-publisher publish");
        var installStep = workflow.IndexOf($"      - name: {installName}\n", StringComparison.Ordinal);
        var loginStep = workflow.IndexOf($"      - name: {loginName}\n", StringComparison.Ordinal);
        var publishStep = workflow.IndexOf($"      - name: {publishName}\n", StringComparison.Ordinal);
        Assert.IsTrue(installStep < loginStep && loginStep < publishStep,
            "Successful install must precede Registry OIDC login and publication.");
        foreach (var step in new[] { install, login, publish })
        {
            Assert.IsFalse(Regex.IsMatch(step, @"(?m)^        (?:if|continue-on-error):"),
                "Registry install, login and publication must retain the default success conditions.");
        }
    }

    private static string ReadPublishWorkflow()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var workflowPath = Path.Combine(repositoryRoot, ".github", "workflows", "publish-nuget.yml");
        return File.ReadAllText(workflowPath).Replace("\r\n", "\n", StringComparison.Ordinal);
    }


    private static string GetStepBlock(string workflow, string stepName)
    {
        var stepMarker = $"      - name: {stepName}\n";
        var stepStart = workflow.IndexOf(stepMarker, StringComparison.Ordinal);
        Assert.IsTrue(stepStart >= 0, $"Workflow step '{stepName}' was not found.");
        var nextStep = workflow.IndexOf("\n      - name:", stepStart + stepMarker.Length, StringComparison.Ordinal);
        return workflow[stepStart..(nextStep >= 0 ? nextStep : workflow.Length)];
    }

    private static string GetStepCondition(string workflow, string stepName)
    {
        var stepMarker = $"      - name: {stepName}\n";
        var stepStart = workflow.IndexOf(stepMarker, StringComparison.Ordinal);
        Assert.IsTrue(stepStart >= 0, $"Workflow step '{stepName}' was not found.");

        var nextStep = workflow.IndexOf("\n      - name:", stepStart + stepMarker.Length, StringComparison.Ordinal);
        var stepEnd = nextStep >= 0 ? nextStep : workflow.Length;
        var stepBlock = workflow[stepStart..stepEnd];
        var conditionLine = stepBlock
            .Split('\n')
            .Select(line => line.Trim())
            .SingleOrDefault(line => line.StartsWith("if: ", StringComparison.Ordinal));

        Assert.IsNotNull(conditionLine, $"Workflow step '{stepName}' has no if condition.");
        return conditionLine[4..];
    }

    private sealed record PublishCase(
        string Name,
        string EventName,
        bool DryRun,
        bool ShouldPush,
        bool ShouldNotice);
}
