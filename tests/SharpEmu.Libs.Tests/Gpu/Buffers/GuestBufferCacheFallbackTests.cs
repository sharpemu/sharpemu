// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferCacheFallbackTests : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Page = GuestBufferCache.CachingPageSize;
    private const ulong PieceAddress = 0x7000_0000_0000;
    private const ulong BackingOffset = 0x100_0000;
    private const GuestPageProtection ReadWrite = GuestPageProtection.Read | GuestPageProtection.Write;

    private readonly HeadlessVulkan? _vulkan;

    public GuestBufferCacheFallbackTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    private sealed class FakePiece(ulong size) : IBackingPiece
    {
        public ulong DeviceAddress => PieceAddress;

        public ulong Size => size;

        public void Dispose()
        {
        }
    }

    private static ulong[] PageTable(CacheHarness harness, ulong address, int pages)
    {
        var bytes = harness.ReadBack(harness.Cache.BdaPageTableBuffer, (address >> GuestBufferCache.CachingPageBits) * sizeof(ulong), (ulong)pages * sizeof(ulong));
        return MemoryMarshal.Cast<byte, ulong>(bytes).ToArray();
    }

    private static ulong[] Fallback(int first, int count) =>
        Enumerable.Range(first, count).Select(static page => PieceAddress + BackingOffset + (ulong)page * Page).ToArray();

    [Fact]
    public void AGpuMappedPageWithoutABufferReadsTheImportedBacking_AndFallsBackToItWhenItsBufferRetires()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var registry = new GuestGpuMappingRegistry();
        using var worker = new BackingImportWorker((int index, out string failure) =>
        {
            failure = string.Empty;
            return new FakePiece(BackingPieces.PieceBytes);
        });
        harness.Cache.Fallback = new BackingFallback(registry, worker, BackingPieces.PieceBytes);
        registry.Map(address, 0x10000, BackingOffset, GpuMappingAccess.Read);

        // The first refresh asks for the piece; a later one installs the entries once it is imported.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            harness.Worker.Run(harness.Cache.RefreshFallbackEntries);
            return harness.Cache.FallbackPagesInstalled >= 4;
        }, TimeSpan.FromSeconds(10)));
        Assert.Equal([.. Fallback(0, 4), 0UL], PageTable(harness, address, 5));

        // A cache buffer keeps priority over the fallback.
        var (buffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x40, 0x4100, isWritten: false));
        Assert.Equal(address, buffer.CpuAddress);
        Assert.Equal(2 * Page, buffer.Size);
        Assert.Equal([buffer.DeviceAddress, buffer.DeviceAddress + Page, .. Fallback(2, 2)], PageTable(harness, address, 4));

        // When the buffer retires its pages fall back to the backing, not to zero.
        harness.Cache.SetCollectionThresholds(1, 1);
        harness.Worker.Run(() =>
        {
            for (var tick = 0; tick < 161 && harness.Cache.BufferCount != 0; tick++)
            {
                harness.Cache.RunGarbageCollector();
            }
        });
        Assert.Equal(0, harness.Cache.BufferCount);
        Assert.Equal(Fallback(0, 4), PageTable(harness, address, 4));

        // An unmap clears the entries.
        registry.Unmap(address, 0x10000);
        harness.Worker.Run(harness.Cache.RefreshFallbackEntries);
        Assert.Equal(new ulong[4], PageTable(harness, address, 4));
        harness.Shutdown();
    }

    [Fact]
    public void WithoutAFallbackARetiredBufferLeavesZeroEntries()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var (buffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x40, 0x4100, isWritten: false));
        Assert.Equal([buffer.DeviceAddress, buffer.DeviceAddress + Page], PageTable(harness, address, 2));
        harness.Cache.SetCollectionThresholds(1, 1);
        harness.Worker.Run(() =>
        {
            for (var tick = 0; tick < 161 && harness.Cache.BufferCount != 0; tick++)
            {
                harness.Cache.RunGarbageCollector();
            }
        });
        Assert.Equal(0, harness.Cache.BufferCount);
        Assert.Equal(new ulong[2], PageTable(harness, address, 2));
        harness.Shutdown();
    }
}
