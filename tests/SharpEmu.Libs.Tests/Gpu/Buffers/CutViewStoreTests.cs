// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

[Collection(SchedulingStateCollection.Name)]
public sealed unsafe class CutViewStoreTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    // An unmap of a part of a view maps the rest of it again. A thread stores into protected pages of the rest all the while: a store that
    // finds its page writable for that moment raises no fault, and has to reach the GPU copy all the same. gpuBytes: how much of each page,
    // from its start, the GPU has written since guest memory had the newest bytes.
    [Theory]
    [InlineData(0ul)]
    [InlineData(0x100ul)]
    [InlineData(TrackerLayout.PageBytes)]
    public void AStoreIntoTheRestOfACutViewReachesTheGpuCopy(ulong gpuBytes)
    {
        if (!OperatingSystem.IsWindows() || fixture.Vulkan is not { } vulkan || !GatePrerequisites.Ready(vulkan)) return;
        const ulong page = TrackerLayout.PageBytes;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(vulkan);
        var (granule, rest) = (harness.Granularity, 3 * harness.Granularity);
        Assert.True(harness.Memory.TryHoldRangeAtOrAbove(0x2_0000_0000, rest + granule, granule, out var address));
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var landed = 0;
            for (var round = 1u; round <= 300 && landed < 40; round++)
            {
                Assert.True(harness.Memory.TryMapBacked(address, rest + granule, 0, ReadWrite, out _));
                harness.Gpu.Register(address, rest + granule, ReadWrite);
                harness.Worker.Run(() =>
                {
                    _ = harness.Cache.ObtainBuffer(address, rest, isWritten: false);
                    for (var start = address; gpuBytes != 0 && start < address + rest; start += page)
                    {
                        var (buffer, offset) = harness.Cache.ObtainBuffer(start, gpuBytes, isWritten: true);
                        buffer.Fill(offset, gpuBytes, 0xCCCCCCCC);
                    }
                });
                var stores = StoreWhile(address, rest, round << 16, () => harness.Worker.Run(() => Unmap(address + rest, granule)));
                landed += stores.Count;

                var (copy, begin) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, rest, isWritten: false));
                var words = MemoryMarshal.Cast<byte, uint>(harness.ReadBack(copy, begin, rest));
                for (var at = 0; at < words.Length; at++)
                {
                    if (stores.TryGetValue(at, out var value)) Assert.Equal(value, words[at]);
                    else if ((ulong)at * sizeof(uint) % page < gpuBytes) Assert.Equal(0xCCCCCCCC, words[at]);
                }

                foreach (var (at, value) in stores)
                {
                    var word = address + (ulong)at * sizeof(uint);
                    if (gpuBytes != 0) Assert.True(harness.Store.DownloadToCpu(word, sizeof(uint)));
                    Assert.Equal(value, BitConverter.ToUInt32(harness.ReadBacking(word, sizeof(uint))));
                }

                harness.Worker.Run(() => Unmap(address, rest));
            }
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();

        void Unmap(ulong start, ulong size)
        {
            harness.Gpu.Unregister(start, size);
            Assert.True(harness.Memory.TryUnmapBacked(start, size));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStoreFoundLaterLandsOverTheBytesOfTheGpu(bool underImage)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var harness = new CacheHarness(fixture.Vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        if (underImage)
        {
            var request = Color32(address, 1024);
            _ = harness.Acquire(ref request);
        }

        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x1000, isWritten: true);
            buffer.Fill(offset, 0x1000, 0xCCCCCCCC);
        });
        harness.Write(address + 16, BitConverter.GetBytes(5u));
        harness.Worker.Run(() => harness.Store.StoreOverGpuData(address + 16, BitConverter.GetBytes(5u)));
        Assert.True(harness.Store.DownloadToCpu(address, 4));
        Assert.Equal([0xCCCCCCCC, 5u, 0xCCCCCCCC], MemoryMarshal.Cast<byte, uint>(harness.ReadBacking(address + 12, 12)).ToArray());
        var (copy, begin) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x1000, isWritten: false));
        Assert.Equal([0xCCCCCCCC, 5u, 0xCCCCCCCC], MemoryMarshal.Cast<byte, uint>(harness.ReadBack(copy, begin + 12, 12)).ToArray());
        harness.Shutdown();
    }

    // The last value that landed in each word. The system copies the values, so a store to a protected page fails instead of raising a fault here.
    private static Dictionary<int, uint> StoreWhile(ulong address, ulong size, uint value, Action cut)
    {
        var landed = new Dictionary<int, uint>();
        var stop = false;
        using var started = new ManualResetEventSlim();
        var writer = new Thread(() =>
        {
            var random = new System.Random((int)value);
            started.Set();
            while (!Volatile.Read(ref stop))
            {
                var at = (random.Next((int)(size / TrackerLayout.PageBytes)) * (int)TrackerLayout.PageBytes + 0x400) / sizeof(uint);
                var next = ++value;
                if (ReadProcessMemory(-1, &next, address + (ulong)at * sizeof(uint), sizeof(uint), null)) landed[at] = next;
            }
        });
        writer.Start();
        started.Wait();
        try { cut(); }
        finally
        {
            Volatile.Write(ref stop, true);
            writer.Join();
        }

        return landed;
    }

    [DllImport("kernel32")]
    private static extern bool ReadProcessMemory(nint process, void* from, ulong to, nuint size, nuint* read);
}
