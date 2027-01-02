// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

[Collection(SchedulingStateCollection.Name)]
public sealed class CachedImageTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public CachedImageTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    [Fact]
    public void UniformPartialReadPreservesTheOtherMipsAndOrdersTheNextWrite()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        using var image = new CachedImage(harness.Device, harness.Scheduler, harness.Guest, Color2D(16, 16, levels: 3));
        var stage = PipelineStageFlags.ComputeShaderBit;
        var read = AccessFlags.ShaderReadBit;
        Assert.Single(image.GetBarriers(read, stage, null).Barriers);
        var one = new SubresourceRange(1, 1, 0, 1);
        Assert.Empty(image.GetBarriers(read, stage, one).Barriers);
        Assert.True(image.Backing.SubresourceStates is null);
        Assert.Single(image.GetBarriers(AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, one).Barriers);
        Assert.Empty(image.GetBarriers(read, stage, new SubresourceRange(0, 1, 0, 1)).Barriers);
        Assert.Single(image.GetBarriers(read, stage, one).Barriers);
    }

    internal static ImageDescription Color2D(uint width, uint height, uint levels = 1, uint layers = 1, ulong address = ArrayBackedSpace.Base, Format format = Format.R8G8B8A8Unorm)
    {
        var description = ImageDescription.Create();
        description.Data = new GuestSpan(address, ImageTestHarness.WholeImageBytes(description with
        {
            Extent = new Extent3D(width, height, 1),
            Resources = new SubresourceCount(levels, layers),
            BytesPerBlock = 4,
        }));
        description.PixelFormat = format;
        description.GuestFormat = GuestPixelFormat.Bits8_8_8_8UNorm;
        description.Extent = new Extent3D(width, height, 1);
        description.Resources = new SubresourceCount(levels, layers);
        description.Pitch = width;
        description.BytesPerBlock = 4;
        return description;
    }

    internal static ImageDescription Volume(uint width, uint height, uint depth)
    {
        var description = Color2D(width, height);
        description.Type = GuestImageType.Color3D;
        description.Extent = new Extent3D(width, height, depth);
        description.Data = new GuestSpan(ArrayBackedSpace.Base, (ulong)width * height * depth * 4);
        return description;
    }

    // A depth target's device-local allocation can fail with ErrorOutOfDeviceMemory although its requirements also
    // allow system memory. Device-local types come first; when they are exhausted the image takes another allowed type
    // and keeps its contents; only when no type can be allocated is it fatal.
    [Fact]
    public void ExhaustedDeviceLocalMemory_PlacesTheImageInAnotherAllowedType()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        using var fatal = new FatalScope();
        var device = harness.Device;
        var description = Color2D(16, 16);
        var bytes = new byte[16 * 16 * 4];
        new System.Random(7).NextBytes(bytes);
        try
        {
            device.SimulateExhaustedMemoryType = index => (device.GetMemoryTypeFlags(index) & MemoryPropertyFlags.DeviceLocalBit) != 0;
            var image = harness.CreateImage(description);
            Assert.True(image.Backing.Exists);
            var copies = ImageTestHarness.WholeImageCopies(description, (ulong)bytes.Length);
            harness.UploadImage(image, bytes, copies);
            Assert.Equal(bytes, harness.ReadImage(image, copies, (ulong)bytes.Length));

            device.SimulateExhaustedMemoryType = static _ => true;
            var failure = Assert.Throws<SchedulerFatalException>(() => harness.CreateImage(description));
            Assert.Contains("ErrorOutOfDeviceMemory", failure.Message);
        }
        finally
        {
            device.SimulateExhaustedMemoryType = null;
        }
    }

    [Fact]
    public void CalculateRowsPerCopy_LimitsRowsToTheStagingCapacity()
    {
        Assert.Equal(0u, CachedImage.CalculateRowsPerCopy(0, 4, 100));
        Assert.Equal(0u, CachedImage.CalculateRowsPerCopy(16, 0, 100));
        Assert.Equal(0u, CachedImage.CalculateRowsPerCopy(200, 4, 100));
        Assert.Equal(4u, CachedImage.CalculateRowsPerCopy(16, 4, 100));
        Assert.Equal(6u, CachedImage.CalculateRowsPerCopy(16, 10, 100));
    }

    [Fact]
    public void Constructor_SeedsDirtyStateFromTheDescription()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var backed = harness.CreateImage(Color2D(8, 8));
        Assert.True(backed.IsDefinitelyCpuDirty);
        Assert.True(backed.IsCpuDirty);
        Assert.True(backed.Backing.Exists);
        Assert.Equal(ImageAccessState.Initial, backed.Backing.State);
        Assert.Equal(256UL, backed.Description.Data.Size);
        Assert.Equal(1024UL, backed.AccountedSize);

        var unbacked = Color2D(8, 8);
        unbacked.Data = GuestSpan.Empty;
        unbacked.Pitch = 0;
        var fresh = harness.CreateImage(unbacked);
        Assert.False(fresh.IsCpuDirty);
        Assert.Equal(0UL, fresh.AccountedSize);

        var association = ImageDescription.Create();
        association.Data = new GuestSpan(ArrayBackedSpace.Base, 0x100);
        var proxy = harness.CreateImage(association);
        Assert.False(proxy.Backing.Exists);
        Assert.Equal(0UL, proxy.AccountedSize);
        Assert.True(proxy.IsCpuDirty);
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void DirtyFlags_FollowTheReferenceTransitions()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new ImageTestHarness(_vulkan);
        var imageBase = ArrayBackedSpace.Base + 0x800;
        var image = harness.CreateImage(Color2D(64, 64, address: imageBase));
        image.RefreshComplete();
        Assert.False(image.IsCpuDirty);

        image.InvalidateCpuWrite(ArrayBackedSpace.Base + 0x5000, 0x10);
        Assert.False(image.IsCpuDirty);
        image.InvalidateCpuWrite(ArrayBackedSpace.Base + 0x100, 0x10);
        Assert.True(image.IsMaybeCpuDirty);
        Assert.False(image.IsDefinitelyCpuDirty);
        Assert.True(image.NeedsMaybeCpuHash);
        image.SetMaybeCpuHash(7);
        Assert.False(image.NeedsMaybeCpuHash);
        Assert.False(image.ResolveMaybeCpuHash(7));
        Assert.False(image.IsCpuDirty);

        image.MarkMaybeCpuDirty();
        image.SetMaybeCpuHash(7);
        Assert.True(image.ResolveMaybeCpuHash(8));
        Assert.True(image.IsDefinitelyCpuDirty);
        image.MarkMaybeCpuDirty();
        Assert.False(image.IsMaybeCpuDirty);
        Assert.Throws<SchedulerFatalException>(() => image.SetMaybeCpuHash(1));
        image.RefreshComplete();
        Assert.Throws<SchedulerFatalException>(image.RefreshComplete);

        image.InvalidateCpuWrite(imageBase + 0x100, 4);
        Assert.True(image.IsDefinitelyCpuDirty);
        Assert.Equal(SharpEmu.Libs.VideoOut.RenderPhaseProfile.Enabled ? imageBase + 0x100 : 0UL, image.LastCpuWriteAddress);
        Assert.Equal(SharpEmu.Libs.VideoOut.RenderPhaseProfile.Enabled ? 4UL : 0UL, image.LastCpuWriteSize);
        image.RefreshComplete();
        Assert.Equal(0UL, image.LastCpuWriteAddress);
        Assert.Equal(0UL, image.LastCpuWriteSize);
        image.MarkGpuModified();
        Assert.True(image.SafeToDownload);
        Assert.True(image.GpuOverlaps(imageBase, 1));
        Assert.False(image.GpuOverlaps(imageBase + 0x4000, 1));
        Assert.True(image.Overlaps(imageBase + 0x4000, 1, pages: true));
        image.MarkBufferModified();
        Assert.False(image.SafeToDownload);
        image.ClearBufferModified();
        image.ClearGpuModified();
        Assert.False(image.SafeToDownload);
        Assert.False(image.IsWatched);
        image.WatchBegin = 1;
        image.WatchEnd = 2;
        Assert.True(image.IsWatched);
        harness.AssertNoValidationMessages();
    }

    // Horizon Zero Dawn: a byte write, then a write that only shares a page, left the image both definitely and maybe
    // dirty; the refresh took the hash path, skipped the upload, and the next one failed to resolve the hash.
    [Fact]
    public void APageOnlyWriteDoesNotDowngradeADefinitelyDirtyImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new ImageTestHarness(_vulkan);
        var imageBase = ArrayBackedSpace.Base + 0x800;
        var image = harness.CreateImage(Color2D(64, 64, address: imageBase));
        image.RefreshComplete();

        image.InvalidateCpuWrite(imageBase + 0x100, 4);
        image.InvalidateCpuWrite(ArrayBackedSpace.Base + 0x100, 0x10);

        Assert.True(image.IsDefinitelyCpuDirty);
        Assert.False(image.IsMaybeCpuDirty);
        Assert.False(image.NeedsMaybeCpuHash);
        image.RefreshComplete();
        Assert.False(image.IsCpuDirty);
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void HashGuestEdges_ReadsThePartialPagesThroughTheBacking()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new ImageTestHarness(_vulkan);
        var description = Color2D(64, 64, address: ArrayBackedSpace.Base + 0x800);
        var image = harness.CreateImage(description);
        var first = image.HashGuestEdges();
        Assert.Equal(first, image.HashGuestEdges());
        harness.Guest.Bytes[0x800] ^= 0xff;
        var headChanged = image.HashGuestEdges();
        Assert.NotEqual(first, headChanged);
        harness.Guest.Bytes[0x800 + 0x4000 - 1] ^= 0xff;
        Assert.NotEqual(headChanged, image.HashGuestEdges());
        harness.Guest.Bytes[0x2000] ^= 0xff;
        var middleChanged = image.HashGuestEdges();
        harness.Guest.Bytes[0x2000] ^= 0xff;
        Assert.Equal(middleChanged, image.HashGuestEdges());

        var unbacked = harness.CreateImage(Color2D(8, 8, address: 0x1000));
        Assert.Throws<SchedulerFatalException>(() => unbacked.HashGuestEdges());
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void Barriers_MaterializePerSubresourceAndCollapseAfterAWholePass()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(Color2D(64, 64, levels: 3, layers: 2));

        var (initial, initialStages) = image.GetBarriers(AccessFlags.ShaderReadBit, PipelineStageFlags.ComputeShaderBit, null);
        var only = Assert.Single(initial);
        Assert.Equal(ImageLayout.Undefined, only.OldLayout);
        Assert.Equal(Vk.RemainingMipLevels, only.SubresourceRange.LevelCount);
        Assert.Equal(PipelineStageFlags.AllCommandsBit, initialStages);
        Assert.Null(image.Backing.SubresourceStates);

        var (unchanged, _) = image.GetBarriers(AccessFlags.ShaderReadBit, PipelineStageFlags.ComputeShaderBit, null);
        Assert.Empty(unchanged);

        var partial = new SubresourceRange(1, 1, 1, 1);
        var (partialBarriers, partialStages) = image.GetBarriers(AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, partial);
        var one = Assert.Single(partialBarriers);
        Assert.Equal((1u, 1u, 1u, 1u), (one.SubresourceRange.BaseMipLevel, one.SubresourceRange.LevelCount, one.SubresourceRange.BaseArrayLayer, one.SubresourceRange.LayerCount));
        Assert.Equal(PipelineStageFlags.ComputeShaderBit, partialStages);
        Assert.NotNull(image.Backing.SubresourceStates);
        Assert.Equal(6, image.Backing.SubresourceStates!.Count);

        var (repeated, _) = image.GetBarriers(AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, partial);
        Assert.Single(repeated);

        // Only the subresource the transfer changed needs a barrier; the others are already in the target state.
        var (whole, wholeStages) = image.GetBarriers(AccessFlags.ShaderReadBit, PipelineStageFlags.ComputeShaderBit, null);
        var collapsed = Assert.Single(whole);
        Assert.Equal((1u, 1u), (collapsed.SubresourceRange.BaseMipLevel, collapsed.SubresourceRange.BaseArrayLayer));
        Assert.Equal(PipelineStageFlags.TransferBit, wholeStages);
        Assert.Null(image.Backing.SubresourceStates);
        Assert.Equal(new ImageAccessState(PipelineStageFlags.ComputeShaderBit, AccessFlags.ShaderReadBit, ImageLayout.General), image.Backing.State);
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void Barriers_ReadsAfterReadsNeedNoBarrierUntilTheNextWrite()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(Color2D(64, 64, levels: 2));

        Assert.Single(image.GetBarriers(AccessFlags.ShaderReadBit, PipelineStageFlags.ComputeShaderBit, null).Barriers);
        Assert.Empty(image.GetBarriers(AccessFlags.TransferReadBit, PipelineStageFlags.TransferBit, null).Barriers);
        Assert.Equal(new ImageAccessState(PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit, ImageLayout.General), image.Backing.State);

        var (write, writeStages) = image.GetBarriers(AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, new SubresourceRange(1, 1, 0, 1));
        var only = Assert.Single(write);
        Assert.Equal(PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.TransferBit, writeStages);
        Assert.Equal(AccessFlags2.ShaderReadBit | AccessFlags2.TransferReadBit, only.SrcAccessMask);

        var (whole, wholeStages) = image.GetBarriers(AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit, null);
        var written = Assert.Single(whole);
        Assert.Equal(1u, written.SubresourceRange.BaseMipLevel);
        Assert.Equal(PipelineStageFlags.TransferBit, wholeStages);
        Assert.Null(image.Backing.SubresourceStates);
        Assert.Equal(PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.TransferBit, image.Backing.State.Stage);

        var (after, afterStages) = image.GetBarriers(AccessFlags.ShaderWriteBit, PipelineStageFlags.ComputeShaderBit, null);
        Assert.Single(after);
        Assert.Equal(PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.TransferBit, afterStages);
        harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Barriers_AttachmentReadsKeepTheirBarrierAfterSampling(bool partial)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(Color2D(64, 64, levels: 2));

        Assert.Single(image.GetBarriers(AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit, null).Barriers);
        Assert.Single(image.GetBarriers(AccessFlags.ColorAttachmentReadBit, PipelineStageFlags.ColorAttachmentOutputBit, null).Barriers);
        Assert.Single(image.GetBarriers(AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit, null).Barriers);

        SubresourceRange? range = partial ? SubresourceRange.First : null;
        const AccessFlags both = AccessFlags.ShaderReadBit | AccessFlags.ColorAttachmentReadBit;
        const PipelineStageFlags stages = PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.ColorAttachmentOutputBit;
        Assert.Single(image.GetBarriers(both, stages, range).Barriers);
        Assert.Empty(image.GetBarriers(AccessFlags.ColorAttachmentReadBit, stages, range).Barriers);
        Assert.Empty(image.GetBarriers(both, stages | PipelineStageFlags.VertexShaderBit, range).Barriers);
        var (write, source) = image.GetBarriers(AccessFlags.ColorAttachmentWriteBit, stages, range);
        Assert.Equal((AccessFlags2)both, Assert.Single(write).SrcAccessMask);
        Assert.Equal(stages | PipelineStageFlags.VertexShaderBit, source);
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void Barriers_RepeatedGuestStorageWritesNeedNoBarrierButEveryOtherWriteKeepsOne()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(Color2D(64, 64));
        const AccessFlags Storage = ImageAccessState.GuestStorageAccess;

        Assert.Single(image.GetBarriers(Storage, PipelineStageFlags.ComputeShaderBit, null, guest: true).Barriers);
        Assert.Empty(image.GetBarriers(Storage, PipelineStageFlags.FragmentShaderBit, null, guest: true).Barriers);
        Assert.Equal(PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.FragmentShaderBit, image.Backing.State.Stage);

        Assert.Single(image.GetBarriers(Storage, PipelineStageFlags.ComputeShaderBit, null).Barriers);
        Assert.Single(image.GetBarriers(Storage, PipelineStageFlags.ComputeShaderBit, null, guest: true).Barriers);

        var (afterTransfer, transferStages) = image.GetBarriers(AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, null);
        Assert.Single(afterTransfer);
        Assert.Equal(PipelineStageFlags.ComputeShaderBit, transferStages);
        Assert.Single(image.GetBarriers(Storage, PipelineStageFlags.ComputeShaderBit, null, guest: true).Barriers);
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void Barriers_RepeatedGuestStorageWritesNeedNoBarrierPerSubresource()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(Color2D(64, 64, levels: 2));
        const AccessFlags Storage = ImageAccessState.GuestStorageAccess;
        var level = new SubresourceRange(1, 1, 0, 1);

        Assert.Single(image.GetBarriers(Storage, PipelineStageFlags.ComputeShaderBit, level, guest: true).Barriers);
        Assert.Empty(image.GetBarriers(Storage, PipelineStageFlags.ComputeShaderBit, level, guest: true).Barriers);
        var (whole, _) = image.GetBarriers(Storage, PipelineStageFlags.ComputeShaderBit, null, guest: true);
        var other = Assert.Single(whole);
        Assert.Equal(0u, other.SubresourceRange.BaseMipLevel);
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void Barriers_IgnoreLayerWindowsOnVolumes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(Volume(16, 16, 8));
        var (barriers, _) = image.GetBarriers(AccessFlags.ShaderReadBit, PipelineStageFlags.ComputeShaderBit, new SubresourceRange(0, 1, 3, 2));
        Assert.Single(barriers);
        Assert.Null(image.Backing.SubresourceStates);
        harness.AssertNoValidationMessages();
    }

    // A minimum LOD past the levels a view keeps on the host clamps to its last level, which the guest levels past
    // the host chain alias (VK_EXT_image_view_min_lod requires a minimum LOD inside the view).
    [Fact]
    public void ClampToHostLevels_KeepsTheMinimumLodInsideTheView()
    {
        var view = ImageViewDescription.Default with { LevelCount = 7, MinLod = 6 };
        var clamped = CachedImage.ClampToHostLevels(view, hostLevels: 5, guestLevels: 7);
        Assert.Equal(5u, clamped.LevelCount);
        Assert.Equal(4f, clamped.MinLod);
        Assert.Equal(2f, CachedImage.ClampToHostLevels(view with { MinLod = 2 }, hostLevels: 5, guestLevels: 7).MinLod);
        var tail = CachedImage.ClampToHostLevels(view with { BaseLevel = 6, LevelCount = 1 }, hostLevels: 5, guestLevels: 7);
        Assert.Equal((4u, 1u, 4f), (tail.BaseLevel, tail.LevelCount, tail.MinLod));
    }

    [Fact]
    public void MipChainLevels_CountsTheLevelsOfTheLargestDimension()
    {
        Assert.Equal(1u, CachedImage.MipChainLevels(ImageType.Type2D, new Extent3D(1, 1, 1)));
        Assert.Equal(5u, CachedImage.MipChainLevels(ImageType.Type2D, new Extent3D(16, 16, 1)));
        Assert.Equal(7u, CachedImage.MipChainLevels(ImageType.Type2D, new Extent3D(64, 3, 1)));
        Assert.Equal(9u, CachedImage.MipChainLevels(ImageType.Type2D, new Extent3D(300, 2, 1)));
        Assert.Equal(6u, CachedImage.MipChainLevels(ImageType.Type3D, new Extent3D(4, 4, 32)));
    }

    // An uncompressed view of a block-compressed image measures its extent in blocks but keeps the compressed
    // image's levels: a 64x64 BC4 texture with seven levels is viewed as 16x16 texels with seven levels. A 16x16
    // image has five. Created with seven, copies into the last two levels wrote past the image's memory and the
    // device was lost (Saros, a compute shader writing the blocks of a BC4 texture array).
    [Fact]
    public void Constructor_KeepsOnlyTheLevelsOfTheExtentsMipChain()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(Color2D(16, 16, levels: 7, layers: 2));
        Assert.Equal(7u, image.Description.Resources.Levels);
        Assert.Equal(5u, image.Backing.MipLevels);

        // A view of a guest level past the host chain views the last host level.
        var view = image.GetOrCreateView(ImageViewDescription.Default with { Format = Format.R8G8B8A8Unorm, BaseLevel = 6 });
        Assert.NotEqual(0UL, view.Handle);
        Assert.Equal(view, image.GetOrCreateView(ImageViewDescription.Default with { Format = Format.R8G8B8A8Unorm, BaseLevel = 4 }));
        var all = image.GetOrCreateView(ImageViewDescription.Default with
        {
            Format = Format.R8G8B8A8Unorm,
            Type = ImageViewType.Type2DArray,
            LevelCount = 7,
            LayerCount = 2,
        });
        Assert.NotEqual(0UL, all.Handle);
        harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(GuestPixelFormat.Bc1UNorm, Format.BC1RgbaUnormBlock, Format.R32G32Uint, 8u)]
    [InlineData(GuestPixelFormat.Bc7UNorm, Format.BC7UnormBlock, Format.R32G32B32A32Uint, 16u)]
    public void GetOrCreateView_CompressedImageSupportsIntegerStorageView(
        GuestPixelFormat guestFormat, Format imageFormat, Format storageFormat, uint blockBytes)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var description = Color2D(64, 64, levels: 2) with
        {
            GuestFormat = guestFormat,
            PixelFormat = imageFormat,
            BytesPerBlock = blockBytes,
        };
        var image = harness.CreateImage(description);
        var storageFeatures = _vulkan.DeviceInfo.GetFormatProperties(storageFormat).OptimalTilingFeatures;
        var supportsStorage = (storageFeatures & FormatFeatureFlags.StorageImageBit) != 0 &&
            _vulkan.DeviceInfo.TryGetImageFormatProperties(imageFormat, ImageType.Type2D, ImageTiling.Optimal,
                image.Backing.Usage | ImageUsageFlags.StorageBit, image.Backing.Flags, out var properties) &&
            (properties.SampleCounts & SampleCountFlags.Count1Bit) != 0;
        Assert.Equal(supportsStorage, (image.Backing.Usage & ImageUsageFlags.StorageBit) != 0);
        var sampled = image.GetOrCreateView(ImageViewDescription.Default with { Format = imageFormat });
        Assert.NotEqual(0UL, sampled.Handle);
        var storageRequest = ImageViewDescription.Default with
        {
            Format = storageFormat,
            Usage = ImageUsageFlags.StorageBit,
        };
        if (!supportsStorage)
        {
            using var fatal = new FatalScope();
            Assert.Throws<SchedulerFatalException>(() => image.GetOrCreateView(storageRequest));
            harness.AssertNoValidationMessages();
            return;
        }
        var storage = image.GetOrCreateView(storageRequest);
        Assert.NotEqual(0UL, storage.Handle);
        Assert.NotEqual(sampled, storage);
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void GetOrCreateView_ConcurrentRequestsPublishOnlyOneView()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(Color2D(64, 64));
        var request = ImageViewDescription.Default with { Format = Format.R8G8B8A8Unorm };
        var handles = new ulong[64];
        Parallel.For(0, handles.Length, index => handles[index] = image.GetOrCreateView(request).Handle);
        Assert.NotEqual(0UL, handles[0]);
        Assert.All(handles, handle => Assert.Equal(handles[0], handle));
        Assert.Single(image.Views);
    }

    [Fact]
    public async Task GetOrCreateView_CachedLookupDoesNotWaitForTheCreationGate()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(Color2D(64, 64));
        var request = ImageViewDescription.Default with { Format = Format.R8G8B8A8Unorm };
        var expected = image.GetOrCreateView(request);
        Task<ImageView> lookup;
        bool completed;
        lock (image.Views)
        {
            lookup = Task.Run(() => image.GetOrCreateView(request));
            completed = SpinWait.SpinUntil(() => lookup.IsCompleted, TimeSpan.FromSeconds(2));
        }
        Assert.Equal(expected, await lookup.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(completed);
    }

    [Fact]
    public void GetOrCreateView_NormalizesAndCachesViews()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(Color2D(64, 64, levels: 2, layers: 2));
        var request = ImageViewDescription.Default with { Format = Format.R8G8B8A8Unorm, Type = ImageViewType.Type2DArray, LayerCount = 2 };
        var view = image.GetOrCreateView(request);
        Assert.NotEqual(0UL, view.Handle);
        Assert.Equal(view, image.GetOrCreateView(request));
        Assert.Equal(view, image.GetOrCreateView(request with { Usage = ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit }));
        Assert.Single(image.Views);
        Assert.NotEqual(view, image.GetOrCreateView(request with { Usage = ImageUsageFlags.StorageBit }));
        Assert.NotEqual(view, image.GetOrCreateView(request with { Format = Format.B8G8R8A8Srgb }));
        Assert.Equal(3, image.Views.Count);

        Assert.Throws<SchedulerFatalException>(() => image.GetOrCreateView(request with { Format = Format.R16G16B16A16Sfloat }));
        Assert.Throws<SchedulerFatalException>(() => image.GetOrCreateView(request with { LevelCount = 3 }));
        Assert.Throws<SchedulerFatalException>(() => image.GetOrCreateView(request with { BaseLayer = 2 }));
        Assert.Throws<SchedulerFatalException>(() => image.GetOrCreateView(request with { Aspect = ImageAspectFlags.DepthBit }));
        var typeFailure = Assert.Throws<SchedulerFatalException>(() => image.GetOrCreateView(request with { Type = ImageViewType.Type3D }));
        Assert.Contains("typeValid=False", typeFailure.Message);
        Assert.Contains("exists=True", typeFailure.Message);
        Assert.Contains($"address=0x{image.Description.Data.Address:X16}", typeFailure.Message);
        Assert.Contains($"image=0x{image.Backing.Handle.Handle:X16}", typeFailure.Message);
        Assert.Contains($"imageType={(int)image.Backing.ImageType}", typeFailure.Message);
        var mappingFailure = Assert.Throws<SchedulerFatalException>(() => image.GetOrCreateView(request with
        {
            Mapping = new ComponentMapping((ComponentSwizzle)255, ComponentSwizzle.Identity, ComponentSwizzle.Identity, ComponentSwizzle.Identity),
        }));
        Assert.Contains("mapping=255,0,0,0", mappingFailure.Message);
        Assert.Contains("mappingValid=False", mappingFailure.Message);
        Assert.Contains("usageValid=True", mappingFailure.Message);
        Assert.All(fatal.Messages, message => Assert.Contains("image view is invalid", message));

        var depth = harness.CreateImage(Color2D(16, 16, format: Format.D32Sfloat));
        var depthRequest = ImageViewDescription.Default with { Format = Format.R32Sfloat, Aspect = ImageAspectFlags.ColorBit };
        var depthView = depth.GetOrCreateView(depthRequest, out var actualDepthView);
        var cached = Assert.Single(depth.Views);
        Assert.Equal((Format.D32Sfloat, ImageAspectFlags.DepthBit), (cached.Description.Format, cached.Description.Aspect));
        Assert.Equal(depthView, cached.View);
        Assert.Equal(cached.Description, actualDepthView);
        Assert.Equal(depthView, depth.GetOrCreateView(depthRequest, out var reusedDepthView));
        Assert.Equal(actualDepthView, reusedDepthView);
        // A stencil plane holds no encoded values.
        var stencil = harness.CreateImage(Color2D(16, 16, format: Format.D32SfloatS8Uint));
        var stencilView = stencil.GetOrCreateView(ImageViewDescription.Default with { Format = Format.R8Unorm });
        Assert.Equal(stencilView, stencil.GetOrCreateView(ImageViewDescription.Default with { Format = Format.R8Srgb }));

        var volume = harness.CreateImage(Volume(16, 16, 8));
        var slice = volume.GetOrCreateView(ImageViewDescription.Default with { Format = Format.R8G8B8A8Unorm, Type = ImageViewType.Type2DArray, BaseLayer = 2, LayerCount = 4 });
        Assert.NotEqual(0UL, slice.Handle);
        Assert.Throws<SchedulerFatalException>(() => volume.GetOrCreateView(ImageViewDescription.Default with { Format = Format.R8G8B8A8Unorm, Type = ImageViewType.Type2DArray, BaseLayer = 2, LayerCount = 8 }));
        harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(32u, 16u, 1u, 1u, false)]
    [InlineData(32u, 32u, 3u, 1u, false)]
    [InlineData(16u, 16u, 1u, 4u, false)]
    [InlineData(16u, 16u, 2u, 3u, false)]
    [InlineData(16u, 16u, 1u, 6u, true)]
    public void UploadAndDownload_RoundTripEverySubresource(uint width, uint height, uint levels, uint depth, bool volume)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var description = volume ? Volume(width, height, depth) : Color2D(width, height, levels, depth);
        var image = harness.CreateImage(description);
        var bytes = ImageTestHarness.WholeImageBytes(description);
        var copies = ImageTestHarness.WholeImageCopies(description, 0);
        var pattern = ImageTestHarness.Pattern((int)bytes, 11);
        harness.UploadImage(image, pattern, copies);
        Assert.Equal(new ImageAccessState(PipelineStageFlags.TransferBit | PipelineStageFlags.AllGraphicsBit | PipelineStageFlags.ComputeShaderBit, AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit, ImageLayout.General), image.Backing.State);
        Assert.Equal(pattern, harness.ReadImage(image, copies, bytes));
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void Packed1555TransfersPreserveEveryGuestWord()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var words = RegisterWords.Texture(ArrayBackedSpace.Base, GuestPixelFormat.Bits5_5_5_1UNorm, 256, 256);
        var description = ImageRequestBuilders.Texture(words, new ShaderImageShape(false, false, false, false, TextureNumericClass.Float)).Request.Description;
        Assert.Equal(2u, description.BytesPerBlock);
        var data = new byte[256 * 256 * 2];
        for (var word = 0; word <= ushort.MaxValue; word++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(word * 2), (ushort)word);
        }

        // Copy between the former texture backing and the backing selected by the current descriptor.
        var source = harness.CreateImage(description);
        var destination = harness.CreateImage(description with { PixelFormat = Format.R5G5B5A1UnormPack16 });
        var copies = ImageTestHarness.WholeImageCopies(description, 0);
        harness.UploadImage(source, data, copies);
        Assert.Equal(data, harness.ReadImage(source, copies, (ulong)data.Length));
        harness.Run(() => destination.CopyFrom(source));
        Assert.Equal(data, harness.ReadImage(destination, copies, (ulong)data.Length));
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void CopyFrom_KeepsTheLastBlockOfALowCompressedLevel()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var blocks = Color2D(4, 2, levels: 3, format: Format.R16G16B16A16Uint) with { BytesPerBlock = 8 };
        var source = harness.CreateImage(blocks);
        var pattern = ImageTestHarness.Pattern((int)ImageTestHarness.WholeImageBytes(blocks), 13);
        harness.UploadImage(source, pattern, ImageTestHarness.WholeImageCopies(blocks, 0));
        var destination = harness.CreateImage(Color2D(16, 8, levels: 3, format: Format.BC1RgbaSrgbBlock) with { BytesPerBlock = 8, GuestFormat = GuestPixelFormat.Bc1Srgb });
        harness.Run(() => destination.CopyFrom(source));

        // The level of 4 by 2 texels holds one whole block.
        var last = new BufferImageCopy { ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 2, 0, 1), ImageExtent = new Extent3D(4, 2, 1) };
        Assert.Equal(pattern[^8..], harness.ReadImage(destination, [last], 8));
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void Copies_CrossImageTypesAndFormats()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var arrayDescription = Color2D(16, 16, levels: 2, layers: 4);
        var arrayBytes = ImageTestHarness.WholeImageBytes(arrayDescription);
        var arrayCopies = ImageTestHarness.WholeImageCopies(arrayDescription, 0);
        var pattern = ImageTestHarness.Pattern((int)arrayBytes, 3);
        var source = harness.CreateImage(arrayDescription);
        harness.UploadImage(source, pattern, arrayCopies);

        var arrayCopy = harness.CreateImage(arrayDescription);
        harness.Run(() => arrayCopy.CopyFrom(source));
        Assert.Equal(pattern, harness.ReadImage(arrayCopy, arrayCopies, arrayBytes));

        var volumeDescription = Volume(16, 16, 4);
        var volume = harness.CreateImage(volumeDescription);
        harness.Run(() => volume.CopyFrom(source));
        var volumeCopies = ImageTestHarness.WholeImageCopies(volumeDescription, 0);
        Assert.Equal(pattern[..(16 * 16 * 4 * 4)], harness.ReadImage(volume, volumeCopies, ImageTestHarness.WholeImageBytes(volumeDescription)));

        var back = harness.CreateImage(Color2D(16, 16, layers: 4));
        harness.Run(() => back.CopyFrom(volume));
        var backCopies = ImageTestHarness.WholeImageCopies(back.Description, 0);
        Assert.Equal(pattern[..(16 * 16 * 4 * 4)], harness.ReadImage(back, backCopies, 16 * 16 * 4 * 4));

        var uintDescription = Color2D(16, 16, levels: 2, layers: 4, format: Format.R32Uint);
        var reinterpreted = harness.CreateImage(uintDescription);
        harness.Run(() => reinterpreted.CopyThroughBuffer(source, harness.CreateDeviceLocalBuffer(16 * 4 * 3)));
        Assert.Equal(pattern, harness.ReadImage(reinterpreted, arrayCopies, arrayBytes));

        var mipSource = harness.CreateImage(Color2D(8, 8, layers: 4));
        var mipPattern = ImageTestHarness.Pattern(8 * 8 * 4 * 4, 5);
        harness.UploadImage(mipSource, mipPattern, ImageTestHarness.WholeImageCopies(mipSource.Description, 0));
        harness.Run(() => arrayCopy.CopyMipFrom(mipSource, 1, 0));
        var afterMip = harness.ReadImage(arrayCopy, arrayCopies, arrayBytes);
        Assert.Equal(pattern[..(16 * 16 * 4 * 4)], afterMip[..(16 * 16 * 4 * 4)]);
        Assert.Equal(mipPattern, afterMip[(16 * 16 * 4 * 4)..]);
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public unsafe void ResolveFrom_CopiesSingleSampleAndResolvesMultisample()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new ImageTestHarness(_vulkan);
        var description = Color2D(8, 8);
        var source = harness.CreateImage(description);
        var pattern = ImageTestHarness.Pattern(8 * 8 * 4, 9);
        var copies = ImageTestHarness.WholeImageCopies(description, 0);
        harness.UploadImage(source, pattern, copies);
        var destination = harness.CreateImage(description with { PixelFormat = Format.B8G8R8A8Unorm });
        harness.Run(() => destination.ResolveFrom(source, SubresourceRange.First, SubresourceRange.First));
        Assert.Equal(pattern, harness.ReadImage(destination, copies, 8 * 8 * 4));

        var multisampled = description;
        multisampled.Samples = 4;
        var samples = harness.CreateImage(multisampled);
        harness.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            samples.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue { Float32_0 = 1.0f, Float32_1 = 0.25f, Float32_2 = 0.0f, Float32_3 = 1.0f };
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            harness.Vk.CmdClearColorImage(command, samples.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        var resolved = harness.CreateImage(description);
        harness.Run(() => resolved.ResolveFrom(samples, SubresourceRange.First, SubresourceRange.First));
        var resolvedBytes = harness.ReadImage(resolved, copies, 8 * 8 * 4);
        Assert.All(Enumerable.Range(0, 64), texel => Assert.Equal(new byte[] { 255, 64, 0, 255 }, resolvedBytes[(texel * 4)..(texel * 4 + 4)]));

        harness.Run(() => Assert.Throws<SchedulerFatalException>(() => samples.ResolveFrom(source, SubresourceRange.First, SubresourceRange.First)));
        harness.Run(() => Assert.Throws<SchedulerFatalException>(() => resolved.ResolveFrom(source, new SubresourceRange(1, 1, 0, 1), SubresourceRange.First)));
        Assert.Contains(fatal.Messages, message => message.Contains("resolve subresources are invalid"));
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void Disposal_ReturnsTheAllocationCounterToItsBaseline()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var baseline = harness.Device.LiveAllocations;
        var image = harness.CreateImage(Color2D(64, 64, levels: 2, layers: 2));
        Assert.Equal(baseline + 1, harness.Device.LiveAllocations);
        Assert.True(harness.Device.PeakAllocations >= baseline + 1);
        Assert.True(image.Backing.AllocationSize >= 64 * 64 * 4 * 2);
        image.Dispose();
        Assert.Equal(baseline, harness.Device.LiveAllocations);
        Assert.False(image.Backing.Exists);
        harness.AssertNoValidationMessages();
    }
}
