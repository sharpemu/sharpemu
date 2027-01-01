// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

[Collection(SchedulingStateCollection.Name)]
public sealed class UnreadPageTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    [Fact]
    public void APageNoShaderReadsStaysOutOfTheSweepsUntilOneDoes()
    {
        if (fixture.Vulkan is not { } vulkan) return;
        using var harness = new CacheHarness(vulkan);
        const ulong size = 0x10000;
        var address = harness.MapBacked(size, GuestPageProtection.Read | GuestPageProtection.Write);
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, isWritten: false, allowStream: false));
        ulong Entry() => BinaryPrimitives.ReadUInt64LittleEndian(
            harness.ReadBack(harness.Cache.BdaPageTableBuffer, address / UnreadPageRule.GroupBytes * sizeof(ulong), sizeof(ulong)));
        var mapped = Entry();
        void Frames(int count)
        {
            for (var frame = 0; frame < count; frame++)
            {
                Assert.True(harness.Store.MarkCpuWrite(address, 4));
                harness.Write(address, [(byte)frame, 1, 1, 1]);
                harness.Worker.Run(() =>
                {
                    harness.Cache.PrepareBda([new GuestSpan(address, size)]);
                    harness.Cache.RunGarbageCollector();
                });
            }
        }

        Frames(UnreadPageRule.WrittenStreak);
        Assert.Equal(mapped | Gen5SpirvTranslator.WatchedPageBit, Entry());
        Frames(UnreadPageRule.WatchFrames);
        Assert.Equal(0UL, Entry());
        Frames(2);
        Assert.True(harness.Cache.HasCpuDirtyPages(address, 4));
        Frames(UnreadPageRule.LeaveFrames - 2);
        Assert.Equal(mapped | Gen5SpirvTranslator.WatchedPageBit, Entry());
        Frames(UnreadPageRule.RecheckFrames);
        Assert.Equal(0UL, Entry());

        Assert.True(harness.Store.MarkCpuWrite(address, 4));
        harness.Write(address, [9, 9, 9, 9]);
        harness.Worker.Run(() =>
        {
            Assert.True(harness.Cache.NotePageRead(address));
            harness.Cache.PrepareBda([new GuestSpan(address, size)]);
        });
        Assert.Equal(mapped, Entry());
        Assert.Equal([9, 9, 9, 9], harness.ReadBack(buffer, offset, 4));
        Frames(UnreadPageRule.WrittenStreak + 1);
        Assert.Equal(mapped, Entry());
        harness.Shutdown();
    }

    // The guest writes to the page in every frame or in every second one. Or it pauses for most of the watch and writes again at the end of it, as a load does
    // that fills memory in bursts: a shader can read those bytes next, so the page stays in the sweeps.
    [Theory]
    [InlineData(1, 0, true)]
    [InlineData(2, 0, true)]
    [InlineData(1, UnreadPageRule.WatchFrames - 5, false)]
    [InlineData(1, UnreadPageRule.WatchFrames - 1, false)]
    public void OnlyAPageThatTheGuestKeepsRewritingLeavesTheSweeps(int every, int pause, bool leaves)
    {
        if (fixture.Vulkan is not { } vulkan) return;
        using var harness = new CacheHarness(vulkan);
        const ulong size = 0x10000;
        var address = harness.MapBacked(size, GuestPageProtection.Read | GuestPageProtection.Write);
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, isWritten: false, allowStream: false));
        ulong Entry() => BinaryPrimitives.ReadUInt64LittleEndian(
            harness.ReadBack(harness.Cache.BdaPageTableBuffer, address / UnreadPageRule.GroupBytes * sizeof(ulong), sizeof(ulong)));
        void Frame(bool written)
        {
            if (written)
            {
                Assert.True(harness.Store.MarkCpuWrite(address, 4));
                harness.Write(address, [1, 1, 1, 1]);
            }

            harness.Worker.Run(() =>
            {
                harness.Cache.PrepareBda([new GuestSpan(address, size)]);
                harness.Cache.RunGarbageCollector();
            });
        }

        var mapped = Entry();
        var frame = 0;
        for (; Entry() == mapped && frame < UnreadPageRule.WatchFrames; frame++) Frame(frame % every == 0);
        Assert.Equal(mapped | Gen5SpirvTranslator.WatchedPageBit, Entry());
        for (var watched = 0; watched < UnreadPageRule.WatchFrames; watched++, frame++) Frame(watched >= pause && frame % every == 0);
        Assert.Equal(leaves ? 0UL : mapped, Entry());
        harness.Shutdown();
    }
}
