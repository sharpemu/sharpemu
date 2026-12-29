// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class LandingBatchTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Counted = 1UL << 63;
    private const ulong Untouched = 0xEEEE_EEEE_EEEE_EEEE;

    private sealed class Sink(Action interrupt) : IEndOfPipeSink, IFlipSubmitter
    {
        public void TriggerInterrupt(int eventId, uint contextId) => interrupt();
        public void CompleteFlip(ulong requestId) => throw new NotSupportedException();
        public void WaitForSubmitSlot() => throw new NotSupportedException();
        public int SubmitFlipFromGpu(RecordingBuffer buffer, int handle, int index, int flipMode, long flipArg, out ulong requestId) => throw new NotSupportedException();
    }

    private void Run(Action<PresenterUnderTest, ulong> test)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.SetField("_supportsPreciseOcclusion", true);
        var harness = presenter.Harness;
        var memory = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        harness.Write(memory, [.. Enumerable.Repeat((byte)0xEE, 0x100)]);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            test(presenter, memory);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }

        harness.Shutdown();
    }

    // What is recorded here becomes visible with the submission that is open.
    private static void Land(PresenterUnderTest presenter, Action<ICommandStreamHost> record)
    {
        var scheduler = presenter.Harness.Scheduler;
        scheduler.QueueMemoryPublication(static () => { });
        record((ICommandStreamHost)presenter.Instance);
        scheduler.Flush();
        scheduler.Wait(scheduler.CurrentTick - 1);
        scheduler.RunCompletedOperations();
        Assert.Equal(0, presenter.GetField<PendingGuestPublications>("_guestPublications").Count);
    }

    private static ulong[] Words(PresenterUnderTest presenter, ulong address, int count) =>
        MemoryMarshal.Cast<byte, ulong>(presenter.Harness.ReadBacking(address, count * sizeof(ulong))).ToArray();

    // A held-back write lands right behind the dump it follows, so the next dump covers it. The interrupt finds the stores in front of it and none behind it.
    // What lies between the words of a dump stays.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoresOfOneBatchLandInTheirOrder(bool besideBytesOfTheCard) => Run((presenter, memory) =>
    {
        var harness = presenter.Harness;
        var label = memory + 0x4000;
        ulong[] interrupted = [];
        var sink = new Sink(() => interrupted = Words(presenter, memory, 8));
        presenter.SetField("_endOfPipe", new EndOfPipe(sink, sink));
        presenter.Run(() =>
        {
            if (besideBytesOfTheCard)
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(memory + 0x800, 0x40, isWritten: true);
                buffer.Fill(offset, 0x40, 0x12345678);
            }

            Land(presenter, host =>
            {
                Assert.True(host.TryDeferEndOfPipe(33, new(EndOfPipeWriteKind.Write32, 1, label, 7, WaitForGpu: true)));
                Assert.True(host.TryReadDeferredLabel(5, label, 4, out _, out _));
                Assert.True(host.DumpOcclusionCounter(0, memory, 0b101, 16));
                Assert.True(host.DumpOcclusionCounter(0, memory + 8, 0b11, 16));
                Assert.True(host.TryDeferOrderedWrite(5, memory, [9, 0, 0, 0]));
                Assert.True(host.DumpOcclusionCounter(0, memory, 1, 16));
                Assert.True(host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Interrupt32, 1, label + 8, 3, WaitForGpu: false)));
                Assert.True(host.DumpOcclusionCounter(0, memory + 48, 1, 16));
                Assert.All(Words(presenter, memory, 8), word => Assert.Equal(Untouched, word));
            });
        });
        Assert.Equal([Counted, Counted, Untouched, Counted, Counted, Untouched, Untouched, Untouched], interrupted);
        Assert.Equal([Counted, Counted, Untouched, Counted, Counted, Untouched, Counted, Untouched], Words(presenter, memory, 8));
        Assert.Equal((7u, 3u), (BitConverter.ToUInt32(harness.ReadBacking(label, 4)), BitConverter.ToUInt32(harness.ReadBacking(label + 8, 4))));

        // The card reads what has landed, and what it wrote beside that is still there.
        var bound = presenter.Run(() => harness.Cache.ObtainBuffer(memory, 0x1000, isWritten: false));
        Assert.Equal(harness.ReadBacking(memory, 0x40), harness.ReadBack(bound.Buffer, bound.Offset, 0x40));
        if (besideBytesOfTheCard) Assert.Equal([0x78, 0x56, 0x34, 0x12], harness.ReadBack(bound.Buffer, bound.Offset + 0x800, 4));
    });

    // The title takes a label back as soon as it sees it. From then on the stream reads memory and waits again, though the rest of the batch still lands.
    [Fact]
    public void ALabelIsWaitedForAgainOnceTheTitleTookItBack() => Run((presenter, memory) =>
    {
        var harness = presenter.Harness;
        var label = memory + 0x4000;
        (bool Read, bool Pending)? again = null;
        presenter.Run(() => Land(presenter, host =>
        {
            Assert.True(host.DumpOcclusionCounter(0, memory, 1, 16));
            Assert.True(host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Write32, 1, label, 1, WaitForGpu: false)));
            Assert.True(host.DumpOcclusionCounter(0, label + 4, 1, 16));
            harness.Gpu.BeforeManagedWriteReservationForTest = attempt =>
            {
                if (again is not null || BitConverter.ToUInt32(harness.ReadBacking(label, 4)) != 1) return;
                Assert.True(harness.Memory.TryWriteBacking(label, new byte[4]));
                again = (host.TryReadDeferredLabel(0, label, 4, out var pending, out _), pending);
            };
        }));
        harness.Gpu.BeforeManagedWriteReservationForTest = null;
        Assert.Equal<(bool, bool)?>((true, false), again);
        Assert.Equal([0u, 0u, 1u << 31], MemoryMarshal.Cast<byte, uint>(harness.ReadBacking(label, 12)).ToArray());
    });

    // The stores of one page are one write where nothing between them can take it for its own. An image there keeps what the card has drawn.
    [Fact]
    public void AnImageBetweenTheStoresOfAPageStaysClean() => Run((presenter, memory) =>
    {
        var harness = presenter.Harness;
        var request = ImageCacheTestSupport.Color32(memory + 0x400, 4);
        var image = harness.Images.GetImage(harness.Acquire(ref request));
        presenter.Run(() => Land(presenter, host =>
        {
            Assert.True(host.DumpOcclusionCounter(0, memory, 1, 16));
            Assert.True(host.DumpOcclusionCounter(0, memory + 0x800, 1, 16));
        }));
        Assert.Equal((Counted, Counted), (Words(presenter, memory, 1)[0], Words(presenter, memory + 0x800, 1)[0]));
        Assert.False(image.IsDefinitelyCpuDirty);
    });

    // On a page that shaders store into, only the words of a dump are the emulator's, though they bring nothing new.
    [Fact]
    public void WhatAShaderStoredBetweenTheWordsOfADumpStays() => Run((presenter, memory) =>
    {
        var harness = presenter.Harness;
        var (buffer, offset) = presenter.Run(() =>
        {
            void Dump() => Land(presenter, host => Assert.True(host.DumpOcclusionCounter(0, memory, 0b11, 16)));
            _ = harness.Cache.ObtainBuffer(memory, 0x8000, isWritten: false);
            Dump();
            harness.Cache.NoteDeviceAddressWrites(memory, 0x1000);
            Assert.True(harness.Cache.MayHoldShaderStores(memory, 24));
            var bound = harness.Cache.ObtainBuffer(memory, 0x8000, isWritten: false);
            bound.Buffer.Fill(bound.Offset + 8, 8, 0x81818181);
            Dump();
            _ = harness.Cache.ObtainBuffer(memory, 0x8000, isWritten: false);
            return bound;
        });
        Assert.Equal([Counted, 0x8181_8181_8181_8181, Counted], MemoryMarshal.Cast<byte, ulong>(harness.ReadBack(buffer, offset, 24)).ToArray());
    });

    // A title culls against the linear depth of a pass as soon as it sees the label behind the pass, or its interrupt. The bytes the card
    // wrote are in guest memory by then.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CutFrameLinearDepthReadAfterCompletionLabelSeesTheGpuWrite(bool interrupt) => Run((presenter, memory) =>
    {
        var harness = presenter.Harness;
        var label = memory + 0x4000;
        uint[] Seen() => [.. MemoryMarshal.Cast<byte, uint>(harness.ReadBacking(memory, 8)), BitConverter.ToUInt32(harness.ReadBacking(label, 4))];
        uint[] interrupted = [];
        var sink = new Sink(() => interrupted = Seen());
        presenter.SetField("_endOfPipe", new EndOfPipe(sink, sink));
        harness.Images.SetLinearReadback(true);
        var request = ImageCacheTestSupport.AsStorage(ImageCacheTestSupport.Color32(memory, 2));
        var image = harness.Acquire(ref request);
        Assert.True(harness.Images.IsReadbackScheduled(image));
        presenter.Run(() => Land(presenter, host =>
        {
            Assert.True(harness.Images.TryClearImageFromBuffer(memory, 8, 0x3F000000));
            Assert.True(host.TryDeferEndOfPipe(0, new(interrupt ? EndOfPipeWriteKind.Interrupt32 : EndOfPipeWriteKind.Write32, 1, label, 7, WaitForGpu: !interrupt)));
        }));
        Assert.Equal([0x3F000000u, 0x3F000000u, 7u], interrupt ? interrupted : Seen());
    });

    // The same for an interrupt without a label, which nothing holds back while its queue has no publication.
    [Fact]
    public void LinearDepthReadAfterAnInterruptWithoutALabelSeesTheGpuWrite() => Run((presenter, memory) =>
    {
        var harness = presenter.Harness;
        uint[] interrupted = [];
        var sink = new Sink(() => interrupted = MemoryMarshal.Cast<byte, uint>(harness.ReadBacking(memory, 8)).ToArray());
        presenter.SetField("_endOfPipe", new EndOfPipe(sink, sink));
        harness.Images.SetLinearReadback(true);
        var request = ImageCacheTestSupport.AsStorage(ImageCacheTestSupport.Color32(memory, 2));
        var image = harness.Acquire(ref request);
        Assert.True(harness.Images.IsReadbackScheduled(image));
        presenter.Run(() =>
        {
            Assert.True(harness.Images.TryClearImageFromBuffer(memory, 8, 0x3F000000));
            var host = (ICommandStreamHost)presenter.Instance;
            var write = new EndOfPipeWrite(EndOfPipeWriteKind.InterruptOnly, 1);
            Assert.False(host.TryDeferEndOfPipe(0, in write));
            host.RecordEndOfPipe(in write);
        });
        harness.Finish();
        Assert.Equal([0x3F000000u, 0x3F000000u], interrupted);
    });

    // A label nothing holds back is stored once the pass in front of it is recorded. The guest that reads behind it waits for the bytes.
    [Fact]
    public void LinearDepthReadBehindALabelStoredAtOnceSeesTheGpuWrite() => Run((presenter, memory) =>
    {
        var harness = presenter.Harness;
        var label = memory + 0x4000;
        harness.Images.SetLinearReadback(true);
        var request = ImageCacheTestSupport.AsStorage(ImageCacheTestSupport.Color32(memory, 2));
        harness.Acquire(ref request);
        presenter.Run(() =>
        {
            Assert.True(harness.Images.TryClearImageFromBuffer(memory, 8, 0x3F000000));
            var host = (ICommandStreamHost)presenter.Instance;
            Assert.False(host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Write32, 1, label, 7)));
            Assert.True(host.Memory.TryWrite(label, BitConverter.GetBytes(7u)));
        });
        Assert.Equal(7u, BitConverter.ToUInt32(harness.ReadBacking(label, 4)));
        Assert.NotEqual(0x3F000000u, BitConverter.ToUInt32(harness.ReadBacking(memory, 4)));
        Assert.True(harness.Gpu.TryResolveFault(FaultKind.Read, memory));
        Assert.Equal([0x3F000000u, 0x3F000000u], MemoryMarshal.Cast<byte, uint>(harness.ReadBacking(memory, 8)).ToArray());
    });
}
