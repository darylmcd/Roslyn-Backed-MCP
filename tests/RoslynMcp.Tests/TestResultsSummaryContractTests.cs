using System.Globalization;
using System.Text.Json;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
[TestCategory("Process")]
public sealed class TestResultsSummaryContractTests
{
    private const string SummarizerDescription = "test-results summarizer";
    private const string CollectorDescription = "hosted shard timing collector";

    private static readonly TimeSpan _processTimeout = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task Summary_AggregatesMultipleTrxFilesAndAppendsSanitizedMarkdownAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var firstTrxPath = Path.Combine(fixtureRoot, "first.trx");
            var secondTrxPath = Path.Combine(fixtureRoot, "nested", "SECOND.TRX");
            Directory.CreateDirectory(Path.GetDirectoryName(secondTrxPath)!);
            await File.WriteAllTextAsync(firstTrxPath, FirstTrx);
            await File.WriteAllTextAsync(secondTrxPath, SecondTrx);

            var outputPath = Path.Combine(fixtureRoot, "summary.md");
            await File.WriteAllTextAsync(outputPath, "existing summary content");
            var result = await RunScriptAsync(
                "-ResultsPath", fixtureRoot,
                "-OutputPath", outputPath);

            AssertSucceeded(result);
            Assert.AreEqual(string.Empty, result.StdOut);
            var markdown = await File.ReadAllTextAsync(outputPath);
            StringAssert.StartsWith(markdown, "existing summary content");
            StringAssert.Contains(
                markdown,
                "| 5 | 2 | 2 | 1 | 0 | 00:00:10.5 |");
            StringAssert.Contains(
                markdown,
                @"| Example.Failing.Fails | 00:00:04 | 1 | 00:00:04 |");
            StringAssert.Contains(
                markdown,
                @"| Example.Slow\| Class.Case\|One | 00:00:03.5 | 2 | 00:00:02.5 |");
            StringAssert.Contains(
                markdown,
                @"| Example.Slow\| Class | 00:00:03.5 | 2 | 00:00:02.5 |");
            Assert.IsTrue(
                markdown.IndexOf("Example.Failing.Fails", StringComparison.Ordinal) <
                markdown.IndexOf(@"Example.Slow\| Class.Case\|One", StringComparison.Ordinal),
                "Methods must be ordered by summed duration descending.");
            Assert.IsFalse(
                markdown.Contains("private-source", StringComparison.OrdinalIgnoreCase),
                "TRX codeBase/source-path metadata must never reach the summary.");
            Assert.IsFalse(
                markdown.Contains("\nClass", StringComparison.Ordinal),
                "Names must not inject new table rows.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task CrossRun_AggregatesPerRunMediansAndParameterizedBreakdownAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            // Three runs with skewed parameterized row durations ([1, 1, 10] in run-1) so median rows x
            // median per-row != median sum, and SingleCase has a higher per-row median (5.0s > 1.0s) but lower
            // median sum (5.0s < 12.0s) so sum-based ranking is exercised. run-1 splits across two shards.
            var run1Shard1 = """
                <?xml version="1.0" encoding="utf-8"?>
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>
                    <UnitTestResult testId="p1" testName="param (1)" outcome="Passed" duration="00:00:01.0000000" />
                    <UnitTestResult testId="p2" testName="param (2)" outcome="Passed" duration="00:00:01.0000000" />
                  </Results>
                  <TestDefinitions>
                    <UnitTest id="p1"><TestMethod className="Example.Alpha" name="ParamCase" /></UnitTest>
                    <UnitTest id="p2"><TestMethod className="Example.Alpha" name="ParamCase" /></UnitTest>
                  </TestDefinitions>
                </TestRun>
                """;
            var run1Shard2 = """
                <?xml version="1.0" encoding="utf-8"?>
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>
                    <UnitTestResult testId="p3" testName="param (3)" outcome="Passed" duration="00:00:10.0000000" />
                    <UnitTestResult testId="b1" testName="single" outcome="Passed" duration="00:00:05.0000000" />
                  </Results>
                  <TestDefinitions>
                    <UnitTest id="p3"><TestMethod className="Example.Alpha" name="ParamCase" /></UnitTest>
                    <UnitTest id="b1"><TestMethod className="Example.Beta" name="SingleCase" /></UnitTest>
                  </TestDefinitions>
                </TestRun>
                """;
            var run2Trx = """
                <?xml version="1.0" encoding="utf-8"?>
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>
                    <UnitTestResult testId="p1" testName="param (1)" outcome="Passed" duration="00:00:02.0000000" />
                    <UnitTestResult testId="p2" testName="param (2)" outcome="Passed" duration="00:00:02.0000000" />
                    <UnitTestResult testId="p3" testName="param (3)" outcome="Passed" duration="00:00:20.0000000" />
                    <UnitTestResult testId="b1" testName="single" outcome="Passed" duration="00:00:07.0000000" />
                  </Results>
                  <TestDefinitions>
                    <UnitTest id="p1"><TestMethod className="Example.Alpha" name="ParamCase" /></UnitTest>
                    <UnitTest id="p2"><TestMethod className="Example.Alpha" name="ParamCase" /></UnitTest>
                    <UnitTest id="p3"><TestMethod className="Example.Alpha" name="ParamCase" /></UnitTest>
                    <UnitTest id="b1"><TestMethod className="Example.Beta" name="SingleCase" /></UnitTest>
                  </TestDefinitions>
                </TestRun>
                """;
            var run3Trx = """
                <?xml version="1.0" encoding="utf-8"?>
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>
                    <UnitTestResult testId="p1" testName="param (1)" outcome="Passed" duration="00:00:00.5000000" />
                    <UnitTestResult testId="p2" testName="param (2)" outcome="Passed" duration="00:00:00.5000000" />
                    <UnitTestResult testId="p3" testName="param (3)" outcome="Passed" duration="00:00:05.0000000" />
                    <UnitTestResult testId="b1" testName="single" outcome="Passed" duration="00:00:03.0000000" />
                  </Results>
                  <TestDefinitions>
                    <UnitTest id="p1"><TestMethod className="Example.Alpha" name="ParamCase" /></UnitTest>
                    <UnitTest id="p2"><TestMethod className="Example.Alpha" name="ParamCase" /></UnitTest>
                    <UnitTest id="p3"><TestMethod className="Example.Alpha" name="ParamCase" /></UnitTest>
                    <UnitTest id="b1"><TestMethod className="Example.Beta" name="SingleCase" /></UnitTest>
                  </TestDefinitions>
                </TestRun>
                """;

            await WriteRunTrxAsync(fixtureRoot, "run-1", "shard-1.trx", run1Shard1);
            await WriteRunTrxAsync(fixtureRoot, "run-1", "shard-2.trx", run1Shard2);
            await WriteRunTrxAsync(fixtureRoot, "run-2", "all.trx", run2Trx);
            await WriteRunTrxAsync(fixtureRoot, "run-3", "all.trx", run3Trx);

            var result = await RunScriptAsync("-ResultsPath", fixtureRoot, "-CrossRun");

            AssertSucceeded(result);
            StringAssert.Contains(result.StdOut, "| 3 | 4 | 0 | 17.0s |");
            StringAssert.Contains(result.StdOut, "| Example.Alpha | 12.0s | 3 |");
            StringAssert.Contains(result.StdOut, "| Example.Beta | 5.0s | 1 |");
            StringAssert.Contains(result.StdOut, "| Example.Alpha.ParamCase | 3 | 1.0s | 12.0s |");
            StringAssert.Contains(result.StdOut, "| Example.Beta.SingleCase | 1 | 5.0s | 5.0s |");
            Assert.IsFalse(
                result.StdOut.Contains(" x ", StringComparison.Ordinal) ||
                result.StdOut.Contains(" = ", StringComparison.Ordinal),
                "Cross-run method breakdown must not render a multiplication/equality formula.");
            Assert.IsTrue(
                result.StdOut.IndexOf("| Example.Alpha.ParamCase |", StringComparison.Ordinal) <
                result.StdOut.IndexOf("| Example.Beta.SingleCase |", StringComparison.Ordinal),
                "Slowest methods must rank by median per-run sum, not median per-row.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task CrossRun_TestCategoryAggregatesUncategorizedAndMultiCategoryCasesAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            string BuildCategoryTrx(double uncatSec, double procSec, double multiSec) => $"""
                <?xml version="1.0" encoding="utf-8"?>
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>
                    <UnitTestResult testId="u" testName="uncat" outcome="Passed" duration="00:00:{uncatSec.ToString("00.0", CultureInfo.InvariantCulture)}" />
                    <UnitTestResult testId="p" testName="proc" outcome="Passed" duration="00:00:{procSec.ToString("00.0", CultureInfo.InvariantCulture)}" />
                    <UnitTestResult testId="m" testName="multi" outcome="Passed" duration="00:00:{multiSec.ToString("00.0", CultureInfo.InvariantCulture)}" />
                  </Results>
                  <TestDefinitions>
                    <UnitTest id="u"><TestMethod className="Example.Cat" name="Uncat" /></UnitTest>
                    <UnitTest id="p">
                      <TestCategory><TestCategoryItem TestCategory="Process" /></TestCategory>
                      <TestMethod className="Example.Cat" name="Proc" />
                    </UnitTest>
                    <UnitTest id="m">
                      <TestCategory>
                        <TestCategoryItem TestCategory="Process" />
                        <TestCategoryItem TestCategory="RepoSolution" />
                      </TestCategory>
                      <TestMethod className="Example.Cat" name="Multi" />
                    </UnitTest>
                  </TestDefinitions>
                </TestRun>
                """;

            await WriteRunTrxAsync(fixtureRoot, "run-a", "r.trx", BuildCategoryTrx(2.0, 4.0, 6.0));
            await WriteRunTrxAsync(fixtureRoot, "run-b", "r.trx", BuildCategoryTrx(4.0, 8.0, 10.0));

            var result = await RunScriptAsync("-ResultsPath", fixtureRoot, "-CrossRun");

            AssertSucceeded(result);
            StringAssert.Contains(result.StdOut, "| Process | 14.0s | 2 |");
            StringAssert.Contains(result.StdOut, "| RepoSolution | 8.0s | 1 |");
            StringAssert.Contains(result.StdOut, "| (none) | 3.0s | 1 |");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task CrossRun_CountsExecutedVsNotExecutedAccuratelyAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var run1 = """
                <?xml version="1.0" encoding="utf-8"?>
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>
                    <UnitTestResult testId="a" testName="pass1" outcome="Passed" duration="00:00:02.0000000" />
                    <UnitTestResult testId="b" testName="fail1" outcome="Failed" duration="00:00:04.0000000" />
                    <UnitTestResult testId="c" testName="skip1" outcome="NotExecuted" duration="00:00:50.0000000" />
                  </Results>
                  <TestDefinitions>
                    <UnitTest id="a"><TestMethod className="Example.Outcomes" name="Pass1" /></UnitTest>
                    <UnitTest id="b"><TestMethod className="Example.Outcomes" name="Fail1" /></UnitTest>
                    <UnitTest id="c"><TestMethod className="Example.Outcomes" name="Skip1" /></UnitTest>
                  </TestDefinitions>
                </TestRun>
                """;
            var run2 = """
                <?xml version="1.0" encoding="utf-8"?>
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>
                    <UnitTestResult testId="a" testName="pass1" outcome="Passed" duration="00:00:04.0000000" />
                    <UnitTestResult testId="b" testName="pass2" outcome="Passed" duration="00:00:06.0000000" />
                    <UnitTestResult testId="c" testName="skip1" outcome="NotExecuted" duration="00:00:50.0000000" />
                    <UnitTestResult testId="d" testName="skip2" outcome="NotExecuted" duration="00:00:50.0000000" />
                  </Results>
                  <TestDefinitions>
                    <UnitTest id="a"><TestMethod className="Example.Outcomes" name="Pass1" /></UnitTest>
                    <UnitTest id="b"><TestMethod className="Example.Outcomes" name="Pass2" /></UnitTest>
                    <UnitTest id="c"><TestMethod className="Example.Outcomes" name="Skip1" /></UnitTest>
                    <UnitTest id="d"><TestMethod className="Example.Outcomes" name="Skip2" /></UnitTest>
                  </TestDefinitions>
                </TestRun>
                """;

            await WriteRunTrxAsync(fixtureRoot, "run-1", "r.trx", run1);
            await WriteRunTrxAsync(fixtureRoot, "run-2", "r.trx", run2);

            var result = await RunScriptAsync("-ResultsPath", fixtureRoot, "-CrossRun");

            AssertSucceeded(result);
            StringAssert.Contains(result.StdOut, "| 2 | 2 | 1.5 | 8.0s |");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task CrossRun_SanitizesMarkdownAndExcludesCodeBasePathsAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var dirtyTrx = """
                <?xml version="1.0" encoding="utf-8"?>
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>
                    <UnitTestResult testId="a" testName="row" outcome="Passed" duration="00:00:02.0000000" />
                  </Results>
                  <TestDefinitions>
                    <UnitTest id="a" storage="/secret/repo/tests.dll">
                      <TestCategory><TestCategoryItem TestCategory="Cat|&#xA;One" /></TestCategory>
                      <TestMethod codeBase="C:\private-source\tests.dll" className="Example.Pipe|&#xA;Class" name="Case|One" />
                    </UnitTest>
                  </TestDefinitions>
                </TestRun>
                """;

            await WriteRunTrxAsync(fixtureRoot, "run-1", "r.trx", dirtyTrx);
            await WriteRunTrxAsync(fixtureRoot, "run-2", "r.trx", dirtyTrx);

            var result = await RunScriptAsync("-ResultsPath", fixtureRoot, "-CrossRun");

            AssertSucceeded(result);
            Assert.IsFalse(
                result.StdOut.Contains("private-source", StringComparison.OrdinalIgnoreCase),
                "TRX codeBase paths must never leak into cross-run output.");
            Assert.IsFalse(
                result.StdOut.Contains("secret/repo", StringComparison.OrdinalIgnoreCase),
                "TRX storage paths must never leak into cross-run output.");
            StringAssert.Contains(result.StdOut, @"| Cat\| One |");
            StringAssert.Contains(result.StdOut, @"| Example.Pipe\| Class |");
            StringAssert.Contains(result.StdOut, @"| Example.Pipe\| Class.Case\|One |");
            foreach (var row in result.StdOut.Split('\n').Select(static l => l.Trim()).Where(static l => l.StartsWith(@"| Cat\|", StringComparison.Ordinal) || l.StartsWith(@"| Example.Pipe\| Class |", StringComparison.Ordinal)))
            {
                Assert.AreEqual(4, CountMarkdownCells(row), $"Unexpected column count in 3-cell row: {row}");
            }
            var methodRow = result.StdOut.Split('\n').Select(static l => l.Trim()).Single(static l => l.StartsWith(@"| Example.Pipe\| Class.Case\|One |", StringComparison.Ordinal));
            Assert.AreEqual(5, CountMarkdownCells(methodRow), $"Unexpected column count in method row: {methodRow}");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task MissingResults_EmitsClearSummaryAndSucceedsAsync()
    {
        var missingPath = Path.Combine(
            TestTempRoot.Current,
            nameof(TestResultsSummaryContractTests),
            $"missing-{Guid.NewGuid():N}");

        var result = await RunScriptAsync("-ResultsPath", missingPath);

        AssertSucceeded(result);
        StringAssert.Contains(result.StdOut, "## Test timing summary");
        StringAssert.Contains(result.StdOut, "No MSTest TRX results were found.");
        Assert.AreEqual(string.Empty, result.StdErr);
    }

    [TestMethod]
    public async Task MalformedAndUnjoinableTrx_FailClosedAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var malformedPath = Path.Combine(fixtureRoot, "malformed.trx");
            await File.WriteAllTextAsync(malformedPath, "<TestRun><broken>");
            var malformedResult = await RunScriptAsync("-ResultsPath", malformedPath);
            AssertFailedWith(malformedResult, "Malformed MSTest TRX input.");

            var unjoinablePath = Path.Combine(fixtureRoot, "unjoinable.trx");
            await File.WriteAllTextAsync(unjoinablePath, UnjoinableTrx);
            File.Delete(malformedPath);
            var unjoinableResult = await RunScriptAsync("-ResultsPath", unjoinablePath);
            AssertFailedWith(
                unjoinableResult,
                "Malformed MSTest TRX result cannot be joined to a test definition.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task Script_HasNoPowerShellAstParseErrorsAsync()
    {
        var scriptPath = GetScriptPath();
        const string parseCommand =
            "$tokens = $null; $errors = $null; " +
            "[System.Management.Automation.Language.Parser]::ParseFile(" +
            "$env:ROSLYN_MCP_SCRIPT_UNDER_TEST, [ref]$tokens, [ref]$errors) | Out-Null; " +
            "if ($errors.Count -gt 0) { $errors | ForEach-Object { [Console]::Error.WriteLine($_) }; exit 1 }";

        var result = await RunPowerShellAsync(
            ["-NoProfile", "-NonInteractive", "-Command", parseCommand],
            new Dictionary<string, string?>
            {
                ["ROSLYN_MCP_SCRIPT_UNDER_TEST"] = scriptPath,
            },
            SummarizerDescription);

        AssertSucceeded(result);
    }

    [TestMethod]
    public async Task Collector_UnderMinimumSamples_FailsClosedAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var observations = new List<LegObservation>();
            for (var run = 1; run <= 4; run++)
            {
                observations.Add(new LegObservation($"r{run}", "w-1", "windows-latest", 100, 10));
                observations.Add(new LegObservation($"r{run}", "w-2", "windows-latest", 200, 40));
            }

            var result = await RunCollectorAsync(fixtureRoot, observations);

            AssertFailedWithExactDiagnostic(
                result,
                "Hosted image 'windows-latest' has 4 sampled runs, below the required minimum of 5.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task Collector_LegClaimedByTwoImages_FailsClosedAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var observations = new List<LegObservation>();
            for (var run = 1; run <= 5; run++)
            {
                var image = run == 3 ? "ubuntu-latest" : "windows-latest";
                observations.Add(new LegObservation($"r{run}", "w-1", image, 100, 10));
            }

            var result = await RunCollectorAsync(fixtureRoot, observations);

            AssertFailedWith(result, "is claimed by two hosted images");
            StringAssert.Contains(
                result.StdOut + result.StdErr,
                "Hosted images are never merged.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task Collector_RunMissingOneLegOfItsImage_FailsClosedAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var observations = new List<LegObservation>();
            for (var run = 1; run <= 5; run++)
            {
                observations.Add(new LegObservation($"r{run}", "w-1", "windows-latest", 100, 10));
                if (run != 3)
                {
                    observations.Add(
                        new LegObservation($"r{run}", "w-2", "windows-latest", 200, 40));
                }
            }

            var result = await RunCollectorAsync(fixtureRoot, observations);

            AssertFailedWith(
                result,
                "Run 'r3' is missing leg 'w-2' of hosted image 'windows-latest'.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task Collector_ManifestPathEscapesResultsRoot_FailsClosedAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var result = await RunCollectorAsync(
                fixtureRoot,
                BuildCompleteWindowsProfile(),
                mutate: (manifest, _) =>
                    manifest[0]["path"] = "../escaped/test-results-w-1");

            AssertFailedWith(result, "Leg manifest entry 0 'path' escapes ResultsRoot.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task Collector_DuplicateRunAndLegPair_FailsClosedAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var result = await RunCollectorAsync(
                fixtureRoot,
                BuildCompleteWindowsProfile(),
                mutate: (manifest, _) => manifest.Add(
                    new Dictionary<string, object>(manifest[0])));

            AssertFailedWith(result, "Duplicate leg observation for run 'r1' leg 'w-1'.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task Collector_LegDirectoryHoldsNoTrx_FailsClosedAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var result = await RunCollectorAsync(
                fixtureRoot,
                BuildCompleteWindowsProfile(),
                mutate: (_, resultsRoot) => File.Delete(
                    Path.Combine(resultsRoot, "r1", "test-results-w-1", "results.trx")));

            AssertFailedWith(
                result,
                "Leg manifest entry 0 'path' holds no TRX files: 'r1/test-results-w-1'.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task Collector_NonPositiveWallTime_FailsClosedAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var result = await RunCollectorAsync(
                fixtureRoot,
                BuildCompleteWindowsProfile(),
                mutate: (manifest, _) => manifest[0]["wallTimeSeconds"] = 0);

            AssertFailedWith(
                result,
                "Leg manifest entry 0 has a non-positive 'wallTimeSeconds'.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task Collector_TrxWithZeroCases_FailsClosedAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var result = await RunCollectorAsync(
                fixtureRoot,
                BuildCompleteWindowsProfile(),
                mutate: (_, resultsRoot) => File.WriteAllText(
                    Path.Combine(resultsRoot, "r1", "test-results-w-1", "results.trx"),
                    """
                    <?xml version="1.0" encoding="utf-8"?>
                    <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                      <Results />
                      <TestDefinitions />
                    </TestRun>
                    """));

            AssertFailedWith(result, "TRX file reports zero cases:");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task Collector_MalformedTrx_FailsClosedAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var result = await RunCollectorAsync(
                fixtureRoot,
                BuildCompleteWindowsProfile(),
                mutate: (_, resultsRoot) => File.WriteAllText(
                    Path.Combine(resultsRoot, "r1", "test-results-w-1", "results.trx"),
                    "<TestRun><Results>"));

            // The collector reads every leg of every sampled run, so the diagnostic must name the
            // offending file rather than just declaring "malformed".
            AssertFailedWith(result, "Malformed MSTest TRX input '");
            StringAssert.Contains(result.StdErr, "results.trx");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task Collector_LegAndImageNamesWithMarkdownDelimiters_AreEscapedInReportAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            // Leg and image names are manifest-supplied. The leg is what lands in a table CELL, so
            // an unescaped pipe there silently adds a column and corrupts the row; the image is what
            // lands in the heading and verdict. Both must be escaped, as
            // eng/summarize-test-results.ps1 already does for its own cells. The manifest's "leg" is
            // independent of its "path", so the pipe can be injected without touching the on-disk
            // directory name.
            var result = await RunCollectorAsync(
                fixtureRoot,
                BuildCompleteWindowsProfile(),
                mutate: (manifest, _) =>
                {
                    foreach (var entry in manifest)
                    {
                        entry["leg"] = ((string)entry["leg"]).Replace("w-", "w|");
                        entry["image"] = "windows|latest";
                    }
                });

            AssertSucceeded(result);
            StringAssert.Contains(result.StdOut, @"### windows\|latest");
            StringAssert.Contains(result.StdOut, @"**Verdict for windows\|latest:");
            StringAssert.Contains(result.StdOut, @"| w\|1 |");

            // Every data row must still carry the columns the header declares. The count is derived
            // from the header rather than hard-coded so the assertion cannot rot when a column is
            // added, and it is precisely the property an unescaped pipe would break.
            var reportLines = result.StdOut
                .Split('\n')
                .Select(static line => line.Trim())
                .ToArray();
            var headerColumns = CountMarkdownCells(
                reportLines.Single(static line => line.StartsWith("| Leg | Runs |", StringComparison.Ordinal)));
            var dataRows = reportLines
                .Where(static line => line.StartsWith(@"| w\|", StringComparison.Ordinal))
                .ToArray();
            Assert.HasCount(2, dataRows);
            foreach (var row in dataRows)
            {
                Assert.AreEqual(
                    headerColumns,
                    CountMarkdownCells(row),
                    $"Row lost or gained a column: {row}");
            }
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }
    [TestMethod]
    public async Task Collector_DegenerateManifestNames_FallBackAndAreLengthCappedAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            // A control-character-only name survives Get-RequiredText's non-empty check but sanitizes
            // to nothing, and an unbounded name would stretch a table cell without limit. Both are
            // manifest-supplied, so the report must degrade visibly rather than emit an empty heading.
            var longLeg = new string('w', 400);
            var result = await RunCollectorAsync(
                fixtureRoot,
                BuildCompleteWindowsProfile(),
                mutate: (manifest, _) =>
                {
                    foreach (var entry in manifest)
                    {
                        entry["image"] = "\u0001\u0002";
                        if ((string)entry["leg"] == "w-1")
                        {
                            entry["leg"] = longLeg;
                        }
                    }
                });

            AssertSucceeded(result);
            StringAssert.Contains(result.StdOut, "### (unnamed)");
            Assert.IsFalse(
                result.StdOut.Contains("### \n", StringComparison.Ordinal),
                "A sanitized-to-empty image name must not render an empty heading.");

            var cappedRow = result.StdOut
                .Split('\n')
                .Select(static line => line.Trim())
                .Single(static line => line.StartsWith("| www", StringComparison.Ordinal));
            var legCell = cappedRow.Split('|')[1].Trim();
            Assert.EndsWith("...", legCell);
            Assert.AreEqual(240, legCell.Length, $"Leg cell was not capped: {legCell.Length} chars.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }
    [TestMethod]
    public async Task Collector_ValidProfile_ReportsBothMetricsSeparatelyAndNeverMergesImagesAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var observations = new List<LegObservation>();
            for (var run = 1; run <= 5; run++)
            {
                observations.Add(new LegObservation($"r{run}", "w-1", "windows-latest", 100, 10));
                observations.Add(new LegObservation($"r{run}", "w-2", "windows-latest", 200, 40));
                observations.Add(new LegObservation($"r{run}", "u-1", "ubuntu-latest", 300, 70));
            }

            var result = await RunCollectorAsync(fixtureRoot, observations);

            AssertSucceeded(result);
            Assert.AreEqual(string.Empty, result.StdErr);

            // Wall time and summed case duration must land in distinct columns, never one blended
            // number: 100s wall against 10.0s of cases, and 200s wall against 40.0s of cases.
            StringAssert.Contains(
                result.StdOut,
                "| w-1 | 5 | 100.0 | 100.0 | 100.0 | 1.00x | 10.0 | 10.0 | 10.0 | 1.00x | 2 |");
            StringAssert.Contains(
                result.StdOut,
                "| w-2 | 5 | 200.0 | 200.0 | 200.0 | 1.00x | 40.0 | 40.0 | 40.0 | 1.00x | 2 |");
            StringAssert.Contains(
                result.StdOut,
                "| Achievable gain from a perfect partition | 50.0 s (25.0%) |");

            var windowsSection = ExtractImageSection(result.StdOut, "windows-latest");
            var ubuntuSection = ExtractImageSection(result.StdOut, "ubuntu-latest");
            Assert.IsFalse(
                windowsSection.Contains("| u-1 |", StringComparison.Ordinal),
                "Hosted images must never be merged into one profile.");
            Assert.IsFalse(
                ubuntuSection.Contains("| w-1 |", StringComparison.Ordinal),
                "Hosted images must never be merged into one profile.");
            StringAssert.Contains(windowsSection, "Sampled runs: 5. Legs: 2.");
            StringAssert.Contains(ubuntuSection, "Sampled runs: 5. Legs: 1.");

            // Reproducible per-leg case duration plus a gain above the noise band adopts;
            // a single-leg image has no skew to exploit and keeps the static weights.
            StringAssert.Contains(
                windowsSection,
                "**Verdict for windows-latest: material skew.");
            StringAssert.Contains(
                ubuntuSection,
                "**Verdict for ubuntu-latest: no material skew.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task Collector_ProfileJson_UsesFiveCompleteHostedRunsAndClassDurationsAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var observations = new List<LegObservation>();
            for (var run = 1; run <= 5; run++)
            {
                observations.Add(new LegObservation($"r{run}", "w-1", "windows-latest", 100, 10));
                observations.Add(new LegObservation($"r{run}", "u-1", "ubuntu-latest", 200, 70));
            }

            var result = await RunCollectorAsync(fixtureRoot, observations, profileJson: true);
            AssertSucceeded(result);
            using var profile = JsonDocument.Parse(result.StdOut);
            var images = profile.RootElement.GetProperty("Images").EnumerateArray().ToArray();
            Assert.AreEqual(2, images.Length);
            foreach (var image in images)
            {
                Assert.AreEqual(5, image.GetProperty("RunIds").GetArrayLength());
                Assert.AreEqual(2, image.GetProperty("Classes").GetArrayLength());
                var alpha = image.GetProperty("Classes").EnumerateArray().Single(
                    entry => entry.GetProperty("ClassName").GetString() == "Example.Alpha");
                Assert.AreEqual(image.GetProperty("Image").GetString() == "windows-latest" ? 9d : 69d,
                    alpha.GetProperty("MeanCaseSeconds").GetDouble());
            }
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task Collector_ProfileJson_RequiresSameRunsOnBothHostedImagesAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var observations = new List<LegObservation>();
            for (var run = 1; run <= 5; run++)
            {
                observations.Add(new LegObservation($"w{run}", "w-1", "windows-latest", 100, 10));
                observations.Add(new LegObservation($"u{run}", "u-1", "ubuntu-latest", 200, 70));
            }

            var result = await RunCollectorAsync(fixtureRoot, observations, profileJson: true);
            AssertFailedWith(result, "same complete run IDs on both hosted images");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task Collector_ProfileJson_RequiresShardPlanForEveryLegAsync()
    {
        var fixtureRoot = CreateFixtureRoot();
        try
        {
            var observations = new List<LegObservation>();
            for (var run = 1; run <= 5; run++)
            {
                observations.Add(new LegObservation($"r{run}", "w-1", "windows-latest", 100, 10));
                observations.Add(new LegObservation($"r{run}", "u-1", "ubuntu-latest", 200, 70));
            }

            var result = await RunCollectorAsync(fixtureRoot, observations,
                mutate: (_, resultsRoot) => File.Delete(Path.Combine(resultsRoot,
                    "r1", "test-results-w-1", "results-plan.json")),
                profileJson: true);
            AssertFailedWith(result, "requires exactly one shard plan");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixtureRoot);
        }
    }

    [TestMethod]
    public async Task CollectorScript_HasNoPowerShellAstParseErrorsAsync()
    {
        const string parseCommand =
            "$tokens = $null; $errors = $null; " +
            "[System.Management.Automation.Language.Parser]::ParseFile(" +
            "$env:ROSLYN_MCP_SCRIPT_UNDER_TEST, [ref]$tokens, [ref]$errors) | Out-Null; " +
            "if ($errors.Count -gt 0) { $errors | ForEach-Object { [Console]::Error.WriteLine($_) }; exit 1 }";

        var result = await RunPowerShellAsync(
            ["-NoProfile", "-NonInteractive", "-Command", parseCommand],
            new Dictionary<string, string?>
            {
                ["ROSLYN_MCP_SCRIPT_UNDER_TEST"] = GetCollectorScriptPath(),
            },
            CollectorDescription);

        AssertSucceeded(result);
    }

    /// <summary>
    /// Five complete runs of a two-leg <c>windows-latest</c> profile: the smallest observation set
    /// that clears every sampling gate, so a corruption hook isolates the rule under test.
    /// </summary>
    private static List<LegObservation> BuildCompleteWindowsProfile()
    {
        var observations = new List<LegObservation>();
        for (var run = 1; run <= 5; run++)
        {
            observations.Add(new LegObservation($"r{run}", "w-1", "windows-latest", 100, 10));
            observations.Add(new LegObservation($"r{run}", "w-2", "windows-latest", 200, 40));
        }

        return observations;
    }

    private sealed record LegObservation(
        string RunId,
        string Leg,
        string Image,
        int WallTimeSeconds,
        int CaseDurationSeconds);

    /// <summary>
    /// Counts the cell delimiters in a Markdown table row. Only UNESCAPED pipes split a row: a
    /// "\|" renders as a literal pipe inside one cell, so a naive Split('|') would report an
    /// escaped value as an extra column and invert the property under test.
    /// </summary>
    private static int CountMarkdownCells(string row)
    {
        var delimiters = 0;
        for (var i = 0; i < row.Length; i++)
        {
            if (row[i] == '|' && (i == 0 || row[i - 1] != '\\'))
            {
                delimiters++;
            }
        }

        return delimiters;
    }
    private static string ExtractImageSection(string report, string imageName)
    {
        var marker = "### " + imageName;
        var start = report.IndexOf(marker, StringComparison.Ordinal);
        Assert.AreNotEqual(-1, start, $"Report is missing the '{imageName}' section.");
        var next = report.IndexOf("\n### ", start + marker.Length, StringComparison.Ordinal);
        return next < 0 ? report[start..] : report[start..next];
    }

    /// <param name="mutate">
    /// Optional corruption hook run after a well-formed fixture is laid down but before the
    /// manifest is written, so a fail-closed regression can break exactly one invariant.
    /// Receives the manifest entries and the resolved ResultsRoot.
    /// </param>
    private static async Task<PwshScriptResult> RunCollectorAsync(
        string fixtureRoot,
        IReadOnlyList<LegObservation> observations,
        Action<List<Dictionary<string, object>>, string>? mutate = null,
        bool profileJson = false)
    {
        var resultsRoot = Path.Combine(fixtureRoot, "downloads");
        var manifest = new List<Dictionary<string, object>>();
        foreach (var observation in observations)
        {
            var relativePath = $"{observation.RunId}/test-results-{observation.Leg}";
            var legDirectory = Path.Combine(
                resultsRoot,
                observation.RunId,
                $"test-results-{observation.Leg}");
            Directory.CreateDirectory(legDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(legDirectory, "results.trx"),
                BuildTwoCaseTrx(observation.CaseDurationSeconds));
            if (profileJson)
            {
                await File.WriteAllTextAsync(Path.Combine(legDirectory, "results-plan.json"),
                    JsonSerializer.Serialize(new
                    {
                        SchemaVersion = 1,
                        SelectedShardIndex = 0,
                        TestShardCount = 1,
                        TestClasses = new[]
                        {
                            new { ClassName = "Example.Alpha", StaticCaseWeight = 1 },
                            new { ClassName = "Example.Beta", StaticCaseWeight = 1 },
                        },
                        Shards = new[] { new { Classes = new[] { "Example.Alpha", "Example.Beta" } } },
                    }));
            }

            manifest.Add(new Dictionary<string, object>
            {
                ["runId"] = observation.RunId,
                ["leg"] = observation.Leg,
                ["image"] = observation.Image,
                ["wallTimeSeconds"] = observation.WallTimeSeconds,
                ["path"] = relativePath,
            });
        }

        mutate?.Invoke(manifest, resultsRoot);

        var manifestPath = Path.Combine(fixtureRoot, "legs.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest));

        var arguments = new List<string>
        {
                "-NoProfile",
                "-NonInteractive",
                "-File",
                GetCollectorScriptPath(),
                "-ResultsRoot",
                resultsRoot,
                "-LegManifest",
                manifestPath,
        };
        if (profileJson) arguments.Add("-ProfileJson");
        return await RunPowerShellAsync(
            arguments,
            environment: null,
            description: CollectorDescription);
    }

    private static string BuildTwoCaseTrx(int totalSeconds)
    {
        // Split across two cases so the reported sum is an aggregate, not a single duration.
        var first = TimeSpan.FromSeconds(totalSeconds - 1).ToString(
            "c",
            CultureInfo.InvariantCulture);
        var second = TimeSpan.FromSeconds(1).ToString("c", CultureInfo.InvariantCulture);
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="a" testName="one" outcome="Passed" duration="{first}" />
                <UnitTestResult testId="b" testName="two" outcome="Passed" duration="{second}" />
              </Results>
              <TestDefinitions>
                <UnitTest id="a">
                  <TestMethod className="Example.Alpha" name="One" />
                </UnitTest>
                <UnitTest id="b">
                  <TestMethod className="Example.Beta" name="Two" />
                </UnitTest>
              </TestDefinitions>
            </TestRun>
            """;
    }

    private static string GetCollectorScriptPath() => Path.Combine(
        TestFixtureFileSystem.FindRepositoryRoot(),
        "eng",
        "collect-hosted-shard-timings.ps1");

    private static string CreateFixtureRoot()
    {
        var fixtureRoot = Path.Combine(
            TestTempRoot.Current,
            nameof(TestResultsSummaryContractTests),
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        return fixtureRoot;
    }

    private static async Task WriteRunTrxAsync(string fixtureRoot, string runDir, string fileName, string content)
    {
        var dir = Path.Combine(fixtureRoot, runDir);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, fileName), content);
    }

    private static Task<PwshScriptResult> RunScriptAsync(params string[] arguments)
    {
        var processArguments = new List<string>
        {
            "-NoProfile",
            "-NonInteractive",
            "-File",
            GetScriptPath(),
        };
        processArguments.AddRange(arguments);
        return RunPowerShellAsync(
            processArguments,
            environment: null,
            description: SummarizerDescription);
    }

    private static string GetScriptPath() => Path.Combine(
        TestFixtureFileSystem.FindRepositoryRoot(),
        "eng",
        "summarize-test-results.ps1");

    private static Task<PwshScriptResult> RunPowerShellAsync(
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string?>? environment,
        string description)
        => PwshScriptRunner.RunAsync(
            arguments,
            workingDirectory: TestFixtureFileSystem.FindRepositoryRoot(),
            environment: environment,
            timeout: _processTimeout,
            description: description);

    private static void AssertSucceeded(PwshScriptResult result) => Assert.AreEqual(
        0,
        result.ExitCode,
        $"Script failed. stdout={result.StdOut} stderr={result.StdErr}");

    private static void AssertFailedWith(PwshScriptResult result, string expectedDiagnostic)
    {
        Assert.AreNotEqual(
            0,
            result.ExitCode,
            $"Script unexpectedly succeeded. stdout={result.StdOut} stderr={result.StdErr}");
        Assert.AreEqual(string.Empty, result.StdOut, "A failed script must not write a partial report.");

        var diagnostic = result.StdErr.TrimEnd('\r', '\n');
        Assert.IsFalse(
            diagnostic.Contains('\n'),
            $"The diagnostic must be exactly one stderr line: {result.StdErr}");
        StringAssert.Contains(diagnostic, expectedDiagnostic);
    }

    private static void AssertFailedWithExactDiagnostic(
        PwshScriptResult result,
        string expectedDiagnostic)
    {
        AssertFailedWith(result, expectedDiagnostic);
        Assert.AreEqual(expectedDiagnostic, result.StdErr.TrimEnd('\r', '\n'));
    }

    private const string FirstTrx = """
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="a" testName="row one" outcome="Passed" duration="00:00:02.5000000" />
            <UnitTestResult testId="a" testName="row two" outcome="Passed" duration="00:00:01.0000000" />
            <UnitTestResult testId="b" testName="failure" outcome="Failed" duration="00:00:04.0000000" />
            <UnitTestResult testId="c" testName="skipped" outcome="NotExecuted" duration="00:00:00" />
          </Results>
          <TestDefinitions>
            <UnitTest id="a">
              <TestMethod codeBase="C:\private-source\tests.dll" className="Example.Slow|&#xA;Class" name="Case|One" />
            </UnitTest>
            <UnitTest id="b">
              <TestMethod codeBase="C:\private-source\tests.dll" className="Example.Failing" name="Fails" />
            </UnitTest>
            <UnitTest id="c">
              <TestMethod codeBase="C:\private-source\tests.dll" className="Example.Skipped" name="Skips" />
            </UnitTest>
          </TestDefinitions>
        </TestRun>
        """;

    private const string SecondTrx = """
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="d" testName="error" outcome="Error" duration="00:00:03.0000000" />
          </Results>
          <TestDefinitions>
            <UnitTest id="d">
              <TestMethod codeBase="/private-source/tests.dll" className="Example.Error" name="Errors" />
            </UnitTest>
          </TestDefinitions>
        </TestRun>
        """;

    private const string UnjoinableTrx = """
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="missing" testName="orphan" outcome="Passed" duration="00:00:01" />
          </Results>
          <TestDefinitions />
        </TestRun>
        """;
}
