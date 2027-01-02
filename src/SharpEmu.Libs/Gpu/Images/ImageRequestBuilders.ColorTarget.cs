// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

// A resolved color target: the request plus what the draw needs to attach and clear it.
public record struct ColorTargetResolution(
    ImageRequest Request,
    ulong BaseAddress,
    ulong BackingSize,
    Extent2D Extent,
    uint BaseMipLevel,
    uint BaseArrayLayer,
    uint Samples,
    ColorComponentMap ExportMapping,
    bool MetadataClearSupported,
    bool MetadataFixedClearSupported,
    ClearColorValue ColorClearValue)
{
    // A field: a property copies the whole request, over 600 bytes, for each read of a part of it.
    public ImageRequest Request = Request;
    internal PackedColorTarget? Proxy { get; init; }
    public readonly Format AttachmentFormat => Proxy?.AttachmentFormat ?? Request.View.Format;
}

// One layer window of a target view; the whole image has LastLayer + 1 layers.
public readonly record struct TargetViewRange(uint BaseLayer, uint LayerCount, uint ImageLayers)
{
    public static bool TryResolve(uint baseLayer, uint lastLayer, uint drawLayerOffset, out TargetViewRange range)
    {
        range = default;
        if (baseLayer > lastLayer || drawLayerOffset != 0)
        {
            return false;
        }

        range = new TargetViewRange(baseLayer, lastLayer - baseLayer + 1, lastLayer + 1);
        return true;
    }
}

public static partial class ImageRequestBuilders
{
    // One event per successful color request that returns a normalized view, including a request-cache hit.
    private static long _normalizedSliceRanges;

    public static uint SampleCount(uint encodedLog2) => encodedLog2 <= 3 ? 1u << (int)encodedLog2 : 0;

    private static bool DccAlphaOnMsb(in ColorTargetWords words)
    {
        switch (words.Layout)
        {
            case ChannelLayout.Bits10_10_10_2:
            case ChannelLayout.Bits10_10_10_2Float:
            case ChannelLayout.Bits5_5_5_1:
                return true;
            case ChannelLayout.Bits2_10_10_10:
            case ChannelLayout.Bits1_5_5_5:
                return false;
        }

        var components = GuestPixelFormats.ResolveRenderTargetEncoding(words.Layout, words.NumberType).Components;
        if (components == 1)
        {
            return words.Order != ChannelOrder.Standard;
        }

        return components == 3 || words.Order is ChannelOrder.Standard or ChannelOrder.Alternate;
    }

    // DCC clears use the target's clear words; the fixed-clear set is a format allow-list.
    private static (bool Supported, bool FixedSupported, ClearColorValue Value) DccClearInfo(Format format, bool hasDcc, ulong clearWords)
    {
        ClearColorValue value = default;
        var supported = hasDcc && PackedClearValue.TryDecodeRegisterColor(format, clearWords, out value);
        var fixedSupported = hasDcc && PackedClearValue.SupportsDccFixedColor(format);
        return (supported, fixedSupported, supported ? value : default);
    }

    public static bool SupportsDccFixedClear(Format format) => PackedClearValue.SupportsDccFixedColor(format);

    // Every draw rebuilds its targets' requests (a whole mip layout) from the same register words,
    // twice: once for the attachments and once for the pixel outputs. The build reads nothing but
    // its arguments, so a result is reused while they are equal.
    private struct ColorTargetMemo
    {
        public bool Valid;
        public ColorTargetWords Words;
        public uint TargetMask;
        public uint DrawLayerOffset;
        public bool IgnoreTargetMask;
        public uint NormalizedDepth;
        public ColorTargetResolution? Result;
    }

    private const int TargetMemoCount = 8;

    [ThreadStatic]
    private static ColorTargetMemo[]? _colorTargetMemos;

    private static int TargetMemoSlot(ulong address) => (int)((address >> 12) ^ (address >> 20)) & (TargetMemoCount - 1);

    // Builds the request for a bound color target. Null when the slot carries no target.
    public static ColorTargetResolution? ColorTarget(in ColorTargetWords words, uint targetMask, uint drawLayerOffset, bool ignoreTargetMask)
    {
        if (Rendering.RenderTrace.Enabled)
        {
            return ColorTargetCore(in words, targetMask, drawLayerOffset, ignoreTargetMask, out _);
        }

        var memos = _colorTargetMemos ??= new ColorTargetMemo[TargetMemoCount];
        ref var memo = ref memos[TargetMemoSlot(words.BaseAddress)];
        if (memo.Valid && memo.TargetMask == targetMask && memo.DrawLayerOffset == drawLayerOffset &&
            memo.IgnoreTargetMask == ignoreTargetMask && memo.Words.Equals(words))
        {
            if (memo.NormalizedDepth != 0) ReportNormalizedSliceRange(memo.NormalizedDepth);
            return memo.Result;
        }

        var result = ColorTargetCore(in words, targetMask, drawLayerOffset, ignoreTargetMask, out var normalizedDepth);
        memo = new ColorTargetMemo
        {
            Valid = true,
            Words = words,
            TargetMask = targetMask,
            DrawLayerOffset = drawLayerOffset,
            IgnoreTargetMask = ignoreTargetMask,
            NormalizedDepth = normalizedDepth,
            Result = result,
        };
        return result;
    }

    private static void ReportNormalizedSliceRange(uint depth)
    {
        var normalized = Interlocked.Increment(ref _normalizedSliceRanges);
        if (normalized <= 8 || (normalized & (normalized - 1)) == 0)
        {
            Console.Error.WriteLine(
                $"[LOADER][INFO] normalized an exclusive 3D color-target slice range to depth={depth} count={normalized}");
        }
    }

    private static ColorTargetResolution? ColorTargetCore(in ColorTargetWords words, uint targetMask, uint drawLayerOffset, bool ignoreTargetMask,
        out uint normalizedDepth)
    {
        normalizedDepth = 0;
        var mask = targetMask & 0xF;
        if (ignoreTargetMask && words.BaseAddress != 0 && mask == 0)
        {
            mask = 0xF;
        }

        if (words.BaseAddress == 0 || mask == 0)
        {
            if (Rendering.RenderTrace.Enabled)
            {
                Rendering.RenderTrace.Write($"ColorAttachmentRejected reason={(words.BaseAddress == 0 ? "zero-address" : "masked-output")} address=0x{words.BaseAddress:X16} mask=0x{mask:X}");
            }
            return null;
        }

        var samples = SampleCount(words.FragmentsLog2);
        if (samples == 0 || words.SamplesLog2 < words.FragmentsLog2)
        {
            throw SubmissionScheduler.Fatal($"The render-target sample configuration is not supported: samples={words.SamplesLog2} fragments={words.FragmentsLog2}.");
        }

        if (!TargetViewRange.TryResolve(words.SliceStart, words.SliceMax, drawLayerOffset, out var view))
        {
            throw SubmissionScheduler.Fatal($"The render-target view is invalid: base={words.SliceStart} last={words.SliceMax} drawOffset={drawLayerOffset}.");
        }

        var levels = words.MaxMip + 1;
        if (levels > ImageDescription.MaxLevels || words.MipLevel >= levels)
        {
            throw SubmissionScheduler.Fatal($"The render-target mip range is not supported: current={words.MipLevel} levels={levels}.");
        }

        if (words.Dimension > 2)
        {
            throw SubmissionScheduler.Fatal($"The render-target dimension is not supported: dimension={words.Dimension}.");
        }

        var imageType = words.Dimension switch { 0 => GuestImageType.Color1D, 1 => GuestImageType.Color2D, _ => GuestImageType.Color3D };
        var is1D = imageType == GuestImageType.Color1D;
        var volume = imageType == GuestImageType.Color3D;
        if (is1D && words.Height != 0)
        {
            throw SubmissionScheduler.Fatal($"A 1D render target has a nonzero height: height={words.Height}.");
        }

        if (is1D && words.Depth + 1 > view.ImageLayers)
        {
            view = view with { ImageLayers = words.Depth + 1 };
        }

        if (is1D && samples != 1)
        {
            throw SubmissionScheduler.Fatal("A multisampled 1D render target is not supported.");
        }

        if (volume && samples != 1)
        {
            throw SubmissionScheduler.Fatal("A multisampled 3D render target is not supported.");
        }

        var depth = volume ? words.Depth + 1 : 1;
        // Some Prospero titles encode a full 3D attachment with SliceMax as
        // the exclusive depth (one past the last slice). The hardware accepts
        // that form, while Vulkan needs the actual slice count for a 2D-array
        // view. Normalize only this exact one-past range; other invalid views
        // remain rejected below.
        if (volume && view.BaseLayer == 0 && view.LayerCount == depth + 1)
        {
            view = new TargetViewRange(0, depth, depth);
            normalizedDepth = depth;
        }
        var tileMode = words.TileMode;
        var standard256 = tileMode == GuestTileMode.Standard256B;
        var standard4 = tileMode == GuestTileMode.Standard4KB;
        var standard64 = tileMode == GuestTileMode.Standard64KB;
        var depthTile = tileMode == GuestTileMode.Depth;
        var xorTile = tileMode is GuestTileMode.Display4KBXor or GuestTileMode.Display64KBXor or GuestTileMode.Standard4KBXor;
        var explicitTile = TileGeometry.IsExplicitTileMode(tileMode);
        var textureTile = standard256 || standard4 || standard64 || depthTile || xorTile || explicitTile;
        bool tiled;
        switch (tileMode)
        {
            case GuestTileMode.Linear:
            case GuestTileMode.Standard256B:
            case var _ when explicitTile:
            case GuestTileMode.Standard4KB:
            case GuestTileMode.Standard64KB:
            case GuestTileMode.Display4KBXor:
            case GuestTileMode.Display64KBXor:
            case GuestTileMode.Standard4KBXor:
            case GuestTileMode.Depth:
            case GuestTileMode.RenderTarget:
                tiled = tileMode != GuestTileMode.Linear;
                break;
            default:
                throw SubmissionScheduler.Fatal($"The render-target tile mode is unknown: tile={(uint)tileMode}.");
        }

        if (!tiled && levels > 1)
        {
            throw SubmissionScheduler.Fatal("A linear mipmapped render target is not supported.");
        }

        if (samples > 1 && (!tiled || levels != 1))
        {
            throw SubmissionScheduler.Fatal("A multisampled render target needs a single-mip tiled surface.");
        }

        if (textureTile && samples != 1)
        {
            throw SubmissionScheduler.Fatal("A texture-tiled color render target does not support multisampling.");
        }

        var width = words.Width + 1;
        var height = words.Height + 1;
        var targetFormat = TextureTransferLayout.RenderTargetFormat(words.Layout, words.NumberType, words.Order);
        var bytesPerElement = targetFormat.BytesPerElement;
        if (bytesPerElement == 0)
        {
            throw SubmissionScheduler.Fatal("The render-target format has no valid element size.");
        }

        var transferFormat = ImageDescription.RenderTargetTransferFormat(bytesPerElement);
        var baseAddress = ImageDescription.SplitPipeBankXor(tileMode, words.BaseAddress, out var pipeBankXor);
        TileTextureBlockLayout textureTileLayout = default;
        if (textureTile &&
            (!TileGeometry.TryGetTextureBlockLayout(transferFormat, tileMode, volume, out textureTileLayout) ||
             (baseAddress & (textureTileLayout.Block.BlockSize - 1UL)) != 0 ||
             words.FmaskCompression || words.FmaskCompressionDisabled || words.FmaskOneFragment || words.FastClear || words.DccEnabled ||
             words.DccAddress != 0 || words.DataWriteOnDccClearToRegister))
        {
            throw SubmissionScheduler.Fatal(
                $"The texture-tiled render target is not supported: address=0x{words.BaseAddress:X16} tile={(uint)tileMode} info=0x{words.Info:X8} " +
                $"cmask=0x{words.CmaskAddress:X16} fmask=0x{words.FmaskAddress:X16} dcc=0x{words.DccAddress:X16} dccControl=0x{words.DccControl:X8}.");
        }

        if ((standard64 || depthTile) && (words.Dimension != 1 || words.Depth != 0 || (depthTile && (view.BaseLayer != 0 || view.ImageLayers != 1))))
        {
            throw SubmissionScheduler.Fatal(
                $"The 64 KiB texture-tiled render-target view is not supported: dimension={words.Dimension} depth={words.Depth} baseLayer={view.BaseLayer} layers={view.ImageLayers}.");
        }

        uint pitch;
        if (tiled)
        {
            pitch = volume || textureTile
                ? TileGeometry.TexturePitch(transferFormat, width, tileMode)
                : TileGeometry.RenderTargetPitch(width, bytesPerElement, words.FragmentsLog2);
            if (pitch == 0)
            {
                throw SubmissionScheduler.Fatal($"The render-target pitch is not supported: width={width} bytes={bytesPerElement}.");
            }
        }
        else
        {
            // A linear color buffer uses the same 256-byte row alignment as a linear texture of the same memory;
            // an unaligned pitch made the target and a later texture view of it two different cached images.
            pitch = TileGeometry.TexturePitch(transferFormat, width, GuestTileMode.Linear);
        }

        var (mipSpans, mipPadded) = MipLayoutScratch.Rent();
        TiledSurfaceLayout? volumeLayout = null;
        ulong size;
        ulong backingSize = 0;
        if (volume)
        {
            var surfaceDescription = new TiledSurfaceDescription(transferFormat, tileMode, TileSurfaceDimension.Volume3D, width, height, depth, levels, 1);
            if (!tiled || !TileGeometry.TryGetTiledTextureLayout(surfaceDescription, out volumeLayout))
            {
                throw SubmissionScheduler.Fatal($"The 3D render-target layout is not supported: extent={width}x{height}x{depth} levels={levels} tile={(uint)tileMode}.");
            }

            size = volumeLayout.BlockSliceSize;
            backingSize = volumeLayout.TotalSize;
        }
        else if (tiled)
        {
            TileSizeAndAlignment layout = default;
            bool validLayout;
            if (textureTile)
            {
                TileGeometry.TryGetTextureSize(transferFormat, width, height, levels, tileMode, out layout, mipSpans, mipPadded);
                validLayout = layout.Size != 0 && layout.Align == textureTileLayout.Block.BlockSize;
            }
            else
            {
                validLayout = levels == 1
                    ? TileGeometry.TryGetRenderTargetSize(width, height, pitch, bytesPerElement, out layout, words.FragmentsLog2)
                    : TileGeometry.TryGetRenderTargetMipLayout(width, height, pitch, bytesPerElement, levels, out layout, mipSpans, mipPadded);
            }

            if (!validLayout)
            {
                throw SubmissionScheduler.Fatal($"The render-target layout is not supported: extent={width}x{height} pitch={pitch} bytes={bytesPerElement} levels={levels}.");
            }

            size = layout.Size;
            if (levels == 1 && !explicitTile)
            {
                mipSpans[0] = new TileLevelSpan { Size = (uint)size };
                mipPadded[0] = new TilePaddedSize(pitch, height);
            }
        }
        else
        {
            size = (ulong)pitch * height * bytesPerElement * samples;
            if (size > uint.MaxValue)
            {
                throw SubmissionScheduler.Fatal($"The linear render-target slice exceeds the supported layout size: size=0x{size:X}.");
            }

            mipSpans[0] = new TileLevelSpan { Size = (uint)size };
            mipPadded[0] = new TilePaddedSize(pitch, height);
        }

        if (size == 0 || (!volume && size > ulong.MaxValue / view.ImageLayers))
        {
            throw SubmissionScheduler.Fatal($"The render-target memory footprint is invalid: size=0x{size:X} layers={view.ImageLayers}.");
        }

        if (!volume)
        {
            // A 2D attachment needs the array prefix through CB_COLOR_VIEW.SLICE_MAX. MIP0_DEPTH
            // can describe trailing layers that the current view does not access.
            backingSize = size * view.ImageLayers;
        }

        if (backingSize == 0)
        {
            throw SubmissionScheduler.Fatal($"The render-target backing is empty: address=0x{words.BaseAddress:X16}.");
        }

        if (!new GuestSpan(baseAddress, backingSize).IsValid)
        {
            throw SubmissionScheduler.Fatal($"The render-target backing range is invalid: address=0x{words.BaseAddress:X16} size=0x{backingSize:X}.");
        }

        var viewExtent = new Extent2D(Math.Max(width >> (int)words.MipLevel, 1), Math.Max(height >> (int)words.MipLevel, 1));
        var viewDepth = Math.Max(depth >> (int)words.MipLevel, 1);
        if (volume && view.BaseLayer < viewDepth && view.LayerCount > viewDepth - view.BaseLayer)
        {
            // Titles bind a whole volume with the last slice set to its depth, one past the end;
            // the color block stops at the last slice of the mip.
            view = view with { LayerCount = viewDepth - view.BaseLayer, ImageLayers = viewDepth };
        }

        if (volume && view.BaseLayer >= viewDepth)
        {
            throw SubmissionScheduler.Fatal($"The 3D render-target view starts past the mip depth: base={view.BaseLayer} count={view.LayerCount} depth={viewDepth} mip={words.MipLevel}.");
        }
        if (volume)
        {
            // The slice window does not increase the storage depth of a volume.
            view = view with { LayerCount = Math.Min(view.LayerCount, viewDepth - view.BaseLayer) };
        }

        var description = ImageDescription.Create();
        description.Data = new GuestSpan(baseAddress, backingSize);
        description.PixelFormat = targetFormat.HostFormat;
        description.GuestFormat = transferFormat;
        description.Type = imageType;
        description.Extent = new Extent3D(width, height, depth);
        description.Resources = new SubresourceCount(levels, volume ? 1 : view.ImageLayers);
        description.Pitch = pitch;
        description.BytesPerBlock = bytesPerElement;
        description.Samples = samples;
        description.TileMode = tileMode;
        description.PipeBankXor = pipeBankXor;
        description.GuestLayoutKey = words.GuestLayoutKey;
        var hasDcc = words.DccEnabled && words.DccAddress != 0;
        if (hasDcc)
        {
            // DCC lives in its own allocation; the address lets the cache match fills seen before the target.
            _ = TileGeometry.TryGetDccSize(
                width, height, volume ? depth : view.ImageLayers, bytesPerElement, levels, tileMode,
                out var metadataSize, words.FragmentsLog2);
            description.Metadata.Kind = MetadataKind.Dcc;
            description.Metadata.Range = new GuestSpan(words.DccAddress, metadataSize.Size);
            description.Metadata.DccClearWord = words.ClearWords;
            description.Metadata.DccClearRegisterValid = true;
            description.Metadata.DccAlphaMsb = DccAlphaOnMsb(words);
        }

        for (var level = 0; level < levels; level++)
        {
            if (volume)
            {
                var mip = volumeLayout!.Mips[level];
                description.MipLayout[level] = new MipLevelLayout { Offset = mip.Offset, Size = mip.Size, Pitch = mip.PaddedWidth, Height = mip.PaddedHeight };
                continue;
            }

            var span = mipSpans[level];
            var levelOffset = span.SourceSize != 0 ? span.SourceOffset : span.Offset;
            var levelSize = (ulong)(span.SourceSize != 0 ? span.SourceSize : span.Size) * view.ImageLayers;
            description.MipLayout[level] = new MipLevelLayout { Offset = levelOffset, Size = levelSize, Pitch = mipPadded[level].Width, Height = mipPadded[level].Height };
        }

        var viewType = is1D
            ? view.LayerCount == 1 ? ImageViewType.Type1D : ImageViewType.Type1DArray
            : view.LayerCount == 1 ? ImageViewType.Type2D : ImageViewType.Type2DArray;
        var viewDescription = new ImageViewDescription(
            targetFormat.HostFormat, viewType, ImageAspectFlags.ColorBit, words.MipLevel, 1, view.BaseLayer, view.LayerCount, default, ImageUsageFlags.ColorAttachmentBit);
        var request = new ImageRequest(description, viewDescription, ImageRole.ColorTarget);
        var (clearSupported, fixedClearSupported, clearValue) = DccClearInfo(targetFormat.HostFormat, hasDcc, words.ClearWords);
        if (hasDcc && NativeColorClear.TryDecode(0x40, targetFormat.HostFormat, false, out _) && words.Order == ChannelOrder.Standard &&
            !is1D && levels == 1 && samples == 1 && tileMode == GuestTileMode.RenderTarget)
        {
            var sliceSize = NativeColorClear.SliceSize(width, height, bytesPerElement);
            var metadataSize = sliceSize * description.TransferLayers;
            if (sliceSize != 0 && (words.DccAddress & 4095) == 0 &&
                metadataSize <= ulong.MaxValue - words.DccAddress)
            {
                description.Metadata.Range = new GuestSpan(words.DccAddress, metadataSize);
                description.Metadata.NativeColorClear = true;
                description.Metadata.ColorAlphaOnLeastSignificantBits = words.Layout is
                    ChannelLayout.Bits8 or ChannelLayout.Bits16 or ChannelLayout.Bits32 or
                    ChannelLayout.Bits2_10_10_10 or ChannelLayout.Bits1_5_5_5;
                description.Metadata.ColorMetadataBaseLayer = view.BaseLayer;
                description.Metadata.PackedColorClearSupported = clearSupported;
                description.Metadata.PackedColorClear = clearValue;
                request = new ImageRequest(description, viewDescription, ImageRole.ColorTarget);
            }
        }
        // DCC takes precedence. CMASK register clears apply only to single-sample color targets.
        if (!words.DccEnabled && words.FastClear && words.CmaskAddress != 0 &&
            !words.FmaskCompression && !words.WriteVrsRateHintToCmask &&
            !is1D && (levels == 1 || (words.CmaskSliceBytes != 0 && words.MipLevel == 0)) && samples == 1 &&
            (tileMode == GuestTileMode.RenderTarget || words.CmaskSliceBytes != 0) &&
            PackedClearValue.TryDecodeRegisterColor(targetFormat.HostFormat, words.ClearWords, out var cmaskClear))
        {
            var sliceSize = words.CmaskSliceBytes != 0 ? words.CmaskSliceBytes : NativeColorClear.CmaskSliceSize(width, height);
            var metadataSize = sliceSize * description.TransferLayers;
            if (sliceSize != 0 && (words.CmaskSliceBytes != 0 || (words.CmaskAddress & 4095) == 0) &&
                metadataSize <= ulong.MaxValue - words.CmaskAddress)
            {
                description.Metadata.Kind = MetadataKind.Cmask;
                description.Metadata.Range = new GuestSpan(words.CmaskAddress, metadataSize);
                description.Metadata.NativeColorClear = true;
                description.Metadata.ColorMetadataBaseLayer = view.BaseLayer;
                description.Metadata.PackedColorClearSupported = true;
                description.Metadata.PackedColorClear = cmaskClear;
                request = new ImageRequest(description, viewDescription, ImageRole.ColorTarget);
            }
        }
        if (ImageClearTrace.Enabled)
        {
            ImageClearTrace.Write($"target image=0x{words.BaseAddress:X16} extent={width}x{height} format={targetFormat.HostFormat} " +
                $"metadata=0x{words.DccAddress:X16} enabled={hasDcc} mip={words.MipLevel} layer={view.BaseLayer} layers={view.LayerCount} " +
                $"info=0x{words.Info:X8} control=0x{words.DccControl:X8} clear=0x{words.ClearWords:X16} " +
                $"packedSupported={clearSupported} fixedSupported={fixedClearSupported}");
        }
        if (normalizedDepth != 0) ReportNormalizedSliceRange(normalizedDepth);
        return new ColorTargetResolution(
            request, baseAddress, backingSize, viewExtent, words.MipLevel, view.BaseLayer, samples, targetFormat.ExportMapping,
            clearSupported, fixedClearSupported, clearValue);
    }
}
