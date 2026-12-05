using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Covers <c>dr-9-10-initial-does-not-wait-for-concurrent-to-finaliz</c> (P4): when a
/// concurrent out-of-process <c>dotnet restore</c> is mutating
/// <c>obj/project.assets.json</c> during <see cref="WorkspaceManager.LoadAsync"/>, the
/// loader must wait (bounded by <see cref="WorkspaceManagerOptions.RestoreRaceWaitMs"/>)
/// for the mtime to stabilise before handing the <c>MSBuildWorkspace</c> snapshot to
/// callers. Eliminates the CS1705 drift pattern from the 2026-04-15 samplesolution
/// experimental-promotion audit.
///
/// Each test constructs its own <see cref="WorkspaceManager"/> against an isolated
/// sample-solution copy so toggling <c>RestoreRaceWaitMs</c> cannot bleed into other
/// test classes.
/// </summary>
// [DoNotParallelize] retained: LoadAsync_NoRestoreArtifacts_DoesNotDelayLoad and
// LoadAsync_WaitDisabled_DoesNotWaitEvenWithInFlightWriter assert a 10000 ms wall-clock ceiling on
// MSBuildWorkspace solution load, which shares the test process's CPU and MSBuild evaluation with
// every concurrently running class. With the opt-out removed, a concurrent run beside other
// workspace-loading classes failed the ceiling (Elapsed: 12244 ms) on a scrubbed, artefact-free copy.
// ReloadAsync_WithAutoRestore_ClearsRestoreRequiredAfterPackageVersionEdit also spawns a child
// `dotnet restore`.
[DoNotParallelize]
[TestClass]
public sealed class WorkspaceLoadRestoreRaceTests : SharedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    /// <summary>
    /// Baseline: when no in-flight restore exists (no <c>obj/</c> artefacts) the wait path
    /// must be a no-op. Without this invariant every single <c>workspace_load</c> on a
    /// pristine checkout would eat the full configured cap.
    /// </summary>
    /// <remarks>
    /// Timing threshold design: MSBuild's <c>OpenSolutionAsync</c> on the sample solution
    /// typically costs 1.5–3s wall time (JIT, NuGet cache warmup, target-framework probing).
    /// To detect "the wait cap fired despite no artefacts" without being flaky on a cold
    /// host, we use a deliberately large cap (<c>30000 ms</c>) and assert the load finishes
    /// in substantially less — a regression that forgets the artefacts-empty short-circuit
    /// would block for the full 30s rather than the ~2s a real no-op takes.
    /// </remarks>
    [TestMethod]
    public async Task LoadAsync_NoRestoreArtifacts_DoesNotDelayLoad()
    {
        var copiedSolutionPath = CreateSampleSolutionCopy();
        var copiedRoot = Path.GetDirectoryName(copiedSolutionPath)!;
        try
        {
            using var manager = CreateIsolatedManager(restoreRaceWaitMs: 30000);

            // Scrub any obj/ directories that other test classes may have seeded into the
            // source samples tree before the copy ran. Without this, running the race tests
            // after an integration-style test that triggered a restore would include stale
            // project.assets.json files in the copy, causing the probe to enter its stable-
            // window wait (~250ms) and defeating the "no artefacts = no wait" invariant.
            ScrubObjDirectories(copiedRoot);
            Assert.IsFalse(
                Directory.EnumerateFiles(copiedRoot, "project.assets.json", SearchOption.AllDirectories).Any(),
                "Precondition: scrubbed sample solution must not contain restore artefacts.");

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var status = await manager.LoadAsync(copiedSolutionPath, CancellationToken.None);
            stopwatch.Stop();

            Assert.IsTrue(status.IsLoaded);
            // The 30s cap must be entirely bypassed. 10s is a conservative ceiling that
            // catches a "wait fires despite empty artefact set" regression (which would
            // block for the full 30000 ms) while tolerating cold-MSBuild wall-time noise.
            Assert.IsTrue(
                stopwatch.ElapsedMilliseconds < 10000,
                $"LoadAsync with no restore artefacts should not invoke the wait path (cap 30000 ms). Elapsed: {stopwatch.ElapsedMilliseconds} ms.");
        }
        finally
        {
            DeleteDirectoryIfExists(copiedRoot);
        }
    }

    /// <summary>
    /// Positive path: if <c>project.assets.json</c> is being rewritten when we start the
    /// load, the wait must persist until the writer stops touching the file and the 250ms
    /// stability window elapses. Proves the mtime probe is actually observed.
    /// </summary>
    /// <remarks>
    /// Behavioural invariant (not a timing check): the writer task declares the instant it
    /// stops touching the file; the load must have stabilised against that timestamp before
    /// returning. This removes reliance on wall-time jitter in MSBuild's <c>OpenSolutionAsync</c>,
    /// which varies by 2× between cold / warm CI runs.
    /// </remarks>
    [TestMethod]
    public async Task LoadAsync_InFlightRestore_WaitsForMtimeToStabilize()
    {
        var copiedSolutionPath = CreateSampleSolutionCopy();
        var copiedRoot = Path.GetDirectoryName(copiedSolutionPath)!;
        try
        {
            using var manager = CreateIsolatedManager(restoreRaceWaitMs: 5000);

            // Start from a clean slate — unrelated obj/ artefacts copied over from the
            // shared samples tree would also enter the wait window and blur the measurement
            // of the single asset file we're about to touch.
            ScrubObjDirectories(copiedRoot);

            // Simulate the on-disk state of an in-flight restore: create an obj/ directory
            // with a project.assets.json under one of the copied projects. The background
            // writer below keeps touching the mtime for ~800 ms, reproducing the fsnotify
            // signal that MSBuildWorkspace would otherwise latch onto.
            var writerProjectDir = Path.Combine(copiedRoot, "SampleLib");
            Assert.IsTrue(Directory.Exists(writerProjectDir), "Precondition: SampleLib project directory must exist in the copy.");
            var objDir = Path.Combine(writerProjectDir, "obj");
            Directory.CreateDirectory(objDir);
            var assetsPath = Path.Combine(objDir, "project.assets.json");
            await File.WriteAllTextAsync(assetsPath, "{\"version\":3,\"targets\":{}}", CancellationToken.None);

            var (status, loadCompletedUtc, loadDuration, writerLastTouchUtc) =
                await RunWithAssetWriterAsync(manager, copiedSolutionPath, assetsPath, TimeSpan.FromMilliseconds(800), probe: null);

            Assert.IsTrue(status.IsLoaded);

            // Behavioural invariant: the load must have completed AFTER the writer's last
            // mtime touch plus the stability window. If the wait short-circuited we'd see
            // loadCompletedUtc inside the writer's active window.
            Assert.AreNotEqual(DateTime.MinValue, writerLastTouchUtc,
                "Precondition: the writer must have successfully touched the mtime at least once.");
            var gapFromLastTouchMs = (loadCompletedUtc - writerLastTouchUtc).TotalMilliseconds;
            Assert.IsTrue(
                gapFromLastTouchMs >= 100,
                $"LoadAsync must return only AFTER the writer stops touching the mtime (stability window ~250 ms, allow 100 ms floor for scheduler jitter). Gap: {gapFromLastTouchMs} ms.");

            // Sanity: the load wasn't suspiciously fast. A load that returns before the
            // writer even starts would indicate the mtime probe never ran.
            var loadDurationMs = loadDuration.TotalMilliseconds;
            Assert.IsTrue(
                loadDurationMs >= 500,
                $"LoadAsync should have waited at least through part of the writer's 800 ms activity window. Duration: {loadDurationMs} ms.");

            // Upper bound — cap (5000 ms) plus MSBuild load time. 30s catches the
            // pathological "wait never returned" case without being flaky on cold MSBuild.
            Assert.IsTrue(
                loadDurationMs < 30000,
                $"LoadAsync should finish within a reasonable bound of the cap. Duration: {loadDurationMs} ms.");
        }
        finally
        {
            DeleteDirectoryIfExists(copiedRoot);
        }
    }

    /// <summary>
    /// Kill-switch path: setting <c>RestoreRaceWaitMs = 0</c> must restore the legacy
    /// pre-fix behaviour (no wait, no mtime probing). Confirms operators have a runtime
    /// opt-out via <c>ROSLYNMCP_RESTORE_RACE_WAIT_MS=0</c>.
    /// </summary>
    /// <remarks>
    /// Writer runs for 20 seconds so the test can reliably observe "wait did NOT fire"
    /// without timing noise — a regression that ignores the disable flag would block for
    /// 20s (well above the 10s ceiling), while an honest disabled path completes in
    /// roughly the MSBuild load cost (~2–3s).
    /// </remarks>
    [TestMethod]
    public async Task LoadAsync_WaitDisabled_DoesNotWaitEvenWithInFlightWriter()
    {
        var copiedSolutionPath = CreateSampleSolutionCopy();
        var copiedRoot = Path.GetDirectoryName(copiedSolutionPath)!;
        try
        {
            using var manager = CreateIsolatedManager(restoreRaceWaitMs: 0);

            ScrubObjDirectories(copiedRoot);

            var writerProjectDir = Path.Combine(copiedRoot, "SampleLib");
            var objDir = Path.Combine(writerProjectDir, "obj");
            Directory.CreateDirectory(objDir);
            var assetsPath = Path.Combine(objDir, "project.assets.json");
            await File.WriteAllTextAsync(assetsPath, "{\"version\":3,\"targets\":{}}", CancellationToken.None);

            var (status, _, loadDuration, _) =
                await RunWithAssetWriterAsync(manager, copiedSolutionPath, assetsPath, TimeSpan.FromSeconds(20), probe: null);

            Assert.IsTrue(status.IsLoaded);
            // With the wait disabled, load cost should be dominated by MSBuild itself.
            // The writer runs for 20s, so an honest disabled path completes well under
            // 10s; a regression that ignores the flag would sit inside the wait loop
            // until the writer stops (~20s).
            Assert.IsTrue(
                loadDuration.TotalMilliseconds < 10000,
                $"With RestoreRaceWaitMs=0, LoadAsync must not block on the writer. Elapsed: {loadDuration.TotalMilliseconds} ms.");
        }
        finally
        {
            DeleteDirectoryIfExists(copiedRoot);
        }
    }

    [TestMethod]
    [DataRow(5000)]
    [DataRow(0)]
    public async Task LoadFailure_SettlesAssetWriterBeforeDirectoryCleanup(int restoreRaceWaitMs)
    {
        var copiedSolutionPath = CreateSampleSolutionCopy();
        var copiedRoot = Path.GetDirectoryName(copiedSolutionPath)!;
        try
        {
            ScrubObjDirectories(copiedRoot);
            var objDir = Path.Combine(copiedRoot, "SampleLib", "obj");
            Directory.CreateDirectory(objDir);
            var assetsPath = Path.Combine(objDir, "project.assets.json");
            await File.WriteAllTextAsync(assetsPath, "{\"version\":3,\"targets\":{}}");
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var touched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failure = new InvalidOperationException("Fence the real manager load after the fixture writer starts.");
            var loader = new FailingAssetProbeLoader(touched.Task, failure, guard.Token);
            await using var manager = CreateIsolatedManager(restoreRaceWaitMs, loader);
            Task? writer = null;
            var probe = new AssetWriterProbe(
                task => writer = task,
                async ct =>
                {
                    touched.SetResult();
                    await release.Task.WaitAsync(ct);
                    Assert.IsTrue(File.Exists(assetsPath), "The writer resumed after its fixture was deleted.");
                });
            await FixtureCleanupScope.RunAsync(
                async () =>
                {
                    var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                        RunWithAssetWriterAsync(manager, copiedSolutionPath, assetsPath,
                            restoreRaceWaitMs == 0 ? TimeSpan.FromSeconds(20) : TimeSpan.FromMilliseconds(800), probe));
                    Assert.AreSame(failure, thrown);
                    Assert.IsTrue(touched.Task.IsCompleted, "The writer must have performed an actual touch before load failure.");
                    Assert.IsTrue(writer!.IsCompleted, "The asset writer survived load failure at fixture cleanup.");
                    Assert.IsTrue(Directory.Exists(copiedRoot));
                },
                CleanupFailureCollector.FromAction(() => release.TrySetResult()),
                async () =>
                {
                    if (writer is not null) await JoinAssetWriterAsync(writer);
                });
        }
        finally
        {
            DeleteDirectoryIfExists(copiedRoot);
        }
    }

    private static async Task<(WorkspaceStatusDto Status, DateTime LoadCompletedUtc, TimeSpan LoadDuration, DateTime LastTouchUtc)>
        RunWithAssetWriterAsync(
            WorkspaceManager manager,
            string copiedSolutionPath,
            string assetsPath,
            TimeSpan writerStop,
            AssetWriterProbe? probe)
    {
        using var writerCts = new CancellationTokenSource();
        var writerLastTouchUtc = DateTime.MinValue;
        Task? writerTask = null;
        WorkspaceStatusDto? status = null;
        DateTime loadCompletedUtc = default;
        TimeSpan loadDuration = default;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                writerTask = Task.Run(WriteAssetsAsync, writerCts.Token);
                probe?.Observe(writerTask);
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                status = await manager.LoadAsync(copiedSolutionPath, CancellationToken.None);
                loadCompletedUtc = DateTime.UtcNow;
                loadDuration = stopwatch.Elapsed;
            },
            async () => await writerCts.CancelAsync(),
            async () =>
            {
                if (writerTask is not null) await JoinAssetWriterAsync(writerTask);
            });
        return (status!, loadCompletedUtc, loadDuration, writerLastTouchUtc);

        async Task WriteAssetsAsync()
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (!writerCts.IsCancellationRequested && elapsed.Elapsed < writerStop)
            {
                try
                {
                    var now = DateTime.UtcNow;
                    File.SetLastWriteTimeUtc(assetsPath, now);
                    writerLastTouchUtc = now;
                }
                catch (IOException)
                {
                    // A transient sharing violation while the workspace samples mtime is expected.
                }

                if (writerLastTouchUtc != DateTime.MinValue && probe is not null)
                {
                    await probe.HoldAfterTouch(writerCts.Token);
                    return;
                }
                await Task.Delay(40, CancellationToken.None);
            }
        }
    }

    private static async ValueTask JoinAssetWriterAsync(Task writer)
    {
        try { await writer; }
        catch (OperationCanceledException) when (writer.IsCanceled) { }
    }

    private sealed record AssetWriterProbe(Action<Task> Observe, Func<CancellationToken, Task> HoldAfterTouch);

    private sealed class FailingAssetProbeLoader(Task touched, Exception failure, CancellationToken guard) : WorkspaceSessionLoader
    {
        public override async Task<(MSBuildWorkspace Workspace, AnalyzerReferenceIsolation.AnalyzerShadowLoaderLease Lease)> CreateAndOpenAsync(
            string workspaceId,
            string path,
            IDictionary<string, string>? globalProperties,
            WorkspaceDiagnosticsSink diagnostics,
            ILogger logger,
            CancellationToken ct)
        {
            await touched.WaitAsync(guard);
            throw failure;
        }
    }

    [TestMethod]
    // The package-version edit forces a real restore of a version that may not be in the
    // local NuGet cache, so this test can hit nuget.org — excluded on the PR CI path like
    // the other live-network tests (see CI_POLICY.md § Test Category Lanes).
    [TestCategory("Network")]
    public async Task ReloadAsync_WithAutoRestore_ClearsRestoreRequiredAfterPackageVersionEdit()
    {
        var copiedSolutionPath = CreateSampleSolutionCopy();
        var copiedRoot = Path.GetDirectoryName(copiedSolutionPath)!;
        var commandRunner = new DotnetCommandRunner();

        try
        {
            using var manager = CreateIsolatedManager(restoreRaceWaitMs: 0);

            await RunRestoreAsync(commandRunner, copiedSolutionPath, CancellationToken.None);

            var status = await manager.LoadAsync(copiedSolutionPath, CancellationToken.None);
            Assert.IsFalse(status.RestoreRequired, "Freshly restored workspace should not report restore drift.");

            var packagesPropsPath = Path.Combine(copiedRoot, "Directory.Packages.props");
            var originalVersion = ReadCentralPackageVersionFromProps(
                packagesPropsPath,
                "Microsoft.NET.Test.Sdk");
            Assert.IsFalse(
                string.IsNullOrWhiteSpace(originalVersion),
                "Copied Directory.Packages.props must define Microsoft.NET.Test.Sdk.");
            var updatedVersion = SelectAlternateTestSdkVersion(originalVersion!);
            SetCentralPackageVersion(
                packagesPropsPath,
                "Microsoft.NET.Test.Sdk",
                updatedVersion);

            status = await manager.ReloadAsync(status.WorkspaceId, CancellationToken.None);
            Assert.IsTrue(status.RestoreRequired, "Reload must signal restoreRequired after a package-version edit without restore.");

            var summary = WorkspaceStatusSummaryDto.From(status);
            Assert.IsTrue(summary.RestoreRequired, "Summary projection must preserve restoreRequired.");
            StringAssert.Contains(summary.RestoreHint ?? string.Empty, "dotnet restore",
                "Summary hint should point callers at restore when package inputs drift.");

            using var executor = new GatedCommandExecutor(
                manager, commandRunner, NullLogger<GatedCommandExecutor>.Instance);
            status = (await WorkspaceTools.RestoreAndReloadIfRequiredAsync(
                executor,
                ValidationOptions,
                manager,
                status,
                autoRestore: true,
                NullLogger.Instance,
                CancellationToken.None)).Status;

            Assert.IsFalse(status.RestoreRequired, "Auto-restore should clear restoreRequired after rerunning restore and reload.");
            Assert.AreEqual(
                updatedVersion,
                ReadCentralPackageVersion(
                    Path.Combine(copiedRoot, "SampleLib.Tests", "obj", "project.assets.json"),
                    "Microsoft.NET.Test.Sdk"),
                "dotnet restore should refresh project.assets.json to the edited central package version.");
        }
        finally
        {
            DeleteDirectoryIfExists(copiedRoot);
        }
    }

    /// <summary>
    /// Regression for <c>workspace-restore-safe-execution</c>: auto-restore must queue behind an
    /// in-flight build-style command on the same workspace instead of running <c>dotnet restore</c>
    /// concurrently (both write <c>obj/</c>). Fake runner, real <see cref="GatedCommandExecutor"/>.
    /// </summary>
    [TestMethod]
    public async Task RestoreAndReload_WhileWorkspaceCommandGateHeld_WaitsForGateThenRestores()
    {
        var copiedSolutionPath = CreateSampleSolutionCopy();
        var copiedRoot = Path.GetDirectoryName(copiedSolutionPath)!;
        try
        {
            using var manager = CreateIsolatedManager(restoreRaceWaitMs: 0);
            var status = await manager.LoadAsync(copiedSolutionPath, CancellationToken.None);
            var runner = new GateProbeCommandRunner();
            using var executor = new GatedCommandExecutor(
                manager, runner, NullLogger<GatedCommandExecutor>.Instance);

            await RunRestoreRaceAsync(
                copiedSolutionPath, manager, status, runner, executor, (task, timeout) => task.WaitAsync(timeout));
        }
        finally
        {
            DeleteDirectoryIfExists(copiedRoot);
        }
    }

    [TestMethod]
    public async Task RestoreWaitTimeout_SettlesBeforeDirectoryCleanup()
    {
        var copiedSolutionPath = CreateSampleSolutionCopy();
        var copiedRoot = Path.GetDirectoryName(copiedSolutionPath)!;
        try
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var manager = CreateIsolatedManager(restoreRaceWaitMs: 0);
            var status = await manager.LoadAsync(copiedSolutionPath, guard.Token);
            var runner = new GateProbeCommandRunner(holdRestore: true);
            await using var executor = new GatedCommandExecutor(
                manager, runner, NullLogger<GatedCommandExecutor>.Instance);
            var clock = new FakeTimeProvider();
            Task? actualRestore = null;
            try
            {
                await Assert.ThrowsExactlyAsync<TimeoutException>(() => RunRestoreRaceAsync(
                    copiedSolutionPath, manager, status, runner, executor,
                    async (task, timeout) =>
                    {
                        if (task == runner.BuildStarted.Task)
                        {
                            await task.WaitAsync(timeout);
                            return;
                        }

                        actualRestore = task;
                        var wait = task.WaitAsync(timeout, clock);
                        await runner.RestoreEntered.Task.WaitAsync(guard.Token);
                        Assert.IsFalse(wait.IsCompleted);
                        clock.Advance(timeout);
                        await wait;
                    }));

                Assert.IsTrue(actualRestore!.IsCompleted, "Restore survived its test watchdog at the fixture cleanup boundary.");
                Assert.IsTrue(runner.RestoreCancelled.Task.IsCompleted, "The watchdog did not cancel the actual restore runner.");
                Assert.IsTrue(runner.RestoreExited.Task.IsCompleted, "The tool returned before the held restore runner exited.");
                Assert.IsTrue(Directory.Exists(copiedRoot), "The copied fixture must outlive the real restore.");
            }
            finally
            {
                runner.ReleaseBuild.TrySetResult();
                runner.ReleaseRestore.TrySetResult();
                if (actualRestore is not null)
                {
                    try { await actualRestore; }
                    catch (OperationCanceledException) when (actualRestore.IsCanceled) { }
                }
            }
        }
        finally
        {
            DeleteDirectoryIfExists(copiedRoot);
        }
    }

    private static async Task RunRestoreRaceAsync(
        string copiedSolutionPath,
        WorkspaceManager manager,
        WorkspaceStatusDto status,
        GateProbeCommandRunner runner,
        GatedCommandExecutor executor,
        Func<Task, TimeSpan, Task> wait,
        Action<Task>? observeHolder = null)
    {
        await RunWithOwnedBuildAsync(copiedSolutionPath, status, runner, executor, wait, observeHolder,
            async (holder, owner, observeRestore) =>
            {
                var restore = WorkspaceTools.RestoreAndReloadIfRequiredAsync(
                    executor, ValidationOptions, manager, status with { RestoreRequired = true },
                    autoRestore: true, NullLogger.Instance, owner);
                observeRestore(restore);

                await Task.Delay(300);
                Assert.IsFalse(runner.RestoreStarted, "restore must not start while the workspace command gate is held.");
                Assert.IsFalse(restore.IsCompleted, "restore must be queued behind the gated build.");

                runner.ReleaseBuild.SetResult();
                await holder;
                await wait(restore, TimeSpan.FromSeconds(60));

                Assert.IsTrue(runner.RestoreStarted, "restore must run once the gate is released.");
                Assert.IsFalse(runner.RestoreOverlappedBuild, "restore must never overlap the build.");
            });
    }

    [TestMethod]
    public async Task RestoreAndReload_GateHeldPastTimeout_ThrowsTimeoutExceptionAndNeverRestores()
    {
        var copiedSolutionPath = CreateSampleSolutionCopy();
        var copiedRoot = Path.GetDirectoryName(copiedSolutionPath)!;
        try
        {
            using var manager = CreateIsolatedManager(restoreRaceWaitMs: 0);
            var status = await manager.LoadAsync(copiedSolutionPath, CancellationToken.None);
            var runner = new GateProbeCommandRunner();
            using var executor = new GatedCommandExecutor(
                manager, runner, NullLogger<GatedCommandExecutor>.Instance);

            await RunRestoreBudgetAsync(
                copiedSolutionPath, status, manager, runner, executor, (task, timeout) => task.WaitAsync(timeout));
        }
        finally
        {
            DeleteDirectoryIfExists(copiedRoot);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RestoreRaceBuildSetupTimeout_SettlesHolderBeforeDirectoryCleanup(bool expectsRestoreTimeout)
    {
        var copiedSolutionPath = CreateSampleSolutionCopy();
        var copiedRoot = Path.GetDirectoryName(copiedSolutionPath)!;
        try
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var manager = CreateIsolatedManager(restoreRaceWaitMs: 0);
            var status = await manager.LoadAsync(copiedSolutionPath, guard.Token);
            var runner = new GateProbeCommandRunner(signalBuildStarted: false);
            await using var executor = new GatedCommandExecutor(
                manager, runner, NullLogger<GatedCommandExecutor>.Instance);
            var clock = new FakeTimeProvider();
            Task? owner = null;
            try
            {
                await Assert.ThrowsExactlyAsync<TimeoutException>(() => expectsRestoreTimeout
                    ? RunRestoreBudgetAsync(copiedSolutionPath, status, manager, runner, executor, WaitAsync, Observe)
                    : RunRestoreRaceAsync(copiedSolutionPath, manager, status, runner, executor, WaitAsync, Observe));

                Assert.IsTrue(owner!.IsCompleted, "The build still owns the fixture after its setup watchdog.");
                Assert.IsTrue(Directory.Exists(copiedRoot));
                Assert.IsFalse(runner.RestoreStarted);
            }
            finally
            {
                runner.ReleaseBuild.TrySetResult();
                if (owner is not null)
                {
                    try { await owner; }
                    catch (OperationCanceledException) when (owner.IsCanceled) { }
                }
            }

            void Observe(Task task) => owner = task;

            async Task WaitAsync(Task signal, TimeSpan timeout)
            {
                var wait = signal.WaitAsync(timeout, clock);
                await runner.BuildEntered.Task.WaitAsync(guard.Token);
                Assert.IsFalse(wait.IsCompleted);
                clock.Advance(timeout);
                await wait;
            }
        }
        finally
        {
            DeleteDirectoryIfExists(copiedRoot);
        }
    }

    private static async Task RunRestoreBudgetAsync(
        string copiedSolutionPath,
        WorkspaceStatusDto status,
        WorkspaceManager manager,
        GateProbeCommandRunner runner,
        GatedCommandExecutor executor,
        Func<Task, TimeSpan, Task> waitForBuild,
        Action<Task>? observeHolder = null)
    {
        await RunWithOwnedBuildAsync(copiedSolutionPath, status, runner, executor, waitForBuild, observeHolder,
            async (_, owner, _) =>
            {
                var shortBudget = new ValidationServiceOptions { RestoreTimeout = TimeSpan.FromMilliseconds(200) };
                await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
                    WorkspaceTools.RestoreAndReloadIfRequiredAsync(
                        executor, shortBudget, manager, status with { RestoreRequired = true },
                        autoRestore: true, NullLogger.Instance, owner));
                Assert.IsFalse(runner.RestoreStarted, "queue wait must count against the restore budget; restore never starts.");
                runner.ReleaseBuild.SetResult();
            });
    }

    private static async Task RunWithOwnedBuildAsync(
        string copiedSolutionPath,
        WorkspaceStatusDto status,
        GateProbeCommandRunner runner,
        GatedCommandExecutor executor,
        Func<Task, TimeSpan, Task> waitForBuild,
        Action<Task>? observeHolder,
        Func<Task, CancellationToken, Action<Task>, Task> body)
    {
        using var owner = new CancellationTokenSource();
        Task? holder = null;
        Task? restore = null;
        Exception? primaryFailure = null;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                try
                {
                    holder = executor.ExecuteAsync(
                        status.WorkspaceId, copiedSolutionPath, ["build"], TimeSpan.FromMinutes(1), owner.Token);
                    observeHolder?.Invoke(holder);
                    await waitForBuild(runner.BuildStarted.Task, TimeSpan.FromSeconds(10));
                    await body(holder, owner.Token, task => restore = task);
                    await holder;
                }
                catch (Exception failure)
                {
                    primaryFailure = failure;
                    throw;
                }
            },
            async () => await owner.CancelAsync(),
            CleanupFailureCollector.FromAction(() => runner.ReleaseBuild.TrySetResult()),
            CleanupFailureCollector.FromAction(() => runner.ReleaseRestore.TrySetResult()),
            () => JoinAsync(holder),
            () => JoinAsync(restore));

        async ValueTask JoinAsync(Task? task)
        {
            if (task is null) return;
            try { await task; }
            catch (OperationCanceledException) when (task.IsCanceled && owner.IsCancellationRequested) { }
            catch (Exception failure) when (ReferenceEquals(failure, primaryFailure)) { }
        }
    }

    /// <summary>
    /// Fake runner: a "build" command blocks until released; a "restore" command records whether
    /// it started and whether the build was still in flight at that moment.
    /// </summary>
    private sealed class GateProbeCommandRunner(bool holdRestore = false, bool signalBuildStarted = true) : IDotnetCommandRunner
    {
        private volatile bool _buildInFlight;
        private volatile bool _restoreStarted;
        private volatile bool _restoreOverlappedBuild;

        public TaskCompletionSource BuildStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource BuildEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseBuild { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource RestoreEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseRestore { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource RestoreCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource RestoreExited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool RestoreStarted => _restoreStarted;

        public bool RestoreOverlappedBuild => _restoreOverlappedBuild;

        public async Task<CommandExecutionDto> RunAsync(
            string workingDirectory,
            string targetPath,
            IReadOnlyList<string> arguments,
            IReadOnlyList<EarlyKillPattern>? earlyKillPatterns,
            CancellationToken ct)
        {
            if (arguments[0] == "build")
            {
                _buildInFlight = true;
                BuildEntered.SetResult();
                if (signalBuildStarted) BuildStarted.SetResult();
                try
                {
                    await ReleaseBuild.Task.WaitAsync(ct);
                }
                finally
                {
                    _buildInFlight = false;
                }
            }
            else
            {
                _restoreStarted = true;
                _restoreOverlappedBuild = _buildInFlight;
                if (holdRestore)
                {
                    RestoreEntered.SetResult();
                    try { await ReleaseRestore.Task.WaitAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        RestoreCancelled.SetResult();
                        throw;
                    }
                    finally { RestoreExited.SetResult(); }
                }
            }

            return new CommandExecutionDto(
                "dotnet", arguments, workingDirectory, targetPath, 0, true, 0, string.Empty, string.Empty);
        }
    }

    /// <summary>
    /// Removes every <c>obj/</c> subtree in the copied sample solution so the probe sees
    /// a clean tree before each test seeds its own artefacts. Guards against cross-test
    /// contamination: other test classes may trigger a <c>dotnet restore</c> against the
    /// source <c>samples/</c> tree, and <see cref="CreateSampleSolutionCopy"/> propagates
    /// those <c>obj/</c> directories into the temp copy verbatim.
    /// </summary>
    private static void ScrubObjDirectories(string copiedRoot)
    {
        foreach (var objDir in Directory.EnumerateDirectories(copiedRoot, "obj", SearchOption.AllDirectories).ToArray())
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(objDir);
        }
    }

    private static WorkspaceManager CreateIsolatedManager(int restoreRaceWaitMs, WorkspaceSessionLoader? loader = null)
    {
        return new WorkspaceManager(
            NullLogger<WorkspaceManager>.Instance,
            new PreviewStore(),
            new FileWatcherService(NullLogger<FileWatcherService>.Instance),
            new WorkspaceManagerOptions
            {
                MaxConcurrentWorkspaces = 4,
                RestoreRaceWaitMs = restoreRaceWaitMs,
            },
            cacheStore: null,
            sessionLoader: loader);
    }

    private static async Task RunRestoreAsync(DotnetCommandRunner commandRunner, string solutionPath, CancellationToken ct)
    {
        var workingDirectory = Path.GetDirectoryName(solutionPath)!;
        var execution = await commandRunner.RunAsync(
            workingDirectory,
            solutionPath,
            ["restore", solutionPath, "--nologo"],
            ct);

        Assert.IsTrue(
            execution.Succeeded,
            $"dotnet restore failed for test fixture. ExitCode={execution.ExitCode} StdOut={execution.StdOut} StdErr={execution.StdErr}");
    }

    private static string? ReadCentralPackageVersion(string assetsPath, string packageId)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(assetsPath));
        if (!document.RootElement.TryGetProperty("project", out var project) ||
            !project.TryGetProperty("frameworks", out var frameworks))
        {
            return null;
        }

        foreach (var framework in frameworks.EnumerateObject())
        {
            if (!framework.Value.TryGetProperty("centralPackageVersions", out var centralVersions))
            {
                continue;
            }

            foreach (var package in centralVersions.EnumerateObject())
            {
                if (string.Equals(package.Name, packageId, StringComparison.OrdinalIgnoreCase))
                {
                    return package.Value.GetString();
                }
            }
        }

        return null;
    }

    private static string? ReadCentralPackageVersionFromProps(string packagesPropsPath, string packageId)
    {
        var packageElement = FindCentralPackageElement(packagesPropsPath, packageId);
        return packageElement.Attribute("Version")?.Value
            ?? packageElement.Elements().FirstOrDefault(element =>
                string.Equals(element.Name.LocalName, "Version", StringComparison.OrdinalIgnoreCase))?.Value;
    }

    private static void SetCentralPackageVersion(
        string packagesPropsPath,
        string packageId,
        string version)
    {
        var document = XDocument.Load(packagesPropsPath, LoadOptions.PreserveWhitespace);
        var packageElement = FindCentralPackageElement(document, packageId);
        var versionAttribute = packageElement.Attribute("Version");
        if (versionAttribute is not null)
        {
            versionAttribute.Value = version;
        }
        else
        {
            var versionElement = packageElement.Elements().FirstOrDefault(element =>
                string.Equals(element.Name.LocalName, "Version", StringComparison.OrdinalIgnoreCase));
            if (versionElement is null)
            {
                throw new InvalidOperationException(
                    $"Central package '{packageId}' does not declare a Version.");
            }

            versionElement.Value = version;
        }

        document.Save(packagesPropsPath, SaveOptions.DisableFormatting);
    }

    private static XElement FindCentralPackageElement(string packagesPropsPath, string packageId)
        => FindCentralPackageElement(
            XDocument.Load(packagesPropsPath, LoadOptions.PreserveWhitespace),
            packageId);

    private static XElement FindCentralPackageElement(XDocument document, string packageId)
        => document
            .Descendants()
            .Single(element =>
                string.Equals(element.Name.LocalName, "PackageVersion", StringComparison.OrdinalIgnoreCase)
                && string.Equals(
                    element.Attribute("Include")?.Value,
                    packageId,
                    StringComparison.OrdinalIgnoreCase));

    private static string SelectAlternateTestSdkVersion(string originalVersion)
        => string.Equals(originalVersion, "17.14.1", StringComparison.Ordinal)
            ? "17.14.0"
            : "17.14.1";
}
