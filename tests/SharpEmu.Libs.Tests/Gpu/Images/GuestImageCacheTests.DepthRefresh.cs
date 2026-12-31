// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// A depth target whose memory was written behind its last pass: the next bind reads the memory, unless the HTile reads as cleared.
public sealed partial class GuestImageCacheTests
{
    private const uint HtileLayerBytes = 0x100;
    private const float InMemory = 0.75f;
    private const float ClearValue = 0.25f;

    private static (ImageRequest Request, ulong Address, ulong Htile) RewrittenDepth(CacheHarness harness, uint layers)
    {
        var address = harness.MapBacked(0x20000, ReadWrite);
        var htile = address + 0x10000;
        harness.Write(htile, Enumerable.Repeat((byte)0xff, (int)(layers * HtileLayerBytes)).ToArray());
        harness.Write(address, Bytes(Enumerable.Repeat(InMemory, 16 * (int)layers).ToArray()));
        var request = HtileDepth(address, htile, layers);
        request.Description.Metadata.Range = new GuestSpan(htile, layers * HtileLayerBytes);
        return (request, address, htile);
    }

    private static void Bind(CacheHarness harness, ResourceSlotIdentifier id, ImageRequest request, float? clear, bool join = false) => harness.Worker.Run(() =>
    {
        if (join) harness.Images.ApplySliceUse(id, request, DepthTargetUse.Full, clear);
        else _ = harness.Images.AcquireDepthTargetView(id, request, DepthTargetUse.Full, clear);
    });

    private static float[] DepthOf(CacheHarness harness, ResourceSlotIdentifier id) =>
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(harness.ReadImageBytes(harness.Image(id), ImageAspectFlags.DepthBit)).ToArray();

    [Theory]
    [InlineData("clear", 1u, false, true)]
    [InlineData("clear", 1u, true, true)]
    [InlineData("clear", 3u, false, true)]
    [InlineData("clear", 1u, false, true, true)]
    [InlineData("no clear", 1u, false, false)]
    [InlineData("clear of some layers", 3u, false, false)]
    [InlineData("bind of some layers", 3u, false, false)]
    [InlineData("no value", 1u, false, false)]
    public void ADepthBindTakesTheClearOfItsHtileInPlaceOfItsMemory(string kind, uint layers, bool cpuWrite, bool cleared, bool join = false)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var (request, address, htile) = RewrittenDepth(harness, layers);
        var id = harness.Find(ref request);
        Bind(harness, id, request, 1f);
        for (var layer = 0u; layer < layers; layer++) Assert.True(harness.Images.SetMetadataSlice(htile, layer, false));

        // The first bind read the memory: no fill had said what its HTile holds. Others follow it into the same bytes.
        Assert.All(DepthOf(harness, id), depth => Assert.Equal(InMemory, depth));
        harness.Worker.Run(() => harness.Image(id).ClearDepth(1f));
        if (cpuWrite) harness.ImageStore.MarkCpuWrite(address, layers * 64);
        else harness.Worker.Run(() => harness.Cache.FillBuffer(address, layers * 64, BitConverter.SingleToUInt32Bits(InMemory), isGds: false));
        Assert.True(harness.Image(id).IsBufferModified || harness.Image(id).IsCpuDirty);
        if (kind != "no clear") Assert.True(harness.Images.ClearMetadata(htile, 0, kind == "clear of some layers" ? (layers - 1) * HtileLayerBytes : 0));

        if (kind == "bind of some layers") request.View = request.View with { LayerCount = layers - 1 };
        Bind(harness, id, request, kind == "no value" ? null : ClearValue, join);
        Assert.False(harness.Image(id).IsBufferModified);
        Assert.False(harness.Image(id).IsCpuDirty);
        Assert.All(DepthOf(harness, id), depth => Assert.Equal(cleared ? ClearValue : InMemory, depth));

        // The pass still loads the clear itself.
        Assert.Equal(kind != "no clear", harness.Images.IsMetadataCleared(htile, 0));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // The first bind of a target over words that the guest filled earlier, with every layer uniform or not.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheFirstDepthBindTakesAnEarlierHtileFillInPlaceOfItsMemory(bool everyLayer)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var (request, _, htile) = RewrittenDepth(harness, 3);
        Assert.False(harness.Images.TryAbsorbDccFill(htile, 3 * HtileLayerBytes, 0));
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(htile, 3 * HtileLayerBytes, 0));
        if (!everyLayer)
        {
            harness.Write(htile + 3 * HtileLayerBytes - 4, [0xff, 0xff, 0xff, 0xff]);
            harness.ImageStore.MarkCpuWrite(htile + 3 * HtileLayerBytes - 4, 4);
        }

        request.Description.HtileClearMask = 0;
        var id = harness.Find(ref request);
        Bind(harness, id, request, ClearValue);
        Assert.All(DepthOf(harness, id), depth => Assert.Equal(everyLayer ? ClearValue : InMemory, depth));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void AClearOfTheDepthLeavesTheStencilPlaneToItsMemory()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var (request, address, htile) = RewrittenDepth(harness, 1);
        var plane = new GuestSpan(address + 0x8000, 16);
        request.Description.Stencil = plane;
        request.Description.PixelFormat = Format.D32SfloatS8Uint;
        request.View = request.View with { Format = Format.D32SfloatS8Uint, Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var id = harness.Find(ref request);
        Bind(harness, id, request, 1f);
        Assert.True(harness.Images.SetMetadataSlice(htile, 0, false));

        var stencil = Enumerable.Range(0x20, 16).Select(value => (byte)value).ToArray();
        harness.Write(plane.Address, stencil);
        harness.ImageStore.MarkCpuWrite(plane.Address, plane.Size);
        harness.ImageStore.MarkCpuWrite(address, 64);
        Assert.True(harness.Images.ClearMetadata(htile, 0x300));
        Bind(harness, id, request, ClearValue);
        Assert.All(DepthOf(harness, id), depth => Assert.Equal(ClearValue, depth));
        Assert.Equal(stencil, harness.ReadImageBytes(harness.Image(id), ImageAspectFlags.StencilBit)[..16]);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }
}
