// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

// A title resets a counter after waiting on a label, then dispatches work that updates the counter. The reset is held
// behind the label, and the dispatch must take it in the stream instead of waiting for the GPU.
[Collection(SchedulingStateCollection.Name)]
public sealed class HeldWriteHandoverTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public HeldWriteHandoverTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    // A read takes the held value in the GPU copy only: the CPU still sees the old one until the label lands.
    [Fact]
    public void AGpuReadSeesAHeldWriteBeforeTheCpuDoes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var host = (ICommandStreamHost)presenter.Instance;
        var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
        var address = harness.MapBacked(0x20000, ReadWrite);
        var counter = address + 0x100;
        var label = address + 0x8000;
        harness.Write(counter, [9, 9, 9, 9]);

        var (owner, offset) = presenter.Run(() =>
        {
            Assert.True(host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Write32, 1, label, 1) { WaitForGpu = true }));
            Assert.True(host.TryReadDeferredLabel(0, label, 4, out _, out _));
            Assert.True(host.TryDeferOrderedWrite(0, counter, [7, 0, 0, 0]));

            var tick = harness.Scheduler.CurrentTick;
            var read = harness.Cache.ObtainBuffer(address, 0x200, isWritten: false, allowStream: false);
            Assert.Equal(tick, harness.Scheduler.CurrentTick);
            Assert.True(pending.HasQueue(0));
            Assert.False(harness.Cache.HasGpuDirtyBytes(counter, 4));
            Assert.Equal(0x09090909u, BinaryPrimitives.ReadUInt32LittleEndian(harness.Read(counter, 4)));
            harness.Scheduler.Finish();
            harness.Scheduler.RunCompletedOperations();
            return read;
        });

        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(harness.ReadBack(owner, offset + 0x100, 4)));
        Assert.Equal(0, pending.Count);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(harness.Read(label, 4)));
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(harness.Read(counter, 4)));
        harness.Shutdown();
    }

    // A shader that reads through a pointer uses the persistent copy without naming the bytes it reads, so a sweep or a
    // planned range has to leave the held value there, again after an upload of the page, without waiting for the GPU.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ADeviceAddressReadSeesAHeldWriteWithoutWaiting(bool sweep, bool uploadAfterwards)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var host = (ICommandStreamHost)presenter.Instance;
        var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
        var address = harness.MapBacked(0x20000, ReadWrite);
        var counter = address + 0x100;
        harness.Write(counter, [9, 9, 9, 9]);

        var owner = presenter.Run(() =>
        {
            void Prepare()
            {
                if (sweep) harness.Cache.PrepareBda([new GuestSpan(address, 0x20000)]);
                else harness.Cache.SynchronizeDeviceAddressRange(address, 0x4000);
            }

            var buffer = harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, 0x4000));
            Prepare();
            Assert.True(host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Write32, 1, address + 0x8000, 1) { WaitForGpu = true }));
            Assert.True(host.TryReadDeferredLabel(0, address + 0x8000, 4, out _, out _));
            Assert.True(host.TryDeferOrderedWrite(0, counter, [7, 0, 0, 0]));
            var tick = harness.Scheduler.CurrentTick;
            Prepare();
            if (uploadAfterwards)
            {
                // The CPU writes a neighbour: the page is uploaded again from memory that still holds the old counter.
                Assert.True(harness.Store.MarkCpuWrite(counter + 8, 4));
                harness.Write(counter + 8, [5, 0, 0, 0]);
                harness.Cache.NoteObservation();
                Prepare();
            }

            Assert.Equal(tick, harness.Scheduler.CurrentTick);
            Assert.True(pending.HasQueue(0));
            buffer = harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, 0x4000));
            return buffer;
        });

        // ReadBack is recorded after the preparation, before the held write reaches guest memory.
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(harness.ReadBack(owner, owner.Offset(counter), 4)));
        if (uploadAfterwards)
            Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(harness.ReadBack(owner, owner.Offset(counter + 8), 4)));
        harness.Shutdown();
        Assert.Equal(0, pending.Count);
    }

    // A resolve worker reads ahead of the stream, with stores that guest memory does not hold yet. A label added
    // elsewhere says nothing about those bytes, so the draw must stay on the worker; a label over them must not.
    [Fact]
    public void OnlyAPublicationOverTheBytesRejectsAWorkerRead()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var host = (ICommandStreamHost)presenter.Instance;
        var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
        var address = harness.MapBacked(0x20000, ReadWrite);
        presenter.Run(() =>
        {
            var reads = new ResolveReadLog();
            host.BeginWorkerResolve(1, reads);
            reads.Add(address, [1, 2, 3, 4]);
            host.EndWorkerResolve();

            var elsewhere = pending.AddAfterPending(0, address + 0x8000, 4, 1, requireCompletion: true)!;
            Assert.True(host.ValidateWorkerReads(reads));
            pending.Publish(elsewhere, static () => { });
            Assert.True(host.ValidateWorkerReads(reads));

            var over = pending.AddAfterPending(0, address, 4, 1, requireCompletion: true)!;
            Assert.False(host.ValidateWorkerReads(reads));
            // Once published, its value is in guest memory and the read is stale.
            pending.Publish(over, () => harness.Write(address, [1, 0, 0, 0]));
            Assert.False(host.ValidateWorkerReads(reads));
        });
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGpuWriteTakesAHeldWriteInStreamOrder(bool labelInRange)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var host = (ICommandStreamHost)presenter.Instance;
        var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
        var address = harness.MapBacked(0x20000, ReadWrite);
        var counter = address + 0x100;
        var label = labelInRange ? address + 0x120 : address + 0x8000;
        harness.Write(counter, [9, 9, 9, 9]);

        var owner = presenter.Run(() =>
        {
            Assert.True(host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Write32, 1, label, 1) { WaitForGpu = true }));
            Assert.True(host.TryReadDeferredLabel(0, label, 4, out var deferred, out var value));
            Assert.True(deferred);
            Assert.Equal(1ul, value);
            Assert.True(host.TryDeferOrderedWrite(0, counter, [7, 0, 0, 0]));

            var tick = harness.Scheduler.CurrentTick;
            var (buffer, _) = harness.Cache.ObtainBuffer(address, 0x200, isWritten: true);
            buffer.Fill(buffer.Offset(address + 0x180), 4, 0x55555555);
            // A label inside the written range still has to land first.
            Assert.Equal(labelInRange, harness.Scheduler.CurrentTick != tick);
            Assert.Equal(!labelInRange, pending.HasQueue(0));
            harness.Scheduler.Finish();
            harness.Scheduler.RunCompletedOperations();
            return buffer;
        });

        Assert.Equal(0, pending.Count);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(harness.Read(label, 4)));
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(harness.ReadBack(owner, owner.Offset(counter), 4)));
        // The GPU owns the counter: guest memory keeps its old bytes until a read downloads them.
        Assert.Equal(labelInRange ? 7u : 0x09090909u, BinaryPrimitives.ReadUInt32LittleEndian(harness.Read(counter, 4)));
        harness.Shutdown();
    }
}
