// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    [Theory]
    [InlineData(false, 0, false)] // A new proxy already needs a guest upload.
    [InlineData(true, 0, false)] // A clean native image must survive becoming a proxy.
    [InlineData(true, 1, false)] // A tracked CPU update supersedes the native image.
    [InlineData(true, 2, false)] // A buffer update supersedes the native image.
    [InlineData(true, 3, false)] // A page-only invalidation leaves the plane unchanged.
    [InlineData(true, 4, false)] // A changed maybe-dirty hash supersedes the native image.
    [InlineData(false, 0, true)]
    [InlineData(true, 0, true)]
    [InlineData(true, 1, true)]
    [InlineData(true, 2, true)]
    [InlineData(true, 3, true)]
    [InlineData(true, 4, true)]
    public void StencilAssociation_PreservesSelectedPlane(bool materialize, int update, bool normalized)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        var bAddress = address + 0xe000;
        byte[] a = [0x00, 0x01, 0x11, 0xa0];
        byte[] b = [0x80, 0xa0, 0x11, 0x99];
        var depthBytes = Bytes(0.75f, 0.75f, 0.75f, 0.75f);
        harness.Write(depthAddress, depthBytes);
        harness.Write(aAddress, a);
        harness.Write(bAddress, b);

        var ordinary = LinearRequest(aAddress, 4, normalized ? Format.R8Unorm : Format.R8Uint,
            normalized ? GuestPixelFormat.Bits8UNorm : GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        var aId = materialize ? harness.Acquire(ref ordinary) : default;
        if (materialize)
        {
            harness.Finish();
            var source = harness.Image(aId);
            Assert.True(source.Backing.Exists);
            Assert.False(source.DepthOwner.IsValid);
            Assert.False(source.IsCpuDirty);
            Assert.False(source.IsBufferModified);
            Assert.False(source.IsGpuModified);
            Assert.Equal(a, harness.ReadImageBytes(source));
        }

        var depth = AsDepthTarget(LinearRequest(depthAddress, 16, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(bAddress, 4);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthId = harness.Acquire(ref depth);
        byte[] Stencil() => harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.StencilBit)[..4];
        Assert.Equal(depthBytes, harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.DepthBit));
        Assert.Equal(b, Stencil());

        // Reuse must not restore an old plane over the selected attachment.
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(b, Stencil());
        if (update == 1)
        {
            a = [0x07, 0x08, 0x09, 0x0a];
            harness.Write(aAddress, a);
            Assert.True(harness.WriteFault(aAddress));
        }
        else if (update == 2)
        {
            a = [0x42, 0x42, 0x42, 0x42];
            harness.Worker.Run(() => harness.Cache.FillBuffer(aAddress, 4, 0x42424242, false));
        }
        else if (update is 3 or 4)
        {
            harness.Worker.Run(() => harness.Images.InvalidateMemory(aAddress + 16, 4));
            Assert.True(harness.Image(aId).IsMaybeCpuDirty);
            if (update == 4)
            {
                a = [0x31, 0x72, 0xa5, 0xfe];
                harness.Write(aAddress, a);
            }
        }

        depth.Description.Stencil = new GuestSpan(aAddress, 4);
        Assert.Equal(depthId, harness.Acquire(ref depth));
        var proxy = harness.ProxyAt(aAddress, 4);
        if (materialize) Assert.Equal(aId, proxy);
        Assert.Equal(depthId, harness.Image(proxy).DepthOwner);
        harness.Finish();
        Assert.Equal(depthBytes, harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.DepthBit));
        Assert.Equal(a, Stencil());
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(a, Stencil());
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // A depth/stencil target whose draws neither test nor write stencil leaves the plane's memory to the guest. A colour texture
    // the title keeps there stays its own image, whichever of the two was made first, and its bindings are not led to the depth image.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StencilAssociation_UnusedStencilLeavesAColorTextureOverThePlaneAlone(bool textureFirst)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var planeAddress = address + 0xd000;
        byte[] texels = [0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90, 0xa0, 0xb0, 0xc0, 0xd0, 0xe0, 0xf0, 0xff];
        harness.Write(depthAddress, Bytes(0.5f, 0.5f, 0.5f, 0.5f));
        harness.Write(planeAddress, texels);

        var texture = LinearRequest(planeAddress, 16, Format.R8G8B8A8Srgb, GuestPixelFormat.Bits8_8_8_8Srgb,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1);
        var textureId = textureFirst ? harness.Acquire(ref texture) : default;
        harness.Finish();

        var depth = AsDepthTarget(LinearRequest(depthAddress, 16, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(planeAddress, 16);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthId = harness.AcquireDepth(ref depth, new DepthTargetUse(ImageAspectFlags.DepthBit, false));
        harness.Finish();

        Assert.False(harness.ProxyAt(planeAddress, 16).IsValid);
        if (!textureFirst) textureId = harness.Acquire(ref texture);
        var found = harness.Find(ref texture);
        Assert.Equal(textureId, found);
        Assert.NotEqual(depthId, found);
        Assert.False(harness.Image(found).DepthOwner.IsValid);
        Assert.False(harness.Image(found).Description.IsDepth);
        Assert.Equal(Format.R8G8B8A8Srgb, harness.Image(found).Backing.Format);
        var resolution = new TextureRequestResolution(texture, false, Format.R8G8B8A8Srgb, 0);
        Assert.Equal(found, ImageRequestBuilders.ValidateTextureOwner(harness.Images, found, resolution));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // Stencil use claims the plane: a stencil test alone reads it, so the record holds the guest's bytes either way.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StencilAssociation_UsedStencilClaimsThePlane(bool stencilWrite)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var planeAddress = address + 0xd000;
        byte[] plane = [0x01, 0x02, 0x03, 0x04];
        harness.Write(depthAddress, Bytes(0.5f, 0.5f, 0.5f, 0.5f));
        harness.Write(planeAddress, plane);

        var depth = AsDepthTarget(LinearRequest(depthAddress, 16, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(planeAddress, 4);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var use = new DepthTargetUse(stencilWrite ? ImageAspectFlags.StencilBit : ImageAspectFlags.None, true);
        var depthId = harness.AcquireDepth(ref depth, use);
        harness.Finish();

        var record = harness.ProxyAt(planeAddress, 4);
        Assert.True(record.IsValid);
        Assert.Equal(depthId, harness.Image(record).DepthOwner);
        Assert.Equal(plane, harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.StencilBit)[..4]);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // An ordinary image the guest makes over the plane's memory after the depth image took the plane holds the guest's
    // older bytes. Finding the attachment again keeps the depth image's own plane record, so it neither adopts that image
    // nor restores its bytes over the stencil the GPU wrote.
    [Fact]
    public unsafe void StencilAssociation_KeepsTheDepthImagesOwnPlaneRecord()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var stencilAddress = address + 0xd000;
        var depthBytes = Bytes(0.75f, 0.5f, 0.25f, 1f);
        harness.Write(depthAddress, depthBytes);
        harness.Write(stencilAddress, [0x01, 0x02, 0x03, 0x04]);
        var depth = AsDepthTarget(LinearRequest(depthAddress, 16, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(stencilAddress, 4);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthId = harness.Acquire(ref depth);
        var plane = harness.ProxyAt(stencilAddress, 4);
        Assert.Equal(depthId, harness.Image(plane).DepthOwner);
        byte[] Stencil() => harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.StencilBit)[..4];
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, Stencil());

        harness.Worker.Run(() =>
        {
            var owner = harness.Image(depthId);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            owner.Transition(AccessFlags.TransferWriteBit, null, command);
            var value = new ClearDepthStencilValue(0f, 0x6d);
            var range = new ImageSubresourceRange(ImageAspectFlags.StencilBit, 0, 1, 0, 1);
            _vulkan.Vk.CmdClearDepthStencilImage(command, owner.Backing.Handle, ImageLayout.General, &value, 1, &range);
            harness.Images.MarkGpuWritten(depthId);
        });
        byte[] written = [0x6d, 0x6d, 0x6d, 0x6d];
        Assert.Equal(written, Stencil());

        var other = harness.Worker.Run(() =>
        {
            var description = ImageDescription.Create();
            description.Data = new GuestSpan(stencilAddress, 4);
            description.Extent = new Extent3D(4, 1, 1);
            return harness.Images.InsertImageForTest(description);
        });
        Assert.NotEqual(plane, other);

        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(written, Stencil());
        Assert.Equal(depthId, harness.Image(plane).DepthOwner);
        Assert.False(harness.Image(other).DepthOwner.IsValid);
        Assert.Equal(depthBytes, harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.DepthBit));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // A shader that reads a depth target's stencil plane through an R8 texture of the plane's memory (a lighting
    // classification pass) reads the stencil the GPU wrote. The plane's record holds no format, so the lookup used to miss it
    // and make an ordinary image of the guest's older bytes (a constant clear value), which every later lookup reused.
    [Theory]
    [InlineData(Format.R8Uint, false)]
    [InlineData(Format.R8Uint, true)]
    [InlineData(Format.R8Unorm, false)]
    public unsafe void StencilPlaneTexture_FindsTheDepthImageThatHoldsTheGpuStencil(Format viewFormat, bool ordinaryFirst)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var stencilAddress = address + 0xd000;
        harness.Write(depthAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(stencilAddress, [0x07, 0x07, 0x07, 0x07]);
        var depth = AsDepthTarget(LinearRequest(depthAddress, 16, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(stencilAddress, 4);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthId = harness.Acquire(ref depth);
        var plane = harness.ProxyAt(stencilAddress, 4);
        Assert.Equal(depthId, harness.Image(plane).DepthOwner);
        harness.Worker.Run(() =>
        {
            var owner = harness.Image(depthId);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            owner.Transition(AccessFlags.TransferWriteBit, null, command);
            var value = new ClearDepthStencilValue(0f, 0x6d);
            var range = new ImageSubresourceRange(ImageAspectFlags.StencilBit, 0, 1, 0, 1);
            _vulkan.Vk.CmdClearDepthStencilImage(command, owner.Backing.Handle, ImageLayout.General, &value, 1, &range);
            harness.Images.MarkGpuWritten(depthId);
        });

        ResourceSlotIdentifier other = default;
        if (ordinaryFirst)
        {
            // An ordinary image over the plane, as an earlier lookup made it: it holds the guest's 0x07 bytes.
            var ordinary = LinearRequest(stencilAddress, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
                GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
            other = harness.Worker.Run(() => harness.Images.InsertImageForTest(ordinary.Description));
        }

        var texture = LinearRequest(stencilAddress, 4, viewFormat,
            viewFormat == Format.R8Unorm ? GuestPixelFormat.Bits8UNorm : GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        // A recording worker's read-only lookup finds the record too, so the draw stays off the serial path.
        var sliceTexture = texture;
        Assert.True(harness.Images.TryFindImageForSlice(ref sliceTexture, false, out var sliceFound));
        Assert.Equal(plane, sliceFound);
        var found = harness.Find(ref texture);
        Assert.Equal(plane, found);
        if (ordinaryFirst) Assert.NotEqual(other, found);
        var resolution = new TextureRequestResolution(texture, false, viewFormat, 0);
        Assert.Equal(depthId, ImageRequestBuilders.ValidateTextureOwner(harness.Images, found, resolution));
        Assert.Equal(new byte[] { 0x6d, 0x6d, 0x6d, 0x6d }, harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.StencilBit)[..4]);

        // A second lookup of the same texture finds the record again (no remembered ordinary image wins).
        var again = LinearRequest(stencilAddress, 4, viewFormat,
            viewFormat == Format.R8Unorm ? GuestPixelFormat.Bits8UNorm : GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        Assert.Equal(plane, harness.Find(ref again));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public unsafe void StencilAssociation_RecordedWriterSupersedesOrdinaryPlane()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var aAddress = address + 0xd000;
        harness.Write(aAddress, [0x00, 0x01, 0x11, 0xa0]);
        var ordinary = LinearRequest(aAddress, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        var aId = harness.Acquire(ref ordinary);
        Assert.Equal(new byte[] { 0, 1, 17, 160 }, harness.ReadImageBytes(harness.Image(aId)));
        var depth = AsDepthTarget(LinearRequest(address + 0xc000, 16, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(aAddress, 4);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        // Finding is sufficient for a writer that completely defines both aspects.
        var depthId = harness.Find(ref depth);
        harness.Worker.Run(() =>
        {
            var owner = harness.Image(depthId);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            owner.Transition(AccessFlags.TransferWriteBit, null, command);
            var value = new ClearDepthStencilValue(0.75f, 0x6d);
            var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit, 0, 1, 0, 1);
            _vulkan.Vk.CmdClearDepthStencilImage(command, owner.Backing.Handle, ImageLayout.General, &value, 1, &range);
            harness.Images.MarkGpuWritten(depthId);
        });
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(new byte[] { 0x6d, 0x6d, 0x6d, 0x6d },
            harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.StencilBit)[..4]);
        Assert.Equal(Bytes(0.75f, 0.75f, 0.75f, 0.75f), harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.DepthBit));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public unsafe void StencilAssociation_PreservesNativeWriter(bool normalized, bool replaceDepth)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        var bAddress = address + 0xe000;
        var depthBytes = Bytes(0.75f, 0.5f, 0.25f, 1f);
        harness.Write(depthAddress, depthBytes);
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        harness.Write(bAddress, [0x80, 0xa0, 0x11, 0x99]);
        var ordinary = LinearRequest(aAddress, 4, normalized ? Format.R8Unorm : Format.R8Uint,
            normalized ? GuestPixelFormat.Bits8UNorm : GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        var aId = harness.Acquire(ref ordinary);
        harness.Worker.Run(() =>
        {
            var source = harness.Image(aId);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            source.Transition(AccessFlags.TransferWriteBit, null, command);
            var value = normalized ? new ClearColorValue(1f, 0f, 0f, 0f) : new ClearColorValue { Uint32_0 = 255 };
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            _vulkan.Vk.CmdClearColorImage(command, source.Backing.Handle, ImageLayout.General, &value, 1, &range);
            harness.Images.MarkGpuWritten(aId);
        });
        byte[] a = [255, 255, 255, 255];
        Assert.Equal(a, harness.ReadImageBytes(harness.Image(aId)));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, harness.Read(aAddress, 4));
        Assert.True(harness.Image(aId).IsGpuModified);

        var depth = AsDepthTarget(LinearRequest(depthAddress, 16, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(bAddress, 4);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthId = harness.Acquire(ref depth);
        if (replaceDepth)
        {
            var oldDepth = depthId;
            var color = AsStorage(LinearRequest(depthAddress, 16, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
                GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1));
            var colorId = harness.Acquire(ref color);
            Assert.NotEqual(oldDepth, colorId);
            Assert.Equal(depthBytes, harness.ReadImageBytes(harness.Image(colorId)));
            depthId = harness.Acquire(ref depth);
            Assert.NotEqual(oldDepth, depthId);
            Assert.NotEqual(colorId, depthId);
        }

        Assert.Equal(new byte[] { 0x80, 0xa0, 0x11, 0x99 },
            harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.StencilBit)[..4]);
        depth.Description.Stencil = new GuestSpan(aAddress, 4);
        var tick = harness.Scheduler.CurrentTick;
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(tick, harness.Scheduler.CurrentTick);
        Assert.Equal(aId, harness.ProxyAt(aAddress, 4));
        Assert.Equal(a, harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.StencilBit)[..4]);
        Assert.Equal(depthBytes, harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.DepthBit));

        // A later attachment writer supersedes the ordinary backing. Reuse may
        // not copy that stale backing back over the current S8 representation.
        harness.Worker.Run(() =>
        {
            var owner = harness.Image(depthId);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            owner.Transition(AccessFlags.TransferWriteBit, null, command);
            var value = new ClearDepthStencilValue(0f, 0x6d);
            var range = new ImageSubresourceRange(ImageAspectFlags.StencilBit, 0, 1, 0, 1);
            _vulkan.Vk.CmdClearDepthStencilImage(command, owner.Backing.Handle, ImageLayout.General, &value, 1, &range);
            harness.Images.MarkGpuWritten(depthId);
        });
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(new byte[] { 0x6d, 0x6d, 0x6d, 0x6d },
            harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.StencilBit)[..4]);
        Assert.Equal(depthBytes, harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.DepthBit));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }
    // A depth buffer bound again with another stencil plane keeps the stencil it held for the former plane as an image of
    // its own: a view of the former plane reads that image, not the depth image whose stencil is now the other plane.
    [Fact]
    public void StencilAssociation_KeepsTheFormerPlaneWhenTheStencilMoves()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        var bAddress = address + 0xe000;
        byte[] a = [0x08, 0x08, 0x02, 0x00];
        byte[] b = [0x01, 0x40, 0x41, 0x7f];
        harness.Write(depthAddress, Bytes(0.75f, 0.75f, 0.75f, 0.75f));
        harness.Write(aAddress, a);
        harness.Write(bAddress, b);
        var depth = AsDepthTarget(LinearRequest(depthAddress, 16, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        depth.Description.Stencil = new GuestSpan(aAddress, 4);
        var depthId = harness.Acquire(ref depth);
        harness.MarkGpuWritten(depthId);

        depth.Description.Stencil = new GuestSpan(bAddress, 4);
        Assert.Equal(depthId, harness.Acquire(ref depth));
        harness.Finish();
        Assert.Equal(b, harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.StencilBit)[..4]);
        Assert.False(harness.ProxyAt(aAddress, 4).IsValid);

        var former = LinearRequest(aAddress, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        var formerId = harness.Acquire(ref former);
        Assert.NotEqual(depthId, formerId);
        Assert.False(harness.Image(formerId).DepthOwner.IsValid);
        Assert.Equal(a, harness.ReadImageBytes(harness.Image(formerId)));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }
}
