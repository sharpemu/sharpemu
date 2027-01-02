// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Memory.GuestMemory;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// Depth and stencil overlaps, buffer synchronization from images, and layered conversions.
public sealed unsafe partial class GuestImageCacheTests
{
    [Theory]
    [InlineData(8ul, 4u, 1u)]
    [InlineData(4ul, 2u, 2u)]
    public void StencilAssociation_SeparatesChangedRangeOrExtent(ulong stencilSize, uint width, uint height)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var stencilAddress = address + 0x10000;
        var original = AsDepthTarget(LinearRequest(address, 16, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        original.Description.Stencil = new GuestSpan(stencilAddress, 4);
        original.View = original.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var originalIdentifier = harness.Acquire(ref original);
        harness.MarkGpuWritten(originalIdentifier);
        var originalAssociation = harness.ProxyAt(stencilAddress, 4);
        var originalRecord = harness.Image(originalAssociation);
        Assert.True(originalRecord.IsWatched);

        var replacement = AsDepthTarget(LinearRequest(address + 0x4000, 16, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(width, height, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        replacement.Description.Stencil = new GuestSpan(stencilAddress, stencilSize);
        replacement.View = replacement.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var replacementIdentifier = harness.Find(ref replacement);
        harness.Worker.Run(() => harness.Images.AssociateStencilForTest(replacementIdentifier, replacement.Description.Stencil));
        var associations = harness.Images.FindImagesInRangeForTest(stencilAddress, stencilSize, false);
        var replacementAssociation = Assert.Single(associations, identifier =>
            harness.Image(identifier).DepthOwner == replacementIdentifier);

        Assert.NotEqual(originalAssociation, replacementAssociation);
        Assert.Equal(originalIdentifier, originalRecord.DepthOwner);
        Assert.Equal(original.Description.Stencil, originalRecord.Description.Data);
        Assert.True(originalRecord.IsWatched);
        Assert.Equal(replacement.Description.Stencil, harness.Image(replacementAssociation).Description.Data);
        Assert.Equal(replacement.Description.Extent, harness.Image(replacementAssociation).Description.Extent);
    }

    // A depth with a stencil proxy of its own can become another depth's proxy. Its list of proxies goes with it all the
    // same: an entry that stayed would never be read again, as a later image in the slot has another identifier.
    [Fact]
    public void DeletingADepthThatBecameAProxyDropsItsProxyList()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        ImageRequest Depth(ulong data, ulong stencil)
        {
            var request = AsDepthTarget(LinearRequest(data, 4, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
                GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
            request.Description.Stencil = new GuestSpan(stencil, 4);
            request.View = request.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
            return request;
        }

        var first = Depth(address, address + 0x10000);
        var second = Depth(address + 0x20000, address + 0x30000);
        var firstIdentifier = harness.Find(ref first);
        var secondIdentifier = harness.Find(ref second);
        harness.Worker.Run(() => harness.Images.AssociateStencilForTest(firstIdentifier, first.Description.Stencil));
        var lists = (System.Collections.IDictionary)typeof(GuestImageCache)
            .GetField("_stencilProxiesByDepth", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(harness.Images)!;
        Assert.True(lists.Contains(firstIdentifier));

        harness.Worker.Run(() =>
        {
            var depth = harness.Image(firstIdentifier);
            depth.AssociateDepth(secondIdentifier);
            depth.ClearGpuModified();
            harness.Images.DeleteImageForTest(firstIdentifier);
        });

        Assert.False(lists.Contains(firstIdentifier));
        harness.Shutdown();
    }

    // A deleted depth finds its stencil proxies without looking at every image the cache holds (Ghost of Yotei's village
    // holds thousands and deletes images every frame); the proxy goes with the depth.
    [Fact]
    public void DeletingADepthLooksOnlyAtItsOwnStencilProxies()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var stencilAddress = address + 0x10000;
        for (var i = 0; i < 32; i++)
        {
            var other = LinearRequest(address + 0x20000 + (ulong)i * 0x100, 4, Format.R32Uint, GuestPixelFormat.Bits32UInt,
                GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
            harness.Acquire(ref other);
        }

        var depth = AsDepthTarget(LinearRequest(address, 4, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(stencilAddress, 4);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthIdentifier = harness.Find(ref depth);
        harness.Worker.Run(() => harness.Images.AssociateStencilForTest(depthIdentifier, depth.Description.Stencil));
        var proxy = harness.Image(harness.ProxyAt(stencilAddress, 4));
        Assert.Equal(depthIdentifier, proxy.DepthOwner);

        var visits = 0;
        harness.Images.StencilProxyVisitForTest = () => visits++;
        harness.Worker.Run(() =>
        {
            harness.Image(depthIdentifier).ClearGpuModified();
            harness.Images.DeleteImageForTest(depthIdentifier);
        });

        Assert.False(proxy.DepthOwner.IsValid);
        Assert.False(proxy.Registered);
        // One look at the one proxy when the planes' buffers are prepared, one when the depth is deleted.
        Assert.InRange(visits, 1, 2);
        harness.Shutdown();
    }

    [Fact]
    public void ADepthTargetOverTheStencilPlaneOfAnother_StaysUsable()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x30000, ReadWrite);
        var sharedAddress = address + 0x20000;
        var depthOnly = AsDepthTarget(LinearRequest(sharedAddress, 0x10000, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1), Format.D32Sfloat);
        var depthOnlyId = harness.Acquire(ref depthOnly);

        var combined = AsDepthTarget(LinearRequest(address, 0x10000, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        combined.Description.Stencil = new GuestSpan(sharedAddress, 0x10000);
        combined.View = combined.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var combinedId = harness.Acquire(ref combined);
        harness.MarkGpuWritten(combinedId);

        Assert.Equal(depthOnlyId, harness.Acquire(ref depthOnly));
        Assert.False(harness.Image(depthOnlyId).DepthOwner.IsValid);
        Assert.Equal(combinedId, harness.Acquire(ref combined));
    }

    [Fact]
    public void AColorTextureOverTheStencilPlaneOfADepthTarget_StaysUsable()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x30000, ReadWrite);
        var sharedAddress = address + 0x20000;
        var texture = LinearRequest(sharedAddress, 0x10000, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1);
        var textureId = harness.Acquire(ref texture);

        var combined = AsDepthTarget(LinearRequest(address, 0x10000, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        combined.Description.Stencil = new GuestSpan(sharedAddress, 0x10000);
        combined.View = combined.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var combinedId = harness.Acquire(ref combined);
        harness.MarkGpuWritten(combinedId);

        Assert.Equal(textureId, harness.Acquire(ref texture));
        Assert.Equal(combinedId, harness.Acquire(ref combined));
    }

    [Fact]
    public void AnEightBitColorTargetOverTheStencilPlane_TakesItsBytesBack()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var stencilAddress = address + 0x10000;
        byte[] stencil = [0x6d, 0x6d, 0x6d, 0x6d];
        var color = AsColorTarget(LinearRequest(stencilAddress, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 1, 1));
        var colorId = harness.Acquire(ref color);

        var depth = AsDepthTarget(LinearRequest(address, 16, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(stencilAddress, 4);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthId = harness.Acquire(ref depth);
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
        Assert.Equal(depthId, harness.Image(colorId).DepthOwner);

        Assert.Equal(colorId, harness.Acquire(ref color));
        Assert.Equal(stencil, harness.ReadImageBytes(harness.Image(colorId)));
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(stencil, harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.StencilBit)[..4]);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // A plane whose image cannot take the aspect's copy (here: two layers under a one-layer depth) leaves the depth like
    // any released proxy: its own bytes predate the aspect's writes, so it is not GPU-written and reloads guest memory.
    [Fact]
    public void AColorTargetOverAStencilPlaneItCannotCopy_ReloadsGuestMemory()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var stencilAddress = address + 0x10000;
        byte[] guest = [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11];
        harness.Write(stencilAddress, guest);
        var color = AsColorTarget(LinearRequest(stencilAddress, 8, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 2, 1, 1));
        var colorId = harness.Acquire(ref color);

        var depth = AsDepthTarget(LinearRequest(address, 16, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(stencilAddress, 8);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthId = harness.Acquire(ref depth);
        harness.Worker.Run(() => harness.Images.MarkGpuWritten(depthId));
        Assert.Equal(depthId, harness.Image(colorId).DepthOwner);
        Assert.True(harness.Image(colorId).IsGpuModified);

        // The lookup gives the plane back. Nothing it holds is GPU-written (the view's acquire marks the coming draw).
        Assert.Equal(colorId, harness.Find(ref color));
        var plane = harness.Image(colorId);
        Assert.False(plane.DepthOwner.IsValid);
        Assert.False(plane.IsGpuModified);
        Assert.Equal(colorId, harness.Acquire(ref color));
        // Layer 0 (LinearRequest lays out one level of the whole range, so only its first layer maps to guest bytes).
        Assert.Equal(guest[..4], harness.ReadImageBytes(plane)[..4]);
        harness.Shutdown();
    }

    [Fact]
    public void StencilAssociation_ReleasesFormerImageWriteProtection()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var stencilAddress = address + 0x10000;
        var color = LinearRequest(stencilAddress, 4, Format.R8Uint, GuestPixelFormat.Bits8UInt,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 1, 1);
        var colorIdentifier = harness.Acquire(ref color);
        var colorImage = harness.Image(colorIdentifier);
        var colorBacking = colorImage.Backing.Handle;
        Assert.True(colorImage.IsWatched);

        var depth = AsDepthTarget(LinearRequest(address, 4, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(stencilAddress, 4);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthIdentifier = harness.Find(ref depth);
        harness.Worker.Run(() => harness.Images.AssociateStencilForTest(depthIdentifier, depth.Description.Stencil));

        var association = harness.ProxyAt(stencilAddress, 4);
        Assert.True(association.IsValid);
        Assert.Equal(colorIdentifier, association);
        Assert.Equal(depthIdentifier, colorImage.DepthOwner);
        Assert.Equal(colorBacking, colorImage.Backing.Handle);
        Assert.False(colorImage.IsWatched);
        Assert.Equal(SharpEmu.HLE.Host.HostPageProtection.ReadWrite, harness.Protection(stencilAddress));
        harness.Worker.Run(() => harness.Images.AssociateStencilForTest(depthIdentifier, depth.Description.Stencil));
        Assert.Equal(association, harness.ProxyAt(stencilAddress, 4));

        Assert.False(colorImage.IsWatched);
        Assert.Equal(SharpEmu.HLE.Host.HostPageProtection.ReadWrite, harness.Protection(stencilAddress));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StencilAssociation_PreservesActiveWatchOnReuse(bool changeDepthOwner)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var views = new FailingHostViews(HostViewMemory.Create());
        using var harness = new CacheHarness(_vulkan, viewHost: views);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var stencilAddress = address + 0x10000;
        harness.Write(address, Bytes(0.25f, 0.5f, 0.75f, 1.0f));
        harness.Write(stencilAddress, [0x01, 0x02, 0x03, 0x04]);
        var depth = AsDepthTarget(LinearRequest(address, 16, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(stencilAddress, 4);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthIdentifier = harness.Acquire(ref depth);
        harness.MarkGpuWritten(depthIdentifier);
        var association = harness.ProxyAt(stencilAddress, 4);
        var record = harness.Image(association);
        Assert.True(record.IsWatched);
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(stencilAddress));

        if (changeDepthOwner)
        {
            var previousDepthIdentifier = depthIdentifier;
            depth.Description.Data = new GuestSpan(address + 0x4000, 16);
            depthIdentifier = harness.Acquire(ref depth);
            harness.MarkGpuWritten(depthIdentifier);
            Assert.NotEqual(previousDepthIdentifier, depthIdentifier);
        }

        var protectionCalls = views.Log.Count(operation => operation == FailingHostViews.Op.ChangeAccess);
        for (var index = 0; index < 16; index++)
        {
            harness.Worker.Run(() => harness.Images.AssociateStencilForTest(depthIdentifier, depth.Description.Stencil));
            Assert.True(record.IsWatched);
            Assert.Equal(depthIdentifier, record.DepthOwner);
            Assert.Equal(association, harness.ProxyAt(stencilAddress, 4));
            Assert.Equal(depthIdentifier, harness.Acquire(ref depth));
            harness.MarkGpuWritten(depthIdentifier);
        }

        Assert.Equal(protectionCalls, views.Log.Count(operation => operation == FailingHostViews.Op.ChangeAccess));
        // A new depth owner took the plane from the old one, which wrote it back through the buffer cache:
        // the buffer owns the GPU-written bytes and the page faults on any guest access.
        Assert.Equal(changeDepthOwner ? HostPageProtection.NoAccess : HostPageProtection.ReadOnly, harness.Protection(stencilAddress));
        if (changeDepthOwner)
        {
            // The fault publishes the buffer's bytes over guest memory, so it comes before the store.
            Assert.True(harness.WriteFault(stencilAddress));
            harness.Write(stencilAddress, [0x05, 0x06, 0x07, 0x08]);
        }
        else
        {
            harness.Write(stencilAddress, [0x05, 0x06, 0x07, 0x08]);
            Assert.True(harness.WriteFault(stencilAddress));
        }

        Assert.False(record.IsWatched);
        Assert.True(record.IsDefinitelyCpuDirty);
        Assert.Equal(depthIdentifier, harness.Acquire(ref depth));
        Assert.True(record.IsWatched);
        Assert.Equal(new byte[] { 0x05, 0x06, 0x07, 0x08 },
            harness.ReadImageBytes(harness.Image(depthIdentifier), ImageAspectFlags.StencilBit)[..4]);
        harness.Shutdown();
    }

    [Fact]
    public void BufferSynchronization_CopiesFittingMipsVolumesAndWholeDepthOnly()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);

        // A single mip larger than a caching page; the prefix must fit whole.
        const uint width = 4097;
        var pitch = TileGeometry.TexturePitch(GuestPixelFormat.Bits32UInt, width, GuestTileMode.Linear);
        var spans = new TileLevelSpan[TiledSurfaceLayout.MaxLevels];
        var padded = new TilePaddedSize[TiledSurfaceLayout.MaxLevels];
        Assert.True(TileGeometry.TryGetTextureSize(GuestPixelFormat.Bits32UInt, width, 1, 1, GuestTileMode.Linear, out var total, spans, padded));
        var prefixSize = (ulong)spans[0].Offset + spans[0].Size;
        var guestSize = total.Size + 256UL;
        Assert.True(spans[0].Offset == 0 && prefixSize > GuestBufferCache.CachingPageSize && prefixSize < guestSize);
        var native = new uint[guestSize / 4];
        for (var index = 0; index < native.Length; index++)
        {
            native[index] = 0x61000000u + (uint)index;
        }

        harness.Write(address, Bytes(native));
        var request = LinearRequest(address, guestSize, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(width, 1, 1), 1, 4, 1);
        request.Description.Pitch = pitch;
        request.Description.MipLayout[0] = new MipLevelLayout { Offset = spans[0].Offset, Size = spans[0].Size, Pitch = padded[0].Width, Height = padded[0].Height };
        var imageIdentifier = harness.Acquire(ref request);
        harness.MarkGpuWritten(imageIdentifier);
        harness.Write(address, Enumerable.Repeat((byte)0xef, (int)guestSize).ToArray());

        harness.Worker.Run(() =>
        {
            using var insufficient = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, address, GpuBuffer.AllFlags, prefixSize - 1);
            using var prefix = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, address, GpuBuffer.AllFlags, prefixSize);
            Assert.False(harness.Images.TrySynchronizeBufferFromImage(insufficient, address, prefixSize - 1));
            Assert.True(harness.Images.TrySynchronizeBufferFromImage(prefix, address, prefixSize));
            Assert.True(harness.Image(imageIdentifier).IsGpuModified);
            Assert.Equal(native[0], BitConverter.ToUInt32(harness.CopyFromDevice(prefix.Handle, 0, 4)));
        });
        Assert.False(harness.Cache.IsRegionRegistered(address, guestSize));
        var (formatted, formattedOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, guestSize, isWritten: false, isTexelBuffer: true));
        Assert.NotNull(formatted);
        Assert.True(harness.Image(imageIdentifier).IsGpuModified);
        Assert.Equal(native[0], BitConverter.ToUInt32(harness.ReadBufferBytes(formatted, formattedOffset, 4)));

        // A volume synchronizes only as a whole; each linear slice is padded to its layout stride.
        const ulong volumeSlice = 256;
        harness.Write(address + 0x20000, Bytes(0x10203040u));
        harness.Write(address + 0x20000 + volumeSlice, Bytes(0x50607080u));
        var volume = LinearRequest(address + 0x20000, 2 * volumeSlice, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color3D, new Extent3D(1, 1, 2), 1, 4, 1);
        var volumeId = harness.Acquire(ref volume);
        harness.MarkGpuWritten(volumeId);
        harness.Worker.Run(() =>
        {
            using var partial = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, address + 0x20000, GpuBuffer.AllFlags, 2 * volumeSlice - 4);
            using var full = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, address + 0x20000, GpuBuffer.AllFlags, 2 * volumeSlice);
            Assert.False(harness.Images.TrySynchronizeBufferFromImage(partial, address + 0x20000, 2 * volumeSlice - 4));
            Assert.True(harness.Images.TrySynchronizeBufferFromImage(full, address + 0x20000, 2 * volumeSlice));
            Assert.True(harness.Image(volumeId).IsGpuModified);
            harness.Scheduler.Finish();
        });

        // Depth synchronizes only as a whole image.
        harness.Write(address + 0x30000, Bytes(0.25f, 0.75f, 0.5f));
        var depth = LinearRequest(address + 0x30000, 12, Format.D32Sfloat, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 4, 1);
        depth = AsDepthTarget(depth, Format.D32Sfloat);
        depth.Description.Resources = new SubresourceCount(2, 1);
        depth.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = 8, Pitch = 2, Height = 1 };
        depth.Description.MipLayout[1] = new MipLevelLayout { Offset = 8, Size = 4, Pitch = 1, Height = 1 };
        depth.View = depth.View with { LevelCount = 2 };
        var depthId = harness.Acquire(ref depth);
        harness.MarkGpuWritten(depthId);
        harness.Worker.Run(() =>
        {
            using var partial = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, address + 0x30000, GpuBuffer.AllFlags, 8);
            Assert.False(harness.Images.TrySynchronizeBufferFromImage(partial, address + 0x30000, 8));
            Assert.True(harness.Image(depthId).IsGpuModified);
            harness.Scheduler.Finish();
        });
        harness.Shutdown();
    }

    [Fact]
    public void ShortTexelBindingTracksTheWriterOfTheLastImagePage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        const uint size = 8192, pixel = 0x56781234;
        var request = LinearRequest(address, size, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(64, 32, 1), 1, 4, 1);
        harness.Acquire(ref request);
        harness.Worker.Run(() =>
        {
            // Give the last page an older recorded writer without transferring guest ownership.
            var owner = harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, size));
            owner.Fill(owner.Offset(address), size, 0x11111111);
            harness.Scheduler.Finish();
            Console.WriteLine($"Readback on {_vulkan.DeviceName}: separate queue={_vulkan.ReadbackQueue.Handle != _vulkan.Queue.Handle}.");
            var previous = owner.LastGpuWriteTickIn(owner.Offset(address + size - 4), 4);
            Assert.True(harness.Images.TryClearImageFromBuffer(address, size, pixel));
            var writer = harness.Scheduler.CurrentTick;
            var (bound, _) = harness.Cache.ObtainBuffer(address, 4, false, isTexelBuffer: true, allowStream: false);
            Assert.Same(owner, bound);
            Assert.True(writer > previous);
            var offset = bound.Offset(address + size - 4);
            var dependency = bound.LastGpuWriteTickIn(offset, 4);
            if (dependency >= harness.Scheduler.CurrentTick) harness.Scheduler.Flush();
            else harness.Scheduler.EnsureSubmitted(dependency);
            using var readback = new SharpEmu.Libs.Gpu.Vulkan.VulkanAsyncReadback(
                _vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily);
            uint read = 0;
            readback.Read([new(bound, offset, 4)], dependency, (_, bytes) => read = BitConverter.ToUInt32(bytes));
            harness.Scheduler.Finish();
            Assert.Equal(pixel, read);
            Assert.Equal(writer, dependency);
        });
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // Only an image that starts at the buffer's address is synchronized into it: one that starts two 1 MiB owner pages into a
    // larger buffer is not taken for that buffer, and is for a buffer at its own address.
    [Fact]
    public void BufferSynchronization_TakesOnlyTheImageAtTheBuffersAddress()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong page = 0x100000;
        var address = harness.MapBacked(3 * page, ReadWrite);
        var later = address + 2 * page;
        harness.Write(later, Bytes(0x11223344u));
        var request = LinearRequest(later, 4, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        var imageIdentifier = harness.Acquire(ref request);
        harness.MarkGpuWritten(imageIdentifier);
        harness.Worker.Run(() =>
        {
            using var whole = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, address, GpuBuffer.AllFlags, 3 * page);
            using var own = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, later, GpuBuffer.AllFlags, page);
            Assert.False(harness.Images.TrySynchronizeBufferFromImage(whole, address, 3 * page));
            Assert.True(harness.Images.TrySynchronizeBufferFromImage(own, later, page));
            Assert.Equal(0x11223344u, BitConverter.ToUInt32(harness.CopyFromDevice(own.Handle, 0, 4)));
            harness.Scheduler.Finish();
        });
        harness.Shutdown();
    }

    // A tiled array's mip layout ends before its tile plan does: each level spans its size times the layer count from
    // its offset in the first slice, while every 64 KiB slice holds a whole chain with the base level last. A buffer
    // over the whole image takes every tile; a buffer that ends inside the last tile keeps the guest bytes.
    [Fact]
    public unsafe void BufferSynchronization_CoversTheWholeTilePlanOfAnArray()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        const uint width = 128, levels = 8, layers = 64;
        const GuestPixelFormat guestFormat = GuestPixelFormat.Bits32_32_32_32UInt;
        var size = TileGeometry.TextureTotalSize(guestFormat, width, width, layers, levels, GuestTileMode.Standard64KB, false).Size;
        var address = harness.MapBacked(size, ReadWrite);
        var request = LinearRequest(address, size, Format.R32G32B32A32Uint, guestFormat, GuestImageType.Color2D, new Extent3D(width, width, 1), layers, 16, 1);
        request.Description.TileMode = GuestTileMode.Standard64KB;
        request.Description.Pitch = TileGeometry.TexturePitch(guestFormat, width, GuestTileMode.Standard64KB);
        request.Description.Resources = new SubresourceCount(levels, layers);
        request.View = request.View with { LevelCount = levels };
        ImageRequestBuilders.PopulateTextureMipLayout(ref request.Description);
        var layoutEnd = 0UL;
        for (var level = 0; level < levels; level++)
        {
            layoutEnd = Math.Max(layoutEnd, request.Description.MipLayout[level].Offset + request.Description.MipLayout[level].Size);
        }

        // The layout of the image whose download aborted the process: tiles of layers 43-63 lay past 0x1020000.
        Assert.Equal(0x1800000UL, size);
        Assert.Equal(0x1020000UL, layoutEnd);
        var identifier = harness.Acquire(ref request);
        var image = harness.Image(identifier);
        uint[] texel = [0x11223344, 0x55667788, 0x99aabbcc, 0xddeeff00];
        harness.Worker.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue { Uint32_0 = texel[0], Uint32_1 = texel[1], Uint32_2 = texel[2], Uint32_3 = texel[3] };
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, levels, 0, layers);
            harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(identifier);
        harness.Worker.Run(() =>
        {
            using var partial = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, address, GpuBuffer.AllFlags, size - 16);
            Assert.False(harness.Images.TrySynchronizeBufferFromImage(partial, address, size - 16));
            using var full = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, address, GpuBuffer.AllFlags, size);
            Assert.True(harness.Images.TrySynchronizeBufferFromImage(full, address, size));
            var lastTile = harness.CopyFromDevice(full.Handle, size - 0x40000, 0x40000);
            Assert.Equal(Bytes(Enumerable.Range(0, 0x4000).SelectMany(_ => texel).ToArray()), lastTile);
        });
        Assert.Empty(fatal.Messages);
        harness.Shutdown();
    }

    // A linear array's copy regions follow its slice stride, past the end of its mip layout (each level spans its
    // size times the layer count from its offset in the first slice). A buffer over the whole image takes every slice;
    // a buffer that holds only the mip layout keeps the guest bytes instead of a copy past its end.
    [Fact]
    public unsafe void BufferSynchronization_CoversTheCopyRegionsOfALinearArray()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        const uint width = 64, levels = 7, layers = 4;
        const GuestPixelFormat guestFormat = GuestPixelFormat.Bits8_8_8_8UNorm;
        var size = TileGeometry.TextureTotalSize(guestFormat, width, width, layers, levels, GuestTileMode.Linear, false).Size;
        var address = harness.MapBacked((size + 0xFFFF) & ~0xFFFFUL, ReadWrite);
        var request = LinearRequest(address, size, Format.R8G8B8A8Unorm, guestFormat, GuestImageType.Color2D, new Extent3D(width, width, 1), layers, 4, 1);
        request.Description.TileMode = GuestTileMode.Linear;
        request.Description.Pitch = TileGeometry.TexturePitch(guestFormat, width, GuestTileMode.Linear);
        request.Description.Resources = new SubresourceCount(levels, layers);
        request.View = request.View with { LevelCount = levels };
        ImageRequestBuilders.PopulateTextureMipLayout(ref request.Description);
        var layoutEnd = 0UL;
        for (var level = 0; level < levels; level++)
        {
            layoutEnd = Math.Max(layoutEnd, request.Description.MipLayout[level].Offset + request.Description.MipLayout[level].Size);
        }

        Assert.True(layoutEnd < size);
        var identifier = harness.Acquire(ref request);
        var image = harness.Image(identifier);
        harness.Worker.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue { Uint32_0 = 0, Uint32_1 = 0, Uint32_2 = 0, Uint32_3 = 0 };
            clear.Float32_0 = 1f;
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, levels, 0, layers);
            harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(identifier);
        harness.Worker.Run(() =>
        {
            using var partial = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, address, GpuBuffer.AllFlags, layoutEnd);
            Assert.False(harness.Images.TrySynchronizeBufferFromImage(partial, address, layoutEnd));
            using var full = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, address, GpuBuffer.AllFlags, size);
            Assert.True(harness.Images.TrySynchronizeBufferFromImage(full, address, size));
            // The base level of the last layer, where the transfer layout puts it: every texel is (1, 0, 0, 0).
            var layout = TextureTransferLayout.Compute(guestFormat, width, width, levels, layers, GuestTileMode.Linear, size,
                allowDepthTile: false, volume: false, "test");
            Assert.True(layout.Mips[0].Offset + (layers - 1) * layout.SliceStride + width * width * 4 > layoutEnd);
            var lastLayer = harness.CopyFromDevice(full.Handle, layout.Mips[0].Offset + (layers - 1) * layout.SliceStride, width * width * 4);
            Assert.All(Enumerable.Range(0, (int)(width * width)), texel =>
                Assert.Equal(0x000000FFu, BitConverter.ToUInt32(lastLayer, texel * 4)));
        });
        Assert.Empty(fatal.Messages);
        harness.Shutdown();
    }

    [Fact]
    public void RawD32UintTexture_ReadsTheWordsWrittenByTheDepthTarget()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depth = AsDepthTarget(LinearRequest(address, 8, Format.D32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 4, 1), Format.D32Sfloat);
        var depthId = harness.Acquire(ref depth);
        harness.Worker.Run(() =>
        {
            var image = harness.Image(depthId);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearDepthStencilValue(0.375f, 0);
            var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, 0, 1);
            harness.Vulkan.Vk.CmdClearDepthStencilImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(depthId);
        var texture = LinearRequest(address, 8, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 4, 1);
        var textureId = harness.Acquire(ref texture);
        Assert.Equal(Format.R32Uint, harness.Image(textureId).Backing.Format);
        Assert.Equal(Bytes(0x3ec00000u, 0x3ec00000u), harness.ReadImageBytes(harness.Image(textureId), ImageAspectFlags.ColorBit));
        harness.Shutdown();
    }

    [Fact]
    public void ALayeredD16DepthWrittenAsR16Storage_KeepsEveryLayersDepthBits()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint layers = 6;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depth = AsDepthTarget(LinearRequest(address, 4 * layers, Format.D16Unorm, GuestPixelFormat.Bits16UNorm,
            GuestImageType.Color2D, new Extent3D(2, 1, 1), layers, 2, 1), Format.D16Unorm);
        var depthId = harness.Acquire(ref depth);
        harness.Worker.Run(() =>
        {
            var image = harness.Image(depthId);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearDepthStencilValue(0x8000 / 65535f, 0);
            var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, 0, layers);
            harness.Vulkan.Vk.CmdClearDepthStencilImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(depthId);

        var storage = AsStorage(depth);
        storage.Description.PixelFormat = Format.R16Unorm;
        storage.View = storage.View with { Format = Format.R16Unorm, Aspect = ImageAspectFlags.ColorBit };
        var colorId = harness.Find(ref storage, exactFormat: true);

        Assert.Equal(Format.R16Unorm, harness.Image(colorId).Backing.Format);
        var depthBits = harness.ReadImageBytes(harness.Image(colorId), ImageAspectFlags.ColorBit);
        Assert.Equal(Enumerable.Repeat(Bytes((ushort)0x8000), 2 * (int)layers).SelectMany(static bytes => bytes), depthBits);
        harness.Shutdown();
    }

    [Fact]
    public void RawD16UintTexture_RecreatesAnIntegerBacking()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes((ushort)0x2000, (ushort)0xc000));
        var rawDepth = LinearRequest(address, 4, Format.D16Unorm, GuestPixelFormat.Bits16UNorm, GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 2, 1);
        rawDepth = AsDepthTarget(rawDepth, Format.D16Unorm);
        var rawDepthId = harness.Acquire(ref rawDepth);

        var rawUint = rawDepth;
        rawUint.Role = ImageRole.Texture;
        rawUint.Description.PixelFormat = Format.R16Uint;
        rawUint.Description.GuestFormat = GuestPixelFormat.Bits16UInt;
        rawUint.View = rawUint.View with { Format = Format.R16Uint, Aspect = ImageAspectFlags.ColorBit, Usage = ImageUsageFlags.SampledBit };
        var rawUintId = harness.Find(ref rawUint);
        Assert.True(rawUintId.IsValid);
        Assert.NotEqual(rawDepthId, rawUintId);
        Assert.False(harness.Images.Contains(rawDepthId));
        Assert.Equal(Format.R16Uint, harness.Image(rawUintId).Backing.Format);
        var local = rawUint;
        Assert.NotEqual(0UL, harness.Worker.Run(() => harness.Images.AcquireTextureView(rawUintId, local)).Handle);

        // A partial depth view of a six-layer color image keeps the six-layer owner.
        var layeredAddress = address + 0x1000;
        var layeredValues = new ushort[] { 0x0102, 0x0304, 0x1112, 0x1314, 0x2122, 0x2324, 0x3132, 0x3334, 0x4142, 0x4344, 0x5152, 0x5354 };
        harness.Write(layeredAddress, Bytes(layeredValues));
        var layeredColor = LinearRequest(layeredAddress, 24, Format.R16Unorm, GuestPixelFormat.Bits16UNorm, GuestImageType.Color2D, new Extent3D(2, 1, 1), 6, 2, 1);
        var layeredColorId = harness.Acquire(ref layeredColor);
        harness.Worker.Run(() =>
        {
            var image = harness.Image(layeredColorId);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue { Float32_0 = 1.0f };
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 6);
            harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(layeredColorId);

        var layeredDepth = AsDepthTarget(layeredColor, Format.D16Unorm);
        layeredDepth.Description.Data = new GuestSpan(layeredAddress, 20);
        layeredDepth.Description.GuestFormat = GuestPixelFormat.Bits16UNorm;
        layeredDepth.Description.Resources = new SubresourceCount(1, 5);
        layeredDepth.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = 20, Pitch = 2, Height = 1 };
        layeredDepth.View = layeredDepth.View with { LayerCount = 5 };
        var layeredDepthId = harness.Find(ref layeredDepth);
        var layeredOwner = harness.Image(layeredDepthId);
        Assert.NotEqual(layeredColorId, layeredDepthId);
        Assert.False(harness.Images.Contains(layeredColorId));
        Assert.Equal(6u, layeredOwner.Description.Resources.Layers);
        Assert.Equal(24UL, layeredOwner.Description.Data.Size);
        Assert.Equal(24UL, layeredOwner.Description.MipLayout[0].Size);
        var depthLocal = layeredDepth;
        harness.Worker.Run(() => harness.Images.AcquireDepthTargetView(layeredDepthId, depthLocal));

        var reacquired = layeredColor;
        reacquired.Description.PixelFormat = Format.R16Uint;
        reacquired.Description.GuestFormat = GuestPixelFormat.Bits16UInt;
        reacquired.View = reacquired.View with { Format = Format.R16Uint };
        var reacquiredId = harness.Acquire(ref reacquired);
        Assert.True(reacquiredId.IsValid);
        Assert.NotEqual(layeredDepthId, reacquiredId);
        Assert.False(harness.Images.Contains(layeredDepthId));
        Assert.Equal(Format.R16Uint, harness.Image(reacquiredId).Backing.Format);
        Assert.All(harness.ReadImageBytes(harness.Image(reacquiredId)), value => Assert.Equal(0xff, value));
        harness.Shutdown();
    }

    [Fact]
    public void AFirstLayerDepthBindPreservesTheOtherColorLayer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x30000, ReadWrite);
        var color = AsColorTarget(LinearRequest(address, 0x20000, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color2D, new Extent3D(128, 128, 1), 2, 4, 1));
        color.Description.TileMode = GuestTileMode.Depth;
        var id = harness.Acquire(ref color);
        harness.Worker.Run(() =>
        {
            var image = harness.Image(id);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue(1f, 0f, 0f, 0f);
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 1, 1);
            harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(id);
        for (var frame = 0; frame < 3; frame++) harness.Worker.Run(() => harness.Images.RunGarbageCollector());

        var depth = AsDepthTarget(LinearRequest(address, 0x10000, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(128, 128, 1), 1, 4, 1), Format.D32Sfloat);
        depth.Description.TileMode = GuestTileMode.Depth;
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(address + 0x20000, 0x8000);
        harness.Acquire(ref depth);
        var texture = color;
        texture.Role = ImageRole.Texture;
        texture.View = texture.View with { Usage = ImageUsageFlags.SampledBit };
        var read = harness.Image(harness.Acquire(ref texture));
        var second = BitConverter.ToUInt32(harness.ReadImageBytes(read, read.Description.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit), 0x10000);
        harness.Shutdown();
        Assert.Equal(255u, second);
    }

    [Fact]
    public void PartialDepthWithHtile_PreservesTheLayeredBackingAndRefreshesEveryLayer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint layers = 6;
        const ulong sliceSize = 0x10000;
        const ulong totalSize = sliceSize * layers;
        var address = harness.MapBacked(totalSize + 0x10000, ReadWrite);
        var color = LinearRequest(address, totalSize, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(128, 128, 1), layers, 4, 1);
        color.Description.TileMode = GuestTileMode.Depth;
        var colorIdentifier = harness.Acquire(ref color);
        harness.Worker.Run(() =>
        {
            var image = harness.Image(colorIdentifier);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            for (uint layer = 0; layer < layers; layer++)
            {
                var clear = new ClearColorValue { Float32_0 = (layer + 1) / 8f };
                var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, layer, 1);
                harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
            }
        });
        harness.MarkGpuWritten(colorIdentifier);

        var depth = AsDepthTarget(color, Format.D32Sfloat);
        depth.Description.Data = new GuestSpan(address, sliceSize);
        depth.Description.Resources = SubresourceCount.Single;
        depth.Description.MipLayout[0].Size = sliceSize;
        depth.Description.Metadata = new MetadataDescription
        {
            Kind = MetadataKind.Htile,
            Range = new GuestSpan(address + totalSize, 0x10000),
        };
        depth.View = depth.View with { LayerCount = 1 };
        var depthIdentifier = harness.Find(ref depth);
        var owner = harness.Image(depthIdentifier);
        Assert.Equal(layers, owner.Description.Resources.Layers);
        Assert.Equal(totalSize, owner.Description.Data.Size);
        Assert.Equal(totalSize, owner.Description.MipLayout[0].Size);
        Assert.Equal(depth.Description.Metadata.Range, owner.Description.Metadata.Range);
        Assert.False(harness.Images.Contains(colorIdentifier));
        var localDepth = depth;
        harness.Worker.Run(() => harness.Images.AcquireDepthTargetView(depthIdentifier, localDepth));
        var copied = harness.ReadImageBytes(owner, ImageAspectFlags.DepthBit);
        for (var layer = 0; layer < layers; layer++)
            Assert.Equal((layer + 1) / 8f, BitConverter.ToSingle(copied, layer * (int)sliceSize));

        // A buffer invalidation must reload the complete owner, not divide a partial view among its layers.
        var replacement = Enumerable.Repeat(0.75f, (int)(totalSize / sizeof(float))).ToArray();
        harness.Write(address, Bytes(replacement));
        harness.Worker.Run(() =>
        {
            harness.Images.InvalidateMemoryFromGpu(address, totalSize);
            harness.Images.AcquireDepthTargetView(depthIdentifier, localDepth);
        });
        var refreshed = harness.ReadImageBytes(owner, ImageAspectFlags.DepthBit);
        for (var layer = 0; layer < layers; layer++)
            Assert.Equal(0.75f, BitConverter.ToSingle(refreshed, layer * (int)sliceSize));
        harness.Shutdown();
    }

    [Fact]
    public void PartialDepthViewOfStencilTarget_KeepsTheStencilPlaneOfEveryLayer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint layers = 6;
        const ulong depthSlice = 16;
        const ulong stencilSlice = 4;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var stencilAddress = address + 0x10000;
        var stencilBytes = new byte[stencilSlice * layers];
        for (var index = 0; index < stencilBytes.Length; index++)
            stencilBytes[index] = (byte)(0x10 + index);
        harness.Write(stencilAddress, stencilBytes);
        var layered = AsDepthTarget(LinearRequest(address, depthSlice * layers, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), layers, 4, 1), Format.D32SfloatS8Uint);
        layered.Description.Stencil = new GuestSpan(stencilAddress, stencilSlice * layers);
        layered.View = layered.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var layeredIdentifier = harness.Acquire(ref layered);
        var owner = harness.Image(layeredIdentifier);

        // A view of the first slice names one layer's depth and stencil. The cached owner keeps its six layers,
        // and its stencil association keeps the plane of every layer.
        var first = layered;
        first.Description.Data = new GuestSpan(address, depthSlice);
        first.Description.Resources = SubresourceCount.Single;
        first.Description.MipLayout[0].Size = depthSlice;
        first.Description.Stencil = new GuestSpan(stencilAddress, stencilSlice);
        first.View = first.View with { Type = ImageViewType.Type2D, LayerCount = 1 };
        Assert.Equal(layeredIdentifier, harness.Acquire(ref first));
        Assert.Equal(layered.Description.Stencil, owner.Description.Stencil);
        Assert.Equal(stencilBytes, harness.ReadImageBytes(owner, ImageAspectFlags.StencilBit)[..stencilBytes.Length]);

        // A guest store into the plane refreshes the stencil of every layer through the view of the first slice.
        var replacement = stencilBytes.Select(value => (byte)(value + 0x40)).ToArray();
        harness.Write(stencilAddress, replacement);
        Assert.True(harness.WriteFault(stencilAddress));
        Assert.Equal(layeredIdentifier, harness.Acquire(ref first));
        Assert.Equal(replacement, harness.ReadImageBytes(owner, ImageAspectFlags.StencilBit)[..replacement.Length]);
        harness.Shutdown();
    }

    [Fact]
    public void UnequalSampleDepthOverlap_RunsTheColorToDepthBlit()
    {
        if (!GatePrerequisites.Ready(_vulkan, sampleRateShading: true)) return;
        // Z16 with stencil may use any of these; AMD RDNA has no D24S8, so take one the device offers.
        var stencilFormat = SupportedStencilFormat(_vulkan, SampleCountFlags.Count2Bit);
        if (stencilFormat == Format.Undefined) return;
        using var harness = new CacheHarness(_vulkan);
        using var reader = new MultisampleDepthSampleReader(_vulkan, harness.Scheduler, harness.Worker.Run);
        var address = harness.MapBacked(0x100000, ReadWrite);
        harness.Write(address + 0x2000, Bytes((ushort)0x4000, (ushort)0xc000));
        var color = LinearRequest(address + 0x2000, 4, Format.R16G16Unorm, GuestPixelFormat.Bits16_16UNorm, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        var colorId = harness.Acquire(ref color);
        harness.MarkGpuWritten(colorId);
        Assert.True(harness.WriteFault(address + 0x2000));
        harness.Write(address + 0x2000, Bytes((ushort)0x2000, (ushort)0xe000));

        var stencilAddress = address + 0x80000;
        const ulong stencilSize = 0x10000;
        harness.Worker.Run(() =>
        {
            Assert.NotNull(harness.Cache.ObtainBuffer(stencilAddress, stencilSize, isWritten: false).Buffer);
            harness.Cache.FillBuffer(stencilAddress, stencilSize, 0x41414141u, isGds: false);
        });

        var depth = AsDepthTarget(color, stencilFormat);
        depth.Description.Stencil = new GuestSpan(stencilAddress, stencilSize);
        depth.Description.GuestFormat = GuestPixelFormat.Bits16UNorm;
        depth.Description.BytesPerBlock = 2;
        depth.Description.Samples = 2;
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthId = harness.Find(ref depth);
        var htileAddress = address + 0x90000;
        depth.Description.Metadata.Range = new GuestSpan(htileAddress, 0x10000);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        var depthWithHtileId = harness.Find(ref depth);
        var depthLocal = depth;
        var depthView = harness.Worker.Run(() => harness.Images.AcquireDepthTargetView(depthWithHtileId, depthLocal));
        var sampledDepth = depth;
        sampledDepth.Role = ImageRole.Texture;
        sampledDepth.Description.Metadata = default;
        sampledDepth.View = sampledDepth.View with { Usage = ImageUsageFlags.SampledBit };
        var sampledDepthId = harness.Find(ref sampledDepth);

        Assert.True(depthId.IsValid);
        Assert.Equal(depthId, depthWithHtileId);
        Assert.Equal(depthId, sampledDepthId);
        Assert.NotEqual(colorId, depthId);
        Assert.NotEqual(0UL, depthView.Handle);
        var depthImage = harness.Image(depthId);
        Assert.Equal(2u, depthImage.Backing.Samples);
        Assert.Equal(ImageLayout.General, depthImage.Backing.State.Layout);
        Assert.True(depthImage.IsGpuModified);
        Assert.Equal(0u, depthImage.Description.HtileClearMask);
        Assert.Equal(depth.Description.Metadata.Range, depthImage.Description.Metadata.Range);
        Assert.True(harness.Images.IsMetadata(htileAddress));
        Assert.False(harness.Images.IsMetadataCleared(htileAddress, 0));
        Assert.False(harness.Cache.HasGpuDirtyBytes(stencilAddress, stencilSize));
        Assert.False(harness.Images.QueryRegion(stencilAddress, stencilSize).GpuImageBytes);

        var dataSize = depthImage.Description.Data.Size;
        depthImage.Description.Data = depthImage.Description.Data with { Size = (32UL << 20) + 4 };
        var oversizedRejected = harness.Worker.Run(() => !harness.Images.TryDownloadForTest(depthId));
        depthImage.Description.Data = depthImage.Description.Data with { Size = dataSize };
        Assert.True(oversizedRejected);
        Assert.True(depthImage.IsGpuModified);
        Assert.False(depthImage.IsBufferModified);

        harness.Write(address + 0x7000, Bytes((ushort)0x0000, (ushort)0x4000, (ushort)0x8000, (ushort)0xffff));
        var color4 = LinearRequest(address + 0x7000, 8, Format.R16G16B16A16Unorm, GuestPixelFormat.Bits16_16_16_16UNorm, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1);
        var color4Id = harness.Find(ref color4);
        var depth4 = AsDepthTarget(color4, Format.D16Unorm);
        depth4.Description.GuestFormat = GuestPixelFormat.Bits16UNorm;
        depth4.Description.BytesPerBlock = 2;
        depth4.Description.Samples = 4;
        var depth4Id = harness.Find(ref depth4);
        Assert.True(depth4Id.IsValid);
        Assert.NotEqual(color4Id, depth4Id);
        Assert.Equal(4u, harness.Image(depth4Id).Backing.Samples);

        var twoSamples = reader.ReadSamples(depthImage, 2);
        var fourSamples = reader.ReadSamples(harness.Image(depth4Id), 4);
        float[] expectedTwo = [0x2000 / 65535.0f, 0xe000 / 65535.0f];
        float[] expectedFour = [0.0f, 0x4000 / 65535.0f, 0x8000 / 65535.0f, 1.0f];
        for (var sample = 0; sample < 2; sample++)
        {
            Assert.InRange(BitConverter.UInt32BitsToSingle(twoSamples[sample]), expectedTwo[sample] - 1.5f / 65535.0f, expectedTwo[sample] + 1.5f / 65535.0f);
        }

        for (var sample = 0; sample < 4; sample++)
        {
            Assert.InRange(BitConverter.UInt32BitsToSingle(fourSamples[sample]), expectedFour[sample] - 1.5f / 65535.0f, expectedFour[sample] + 1.5f / 65535.0f);
        }

        // The stencil address created a lightweight association that cannot download.
        var depthBacking = depthImage.Backing.Handle;
        var firstProxy = harness.ProxyAt(stencilAddress, stencilSize);
        Assert.True(firstProxy.IsValid);
        Assert.NotEqual(depthId, firstProxy);
        Assert.Equal(Format.Undefined, harness.Image(firstProxy).Description.PixelFormat);
        Assert.False(harness.Image(firstProxy).Backing.Exists);
        Assert.Equal(depthId, harness.Image(firstProxy).DepthOwner);
        Assert.False(harness.Worker.Run(() => harness.Images.TryDownloadForTest(firstProxy)));

        var exactAlias = depth;
        exactAlias.Role = ImageRole.Texture;
        exactAlias.Description.Stencil = GuestSpan.Empty;
        exactAlias.Description.PixelFormat = Format.R8G8B8A8Unorm;
        exactAlias.Description.GuestFormat = GuestPixelFormat.Bits8_8_8_8UNorm;
        exactAlias.Description.BytesPerBlock = 4;
        exactAlias.View = exactAlias.View with { Format = Format.R8G8B8A8Unorm, Aspect = ImageAspectFlags.ColorBit, Usage = ImageUsageFlags.SampledBit };
        var exactAliasId = harness.Find(ref exactAlias, exactFormat: true);
        Assert.True(exactAliasId.IsValid);
        Assert.NotEqual(depthId, exactAliasId);
        Assert.True(harness.Images.Contains(depthId));
        Assert.Equal(depthBacking, depthImage.Backing.Handle);
        Assert.Equal(depthId, harness.Image(firstProxy).DepthOwner);

        var secondStencil = address + 0xa0000;
        var switched = depth;
        switched.Description.Stencil = new GuestSpan(secondStencil, stencilSize);
        var switchedId = harness.Find(ref switched);
        harness.Worker.Run(() => harness.Images.AssociateStencilForTest(switchedId, switched.Description.Stencil));
        var secondProxy = harness.ProxyAt(secondStencil, stencilSize);
        Assert.Equal(depthId, switchedId);
        Assert.Equal(depthBacking, harness.Image(switchedId).Backing.Handle);
        Assert.Equal(firstProxy, harness.ProxyAt(stencilAddress, stencilSize));
        Assert.Equal(depthId, harness.Image(firstProxy).DepthOwner);
        Assert.True(secondProxy.IsValid);
        Assert.Equal(depthId, harness.Image(secondProxy).DepthOwner);

        var unrelated = LinearRequest(secondStencil, stencilSize, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D((uint)(stencilSize / 4), 1, 1), 1, 4, 1);
        var unrelatedId = harness.Find(ref unrelated);
        Assert.True(unrelatedId.IsValid);
        Assert.NotEqual(depthId, unrelatedId);
        Assert.False(harness.Image(unrelatedId).DepthOwner.IsValid);

        harness.Worker.Run(() => harness.ImageStore.Unregister(secondStencil, stencilSize));
        Assert.False(harness.ProxyAt(secondStencil, stencilSize).IsValid);
        Assert.Equal(depthBacking, depthImage.Backing.Handle);
        var reassociatedId = harness.Find(ref switched);
        harness.Worker.Run(() => harness.Images.AssociateStencilForTest(reassociatedId, switched.Description.Stencil));
        var reassociatedProxy = harness.ProxyAt(secondStencil, stencilSize);
        Assert.Equal(depthId, reassociatedId);
        Assert.True(reassociatedProxy.IsValid);
        Assert.Equal(depthId, harness.Image(reassociatedProxy).DepthOwner);
        harness.Worker.Run(() => harness.ImageStore.Unregister(depth.Description.Data.Address, depth.Description.Data.Size));
        Assert.False(harness.ProxyAt(secondStencil, stencilSize).IsValid);
        harness.Shutdown();
    }

    [Fact]
    public void DepthOnlyToCombined_RecreatesDepthAndAssociatesStencil()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x100000, ReadWrite);
        var depthAddress = address + 0x60000;
        var stencilAddress = address + 0x70000;
        harness.Write(depthAddress, Bytes(0.75f));
        var depthOnly = LinearRequest(depthAddress, 0x10000, Format.D32Sfloat, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        depthOnly = AsDepthTarget(depthOnly, Format.D32Sfloat);
        var depthOnlyId = harness.Find(ref depthOnly);

        var combined = depthOnly;
        combined.Description.Stencil = new GuestSpan(stencilAddress, 0x10000);
        combined.Description.PixelFormat = Format.D32SfloatS8Uint;
        combined.View = combined.View with { Format = Format.D32SfloatS8Uint, Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var combinedId = harness.Find(ref combined);
        harness.Worker.Run(() => harness.Images.AssociateStencilForTest(combinedId, combined.Description.Stencil));
        var proxy = harness.ProxyAt(stencilAddress, 0x10000);
        Assert.NotEqual(depthOnlyId, combinedId);
        Assert.True(proxy.IsValid);
        Assert.Equal(combinedId, harness.Image(proxy).DepthOwner);
        Assert.False(harness.Image(proxy).Backing.Exists);

        // GC under pressure defers the depth plane and retires the proxy with the image.
        if (!harness.Image(combinedId).IsGpuModified)
        {
            harness.MarkGpuWritten(combinedId);
        }

        harness.Write(depthAddress, Bytes(0.125f));
        var tick = harness.Scheduler.CurrentTick;
        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(0, 0, ulong.MaxValue, 81);
            harness.Images.ResetRecency(new[] { combinedId }, 81);
            harness.Images.RunGarbageCollector();
        });
        Assert.False(harness.Images.Contains(combinedId));
        Assert.False(harness.ProxyAt(stencilAddress, 0x10000).IsValid);
        Assert.Equal(tick, harness.Scheduler.CurrentTick);
        Assert.Equal(0.125f, BitConverter.ToSingle(harness.Read(depthAddress, 4)));
        harness.Finish();
        Assert.Equal(0.75f, BitConverter.ToSingle(harness.Read(depthAddress, 4)));
        harness.Shutdown();
    }

    [Fact]
    public void LayeredMippedDepthAlias_UsesTheResourceMaximum()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var layeredAddress = address + 0x14000;
        const ulong guestSize = 0x800;
        float[] values = [0.0f, 0.125f, 0.25f, 0.375f, 0.5f, 0.625f, 0.75f, 0.875f, 1.0f, 0.0625f];
        var guest = new byte[guestSize];
        var layout = TextureTransferLayout.Compute(GuestPixelFormat.Bits32Float, 2, 2, 2, 2, GuestTileMode.Linear, guestSize, true, false, "test");
        var regions = layout.BuildCopies();
        Assert.Equal(4, regions.Count);
        foreach (var region in regions)
        {
            for (uint y = 0; y < region.ImageExtent.Height; y++)
            {
                for (uint x = 0; x < region.ImageExtent.Width; x++)
                {
                    var logical = region.ImageSubresource.MipLevel == 0 ? region.ImageSubresource.BaseArrayLayer * 4 + y * 2 + x : 8 + region.ImageSubresource.BaseArrayLayer;
                    var byteOffset = region.BufferOffset + ((ulong)y * region.BufferRowLength + x) * 4;
                    Assert.True(byteOffset + 4 <= guestSize);
                    BitConverter.TryWriteBytes(guest.AsSpan((int)byteOffset), values[logical]);
                }
            }
        }

        harness.Write(layeredAddress, guest);
        var color = LinearRequest(layeredAddress, guestSize, Format.R32Sfloat, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(2, 2, 1), 2, 4, 1);
        color.Description.Resources = new SubresourceCount(2, 2);
        color.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = 32, Pitch = 2, Height = 2 };
        color.Description.MipLayout[1] = new MipLevelLayout { Offset = 32, Size = 8, Pitch = 1, Height = 1 };
        color.View = color.View with { LevelCount = 2 };
        var colorId = harness.Acquire(ref color);
        harness.MarkGpuWritten(colorId);

        var scratch = harness.Worker.Run(() =>
        {
            var buffer = harness.Cache.GetTransferRing(GpuBufferUsage.DeviceLocal, guestSize);
            harness.Vulkan.Vk.CmdFillBuffer(new CommandBuffer(harness.Scheduler.Current.Handle), buffer.Handle, 0, 4, uint.MaxValue);
            return buffer;
        });
        harness.Finish();
        var depth = AsDepthTarget(color, Format.D32Sfloat);
        depth.Description.Resources = new SubresourceCount(1, 4);
        depth.View = depth.View with { LevelCount = 1 };
        var depthId = harness.Find(ref depth);
        var native = harness.Image(depthId);
        Assert.NotEqual(colorId, depthId);
        Assert.Equal(2u, native.Backing.Layers);
        Assert.Equal(2u, native.Backing.MipLevels);
        Assert.Equal(color.Description.Resources, native.Description.Resources);
        Assert.True(native.IsGpuModified);
        if (harness.Vulkan.DeviceInfo.DepthColorCopySupported)
            Assert.Equal(Bytes(uint.MaxValue), harness.ReadBufferBytes(scratch, 0, 4));
        _ = harness.Read(layeredAddress, 1);
        Assert.True(harness.Image(depthId).IsGpuModified);

        var bytes = harness.Worker.Run(() =>
        {
            using var download = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, 40);
            var copies = new[]
            {
                new BufferImageCopy { BufferOffset = 0, ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.DepthBit, 0, 0, 2), ImageExtent = new Extent3D(2, 2, 1) },
                new BufferImageCopy { BufferOffset = 32, ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.DepthBit, 1, 0, 2), ImageExtent = new Extent3D(1, 1, 1) },
            };
            native.DownloadToBuffer(copies, download.Handle, 0, 40);
            harness.Scheduler.Finish();
            download.Invalidate(0, 40);
            return download.Mapped.ToArray();
        });
        for (var index = 0; index < values.Length; index++)
        {
            Assert.Equal(values[index], BitConverter.ToSingle(bytes, index * 4));
        }

        harness.Shutdown();
    }

    private static Format SupportedStencilFormat(SharpEmu.Libs.Tests.Gpu.Vulkan.HeadlessVulkan vulkan, SampleCountFlags samples)
    {
        const ImageUsageFlags usage = ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.DepthStencilAttachmentBit;
        foreach (var format in DepthFormatRule.Find(GuestDepthFormat.Z16)!.StencilAttachmentFormats)
        {
            if (vulkan.DeviceInfo.TryGetImageFormatProperties(format, ImageType.Type2D, ImageTiling.Optimal, usage, 0, out var properties) &&
                (properties.SampleCounts & samples) != 0)
            {
                return format;
            }
        }

        return Format.Undefined;
    }

    [Fact]
    public void D16Fallback_CopiesDepthIntoStorageColor()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var stencilFormat = SupportedStencilFormat(_vulkan, SampleCountFlags.Count1Bit);
        if (stencilFormat == Format.Undefined) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var stencilAddress = address + 0xd000;
        harness.Write(depthAddress, Bytes((ushort)0x0000, (ushort)0x0080, (ushort)0xabcd, (ushort)0xffff));
        harness.Write(stencilAddress, [0x6d, 0x6d, 0x6d, 0x6d]);
        var depth = LinearRequest(depthAddress, 8, stencilFormat, GuestPixelFormat.Bits16UNorm, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 2, 1);
        depth = AsDepthTarget(depth, stencilFormat);
        depth.Description.Stencil = new GuestSpan(stencilAddress, 4);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthId = harness.Acquire(ref depth);
        harness.MarkGpuWritten(depthId);

        var storage = AsStorage(depth);
        storage.Description.Stencil = GuestSpan.Empty;
        storage.Description.PixelFormat = Format.R16Unorm;
        storage.View = storage.View with { Format = Format.R16Unorm, Aspect = ImageAspectFlags.ColorBit };
        var storageId = harness.Find(ref storage, exactFormat: true);
        Assert.NotEqual(depthId, storageId);
        Assert.True(harness.Image(storageId).IsGpuModified);
        Assert.Equal(Bytes((ushort)0x0000, (ushort)0x0080, (ushort)0xabcd, (ushort)0xffff), harness.ReadImageBytes(harness.Image(storageId)));

        ulong TrimScratch() => harness.Worker.Run(() => harness.Images.TilerForTest.TrimIdleScratch(null, ulong.MaxValue, long.MaxValue));
        TrimScratch();
        if (stencilFormat == Format.D16UnormS8Uint) depth = AsDepthTarget(depth, Format.D32SfloatS8Uint);
        harness.MarkGpuWritten(storageId);
        var restored = harness.Image(harness.Find(ref depth, exactFormat: true));
        var value = BitConverter.ToUInt32(harness.ReadImageBytes(restored, ImageAspectFlags.DepthBit), 4);
        if (stencilFormat == Format.D24UnormS8Uint) Assert.Equal(0x8000u, value & 0xffffff);
        else Assert.Equal(DepthFormatRule.EncodeD16AsD32(128), value);
        Assert.Equal(0UL, TrimScratch());
        harness.Shutdown();
    }

    // Rows of one pitch hold 16-bit surfaces of several widths. A depth target with a stencil plane, which has a wider host format, takes the texels that
    // a color image of another width has left there, and a color image takes them back.
    [Theory]
    [InlineData(60u, 100u)]
    [InlineData(100u, 60u)]
    public void D16Fallback_CopiesThePartThatBothWidthsHave(uint colorWidth, uint depthWidth)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        if (SupportedStencilFormat(_vulkan, SampleCountFlags.Count1Bit) is Format.Undefined or Format.D16UnormS8Uint) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        CachedImage Color()
        {
            var request = ImageRequestBuilders.Texture(RegisterWords.Texture(address, GuestPixelFormat.Bits16UNorm, colorWidth, 64, tile: GuestTileMode.RenderTarget),
                new ShaderImageShape(false, false, true, false, GuestPixelFormats.SampledNumericClass(GuestPixelFormat.Bits16UNorm))).Request;
            return harness.Image(harness.Acquire(ref request));
        }

        void Fill(CachedImage image, float value)
        {
            harness.Worker.Run(() => FillShared(harness, image, value));
            Assert.True(image.IsGpuModified);
        }

        Fill(Color(), 0.5f);
        var depth = ImageRequestBuilders.DepthTarget(RegisterWords.Depth(address, depthWidth, 64, GuestDepthFormat.Z16, address + 0x20000), harness.Vulkan.DeviceInfo)!.Value.Request;
        var target = harness.Image(harness.Acquire(ref depth));
        Assert.Equal(depthWidth, target.Backing.Extent.Width);
        var shared = (int)Math.Min(colorWidth, depthWidth);
        var held = harness.ReadImageBytes(target, ImageAspectFlags.DepthBit);
        float Depth(int texel) => target.Backing.Format == Format.D32SfloatS8Uint
            ? BitConverter.ToSingle(held, texel * 4) : (BitConverter.ToUInt32(held, texel * 4) & 0xffffff) / 16777215f;
        foreach (var texel in new[] { 0, shared - 1, 63 * (int)depthWidth, 63 * (int)depthWidth + shared - 1 }) Assert.InRange(Depth(texel), 0.4999f, 0.5001f);

        Fill(target, 0.25f);
        var color = Color();
        Assert.Equal(colorWidth, color.Backing.Extent.Width);
        var bytes = harness.ReadImageBytes(color);
        foreach (var texel in new[] { 0, shared - 1, 63 * (int)colorWidth, 63 * (int)colorWidth + shared - 1 }) Assert.InRange(BitConverter.ToUInt16(bytes, texel * 2), 0x3ffe, 0x4001);
        Assert.Empty(fatal.Messages);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void StencilPlaneWrites_ReachTheCombinedAttachment()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var stencilFormat = SupportedStencilFormat(_vulkan, SampleCountFlags.Count1Bit);
        if (stencilFormat == Format.Undefined) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xc000;
        var stencilAddress = address + 0xd000;
        harness.Write(depthAddress, Bytes((ushort)0x1111, (ushort)0x2222, (ushort)0x3333, (ushort)0x4444));
        harness.Write(stencilAddress, [0x56, 0x56, 0x00, 0x56]);
        var depth = LinearRequest(depthAddress, 8, stencilFormat, GuestPixelFormat.Bits16UNorm, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 2, 1);
        depth = AsDepthTarget(depth, stencilFormat);
        depth.Description.Stencil = new GuestSpan(stencilAddress, 4);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        byte[] Stencil(ResourceSlotIdentifier id) => harness.ReadImageBytes(harness.Image(id), ImageAspectFlags.StencilBit)[..4];

        var depthId = harness.Acquire(ref depth);
        Assert.Equal(new byte[] { 0x56, 0x56, 0x00, 0x56 }, Stencil(depthId));

        harness.Write(stencilAddress, [0x01, 0x02, 0x03, 0x04]);
        Assert.True(harness.WriteFault(stencilAddress));
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, Stencil(depthId));

        harness.Worker.Run(() => harness.Cache.FillBuffer(stencilAddress, 4, 0, false));
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(new byte[4], Stencil(depthId));

        harness.Write(stencilAddress, [0x09, 0x09, 0x09, 0x09]);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(stencilAddress, 4, 0x07070707)));
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.Equal(new byte[] { 0x07, 0x07, 0x07, 0x07 }, Stencil(depthId));
        harness.Shutdown();
    }

    [Fact]
    public void TiledStencilPlaneWrites_ReachTheCombinedAttachment()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        const ImageUsageFlags usage = ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.DepthStencilAttachmentBit;
        if (!_vulkan.DeviceInfo.TryGetImageFormatProperties(Format.D32SfloatS8Uint, ImageType.Type2D, ImageTiling.Optimal, usage, 0, out _)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong planeSize = 0x10000;
        const int texels = 128 * 128;
        var address = harness.MapBacked(planeSize * 3, ReadWrite);
        var stencilAddress = address + planeSize;
        harness.Write(stencilAddress, Enumerable.Repeat((byte)0x5a, (int)planeSize).ToArray());
        var depth = LinearRequest(address, planeSize, Format.D32SfloatS8Uint, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(128, 128, 1), 1, 4, 1);
        depth.Description.TileMode = GuestTileMode.Depth;
        depth = AsDepthTarget(depth, Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(stencilAddress, planeSize);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        byte[] Stencil(ResourceSlotIdentifier id) => harness.ReadImageBytes(harness.Image(id), ImageAspectFlags.StencilBit)[..texels];

        var depthId = harness.Acquire(ref depth);
        Assert.All(Stencil(depthId), value => Assert.Equal(0x5a, value));

        harness.Worker.Run(() => harness.Cache.FillBuffer(stencilAddress, planeSize, 0, false));
        Assert.Equal(depthId, harness.Acquire(ref depth));
        Assert.All(Stencil(depthId), value => Assert.Equal(0, value));
        harness.Shutdown();
    }

    // A title can place a color target and a depth target in the same memory and draw to both every frame. Each keeps its
    // own image and contents: after the first pair, a switch makes no image and copies neither one over the other (the
    // copied depth bits showed as color).
    [Fact]
    public void ColorAndDepthTargetsOfOneMemoryInTurn_KeepTheirOwnImages()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var color = AsColorTarget(LinearRequest(address, 64, Format.A2B10G10R10UnormPack32, GuestPixelFormat.Bits10_10_10_2UNorm,
            GuestImageType.Color2D, new Extent3D(4, 4, 1), 1, 4, 1));
        var depth = AsDepthTarget(LinearRequest(address, 64, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(4, 4, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new GuestSpan(address + 0x10000, 16);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        ResourceSlotIdentifier Draw(ImageRequest request)
        {
            var local = request;
            var image = harness.Acquire(ref local);
            harness.MarkGpuWritten(image);
            return image;
        }

        var colorImage = Draw(color);
        harness.Worker.Run(() =>
        {
            var image = harness.Image(colorImage);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue(1f, 0f, 0f, 1f);
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        var depthImage = Draw(depth);
        harness.Worker.Run(() =>
        {
            var image = harness.Image(depthImage);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearDepthStencilValue(0.375f, 0);
            var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, 0, 1);
            harness.Vulkan.Vk.CmdClearDepthStencilImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        var images = harness.Images.ImageCount;
        for (var frame = 0; frame < 3; frame++)
        {
            harness.Worker.Run(() => harness.Images.RunGarbageCollector());
            Assert.Equal(colorImage, Draw(color));
            Assert.Equal(depthImage, Draw(depth));
        }

        Assert.Equal(images, harness.Images.ImageCount);
        Assert.Equal(Bytes(Enumerable.Repeat(0xc00003ffu, 16).ToArray()), harness.ReadImageBytes(harness.Image(colorImage)));
        Assert.Equal(Bytes(Enumerable.Repeat(0x3ec00000u, 16).ToArray()), harness.ReadImageBytes(harness.Image(depthImage), ImageAspectFlags.DepthBit));
        harness.Shutdown();
    }

    // A read that is neither target of the pair reads what the GPU wrote to the memory last: an R32 texture over it holds the
    // depth after a depth write and the colour bits after a colour write, also when the earlier read's lookup is remembered.
    [Fact]
    public void AnR32ReadOfAKeptTargetPair_ReadsTheNewestWriter()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var pair = new KeptTargetPair(harness, harness.MapBacked(0x20000, ReadWrite));
        pair.DrawColor();
        pair.DrawDepth();
        Assert.Equal(KeptTargetPair.DepthBits, pair.ReadR32());
        pair.DrawColor();
        Assert.Equal(KeptTargetPair.ColorBits, pair.ReadR32());
        pair.DrawDepth();
        Assert.Equal(KeptTargetPair.DepthBits, pair.ReadR32());
        harness.Shutdown();
    }

    // The same for a depth texture. The depth target has a stencil plane, so no lookup matches it exactly, and the colour bits
    // that a read turned into a depth image must not serve the reads after the next depth write.
    [Fact]
    public void ADepthReadOfAKeptTargetPair_ReadsTheNewestWriter()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var pair = new KeptTargetPair(harness, harness.MapBacked(0x20000, ReadWrite));
        pair.DrawColor();
        for (var picture = 0; picture < 2; picture++)
        {
            pair.DrawDepth();
            Assert.Equal(KeptTargetPair.DepthBits, pair.ReadDepth());
        }

        pair.DrawColor();
        Assert.Equal(KeptTargetPair.ColorBits, pair.ReadDepth());
        pair.DrawDepth();
        Assert.Equal(KeptTargetPair.DepthBits, pair.ReadDepth());
        harness.Shutdown();
    }

    // Every order of up to three uses of one memory (W a depth target, S a compute store into it, C a colour target, F an R32 read, D a
    // comparison read, B a bind of the depth target that only reads), and then a read of what was written last.
    [Theory]
    [InlineData("WSCF", "WF")]
    [InlineData("WSCD", "WD")]
    [InlineData("WSCD", "SD")]
    [InlineData("WSCD", "SB")]
    public void AReadOfMemoryUnderDepthAndColorTargets_TakesTheNewestWriter(string uses, string ending)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan, backingBytes: 64UL << 20);
        List<string> orders = [""];
        for (int first = 0, length = 0; length < 3; length++)
            for (var end = orders.Count; first < end; first++) orders.AddRange(uses.Select(use => orders[first] + use));

        var memory = harness.MapBacked((ulong)orders.Count * 0x20000, ReadWrite);
        List<string> wrong = [];
        for (var index = 0; index < orders.Count; index++)
        {
            var address = memory + (ulong)index * 0x20000;
            var steps = orders[index] + ending;
            for (var step = 0; step < steps.Length; step++)
            {
                var request = SharedMemoryRequest(steps[step], address);
                var id = steps[step] switch
                {
                    'B' => harness.AcquireDepth(ref request, new DepthTargetUse(ImageAspectFlags.None, false)),
                    'S' => harness.Find(ref request, exactFormat: true),
                    _ => harness.Acquire(ref request),
                };
                var image = harness.Image(id);
                if ("WCS".Contains(steps[step]))
                {
                    harness.MarkGpuWritten(id);
                    harness.Worker.Run(() => FillShared(harness, image, (step + 1) / 8f));
                }

                if (step + 1 < steps.Length) continue;
                var read = BitConverter.ToSingle(harness.ReadImageBytes(image, image.Description.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit));
                if (read != step / 8f) wrong.Add($"{steps}: {read} for {step / 8f}");
            }
        }

        harness.Shutdown();
        Assert.Empty(wrong);
    }

    private static ImageRequest SharedMemoryRequest(char use, ulong address)
    {
        var (format, guest) = use == 'C' ? (Format.B10G11R11UfloatPack32, GuestPixelFormat.Bits11_11_10Float) : (Format.R32Sfloat, GuestPixelFormat.Bits32Float);
        var request = LinearRequest(address, 0x10000, format, guest, GuestImageType.Color2D, new Extent3D(128, 128, 1), 1, 4, 1);
        request.Description.TileMode = use == 'C' ? GuestTileMode.RenderTarget : GuestTileMode.Depth;
        if (use == 'C') return AsColorTarget(request);
        if (use == 'S') return AsStorage(request);
        if (use == 'D') return SampledDepth(AsDepthTarget(request, Format.D32Sfloat));
        if (use is not ('W' or 'B')) return request;
        var target = AsDepthTarget(request, Format.D32SfloatS8Uint);
        target.Description.Stencil = new GuestSpan(address + 0x10000, 0x10000);
        target.View = target.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        return target;
    }

    private static void FillShared(CacheHarness harness, CachedImage image, float value)
    {
        var command = new CommandBuffer(harness.Scheduler.Current.Handle);
        image.Transition(AccessFlags.TransferWriteBit, null, command);
        var range = new ImageSubresourceRange(image.Description.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit, 0, 1, 0, 1);
        var depth = new ClearDepthStencilValue(value, 0);
        var color = new ClearColorValue(value, value, value, value);
        if (image.Description.IsDepth) harness.Vulkan.Vk.CmdClearDepthStencilImage(command, image.Backing.Handle, ImageLayout.General, &depth, 1, &range);
        else harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &color, 1, &range);
    }

    // A texel-buffer read of the pair's memory takes the bytes of the newest writer, whichever image the owner table lists first.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATexelReadOfAKeptTargetPair_TakesTheNewestWriter(bool depthLast)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var pair = new KeptTargetPair(harness, address);
        if (depthLast)
        {
            pair.DrawColor();
            pair.DrawDepth();
        }
        else
        {
            pair.DrawDepth();
            pair.DrawColor();
        }

        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, KeptTargetPair.Bytes, isWritten: false, isTexelBuffer: true));
        Assert.Equal(depthLast ? KeptTargetPair.DepthBits : KeptTargetPair.ColorBits, harness.ReadBufferBytes(buffer, offset, KeptTargetPair.Bytes));
        harness.Shutdown();
    }

    // A depth test that writes neither aspect is not a write: after a colour draw, a read-only bind of the kept depth target
    // leaves the colour target the newer one, and an R32 read takes the colour bits.
    [Fact]
    public void AReadOnlyDepthBindOfAKeptTargetPair_LeavesTheColorNewest()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var pair = new KeptTargetPair(harness, harness.MapBacked(0x20000, ReadWrite));
        pair.DrawDepth();
        pair.DrawColor();
        pair.BindDepthReadOnly();
        Assert.Equal(KeptTargetPair.ColorBits, pair.ReadR32());
        pair.DrawDepth();
        Assert.Equal(KeptTargetPair.DepthBits, pair.ReadR32());
        harness.Shutdown();
    }

    // Which target of a kept pair a use names depends on the writes before it in stream order, which a render worker's segment
    // applies only at its join: every worker lookup of the pair's memory, of either target or a read, goes to the serial path.
    [Fact]
    public void WorkerLookupsOfAKeptTargetPair_GoToTheSerialPath()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var pair = new KeptTargetPair(harness, harness.MapBacked(0x20000, ReadWrite));
        pair.DrawColor();
        pair.DrawDepth();
        foreach (var request in new[] { pair.ColorRequest, pair.DepthRequest, pair.ReadRequest })
        {
            var local = request;
            Assert.False(harness.Images.TryFindImageForSlice(ref local, false, out _));
        }

        harness.Shutdown();
    }

    // A 64x1 A2B10G10R10 colour target and a D32S8 depth target over the same 256 bytes, kept apart; each draw clears its image.
    // One row of 64 texels: a buffer copy of a linear image places each row at its aligned pitch.
    private sealed class KeptTargetPair
    {
        public const ulong Bytes = 256;
        public static readonly byte[] ColorBits = ImageCacheTestSupport.Bytes(Enumerable.Repeat(0xc00003ffu, 64).ToArray());
        public static readonly byte[] DepthBits = ImageCacheTestSupport.Bytes(Enumerable.Repeat(0x3ec00000u, 64).ToArray());
        private readonly CacheHarness _harness;
        private readonly ulong _address;
        private readonly ImageRequest _color;
        private readonly ImageRequest _depth;

        public KeptTargetPair(CacheHarness harness, ulong address)
        {
            _harness = harness;
            _address = address;
            _color = AsColorTarget(LinearRequest(address, Bytes, Format.A2B10G10R10UnormPack32, GuestPixelFormat.Bits10_10_10_2UNorm,
                GuestImageType.Color2D, new Extent3D(64, 1, 1), 1, 4, 1));
            var depth = AsDepthTarget(LinearRequest(address, Bytes, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
                GuestImageType.Color2D, new Extent3D(64, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
            depth.Description.Stencil = new GuestSpan(address + 0x10000, 64);
            depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
            _depth = depth;
        }

        public void DrawColor() => Draw(_color, (vk, command, image) =>
        {
            var clear = new ClearColorValue(1f, 0f, 0f, 1f);
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            vk.CmdClearColorImage(command, image, ImageLayout.General, &clear, 1, &range);
        });

        public void DrawDepth() => Draw(_depth, (vk, command, image) =>
        {
            var clear = new ClearDepthStencilValue(0.375f, 0);
            var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, 0, 1);
            vk.CmdClearDepthStencilImage(command, image, ImageLayout.General, &clear, 1, &range);
        });

        public ImageRequest ColorRequest => _color;

        public ImageRequest DepthRequest => _depth;

        public ImageRequest ReadRequest => LinearRequest(_address, Bytes, Format.R32Sfloat, GuestPixelFormat.Bits32Float, GuestImageType.Color2D,
            new Extent3D(64, 1, 1), 1, 4, 1);

        public byte[] ReadR32() => Read(ReadRequest);

        public byte[] ReadDepth() => Read(SampledDepth(AsDepthTarget(ReadRequest, Format.D32Sfloat)));

        private byte[] Read(ImageRequest read)
        {
            var image = _harness.Image(_harness.Acquire(ref read));
            return _harness.ReadImageBytes(image, image.Description.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit);
        }

        // Binds the depth target for a test that writes neither aspect.
        public void BindDepthReadOnly()
        {
            var local = _depth;
            var imageIdentifier = _harness.Find(ref local);
            _harness.Worker.Run(() => _harness.Images.AcquireDepthTargetView(imageIdentifier, local, new DepthTargetUse(ImageAspectFlags.None, false)));
        }

        private void Draw(ImageRequest request, Action<Vk, CommandBuffer, Silk.NET.Vulkan.Image> clear)
        {
            var local = request;
            var imageIdentifier = _harness.Acquire(ref local);
            _harness.MarkGpuWritten(imageIdentifier);
            _harness.Worker.Run(() =>
            {
                var image = _harness.Image(imageIdentifier);
                var command = new CommandBuffer(_harness.Scheduler.Current.Handle);
                image.Transition(AccessFlags.TransferWriteBit, null, command);
                clear(_harness.Vulkan.Vk, command, image.Backing.Handle);
            });
        }
    }
}
