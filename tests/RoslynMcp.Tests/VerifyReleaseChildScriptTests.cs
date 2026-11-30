using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class VerifyReleaseChildScriptTests
{
    [TestMethod]
    [TestCategory("Process")]
    public async Task VerifyRelease_ConcurrentInvocations_PreserveIndependentEnvironmentAndCleanupAsync()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var roots = Enumerable.Range(0, 2).Select(_ => Path.Combine(
            TestTempRoot.Current, nameof(VerifyReleaseChildScriptTests), Guid.NewGuid().ToString("N"))).ToArray();
        try
        {
            var fixtures = roots.Select(root => WriteFixture(repositoryRoot, root,
                new ReleaseCase("concurrent isolation", null, FailureMode.None, false, null, true))).ToArray();
            var results = await Task.WhenAll(fixtures.Select(fixture => RunVerifyReleaseAsync(fixture, false)));
            var privateRoots = new List<string>();
            for (var i = 0; i < results.Length; i++)
            {
                Assert.AreEqual(0, results[i].ExitCode, results[i].StdOut + results[i].StdErr);
                var tempRootLine = results[i].StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Single(line => line.StartsWith("Testhost temp root: ", StringComparison.Ordinal));
                var privateRoot = tempRootLine["Testhost temp root: ".Length..].Trim();
                AssertPrivateTestRoot(privateRoot);
                Assert.IsFalse(Directory.Exists(privateRoot));
                privateRoots.Add(privateRoot);
                var arguments = await File.ReadAllTextAsync(fixtures[i].DotnetArgumentsPath);
                Assert.IsFalse(arguments.Contains("build-server", StringComparison.Ordinal));
            }
            Assert.AreNotEqual(privateRoots[0], privateRoots[1]);
        }
        finally
        {
            foreach (var root in roots) TestFixtureFileSystem.DeleteDirectoryIfExists(root);
        }
    }

    private const int _childFailureExitCode = 37;

    private static readonly ChildScript[] _childScripts =
    [
        new("verify-package-family-parity.ps1", "Package family parity validation"),
        new("verify-version-drift.ps1", "Version drift validation"),
        new("verify-skills-are-generic.ps1", "Shipped skill validation"),
        new("verify-plugin-package-files.ps1", "Plugin package allowlist validation"),
        new("verify-changelog-fragments.ps1", "Changelog fragment validation"),
        new("verify-breaking-version-bump.ps1", "Breaking version validation"),
        new("verify-registry-readiness.ps1", "Registry readiness validation"),
        new("update-third-party-notices.ps1", "Restored third-party license validation", RunsAfterRestore: true),
        new("prepare-test-fixtures.ps1", "Test fixture preparation", RunsAfterRestore: true),
    ];

    [TestMethod]
    [TestCategory("Process")]
    public async Task VerifyRelease_PropagatesEveryChildScriptFailureAsync()
    {
        var cases = _childScripts
            .Select(child => new ReleaseCase(
                $"{child.FileName} exits nonzero",
                child.FileName,
                FailureMode.Exit,
                RequireConsumedFragments: false,
                child.Description,
                ShouldReachDotnet: child.RunsAfterRestore))
            .Concat(
            [
                new ReleaseCase(
                    "breaking gate publish mode exits nonzero",
                    "verify-breaking-version-bump.ps1",
                    FailureMode.Exit,
                    RequireConsumedFragments: true,
                    "Breaking version validation",
                    ShouldReachDotnet: false),
                new ReleaseCase(
                    "terminating child error propagates",
                    "verify-plugin-package-files.ps1",
                    FailureMode.Throw,
                    RequireConsumedFragments: false,
                    "fixture terminating error",
                    ShouldReachDotnet: false),
                new ReleaseCase(
                    "nested fixture terminating error propagates",
                    "prepare-test-fixtures.ps1",
                    FailureMode.Throw,
                    RequireConsumedFragments: false,
                    "fixture terminating error",
                    ShouldReachDotnet: true),
                new ReleaseCase(
                    "all children return without explicit exit",
                    FailingScript: null,
                    FailureMode.None,
                    RequireConsumedFragments: false,
                    ExpectedText: null,
                    ShouldReachDotnet: true),
                new ReleaseCase(
                    "all children return without explicit exit in publish mode",
                    FailingScript: null,
                    FailureMode.None,
                    RequireConsumedFragments: true,
                    ExpectedText: null,
                    ShouldReachDotnet: true),
            ])
            .ToArray();

        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();

        foreach (var testCase in cases)
        {
            var fixtureRoot = Path.Combine(
                TestTempRoot.Current,
                nameof(VerifyReleaseChildScriptTests),
                Guid.NewGuid().ToString("N"));

            try
            {
                var fixture = WriteFixture(repositoryRoot, fixtureRoot, testCase);
                var result = await RunVerifyReleaseAsync(fixture, testCase.RequireConsumedFragments);
                var combinedOutput = PowerShellOutputNormalizer.Normalize(
                    result.StdOut + result.StdErr);
                var diagnostic = $"{testCase.Name}: stdout={result.StdOut} stderr={result.StdErr}";

                if (testCase.ShouldReachDotnet && testCase.FailingScript is null)
                {
                    Assert.AreEqual(0, result.ExitCode, diagnostic);
                    Assert.IsTrue(
                        File.Exists(fixture.DotnetSentinelPath),
                        $"{testCase.Name}: the all-green preflight never reached fake dotnet.");
                    continue;
                }

                Assert.AreNotEqual(0, result.ExitCode, diagnostic);
                if (testCase.ShouldReachDotnet)
                {
                    Assert.IsTrue(
                        File.Exists(fixture.DotnetSentinelPath),
                        $"{testCase.Name}: the post-restore verifier failed before fake dotnet ran.");
                    StringAssert.Contains(combinedOutput, testCase.ExpectedText!, diagnostic);
                    if (testCase.FailureMode == FailureMode.Exit)
                        StringAssert.Contains(combinedOutput, $"exit code {_childFailureExitCode}", diagnostic);
                    continue;
                }

                var failedPreflightDotnetArguments = File.Exists(fixture.DotnetArgumentsPath)
                    ? await File.ReadAllTextAsync(fixture.DotnetArgumentsPath)
                    : string.Empty;
                Assert.IsFalse(
                    failedPreflightDotnetArguments.Contains("restore", StringComparison.Ordinal),
                    $"{testCase.Name}: restore began after a failed preflight.");
                Assert.IsFalse(failedPreflightDotnetArguments.Contains("build-server", StringComparison.Ordinal),
                    "Preflight failure must not shut down another agent's build servers.");
                StringAssert.Contains(combinedOutput, testCase.ExpectedText!, diagnostic);
                if (testCase.FailureMode == FailureMode.Exit)
                {
                    StringAssert.Contains(
                        combinedOutput,
                        $"exit code {_childFailureExitCode}",
                        diagnostic);
                }

                Assert.IsFalse(
                    combinedOutput.Contains("-RequireConsumedFragments", StringComparison.Ordinal),
                    $"{testCase.Name}: the safe parent diagnostic leaked child arguments.");
                Assert.IsFalse(
                    combinedOutput.Contains("-Quiet", StringComparison.Ordinal),
                    $"{testCase.Name}: the safe parent diagnostic leaked child arguments.");
                Assert.IsFalse(
                    combinedOutput.Contains(fixture.DotnetSentinelPath, StringComparison.Ordinal),
                    $"{testCase.Name}: the parent diagnostic leaked an environment value.");
            }
            finally
            {
                TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
            }
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task VerifyRelease_FailsWhenSuccessfulTestCommandDoesNotProduceValidTrxAsync()
    {
        var cases = new[]
        {
            new TrxCase("missing", "without producing the required TRX result"),
            new TrxCase("malformed", "produced an unreadable TRX result"),
            new TrxCase("empty", "does not prove any tests executed"),
            new TrxCase("zero", "does not prove any tests executed"),
        };
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();

        foreach (var testCase in cases)
        {
            var fixtureRoot = Path.Combine(
                TestTempRoot.Current,
                nameof(VerifyReleaseChildScriptTests),
                Guid.NewGuid().ToString("N"));
            try
            {
                var releaseCase = new ReleaseCase(
                    $"{testCase.Mode} TRX",
                    FailingScript: null,
                    FailureMode.None,
                    RequireConsumedFragments: false,
                    ExpectedText: null,
                    ShouldReachDotnet: true);
                var fixture = WriteFixture(repositoryRoot, fixtureRoot, releaseCase);

                var result = await RunVerifyReleaseAsync(
                    fixture,
                    requireConsumedFragments: false,
                    trxMode: testCase.Mode);
                var combinedOutput = PowerShellOutputNormalizer.Normalize(
                    result.StdOut + result.StdErr);
                var diagnostic = $"stdout={result.StdOut} stderr={result.StdErr}";

                Assert.AreNotEqual(0, result.ExitCode, diagnostic);
                StringAssert.Contains(combinedOutput, testCase.ExpectedText, diagnostic);
                Assert.IsFalse(
                    File.Exists(Path.Combine(
                        fixtureRoot,
                        "artifacts",
                        "manifests",
                        "host-stdio-sha256.txt")),
                    "Publishing must not continue without trustworthy test evidence.");
            }
            finally
            {
                TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
            }
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    [DataRow(0, true)]
    [DataRow(1, true)]
    [DataRow(0, false)]
    [DataRow(1, false)]
    public async Task VerifyRelease_WorkflowStepExecutesEachSelectedShardAndRequiresTrxAsync(int shardIndex, bool produceTrx)
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var fixtureRoot = Path.Combine(TestTempRoot.Current, nameof(VerifyReleaseChildScriptTests), Guid.NewGuid().ToString("N"));
        try
        {
            var fixture = WriteFixture(repositoryRoot, fixtureRoot,
                new ReleaseCase("workflow shard", null, FailureMode.None, false, null, true));
            WriteFakeShardPlanner(fixtureRoot);
            fixture = WriteWorkflowReleaseStepWrapper(
                repositoryRoot,
                fixture,
                testScope: "full",
                shardIndex: shardIndex,
                shardCount: 2,
                artifactOwner: shardIndex == 0,
                linuxShardBuildSeconds: "[52,68]");

            var result = await RunVerifyReleaseAsync(fixture, false, trxMode: produceTrx ? null : "missing");
            var diagnostic = $"shard={shardIndex} trx={produceTrx} stdout={result.StdOut} stderr={result.StdErr}";
            var calls = ReadDotnetCalls(fixture, "test");
            Assert.HasCount(1, calls, diagnostic);
            var filterIndex = Array.IndexOf(calls[0], "--filter");
            Assert.IsTrue(filterIndex >= 0, diagnostic);
            var expectedClasses = shardIndex == 0
                ? "ClassName=RoslynMcp.Tests.DocumentationContract|ClassName=RoslynMcp.Tests.ShardSentinel0"
                : "ClassName=RoslynMcp.Tests.ShardSentinel1";
            Assert.AreEqual($"({expectedClasses})&TestCategory!=Benchmark&TestCategory!=Network", calls[0][filterIndex + 1], diagnostic);
            StringAssert.Contains(result.StdOut, "Test shard weighting: hosted-duration", diagnostic);
            StringAssert.Contains(result.StdOut, "Linux shard partition SHA-256:", diagnostic);
            if (produceTrx)
            {
                Assert.AreEqual(0, result.ExitCode, diagnostic);
                Assert.HasCount(1, Directory.GetFiles(Path.Combine(fixtureRoot, "artifacts", "test-results"), "*.trx"), diagnostic);
            }
            else
            {
                Assert.AreNotEqual(0, result.ExitCode, diagnostic);
                StringAssert.Contains(PowerShellOutputNormalizer.Normalize(result.StdOut + result.StdErr),
                    "without producing the required TRX result", diagnostic);
            }
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    private const string DocsConsumerFilter =
        "(ClassName=RoslynMcp.Tests.DocumentationContract|ClassName=RoslynMcp.Tests.ShardSentinel1)" +
        "&TestCategory!=Benchmark&TestCategory!=Network";

    private const string DocsConsumerList =
        """
        {
          "consumers": [
            { "class": "RoslynMcp.Tests.DocumentationContract", "reads": "fixture" },
            { "class": "RoslynMcp.Tests.ShardSentinel1", "reads": "fixture" }
          ]
        }
        """;

    /// <summary>
    /// Executes the real workflow release step as the router's policy-docs leg supplies it (one
    /// unsharded artifact-owner leg, no calibration output): every release gate still runs, the
    /// test filter is exactly the checked-in consumer list, and release output is produced.
    /// </summary>
    [TestMethod]
    [TestCategory("Process")]
    public async Task VerifyRelease_WorkflowDocsLegRunsEveryReleaseGateAndOnlyTheListedConsumerClassesAsync()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var fixtureRoot = Path.Combine(TestTempRoot.Current, nameof(VerifyReleaseChildScriptTests), Guid.NewGuid().ToString("N"));
        try
        {
            var fixture = WriteFixture(repositoryRoot, fixtureRoot,
                new ReleaseCase("workflow docs leg", null, FailureMode.None, false, null, true));
            WriteFakeShardPlanner(fixtureRoot);
            await File.WriteAllTextAsync(Path.Combine(fixtureRoot, "eng", DocsConsumerListFileName), DocsConsumerList);
            fixture = WriteWorkflowReleaseStepWrapper(
                repositoryRoot,
                fixture,
                testScope: "docs-consumers",
                shardIndex: 0,
                shardCount: 1,
                artifactOwner: true,
                linuxShardBuildSeconds: string.Empty);

            var result = await RunVerifyReleaseAsync(
                fixture,
                false,
                trxMode: "classes",
                trxClasses: "RoslynMcp.Tests.DocumentationContract,RoslynMcp.Tests.ShardSentinel1");
            var diagnostic = $"stdout={result.StdOut} stderr={result.StdErr}";

            Assert.AreEqual(0, result.ExitCode, diagnostic);
            var testCalls = ReadDotnetCalls(fixture, "test");
            Assert.HasCount(1, testCalls, diagnostic);
            Assert.AreEqual(DocsConsumerFilter, testCalls[0][Array.IndexOf(testCalls[0], "--filter") + 1], diagnostic);
            StringAssert.Contains(result.StdOut, "Docs-tier consumer tests: 2 of 3 discovered classes", diagnostic);
            Assert.IsFalse(
                result.StdOut.Contains("Test shard weighting:", StringComparison.Ordinal),
                "The docs leg selects by the consumer list, not by a shard plan. " + diagnostic);

            var phases = File.ReadAllLines(Path.Combine(fixtureRoot, "phases.txt"));
            foreach (var child in _childScripts)
            {
                CollectionAssert.Contains(phases, child.FileName, $"The docs leg must still run {child.FileName}. {diagnostic}");
            }
            Assert.IsTrue(
                Array.IndexOf(phases, "publish") > Array.IndexOf(phases, "test"),
                "The docs leg must publish after its tests. " + diagnostic);
            Assert.IsTrue(
                File.Exists(Path.Combine(fixtureRoot, "artifacts", "manifests", "host-stdio-sha256.txt")),
                "The docs leg must still write the release hash manifest. " + diagnostic);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    /// <summary>
    /// The docs leg runs only the listed classes, so anything that could make that set empty,
    /// partial or unchecked has to fail the leg rather than pass with fewer tests.
    /// </summary>
    [TestMethod]
    [TestCategory("Process")]
    [DataRow("missing list", null, "docs-consumers", true, "classes", "Docs-tier consumer list is missing", false)]
    [DataRow("empty file", "", "docs-consumers", true, "classes", "Docs-tier consumer list is not readable JSON", false)]
    [DataRow("malformed JSON", "{ \"consumers\": [", "docs-consumers", true, "classes", "Docs-tier consumer list is not readable JSON", false)]
    [DataRow("no consumers", "{ \"consumers\": [] }", "docs-consumers", true, "classes", "names no test class", false)]
    [DataRow("consumers key absent", "{ \"nonConsumers\": [] }", "docs-consumers", true, "classes", "names no test class", false)]
    [DataRow("filter injection", "{ \"consumers\": [ { \"class\": \"RoslynMcp.Tests.DocumentationContract|ClassName=X\" } ] }", "docs-consumers", true, "classes", "without a plain fully qualified class name", false)]
    [DataRow("entry without class", "{ \"consumers\": [ { \"reads\": \"fixture\" } ] }", "docs-consumers", true, "classes", "without a plain fully qualified class name", false)]
    [DataRow("duplicate class", "{ \"consumers\": [ { \"class\": \"RoslynMcp.Tests.ShardSentinel1\" }, { \"class\": \"RoslynMcp.Tests.ShardSentinel1\" } ] }", "docs-consumers", true, "classes", "more than once", false)]
    [DataRow("class absent from the built assembly", "{ \"consumers\": [ { \"class\": \"RoslynMcp.Tests.ShardSentinel1\" }, { \"class\": \"RoslynMcp.Tests.Removed\" } ] }", "docs-consumers", true, "classes", "does not contain: RoslynMcp.Tests.Removed", false)]
    [DataRow("listed class executed nothing", DocsConsumerList, "docs-consumers", true, "one-class", "executed no test: RoslynMcp.Tests.ShardSentinel1", true)]
    [DataRow("results carry no class identity", DocsConsumerList, "docs-consumers", true, null, "executed no test: RoslynMcp.Tests.DocumentationContract, RoslynMcp.Tests.ShardSentinel1", true)]
    [DataRow("docs scope on a non-owner leg", DocsConsumerList, "docs-consumers", false, "classes", "DocsTierConsumerTests cannot be combined with TestShardOnly", false)]
    [DataRow("unrouted scope", DocsConsumerList, "", true, "classes", "Unknown test scope ''", false)]
    [DataRow("misspelled scope", DocsConsumerList, "Docs-Consumers", true, "classes", "Unknown test scope 'Docs-Consumers'", false)]
    public async Task VerifyRelease_WorkflowDocsLegFailsClosedAsync(
        string caseName,
        string? consumerList,
        string testScope,
        bool artifactOwner,
        string? trxMode,
        string expectedText,
        bool reachesTests)
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var fixtureRoot = Path.Combine(TestTempRoot.Current, nameof(VerifyReleaseChildScriptTests), Guid.NewGuid().ToString("N"));
        try
        {
            var fixture = WriteFixture(repositoryRoot, fixtureRoot,
                new ReleaseCase(caseName, null, FailureMode.None, false, null, true));
            WriteFakeShardPlanner(fixtureRoot);
            if (consumerList is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(fixtureRoot, "eng", DocsConsumerListFileName), consumerList);
            }
            fixture = WriteWorkflowReleaseStepWrapper(
                repositoryRoot,
                fixture,
                testScope: testScope,
                shardIndex: 0,
                shardCount: 1,
                artifactOwner: artifactOwner,
                linuxShardBuildSeconds: string.Empty);

            var result = await RunVerifyReleaseAsync(
                fixture,
                false,
                trxMode: trxMode == "one-class" ? "classes" : trxMode,
                trxClasses: trxMode == "one-class"
                    ? "RoslynMcp.Tests.DocumentationContract"
                    : "RoslynMcp.Tests.DocumentationContract,RoslynMcp.Tests.ShardSentinel1");
            var diagnostic = $"case={caseName} stdout={result.StdOut} stderr={result.StdErr}";

            Assert.AreNotEqual(0, result.ExitCode, diagnostic);
            StringAssert.Contains(
                PowerShellOutputNormalizer.Normalize(result.StdOut + result.StdErr),
                expectedText,
                diagnostic);
            Assert.AreEqual(reachesTests ? 1 : 0, ReadDotnetCalls(fixture, "test").Length, diagnostic);
            Assert.IsEmpty(ReadDotnetCalls(fixture, "publish"), "A failed docs leg must not publish. " + diagnostic);
            Assert.IsFalse(
                Directory.Exists(Path.Combine(fixtureRoot, "artifacts", "manifests")),
                "A failed docs leg must not leave a release manifest. " + diagnostic);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task VerifyRelease_DocsConsumerScopeRejectsAShardedRunAsync()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var fixtureRoot = Path.Combine(TestTempRoot.Current, nameof(VerifyReleaseChildScriptTests), Guid.NewGuid().ToString("N"));
        try
        {
            var fixture = WriteFixture(repositoryRoot, fixtureRoot,
                new ReleaseCase("sharded docs scope", null, FailureMode.None, false, null, true));
            WriteFakeShardPlanner(fixtureRoot);
            await File.WriteAllTextAsync(Path.Combine(fixtureRoot, "eng", DocsConsumerListFileName), DocsConsumerList);
            fixture = WriteWorkflowReleaseStepWrapper(
                repositoryRoot,
                fixture,
                testScope: "docs-consumers",
                shardIndex: 0,
                shardCount: 2,
                artifactOwner: true,
                linuxShardBuildSeconds: string.Empty);

            var result = await RunVerifyReleaseAsync(fixture, false);
            var diagnostic = $"stdout={result.StdOut} stderr={result.StdErr}";

            Assert.AreNotEqual(0, result.ExitCode, diagnostic);
            StringAssert.Contains(
                PowerShellOutputNormalizer.Normalize(result.StdOut + result.StdErr),
                "DocsTierConsumerTests cannot be combined with TestShardOnly or a sharded test run",
                diagnostic);
            Assert.IsFalse(File.Exists(fixture.DotnetSentinelPath), "A rejected parameter set must not start any dotnet phase. " + diagnostic);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task VerifyRelease_TestShardOnlySkipsPolicyAndPublishAsync()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var fixtureRoot = Path.Combine(
            TestTempRoot.Current,
            nameof(VerifyReleaseChildScriptTests),
            Guid.NewGuid().ToString("N"));
        try
        {
            var releaseCase = new ReleaseCase(
                "test shard only",
                FailingScript: "verify-version-drift.ps1",
                FailureMode.Throw,
                RequireConsumedFragments: false,
                ExpectedText: null,
                ShouldReachDotnet: true);
            var fixture = WriteFixture(repositoryRoot, fixtureRoot, releaseCase);
            WriteFakeShardPlanner(fixtureRoot);

            var result = await RunVerifyReleaseAsync(
                fixture,
                requireConsumedFragments: false,
                testShardOnly: true,
                testShardIndex: 0,
                testShardCount: 2);
            var diagnostic = $"stdout={result.StdOut} stderr={result.StdErr}";

            Assert.AreEqual(0, result.ExitCode, diagnostic);
            Assert.IsTrue(File.Exists(fixture.DotnetSentinelPath), diagnostic);
            var dotnetArguments = await File.ReadAllTextAsync(fixture.DotnetArgumentsPath);
            StringAssert.Contains(dotnetArguments, "--filter", diagnostic);
            StringAssert.Contains(
                dotnetArguments,
                "(ClassName=RoslynMcp.Tests.DocumentationContract|ClassName=RoslynMcp.Tests.ShardSentinel0)&TestCategory!=Benchmark",
                "The verifier must pass the selected exact class filter into dotnet test.");
            StringAssert.Contains(
                dotnetArguments,
                "TMPDIR=",
                "Linux testhosts must receive the same private temp root as Windows testhosts.");
            Assert.IsFalse(
                Directory.Exists(Path.Combine(fixtureRoot, "artifacts", "publish")),
                "A test-only shard must not publish release output.");
            Assert.IsFalse(
                Directory.Exists(Path.Combine(fixtureRoot, "artifacts", "manifests")),
                "A test-only shard must not create release manifests.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task VerifyRelease_RecreatesOwnedOutputsAndRejectsEmptyPublishAsync()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        foreach (var publishMode in new string?[] { null, "empty" })
        {
            var fixtureRoot = Path.Combine(
                TestTempRoot.Current,
                nameof(VerifyReleaseChildScriptTests),
                Guid.NewGuid().ToString("N"));
            try
            {
                var fixture = WriteFixture(
                    repositoryRoot,
                    fixtureRoot,
                    new ReleaseCase(
                        "owned output freshness",
                        FailingScript: null,
                        FailureMode.None,
                        RequireConsumedFragments: false,
                        ExpectedText: null,
                        ShouldReachDotnet: true));
                var publishDirectory = Path.Combine(fixtureRoot, "artifacts", "publish", "host-stdio");
                var manifestDirectory = Path.Combine(fixtureRoot, "artifacts", "manifests");
                Directory.CreateDirectory(publishDirectory);
                Directory.CreateDirectory(manifestDirectory);
                var stalePublishPath = Path.Combine(publishDirectory, "stale-from-prior-run.bin");
                var staleManifestPath = Path.Combine(manifestDirectory, "stale-manifest.txt");
                await File.WriteAllTextAsync(stalePublishPath, "stale");
                await File.WriteAllTextAsync(staleManifestPath, "stale");

                var result = await RunVerifyReleaseAsync(
                    fixture,
                    requireConsumedFragments: false,
                    publishMode: publishMode);
                var diagnostic = $"stdout={result.StdOut} stderr={result.StdErr}";
                var hashManifestPath = Path.Combine(manifestDirectory, "host-stdio-sha256.txt");

                Assert.IsFalse(File.Exists(stalePublishPath), diagnostic);
                Assert.IsFalse(File.Exists(staleManifestPath), diagnostic);
                if (publishMode is null)
                {
                    Assert.AreEqual(0, result.ExitCode, diagnostic);
                    Assert.IsTrue(File.Exists(Path.Combine(publishDirectory, "RoslynMcp.Host.Stdio.dll")));
                    var manifest = await File.ReadAllTextAsync(hashManifestPath);
                    StringAssert.Contains(manifest, "RoslynMcp.Host.Stdio.dll");
                    Assert.IsFalse(manifest.Contains("stale-from-prior-run", StringComparison.Ordinal));
                }
                else
                {
                    Assert.AreNotEqual(0, result.ExitCode, diagnostic);
                    StringAssert.Contains(
                        PowerShellOutputNormalizer.Normalize(result.StdOut + result.StdErr),
                        "dotnet publish succeeded without producing any files.",
                        diagnostic);
                    Assert.IsFalse(File.Exists(hashManifestPath), diagnostic);
                }

                var dotnetArguments = await File.ReadAllTextAsync(fixture.DotnetArgumentsPath);
                Assert.AreEqual(
                    0,
                    dotnetArguments.Split("build-server", StringSplitOptions.None).Length - 1,
                    "Verifier must never shut down shared build servers.");
            }
            finally
            {
                TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
            }
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task VerifyRelease_DotnetPhaseFailure_AlwaysRunsOuterCleanupAsync()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        foreach (var failingStep in new[] { "restore", "build", "test", "publish" })
        {
            var fixtureRoot = Path.Combine(
                TestTempRoot.Current,
                nameof(VerifyReleaseChildScriptTests),
                Guid.NewGuid().ToString("N"));
            try
            {
                var fixture = WriteFixture(
                    repositoryRoot,
                    fixtureRoot,
                    new ReleaseCase(
                        $"dotnet {failingStep} failure",
                        FailingScript: null,
                        FailureMode.None,
                        RequireConsumedFragments: false,
                        ExpectedText: null,
                        ShouldReachDotnet: true));

                var result = await RunVerifyReleaseAsync(
                    fixture,
                    requireConsumedFragments: false,
                    failDotnetStep: failingStep);
                var diagnostic = $"step={failingStep} stdout={result.StdOut} stderr={result.StdErr}";

                Assert.AreNotEqual(0, result.ExitCode, diagnostic);
                var dotnetArguments = await File.ReadAllTextAsync(fixture.DotnetArgumentsPath);
                Assert.AreEqual(
                    0,
                    dotnetArguments.Split("build-server", StringSplitOptions.None).Length - 1,
                    $"{diagnostic}: verifier must not shut down shared build servers.");
                var tempRootPrefix = "Testhost temp root: ";
                var tempRootLine = result.StdOut
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .SingleOrDefault(line => line.StartsWith(tempRootPrefix, StringComparison.Ordinal));
                if (tempRootLine is not null)
                {
                    var privateTestRoot = tempRootLine[tempRootPrefix.Length..].Trim();
                    AssertPrivateTestRoot(privateTestRoot);
                    Assert.IsFalse(
                        Directory.Exists(privateTestRoot),
                        $"{diagnostic}: verifier-owned test root survived cleanup.");
                }

                Assert.IsFalse(
                    File.Exists(Path.Combine(
                        fixtureRoot,
                        "artifacts",
                        "manifests",
                        "host-stdio-sha256.txt")),
                    $"{diagnostic}: a failed phase must not leave a publish manifest.");
            }
            finally
            {
                TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
            }
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task VerifyRelease_RejectsOutputRootOutsideRepositoryAsync()
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var fixtureRoot = Path.Combine(
            TestTempRoot.Current,
            nameof(VerifyReleaseChildScriptTests),
            Guid.NewGuid().ToString("N"));
        var outsideRoot = Path.GetFullPath(Path.Combine(fixtureRoot, "..", "outside-artifacts"));
        Directory.CreateDirectory(outsideRoot);
        var sentinel = Path.Combine(outsideRoot, "preserve.txt");
        await File.WriteAllTextAsync(sentinel, "preserve");
        try
        {
            var fixture = WriteFixture(
                repositoryRoot,
                fixtureRoot,
                new ReleaseCase(
                    "output boundary",
                    FailingScript: null,
                    FailureMode.None,
                    RequireConsumedFragments: false,
                    ExpectedText: null,
                    ShouldReachDotnet: false));

            var result = await RunVerifyReleaseAsync(
                fixture,
                requireConsumedFragments: false,
                outputRoot: outsideRoot);

            Assert.AreNotEqual(0, result.ExitCode);
            StringAssert.Contains(
                PowerShellOutputNormalizer.Normalize(result.StdOut + result.StdErr),
                "OutputRoot must be an exact descendant",
                $"stdout={result.StdOut} stderr={result.StdErr}");
            Assert.IsTrue(File.Exists(sentinel), "A refused output root must remain untouched.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
            TestFixtureFileSystem.DeleteDirectoryIfExists(outsideRoot);
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task VerifyRelease_RetriesTransientCleanupAndFailsClosedOnPersistentCleanupAsync()
    {
        var cases = new[]
        {
            new CleanupCase(
                "transient cleanup denial",
                "transient",
                ExpectedExitCode: 0,
                ExpectedAttempts: 2,
                ShouldPublish: true,
                FailDotnetTest: false),
            new CleanupCase(
                "persistent cleanup denial",
                "persistent",
                ExpectedExitCode: 1,
                ExpectedAttempts: 8,
                ShouldPublish: false,
                FailDotnetTest: false),
            new CleanupCase(
                "test and cleanup failure",
                "persistent",
                ExpectedExitCode: 1,
                ExpectedAttempts: 8,
                ShouldPublish: false,
                FailDotnetTest: true),
        };
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();

        foreach (var testCase in cases)
        {
            var fixtureRoot = Path.Combine(
                TestTempRoot.Current,
                nameof(VerifyReleaseChildScriptTests),
                Guid.NewGuid().ToString("N"));
            string? privateTestRoot = null;

            try
            {
                var releaseCase = new ReleaseCase(
                    testCase.Name,
                    FailingScript: null,
                    FailureMode.None,
                    RequireConsumedFragments: false,
                    ExpectedText: null,
                    ShouldReachDotnet: true);
                var fixture = WriteFixture(repositoryRoot, fixtureRoot, releaseCase);
                fixture = fixture with { ScriptPath = WriteCleanupDenialWrapper(fixtureRoot) };

                var result = await RunVerifyReleaseAsync(
                    fixture,
                    requireConsumedFragments: false,
                    cleanupMode: testCase.Mode,
                    failDotnetTest: testCase.FailDotnetTest);
                var combinedOutput = result.StdOut + result.StdErr;
                // Also rejoins the formatter's '|' continuation gutter, which survives a
                // plain whitespace collapse and splits expected phrases on Linux runners.
                var normalizedOutput = PowerShellOutputNormalizer.Normalize(combinedOutput);
                var diagnostic = $"{testCase.Name}: stdout={result.StdOut} stderr={result.StdErr}";
                var attemptPath = Path.Combine(fixtureRoot, "cleanup-attempts.txt");
                var targetPath = Path.Combine(fixtureRoot, "cleanup-target.txt");

                Assert.IsTrue(File.Exists(attemptPath), diagnostic);
                Assert.IsTrue(File.Exists(targetPath), diagnostic);
                Assert.AreEqual(
                    testCase.ExpectedAttempts,
                    int.Parse(File.ReadAllText(attemptPath), System.Globalization.CultureInfo.InvariantCulture),
                    diagnostic);
                privateTestRoot = File.ReadAllText(targetPath);
                AssertPrivateTestRoot(privateTestRoot);

                Assert.AreEqual(testCase.ExpectedExitCode, result.ExitCode, diagnostic);
                Assert.IsTrue(File.Exists(fixture.DotnetSentinelPath), diagnostic);
                Assert.AreEqual(
                    testCase.ShouldPublish,
                    File.Exists(Path.Combine(
                        fixtureRoot,
                        "artifacts",
                        "manifests",
                        "host-stdio-sha256.txt")),
                    diagnostic);
                Assert.AreEqual(
                    testCase.ShouldPublish,
                    !Directory.Exists(privateTestRoot),
                    diagnostic);
                Assert.AreEqual(
                    testCase.ExpectedAttempts - 1,
                    combinedOutput.Split(
                        "Private test-temp cleanup was temporarily blocked",
                        StringSplitOptions.None).Length - 1,
                    diagnostic);
                Assert.IsFalse(
                    combinedOutput.Contains("fixture cleanup denial", StringComparison.Ordinal),
                    $"{testCase.Name}: the final diagnostic exposed the injected descendant failure detail.");
                if (testCase.ExpectedExitCode != 0)
                {
                    StringAssert.Contains(
                        normalizedOutput,
                        "test-temp cleanup remained blocked after 8 attempts.",
                        diagnostic);
                }

                if (testCase.FailDotnetTest)
                {
                    StringAssert.Contains(
                        normalizedOutput,
                        "Release verification failed and verifier-owned cleanup also failed.",
                        diagnostic);
                    StringAssert.Contains(
                        normalizedOutput,
                        "dotnet test failed with exit code 23.",
                        diagnostic);
                }
            }
            finally
            {
                if (privateTestRoot is not null && Directory.Exists(privateTestRoot))
                {
                    TestFixtureFileSystem.DeleteDirectoryIfExists(privateTestRoot);
                }

                TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
            }
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    [DataRow(null)]
    [DataRow("prepare-test-fixtures.ps1")]
    [DataRow("update-third-party-notices.ps1")]
    public async Task VerifyRelease_PreparationAndLicenseRemainCheckedBeforeBuildAsync(string? failingScript)
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var fixtureRoot = Path.Combine(TestTempRoot.Current, nameof(VerifyReleaseChildScriptTests), Guid.NewGuid().ToString("N"));
        try
        {
            var fixture = WriteFixture(repositoryRoot, fixtureRoot,
                new ReleaseCase("preparation license ordering", failingScript,
                    failingScript is null ? FailureMode.None : FailureMode.Exit, false, null, true));
            var result = await RunVerifyReleaseAsync(fixture, false);
            var diagnostic = result.StdOut + result.StdErr;
            Assert.AreEqual(failingScript is null, result.ExitCode == 0, diagnostic);
            var phases = File.ReadAllLines(Path.Combine(fixtureRoot, "phases.txt"));
            var restore = Array.IndexOf(phases, "restore");
            var samples = Array.IndexOf(phases, "prepare-test-fixtures.ps1");
            var license = Array.IndexOf(phases, "update-third-party-notices.ps1");
            var build = Array.IndexOf(phases, "build");
            Assert.IsTrue(restore >= 0 && samples > restore, diagnostic);
            if (failingScript == "prepare-test-fixtures.ps1")
                Assert.AreEqual(-1, license, diagnostic);
            else
                Assert.IsTrue(license > samples, diagnostic);
            if (failingScript is null)
                Assert.IsTrue(build > license, diagnostic);
            else
            {
                Assert.AreEqual(-1, build, diagnostic);
                Assert.AreEqual(-1, Array.IndexOf(phases, "test"), diagnostic);
                Assert.AreEqual(-1, Array.IndexOf(phases, "publish"), diagnostic);
            }
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task VerifyRelease_ReleaseEvidenceRunsEveryNonTestGateAndOnlyForTheProvenCommitAsync()
    {
        // valid: every gate, build and publish run and dotnet test does not.
        // Every other case fails before any gate or dotnet phase.
        var cases = new (string Name, string Record, string? Tamper, string ExtraArguments, string? ExpectedText)[]
        {
            ("valid record for the checked-out commit", "valid", null, "-RequireConsumedFragments", null),
            ("record for another commit", "other-sha", null, "-RequireConsumedFragments", "not the checked-out"),
            ("record for another tree", "other-tree", null, "-RequireConsumedFragments", "not the checked-out"),
            ("tracked edit after the record", "valid", "tracked", "-RequireConsumedFragments", "tracked changes"),
            ("wrong schema", "schema", null, "-RequireConsumedFragments", "not a roslyn-mcp-release-evidence/1 document"),
            ("missing record", "missing", null, "-RequireConsumedFragments", "Release evidence record is missing"),
            ("without consumed-fragment enforcement", "valid", null, "", "requires NoCoverage and RequireConsumedFragments"),
            ("with a network exclusion", "valid", null, "-RequireConsumedFragments -ExcludeNetworkTests", "requires NoCoverage and RequireConsumedFragments"),
        };

        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        foreach (var testCase in cases)
        {
            var fixtureRoot = Path.Combine(TestTempRoot.Current, nameof(VerifyReleaseChildScriptTests), Guid.NewGuid().ToString("N"));
            try
            {
                var fixture = WriteFixture(repositoryRoot, fixtureRoot, new ReleaseCase(
                    testCase.Name, FailingScript: null, FailureMode.None, RequireConsumedFragments: true, ExpectedText: null, ShouldReachDotnet: true));
                var wrapper = Path.Combine(fixtureRoot, "verify-release-evidence-fixture.ps1");
                await File.WriteAllTextAsync(wrapper,
                    ". (Join-Path $PSScriptRoot 'fake-dotnet.ps1')\n" +
                    "& (Join-Path $PSScriptRoot 'eng/verify-release.ps1') -NoCoverage " + testCase.ExtraArguments +
                    " -ReleaseEvidencePath (Join-Path $PSScriptRoot 'release-evidence.json')\n");
                foreach (var git in new[]
                {
                    new[] { "init", "--quiet" },
                    ["config", "user.email", "fixture@example.invalid"],
                    ["config", "user.name", "fixture"],
                    ["config", "commit.gpgsign", "false"],
                    ["add", "-A"],
                    ["commit", "--quiet", "-m", "release"],
                })
                {
                    var gitResult = await PwshScriptRunner.RunExecutableAsync("git", git, environment: null, fixtureRoot, TimeSpan.FromSeconds(30), description: "git");
                    Assert.AreEqual(0, gitResult.ExitCode, gitResult.StdErr);
                }

                var head = (await PwshScriptRunner.RunExecutableAsync("git", ["rev-parse", "HEAD"], environment: null, fixtureRoot, TimeSpan.FromSeconds(30), description: "git")).StdOut.Trim();
                var tree = (await PwshScriptRunner.RunExecutableAsync("git", ["rev-parse", "HEAD^{tree}"], environment: null, fixtureRoot, TimeSpan.FromSeconds(30), description: "git")).StdOut.Trim();
                var record = new Dictionary<string, object>
                {
                    ["schema"] = testCase.Record == "schema" ? "other/1" : "roslyn-mcp-release-evidence/1",
                    ["releaseSha"] = testCase.Record == "other-sha" ? new string('a', 40) : head,
                    ["releaseTree"] = testCase.Record == "other-tree" ? new string('b', 40) : tree,
                    ["validateRunId"] = 601,
                    ["baseRunId"] = 501,
                };
                if (testCase.Record != "missing")
                {
                    await File.WriteAllTextAsync(Path.Combine(fixtureRoot, "release-evidence.json"), System.Text.Json.JsonSerializer.Serialize(record));
                }
                if (testCase.Tamper == "tracked")
                {
                    await File.AppendAllTextAsync(Path.Combine(fixtureRoot, "RoslynMcp.slnx"), "\n");
                }

                var result = await PwshScriptRunner.RunAsync(
                    ["-NoProfile", "-File", wrapper],
                    workingDirectory: fixtureRoot,
                    environment: new Dictionary<string, string?>
                    {
                        ["ROSLYNMCP_DOTNET_SENTINEL"] = fixture.DotnetSentinelPath,
                        ["ROSLYNMCP_DOTNET_ARGUMENTS"] = fixture.DotnetArgumentsPath,
                    },
                    timeout: TimeSpan.FromSeconds(60),
                    description: "verify-release evidence fixture");
                var output = PowerShellOutputNormalizer.Normalize(result.StdOut + result.StdErr);
                var diagnostic = $"{testCase.Name}: exit={result.ExitCode} output={output}";

                if (testCase.ExpectedText is null)
                {
                    Assert.AreEqual(0, result.ExitCode, diagnostic);
                    Assert.AreEqual(0, ReadDotnetCalls(fixture, "test").Length, $"{diagnostic}: the proven suite must not re-run.");
                    Assert.AreEqual(1, ReadDotnetCalls(fixture, "build").Length, diagnostic);
                    Assert.AreEqual(1, ReadDotnetCalls(fixture, "publish").Length, diagnostic);
                    var phases = await File.ReadAllTextAsync(Path.Combine(fixtureRoot, "phases.txt"));
                    foreach (var child in _childScripts.Where(child => child.FileName != "prepare-test-fixtures.ps1"))
                    {
                        StringAssert.Contains(phases, child.FileName, $"{diagnostic}: every non-test gate must still run.");
                    }
                    StringAssert.Contains(output, "Tests: not re-run; release evidence", diagnostic);
                    continue;
                }

                Assert.AreNotEqual(0, result.ExitCode, diagnostic);
                StringAssert.Contains(output, testCase.ExpectedText, diagnostic);
                Assert.IsFalse(File.Exists(fixture.DotnetSentinelPath), $"{diagnostic}: refusal must precede every dotnet phase.");
                Assert.IsFalse(File.Exists(Path.Combine(fixtureRoot, "phases.txt")), $"{diagnostic}: refusal must precede every gate.");
            }
            finally
            {
                TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
            }
        }
    }

    private static ReleaseFixture WriteFixture(
        string repositoryRoot,
        string fixtureRoot,
        ReleaseCase testCase)
    {
        var fixtureEngDirectory = Path.Combine(fixtureRoot, "eng");
        Directory.CreateDirectory(fixtureEngDirectory);

        File.Copy(
            Path.Combine(repositoryRoot, "eng", "verify-release.ps1"),
            Path.Combine(fixtureEngDirectory, "verify-release.ps1"));
        File.Copy(
            Path.Combine(repositoryRoot, "eng", "prepare-validation-dependencies.ps1"),
            Path.Combine(fixtureEngDirectory, "prepare-validation-dependencies.ps1"));
        File.WriteAllText(Path.Combine(fixtureRoot, "RoslynMcp.slnx"), "<Solution />");

        foreach (var child in _childScripts)
        {
            var failureMode = string.Equals(
                child.FileName,
                testCase.FailingScript,
                StringComparison.Ordinal)
                ? testCase.FailureMode
                : FailureMode.None;
            File.WriteAllText(
                Path.Combine(fixtureEngDirectory, child.FileName),
                CreateChildScript(failureMode));
        }

        var dotnetSentinelPath = Path.Combine(fixtureRoot, "dotnet-invoked.txt");
        var dotnetArgumentsPath = Path.Combine(fixtureRoot, "dotnet-arguments.jsonl");
        WriteFakeDotnetFunction(fixtureRoot);
        var wrapperPath = WriteVerifyReleaseWrapper(fixtureRoot);

        return new ReleaseFixture(
            wrapperPath,
            dotnetSentinelPath,
            dotnetArgumentsPath,
            fixtureRoot);
    }

    private static string CreateChildScript(FailureMode failureMode)
    {
        var failure = failureMode switch
        {
            FailureMode.Exit => $"exit {_childFailureExitCode}",
            FailureMode.Throw => "throw 'fixture terminating error'",
            _ => "# Success deliberately has no explicit exit so stale exit state is observable.",
        };

        return $$"""
            param(
                [string]$RepoRoot,
                [switch]$RequireConsumedFragments,
                [switch]$Quiet,
                [string]$SolutionPath,
                [switch]$Verify,
                [switch]$VerifyRestoredLicenses
            )

            [IO.File]::AppendAllText((Join-Path $PSScriptRoot '../phases.txt'), ($MyInvocation.MyCommand.Name + [Environment]::NewLine))

            {{failure}}

            if ($MyInvocation.MyCommand.Name -eq 'verify-registry-readiness.ps1' -and -not $Quiet) {
                throw 'registry quiet switch missing'
            }
            if ($MyInvocation.MyCommand.Name -eq 'update-third-party-notices.ps1' -and
                (-not $Verify -or -not $VerifyRestoredLicenses -or [string]::IsNullOrWhiteSpace($RepoRoot) -or
                $SolutionPath -cne (Join-Path $RepoRoot 'RoslynMcp.slnx'))) {
                throw 'restored license verification switches missing'
            }
            """;
    }

    private static void WriteFakeDotnetFunction(string fixtureRoot)
    {
        File.WriteAllText(
            Path.Combine(fixtureRoot, "fake-dotnet.ps1"),
            """
            function global:dotnet {
                if ($env:MSBUILDDISABLENODEREUSE -ne '1' -or
                    $env:DOTNET_CLI_USE_MSBUILD_SERVER -ne '0' -or
                    $env:UseSharedCompilation -ne 'false') {
                    throw 'Verifier must disable shared build servers before every dotnet phase.'
                }
                $arguments = @($args)
                [IO.File]::AppendAllText((Join-Path $PSScriptRoot 'phases.txt'), ($arguments[0] + [Environment]::NewLine))
                [System.IO.File]::WriteAllText($env:ROSLYNMCP_DOTNET_SENTINEL, 'invoked')
                [System.IO.File]::AppendAllText(
                    $env:ROSLYNMCP_DOTNET_ARGUMENTS,
                    (($arguments | ConvertTo-Json -Compress) + [System.Environment]::NewLine))
                $global:LASTEXITCODE = 0

                if ($arguments.Count -gt 0 -and $arguments[0] -eq $env:ROSLYNMCP_DOTNET_FAIL_STEP) {
                    $global:LASTEXITCODE = 23
                    return
                }

                if ($arguments.Count -gt 0 -and $arguments[0] -eq 'msbuild') {
                    Write-Output 'C:/fixture/RoslynMcp.Tests.dll'
                    return
                }
                if ($arguments.Count -gt 0 -and $arguments[0] -eq 'publish') {
                    if ($env:ROSLYNMCP_DOTNET_PUBLISH_MODE -eq 'empty') {
                        return
                    }

                    $outputIndex = [Array]::IndexOf($arguments, '-o')
                    if ($outputIndex -lt 0 -or $outputIndex + 1 -ge $arguments.Count) {
                        $global:LASTEXITCODE = 24
                        return
                    }
                    $publishDirectory = $arguments[$outputIndex + 1]
                    [System.IO.Directory]::CreateDirectory($publishDirectory) | Out-Null
                    [System.IO.File]::WriteAllText(
                        (Join-Path $publishDirectory 'RoslynMcp.Host.Stdio.dll'),
                        'fresh publish output')
                    return
                }
                if ($arguments.Count -eq 0 -or $arguments[0] -ne 'test') {
                    return
                }
                if ($env:ROSLYNMCP_DOTNET_TEST_FAIL -eq '1') {
                    $global:LASTEXITCODE = 23
                    return
                }
                if ($env:ROSLYNMCP_DOTNET_TRX_MODE -eq 'missing') {
                    return
                }

                $trxArgument = $arguments |
                    Where-Object { $_ -is [string] -and $_.StartsWith('trx;LogFileName=', [System.StringComparison]::Ordinal) } |
                    Select-Object -Last 1
                if ([string]::IsNullOrWhiteSpace($trxArgument)) {
                    return
                }

                $trxPath = $trxArgument.Substring('trx;LogFileName='.Length)
                $contents = switch ($env:ROSLYNMCP_DOTNET_TRX_MODE) {
                    'malformed' { '<TestRun><broken>'; break }
                    'empty' { '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010" />'; break }
                    'zero' {
                        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><ResultSummary outcome="Completed"><Counters total="0" executed="0" passed="0" failed="0" /></ResultSummary></TestRun>'
                        break
                    }
                    'classes' {
                        # One passed case per named class, shaped like an MSTest TRX: results join
                        # to their class through the test definition id.
                        $definitions = ''
                        $results = ''
                        $ordinal = 0
                        foreach ($className in @($env:ROSLYNMCP_DOTNET_TRX_CLASSES -split ',')) {
                            $ordinal++
                            $testId = '00000000-0000-0000-0000-{0:D12}' -f $ordinal
                            $definitions += '<UnitTest id="{0}"><TestMethod className="{1}" name="Case" /></UnitTest>' -f $testId, $className
                            $results += '<UnitTestResult testId="{0}" outcome="Passed" />' -f $testId
                        }
                        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>{0}</Results><TestDefinitions>{1}</TestDefinitions><ResultSummary outcome="Completed"><Counters total="{2}" executed="{2}" passed="{2}" failed="0" /></ResultSummary></TestRun>' -f $results, $definitions, $ordinal
                        break
                    }
                    default {
                        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary></TestRun>'
                    }
                }
                [System.IO.File]::WriteAllText($trxPath, $contents)
            }
            """);
    }

    private static string WriteVerifyReleaseWrapper(string fixtureRoot)
    {
        var wrapperPath = Path.Combine(fixtureRoot, "verify-release-fixture.ps1");
        File.WriteAllText(
            wrapperPath,
            """
            param(
                [switch]$NoCoverage,
                [switch]$RequireConsumedFragments,
                [switch]$TestShardOnly,
                [int]$TestShardIndex = 0,
                [int]$TestShardCount = 1,
                [string]$OutputRoot = 'artifacts'
            )

            . (Join-Path $PSScriptRoot 'fake-dotnet.ps1')
            $before = @{}
            foreach ($name in @('MSBUILDDISABLENODEREUSE', 'DOTNET_CLI_USE_MSBUILD_SERVER', 'UseSharedCompilation')) {
                $before[$name] = [Environment]::GetEnvironmentVariable($name)
            }
            try {
                & (Join-Path $PSScriptRoot 'eng/verify-release.ps1') `
                -NoCoverage:$NoCoverage `
                -RequireConsumedFragments:$RequireConsumedFragments `
                -TestShardOnly:$TestShardOnly `
                -TestShardIndex $TestShardIndex `
                -TestShardCount $TestShardCount `
                -OutputRoot $OutputRoot
            }
            finally {
                foreach ($name in $before.Keys) {
                    if ([Environment]::GetEnvironmentVariable($name) -cne $before[$name]) {
                        throw "Verifier did not restore $name."
                    }
                }
            }
            """);
        return wrapperPath;
    }

    private const string DocsConsumerListFileName = "docs-tier-test-consumers.json";

    /// <summary>
    /// Wraps the body of ci.yml's "Verify release build (pull request)" step, verbatim, behind the
    /// environment a routed leg gives it, so the tests execute the workflow's own parameter
    /// selection rather than a copy of it.
    /// </summary>
    private static ReleaseFixture WriteWorkflowReleaseStepWrapper(
        string repositoryRoot,
        ReleaseFixture fixture,
        string testScope,
        int shardIndex,
        int shardCount,
        bool artifactOwner,
        string linuxShardBuildSeconds)
    {
        var workflow = File.ReadAllText(Path.Combine(repositoryRoot, ".github", "workflows", "ci.yml")).Replace("\r\n", "\n");
        var stepStart = workflow.IndexOf("- name: Verify release build (pull request)", StringComparison.Ordinal);
        Assert.IsTrue(stepStart >= 0);
        const string RunMarker = "        run: |\n";
        var runStart = workflow.IndexOf(RunMarker, stepStart, StringComparison.Ordinal);
        Assert.IsTrue(runStart >= 0);
        runStart += RunMarker.Length;
        var runEnd = workflow.IndexOf("\n      - ", runStart, StringComparison.Ordinal);
        Assert.IsTrue(runEnd > runStart);
        var command = string.Join('\n', workflow[runStart..runEnd].Split('\n')
            .Select(line => line.StartsWith("          ", StringComparison.Ordinal) ? line[10..] : line));
        Assert.IsFalse(command.Contains("${{", StringComparison.Ordinal), "Every workflow expression must be resolved for this executed route.");

        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var wrapper = Path.Combine(fixture.RepositoryRoot, "workflow-release-step.ps1");
        File.WriteAllText(wrapper,
            "$ErrorActionPreference = 'Stop'\n" +
            "$env:HOSTED_IMAGE = 'ubuntu-latest'\n" +
            $"$env:LINUX_SHARD_BUILD_SECONDS = '{linuxShardBuildSeconds}'\n" +
            $"$env:TEST_SHARD_INDEX = '{shardIndex.ToString(invariant)}'\n" +
            $"$env:TEST_SHARD_COUNT = '{shardCount.ToString(invariant)}'\n" +
            $"$env:TEST_SCOPE = '{testScope}'\n" +
            $"$env:ARTIFACT_OWNER = '{(artifactOwner ? "true" : "false")}'\n" +
            ". (Join-Path $PSScriptRoot 'fake-dotnet.ps1')\n" + command);
        return fixture with { ScriptPath = wrapper };
    }

    private static string[][] ReadDotnetCalls(ReleaseFixture fixture, string verb)
    {
        if (!File.Exists(fixture.DotnetArgumentsPath))
        {
            return [];
        }

        return File.ReadAllLines(fixture.DotnetArgumentsPath)
            .Select(line => System.Text.Json.JsonSerializer.Deserialize<string[]>(line)!)
            .Where(arguments => arguments[0] == verb)
            .ToArray();
    }

    private static void WriteFakeShardPlanner(string fixtureRoot)
    {
        File.WriteAllText(
            Path.Combine(fixtureRoot, "eng", "get-test-shard-plan.ps1"),
            """
            param(
                [Parameter(Mandatory)][string]$TestAssemblyPath,
                [Parameter(Mandatory)][int]$TestShardCount,
                [Parameter(Mandatory)][int]$TestShardIndex,
                [string]$DurationProfilePath,
                [string]$HostedImage,
                [double[]]$ShardBuildSeconds
            )

            $catalog = @(
                [pscustomobject]@{ ClassName = 'RoslynMcp.Tests.DocumentationContract' },
                [pscustomobject]@{ ClassName = 'RoslynMcp.Tests.ShardSentinel0' },
                [pscustomobject]@{ ClassName = 'RoslynMcp.Tests.ShardSentinel1' }
            )
            if ($TestShardCount -eq 1 -and $TestShardIndex -eq 0) {
                # The policy-docs leg asks only for the class catalog: one unprofiled shard.
                if ($HostedImage -or $DurationProfilePath -or $PSBoundParameters.ContainsKey('ShardBuildSeconds')) {
                    throw 'The class catalog request must not carry hosted duration inputs.'
                }
                $allClasses = ($catalog | ForEach-Object { "ClassName=$($_.ClassName)" }) -join '|'
                [pscustomobject]@{
                    SchemaVersion = 1
                    WeightingMode = 'static-cases'
                    ProfiledClassCount = 0
                    FallbackClassCount = 0
                    SelectedFilter = $allClasses
                    TestClasses = $catalog
                    Shards = @(
                        [pscustomobject]@{
                            Index = 0; ClassCount = 3; StaticCaseWeight = 3; BalanceWeight = 3.0
                            Filter = $allClasses
                        }
                    )
                } | ConvertTo-Json -Depth 4
                return
            }
            if ($TestShardCount -ne 2 -or $TestShardIndex -lt 0 -or $TestShardIndex -gt 1) {
                throw "Unexpected shard selection $TestShardIndex/$TestShardCount."
            }
            if ([string]::IsNullOrWhiteSpace($DurationProfilePath) -ne
                [string]::IsNullOrWhiteSpace($HostedImage)) {
                throw 'Hosted image and duration profile must be supplied together.'
            }
            if ($HostedImage -and ($HostedImage -cne 'ubuntu-latest' -or
                (Split-Path -Leaf $DurationProfilePath) -cne 'shard-duration-profile.json')) {
                throw 'Unexpected hosted duration profile selection.'
            }
            if ($HostedImage -ceq 'ubuntu-latest' -and ($ShardBuildSeconds -join ',') -cne '52,68') {
                throw 'The workflow must supply both measured Linux build times in shard order.'
            }

            $filters = @(
                'ClassName=RoslynMcp.Tests.DocumentationContract|ClassName=RoslynMcp.Tests.ShardSentinel0',
                'ClassName=RoslynMcp.Tests.ShardSentinel1'
            )
            [pscustomobject]@{
                SchemaVersion = 1
                WeightingMode = if ($HostedImage) { 'hosted-duration' } else { 'static-cases' }
                ProfiledClassCount = if ($HostedImage) { 3 } else { 0 }
                FallbackClassCount = 0
                SelectedFilter = $filters[$TestShardIndex]
                TestClasses = $catalog
                Shards = @(
                    [pscustomobject]@{
                        Index = 0; ClassCount = 2; StaticCaseWeight = 2; BalanceWeight = 2.0
                        Filter = $filters[0]
                    },
                    [pscustomobject]@{
                        Index = 1; ClassCount = 1; StaticCaseWeight = 1; BalanceWeight = 1.0
                        Filter = $filters[1]
                    }
                )
            } | ConvertTo-Json -Depth 4
            """);
    }

    private static string WriteCleanupDenialWrapper(string fixtureRoot)
    {
        var wrapperPath = Path.Combine(fixtureRoot, "verify-release-with-cleanup-denial.ps1");
        File.WriteAllText(
            wrapperPath,
            """
            param(
                [switch]$NoCoverage,
                [switch]$RequireConsumedFragments,
                [switch]$TestShardOnly,
                [int]$TestShardIndex = 0,
                [int]$TestShardCount = 1
            )

            . (Join-Path $PSScriptRoot 'fake-dotnet.ps1')
            $script:cleanupAttempts = 0
            function global:Remove-Item {
                [CmdletBinding()]
                param(
                    [Parameter(Mandatory)]
                    [string]$LiteralPath,
                    [switch]$Recurse,
                    [switch]$Force
                )

                $script:cleanupAttempts++
                [System.IO.File]::WriteAllText(
                    $env:ROSLYNMCP_CLEANUP_ATTEMPTS,
                    $script:cleanupAttempts.ToString([System.Globalization.CultureInfo]::InvariantCulture))
                [System.IO.File]::WriteAllText($env:ROSLYNMCP_CLEANUP_TARGET, $LiteralPath)

                if ($env:ROSLYNMCP_CLEANUP_MODE -eq 'persistent') {
                    throw [System.UnauthorizedAccessException]::new('fixture cleanup denial')
                }

                if ($script:cleanupAttempts -eq 1) {
                    throw [System.IO.IOException]::new('fixture cleanup denial')
                }

                Microsoft.PowerShell.Management\Remove-Item @PSBoundParameters
            }

            & (Join-Path $PSScriptRoot 'eng/verify-release.ps1') `
                -NoCoverage:$NoCoverage `
                -RequireConsumedFragments:$RequireConsumedFragments `
                -TestShardOnly:$TestShardOnly `
                -TestShardIndex $TestShardIndex `
                -TestShardCount $TestShardCount
            """);
        return wrapperPath;
    }

    private static void AssertPrivateTestRoot(string path)
    {
        var canonicalPath = Path.GetFullPath(path);
        var testRunParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "RoslynMcpTestRuns"));
        var relativePath = Path.GetRelativePath(testRunParent, canonicalPath);
        Assert.IsTrue(
            relativePath.Length == 32 && relativePath.All(Uri.IsHexDigit),
            $"Unexpected private test-root shape: {canonicalPath}");
    }

    private static Task<PwshScriptResult> RunVerifyReleaseAsync(
        ReleaseFixture fixture,
        bool requireConsumedFragments,
        string? cleanupMode = null,
        bool failDotnetTest = false,
        string? failDotnetStep = null,
        string? trxMode = null,
        string? trxClasses = null,
        string? publishMode = null,
        string? outputRoot = null,
        bool testShardOnly = false,
        int testShardIndex = 0,
        int testShardCount = 1)
    {
        var arguments = new List<string>
        {
            "-NoProfile",
            "-File",
            fixture.ScriptPath,
            "-NoCoverage",
        };
        if (requireConsumedFragments)
        {
            arguments.Add("-RequireConsumedFragments");
        }
        if (testShardOnly)
        {
            arguments.Add("-TestShardOnly");
        }
        arguments.Add("-TestShardIndex");
        arguments.Add(testShardIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
        arguments.Add("-TestShardCount");
        arguments.Add(testShardCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (outputRoot is not null)
        {
            arguments.Add("-OutputRoot");
            arguments.Add(outputRoot);
        }

        var environment = new Dictionary<string, string?>
        {
            ["ROSLYNMCP_DOTNET_SENTINEL"] = fixture.DotnetSentinelPath,
            ["ROSLYNMCP_DOTNET_ARGUMENTS"] = fixture.DotnetArgumentsPath,
            ["MSBUILDDISABLENODEREUSE"] = "0",
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "1",
            ["UseSharedCompilation"] = "true",
        };
        if (cleanupMode is not null)
        {
            environment["ROSLYNMCP_CLEANUP_MODE"] = cleanupMode;
            environment["ROSLYNMCP_CLEANUP_ATTEMPTS"] = Path.Combine(
                fixture.RepositoryRoot,
                "cleanup-attempts.txt");
            environment["ROSLYNMCP_CLEANUP_TARGET"] = Path.Combine(
                fixture.RepositoryRoot,
                "cleanup-target.txt");
        }

        if (failDotnetTest)
        {
            environment["ROSLYNMCP_DOTNET_TEST_FAIL"] = "1";
        }
        if (failDotnetStep is not null)
        {
            environment["ROSLYNMCP_DOTNET_FAIL_STEP"] = failDotnetStep;
        }
        if (trxMode is not null)
        {
            environment["ROSLYNMCP_DOTNET_TRX_MODE"] = trxMode;
        }
        if (trxClasses is not null)
        {
            environment["ROSLYNMCP_DOTNET_TRX_CLASSES"] = trxClasses;
        }
        if (publishMode is not null)
        {
            environment["ROSLYNMCP_DOTNET_PUBLISH_MODE"] = publishMode;
        }

        return PwshScriptRunner.RunAsync(
            arguments,
            workingDirectory: fixture.RepositoryRoot,
            environment: environment,
            timeout: TimeSpan.FromSeconds(30),
            description: "verify-release fixture");
    }

    private enum FailureMode
    {
        None,
        Exit,
        Throw,
    }

    private sealed record ChildScript(
        string FileName,
        string Description,
        bool RunsAfterRestore = false);

    private sealed record ReleaseCase(
        string Name,
        string? FailingScript,
        FailureMode FailureMode,
        bool RequireConsumedFragments,
        string? ExpectedText,
        bool ShouldReachDotnet);

    private sealed record ReleaseFixture(
        string ScriptPath,
        string DotnetSentinelPath,
        string DotnetArgumentsPath,
        string RepositoryRoot);

    private sealed record CleanupCase(
        string Name,
        string Mode,
        int ExpectedExitCode,
        int ExpectedAttempts,
        bool ShouldPublish,
        bool FailDotnetTest);

    private sealed record TrxCase(string Mode, string ExpectedText);
}
