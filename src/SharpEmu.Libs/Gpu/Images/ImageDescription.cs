// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

public enum DisplayCompression : byte
{
    Uncompressed,
    Dcc256_256_0,
    Dcc256_64_64,
    Unsupported,
}

public enum MetadataKind : byte
{
    None,
    Htile,
    Dcc,
    Cmask,
}

public struct MetadataDescription
{
    public GuestSpan Range;
    public MetadataKind Kind;
    public uint Control;
    public ulong DccClearWord;
    public DisplayCompression Compression;
    public bool StencilCompressed;
    public bool DccClearRegisterValid;
    public bool DccAlphaMsb;
    public bool NativeColorClear;
    public bool ColorAlphaOnLeastSignificantBits;
    public uint ColorMetadataBaseLayer;
    public bool PackedColorClearSupported;
    public ClearColorValue PackedColorClear;

    internal readonly bool SameAs(in MetadataDescription other) =>
        Range == other.Range && Kind == other.Kind && Control == other.Control && DccClearWord == other.DccClearWord &&
        Compression == other.Compression && StencilCompressed == other.StencilCompressed &&
        DccClearRegisterValid == other.DccClearRegisterValid && DccAlphaMsb == other.DccAlphaMsb &&
        NativeColorClear == other.NativeColorClear && ColorAlphaOnLeastSignificantBits == other.ColorAlphaOnLeastSignificantBits &&
        ColorMetadataBaseLayer == other.ColorMetadataBaseLayer && PackedColorClearSupported == other.PackedColorClearSupported &&
        PackedColorClear.Uint32_0 == other.PackedColorClear.Uint32_0 && PackedColorClear.Uint32_1 == other.PackedColorClear.Uint32_1 &&
        PackedColorClear.Uint32_2 == other.PackedColorClear.Uint32_2 && PackedColorClear.Uint32_3 == other.PackedColorClear.Uint32_3;
}

public readonly record struct SubresourceCount(uint Levels, uint Layers) : IComparable<SubresourceCount>
{
    public static SubresourceCount Single => new(1, 1);

    // Whether an image of these counts holds every level and every layer of the other. The order below does not tell: more levels
    // go before more layers.
    public bool Covers(SubresourceCount other) => Levels >= other.Levels && Layers >= other.Layers;

    // Levels order first, then layers.
    public int CompareTo(SubresourceCount other) => Levels != other.Levels ? Levels.CompareTo(other.Levels) : Layers.CompareTo(other.Layers);

    public static bool operator <(SubresourceCount left, SubresourceCount right) => left.CompareTo(right) < 0;

    public static bool operator >(SubresourceCount left, SubresourceCount right) => left.CompareTo(right) > 0;

    public static SubresourceCount Max(SubresourceCount left, SubresourceCount right) => left < right ? right : left;
}

public readonly record struct SubresourceRange(uint BaseLevel, uint LevelCount, uint BaseLayer, uint LayerCount)
{
    public static SubresourceRange First => new(0, 1, 0, 1);
}

public struct MipLevelLayout
{
    public ulong Offset;
    public ulong Size;
    public uint Pitch;
    public uint Height;
}

[InlineArray(ImageDescription.MaxLevels)]
public struct MipLevelLayouts
{
    private MipLevelLayout _first;
}

// Guest geometry, formats and memory placement of one image; copied by value.
public struct ImageDescription
{
    public const int MaxLevels = 16;

    public GuestSpan Data;
    public GuestSpan Stencil;
    public MetadataDescription Metadata;
    public uint HtileClearMask;
    public Format PixelFormat;
    public GuestPixelFormat GuestFormat;
    public GuestImageType Type;
    public Extent3D Extent;
    public SubresourceCount Resources;
    public uint Pitch;
    public uint BytesPerBlock;
    public uint Samples;
    public GuestTileMode TileMode;
    public uint PipeBankXor;
    // A frontend may represent one guest layout with multiple host transfer layouts.
    public uint GuestLayoutKey;
    public bool Bgra16;
    public MipLevelLayouts MipLayout;

    // The first guest level the host image holds. A streamed texture maps only its resident
    // mips and its descriptor starts at the first of them; its image starts there too, while
    // Extent and MipLayout keep describing the whole guest chain the data is laid out in.
    // Resources.Levels counts the host levels, from this one.
    public uint FirstLevel;

    // The host extent of the image's first level.
    public readonly Extent3D HostExtent => FirstLevel == 0
        ? Extent
        : new Extent3D(Math.Max(Extent.Width >> (int)FirstLevel, 1u), Math.Max(Extent.Height >> (int)FirstLevel, 1u), Extent.Depth);

    // The bytes of the guest range the image's levels occupy: the whole range, or for an image of
    // resident levels only the span of those levels (the levels before FirstLevel are not part of
    // the image and take no memory in the working-set accounting).
    public readonly ulong HeldGuestSize => ResidentLevelFootprint.Size;

    // The guest range the image's levels occupy. A streamed texture's missing levels lie in memory that
    // other resources may own, so only this range holds the image's data. Array mip sizes include all
    // layers, but their bytes can be separated by the full guest slice stride, so an array holds its
    // whole range (its HeldGuestSize still counts the resident levels only).
    public readonly GuestSpan HeldGuestRange => Resources.Layers > 1 ? Data : ResidentLevelFootprint;

    private readonly GuestSpan ResidentLevelFootprint
    {
        get
        {
            if (FirstLevel == 0)
            {
                return Data;
            }

            var begin = ulong.MaxValue;
            ulong end = 0;
            for (var level = FirstLevel; level < FirstLevel + Resources.Levels && level < MaxLevels; level++)
            {
                var layout = MipLayout[(int)level];
                begin = Math.Min(begin, layout.Offset);
                end = Math.Max(end, layout.Offset + layout.Size);
            }

            return end > begin && end <= Data.Size ? new GuestSpan(Data.Address + begin, end - begin) : Data;
        }
    }

    public static ImageDescription Create() => new()
    {
        HtileClearMask = uint.MaxValue,
        Type = GuestImageType.Color2D,
        Extent = new Extent3D(1, 1, 1),
        Resources = SubresourceCount.Single,
        Samples = 1,
    };

    // A range is empty only when both fields are zero; a valid range has a nonzero address and size.
    public static bool IsEmptyRange(GuestSpan range) => range.Address == 0 && range.Size == 0;

    public static bool IsValidRange(GuestSpan range) => range.Address != 0 && range.Size != 0 && range.IsValid;

    public readonly bool HasStencil => !IsEmptyRange(Stencil);

    public readonly bool HasMetadata => Metadata.Kind != MetadataKind.None;

    public readonly bool IsDepth => DepthFormatRule.AspectTransferFormat(PixelFormat) != Format.Undefined;

    public readonly bool IsBlock => GuestPixelFormats.BlockCompressedBytes(GuestFormat) != 0;

    public readonly bool IsTiled => TileMode != GuestTileMode.Linear;

    public readonly bool IsVolume => Type == GuestImageType.Color3D;

    public readonly bool IsLayered => !IsVolume && Resources.Layers > 1;

    public readonly uint TransferLayers => IsVolume ? Extent.Depth : Resources.Layers;

    public readonly Extent2D BlockExtent
    {
        get
        {
            var shift = IsBlock ? 2 : 0;
            return new Extent2D(Pitch >> shift, Extent.Height >> shift);
        }
    }

    public readonly bool IsCompatible(in ImageDescription other) =>
        PixelFormat == other.PixelFormat && Samples == other.Samples && BytesPerBlock == other.BytesPerBlock;

    public readonly bool SameTiling(in ImageDescription other) => TileMode == other.TileMode && PipeBankXor == other.PipeBankXor;

    public static ulong SplitPipeBankXor(GuestTileMode tileMode, ulong address, out uint pipeBankXor)
    {
        var blockMask = tileMode switch
        {
            GuestTileMode.Display4KBXor or GuestTileMode.Standard4KBXor => 0xFFFUL,
            GuestTileMode.Display64KBXor => 0xFFFFUL,
            _ => 0UL,
        };
        pipeBankXor = (uint)(address & blockMask);
        return address & ~blockMask;
    }

    // Return the matching mip level in the containing image, or -1 if none matches.
    public readonly int FindMatchingMipLevel(in ImageDescription container)
    {
        if (container.Resources.Levels > MaxLevels)
        {
            return -1;
        }

        for (uint level = 0; level < container.Resources.Levels; level++)
        {
            if (FindMatchingArraySlice(container, (int)level) >= 0)
            {
                return (int)level;
            }
        }

        return -1;
    }

    // An uncompressed image whose texels are as large as a compressed image's blocks, or the other way round: a GPU texture
    // encoder writes the blocks of one level and layer of a compressed image through such an image.
    public readonly bool ViewsBlocksOf(in ImageDescription other) =>
        IsBlock != other.IsBlock && Samples == other.Samples && BytesPerBlock == other.BytesPerBlock;

    // Return the matching slice in the containing mip level, or -1 if none matches. A view of the other block class is
    // compared in blocks: a compressed side states its extent, pitch and height in texels.
    public readonly int FindMatchingArraySlice(in ImageDescription container, int mip)
    {
        // A view inside another image's chain is found by guest level; an image holding only the
        // resident tail of its chain numbers its levels from another one, so it never matches.
        var blockView = ViewsBlocksOf(container);
        if (FirstLevel != 0 || container.FirstLevel != 0 ||
            !(IsCompatible(container) || blockView) || !SameTiling(container) || Type != container.Type || IsVolume ||
            Resources.Levels != 1 || Resources.Layers == 0 || container.Resources.Layers == 0 || mip < 0 ||
            (uint)mip >= container.Resources.Levels || container.Resources.Levels > MaxLevels ||
            !IsValidRange(Data) || !IsValidRange(container.Data) || Data.Address < container.Data.Address || Data.Address >= container.Data.End)
        {
            return -1;
        }

        if (HasStencil != container.HasStencil ||
            (HasStencil && (Stencil.Address < container.Stencil.Address || Stencil.End > container.Stencil.End)))
        {
            return -1;
        }

        var layout = container.MipLayout[mip];
        var shift = blockView && IsBlock ? 2 : 0;
        var containerShift = blockView && container.IsBlock ? 2 : 0;
        if (Blocks(Extent.Width, shift) != Blocks(Math.Max(container.Extent.Width >> mip, 1), containerShift) ||
            Blocks(Extent.Height, shift) != Blocks(Math.Max(container.Extent.Height >> mip, 1), containerShift) ||
            Extent.Depth != container.Extent.Depth || MipLayout[0].Pitch >> shift != layout.Pitch >> containerShift ||
            MipLayout[0].Height >> shift != layout.Height >> containerShift ||
            layout.Size == 0 || layout.Size % container.Resources.Layers != 0 ||
            container.Data.Size % container.Resources.Layers != 0 || Data.Size % Resources.Layers != 0)
        {
            return -1;
        }

        // PS5 array slices contain the whole reversed mip chain, rather than
        // storing all slices of one mip contiguously.
        var sliceStride = container.Data.Size / container.Resources.Layers;
        var childStride = Data.Size / Resources.Layers;
        if (childStride != layout.Size / container.Resources.Layers || layout.Offset >= sliceStride ||
            childStride > sliceStride - layout.Offset || (Resources.Layers > 1 && childStride != sliceStride))
        {
            return -1;
        }

        // A tail level's image spans a whole block from its tail location: it ends that far past the layer's tail block.
        var tailOffset = 0ul;
        if (layout.Offset == 0 && !TryGetTailLocationOffset(container, mip, out tailOffset))
        {
            return -1;
        }

        var levelOffset = layout.Offset + tailOffset;
        var addressDelta = Data.Address - container.Data.Address;
        if (addressDelta < levelOffset || (addressDelta - levelOffset) % sliceStride != 0 || Data.End - tailOffset > container.Data.End)
        {
            return -1;
        }

        var layer = (addressDelta - levelOffset) / sliceStride;
        if (layer > int.MaxValue || layer >= container.Resources.Layers || Resources.Layers > container.Resources.Layers - layer)
        {
            return -1;
        }

        return (int)layer;
    }

    private static uint Blocks(uint texels, int shift) => (texels + (1u << shift) - 1) >> shift;

    // The levels in a tiled chain's mip tail share one block of each layer: a level's element (0,0) is at its tail location
    // in that block, which is where an image of that level alone starts. The image holds the level's elements where the chain
    // does only if the block's swizzle keeps the location's address bits apart from those of the level's own elements; tile
    // modes that fold x and y into shared address bits put them elsewhere, so there the image is not the level.
    private static bool TryGetTailLocationOffset(in ImageDescription container, int mip, out ulong offset)
    {
        offset = 0;
        if (!container.IsTiled || container.Resources.Levels <= 1 ||
            !TileGeometry.TryGetTiledTextureLayout(
                new TiledSurfaceDescription(container.GuestFormat, container.TileMode, TileSurfaceDimension.Flat2D,
                    container.Extent.Width, container.Extent.Height, 1, container.Resources.Levels),
                out var surface) ||
            (uint)mip < surface.FirstTailLevel)
        {
            return true;
        }

        var block = surface.Texture.Block;
        var level = surface.Mips[mip];
        if (!TileGeometry.TryGetBlockOffset(block, level.TailX, level.TailY, 0, out var location))
        {
            return false;
        }

        // The swizzle XORs bits of x and y into the offset, so the level's elements reach exactly the bits of its single-bit
        // coordinates.
        uint levelBits = 0;
        for (uint x = 1; x < level.Width; x <<= 1)
        {
            if (!TileGeometry.TryGetBlockOffset(block, x, 0, 0, out var bits)) return false;
            levelBits |= bits;
        }

        for (uint y = 1; y < level.Height; y <<= 1)
        {
            if (!TileGeometry.TryGetBlockOffset(block, 0, y, 0, out var bits)) return false;
            levelBits |= bits;
        }

        offset = location;
        return (location & levelBits) == 0;
    }

    public readonly bool IsSupportedDepthTarget
    {
        get
        {
            var rule = DepthFormatRule.FindByGuestFormat(GuestFormat);
            return rule != null && BytesPerBlock == rule.BytesPerElement &&
                   (HasStencil ? rule.IsStencilAttachmentFormat(PixelFormat) : PixelFormat == rule.DepthAttachmentFormat);
        }
    }

    public readonly bool IsSupportedDepthPlaneReadback
    {
        get
        {
            if (!IsSupportedDepthTarget)
            {
                return false;
            }

            var transferBytes = DepthFormatRule.AspectTransferBytes(PixelFormat);
            return transferBytes == BytesPerBlock || (BytesPerBlock == sizeof(ushort) && transferBytes == sizeof(uint));
        }
    }

    public readonly bool IsSupportedDisplayFormat => DisplayFormatRule.Supports(this);

    public readonly bool IsSupportedStandard64RenderTarget
    {
        get
        {
            if (TileMode != GuestTileMode.Standard64KB || Data.Address == 0 || (Data.Address & 0xffff) != 0 ||
                Extent.Width == 0 || Extent.Height == 0 || BytesPerBlock != 4 || Resources.Levels != 1 ||
                Resources.Layers != 1 || Samples != 1)
            {
                return false;
            }

            var expectedPitch = ((ulong)Extent.Width + 127) & ~127UL;
            var paddedHeight = ((ulong)Extent.Height + 127) & ~127UL;
            return expectedPitch <= uint.MaxValue && Pitch == expectedPitch &&
                   expectedPitch <= ulong.MaxValue / paddedHeight / BytesPerBlock &&
                   Data.Size == expectedPitch * paddedHeight * BytesPerBlock;
        }
    }

    public readonly bool IsTiledRenderTarget => TileMode == GuestTileMode.RenderTarget || IsSupportedStandard64RenderTarget;

    public readonly ulong DccSliceSize
    {
        get
        {
            const ulong DccBlockBytes = 4096;
            if (Metadata.Kind != MetadataKind.Dcc || TileMode != GuestTileMode.RenderTarget || Resources.Levels != 1 || Samples != 1 ||
                Extent.Width == 0 || Extent.Height == 0 || BytesPerBlock is 0 or > 16 || !System.Numerics.BitOperations.IsPow2(BytesPerBlock))
            {
                return 0;
            }

            var coverageBits = 20 - System.Numerics.BitOperations.TrailingZeroCount(BytesPerBlock);
            var blockWidth = 1UL << ((coverageBits + 1) / 2);
            var blockHeight = 1UL << (coverageBits / 2);
            return (Extent.Width + blockWidth - 1) / blockWidth * ((Extent.Height + blockHeight - 1) / blockHeight) * DccBlockBytes;
        }
    }

    public static bool IsSupportedDisplayRenderTargetTileMode(GuestTileMode tileMode) => tileMode == GuestTileMode.RenderTarget;

    public static bool CanUseDisplayNativeWithoutUpload(DisplayCompression compression, bool renderTarget, bool gpuModified, bool guestModified) =>
        compression is not (DisplayCompression.Uncompressed or DisplayCompression.Unsupported) && !guestModified && (renderTarget || gpuModified);

    public static DisplayCompression ClassifyDisplayCompression(bool compressed, ulong metadataAddress, uint dccControl, ulong dccClearColor)
    {
        const uint Dcc256_256_0 = 0x00000048;
        const uint Dcc256_64_64 = 0x00000208;
        if (!compressed)
        {
            return metadataAddress == 0 && dccControl == 0 && dccClearColor == 0 ? DisplayCompression.Uncompressed : DisplayCompression.Unsupported;
        }

        if (metadataAddress == 0 || (metadataAddress & 0xff) != 0 || dccClearColor != 0)
        {
            return DisplayCompression.Unsupported;
        }

        return dccControl switch
        {
            Dcc256_256_0 => DisplayCompression.Dcc256_256_0,
            Dcc256_64_64 => DisplayCompression.Dcc256_64_64,
            _ => DisplayCompression.Unsupported,
        };
    }

    // The size-equivalent guest format used to move render-target bytes through the tiler.
    public static GuestPixelFormat RenderTargetTransferFormat(uint bytesPerElement) => bytesPerElement switch
    {
        1 => GuestPixelFormat.Bits8UNorm,
        2 => GuestPixelFormat.Bits16UNorm,
        4 => GuestPixelFormat.Bits32Float,
        8 => GuestPixelFormat.Bits16_16_16_16Float,
        16 => GuestPixelFormat.Bits32_32_32_32Float,
        _ => throw SubmissionScheduler.Fatal($"No transfer format exists for this render-target element size: bytes={bytesPerElement}."),
    };

    private static bool IsValidOptionalRange(GuestSpan range) => IsEmptyRange(range) || IsValidRange(range);

    // Rejects geometry, format and metadata combinations the image store cannot hold.
    public readonly void Validate()
    {
        if (!IsValidOptionalRange(Data))
        {
            throw ImageRequestBuilders.InvalidDescriptor($"The image data range is invalid: address=0x{Data.Address:X16} size=0x{Data.Size:X16}.");
        }

        if (!IsValidOptionalRange(Stencil))
        {
            throw ImageRequestBuilders.InvalidDescriptor($"The image stencil range is invalid: address=0x{Stencil.Address:X16} size=0x{Stencil.Size:X16}.");
        }

        if (PixelFormat == Format.Undefined)
        {
            if (IsEmptyRange(Data) || HasStencil || Metadata.Kind != MetadataKind.None || !IsEmptyRange(Metadata.Range) ||
                Metadata.Control != 0 || Metadata.Compression != DisplayCompression.Uncompressed || Metadata.StencilCompressed ||
                Extent.Width == 0 || Extent.Height == 0 || Extent.Depth == 0 ||
                Resources.Levels != 1 || Resources.Layers != 1 || Samples != 1 || Pitch != 0 || BytesPerBlock != 0)
            {
                throw ImageRequestBuilders.InvalidDescriptor("A stencil-association image must carry only a data range and an extent.");
            }

            return;
        }

        if (Extent.Width == 0 || Extent.Height == 0 || Extent.Depth == 0 || Resources.Levels == 0 ||
            Resources.Levels > MaxLevels || Resources.Layers == 0 || VulkanSampleCount(Samples) == 0 ||
            BytesPerBlock == 0 || (Data.Address != 0 && Pitch == 0))
        {
            throw ImageRequestBuilders.InvalidDescriptor($"The image geometry or format is invalid: extent={Extent.Width}x{Extent.Height}x{Extent.Depth} levels={Resources.Levels} layers={Resources.Layers} samples={Samples} bytesPerBlock={BytesPerBlock} pitch={Pitch}.");
        }

        switch (Type)
        {
            case GuestImageType.Color1D when Extent.Height != 1 || Extent.Depth != 1:
                throw ImageRequestBuilders.InvalidDescriptor($"A 1D image must have a height and depth of one: extent={Extent.Width}x{Extent.Height}x{Extent.Depth}.");
            case GuestImageType.Color3D when Resources.Layers != 1:
                throw ImageRequestBuilders.InvalidDescriptor($"A 3D image cannot have array layers: layers={Resources.Layers}.");
            case GuestImageType.Color2D when Extent.Depth != 1:
                throw ImageRequestBuilders.InvalidDescriptor($"A 2D image must have a depth of one: extent={Extent.Width}x{Extent.Height}x{Extent.Depth}.");
            case GuestImageType.Color1D:
            case GuestImageType.Color2D:
            case GuestImageType.Color3D:
                break;
            default:
                throw ImageRequestBuilders.InvalidDescriptor($"The image type is not a base type: type={(uint)Type}.");
        }

        if (FirstLevel != 0 && (Samples != 1 || IsVolume || FirstLevel + Resources.Levels > MaxLevels))
        {
            throw ImageRequestBuilders.InvalidDescriptor($"A resident-mip image needs a single-sample 2D chain: firstLevel={FirstLevel} levels={Resources.Levels} samples={Samples} type={Type}.");
        }

        if (Samples > 1 && Resources.Levels != 1)
        {
            throw ImageRequestBuilders.InvalidDescriptor($"A multisampled image cannot have mip levels: samples={Samples} levels={Resources.Levels}.");
        }

        if (Metadata.StencilCompressed && !HasStencil)
        {
            throw ImageRequestBuilders.InvalidDescriptor("Compressed stencil metadata needs a stencil plane.");
        }

        switch (Metadata.Kind)
        {
            case MetadataKind.None:
                if (!IsEmptyRange(Metadata.Range) || Metadata.Control != 0 ||
                    Metadata.DccClearWord != 0 || Metadata.Compression != DisplayCompression.Uncompressed || Metadata.StencilCompressed ||
                    Metadata.DccClearRegisterValid || Metadata.DccAlphaMsb)
                {
                    throw ImageRequestBuilders.InvalidDescriptor("An image without metadata carries metadata state.");
                }

                break;
            case MetadataKind.Htile:
                if (!IsValidRange(Metadata.Range) || Metadata.Compression != DisplayCompression.Uncompressed)
                {
                    throw ImageRequestBuilders.InvalidDescriptor($"The HTile metadata is invalid: address=0x{Metadata.Range.Address:X16} size=0x{Metadata.Range.Size:X16}.");
                }

                if (Metadata.DccClearWord != 0 || Metadata.DccClearRegisterValid || Metadata.DccAlphaMsb)
                {
                    throw ImageRequestBuilders.InvalidDescriptor("HTile metadata carries DCC clear state.");
                }

                break;
            case MetadataKind.Dcc:
                if (Metadata.Range.Address == 0 || Metadata.Range.Address >= TrackerLayout.SpaceBytes ||
                    Metadata.Range.Size > TrackerLayout.SpaceBytes - Metadata.Range.Address ||
                    Metadata.Compression == DisplayCompression.Unsupported)
                {
                    throw ImageRequestBuilders.InvalidDescriptor($"The DCC metadata is invalid: address=0x{Metadata.Range.Address:X16} size=0x{Metadata.Range.Size:X16} compression={Metadata.Compression}.");
                }

                break;
        }
    }

    public static SampleCountFlags VulkanSampleCount(uint samples) => samples switch
    {
        1 => SampleCountFlags.Count1Bit,
        2 => SampleCountFlags.Count2Bit,
        4 => SampleCountFlags.Count4Bit,
        8 => SampleCountFlags.Count8Bit,
        _ => 0,
    };
}

// The host depth and stencil attachment formats of each guest depth format.
public sealed record DepthFormatRule(GuestDepthFormat DepthFormat, GuestPixelFormat GuestFormat, uint BytesPerElement, Format DepthAttachmentFormat, Format[] StencilAttachmentFormats)
{
    public static readonly DepthFormatRule[] Table =
    [
        new(GuestDepthFormat.Z16, GuestPixelFormat.Bits16UNorm, 2, Format.D16Unorm, [Format.D16UnormS8Uint, Format.D24UnormS8Uint, Format.D32SfloatS8Uint]),
        new(GuestDepthFormat.Z32Float, GuestPixelFormat.Bits32Float, 4, Format.D32Sfloat, [Format.D32SfloatS8Uint, Format.Undefined, Format.Undefined]),
    ];

    public static DepthFormatRule? Find(GuestDepthFormat depthFormat)
    {
        foreach (var rule in Table)
            if (rule.DepthFormat == depthFormat) return rule;
        return null;
    }

    public static DepthFormatRule? FindByGuestFormat(GuestPixelFormat guestFormat)
    {
        foreach (var rule in Table)
            if (rule.GuestFormat == guestFormat) return rule;
        return null;
    }

    public bool IsStencilAttachmentFormat(Format format) =>
        format != Format.Undefined && Array.IndexOf(StencilAttachmentFormats, format) >= 0;

    public Format AttachmentFormat(bool hasStencil) => hasStencil ? StencilAttachmentFormats[0] : DepthAttachmentFormat;

    public static Format AttachmentFormat(GuestDepthFormat depthFormat, GuestStencilFormat stencilFormat)
    {
        bool hasStencil;
        switch (stencilFormat)
        {
            case GuestStencilFormat.Invalid: hasStencil = false; break;
            case GuestStencilFormat.Stencil8UInt: hasStencil = true; break;
            default: return Format.Undefined;
        }

        return Find(depthFormat)?.AttachmentFormat(hasStencil) ?? Format.Undefined;
    }

    public const ImageUsageFlags DepthTargetUsage =
        ImageUsageFlags.DepthStencilAttachmentBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit;

    public static Format AspectTransferFormat(Format format) => format switch
    {
        Format.D16Unorm or Format.D16UnormS8Uint => Format.D16Unorm,
        Format.D24UnormS8Uint => Format.X8D24UnormPack32,
        Format.D32Sfloat or Format.D32SfloatS8Uint => Format.D32Sfloat,
        _ => Format.Undefined,
    };

    public static uint AspectTransferBytes(Format format) => AspectTransferFormat(format) switch
    {
        Format.D16Unorm => 2,
        Format.X8D24UnormPack32 or Format.D32Sfloat => 4,
        _ => 0,
    };

    public static uint EncodeD16AsD24(ushort value) => (uint)(((ulong)value * 0x00ffffff + 0x7fff) / 0xffff);

    public static uint EncodeD16AsD32(ushort value) => BitConverter.SingleToUInt32Bits(value / 65535.0f);
}

public readonly record struct DisplayPixelFormat(Format HostFormat, GuestPixelFormat GuestFormat, uint BytesPerElement, bool Bgra16);

// Display formats retain their encoded values; presentation applies the transfer function.
public static class DisplayFormatRule
{
    public static readonly (ulong PixelFormat, DisplayPixelFormat Info)[] Table =
    [
        (0x8000000022000000, new DisplayPixelFormat(Format.R8G8B8A8Srgb, GuestPixelFormat.Bits8_8_8_8Srgb, 4, false)),
        (0x8000000000000000, new DisplayPixelFormat(Format.B8G8R8A8Srgb, GuestPixelFormat.Bits8_8_8_8Srgb, 4, false)),
        (0x8100000022000000, new DisplayPixelFormat(Format.A2B10G10R10UnormPack32, GuestPixelFormat.Bits10_10_10_2UNorm, 4, false)),
        (0x8100000000000000, new DisplayPixelFormat(Format.A2R10G10B10UnormPack32, GuestPixelFormat.Bits10_10_10_2UNorm, 4, false)),
        (0x8100000622000000, new DisplayPixelFormat(Format.A2B10G10R10UnormPack32, GuestPixelFormat.Bits10_10_10_2UNorm, 4, false)),
        (0x8100000600000000, new DisplayPixelFormat(Format.A2R10G10B10UnormPack32, GuestPixelFormat.Bits10_10_10_2UNorm, 4, false)),
        (0x8100070422000000, new DisplayPixelFormat(Format.A2B10G10R10UnormPack32, GuestPixelFormat.Bits10_10_10_2UNorm, 4, false)),
        (0x8100070400000000, new DisplayPixelFormat(Format.A2R10G10B10UnormPack32, GuestPixelFormat.Bits10_10_10_2UNorm, 4, false)),
        (0xc001000622000000, new DisplayPixelFormat(Format.R16G16B16A16Sfloat, GuestPixelFormat.Bits16_16_16_16Float, 8, false)),
        (0xc001000600000000, new DisplayPixelFormat(Format.R16G16B16A16Sfloat, GuestPixelFormat.Bits16_16_16_16Float, 8, true)),
    ];

    public static bool TryDecode(ulong pixelFormat, out DisplayPixelFormat info)
    {
        foreach (var (candidate, decoded) in Table)
        {
            if (candidate == pixelFormat)
            {
                info = decoded;
                return true;
            }
        }

        info = default;
        return false;
    }

    public static bool Supports(in ImageDescription description)
    {
        foreach (var (_, info) in Table)
        {
            if (description.PixelFormat == info.HostFormat && description.GuestFormat == info.GuestFormat &&
                description.BytesPerBlock == info.BytesPerElement && description.Bgra16 == info.Bgra16)
            {
                return true;
            }
        }

        return false;
    }
}

// Decoders for the packed 32-bit clear values guest compute fills carry.
public static class PackedClearValue
{
    public static bool SupportsDccFixedColor(Format format) => DccComponentCount(format) != 0;

    public static bool TryDecodeDccColor(
        Format format,
        uint metadataFill,
        in MetadataDescription metadata,
        bool allowClearToRegister,
        out ClearColorValue clear)
    {
        clear = default;
        var code = (byte)metadataFill;
        if (metadataFill != code * 0x01010101u)
        {
            return false;
        }

        if (code == 0x20)
        {
            return allowClearToRegister && metadata.DccClearRegisterValid &&
                   TryDecodeRegisterColor(format, metadata.DccClearWord, out clear);
        }

        if (code == 0x00)
        {
            return true;
        }

        var components = DccComponentCount(format);
        if (components == 0 || code is not (0x40 or 0x80 or 0xc0))
        {
            return false;
        }

        var rgb = (code & 0x80) != 0 ? 1.0f : 0.0f;
        var alpha = (code & 0x40) != 0 ? 1.0f : 0.0f;
        Span<float> channels = stackalloc float[4] { rgb, rgb, rgb, alpha };
        if (!metadata.DccAlphaMsb)
        {
            (channels[0], channels[3]) = (channels[3], channels[0]);
        }

        if (components == 1)
        {
            channels[0] = channels[3];
        }
        else if (components == 2)
        {
            channels[1] = channels[3];
        }

        switch (format)
        {
            case Format.B8G8R8A8Unorm:
            case Format.B8G8R8A8Srgb:
            case Format.A2R10G10B10UnormPack32:
            case Format.A1R5G5B5UnormPack16:
            case Format.R5G6B5UnormPack16:
                (channels[0], channels[2]) = (channels[2], channels[0]);
                break;
            case Format.R5G5B5A1UnormPack16:
            case Format.R4G4B4A4UnormPack16:
                (channels[0], channels[3]) = (channels[3], channels[0]);
                (channels[1], channels[2]) = (channels[2], channels[1]);
                break;
        }

        clear = new ClearColorValue(channels[0], channels[1], channels[2], channels[3]);
        return true;
    }

    private static uint DccComponentCount(Format format) => format switch
    {
        Format.R8Unorm or Format.R16Unorm or Format.R16Sfloat or Format.R32Sfloat => 1,
        Format.R8G8Unorm or Format.R16G16Unorm or Format.R16G16Sfloat or Format.R32G32Sfloat => 2,
        Format.R5G6B5UnormPack16 or Format.B10G11R11UfloatPack32 or Format.E5B9G9R9UfloatPack32 => 3,
        Format.R8G8B8A8Unorm or Format.R8G8B8A8Srgb or Format.B8G8R8A8Unorm or Format.B8G8R8A8Srgb or
        Format.A2B10G10R10UnormPack32 or Format.A2R10G10B10UnormPack32 or Format.A1R5G5B5UnormPack16 or
        Format.R4G4B4A4UnormPack16 or Format.R5G5B5A1UnormPack16 or Format.R16G16B16A16Unorm or Format.R16G16B16A16Sfloat or
        Format.R32G32B32A32Sfloat => 4,
        _ => 0,
    };

    // A buffer fill repeats the word in every texel, unlike a DCC clear register.
    public static bool TryDecodeBufferColor(Format format, uint packed, out ClearColorValue clear)
    {
        clear = default;
        switch (format)
        {
            case Format.R16G16Sfloat:
            case Format.R16G16B16A16Sfloat:
                var low = BitConverter.UInt16BitsToHalf((ushort)packed);
                var high = BitConverter.UInt16BitsToHalf((ushort)(packed >> 16));
                // A float conversion may change a NaN payload; keep the raw fill in that case.
                if (Half.IsNaN(low) || Half.IsNaN(high)) return false;
                clear.Float32_0 = clear.Float32_2 = (float)low;
                clear.Float32_1 = clear.Float32_3 = (float)high;
                return true;
            case Format.R4G4B4A4UnormPack16 or Format.R5G5B5A1UnormPack16 when (ushort)packed != (packed >> 16):
            case Format.E5B9G9R9UfloatPack32:
                // A raw fill can alternate 16-bit texels or use a noncanonical shared exponent.
                return false;
            case Format.R32G32Uint:
            case Format.R32G32B32A32Uint:
                clear.Uint32_0 = clear.Uint32_1 = clear.Uint32_2 = clear.Uint32_3 = packed;
                return true;
            default:
                return TryDecodeColor(format, packed, out clear);
        }
    }

    public static bool TryDecodeFill(Format format, ReadOnlySpan<uint> fill, out ClearColorValue clear)
    {
        clear = default;
        if (fill.Length == 1 && TryDecodeBufferColor(format, fill[0], out clear))
        {
            return true;
        }

        Span<uint> texel = stackalloc uint[4];
        if (!TryFindRepeatedTexel(fill, ViewFormatRules.BlockBytes(format), texel))
        {
            return false;
        }

        switch (format)
        {
            case Format.R32G32B32A32Uint or Format.R32G32B32A32Sint or Format.R32G32B32A32Sfloat:
                clear = new ClearColorValue { Uint32_0 = texel[0], Uint32_1 = texel[1], Uint32_2 = texel[2], Uint32_3 = texel[3] };
                return true;
            case Format.R16Sfloat or Format.R16G16Sfloat or Format.R16G16B16A16Sfloat or Format.B10G11R11UfloatPack32:
                return TryDecodeRegisterColor(format, texel[0] | ((ulong)texel[1] << 32), out clear) && !float.IsNaN(clear.Float32_0) &&
                    !float.IsNaN(clear.Float32_1) && !float.IsNaN(clear.Float32_2) && !float.IsNaN(clear.Float32_3);
            case Format.R8Unorm or Format.R8G8Unorm or Format.R16Unorm or Format.R16G16Unorm or Format.R16G16B16A16Unorm or
                Format.R8Uint or Format.R8G8Uint or Format.R8G8B8A8Uint or Format.R16Uint or Format.R16G16Uint or Format.R16G16B16A16Uint or
                Format.R8Sint or Format.R8G8Sint or Format.R8G8B8A8Sint or Format.R16Sint or Format.R16G16Sint or Format.R16G16B16A16Sint or
                Format.R5G6B5UnormPack16 or Format.A1R5G5B5UnormPack16 or Format.A2B10G10R10UintPack32 or
                Format.R32G32Uint or Format.R32G32Sint or Format.R32G32Sfloat:
                return TryDecodeRegisterColor(format, texel[0] | ((ulong)texel[1] << 32), out clear);
            default:
                return false;
        }
    }

    private static bool TryFindRepeatedTexel(ReadOnlySpan<uint> fill, uint bytes, Span<uint> texel)
    {
        texel.Clear();
        if (fill.IsEmpty)
        {
            return false;
        }

        switch (bytes)
        {
            case 1:
                texel[0] = (byte)fill[0];
                return fill.Length == 1 && fill[0] == texel[0] * 0x01010101u;
            case 2:
                texel[0] = (ushort)fill[0];
                return fill.Length == 1 && fill[0] == texel[0] * 0x00010001u;
            case 4 or 8 or 16:
                var words = (int)bytes / sizeof(uint);
                for (var word = 0; word < words; word++)
                {
                    texel[word] = fill[word % fill.Length];
                }

                return words % fill.Length == 0;
            default:
                return false;
        }
    }

    public static bool TryDecodeColor(Format format, uint packed, out ClearColorValue clear)
    {
        static float Unorm8(uint value) => (value & 0xff) / 255.0f;
        static float Srgb8(uint value)
        {
            var encoded = (value & 0xff) / 255.0f;
            return encoded <= 0.04045f ? encoded / 12.92f : MathF.Pow((encoded + 0.055f) / 1.055f, 2.4f);
        }

        clear = default;
        switch (format)
        {
            case Format.R4G4B4A4UnormPack16:
                clear = new ClearColorValue(((packed >> 12) & 15) / 15f, ((packed >> 8) & 15) / 15f,
                    ((packed >> 4) & 15) / 15f, (packed & 15) / 15f);
                return true;
            case Format.R5G5B5A1UnormPack16:
                clear = new ClearColorValue(((packed >> 11) & 31) / 31f, ((packed >> 6) & 31) / 31f,
                    ((packed >> 1) & 31) / 31f, (float)(packed & 1));
                return true;
            case Format.E5B9G9R9UfloatPack32:
                var scale = MathF.ScaleB(1, (int)(packed >> 27) - 24);
                clear = new ClearColorValue((packed & 511) * scale, ((packed >> 9) & 511) * scale,
                    ((packed >> 18) & 511) * scale, 1f);
                return true;
            // A single-plane float target carries its clear as raw float bits.
            case Format.R32Sfloat:
                clear.Float32_0 = BitConverter.UInt32BitsToSingle(packed);
                return true;
            case Format.R32Uint:
                clear.Uint32_0 = packed;
                return true;
            case Format.R32Sint:
                clear.Int32_0 = (int)packed;
                return true;
            case Format.R8G8B8A8Srgb:
                clear.Float32_0 = Srgb8(packed);
                clear.Float32_1 = Srgb8(packed >> 8);
                clear.Float32_2 = Srgb8(packed >> 16);
                clear.Float32_3 = Unorm8(packed >> 24);
                return true;
            case Format.B8G8R8A8Srgb:
                clear.Float32_0 = Srgb8(packed >> 16);
                clear.Float32_1 = Srgb8(packed >> 8);
                clear.Float32_2 = Srgb8(packed);
                clear.Float32_3 = Unorm8(packed >> 24);
                return true;
            case Format.R8G8B8A8Unorm:
                clear.Float32_0 = Unorm8(packed);
                clear.Float32_1 = Unorm8(packed >> 8);
                clear.Float32_2 = Unorm8(packed >> 16);
                clear.Float32_3 = Unorm8(packed >> 24);
                return true;
            case Format.B8G8R8A8Unorm:
                clear.Float32_0 = Unorm8(packed >> 16);
                clear.Float32_1 = Unorm8(packed >> 8);
                clear.Float32_2 = Unorm8(packed);
                clear.Float32_3 = Unorm8(packed >> 24);
                return true;
            case Format.A2B10G10R10UnormPack32:
                clear.Float32_0 = (packed & 0x3ff) / 1023.0f;
                clear.Float32_1 = ((packed >> 10) & 0x3ff) / 1023.0f;
                clear.Float32_2 = ((packed >> 20) & 0x3ff) / 1023.0f;
                clear.Float32_3 = ((packed >> 30) & 0x3) / 3.0f;
                return true;
            case Format.A2R10G10B10UnormPack32:
                clear.Float32_0 = ((packed >> 20) & 0x3ff) / 1023.0f;
                clear.Float32_1 = ((packed >> 10) & 0x3ff) / 1023.0f;
                clear.Float32_2 = (packed & 0x3ff) / 1023.0f;
                clear.Float32_3 = ((packed >> 30) & 0x3) / 3.0f;
                return true;
            default:
                return false;
        }
    }

    // CB_COLOR_CLEAR_WORD0 (the low half) and CLEAR_WORD1 hold one pixel as the target stores it. A 128-bit pixel does not fit:
    // the first word is its red, green and blue, the second its alpha.
    public static bool TryDecodeRegisterColor(Format format, ulong words, out ClearColorValue clear)
    {
        // An 11- or 10-bit float is a 16-bit one without the sign and the low bits of the mantissa.
        static float Half16(uint bits) => (float)BitConverter.UInt16BitsToHalf((ushort)bits);

        var (low, high) = ((uint)words, (uint)(words >> 32));
        clear = default;
        switch (format)
        {
            case Format.R5G6B5UnormPack16:
                clear = new ClearColorValue(((low >> 11) & 31) / 31f, ((low >> 5) & 63) / 63f, (low & 31) / 31f, 1f);
                return true;
            case Format.A1R5G5B5UnormPack16:
                clear = new ClearColorValue(((low >> 10) & 31) / 31f, ((low >> 5) & 31) / 31f, (low & 31) / 31f, (float)((low >> 15) & 1));
                return true;
            case Format.B10G11R11UfloatPack32:
                clear = new ClearColorValue(Half16((low & 0x7FF) << 4), Half16(((low >> 11) & 0x7FF) << 4), Half16((low >> 22) << 5), 1f);
                return true;
            case Format.A2B10G10R10UintPack32:
                clear = new ClearColorValue { Uint32_0 = low & 0x3FF, Uint32_1 = (low >> 10) & 0x3FF, Uint32_2 = (low >> 20) & 0x3FF, Uint32_3 = low >> 30 };
                return true;
            case Format.R32G32Uint or Format.R32G32Sint or Format.R32G32Sfloat:
                clear = new ClearColorValue { Uint32_0 = low, Uint32_1 = high };
                return true;
            case Format.R32G32B32A32Uint or Format.R32G32B32A32Sint or Format.R32G32B32A32Sfloat:
                clear = new ClearColorValue { Uint32_0 = low, Uint32_1 = low, Uint32_2 = low, Uint32_3 = high };
                return true;
        }

        var (bits, type) = format switch
        {
            Format.R8Unorm or Format.R8G8Unorm => (8, ChannelType.UNorm),
            Format.R8SNorm or Format.R8G8SNorm or Format.R8G8B8A8SNorm => (8, ChannelType.SNorm),
            Format.R8Uint or Format.R8G8Uint or Format.R8G8B8A8Uint => (8, ChannelType.UInt),
            Format.R8Sint or Format.R8G8Sint or Format.R8G8B8A8Sint => (8, ChannelType.SInt),
            Format.R16Unorm or Format.R16G16Unorm or Format.R16G16B16A16Unorm => (16, ChannelType.UNorm),
            Format.R16SNorm or Format.R16G16SNorm or Format.R16G16B16A16SNorm => (16, ChannelType.SNorm),
            Format.R16Uint or Format.R16G16Uint or Format.R16G16B16A16Uint => (16, ChannelType.UInt),
            Format.R16Sint or Format.R16G16Sint or Format.R16G16B16A16Sint => (16, ChannelType.SInt),
            Format.R16Sfloat or Format.R16G16Sfloat or Format.R16G16B16A16Sfloat => (16, ChannelType.Float),
            _ => (0, default),
        };
        if (bits == 0)
        {
            return TryDecodeColor(format, low, out clear);
        }

        Span<uint> channels = stackalloc uint[4];
        var maximum = (1u << bits) - 1;
        for (var channel = 0; channel < ViewFormatRules.BlockBytes(format) * 8 / bits; channel++)
        {
            var value = (uint)(words >> (channel * bits)) & maximum;
            var signed = (int)(value << (32 - bits)) >> (32 - bits);
            channels[channel] = type switch
            {
                ChannelType.UInt => value,
                ChannelType.SInt => (uint)signed,
                ChannelType.Float => BitConverter.SingleToUInt32Bits(Half16(value)),
                ChannelType.SNorm => BitConverter.SingleToUInt32Bits(Math.Max(signed / (float)(maximum >> 1), -1f)),
                _ => BitConverter.SingleToUInt32Bits(value / (float)maximum),
            };
        }

        clear = new ClearColorValue { Uint32_0 = channels[0], Uint32_1 = channels[1], Uint32_2 = channels[2], Uint32_3 = channels[3] };
        return true;
    }

    public static bool TryDecodeStencil(uint packed, out byte clear)
    {
        clear = (byte)packed;
        return packed == clear * 0x01010101u;
    }

    public static bool TryDecodeDepth(Format format, uint packed, out float clear)
    {
        clear = 0;
        if (format is not (Format.D32Sfloat or Format.D32SfloatS8Uint))
        {
            return false;
        }

        var value = BitConverter.UInt32BitsToSingle(packed);
        if (!float.IsFinite(value) || value < 0.0f || value > 1.0f)
        {
            return false;
        }

        clear = value;
        return true;
    }
}

// Byte-exact and tracker-page overlap tests between guest ranges.
public static class GuestRangeOverlap
{
    private static void Require(ulong left, ulong leftSize, ulong right, ulong rightSize)
    {
        if (leftSize == 0 || rightSize == 0 || left > ulong.MaxValue - leftSize || right > ulong.MaxValue - rightSize)
        {
            throw SubmissionScheduler.Fatal($"An image overlap range is invalid: left=0x{left:X16}+0x{leftSize:X} right=0x{right:X16}+0x{rightSize:X}.");
        }
    }

    public static bool Bytes(ulong left, ulong leftSize, ulong right, ulong rightSize)
    {
        Require(left, leftSize, right, rightSize);
        return left < right + rightSize && right < left + leftSize;
    }

    public static bool Bytes(GuestSpan left, GuestSpan right) => Bytes(left.Address, left.Size, right.Address, right.Size);

    public static bool Pages(ulong left, ulong leftSize, ulong right, ulong rightSize)
    {
        Require(left, leftSize, right, rightSize);
        var leftFirst = left / TrackerLayout.PageBytes;
        var leftLast = (left + leftSize - 1) / TrackerLayout.PageBytes;
        var rightFirst = right / TrackerLayout.PageBytes;
        var rightLast = (right + rightSize - 1) / TrackerLayout.PageBytes;
        return leftFirst <= rightLast && rightFirst <= leftLast;
    }

    public static bool Pages(GuestSpan left, GuestSpan right) => Pages(left.Address, left.Size, right.Address, right.Size);
}
