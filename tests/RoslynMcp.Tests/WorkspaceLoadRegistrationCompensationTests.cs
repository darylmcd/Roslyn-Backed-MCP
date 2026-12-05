using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Regression guard for <c>workspace-load-registration-compensation</c>: when
/// <see cref="WorkspaceManager.LoadAsync(string, CancellationToken)"/> fails after the session was added to the
/// registry (file-watcher registration or status construction throws), the exact session must be removed
/// through the normal close path so the capacity slot returns, the watcher is unwatched and the
/// primary failure is preserved.
/// </summary>
// Same isolation rationale as WorkspaceSessionLoaderFailureTests: each test builds a private WorkspaceManager with
// its own PreviewStore and watcher double, touches no TestBase state and no static; the only shared resource is the
// checked-in samples/SampleSolution obj/ artifacts written by the load's design-time build.
[TestClass]
public sealed class WorkspaceLoadRegistrationCompensationTests
{
    private static string _sampleSolutionPath = null!;

    [ClassInitialize]
    public static void ClassInit(TestContext _)
    {
        var repoRoot = TestFixtureFileSystem.FindRepositoryRoot();
        _sampleSolutionPath = TestFixtureFileSystem.FindFixturePath(
            repoRoot,
            "SampleSolution",
            "SampleSolution.slnx",
            "SampleSolution.sln");
    }

    private static WorkspaceManager CreateManager(
        IFileWatcherService watcher,
        int cap,
        ILogger<WorkspaceManager>? logger = null,
        WorkspaceSessionLoader? loader = null) =>
        new(
            logger ?? NullLogger<WorkspaceManager>.Instance,
            new PreviewStore(),
            watcher,
            new WorkspaceManagerOptions { MaxConcurrentWorkspaces = cap },
            cacheStore: null,
            sessionLoader: loader,
            ownsFileWatcher: false);

    [TestMethod]
    public async Task LoadAsync_ShutdownWaitsForUncooperativeLoad_WithoutPublishingSession()
    {
        using var watcher = new ScriptedWatcher();
        var loader = new CompletedLoadGate();
        var manager = CreateManager(watcher, cap: 1, loader: loader);
        await FixtureCleanupScope.RunAsync(
            () => RunShutdownScenarioAsync(manager, watcher, loader, (task, budget) => task.WaitAsync(budget)),
            manager.DisposeAsync);
    }

    [TestMethod]
    public async Task RegistrationShutdownSetupTimeout_SettlesStartedLoad()
    {
        using var watcher = new ScriptedWatcher();
        var loader = new CompletedLoadGate(signalEntry: false);
        var manager = CreateManager(watcher, cap: 1, loader: loader);
        Task? owner = null;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                await Assert.ThrowsExactlyAsync<TimeoutException>(() => RunShutdownScenarioAsync(
                    manager, watcher, loader,
                    (task, budget) => ExpireAfterEntryAsync(task, loader.LoadReached.Task, budget),
                    task => owner = task));
                Assert.IsTrue(owner!.IsCompleted, "The omitted shutdown setup witness left a load alive.");
            },
            CleanupFailureCollector.FromAction(() => loader.Release.TrySetResult()),
            () => JoinRegistrationTaskAsync(owner, allowCancellation: true),
            manager.DisposeAsync);
    }

    private static async Task RunShutdownScenarioAsync(
        WorkspaceManager manager, ScriptedWatcher watcher, CompletedLoadGate loader,
        Func<Task, TimeSpan, Task> wait, Action<Task>? onStart = null)
    {
        await RunOwnedRegistrationAsync(
            async (owner, own) =>
            {
                var load = manager.LoadAsync(_sampleSolutionPath, owner);
                own(load);
                onStart?.Invoke(load);
                await wait(loader.Entered.Task, TimeSpan.FromSeconds(120));

                var shutdown = manager.DisposeAsync().AsTask();
                own(shutdown);
                Assert.IsFalse(shutdown.IsCompleted, "Shutdown must drain the admitted load before disposing its slot and watcher.");
                loader.Release.SetResult();
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => load.WaitAsync(TimeSpan.FromSeconds(120)));
                await shutdown.WaitAsync(TimeSpan.FromSeconds(120));
                Assert.AreEqual(0, watcher.WatchedIds.Count);
                Assert.AreEqual(0, manager.ListWorkspaces().Count);
            },
            () => loader.Release.TrySetResult());
    }

    [TestMethod]
    public async Task LoadAsync_CloseCannotOvertakeWatcherRegistration()
    {
        using var watcher = new ScriptedWatcher { PauseWatch = true };
        var manager = CreateManager(watcher, cap: 1);
        await FixtureCleanupScope.RunAsync(
            () => RunWatcherScenarioAsync(manager, watcher, (task, budget) => task.WaitAsync(budget)),
            manager.DisposeAsync);
    }

    [TestMethod]
    public async Task RegistrationWatcherSetupTimeout_SettlesStartedLoad()
    {
        using var watcher = new ScriptedWatcher { PauseWatch = true, SignalWatchEntry = false };
        var manager = CreateManager(watcher, cap: 1);
        Task? owner = null;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                await Assert.ThrowsExactlyAsync<TimeoutException>(() => RunWatcherScenarioAsync(
                    manager, watcher, (task, budget) => ExpireAfterEntryAsync(task, watcher.WatchReached.Task, budget),
                    task => owner = task));
                Assert.IsTrue(owner!.IsCompleted, "The watcher setup timeout left a load alive.");
            },
            CleanupFailureCollector.FromAction(() => watcher.ReleaseWatch.TrySetResult()),
            () => JoinRegistrationTaskAsync(owner, allowCancellation: true),
            manager.DisposeAsync);
    }

    [TestMethod]
    public async Task RegistrationWatcherCloseFailure_SettlesLoadAndClose()
    {
        using var watcher = new ScriptedWatcher { PauseWatch = true, PauseUnwatch = true };
        var manager = CreateManager(watcher, cap: 1);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var owners = new List<Task>();
        var failure = new InvalidOperationException("Witness failed after close was started.");
        var waits = 0;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => RunWatcherScenarioAsync(
                    manager, watcher,
                    async (task, budget) =>
                    {
                        await task.WaitAsync(budget);
                        if (++waits < 2) return;
                        Assert.IsFalse(owners[1].IsCompleted);
                        throw failure;
                    }, owners.Add));
                Assert.AreSame(failure, thrown);
                Assert.HasCount(2, owners);
                await watcher.UnwatchReached.Task.WaitAsync(guard.Token);
                Assert.IsTrue(owners.All(task => task.IsCompleted), "The watcher failure left close or load alive.");
            },
            CleanupFailureCollector.FromAction(() => watcher.ReleaseWatch.TrySetResult()),
            CleanupFailureCollector.FromAction(() => watcher.ReleaseUnwatch.TrySetResult()),
            () => JoinRegistrationTasksAsync(owners, allowCancellation: true),
            manager.DisposeAsync);
    }

    private static async Task RunWatcherScenarioAsync(
        WorkspaceManager manager, ScriptedWatcher watcher,
        Func<Task, TimeSpan, Task> wait, Action<Task>? onStart = null)
    {
        await RunOwnedRegistrationAsync(
            async (owner, own) =>
            {
                var load = manager.LoadAsync(_sampleSolutionPath, owner);
                own(load);
                onStart?.Invoke(load);
                await wait(watcher.WatchEntered.Task, TimeSpan.FromSeconds(120));

                var workspaceId = watcher.WatchedIds.Single();
                var closeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var close = Task.Run(() =>
                {
                    closeStarted.SetResult();
                    return manager.Close(workspaceId);
                });
                own(close);
                onStart?.Invoke(close);
                await wait(closeStarted.Task, TimeSpan.FromSeconds(30));
                await Task.Delay(100);
                Assert.IsFalse(close.IsCompleted, "Close must wait for watcher registration to finish.");
                watcher.ReleaseWatch.SetResult();
                await load.WaitAsync(TimeSpan.FromSeconds(120));
                Assert.IsTrue(await close.WaitAsync(TimeSpan.FromSeconds(30)));
                CollectionAssert.AreEqual(new[] { workspaceId }, watcher.UnwatchedIds);
                Assert.AreEqual(0, manager.ListWorkspaces().Count);

                var replacement = await manager.LoadAsync(_sampleSolutionPath, owner);
                Assert.IsTrue(replacement.IsLoaded, "Close must return the slot exactly once.");
            },
            () =>
            {
                watcher.ReleaseWatch.TrySetResult();
                watcher.ReleaseUnwatch.TrySetResult();
            });
    }

    [TestMethod]
    public async Task LoadAsync_TwoLoadsReadyToPublish_ReturnOneSession()
    {
        using var watcher = new ScriptedWatcher();
        var manager = CreateManager(watcher, cap: 2);
        using var ready = new Barrier(2);
        await FixtureCleanupScope.RunAsync(
            () => RunPublicationScenarioAsync(manager, watcher, ready, (task, budget) => task.WaitAsync(budget)),
            manager.DisposeAsync);
    }

    [TestMethod]
    public async Task RegistrationPublicationTimeout_SettlesBothLoads()
    {
        using var watcher = new ScriptedWatcher();
        using var safety = new CancellationTokenSource();
        using var ready = new Barrier(2);
        var firstPublication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new GatedLoader(async (call, entering, ct) =>
        {
            if (call == 1 && entering)
            {
                secondReached.SetResult();
                await releaseSecond.Task.WaitAsync(ct);
            }
        });
        foreach (var release in loader.Release) release.SetResult();
        var manager = CreateManager(watcher, cap: 2, loader: loader);
        var owners = new List<Task>();
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                await Assert.ThrowsExactlyAsync<TimeoutException>(() => RunPublicationScenarioAsync(
                    manager, watcher, ready,
                    (task, budget) => ExpireAfterEntryAsync(
                        task, Task.WhenAll(firstPublication.Task, secondReached.Task), budget),
                    owners.Add, () => firstPublication.TrySetResult(), safety.Token));
                Assert.HasCount(2, owners);
                Assert.IsTrue(owners.All(task => task.IsCompleted), "A load survived the publication watchdog.");
            },
            async () => await safety.CancelAsync(),
            CleanupFailureCollector.FromAction(() => releaseSecond.TrySetResult()),
            () => JoinRegistrationTasksAsync(owners, allowCancellation: true),
            manager.DisposeAsync);
    }

    private static async Task RunPublicationScenarioAsync(
        WorkspaceManager manager, ScriptedWatcher watcher, Barrier ready,
        Func<Task, TimeSpan, Task> wait, Action<Task>? onStart = null,
        Action? onPublication = null, CancellationToken safety = default)
    {
        await RunOwnedRegistrationAsync(
            async (owner, own) =>
            {
                manager.BeforeLoadPublicationForTesting = () =>
                {
                    onPublication?.Invoke();
                    Assert.IsTrue(ready.SignalAndWait(TimeSpan.FromSeconds(120), owner));
                };
                var first = manager.LoadAsync(_sampleSolutionPath, owner);
                own(first);
                onStart?.Invoke(first);
                var second = manager.LoadAsync(_sampleSolutionPath, owner);
                own(second);
                onStart?.Invoke(second);

                await wait(first, TimeSpan.FromSeconds(120));
                await wait(second, TimeSpan.FromSeconds(120));
                Assert.AreEqual((await first).WorkspaceId, (await second).WorkspaceId);
                Assert.AreEqual(1, manager.ListWorkspaces().Count);
                Assert.AreEqual(1, watcher.WatchedIds.Count);
            },
            static () => { },
            cancellationToken: safety);
    }

    private static async Task ExpireAfterEntryAsync(Task task, Task reached, TimeSpan timeout)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var clock = new FakeTimeProvider();
        var wait = task.WaitAsync(timeout, clock);
        await reached.WaitAsync(guard.Token);
        Assert.IsFalse(wait.IsCompleted);
        clock.Advance(timeout);
        await wait;
    }

    private sealed class CompletedLoadGate(bool signalEntry = true) : WorkspaceSessionLoader
    {
        public TaskCompletionSource LoadReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<(MSBuildWorkspace Workspace, AnalyzerReferenceIsolation.AnalyzerShadowLoaderLease Lease)> CreateAndOpenAsync(
            string workspaceId, string path, IDictionary<string, string>? globalProperties,
            WorkspaceDiagnosticsSink diagnostics, ILogger logger, CancellationToken ct)
        {
            var loaded = await base.CreateAndOpenAsync(workspaceId, path, globalProperties, diagnostics, logger, ct).ConfigureAwait(false);
            LoadReached.SetResult();
            if (signalEntry) Entered.SetResult();
            await Release.Task.ConfigureAwait(false);
            return loaded;
        }
    }

    [TestMethod]
    public async Task LoadAsync_WatchThrows_RemovesExactSession_ReturnsSlot_AndNextLoadSucceeds()
    {
        using var watcher = new ScriptedWatcher();
        using var manager = CreateManager(watcher, cap: 1);
        var closed = new List<string>();
        manager.WorkspaceClosed += closed.Add;
        watcher.ThrowOnWatchCalls = 1;

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.LoadAsync(_sampleSolutionPath, CancellationToken.None));
        StringAssert.Contains(thrown.Message, ScriptedWatcher.WatchFailureMessage);

        var failedId = watcher.WatchedIds.Single();
        Assert.AreEqual(0, manager.ListWorkspaces().Count, "The failed session must not remain registered.");
        Assert.IsFalse(manager.ContainsWorkspace(failedId));
        CollectionAssert.AreEqual(new[] { failedId }, watcher.UnwatchedIds, "The failed id must be unwatched exactly once.");
        CollectionAssert.AreEqual(new[] { failedId }, closed, "WorkspaceClosed must fire once for the failed id.");

        // Cap is 1: succeeds only if the failed load returned its slot and left no zombie to dedup against.
        var status = await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None);
        Assert.IsTrue(status.IsLoaded);
        Assert.AreNotEqual(failedId, status.WorkspaceId);
        Assert.AreEqual(1, manager.ListWorkspaces().Count);
    }

    [TestMethod]
    public async Task LoadAsync_StatusConstructionThrows_RemovesExactSession_AndReturnsSlot()
    {
        using var watcher = new ScriptedWatcher { ThrowOnIsStaleCalls = 1 };
        using var manager = CreateManager(watcher, cap: 1);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.LoadAsync(_sampleSolutionPath, CancellationToken.None));

        Assert.AreEqual(0, manager.ListWorkspaces().Count);
        var status = await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None);
        Assert.IsTrue(status.IsLoaded);
    }

    [TestMethod]
    public async Task LoadAsync_WatchThrows_LeavesUnrelatedSessionUntouched()
    {
        using var watcher = new ScriptedWatcher();
        using var manager = CreateManager(watcher, cap: 2);

        var healthy = await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None);
        watcher.ThrowOnWatchCalls = 1;
        // Global properties bypass path dedup so the second load really creates a new session.
        var globals = new Dictionary<string, string> { ["Configuration"] = "Release" };

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.LoadAsync(_sampleSolutionPath, globals, CancellationToken.None));

        Assert.IsTrue(manager.ContainsWorkspace(healthy.WorkspaceId));
        Assert.IsNotNull(manager.GetCurrentSolution(healthy.WorkspaceId));
        CollectionAssert.DoesNotContain(watcher.UnwatchedIds, healthy.WorkspaceId);
        Assert.AreEqual(1, manager.ListWorkspaces().Count);

        // Cap 2: the failed load returned its slot, so another session still fits next to the healthy one.
        var third = await manager.LoadAsync(_sampleSolutionPath, globals, CancellationToken.None);
        Assert.IsTrue(third.IsLoaded);
        Assert.AreEqual(2, manager.ListWorkspaces().Count);
    }

    [TestMethod]
    public async Task LoadAsync_WatchAndUnwatchBothThrow_PreservesPrimaryFailure_AndReturnsSlot()
    {
        using var watcher = new ScriptedWatcher { ThrowOnUnwatch = true };
        var logger = new ListLogger<WorkspaceManager>();
        using var manager = CreateManager(watcher, cap: 1, logger);
        watcher.ThrowOnWatchCalls = 1;

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.LoadAsync(_sampleSolutionPath, CancellationToken.None));
        StringAssert.Contains(thrown.Message, ScriptedWatcher.WatchFailureMessage);

        Assert.AreEqual(0, manager.ListWorkspaces().Count);
        var cleanupLog = logger.Entries.Single(e => e.Level == LogLevel.Error && e.Exception is AggregateException);
        StringAssert.Contains(cleanupLog.Message, "Cleanup after failed workspace load");
        StringAssert.Contains(cleanupLog.Exception!.ToString(), "Simulated unwatch failure");
        watcher.ThrowOnUnwatch = false;
        var status = await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None);
        Assert.IsTrue(status.IsLoaded, "Slot must be returned even when the cleanup itself fails.");
    }

    [TestMethod]
    public async Task LoadAsync_RaceLoserDisposeThrows_StillReturnsWinnerStatus_AndLogsFailure()
    {
        using var watcher = new ScriptedWatcher();
        var logger = new ListLogger<WorkspaceManager>();
        var loader = new GatedLoader();
        var manager = CreateManager(watcher, cap: 2, logger, loader);

        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                var (statusA, statusB) = await RunRegistrationRaceAsync(
                    loader,
                    ct => manager.LoadAsync(_sampleSolutionPath, ct),
                    (task, timeout) => task.WaitAsync(timeout));

                Assert.AreEqual(statusA.WorkspaceId, statusB.WorkspaceId, "The loser must return the winner's status.");
                Assert.AreEqual(1, manager.ListWorkspaces().Count);
                var log = logger.Entries.Single(e => e.Level == LogLevel.Error && e.Exception is AggregateException);
                StringAssert.Contains(log.Message, "race-losing workspace");
                Assert.IsInstanceOfType<NullReferenceException>(((AggregateException)log.Exception!).InnerExceptions.Single());

                // Loser's slot was returned: cap 2 still admits another (distinct) session.
                var third = await manager.LoadAsync(
                    _sampleSolutionPath,
                    new Dictionary<string, string> { ["Configuration"] = "Release" },
                    CancellationToken.None);
                Assert.IsTrue(third.IsLoaded);
                Assert.AreEqual(2, manager.ListWorkspaces().Count);
            },
            manager.DisposeAsync);
    }

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(1, true)]
    [DataRow(0, false)]
    [DataRow(1, false)]
    public async Task RegistrationWaitTimeout_SettlesOwnedLoads(int blockedCall, bool beforeEntry)
    {
        using var watcher = new ScriptedWatcher();
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var clock = new FakeTimeProvider();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = new List<Task<WorkspaceStatusDto>>();
        var loader = new GatedLoader(async (call, entering, ct) =>
        {
            if (call != blockedCall || entering != beforeEntry) return;

            held.SetResult();
            await unblock.Task.WaitAsync(ct);
        });
        var manager = CreateManager(watcher, cap: 2, loader: loader);
        var watchedIndex = (beforeEntry ? 0 : 2) + blockedCall;
        var waitIndex = 0;
        var expired = false;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                await Assert.ThrowsExactlyAsync<TimeoutException>(() => RunRegistrationRaceAsync(
                    loader,
                    ct =>
                    {
                        var load = manager.LoadAsync(_sampleSolutionPath, ct);
                        loads.Add(load);
                        return load;
                    },
                    async (task, timeout) =>
                    {
                        if (waitIndex++ != watchedIndex)
                        {
                            await task.WaitAsync(timeout);
                            return;
                        }

                        var wait = task.WaitAsync(timeout, clock);
                        await held.Task.WaitAsync(guard.Token);
                        Assert.IsFalse(wait.IsCompleted, "The selected load must still be held when its observer expires.");
                        clock.Advance(timeout);
                        expired = true;
                        await wait;
                    }));

                Assert.IsTrue(expired, "The selected observer must be the source of the timeout.");
                Assert.HasCount(beforeEntry && blockedCall == 0 ? 1 : 2, loads);
                Assert.IsTrue(loads.All(load => load.IsCompleted), "An owned load survived the test timeout.");
            },
            CleanupFailureCollector.FromAction(() => unblock.TrySetResult()),
            CleanupFailureCollector.FromAction(() =>
            {
                foreach (var release in loader.Release) release.TrySetResult();
            }),
            () => JoinRegistrationTasksAsync(loads, allowCancellation: true),
            manager.DisposeAsync);
    }

    private static async Task<(WorkspaceStatusDto First, WorkspaceStatusDto Second)> RunRegistrationRaceAsync(
        GatedLoader loader,
        Func<CancellationToken, Task<WorkspaceStatusDto>> start,
        Func<Task, TimeSpan, Task> wait)
    {
        (WorkspaceStatusDto First, WorkspaceStatusDto Second) result = default;
        await RunOwnedRegistrationAsync(
            async (owner, own) =>
            {
                // Both loads pass the pre-load dedup check; A registers first so B loses the race.
                var loadA = start(owner);
                own(loadA);
                await wait(loader.Entered[0].Task, TimeSpan.FromSeconds(60));
                var loadB = start(owner);
                own(loadB);
                await wait(loader.Entered[1].Task, TimeSpan.FromSeconds(60));

                loader.Release[0].SetResult();
                await wait(loadA, TimeSpan.FromSeconds(120));
                loader.Release[1].SetResult();
                await wait(loadB, TimeSpan.FromSeconds(120));
                result = (await loadA, await loadB);
            },
            () =>
            {
                foreach (var release in loader.Release) release.TrySetResult();
            });
        return result;
    }

    private static async Task RunOwnedRegistrationAsync(
        Func<CancellationToken, Action<Task>, Task> body,
        Action release,
        CancellationToken cancellationToken = default)
    {
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = new List<Task>();
        Exception? primaryFailure = null;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                try { await body(owner.Token, tasks.Add); }
                catch (Exception failure)
                {
                    primaryFailure = failure;
                    throw;
                }
            },
            async () => await owner.CancelAsync(),
            CleanupFailureCollector.FromAction(release),
            () => JoinRegistrationTasksAsync(tasks, owner.IsCancellationRequested, primaryFailure));
    }

    private static ValueTask JoinRegistrationTasksAsync(
        IEnumerable<Task> tasks, bool allowCancellation, Exception? alreadyObserved = null)
    {
        var joins = tasks.Select<Task, Func<ValueTask>>(task =>
            () => JoinRegistrationTaskAsync(task, allowCancellation, alreadyObserved)).ToArray();
        return CleanupFailureCollector.RunAsync("Failed to join test-owned registration operations.", joins);
    }

    private static async ValueTask JoinRegistrationTaskAsync(
        Task? task, bool allowCancellation, Exception? alreadyObserved = null)
    {
        if (task is null) return;
        try { await task; }
        catch (OperationCanceledException) when (allowCancellation && task.IsCanceled) { }
        catch (Exception failure) when (ReferenceEquals(failure, alreadyObserved)) { }
    }

    [TestMethod]
    public async Task ReloadAsync_PreviewInvalidationThrows_DisposesRetiredNotLiveWorkspace()
    {
        using var watcher = new ScriptedWatcher();
        var previews = new ThrowingInvalidationPreviewStore(new PreviewStore());
        using var manager = new WorkspaceManager(
            NullLogger<WorkspaceManager>.Instance,
            previews,
            watcher,
            new WorkspaceManagerOptions { MaxConcurrentWorkspaces = 1 },
            cacheStore: null,
            sessionLoader: null,
            ownsFileWatcher: false);
        var reloaded = new List<string>();
        manager.WorkspaceReloaded += reloaded.Add;

        var status = await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None);
        var id = status.WorkspaceId;
        var oldWorkspace = manager.GetCurrentSolution(id).Workspace;
        Assert.IsTrue(oldWorkspace.CurrentSolution.Projects.Any(), "Precondition: the loaded workspace is populated.");
        // The reload must clear staleness only on success; mark stale so the assertion below can see it survive.
        watcher.MarkStale(id, StaleReasons.ExternalEdit);

        previews.ThrowOnInvalidate = true;
        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.ReloadAsync(id, CancellationToken.None));
        StringAssert.Contains(thrown.Message, ThrowingInvalidationPreviewStore.FailureMessage);

        // The swap committed: the session serves the NEW workspace and it is not disposed.
        var live = manager.GetCurrentSolution(id);
        Assert.AreNotSame(oldWorkspace, live.Workspace, "Session must point at the new workspace.");
        Assert.IsTrue(live.Projects.Any(), "The live workspace must not have been disposed by the failure path.");
        // The retired workspace was disposed (a disposed MSBuildWorkspace drops its solution).
        Assert.IsFalse(oldWorkspace.CurrentSolution.Projects.Any(), "The retired workspace must be disposed.");
        // Pinned decision: the committed swap still announces the reload so event-driven caches drop the old solution.
        CollectionAssert.AreEqual(new[] { id }, reloaded);
        // Pinned decision: the clear is skipped on failure, so the workspace stays stale and the next gated call reloads.
        Assert.IsTrue(watcher.IsStale(id), "A failed reload must not clear the stale flag.");

        previews.ThrowOnInvalidate = false;
        var recovered = await manager.ReloadAsync(id, CancellationToken.None);
        Assert.IsTrue(recovered.IsLoaded);
        Assert.IsFalse(watcher.IsStale(id));
        Assert.IsTrue(manager.GetCurrentSolution(id).Projects.Any());
        CollectionAssert.AreEqual(new[] { id, id }, reloaded);
    }

    /// <summary>
    /// reload-clearstale-swallows-midreload-watcher-event: the watcher flips ExternalEdit while the
    /// reload's load is reading disk. The load may have read the file before the edit, so the
    /// post-load clear must NOT wipe the mark.
    /// </summary>
    [TestMethod]
    public async Task ReloadAsync_ExternalEditDuringLoad_StaysStaleUntilNextReload()
    {
        using var watcher = new ScriptedWatcher();
        var loader = new MidLoadHookLoader();
        using var manager = CreateManager(watcher, cap: 1, loader: loader);
        var id = (await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None)).WorkspaceId;

        loader.OnLoaded = () => watcher.MarkStale(id, StaleReasons.ExternalEdit);
        var status = await manager.ReloadAsync(id, CancellationToken.None);

        Assert.AreEqual(1, loader.HookRuns, "The mid-load mark must have fired inside the reload's load.");
        Assert.IsTrue(watcher.IsStale(id), "An ExternalEdit observed during the load must survive the post-load clear.");
        Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(id));
        Assert.IsTrue(status.IsStale, "workspace_status must report the surviving staleness.");
        Assert.AreEqual(StaleReasons.ExternalEdit, status.StaleReason);

        // Convergence: nothing re-marks, so the very next reload settles the workspace (no loop).
        loader.OnLoaded = null;
        var settled = await manager.ReloadAsync(id, CancellationToken.None);
        Assert.IsFalse(watcher.IsStale(id));
        Assert.IsFalse(settled.IsStale);
        Assert.IsNull(watcher.GetStaleReason(id));
    }

    /// <summary>
    /// The write the reload was invoked to absorb finished BEFORE the load started, but the OS delivers
    /// a second event for it (truncate + write, or the echo of the server's own apply) while the load
    /// runs. That event carries the older write time, so the load already covers it and the reload
    /// must leave the workspace fresh (the documented workspace_reload recovery path).
    /// </summary>
    [TestMethod]
    public async Task ReloadAsync_DuplicateEventForPreLoadWriteDuringLoad_IsCleared()
    {
        using var watcher = new ScriptedWatcher();
        var loader = new MidLoadHookLoader();
        using var manager = CreateManager(watcher, cap: 1, loader: loader);
        var id = (await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None)).WorkspaceId;
        var changed = CreateOutOfRootFile(DateTime.UtcNow.AddSeconds(-30));
        try
        {
            watcher.RecordFileChange(id, changed, contentEvent: true);
            Assert.IsTrue(watcher.IsStale(id), "Precondition: the first event made the workspace stale.");

            loader.OnLoaded = () => watcher.RecordFileChange(id, changed, contentEvent: true);
            var status = await manager.ReloadAsync(id, CancellationToken.None);

            Assert.AreEqual(1, loader.HookRuns);
            Assert.IsFalse(watcher.IsStale(id), "A duplicate event for a write that preceded the load must not keep the workspace stale.");
            Assert.IsFalse(status.IsStale);
            Assert.IsNull(watcher.GetStaleReason(id));
        }
        finally
        {
            File.Delete(changed);
        }
    }

    /// <summary>A write made after the load began (write time at or after the captured start) survives.</summary>
    [TestMethod]
    public async Task ReloadAsync_FileWrittenDuringLoad_StaysStale()
    {
        using var watcher = new ScriptedWatcher();
        var loader = new MidLoadHookLoader();
        using var manager = CreateManager(watcher, cap: 1, loader: loader);
        var id = (await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None)).WorkspaceId;
        var changed = CreateOutOfRootFile(DateTime.UtcNow.AddSeconds(-30));
        try
        {
            loader.OnLoaded = () =>
            {
                File.SetLastWriteTimeUtc(changed, DateTime.UtcNow);
                watcher.RecordFileChange(id, changed, contentEvent: true);
            };
            var status = await manager.ReloadAsync(id, CancellationToken.None);

            Assert.IsTrue(watcher.IsStale(id), "A write made while the load was reading disk must survive the clear.");
            Assert.IsTrue(status.IsStale);
            Assert.AreEqual(StaleReasons.ExternalEdit, status.StaleReason);
        }
        finally
        {
            File.Delete(changed);
        }
    }

    private static string CreateOutOfRootFile(DateTime lastWriteUtc)
    {
        var path = Path.Combine(Path.GetTempPath(), $"rmcp-reload-{Guid.NewGuid():N}.cs");
        File.WriteAllText(path, "// probe");
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }

    /// <summary>
    /// A mid-load mark attributed to the server's own write (Apply / Restore) is covered by the load
    /// (the bytes were on disk before it started), so the post-load clear still wipes it.
    /// </summary>
    [TestMethod]
    [DataRow(StaleReasons.Apply)]
    [DataRow(StaleReasons.Restore)]
    public async Task ReloadAsync_ServerAttributedMarkDuringLoad_IsCleared(string reason)
    {
        using var watcher = new ScriptedWatcher();
        var loader = new MidLoadHookLoader();
        using var manager = CreateManager(watcher, cap: 1, loader: loader);
        var id = (await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None)).WorkspaceId;

        loader.OnLoaded = () => watcher.MarkStale(id, reason);
        var status = await manager.ReloadAsync(id, CancellationToken.None);

        Assert.AreEqual(1, loader.HookRuns);
        Assert.IsFalse(watcher.IsStale(id), "A server-attributed mark must not outlive the reload that covers it.");
        Assert.IsFalse(status.IsStale);
        Assert.IsNull(watcher.GetStaleReason(id));
    }

    /// <summary>
    /// The load-start instant is captured BEFORE the load: an ExternalEdit that was already pending when
    /// the reload began is covered by that reload and is cleared (otherwise every explicit reload of an
    /// externally-edited workspace would stay stale forever).
    /// </summary>
    [TestMethod]
    public async Task ReloadAsync_ExternalEditBeforeReload_IsClearedByTheReload()
    {
        using var watcher = new ScriptedWatcher();
        var loader = new MidLoadHookLoader();
        using var manager = CreateManager(watcher, cap: 1, loader: loader);
        var id = (await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None)).WorkspaceId;
        watcher.MarkStale(id, StaleReasons.ExternalEdit);
        Assert.IsTrue(watcher.IsStale(id), "Precondition: stale before the reload starts.");

        var status = await manager.ReloadAsync(id, CancellationToken.None);

        Assert.IsFalse(watcher.IsStale(id));
        Assert.IsFalse(status.IsStale);
        Assert.IsNull(watcher.GetStaleReason(id));
    }

    /// <summary>Real load, then runs a test-supplied hook while the reload is still inside the loader.</summary>
    private sealed class MidLoadHookLoader : WorkspaceSessionLoader
    {
        private int _hookRuns;

        public Action? OnLoaded { get; set; }
        public int HookRuns => Volatile.Read(ref _hookRuns);

        public override async Task<(MSBuildWorkspace Workspace, AnalyzerReferenceIsolation.AnalyzerShadowLoaderLease Lease)> CreateAndOpenAsync(
            string workspaceId, string path, IDictionary<string, string>? globalProperties,
            WorkspaceDiagnosticsSink diagnostics, ILogger logger, CancellationToken ct)
        {
            var loaded = await base.CreateAndOpenAsync(workspaceId, path, globalProperties, diagnostics, logger, ct).ConfigureAwait(false);
            var hook = OnLoaded;
            if (hook is not null)
            {
                Interlocked.Increment(ref _hookRuns);
                hook();
            }

            return loaded;
        }
    }

    /// <summary>Delegates to a real store; throws from InvalidateOnVersionBump on demand.</summary>
    private sealed class ThrowingInvalidationPreviewStore(IPreviewStore inner) : IPreviewStore
    {
        public const string FailureMessage = "Simulated preview invalidation failure";

        public bool ThrowOnInvalidate { get; set; }

        public void InvalidateOnVersionBump(string workspaceId, int newWorkspaceVersion)
        {
            if (ThrowOnInvalidate) throw new InvalidOperationException(FailureMessage);
            inner.InvalidateOnVersionBump(workspaceId, newWorkspaceVersion);
        }

        public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description) =>
            inner.Store(workspaceId, modifiedSolution, workspaceVersion, description);

        public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description, bool diffTruncated) =>
            inner.Store(workspaceId, modifiedSolution, workspaceVersion, description, diffTruncated);

        public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description, bool diffTruncated, PreviewKind kind) =>
            inner.Store(workspaceId, modifiedSolution, workspaceVersion, description, diffTruncated, kind);

        public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description, IReadOnlyList<FileChangeDto> changes) =>
            inner.Store(workspaceId, modifiedSolution, workspaceVersion, description, changes);

        public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description, IReadOnlyList<FileChangeDto> changes, PreviewKind kind) =>
            inner.Store(workspaceId, modifiedSolution, workspaceVersion, description, changes, kind);

        public (string WorkspaceId, Solution OriginalSolution, Solution ModifiedSolution, int WorkspaceVersion, string Description, bool DiffTruncated)? Retrieve(string token) => inner.Retrieve(token);
        public void Invalidate(string token) => inner.Invalidate(token);
        public void InvalidateAll(string? workspaceId = null) => inner.InvalidateAll(workspaceId);
        public string? PeekWorkspaceId(string token) => inner.PeekWorkspaceId(token);
        public IReadOnlyList<string>? PeekChangedPaths(string token) => inner.PeekChangedPaths(token);
        public PreviewKind PeekKind(string token) => inner.PeekKind(token);
    }

    /// <summary>
    /// Real loads gated per call so two concurrent loads can be ordered. The second call's lease throws
    /// on Dispose (null loader element: NullReferenceException is deterministic; the real loader type is sealed).
    /// </summary>
    private sealed class GatedLoader(Func<int, bool, CancellationToken, Task>? hold = null) : WorkspaceSessionLoader
    {
        private int _calls = -1;

        public TaskCompletionSource[] Entered { get; } = [NewGate(), NewGate()];
        public TaskCompletionSource[] Release { get; } = [NewGate(), NewGate()];

        private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<(MSBuildWorkspace Workspace, AnalyzerReferenceIsolation.AnalyzerShadowLoaderLease Lease)> CreateAndOpenAsync(
            string workspaceId,
            string path,
            IDictionary<string, string>? globalProperties,
            WorkspaceDiagnosticsSink diagnostics,
            ILogger logger,
            CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call > 1)
                return await base.CreateAndOpenAsync(workspaceId, path, globalProperties, diagnostics, logger, ct).ConfigureAwait(false);

            if (hold is not null) await hold(call, true, ct).ConfigureAwait(false);
            Entered[call].SetResult();
            await Release[call].Task.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (hold is not null) await hold(call, false, ct).ConfigureAwait(false);
            var (workspace, lease) = await base.CreateAndOpenAsync(
                workspaceId, path, globalProperties, diagnostics, logger, ct).ConfigureAwait(false);
            if (call == 0) return (workspace, lease);

            lease.Dispose();
            return (workspace, new AnalyzerReferenceIsolation.AnalyzerShadowLoaderLease(
                null, null, new AnalyzerReferenceIsolation.ShadowCopyAnalyzerAssemblyLoader[] { null! }, 0, null));
        }
    }

    /// <summary>Delegates to a real watcher; throws on demand from Watch / IsStale / Unwatch.</summary>
    private sealed class ScriptedWatcher : IFileWatcherService
    {
        public const string WatchFailureMessage = "Simulated watcher registration failure";

        private readonly FileWatcherService _inner = new(NullLogger<FileWatcherService>.Instance);

        public int ThrowOnWatchCalls { get; set; }
        public int ThrowOnIsStaleCalls { get; set; }
        public bool ThrowOnUnwatch { get; set; }
        public bool PauseWatch { get; set; }
        public bool PauseUnwatch { get; set; }
        public bool SignalWatchEntry { get; init; } = true;
        public TaskCompletionSource WatchReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource UnwatchReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseUnwatch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WatchEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseWatch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> WatchedIds { get; } = [];
        public List<string> UnwatchedIds { get; } = [];

        public void Watch(string workspaceId, string workspacePath)
        {
            WatchedIds.Add(workspaceId);
            if (PauseWatch)
            {
                PauseWatch = false;
                WatchReached.SetResult();
                if (SignalWatchEntry) WatchEntered.SetResult();
                ReleaseWatch.Task.GetAwaiter().GetResult();
            }
            if (ThrowOnWatchCalls > 0)
            {
                ThrowOnWatchCalls--;
                throw new InvalidOperationException(WatchFailureMessage);
            }
            _inner.Watch(workspaceId, workspacePath);
        }

        public void Unwatch(string workspaceId)
        {
            UnwatchedIds.Add(workspaceId);
            if (PauseUnwatch)
            {
                PauseUnwatch = false;
                UnwatchReached.SetResult();
                ReleaseUnwatch.Task.GetAwaiter().GetResult();
            }
            if (ThrowOnUnwatch) throw new InvalidOperationException("Simulated unwatch failure");
            _inner.Unwatch(workspaceId);
        }

        public bool IsStale(string workspaceId)
        {
            if (ThrowOnIsStaleCalls > 0)
            {
                ThrowOnIsStaleCalls--;
                throw new InvalidOperationException("Simulated IsStale failure");
            }
            return _inner.IsStale(workspaceId);
        }

        public Task WaitForStaleAsync(string workspaceId, CancellationToken ct) => _inner.WaitForStaleAsync(workspaceId, ct);
        public string? GetStaleReason(string workspaceId) => _inner.GetStaleReason(workspaceId);
        public void MarkStale(string workspaceId, string reason) => _inner.MarkStale(workspaceId, reason);
        public bool ClearStaleIfNoExternalEditSince(string workspaceId, DateTime sinceUtc) =>
            _inner.ClearStaleIfNoExternalEditSince(workspaceId, sinceUtc);
        public void RecordFileChange(string workspaceId, string path, bool contentEvent) =>
            _inner.RecordFileChange(workspaceId, path, contentEvent);
        public void Dispose() => _inner.Dispose();
    }
}
