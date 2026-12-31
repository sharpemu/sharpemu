// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferBdaRegistrationTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public GuestBufferBdaRegistrationTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    // FindBuffer is the admission path used by BdaFaultProcessor's completion callback.
    // It creates an owner and publishes its address, without uploading guest bytes.
    // The next PrepareBda must upload it even with the same mappings and no CPU write.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void NewDeviceAddressOwnerReceivesFirstUpload(bool regionAlreadyExists, bool registerAfterFirstPreparation)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        Assert.Equal(0UL, GuestGpuMemoryHook.TraceAddress);
        using var harness = new CacheHarness(_vulkan);
        const ulong size = 0x10000;
        var address = harness.MapBacked(size, ReadWrite);
        var expected = Enumerable.Range(0, (int)size).Select(index => (byte)(37 + index * 13)).ToArray();
        harness.Write(address, expected);
        var spans = new List<GuestSpan> { new(address, size) };
        var mapping = SharpEmu.Libs.Gpu.Buffers.GuestBufferCache.MappingKey(spans);

        var buffer = harness.Worker.Run(() =>
        {
            if (regionAlreadyExists)
                Assert.True(harness.Cache.HasCpuDirtyPages(address, size));

            if (registerAfterFirstPreparation)
                harness.Cache.PrepareBda(spans, mapping);

            var owner = harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, size));
            Assert.True(harness.Cache.IsRegionRegistered(address, size));
            harness.Cache.PrepareBda(spans, mapping);

            // Query only after the preparation under test. Before registration, this query
            // would create a missing tracker region and itself advance CpuDirtyEpoch.
            Assert.False(harness.Cache.HasCpuDirtyPages(address, size));
            Assert.False(harness.Cache.HasGpuDirtyPages(address, size));
            return owner;
        });

        Assert.Equal(expected, harness.ReadBack(buffer, buffer.Offset(address), size));
        harness.Shutdown();
    }

    // The command stream stores to many pages between two programs. The second one finds all of it, and what the guest itself has stored without ordering it
    // stays open to the guest. With more stores than the cache remembers all of guest memory is looked at.
    [Theory]
    [InlineData(3, 2, false)]
    [InlineData(100, 2, false)]
    [InlineData(100, 2, true)]
    [InlineData(100, 42, false)]
    public void TheStoresOfTheStreamBringInNoOtherPages(int pages, int rounds, bool windowed)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        cache.ObservationGated = true;
        // The page of the guest lies beside none of them.
        const ulong distance = 2 * TrackerLayout.PageBytes;
        var own = ((ulong)pages + 1) * distance;
        var size = (own + 0x1FFFF) & ~0xFFFFUL;
        var address = harness.MapBacked(size, ReadWrite);
        var spans = new List<GuestSpan> { new(address, size) };
        var (buffer, offset) = harness.Worker.Run(() => cache.ObtainBuffer(address, size, isWritten: false, allowStream: false));
        void Sweep() => harness.Worker.Run(() =>
        {
            if (windowed) cache.PrepareWindowedBda(spans, 1, 1);
            else cache.PrepareBda(spans);
        });
        void Store(ulong at, int value)
        {
            Assert.True(harness.Store.MarkCpuWrite(address + at, sizeof(int)));
            harness.Write(address + at, BitConverter.GetBytes(value));
        }

        Sweep();
        Store(own, 7);
        // In no order.
        var expected = new Dictionary<ulong, int>();
        for (var index = 0; index < pages * rounds; index++)
        {
            var at = (ulong)(index * 7 % pages) * distance + (ulong)(index / pages % 2 * 8);
            Store(at, expected[at] = 100 + index);
            harness.Worker.Run(() => cache.NoteOwnStore(address + at, sizeof(int)));
        }

        Sweep();
        var bytes = harness.ReadBack(buffer, offset, size);
        foreach (var (at, value) in expected) Assert.Equal(value, BitConverter.ToInt32(bytes, (int)at));
        Assert.Equal(rounds == 2, cache.HasCpuDirtyPages(address + own, sizeof(int)));

        cache.NoteGuestStores(SharpEmu.Libs.Gpu.GpuCommands.GuestClock.Step());
        Sweep();
        Assert.Equal(7, BitConverter.ToInt32(harness.ReadBack(buffer, offset + own, sizeof(int))));
        harness.Shutdown();
    }

    // Behind a sweep the guest stores to a page, and orders nothing. New buffers get their bytes, and that page stays open to the guest until a program relies
    // on it. With more new buffers than the cache remembers all of guest memory is looked at.
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(300, false)]
    public void ANewOwnerBringsInNoOtherPages(int owners, bool windowed)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        cache.ObservationGated = true;
        const ulong distance = 0x10000;
        var size = (ulong)(owners + 1) * distance;
        var address = harness.MapBacked(size, ReadWrite);
        var spans = new List<GuestSpan> { new(address, size) };
        var mapping = SharpEmu.Libs.Gpu.Buffers.GuestBufferCache.MappingKey(spans);
        void Sweep() => harness.Worker.Run(() =>
        {
            if (windowed) cache.PrepareWindowedBda(spans, mapping, mapping);
            else cache.PrepareBda(spans, mapping);
        });
        void Write(ulong offset, int value) => harness.Write(address + offset, BitConverter.GetBytes(value));
        SharpEmu.Libs.Gpu.Buffers.GpuBuffer Owner(ulong offset) => harness.Worker.Run(() => cache.GetBuffer(cache.FindBuffer(address + offset, 0x1000)));
        void Holds(SharpEmu.Libs.Gpu.Buffers.GpuBuffer buffer, ulong offset, int value) =>
            Assert.Equal(BitConverter.GetBytes(value), harness.ReadBack(buffer, buffer.Offset(address + offset), sizeof(int)));

        var old = Owner(0);
        Sweep();
        Assert.True(harness.Store.MarkCpuWrite(address, sizeof(int)));
        Write(0, 7);
        var added = Enumerable.Range(1, owners).Select(index =>
        {
            Write((ulong)index * distance, 100 + index);
            return Owner((ulong)index * distance);
        }).ToArray();
        Sweep();
        for (var index = 1; index <= owners; index++) Holds(added[index - 1], (ulong)index * distance, 100 + index);
        Assert.Equal(owners == 1, cache.HasCpuDirtyPages(address, sizeof(int)));

        cache.NoteGuestStores(SharpEmu.Libs.Gpu.GpuCommands.GuestClock.Step());
        Sweep();
        Holds(old, 0, 7);
        harness.Shutdown();
    }
}
