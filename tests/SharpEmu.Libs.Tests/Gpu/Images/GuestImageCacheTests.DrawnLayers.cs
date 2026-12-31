// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// An array of targets whose memory the title has given to other things, layer by layer, while the image may still have the only bytes of some.
public sealed partial class GuestImageCacheTests
{
    private const ulong TargetLayerBytes = 4UL << 20;
    private const int TargetLayerTexels = 1024 * 1024;

    private static ImageRequest TargetArray(ulong address, uint layers = 4, GuestTileMode mode = GuestTileMode.RenderTarget)
    {
        var request = LinearRequest(address, layers * TargetLayerBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(1024, 1024, 1), layers, 4, 1);
        request.Description.TileMode = mode;
        return request;
    }

    // A pass whose target names one layer.
    private static void DrawLayer(CacheHarness harness, ResourceSlotIdentifier id, in ImageRequest array, uint layer, uint value)
    {
        var target = array;
        target.Role = ImageRole.ColorTarget;
        target.View = target.View with { Type = ImageViewType.Type2D, BaseLayer = layer, LayerCount = 1, Usage = ImageUsageFlags.ColorAttachmentBit };
        harness.Worker.Run(() =>
        {
            _ = harness.Images.AcquireColorTargetView(id, target);
            ClearLayer(harness, id, layer, value);
        });
    }

    private static unsafe void ClearLayer(CacheHarness harness, ResourceSlotIdentifier id, uint layer, uint value)
    {
        var command = new CommandBuffer(harness.Scheduler.Current.Handle);
        var image = harness.Images.GetImage(id);
        image.Transition(AccessFlags.TransferWriteBit, null, command);
        var clear = new ClearColorValue { Uint32_0 = value };
        var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, layer, 1);
        harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
    }

    private static ResourceSlotIdentifier DrawnArray(CacheHarness harness, ulong address, out ImageRequest request, params uint[] values)
    {
        harness.Write(address, new byte[4 * TargetLayerBytes]);
        request = TargetArray(address);
        var id = harness.Acquire(ref request);
        for (var layer = 0u; layer < values.Length; layer++)
        {
            if (values[layer] != 0) DrawLayer(harness, id, request, layer, values[layer]);
        }

        return id;
    }

    // A worker looked for images in front of the draws, so the join only marks what a writable binding covers.
    private static void JoinWrite(CacheHarness harness, ulong address, ulong size, uint? value = null) => harness.Worker.Run(() =>
    {
        var (buffer, offset) = harness.Cache.ObtainBuffer(address, size, isWritten: true);
        harness.Images.InvalidateMemoryCopiesFromGpu(address, size);
        if (value is { } word) buffer.Fill(offset, size, word);
    });

    private static int[] TexelsPerLayer(CacheHarness harness, ResourceSlotIdentifier id, ImageRequest request, params uint[] values)
    {
        Assert.Equal(id, harness.Acquire(ref request, exactFormat: true));
        var texels = MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(harness.Image(id))).ToArray();
        return [.. values.Select((value, layer) => texels.AsSpan(layer * TargetLayerTexels, TargetLayerTexels).Count(value))];
    }

    private static uint[] MemoryWords(CacheHarness harness, ulong address, ulong size)
    {
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, isWritten: false, allowStream: false));
        return MemoryMarshal.Cast<byte, uint>(harness.ReadBufferBytes(buffer, offset, size)).ToArray();
    }

    // A formatted binding, or a fill, that the render thread records.
    private static void TakingWrite(CacheHarness harness, ulong address, uint value) => harness.Worker.Run(() =>
    {
        harness.Images.PublishImagesUnderFormattedWrite(address, 0x1000);
        var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x1000, isWritten: true, isTexelBuffer: true);
        harness.Images.InvalidateMemoryFromGpuAfterPublish(address, 0x1000);
        buffer.Fill(offset, 0x1000, value);
    });

    private static ImageRequest InAnotherFormat(ImageRequest request)
    {
        request.Description.PixelFormat = Format.R32Sfloat;
        request.Description.GuestFormat = GuestPixelFormat.Bits32Float;
        request.View = request.View with { Format = Format.R32Sfloat };
        return request;
    }

    // The scan has reported it.
    private static void StoreThroughAddress(CacheHarness harness, ulong address, uint value) => harness.Worker.Run(() =>
    {
        var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x1000, isWritten: false, allowStream: false);
        buffer.Fill(offset, 0x1000, value);
        harness.Cache.NoteDeviceAddressWrites(address, 0x1000);
    });

    // A pass names the layer, and does not draw into all of it.
    private static void BindLayer(CacheHarness harness, ResourceSlotIdentifier id, in ImageRequest array, uint layer)
    {
        var target = array;
        target.Role = ImageRole.ColorTarget;
        target.View = target.View with { Type = ImageViewType.Type2D, BaseLayer = layer, LayerCount = 1, Usage = ImageUsageFlags.ColorAttachmentBit };
        harness.Worker.Run(() => _ = harness.Images.AcquireColorTargetView(id, target));
    }

    private static void GuestWrite(CacheHarness harness, ulong address, uint value)
    {
        harness.WriteFault(address);
        harness.Write(address, MemoryMarshal.AsBytes(Enumerable.Repeat(value, 0x400).ToArray().AsSpan()).ToArray());
    }

    // A title draws the first layer of an array it is done with, and has given the memory of the others to something else. The layer lasts whatever is written
    // next to it, and the others show what was written.
    [Theory]
    [InlineData("nothing", false)]
    [InlineData("a raw write that the join only marks", false)]
    [InlineData("a raw write that the join only marks", true)]
    [InlineData("a guest write", false)]
    [InlineData("a guest write", true)]
    [InlineData("a store through an address", true)]
    [InlineData("a use in another format", true)]
    public void TheDrawnLayerOutlivesWritesToTheMemoryOfTheOthers(string first, bool othersDrawnBefore)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * TargetLayerBytes, ReadWrite);
        var id = DrawnArray(harness, address, out var request, othersDrawnBefore ? [0x10, 0x10, 0x10, 0x10] : []);
        DrawLayer(harness, id, request, 0, 0x77);
        var written = address + TargetLayerBytes;
        if (first.StartsWith("a raw", StringComparison.Ordinal))
        {
            JoinWrite(harness, written, 0x1000, 0x11);
        }
        else if (first.StartsWith("a guest", StringComparison.Ordinal))
        {
            GuestWrite(harness, written, 0x11);
        }
        else if (first.StartsWith("a store", StringComparison.Ordinal))
        {
            StoreThroughAddress(harness, written, 0x11);
            JoinWrite(harness, address + 3 * TargetLayerBytes, 0x1000);
        }
        else if (first.StartsWith("a use", StringComparison.Ordinal))
        {
            var other = InAnotherFormat(request);
            harness.Acquire(ref other, exactFormat: true);
            JoinWrite(harness, written, 0x1000, 0x11);
        }

        TakingWrite(harness, address + 2 * TargetLayerBytes, 0x33);

        Assert.Equal([TargetLayerTexels, first == "nothing" ? 0 : 0x400, 0x400], TexelsPerLayer(harness, id, request, 0x77, 0x11, 0x33));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // The next use reads the layer that the write touched and the one that was written before it. The image keeps the others.
    [Fact]
    public void AWriteLeavesTheLayersThatMemoryHasNothingNewerOf()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * TargetLayerBytes, ReadWrite);
        var id = DrawnArray(harness, address, out var request, 0x10, 0x11, 0x12, 0x13);
        JoinWrite(harness, address + TargetLayerBytes, 0x1000, 0x55);

        TakingWrite(harness, address + 2 * TargetLayerBytes, 0x33);

        Assert.Equal([TargetLayerTexels, 0x400, 0x400, TargetLayerTexels], TexelsPerLayer(harness, id, request, 0x10, 0x55, 0x33, 0x13));
        harness.Shutdown();
    }

    // The memory of a layer becomes the newer while the GPU owns the array, which only takes note of it. A pass that names the layer again does not read it.
    [Theory]
    [InlineData("a raw write that the join only marks", 0x400)]
    [InlineData("a store through an address", 0x400)]
    [InlineData("a write into an image inside the layer", 0x400)]
    [InlineData("a newer image goes to memory", MaskTexels)]
    [InlineData("the array is copied into another format", 0x400)]
    [InlineData("a guest write that a resolve covers unread", 0x400)]
    public void WhatWasWrittenInFrontOfTheTakeIsRead(string how, int texels)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * TargetLayerBytes, ReadWrite);
        var id = DrawnArray(harness, address, out var request, 0x10, 0x11, 0x12, 0x13);
        JoinWrite(harness, address + 3 * TargetLayerBytes, 0x1000);
        var newer = address + TargetLayerBytes;
        if (how.StartsWith("a raw", StringComparison.Ordinal))
        {
            JoinWrite(harness, newer, 0x1000, 0x55);
        }
        else if (how.StartsWith("a store", StringComparison.Ordinal))
        {
            StoreThroughAddress(harness, newer, 0x55);
        }
        else if (how.StartsWith("a write into", StringComparison.Ordinal))
        {
            var inner = Color32(newer, 0x400);
            harness.Acquire(ref inner);
            TakingWrite(harness, newer, 0x55);
        }
        else if (how.StartsWith("a newer", StringComparison.Ordinal))
        {
            GpuWrittenMask(harness, newer, 0x55);
            harness.Worker.Run(() => harness.Images.PublishImagesUnderRawRead(newer, MaskBytes));
        }
        else if (how.StartsWith("the array", StringComparison.Ordinal))
        {
            JoinWrite(harness, newer, 0x1000, 0x55);
            request = InAnotherFormat(request);
            id = harness.Acquire(ref request, exactFormat: true);
        }
        else
        {
            GuestWrite(harness, newer, 0x55);
            harness.MarkGpuWritten(id);
            JoinWrite(harness, address + 3 * TargetLayerBytes, 0x1000);
        }

        BindLayer(harness, id, request, 1);
        DrawLayer(harness, id, request, 0, 0x3F000000);
        TakingWrite(harness, address + 2 * TargetLayerBytes, 0x33);

        Assert.Equal(texels, TexelsPerLayer(harness, id, request, 0, 0x55)[1]);
        harness.Shutdown();
    }

    [Theory]
    [InlineData("a raw write", false)]
    [InlineData("a raw write", true)]
    [InlineData("a store through an address", false)]
    [InlineData("a store through an address", true)]
    [InlineData("a guest write", false)]
    [InlineData("a guest write that no layer is told of", false)]
    [InlineData("another taking write", false)]
    [InlineData("a write that is known to replace the whole array", false)]
    public void WhatIsWrittenBehindTheTakeIsRead(string how, bool readBetween)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * TargetLayerBytes, ReadWrite);
        var id = DrawnArray(harness, address, out var request, 0x10, 0x11, 0x12, 0x13);
        JoinWrite(harness, address + TargetLayerBytes, 0x1000);
        TakingWrite(harness, address + 2 * TargetLayerBytes, 0x33);
        if (readBetween) Assert.Equal(TargetLayerTexels, TexelsPerLayer(harness, id, request, 0x10)[0]);
        var later = address + 3 * TargetLayerBytes;
        switch (how)
        {
            case "a raw write":
                JoinWrite(harness, later, 0x1000, 0x55);
                break;
            case "a store through an address":
                StoreThroughAddress(harness, later, 0x55);
                break;
            case "a guest write":
                GuestWrite(harness, later, 0x55);
                break;
            case "a guest write that no layer is told of":
                GuestWrite(harness, later, 0x55);
                harness.Image(id).InvalidateCpuWrite(later, 0x1000);
                break;
            case "another taking write":
                TakingWrite(harness, later, 0x55);
                break;
            default:
                harness.Worker.Run(() => harness.Images.TakeImagesInsideWholeWrite(address, 4 * TargetLayerBytes));
                TakingWrite(harness, later, 0x55);
                break;
        }

        var texels = TexelsPerLayer(harness, id, request, 0x10, 0, 0x33, 0x55);
        Assert.Equal((how.EndsWith("array", StringComparison.Ordinal) || how.EndsWith("told of", StringComparison.Ordinal) ? 0 : TargetLayerTexels, 0x400), (texels[0], texels[3]));
        harness.Shutdown();
    }

    // The refresh behind the first take brought the layers and their memory together again.
    [Fact]
    public void ALayerThatWasReadAgainCountsWhenItIsDrawnAgain()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * TargetLayerBytes, ReadWrite);
        var id = DrawnArray(harness, address, out var request, 0x10, 0x11, 0x12, 0x13);
        JoinWrite(harness, address, 0x1000, 0x55);
        TakingWrite(harness, address + 2 * TargetLayerBytes, 0x33);
        DrawLayer(harness, id, request, 0, 0x77);
        JoinWrite(harness, address + TargetLayerBytes, 0x1000, 0x55);

        TakingWrite(harness, address + 2 * TargetLayerBytes, 0x33);

        Assert.Equal([TargetLayerTexels], TexelsPerLayer(harness, id, request, 0x77));
        harness.Shutdown();
    }
}
