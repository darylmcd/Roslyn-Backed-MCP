using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public class WorkspaceExecutionGateTests
{
    private const string WorkspaceA = "ws-a";
    private const string WorkspaceB = "ws-b";

    private static WorkspaceExecutionGate CreateGate(FakeGateWorkspaceManager? manager = null)
    {
        return new WorkspaceExecutionGate(
            new ExecutionGateOptions(),
            manager ?? new FakeGateWorkspaceManager());
    }

    [TestMethod]
    public async Task Dispose_FromAdmittedLoad_PreservesNestedWorkAndLoadRelease()
    {
        var gate = CreateGate();
        var result = await gate.RunLoadGateAsync(outerToken =>
        {
            gate.Dispose();
            return gate.RunWriteAsync(WorkspaceA, _ => Task.FromResult(42), outerToken);
        }, CancellationToken.None);

        Assert.AreEqual(42, result);
    }

    [TestMethod]
    [DataRow("load")]
    [DataRow("read")]
    [DataRow("write")]
    public async Task DisposedGate_ReportsExactObjectDisposedException(string operation)
    {
        var gate = CreateGate();
        await gate.DisposeAsync();

        var exception = await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => operation switch
        {
            "load" => gate.RunLoadGateAsync(_ => Task.FromResult(0), CancellationToken.None),
            "read" => gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None),
            "write" => gate.RunWriteAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        });
        Assert.AreEqual(typeof(SemaphoreSlim).FullName, exception.ObjectName);
    }

    [TestMethod]
    public async Task Dispose_RejectsDelayedChildOfCompletedGateInvocation()
    {
        await using var gate = CreateGate();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunDelayedChildScenarioAsync(gate, resume, probe: null);
    }

    private static async Task RunDelayedChildScenarioAsync(
        WorkspaceExecutionGate gate, TaskCompletionSource resume, GateScenarioProbe? probe)
    {
        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                Task<int>? inheritedCall = null;
                await gate.RunReadAsync(WorkspaceA, _ =>
                {
                    inheritedCall = StartChildAsync();
                    own(ObserveRejectionAsync(inheritedCall));
                    probe?.Observe(inheritedCall);
                    return Task.FromResult(0);
                }, owner);

                probe?.BeforeAssertion?.Invoke(1);
                gate.Dispose();
                resume.SetResult();
                // The test explicitly observes the expected rejection.
                await Assert.ThrowsAsync<ObjectDisposedException>(() => inheritedCall!);
            },
            () => resume.TrySetResult());

        async Task<int> StartChildAsync()
        {
            await resume.Task;
            return await gate.RunReadAsync(WorkspaceB, _ => Task.FromResult(1), CancellationToken.None);
        }

        static async Task ObserveRejectionAsync(Task<int> child)
        {
            try { await child; }
            catch (ObjectDisposedException) { /* This scenario expects the delayed child to be rejected. */ }
        }
    }

    [TestMethod]
    public async Task DisposeAsync_DrainsQueuedLoadAndPreservesQueuedCancellation()
    {
        var gate = CreateGate();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = gate.RunLoadGateAsync(async ct =>
        {
            await release.Task.WaitAsync(ct);
            return 1;
        }, guard.Token);
        var queued = gate.RunLoadGateAsync(_ => Task.FromResult(2), guard.Token);
        var cancelledCall = gate.RunLoadGateAsync(_ => Task.FromResult(3), cancelled.Token);
        Task? shutdown = null;
        try
        {
            gate.Dispose();
            shutdown = gate.DisposeAsync().AsTask();
            Assert.IsFalse(shutdown.IsCompleted);
            cancelled.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => cancelledCall);
            Assert.IsTrue(cancelledCall.IsCanceled);
            Assert.IsFalse(guard.IsCancellationRequested, "Only the queued caller's cancellation should end that request.");
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(4), guard.Token));

            release.SetResult();
            Assert.AreEqual(1, await first.WaitAsync(guard.Token));
            Assert.AreEqual(2, await queued.WaitAsync(guard.Token));
            await shutdown.WaitAsync(guard.Token);
            Assert.AreSame(shutdown, gate.DisposeAsync().AsTask());
        }
        finally
        {
            release.TrySetResult();
            cancelled.Cancel();
            await ObserveCompletionAsync(Task.WhenAll(first, queued, cancelledCall));
        }
    }

    [TestMethod]
    public async Task DisposeAsync_DrainsAdmittedChildAfterParentReturns()
    {
        var gate = CreateGate();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int>? nested = null;

        try
        {
            await gate.RunReadAsync(WorkspaceA, async ct =>
            {
                nested = gate.RunLoadGateAsync(async nestedToken =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(nestedToken);
                    return 7;
                }, ct);
                await entered.Task.WaitAsync(ct);
                return 1;
            }, guard.Token);

            gate.Dispose();
            var shutdown = gate.DisposeAsync().AsTask();
            Assert.IsFalse(shutdown.IsCompleted);
            release.SetResult();
            Assert.AreEqual(7, await nested!.WaitAsync(guard.Token));
            await shutdown.WaitAsync(guard.Token);
        }
        finally
        {
            release.TrySetResult();
            if (nested is not null) await ObserveCompletionAsync(nested);
        }
    }

    private static async Task ObserveCompletionAsync(Task task)
    {
        await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AdmittedChild_PreservesExplicitCancellationAuthorityAfterParentReturns(bool shareParentToken)
    {
        var clock = new FakeTimeProvider();
        var gate = new WorkspaceExecutionGate(new ExecutionGateOptions(), new FakeGateWorkspaceManager(), clock);
        using var caller = new CancellationTokenSource();
        using var independent = new CancellationTokenSource();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var linked = default(CancellationToken);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var budget = new TaskCompletionSource<TimeSpan?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int>? child = null;
        try
        {
            await gate.RunLoadGateAsync(parentToken =>
            {
                linked = parentToken;
                clock.Advance(TimeSpan.FromSeconds(5));
                child = gate.RunReadAsync(WorkspaceA, async ct =>
                {
                    using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(ct, guard.Token);
                    await resume.Task.WaitAsync(cleanup.Token);
                    budget.SetResult(RequestDeadline.Remaining);
                    await Task.Delay(Timeout.InfiniteTimeSpan, cleanup.Token);
                    return 1;
                }, shareParentToken ? linked : independent.Token);
                return Task.FromResult(0);
            }, caller.Token);

            resume.SetResult();
            var expected = new ExecutionGateOptions().RequestTimeout - (shareParentToken ? TimeSpan.FromSeconds(5) : TimeSpan.Zero);
            Assert.AreEqual(expected, await budget.Task.WaitAsync(guard.Token));
            caller.Cancel();
            if (shareParentToken)
                Assert.IsTrue(linked.IsCancellationRequested);
            else
            {
                Assert.IsFalse(child!.IsCompleted);
                independent.Cancel();
            }
            await Assert.ThrowsAsync<OperationCanceledException>(() => child!);
            Assert.IsFalse(guard.IsCancellationRequested, "Only the explicitly supplied caller token should end this child.");
        }
        finally
        {
            resume.TrySetResult();
            guard.Cancel();
            if (child is not null) await ObserveCompletionAsync(child);
            await gate.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task RequestDeadline_InheritedChildIgnoresEndedScopeButKeepsLiveAncestor()
    {
        var clock = new FakeTimeProvider();
        using var outer = RequestDeadline.Begin(clock, TimeSpan.FromMinutes(1));
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<TimeSpan?> captured;
        using (RequestDeadline.Begin(clock, TimeSpan.FromSeconds(10)))
        {
            captured = ReadInheritedDeadlineAsync();
        }

        clock.Advance(TimeSpan.FromSeconds(20));
        resume.SetResult();
        Assert.AreEqual(TimeSpan.FromSeconds(40), await captured);

        async Task<TimeSpan?> ReadInheritedDeadlineAsync()
        {
            await resume.Task;
            return RequestDeadline.Remaining;
        }
    }

    [TestMethod]
    public async Task ChildOfCompletedReader_DoesNotSkipAutoReload()
    {
        var manager = new FakeGateWorkspaceManager();
        await using var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload }, manager);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                Task<int>? captured = null;
                await gate.RunReadAsync(WorkspaceA, _ =>
                {
                    captured = ReadAfterParentAsync();
                    own(captured);
                    return Task.FromResult(0);
                }, owner);

                manager.MarkStale(WorkspaceA);
                resume.SetResult();
                Assert.AreEqual(1, await captured!);
            },
            () => resume.TrySetResult());

        async Task<int> ReadAfterParentAsync()
        {
            await resume.Task;
            return await gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(manager.ReloadCount), CancellationToken.None);
        }
    }

    [TestMethod]
    public async Task Dispose_AllowsDelayedChildOfLiveOuterAndCompletedInner()
    {
        await using var gate = CreateGate();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var outer = gate.RunLoadGateAsync(async ct =>
                {
                    Task<int>? child = null;
                    await gate.RunReadAsync(WorkspaceA, _ =>
                    {
                        child = StartChildAsync();
                        own(child);
                        return Task.FromResult(0);
                    }, ct);
                    gate.Dispose();
                    resume.SetResult();
                    return await child!;
                }, owner);
                own(outer);

                Assert.AreEqual(9, await outer);
                await gate.DisposeAsync();
            },
            () => resume.TrySetResult());

        async Task<int> StartChildAsync()
        {
            await resume.Task;
            return await gate.RunWriteAsync(WorkspaceB, _ => Task.FromResult(9), CancellationToken.None);
        }
    }

    [TestMethod]
    public async Task NestedLoadAndWorkspaceGates_ReportOneWallClockHoldInterval()
    {
        var gate = CreateGate();
        using var scope = AmbientGateMetrics.BeginRequest();
        var stopwatch = Stopwatch.StartNew();

        await gate.RunLoadGateAsync(outerCt =>
            gate.RunWriteAsync(WorkspaceA, async innerCt =>
            {
                await Task.Delay(75, innerCt);
                return 0;
            }, outerCt), CancellationToken.None);

        stopwatch.Stop();
        AmbientGateMetrics.Current!.ElapsedMs = stopwatch.ElapsedMilliseconds;
        var metrics = AmbientGateMetrics.Snapshot();

        Assert.IsNotNull(metrics);
        Assert.IsTrue(metrics.HeldMs >= 50,
            $"The nested gate interval should include the inner work; heldMs={metrics.HeldMs}.");
        Assert.IsTrue(metrics.HeldMs <= metrics.ElapsedMs,
            $"Nested gate holds must not be double-counted; heldMs={metrics.HeldMs}, elapsedMs={metrics.ElapsedMs}.");
    }

    [TestMethod]
    public async Task RunReadAsync_TwoConcurrentReads_RunInParallel()
    {
        await using var gate = CreateGate();
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunConcurrentReadScenarioAsync(gate, releaseFirst, probe: null);
    }

    private static async Task RunConcurrentReadScenarioAsync(
        WorkspaceExecutionGate gate, TaskCompletionSource releaseFirst, GateScenarioProbe? probe)
    {
        var tracker = new ConcurrencyTracker();

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var first = gate.RunReadAsync(WorkspaceA, async ct =>
                {
                    tracker.Enter();
                    firstStarted.SetResult();
                    await releaseFirst.Task.WaitAsync(ct);
                    tracker.Leave();
                    return 1;
                }, owner);
                own(first);
                probe?.Observe(first);

                await firstStarted.Task;

                var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var second = gate.RunReadAsync(WorkspaceA, async ct =>
                {
                    tracker.Enter();
                    if (probe?.HoldSecond is { } hold) await hold(ct);
                    secondStarted.SetResult();
                    tracker.Leave();
                    return 2;
                }, owner);
                own(second);
                probe?.Observe(second);

                await WaitForScenarioAsync(secondStarted.Task, TimeSpan.FromSeconds(5), probe);
                Assert.AreEqual(2, tracker.MaxConcurrent, "Two concurrent reads should overlap under the per-workspace RW lock.");

                releaseFirst.SetResult();
                await Task.WhenAll(first, second);
            },
            () => releaseFirst.TrySetResult());
    }

    [TestMethod]
    public async Task RunWriteAsync_BlocksReader()
    {
        await using var gate = CreateGate();

        var writerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readerStarted = false;

        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var writer = gate.RunWriteAsync(WorkspaceA, async ct =>
                {
                    writerStarted.SetResult();
                    await releaseWriter.Task.WaitAsync(ct);
                    return 1;
                }, owner);
                own(writer);

                await writerStarted.Task;

                var reader = gate.RunReadAsync(WorkspaceA, ct =>
                {
                    readerStarted = true;
                    return Task.FromResult(2);
                }, owner);
                own(reader);

                Assert.IsFalse(reader.IsCompleted, "Reader should remain queued while writer holds the lock.");
                Assert.IsFalse(readerStarted, "Reader should not start while writer holds the lock.");

                releaseWriter.SetResult();
                await Task.WhenAll(writer, reader);
                Assert.IsTrue(readerStarted);
            },
            () => releaseWriter.TrySetResult());
    }

    [TestMethod]
    public async Task RunReadAsync_BlocksWriter()
    {
        await using var gate = CreateGate();

        var readerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerStarted = false;

        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var reader = gate.RunReadAsync(WorkspaceA, async ct =>
                {
                    readerStarted.SetResult();
                    await releaseReader.Task.WaitAsync(ct);
                    return 1;
                }, owner);
                own(reader);

                await readerStarted.Task;

                var writer = gate.RunWriteAsync(WorkspaceA, ct =>
                {
                    writerStarted = true;
                    return Task.FromResult(2);
                }, owner);
                own(writer);

                Assert.IsFalse(writer.IsCompleted, "Writer should remain queued while reader holds the lock.");
                Assert.IsFalse(writerStarted, "Writer should not start while reader holds the lock.");

                releaseReader.SetResult();
                await Task.WhenAll(reader, writer);
                Assert.IsTrue(writerStarted);
            },
            () => releaseReader.TrySetResult());
    }

    [TestMethod]
    public async Task RunWriteAsync_TwoWritesSerialize()
    {
        await using var gate = CreateGate();
        var tracker = new ConcurrencyTracker();

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var first = gate.RunWriteAsync(WorkspaceA, async ct =>
                {
                    tracker.Enter();
                    firstStarted.SetResult();
                    await releaseFirst.Task.WaitAsync(ct);
                    tracker.Leave();
                    return 1;
                }, owner);
                own(first);

                await firstStarted.Task;

                var second = gate.RunWriteAsync(WorkspaceA, ct =>
                {
                    tracker.Enter();
                    tracker.Leave();
                    return Task.FromResult(2);
                }, owner);
                own(second);

                Assert.IsFalse(second.IsCompleted);
                Assert.AreEqual(1, tracker.MaxConcurrent);

                releaseFirst.SetResult();
                await Task.WhenAll(first, second);
                Assert.AreEqual(1, tracker.MaxConcurrent);
            },
            () => releaseFirst.TrySetResult());
    }

    [TestMethod]
    public async Task DifferentWorkspaces_RunIndependently()
    {
        await using var gate = CreateGate();
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunIndependentWritesScenarioAsync(gate, releaseA, probe: null);
    }

    private static async Task RunIndependentWritesScenarioAsync(
        WorkspaceExecutionGate gate, TaskCompletionSource releaseA, GateScenarioProbe? probe)
    {
        var aTracker = new ConcurrencyTracker();
        var bTracker = new ConcurrencyTracker();

        var aStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var a = gate.RunWriteAsync(WorkspaceA, async ct =>
                {
                    aTracker.Enter();
                    aStarted.SetResult();
                    await releaseA.Task.WaitAsync(ct);
                    aTracker.Leave();
                    return 1;
                }, owner);
                own(a);
                probe?.Observe(a);

                await aStarted.Task;

                var b = gate.RunWriteAsync(WorkspaceB, async ct =>
                {
                    if (probe?.HoldSecond is { } hold) await hold(ct);
                    bTracker.Enter();
                    bTracker.Leave();
                    return 2;
                }, owner);
                own(b);
                probe?.Observe(b);

                await WaitForScenarioAsync(b, TimeSpan.FromSeconds(5), probe);
                Assert.AreEqual(1, bTracker.MaxConcurrent);

                releaseA.SetResult();
                await a;
            },
            () => releaseA.TrySetResult());
    }

    [TestMethod]
    public async Task QueuedWriter_RunsBeforeLaterReaders()
    {
        await using var gate = CreateGate();
        var releaseFirstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunQueuedWriterScenarioAsync(gate, releaseFirstRead, probe: null);
    }

    private static async Task RunQueuedWriterScenarioAsync(
        WorkspaceExecutionGate gate, TaskCompletionSource releaseFirstRead, GateScenarioProbe? probe)
    {
        // FIFO fairness sanity: read → write → reads queued; first read releases;
        // writer must complete before any of the queued reads.
        var order = new List<string>();
        var orderLock = new object();

        void Record(string label)
        {
            lock (orderLock)
            {
                order.Add(label);
            }
        }

        var firstReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var firstRead = gate.RunReadAsync(WorkspaceA, async ct =>
                {
                    Record("R1");
                    firstReadStarted.SetResult();
                    await releaseFirstRead.Task.WaitAsync(ct);
                    return 0;
                }, owner);
                own(firstRead);
                probe?.Observe(firstRead);

                await firstReadStarted.Task;

                var writer = gate.RunWriteAsync(WorkspaceA, ct =>
                {
                    Record("W");
                    return Task.FromResult(0);
                }, owner);
                own(writer);
                probe?.Observe(writer);

                probe?.BeforeAssertion?.Invoke(2);
                Assert.IsFalse(writer.IsCompleted, "Writer must queue behind the active reader.");

                var laterRead = gate.RunReadAsync(WorkspaceA, ct =>
                {
                    Record("R2");
                    return Task.FromResult(0);
                }, owner);
                own(laterRead);
                probe?.Observe(laterRead);

                probe?.BeforeAssertion?.Invoke(3);
                Assert.IsFalse(laterRead.IsCompleted, "Later reader must queue behind the writer.");

                releaseFirstRead.SetResult();
                await Task.WhenAll(firstRead, writer, laterRead);

                CollectionAssert.AreEqual(new[] { "R1", "W", "R2" }, order,
                    "Queued writer should run before subsequent readers (FIFO fairness, no writer starvation).");
            },
            () => releaseFirstRead.TrySetResult());
    }

    [TestMethod]
    public async Task RunReadAsync_ThrowsWhenWorkspaceMissing()
    {
        var gate = CreateGate(new FakeGateWorkspaceManager(containsAny: false));
        await Assert.ThrowsExactlyAsync<WorkspaceNotFoundException>(() =>
            gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None));
    }

    [TestMethod]
    public async Task RunWriteAsync_ThrowsWhenWorkspaceMissing()
    {
        var gate = CreateGate(new FakeGateWorkspaceManager(containsAny: false));
        await Assert.ThrowsExactlyAsync<WorkspaceNotFoundException>(() =>
            gate.RunWriteAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None));
    }

    [TestMethod]
    public async Task RemoveGate_AfterWrite_BlocksFutureCalls()
    {
        var manager = new FakeGateWorkspaceManager();
        var gate = CreateGate(manager);

        await gate.RunWriteAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None);

        manager.RemoveWorkspace(WorkspaceA);
        gate.RemoveGate(WorkspaceA);

        await Assert.ThrowsExactlyAsync<WorkspaceNotFoundException>(() =>
            gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None));
    }

    [TestMethod]
    public async Task WorkspaceClose_DoubleAcquire_BlocksUntilReaderReleases()
    {
        // Reproduces the workspace_close path: outer load gate + inner RunWriteAsync. The close
        // must wait for an in-flight reader before removing the workspace.
        var manager = new FakeGateWorkspaceManager();
        await using var gate = CreateGate(manager);

        var readerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeCompleted = false;

        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var reader = gate.RunReadAsync(WorkspaceA, async ct =>
                {
                    readerStarted.SetResult();
                    await releaseReader.Task.WaitAsync(ct);
                    return 0;
                }, owner);
                own(reader);

                await readerStarted.Task;

                var close = gate.RunLoadGateAsync(_ =>
                    gate.RunWriteAsync(WorkspaceA, _ =>
                    {
                        manager.RemoveWorkspace(WorkspaceA);
                        gate.RemoveGate(WorkspaceA);
                        closeCompleted = true;
                        return Task.FromResult(0);
                    }, owner), owner);
                own(close);

                Assert.IsFalse(close.IsCompleted, "Close must remain queued behind the active reader.");
                Assert.IsFalse(closeCompleted, "Close must wait for in-flight reader to release.");

                releaseReader.SetResult();
                await Task.WhenAll(reader, close);
                Assert.IsTrue(closeCompleted);
            },
            () => releaseReader.TrySetResult());
    }

    // test-run-unfiltered-bare-error-rootcause: this test used to pin the BUG, not the fix — it
    // asserted a bare TaskCanceledException/OperationCanceledException escaped when the gate's
    // OWN internal RequestTimeout fired while the caller's CancellationToken.None was never
    // cancelled. That raw OCE is indistinguishable from genuine caller-initiated cancellation to
    // every layer above (StructuredCallToolFilter and the MCP SDK's own dispatcher both treat any
    // OperationCanceledException as cooperative cancellation and forward it unformatted), and the
    // SDK's own top-level catch-all only recognizes cancellation tied to the AMBIENT per-request
    // token — so it fell through to the SDK's hardcoded "An error occurred invoking '{tool}'."
    // fallback: the exact bare string from every test_run repro in this row's evidence. Now the
    // gate reclassifies its own timeout into a TimeoutException before it escapes (mirroring
    // GatedCommandExecutor.ExecuteAsync / WorkspaceValidationService), which
    // ToolErrorHandler.ClassifyAndFormat already maps to category="Timeout".
    [TestMethod]
    public async Task RunReadAsync_RequestTimeoutFires_ThrowsTimeoutExceptionNotBareOperationCanceled()
    {
        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions
            {
                RequestTimeout = TimeSpan.FromMilliseconds(150),
            },
            new FakeGateWorkspaceManager());

        var ex = await Assert.ThrowsExactlyAsync<OperationTimeoutException>(() =>
            gate.RunReadAsync(WorkspaceA, async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return 0;
            }, CancellationToken.None));

        Assert.AreEqual(OperationTimeoutTimer.Request, ex.Timer);
        Assert.AreEqual("ROSLYNMCP_REQUEST_TIMEOUT_SECONDS", ex.EnvironmentKnob);
        Assert.AreEqual(TimeSpan.FromMilliseconds(150), ex.ConfiguredDuration);
        Assert.IsGreaterThanOrEqualTo(TimeSpan.Zero, ex.ElapsedDuration);

        // gate-timeout-exception-drops-inner-oce: the reclassification must carry the original
        // OperationCanceledException so cancellation provenance (which token fired, original stack
        // trace) survives into logs — StructuredCallToolFilter logs the exception object whole.
        Assert.IsInstanceOfType<OperationCanceledException>(ex.InnerException,
            "The reclassified TimeoutException should preserve the caught OCE as InnerException.");
    }

    // Counterpart to the reclassification above: TRUE caller-initiated cancellation (the client's
    // own token fires, not the gate's internal deadline) must still propagate as an unclassified
    // OperationCanceledException so it reaches the MCP SDK's protocol-level cancel path — the
    // `when (!ct.IsCancellationRequested && ...)` guard exists specifically to preserve this.
    [TestMethod]
    public async Task RunReadAsync_CallerCancellation_PropagatesAsOperationCanceledNotTimeoutException()
    {
        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions
            {
                RequestTimeout = TimeSpan.FromSeconds(30),
            },
            new FakeGateWorkspaceManager());

        using var callerCts = new CancellationTokenSource();

        var run = gate.RunReadAsync(WorkspaceA, async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return 0;
        }, callerCts.Token);

        callerCts.Cancel();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => run);
    }

    // RunLoadGateAsync (workspace_load/workspace_reload/workspace_close) shares the same
    // timeoutCts/linkedCts construction as RunPerWorkspaceAsync and was exposed to the identical
    // gap — pin the reclassification there too.
    [TestMethod]
    public async Task RunLoadGateAsync_RequestTimeoutFires_ThrowsTimeoutExceptionNotBareOperationCanceled()
    {
        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions
            {
                RequestTimeout = TimeSpan.FromMilliseconds(150),
            },
            new FakeGateWorkspaceManager());

        var ex = await Assert.ThrowsExactlyAsync<OperationTimeoutException>(() =>
            gate.RunLoadGateAsync(async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return 0;
            }, CancellationToken.None));

        Assert.AreEqual(OperationTimeoutTimer.Request, ex.Timer);
        Assert.AreEqual("ROSLYNMCP_REQUEST_TIMEOUT_SECONDS", ex.EnvironmentKnob);

        // gate-timeout-exception-drops-inner-oce: same provenance guarantee on the load-gate leg.
        Assert.IsInstanceOfType<OperationCanceledException>(ex.InnerException,
            "The reclassified TimeoutException should preserve the caught OCE as InnerException.");
    }

    [TestMethod]
    public async Task RunReadAsync_RespectsRateLimit()
    {
        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions
            {
                RateLimitMaxRequests = 3,
                RateLimitWindow = TimeSpan.FromSeconds(60),
            },
            new FakeGateWorkspaceManager());

        for (var i = 0; i < 3; i++)
        {
            await gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None);
        }

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None));
    }

    // ---------- Item 1: staleness policy ----------

    [TestMethod]
    public async Task StalenessPolicy_AutoReload_TriggersReloadBeforeToolRuns()
    {
        var manager = new FakeGateWorkspaceManager();
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload },
            manager);

        using var scope = AmbientGateMetrics.BeginRequest();

        var staleSeen = false;
        await gate.RunReadAsync(WorkspaceA, _ =>
        {
            staleSeen = manager.IsStale(WorkspaceA);
            return Task.FromResult(0);
        }, CancellationToken.None);

        Assert.AreEqual(1, manager.ReloadCount, "Auto-reload should fire exactly once for a stale workspace.");
        Assert.IsFalse(staleSeen, "Tool should observe a fresh workspace after auto-reload.");
        var metrics = AmbientGateMetrics.Current;
        Assert.IsNotNull(metrics);
        Assert.AreEqual("auto-reloaded", metrics!.StaleAction);
        Assert.IsNotNull(metrics.StaleReloadMs);
    }

    [TestMethod]
    public async Task StalenessPolicy_Warn_DoesNotReloadButStampsMetrics()
    {
        var manager = new FakeGateWorkspaceManager();
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.Warn },
            manager);

        using var scope = AmbientGateMetrics.BeginRequest();

        await gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None);

        Assert.AreEqual(0, manager.ReloadCount, "Warn policy must not auto-reload.");
        var metrics = AmbientGateMetrics.Current;
        Assert.IsNotNull(metrics);
        Assert.AreEqual("warn", metrics!.StaleAction);
        Assert.IsNull(metrics.StaleReloadMs);
    }

    [TestMethod]
    public async Task StalenessPolicy_Off_IsNoOp()
    {
        var manager = new FakeGateWorkspaceManager();
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.Off },
            manager);

        using var scope = AmbientGateMetrics.BeginRequest();

        await gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None);

        Assert.AreEqual(0, manager.ReloadCount, "Off policy must not auto-reload.");
        var metrics = AmbientGateMetrics.Current;
        Assert.IsNotNull(metrics);
        Assert.IsNull(metrics!.StaleAction);
    }

    [TestMethod]
    public async Task StalenessPolicy_FreshWorkspace_SkipsReloadAndMetricStamping()
    {
        var manager = new FakeGateWorkspaceManager();

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload },
            manager);

        using var scope = AmbientGateMetrics.BeginRequest();

        await gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None);

        Assert.AreEqual(0, manager.ReloadCount, "Fresh workspace should never trigger reload.");
        var metrics = AmbientGateMetrics.Current;
        Assert.IsNotNull(metrics);
        Assert.IsNull(metrics!.StaleAction);
    }

    // dr-9-9-response-claims: when ReloadAsync throws KeyNotFoundException (workspace was
    // closed between the stale check and the reload attempt), the gate must NOT stamp
    // StaleAction = "auto-reloaded" — nothing actually reloaded, so the response envelope
    // would otherwise advertise a reload that never ran.
    [TestMethod]
    public async Task StalenessPolicy_AutoReload_ReloadThrowsKeyNotFound_LeavesStaleActionUnset()
    {
        var manager = new FakeGateWorkspaceManager { ReloadThrowsKeyNotFound = true };
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload },
            manager);

        using var scope = AmbientGateMetrics.BeginRequest();

        await gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None);

        Assert.AreEqual(1, manager.ReloadCount, "Reload should have been attempted once.");
        var metrics = AmbientGateMetrics.Current;
        Assert.IsNotNull(metrics);
        Assert.IsNull(metrics!.StaleAction,
            "StaleAction must remain null when reload swallows KeyNotFoundException — the envelope would otherwise falsely claim an auto-reload.");
        Assert.IsNull(metrics.StaleReloadMs,
            "StaleReloadMs must also remain null when no reload completed.");
    }

    // test-run-unfiltered-bare-error-rootcause (finding 1, second review pass): RunPerWorkspaceAsync's
    // try block originally started AFTER ReloadIfStaleAsync, so a gate-internal timeout
    // firing WHILE the auto-reload's own ReloadAsync call was in flight escaped the
    // reclassification catch entirely — the identical bare-error bug via a code path the first
    // fix cycle missed (the method's own parallel-fanout-auto-reload-timeout-floor comment already
    // documented that reload can consume "some, possibly all" of the request-timeout budget). The
    // try now wraps the staleness-policy/reload leg too.
    [TestMethod]
    public async Task StalenessPolicy_AutoReload_RequestTimeoutFiresDuringReload_ThrowsTimeoutExceptionNotBareOperationCanceled()
    {
        var manager = new FakeGateWorkspaceManager(reloadDelayMs: 5000);
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions
            {
                OnStale = StalenessPolicy.AutoReload,
                RequestTimeout = TimeSpan.FromMilliseconds(150),
            },
            manager);

        var ex = await Assert.ThrowsExactlyAsync<OperationTimeoutException>(() =>
            gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None));

        Assert.AreEqual(OperationTimeoutTimer.Request, ex.Timer);
        Assert.AreEqual(1, manager.ReloadCount, "The reload attempt should have started before the timeout fired.");
    }

    /// <summary>
    /// workspace-close-missing-solution-on-disk: closing must not run the stale auto-reload
    /// preamble (reload requires the solution file on disk).
    /// </summary>
    [TestMethod]
    public async Task RunWriteAsync_SkipStaleness_WhenStale_DoesNotInvokeReload()
    {
        var manager = new FakeGateWorkspaceManager();
        manager.MarkStale(WorkspaceA);
        manager.ReloadThrowsFileNotFound = true;

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload },
            manager);

        var ran = false;
        await gate.RunWriteAsync(
            WorkspaceA,
            _ =>
            {
                ran = true;
                return Task.FromResult(0);
            },
            CancellationToken.None,
            applyStalenessPolicy: false).ConfigureAwait(false);

        Assert.IsTrue(ran);
        Assert.AreEqual(0, manager.ReloadCount, "Close-style writes must not auto-reload stale workspaces.");
    }

    [TestMethod]
    public async Task RunWriteAsync_Default_WhenStaleAndReloadThrowsFileNotFound_Propagates()
    {
        var manager = new FakeGateWorkspaceManager();
        manager.MarkStale(WorkspaceA);
        manager.ReloadThrowsFileNotFound = true;

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload },
            manager);

        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() =>
            gate.RunWriteAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None)).ConfigureAwait(false);

        Assert.AreEqual(1, manager.ReloadCount);
    }

    // ---------- auto-reload-retry-inside-call: post-reload retry ----------

    /// <summary>
    /// auto-reload-retry-inside-call: after the gate auto-reloads a stale workspace, if the
    /// action's first attempt fails with a transient stale-snapshot error
    /// (<c>"Document not found"</c>), the gate retries exactly once. The closure re-resolves
    /// against the post-reload snapshot, so the second attempt sees the fresh state and
    /// succeeds. The response envelope carries <c>retriedAfterReload=true</c>.
    /// </summary>
    [TestMethod]
    public async Task StalenessPolicy_AutoReload_ActionFailsWithDocumentNotFound_RetriesOnceAndSucceeds()
    {
        var manager = new FakeGateWorkspaceManager();
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload },
            manager);

        using var scope = AmbientGateMetrics.BeginRequest();

        var attempts = 0;
        var result = await gate.RunReadAsync(WorkspaceA, _ =>
        {
            var n = Interlocked.Increment(ref attempts);
            if (n == 1)
            {
                // Simulate the post-reload "Document not found" race the audit observed.
                throw new InvalidOperationException("Document not found: C:/path/to/File.cs");
            }
            return Task.FromResult(42);
        }, CancellationToken.None);

        Assert.AreEqual(2, attempts, "Action must run twice — once for the failing attempt, once for the post-reload retry.");
        Assert.AreEqual(42, result, "The retry's return value must propagate to the caller.");
        Assert.AreEqual(1, manager.ReloadCount, "Auto-reload should fire exactly once for the stale workspace; the retry must not trigger a second reload.");
        var metrics = AmbientGateMetrics.Current;
        Assert.IsNotNull(metrics);
        Assert.AreEqual("auto-reloaded", metrics!.StaleAction);
        Assert.AreEqual(true, metrics.RetriedAfterReload,
            "Successful retry after auto-reload must stamp retriedAfterReload=true so callers can correlate the recovered call.");
    }

    [TestMethod]
    public async Task StalenessPolicy_AutoReload_ActionFailsWithDocumentNotFoundWithoutMetrics_RetriesOnceAndSucceeds()
    {
        var manager = new FakeGateWorkspaceManager();
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload },
            manager);

        Assert.IsNull(AmbientGateMetrics.Current);

        var attempts = 0;
        var result = await gate.RunReadAsync(WorkspaceA, _ =>
        {
            attempts++;
            if (attempts == 1)
            {
                throw new InvalidOperationException("Document not found: C:/path/to/File.cs");
            }

            return Task.FromResult(42);
        }, CancellationToken.None);

        Assert.AreEqual(42, result);
        Assert.AreEqual(2, attempts, "Action must retry once after an auto-reload even when no metrics scope exists.");
        Assert.AreEqual(1, manager.ReloadCount, "Retry should reuse the completed reload, not reload again.");
        Assert.IsNull(AmbientGateMetrics.Current);
    }

    /// <summary>
    /// auto-reload-retry-inside-call: cap the retry at 1. If the second attempt also fails
    /// with the same transient error, the original exception propagates. The retry flag stays
    /// <c>true</c> so the error envelope still records that a recovery attempt was made.
    /// </summary>
    [TestMethod]
    public async Task StalenessPolicy_AutoReload_ActionAlwaysFails_RetriesOnceThenPropagates()
    {
        var manager = new FakeGateWorkspaceManager();
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload },
            manager);

        using var scope = AmbientGateMetrics.BeginRequest();

        var attempts = 0;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            gate.RunReadAsync<int>(WorkspaceA, _ =>
            {
                Interlocked.Increment(ref attempts);
                throw new InvalidOperationException("Document not found: C:/path/to/Missing.cs");
            }, CancellationToken.None)).ConfigureAwait(false);

        Assert.AreEqual(2, attempts, "Action must run twice (cap at 1 retry); a third attempt would indicate the cap was breached.");
        Assert.AreEqual(1, manager.ReloadCount, "Reload count must remain 1 even when the retry also fails.");
        var metrics = AmbientGateMetrics.Current;
        Assert.IsNotNull(metrics);
        Assert.AreEqual(true, metrics!.RetriedAfterReload,
            "Even when the retry surfaces the original exception, the flag stamps so telemetry can attribute the failure.");
    }

    /// <summary>
    /// auto-reload-retry-inside-call: only retry when the workspace was just auto-reloaded.
    /// A "Document not found" without an auto-reload window is a permanent error (the file
    /// genuinely is not in the solution), so retrying would just burn a round-trip.
    /// </summary>
    [TestMethod]
    public async Task FreshWorkspace_ActionFailsWithDocumentNotFound_DoesNotRetry()
    {
        var manager = new FakeGateWorkspaceManager(); // not stale

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload },
            manager);

        using var scope = AmbientGateMetrics.BeginRequest();

        var attempts = 0;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            gate.RunReadAsync<int>(WorkspaceA, _ =>
            {
                Interlocked.Increment(ref attempts);
                throw new InvalidOperationException("Document not found: C:/path/to/Missing.cs");
            }, CancellationToken.None)).ConfigureAwait(false);

        Assert.AreEqual(1, attempts, "Action must run exactly once when no auto-reload happened — Document-not-found is a permanent error here.");
        var metrics = AmbientGateMetrics.Current;
        Assert.IsNotNull(metrics);
        Assert.IsNull(metrics!.StaleAction, "No stale workspace, no auto-reload, no stamped action.");
        Assert.IsNull(metrics.RetriedAfterReload, "Retry flag must remain null outside the auto-reload window.");
    }

    /// <summary>
    /// auto-reload-retry-inside-call: only retry on stale-snapshot exception shapes. An
    /// unrelated <see cref="InvalidOperationException"/> (e.g. an analyzer crash) must
    /// propagate immediately even after an auto-reload — silently retrying would mask
    /// genuine bugs and burn user time.
    /// </summary>
    [TestMethod]
    public async Task StalenessPolicy_AutoReload_ActionFailsWithUnrelatedError_DoesNotRetry()
    {
        var manager = new FakeGateWorkspaceManager();
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload },
            manager);

        using var scope = AmbientGateMetrics.BeginRequest();

        var attempts = 0;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            gate.RunReadAsync<int>(WorkspaceA, _ =>
            {
                Interlocked.Increment(ref attempts);
                // Not a stale-snapshot shape — analyzer-style failure.
                throw new InvalidOperationException("Analyzer 'FooAnalyzer' crashed during compilation.");
            }, CancellationToken.None)).ConfigureAwait(false);

        Assert.AreEqual(1, attempts, "Unrelated exceptions must not trigger the retry path.");
        var metrics = AmbientGateMetrics.Current;
        Assert.IsNotNull(metrics);
        Assert.AreEqual("auto-reloaded", metrics!.StaleAction);
        Assert.IsNull(metrics.RetriedAfterReload, "Retry flag must remain null when the failure is outside the stale-snapshot shape.");
    }

    /// <summary>
    /// auto-reload-retry-inside-call: cancellation must short-circuit the retry. If the
    /// caller's request timeout fires (or they cancel), the second attempt must not run —
    /// it would just hit the same cancelled token. The original exception propagates.
    /// </summary>
    [TestMethod]
    public async Task StalenessPolicy_AutoReload_CancellationDuringFailureSkipsRetry()
    {
        var manager = new FakeGateWorkspaceManager();
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload },
            manager);

        using var scope = AmbientGateMetrics.BeginRequest();

        using var cts = new CancellationTokenSource();
        var attempts = 0;
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            gate.RunReadAsync<int>(WorkspaceA, _ =>
            {
                Interlocked.Increment(ref attempts);
                // Cancel before throwing the would-be-retryable exception. The retry path
                // honors the linked token so the second attempt must NOT run.
                cts.Cancel();
                throw new InvalidOperationException("Document not found: C:/path/to/File.cs");
            }, cts.Token)).ConfigureAwait(false);

        Assert.AreEqual(1, attempts, "Cancellation between attempts must skip the retry — the second attempt would just hit the same cancelled token.");
    }

    // ---------- parallel-fanout-auto-reload-timeout-floor ----------

    /// <summary>
    /// parallel-fanout-auto-reload-timeout-floor: the per-request timeout budget is reset after
    /// a successful auto-reload so the tool action receives the full budget. Without the fix,
    /// the reload's wall-clock time erodes the budget — parallel readers hit the timeout floor
    /// even though the actual tool work completes well within _requestTimeout.
    /// </summary>
    [TestMethod]
    public async Task AutoReload_ResetsTimeoutBudget_ToolActionGetsFullBudget()
    {
        // Deterministic virtual clock (no wall-clock Task.Delay). The reload consumes 1500ms of
        // the 2000ms budget; the action then consumes 1000ms — more than the 500ms that would
        // remain WITHOUT a reset, but well within a fresh 2000ms budget. So the action's token is
        // cancelled iff the budget was NOT reset after auto-reload.
        var clock = new FakeTimeProvider();
        var toolTimeout = TimeSpan.FromSeconds(2);

        var manager = new FakeGateWorkspaceManager(reloadClock: clock, reloadAdvanceMs: 1500);
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions
            {
                RequestTimeout = toolTimeout,
                OnStale = StalenessPolicy.AutoReload,
            },
            manager,
            clock);

        using var scope = AmbientGateMetrics.BeginRequest();

        var result = await gate.RunReadAsync(WorkspaceA, ct =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(1000));
            ct.ThrowIfCancellationRequested(); // mirrors a real Task.Delay(..., ct) throwing on timeout
            return Task.FromResult(99);
        }, CancellationToken.None);

        Assert.AreEqual(99, result, "Tool action must succeed — timeout budget must be reset after auto-reload.");
        Assert.AreEqual(1, manager.ReloadCount, "Auto-reload should fire exactly once.");
        var metrics = AmbientGateMetrics.Current;
        Assert.IsNotNull(metrics);
        Assert.AreEqual("auto-reloaded", metrics!.StaleAction);
    }

    [TestMethod]
    public async Task AutoReload_ResetsTimeoutBudgetWithoutAmbientMetrics_ToolActionGetsFullBudget()
    {
        // The timeout reset is part of the gate contract, not a side effect of telemetry. Same
        // budget arithmetic as the metrics-scoped test, but with no AmbientGateMetrics scope.
        // Deterministic virtual clock — this test previously flaked under CI CPU contention
        // because it raced a real Task.Delay(1600) against a real 2s timeout.
        var clock = new FakeTimeProvider();
        var toolTimeout = TimeSpan.FromSeconds(2);

        var manager = new FakeGateWorkspaceManager(reloadClock: clock, reloadAdvanceMs: 1500);
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions
            {
                RequestTimeout = toolTimeout,
                OnStale = StalenessPolicy.AutoReload,
            },
            manager,
            clock);

        Assert.IsNull(AmbientGateMetrics.Current);

        var result = await gate.RunReadAsync(WorkspaceA, ct =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(1000));
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(99);
        }, CancellationToken.None);

        Assert.AreEqual(99, result, "Tool action must receive a fresh timeout budget after auto-reload even when no metrics scope exists.");
        Assert.AreEqual(1, manager.ReloadCount, "Auto-reload should fire exactly once.");
        Assert.IsNull(AmbientGateMetrics.Current);
    }

    [TestMethod]
    public async Task AutoReload_ActionTimeout_ElapsedDurationStartsAtFreshBudget()
    {
        var clock = new FakeTimeProvider();
        var manager = new FakeGateWorkspaceManager(reloadClock: clock, reloadAdvanceMs: 1500);
        manager.MarkStale(WorkspaceA);
        using var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { RequestTimeout = TimeSpan.FromSeconds(2), OnStale = StalenessPolicy.AutoReload },
            manager,
            clock);

        var exception = await Assert.ThrowsExactlyAsync<OperationTimeoutException>(() =>
            gate.RunReadAsync(WorkspaceA, ct =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(2100));
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(0);
            }, CancellationToken.None));

        Assert.AreEqual(1, manager.ReloadCount);
        Assert.AreEqual(TimeSpan.FromSeconds(2), exception.ConfiguredDuration);
        Assert.AreEqual(TimeSpan.FromMilliseconds(2100), exception.ElapsedDuration,
            "The reported elapsed time must measure the action's fresh budget, excluding the completed reload.");
    }

    /// <summary>
    /// parallel-fanout-auto-reload-timeout-floor: three concurrent reads against the same
    /// stale workspace all succeed — none time out while the reload is in flight. This is the
    /// parallel fan-out scenario from the backlog row. Deterministic virtual clock: a generous
    /// budget plus bounded reload advancement means no timer can fire regardless of how the
    /// three readers interleave, so the test cannot flake on CI CPU contention.
    /// </summary>
    [TestMethod]
    public async Task AutoReload_ParallelFanout_AllReadersSucceedAfterReload()
    {
        var clock = new FakeTimeProvider();

        // Each reload advances the virtual clock 200ms; even if all three readers race and each
        // reloads, total advancement (600ms) stays far under the 10s budget — no spurious timeout.
        var manager = new FakeGateWorkspaceManager(reloadClock: clock, reloadAdvanceMs: 200);
        manager.MarkStale(WorkspaceA);

        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions
            {
                RequestTimeout = TimeSpan.FromSeconds(10),
                OnStale = StalenessPolicy.AutoReload,
            },
            manager,
            clock);

        // Launch three concurrent reads. All three hit ReloadIfStaleAsync; the first
        // triggers the reload (and resets its budget), the others observe a fresh workspace
        // (IsStale returns false after the first reload). All three should complete without timeout.
        var tasks = Enumerable.Range(0, 3).Select(i =>
            gate.RunReadAsync(WorkspaceA, ct =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(i);
            }, CancellationToken.None)).ToArray();

        var results = await Task.WhenAll(tasks);
        CollectionAssert.AreEquivalent(new[] { 0, 1, 2 }, results,
            "All three parallel readers must return their expected values without timing out.");
    }

    private sealed class ConcurrencyTracker
    {
        private int _current;
        public int MaxConcurrent { get; private set; }

        public void Enter()
        {
            var n = Interlocked.Increment(ref _current);
            // Volatile.Read+Write to keep MaxConcurrent observable from any thread without a lock.
            if (n > MaxConcurrent) MaxConcurrent = n;
        }

        public void Leave() => Interlocked.Decrement(ref _current);
    }

    // workspace-restore-budget: the gate publishes its per-request deadline (same instant and
    // clock as its timeout source) so gated actions can size budgets against it.
    [TestMethod]
    public async Task RunLoadGate_PublishesRequestDeadlineOnTheGateClock()
    {
        var clock = new FakeTimeProvider();
        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { RequestTimeout = TimeSpan.FromSeconds(120) },
            new FakeGateWorkspaceManager(),
            clock);
        Assert.IsNull(RequestDeadline.Remaining, "no scope may be open outside a gated call.");

        var seen = await gate.RunLoadGateAsync(_ =>
        {
            var atEntry = RequestDeadline.Remaining;
            clock.Advance(TimeSpan.FromSeconds(45));
            return Task.FromResult((atEntry, afterAdvance: RequestDeadline.Remaining));
        }, CancellationToken.None);

        Assert.AreEqual(TimeSpan.FromSeconds(120), seen.atEntry);
        Assert.AreEqual(TimeSpan.FromSeconds(75), seen.afterAdvance);
        Assert.IsNull(RequestDeadline.Remaining, "the scope must be disposed when the gated call completes.");
    }

    [TestMethod]
    public async Task RunWriteNestedInLoadGate_KeepsTheEarlierLoadDeadline()
    {
        var clock = new FakeTimeProvider();
        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { RequestTimeout = TimeSpan.FromSeconds(120) },
            new FakeGateWorkspaceManager(),
            clock);

        var remaining = await gate.RunLoadGateAsync(outerCt =>
        {
            clock.Advance(TimeSpan.FromSeconds(50));
            // The nested write gate arms a fresh 120s, but the load gate's deadline is earlier.
            return gate.RunWriteAsync(
                WorkspaceA, _ => Task.FromResult(RequestDeadline.Remaining), outerCt, applyStalenessPolicy: false);
        }, CancellationToken.None);

        Assert.AreEqual(TimeSpan.FromSeconds(70), remaining);
    }

    [TestMethod]
    public async Task AutoReload_ReArmsPublishedDeadlineAlongsideTimeoutBudget()
    {
        var clock = new FakeTimeProvider();
        var manager = new FakeGateWorkspaceManager(reloadClock: clock, reloadAdvanceMs: 1500);
        manager.MarkStale(WorkspaceA);
        var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { RequestTimeout = TimeSpan.FromSeconds(2), OnStale = StalenessPolicy.AutoReload },
            manager,
            clock);

        var remaining = await gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(RequestDeadline.Remaining), CancellationToken.None);

        Assert.AreEqual(TimeSpan.FromSeconds(2), remaining, "the published deadline must be re-armed with the timeout budget.");
    }

    [TestMethod]
    public void RequestDeadline_NestedScopeNeverExtendsTheEnclosingDeadline_AndResetOnlyMovesItsOwn()
    {
        var clock = new FakeTimeProvider();
        using var outer = RequestDeadline.Begin(clock, TimeSpan.FromSeconds(60));
        using (var inner = RequestDeadline.Begin(clock, TimeSpan.FromSeconds(300)))
        {
            Assert.AreEqual(TimeSpan.FromSeconds(60), RequestDeadline.Remaining);
            clock.Advance(TimeSpan.FromSeconds(100));
            Assert.AreEqual(TimeSpan.Zero, RequestDeadline.Remaining, "an expired deadline reads as zero, never negative.");
            inner.Reset(TimeSpan.FromSeconds(300));
            Assert.AreEqual(TimeSpan.Zero, RequestDeadline.Remaining, "resetting the inner scope must not extend the expired outer one.");
        }

        Assert.AreEqual(TimeSpan.Zero, RequestDeadline.Remaining);
    }

    // ---------- automatic-reload-analyzer-reader-lifetime ----------
    // The auto-reload must run under the per-workspace WRITER lock so an in-flight gated reader
    // (an analyzer/generator consumer) never races the retirement of its workspace and analyzer
    // lease. Each gate call below runs synchronously up to its first genuinely pending await
    // (rate limit, free throttle slot and lock-waiter registration are all synchronous), so a
    // returned pending task proves the writer is already queued; no sleeps are needed.

    private static WorkspaceExecutionGate CreateAutoReloadGate(FakeGateWorkspaceManager manager) =>
        new(new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload }, manager);

    [TestMethod]
    public async Task StaleAutoReload_WaitsForInFlightReader_ThenReloadsOnce()
    {
        var manager = new FakeGateWorkspaceManager();
        await using var gate = CreateAutoReloadGate(manager);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloadCountSeenByReaderAtExit = -1;

        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var reader = gate.RunReadAsync(WorkspaceA, async _ =>
                {
                    entered.SetResult();
                    await release.Task;
                    reloadCountSeenByReaderAtExit = Volatile.Read(ref manager.ReloadCount);
                    return 0;
                }, owner);
                own(reader);
                await entered.Task;

                manager.MarkStale(WorkspaceA);
                var staleCall = gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(manager.IsStale(WorkspaceA)), owner);
                own(staleCall);

                Assert.IsFalse(staleCall.IsCompleted, "the stale invocation must queue behind the live reader.");
                Assert.AreEqual(0, Volatile.Read(ref manager.ReloadCount),
                    "auto-reload must not run (and retire the workspace/lease) while a gated reader is in flight.");

                release.SetResult();
                await reader;
                var staleSeenByAction = await staleCall;

                Assert.AreEqual(0, reloadCountSeenByReaderAtExit, "the reader must finish before any reload.");
                Assert.AreEqual(1, manager.ReloadCount);
                Assert.IsFalse(staleSeenByAction, "the stale invocation's action must observe the reloaded workspace.");
            },
            () => release.TrySetResult());
    }

    [TestMethod]
    public async Task ConcurrentStaleReaders_CollapseIntoOneReload()
    {
        var manager = new FakeGateWorkspaceManager();
        await using var gate = CreateAutoReloadGate(manager);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var reader = gate.RunReadAsync(WorkspaceA, async _ =>
                {
                    entered.SetResult();
                    await release.Task;
                    return 0;
                }, owner);
                own(reader);
                await entered.Task;

                manager.MarkStale(WorkspaceA);
                var first = gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), owner);
                own(first);
                var second = gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), owner);
                own(second);
                Assert.AreEqual(0, Volatile.Read(ref manager.ReloadCount));

                release.SetResult();
                await Task.WhenAll(reader, first, second);

                Assert.AreEqual(1, manager.ReloadCount, "the second stale caller must observe the first caller's reload under the writer lock.");
            },
            () => release.TrySetResult());
    }

    [TestMethod]
    public async Task StaleWriter_ReloadsUnderItsOwnWriterLock_AfterInFlightReader()
    {
        var manager = new FakeGateWorkspaceManager();
        await using var gate = CreateAutoReloadGate(manager);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var reader = gate.RunReadAsync(WorkspaceA, async _ =>
                {
                    entered.SetResult();
                    await release.Task;
                    return 0;
                }, owner);
                own(reader);
                await entered.Task;

                manager.MarkStale(WorkspaceA);
                var writer = gate.RunWriteAsync(WorkspaceA, _ => Task.FromResult(manager.IsStale(WorkspaceA)), owner);
                own(writer);
                Assert.AreEqual(0, Volatile.Read(ref manager.ReloadCount));

                release.SetResult();
                await reader;

                Assert.IsFalse(await writer);
                Assert.AreEqual(1, manager.ReloadCount);
            },
            () => release.TrySetResult());
    }

    [TestMethod]
    public async Task StaleNestedSameWorkspaceRead_SkipsWriterEscalation_AndDoesNotDeadlock()
    {
        var manager = new FakeGateWorkspaceManager();
        await using var gate = CreateAutoReloadGate(manager);

        var result = await RunStaleNestedReadAsync(
            gate, manager, (operation, timeout) => operation.WaitAsync(timeout));

        Assert.AreEqual(0, result.nested, "a nested read must not reload underneath its own outer reader.");
        Assert.AreEqual(0, result.reloadsWhileOuterHeld);
        Assert.IsTrue(manager.IsStale(WorkspaceA), "the workspace stays stale; the next top-level call reloads it.");

        await gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), CancellationToken.None);
        Assert.AreEqual(1, manager.ReloadCount);
    }

    [TestMethod]
    public async Task GateWaitTimeout_SettlesBeforeHelperReturns()
    {
        var manager = new FakeGateWorkspaceManager();
        await using var gate = CreateAutoReloadGate(manager);
        var clock = new FakeTimeProvider();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? realRead = null;
        try
        {
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => RunStaleNestedReadAsync(
                gate,
                manager,
                async (operation, timeout) =>
                {
                    realRead = operation;
                    var wait = operation.WaitAsync(timeout, clock);
                    await entered.Task.WaitAsync(guard.Token);
                    Assert.IsFalse(wait.IsCompleted);
                    clock.Advance(timeout);
                    await wait;
                },
                async ct =>
                {
                    entered.SetResult();
                    try { await release.Task.WaitAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        cancelled.SetResult();
                        throw;
                    }
                }));

            Assert.IsTrue(realRead!.IsCompleted, "The real nested read survived the test timeout.");
            Assert.IsTrue(cancelled.Task.IsCompleted, "The owner did not cancel the running callback.");
            Assert.IsTrue(await gate.RunWriteAsync(WorkspaceA, _ => Task.FromResult(true), guard.Token));
        }
        finally
        {
            release.TrySetResult();
            if (realRead is not null) await ObserveCompletionAsync(realRead);
        }
    }

    private static async Task<(int nested, int reloadsWhileOuterHeld)> RunStaleNestedReadAsync(
        WorkspaceExecutionGate gate,
        FakeGateWorkspaceManager manager,
        Func<Task, TimeSpan, Task> wait,
        Func<CancellationToken, Task>? holdNested = null)
    {
        (int nested, int reloadsWhileOuterHeld) result = default;
        await RunHeldGateOperationsAsync(async (owner, own) =>
        {
            var realRead = gate.RunReadAsync(WorkspaceA, async _ =>
            {
                manager.MarkStale(WorkspaceA);
                // Escalating here would wait for the writer lock while this outer reader is held.
                var nested = await gate.RunReadAsync(WorkspaceA, async ct =>
                {
                    if (holdNested is not null) await holdNested(ct);
                    return manager.ReloadCount;
                }, owner);
                return (nested, reloadsWhileOuterHeld: manager.ReloadCount);
            }, owner);
            own(realRead);
            await wait(realRead, TimeSpan.FromSeconds(30));
            result = await realRead;
        }, static () => { });
        return result;
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task GateDiagnosticTimeout_SettlesBothStartedOperations(bool waitForEntry) =>
        AssertGateDiagnosticAsync(waitForEntry, faultAfterCancellation: false);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task GateDiagnosticTimeout_PreservesOwnedCallbackFailure(bool waitForEntry) =>
        AssertGateDiagnosticAsync(waitForEntry, faultAfterCancellation: true);

    private static async Task AssertGateDiagnosticAsync(bool waitForEntry, bool faultAfterCancellation)
    {
        await using var gate = CreateGate();
        var clock = new FakeTimeProvider();
        var releaseHolder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var operations = new List<Task>();
        var cleanupFailure = new InvalidOperationException("The held callback failed during cleanup.");
        var probe = new GateScenarioProbe(
            operations.Add,
            Wait: async (operation, timeout) =>
            {
                var wait = operation.WaitAsync(timeout, clock);
                await secondEntered.Task.WaitAsync(guard.Token);
                Assert.IsFalse(wait.IsCompleted, "The real scenario must still be held when its watchdog fires.");
                clock.Advance(timeout);
                await wait;
            },
            HoldSecond: async ct =>
            {
                secondEntered.SetResult();
                try { await releaseSecond.Task.WaitAsync(ct); }
                catch (OperationCanceledException) when (faultAfterCancellation && ct.IsCancellationRequested)
                {
                    throw cleanupFailure;
                }
            });
        try
        {
            if (faultAfterCancellation)
            {
                var failure = await Assert.ThrowsExactlyAsync<AggregateException>(RunAsync);
                var errors = failure.Flatten().InnerExceptions;
                Assert.HasCount(2, errors);
                Assert.IsInstanceOfType<TimeoutException>(errors[0]);
                Assert.AreSame(cleanupFailure, errors[1]);
            }
            else
            {
                await Assert.ThrowsExactlyAsync<TimeoutException>(RunAsync);
            }

            Assert.HasCount(2, operations);
            Assert.IsTrue(operations.All(operation => operation.IsCompleted), "A gate operation survived its test watchdog.");
        }
        finally
        {
            releaseHolder.TrySetResult();
            releaseSecond.TrySetResult();
            foreach (var operation in operations) await ObserveCompletionAsync(operation);
        }

        Task RunAsync() => waitForEntry
            ? RunConcurrentReadScenarioAsync(gate, releaseHolder, probe)
            : RunIndependentWritesScenarioAsync(gate, releaseHolder, probe);
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    public async Task GateAssertionFailure_SettlesAllStartedOperations(int operationCount)
    {
        await using var gate = CreateGate();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await AssertScenarioFailureSettlesAsync(
            probe => RunQueuedWriterScenarioAsync(gate, release, probe), release, operationCount);
    }

    [TestMethod]
    public async Task GateBareReleaseFailure_SettlesHeldReader()
    {
        var clock = new FakeTimeProvider();
        var manager = new FakeGateWorkspaceManager();
        await using var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload, RequestTimeout = TimeSpan.FromSeconds(30) },
            manager,
            clock);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await AssertScenarioFailureSettlesAsync(
            probe => RunQueuedStaleReloadScenarioAsync(gate, manager, clock, release, probe), release, operationCount: 2);
    }

    [TestMethod]
    public async Task GateDelayedChildFailure_SettlesCapturedChild()
    {
        await using var gate = CreateGate();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await AssertScenarioFailureSettlesAsync(
            probe => RunDelayedChildScenarioAsync(gate, resume, probe), resume, operationCount: 1);
    }

    private static async Task AssertScenarioFailureSettlesAsync(
        Func<GateScenarioProbe, Task> run,
        TaskCompletionSource release,
        int operationCount)
    {
        var operations = new List<Task>();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var primary = new InvalidOperationException("Test failed before the scenario releases its operation.");
        var probe = new GateScenarioProbe(
            operations.Add,
            BeforeAssertion: actualCount =>
            {
                if (actualCount == operationCount) throw primary;
            });
        Task? scenario = null;
        try
        {
            scenario = run(probe);
            var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => scenario.WaitAsync(guard.Token));
            Assert.AreSame(primary, thrown);
            Assert.HasCount(operationCount, operations);
            Assert.IsTrue(operations.All(operation => operation.IsCompleted), "A real scenario operation survived the failed assertion.");
        }
        finally
        {
            release.TrySetResult();
            foreach (var operation in operations) await ObserveCompletionAsync(operation);
            if (scenario is not null) await ObserveCompletionAsync(scenario);
        }
    }

    private sealed record GateScenarioProbe(
        Action<Task> Observe,
        Func<Task, TimeSpan, Task>? Wait = null,
        Func<CancellationToken, Task>? HoldSecond = null,
        Action<int>? BeforeAssertion = null);

    private static Task WaitForScenarioAsync(Task task, TimeSpan timeout, GateScenarioProbe? probe) =>
        probe?.Wait is { } wait ? wait(task, timeout) : task.WaitAsync(timeout);

    private static async Task RunHeldGateOperationsAsync(
        Func<CancellationToken, Action<Task>, Task> body, Action release)
    {
        using var owner = new CancellationTokenSource();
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
            async () =>
            {
                var joins = tasks.Select<Task, Func<ValueTask>>(task => async () =>
                {
                    try { await task; }
                    catch (OperationCanceledException) when (task.IsCanceled && owner.IsCancellationRequested) { }
                    catch (Exception failure) when (ReferenceEquals(failure, primaryFailure)) { }
                }).ToArray();
                await CleanupFailureCollector.RunAsync("Failed to join test-owned gate operations.", joins);
            });
    }

    [TestMethod]
    public async Task StaleReloadQueuedBehindReader_IsBoundedByRequestTimeout_AndNeverReloads()
    {
        var clock = new FakeTimeProvider();
        var manager = new FakeGateWorkspaceManager();
        await using var gate = new WorkspaceExecutionGate(
            new ExecutionGateOptions { OnStale = StalenessPolicy.AutoReload, RequestTimeout = TimeSpan.FromSeconds(30) },
            manager,
            clock);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunQueuedStaleReloadScenarioAsync(gate, manager, clock, release, probe: null);
    }

    private static async Task RunQueuedStaleReloadScenarioAsync(
        WorkspaceExecutionGate gate, FakeGateWorkspaceManager manager, FakeTimeProvider clock, TaskCompletionSource release, GateScenarioProbe? probe)
    {
        // Liveness: a queued stale writer holds a throttle slot and blocks later readers of the
        // same workspace, exactly like any queued RunWriteAsync. The request timeout bounds it.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var reader = gate.RunReadAsync(WorkspaceA, async _ =>
                {
                    entered.SetResult();
                    await release.Task; // deliberately ignores the token: a long uncooperative reader
                    return 0;
                }, owner);
                own(reader);
                probe?.Observe(reader);
                await entered.Task;

                manager.MarkStale(WorkspaceA);
                var stale = gate.RunReadAsync(WorkspaceA, _ => Task.FromResult(0), owner);
                own(ObserveQueuedTimeoutAsync(stale));
                probe?.Observe(stale);
                clock.Advance(TimeSpan.FromSeconds(31));

                await Assert.ThrowsExactlyAsync<OperationTimeoutException>(() => stale);
                probe?.BeforeAssertion?.Invoke(2);
                Assert.AreEqual(0, manager.ReloadCount);

                // The timed-out waiter released its throttle slot and queue position.
                release.SetResult();
                await reader;
                await gate.RunReadAsync(WorkspaceB, _ => Task.FromResult(0), owner);
            },
            () => release.TrySetResult());

        static async Task ObserveQueuedTimeoutAsync(Task stale)
        {
            try { await stale; }
            catch (OperationTimeoutException) { /* This scenario expects the queued request to expire. */ }
        }
    }

    [TestMethod]
    public async Task LoadRestoreReload_WriterLockedReloader_WaitsForInFlightReader()
    {
        // workspace_load's restore reload may target an already-live session (path dedup) that
        // gated readers are using: only the reload itself takes the writer.
        var manager = new FakeGateWorkspaceManager();
        await using var gate = CreateAutoReloadGate(manager);
        var reloader = new RoslynMcp.Host.Stdio.Tools.WorkspaceTools.WriterLockedReloader(gate, manager);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHeldGateOperationsAsync(
            async (owner, own) =>
            {
                var reader = gate.RunReadAsync(WorkspaceA, async _ =>
                {
                    entered.SetResult();
                    await release.Task;
                    return 0;
                }, owner);
                own(reader);
                await entered.Task;

                var reload = reloader.ReloadAsync(WorkspaceA, owner);
                own(reload);
                Assert.IsFalse(reload.IsCompleted);
                Assert.AreEqual(0, Volatile.Read(ref manager.ReloadCount));

                release.SetResult();
                await reader;
                await reload;

                Assert.AreEqual(1, manager.ReloadCount);
            },
            () => release.TrySetResult());
    }

    private sealed class FakeGateWorkspaceManager : IWorkspaceManager
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _removed = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _stale = new();
        private readonly bool _containsAny;
        private readonly int _reloadDelayMs;
        private readonly FakeTimeProvider? _reloadClock;
        private readonly int _reloadAdvanceMs;

        public int ReloadCount;

        /// <summary>
        /// When true, <see cref="ReloadAsync"/> increments <see cref="ReloadCount"/>
        /// and then throws <see cref="KeyNotFoundException"/> — simulates the
        /// race where the workspace was closed between the stale check and the
        /// reload attempt. Used by the <c>dr-9-9-response-claims</c> regression.
        /// </summary>
        public bool ReloadThrowsKeyNotFound { get; set; }

        /// <summary>
        /// When true, <see cref="ReloadAsync"/> increments <see cref="ReloadCount"/> and throws
        /// <see cref="FileNotFoundException"/> — simulates a missing on-disk solution while the
        /// in-memory session is still registered (<c>workspace-close-missing-solution-on-disk</c>).
        /// </summary>
        public bool ReloadThrowsFileNotFound { get; set; }

        /// <param name="containsAny">When false, <see cref="ContainsWorkspace"/> always returns false.</param>
        /// <param name="reloadDelayMs">
        /// Real <see cref="Task.Delay(int, CancellationToken)"/> injected into <see cref="ReloadAsync"/>
        /// to simulate a slow workspace reload. Wall-clock based — prefer <paramref name="reloadClock"/>
        /// + <paramref name="reloadAdvanceMs"/> for deterministic timeout-budget tests.
        /// </param>
        /// <param name="reloadClock">
        /// When supplied (with a positive <paramref name="reloadAdvanceMs"/>), <see cref="ReloadAsync"/>
        /// advances this virtual clock instead of sleeping — letting timeout-budget tests verify the
        /// post-reload deadline reset without racing real timers under CI CPU contention.
        /// </param>
        /// <param name="reloadAdvanceMs">Virtual-clock advance applied during reload when <paramref name="reloadClock"/> is set.</param>
        public FakeGateWorkspaceManager(
            bool containsAny = true,
            int reloadDelayMs = 0,
            FakeTimeProvider? reloadClock = null,
            int reloadAdvanceMs = 0)
        {
            _containsAny = containsAny;
            _reloadDelayMs = reloadDelayMs;
            _reloadClock = reloadClock;
            _reloadAdvanceMs = reloadAdvanceMs;
        }

        public void RemoveWorkspace(string workspaceId) => _removed.TryAdd(workspaceId, 0);

        public void MarkStale(string workspaceId) => _stale.TryAdd(workspaceId, 0);

        public void ClearStaleFlag(string workspaceId) => _stale.TryRemove(workspaceId, out _);

        public event Action<string>? WorkspaceClosed { add { } remove { } }
        public event Action<string>? WorkspaceReloaded { add { } remove { } }

        public Task<WorkspaceStatusDto> LoadAsync(string path, EvictPolicy evictPolicy, CancellationToken ct) => throw new NotSupportedException();

        public async Task<WorkspaceStatusDto> ReloadAsync(string workspaceId, CancellationToken ct)
        {
            Interlocked.Increment(ref ReloadCount);
            if (ReloadThrowsKeyNotFound)
            {
                throw new KeyNotFoundException($"Workspace '{workspaceId}' was closed between the stale check and the reload attempt.");
            }

            if (ReloadThrowsFileNotFound)
            {
                throw new FileNotFoundException(
                    $"Workspace path was not found: {workspaceId}",
                    workspaceId);
            }

            if (_reloadClock is not null && _reloadAdvanceMs > 0)
            {
                // Deterministic: consume reload "budget" on the virtual clock instead of real time.
                _reloadClock.Advance(TimeSpan.FromMilliseconds(_reloadAdvanceMs));
            }
            else if (_reloadDelayMs > 0)
            {
                await Task.Delay(_reloadDelayMs, ct).ConfigureAwait(false);
            }

            ClearStaleFlag(workspaceId);
            return new WorkspaceStatusDto(
                WorkspaceId: workspaceId,
                LoadedPath: null,
                WorkspaceVersion: 1,
                SnapshotToken: $"{workspaceId}:1",
                LoadedAtUtc: DateTime.UtcNow,
                ProjectCount: 0,
                DocumentCount: 0,
                Projects: [],
                IsLoaded: true,
                IsStale: false,
                WorkspaceDiagnostics: []);
        }

        public bool ContainsWorkspace(string workspaceId)
        {
            if (!_containsAny) return false;
            return !_removed.ContainsKey(workspaceId);
        }

        public bool IsStale(string workspaceId) => _stale.ContainsKey(workspaceId);

        public bool Close(string workspaceId) { _removed.TryAdd(workspaceId, 0); return true; }

        public IReadOnlyList<WorkspaceStatusDto> ListWorkspaces() => [];

        public WorkspaceStatusDto GetStatus(string workspaceId) => throw new NotSupportedException();
        public Task<WorkspaceStatusDto> GetStatusAsync(string workspaceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ProjectGraphDto GetProjectGraph(string workspaceId) => throw new NotSupportedException();
        public Task<IReadOnlyList<GeneratedDocumentDto>> GetSourceGeneratedDocumentsAsync(string workspaceId, string? projectName, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetSourceTextAsync(string workspaceId, string filePath, CancellationToken ct) => Task.FromResult<string?>(null);
        public int GetCurrentVersion(string workspaceId) => 1;
        public void RestoreVersion(string workspaceId, int version) { }
        public Microsoft.CodeAnalysis.Solution GetCurrentSolution(string workspaceId) => throw new NotSupportedException();
        public bool TryApplyChanges(string workspaceId, Microsoft.CodeAnalysis.Solution newSolution) => throw new NotSupportedException();
        public Microsoft.CodeAnalysis.Project? GetProject(string workspaceId, string projectNameOrPath) => null;
    }
}
