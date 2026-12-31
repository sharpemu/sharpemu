// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;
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

    // A title puts other textures into the memory of a depth target it no longer uses. One of stencil-sized texels at the start
    // of the former plane whose view the depth image cannot give is no view of the plane, and gets an image of its own.
    [Theory]
    [InlineData("volume")]
    [InlineData("volume a shader writes")]
    [InlineData("row of texels")]
    [InlineData("cube map")]
    public void StencilPlaneTexture_AViewTheDepthImageCannotGiveGetsAnImageOfItsOwn(string texture)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var stencilAddress = address + 0xd000;
        var layers = texture == "cube map" ? 6u : 1u;
        var depth = AsDepthTarget(LinearRequest(address + 0x8000, layers * 512, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 2, 1), layers, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(stencilAddress, layers * 512);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthId = harness.Acquire(ref depth);
        Assert.Equal(depthId, harness.Image(harness.ProxyAt(stencilAddress, layers * 512)).DepthOwner);

        ImageRequest Texels(GuestImageType type, Extent3D extent, ImageViewType view)
        {
            var request = LinearRequest(stencilAddress, layers * 512, Format.R8Uint, GuestPixelFormat.Bits8UInt, type, extent, layers, 1, 1);
            request.View = request.View with { Type = view };
            return request;
        }

        var request = texture switch
        {
            "row of texels" => Texels(GuestImageType.Color1D, new Extent3D(4, 1, 1), ImageViewType.Type1D),
            "cube map" => Texels(GuestImageType.Color2D, new Extent3D(2, 2, 1), ImageViewType.TypeCubeArray),
            _ => Texels(GuestImageType.Color3D, new Extent3D(2, 2, 2), ImageViewType.Type3D),
        };
        if (texture == "volume a shader writes") request = AsStorage(request);
        var worker = request;
        var found = harness.Find(ref request);
        var resolution = new TextureRequestResolution(request, false, Format.R8Uint, 0x924);
        Assert.Equal(found, ImageRequestBuilders.ValidateTextureOwner(harness.Images, found, resolution));
        Assert.True(harness.Image(found).SupportsViewType(request.View));

        // A recording worker finds the same image.
        Assert.True(harness.Images.TryFindImageForSlice(ref worker, false, out var workerFound));
        Assert.Equal(found, workerFound);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // A recording worker looks a stencil view up while the render thread replaces images. When the depth image goes between
    // the worker's lookup and its look at what was found, its plane's record goes with it: the item goes to the render
    // thread, whose own lookup finds an image that serves the view.
    [Theory]
    [InlineData(false)] // The released record waits for the GPU in its slot, without an owner or a format.
    [InlineData(true)] // The slot was erased.
    public void StencilPlaneTexture_RecordReleasedAfterAWorkersLookupGoesSerial(bool erased)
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
        var texture = LinearRequest(stencilAddress, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        var sliceTexture = texture;
        Assert.True(harness.Images.TryFindImageForSlice(ref sliceTexture, false, out var record));
        var resolution = new TextureRequestResolution(sliceTexture, false, Format.R8Uint, 0x924);
        Assert.Equal(depthId, ImageRequestBuilders.ValidateTextureOwner(harness.Images, record, resolution));

        // The render thread replaces the depth image with a storage image of its memory.
        var storage = AsStorage(LinearRequest(depthAddress, 16, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1));
        Assert.NotEqual(depthId, harness.Find(ref storage, exactFormat: true));
        if (erased) harness.Finish();
        var released = harness.Images.PeekImage(record);
        Assert.Equal(erased, released is null);
        if (released is not null)
        {
            Assert.False(released.Registered);
            Assert.False(released.DepthOwner.IsValid);
            Assert.Equal(Format.Undefined, released.Description.PixelFormat);
        }

        using var fatal = new FatalScope();
        Exception? thrown = null;
        var worker = new Thread(() =>
        {
            SubmissionScheduler.MarkReadOnlyThread(operation => new SerialRequiredException(operation));
            thrown = Record.Exception(() => ImageRequestBuilders.ValidateTextureOwner(harness.Images, record, resolution));
        });
        worker.Start();
        worker.Join();
        Assert.Empty(fatal.Messages);
        Assert.True(Assert.IsType<SerialRequiredException>(thrown).Resumable);

        var found = harness.Find(ref texture);
        Assert.Equal(found, ImageRequestBuilders.ValidateTextureOwner(harness.Images, found, new TextureRequestResolution(texture, false, Format.R8Uint, 0x924)));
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

    [Fact]
    public unsafe void StencilAssociation_SecondDepthKeepsGpuWrittenPlaneAReaderFoundThroughItsRecord()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        var depthBytes = Bytes(0.75f, 0.5f, 0.25f, 1f);
        harness.Write(depthAddress, depthBytes);
        harness.Write(depthAddress + 0x100, depthBytes);
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        var first = AsDepthTarget(LinearRequest(depthAddress, 16, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        first.Description.Stencil = new GuestSpan(aAddress, 4);
        first.View = first.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var firstId = harness.Acquire(ref first);
        Assert.Equal(firstId, harness.Acquire(ref first));
        harness.Worker.Run(() =>
        {
            var owner = harness.Image(firstId);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            owner.Transition(AccessFlags.TransferWriteBit, null, command);
            var value = new ClearDepthStencilValue(0f, 0x6d);
            var range = new ImageSubresourceRange(ImageAspectFlags.StencilBit, 0, 1, 0, 1);
            _vulkan.Vk.CmdClearDepthStencilImage(command, owner.Backing.Handle, ImageLayout.General, &value, 1, &range);
            harness.Images.MarkGpuWritten(firstId);
        });

        // A stencil view of the plane finds the plane's record, which leads to the depth image whose aspect it reads
        // (ImageRequestBuilders.ValidateTextureOwner); no ordinary image with the guest's older bytes is made.
        var reader = LinearRequest(aAddress, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        var readerId = harness.Find(ref reader);
        Assert.Equal(harness.ProxyAt(aAddress, 4), readerId);
        Assert.Equal(firstId, harness.Image(readerId).DepthOwner);

        // Another depth surface names the same plane and must see those bytes.
        var second = AsDepthTarget(LinearRequest(depthAddress + 0x100, 16, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        second.Description.Stencil = new GuestSpan(aAddress, 4);
        second.View = second.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var secondId = harness.Acquire(ref second);
        Assert.NotEqual(firstId, secondId);
        Assert.Equal(new byte[] { 0x6d, 0x6d, 0x6d, 0x6d },
            harness.ReadImageBytes(harness.Image(secondId), ImageAspectFlags.StencilBit)[..4]);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    private unsafe void ClearStencilPlane(CacheHarness harness, ResourceSlotIdentifier depthId, byte value)
    {
        harness.Worker.Run(() =>
        {
            var owner = harness.Image(depthId);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            owner.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearDepthStencilValue(0f, value);
            var range = new ImageSubresourceRange(ImageAspectFlags.StencilBit, 0, 1, 0, 1);
            _vulkan!.Vk.CmdClearDepthStencilImage(command, owner.Backing.Handle, ImageLayout.General, &clear, 1, &range);
            harness.Images.MarkGpuWritten(depthId);
        });
    }

    private static byte[] Filled(byte value) => [value, value, value, value];

    [Fact]
    public void StencilAssociation_DepthKeepsEachPlaneAcrossPlaneSwitches()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        var bAddress = address + 0xe000;
        harness.Write(depthAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        harness.Write(bAddress, [0x05, 0x06, 0x07, 0x08]);
        var depth = AsDepthTarget(LinearRequest(depthAddress, 16, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        byte[] Aspect(ResourceSlotIdentifier id) => harness.ReadImageBytes(harness.Image(id), ImageAspectFlags.StencilBit)[..4];

        depth.Description.Stencil = new GuestSpan(aAddress, 4);
        var depthId = harness.Acquire(ref depth);
        ClearStencilPlane(harness, depthId, 0x11);

        // Plane B takes the aspect: plane A's values must survive in guest memory.
        depth.Description.Stencil = new GuestSpan(bAddress, 4);
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(new byte[] { 0x05, 0x06, 0x07, 0x08 }, Aspect(depthId));
        ClearStencilPlane(harness, depthId, 0x22);
        Assert.Equal(Filled(0x22), Aspect(depthId));

        // A reader of plane A sees its values, not the aspect's current plane.
        var reader = LinearRequest(aAddress, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        var readerId = harness.Acquire(ref reader);
        Assert.False(harness.Image(readerId).DepthOwner.IsValid);
        Assert.Equal(Filled(0x11), harness.ReadImageBytes(harness.Image(readerId)));

        // Back to plane A: the aspect holds A's values again.
        depth.Description.Stencil = new GuestSpan(aAddress, 4);
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(Filled(0x11), Aspect(depthId));

        // Plane B kept what the GPU wrote to it.
        var bReader = LinearRequest(bAddress, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        var bReaderId = harness.Acquire(ref bReader);
        Assert.Equal(Filled(0x22), harness.ReadImageBytes(harness.Image(bReaderId)));
        depth.Description.Stencil = new GuestSpan(bAddress, 4);
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(Filled(0x22), Aspect(depthId));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public unsafe void StencilAssociation_WriteBackWithGpuWrittenImageOverPlane()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        var bAddress = address + 0xe000;
        harness.Write(depthAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        harness.Write(bAddress, [0x05, 0x06, 0x07, 0x08]);

        // An ordinary image that starts at plane A and runs past its end, written by the GPU before the depth
        // writes: obtaining the plane's buffer copies it, which enters the image cache (and its lock) again.
        var partial = LinearRequest(aAddress, 8, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(8, 1, 1), 1, 1, 1);
        var partialId = harness.Acquire(ref partial);
        harness.Worker.Run(() =>
        {
            var source = harness.Image(partialId);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            source.Transition(AccessFlags.TransferWriteBit, null, command);
            var value = new ClearColorValue { Uint32_0 = 0x77 };
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            _vulkan.Vk.CmdClearColorImage(command, source.Backing.Handle, ImageLayout.General, &value, 1, &range);
            harness.Images.MarkGpuWritten(partialId);
        });
        Assert.True(harness.Image(partialId).IsGpuModified);

        var depth = AsDepthTarget(LinearRequest(depthAddress, 16, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        depth.Description.Stencil = new GuestSpan(aAddress, 4);
        var depthId = harness.Acquire(ref depth);
        ClearStencilPlane(harness, depthId, 0x11);

        // Obtaining a buffer enters the image cache (copying images over its range): that takes the cache lock,
        // so the write-back must obtain its buffer before taking that lock.
        harness.Cache.CompleteGuestPublications = (publishAddress, publishSize, access) =>
        {
            if (access == GuestBufferCache.PublicationAccess.Write) harness.Images.QueryRegion(publishAddress, publishSize);
        };

        // Leaving plane A writes it back while the image over it is still GPU-owned.
        depth.Description.Stencil = new GuestSpan(bAddress, 4);
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.False(harness.Image(depthId).IsCpuDirty);
        depth.Description.Stencil = new GuestSpan(aAddress, 4);
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(Filled(0x11), harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.StencilBit)[..4]);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void StencilAssociation_DepthsAlternatingOnOnePlaneKeepItsValue()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        var depthBytes = Bytes(0.75f, 0.5f, 0.25f, 1f);
        harness.Write(depthAddress, depthBytes);
        harness.Write(depthAddress + 0x100, depthBytes);
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        ImageRequest Depth(ulong depthSurface)
        {
            var request = AsDepthTarget(LinearRequest(depthSurface, 16, Format.D32SfloatS8Uint,
                GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
            request.Description.Stencil = new GuestSpan(aAddress, 4);
            request.View = request.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
            return request;
        }

        var first = Depth(depthAddress);
        var second = Depth(depthAddress + 0x100);
        byte[] Aspect(ResourceSlotIdentifier id) => harness.ReadImageBytes(harness.Image(id), ImageAspectFlags.StencilBit)[..4];
        var firstId = harness.Acquire(ref first);
        ClearStencilPlane(harness, firstId, 0x33);

        var secondId = harness.Acquire(ref second);
        Assert.NotEqual(firstId, secondId);
        Assert.Equal(Filled(0x33), Aspect(secondId));
        ClearStencilPlane(harness, secondId, 0x44);

        Assert.Equal(firstId, harness.Acquire(ref first));
        Assert.Equal(Filled(0x44), Aspect(firstId));
        Assert.Equal(secondId, harness.Acquire(ref second));
        Assert.Equal(Filled(0x44), Aspect(secondId));
        Assert.Equal(firstId, harness.Acquire(ref first));
        Assert.Equal(Filled(0x44), Aspect(firstId));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    private static ImageRequest PlaneDepth(ulong depthAddress, ulong plane, Extent3D? extent = null, uint samples = 1)
    {
        var size = extent ?? new Extent3D(4, 1, 1);
        var depth = AsDepthTarget(LinearRequest(depthAddress, size.Width * size.Height * 4, Format.D32SfloatS8Uint,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, size, 1, 4, samples), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(plane, size.Width * size.Height);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        return depth;
    }

    // What a reader of the plane sees: an ordinary image, not the aspect of a depth.
    private static byte[] ReadPlane(CacheHarness harness, ulong plane, uint width = 4)
    {
        var reader = LinearRequest(plane, width, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(width, 1, 1), 1, 1, 1);
        var readerId = harness.Acquire(ref reader);
        Assert.False(harness.Image(readerId).DepthOwner.IsValid);
        return harness.ReadImageBytes(harness.Image(readerId));
    }

    private static byte[] Aspect(CacheHarness harness, ResourceSlotIdentifier depthId) =>
        harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.StencilBit)[..4];

    [Fact]
    public void StencilRelease_DepthReplacedByAnOverlapKeepsItsGpuWrittenPlane()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        harness.Write(depthAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        // The reader comes first so the plane's proxy gets a native R8 backing.
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, ReadPlane(harness, aAddress));
        var depth = PlaneDepth(depthAddress, aAddress);
        var depthId = harness.Acquire(ref depth);
        ClearStencilPlane(harness, depthId, 0x66);
        Assert.True(harness.Image(harness.ProxyAt(aAddress, 4)).Backing.Exists);

        // A storage image over the depth's memory replaces the depth. Copying the
        // depth drops its stencil aspect, so the released depth must hand the
        // GPU-written plane to its proxy; guest memory still holds the old bytes.
        var storage = AsStorage(LinearRequest(depthAddress, 16, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1));
        harness.Acquire(ref storage);
        Assert.False(harness.Images.Contains(depthId));
        Assert.Equal(Filled(0x66), ReadPlane(harness, aAddress));

        var next = PlaneDepth(depthAddress, aAddress);
        var nextId = harness.Acquire(ref next);
        Assert.Equal(Filled(0x66), Aspect(harness, nextId));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // A depth without stencil over the same memory splits the depth. A proxy with its own R8 image keeps the plane on
    // the release of the depth, and only there: no second image of the plane is made. Without one, or when the HTile holds
    // stencil (which the release does not copy), the split keeps it.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void StencilRelease_DepthSplitKeepsItsGpuWrittenPlaneOnce(bool nativeProxy, bool compressed)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        harness.Write(depthAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        if (nativeProxy)
        {
            // The reader comes first so the plane's proxy gets a native R8 backing.
            Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, ReadPlane(harness, aAddress));
        }

        var depth = PlaneDepth(depthAddress, aAddress);
        if (compressed)
        {
            depth.Description.Metadata.Range = new GuestSpan(address + 0x10000, 0x1000);
            depth.Description.Metadata.Kind = MetadataKind.Htile;
            depth.Description.Metadata.StencilCompressed = true;
        }

        var depthId = harness.Acquire(ref depth);
        ClearStencilPlane(harness, depthId, 0x66);
        var proxyId = harness.ProxyAt(aAddress, 4);
        Assert.Equal(nativeProxy, harness.Image(proxyId).Backing.Exists);

        var plain = AsDepthTarget(LinearRequest(depthAddress, 16, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32Sfloat);
        harness.Acquire(ref plain, exactFormat: true);
        Assert.False(harness.Images.Contains(depthId));
        if (nativeProxy && !compressed)
        {
            var reader = LinearRequest(aAddress, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
                GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
            Assert.Equal(proxyId, harness.Find(ref reader));
        }

        Assert.Equal(Filled(0x66), ReadPlane(harness, aAddress));
        var next = PlaneDepth(depthAddress, aAddress);
        var nextId = harness.Acquire(ref next);
        Assert.Equal(Filled(0x66), Aspect(harness, nextId));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void StencilRelease_SavesAspectWritesMadeAfterAnEarlierPublish()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        var bAddress = address + 0xe000;
        harness.Write(depthAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        harness.Write(bAddress, [0x05, 0x06, 0x07, 0x08]);
        var depth = PlaneDepth(depthAddress, aAddress);
        var depthId = harness.Acquire(ref depth);
        ClearStencilPlane(harness, depthId, 0x11);

        // A readback of the plane publishes it and records the aspect it published.
        harness.Worker.Run(() => harness.Images.PublishImagesUnderRawWrite(aAddress, 4));
        harness.Finish();
        var proxy = harness.Image(harness.ProxyAt(aAddress, 4));
        Assert.False(proxy.IsGpuModified);
        Assert.Equal(harness.Image(depthId).GpuWriteSequence, proxy.StencilPublishedSequence);

        // A write that is not an acquisition (a copy into the depth, a resolve) changes the aspect again.
        ClearStencilPlane(harness, depthId, 0x55);
        Assert.True(proxy.StencilPublishedSequence < harness.Image(depthId).GpuWriteSequence);

        depth.Description.Stencil = new GuestSpan(bAddress, 4);
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.False(harness.ProxyAt(aAddress, 4).IsValid);
        Assert.Equal(Filled(0x55), ReadPlane(harness, aAddress));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // A shader writes a buffer over the plane and more, as when the guest gives the memory of a finished depth to a table. The table is
    // newer than the stencil: neither the release of the plane nor a later publication under a window may put the stencil over it.
    [Theory]
    [InlineData(true, false)] // The depth names another plane.
    [InlineData(false, false)] // Another raw write takes a part of the plane.
    [InlineData(true, true)] // The same behind a compute fill or copy known to write every byte.
    [InlineData(false, true)]
    public void StencilRelease_KeepsARawWriteOverTheWholePlane(bool release, bool wholeWrite)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        const uint size = 0x1000;
        const ulong tableSize = 0x4000;
        var table = address + 0x8000;
        var plane = table + 0x1000;
        var depth = PlaneDepth(address + 0x20000, plane, new Extent3D(64, 64, 1));
        var depthId = harness.Acquire(ref depth);
        ClearStencilPlane(harness, depthId, 0x80);
        Assert.True(harness.Image(harness.ProxyAt(plane, size)).IsGpuModified);

        harness.Worker.Run(() =>
        {
            if (wholeWrite) harness.Images.TakeImagesInsideWholeWrite(table, tableSize);
            harness.Images.PublishImagesUnderRawWrite(table, tableSize);
            var (bound, offset) = harness.Cache.ObtainBuffer(table, tableSize, isWritten: true);
            harness.Images.InvalidateMemoryCopiesFromGpu(table, tableSize);
            bound.Fill(offset, tableSize, 3);
        });

        if (release)
        {
            depth.Description.Stencil = new GuestSpan(address + 0x30000, size);
            Assert.Equal(depthId, harness.Acquire(ref depth));
        }
        else
        {
            harness.Worker.Run(() =>
            {
                harness.Images.PublishImagesUnderRawWrite(plane + 0x800, 0x100);
                var (bound, offset) = harness.Cache.ObtainBuffer(plane + 0x800, 0x100, isWritten: true);
                harness.Images.InvalidateMemoryCopiesFromGpu(plane + 0x800, 0x100);
                bound.Fill(offset, 0x100, 4);
            });
        }

        Assert.True(harness.Cache.DownloadToCpu(table, tableSize));
        Assert.Equal(3u, harness.ReadUInt32(plane - 4));
        Assert.Equal(3u, harness.ReadUInt32(plane));
        Assert.Equal(release ? 3u : 4u, harness.ReadUInt32(plane + 0x800));
        Assert.Equal(3u, harness.ReadUInt32(plane + size - 4));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void StencilRelease_DoesNotDownloadAnAspectThatWasPublished()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        var bAddress = address + 0xe000;
        harness.Write(depthAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        harness.Write(bAddress, [0x05, 0x06, 0x07, 0x08]);
        var depth = PlaneDepth(depthAddress, aAddress);
        var depthId = harness.Acquire(ref depth);
        ClearStencilPlane(harness, depthId, 0x11);
        harness.Worker.Run(() => harness.Images.PublishImagesUnderRawWrite(aAddress, 4));
        harness.Finish();
        var proxy = harness.Image(harness.ProxyAt(aAddress, 4));

        // The proxy's contents are published and the depth wrote nothing since.
        Assert.False(proxy.IsGpuModified);
        depth.Description.Stencil = new GuestSpan(bAddress, 4);
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(Filled(0x11), ReadPlane(harness, aAddress));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void StencilRelease_SavesStencilFillOfThePlane()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x100000, ReadWrite);
        var depthAddress = address + 0x40000;
        var aAddress = address + 0x80000;
        var bAddress = address + 0x90000;
        const ulong planeSize = 0x10000;
        var extent = new Extent3D(256, 256, 1);
        var depth = PlaneDepth(depthAddress, aAddress, extent);
        var depthId = harness.Acquire(ref depth);

        // A memory fill over exactly the plane clears the aspect of its depth.
        harness.Worker.Run(() => Assert.True(harness.Images.TryClearImageFromBuffer(aAddress, planeSize, 0x5a5a5a5au)));
        depth.Description.Stencil = new GuestSpan(bAddress, planeSize);
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.False(harness.ProxyAt(aAddress, planeSize).IsValid);
        Assert.Equal(Filled(0x5a), ReadPlane(harness, aAddress, 256)[..4]);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StencilRelease_DetachesAnAspectThatCannotBeReadBack(bool compressed)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        var bAddress = address + 0xe000;
        harness.Write(depthAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        harness.Write(bAddress, [0x05, 0x06, 0x07, 0x08]);
        var depth = PlaneDepth(depthAddress, aAddress, samples: compressed ? 1u : 2u);
        if (compressed)
        {
            depth.Description.Metadata.Range = new GuestSpan(address + 0x10000, 0x1000);
            depth.Description.Metadata.Kind = MetadataKind.Htile;
            depth.Description.Metadata.StencilCompressed = true;
        }

        var depthId = harness.Acquire(ref depth);
        ClearStencilPlane(harness, depthId, 0x11);
        Assert.True(harness.ProxyAt(aAddress, 4).IsValid);

        depth.Description.Stencil = new GuestSpan(bAddress, 4);
        Assert.Equal(depthId, harness.Acquire(ref depth));

        // The aspect holds plane B now: plane A is not redirected to it, and reads what guest memory holds.
        Assert.False(harness.ProxyAt(aAddress, 4).IsValid);
        Assert.Equal(depthId, harness.Image(harness.ProxyAt(bAddress, 4)).DepthOwner);
        Assert.False(harness.Images.TryFindStencilOwner(new GuestSpan(aAddress, 4), out _));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, ReadPlane(harness, aAddress));
        harness.Shutdown();
    }

    [Fact]
    public void StencilRelease_DepthsOfDifferentExtentsKeepTheirOwnPlaneProxies()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var firstAddress = address + 0xa000;
        var secondAddress = address + 0xb000;
        var aAddress = address + 0xd000;
        var bAddress = address + 0xe000;
        harness.Write(firstAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(secondAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        harness.Write(bAddress, [0x05, 0x06, 0x07, 0x08]);
        var first = PlaneDepth(firstAddress, aAddress);
        var second = PlaneDepth(secondAddress, aAddress, new Extent3D(2, 2, 1));
        var firstId = harness.Acquire(ref first);
        ClearStencilPlane(harness, firstId, 0x11);
        var secondId = harness.Acquire(ref second);
        Assert.NotEqual(firstId, secondId);
        Assert.Equal(2, harness.ImagesInRange(aAddress, 4).Count(id => harness.Image(id).DepthOwner.IsValid));

        // The first depth leaves the plane: only its own proxy is released, with its bytes saved.
        first.Description.Stencil = new GuestSpan(bAddress, 4);
        Assert.Equal(firstId, harness.Acquire(ref first));
        var remaining = harness.ImagesInRange(aAddress, 4).Select(id => harness.Image(id).DepthOwner).Where(owner => owner.IsValid).ToList();
        Assert.Equal([secondId], remaining);
        first.Description.Stencil = new GuestSpan(aAddress, 4);
        Assert.Equal(firstId, harness.Acquire(ref first));
        Assert.Equal(Filled(0x11), Aspect(harness, firstId));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StencilRelease_EvictingADepthKeepsItsGpuWrittenPlane(bool collect)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        harness.Write(depthAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        var depth = PlaneDepth(depthAddress, aAddress);
        var depthId = harness.Acquire(ref depth);
        ClearStencilPlane(harness, depthId, 0x66);

        harness.Worker.Run(() =>
        {
            if (collect)
            {
                harness.Images.SetCollectionThresholds(0, 0, ulong.MaxValue, 81);
                harness.Images.ResetRecency(new[] { depthId }, 81);
                harness.Images.RunGarbageCollector();
            }
            else
            {
                harness.Image(depthId).ClearGpuModified();
                harness.Images.DeleteImageForTest(depthId);
            }
        });
        Assert.False(harness.Images.Contains(depthId));
        Assert.False(harness.ProxyAt(aAddress, 4).IsValid);
        Assert.Equal(Filled(0x66), ReadPlane(harness, aAddress));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // A title that changes its render size keeps the depth buffers of both sizes over one stencil plane: a view that fits
    // both planes reads the one written last.
    [Fact]
    public void AStencilViewOfDepthsOfTwoSizes_ReadsTheOneWrittenLast()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var plane = address + 0xd000;
        var large = PlaneDepth(address + 0xa000, plane, new Extent3D(8, 1, 1));
        var small = PlaneDepth(address + 0xb000, plane);
        ImageRequest View() => LinearRequest(plane, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        ResourceSlotIdentifier Owner()
        {
            var serial = View();
            var found = harness.Images.FindImage(ref serial, false);
            var slice = View();
            Assert.True(harness.Images.TryFindImageForSlice(ref slice, false, out var foundForSlice));
            Assert.Equal(found, foundForSlice);
            return harness.Image(found).DepthOwner;
        }

        var largeId = harness.Acquire(ref large);
        ClearStencilPlane(harness, largeId, 0x11);
        Assert.Equal(largeId, Owner());

        var smallId = harness.Acquire(ref small);
        Assert.NotEqual(largeId, smallId);
        ClearStencilPlane(harness, smallId, 0x22);
        Assert.Equal(smallId, Owner());

        // The larger depth is drawn again: a binding that remembers the smaller one's record looks it up anew.
        var generation = harness.Images.LookupGeneration;
        Assert.Equal(largeId, harness.Acquire(ref large));
        ClearStencilPlane(harness, largeId, 0x33);
        Assert.NotEqual(generation, harness.Images.LookupGeneration);
        Assert.Equal(largeId, Owner());
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // A depth that is drawn again behind the other one and only tests stencil, with or without a write of its depth: the plane is
    // still the one the other depth wrote.
    [Theory]
    [InlineData(ImageAspectFlags.None, false)]
    [InlineData(ImageAspectFlags.DepthBit, false)]
    [InlineData(ImageAspectFlags.None, true)]
    [InlineData(ImageAspectFlags.DepthBit, true)]
    public void AStencilViewAfterATestOfAnotherDepth_ReadsThePlaneWrittenLast(ImageAspectFlags writes, bool slice)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var plane = address + 0xd000;
        var large = PlaneDepth(address + 0xa000, plane, new Extent3D(8, 1, 1));
        var small = PlaneDepth(address + 0xb000, plane);
        var largeId = harness.Acquire(ref large);
        ClearStencilPlane(harness, largeId, 0x11);
        var smallId = harness.Acquire(ref small);
        ClearStencilPlane(harness, smallId, 0x22);

        Bind(new DepthTargetUse(writes, true));
        Assert.Equal((smallId, smallId), Owners());
        Assert.Equal(Filled(0x22), Aspect(harness, smallId));
        Assert.Equal(Filled(0x11), Aspect(harness, largeId));

        // A write of stencil makes it the newer plane.
        Bind(new DepthTargetUse(writes | ImageAspectFlags.StencilBit, true));
        Assert.Equal((largeId, largeId), Owners());

        // Bytes that a buffer has written over both planes: the depth that tests against them has read them, the other one has not.
        ClearStencilPlane(harness, smallId, 0x44);
        Assert.Equal((smallId, smallId), Owners());
        harness.Worker.Run(() => harness.Cache.FillBuffer(plane, 8, 0x33333333, false));
        Bind(new DepthTargetUse(writes, true));
        Assert.Equal((largeId, largeId), Owners());
        Assert.Equal(Filled(0x33), Aspect(harness, largeId));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();

        void Bind(DepthTargetUse use)
        {
            if (slice) harness.Worker.Run(() => harness.Images.ApplySliceUse(largeId, large, use));
            else Assert.Equal(largeId, harness.AcquireDepth(ref large, use));
        }

        (ResourceSlotIdentifier View, ResourceSlotIdentifier Plane) Owners()
        {
            var view = LinearRequest(plane, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
            var found = harness.Images.FindImage(ref view, false);
            Assert.True(harness.Images.TryFindStencilOwner(new GuestSpan(plane, 4), out var owner));
            return (harness.Image(found).DepthOwner, owner);
        }
    }

    // The older of two depths over one plane is replaced. The image that keeps its stencil is as old as that stencil was.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void AStencilViewAfterTheOlderDepthIsReplaced_ReadsThePlaneWrittenLast(bool split, bool nativeProxy)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var smallAddress = address + 0xb000;
        var plane = address + 0xd000;
        var large = PlaneDepth(address + 0xa000, plane, new Extent3D(8, 1, 1));
        var small = PlaneDepth(smallAddress, plane);
        if (nativeProxy) _ = ReadPlane(harness, plane);
        var smallId = harness.Acquire(ref small);
        ClearStencilPlane(harness, smallId, 0x11);
        var largeId = harness.Acquire(ref large);
        ClearStencilPlane(harness, largeId, 0x22);

        if (split)
        {
            var plain = AsDepthTarget(LinearRequest(smallAddress, 16, Format.D32Sfloat,
                GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32Sfloat);
            harness.Acquire(ref plain, exactFormat: true);
        }
        else
        {
            var storage = AsStorage(LinearRequest(smallAddress, 16, Format.R32Uint, GuestPixelFormat.Bits32UInt,
                GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1));
            harness.Acquire(ref storage);
        }

        Assert.False(harness.Images.Contains(smallId));
        ImageRequest View() => LinearRequest(plane, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        var serial = View();
        var found = harness.Images.FindImage(ref serial, false);
        Assert.Equal(largeId, harness.Image(found).DepthOwner);
        var slice = View();
        Assert.True(harness.Images.TryFindImageForSlice(ref slice, false, out var foundForSlice));
        Assert.Equal(found, foundForSlice);
        Assert.Equal(Filled(0x22), Aspect(harness, largeId));

        // Guest memory gets the newer plane as well.
        harness.Worker.Run(() => harness.Images.PublishImagesUnderFormattedWrite(plane, 8));
        harness.Finish();
        Assert.True(harness.ReadFault(plane));
        Assert.Equal(Filled(0x22), harness.Read(plane, 4));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // The depth written last is replaced (its memory becomes a depth without stencil or a colour image) while a depth of
    // another size, drawn before it, still has a record of the plane: the replaced depth's plane is the newer one.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void AStencilViewAfterTheDepthWrittenLastIsReplaced_ReadsThatDepthsPlane(bool split, bool nativeProxy)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var smallAddress = address + 0xb000;
        var plane = address + 0xd000;
        var large = PlaneDepth(address + 0xa000, plane, new Extent3D(8, 1, 1));
        var small = PlaneDepth(smallAddress, plane);
        // A reader of the plane that comes first gives its record an R8 image of its own.
        if (nativeProxy) _ = ReadPlane(harness, plane);
        var largeId = harness.Acquire(ref large);
        ClearStencilPlane(harness, largeId, 0x11);
        var smallId = harness.Acquire(ref small);
        ClearStencilPlane(harness, smallId, 0x22);

        if (split)
        {
            var plain = AsDepthTarget(LinearRequest(smallAddress, 16, Format.D32Sfloat,
                GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32Sfloat);
            harness.Acquire(ref plain, exactFormat: true);
        }
        else
        {
            var storage = AsStorage(LinearRequest(smallAddress, 16, Format.R32Uint, GuestPixelFormat.Bits32UInt,
                GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1));
            harness.Acquire(ref storage);
        }

        Assert.False(harness.Images.Contains(smallId));
        ImageRequest View() => LinearRequest(plane, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        var serial = View();
        var found = harness.Images.FindImage(ref serial, false);
        Assert.False(harness.Image(found).DepthOwner.IsValid);
        var slice = View();
        Assert.True(harness.Images.TryFindImageForSlice(ref slice, false, out var foundForSlice));
        Assert.Equal(found, foundForSlice);
        Assert.Equal(Filled(0x22), ReadPlane(harness, plane));

        // The larger depth is drawn again: a binding that remembers the image with the replaced depth's plane looks it up anew.
        var generation = harness.Images.LookupGeneration;
        Assert.Equal(largeId, harness.Acquire(ref large));
        ClearStencilPlane(harness, largeId, 0x33);
        Assert.False(harness.Images.TryTouchRemembered(found, ref generation, plane, plane + 4));
        serial = View();
        Assert.Equal(largeId, harness.Image(harness.Images.FindImage(ref serial, false)).DepthOwner);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // Two images lie over the plane, and a depth takes one of them as its record. A binding that remembers the other one looks the
    // plane up anew.
    [Fact]
    public void ARememberedImageOfAPlane_IsLookedUpAnewWhenADepthTakesThePlaneThroughAnother()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var plane = address + 0xd000;
        var view = LinearRequest(plane, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1);
        var first = harness.Acquire(ref view);
        var second = harness.Worker.Run(() => harness.Images.InsertImageForTest(view.Description));
        var (firstGeneration, secondGeneration) = (harness.Images.LookupGeneration, harness.Images.LookupGeneration);

        var depth = PlaneDepth(address + 0xb000, plane);
        var depthId = harness.Acquire(ref depth);
        Assert.False(harness.Images.TryTouchRemembered(first, ref firstGeneration, plane, plane + 4));
        Assert.False(harness.Images.TryTouchRemembered(second, ref secondGeneration, plane, plane + 4));
        Assert.Equal(depthId, harness.Image(harness.Find(ref view)).DepthOwner);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void StencilRelease_FindStencilOwnerFollowsTheProxy()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var firstAddress = address + 0xa000;
        var secondAddress = address + 0xb000;
        var aAddress = address + 0xd000;
        var bAddress = address + 0xe000;
        harness.Write(firstAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(secondAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        harness.Write(bAddress, [0x05, 0x06, 0x07, 0x08]);
        var first = PlaneDepth(firstAddress, aAddress);
        var second = PlaneDepth(secondAddress, aAddress);
        var firstId = harness.Acquire(ref first);
        Assert.True(harness.Images.TryFindStencilOwner(new GuestSpan(aAddress, 4), out var owner));
        Assert.Equal(firstId, owner);

        // The second depth takes the plane: its aspect holds it, the first depth's no longer does.
        var secondId = harness.Acquire(ref second);
        Assert.True(harness.Images.TryFindStencilOwner(new GuestSpan(aAddress, 4), out owner));
        Assert.Equal(secondId, owner);

        // It names another plane afterwards: nobody holds plane A, though both descriptions still name it.
        second.Description.Stencil = new GuestSpan(bAddress, 4);
        Assert.Equal(secondId, harness.Acquire(ref second));
        Assert.False(harness.Images.TryFindStencilOwner(new GuestSpan(aAddress, 4), out _));
        Assert.True(harness.Images.TryFindStencilOwner(new GuestSpan(bAddress, 4), out owner));
        Assert.Equal(secondId, owner);
        harness.Shutdown();
    }

    [Fact]
    public void StencilRelease_UnmappedDepthDetachesItsPlaneWithoutSavingIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var aAddress = address + 0xd000;
        harness.Write(depthAddress, Bytes(0.75f, 0.5f, 0.25f, 1f));
        harness.Write(aAddress, [0x01, 0x02, 0x03, 0x04]);
        var depth = PlaneDepth(depthAddress, aAddress);
        var depthId = harness.Acquire(ref depth);
        ClearStencilPlane(harness, depthId, 0x11);

        // The unmap deletes the depth under the lock, where no buffer can be obtained: its plane keeps what
        // guest memory holds, and nothing is left pointing at the deleted aspect.
        harness.Worker.Run(() => ((IGuestImageStore)harness.Images).Unregister(depthAddress, 16));
        Assert.False(harness.Images.Contains(depthId));
        Assert.False(harness.ProxyAt(aAddress, 4).IsValid);
        Assert.False(harness.Images.TryFindStencilOwner(new GuestSpan(aAddress, 4), out _));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, ReadPlane(harness, aAddress));
        harness.Shutdown();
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
