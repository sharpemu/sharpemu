// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// A program that uses a page through its address finds it in the page table, also where the sweeps left the page alone until then.
[Collection(SchedulingStateCollection.Name)]
public sealed class UnreadPageUseTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    [Theory]
    [InlineData("binding", 0)]
    [InlineData("binding", 2)]
    [InlineData("start of an uncounted buffer", 0)]
    [InlineData("start of an uncounted buffer", 2)]
    public void APageLeftAloneIsBackBeforeTheDispatchThatUsesIt(string use, int writesSince)
    {
        if (fixture.Vulkan is not { } vulkan) return;
        using var harness = new CacheHarness(vulkan);
        var cache = harness.Cache;
        cache.GpuMemory = harness.Gpu;
        const ulong size = 0x10000;
        var address = harness.MapBacked(size, GuestPageProtection.Read | GuestPageProtection.Write);
        var (buffer, offset) = harness.Worker.Run(() => cache.ObtainBuffer(address, size, isWritten: false, allowStream: false));
        ulong Entry() => BinaryPrimitives.ReadUInt64LittleEndian(
            harness.ReadBack(cache.BdaPageTableBuffer, address / UnreadPageRule.GroupBytes * sizeof(ulong), sizeof(ulong)));
        var mapped = Entry();
        byte[] last = [];
        void Frames(int count)
        {
            for (var frame = 0; frame < count; frame++)
            {
                Assert.True(harness.Store.MarkCpuWrite(address, 4));
                harness.Write(address, last = [(byte)frame, 1, 2, 3]);
                harness.Worker.Run(() =>
                {
                    cache.PrepareBda([new GuestSpan(address, size)]);
                    cache.RunGarbageCollector();
                });
            }
        }

        Frames(UnreadPageRule.WrittenStreak + UnreadPageRule.WatchFrames);
        Assert.Equal(0UL, Entry());
        Frames(writesSince);
        harness.Worker.Run(() =>
        {
            if (use == "binding")
            {
                cache.BeginUploadBatch();
                _ = cache.ObtainBuffer(address, 4, isWritten: true);
                cache.EndUploadBatch();
            }
            else
            {
                cache.HoldDeviceAddressWindow(address);
                cache.PrepareBda([new GuestSpan(address, size)]);
            }
        });
        Assert.Equal(mapped, Entry());
        Assert.Equal(last, harness.ReadBack(buffer, offset, 4));
        harness.Shutdown();
    }

    // The reports of a page that was read go on for a while and mean nothing new. They do as soon as its buffer is gone: the page needs one again.
    [Fact]
    public void AReadOfAPageThatLostItsBufferIsAFaultAgain()
    {
        if (fixture.Vulkan is not { } vulkan) return;
        using var harness = new CacheHarness(vulkan);
        var cache = harness.Cache;
        const ulong size = 0x10000;
        var address = harness.MapBacked(size, GuestPageProtection.Read | GuestPageProtection.Write);
        harness.Worker.Run(() =>
        {
            _ = cache.ObtainBuffer(address, size, isWritten: false, allowStream: false);
            for (var frame = 0; frame < UnreadPageRule.WrittenStreak + 1; frame++)
            {
                Assert.True(harness.Store.MarkCpuWrite(address, 4));
                cache.PrepareBda([new GuestSpan(address, size)]);
                cache.RunGarbageCollector();
            }

            Assert.True(cache.NotePageRead(address));
            cache.PrepareBda([new GuestSpan(address, size)]);
            Assert.True(cache.NotePageRead(address));
            for (var tick = 0; tick < 161; tick++) cache.RunGarbageCollector();
            cache.SetCollectionThresholds(1, 1);
            cache.RunGarbageCollector();
            Assert.False(cache.IsRegionRegistered(address, 4));
            Assert.False(cache.NotePageRead(address));
        });
        harness.Shutdown();
    }
}
