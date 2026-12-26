// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

[Collection(SchedulingStateCollection.Name)]
public sealed class MeshIndexGroupsTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    [Theory]
    [InlineData(2u)]
    [InlineData(4u)]
    public void Build_KeepsEveryTriangleInOrderWithinTheLimits(uint elementSize)
    {
        const int side = 24;
        var indices = new List<uint>();
        for (var y = 0; y < side; y++)
        {
            for (var x = 0; x < side; x++)
            {
                var corner = (uint)(y * (side + 1) + x);
                indices.AddRange([corner, corner + 1, corner + side + 1, corner + 1, corner + side + 2, corner + side + 1]);
            }
        }

        indices.AddRange([7, 7, 7]);
        var bytes = elementSize == 4
            ? MemoryMarshal.AsBytes(indices.ToArray().AsSpan()).ToArray()
            : MemoryMarshal.AsBytes(indices.Select(index => (ushort)index).ToArray().AsSpan()).ToArray();
        var request = new MeshIndexGroupRequest(0x1000, (uint)indices.Count, elementSize, 64, 64);
        var wordsPerGroup = (int)MeshIndexGroups.WordsPerGroup(64, 64);
        var records = new uint[MeshIndexGroups.MaximumGroups(request) * wordsPerGroup];

        var groupCount = MeshIndexGroups.Build(bytes, request, records);

        var decoded = new List<uint>();
        for (var group = 0; group < groupCount; group++)
        {
            var record = records.AsSpan(group * wordsPerGroup, wordsPerGroup);
            var (vertices, primitives) = (record[0] & 0xFFFF, record[0] >> 16);
            Assert.InRange(vertices, 1u, 64u);
            Assert.InRange(primitives, 1u, 64u);
            Assert.Equal((int)vertices, record.Slice(1, (int)vertices).ToArray().Distinct().Count());
            for (var primitive = 0; primitive < primitives; primitive++)
            {
                var corners = record[1 + 64 + primitive];
                for (var corner = 0; corner < 3; corner++)
                {
                    var position = (corners >> (corner * 8)) & 0xFF;
                    Assert.True(position < vertices);
                    decoded.Add(record[(int)(1 + position)]);
                }
            }
        }

        Assert.Equal(indices, decoded);
        Assert.True(groupCount <= 22);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cache_DropsTheGroupsOfAnIndexBufferTheGuestWrote(bool recordedStore)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var harness = new CacheHarness(fixture.Vulkan);
        var address = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        harness.Write(address, MemoryMarshal.AsBytes(Enumerable.Range(0, 300).Select(index => (ushort)index).ToArray().AsSpan()).ToArray());
        harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 600, false, requiresDeviceAddress: true));
        using var cache = new MeshIndexGroupCache(harness.Cache, bytes => new GpuBuffer(fixture.Vulkan.DeviceInfo, harness.Scheduler,
            GpuMemoryPlacement.StreamRing, 0, GpuBuffer.AddressedFlags, bytes), startThread: false);
        var request = new MeshIndexGroupRequest(address, 300, 2, 64, 64);
        cache.TryGet(request, out _);
        cache.Update();
        cache.TryGet(request, out _);
        cache.BuildQueued();
        Assert.True(cache.TryGet(request, out var groups));
        Assert.Equal(5u, groups.GroupCount);

        if (recordedStore)
            harness.Worker.Run(() => Assert.True(harness.Cache.TryLandRecordedStore(address + 64, [0, 0, 1, 0])));
        else
            harness.Cache.InvalidateMemory(address + 64, 4);
        Assert.False(cache.TryGet(request, out _));
        harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 600, false, requiresDeviceAddress: true));
        Assert.False(cache.TryGet(request, out _));
        harness.Shutdown();
    }
}
