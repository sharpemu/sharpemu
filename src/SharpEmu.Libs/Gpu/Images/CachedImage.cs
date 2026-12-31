// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.IO.Hashing;
using SharpEmu.HLE;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

public readonly record struct ImageAccessState(PipelineStageFlags Stage, AccessFlags Access, ImageLayout Layout, bool Guest = false)
{
    public const AccessFlags GuestStorageAccess = AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit;

    public const AccessFlags AttachmentAccess =
        AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit |
        AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit;

    private const AccessFlags WriteAccess = AccessFlags.TransferWriteBit | AccessFlags.ShaderWriteBit | AccessFlags.MemoryWriteBit |
                                            AccessFlags.HostWriteBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.DepthStencilAttachmentWriteBit;

    public static ImageAccessState Initial => new(PipelineStageFlags.AllCommandsBit, AccessFlags.None, ImageLayout.Undefined);

    public static readonly ThreadCounter Barriers = new();
    public static readonly ThreadCounter BarriersElided = new();

    public bool RepeatsGuestStorageAccess(AccessFlags access, bool guest) =>
        guest && Guest && access == GuestStorageAccess && Access == access && Layout == ImageLayout.General;

    public static bool OnlyReadsOutsideAttachments(AccessFlags access) => (access & (WriteAccess | AttachmentAccess)) == 0;

    public bool ReadsAfterRead(AccessFlags access) =>
        Layout == ImageLayout.General && OnlyReadsOutsideAttachments(Access) && OnlyReadsOutsideAttachments(access);

    // A sampled attachment can need just the attachment read on the next draw.
    internal bool CoversRead(AccessFlags access, PipelineStageFlags stage) =>
        Layout == ImageLayout.General && access != 0 && (Access & WriteAccess) == 0 && (access & ~Access) == 0 && (stage & ~Stage) == 0;

    public bool RepeatsAttachmentAccess(AccessFlags access) =>
        Layout == ImageLayout.General && Access == access && access != 0 && (access & ~AttachmentAccess) == 0;

    // set only by depth-target accesses that name their aspects: the aspects
    // shaders sampled and attachments wrote since the barrier that began this state. An access that does not name them
    // clears them.
    public bool AspectsKnown { get; init; }

    public ImageAspectFlags SampledAspects { get; init; }

    public ImageAspectFlags WrittenAspects { get; init; }

    public ImageAccessState WithoutAspects() => this with { AspectsKnown = false, SampledAspects = 0, WrittenAspects = 0 };

    internal bool SamplesWithoutBarrier =>
        Layout == ImageLayout.General && !AspectsKnown && (Access & AccessFlags.ShaderReadBit) != 0 && OnlyReadsOutsideAttachments(Access);
}

public struct ImageUses
{
    public bool Texture;
    public bool Storage;
    public bool RenderTarget;
    public bool DepthTarget;
    public bool VideoOut;
}

public struct ImageBindingState
{
    public bool IsBound;
    public bool IsTarget;
    public bool NeedsRebind;
    public bool ForceGeneral;
    public bool ShaderWrite;
}

public readonly record struct CachedImageView(ImageViewDescription Description, ImageView View);

// The host image behind a cached guest image and its per-subresource access state.
public sealed class ImageBacking
{
    public Format Format = Format.Undefined;
    public ImageType ImageType = ImageType.Type2D;
    public Extent3D Extent = new(1, 1, 1);
    public uint GuestPitch;
    public uint Layers = 1;
    public uint MipLevels = 1;
    public uint Samples = 1;
    public ImageUsageFlags Usage;
    public ImageCreateFlags Flags;
    public Image Handle;
    public ImageAccessState State = ImageAccessState.Initial;
    public List<ImageAccessState>? SubresourceStates;
    public DeviceMemory Memory;
    internal ImageMemoryChunks.Block? Block;
    public ulong AllocationSize;
    internal uint MemoryHeap = uint.MaxValue;
    internal GpuResidency.Entry? Residency;
    public bool InSystemMemory;

    public bool Exists => Handle.Handle != 0;
}

// One guest image resident on the host: description, backing, views and ownership flags.
public sealed unsafe partial class CachedImage : IDisposable
{
    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    private readonly IGuestBackedSpace _guestBacking;
    private readonly ImageBackingPool? _pool;
    private bool _discardBacking;
    private ImageBackingPool.Key _poolKey;
    private ulong _maybeCpuHash;
    private bool _cpuDirty;
    private bool _maybeCpuDirty;
    private bool _maybeHashValid;
    private bool _gpuModified;
    private bool _bufferModified;
    private bool _bufferHoldsGpuContents;
    private SurfaceMetadata? _metadataRegistration;

    public ImageDescription Description;

    // The images of every size a surface had in the same memory share its registration.
    internal SurfaceMetadata? MetadataRegistration
    {
        get => _metadataRegistration;
        set
        {
            if (value != null) value.ImageCount++;
            if (_metadataRegistration != null) _metadataRegistration.ImageCount--;
            _metadataRegistration = value;
        }
    }

    public readonly ImageBacking Backing = new();
    public readonly List<CachedImageView> Views = new();
    private CachedImageView[] _viewSnapshot = [];
    public ImageUses Uses;
    public ImageBindingState Binding;

    // Set while descriptor set 1 holds a view of this image: told when its layout, contents or registration change.
    public Action<CachedImage>? HeapChanged;
    // Set when the image is deleted while descriptor set 1 still holds its view; frees the slot after the current tick.
    // The heap runs it once it has rewritten the last element that names the image.
    public Action? DeferredErase;
    // Counts backing exchanges: a view made before one belongs to the backing the exchange retired.
    internal int BackingGeneration;
    // Set when an exchange retires a backing while descriptor set 1 still holds a view of it; frees that backing after the
    // current tick. The heap runs it once every element that names the image holds a view of the new backing.
    internal Action? DeferredBackingRelease;
    public bool Registered;
    internal GuestImageCache? RegistrationCache;
    internal ResourceSlotIdentifier RegistrationSlot;
    public uint QueryEpoch;
    public ulong WatchBegin;
    public ulong WatchEnd;
    public ResourceSlotIdentifier DepthOwner;
    public ulong LastAccessTick;
    // The submission tick of the last GPU write that advanced the write order; 0 before one.
    public ulong GpuWriteTick;
    internal int GuestUploadCount;
    public int RecencyEntryIndex;
    // The frame of the use before the last one (collection ticks), or ulong.MaxValue for none. An image used in each of the
    // two frames before the current one is a recurring alias, which an overlapping request keeps registered.
    public ulong PreviousUseTick = ulong.MaxValue;
    // The budget moved the unused image to system memory; its next use brings it back.
    internal bool MovedOutIdle;
    public bool Parked;
    public ulong ParkedTick;
    public long ParkedAtMilliseconds;

    // The image of the other dimensional type (1D or 2D) over the same single-row memory. Both are kept while they hold the
    // same contents; a GPU write to either leaves the other stale, and the cache replaces the stale one on its next lookup.
    public CachedImage? DimensionTwin;
    public bool DimensionTwinStale;

    public CachedImage(GpuDeviceInfo device, SubmissionScheduler scheduler, IGuestBackedSpace guestBacking, in ImageDescription description,
        ImageBackingPool? pool = null, Action? reportAllocationFailure = null, bool multisampleStorage = false,
        bool deviceLocalOnly = false, bool systemMemoryOnly = false)
        : this(device, scheduler, guestBacking, description, pool, reportAllocationFailure, null, multisampleStorage, deviceLocalOnly, systemMemoryOnly)
    {
    }

    internal CachedImage(GpuDeviceInfo device, SubmissionScheduler scheduler, IGuestBackedSpace guestBacking, in ImageDescription description,
        ImageBackingPool? pool, Action? reportAllocationFailure, ImageMemoryChunks? chunks, bool multisampleStorage = false,
        bool deviceLocalOnly = false, bool systemMemoryOnly = false)
    {
        _device = device;
        _scheduler = scheduler;
        _guestBacking = guestBacking;
        _pool = pool;
        Description = description;
        Description.Validate();
        _cpuDirty = !ImageDescription.IsEmptyRange(Description.Data) && Description.Metadata.Compression == DisplayCompression.Uncompressed;
        if (HoldsSeparateLayers(Description))
        {
            DirtyLayers = new LayerSet(Description.Resources.Layers);
            UnwatchedLayers = new LayerSet(Description.Resources.Layers);
            _drawnLayers = new LayerSet(Description.Resources.Layers);
            _overwrittenLayers = new LayerSet(Description.Resources.Layers);
        }

        if (Description.PixelFormat == Format.Undefined)
        {
            return;
        }

        var create = Configure(device, Description, multisampleStorage);
        Backing.Format = create.Format;
        Backing.ImageType = create.ImageType;
        Backing.Extent = create.Extent;
        Backing.GuestPitch = Description.Pitch;
        Backing.Layers = create.ArrayLayers;
        Backing.MipLevels = create.MipLevels;
        Backing.Samples = Description.Samples;
        Backing.Flags = create.Flags;
        Backing.Usage = create.Usage;

        _poolKey = ImageBackingPool.KeyOf(create);
        if (_pool is not null && _pool.TryTake(_poolKey, out Backing.Handle, out Backing.Memory, out Backing.AllocationSize, out Backing.MemoryHeap))
        {
            Backing.Residency = device.Residency?.Find(Backing.Memory);
            TouchResidency();
            return;
        }

        var vk = device.Vk;
        Backing.Handle = CreateHandle(create, reportAllocationFailure);
        if (chunks != null && !deviceLocalOnly && !systemMemoryOnly && TryPlace(chunks))
            return;
        // A failed bind leaves the image in an indeterminate state.
        if (Backing.Handle.Handle == 0)
            Backing.Handle = CreateHandle(create, reportAllocationFailure);

        vk.GetImageMemoryRequirements(device.Device, Backing.Handle, out var requirements);
        // The allocation belongs to this image alone. Unless it says so, vkBindImageMemory can wait for the card with a depth image.
        var dedicated = new MemoryDedicatedAllocateInfo { SType = StructureType.MemoryDedicatedAllocateInfo, Image = Backing.Handle };
        var allocateInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            PNext = &dedicated,
            AllocationSize = requirements.Size,
        };
        var allocated = Result.ErrorOutOfDeviceMemory;
        var allocationAttempted = false;
        // Device-local memory first. When it is exhausted, any other type the image allows: system memory the device reads
        // over the bus is slow but keeps the run going, as GpuBuffer.RankMemoryTypes does for buffers.
        var lastPass = deviceLocalOnly ? 1 : 0;
        for (var deviceLocalPass = systemMemoryOnly ? 0 : 1; deviceLocalPass >= lastPass && allocated != Result.Success; deviceLocalPass--)
        {
            for (uint index = 0; index < device.MemoryTypeCount; index++)
            {
                var deviceLocal = (device.GetMemoryTypeFlags(index) & MemoryPropertyFlags.DeviceLocalBit) != 0;
                if ((requirements.MemoryTypeBits & (1u << (int)index)) == 0 || deviceLocal != (deviceLocalPass == 1))
                {
                    continue;
                }

                allocateInfo.MemoryTypeIndex = index;
                allocationAttempted = true;
                allocated = device.AllocateMemory(allocateInfo, out Backing.Memory, GpuResidency.Role.Texture);
                if (allocated == Result.Success)
                {
                    Backing.MemoryHeap = device.GetMemoryHeapIndex(index);
                    if (!deviceLocal)
                    {
                        Backing.InSystemMemory = true;
                        if (!systemMemoryOnly)
                        {
                            device.NoteDeviceLocalExhausted();
                            ReportSystemMemoryImage(create, requirements.Size, index);
                        }
                    }

                    break;
                }
            }
        }

        if ((deviceLocalOnly || systemMemoryOnly) && allocated != Result.Success)
        {
            vk.DestroyImage(device.Device, Backing.Handle, null);
            Backing.Handle = default;
            Backing.Memory = default;
            return;
        }

        var bindingResult = allocated == Result.Success
            ? vk.BindImageMemory(device.Device, Backing.Handle, Backing.Memory, 0)
            : allocated;
        if (bindingResult != Result.Success)
        {
            vk.DestroyImage(device.Device, Backing.Handle, null);
            device.FreeMemory(Backing.Memory);
            Backing.Handle = default;
            Backing.Memory = default;
            reportAllocationFailure?.Invoke();
            throw CreateFailure(create, !allocationAttempted ? "select_memory_type" :
                allocated != Result.Success ? "vkAllocateMemory" : "vkBindImageMemory",
                bindingResult, requirements.Size, requirements.MemoryTypeBits);
        }

        Backing.AllocationSize = requirements.Size;
        Backing.Residency = device.Residency?.Find(Backing.Memory);
    }

    private Image CreateHandle(ImageCreateInfo create, Action? reportAllocationFailure)
    {
        var result = _device.Vk.CreateImage(_device.Device, &create, null, out var image);
        if (result == Result.Success) return image;
        reportAllocationFailure?.Invoke();
        throw CreateFailure(create, "vkCreateImage", result);
    }

    private bool TryPlace(ImageMemoryChunks chunks)
    {
        var query = new ImageMemoryRequirementsInfo2 { SType = StructureType.ImageMemoryRequirementsInfo2, Image = Backing.Handle };
        var dedicated = new MemoryDedicatedRequirements { SType = StructureType.MemoryDedicatedRequirements };
        var result = new MemoryRequirements2 { SType = StructureType.MemoryRequirements2, PNext = &dedicated };
        _device.Vk.GetImageMemoryRequirements2(_device.Device, &query, &result);
        var requirements = result.MemoryRequirements;
        if (!ImageMemoryChunks.CanPlace(requirements.Size, dedicated)) return false;

        for (uint type = 0; type < _device.MemoryTypeCount; type++)
        {
            if ((requirements.MemoryTypeBits & (1u << (int)type)) == 0 ||
                (_device.GetMemoryTypeFlags(type) & MemoryPropertyFlags.DeviceLocalBit) == 0) continue;
            if (!chunks.TryTake(type, requirements, out var block)) return false;
            if (_device.Vk.BindImageMemory(_device.Device, Backing.Handle, block.Chunk.Memory, block.Offset) != Result.Success)
            {
                _device.Vk.DestroyImage(_device.Device, Backing.Handle, null);
                Backing.Handle = default;
                block.Release(keepWarm: false);
                return false;
            }
            Backing.Block = block;
            Backing.Memory = block.Chunk.Memory;
            Backing.MemoryHeap = _device.GetMemoryHeapIndex(type);
            Backing.AllocationSize = requirements.Size;
            Backing.Residency = _device.Residency?.Find(Backing.Memory);
            TouchResidency();
            return true;
        }
        return false;
    }

    internal void TouchResidency() => Backing.Residency?.Use(Backing.Block != null ? GpuResidency.Role.Texture :
        Uses.DepthTarget || (Description.IsDepth && IsGpuModified)
        ? GpuResidency.Role.Depth : Uses.RenderTarget ? GpuResidency.Role.Color :
        IsGpuModified ? GpuResidency.Role.WrittenImage : GpuResidency.Role.Texture);

    private static int _systemMemoryImageReports;

    private static void ReportSystemMemoryImage(in ImageCreateInfo create, ulong size, uint memoryType)
    {
        if (Interlocked.Increment(ref _systemMemoryImageReports) <= 16)
        {
            Console.Error.WriteLine(
                $"[GPU][WARN] Device-local memory is exhausted; the image is in system memory: extent={create.Extent.Width}x" +
                $"{create.Extent.Height}x{create.Extent.Depth} format={create.Format} layers={create.ArrayLayers} " +
                $"levels={create.MipLevels} bytes={size} memory_type={memoryType}");
        }
    }

    private static Exception CreateFailure(in ImageCreateInfo create, string operation, Result result,
        ulong allocationSize = 0, uint memoryTypeBits = 0) =>
        SubmissionScheduler.Fatal(
            $"The image could not be created: operation={operation} result={result} result_code={(int)result} " +
            $"extent={create.Extent.Width}x{create.Extent.Height}x{create.Extent.Depth} format={create.Format}({(int)create.Format}) " +
            $"layers={create.ArrayLayers} levels={create.MipLevels} usage=0x{(uint)create.Usage:X} flags=0x{(uint)create.Flags:X} " +
            $"samples={create.Samples} allocation_bytes={allocationSize} memory_type_bits=0x{memoryTypeBits:X}.");

    // How the image of a description is made. The record of a heap can describe one that the device does not make.
    internal static ImageCreateInfo Configure(GpuDeviceInfo device, in ImageDescription description, bool multisampleStorage = false)
    {
        var type = HostImageType(description.Type);
        var create = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            Flags = CreateFlags(description),
            ImageType = type,
            Extent = description.HostExtent,
            MipLevels = Math.Min(description.Resources.Levels, MipChainLevels(type, description.HostExtent)),
            ArrayLayers = description.IsVolume ? 1 : description.Resources.Layers,
            Format = description.PixelFormat,
            Tiling = HostTiling(description),
            InitialLayout = ImageAccessState.Initial.Layout,
            Usage = UsageFlags(device, description, multisampleStorage),
            SharingMode = SharingMode.Exclusive,
            Samples = ImageDescription.VulkanSampleCount(description.Samples),
        };
        return TrySelectSupportedImageConfiguration(device, ref create) ? create : throw ImageRequestBuilders.InvalidDescriptor(
            $"The device makes no such image: format={(int)create.Format} type={(int)create.ImageType} usage=0x{(uint)create.Usage:x} flags=0x{(uint)create.Flags:x} samples={create.Samples} " +
            $"extent={create.Extent.Width}x{create.Extent.Height}x{create.Extent.Depth} levels={create.MipLevels} layers={create.ArrayLayers}.");
    }

    internal static bool TrySelectSupportedImageConfiguration(IImageFormatSupport device, ref ImageCreateInfo configuration)
    {
        static bool SupportsImageConfiguration(IImageFormatSupport device, in ImageCreateInfo configuration) =>
            device.TryGetImageFormatProperties(configuration.Format, configuration.ImageType, configuration.Tiling, configuration.Usage, configuration.Flags, out var properties) &&
            (properties.SampleCounts & configuration.Samples) != 0 && configuration.ArrayLayers <= properties.MaxArrayLayers &&
            configuration.MipLevels <= properties.MaxMipLevels && configuration.Extent.Width <= properties.MaxExtent.Width &&
            configuration.Extent.Height <= properties.MaxExtent.Height && configuration.Extent.Depth <= properties.MaxExtent.Depth;

        if (SupportsImageConfiguration(device, configuration))
        {
            return true;
        }

        // Some drivers (AMDVLK) refuse storage usage on block-compressed images even
        // with extended usage. Storage writes to such an image go through an
        // uncompressed replacement instead (GuestImageCache.ReplaceCompressedForStorage).
        if ((configuration.Flags & ImageCreateFlags.CreateBlockTexelViewCompatibleBit) != 0 &&
            (configuration.Usage & ImageUsageFlags.StorageBit) != 0)
        {
            var withoutStorage = configuration;
            withoutStorage.Usage &= ~ImageUsageFlags.StorageBit;
            if (SupportsImageConfiguration(device, withoutStorage))
            {
                configuration = withoutStorage;
                return true;
            }
        }

        return false;
    }

    // Vulkan allows only the levels of the extent's full mip chain. An uncompressed view of a block-compressed
    // image keeps the compressed image's level count but measures its extent in blocks, so its last levels
    // (smaller than one block) have no host level; copying into them wrote past the image's memory.
    internal static uint MipChainLevels(ImageType type, in Extent3D extent)
    {
        var largest = Math.Max(extent.Width, extent.Height);
        if (type == ImageType.Type3D)
        {
            largest = Math.Max(largest, extent.Depth);
        }

        return (uint)(32 - System.Numerics.BitOperations.LeadingZeroCount(Math.Max(largest, 1u)));
    }

    private static ImageType HostImageType(GuestImageType type) => type switch
    {
        GuestImageType.Color1D => ImageType.Type1D,
        GuestImageType.Color3D => ImageType.Type3D,
        GuestImageType.Color2D => ImageType.Type2D,
        _ => throw SubmissionScheduler.Fatal($"The image type is not a base type: type={(uint)type}."),
    };

    private static ImageCreateFlags CreateFlags(in ImageDescription description)
    {
        ImageCreateFlags flags = 0;
        if (DepthFormatRule.AspectTransferFormat(description.PixelFormat) == Format.Undefined)
        {
            flags |= ImageCreateFlags.CreateMutableFormatBit | ImageCreateFlags.CreateExtendedUsageBit;
            if (GuestPixelFormats.BlockCompressedBytes(description.GuestFormat) != 0)
            {
                flags |= ImageCreateFlags.CreateBlockTexelViewCompatibleBit;
            }
        }

        if (description.IsVolume)
        {
            flags |= ImageCreateFlags.Create2DArrayCompatibleBit;
        }
        else if (description.Type == GuestImageType.Color2D &&
                 description.Samples == 1 &&
                 description.Extent.Depth == 1 &&
                 description.Extent.Width == description.Extent.Height &&
                 description.Resources.Layers >= 6)
        {
            flags |= ImageCreateFlags.CreateCubeCompatibleBit;
        }

        return flags;
    }

    // Devices sample 96-bit texels from linear images only, as the guest does.
    private static ImageTiling HostTiling(in ImageDescription description) =>
        description.BytesPerBlock == 12 ? ImageTiling.Linear : ImageTiling.Optimal;

    private static ImageUsageFlags UsageFlags(GpuDeviceInfo device, in ImageDescription description, bool multisampleStorage)
    {
        var properties = device.GetFormatProperties(description.PixelFormat);
        var features = HostTiling(description) == ImageTiling.Linear ? properties.LinearTilingFeatures : properties.OptimalTilingFeatures;
        var usage = ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit;
        if ((features & FormatFeatureFlags.SampledImageBit) != 0)
        {
            usage |= ImageUsageFlags.SampledBit;
        }

        if (DepthFormatRule.AspectTransferFormat(description.PixelFormat) != Format.Undefined)
        {
            return usage | ImageUsageFlags.DepthStencilAttachmentBit;
        }

        if ((features & FormatFeatureFlags.ColorAttachmentBit) != 0)
        {
            usage |= ImageUsageFlags.ColorAttachmentBit;
        }

        // Compressed images are written by compute shaders (GPU texture
        // encoders) through an uncompressed block view; with extended usage the
        // image may carry storage usage when that block view format supports it.
        // TrySelectSupportedImageConfiguration drops it again if the driver refuses.
        var storageFormat = GuestPixelFormats.BlockCompressedBytes(description.GuestFormat) != 0
            ? ViewFormatRules.BlockBytes(description.PixelFormat) switch
            {
                8 => Format.R32G32Uint,
                16 => Format.R32G32B32A32Uint,
                _ => Format.Undefined,
            }
            : ViewFormatRules.SrgbStorageFormat(description.PixelFormat);
        var storageFeatures = storageFormat == Format.Undefined ? features : device.GetFormatProperties(storageFormat).OptimalTilingFeatures;
        if ((storageFeatures & FormatFeatureFlags.StorageImageBit) == 0 &&
            ViewFormatRules.UintStorageFormat(description.PixelFormat) is var uintFormat and not Format.Undefined)
        {
            storageFeatures = device.GetFormatProperties(uintFormat).OptimalTilingFeatures;
        }

        // A multisampled image stores samples only on a device that can, and only when it is not a color target or
        // is a packed-color proxy that asks for it.
        var canStoreSamples = description.Samples == 1 || (device.StorageImageMultisampleSupported &&
            (multisampleStorage || (features & FormatFeatureFlags.ColorAttachmentBit) == 0));
        if (canStoreSamples && (storageFeatures & FormatFeatureFlags.StorageImageBit) != 0)
        {
            usage |= ImageUsageFlags.StorageBit;
        }

        return usage;
    }

    // This native R8 image holds the resolved stencil aspect saved when its depth target split.
    internal bool HoldsSplitStencil;

    // The target of the other kind kept apart over the same memory (GuestImageCache.KeepsTargetAliasApart).
    internal CachedImage? KeptAlias;

    // The stores through a color copy since the last depth or texture use (GuestImageCache.StoresThroughDepthCopy).
    internal int DepthStorageCopies;

    // For a stencil proxy: the owner depth's write sequence when its aspect was last downloaded into guest-side memory.
    public long StencilPublishedSequence;

    public void AssociateDepth(ResourceSlotIdentifier depthImage)
    {
        if (DepthOwner != depthImage)
        {
            StencilPublishedSequence = 0;
        }

        DepthOwner = depthImage;
    }

    public void DetachDepth()
    {
        DepthOwner = ResourceSlotIdentifier.Invalid;
        StencilPublishedSequence = 0;
    }

    internal ulong LastCpuWriteAddress { get; private set; }
    internal ulong LastCpuWriteSize { get; private set; }

    // A byte overlap makes the image definitely dirty; a page-only overlap makes it maybe dirty. Only
    // the range the image's levels occupy counts: a streamed texture's missing levels lie in memory
    // that neighbouring textures own, and their writes do not change it.
    public void InvalidateCpuWrite(ulong address, ulong size)
    {
        var held = Description.HeldGuestRange;
        if (GuestRangeOverlap.Bytes(held.Address, held.Size, address, size))
        {
            if (SharpEmu.Libs.VideoOut.RenderPhaseProfile.Enabled)
            {
                LastCpuWriteAddress = address;
                LastCpuWriteSize = size;
            }
            _cpuDirty = true;
            _maybeCpuDirty = false;
            _maybeHashValid = false;
            KeptLevelBytes = 0;
            DirtyLayers?.Clear();
        }
        else if (GuestRangeOverlap.Pages(held.Address, held.Size, address, size))
        {
            // A definitely dirty image is uploaded again whatever its hash says; a maybe-dirty mark on top of it
            // would send the next refresh down the hash path and skip that upload.
            if (!_cpuDirty)
            {
                _maybeCpuDirty = true;
            }

            DirtyLayers?.Clear();
        }
        else
        {
            return;
        }

        HeapChanged?.Invoke(this);
    }

    public bool IsCpuDirty => _cpuDirty || _maybeCpuDirty;

    public bool IsDefinitelyCpuDirty => _cpuDirty;

    public bool IsMaybeCpuDirty => _maybeCpuDirty;

    public void MarkMaybeCpuDirty()
    {
        if (!_cpuDirty)
        {
            _maybeCpuDirty = true;
        }

        DirtyLayers?.Clear();
        HeapChanged?.Invoke(this);
    }

    public bool NeedsMaybeCpuHash => _maybeCpuDirty && !_maybeHashValid;

    public void SetMaybeCpuHash(ulong hash)
    {
        if (!NeedsMaybeCpuHash)
        {
            throw SubmissionScheduler.Fatal("The image cannot initialize a maybe-dirty hash in its current state.");
        }

        _maybeCpuHash = hash;
        _maybeHashValid = true;
    }

    public bool ResolveMaybeCpuHash(ulong hash)
    {
        if (!_maybeCpuDirty || !_maybeHashValid || _cpuDirty)
        {
            throw SubmissionScheduler.Fatal("The image cannot resolve a maybe-dirty hash in its current state.");
        }

        _maybeCpuDirty = false;
        _maybeHashValid = false;
        _cpuDirty |= hash != _maybeCpuHash;
        return _cpuDirty;
    }

    public void RefreshComplete()
    {
        if (!IsCpuDirty)
        {
            throw SubmissionScheduler.Fatal("A clean image cannot complete a refresh.");
        }

        _cpuDirty = false;
        _maybeCpuDirty = false;
        _maybeHashValid = false;
        KeptLevelBytes = 0;
        DirtyLayers?.Clear();
        LastCpuWriteAddress = 0;
        LastCpuWriteSize = 0;
    }

    // Guest-byte hashes of each tile transfer piece at the last upload from guest memory; null
    // once the image holds anything else, so a refresh falls back to a full upload.
    private ulong[]? _guestPieceHashes;
    private GuestSpan _guestPieceRange;

    internal ulong[]? GuestPieceHashes => _guestPieceHashes != null && _guestPieceRange == Description.Data ? _guestPieceHashes : null;

    internal void SetGuestPieceHashes(ulong[]? hashes)
    {
        _guestPieceHashes = hashes;
        _guestPieceRange = Description.Data;
    }

    public bool IsGpuModified => _gpuModified;

    private static long _gpuWriteCounter;

    // The newest GPU write sequence handed out so far, to every image.
    internal static long CurrentGpuWriteSequence => Volatile.Read(ref _gpuWriteCounter);

    // Orders GPU writes between images; bumped whenever an acquire lets the GPU write this image.
    public long GpuWriteSequence { get; private set; }

    // For a copy of the source's contents that is to be as old as they are.
    internal void TakeWriteOrder(CachedImage source) =>
        (GpuWriteSequence, ContentSequence, GpuWriteTick) = (source.GpuWriteSequence, source.ContentSequence, source.GpuWriteTick);

    private ImageReadbackOwnership? _readbackOwnership;
    internal ImageReadbackOwnership ReadbackOwnership =>
        _readbackOwnership ??= new(Description.Data, GpuWriteSequence);

    // The write sequence of the mip tail block image last copied into this chain's tail mips.
    public long MergedTailSequence;

    // A raw buffer binding over the image may have written its bytes after the GPU last wrote the image.
    // The image keeps its contents, but they are no longer known to be newer than the buffer's.
    public bool RawWriteAfterGpuWrite { get; private set; }

    // The GPU write sequence at the last such write: only later writes replace what it may have changed.
    private long _rawWriteSequence;

    public void MarkRawWriteAfterGpuWrite()
    {
        RawWriteAfterGpuWrite = true;
        _rawWriteSequence = Interlocked.Read(ref _gpuWriteCounter);
    }

    private bool EveryLayerWrittenSinceRawWrite()
    {
        if (_layerWriteSequences is not { } written)
        {
            return GpuWriteSequence > _rawWriteSequence;
        }

        foreach (var sequence in written)
        {
            if (sequence <= _rawWriteSequence)
            {
                return false;
            }
        }

        return true;
    }

    public void MarkGpuModified() => MarkGpuModified(packedAttachment: false);

    public void MarkGpuModified(string by) => MarkGpuModified(packedAttachment: false, by: by);

    // A write of some layers (a target view's layers, a DCC clear of one layer) dates those layers alone. A bind that writes
    // nothing (a read-only depth test) keeps the write order (advanceOrder false).
    internal void MarkGpuModified(bool packedAttachment, uint firstLayer = 0, uint layerCount = uint.MaxValue, bool advanceOrder = true,
        string by = "other")
    {
        if (!packedAttachment) SyncedColor = null;
        _gpuModified = true;
        TouchResidency();
        // Of two dimension twins, the one written last holds the texture: the other is stale, this one no longer is.
        DimensionTwinStale = false;
        if (DimensionTwin is { } twin)
        {
            twin.DimensionTwinStale = true;
        }

        _bufferHoldsGpuContents = false;
        if (advanceOrder)
        {
            var before = GpuWriteSequence;
            GpuWriteSequence = Interlocked.Increment(ref _gpuWriteCounter);
            ContentSequence = GpuWriteSequence;
            NoteWriter();
            NoteLayerWrite(before, firstLayer, layerCount);
            if (RawWriteAfterGpuWrite && EveryLayerWrittenSinceRawWrite())
            {
                RawWriteAfterGpuWrite = false;
            }
        }

        _readbackOwnership = null;
        _guestPieceHashes = null;
        HeapChanged?.Invoke(this);
    }

    // The GPU write sequence of each layer (array layer, or depth slice of a volume), from the first write that covered only
    // some of them; until then GpuWriteSequence dates every layer. A DCC fast clear of one layer compares that layer's writes
    // with its keys (GuestImageCache.MaterializeDccClear).
    private long[]? _layerWriteSequences;

    internal long LayerWriteSequence(uint layer) =>
        _layerWriteSequences is { } written && layer < (uint)written.Length ? written[layer] : GpuWriteSequence;

    private void NoteLayerWrite(long before, uint first, uint count)
    {
        var layers = Description.IsVolume ? Description.Extent.Depth : Description.Resources.Layers;
        if (layers <= 1 || first >= layers || count == 0 || (first == 0 && count >= layers))
        {
            // A write of every layer keeps the array, so an image written by layer is not given a new one each time.
            if (_layerWriteSequences is { } all && all.Length == layers) Array.Fill(all, GpuWriteSequence);
            else _layerWriteSequences = null;
            return;
        }

        if (_layerWriteSequences is not { } written || written.Length != layers)
        {
            written = _layerWriteSequences = new long[layers];
            Array.Fill(written, before);
        }

        written.AsSpan((int)first, (int)Math.Min(count, layers - first)).Fill(GpuWriteSequence);
    }

    // The GPU write the image contents reflect. A copy from a same-layout alias takes the
    // source's sequence, so the alias is not copied back while neither image is written again.
    public long ContentSequence { get; set; }

    // Layered depth: the layers (a bit each) the last fill of the whole HTile cleared and no pass has rendered since. They hold
    // while ContentSequence is the one noted with them: any other write of the image ends them (GuestImageCache.SampleClearsDepth).
    internal (ulong Htile, uint Layers, long Sequence) HtileClear;

    // The layers of the views that texture reads of layered depth have had. A draw that keeps such a view asks for a pending clear of these alone.
    internal uint SampledLayers;

    // Workers share the field, and nothing changes after the first read of a view.
    internal void NoteSampledLayers(uint layers)
    {
        if (Description.Resources.Layers > 1 && Description.IsDepth && (SampledLayers & layers) != layers) Interlocked.Or(ref SampledLayers, layers);
    }

    public void ClearGpuModified() => _gpuModified = false;

    internal GuestImageCache.ReadGuard? ReadGuard { get; set; }

    private ulong _readbackUntilFrame;

    internal bool HasReadbackWindow { get; private set; }

    internal ulong LastLinearWriteFrame { get; set; }

    internal ulong ReadbackUntilFrame
    {
        get => _readbackUntilFrame;
        set
        {
            _readbackUntilFrame = value;
            HasReadbackWindow = true;
        }
    }

    public bool IsBufferModified => _bufferModified;

    // The guest buffer cache holds this image's current GPU contents.
    public bool BufferHoldsGpuContents => _bufferHoldsGpuContents;

    public void MarkBufferHoldsGpuContents() => _bufferHoldsGpuContents = true;

    private static long _bufferModificationMarks;

    internal static long BufferModificationMarks => Volatile.Read(ref _bufferModificationMarks);

    public void MarkBufferModified(bool ranged = false)
    {
        _bufferModified = true;
        if (!ranged)
        {
            _bufferWritesWhole = true;
            _drawnLayers?.Clear();
        }

        Interlocked.Increment(ref _bufferModificationMarks);
    }

    private long _rowCopySequence;
    private ulong _rowCopyBytes;

    internal bool TrySpendRowCopy(ulong bytes)
    {
        if (_rowCopySequence != GpuWriteSequence)
        {
            _rowCopySequence = GpuWriteSequence;
            _rowCopyBytes = 0;
        }

        if (2 * (_rowCopyBytes + bytes) > Description.Data.Size)
        {
            return false;
        }

        _rowCopyBytes += bytes;
        return true;
    }

    private const int BufferWriteRangeLimit = 8;
    private (ulong Begin, ulong End)[]? _bufferWriteRanges;
    private int _bufferWriteRangeCount;
    private bool _bufferWritesWhole;

    internal bool BufferWritesWhole => _bufferWritesWhole;

    internal ReadOnlySpan<(ulong Begin, ulong End)> BufferWriteRanges =>
        _bufferWriteRanges is null ? default : _bufferWriteRanges.AsSpan(0, _bufferWriteRangeCount);

    internal void MarkBufferWritesWhole() => _bufferWritesWhole = true;

    internal void NoteBufferBytesChanged(ulong address, ulong size)
    {
        var begin = Math.Max(address, Description.Data.Address);
        var end = Math.Min(address + size, Description.Data.Address + Description.Data.Size);
        if (end <= begin)
        {
            return;
        }

        if (_drawnLayers is { Any: true })
        {
            var (firstLayer, lastLayer) = LayersIn(begin, end - begin);
            _drawnLayers.Remove(firstLayer, lastLayer);
        }

        if (_bufferWritesWhole)
        {
            return;
        }

        var ranges = _bufferWriteRanges ??= new (ulong Begin, ulong End)[BufferWriteRangeLimit + 1];
        var first = 0;
        while (first < _bufferWriteRangeCount && ranges[first].End < begin)
        {
            first++;
        }

        var last = first;
        while (last < _bufferWriteRangeCount && ranges[last].Begin <= end)
        {
            begin = Math.Min(begin, ranges[last].Begin);
            end = Math.Max(end, ranges[last].End);
            last++;
        }

        var merged = last - first;
        if (merged == 0)
        {
            Array.Copy(ranges, first, ranges, first + 1, _bufferWriteRangeCount - first);
        }
        else if (merged > 1)
        {
            Array.Copy(ranges, last, ranges, first + 1, _bufferWriteRangeCount - last);
        }

        ranges[first] = (begin, end);
        _bufferWriteRangeCount += 1 - merged;
        if (_bufferWriteRangeCount > BufferWriteRangeLimit)
        {
            MergeClosestBufferWriteRanges(ranges);
        }
    }

    private void MergeClosestBufferWriteRanges((ulong Begin, ulong End)[] ranges)
    {
        var closest = 0;
        for (var index = 1; index + 1 < _bufferWriteRangeCount; index++)
        {
            if (ranges[index + 1].Begin - ranges[index].End < ranges[closest + 1].Begin - ranges[closest].End)
            {
                closest = index;
            }
        }

        ranges[closest] = (ranges[closest].Begin, ranges[closest + 1].End);
        Array.Copy(ranges, closest + 2, ranges, closest + 1, _bufferWriteRangeCount - closest - 2);
        _bufferWriteRangeCount--;
    }

    public void ClearBufferModified()
    {
        _bufferModified = false;
        _bufferWritesWhole = false;
        _bufferWriteRangeCount = 0;
    }

    public bool Overlaps(ulong address, ulong size, bool pages = false) => pages
        ? GuestRangeOverlap.Pages(Description.Data.Address, Description.Data.Size, address, size)
        : GuestRangeOverlap.Bytes(Description.Data.Address, Description.Data.Size, address, size);

    // The guest range whose CPU writes change this image: the levels it holds. A streamed texture's whole
    // chain (Description.Data) is its identity, but the rest of it lies in memory its neighbours own.
    public GuestSpan WatchedRange => Description.HeldGuestRange;

    public bool WatchedOverlaps(ulong address, ulong size, bool pages = false)
    {
        var range = WatchedRange;
        return pages
            ? GuestRangeOverlap.Pages(range.Address, range.Size, address, size)
            : GuestRangeOverlap.Bytes(range.Address, range.Size, address, size);
    }

    public bool GpuOverlaps(ulong address, ulong size) => IsGpuModified && Overlaps(address, size);

    public bool SafeToDownload => IsGpuModified && !IsBufferModified && !IsCpuDirty;

    public bool IsWatched => WatchBegin != 0 && WatchEnd != 0;

    public ulong AccountedSize => Backing.Exists ? ((Description.HeldGuestSize + 1023) & ~1023UL) + ColorProxyBytes : 0;

    // The leading bytes of Description.Data the image's levels read from guest memory. An image of a
    // streamed texture's resident levels reads only the part that holds them; the unmapped rest of
    // its range is not read or hashed. Set by the upload that stages that part.
    internal ulong GuestReadSize
    {
        get => _guestReadSize != 0 ? Math.Min(_guestReadSize, Description.Data.Size) : Description.Data.Size;
        set => _guestReadSize = value;
    }

    private ulong _guestReadSize;

    // Hashes the first and last partial tracker page of the guest data through the backing alias.
    public ulong HashGuestEdges()
    {
        const ulong pageMask = TrackerLayout.PageBytes - 1;
        var range = WatchedRange;
        var end = Math.Min(range.End, Description.Data.Address + GuestReadSize);
        var headEnd = Math.Min(end, (range.Address + pageMask) & ~pageMask);
        var tailBegin = Math.Max(range.Address, end & ~pageMask);
        var headSize = headEnd - range.Address;
        var tailAddress = tailBegin < headEnd ? headEnd : tailBegin;
        var tailSize = end - tailAddress;
        var bytes = new byte[headSize + tailSize];
        if ((headSize != 0 && !_guestBacking.TryReadBacking(range.Address, bytes.AsSpan(0, (int)headSize))) ||
            (tailSize != 0 && !_guestBacking.TryReadBacking(tailAddress, bytes.AsSpan((int)headSize, (int)tailSize))))
        {
            throw SubmissionScheduler.Fatal($"The guest backing of the image could not be read for hashing: address=0x{range.Address:X16} size=0x{range.Size:X}.");
        }

        return XxHash3.HashToUInt64(bytes);
    }

    internal bool SupportsViewType(in ImageViewDescription view) => IsValidViewType(Backing, view);

    private static bool IsValidViewType(ImageBacking image, in ImageViewDescription view)
    {
        switch (image.ImageType)
        {
            case ImageType.Type1D:
                if (view.Type is not (ImageViewType.Type1D or ImageViewType.Type1DArray))
                {
                    return false;
                }

                return view.Type != ImageViewType.Type1D || view.LayerCount == 1;
            case ImageType.Type2D:
                return view.Type switch
                {
                    ImageViewType.Type2D => view.LayerCount == 1,
                    ImageViewType.Type2DArray => true,
                    ImageViewType.TypeCube => (image.Flags & ImageCreateFlags.CreateCubeCompatibleBit) != 0 && view.BaseLayer % 6 == 0 && view.LayerCount == 6,
                    ImageViewType.TypeCubeArray => (image.Flags & ImageCreateFlags.CreateCubeCompatibleBit) != 0 && view.LayerCount % 6 == 0,
                    _ => false,
                };
            case ImageType.Type3D:
                return view.Type switch
                {
                    ImageViewType.Type3D => view.BaseLayer == 0 && view.LayerCount == 1,
                    ImageViewType.Type2D => (image.Flags & ImageCreateFlags.Create2DArrayCompatibleBit) != 0 && view.LevelCount == 1 && view.LayerCount == 1,
                    ImageViewType.Type2DArray => (image.Flags & ImageCreateFlags.Create2DArrayCompatibleBit) != 0 && view.LevelCount == 1,
                    _ => false,
                };
            default:
                return false;
        }
    }

    private static bool IsValidAspect(ImageBacking image, ImageAspectFlags aspect)
    {
        if (DepthFormatRule.AspectTransferFormat(image.Format) == Format.Undefined)
        {
            return aspect == ImageAspectFlags.ColorBit;
        }

        var supported = ViewFormatRules.DepthAspects(image.Format);
        return aspect != 0 && (aspect & ~supported) == 0;
    }

    // A view of guest levels past the host mip chain (see MipChainLevels) views the last host level instead.
    // A range outside the guest's levels stays as it is and is refused.
    internal static ImageViewDescription ClampToHostLevels(in ImageViewDescription view, uint hostLevels, uint guestLevels)
    {
        if (hostLevels == 0 || hostLevels >= guestLevels || view.LevelCount == 0 ||
            view.BaseLevel >= guestLevels || view.LevelCount > guestLevels - view.BaseLevel)
        {
            return view;
        }

        var clamped = view.BaseLevel >= hostLevels ? view with { BaseLevel = hostLevels - 1, LevelCount = 1 }
            : view.LevelCount > hostLevels - view.BaseLevel ? view with { LevelCount = hostLevels - view.BaseLevel } : view;
        // The minimum LOD stays inside the view: past the host chain it reads the last host level, as the guest levels there do.
        var lastLevel = clamped.BaseLevel + clamped.LevelCount - 1;
        return clamped.MinLod > lastLevel ? clamped with { MinLod = lastLevel } : clamped;
    }

    // Returns the cached view for the normalized description, creating it on first use.
    public ImageView GetOrCreateView(in ImageViewDescription requested) => GetOrCreateView(requested, out _);

    internal ImageView GetOrCreateView(in ImageViewDescription requested, out ImageViewDescription normalized)
    {
        var image = Backing;
        normalized = requested;
        var isStorage = (normalized.Usage & ImageUsageFlags.StorageBit) != 0;
        var imageAspect = ViewFormatRules.FullAspects(image.Format);
        // A device that cannot filter a narrow sRGB format reads the stored UNORM values. So does a view of a stencil plane, and of
        // an image that was a color target: a target in such a format is written without the encoding a decode would undo.
        if (normalized.Format is Format.R8Srgb or Format.R8G8Srgb &&
            ((imageAspect & ImageAspectFlags.ColorBit) == 0 || Uses.RenderTarget ||
             (_device.GetFormatProperties(normalized.Format).OptimalTilingFeatures & FormatFeatureFlags.SampledImageFilterLinearBit) == 0))
        {
            normalized = normalized with { Format = normalized.Format == Format.R8Srgb ? Format.R8Unorm : Format.R8G8Unorm };
        }

        if ((imageAspect & ImageAspectFlags.DepthBit) != 0 && ViewFormatRules.IsDepthCompatible(normalized.Format))
        {
            normalized = normalized with { Format = image.Format, Aspect = ImageAspectFlags.DepthBit };
        }

        if ((imageAspect & ImageAspectFlags.StencilBit) != 0 && ViewFormatRules.IsStencilViewFormat(normalized.Format))
        {
            normalized = normalized with { Format = image.Format, Aspect = ImageAspectFlags.StencilBit };
        }

        // Reinterpreted sampled views need not support the backing's attachment usage.
        normalized = normalized with { Usage = isStorage ? ImageUsageFlags.StorageBit :
            normalized.Format != image.Format ? requested.Usage & (ImageUsageFlags.SampledBit | ImageUsageFlags.ColorAttachmentBit) : 0 };
        normalized = ClampToHostLevels(normalized, image.MipLevels, Description.Resources.Levels);
        var formatCompatible = normalized.Format != Format.Undefined && ViewFormatRules.AreImageViewFormatsCompatible(image.Format, normalized.Format, image.Flags);
        var usageValid = (normalized.Usage & image.Usage) == normalized.Usage &&
            (!isStorage || (_device.GetFormatProperties(normalized.Format).OptimalTilingFeatures & FormatFeatureFlags.StorageImageBit) != 0);
        var sliceView = image.ImageType == ImageType.Type3D && normalized.Type is ImageViewType.Type2D or ImageViewType.Type2DArray;
        var levelsValid = normalized.LevelCount != 0 && normalized.BaseLevel < image.MipLevels && normalized.LevelCount <= image.MipLevels - normalized.BaseLevel;
        var viewLayers = sliceView && levelsValid ? Math.Max(image.Extent.Depth >> (int)normalized.BaseLevel, 1) : image.Layers;
        var rangesValid = levelsValid && normalized.LayerCount != 0 && normalized.BaseLayer < viewLayers && normalized.LayerCount <= viewLayers - normalized.BaseLayer;
        var mappingValid = ViewFormatRules.IsComponentSwizzle(normalized.Mapping.R) && ViewFormatRules.IsComponentSwizzle(normalized.Mapping.G) &&
                           ViewFormatRules.IsComponentSwizzle(normalized.Mapping.B) && ViewFormatRules.IsComponentSwizzle(normalized.Mapping.A);
        var typeValid = IsValidViewType(image, normalized);
        var aspectValid = IsValidAspect(image, normalized.Aspect);
        if (!image.Exists || !formatCompatible || !usageValid || !rangesValid || !mappingValid || !typeValid || !aspectValid)
        {
            throw SubmissionScheduler.Fatal(
                $"The image view is invalid: imageFormat={(int)image.Format} viewFormat={(int)normalized.Format} type={(int)normalized.Type} aspect=0x{(uint)normalized.Aspect:x} " +
                $"mip={normalized.BaseLevel}+{normalized.LevelCount} layer={normalized.BaseLayer}+{normalized.LayerCount} usage=0x{(uint)normalized.Usage:x} imageLevels={image.MipLevels} imageLayers={image.Layers} " +
                $"address=0x{Description.Data.Address:X16} image=0x{image.Handle.Handle:X16} imageType={(int)image.ImageType} imageFlags=0x{(uint)image.Flags:x} imageUsage=0x{(uint)image.Usage:x} " +
                $"mapping={(int)normalized.Mapping.R},{(int)normalized.Mapping.G},{(int)normalized.Mapping.B},{(int)normalized.Mapping.A} " +
                $"exists={image.Exists} formatValid={formatCompatible} usageValid={usageValid} rangesValid={rangesValid} mappingValid={mappingValid} typeValid={typeValid} aspectValid={aspectValid}.");
        }

        foreach (var cached in Volatile.Read(ref _viewSnapshot))
        {
            if (cached.Description.Equals(normalized)) return cached.View;
        }

        lock (Views)
        {
            foreach (var cached in Views)
            {
                if (cached.Description.Equals(normalized))
                {
                    return cached.View;
                }
            }

            return CreateView(in requested, in normalized, isStorage);
        }
    }

    private ImageView CreateView(in ImageViewDescription requested, in ImageViewDescription normalized, bool isStorage)
    {
        var image = Backing;
        var minLod = new ImageViewMinLodCreateInfoEXT
        {
            SType = StructureType.ImageViewMinLodCreateInfoExt,
            MinLod = normalized.MinLod,
        };
        var usage = new ImageViewUsageCreateInfo
        {
            SType = StructureType.ImageViewUsageCreateInfo,
            PNext = normalized.MinLod > 0 && _device.ImageViewMinLodSupported ? &minLod : null,
            Usage = normalized.Usage != 0 ? normalized.Usage : image.Usage & ~ImageUsageFlags.StorageBit,
        };
        var create = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            PNext = &usage,
            Image = image.Handle,
            ViewType = normalized.Type,
            Format = normalized.Format,
            Components = normalized.Mapping,
            SubresourceRange = new ImageSubresourceRange(normalized.Aspect, normalized.BaseLevel, normalized.LevelCount, normalized.BaseLayer, normalized.LayerCount),
        };
        var result = _device.Vk.CreateImageView(_device.Device, &create, null, out var view);
        if (result != Result.Success || view.Handle == 0)
        {
            throw SubmissionScheduler.Fatal(
                $"vkCreateImageView failed: result={(int)result} imageFormat={(int)image.Format} viewFormat={(int)requested.Format} type={(int)requested.Type} aspect=0x{(uint)requested.Aspect:x} " +
                $"mip={requested.BaseLevel}+{requested.LevelCount} layer={requested.BaseLayer}+{requested.LayerCount} usage=0x{(uint)requested.Usage:x}.");
        }

        Views.Add(new CachedImageView(normalized, view));
        Volatile.Write(ref _viewSnapshot, Views.ToArray());
        return view;
    }

    internal void DiscardBackingOnRetirement() => _discardBacking = true;

    // Immediate destruction; the owner waits for GPU work before disposing.
    public void Dispose()
    {
        if (_colorProxies != null)
            foreach (var proxy in _colorProxies.Values) proxy.Dispose();
        _colorProxies?.Clear();
        _packedBindings?.Clear();
        ColorProxyBytes = 0;
        SyncedColor = null;
        Volatile.Write(ref _viewSnapshot, []);
        foreach (var cached in Views)
        {
            _device.InvalidateDescriptorResources();
            _device.Vk.DestroyImageView(_device.Device, cached.View, null);
        }

        Views.Clear();
        if (Backing.Exists)
        {
            if (Backing.Block is { } block)
            {
                _device.Vk.DestroyImage(_device.Device, Backing.Handle, null);
                block.Release(keepWarm: !_discardBacking && !Backing.InSystemMemory);
                Backing.Block = null;
            }
            else if (_discardBacking || Backing.InSystemMemory || _pool is null || !_pool.TryReturn(_poolKey, Backing.Handle, Backing.Memory, Backing.AllocationSize, Backing.MemoryHeap))
            {
                _device.Vk.DestroyImage(_device.Device, Backing.Handle, null);
                _device.FreeMemory(Backing.Memory, Backing.AllocationSize);
            }

            Backing.Handle = default;
            Backing.Memory = default;
            Backing.Residency = null;
            Backing.InSystemMemory = false;
        }
    }

    internal void ExchangeBacking(CachedImage other)
    {
        (Backing.Handle, other.Backing.Handle) = (other.Backing.Handle, Backing.Handle);
        (Backing.Memory, other.Backing.Memory) = (other.Backing.Memory, Backing.Memory);
        (Backing.Block, other.Backing.Block) = (other.Backing.Block, Backing.Block);
        (Backing.AllocationSize, other.Backing.AllocationSize) = (other.Backing.AllocationSize, Backing.AllocationSize);
        (Backing.MemoryHeap, other.Backing.MemoryHeap) = (other.Backing.MemoryHeap, Backing.MemoryHeap);
        (Backing.Residency, other.Backing.Residency) = (other.Backing.Residency, Backing.Residency);
        (Backing.InSystemMemory, other.Backing.InSystemMemory) = (other.Backing.InSystemMemory, Backing.InSystemMemory);
        (Backing.State, other.Backing.State) = (other.Backing.State, Backing.State);
        (Backing.SubresourceStates, other.Backing.SubresourceStates) = (other.Backing.SubresourceStates, Backing.SubresourceStates);
        lock (Views)
        {
            lock (other.Views)
            {
                other.Views.AddRange(Views);
                Views.Clear();
                Volatile.Write(ref other._viewSnapshot, other.Views.ToArray());
                Volatile.Write(ref _viewSnapshot, []);
            }
        }

        // Packed-color bindings hold storage views of the old backing, which retire with it: they are rebuilt on the new
        // backing, and the proxy is refilled from the image's contents on its next use.
        _packedBindings?.Clear();
        SyncedColor = null;
        BackingGeneration++;
        _device.InvalidateDescriptorResources();
        TouchResidency();
        HeapChanged?.Invoke(this);
    }
}
