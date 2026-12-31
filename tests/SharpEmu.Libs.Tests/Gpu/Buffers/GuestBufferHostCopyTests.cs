// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferHostCopyTests : IClassFixture<HeadlessVulkanFixture>
{
    private const GuestPageProtection ReadWrite = GuestPageProtection.Read | GuestPageProtection.Write;
    private const int Size = 3 * 1024 * 1024 + 0x1235;

    private readonly HeadlessVulkan? _vulkan;

    public GuestBufferHostCopyTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    private static byte[] Noise(int size, int seed)
    {
        var bytes = new byte[size];
        new System.Random(seed).NextBytes(bytes);
        return bytes;
    }

    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(false, 0x123, 0x41)]
    [InlineData(true, 0, 0)]
    [InlineData(true, 0x123, 0x41)]
    public void ALargeCopyIsSharedAndMovesEveryByte(bool scattered, int target, int source)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan!);
        const int room = 4 * 1024 * 1024;
        ulong Map() => scattered
            ? harness.MapBackedNeighbours(harness.Granularity, room / (int)harness.Granularity, gap: harness.Granularity)
            : harness.MapBacked(room, ReadWrite);
        var (from, to) = (Map(), Map());
        var data = Noise(room, 1);
        var expected = Noise(room, 2);
        harness.Write(from, data);
        harness.Write(to, expected);
        Array.Copy(data, source, expected, target, Size);
        var bound = to + 0x120000;
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(bound, 0x8000, isWritten: false, allowStream: false));
        var ordinal = harness.Cache.HostWrites.Ordinal;

        harness.Worker.Run(() => harness.Cache.CopyBuffer(to + (ulong)target, from + (ulong)source, Size, dstGds: false, srcGds: false));

        Assert.Equal((ulong)Size, harness.Cache.SharedHostCopyBytes);
        Assert.Equal(expected, harness.ReadBacking(to, room));
        Assert.Equal(data, harness.ReadBacking(from, room));
        Assert.True(harness.Cache.HostWrites.WrittenSince(to + (ulong)target, 4, ordinal));
        Assert.True(harness.Cache.HostWrites.WrittenSince(to + (ulong)target + Size - 4, 4, ordinal));
        Assert.False(harness.Cache.HostWrites.WrittenSince(from, room / 2, ordinal));
        Assert.Equal(expected.AsSpan(0x120000, 0x8000).ToArray(), harness.ReadBack(buffer, offset, 0x8000));
        harness.Shutdown();
    }

    [Fact]
    public void ACopyOntoTheMemoryItReadsKeepsItsOrder()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan!);
        const int room = 4 * 1024 * 1024;
        const int shift = 0x10000;
        const int size = 2 * 1024 * 1024;
        var from = harness.MapBacked(room, ReadWrite);
        Assert.True(harness.Memory.TryHoldRangeAtOrAbove(from + room, room, harness.Granularity, out var to));
        Assert.True(harness.Memory.TryMapBacked(to, room, 0, ReadWrite, out _));
        harness.Gpu.Register(to, room, ReadWrite);
        harness.Worker.Run(static () => { });
        var expected = Noise(room, 3);
        harness.Write(from, expected);
        for (var done = 0; done < size; done += shift) Array.Copy(expected, done, expected, done + shift, shift);

        harness.Worker.Run(() => harness.Cache.CopyBuffer(to + shift, from, size, dstGds: false, srcGds: false));

        Assert.Equal(0ul, harness.Cache.SharedHostCopyBytes);
        Assert.Equal(expected, harness.ReadBacking(from, room));
        harness.Shutdown();
    }
}
