// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GuestMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.Libs.Tests.Gpu.Scheduling.SchedulingTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferEagerReadbackTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan = fixture.Vulkan;

    // The pump leaves a read-ahead alone until its writer's tick completes, then starts it and lands it without a guest read.
    [Fact]
    public void AReadAheadWaitsForItsWriterAndLandsWithoutAGuestRead()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        try
        {
            var address = harness.MapBacked(0x10000, ReadWrite);
            GpuWrite(harness, address, 0x01010101);
            QueueRead(harness, address);

            GpuWrite(harness, address, 0x02020202);
            harness.Worker.Run(() => harness.Cache.PumpEagerReadbacks());
            Assert.Equal(0, harness.Cache.EagerReadbacksStarted);

            harness.Worker.Run(() => harness.Scheduler.Finish());
            Assert.True(WaitUntil(() =>
            {
                harness.Worker.Run(() => harness.Cache.PumpEagerReadbacks());
                return harness.Cache.EagerReadbacksStarted == 1;
            }));
            Assert.True(WaitUntil(() =>
            {
                harness.Worker.Run(() => harness.Cache.PumpEagerReadbacks());
                return !harness.Cache.HasGpuDirtyBytes(address, 0x100);
            }));

            Assert.Equal(0x02020202u, BitConverter.ToUInt32(harness.Read(address + 0x40, 4)));
        }
        finally
        {
            Detach(harness);
            harness.Shutdown();
        }
    }

    // A stream store beside a shader's bytes leaves the page to the GPU, so a guest read of the label waits for them. In a
    // page the guest reads they are read ahead once the shader is done, whatever tick the store's own copy is in.
    [Fact]
    public void AStoreBesideGpuBytesDoesNotDelayTheirReadAhead()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        try
        {
            var address = harness.MapBacked(0x10000, ReadWrite);
            GpuWrite(harness, address, 0x01010101);
            QueueRead(harness, address);

            GpuWrite(harness, address, 0x02020202);
            harness.Worker.Run(() => harness.Scheduler.Finish());
            harness.Worker.Run(() => Assert.True(harness.Cache.TryWriteOverGpuBytes(address + 0x200, BitConverter.GetBytes(7u))));
            Assert.Equal(HostPageProtection.NoAccess, harness.Protection(address));

            Assert.True(WaitUntil(() =>
            {
                harness.Worker.Run(() => harness.Cache.PumpEagerReadbacks());
                return !harness.Cache.HasGpuDirtyBytes(address, 0x100);
            }));
            Assert.NotEqual(HostPageProtection.NoAccess, harness.Protection(address));
            Assert.Equal(0x02020202u, BitConverter.ToUInt32(harness.Read(address + 0x40, 4)));
            Assert.Equal(7u, BitConverter.ToUInt32(harness.Read(address + 0x200, 4)));
        }
        finally
        {
            Detach(harness);
            harness.Shutdown();
        }
    }

    // Nor does a guest thread that faults on the page wait for the store's copy, which may not even be submitted yet.
    [Fact]
    public void AGuestReadOfAPageWithAStoreWaitsForTheShaderOnly()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        try
        {
            var address = harness.MapBacked(0x10000, ReadWrite);
            GpuWrite(harness, address, 0x02020202);
            harness.Worker.Run(() => harness.Scheduler.Flush());
            var recording = harness.Worker.Run(() =>
            {
                Assert.True(harness.Cache.TryWriteOverGpuBytes(address + 0x200, BitConverter.GetBytes(7u)));
                return harness.Scheduler.CurrentTick;
            });

            Assert.True(harness.Store.DownloadToCpu(address + 0x200, 8));

            Assert.Equal(recording, harness.Scheduler.CurrentTick);
            Assert.False(harness.Cache.HasGpuDirtyBytes(address, 0x100));
            Assert.Equal(0x02020202u, BitConverter.ToUInt32(harness.Read(address + 0x40, 4)));
            Assert.Equal(7u, BitConverter.ToUInt32(harness.Read(address + 0x200, 4)));
        }
        finally
        {
            Detach(harness);
            harness.Shutdown();
        }
    }

    // A label tells the guest that the work in front of it has run. A store through a device address in that work is not known before
    // its report, so the read that shows the label waits for it and takes no read-ahead from before.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AGuestReadOfAStoreHoldsTheUnreportedStoresInFrontOfIt(bool readAhead, bool published)
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        try
        {
            var address = harness.MapBacked(0x10000, ReadWrite);
            GpuWrite(harness, address, 0x01010101);
            if (readAhead) QueueRead(harness, address);
            GpuWrite(harness, address, 0x02020202);
            harness.Worker.Run(() =>
            {
                harness.Scheduler.Finish();
                if (readAhead) harness.Cache.PumpEagerReadbacks();
                Assert.Equal(readAhead ? 1 : 0, harness.Cache.EagerReadbacksStarted);
                var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x1000, isWritten: false);
                harness.StoreUnnoticed(buffer, offset + 0x40, 0x03030303);
                void Label() => Assert.True(harness.Cache.TryWriteOverGpuBytes(address + 0x200, BitConverter.GetBytes(7u)));
                if (published)
                {
                    harness.Scheduler.QueueMemoryPublication(Label);
                    harness.Scheduler.Finish();
                }
                else Label();
            });

            // The access faults again while the page is protected.
            Assert.True(WaitUntil(() => harness.Store.DownloadToCpu(address + 0x200, 8) && !harness.Cache.HasGpuDirtyBytes(address, 0x100)));

            Assert.Equal(7u, BitConverter.ToUInt32(harness.Read(address + 0x200, 4)));
            Assert.Equal(0x03030303u, BitConverter.ToUInt32(harness.Read(address + 0x40, 4)));
        }
        finally
        {
            Detach(harness);
            harness.Shutdown();
        }
    }

    // A small buffer has one hot entry: a write in another readback window of the same buffer still reads it ahead.
    [Fact]
    public void AWriteAnywhereInASmallHotBufferReadsItAhead()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        try
        {
            const ulong window = 0x80000;
            var mapping = harness.MapBacked(0x100000, ReadWrite);
            var boundary = (mapping + 0x4000 + window - 1) & ~(window - 1);
            var start = boundary - 0x4000;
            harness.Worker.Run(() => _ = harness.Cache.ObtainBuffer(start, 0x8000, isWritten: false));
            GpuWrite(harness, start, 0x01010101);
            QueueRead(harness, start);

            GpuWrite(harness, boundary, 0x02020202);
            SubmitBatchAfterItsWork(harness);
            Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
            QueueRead(harness, boundary);

            Assert.Equal(1, harness.Cache.EagerReadbacksUsed);
            Assert.Equal(0x02020202u, BitConverter.ToUInt32(harness.Read(boundary + 0x40, 4)));
        }
        finally
        {
            Detach(harness);
            harness.Shutdown();
        }
    }

    // A hot entry outlives a thousand batches without a read.
    [Fact]
    public void AHotWindowStaysHotAcrossManyBatches()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        Attach(harness, _vulkan);
        try
        {
            var address = harness.MapBacked(0x10000, ReadWrite);
            GpuWrite(harness, address, 0x01010101);
            QueueRead(harness, address);
            harness.Worker.Run(() =>
            {
                for (var batch = 0; batch < 1000; batch++)
                {
                    harness.Cache.OnBatchSubmitted();
                }
            });

            GpuWrite(harness, address, 0x02020202);
            SubmitBatchAfterItsWork(harness);
            Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
            QueueRead(harness, address);

            Assert.Equal(1, harness.Cache.EagerReadbacksUsed);
            Assert.Equal(0x02020202u, BitConverter.ToUInt32(harness.Read(address + 0x40, 4)));
        }
        finally
        {
            Detach(harness);
            harness.Shutdown();
        }
    }

    [Theory]
    [InlineData(240, 1)]
    [InlineData(4097, 0)]
    public void SubmitWaitsForTheWriterWhileTheWindowIsHot(int waitingSubmits, int starts)
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        Attach(harness, _vulkan);
        try
        {
            var address = harness.MapBacked(0x10000, ReadWrite);
            GpuWrite(harness, address, 1);
            QueueRead(harness, address);
            GpuWrite(harness, address, 2);
            harness.Worker.Run(() =>
            {
                for (var index = 0; index < waitingSubmits; index++) harness.Cache.OnBatchSubmitted();
            });
            Assert.Equal(0, harness.Cache.EagerReadbacksStarted);
            SubmitBatchAfterItsWork(harness);
            Assert.Equal(starts, harness.Cache.EagerReadbacksStarted);
            QueueRead(harness, address);
            Assert.Equal(2u, BitConverter.ToUInt32(harness.Read(address, 4)));
        }
        finally
        {
            Detach(harness);
            harness.Shutdown();
        }
    }

    [Fact]
    public void ALaterWriterOutsideTheReadbackWindowDoesNotDelayItsCompletedPieces()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        Attach(harness, _vulkan);
        try
        {
            const ulong size = 0x200000;
            var address = harness.MapBacked(size, ReadWrite);
            harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, isWritten: false));
            GpuWrite(harness, address, 1);
            QueueRead(harness, address);

            GpuWrite(harness, address, 2);
            harness.Worker.Run(() => harness.Scheduler.Finish());
            var other = address + size / 2;
            GpuWrite(harness, other, 3);
            harness.Worker.Run(() => harness.Cache.OnBatchSubmitted());
            Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
            QueueRead(harness, address);
            Assert.Equal(1, harness.Cache.EagerReadbacksUsed);
            Assert.Equal(2u, BitConverter.ToUInt32(harness.Read(address, 4)));
            Assert.True(harness.Cache.HasGpuDirtyBytes(other, 4));
            QueueRead(harness, other);
            Assert.Equal(3u, BitConverter.ToUInt32(harness.Read(other, 4)));
        }
        finally
        {
            Detach(harness);
            harness.Shutdown();
        }
    }

    [Theory]
    [InlineData("demand")]
    [InlineData("reserved tail")]
    [InlineData("overwrite")]
    [InlineData("replace")]
    [InlineData("unlanded ticket")]
    [InlineData("unpublished writer")]
    [InlineData("ordinary publication")]
    public void PrivateCaptureKeepsTheOriginalPublicationOrder(string schedule)
    {
        if (!GatePrerequisites.Ready(_vulkan) || _vulkan.DeviceInfo.MappedDeviceLocalBudget == 0) return;
        using var harness = new CacheHarness(_vulkan);
        Attach(harness, _vulkan);
        try
        {
            harness.Cache.AllocatesMappedBuffers = true;
            harness.Cache.MappedBudget = 1UL << 20;
            var address = harness.MapBacked(0x10000, ReadWrite);
            GpuWrite(harness, address, 1);
            var owner = harness.Worker.Run(() => harness.Cache.MarkContents(address, 4).Buffer);
            if (owner is not { IsCoherent: true, IsMapped: true }) return;
            QueueRead(harness, address);
            GpuWrite(harness, address, 2);
            harness.Worker.Run(() =>
            {
                harness.Cache.PumpEagerReadbacks();
                Assert.Equal(0, harness.Cache.MappedWindowsCaptured);
                var writer = harness.Scheduler.Flush();
                Assert.True(harness.Worker.Device.TryWaitTimeline(writer, out var failure), failure);
                Assert.True(harness.Scheduler.CompletedTick < writer);
                if (schedule == "reserved tail")
                {
                    var reservation = harness.Scheduler.FlushDeferred([]);
                    Assert.True(harness.Scheduler.Timeline.LastSubmittedTick < reservation);
                }
                harness.Cache.PumpEagerReadbacks();
                Assert.Equal(schedule == "reserved tail" ? 0 : 1, harness.Cache.MappedWindowsCaptured);
                harness.Cache.OnBatchSubmitted();
                harness.Cache.PumpEagerReadbacks();
                Assert.True(harness.Scheduler.CompletedTick < writer);
                Assert.Equal(0, harness.Cache.EagerReadbacksStarted);
                Assert.True(harness.Cache.HasGpuDirtyBytes(address, 4));
                Assert.Equal(1u, BitConverter.ToUInt32(harness.ReadBacking(address, 4)));
            });
            if (schedule == "overwrite") GpuWrite(harness, address, 3);
            if (schedule == "replace")
                harness.Worker.Run(() => Assert.NotSame(owner, harness.Cache.ObtainBuffer(address, 0xc000, false, allowStream: false).Buffer));
            if (schedule == "ordinary publication")
            {
                SubmitBatchAfterItsWork(harness);
                Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
                Assert.True(WaitUntil(() =>
                {
                    harness.Worker.Run(harness.Cache.PumpEagerReadbacks);
                    return !harness.Cache.HasGpuDirtyBytes(address, 4);
                }));
            }
            if (schedule == "unpublished writer") harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWriter());
            if (schedule == "unlanded ticket")
            {
                harness.Worker.Run(() =>
                {
                    var queue = harness.Cache.AsyncReadback!;
                    Assert.True(queue.TryBegin([new ReadbackPiece(owner, owner.Offset(address), 4)],
                        owner.LastGpuWriteTick, out var ticket));
                    queue.Wait(ticket!);
                    try
                    {
                        Assert.True(harness.Cache.TrySynchronizeCpuRead(address, 4));
                    }
                    finally
                    {
                        queue.Complete(ticket!, null);
                    }
                });
            }
            else
                QueueRead(harness, address);
            Assert.Equal(schedule == "demand" ? 1 : 0, harness.Cache.MappedWindowsConsumed);
            Assert.Equal(schedule == "overwrite" ? 3u : 2u, BitConverter.ToUInt32(harness.ReadBacking(address, 4)));
        }
        finally
        {
            Detach(harness);
            harness.Shutdown();
        }
    }

    [Theory]
    [InlineData(false, 128u, false, true)]
    [InlineData(true, 128u, false, false)]
    [InlineData(false, 256u, false, false)]
    [InlineData(false, 256u, true, true)]
    [InlineData(false, 260u, true, false)]
    public void DemandReadsTheLatestWriterOfACoherentMappedWindow(bool unpublishedDeviceWrite, uint size, bool finished, bool useMapping)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        if (_vulkan.DeviceInfo.MappedDeviceLocalBudget == 0) return;
        using var harness = new CacheHarness(_vulkan);
        Attach(harness, _vulkan);
        try
        {
            var address = harness.MapBacked(0x10000, ReadWrite);
            harness.Cache.AllocatesMappedBuffers = true;
            harness.Cache.MappedBudget = 1UL << 20;
            harness.Cache.EagerReadbacksEnabled = false;
            harness.Worker.Run(() =>
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(address, size, isWritten: true);
                buffer.Fill(offset, size, 1);
            });
            var before = Volatile.Read(ref GuestBufferCache.MappedDemandReadbacks);
            var coherent = harness.Worker.Run(() =>
            {
                var buffer = harness.Cache.MarkContents(address, 4).Buffer!;
                harness.Scheduler.Flush();
                if (unpublishedDeviceWrite) harness.Cache.NoteDeviceAddressWriter();
                return buffer.IsMapped && buffer.IsCoherent;
            });
            harness.Worker.Run(() =>
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(address, size, isWritten: true);
                buffer.Fill(offset, size, 2);
                if (finished) harness.Scheduler.Finish();
            });
            QueueRead(harness, address);
            Assert.Equal(2u, BitConverter.ToUInt32(harness.ReadBacking(address, 4)));
            Assert.Equal(2u, BitConverter.ToUInt32(harness.ReadBacking(address + size - 4, 4)));
            Assert.Equal(before + (coherent && useMapping ? 1 : 0), Volatile.Read(ref GuestBufferCache.MappedDemandReadbacks));
        }
        finally
        {
            Detach(harness);
            harness.Shutdown();
        }
    }

    [Fact]
    public void MappedDemandKeepsEarlierReadbackQueueTicketsOrdered()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        if (_vulkan.DeviceInfo.MappedDeviceLocalBudget == 0) return;
        using var harness = new CacheHarness(_vulkan);
        Attach(harness, _vulkan);
        try
        {
            harness.Cache.AllocatesMappedBuffers = true;
            harness.Cache.MappedBudget = 1UL << 20;
            var first = harness.MapBacked(0x10000, ReadWrite);
            var second = harness.MapBacked(0x10000, ReadWrite);
            GpuWrite(harness, first, 1);
            QueueRead(harness, first);
            GpuWrite(harness, first, 2);
            SubmitBatchAfterItsWork(harness);
            Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
            var before = Volatile.Read(ref GuestBufferCache.MappedDemandReadbacks);
            GpuWrite(harness, second, 3);
            QueueRead(harness, second);
            Assert.Equal(before, Volatile.Read(ref GuestBufferCache.MappedDemandReadbacks));
            Assert.Equal(3u, BitConverter.ToUInt32(harness.ReadBacking(second, 4)));
            Assert.True(harness.Cache.HasGpuDirtyBytes(first, 4));
            QueueRead(harness, first);
            Assert.Equal(2u, BitConverter.ToUInt32(harness.ReadBacking(first, 4)));
        }
        finally
        {
            Detach(harness);
            harness.Shutdown();
        }
    }

    private static void Attach(CacheHarness harness, HeadlessVulkan vulkan) =>
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(vulkan.DeviceInfo, harness.Scheduler, vulkan.ReadbackQueue, vulkan.QueueFamily, harness.Scheduler.QueueGate);

    private static void Detach(CacheHarness harness) => harness.Worker.Run(() =>
    {
        harness.Cache.Shutdown();
        harness.Cache.AsyncReadback?.Dispose();
        harness.Cache.AsyncReadback = null;
    });

    private static void GpuWrite(CacheHarness harness, ulong address, uint value) => harness.Worker.Run(() =>
    {
        var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x100, isWritten: true);
        buffer.Fill(offset, 0x100, value);
    });

    private static void QueueRead(CacheHarness harness, ulong address) => harness.Worker.Run(() =>
        Assert.True(harness.Cache.TrySynchronizeCpuRead(address, 4, GuestMemoryProfile.ReadbackSource.ShaderResourceRead)));

    private static void SubmitBatchAfterItsWork(CacheHarness harness) => harness.Worker.Run(() =>
    {
        harness.Scheduler.Finish();
        harness.Cache.OnBatchSubmitted();
    });
}
