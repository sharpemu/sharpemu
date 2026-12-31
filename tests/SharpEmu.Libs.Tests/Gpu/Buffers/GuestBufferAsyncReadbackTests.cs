// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.Tests.VideoOut;
using Silk.NET.Vulkan;
using Xunit;
using ReadbackSource = SharpEmu.HLE.GuestMemory.GuestMemoryProfile.ReadbackSource;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferAsyncReadbackTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan = fixture.Vulkan;

    private static void Attach(CacheHarness harness, HeadlessVulkan vulkan, bool eagerReadbacks = true)
    {
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(vulkan.DeviceInfo, harness.Scheduler, vulkan.ReadbackQueue, vulkan.QueueFamily, harness.Scheduler.QueueGate);
        harness.Cache.EagerReadbacksEnabled = eagerReadbacks;
    }

    private static void Detach(CacheHarness harness) => harness.Worker.Run(() =>
    {
        harness.Cache.Shutdown();
        harness.Cache.AsyncReadback?.Dispose();
        harness.Cache.AsyncReadback = null;
    });

    [Fact]
    public unsafe void AnInFlightReadbackOrdersOnlyOverlappingWrites()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var vulkan = _vulkan;
        using var harness = new CacheHarness(vulkan);
        using var fatal = new FatalScope();
        using var readback = new VulkanAsyncReadback(vulkan.DeviceInfo, harness.Scheduler, vulkan.ReadbackQueue, vulkan.QueueFamily, harness.Scheduler.QueueGate);
        var address = harness.MapBacked(0x10000, ReadWrite);

        harness.Worker.Run(() =>
        {
            var scheduler = harness.Scheduler;
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false);
            buffer.Fill(offset, 8192, 0x11223344);
            var writer = scheduler.Flush();
            scheduler.Wait(writer);

            var gate = vulkan.CreateTimelineSemaphore();
            VulkanAsyncReadback.Ticket? ticket = null;
            var snapshot = new uint[1024];
            try
            {
                // Hold the transfer queue before the readback so the test can inspect the actual
                // graphics submits even on a driver that would otherwise finish the read immediately.
                var hold = new SemaphoreSubmitInfo
                {
                    SType = StructureType.SemaphoreSubmitInfo, Semaphore = new(gate), Value = 1,
                    StageMask = PipelineStageFlags2.AllCommandsBit,
                };
                var submit = new SubmitInfo2
                {
                    SType = StructureType.SubmitInfo2, WaitSemaphoreInfoCount = 1, PWaitSemaphoreInfos = &hold,
                };
                Assert.Equal(Result.Success, vulkan.Vk.QueueSubmit2(vulkan.ReadbackQueue, 1, &submit, default));
                var pieces = Enumerable.Range(1, snapshot.Length).Select(i => new ReadbackPiece(buffer, offset + (ulong)i * 4, 4)).ToArray();
                pieces[0] = new ReadbackPiece(buffer, offset, 4);
                var before = GC.GetAllocatedBytesForCurrentThread();
                Assert.True(readback.TryBegin(pieces, writer, out ticket));
                Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 32 * pieces.Length);
                Assert.False(readback.IsComplete(ticket!));

                buffer.Fill(offset + 4, 4, 0x55667788);
                var disjoint = scheduler.FlushDeferred([]);
                scheduler.EnsureSubmitted(disjoint);
                Assert.Empty(harness.Worker.Device.LastSubmitWaitTicks);
                if (vulkan.ReadbackQueue.Handle != vulkan.Queue.Handle)
                {
                    var timeline = new Silk.NET.Vulkan.Semaphore(scheduler.Timeline.Handle);
                    var wait = new SemaphoreWaitInfo
                    {
                        SType = StructureType.SemaphoreWaitInfo, SemaphoreCount = 1, PSemaphores = &timeline, PValues = &disjoint,
                    };
                    Assert.Equal(Result.Success, vulkan.Vk.WaitSemaphores(vulkan.Device, &wait, 5_000_000_000));
                }

                buffer.Fill(offset, 4, 0x99AABBCC);
                var overlap = scheduler.FlushDeferred([]);
                scheduler.EnsureSubmitted(overlap);
                Assert.Equal(new[] { ticket!.Value }, harness.Worker.Device.LastSubmitWaitTicks);
                Assert.True(vulkan.ReadSemaphore(scheduler.Timeline.Handle) < overlap);
            }
            finally
            {
                var signal = new SemaphoreSignalInfo { SType = StructureType.SemaphoreSignalInfo, Semaphore = new(gate), Value = 1 };
                Assert.Equal(Result.Success, vulkan.Vk.SignalSemaphore(vulkan.Device, &signal));
                if (ticket is not null)
                {
                    readback.Wait(ticket);
                    readback.Complete(ticket, (index, bytes) => snapshot[index] = BitConverter.ToUInt32(bytes));
                }
                scheduler.Finish();
                vulkan.DestroySemaphore(gate);
            }

            Assert.All(snapshot, word => Assert.Equal(0x11223344u, word));
        });
        harness.Shutdown();
    }

    // Every slot a burst used keeps the staging of its largest copy, and the copies after it take only the first slots.
    [Fact]
    public void ABurstOfReadbacksGivesItsHostMemoryBack()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var readback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily, harness.Scheduler.QueueGate);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false);
            buffer.Fill(offset, 4, 0x11223344);
            var writer = harness.Scheduler.Flush();

            void Read(int copies)
            {
                var tickets = new List<VulkanAsyncReadback.Ticket>();
                for (var index = 0; index < copies; index++)
                {
                    Assert.True(readback.TryBegin([new ReadbackPiece(buffer, offset, 4)], writer, out var ticket));
                    tickets.Add(ticket!);
                }

                foreach (var ticket in tickets)
                {
                    var word = 0u;
                    readback.Wait(ticket);
                    readback.Complete(ticket, (_, bytes) => word = BitConverter.ToUInt32(bytes));
                    Assert.Equal(0x11223344u, word);
                }
            }

            var before = _vulkan.DeviceInfo.LiveAllocations;
            Read(6);
            Assert.Equal(before + 6, _vulkan.DeviceInfo.LiveAllocations);
            readback.TrimIdleStaging(Environment.TickCount64);
            Assert.Equal(before + 6, _vulkan.DeviceInfo.LiveAllocations);
            readback.TrimIdleStaging(Environment.TickCount64 + VulkanAsyncReadback.StagingIdleMilliseconds);
            Assert.Equal(before, _vulkan.DeviceInfo.LiveAllocations);
            Read(2);
        });
        harness.Shutdown();
    }

    // The driver can hold a submit for a while. The thread that begins a readback goes on, and the copy still sees what was written before it.
    [Fact]
    public void AReadbackDoesNotHoldItsThreadForTheSubmit()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var readback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily, harness.Scheduler.QueueGate);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var (piece, writer) = harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false);
            buffer.Fill(offset, 4, 0x11223344);
            return (new ReadbackPiece(buffer, offset, 4), harness.Scheduler.Flush());
        });
        VulkanAsyncReadback.Ticket? ticket = null;
        var beginner = new Thread(() => harness.Worker.Run(() => readback.TryBegin([piece], writer, out ticket))) { IsBackground = true };
        bool passed;
        lock (harness.Scheduler.QueueGate)
        {
            beginner.Start();
            passed = beginner.Join(5000);
        }

        beginner.Join();
        var value = 0u;
        readback.Wait(ticket!);
        readback.Complete(ticket!, (_, bytes) => value = BitConverter.ToUInt32(bytes));
        Assert.True(passed);
        Assert.Equal(0x11223344u, value);
        harness.Shutdown();
    }

    // Vulkan lets nobody submit to any queue while the presenter waits for the whole device.
    [Fact]
    public void AWaitForTheDeviceKeepsReadbacksOut()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_queueGate", new object());
        using var readback = new VulkanAsyncReadback(_vulkan.DeviceInfo, presenter.Harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily);
        presenter.Harness.Cache.AsyncReadback = readback;
        var device = new Thread(() => presenter.InvokeMethod("WaitForDevice")) { IsBackground = true };
        bool early;
        lock (readback.QueueGate)
        {
            device.Start();
            early = device.Join(200);
        }

        device.Join();
        presenter.Harness.Cache.AsyncReadback = null;
        Assert.False(early);
        presenter.Harness.Shutdown();
    }

    // Only the reader waits for the submits of the bytes it reads and of the copy.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGuestReadHoldsTheQueueThreadForNoSubmit(bool deferred)
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        Attach(harness, _vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x100, isWritten: true);
            buffer.Fill(offset, 0x100, 0x11223344);
            if (deferred) harness.Scheduler.FlushDeferred([]);
        });
        var landed = false;
        var reader = new Thread(() => landed = harness.Cache.DownloadToCpu(address + 8, 4)) { IsBackground = true };
        var other = new Thread(() => harness.Worker.Run(static () => { })) { IsBackground = true };
        var limit = TimeSpan.FromSeconds(30);
        var begun = Interlocked.Read(ref GuestBufferCache.ReadbacksStarted);
        bool passed;
        lock (harness.Scheduler.QueueGate)
        {
            reader.Start();
            passed = SpinWait.SpinUntil(() => Interlocked.Read(ref GuestBufferCache.ReadbacksStarted) != begun, limit);
            other.Start();
            passed &= other.Join(limit) && reader.IsAlive;
        }

        other.Join();
        reader.Join();
        Assert.True(passed);
        Assert.True(landed);
        Assert.Equal(0x11223344u, BitConverter.ToUInt32(harness.Read(address + 8, 4)));
        Detach(harness);
        harness.Shutdown();
    }

    [Fact]
    public void AGuestReadWaitsOffTheQueueThreadAndLandsTheGpuBytes()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x100, isWritten: true);
            buffer.Fill(offset, 0x100, 0x11223344);
        });
        Assert.True(harness.Cache.HasGpuDirtyBytes(address, 0x100));

        Assert.True(harness.Cache.DownloadToCpu(address + 8, 4));

        Assert.False(harness.Cache.HasGpuDirtyBytes(address, 0x100));
        Assert.Equal((1L, 0L), (harness.Cache.PendingReadbacksApplied, harness.Cache.PendingReadbacksRetried));
        Assert.Equal(0x11223344u, BitConverter.ToUInt32(harness.Read(address + 0xF0, 4)));

        // Only the resident buffer has a store through an address before its report.
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false);
            buffer.Fill(offset, 12, 0x07070707);
            var bytes = new byte[12];
            Assert.True(harness.Cache.TryReadBehindGpuWork(address, bytes));
            Assert.All(bytes, value => Assert.Equal(7, value));
        });
        Detach(harness);
        harness.Shutdown();
    }

    // Threads that fault on one window before the first download lands share it, whether they read or write.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public unsafe void FaultsOnOneWindowShareItsDownload(bool isWrite)
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        var vulkan = _vulkan;
        using var harness = new CacheHarness(vulkan);
        using var fatal = new FatalScope();
        Attach(harness, vulkan, eagerReadbacks: false);
        const int faults = 4;
        const ulong stride = 0x4000;
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x10000, isWritten: true);
            buffer.Fill(offset, 0x10000, 0x11223344);
            harness.Scheduler.Finish();
        });

        var gate = vulkan.CreateTimelineSemaphore();
        using var release = new ManualResetEventSlim();
        try
        {
            // The first download cannot finish before every thread has asked.
            var hold = new SemaphoreSubmitInfo
            {
                SType = StructureType.SemaphoreSubmitInfo, Semaphore = new(gate), Value = 1, StageMask = PipelineStageFlags2.AllCommandsBit,
            };
            var submit = new SubmitInfo2 { SType = StructureType.SubmitInfo2, WaitSemaphoreInfoCount = 1, PWaitSemaphoreInfos = &hold };
            Assert.Equal(Result.Success, vulkan.Vk.QueueSubmit2(vulkan.ReadbackQueue, 1, &submit, default));
            var before = Interlocked.Read(ref GuestBufferCache.ReadbacksStarted);
            var blocked = TestThread.Run(() => harness.Worker.Run(() => release.Wait()));
            var threads = new Thread[faults];
            var results = new bool[faults];
            for (var index = 0; index < faults; index++)
            {
                var slot = index;
                threads[index] = new Thread(() =>
                {
                    var target = address + (ulong)slot * stride;
                    results[slot] = isWrite ? harness.Store.MarkCpuStore(target, 8) : harness.Cache.DownloadToCpu(target, 8);
                });
                threads[index].Start();
            }

            Thread.Sleep(200);
            release.Set();
            blocked.Join();
            Thread.Sleep(200);
            var signal = new SemaphoreSignalInfo { SType = StructureType.SemaphoreSignalInfo, Semaphore = new(gate), Value = 1 };
            Assert.Equal(Result.Success, vulkan.Vk.SignalSemaphore(vulkan.Device, &signal));
            foreach (var thread in threads) thread.Join();

            Assert.All(results, Assert.True);
            Assert.Equal(1, Interlocked.Read(ref GuestBufferCache.ReadbacksStarted) - before);
            for (var index = 0; index < faults; index++)
            {
                var target = address + (ulong)index * stride;
                Assert.False(harness.Cache.HasGpuDirtyBytes(target, 8));
                Assert.Equal(isWrite, harness.Cache.HasCpuDirtyPages(target, 8));
                Assert.Equal(0x11223344u, BitConverter.ToUInt32(harness.Read(target, 4)));
            }
        }
        finally
        {
            release.Set();
            Detach(harness);
            vulkan.DestroySemaphore(gate);
        }

        harness.Shutdown();
    }

    // An async readback waits only for the buffer's last recorded writer, and work recorded after it
    // can still reach the buffer. Collection must keep the buffer alive until that work completes:
    // destroying it at once let a later copy write into freed memory (ErrorDeviceLost, a write fault).
    [Fact]
    public void GarbageCollectorKeepsAnAsyncDownloadedBufferUntilSubmittedWorkCompletes()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var dirty = harness.MapBacked(0x10000, ReadWrite);
        var buffer = harness.Worker.Run(() =>
        {
            var (written, offset) = harness.Cache.ObtainBuffer(dirty, 0x100, isWritten: true);
            written.Fill(offset, 0x100, 0x0BADF00D);
            return written;
        });
        harness.Cache.SetCollectionThresholds(1, 1);
        harness.Worker.Run(() =>
        {
            harness.Cache.RunGarbageCollector();
            Assert.Equal(0, harness.Cache.BufferCount);
            Assert.NotEqual(0UL, buffer.Handle.Handle);
            harness.Scheduler.Finish();
        });
        Assert.Equal(0UL, buffer.Handle.Handle);
        Assert.Equal(0x0BADF00Du, BitConverter.ToUInt32(harness.Read(dirty + 0xFC, 4)));
        Detach(harness);
        harness.Shutdown();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void FirstGuestReadPublishesTheCurrentSizeAtEachFrameDistance(int frames)
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan, eagerReadbacks: false);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, new byte[8]);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 8, isWritten: true);
            buffer.Fill(offset, 4, 0x12345678);
            buffer.Fill(offset + 4, 4, 1);
            var writer = harness.Scheduler.CurrentTick;
            for (var index = 0; index < frames; index++)
                harness.Cache.FrameTicks.NoteFrameSubmitted(writer);
        });

        Assert.True(harness.Cache.DownloadToCpu(address, 8));
        Assert.Equal(0x112345678ul, BitConverter.ToUInt64(harness.Read(address, 8)));
        Assert.Equal((long)frames, harness.Cache.FrameTicks.LatestSubmittedFrame);
        Detach(harness);
        harness.Shutdown();
    }

    [Fact]
    public void AGuestReadCountsItsWaitAndTheFrameAgeOfItsWriter()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        GpuWrite(harness, address, 0x55667788);
        var lastTick = harness.Scheduler.CurrentTick;
        for (var frame = 0; frame < 3; frame++)
        {
            harness.Cache.FrameTicks.NoteFrameSubmitted(lastTick);
        }

        var reads = GuestBufferCache.GuestReadbacks.Total;
        var oldWriters = GuestBufferCache.GuestReadbackFrameAge[3].Total;

        Assert.True(harness.Cache.DownloadToCpu(address + 8, 4));

        Assert.True(GuestBufferCache.GuestReadbacks.Total > reads);
        Assert.True(GuestBufferCache.GuestReadbackFrameAge[3].Total > oldWriters);
        Assert.Equal(0x55667788u, BitConverter.ToUInt32(harness.Read(address + 8, 4)));
        Detach(harness);
        harness.Shutdown();
    }

    private static void GpuWrite(CacheHarness harness, ulong address, uint value, ulong size = 0x100) => harness.Worker.Run(() =>
    {
        var (buffer, offset) = harness.Cache.ObtainBuffer(address, size, isWritten: true);
        buffer.Fill(offset, size, value);
    });

    private static void QueueRead(CacheHarness harness, ulong address) => harness.Worker.Run(() =>
        Assert.True(harness.Cache.TrySynchronizeCpuRead(address, 4, ReadbackSource.ShaderResourceRead)));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RepeatedShaderWordsBringBackCurrentValuesAcrossBuffers(bool onQueue, bool wordOnly)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan, eagerReadbacks: false);
        var cache = harness.Cache;
        var first = harness.MapBacked(0x400000, ReadWrite);
        var second = first + 0x100000;
        var other = first + 0x200000;
        var cold = first + 0x300000;
        void ReadWord(ulong address)
        {
            if (onQueue) QueueRead(harness, address);
            else Assert.True(cache.TrySynchronizeCpuRead(address, 4, ReadbackSource.ShaderResourceRead));
        }

        try
        {
            GpuWrite(harness, second, 1);
            ReadWord(second + 12);
            GpuWrite(harness, other, 1);
            ReadWord(other + 32);
            GpuWrite(harness, second, 2);
            GpuWrite(harness, first, 2);
            ReadWord(first + 12);
            Assert.True(cache.HasGpuDirtyBytes(second + 12, 4));
            ReadWord(second + 12);

            GpuWrite(harness, first, 3);
            GpuWrite(harness, second, 3);
            Assert.True(cache.TrySynchronizeCpuRead(first + 12, 4, ReadbackSource.CommandMemoryRead));
            Assert.True(cache.HasGpuDirtyBytes(second + 12, 4));
            ReadWord(second + 12);

            for (uint frame = 4; frame <= 6; frame++)
            {
                GpuWrite(harness, first, frame);
                GpuWrite(harness, other, frame);
                GpuWrite(harness, cold, frame);
                if (wordOnly) GpuWrite(harness, second + 12, frame + 100, 4);
                else GpuWrite(harness, second, frame + 100);

                ReadWord(first + 12);
                Assert.False(cache.HasGpuDirtyBytes(second + 12, 4));
                Assert.Equal(frame + 100, BitConverter.ToUInt32(harness.ReadBacking(second + 12, 4)));
                Assert.Equal(wordOnly ? 3u : frame + 100, BitConverter.ToUInt32(harness.ReadBacking(second, 4)));
                Assert.True(cache.HasGpuDirtyBytes(other + 32, 4));
                Assert.True(cache.HasGpuDirtyBytes(cold + 12, 4));
            }

            GpuWrite(harness, second, 22);
            ReadWord(second + 12);
            Assert.Equal(22u, BitConverter.ToUInt32(harness.ReadBacking(second + 12, 4)));
        }
        finally
        {
            Detach(harness);
        }
        harness.Shutdown();
    }

    [Fact]
    public void ARepeatedShaderWordLeavesAnEarlierReadAheadForItsConsumer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var first = harness.MapBacked(0x200000, ReadWrite);
        var second = first + 0x100000;
        try
        {
            GpuWrite(harness, first, 1);
            QueueRead(harness, first);
            GpuWrite(harness, second, 1);
            QueueRead(harness, second);
            GpuWrite(harness, second, 2);
            SubmitBatch(harness);
            Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
            GpuWrite(harness, first, 3);
            QueueRead(harness, first);
            Assert.True(harness.Cache.HasGpuDirtyBytes(second, 4));
            QueueRead(harness, second);
            Assert.Equal(1, harness.Cache.EagerReadbacksUsed);
            Assert.Equal(2u, BitConverter.ToUInt32(harness.ReadBacking(second, 4)));
        }
        finally
        {
            Detach(harness);
        }
        harness.Shutdown();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AShaderWordDoesNotWaitForANewerWriterOrOverwriteAPublication(bool onQueue)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var cache = harness.Cache;
        var first = harness.MapBacked(0x500000, ReadWrite);
        var later = first + 0x100000;
        var before = first + 0x200000;
        var during = first + 0x300000;
        var partial = first + 0x400000;
        try
        {
            foreach (var address in new[] { first, later, before, during, partial })
            {
                GpuWrite(harness, address, 1);
                QueueRead(harness, address);
            }

            GpuWrite(harness, first, 2);
            GpuWrite(harness, before, 3);
            GpuWrite(harness, during, 4);
            GpuWrite(harness, partial + 4, 5, 4);

            // One publication is pending. Another and a later writer appear after the transfer was planned.
            GpuWrite(harness, later, 5);
            var owner = harness.Worker.Run(() => cache.MarkContents(later, 4).Buffer!);
            var writer = harness.Scheduler.CurrentTick;
            var submitted = false;
            cache.HasGuestPublication = (address, _) => address == before || (submitted && address == during);
            harness.Worker.PrepareSubmit += () =>
            {
                if (submitted) return;
                submitted = true;
                owner.HoldReadbacks(owner.Offset(later), 4, writer + 1);
            };
            if (onQueue) QueueRead(harness, first);
            else Assert.True(cache.TrySynchronizeCpuRead(first, 4, ReadbackSource.ShaderResourceRead));
            Assert.True(submitted);
            Assert.Equal(writer + 1, harness.Scheduler.CurrentTick);
            Assert.True(cache.HasGpuDirtyBytes(later, 4));
            Assert.True(cache.HasGpuDirtyBytes(before, 4));
            Assert.True(cache.HasGpuDirtyBytes(during, 4));
            Assert.True(cache.HasGpuDirtyBytes(partial + 4, 4));
            Assert.Equal(1u, BitConverter.ToUInt32(harness.ReadBacking(during, 4)));
            if (!onQueue && cache.WaitsForReadbacksOffQueue) Assert.Equal(2, cache.StalePiecesKept);
            cache.HasGuestPublication = null;

            GpuWrite(harness, first, 6);
            harness.Worker.Run(() => harness.Scheduler.Flush());
            GpuWrite(harness, later, 7);
            var tick = harness.Scheduler.CurrentTick;
            if (onQueue) QueueRead(harness, first);
            else Assert.True(cache.TrySynchronizeCpuRead(first, 4, ReadbackSource.ShaderResourceRead));
            Assert.Equal(tick, harness.Scheduler.CurrentTick);
            Assert.True(cache.HasGpuDirtyBytes(later, 4));
            QueueRead(harness, later);
            Assert.Equal(7u, BitConverter.ToUInt32(harness.ReadBacking(later, 4)));
        }
        finally
        {
            Detach(harness);
        }
        harness.Shutdown();
    }

    // The batch's GPU work completes before the hook runs: a read-ahead starts only once its writer has finished.
    private static void SubmitBatch(CacheHarness harness) => harness.Worker.Run(() =>
    {
        harness.Scheduler.Finish();
        harness.Cache.OnBatchSubmitted();
    });

    [Fact]
    public void AHotWindowIsReadAheadAfterTheNextGpuWrite()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        GpuWrite(harness, address, 0x01010101);
        QueueRead(harness, address);

        GpuWrite(harness, address, 0x02020202);
        SubmitBatch(harness);
        Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
        QueueRead(harness, address);

        Assert.Equal(1, harness.Cache.EagerReadbacksUsed);
        Assert.False(harness.Cache.HasGpuDirtyBytes(address, 0x100));
        Assert.Equal(0x02020202u, BitConverter.ToUInt32(harness.Read(address + 0x40, 4)));
        Detach(harness);
        harness.Shutdown();
    }

    // Eager readbacks are on by default. Disabled, a GPU write into a hot window starts none, and the next read still lands
    // the newest bytes through its own download.
    [Fact]
    public void AHotWindowIsNotReadAheadWhenEagerReadbacksAreDisabled()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Assert.True(harness.Cache.EagerReadbacksEnabled);
        Attach(harness, _vulkan, eagerReadbacks: false);
        var address = harness.MapBacked(0x10000, ReadWrite);
        GpuWrite(harness, address, 0x01010101);
        QueueRead(harness, address);

        GpuWrite(harness, address, 0x02020202);
        SubmitBatch(harness);
        Assert.Equal(0, harness.Cache.EagerReadbacksStarted);
        QueueRead(harness, address);

        Assert.False(harness.Cache.HasGpuDirtyBytes(address, 0x100));
        Assert.Equal(0x02020202u, BitConverter.ToUInt32(harness.Read(address + 0x40, 4)));
        Detach(harness);
        harness.Shutdown();
    }

    [Fact]
    public void AReadAheadOverwrittenBeforeItsReadIsNeverApplied()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        GpuWrite(harness, address, 0x01010101);
        QueueRead(harness, address);
        GpuWrite(harness, address, 0x02020202);
        SubmitBatch(harness);
        Assert.Equal(1, harness.Cache.EagerReadbacksStarted);

        GpuWrite(harness, address, 0x03030303);
        QueueRead(harness, address);

        Assert.Equal(0, harness.Cache.EagerReadbacksUsed);
        Assert.False(harness.Cache.HasGpuDirtyBytes(address, 0x100));
        Assert.Equal(0x03030303u, BitConverter.ToUInt32(harness.Read(address + 0x40, 4)));
        Detach(harness);
        harness.Shutdown();
    }

    [Fact]
    public void AWindowWhoseReadAheadsKeepGoingStaleStopsBeingReadAhead()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        GpuWrite(harness, address, 0x01010101);
        QueueRead(harness, address);

        GpuWrite(harness, address, 0x02020202);
        var value = 0x03030303u;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (harness.Cache.EagerReadbacksWasted < 3 && DateTime.UtcNow < deadline)
        {
            SubmitBatch(harness);
            GpuWrite(harness, address, value++);
        }

        Assert.Equal(3, harness.Cache.EagerReadbacksWasted);
        SubmitBatch(harness);
        var started = harness.Cache.EagerReadbacksStarted;
        GpuWrite(harness, address, 0x07070707);
        SubmitBatch(harness);
        SubmitBatch(harness);

        Assert.Equal(started, harness.Cache.EagerReadbacksStarted);
        QueueRead(harness, address);
        Assert.Equal(0x07070707u, BitConverter.ToUInt32(harness.Read(address + 0x40, 4)));
        Detach(harness);
        harness.Shutdown();
    }

    private static void CoverWithOneBuffer(CacheHarness harness, ulong address, ulong size) =>
        harness.Worker.Run(() => _ = harness.Cache.ObtainBuffer(address, size, isWritten: false));

    [Fact]
    public void AWriteElsewhereInTheBufferKeepsAReadAheadUsable()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        CoverWithOneBuffer(harness, address, 0x10000);
        GpuWrite(harness, address, 0x01010101);
        QueueRead(harness, address);
        GpuWrite(harness, address, 0x02020202);
        SubmitBatch(harness);
        Assert.Equal(1, harness.Cache.EagerReadbacksStarted);

        GpuWrite(harness, address + 0x8000, 0x07070707);
        QueueRead(harness, address);

        Assert.Equal(1, harness.Cache.EagerReadbacksUsed);
        Assert.Equal(0x02020202u, BitConverter.ToUInt32(harness.Read(address + 0x40, 4)));
        Assert.True(harness.Cache.HasGpuDirtyBytes(address + 0x8000, 0x100));
        Assert.True(harness.Cache.DownloadToCpu(address + 0x8000, 4));
        Assert.Equal(0x07070707u, BitConverter.ToUInt32(harness.Read(address + 0x8010, 4)));
        Detach(harness);
        harness.Shutdown();
    }

    [Fact]
    public void ANewerWriteKeepsOnlyItsOwnPieceProtected()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        CoverWithOneBuffer(harness, address, 0x10000);
        GpuWrite(harness, address, 0x01010101);
        GpuWrite(harness, address + 0x8000, 0x01010101);
        QueueRead(harness, address);
        GpuWrite(harness, address, 0x02020202);
        GpuWrite(harness, address + 0x8000, 0x02020202);
        SubmitBatch(harness);
        Assert.Equal(1, harness.Cache.EagerReadbacksStarted);

        GpuWrite(harness, address + 0x8000, 0x03030303);
        QueueRead(harness, address);

        Assert.Equal(1, harness.Cache.EagerReadbacksUsed);
        Assert.Equal(1, harness.Cache.StalePiecesKept);
        Assert.Equal(0x02020202u, BitConverter.ToUInt32(harness.Read(address + 0x40, 4)));
        Assert.True(harness.Cache.HasGpuDirtyBytes(address + 0x8000, 0x100));
        Assert.True(harness.Cache.MayHaveGpuDirtyPages(address + 0x8000, 0x100));
        Assert.True(harness.Cache.DownloadToCpu(address + 0x8000, 4));
        Assert.Equal(0x03030303u, BitConverter.ToUInt32(harness.Read(address + 0x8040, 4)));
        Detach(harness);
        harness.Shutdown();
    }

    [Fact]
    public void AGuestReadOffTheQueueIsReadAheadToo()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        GpuWrite(harness, address, 0x01010101);
        Assert.True(harness.Cache.DownloadToCpu(address, 4));

        GpuWrite(harness, address, 0x02020202);
        SubmitBatch(harness);
        Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
        Assert.True(harness.Cache.DownloadToCpu(address, 4));

        Assert.Equal(1, harness.Cache.EagerReadbacksUsed);
        Assert.Equal(0x02020202u, BitConverter.ToUInt32(harness.Read(address + 0x40, 4)));
        Detach(harness);
        harness.Shutdown();
    }

    [Fact]
    public void AWindowTheGuestWritesIsReadAheadToo()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        GpuWrite(harness, address, 0x01010101);
        Assert.True(harness.Store.MarkCpuWrite(address + 0x40, 8));

        GpuWrite(harness, address, 0x02020202);
        SubmitBatch(harness);
        Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
        Assert.True(harness.Store.MarkCpuWrite(address + 0x40, 8));

        Assert.Equal(1, harness.Cache.EagerReadbacksUsed);
        Assert.Equal(0x02020202u, BitConverter.ToUInt32(harness.Read(address + 0x80, 4)));
        Detach(harness);
        harness.Shutdown();
    }

    // Sixteen read-aheads run at a time; one more waits for a landing.
    [Fact]
    public void AReadAheadDeferredForASlotStartsLater()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        const ulong window = 0x80000;
        const int inFlight = 16;
        const int windows = inFlight + 1;
        var address = harness.MapBacked(window * windows, ReadWrite);
        for (var index = 0; index < windows; index++)
        {
            GpuWrite(harness, address + (ulong)index * window, 0x01010101);
            QueueRead(harness, address + (ulong)index * window);
        }

        for (var index = 0; index < windows; index++)
        {
            GpuWrite(harness, address + (ulong)index * window, 0x02020202);
        }

        SubmitBatch(harness);
        Assert.Equal(inFlight, harness.Cache.EagerReadbacksStarted);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (harness.Cache.EagerReadbacksStarted < windows && DateTime.UtcNow < deadline)
        {
            harness.Worker.Run(() => harness.Scheduler.Finish());
            Thread.Sleep(10);
            SubmitBatch(harness);
        }

        Assert.Equal(windows, harness.Cache.EagerReadbacksStarted);
        Detach(harness);
        harness.Shutdown();
    }

    [Fact]
    public void RepeatedGuestReadsReuseTheReadbackSlots()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        for (uint round = 0; round < 8; round++)
        {
            var value = 0xA0000000u + round;
            harness.Worker.Run(() =>
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x100, isWritten: true);
                buffer.Fill(offset, 0x100, value);
            });

            Assert.True(harness.Cache.DownloadToCpu(address, 4));
            Assert.Equal(value, BitConverter.ToUInt32(harness.Read(address + 0x80, 4)));
            Assert.False(harness.Cache.HasGpuDirtyBytes(address, 0x100));
            Assert.Equal(((long)round + 1, 0L), (harness.Cache.PendingReadbacksApplied, harness.Cache.PendingReadbacksRetried));
        }

        Detach(harness);
        harness.Shutdown();
    }
}
