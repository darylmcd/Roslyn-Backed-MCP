using System.Text.Json;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Time.Testing;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;
using RoslynMcp.Tests.Support;

namespace RoslynMcp.Tests;

/// <summary>Exercises aggregate verdicts through both entry points with real workspace and Git scope.</summary>
[TestClass]
public sealed class WorkspaceValidationVerdictTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExplicitEmptyScope_DoesNotReadNonemptyTracker(bool gitScope)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        if (gitScope)
        {
            await GitFixtureRunner.RequireAvailableAsync();
            await GitFixtureRunner.InitializeRepositoryAsync(workspace.RootPath);
            await GitFixtureRunner.StageAndCommitAllAsync(workspace.RootPath);
        }
        using var tracker = new ChangeTracker(WorkspaceManager);
        tracker.RecordChange(workspace.WorkspaceId, "old edit",
            [workspace.GetPath("SampleLib", "AnimalService.cs")], "test", UndoCaptureId.None);
        var counted = new CountingTracker(tracker);
        var service = CreateService(Compile(), tracker: counted);

        var result = gitScope
            ? await service.ValidateRecentGitChangesAsync(workspace.WorkspaceId, runTests: false, CancellationToken.None)
            : await service.ValidateAsync(workspace.WorkspaceId, [], runTests: false, CancellationToken.None);

        Assert.HasCount(0, result.ChangedFilePaths);
        Assert.AreEqual(0, counted.ReadCount, "An explicit empty scope must bypass the tracker and its Git reconciliation.");
    }

    private sealed class CountingTracker(IChangeTracker inner) : IChangeTracker
    {
        public int ReadCount { get; private set; }
        public event Action<ChangeRecordedEventArgs>? ChangeRecorded
        {
            add => inner.ChangeRecorded += value;
            remove => inner.ChangeRecorded -= value;
        }
        public void RecordChange(string workspaceId, string description, IReadOnlyList<string> files, string toolName, UndoCaptureId capture) =>
            inner.RecordChange(workspaceId, description, files, toolName, capture);
        public IReadOnlyList<WorkspaceChangeDto> GetChanges(string workspaceId)
        {
            ReadCount++;
            return inner.GetChanges(workspaceId);
        }
        public void Clear(string workspaceId) => inner.Clear(workspaceId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CompilationCompleteness_PreservesFailuresAndScope(bool gitScope)
    {
        await GitFixtureRunner.RequireAvailableAsync();

        await using var workspace = CreateIsolatedWorkspaceCopy();
        await GitFixtureRunner.InitializeRepositoryAsync(workspace.RootPath);
        await GitFixtureRunner.StageAndCommitAllAsync(workspace.RootPath);
        var path = workspace.GetPath("SampleLib", "AnimalService.cs");
        await File.AppendAllTextAsync(path, "\n// verdict scope\n");
        await workspace.LoadAsync();

        var cases = new[]
        {
            (Cancelled: true, Completed: 1, Total: 1, Expected: "compile-incomplete"),
            (Cancelled: false, Completed: 1, Total: 3, Expected: "compile-incomplete"),
            (Cancelled: false, Completed: 0, Total: 3, Expected: "compile-incomplete"),
            (Cancelled: false, Completed: 3, Total: 3, Expected: "clean"),
            (Cancelled: false, Completed: 0, Total: 0, Expected: "clean"),
        };
        foreach (var sample in cases)
        {
            foreach (var summary in new[] { false, true })
            {
                var compile = Compile(sample.Cancelled, sample.Completed, sample.Total);
                var service = CreateService(compile);
                var result = await ValidateAsync(service, workspace.WorkspaceId, path, gitScope, summary);
                Assert.AreEqual(sample.Expected, result.OverallStatus, $"{sample}, summary={summary}");
                Assert.AreEqual(0, result.ErrorCount);
                Assert.AreEqual(compile, result.CompileResult);
                CollectionAssert.AreEqual(new[] { path }, result.ChangedFilePaths.ToArray());
            }
        }

        var partial = Compile(cancelled: true, completed: 0, total: 3);
        var compilerFailure = CreateService(partial with { ErrorCount = 1 });
        Assert.AreEqual("compile-error", (await ValidateAsync(compilerFailure, workspace.WorkspaceId, path, gitScope)).OverallStatus);

        var diagnosticFailure = CreateService(partial, diagnostics: new FixedDiagnostics(
            new DiagnosticDto("CA1000", "design error", "Error", "Design", path, new LocationDto(path, 1, 1, 1, 2, null, null))));
        var diagnosticResult = await ValidateAsync(diagnosticFailure, workspace.WorkspaceId, path, gitScope, summary: true);
        Assert.AreEqual("analyzer-error", diagnosticResult.OverallStatus);
        Assert.AreEqual(1, diagnosticResult.ErrorCount);
        Assert.HasCount(0, diagnosticResult.ErrorDiagnostics);

        var runnerFailure = CreateService(partial, runner: new DelegateRunner(_ => throw new InvalidOperationException("runner failed")));
        Assert.AreEqual("test-failure", (await ValidateAsync(runnerFailure, workspace.WorkspaceId, path, gitScope)).OverallStatus);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TestPhaseTimeout_AndCallerCancellationStillPropagates(bool gitScope)
    {
        await GitFixtureRunner.RequireAvailableAsync();

        await using var workspace = CreateIsolatedWorkspaceCopy();
        await GitFixtureRunner.InitializeRepositoryAsync(workspace.RootPath);
        await GitFixtureRunner.StageAndCommitAllAsync(workspace.RootPath);
        var path = workspace.GetPath("SampleLib", "AnimalService.cs");
        await File.AppendAllTextAsync(path, "\n// timeout scope\n");
        await workspace.LoadAsync();
        var entered = false;
        var expected = DotnetOutputParser.BuildTimeoutResult(
            PassingTests().Execution with { ExitCode = -1, Succeeded = false }, "TestTimeout exhausted");
        var runner = new DelegateRunner(token =>
        {
            entered = true;
            return Task.FromResult(expected);
        });
        var service = CreateService(Compile(), runner);
        var result = await ValidateAsync(service, workspace.WorkspaceId, path, gitScope);
        Assert.IsTrue(entered, "The validation bundle must invoke the test runner.");
        Assert.AreEqual("timeout", result.OverallStatus);
        Assert.AreSame(expected, result.TestRunResult);
        CollectionAssert.AreEqual(new[] { path }, result.ChangedFilePaths.ToArray());
        Assert.IsNotNull(result.TestRunResult?.FailureEnvelope);
        Assert.AreEqual("Timeout", result.TestRunResult.FailureEnvelope.ErrorKind);
        Assert.IsFalse(result.TestRunResult.FailureEnvelope.IsRetryable);
        Assert.IsTrue(result.Warnings.Any(w => w.Contains("'test_run'", StringComparison.Ordinal)));

        using var cancellation = new CancellationTokenSource();
        var cancellingRunner = new DelegateRunner(token =>
        {
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Caller cancellation must propagate.");
        });
        var cancellingService = CreateService(Compile(), cancellingRunner);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ValidateAsync(cancellingService, workspace.WorkspaceId, path, gitScope, ct: cancellation.Token));
    }

    [TestMethod]
    [DataRow(false, "unchanged")]
    [DataRow(true, "unchanged")]
    [DataRow(false, "changed")]
    [DataRow(true, "changed")]
    [DataRow(false, "closed")]
    [DataRow(true, "closed")]
    public async Task ValidationTool_TestRunOutlastsRequestDeadline_AndReleasesSourceReaders(bool gitScope, string mutation)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var path = await PrepareBudgetWorkspaceAsync(workspace);
        var json = await RunValidationBudgetScenarioAsync(
            workspace, path, gitScope, mutation, (task, timeout) => task.WaitAsync(timeout));
        using var result = JsonDocument.Parse(json);
        Assert.AreEqual(mutation == "unchanged" ? "clean" : "workspace-changed",
            result.RootElement.GetProperty("overallStatus").GetString());
        Assert.AreEqual(1, result.RootElement.GetProperty("testRunResult").GetProperty("passed").GetInt32());
        Assert.AreEqual(path, result.RootElement.GetProperty("changedFilePaths")[0].GetString());
        if (mutation != "unchanged")
            StringAssert.Contains(json, "workspaceChangedDuringRun");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ValidationAsyncWaitTimeout_SettlesToolAndStartedWriter(bool expiresAtEntry)
    {
        var workspace = CreateIsolatedWorkspaceCopy();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new FakeTimeProvider();
        var validationReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseValidation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owners = new List<Task>();
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                var path = await PrepareBudgetWorkspaceAsync(workspace);
                var waits = 0;
                await Assert.ThrowsExactlyAsync<TimeoutException>(() => RunValidationBudgetScenarioAsync(
                    workspace, path, gitScope: false, mutation: "unchanged",
                    async (task, duration) =>
                    {
                        var isEntryWait = waits++ == 0;
                        if (isEntryWait && !expiresAtEntry)
                        {
                            await task.WaitAsync(duration);
                            return;
                        }

                        var wait = task.WaitAsync(duration, clock);
                        await (isEntryWait ? validationReached.Task : writerReached.Task).WaitAsync(guard.Token);
                        Assert.IsFalse(wait.IsCompleted);
                        clock.Advance(duration);
                        try { await wait; }
                        finally { releaseWriter.TrySetResult(); }
                    },
                    owners.Add,
                    async ct =>
                    {
                        validationReached.SetResult();
                        await releaseValidation.Task.WaitAsync(ct);
                    },
                    async ct =>
                    {
                        writerReached.SetResult();
                        await releaseWriter.Task.WaitAsync(ct);
                    },
                    signalEntry: !expiresAtEntry));

                Assert.HasCount(expiresAtEntry ? 1 : 2, owners);
                Assert.IsTrue(owners.All(task => task.IsCompleted), "A workspace operation survived the validation watchdog.");
            },
            CleanupFailureCollector.FromAction(() => releaseWriter.TrySetResult()),
            CleanupFailureCollector.FromAction(() => releaseValidation.TrySetResult()),
            () => CleanupFailureCollector.RunAsync(
                "Failed to join the validation watchdog probes.",
                owners.Select<Task, Func<ValueTask>>(task => async () =>
                {
                    try { await task; }
                    catch (OperationCanceledException) when (task.IsCanceled) { }
                }).ToArray()),
            workspace.DisposeAsync);
    }

    private static async Task<string> PrepareBudgetWorkspaceAsync(IsolatedWorkspaceScope workspace)
    {
        await GitFixtureRunner.InitializeRepositoryAsync(workspace.RootPath);
        await GitFixtureRunner.StageAndCommitAllAsync(workspace.RootPath);
        var path = workspace.GetPath("SampleLib", "AnimalService.cs");
        await File.AppendAllTextAsync(path, "\n// request budget probe\n");
        await workspace.LoadAsync();
        return path;
    }

    private async Task<string> RunValidationBudgetScenarioAsync(
        IsolatedWorkspaceScope workspace,
        string path,
        bool gitScope,
        string mutation,
        Func<Task, TimeSpan, Task> wait,
        Action<Task>? onStart = null,
        Func<CancellationToken, Task>? holdValidation = null,
        Func<CancellationToken, Task>? holdWriter = null,
        bool signalEntry = true)
    {
        var clock = new FakeTimeProvider();
        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { RequestTimeout = TimeSpan.FromSeconds(5) }, WorkspaceManager, clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new DelegateRunner(async ct =>
        {
            if (signalEntry) entered.TrySetResult();
            if (holdValidation is not null) await holdValidation(ct);
            await release.Task.WaitAsync(ct);
            return PassingTests();
        });
        using var owner = new CancellationTokenSource();
        Task<string>? validation = null;
        Task<bool>? writeTask = null;
        string? json = null;
        Exception? primaryFailure = null;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                try
                {
                    var service = CreateService(Compile(), runner);
                    validation = gitScope
                        ? ValidationBundleTools.ValidateRecentGitChanges(gate, service, workspace.WorkspaceId, runTests: true, ct: owner.Token)
                        : ValidationBundleTools.ValidateWorkspace(gate, service, workspace.WorkspaceId, [path], runTests: true, ct: owner.Token);
                    onStart?.Invoke(validation);
                    await wait(entered.Task, TimeSpan.FromSeconds(10));
                    clock.Advance(TimeSpan.FromSeconds(6));
                    writeTask = gate.RunWriteAsync(workspace.WorkspaceId, async ct =>
                    {
                        if (holdWriter is not null) await holdWriter(ct);
                        if (mutation == "closed")
                            WorkspaceManager.Close(workspace.WorkspaceId);
                        else if (mutation == "changed")
                        {
                            var solution = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
                            var document = solution.GetDocument(solution.GetDocumentIdsWithFilePath(path).Single());
                            Assert.IsNotNull(document);
                            Assert.IsTrue(WorkspaceManager.TryApplyChanges(workspace.WorkspaceId,
                                solution.WithDocumentText(document.Id, SourceText.From("namespace SampleLib; public class AnimalService {}"))));
                        }
                        return true;
                    }, owner.Token, applyStalenessPolicy: false);
                    onStart?.Invoke(writeTask);
                    await wait(writeTask, TimeSpan.FromSeconds(2));
                    Assert.IsTrue(await writeTask);
                    release.SetResult();
                    json = await validation;
                }
                catch (Exception failure)
                {
                    primaryFailure = failure;
                    throw;
                }
            },
            async () => await owner.CancelAsync(),
            CleanupFailureCollector.FromAction(() => release.TrySetResult()),
            () => JoinAsync(validation),
            () => JoinAsync(writeTask),
            gate.DisposeAsync);
        return json!;

        async ValueTask JoinAsync(Task? task)
        {
            if (task is null) return;
            try { await task; }
            catch (OperationCanceledException) when (task.IsCanceled && owner.IsCancellationRequested) { }
            catch (Exception failure) when (ReferenceEquals(failure, primaryFailure)) { }
        }
    }

    [TestMethod]
    public async Task TestRun_PreexistingStaleSnapshot_CannotReportClean()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var path = workspace.GetPath("SampleLib", "AnimalService.cs");
        var status = WorkspaceManager.GetStatus(workspace.WorkspaceId) with { IsStale = true };
        var manager = new FailClosedWorkspaceManagerStub
        {
            GetStatusHandler = _ => status,
            GetCurrentSolutionHandler = WorkspaceManager.GetCurrentSolution,
        };
        var expected = PassingTests();
        var service = CreateService(Compile(),
            new DelegateRunner(_ => Task.FromResult(expected)), manager: manager);
        var plan = await service.PrepareValidationAsync(workspace.WorkspaceId, [path],
            recentGitChanges: false, summary: false, CancellationToken.None);
        Assert.IsTrue(plan.WasStale);

        var result = await service.CompleteValidationTestsAsync(plan, CancellationToken.None);

        Assert.AreEqual("workspace-changed", result.OverallStatus);
        Assert.AreSame(expected, result.TestRunResult);
        CollectionAssert.AreEqual(new[] { path }, result.ChangedFilePaths.ToArray());
        Assert.IsTrue(result.Warnings.Any(w => w.Contains("workspaceSnapshotWasStale", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(false, false, "timeout")]
    [DataRow(true, false, "compile-error")]
    [DataRow(false, true, "analyzer-error")]
    [DataRow(true, true, "compile-error")]
    public void TestRunTimeout_PreservesVerdictPrecedence(bool compilerError, bool diagnosticError, string expected)
    {
        var timeout = DotnetOutputParser.BuildTimeoutResult(
            PassingTests().Execution with { ExitCode = -1, Succeeded = false }, "TestTimeout exhausted");
        var compile = Compile(cancelled: true) with { ErrorCount = compilerError ? 1 : 0 };
        DiagnosticDto[] errors = diagnosticError
            ? [new DiagnosticDto("CA1000", "design error", "Error", "Design", null, Location: null)]
            : [];

        Assert.AreEqual(expected, WorkspaceValidationService.ComputeOverallStatus(compile, errors, timeout, runTests: true));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TestRun_OutlastsValidationPhaseCap_AndPreservesRunnerResult(bool gitScope)
    {
        await GitFixtureRunner.RequireAvailableAsync();

        await using var workspace = CreateIsolatedWorkspaceCopy();
        await GitFixtureRunner.InitializeRepositoryAsync(workspace.RootPath);
        await GitFixtureRunner.StageAndCommitAllAsync(workspace.RootPath);
        var path = workspace.GetPath("SampleLib", "AnimalService.cs");
        await File.AppendAllTextAsync(path, "\n// long test run scope\n");
        // Prepare scope before loading so setup cannot deliver a delayed source-change
        // event during the test run; actual mid-run mutations are covered separately.
        await workspace.LoadAsync();
        var expected = PassingTests();
        var entered = false;
        var runner = new DelegateRunner(async token =>
        {
            entered = true;
            await Task.Delay(TimeSpan.FromMilliseconds(200), token);
            return expected;
        });
        var service = CreateService(Compile(), runner, phaseTimeout: TimeSpan.FromMilliseconds(50));
        var result = await ValidateAsync(service, workspace.WorkspaceId, path, gitScope);

        Assert.IsTrue(entered);
        Assert.AreEqual("clean", result.OverallStatus);
        Assert.AreSame(expected, result.TestRunResult);
        CollectionAssert.AreEqual(new[] { path }, result.ChangedFilePaths.ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Timeout_PreservesKnownAndUnknownPaths(bool gitScope)
    {
        await GitFixtureRunner.RequireAvailableAsync();

        await using var workspace = await CreateIsolatedWorkspaceAsync();
        await GitFixtureRunner.InitializeRepositoryAsync(workspace.RootPath);
        await GitFixtureRunner.StageAndCommitAllAsync(workspace.RootPath);
        var path = workspace.GetPath("SampleLib", "AnimalService.cs");
        var unknown = workspace.GetPath("NotInWorkspace.cs");
        await File.AppendAllTextAsync(path, "\n// timeout known scope\n");
        await File.WriteAllTextAsync(unknown, "// unknown scope");
        var compile = new BlockingCompile();
        var service = CreateService(Compile(), compileService: compile, phaseTimeout: TimeSpan.FromMilliseconds(50));

        var result = gitScope
            ? await service.ValidateRecentGitChangesAsync(workspace.WorkspaceId, runTests: false, CancellationToken.None)
            : await service.ValidateAsync(workspace.WorkspaceId, [path, unknown, path], runTests: false, CancellationToken.None);

        Assert.IsTrue(compile.Entered);
        Assert.AreEqual("timeout", result.OverallStatus);
        CollectionAssert.AreEqual(new[] { path }, result.ChangedFilePaths.ToArray());
        CollectionAssert.AreEqual(new[] { unknown }, result.UnknownFilePaths.ToArray());
        Assert.IsTrue(result.Warnings.Any(w => w.Contains("'compile_check'", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task Timeout_PreservesTrackerScope(bool gitFallback, bool reconcile)
    {
        await GitFixtureRunner.RequireAvailableAsync();

        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var path = workspace.GetPath("SampleLib", "AnimalService.cs");
        var reverted = workspace.GetPath("SampleLib", "IAnimal.cs");
        if (reconcile)
        {
            await GitFixtureRunner.InitializeRepositoryAsync(workspace.RootPath);
            await GitFixtureRunner.StageAndCommitAllAsync(workspace.RootPath);
            await File.AppendAllTextAsync(path, "\n// retained tracker scope\n");
        }

        using var tracker = new ChangeTracker(WorkspaceManager);
        tracker.RecordChange(workspace.WorkspaceId, "tracked edit", reconcile ? [path, reverted] : [path], "test", UndoCaptureId.None);
        var compile = new BlockingCompile();
        var service = CreateService(Compile(), tracker: tracker, compileService: compile,
            phaseTimeout: TimeSpan.FromMilliseconds(50));
        var result = gitFallback
            ? await service.ValidateRecentGitChangesAsync(workspace.WorkspaceId, runTests: false, CancellationToken.None)
            : await service.ValidateAsync(workspace.WorkspaceId, changedFilePaths: null, runTests: false, CancellationToken.None);

        Assert.IsTrue(compile.Entered);
        Assert.AreEqual("timeout", result.OverallStatus);
        CollectionAssert.AreEqual(new[] { path }, result.ChangedFilePaths.ToArray());
        Assert.HasCount(0, result.UnknownFilePaths);
        if (gitFallback)
            Assert.IsTrue(result.Warnings.Count > 1, "Preserve the Git fallback warning alongside the timeout warning.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ZeroRunWarning_OnlyAccompaniesZeroRunVerdict(bool gitScope)
    {
        await GitFixtureRunner.RequireAvailableAsync();

        await using var workspace = CreateIsolatedWorkspaceCopy();
        await GitFixtureRunner.InitializeRepositoryAsync(workspace.RootPath);
        await GitFixtureRunner.StageAndCommitAllAsync(workspace.RootPath);
        var path = workspace.GetPath("SampleLib", "AnimalService.cs");
        await File.AppendAllTextAsync(path, "\n// warning scope\n");
        await workspace.LoadAsync();
        var empty = PassingTests() with { Total = 0, Passed = 0 };
        var cases = new (ITestRunnerService Runner, string Status)[]
        {
            (new DelegateRunner(_ => Task.FromResult(empty)), "test-zero-run"),
            (new DelegateRunner(_ => Task.FromResult(empty with { Failed = 1 })), "test-failure"),
            (new DelegateRunner(_ => throw new InvalidOperationException("runner failed")), "test-failure"),
            (new DelegateRunner(_ => Task.FromResult(PassingTests())), "clean"),
        };
        foreach (var sample in cases)
        {
            var service = CreateService(Compile(), sample.Runner);
            var result = await ValidateAsync(service, workspace.WorkspaceId, path, gitScope);
            Assert.AreEqual(sample.Status, result.OverallStatus);
            Assert.AreEqual(sample.Status == "test-zero-run" ? 1 : 0, result.Warnings.Count);
            if (sample.Status == "test-zero-run")
            {
                StringAssert.Contains(result.Warnings[0], "FullyQualifiedName=VerdictProbe");
                StringAssert.Contains(result.Warnings[0], "no tests were reported");
                Assert.IsFalse(result.Warnings[0].Contains("timing", StringComparison.Ordinal));
            }
        }
    }

    private static Task<WorkspaceValidationDto> ValidateAsync(
        WorkspaceValidationService service, string workspaceId, string path,
        bool gitScope, bool summary = false, CancellationToken ct = default) =>
        gitScope
            ? service.ValidateRecentGitChangesAsync(workspaceId, runTests: true, ct, summary)
            : service.ValidateAsync(workspaceId, [path], runTests: true, ct, summary);

    private static WorkspaceValidationService CreateService(
        CompileCheckDto compile, ITestRunnerService? runner = null,
        IDiagnosticService? diagnostics = null, TimeSpan? phaseTimeout = null,
        IChangeTracker? tracker = null, ICompileCheckService? compileService = null,
        IWorkspaceManager? manager = null) =>
        new(compileService ?? new FixedCompile(compile), diagnostics ?? new FixedDiagnostics(), new FixedDiscovery(),
            runner ?? new DelegateRunner(_ => Task.FromResult(PassingTests())), manager ?? WorkspaceManager,
            changeTracker: tracker, gitStatusTimeout: TimeSpan.FromSeconds(5),
            validationPhaseTimeout: phaseTimeout ?? TimeSpan.FromSeconds(5));

    private static CompileCheckDto Compile(bool cancelled = false, int completed = 1, int total = 1) =>
        new(Success: !cancelled && completed == total && total > 0, ErrorCount: 0, WarningCount: 0,
            TotalDiagnostics: 0, ReturnedDiagnostics: 0, Offset: 0, Limit: 200, HasMore: false,
            Diagnostics: [], ElapsedMs: 0, Cancelled: cancelled, CompletedProjects: completed, TotalProjects: total);

    private static TestRunResultDto PassingTests() => new(
        new CommandExecutionDto("dotnet", ["test"], string.Empty, string.Empty, 0, true, 0, string.Empty, string.Empty),
        Total: 1, Passed: 1, Failed: 0, Skipped: 0, Failures: []);

    private sealed class FixedCompile(CompileCheckDto result) : ICompileCheckService
    {
        public Task<CompileCheckDto> CheckAsync(string workspaceId, CompileCheckOptions options, CancellationToken ct) =>
            Task.FromResult(result);
    }

    private sealed class BlockingCompile : ICompileCheckService
    {
        public bool Entered { get; private set; }

        public async Task<CompileCheckDto> CheckAsync(string workspaceId, CompileCheckOptions options, CancellationToken ct)
        {
            Entered = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Cancellation must end compilation.");
        }
    }

    private sealed class FixedDiagnostics(params DiagnosticDto[] errors) : IDiagnosticService
    {
        public Task<DiagnosticsResultDto> GetDiagnosticsAsync(string workspaceId, string? projectFilter,
            string? fileFilter, string? severityFilter, string? diagnosticIdFilter, CancellationToken ct) =>
            Task.FromResult(new DiagnosticsResultDto([], [], errors, errors.Length, 0, 0));

        public Task<DiagnosticDetailsDto?> GetDiagnosticDetailsAsync(string workspaceId, string diagnosticId,
            string filePath, int line, int column, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FixedDiscovery : ITestDiscoveryService
    {
        public Task<RelatedTestsForFilesDto> FindRelatedTestsForFilesAsync(string workspaceId,
            IReadOnlyList<string> filePaths, int maxResults, CancellationToken ct) =>
            Task.FromResult(new RelatedTestsForFilesDto([], "FullyQualifiedName=VerdictProbe",
                new PaginationInfo(0, 0, false), new RelatedTestsDiagnosticsDto(1, ["fixed test fixture"], [])));

        public Task<TestDiscoveryDto> DiscoverTestsAsync(string workspaceId, CancellationToken ct) => throw new NotSupportedException();

        public Task<RelatedTestsForSymbolDto> FindRelatedTestsAsync(string workspaceId, SymbolLocator locator,
            int maxResults, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class DelegateRunner(Func<CancellationToken, Task<TestRunResultDto>> run) : ITestRunnerService
    {
        public Task<TestRunResultDto> RunTestsAsync(string workspaceId, string? projectName, string? filter, CancellationToken ct) => run(ct);
    }
}
