// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// A device-address sweep leaves its guest bytes to a helper thread and the render thread records on. The bytes must be in place
// before the commands that read them are submitted, and be the ones from before anything the stream writes later.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferSweepCopyTests : IClassFixture<HeadlessVulkanFixture>
{
    // Two pieces, and below ParallelSweepCopyBytes: the first upload of the buffer must not use the held helpers.
    private const ulong Size = 2 * GuestBufferCache.HandedSweepCopyBytes;
    private readonly HeadlessVulkan? _vulkan;

    public GuestBufferSweepCopyTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    // Guest reads of the copy helpers wait until they are released, or fail.
    private sealed class HeldMemory : ICpuMemory
    {
        public ICpuMemory Inner = null!;
        public Thread? Helper;
        public readonly ManualResetEventSlim Taken = new();
        public readonly ManualResetEventSlim Release = new();
        public bool FailFirstRead;

        public bool TryRead(ulong virtualAddress, Span<byte> destination)
        {
            if (Thread.CurrentThread.Name?.StartsWith("SharpEmu staging copy", StringComparison.Ordinal) == true)
            {
                Helper = Thread.CurrentThread;
                Taken.Set();
                if (!Release.Wait(15000)) throw new TimeoutException();
                if (FailFirstRead)
                {
                    FailFirstRead = false;
                    return false;
                }
            }

            return Inner.TryRead(virtualAddress, destination);
        }

        public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source) => Inner.TryWrite(virtualAddress, source);

        public bool CanRead(ulong virtualAddress, ulong size) => Inner.CanRead(virtualAddress, size);
    }

    private static byte[] Bytes(byte seed)
    {
        var bytes = new byte[Size];
        new System.Random(seed).NextBytes(bytes);
        return bytes;
    }

    // A registered buffer over dirty pages that hold Bytes(2), in a stream with a command thread.
    private static ulong Prepare(CacheHarness harness, out GpuBuffer buffer, out ulong offset)
    {
        harness.Cache.ObservationGated = true;
        var address = harness.MapBacked(Size, ReadWrite);
        harness.Write(address, Bytes(1));
        (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, Size, isWritten: false));
        Assert.True(harness.Store.MarkCpuWrite(address, Size));
        harness.Write(address, Bytes(2));
        return address;
    }

    private static HeldMemory Hold(HeadlessVulkan vulkan, out CacheHarness harness)
    {
        var held = new HeldMemory();
        harness = new CacheHarness(vulkan, guest: held);
        held.Inner = harness.Memory;
        return held;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task TheSubmissionWaitsForTheBytesAHelperStillCopies(bool deferred, bool readFails)
    {
        if (!GatePrerequisites.Ready(_vulkan) || Environment.ProcessorCount == 1) return;
        var held = Hold(_vulkan, out var harness);
        using var owned = harness;
        held.FailFirstRead = readFails;
        var address = Prepare(harness, out var buffer, out var offset);
        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, Size)]));
        Assert.True(held.Taken.Wait(10000));
        var tick = harness.Scheduler.CurrentTick;
        using var submitting = new ManualResetEventSlim();
        var submit = Task.Run(() => harness.Worker.Run(() =>
        {
            submitting.Set();
            if (deferred)
            {
                harness.Scheduler.FlushDeferred(default);
                harness.Scheduler.SubmitDeferred();
            }
            else harness.Scheduler.Finish();
        }));
        try
        {
            Assert.True(submitting.Wait(10000));
            Assert.False(SpinWait.SpinUntil(() => harness.Worker.Device.Log.Contains($"submit {tick}"), 150));
        }
        finally
        {
            held.Release.Set();
            await submit;
        }
        Assert.Contains($"submit {tick}", harness.Worker.Device.Log);
        Assert.Equal(Bytes(2), harness.ReadBack(buffer, offset, Size));
        harness.Shutdown();
    }

    [Fact]
    public void AStoreAfterProtectionClosesDirtiesThePageForTheNextUpload()
    {
        if (!GatePrerequisites.Ready(_vulkan) || Environment.ProcessorCount == 1) return;
        var held = Hold(_vulkan, out var harness);
        using var owned = harness;
        var address = Prepare(harness, out var buffer, out var offset);
        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, Size)]));
        try
        {
            Assert.True(held.Taken.Wait(10000));
            Assert.False(harness.Cache.HasCpuDirtyPages(address, Size));
            Assert.True(harness.Store.MarkCpuWrite(address, 4));
            harness.Write(address, [1, 2, 3, 4]);
            Assert.True(harness.Cache.HasCpuDirtyPages(address, 4));
        }
        finally
        {
            held.Release.Set();
        }
        harness.Worker.Run(() => harness.Cache.SynchronizeBuffersInRange(address, 4));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, harness.ReadBack(buffer, offset, 4));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingDuringACopyDrainsAndJoinsTheHelper(bool deviceLost)
    {
        if (!GatePrerequisites.Ready(_vulkan) || Environment.ProcessorCount == 1) return;
        var held = Hold(_vulkan, out var harness);
        using var owned = harness;
        var address = Prepare(harness, out _, out _);
        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, Size)]));
        Assert.True(held.Taken.Wait(10000));
        using var stopping = new ManualResetEventSlim();
        var stop = Task.Run(() =>
        {
            stopping.Set();
            if (deviceLost) harness.Worker.Run(harness.Cache.StopCopyWorkers);
            else harness.Shutdown();
        });
        try
        {
            Assert.True(stopping.Wait(10000));
            Assert.False(SpinWait.SpinUntil(() => stop.IsCompleted, 100));
        }
        finally
        {
            held.Release.Set();
            await stop;
        }
        Assert.False(held.Helper!.IsAlive);
    }

    // A reader recorded between the sweep and a store of the stream gets the bytes from before the store.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStoreOfTheStreamWaitsForTheBytesOfTheSweepBeforeIt(bool cacheWrites)
    {
        if (!GatePrerequisites.Ready(_vulkan) || Environment.ProcessorCount == 1) return;
        var held = Hold(_vulkan, out var harness);
        using var owned = harness;
        var address = Prepare(harness, out var buffer, out var offset);
        var seen = harness.Worker.Run(() =>
        {
            using var download = new GpuBuffer(_vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, Size);
            harness.Cache.PrepareBda([new GuestSpan(address, Size)]);
            Assert.True(held.Taken.Wait(TimeSpan.FromSeconds(10)));
            download.CopyFrom(harness.Scheduler.Current, buffer, offset, 0, Size, AccessFlags.MemoryWriteBit, AccessFlags.None,
                AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit, AccessFlags.HostReadBit);
            // The helper reads after this delay: without the wait the store below is what it finds.
            _ = Task.Delay(100).ContinueWith(_ => held.Release.Set(), TaskScheduler.Default);
            if (cacheWrites)
            {
                harness.Cache.WriteHostMemory(address, Bytes(3));
            }
            else
            {
                harness.Cache.NoteObservation();
                harness.Write(address, Bytes(3));
            }

            harness.Scheduler.Finish();
            download.Invalidate(0, Size);
            return download.Mapped[..(int)Size].ToArray();
        });
        Assert.Equal(Bytes(2), seen);
        harness.Shutdown();
    }

    // A GPU write after the sweep gives the swept pages to the GPU, and a guest thread reads them back while the helper still
    // copies them. The readback starts with the submission of that write, which ends the copy first, so its bytes never reach
    // guest memory under the helper.
    [Fact]
    public void AReadbackOfSweptPagesLandsAfterTheSweepsCopy()
    {
        if (!GatePrerequisites.Ready(_vulkan) || Environment.ProcessorCount == 1) return;
        var held = Hold(_vulkan, out var harness);
        using var owned = harness;
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily);
        var address = Prepare(harness, out var buffer, out var offset);
        var download = harness.Worker.Run(() =>
        {
            var copy = new GpuBuffer(_vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, Size);
            harness.Cache.PrepareBda([new GuestSpan(address, Size)]);
            Assert.True(held.Taken.Wait(TimeSpan.FromSeconds(10)));
            copy.CopyFrom(harness.Scheduler.Current, buffer, offset, 0, Size, AccessFlags.MemoryWriteBit, AccessFlags.None,
                AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit, AccessFlags.HostReadBit);
            var (written, at) = harness.Cache.ObtainBuffer(address, Size, isWritten: true);
            written.Fill(at, Size, 0x33333333);
            return copy;
        });
        var landed = false;
        var reader = new Thread(() => landed = harness.Cache.DownloadToCpu(address, 4));
        reader.Start();
        var early = reader.Join(300);
        var underTheHelper = harness.ReadBacking(address, (int)Size);
        held.Release.Set();
        reader.Join();
        var seen = harness.Worker.Run(() =>
        {
            harness.Scheduler.Finish();
            download.Invalidate(0, Size);
            var bytes = download.Mapped[..(int)Size].ToArray();
            download.Dispose();
            harness.Cache.Shutdown();
            harness.Cache.AsyncReadback.Dispose();
            harness.Cache.AsyncReadback = null;
            return bytes;
        });
        Assert.False(early);
        Assert.Equal(Bytes(2), underTheHelper);
        Assert.Equal(Bytes(2), seen);
        Assert.True(landed);
        Assert.Equal(0x33333333u, BitConverter.ToUInt32(harness.ReadBacking(address, 4)));
        harness.Shutdown();
    }
}
