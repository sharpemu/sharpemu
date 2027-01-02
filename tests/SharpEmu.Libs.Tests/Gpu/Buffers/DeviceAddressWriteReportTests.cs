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

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// A store a shader makes through a run-time device address changes the cache buffer alone; the write scan reports
// the page (NoteDeviceAddressWrites) so that no later upload puts the older guest bytes back.
[Collection(SchedulingStateCollection.Name)]
public sealed class DeviceAddressWriteReportTests : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Page = GuestBufferCache.CachingPageSize;
    private const GuestPageProtection ReadWrite = GuestPageProtection.Read | GuestPageProtection.Write;

    private readonly HeadlessVulkan? _vulkan;

    public DeviceAddressWriteReportTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    // The report gives the page to the GPU: the guest CPU then reads the stored bytes.
    [Fact]
    public void AReportedPageTurnsGpuOwned_AndTheGuestCpuReadsTheStoredBytes()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address + 0x100, [1, 2, 3, 4]);
        // Two pages: a single clean page would be served from the stream buffer, without a cache buffer.
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        harness.Worker.Run(() =>
        {
            // Writes bytes into the cache buffer without telling the host, as a shader store does.
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            var source = staging.Copy([0x78, 0x56, 0x34, 0x12], 4);
            buffer.CopyFrom(harness.Scheduler.Current, staging, source, offset + 0x100, 4, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
        });
        Assert.False(harness.Cache.HasGpuDirtyPages(address, Page));
        var stamp = SharpEmu.Libs.Gpu.Direct.GuestChangeStamps.OfPage(address >> 12);

        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, Page));

        // The command thread asks for a page it read directly again.
        Assert.NotEqual(stamp, SharpEmu.Libs.Gpu.Direct.GuestChangeStamps.OfPage(address >> 12));
        Assert.True(harness.Cache.HasGpuDirtyPages(address, Page));
        Assert.False(harness.Cache.HasGpuDirtyPages(address + Page, Page));
        Assert.True(harness.Cache.TrySynchronizeCpuRead(address + 0x100, 4));
        Assert.Equal(new byte[] { 0x78, 0x56, 0x34, 0x12 }, harness.Read(address + 0x100, 4));
        harness.Shutdown();
    }

    [Fact]
    public void AStoreNoScanHasToldOfMayLieInAnyRange()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan!);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var other = address + 0x10000;
        IGuestBufferStore store = harness.Cache;
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false, allowStream: false);
            Assert.False(store.MayTakeShaderStores(other, 0x10000));
            harness.StoreUnnoticed(buffer, offset + 0x100, 0x12345678);
            Assert.True(store.MayTakeShaderStores(other, 0x10000));
            harness.Cache.ProcessFaultBuffer();
            Assert.True(store.MayTakeShaderStores(other, 0x10000));
            harness.Scheduler.Finish();
            harness.Scheduler.RunCompletedOperations();
            Assert.False(store.MayTakeShaderStores(other, 0x10000));
        });
        harness.Shutdown();
    }

    // The cache learns where such a store went from the scan behind it. A read of the stream between the two, of a page the GPU owns already, still gets
    // the stored bytes. submitted: the store has been submitted, but nobody waited for it. ownThread: the stream runs ahead of the GPU queue.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AReadOfTheStreamRightBehindTheStoreGetsItsBytes(bool submitted, bool ownThread)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan!);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan!.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily, harness.Scheduler.QueueGate);
        var address = harness.MapBacked(0x10000, ReadWrite);
        bool Read() => harness.Cache.TrySynchronizeCpuRead(address + 0x100, 4, SharpEmu.HLE.GuestMemory.GuestMemoryProfile.ReadbackSource.CommandMemoryRead);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: true);
            buffer.Fill(offset, 2 * Page, 0x11111111);
            harness.Scheduler.Finish();
            harness.StoreUnnoticed(buffer, offset + 0x100, 0x12345678);
            if (submitted) harness.Scheduler.Flush();
            if (!ownThread) Assert.True(Read());
        });
        if (ownThread) Assert.True(Read());
        Assert.Equal(0x12345678u, BitConverter.ToUInt32(harness.ReadBacking(address + 0x100, 4)));
        harness.Shutdown();
    }

    // The guest fills two pages while the report of a shader's first store to the page behind them is on its way, or in front of the shader, in an
    // observation that has had its sweep.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStoreOfTheGuestOpensNoPageAheadOfAReport(bool inFront)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong page = TrackerLayout.PageBytes;
        var address = harness.MapBacked(0x10000, ReadWrite);
        (GpuBuffer Buffer, ulong Offset) Obtain() => harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false, allowStream: false);
        void Store(ulong index)
        {
            Assert.True(harness.Store.MarkCpuWrite(address + index * page, 4));
            harness.Write(address + index * page, [1, 1, 1, 1]);
        }

        void Shade((GpuBuffer Buffer, ulong Offset) owner) => harness.Worker.Run(() =>
        {
            harness.Cache.ExpectDeviceAddressWriter();
            harness.Cache.PrepareBda([new GuestSpan(address, 0x10000)]);
            harness.StoreUnnoticed(owner.Buffer, owner.Offset + 4 * page, 0x81818181);
            harness.Scheduler.Finish();
        });

        harness.Cache.ObservationGated = true;
        _ = harness.Worker.Run(Obtain);
        Store(4);
        var (buffer, offset) = harness.Worker.Run(Obtain);
        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, 0x10000)]));
        if (!inFront) Shade((buffer, offset));
        Store(2);
        Store(3);
        if (inFront) Shade((buffer, offset));
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address + 4 * page, page));
        _ = harness.Worker.Run(Obtain);
        Assert.Equal([0x81, 0x81, 0x81, 0x81], harness.ReadBack(buffer, offset + 4 * page, 4));
        harness.Shutdown();
    }

    // Behind the last sweep the guest stores to a word of a page, and orders nothing. A program then stores to another word of it, for the first time.
    [Fact]
    public void TheFirstStoreOfAProgramStaysBesideOneOfTheGuest()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Cache.ObservationGated = true;
        (GpuBuffer Buffer, ulong Offset) Obtain() => harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false, allowStream: false));
        void Sweep() => harness.Cache.PrepareBda([new GuestSpan(address, 0x10000)]);
        var (buffer, offset) = Obtain();
        harness.Worker.Run(Sweep);
        Assert.True(harness.Store.MarkCpuWrite(address + 0x100, 4));
        harness.Write(address + 0x100, [1, 1, 1, 1]);
        harness.Worker.Run(() =>
        {
            harness.Cache.ExpectDeviceAddressWriter(storesFirst: true);
            Sweep();
            harness.StoreUnnoticed(buffer, offset, 0x81818181);
            harness.Scheduler.Finish();
            harness.Cache.NoteDeviceAddressWrites(address, TrackerLayout.PageBytes);
        });
        _ = Obtain();
        Assert.Equal([0x81, 0x81, 0x81, 0x81], harness.ReadBack(buffer, offset, 4));
        Assert.Equal([1, 1, 1, 1], harness.ReadBack(buffer, offset + 0x100, 4));
        harness.Shutdown();
    }

    // The guest CPU wrote a tracker page after its last upload: nothing says which bytes the shader changed, so that
    // page stays with the CPU; the other tracker pages of the reported or bound page turn GPU-owned.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AShaderWrittenPageTheCpuAlsoWroteKeepsTheCpuBytesThere(bool bound)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var (buffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: bound));
        harness.Cache.InvalidateMemory(address + TrackerLayout.PageBytes, 4);
        Assert.True(harness.Cache.HasCpuDirtyPages(address + TrackerLayout.PageBytes, 4));

        harness.Worker.Run(() =>
        {
            if (bound) harness.Cache.NoteShaderWriteAfterSubmit(buffer, address, Page);
            else harness.Cache.NoteDeviceAddressWrites(address, Page);
        });

        Assert.True(harness.Cache.HasCpuDirtyPages(address + TrackerLayout.PageBytes, TrackerLayout.PageBytes));
        Assert.False(harness.Cache.HasGpuDirtyPages(address + TrackerLayout.PageBytes, TrackerLayout.PageBytes));
        Assert.True(harness.Cache.HasGpuDirtyPages(address, TrackerLayout.PageBytes));
        Assert.True(harness.Cache.HasGpuDirtyPages(address + 2 * TrackerLayout.PageBytes, 2 * TrackerLayout.PageBytes));
        // Of a binding only the page the CPU wrote needs its uploads compared.
        Assert.Equal(bound ? 1 : Page / TrackerLayout.PageBytes, (ulong)harness.Cache.TrackedPages);
        harness.Shutdown();
    }

    // A program has stored through an address and no scan has told where yet, so the GPU makes the copy. Its bytes can be read until something else writes there, or until
    // a scan names the first store of a block, in which the source may lie. part: the writer takes out its own word only, and the copy's other words stay.
    [Theory]
    [InlineData("a program", true)]
    [InlineData("a fill", true)]
    [InlineData("a store of the stream", true)]
    [InlineData("a store that the GPU has already", true)]
    [InlineData("another copy", true)]
    [InlineData("the CPU", false)]
    [InlineData("a program through an address", false)]
    [InlineData("a first store at the source", false)]
    public void WhatIsWrittenBehindACopyEndsItsBytes(string writer, bool part)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan!);
        var (source, target) = MapBesideAStore(harness);
        harness.Write(source, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]);
        harness.Worker.Run(() => harness.Cache.CopyBuffer(target, source, 12, false, false));
        Assert.True(harness.Cache.HasGpuDirtyBytes(target, 12));
        // What the CPU stores at the source now comes too late for the copy.
        harness.Write(source, new byte[12]);
        Assert.Equal([5, 6, 7, 8], Kept(4));

        var word = target + 4;
        if (writer == "the CPU") Assert.True(harness.Store.MarkCpuStore(word, 4));
        else
            harness.Worker.Run(() =>
            {
                if (writer == "a program") _ = harness.Cache.ObtainBuffer(word, 4, isWritten: true);
                else if (writer == "a fill") harness.Cache.FillBuffer(word, 4, 7, false);
                else if (writer == "a store of the stream") Assert.True(harness.Cache.TryWriteOverGpuBytes(word, [7, 0, 0, 0]));
                else if (writer == "a store that the GPU has already") Assert.True(harness.Cache.TryLandRecordedStore(word, [7, 0, 0, 0]));
                else if (writer == "another copy") harness.Cache.CopyBuffer(word, source + 0x100, 4, false, false);
                else harness.Cache.NoteDeviceAddressWrites(writer == "a first store at the source" ? source : target, TrackerLayout.PageBytes);
            });

        Assert.Equal(writer == "another copy" ? [0, 0, 0, 0] : null, Kept(4));
        Assert.Equal(part ? [1, 2, 3, 4] : null, Kept(0));
        Assert.Equal(part ? [9, 10, 11, 12] : null, Kept(8));
        Assert.False(harness.Cache.TryReadCopiedBytes(target, new byte[12], false));
        harness.Shutdown();

        byte[]? Kept(ulong offset)
        {
            var bytes = new byte[4];
            return harness.Cache.TryReadCopiedBytes(target + offset, bytes, false) ? bytes : null;
        }
    }

    // Where programs store through addresses, guest memory may lack what the copy takes along, and the kept bytes may be out of date as soon as such a program is queued.
    [Theory]
    [InlineData("nowhere", true)]
    [InlineData("at the source", false)]
    [InlineData("at the target", false)]
    public void NoBytesOfACopyAreTakenWhereProgramsStore(string place, bool taken)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan!);
        var (source, target) = MapBesideAStore(harness);
        harness.Worker.Run(() =>
        {
            if (place != "nowhere")
            {
                _ = harness.Cache.ObtainBuffer(target, 2 * Page, isWritten: false, allowStream: false);
                harness.Cache.NoteDeviceAddressWrites((place == "at the source" ? source : target) + Page, TrackerLayout.PageBytes);
            }

            harness.Cache.CopyBuffer(target, source, 4, false, false);
            Assert.True(harness.Cache.HasGpuDirtyBytes(target, 4));
        });
        Assert.Equal(taken, harness.Cache.TryReadCopiedBytes(target, new byte[4], false));
        harness.Worker.Run(() =>
        {
            harness.Cache.ProcessPendingFaultBuffer();
            harness.Scheduler.Finish();
            harness.Scheduler.RunCompletedOperations();
        });
        Assert.False(harness.Cache.HasUnreportedStores);
        Assert.Equal(place != "at the source", harness.Cache.TryReadCopiedBytes(target, new byte[4], false));
        Assert.Equal(taken, harness.Cache.TryReadCopiedBytes(target, new byte[4], storesOnTheWay: true));
        harness.Shutdown();
    }

    // A program has stored to memory where programs are known to store, and no scan has told of it yet. Source and target lie elsewhere, and the source has a buffer.
    private static (ulong Source, ulong Target) MapBesideAStore(CacheHarness harness)
    {
        var stored = harness.MapBacked(0x10000, ReadWrite);
        var source = harness.MapBacked(0x10000, ReadWrite, stored + 0x400000);
        var target = harness.MapBacked(0x10000, ReadWrite, source + 0x400000);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(stored, 2 * Page, isWritten: false, allowStream: false);
            _ = harness.Cache.ObtainBuffer(source, 2 * Page, isWritten: false, allowStream: false);
            harness.Cache.NoteDeviceAddressWrites(stored + Page, TrackerLayout.PageBytes);
            harness.StoreUnnoticed(buffer, offset, 7);
        });
        return (source, target);
    }

    // A copy of the command stream, or one that a program asks for (asked), reads what a program has stored through an address. told: a scan has told of the
    // store, and the page is the CPU's all the same, because that has written the word beside.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ACopyReadsWhatAProgramStoredThroughAnAddress(bool told, bool asked)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan!);
        var (source, target) = (harness.MapBacked(0x10000, ReadWrite), harness.MapBacked(0x10000, ReadWrite));
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(source, 2 * Page, isWritten: false, allowStream: false);
            // Programs store there.
            harness.Cache.NoteDeviceAddressWrites(source + Page, TrackerLayout.PageBytes);
            harness.StoreUnnoticed(buffer, offset + 8, 7);
        });
        if (told)
        {
            Assert.True(harness.Store.MarkCpuStore(source + 12, 4));
            harness.Write(source + 12, [5, 0, 0, 0]);
            harness.Worker.Run(() =>
            {
                harness.Cache.ProcessPendingFaultBuffer();
                harness.Scheduler.Finish();
                harness.Scheduler.RunCompletedOperations();
                harness.Cache.NoteDeviceAddressWrites(source, TrackerLayout.PageBytes);
            });
            Assert.False(harness.Cache.HasUnreportedStores);
            Assert.True(harness.Cache.HasCpuDirtyPages(source, 4));
        }

        if (asked)
        {
            // The program copies them itself then.
            Assert.False(harness.Worker.Run(() => harness.Cache.TryCopyWordsOnHost(target, source + 8, 2, 2)));
            Assert.True(harness.Worker.Run(() => harness.Cache.TryCopyWordsOnHost(target, source + 2 * Page, 2, 2)));
            harness.Shutdown();
            return;
        }

        harness.Worker.Run(() => harness.Cache.CopyBuffer(target, source + 8, 8, false, false));
        Assert.True(harness.Cache.TrySynchronizeCpuRead(target, 8));
        Assert.Equal([7, 0, 0, 0, (byte)(told ? 5 : 0), 0, 0, 0], harness.Read(target, 8));
        harness.Shutdown();
    }
}
