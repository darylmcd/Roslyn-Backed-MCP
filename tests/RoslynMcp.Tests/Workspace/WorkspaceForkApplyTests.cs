using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

// donotparallelize-audit-wave-35: [DoNotParallelize] removed. Each fork-apply test loads its own
// GUID-unique IsolatedWorkspaceScope copy, stores a token-keyed preview for that workspace id only,
// and copies/replays workspace_fork_apply under the per-workspace write gate. The fork is created under the
// copy's own .roslynmcp/forks directory, the static ForkApplyLocks entry is keyed by that unique
// source root, and the retained fork workspace is closed and deleted in finally. The fork's real
// evaluated paths are verified before `dotnet restore` — the same shape parallel-enabled
// CrossProjectRefactoringIntegrationTests and ScaffoldingFirstTestFileTests already run
// concurrently. Validation receives explicit appliedFiles, so the shared ChangeTracker is not read.
// The remaining tests are pure (ShouldRetainFork) or run on per-test fake command runners. No
// shared-workspace reload or close, no static or environment mutation. Validated by a bounded
// repeated (3x) concurrent run alongside its wave-35 siblings and parallel-enabled
// workspace-loading classes, green every time.
[TestClass]
public sealed class WorkspaceForkApplyTests : IsolatedWorkspaceTestBase
{
    [TestMethod]
    public void ForkRetention_ReportFailureEnvelopeCannotQualifyAsSuccess()
    {
        var execution = new CommandExecutionDto("dotnet", ["test"], "/repo", "sample.csproj", 0, true, 1, "", "");
        var report = new TestRunResultDto(execution, 1, 1, 0, 0, [],
            new TestRunFailureEnvelopeDto("TestReportFailure", false, "TRX summary failed", null, null));
        var validation = new WorkspaceValidationDto("clean", [], [],
            new CompileCheckDto(true, 0, 0, 0, 0, 0, 200, false, [], 1),
            [], 0, 0, [], null, null, []);
        var method = typeof(WorkspaceForkApplyService).GetMethod("IsValidationSuccess",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

        Assert.AreEqual(false, method.Invoke(null, [validation, report]));
    }
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    public async Task WorkspaceForkApply_InvalidRetentionPublishesChoicesWithoutCallerText()
    {
        const string sentinel = "PRIVATE-FORK-RETENTION";
        await using var service = CreateForkApplyService(CreateValidationService());
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(
            sentinel, sentinel, sentinel, false, null, null, CancellationToken.None));
        Assert.IsInstanceOfType<IPublicMessageException>(exception);
        using var envelope = JsonDocument.Parse(ToolErrorHandler.ClassifyAndFormat(exception, "workspace_fork_apply"));
        Assert.AreEqual("InvalidArgument", envelope.RootElement.GetProperty("category").GetString());
        Assert.AreEqual("ArgumentException", envelope.RootElement.GetProperty("exceptionType").GetString());
        StringAssert.Contains(envelope.RootElement.GetProperty("message").GetString()!,
            "drop-on-success, drop-on-failure, drop-always, keep");
        Assert.IsFalse(envelope.RootElement.GetRawText().Contains(sentinel, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task WorkspaceForkApply_CrossWorkspaceTokenPublishesCorrectionWithoutIdentifiers()
    {
        await using var owner = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        await using var other = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var token = await StoreDogPreviewAsync(owner.WorkspaceId, source => source.Replace("Woof", "ForkWoof", StringComparison.Ordinal));
        await using var service = CreateForkApplyService(CreateValidationService());
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(
            other.WorkspaceId, token, "keep", false, null, null, CancellationToken.None));
        Assert.IsInstanceOfType<IPublicMessageException>(exception);
        using var envelope = JsonDocument.Parse(ToolErrorHandler.ClassifyAndFormat(exception, "workspace_fork_apply"));
        var json = envelope.RootElement.GetRawText();
        Assert.AreEqual("InvalidArgument", envelope.RootElement.GetProperty("category").GetString());
        Assert.AreEqual("ArgumentException", envelope.RootElement.GetProperty("exceptionType").GetString());
        StringAssert.Contains(envelope.RootElement.GetProperty("message").GetString()!, "previewToken");
        foreach (var identifier in new[] { owner.WorkspaceId, other.WorkspaceId, token })
            Assert.IsFalse(json.Contains(identifier, StringComparison.Ordinal), json);
        Assert.IsNotNull(PreviewStore.Retrieve(token), "Refusal must preserve the original preview.");
    }

    [TestMethod]
    public async Task WorkspaceForkApply_KeepSuccess_MutatesOnlyFork()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var dogPath = workspace.GetPath("SampleLib", "Dog.cs");
        var originalSource = await File.ReadAllTextAsync(dogPath, CancellationToken.None);
        var token = await StoreDogPreviewAsync(workspace.WorkspaceId, source =>
            source.Replace("Woof", "ForkWoof", StringComparison.Ordinal));
        var validationService = CreateValidationService();
        var sourceSolution = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var sourceVersion = WorkspaceManager.GetCurrentVersion(workspace.WorkspaceId);
        var sourceStatus = await WorkspaceManager.GetStatusAsync(workspace.WorkspaceId);
        var sourceEntry = PreviewStore.Retrieve(token);
        var sourceKind = PreviewStore.PeekKind(token);
        var sourceBytes = Directory.GetFiles(workspace.RootPath, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes);

        await using var service = CreateForkApplyService(validationService);
        var json = await ValidationBundleTools.WorkspaceForkApply(
            service,
            workspace.WorkspaceId,
            token,
            retention: "keep",
            runTests: false,
            testFilter: null,
            forkName: "success",
            ct: CancellationToken.None);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.IsTrue(root.GetProperty("success").GetBoolean());
        Assert.IsTrue(root.GetProperty("retained").GetBoolean());

        var forkPath = root.GetProperty("forkPath").GetString()
            ?? throw new AssertFailedException("forkPath should be returned.");
        var forkWorkspaceId = root.GetProperty("forkWorkspaceId").GetString()
            ?? throw new AssertFailedException("forkWorkspaceId should be returned for retained forks.");

        try
        {
            var forkDogPath = Path.Combine(forkPath, "SampleLib", "Dog.cs");
            StringAssert.Contains(await File.ReadAllTextAsync(forkDogPath, CancellationToken.None), "ForkWoof");
            Assert.AreEqual(originalSource, await File.ReadAllTextAsync(dogPath, CancellationToken.None),
                "workspace_fork_apply must not mutate the source workspace file.");
            Assert.AreSame(sourceSolution, WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId));
            Assert.AreEqual(sourceVersion, WorkspaceManager.GetCurrentVersion(workspace.WorkspaceId));
            Assert.AreEqual(sourceStatus.SnapshotToken, (await WorkspaceManager.GetStatusAsync(workspace.WorkspaceId)).SnapshotToken);
            Assert.AreEqual(sourceEntry, PreviewStore.Retrieve(token));
            Assert.AreEqual(sourceKind, PreviewStore.PeekKind(token));
            foreach (var (path, bytes) in sourceBytes) CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path), path);
        }
        finally
        {
            WorkspaceManager.Close(forkWorkspaceId);
            DeleteDirectoryIfExists(forkPath);
        }
    }

    [TestMethod]
    public async Task WorkspaceForkApply_DefaultRetention_KeepsFailedForkLoadable()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var token = await StoreDogPreviewAsync(workspace.WorkspaceId, _ => "namespace SampleLib; public class Dog {");
        var validationService = CreateValidationService();

        await using var service = CreateForkApplyService(validationService);
        var json = await ValidationBundleTools.WorkspaceForkApply(
            service,
            workspace.WorkspaceId,
            token,
            retention: "drop-on-success",
            runTests: false,
            testFilter: null,
            forkName: "failure",
            ct: CancellationToken.None);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.IsFalse(root.GetProperty("success").GetBoolean());
        Assert.IsTrue(root.GetProperty("retained").GetBoolean(),
            "drop-on-success should retain failed forks for inspection.");

        var forkPath = root.GetProperty("forkPath").GetString()
            ?? throw new AssertFailedException("forkPath should be returned.");
        var forkWorkspaceId = root.GetProperty("forkWorkspaceId").GetString()
            ?? throw new AssertFailedException("forkWorkspaceId should be returned for retained failed forks.");

        try
        {
            Assert.IsTrue(Directory.Exists(forkPath), "Failed retained fork should remain on disk.");
            Assert.IsTrue(WorkspaceManager.ContainsWorkspace(forkWorkspaceId),
                "Retained failed fork should remain loaded for follow-up inspection.");
        }
        finally
        {
            WorkspaceManager.Close(forkWorkspaceId);
            DeleteDirectoryIfExists(forkPath);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WorkspaceForkApply_TestsDoNotBlockSourceWrite(bool explicitFilter)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        IsolatedWorkspaceScope? workspace = null;
        WorkspaceForkApplyService? service = null;
        Task<string>? forkTask = null;
        Task<bool>? writeTask = null;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                workspace = await CreateIsolatedWorkspaceAsync();
                var token = await StoreForkProbePreviewAsync(workspace);
                service = CreateBlockingForkApplyService(entered, release);
                cancellation.CancelAfter(TimeSpan.FromSeconds(60));
                forkTask = StartForkProbe(service, workspace, token, explicitFilter, cancellation.Token);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(45));
                var dogPath = workspace.GetPath("SampleLib", "Dog.cs");
                writeTask = WorkspaceExecutionGate.RunWriteAsync(workspace.WorkspaceId, async ct =>
                {
                    await File.AppendAllTextAsync(dogPath, "\n// source write during fork tests\n", ct);
                    return true;
                }, cancellation.Token, applyStalenessPolicy: false);
                Assert.IsTrue(await writeTask.WaitAsync(TimeSpan.FromSeconds(2)),
                    "Source writes must complete while fork tests are still blocked.");
                Assert.IsFalse(forkTask.IsCompleted);
            },
            () => DrainForkAndWriterAsync(release, forkTask, writeTask),
            () => service?.DisposeAsync() ?? ValueTask.CompletedTask,
            () => workspace?.DisposeAsync() ?? ValueTask.CompletedTask);
    }

    [TestMethod]
    public async Task WorkspaceForkApply_ForkFaultDrainsAdmittedSourceWriterBeforeCleanup()
    {
        var runnerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRunner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drainWasComplete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerWasCompleteAtCleanupEntry = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var primaryFailure = new InvalidOperationException("scenario failed");
        var forkFailure = new InvalidOperationException("fork runner failed");
        var writerFailure = new InvalidOperationException("admitted source writer failed");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        IsolatedWorkspaceScope? workspace = null;
        WorkspaceForkApplyService? service = null;
        Task<string>? forkTask = null;
        Task<bool>? writeTask = null;

        var scope = FixtureCleanupScope.RunAsync(
            async () =>
            {
                workspace = await CreateIsolatedWorkspaceAsync(cancellation.Token);
                var token = await StoreForkProbePreviewAsync(workspace);
                service = CreateBlockingForkApplyService(runnerEntered, releaseRunner);
                forkTask = StartForkProbe(service, workspace, token, explicitFilter: true, cancellation.Token);
                await runnerEntered.Task.WaitAsync(TimeSpan.FromSeconds(45), cancellation.Token);

                var dogPath = workspace.GetPath("SampleLib", "Dog.cs");
                writeTask = WorkspaceExecutionGate.RunWriteAsync<bool>(workspace.WorkspaceId, async ct =>
                {
                    writerEntered.SetResult();
                    await releaseWriter.Task.WaitAsync(ct);
                    Assert.IsTrue(Directory.Exists(workspace.RootPath), "The admitted writer lost its source root.");
                    Assert.IsTrue(File.Exists(dogPath), "The admitted writer lost its source file.");
                    throw writerFailure;
                }, cancellation.Token, applyStalenessPolicy: false);
                await writerEntered.Task.WaitAsync(cancellation.Token);

                releaseRunner.SetException(forkFailure);
                var observedForkFailure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                    () => forkTask.WaitAsync(cancellation.Token));
                Assert.AreSame(forkFailure, observedForkFailure);
                Assert.IsFalse(writeTask.IsCompleted, "The source writer must still be held when the fork faults.");
                throw primaryFailure;
            },
            () =>
            {
                var drain = DrainForkAndWriterAsync(releaseRunner, forkTask, writeTask);
                drainWasComplete.SetResult(drain.IsCompleted);
                return drain;
            },
            async () =>
            {
                writerWasCompleteAtCleanupEntry.SetResult(writeTask?.IsCompleted == true);
                if (writeTask is { IsCompleted: false })
                {
                    // Rescue the baseline witness after recording early cleanup entry and before disposal.
                    releaseWriter.TrySetResult();
                    await writeTask;
                }
            },
            () => service?.DisposeAsync() ?? ValueTask.CompletedTask,
            () => workspace?.DisposeAsync() ?? ValueTask.CompletedTask);

        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                if (await drainWasComplete.Task.WaitAsync(cancellation.Token))
                    await writerWasCompleteAtCleanupEntry.Task.WaitAsync(cancellation.Token);
            },
            CleanupFailureCollector.FromAction(() => releaseRunner.TrySetResult()),
            CleanupFailureCollector.FromAction(() => releaseWriter.TrySetResult()),
            () => ObserveWitnessScopeAsync(scope));

        var writerCompleteAtCleanupEntry = await writerWasCompleteAtCleanupEntry.Task;
        Assert.IsFalse(await drainWasComplete.Task,
            $"The paired drain completed with the writer held. Writer complete at cleanup entry: {writerCompleteAtCleanupEntry}. " +
            $"After rescue, fork: {forkTask?.Status}, writer: {writeTask?.Status}, " +
            $"source loaded: {workspace is not null && WorkspaceManager.ContainsWorkspace(workspace.WorkspaceId)}, " +
            $"source root exists: {workspace is not null && Directory.Exists(workspace.RootPath)}.");
        Assert.IsTrue(writerCompleteAtCleanupEntry, "Cleanup must start after the exact writer settles.");
        Assert.IsNotNull(forkTask);
        Assert.IsNotNull(writeTask);
        Assert.IsTrue(forkTask.IsFaulted);
        Assert.IsTrue(writeTask.IsFaulted);
        Assert.AreSame(forkFailure, forkTask.Exception!.InnerException);
        Assert.AreSame(writerFailure, writeTask.Exception!.InnerException);
        Assert.IsNotNull(workspace);
        Assert.IsFalse(WorkspaceManager.ContainsWorkspace(workspace.WorkspaceId), "Cleanup must close the source workspace.");
        Assert.IsFalse(Directory.Exists(workspace.RootPath), "Cleanup must remove the source root.");
        var failures = scope.Exception!.Flatten().InnerExceptions;
        Assert.HasCount(3, failures);
        Assert.IsTrue(failures.Any(failure => ReferenceEquals(failure, primaryFailure)), scope.Exception.ToString());
        Assert.IsTrue(failures.Any(failure => ReferenceEquals(failure, forkFailure)), scope.Exception.ToString());
        Assert.IsTrue(failures.Any(failure => ReferenceEquals(failure, writerFailure)), scope.Exception.ToString());
    }

    [TestMethod]
    public async Task WorkspaceForkApply_CallerCancellation_ClosesLoadedFork()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var token = await StoreDogPreviewAsync(workspace.WorkspaceId, source =>
            source.Replace("Woof", "ForkWoof", StringComparison.Ordinal));
        using var cancellation = new CancellationTokenSource();
        var runner = new CancellingTestRunner(cancellation);
        await using var service = new WorkspaceForkApplyService(
            WorkspaceManager, WorkspaceExecutionGate, PreviewStore, CreateValidationService(), runner,
            new DotnetCommandRunner(), Helpers.ForkStorageFixtureBoundary.ValidateAsync, NullLogger<WorkspaceForkApplyService>.Instance, WorkspaceManager.RunWithRetainedForkSourceAsync, WorkspaceManager.TryReserveForkStorageDeletion);
        var sourceSolution = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var sourceVersion = WorkspaceManager.GetCurrentVersion(workspace.WorkspaceId);
        var sourceStatus = await WorkspaceManager.GetStatusAsync(workspace.WorkspaceId);
        var sourceEntry = PreviewStore.Retrieve(token);
        var sourceKind = PreviewStore.PeekKind(token);
        var sourceBytes = Directory.GetFiles(workspace.RootPath, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes);

        await Assert.ThrowsAsync<OperationCanceledException>(() => ValidationBundleTools.WorkspaceForkApply(
            service, workspace.WorkspaceId, token, runTests: true,
            testFilter: "FullyQualifiedName=ForkProbe", ct: cancellation.Token));
        Assert.IsNotNull(runner.WorkspaceId);
        Assert.IsFalse(WorkspaceManager.ContainsWorkspace(runner.WorkspaceId),
            "Cancellation after fork loading must close the fork workspace before deleting its files.");
        Assert.IsNotNull(runner.ForkPath);
        Assert.IsFalse(Directory.Exists(runner.ForkPath), "Cancelled fork files must also be removed.");
        Assert.AreSame(sourceSolution, WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId));
        Assert.AreEqual(sourceVersion, WorkspaceManager.GetCurrentVersion(workspace.WorkspaceId));
        Assert.AreEqual(sourceStatus.SnapshotToken, (await WorkspaceManager.GetStatusAsync(workspace.WorkspaceId)).SnapshotToken);
        Assert.AreEqual(sourceEntry, PreviewStore.Retrieve(token));
        Assert.AreEqual(sourceKind, PreviewStore.PeekKind(token));
        foreach (var (path, bytes) in sourceBytes) CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path), path);
    }

    [TestMethod]
    [DataRow("drop-on-success", true, false)]
    [DataRow("drop-on-success", false, true)]
    [DataRow("drop-on-failure", true, true)]
    [DataRow("drop-on-failure", false, false)]
    [DataRow("drop-always", true, false)]
    [DataRow("drop-always", false, false)]
    [DataRow("keep", true, true)]
    [DataRow("keep", false, true)]
    public void ShouldRetainFork_AllPolicies_OwnTheirStateTransition(
        string retention,
        bool success,
        bool expected)
    {
        Assert.AreEqual(expected, WorkspaceForkApplyService.ShouldRetainFork(retention, success));
    }

    [TestMethod]
    public async Task RestoreForkAsync_Failure_RedactsCredentialBearingOutput()
    {
        await using var fork = CreateIsolatedWorkspaceCopy();
        const string secret = "super-secret-feed-password";
        var runner = new FailingRestoreRunner(
            $"NU1301: Unable to load https://build:{secret}@feed.example/v3/index.json" +
            $"?api_key={secret} Authorization: Bearer {secret} PRIVATE-RESTORE-DETAIL");
        await using var service = new WorkspaceForkApplyService(
            workspaceManager: null!,
            workspaceExecutionGate: null!,
            previewStore: null!,
            validationService: null!,
            testRunnerService: null!,
            commandRunner: runner,
            validateStoragePath: Helpers.ForkStorageFixtureBoundary.ValidateAsync, logger: NullLogger<WorkspaceForkApplyService>.Instance, retainSource: null!, reserveStorageDeletion: WorkspaceManager.TryReserveForkStorageDeletion);

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => service.RestoreForkAsync(
                fork.GetPath("SampleLib", "SampleLib.csproj"), Path.Combine(fork.RootPath, "source"), fork.RootPath,
                CancellationToken.None));

        StringAssert.Contains(exception.Message, "exit code 1");
        using var envelope = JsonDocument.Parse(ToolErrorHandler.ClassifyAndFormat(exception, "workspace_fork_apply"));
        Assert.AreEqual("InvalidOperation", envelope.RootElement.GetProperty("category").GetString());
        Assert.IsFalse(envelope.RootElement.GetRawText().Contains("PRIVATE-RESTORE-DETAIL", StringComparison.Ordinal));
        Assert.IsFalse(envelope.RootElement.GetRawText().Contains(secret, StringComparison.Ordinal));
        StringAssert.Contains(exception.Message, "[redacted]");
        Assert.IsFalse(
            exception.Message.Contains(secret, StringComparison.Ordinal),
            "Client-facing restore failures must not expose credential-shaped output.");
        Assert.IsTrue(
            exception.Message.Length < 700,
            "Client-facing restore failures must stay bounded.");
    }

    [TestMethod]
    public async Task RestoreForkAsync_NonTimeoutCancellation_PropagatesWithoutTimeoutReclassification()
    {
        await using var fork = CreateIsolatedWorkspaceCopy();
        var expected = new OperationCanceledException("runner-owned cancellation");
        await using var service = new WorkspaceForkApplyService(
            workspaceManager: null!,
            workspaceExecutionGate: null!,
            previewStore: null!,
            validationService: null!,
            testRunnerService: null!,
            commandRunner: new CancelingRestoreRunner(expected),
            validateStoragePath: Helpers.ForkStorageFixtureBoundary.ValidateAsync, logger: NullLogger<WorkspaceForkApplyService>.Instance, retainSource: null!, reserveStorageDeletion: WorkspaceManager.TryReserveForkStorageDeletion);

        var actual = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            service.RestoreForkAsync(
                fork.GetPath("SampleLib", "SampleLib.csproj"), Path.Combine(fork.RootPath, "source"), fork.RootPath,
                CancellationToken.None));

        Assert.AreSame(expected, actual,
            "Only the service-owned timeout token may be reclassified as TimeoutException.");
    }

    private static Task<string> StoreForkProbePreviewAsync(IsolatedWorkspaceScope workspace) =>
        StoreDogPreviewAsync(workspace.WorkspaceId, source =>
            source.Replace("Woof", "ForkWoof", StringComparison.Ordinal));

    private static WorkspaceForkApplyService CreateBlockingForkApplyService(
        TaskCompletionSource entered, TaskCompletionSource release)
    {
        var runner = new BlockingTestRunner(entered, release);
        var validation = new WorkspaceValidationService(
            CompileCheckService, DiagnosticService, new FixedDiscovery(), runner, WorkspaceManager);
        return new WorkspaceForkApplyService(
            WorkspaceManager, WorkspaceExecutionGate, PreviewStore, validation, runner, new DotnetCommandRunner(),
            ForkStorageFixtureBoundary.ValidateAsync, NullLogger<WorkspaceForkApplyService>.Instance,
            WorkspaceManager.RunWithRetainedForkSourceAsync, WorkspaceManager.TryReserveForkStorageDeletion);
    }

    private static Task<string> StartForkProbe(
        WorkspaceForkApplyService service,
        IsolatedWorkspaceScope workspace,
        string token,
        bool explicitFilter,
        CancellationToken ct) =>
        ValidationBundleTools.WorkspaceForkApply(
            service, workspace.WorkspaceId, token,
            retention: "drop-always", runTests: true,
            testFilter: explicitFilter ? "FullyQualifiedName=ForkProbe" : null,
            ct: ct);

    private static ValueTask DrainForkAndWriterAsync(
        TaskCompletionSource release, Task? forkTask, Task? writeTask) =>
        CleanupFailureCollector.RunAsync(
            "Failed to settle the fork and source writer.",
            CleanupFailureCollector.FromAction(() => release.TrySetResult()),
            () => forkTask is null ? ValueTask.CompletedTask : new ValueTask(forkTask),
            () => writeTask is null ? ValueTask.CompletedTask : new ValueTask(writeTask));

    private static async ValueTask ObserveWitnessScopeAsync(Task scope)
    {
        await Assert.ThrowsExactlyAsync<AggregateException>(() => scope);
    }

    private static WorkspaceValidationService CreateValidationService() =>
        new(
            CompileCheckService,
            DiagnosticService,
            TestDiscoveryService,
            TestRunnerService,
            WorkspaceManager,
            ChangeTracker);

    private static WorkspaceForkApplyService CreateForkApplyService(
        WorkspaceValidationService validationService) =>
        new(
            WorkspaceManager,
            WorkspaceExecutionGate,
            PreviewStore,
            validationService,
            TestRunnerService,
            new DotnetCommandRunner(),
            Helpers.ForkStorageFixtureBoundary.ValidateAsync, NullLogger<WorkspaceForkApplyService>.Instance, WorkspaceManager.RunWithRetainedForkSourceAsync, WorkspaceManager.TryReserveForkStorageDeletion);

    private static async Task<string> StoreDogPreviewAsync(string workspaceId, Func<string, string> mutate)
    {
        var solution = WorkspaceManager.GetCurrentSolution(workspaceId);
        var dog = solution.Projects
            .SelectMany(project => project.Documents)
            .First(document => string.Equals(document.Name, "Dog.cs", StringComparison.Ordinal));

        var source = (await dog.GetTextAsync(CancellationToken.None).ConfigureAwait(false)).ToString();
        var modified = solution.WithDocumentText(dog.Id, SourceText.From(mutate(source)));

        return PreviewStore.Store(
            workspaceId,
            modified,
            WorkspaceManager.GetCurrentVersion(workspaceId),
            "workspace_fork_apply test preview");
    }

    private sealed class FailingRestoreRunner(string stderr) : IDotnetCommandRunner
    {
        public Task<CommandExecutionDto> RunAsync(
            string workingDirectory,
            string targetPath,
            IReadOnlyList<string> arguments,
            IReadOnlyList<EarlyKillPattern>? earlyKillPatterns,
            CancellationToken ct) =>
            Task.FromResult(new CommandExecutionDto(
                Command: "dotnet",
                Arguments: arguments,
                WorkingDirectory: workingDirectory,
                TargetPath: targetPath,
                ExitCode: 1,
                Succeeded: false,
                DurationMs: 1,
                StdOut: string.Empty,
                StdErr: stderr));
    }

    private sealed class CancelingRestoreRunner(OperationCanceledException exception) : IDotnetCommandRunner
    {
        public Task<CommandExecutionDto> RunAsync(
            string workingDirectory,
            string targetPath,
            IReadOnlyList<string> arguments,
            IReadOnlyList<EarlyKillPattern>? earlyKillPatterns,
            CancellationToken ct) =>
            Task.FromException<CommandExecutionDto>(exception);
    }

    private sealed class BlockingTestRunner(TaskCompletionSource entered, TaskCompletionSource release) : ITestRunnerService
    {
        public async Task<TestRunResultDto> RunTestsAsync(
            string workspaceId, string? projectName, string? filter, CancellationToken ct)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new TestRunResultDto(
                new CommandExecutionDto("dotnet", ["test"], string.Empty, string.Empty, 0, true, 0, string.Empty, string.Empty),
                Total: 1, Passed: 1, Failed: 0, Skipped: 0, Failures: []);
        }
    }

    private sealed class FixedDiscovery : ITestDiscoveryService
    {
        public Task<RelatedTestsForFilesDto> FindRelatedTestsForFilesAsync(
            string workspaceId, IReadOnlyList<string> filePaths, int maxResults, CancellationToken ct) =>
            Task.FromResult(new RelatedTestsForFilesDto([], "FullyQualifiedName=ForkProbe",
                new PaginationInfo(0, 0, false), new RelatedTestsDiagnosticsDto(1, ["fixed test fixture"], [])));

        public Task<TestDiscoveryDto> DiscoverTestsAsync(string workspaceId, CancellationToken ct) => throw new NotSupportedException();

        public Task<RelatedTestsForSymbolDto> FindRelatedTestsAsync(string workspaceId, SymbolLocator locator,
            int maxResults, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class CancellingTestRunner(CancellationTokenSource cancellation) : ITestRunnerService
    {
        public string? WorkspaceId { get; private set; }
        public string? ForkPath { get; private set; }

        public Task<TestRunResultDto> RunTestsAsync(
            string workspaceId, string? projectName, string? filter, CancellationToken ct)
        {
            WorkspaceId = workspaceId;
            ForkPath = Path.GetDirectoryName(WorkspaceManager.GetStatus(workspaceId).LoadedPath);
            cancellation.Cancel();
            return Task.FromCanceled<TestRunResultDto>(ct);
        }
    }
}
