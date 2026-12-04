// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Memory.GpuMemory;
using Xunit;
using Xunit.Abstractions;

namespace SharpEmu.Libs.Tests.VideoOut;

// The presenter reaches the dirty probe on the command thread only after HasPendingRangeAfter. With a fill or copy
// queued anywhere, that probe enters the command thread's write lock, under which the render thread applies queued
// stores and retires ranges. A render-thread section that makes the operand CPU-owned before it leaves the lock
// therefore precedes the presenter's dirty probe for any query that started after the section entered the lock.
[Collection(GpuMemoryStateCollection.Name)]
public sealed class PresenterQueuedRangeOrderingTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ADirtyToCleanTransitionUnderTheWriteLockPrecedesTheProducersDirtyProbe()
    {
        const ulong operand = 0x1200_0080, queued = 0x1300_0000;
        const int size = 20;
        using var guard = new PageGuard(new RecordingAddressSpace());
        var pages = new GuestPageTracker(guard);
        var ranges = new AvlSpanSet();
        var pending = new PendingGpuWrites();
        var host = PresenterProbeHost.Create(pages, ranges, pending);
        var command = PresenterProbeHost.AttachCommandThread(host);
        PresenterProbeHost.QueueRange(command, queued, 64);
        var writeLock = PresenterProbeHost.WriteLock(command);
        try
        {
            pages.ForEachUploadRange(operand, size, true, (_, _) => { }, () => { });
            pages.MarkGpuDirtyPages(operand, size);
            ranges.Add(operand, size);
            ranges.PublishChanges();
            // First query the dirty operand from outside the command thread.
            Assert.True(host.HasGpuWrittenCommandData(operand, size));

            using var started = new ManualResetEventSlim();
            Task<bool> reader;
            bool completedWhileHeld;
            Monitor.Enter(writeLock);
            try
            {
                reader = Task.Factory.StartNew(() =>
                {
                    PresenterProbeHost.BecomeProducer(command);
                    started.Set();
                    return host.HasGpuWrittenCommandData(operand, size);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
                completedWhileHeld = SpinWait.SpinUntil(() => reader.IsCompleted, TimeSpan.FromMilliseconds(500));
                // The section still holding the write lock makes the operand CPU-owned before it releases the lock.
                ranges.Remove(operand, size);
                ranges.PublishChanges();
                pages.ClearGpuDirtyPages(operand, size);
            }
            finally
            {
                Monitor.Exit(writeLock);
            }

            bool owned = await reader.WaitAsync(TimeSpan.FromSeconds(10));
            output.WriteLine($"completed while the write lock was held={completedWhileHeld}, reported GPU-written={owned}");
            Assert.False(completedWhileHeld);
            Assert.False(owned);
        }
        finally
        {
            pages.ClearGpuDirtyPages(operand, size);
            pages.UntrackMemory(operand, size);
        }
    }
}
