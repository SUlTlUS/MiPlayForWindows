using System.Collections.Concurrent;
using System.Diagnostics;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using Xunit;

namespace DLNACast.Tests;

public sealed class MiPlaySessionVolumeCoordinatorTests
{
    [Fact]
    public async Task StartupFlush_NeverOverwritesNewerLiveZeroVolume()
    {
        var gate = new Lock();
        var coordinator = new MiPlaySessionVolumeCoordinator(gate);
        var owner = new object();
        var applied = new ConcurrentQueue<int>();
        var flushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen, owner, vol =>
        {
            if (vol == 70)
            {
                flushStarted.TrySetResult();
                releaseFlush.Task.Wait(TimeSpan.FromSeconds(5));
            }
            applied.Enqueue(vol);
        }));

        try
        {
            var pending = await coordinator.SetVolumeAsync(70, requireActiveOwner: false, CancellationToken.None);
            Assert.False(pending.Applied);

            var flushTask = coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);
            await flushStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var liveZeroTask = coordinator.SetVolumeAsync(0, requireActiveOwner: true, CancellationToken.None);
            releaseFlush.TrySetResult();

            await Task.WhenAll(flushTask, liveZeroTask).WaitAsync(TimeSpan.FromSeconds(5));

            var writes = applied.ToArray();
            Assert.NotEmpty(writes);
            Assert.Equal(0, writes[^1]);
            Assert.True(
                writes.SequenceEqual([70, 0]) || writes.SequenceEqual([0]),
                $"Unexpected write order: [{string.Join(", ", writes)}]");
        }
        finally
        {
            releaseFlush.TrySetResult();
            await coordinator.DetachAndDrainAsync(gen, owner);
            coordinator.CompleteSession(gen, sessionCts, sessionExited);
        }
    }

    [Fact]
    public async Task CancelledSuccessorWaitingOnIoGate_NeverVoidsValidPredecessorFlushOrLiveZero()
    {
        // Case 1: Pending 0% flush + cancelled live 88%
        {
            var gate = new Lock();
            var coordinator = new MiPlaySessionVolumeCoordinator(gate);
            var owner = new object();
            var applied = new ConcurrentQueue<int>();

            var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
            Assert.True(coordinator.TryAttachOwner(gen, owner, vol => applied.Enqueue(vol)));
            await coordinator.SetVolumeAsync(0, requireActiveOwner: false, CancellationToken.None);

            using var cancel88 = new CancellationTokenSource();
            Task flushTask;
            Task live88Task;
            lock (gate)
            {
                flushTask = coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);
                live88Task = coordinator.SetVolumeAsync(88, requireActiveOwner: true, cancel88.Token);
                cancel88.Cancel();
            }

            await flushTask;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => live88Task);
            Assert.Equal([0], applied.ToArray());

            await coordinator.DetachAndDrainAsync(gen, owner);
            coordinator.CompleteSession(gen, sessionCts, sessionExited);
        }

        // Case 2: Valid live 0% + cancelled live 88% queued behind it
        {
            var gate = new Lock();
            var coordinator = new MiPlaySessionVolumeCoordinator(gate);
            var owner = new object();
            var applied = new ConcurrentQueue<int>();

            var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
            Assert.True(coordinator.TryAttachOwner(gen, owner, vol => applied.Enqueue(vol)));
            await coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);

            using var cancel88 = new CancellationTokenSource();
            Task live0Task;
            Task live88Task;
            lock (gate)
            {
                live0Task = coordinator.SetVolumeAsync(0, requireActiveOwner: true, CancellationToken.None);
                live88Task = coordinator.SetVolumeAsync(88, requireActiveOwner: true, cancel88.Token);
                cancel88.Cancel();
            }

            await live0Task;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => live88Task);
            Assert.Equal([0], applied.ToArray());

            await coordinator.DetachAndDrainAsync(gen, owner);
            coordinator.CompleteSession(gen, sessionCts, sessionExited);
        }
    }

    [Fact]
    public async Task ConnectingPendingVolume_CancelledWhileWaitingForLockOrBeforeFlush_IsNotApplied()
    {
        // Case 1: Cancelled deterministically after passing initial entry check while waiting on _stateGate
        {
            var gate = new Lock();
            var coordinator = new MiPlaySessionVolumeCoordinator(gate);
            var owner = new object();
            var applied = new ConcurrentQueue<int>();
            using var reachedBeforeLock = new ManualResetEventSlim(false);
            coordinator.OnBeforeAcquireStateGateForSetVolume = () => reachedBeforeLock.Set();

            var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
            Assert.True(coordinator.TryAttachOwner(gen, owner, vol => applied.Enqueue(vol)));

            using var cancel74 = new CancellationTokenSource();
            Task pendingTask;
            lock (gate)
            {
                pendingTask = Task.Run(() => coordinator.SetVolumeAsync(74, requireActiveOwner: false, cancel74.Token));
                Assert.True(reachedBeforeLock.Wait(TimeSpan.FromSeconds(2)), "Worker never reached _stateGate wait point.");
                cancel74.Cancel();
            }

            coordinator.OnBeforeAcquireStateGateForSetVolume = null;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingTask);
            await coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);
            Assert.Empty(applied);

            await coordinator.DetachAndDrainAsync(gen, owner);
            coordinator.CompleteSession(gen, sessionCts, sessionExited);
        }

        // Case 2: Queued while connecting, then token cancelled before startup flush
        {
            var gate = new Lock();
            var coordinator = new MiPlaySessionVolumeCoordinator(gate);
            var owner = new object();
            var applied = new ConcurrentQueue<int>();

            var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
            Assert.True(coordinator.TryAttachOwner(gen, owner, vol => applied.Enqueue(vol)));

            using var cancel74 = new CancellationTokenSource();
            await coordinator.SetVolumeAsync(74, requireActiveOwner: false, cancel74.Token);
            cancel74.Cancel();

            await coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);
            Assert.Empty(applied);

            await coordinator.DetachAndDrainAsync(gen, owner);
            coordinator.CompleteSession(gen, sessionCts, sessionExited);
        }
    }

    [Fact]
    public async Task CancelledVolumeCall_WhileWaitingOnIoGate_NeverEntersNativeApply()
    {
        var gate = new Lock();
        var coordinator = new MiPlaySessionVolumeCoordinator(gate);
        var owner = new object();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new ConcurrentQueue<int>();

        var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen, owner, vol =>
        {
            if (vol == 40)
            {
                firstEntered.TrySetResult();
                releaseFirst.Task.Wait(TimeSpan.FromSeconds(5));
            }
            applied.Enqueue(vol);
        }));

        try
        {
            await coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);

            var firstTask = coordinator.SetVolumeAsync(40, requireActiveOwner: true, CancellationToken.None);
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            using var cancelSecond = new CancellationTokenSource();
            var secondTask = coordinator.SetVolumeAsync(85, requireActiveOwner: true, cancelSecond.Token);
            cancelSecond.Cancel();
            releaseFirst.TrySetResult();

            await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondTask);

            Assert.Equal([40], applied.ToArray());
        }
        finally
        {
            releaseFirst.TrySetResult();
            await coordinator.DetachAndDrainAsync(gen, owner);
            coordinator.CompleteSession(gen, sessionCts, sessionExited);
        }
    }

    [Fact]
    public async Task CloseAsync_HonorsTimeoutAndNeverResurrectsStreamingOrOverlapsStopWithApply()
    {
        var gate = new Lock();
        var coordinator = new MiPlaySessionVolumeCoordinator(gate);
        var owner = new object();
        var applyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inApply = 0;
        var overlappedStop = 0;

        var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen, owner, vol =>
        {
            Interlocked.Increment(ref inApply);
            try
            {
                applyEntered.TrySetResult();
                releaseApply.Task.Wait(TimeSpan.FromSeconds(5));
            }
            finally
            {
                Interlocked.Decrement(ref inApply);
            }
        }));

        Task? setVolTask = null;
        Task? ownerLoopTask = null;
        try
        {
            await coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);
            setVolTask = coordinator.SetVolumeAsync(60, requireActiveOwner: true, CancellationToken.None);
            await applyEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            ownerLoopTask = Task.Run(async () =>
            {
                try { await Task.Delay(Timeout.Infinite, sessionCts.Token); } catch (OperationCanceledException) { }
                await coordinator.DetachAndDrainAsync(gen, owner);
                if (Volatile.Read(ref inApply) > 0)
                {
                    Interlocked.Increment(ref overlappedStop);
                }
                coordinator.CompleteSession(gen, sessionCts, sessionExited);
            });

            using var tightTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.CloseAsync(tightTimeout.Token));
            Assert.True(coordinator.IsClosing);
            Assert.False(coordinator.IsStreaming);

            releaseApply.TrySetResult();
            await Task.WhenAll(setVolTask, ownerLoopTask).WaitAsync(TimeSpan.FromSeconds(5));
            await coordinator.CloseAsync(CancellationToken.None);

            Assert.Equal(0, Volatile.Read(ref overlappedStop));
        }
        finally
        {
            releaseApply.TrySetResult();
            if (ownerLoopTask is not null)
            {
                try { await ownerLoopTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
            if (setVolTask is not null)
            {
                try { await setVolTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
        }
    }

    [Fact]
    public async Task CloseAsync_HonorsTimeout_WhenStateGateIsHeldBySlowCaller()
    {
        var gate = new Lock();
        var coordinator = new MiPlaySessionVolumeCoordinator(gate);
        var owner = new object();
        var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen, owner, _ => { }));
        await coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);

        using var lockAcquired = new ManualResetEventSlim(false);
        using var releaseLock = new ManualResetEventSlim(false);
        var holderTask = Task.Run(() =>
        {
            lock (gate)
            {
                lockAcquired.Set();
                releaseLock.Wait(TimeSpan.FromSeconds(2));
            }
        });

        try
        {
            Assert.True(lockAcquired.Wait(TimeSpan.FromSeconds(2)));
            using var tightTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.CloseAsync(tightTimeout.Token));
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 200, $"CloseAsync exceeded 40 ms caller budget under held _stateGate ({sw.ElapsedMilliseconds} ms).");
            Assert.True(coordinator.IsClosing);
            Assert.False(coordinator.IsStreaming);
        }
        finally
        {
            releaseLock.Set();
            await holderTask.WaitAsync(TimeSpan.FromSeconds(2));
            await coordinator.DetachAndDrainAsync(gen, owner);
            coordinator.CompleteSession(gen, sessionCts, sessionExited);
        }

        // Next session generation must start cleanly and NOT be affected by the timed-out close of gen 1.
        var (gen2, cts2, exited2) = coordinator.PrepareSession(CancellationToken.None);
        var owner2 = new object();
        Assert.True(coordinator.TryAttachOwner(gen2, owner2, _ => { }));
        await coordinator.EnterStreamingAndFlushAsync(gen2, owner2, cts2.Token);
        Assert.True(coordinator.IsStreaming);
        Assert.False(coordinator.IsClosing);
        await coordinator.DetachAndDrainAsync(gen2, owner2);
        coordinator.CompleteSession(gen2, cts2, exited2);
    }

    [Fact]
    public async Task CloseAsync_HonorsTimeout_WhenCancellationCallbackBlocks()
    {
        var gate = new Lock();
        var coordinator = new MiPlaySessionVolumeCoordinator(gate);
        var owner = new object();
        var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen, owner, _ => { }));
        await coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);

        using var callbackEntered = new ManualResetEventSlim(false);
        using var releaseCallback = new ManualResetEventSlim(false);
        using var reg = sessionCts.Token.Register(() =>
        {
            callbackEntered.Set();
            releaseCallback.Wait(TimeSpan.FromSeconds(2));
        });

        try
        {
            using var tightTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.CloseAsync(tightTimeout.Token));
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 200, $"CloseAsync exceeded 40 ms caller budget with slow cancellation callback ({sw.ElapsedMilliseconds} ms).");
            Assert.True(coordinator.IsClosing);
            Assert.False(coordinator.IsStreaming);
            Assert.True(callbackEntered.Wait(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            releaseCallback.Set();
            await coordinator.DetachAndDrainAsync(gen, owner);
            coordinator.CompleteSession(gen, sessionCts, sessionExited);
        }
    }

    [Fact]
    public async Task CloseAsync_BeforeStreamingStarts_PreventsStreamingResurrection()
    {
        var gate = new Lock();
        var coordinator = new MiPlaySessionVolumeCoordinator(gate);
        var owner = new object();
        var applied = new ConcurrentQueue<int>();

        var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen, owner, vol => applied.Enqueue(vol)));
        await coordinator.SetVolumeAsync(55, requireActiveOwner: false, CancellationToken.None);

        var closeTask = coordinator.CloseAsync(CancellationToken.None);
        Assert.True(coordinator.IsClosing);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token));
        Assert.False(coordinator.IsStreaming);
        Assert.Empty(applied);

        await coordinator.DetachAndDrainAsync(gen, owner);
        coordinator.CompleteSession(gen, sessionCts, sessionExited);
        await closeTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task PrepareSession_RejectsOverlappingSessionUntilPriorSessionCompletes()
    {
        var gate = new Lock();
        var coordinator = new MiPlaySessionVolumeCoordinator(gate);
        var owner1 = new object();

        var (gen1, cts1, exited1) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen1, owner1, _ => { }));
        await coordinator.EnterStreamingAndFlushAsync(gen1, owner1, cts1.Token);

        Assert.Throws<InvalidOperationException>(() => coordinator.PrepareSession(CancellationToken.None));

        await coordinator.DetachAndDrainAsync(gen1, owner1);
        coordinator.CompleteSession(gen1, cts1, exited1);

        var (gen2, cts2, exited2) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(gen2 > gen1);
        await coordinator.DetachAndDrainAsync(gen2, owner1);
        coordinator.CompleteSession(gen2, cts2, exited2);
    }

    [Fact]
    public async Task StaleSessionGeneration_CannotClobberNewSessionStateOrNotifications()
    {
        var gate = new Lock();
        var coordinator = new MiPlaySessionVolumeCoordinator(gate);
        var owner1 = new object();
        var owner2 = new object();

        var (gen1, cts1, exited1) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen1, owner1, _ => { }));
        await coordinator.EnterStreamingAndFlushAsync(gen1, owner1, cts1.Token);
        await coordinator.DetachAndDrainAsync(gen1, owner1);
        coordinator.CompleteSession(gen1, cts1, exited1);

        var (gen2, cts2, exited2) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen2, owner2, _ => { }));
        await coordinator.EnterStreamingAndFlushAsync(gen2, owner2, cts2.Token);
        Assert.True(coordinator.IsStreaming);

        // Delayed/stale teardown and notification calls carrying gen1 must NOT affect session 2
        coordinator.MarkStopping(gen1);
        await coordinator.DetachAndDrainAsync(gen1, owner1);
        coordinator.CompleteSession(gen1, cts1, exited1);

        Assert.True(coordinator.IsStreaming);
        Assert.False(coordinator.IsClosing);
        Assert.False(coordinator.TryAdvanceNotifiedSequence(gen1, 999));

        await coordinator.DetachAndDrainAsync(gen2, owner2);
        coordinator.CompleteSession(gen2, cts2, exited2);
    }

    [Fact]
    public async Task SlowNativeVolumeIo_DoesNotBlockEngineGateReaders()
    {
        var engineGate = new Lock();
        var coordinator = new MiPlaySessionVolumeCoordinator(engineGate);
        var owner = new object();
        var ioStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseIo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen, owner, _ =>
        {
            ioStarted.TrySetResult();
            // Simulate a stalled speaker TCP control ack (e.g. OH2P 5-byte ack timeout or Wi-Fi jitter)
            releaseIo.Task.Wait(TimeSpan.FromSeconds(5));
        }));

        // Pre-warm reader thread so ThreadPool scheduling is excluded from the lock-read latency assertion.
        using var readerReady = new ManualResetEventSlim(false);
        using var startRead = new ManualResetEventSlim(false);
        using var readDone = new ManualResetEventSlim(false);
        long readElapsedMs = -1;
        var readerThread = new Thread(() =>
        {
            readerReady.Set();
            startRead.Wait();
            var sw = Stopwatch.StartNew();
            lock (engineGate)
            {
                _ = coordinator.IsStreaming;
            }
            sw.Stop();
            Volatile.Write(ref readElapsedMs, sw.ElapsedMilliseconds);
            readDone.Set();
        })
        { IsBackground = true };
        readerThread.Start();
        Assert.True(readerReady.Wait(TimeSpan.FromSeconds(2)));

        Task? slowSetTask = null;
        try
        {
            await coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);
            slowSetTask = coordinator.SetVolumeAsync(42, requireActiveOwner: true, CancellationToken.None);
            await ioStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            startRead.Set();
            Assert.True(readDone.Wait(TimeSpan.FromMilliseconds(100)), "_engineGate reader stalled > 100 ms during slow volume I/O.");
            Assert.True(Volatile.Read(ref readElapsedMs) < 100, $"_engineGate reader was stalled for {Volatile.Read(ref readElapsedMs)} ms.");

            releaseIo.TrySetResult();
            await slowSetTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseIo.TrySetResult();
            startRead.Set();
            readerThread.Join(TimeSpan.FromSeconds(2));
            if (slowSetTask is not null)
            {
                try { await slowSetTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
            await coordinator.DetachAndDrainAsync(gen, owner);
            coordinator.CompleteSession(gen, sessionCts, sessionExited);
        }
    }

    [Fact]
    public async Task VolumeNotifications_ReentrantTwoSubscribers_DeliverStrictlyInOrder()
    {
        var gate = new Lock();
        EventHandler<MiPlayReceiverVolumeChangedEventArgs>? handler = null;
        var coordinator = new MiPlaySessionVolumeCoordinator(gate, () => handler);
        var owner = new object();
        var writes = new ConcurrentQueue<int>();
        var sub1 = new ConcurrentQueue<int>();
        var sub2 = new ConcurrentQueue<int>();
        Task? reentrantTask = null;

        handler += (_, args) =>
        {
            sub1.Enqueue(args.Volume);
            if (args.Volume == 31)
            {
                reentrantTask = coordinator.SetVolumeAsync(32, requireActiveOwner: true, CancellationToken.None);
                reentrantTask.Wait(TimeSpan.FromSeconds(2));
            }
        };
        handler += (_, args) => sub2.Enqueue(args.Volume);

        var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen, owner, vol => writes.Enqueue(vol)));
        await coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);

        await coordinator.SetVolumeAsync(31, requireActiveOwner: true, CancellationToken.None);
        await coordinator.WaitForNotificationsDrainedAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        if (reentrantTask is not null)
        {
            await reentrantTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        await coordinator.WaitForNotificationsDrainedAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

        Assert.Equal([31, 32], writes.ToArray());
        Assert.Equal([31, 32], sub1.ToArray());
        Assert.Equal([31, 32], sub2.ToArray());

        await coordinator.DetachAndDrainAsync(gen, owner);
        coordinator.CompleteSession(gen, sessionCts, sessionExited);
    }

    [Fact]
    public async Task VolumeNotifications_SlowSubscriberAcrossGenerations_NeverInvertsOrLeaksStaleSession()
    {
        var gate = new Lock();
        EventHandler<MiPlayReceiverVolumeChangedEventArgs>? handler = null;
        var coordinator = new MiPlaySessionVolumeCoordinator(gate, () => handler);
        var ownerA = new object();
        var ownerB = new object();
        var writes = new ConcurrentQueue<int>();
        var sub1 = new ConcurrentQueue<int>();
        var sub2 = new ConcurrentQueue<int>();
        using var sub1BlockedOn70 = new ManualResetEventSlim(false);
        using var releaseSub1 = new ManualResetEventSlim(false);

        handler += (_, args) =>
        {
            sub1.Enqueue(args.Volume);
            if (args.Volume == 70)
            {
                sub1BlockedOn70.Set();
                releaseSub1.Wait(TimeSpan.FromSeconds(5));
            }
        };
        handler += (_, args) => sub2.Enqueue(args.Volume);

        try
        {
            // Session A writes 70 -> sub1 pauses mid-notification
            var (genA, ctsA, exitedA) = coordinator.PrepareSession(CancellationToken.None);
            Assert.True(coordinator.TryAttachOwner(genA, ownerA, vol => writes.Enqueue(vol)));
            await coordinator.EnterStreamingAndFlushAsync(genA, ownerA, ctsA.Token);
            await coordinator.SetVolumeAsync(70, requireActiveOwner: true, CancellationToken.None);
            Assert.True(sub1BlockedOn70.Wait(TimeSpan.FromSeconds(2)));

            // While sub1 is still blocked on Session A's 70, close & complete Session A, then start Session B and write 0
            await coordinator.DetachAndDrainAsync(genA, ownerA);
            coordinator.CompleteSession(genA, ctsA, exitedA);

            var (genB, ctsB, exitedB) = coordinator.PrepareSession(CancellationToken.None);
            Assert.True(coordinator.TryAttachOwner(genB, ownerB, vol => writes.Enqueue(vol)));
            await coordinator.EnterStreamingAndFlushAsync(genB, ownerB, ctsB.Token);
            await coordinator.SetVolumeAsync(0, requireActiveOwner: true, CancellationToken.None);

            // Release sub1: stale Session A (70) must be dropped before sub2, and Session B (0) delivered cleanly
            releaseSub1.Set();
            await coordinator.WaitForNotificationsDrainedAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

            Assert.Equal([70, 0], writes.ToArray());
            Assert.Equal([70, 0], sub1.ToArray());
            Assert.Equal([0], sub2.ToArray());

            await coordinator.DetachAndDrainAsync(genB, ownerB);
            coordinator.CompleteSession(genB, ctsB, exitedB);
        }
        finally
        {
            releaseSub1.Set();
        }
    }

    [Fact]
    public async Task VolumeNotifications_InFlightWriteCompletingAfterClose_IsNotDeliveredWhileClosing()
    {
        var gate = new Lock();
        EventHandler<MiPlayReceiverVolumeChangedEventArgs>? handler = null;
        var coordinator = new MiPlaySessionVolumeCoordinator(gate, () => handler);
        var owner = new object();
        var observed = new ConcurrentQueue<int>();
        handler += (_, args) => observed.Enqueue(args.Volume);

        var applyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen, owner, _ =>
        {
            applyEntered.TrySetResult();
            releaseApply.Task.Wait(TimeSpan.FromSeconds(5));
        }));

        try
        {
            await coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);
            var writeTask = coordinator.SetVolumeAsync(33, requireActiveOwner: true, CancellationToken.None);
            await applyEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var closeTask = coordinator.CloseAsync(CancellationToken.None);
            Assert.True(coordinator.IsClosing);
            releaseApply.TrySetResult();

            await writeTask.WaitAsync(TimeSpan.FromSeconds(5));
            await coordinator.DetachAndDrainAsync(gen, owner);
            coordinator.CompleteSession(gen, sessionCts, sessionExited);
            await closeTask.WaitAsync(TimeSpan.FromSeconds(2));
            await coordinator.WaitForNotificationsDrainedAsync(new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token);

            Assert.Empty(observed);
        }
        finally
        {
            releaseApply.TrySetResult();
        }
    }

    [Fact]
    public async Task VolumeNotifications_StartupFlushSubscriberCallingCloseSync_DoesNotDeadlock()
    {
        var gate = new Lock();
        EventHandler<MiPlayReceiverVolumeChangedEventArgs>? handler = null;
        var coordinator = new MiPlaySessionVolumeCoordinator(gate, () => handler);
        var owner = new object();
        var closeCompletedInCallback = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        handler += (_, _) =>
        {
            var finished = coordinator.CloseAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(2));
            closeCompletedInCallback.TrySetResult(finished);
        };

        var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(
            CancellationToken.None,
            initialPendingVolume: 45,
            initialPendingVolumeToken: CancellationToken.None);
        Assert.True(coordinator.TryAttachOwner(gen, owner, _ => { }));

        var ownerTask = Task.Run(async () =>
        {
            try
            {
                await coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);
                try { await Task.Delay(Timeout.Infinite, sessionCts.Token); } catch (OperationCanceledException) { }
            }
            finally
            {
                await coordinator.DetachAndDrainAsync(gen, owner);
                coordinator.CompleteSession(gen, sessionCts, sessionExited);
            }
        });

        Assert.True(await closeCompletedInCallback.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        await ownerTask.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task TransmitterStopAsync_BeforeReceiverReady_ClassifiesCooperativeCloseAsIdle()
    {
        var runner = new CooperativeCloseBeforeReadyRunner();
        await using var transmitter = new MiPlaySystemAudioTransmitter(runner);
        var request = MiPlayCastContractsTests.CreateRequest(
            new CaptureSelection.SystemMix("default", "Default output"));

        await transmitter.BeginStartAsync(request).WaitAsync(TimeSpan.FromSeconds(2));
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await transmitter.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(transmitter.IsActive);
        Assert.Equal(MiPlayCastState.Idle, transmitter.Diagnostics.State);
        Assert.Null(transmitter.Diagnostics.LastError);
    }

    [Fact]
    public async Task TransmitterStopAsync_WithInFlightConnectError_SettlesToIdleWhileUnstoppedFailureReportsError()
    {
        // Case 1: StopAsync requested while runner is in flight -> runner throws InvalidOperationException -> Idle (no Error)
        {
            var runner = new CooperativeCloseBeforeReadyRunner(throwOnClose: new InvalidOperationException("connect_control failed (-2)"));
            await using var transmitter = new MiPlaySystemAudioTransmitter(runner);
            var states = new ConcurrentQueue<MiPlayCastState>();
            transmitter.DiagnosticsChanged += (_, d) => states.Enqueue(d.State);
            var request = MiPlayCastContractsTests.CreateRequest(
                new CaptureSelection.SystemMix("default", "Default output"));

            await transmitter.BeginStartAsync(request).WaitAsync(TimeSpan.FromSeconds(2));
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await transmitter.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(MiPlayCastState.Idle, transmitter.Diagnostics.State);
            Assert.Null(transmitter.Diagnostics.LastError);
            Assert.DoesNotContain(MiPlayCastState.Error, states.ToArray());
        }

        // Case 2: No StopAsync called -> genuine startup failure must still surface Error + LastError
        {
            var runner = new CooperativeCloseBeforeReadyRunner(failImmediately: new InvalidOperationException("real connect failure"));
            await using var transmitter = new MiPlaySystemAudioTransmitter(runner);
            var request = MiPlayCastContractsTests.CreateRequest(
                new CaptureSelection.SystemMix("default", "Default output"));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => transmitter.StartAsync(request));
            Assert.Equal("real connect failure", ex.Message);
            Assert.Equal(MiPlayCastState.Error, transmitter.Diagnostics.State);
            Assert.Equal("real connect failure", transmitter.Diagnostics.LastError);
        }
    }

    [Fact]
    public async Task TransmitterReceiverVolumeChanged_IsolatesSubscriberExceptions()
    {
        var runner = new CooperativeCloseBeforeReadyRunner();
        await using var transmitter = new MiPlaySystemAudioTransmitter(runner);
        var request = MiPlayCastContractsTests.CreateRequest(
            new CaptureSelection.SystemMix("default", "Default output"));
        await transmitter.BeginStartAsync(request).WaitAsync(TimeSpan.FromSeconds(2));
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var secondObserved = -1;
        transmitter.ReceiverVolumeChanged += (_, _) => throw new InvalidOperationException("boom");
        transmitter.ReceiverVolumeChanged += (_, args) => secondObserved = args.Volume;

        runner.EmitVolume(63);

        Assert.Equal(63, secondObserved);
        await transmitter.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task TransmitterStartupVolumeHandoffFailure_NeverLeaksRunTaskOrAllowsConcurrentRestart()
    {
        var runner = new FailingPendingHandoffRunner();
        var transmitter = new MiPlaySystemAudioTransmitter(runner);
        var disposed = false;
        var request = MiPlayCastContractsTests.CreateRequest(
            new CaptureSelection.SystemMix("default", "Default output"));

        transmitter.DiagnosticsChanged += (_, diag) =>
        {
            if (diag.State == MiPlayCastState.Connecting)
            {
                transmitter.QueuePendingVolumeAsync(0, CancellationToken.None).GetAwaiter().GetResult();
            }
        };

        try
        {
            await transmitter.BeginStartAsync(request).WaitAsync(TimeSpan.FromSeconds(2));
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await runner.PendingHandoffAttempted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Handoff write threw IOException, yet the live RunAsync session must remain owned and active
            // (never abandoned into Error/Idle while running) and concurrent restart must be rejected.
            Assert.Equal(1, Volatile.Read(ref runner.ActiveRunCount));
            Assert.True(transmitter.IsActive);
            Assert.NotEqual(MiPlayCastState.Error, transmitter.Diagnostics.State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => transmitter.BeginStartAsync(request));

            // Stopping must cancel and await the live runTask to full completion with 0 leaked tasks.
            await transmitter.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, Volatile.Read(ref runner.ActiveRunCount));
            Assert.True(runner.LastRunObservedCancellation);
            Assert.Equal(MiPlayCastState.Idle, transmitter.Diagnostics.State);

            // Restarting after clean stop and disposing must also leave 0 leaked tasks.
            await transmitter.BeginStartAsync(request).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, Volatile.Read(ref runner.ActiveRunCount));
            await transmitter.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            disposed = true;
            Assert.Equal(0, Volatile.Read(ref runner.ActiveRunCount));
            Assert.Equal(2, Volatile.Read(ref runner.TotalRunsStarted));
        }
        finally
        {
            if (!disposed)
            {
                await transmitter.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
    }

    [Fact]
    public async Task ConcurrentVolumeCallsAndCooperativeClose_MaintainSingleOwnerAndMonotonicity()
    {
        var rng = new Random(20270102);

        for (var trial = 0; trial < 24; trial++)
        {
            const int pendingVol = 1;
            var callerVolumes = new[] { 10, 25, 40, 55, 70, 85 };
            // Pre-generate spin durations on the main thread so System.Random is never shared across threads.
            var spinCounts = new int[callerVolumes.Length + 1];
            for (var i = 0; i < spinCounts.Length; i++)
            {
                spinCounts[i] = rng.Next(200, 1500);
            }
            var queuePending = rng.Next(2) == 0;
            var cancelPending = queuePending && rng.Next(4) == 0;
            var callerCancelDelays = new int[callerVolumes.Length];
            for (var c = 0; c < callerVolumes.Length; c++)
            {
                callerCancelDelays[c] = rng.Next(3) == 0 ? rng.Next(0, 4) : -1;
            }
            var closeDelayMs = rng.Next(1, 6);

            var gate = new Lock();
            var coordinator = new MiPlaySessionVolumeCoordinator(gate);
            var owner = new object();
            var activeApplies = 0;
            var maxConcurrentApplies = 0;
            var ownerStopped = 0;
            var applyAfterStop = 0;
            var applyIndex = 0;
            var appliedValues = new ConcurrentQueue<int>();
            var returnedByVolume = new ConcurrentDictionary<int, long>();

            var (gen, sessionCts, sessionExited) = coordinator.PrepareSession(CancellationToken.None);
            Assert.True(coordinator.TryAttachOwner(gen, owner, vol =>
            {
                var current = Interlocked.Increment(ref activeApplies);
                int prevMax;
                do
                {
                    prevMax = Volatile.Read(ref maxConcurrentApplies);
                } while (current > prevMax && Interlocked.CompareExchange(ref maxConcurrentApplies, current, prevMax) != prevMax);

                try
                {
                    if (Volatile.Read(ref ownerStopped) != 0)
                    {
                        Interlocked.Increment(ref applyAfterStop);
                    }
                    var slot = Interlocked.Increment(ref applyIndex) - 1;
                    Thread.SpinWait(spinCounts[slot % spinCounts.Length]);
                    appliedValues.Enqueue(vol);
                }
                finally
                {
                    Interlocked.Decrement(ref activeApplies);
                }
            }));

            // Queue optional pre-stream pending volume
            using var pendingCts = new CancellationTokenSource();
            if (queuePending)
            {
                await coordinator.SetVolumeAsync(pendingVol, requireActiveOwner: false, pendingCts.Token);
                if (cancelPending)
                {
                    pendingCts.Cancel();
                }
            }

            var ownerTask = Task.Run(async () =>
            {
                try
                {
                    var flushRes = await coordinator.EnterStreamingAndFlushAsync(gen, owner, sessionCts.Token);
                    if (flushRes.Applied)
                    {
                        Assert.True(flushRes.Sequence > 0);
                        Assert.Equal(gen, flushRes.Generation);
                        Assert.True(returnedByVolume.TryAdd(flushRes.Volume, flushRes.Sequence));
                    }
                    try { await Task.Delay(Timeout.Infinite, sessionCts.Token); } catch (OperationCanceledException) { }
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    await coordinator.DetachAndDrainAsync(gen, owner);
                    Interlocked.Exchange(ref ownerStopped, 1);
                    coordinator.CompleteSession(gen, sessionCts, sessionExited);
                }
            });

            var callerTasks = new List<Task>();
            for (var c = 0; c < callerVolumes.Length; c++)
            {
                var target = callerVolumes[c];
                var cancelDelayMs = callerCancelDelays[c];
                callerTasks.Add(Task.Run(async () =>
                {
                    using var callCts = cancelDelayMs >= 0
                        ? new CancellationTokenSource(TimeSpan.FromMilliseconds(cancelDelayMs))
                        : new CancellationTokenSource();
                    try
                    {
                        var res = await coordinator.SetVolumeAsync(target, requireActiveOwner: false, callCts.Token);
                        if (res.Applied)
                        {
                            Assert.True(res.Sequence > 0);
                            Assert.Equal(gen, res.Generation);
                            Assert.True(returnedByVolume.TryAdd(res.Volume, res.Sequence));
                            _ = coordinator.TryAdvanceNotifiedSequence(res.Generation, res.Sequence);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }));
            }

            await Task.Delay(closeDelayMs);
            await coordinator.CloseAsync(CancellationToken.None);
            await Task.WhenAll(callerTasks);
            await ownerTask;

            var executed = appliedValues.ToArray();
            var allowedVolumes = new HashSet<int>(callerVolumes);
            if (queuePending && !cancelPending)
            {
                allowedVolumes.Add(pendingVol);
            }

            Assert.Equal(returnedByVolume.Count, executed.Length);
            Assert.Equal(executed.Length, executed.Distinct().Count());
            long prevExecutedSeq = 0;
            foreach (var vol in executed)
            {
                Assert.Contains(vol, allowedVolumes);
                Assert.True(returnedByVolume.TryGetValue(vol, out var seq), $"Trial {trial}: executed volume {vol} had no matching applied return.");
                Assert.True(
                    seq > prevExecutedSeq,
                    $"Trial {trial}: native apply order violated sequence monotonicity (prevSeq={prevExecutedSeq}, currSeq={seq}, executed=[{string.Join(", ", executed)}]).");
                prevExecutedSeq = seq;
            }

            Assert.True(maxConcurrentApplies <= 1, $"Trial {trial}: concurrent native applies observed ({maxConcurrentApplies}).");
            Assert.Equal(0, Volatile.Read(ref applyAfterStop));
            Assert.False(coordinator.IsStreaming);
        }
    }

    private sealed class CooperativeCloseBeforeReadyRunner(
        Exception? throwOnClose = null,
        Exception? failImmediately = null) :
        IMiPlaySystemAudioSessionRunner,
        IMiPlayPlaybackController,
        IMiPlayReceiverVolumeController
    {
        private readonly Lock _gate = new();
        private CancellationTokenSource? _sessionCts;
        private TaskCompletionSource? _exited;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ReceiverPaused => false;
        public int? ReceiverVolume => null;
        public event EventHandler<MiPlayReceiverVolumeChangedEventArgs>? ReceiverVolumeChanged;

        public void EmitVolume(int volume) =>
            ReceiverVolumeChanged?.Invoke(this, new MiPlayReceiverVolumeChangedEventArgs(volume));

        public Task PauseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResumeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task CloseAsync(CancellationToken cancellationToken = default)
        {
            CancellationTokenSource? cts;
            Task? exited;
            lock (_gate)
            {
                cts = _sessionCts;
                exited = _exited?.Task;
            }
            cts?.Cancel();
            if (exited is not null)
            {
                await exited.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public Task SetReceiverVolumeAsync(int volume, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action receiverReady,
            Action<MiPlayCastDiagnostics> report,
            CancellationToken cancellationToken)
        {
            if (failImmediately is not null)
            {
                throw failImmediately;
            }

            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _sessionCts = cts;
                _exited = exited;
            }
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (throwOnClose is not null)
            {
                throw throwOnClose;
            }
            finally
            {
                cts.Dispose();
                exited.TrySetResult();
            }
        }
    }

    private sealed class FailingPendingHandoffRunner :
        IMiPlaySystemAudioSessionRunner,
        IMiPlayPendingVolumeController
    {
        public int ActiveRunCount;
        public int TotalRunsStarted;
        public bool LastRunObservedCancellation { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PendingHandoffAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task QueuePendingVolumeAsync(int volume, CancellationToken cancellationToken = default)
        {
            PendingHandoffAttempted.TrySetResult();
            return Task.FromException(new IOException("simulated pending volume handoff failure"));
        }

        public async Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action receiverReady,
            Action<MiPlayCastDiagnostics> report,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref TotalRunsStarted);
            Interlocked.Increment(ref ActiveRunCount);
            LastRunObservedCancellation = false;
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                LastRunObservedCancellation = true;
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref ActiveRunCount);
            }
        }
    }
}
