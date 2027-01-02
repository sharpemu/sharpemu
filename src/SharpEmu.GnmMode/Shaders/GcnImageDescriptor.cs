// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.GnmMode.Gpu;
using SharpEmu.GnmMode.Libraries.VideoOut;

namespace SharpEmu.GnmMode.Shaders;

// GCN T# (8 dwords) and RDNA2/AGC T# have different image format, width,
// pitch and array fields. Convert only layouts the existing AGC image cache
// can read at the same physical addresses; never reinterpret a GNM tile index
// as an RDNA tile size.
public static class GcnImageDescriptor
{
    private const int MaxTraces = 12000;
    private const uint TranslatedColorLayoutMarker = 1u << 31;
    internal const uint NativeStorageMarker = 1u << 31;
    internal const uint NativeStoreMarker = 1u << 30;
    internal const uint VolumeImageType = 10;
    internal const uint LodCounterBits = (LodCounterSlotMask << LodCounterSlotShift) | (1u << LodCounterEnableShift);
    private const uint LodCounterSlotMask = 0xFF;
    private const int LodCounterSlotShift = 12;
    private const int LodCounterEnableShift = 20;
    private const uint DepthTile = 0;
    private const uint DisplayTile = 10;
    private const uint ThinTile = 14;
    private const uint LastDepthMacroTile = 4;
    private const uint TileMask = 31u << 20;
    private const uint LevelFields = 0xFF000;
    private static readonly uint[] UnifiedFormats = BuildFormats();
    private static readonly ConcurrentDictionary<ulong, byte> TracedLayouts = new();
    private static readonly ConcurrentDictionary<ulong, byte> WarnedLayouts = new();
    private static int _traceCount;
    private static int _warningCount;
    private readonly record struct ColorLayout(uint Pitch, uint Height, uint GcnTile, GuestTileMode HostTile,
        ulong HostAddress, uint HostHeight, ColorTargetWords Words, bool Storage = false, uint Levels = 1);
    private static readonly ConcurrentDictionary<ulong, ColorLayout> ColorTargets = new();
    private readonly record struct ColorView(ulong Address, uint Pitch, uint Tile, uint Width, uint Height, GuestPixelFormat Format,
        uint FragmentsLog2 = 0, uint ArrayLayers = 0, bool Chain = false);
    private static readonly ConcurrentDictionary<ColorView, ColorLayout> ColorTargetViews = new();
    private static readonly ConcurrentDictionary<ColorView, (uint Levels, ulong HostAddress)> AttachmentChains = new();
    private readonly record struct LayeredChain(uint Pitch, uint Width, uint Height, uint Layers, uint Levels, GuestPixelFormat Format, ulong HostAddress);
    private static readonly ConcurrentDictionary<ulong, LayeredChain> LayeredChains = new();
    // Track lookups, including misses, before reading either color map. A collision can only
    // cause an extra invalidation: changing a marked bucket expires all cached descriptors.
    private static readonly int[] ColorLookups = new int[1 << 16];

    private static ref int ColorLookup(ulong address) =>
        ref ColorLookups[(int)(unchecked((address >> 8) * 0x9E37_79B9_7F4A_7C15UL) >> 48)];

    private static void NoteColorLookup(ulong address)
    {
        ref var lookup = ref ColorLookup(address);
        if (Volatile.Read(ref lookup) == 0)
            Interlocked.Exchange(ref lookup, 1);
    }

    private readonly record struct LinearLayout(uint Pitch, uint Width, uint Height, GuestPixelFormat Format);
    private static readonly ConcurrentDictionary<ulong, LinearLayout> LinearPitches = new();
    private readonly record struct DepthLayout(ulong HostAddress, uint Width, uint Height, uint Layers, GuestPixelFormat Format,
        ulong GuestSize, ulong HostSize, uint SamplesLog2);
    private static readonly ConcurrentDictionary<ulong, DepthLayout> DepthTargets = new();
    // Stencil has its own guest base and shadow. Depth copies must never resolve it as a Z plane.
    private static readonly ConcurrentDictionary<ulong, DepthLayout> StencilTargets = new();
    private static readonly ConcurrentDictionary<string, byte> ReportedDepthCopies = new();
    private static readonly ConcurrentDictionary<(ulong From, ulong To, string Result), byte> ReportedColorCopies = new();
    private static int _colorCopyReports;
    private static long _normalizationVersion;

    internal static long NormalizationVersion => Volatile.Read(ref _normalizationVersion);

    internal static uint ColorLayoutKey(uint pitch, uint tile, bool linear) =>
        TranslatedColorLayoutMarker | (pitch << 6) | (tile << 1) | (linear ? 1u : 0u);

    internal static void InvalidateNormalizations(NormalizationInvalidation reason)
    {
        Interlocked.Increment(ref _normalizationVersion);
        if (reason is NormalizationInvalidation.Depth or NormalizationInvalidation.DepthCopy or NormalizationInvalidation.Reset)
            GnmDepthTargets.NoteLayoutChange();
        GnmImageProfile.NormalizationInvalidated(reason);
    }

    internal static bool IsGpuDepthAddress(ulong address) => DepthTargets.ContainsKey(address);
    internal static bool IsGpuStencilAddress(ulong address) => StencilTargets.ContainsKey(address);

    private static ConcurrentDictionary<ulong, DepthLayout> PlaneTargets(uint format) =>
        format == (uint)GuestPixelFormat.Bits8UInt ? StencilTargets : DepthTargets;

    internal static bool TryGetDepthShadow(ulong address, ulong size, out ulong hostAddress)
    {
        hostAddress = 0;
        if (!DepthTargets.TryGetValue(address, out var depth) || depth.HostAddress == address || depth.HostSize < size)
            return false;
        hostAddress = depth.HostAddress;
        return true;
    }

    private static bool IsDepthTarget(ReadOnlySpan<uint> words)
    {
        var address = ((ulong)words[0] | ((ulong)(words[1] & 63) << 32)) << 8;
        var format = UnifiedFormats[((words[1] >> 20) & 63) * 16 + ((words[1] >> 26) & 15)];
        return (format != (uint)GuestPixelFormat.Bits8UInt || ((words[3] >> 20) & 31) == 0) &&
            PlaneTargets(format).TryGetValue(address, out var target) && MatchesDepthSamples(words[3], target.SamplesLog2) &&
            format == (uint)target.Format && (words[2] & 0x3FFF) < target.Width &&
            ((words[2] >> 14) & 0x3FFF) < target.Height && ((words[5] >> 13) & 0x1FFF) < target.Layers;
    }

    private static bool MatchesDepthSamples(uint layout, uint samplesLog2) => (layout >> 28) switch
    {
        9 or 13 => samplesLog2 == 0,
        // MSAA T# uses LAST_LEVEL for the sample exponent, not a mip index.
        14 => samplesLog2 is >= 1 and <= 3 && ((layout >> 12) & 255) == samplesLog2 << 4,
        _ => false,
    };

    internal static void ResetLayouts()
    {
        ColorTargets.Clear();
        ColorTargetViews.Clear();
        AttachmentChains.Clear();
        LayeredChains.Clear();
        Array.Clear(ColorLookups);
        HostLayoutTargets.Reset();
        GrownTargets.Reset();
        LinearPitches.Clear();
        DepthTargets.Clear();
        StencilTargets.Clear();
        ReportedDepthCopies.Clear();
        ReportedColorCopies.Clear();
        _colorCopyReports = 0;
        InvalidateNormalizations(NormalizationInvalidation.Reset);
    }

    internal static void ObserveDepthTarget(ulong guestAddress, ulong hostAddress, uint width, uint height, uint layers,
        GuestPixelFormat format, ulong guestSize, ulong hostSize, uint samplesLog2 = 0)
    {
        var layout = new DepthLayout(hostAddress, width, height, layers, format, guestSize, hostSize, samplesLog2);
        var targets = PlaneTargets((uint)format);
        if (targets.TryGetValue(guestAddress, out var previous) && previous == layout)
            return;
        if (GnmDiagnostics.Log && previous == default)
            Console.Error.WriteLine($"[GNMMODE][TRACE] GPU depth target address=0x{guestAddress:X} host=0x{hostAddress:X} extent={width}x{height} layers={layers} format={format} guestSize=0x{guestSize:X} hostSize=0x{hostSize:X}.");
        targets[guestAddress] = layout;
        InvalidateNormalizations(NormalizationInvalidation.Depth);
    }

    internal static void ObserveColorTarget(ulong guestAddress, in ColorTargetWords target, uint pitch, uint height, uint tile)
    {
        if (guestAddress != 0 && target.Layout != 0 && target.FragmentsLog2 <= target.SamplesLog2)
        {
            if (GnmDiagnostics.Log && !ColorTargets.ContainsKey(guestAddress))
                Console.Error.WriteLine($"[GNMMODE][TRACE] GPU target address=0x{guestAddress:X} host=0x{target.BaseAddress:X} pitch={pitch} height={height} tile={tile} hostTile={target.TileMode} info=0x{target.Info:X8}.");
            var layout = new ColorLayout(pitch, height, tile, target.TileMode, target.BaseAddress, target.Height + 1, target, Levels: target.MaxMip + 1);
            var invalidate = StoreColorTarget(guestAddress, layout);
            if (target.BaseAddress != guestAddress)
                invalidate |= StoreColorTarget(target.BaseAddress, layout);
            if (invalidate)
                InvalidateNormalizations(NormalizationInvalidation.Color);
        }
    }

    internal static (uint Levels, ulong HostAddress) AttachmentChain(ulong address, in ColorTargetWords target, uint pitch, uint tile, uint width, uint height)
    {
        if (AttachmentChains.IsEmpty)
            return (1, address);
        var encoding = GuestPixelFormats.ResolveRenderTargetEncoding(target.Layout, target.NumberType);
        return encoding.IsValid && AttachmentChains.TryGetValue(new ColorView(address, pitch, tile, width, height, encoding.Format), out var chain)
            ? chain : (1, address);
    }

    internal static bool TryBindLayeredLevel(ulong address, uint pitch, uint rows, uint tile, ref ColorTargetWords target)
    {
        if (LayeredChains.IsEmpty || tile != ThinTile || target.SamplesLog2 != 0 || target.FragmentsLog2 != 0)
            return false;
        var encoding = GuestPixelFormats.ResolveRenderTargetEncoding(target.Layout, target.NumberType);
        if (!encoding.IsValid)
            return false;
        foreach (var (start, chain) in LayeredChains)
        {
            if (address < start || encoding.Format != chain.Format || target.SliceMax >= chain.Layers ||
                !GcnSampledImageDetiler.TryFindThinLevel(address - start, chain.Pitch, chain.Height, chain.Layers, chain.Levels, chain.Format, out var level, out var levelPitch, out var levelHeight) ||
                levelPitch != pitch || levelHeight != rows)
                continue;
            target = target with
            {
                BaseAddress = chain.HostAddress,
                View = target.View | (level << 26),
                Attrib2 = (chain.Height - 1) | ((chain.Width - 1) << 14) | ((chain.Levels - 1) << 28),
                Attrib3 = (1u << 24) | ((uint)GuestTileMode.RenderTarget << 14) | (chain.Layers - 1),
                TileOverride = null,
                GuestLayoutKey = 0,
                CmaskSliceBytes = 0,
            };
            return true;
        }
        return false;
    }

    private static bool CanChainAttachment(in ColorView view, in ColorLayout target) =>
        !target.Storage && target.HostTile == GuestTileMode.RenderTarget && target.HostAddress == view.Address &&
        target.Words.SliceStart == 0 && target.Words.SliceMax == 0;

    private static uint AttachmentChainBytes(in ColorView view, uint levels)
    {
        var bytes = GuestPixelFormats.RenderTargetBytesPerElement(view.Format);
        return TileGeometry.TryGetRenderTargetMipLayout(view.Width, view.Height, TileGeometry.RenderTargetPitch(view.Width, bytes), bytes, levels,
            out var tiled, null, null) ? tiled.Size : 0;
    }

    private static bool FitsAttachmentChain(in ColorView view, in ColorLayout target, uint levels, bool padded) =>
        CanChainAttachment(view, target) && AttachmentChainBytes(view, levels) is > 0 and var size &&
        size <= GcnSampledImageDetiler.ThinChainBytes(view.Pitch, view.Height, levels, padded, view.Format);

    private static uint FullChainLevels(uint width, uint height) => 1u + (uint)System.Numerics.BitOperations.Log2(Math.Max(width, height));

    private static uint ChainLevels(ReadOnlySpan<uint> words, uint width, uint height) => (words[3] & (1u << 25)) != 0
        ? FullChainLevels(width, height) : ((words[3] >> 16) & 15) + 1;

    private static bool NoteAttachmentChain(ReadOnlySpan<uint> words, GcnSampledImageDetiler? detiler, bool allowPreparation)
    {
        var firstLevel = (words[3] >> 12) & 15;
        var lastLevel = (words[3] >> 16) & 15;
        if (words[3] >> 28 != 9 || ((words[3] >> 20) & 31) != ThinTile || firstLevel == 0 || firstLevel > lastLevel ||
            (words[4] & 0x1FFF) != 0 || words[5] != 0)
            return false;
        var width = (words[2] & 0x3FFF) + 1;
        var height = ((words[2] >> 14) & 0x3FFF) + 1;
        var format = (GuestPixelFormat)UnifiedFormats[(((words[1] >> 20) & 63) << 4) | ((words[1] >> 26) & 15)];
        var view = new ColorView(((ulong)words[0] | ((ulong)(words[1] & 63) << 32)) << 8, ((words[4] >> 13) & 0x3FFF) + 1, ThinTile, width, height, format);
        var padded = (words[3] & (1u << 25)) != 0;
        var levels = ChainLevels(words, width, height);
        if (!ColorTargetViews.TryGetValue(view, out var target) || target.Levels > firstLevel || !CanChainAttachment(view, target))
            return false;
        var hostAddress = view.Address;
        var fits = FitsAttachmentChain(view, target, levels, padded);
        if (!fits)
        {
            levels = FullChainLevels(width, height);
            if (detiler is null || AttachmentChainBytes(view, levels) == 0)
                return false;
        }
        if (!allowPreparation)
            throw new SerialResolveRequiredException("gcn attachment mip chain");
        if (!fits && !detiler!.TryAllocateAttachmentChain(AttachmentChainBytes(view, levels), out hostAddress))
            return false;
        AttachmentChains[view] = (levels, hostAddress);
        var grown = target with
        {
            HostAddress = hostAddress,
            Levels = levels,
            Words = target.Words with { BaseAddress = hostAddress, Attrib2 = (target.Words.Attrib2 & 0x0FFFFFFF) | ((levels - 1) << 28) },
        };
        GrownTargets.Note(hostAddress, view.Address);
        ColorTargetViews[view] = grown;
        if (ColorTargets.TryGetValue(view.Address, out var latest) && latest == target)
            ColorTargets[view.Address] = grown;
        if (hostAddress != view.Address)
            ColorTargets[hostAddress] = grown;
        InvalidateNormalizations(NormalizationInvalidation.Color);
        return true;
    }

    private static bool StoreColorTarget(ulong address, in ColorLayout layout)
    {
        var changed = !ColorTargets.TryGetValue(address, out var previous) || previous with { Words = layout.Words } != layout ||
            previous.Words.Width != layout.Words.Width || previous.Words.GuestLayoutKey != layout.Words.GuestLayoutKey ||
            previous.Words.Layout != layout.Words.Layout || previous.Words.NumberType != layout.Words.NumberType ||
            previous.Words.FragmentsLog2 != layout.Words.FragmentsLog2;
        if (changed)
            RememberColorView(address, in layout);
        ColorTargets[address] = layout;
        // Publish both maps before consuming the mark. A racing lookup either sees the
        // new layout or forces the version check on its deferred work to fail.
        return changed && Interlocked.Exchange(ref ColorLookup(address), 0) != 0;
    }

    private static void RememberColorView(ulong address, in ColorLayout layout)
    {
        if (layout.GcnTile is not (10 or 14) || (layout.Words.GuestLayoutKey == 0 && layout.Words.FragmentsLog2 == 0))
            return;

        var encoding = GuestPixelFormats.ResolveRenderTargetEncoding(layout.Words.Layout, layout.Words.NumberType);
        if (encoding.IsValid)
        {
            ColorTargetViews[new ColorView(address, layout.Pitch, layout.GcnTile, layout.Words.Width + 1,
                layout.HostHeight, encoding.Format, layout.Words.FragmentsLog2)] = layout;
        }
    }

    internal static void ReportColorCopy(ulong source, ulong destination, ulong size, string result)
    {
        if (Volatile.Read(ref _colorCopyReports) >= 32 ||
            ReportedColorCopies.ContainsKey((source, destination, result))) return;
        var hasSource = ColorTargets.TryGetValue(source, out var from);
        var hasDestination = ColorTargets.TryGetValue(destination, out var to);
        if ((!hasSource && !hasDestination) || !ReportedColorCopies.TryAdd((source, destination, result), 0)) return;
        Interlocked.Increment(ref _colorCopyReports);
        static string Describe(ColorLayout layout) => layout.Pitch == 0 ? "unknown" :
            $"{layout.Pitch}x{layout.Height}/{layout.HostHeight},tile={layout.GcnTile},info=0x{layout.Words.Info:X},samples={layout.Words.SamplesLog2}";
        Console.Error.WriteLine($"[GNMMODE][INFO] Color copy {result} bytes=0x{size:X} from=0x{source:X} ({Describe(from)}) to=0x{destination:X} ({Describe(to)}).");
    }

    internal static bool TryResolveColorCopy(ulong source, ulong destination, ulong size,
        out ImageRequest sourceRequest, out ImageRequest destinationRequest)
    {
        sourceRequest = destinationRequest = default;
        NoteColorLookup(source);
        if (!ColorTargets.TryGetValue(source, out var sourceLayout) || sourceLayout.GcnTile != 14 ||
            sourceLayout.Words.Dimension != 1 || sourceLayout.Words.MaxMip != 0 || sourceLayout.Words.SliceStart != 0 ||
            sourceLayout.Words.SliceMax != 0 || sourceLayout.Words.SamplesLog2 != 0 ||
            ImageRequestBuilders.ColorTarget(sourceLayout.Words, 15, 0, false) is not { } resolved ||
            !CoversColorSurface(sourceLayout, resolved.Request.Description.BytesPerBlock, size))
            return false;

        var to = sourceLayout with { HostAddress = destination, Words = sourceLayout.Words with { BaseAddress = destination } };
        NoteColorLookup(destination);
        var registered = ColorTargets.TryGetValue(destination, out var known);
        var replace = false;
        var multisampleAlias = registered && known.Words.SamplesLog2 != 0;
        if (multisampleAlias)
        {
            // A single-sample copy can share the base of an MSAA attachment.
            // Keep the attachment and its remaining samples intact in the layout
            // table, and expose the copied range only through an exact 2D view.
            if (known.HostAddress != destination || known.GcnTile != sourceLayout.GcnTile ||
                known.Words.Dimension != 1 || known.Words.SliceStart != 0 || known.Words.SliceMax != 0 ||
                known.Words.MaxMip != 0 || known.Words.MipLevel != 0 || known.Words.DccEnabled ||
                known.Pitch != sourceLayout.Pitch || known.Words.Width != sourceLayout.Words.Width ||
                known.HostHeight != sourceLayout.HostHeight || to.Words.GuestLayoutKey == 0)
                return false;
        }
        else if (registered)
        {
            if (known.GcnTile != sourceLayout.GcnTile)
                return false;
            if (known.Pitch == sourceLayout.Pitch && known.Height == sourceLayout.Height &&
                known.HostHeight == sourceLayout.HostHeight && known.Words.Info == sourceLayout.Words.Info)
                to = known;
            else
            {
                // A full surface copy can repurpose the base of a smaller attachment.
                // Do not redirect an alias or replace a surface that is only partly covered.
                if (known.HostAddress != destination || known.Words.Dimension != 1 || known.Words.MaxMip != 0 ||
                    known.Words.SliceStart != 0 || known.Words.SliceMax != 0 || known.Words.DccEnabled)
                    return false;
                // Coverage is measured in bytes of the old allocation. A complete
                // overwrite does not read or convert the destination's old format.
                var encoding = GuestPixelFormats.ResolveRenderTargetEncoding(known.Words.Layout, known.Words.NumberType);
                var bytes = encoding.IsValid ? GuestPixelFormats.RenderTargetBytesPerElement(encoding.Format) : 0;
                if (bytes == 0 || (ulong)known.Pitch * known.Height * bytes > size) return false;
                replace = true;
            }
        }
        if (ImageRequestBuilders.ColorTarget(to.Words, 15, 0, false) is not { } target)
            return false;
        sourceRequest = resolved.Request;
        destinationRequest = target.Request;
        if (multisampleAlias)
        {
            var view = new ColorView(destination, to.Pitch, to.GcnTile, to.Words.Width + 1,
                to.HostHeight, target.Request.Description.GuestFormat);
            if (!ColorTargetViews.TryAdd(view, to))
            {
                if (!ColorTargetViews.TryGetValue(view, out var existing) || existing.HostAddress != destination ||
                    existing.Words.GuestLayoutKey != to.Words.GuestLayoutKey)
                    return false;
                if (existing.HostTile == to.HostTile)
                    return true;
                // A later CB binding can reveal enough padded rows for a tiled host image.
                // Refresh only the copied view, leaving the MSAA attachment registered.
                if (!ColorTargetViews.TryUpdate(view, to, existing))
                    return false;
            }
            if (to.HostTile == GuestTileMode.Linear) HostLayoutTargets.Mark(destination);
            InvalidateNormalizations(NormalizationInvalidation.ColorCopy);
        }
        else if (!registered || replace)
        {
            if (!(replace ? ColorTargets.TryUpdate(destination, to, known) : ColorTargets.TryAdd(destination, to)))
                return false;
            RememberColorView(destination, in to);
            if (to.Storage && to.HostTile == GuestTileMode.Linear) HostLayoutTargets.Mark(destination);
            InvalidateNormalizations(NormalizationInvalidation.ColorCopy);
        }
        return true;
    }

    private static bool CoversColorSurface(in ColorLayout layout, uint bytes, ulong size)
    {
        if (size == (ulong)layout.Pitch * layout.Height * bytes) return true;
        // Storage T# has no CB_COLOR_SLICE. A full tiled copy can include the
        // trailing rows even when the host image stores only visible texels.
        return layout.Storage && layout.Pitch == TileGeometry.RenderTargetPitch(layout.Words.Width + 1, bytes) &&
            TileGeometry.TryGetRenderTargetSize(layout.Words.Width + 1, layout.Height, layout.Pitch, bytes, out var tiled) &&
            tiled.Size == size;
    }

    internal static bool TryResolveDepthCopy(ulong source, ulong destination, ulong size, Func<ulong, ulong?>? allocate,
        out ImageRequest sourceRequest, out ImageRequest destinationRequest)
    {
        sourceRequest = destinationRequest = default;
        var sourceKnown = DepthTargets.TryGetValue(source, out var depth);
        if (GnmDiagnostics.Log && ReportedDepthCopies.Count < 64)
        {
            DepthTargets.TryGetValue(destination, out var observedDestination);
            var details = $"from=0x{source:X} to=0x{destination:X} bytes=0x{size:X} sourceKnown={sourceKnown} source={depth} destination={observedDestination}";
            if (ReportedDepthCopies.TryAdd(details, 0))
                Console.Error.WriteLine($"[GNMMODE][TRACE] Depth copy lookup {details}.");
        }
        if (!sourceKnown || depth.GuestSize == 0 || size < depth.GuestSize || depth.HostSize == 0)
            return false;

        var target = depth with { HostAddress = destination };
        var observed = DepthTargets.TryGetValue(destination, out var known);
        var matches = observed && known with { HostAddress = depth.HostAddress } == depth;
        if (observed && !matches && (known.GuestSize == 0 || known.GuestSize > size))
            return false;
        if (matches)
            target = known;
        else if ((destination & 0xFFFF) != 0 || depth.HostSize > size)
        {
            if (allocate?.Invoke(depth.HostSize) is not { } shadow || shadow == 0 || (shadow & 0xFFFF) != 0)
                return false;
            target = target with { HostAddress = shadow };
        }

        sourceRequest = DepthCopyRequest(depth.HostAddress, depth.HostSize);
        destinationRequest = DepthCopyRequest(target.HostAddress, target.HostSize);
        if (!matches)
        {
            if (!(observed ? DepthTargets.TryUpdate(destination, target, known) : DepthTargets.TryAdd(destination, target)))
                return false;
            InvalidateNormalizations(NormalizationInvalidation.DepthCopy);
        }
        return true;
    }

    private static ImageRequest DepthCopyRequest(ulong address, ulong size)
    {
        var description = ImageDescription.Create();
        description.Data = new GuestSpan(address, size);
        return new ImageRequest(description, default, ImageRole.DepthTarget);
    }

    // A GCN texture is converted into a linear chain the translator writes whole, so every level
    // is there: it never takes the resident-levels image of a streamed texture.
    private static TextureRequestResolution WholeChain(TextureRequestResolution resolution, uint layoutKey = 0)
    {
        resolution.Request = ImageRequestBuilders.WithWholeMipChain(resolution.Request);
        resolution.Request.Description.GuestLayoutKey = layoutKey;
        return resolution;
    }

    internal static TextureRequestResolution ResolveTexture(ReadOnlySpan<uint> words, in ShaderImageShape shape,
        ulong shaderHash, int imageIndex)
    {
        var descriptor = new TextureDescriptorWords(words);
        // Normalized GCN color descriptors have no AGC metadata. Carry the source layout with the binding
        // so deferred recording sees the layout that was observed when the descriptor was translated.
        var layoutKey = (descriptor[7] & TranslatedColorLayoutMarker) != 0 ? descriptor[7] : 0u;
        if (descriptor.TileMode == GuestTileMode.Linear &&
            LinearPitches.TryGetValue(descriptor.BaseAddress, out var linear) &&
            linear.Width == descriptor.Width + 1 && linear.Height == descriptor.Height + 1 &&
            linear.Format == descriptor.Format && TileGeometry.TryGetElementLayout(linear.Format, out var element))
        {
            var pitched = WholeChain(ImageRequestBuilders.Texture(words, shape, shaderHash, imageIndex), layoutKey);
            var pitchedRequest = pitched.Request;
            var size = (linear.Pitch + (ulong)element.TexelWidth - 1) / element.TexelWidth *
                ((linear.Height + (ulong)element.TexelHeight - 1) / element.TexelHeight) * element.Bytes *
                pitchedRequest.Description.TransferLayers;
            pitchedRequest.Description.Pitch = linear.Pitch;
            pitchedRequest.Description.Data = new GuestSpan(descriptor.BaseAddress, size);
            pitchedRequest.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = size, Pitch = linear.Pitch, Height = linear.Height };
            return pitched with { Request = pitchedRequest };
        }
        if (descriptor.TileMode != GuestTileMode.RenderTarget)
        {
            var texture = WholeChain(ImageRequestBuilders.Texture(words, shape, shaderHash, imageIndex), layoutKey);
            // A sampled MSAA Z plane needs the depth backing even for non-comparison loads.
            // Keep the shader's numeric view and avoid a multisample color-to-depth copy.
            if (descriptor.TileMode == GuestTileMode.Depth && !shape.Storage && texture.Request.Description.Samples > 1 &&
                DepthFormatRule.FindByGuestFormat(descriptor.Format) is { } rule)
                texture.Request.Description.PixelFormat = rule.DepthAttachmentFormat;
            return texture;
        }
        NoteColorLookup(descriptor.BaseAddress);
        if (ColorTargets.TryGetValue(descriptor.BaseAddress, out var color) && TileGeometry.IsExplicitTileMode(color.HostTile) &&
            (layoutKey == 0 || layoutKey == color.Words.GuestLayoutKey))
            return WholeChain(ImageRequestBuilders.Texture(words, shape, shaderHash, imageIndex, color.HostTile), layoutKey);

        // GNM placements can be 32 KiB aligned. Only known GPU attachments use the
        // shared host layout; CPU-resident GCN tiles still require a real detiler.
        var aligned = words.ToArray();
        var address = (descriptor.BaseAddress + 0xFFFFUL) & ~0xFFFFUL;
        aligned[0] = (uint)(address >> 8);
        aligned[1] = (aligned[1] & ~63u) | (uint)(address >> 40);
        var resolution = WholeChain(ImageRequestBuilders.Texture(aligned, shape, shaderHash, imageIndex), layoutKey);
        var request = resolution.Request;
        request.Description.Data = request.Description.Data with { Address = descriptor.BaseAddress };
        return resolution with { Request = request };
    }

    public static uint[] Normalize(ReadOnlySpan<uint> words, ShaderStage stage, ulong shaderHash, string source)
        => Normalize(words, stage, shaderHash, source, null);

    internal static uint[] Normalize(ReadOnlySpan<uint> words, ShaderStage stage, ulong shaderHash,
        string source, GcnSampledImageDetiler? detiler, bool deferPreparation = false, bool allowPreparation = true)
    {
        var start = GnmImageProfile.Start();
        var normalized = NormalizeCore(words, stage, shaderHash, source, detiler, deferPreparation, allowPreparation);
        GnmImageProfile.Normalized(start);
        return normalized;
    }

    private static uint[] NormalizeCore(ReadOnlySpan<uint> words, ShaderStage stage, ulong shaderHash,
        string source, GcnSampledImageDetiler? detiler, bool deferPreparation, bool allowPreparation)
    {
        if (words.Length is not (4 or 8))
            return Trace(words, stage, shaderHash, source, "invalid-descriptor-length", []);

        if (words[0] == 0 && (words[1] & 63) == 0)
            return new uint[8];

        if (words.Length < 8)
            return Trace(words, stage, shaderHash, source, "missing-gcn-extended-fields", []);

        if ((words[5] & NativeStorageMarker) != 0)
        {
            var unmarked = words.ToArray();
            unmarked[5] &= ~(NativeStorageMarker | NativeStoreMarker);
            var store = (words[5] & NativeStoreMarker) != 0;
            if (IsColorTarget(unmarked, out _, store, allowPreparation) || IsDepthTarget(unmarked) ||
                (store && (TryRegisterStorageView(unmarked, detiler, allowPreparation) || TryRegisterDepthStorage(unmarked, allowPreparation))))
                return NormalizeCore(unmarked, stage, shaderHash, source, detiler, deferPreparation, allowPreparation);
            if (store && NoteAttachmentChain(unmarked, detiler, allowPreparation) && IsColorTarget(unmarked, out _, store, allowPreparation))
                return NormalizeCore(unmarked, stage, shaderHash, source, detiler, deferPreparation, allowPreparation);
            if (((words[3] >> 20) & 31) <= LastDepthMacroTile)
            {
                var color = words.ToArray();
                color[3] = (color[3] & ~TileMask) | (ThinTile << 20);
                unmarked[3] = color[3];
                if (IsColorTarget(unmarked, out _, store, allowPreparation) ||
                    (store && IsWholeColorStore(unmarked) && TryRegisterStorageView(unmarked, detiler, allowPreparation)))
                    return NormalizeCore(color, stage, shaderHash, source, detiler, deferPreparation, allowPreparation);
                return Trace(words, stage, shaderHash, source, store ? "unsupported-depth-tiled-store" : "unsupported-depth-tiled-load", []);
            }
            return store && ((words[3] >> 20) & 31) is DepthTile or DisplayTile or ThinTile
                ? Trace(unmarked, stage, shaderHash, source, words[3] >> 28 == 13 ? "unsupported-tiled-array-store" : "unsupported-tiled-store", [])
                : new uint[8];
        }

        if (((words[3] >> 20) & 31) <= LastDepthMacroTile && words[3] >> 28 is 9 or 13 && !IsDepthTarget(words))
        {
            var color = words.ToArray();
            color[3] = (color[3] & ~TileMask) | (ThinTile << 20);
            if (IsColorTarget(color, out _, allowPreparation: allowPreparation))
                return NormalizeCore(color, stage, shaderHash, source, detiler, deferPreparation, allowPreparation);
        }

        var data = (words[1] >> 20) & 63;
        var number = (words[1] >> 26) & 15;
        var widthMinusOne = words[2] & 0x3FFF;
        var heightMinusOne = (words[2] >> 14) & 0x3FFF;
        var baseLevel = (words[3] >> 12) & 15;
        var lastLevel = (words[3] >> 16) & 15;
        var tile = (words[3] >> 20) & 31;
        var microTiled = tile is 13 or 19;
        var type = words[3] >> 28;
        var pitch = ((words[4] >> 13) & 0x3FFF) + 1;
        var baseArray = words[5] & 0x1FFF;
        var lastArray = (words[5] >> 13) & 0x1FFF;
        if (type == 11)
            lastArray = Math.Min(lastArray, ((words[4] & 0x1FFF) + 1) * 6 - 1);
        var format = UnifiedFormats[(data << 4) | number];
        var bytes = BytesPerTexel(data);
        var addressBase = ((ulong)words[0] | ((ulong)(words[1] & 63) << 32)) << 8;
        var colorTarget = IsColorTarget(words, out var target);
        var storedChain = colorTarget && target.Levels > 1;
        var missingLevels = 0u;
        if (colorTarget && !target.Storage && target.Levels == 1 && type == 9 && tile == ThinTile && baseLevel == 0 && (words[3] & (LevelFields | (1u << 25))) != 0)
        {
            storedChain = true;
            missingLevels = lastLevel;
        }
        if (storedChain)
            lastLevel = Math.Min(lastLevel, target.Levels - 1);
        var depthTarget = PlaneTargets(format).TryGetValue(addressBase, out var depth) && !colorTarget &&
            (format != (uint)GuestPixelFormat.Bits8UInt || tile == 0) &&
            MatchesDepthSamples(words[3], depth.SamplesLog2) && format == (uint)depth.Format &&
            widthMinusOne < depth.Width && heightMinusOne < depth.Height && lastArray < depth.Layers;
        var rowTexels = bytes == 0 ? 0 : 256 / bytes * BlockWidth(data);
        // Tile 8 stores the largest level first. Repack it into the host's smallest-first chain.
        var biasedPair = data == 5 && number == 10;
        var linearChain = tile == 8 && type == 9 && !colorTarget && !depthTarget && detiler is not null &&
            (lastLevel != 0 || biasedPair || GcnSampledImageDetiler.HasLowTenBitRed((GuestPixelFormat)format)) && bytes is 4 or 8 or 16 && BlockWidth(data) == 1 &&
            pitch > widthMinusOne && baseLevel <= lastLevel;
        if (linearChain && biasedPair)
            format = (uint)GuestPixelFormat.Bits16_16SNorm;
        var linearRepack = !colorTarget && !depthTarget && !microTiled && !linearChain && rowTexels != 0 &&
            pitch != (widthMinusOne + rowTexels) / rowTexels * rowTexels;

        var thinVolumeChain = type == VolumeImageType && tile == 13 && baseLevel == 0 && BlockWidth(data) == 4;
        var thickVolumeChain = type == VolumeImageType && tile == 19 && !colorTarget && !depthTarget && baseLevel <= lastLevel;
        string? failure = null;
        if (type is < 8 or > 13 && !(type == 14 && (depthTarget || colorTarget)))
            failure = $"unsupported-gcn-image-type:{type}";
        else if (format == uint.MaxValue || bytes == 0)
            failure = $"unmapped-gcn-format:{data}/{number}";
        else if (!colorTarget && !depthTarget && (tile is not (8 or 13 or 19 or 31) || (microTiled && detiler is null)))
            failure = $"gcn-tiling-needs-detile:index-{tile}";
        else if (tile == 19 && type != VolumeImageType)
            failure = $"gcn-tile19-unsupported-shape:type={type}";
        else if (tile == 13 && (type is not (8 or 9 or 10 or 11 or 12 or 13) || (type is 8 or 12 && heightMinusOne != 0)))
            failure = $"gcn-tile13-unsupported-shape:type={type},height={heightMinusOne + 1},bytes={bytes}";
        else if (!linearChain && !storedChain && !thinVolumeChain && !thickVolumeChain && type != 14 && (baseLevel != 0 || lastLevel != 0) &&
            (tile != 13 || type is not (8 or 9 or 11 or 12 or 13) || colorTarget || depthTarget || baseLevel > lastLevel))
            failure = $"gcn-mip-layout-unimplemented:{baseLevel}-{lastLevel}";
        else if (((words[3] >> 25) & 1) != 0 && !linearChain && !storedChain && (!microTiled || colorTarget || depthTarget))
            failure = "gcn-pow2-padding-unimplemented";
        else if (((words[3] >> 27) & 1) != 0)
            failure = "gcn-atc-unimplemented";
        else if (((words[6] >> 21) & 1) != 0 && !depthTarget)
            failure = "gcn-compressed-metadata-unimplemented";
        else if (linearRepack && (type is not (9 or 11 or VolumeImageType) || pitch <= widthMinusOne ||
            baseArray != 0 || (type != 11 && lastArray != 0) || (type == 11 && (ulong)pitch * (heightMinusOne + 1) * bytes % 256 != 0)))
            failure = $"gcn-linear-pitch-mismatch:{pitch}";
        else if (type is 11 or 12 or 13 && baseArray > lastArray)
            failure = $"gcn-invalid-array-range:{baseArray}-{lastArray}";
        else if (type is not (11 or 12 or 13) && (baseArray != 0 || lastArray != 0))
            failure = $"gcn-unexpected-array-range:{baseArray}-{lastArray}";

        if (failure is not null)
            return Trace(words, stage, shaderHash, source, failure, []);

        var tileAsLinear = tile == 13 && widthMinusOne == 0 && heightMinusOne == 0 && lastLevel == 0 &&
            bytes <= 4 && BlockWidth(data) == 1;
        ulong? detiledAddress = null;
        var minLod = (words[1] >> 8) & 0xFFF;
        if (linearChain || (microTiled && !colorTarget && !tileAsLinear))
        {
            var slices = type == VolumeImageType ? (words[4] & 0x1FFF) + 1 : lastArray + 1;
            var sourceSlices = type == 11 ? ((words[4] & 0x1FFF) + 1) * 6
                : type is 12 or 13 ? Math.Max((words[4] & 0x1FFF) + 1, slices) : slices;
            if (((words[3] >> 25) & 1) != 0 && (type is 11 or 12 or 13 || tile == 19 || thinVolumeChain))
                sourceSlices = System.Numerics.BitOperations.RoundUpToPowerOf2(sourceSlices);
            var firstLevel = tile == 13 ? baseLevel : 0;
            if (!detiler!.TryDetile(words, widthMinusOne + 1, heightMinusOne + 1, pitch, slices, lastLevel + 1,
                    ((words[3] >> 25) & 1) != 0, (GuestPixelFormat)format,
                    out var destination, out var error, deferPreparation, allowPreparation, sourceSlices, firstLevel))
                return Trace(words, stage, shaderHash, source, error, []);
            detiledAddress = destination;
            if (firstLevel != 0)
            {
                widthMinusOne = Math.Max((widthMinusOne + 1) >> (int)firstLevel, 1) - 1;
                heightMinusOne = Math.Max((heightMinusOne + 1) >> (int)firstLevel, 1) - 1;
                lastLevel -= firstLevel;
                baseLevel = 0;
                minLod -= Math.Min(minLod, firstLevel << 8);
            }
        }
        if (linearRepack)
        {
            var layout = new LinearLayout(pitch, widthMinusOne + 1, heightMinusOne + 1, (GuestPixelFormat)format);
            if (!LinearPitches.TryGetValue(addressBase, out var current) || current != layout)
            {
                if (!allowPreparation)
                    throw new SerialResolveRequiredException("gcn linear image layout");
                LinearPitches[addressBase] = layout;
                InvalidateNormalizations(NormalizationInvalidation.Linear);
            }
        }
        else if (tile != 13 && !colorTarget && !depthTarget)
        {
            if (LinearPitches.ContainsKey(addressBase))
            {
                if (!allowPreparation)
                    throw new SerialResolveRequiredException("gcn linear image layout");
                if (LinearPitches.TryRemove(addressBase, out _))
                    InvalidateNormalizations(NormalizationInvalidation.Linear);
            }
        }

        // GCN W2 WIDTH[13:0] is contiguous. AGC moves its low two bits to
        // W1[31:30] and the other twelve bits to W2[11:0].
        // GCN W5 carries array slices; AGC carries them in W4.
        var lastSlice = type is 11 or 12 or 13 ? lastArray : words[4] & 0x1FFF;
        var translatedAddress = detiledAddress ?? (colorTarget ? target.HostAddress : depthTarget ? depth.HostAddress : addressBase);
        // GCN color slices may allocate padded rows (e.g. 1088 for a 1080p
        // texture). Match full-width views to the GPU attachment's host extent
        // so sampling reuses its rendered image instead of uploading guest bytes.
        var textureHeight = heightMinusOne + 1;
        var fullColorSlice = colorTarget && widthMinusOne + 1 == target.Pitch &&
            target.Height - textureHeight < 64;
        var translatedHeight = fullColorSlice ? target.HostHeight - 1 : heightMinusOne;
        var layoutKey = colorTarget && type is 9 or 13 && baseLevel == 0 && lastLevel == 0 &&
            widthMinusOne == target.Words.Width && translatedHeight == target.Words.Height
            ? target.Words.GuestLayoutKey : 0;
        // A translated color target carries its internal layout in the target state, outside the AGC T# tile field.
        var translatedTile = TileGeometry.IsExplicitTileMode(target.HostTile) ? GuestTileMode.RenderTarget : target.HostTile;
        var countsLods = ((words[6] >> LodCounterEnableShift) & 1) != 0;
        var maxLevel = storedChain ? target.Levels - 1 : lastLevel;
        uint[] normalized =
        [
            (uint)(translatedAddress >> 8),
            (minLod << 8) | (uint)((translatedAddress >> 40) & 63)
                | (format << 20) | ((widthMinusOne & 3) << 30),
            (widthMinusOne >> 2) | (translatedHeight << 14),
            (words[3] & 0xF0000FFF) | (baseLevel << 12) | (lastLevel << 16)
                | (colorTarget ? (uint)translatedTile << 20 : depthTarget ? (uint)GuestTileMode.Depth << 20 : 0),
            lastSlice | (baseArray << 16),
            (maxLevel << 4) | (countsLods ? ResourceSnapshot.MipStatisticsEnableWordMask : 0), // AGC MAX_MIP; other AGC-only fields stay zero
            countsLods ? (words[6] >> LodCounterSlotShift) & LodCounterSlotMask : 0,
            layoutKey,
        ];
        if (missingLevels != 0)
            return Trace(words, stage, shaderHash, source, $"attachment-has-no-stored-mips:0-{missingLevels}", normalized);
        if (!GnmDiagnostics.LogImages || !IsUntraced(words, shaderHash))
            return normalized;
        return Trace(words, stage, shaderHash, source,
            colorTarget ? "converted-gpu-color-target" :
                depthTarget ? "converted-gpu-depth-target" :
                tileAsLinear ? "converted-tile13-single-texel" :
                microTiled ? $"converted-tile{tile}-detiled:srcPitch={pitch},layers={lastArray + 1},levels={lastLevel + 1}" :
                linearRepack ? $"converted-linear-pitched:pitch={pitch}" : "converted-linear",
            normalized);
    }

    private static bool IsWholeColorStore(ReadOnlySpan<uint> words)
    {
        if (!IsFullStorageView(words))
            return false;

        var components = Gfx10UnifiedFormat.ComponentCount((words[1] >> 20) & 63);
        if (components == 0)
            return false;

        var selectors = words[3];
        var missing = ((1u << (int)components) - 1) << 4;
        for (var i = 0; i < 4; i++, selectors >>= 3)
            missing &= ~(1u << (int)(selectors & 7));
        return missing == 0;
    }

    // One uncompressed mip, from slice zero through the declared last slice.
    private static bool IsFullStorageView(ReadOnlySpan<uint> words) =>
        (words[3] & 0x0A0FF000) == 0 && (words[6] & (1u << 21)) == 0 &&
        words[5] == ((words[4] & 0x1FFF) << 13);

    private static bool IsFullStorageChain(ReadOnlySpan<uint> words) =>
        words[3] >> 28 == 9 && (words[3] & 0x0800F000) == 0 && (words[6] & (1u << 21)) == 0 && words[5] == 0;

    private static uint ArrayLayersOf(ReadOnlySpan<uint> words) =>
        ((words[4] & 0x1FFF) + 1) * (words[3] >> 28 == 11 ? 6u : 1u);

    private static bool IsLayeredStorageChain(ReadOnlySpan<uint> words) =>
        words[3] >> 28 is 11 or 13 && (words[3] & 0x0A000000) == 0x02000000 && (words[6] & (1u << 21)) == 0 &&
        ((words[3] >> 12) & 15) <= ((words[3] >> 16) & 15) && (words[5] & 0x1FFF) <= ((words[5] >> 13) & 0x1FFF) &&
        ((words[5] >> 13) & 0x1FFF) < ArrayLayersOf(words) &&
        (words[3] >> 28 == 13 || (words[2] & 0x3FFF) == ((words[2] >> 14) & 0x3FFF));

    // A compute pass can produce a tiled surface without ever binding it as a color attachment.
    // Only a store establishes a GPU view. Reads must match the full view, including format and pitch.
    private static bool TryRegisterStorageView(ReadOnlySpan<uint> words, GcnSampledImageDetiler? detiler, bool allowPreparation)
    {
        var type = words[3] >> 28;
        var levels = ((words[3] >> 16) & 15) + 1;
        var padded = (words[3] & (1u << 25)) != 0;
        var layeredChain = IsLayeredStorageChain(words);
        if (((words[3] >> 20) & 31) != 14 || (!layeredChain &&
            (type is not (9 or 13) || !(levels == 1 && !padded ? IsFullStorageView(words) : IsFullStorageChain(words)) ||
             (type == 9 && (words[4] & 0x1FFF) != 0))))
            return false;

        var width = (words[2] & 0x3FFF) + 1;
        var height = ((words[2] >> 14) & 0x3FFF) + 1;
        var pitch = ((words[4] >> 13) & 0x3FFF) + 1;
        var data = (words[1] >> 20) & 63;
        var number = (words[1] >> 26) & 15;
        var format = (GuestPixelFormat)UnifiedFormats[(data << 4) | number];
        if (width > pitch || data is < 1 or > 14 or 13 || (uint)format == uint.MaxValue ||
            !TileGeometry.TryGetElementLayout(format, out var element) || element.TexelWidth != 1 || element.TexelHeight != 1)
            return false;

        var address = ((ulong)words[0] | ((ulong)(words[1] & 63) << 32)) << 8;
        var layers = type == 9 ? 0 : ArrayLayersOf(words);
        // A padded storage view can expose just one mip at a time, starting with level zero.
        // Reserve the complete host chain up front so later stores preserve earlier levels.
        var singlePaddedView = layeredChain || (padded && levels == 1);
        if (singlePaddedView)
            levels = 1u + (uint)System.Numerics.BitOperations.Log2(Math.Max(width, height));
        var view = new ColorView(address, pitch, 14, width, height, format, ArrayLayers: layers, Chain: levels > 1);
        if (ColorTargetViews.TryGetValue(view, out var known) && known.Levels >= levels)
            return true;
        var hostAddress = address;
        // Without CB_COLOR_SLICE only the visible rows are guaranteed to fit.
        var hostTile = GuestTileMode.RenderTarget;
        if (layeredChain)
        {
            var bytes = (ulong)AttachmentChainBytes(view, levels) * layers;
            if (bytes == 0 || bytes > uint.MaxValue || detiler is null)
                return false;
            if (!allowPreparation)
                throw new SerialResolveRequiredException("gcn storage mip backing");
            if (!detiler.TryAllocateAttachmentChain(bytes, out hostAddress))
                return false;
            LayeredChains[address] = new LayeredChain(pitch, width, height, layers, levels, format, hostAddress);
        }
        else if (levels > 1)
        {
            if (levels > TiledSurfaceLayout.MaxLevels ||
                !TileGeometry.TryGetTextureSize(format, width, height, levels, GuestTileMode.Linear, out var chain, null, null))
                return false;
            // Small linear mip rows can require more padding than the guest's thin tiles.
            // Never let those rows extend into the allocation following the texture.
            if (singlePaddedView || chain.Size > GcnSampledImageDetiler.ThinChainBytes(pitch, height, levels, padded, format))
            {
                if (!allowPreparation)
                    throw new SerialResolveRequiredException("gcn storage mip backing");
                if (detiler is null || !detiler.TryAllocateStorageChain(chain.Size, out hostAddress))
                    return false;
            }
            hostTile = GuestTileMode.Linear;
        }
        else if (!TileGeometry.TryGetRenderTargetSize(width, height, TileGeometry.RenderTargetPitch(width, element.Bytes),
                element.Bytes, out var tiled) || tiled.Size > (ulong)pitch * height * element.Bytes)
        {
            var linearPitch = TileGeometry.TexturePitch(format, width, GuestTileMode.Linear);
            if (linearPitch == 0 || linearPitch > pitch) return false;
            hostTile = GuestTileMode.Linear;
        }
        if (!allowPreparation)
            throw new SerialResolveRequiredException("gcn storage image layout");

        var target = new ColorTargetWords
        {
            BaseAddress = hostAddress,
            Info = (data << 2) | (number << 8),
            Attrib2 = (height - 1) | ((width - 1) << 14),
            Attrib3 = (1u << 24) | ((uint)hostTile << 14),
            GuestLayoutKey = ColorLayoutKey(pitch, 14, false),
        };
        var layout = new ColorLayout(pitch, height, 14, hostTile, hostAddress, height, target, Storage: true, Levels: levels);
        ColorTargetViews[view] = layout;
        // An array is not a single surface for untyped buffer copies.
        if (type == 9 && number <= 7 && levels == 1)
            PublishStorageSource(address, layout, format);
        if (hostTile == GuestTileMode.Linear) HostLayoutTargets.Mark(hostAddress);
        InvalidateNormalizations(NormalizationInvalidation.Color);
        return true;
    }

    private static bool TryRegisterDepthStorage(ReadOnlySpan<uint> words, bool allowPreparation)
    {
        var type = words[3] >> 28;
        if (type is not (9 or 13) || ((words[3] >> 20) & 31) != DepthTile || !IsFullStorageView(words) ||
            (type == 9 && (words[4] & 0x1FFF) != 0))
            return false;

        var address = ((ulong)words[0] | ((ulong)(words[1] & 63) << 32)) << 8;
        var format = (GuestPixelFormat)UnifiedFormats[(((words[1] >> 20) & 63) << 4) | ((words[1] >> 26) & 15)];
        return DepthFormatRule.FindByGuestFormat(format) is { } rule &&
            GnmDepthTargets.TryRegisterStorage(address, rule, (words[2] & 0x3FFF) + 1, ((words[2] >> 14) & 0x3FFF) + 1,
                ((words[4] >> 13) & 0x3FFF) + 1, (words[4] & 0x1FFF) + 1, allowPreparation);
    }

    private static bool PublishStorageSource(ulong address, in ColorLayout layout, GuestPixelFormat format)
    {
        // Buffer copies carry no T#. Use the layout of the latest writer, while
        // keeping older exact views available to deferred texture reads.
        var encoding = GuestPixelFormats.ResolveRenderTargetEncoding(layout.Words.Layout, layout.Words.NumberType);
        if (!encoding.IsValid || encoding.Format != format) return false;
        if (ColorTargets.TryGetValue(address, out var previous) && previous.HostAddress != address) return false;
        ColorTargets[address] = layout;
        return true;
    }

    private static bool IsColorTarget(ReadOnlySpan<uint> words, out ColorLayout target,
        bool store = false, bool allowPreparation = true)
    {
        var addressBase = ((ulong)words[0] | ((ulong)(words[1] & 63) << 32)) << 8;
        var tile = (words[3] >> 20) & 31;
        var pitch = ((words[4] >> 13) & 0x3FFF) + 1;
        var width = (words[2] & 0x3FFF) + 1;
        var height = ((words[2] >> 14) & 0x3FFF) + 1;
        target = default;
        var type = words[3] >> 28;
        if (type is not (9 or 11 or 13 or 14) || width > pitch)
            return false;
        NoteColorLookup(addressBase);
        if (type is 11 or 13)
        {
            if (tile != 14) return false;
            var format = (GuestPixelFormat)UnifiedFormats[(((words[1] >> 20) & 63) << 4) | ((words[1] >> 26) & 15)];
            var view = new ColorView(addressBase, pitch, tile, width, height, format, ArrayLayers: ArrayLayersOf(words));
            if (type == 13 && IsFullStorageView(words) && ColorTargetViews.TryGetValue(view, out target))
                return true;
            return IsLayeredStorageChain(words) && ColorTargetViews.TryGetValue(view with { Chain = true }, out target) &&
                ((words[3] >> 12) & 15) < target.Levels;
        }
        if (type == 14)
        {
            // The T# addresses stored color fragments. EQAA coverage can have more samples.
            var fragments = (words[3] >> 16) & 15;
            if (fragments is < 1 or > 3 || (words[3] & 0xF000) != 0 || (words[4] & 0x1FFF) != 0)
                return false;
            var format = (GuestPixelFormat)UnifiedFormats[(((words[1] >> 20) & 63) << 4) | ((words[1] >> 26) & 15)];
            if (ColorTargetViews.TryGetValue(new ColorView(addressBase, pitch, tile, width, height, format, fragments), out target))
                return true;
            return width == pitch && ColorTargets.TryGetValue(addressBase, out target) &&
                target.Words.FragmentsLog2 == fragments && target.GcnTile == tile && target.Pitch == pitch &&
                target.HostHeight >= height && target.HostHeight - height < 64 &&
                GuestPixelFormats.ResolveRenderTargetEncoding(target.Words.Layout, target.Words.NumberType).Format == format;
        }
        if (type == 9 && tile == ThinTile && (words[3] & (LevelFields | (1u << 25))) != 0)
        {
            var format = (GuestPixelFormat)UnifiedFormats[(((words[1] >> 20) & 63) << 4) | ((words[1] >> 26) & 15)];
            var firstLevel = (words[3] >> 12) & 15;
            var lastLevel = (words[3] >> 16) & 15;
            var attached = new ColorView(addressBase, pitch, tile, width, height, format);
            if (ColorTargetViews.TryGetValue(attached, out target) && !target.Storage && firstLevel <= lastLevel && (store || firstLevel < target.Levels) &&
                (target.Levels > 1 || FitsAttachmentChain(attached, target, ChainLevels(words, width, height), (words[3] & (1u << 25)) != 0)))
                return firstLevel < target.Levels;
            if (ColorTargetViews.TryGetValue(attached with { Chain = true }, out target) &&
                firstLevel <= lastLevel && firstLevel < target.Levels && (!store || firstLevel != 0 || lastLevel < target.Levels))
                return true;
            if (!store && firstLevel == 0 && ColorTargetViews.TryGetValue(attached, out target) && !target.Storage)
                return true;
            if (store)
                return false;
        }
        var hasLatest = ColorTargets.TryGetValue(addressBase, out target);
        var matchesLatest = hasLatest &&
            !target.Storage && target.Words.FragmentsLog2 == 0 && tile == target.GcnTile && pitch == target.Pitch && height <= target.Height;
        if (matchesLatest && width == target.Words.Width + 1 && height == target.HostHeight)
            return true;

        // Deferred draws can sample a surface after another extent was registered over the same address.
        // Recover only a complete view of a previously translated target with this exact guest layout.
        if (tile is 10 or 14 && (words[3] & 0xFF000) == 0 && (words[4] & 0x1FFF) == 0 && (words[5] & 0x3FFFFFF) == 0)
        {
            var format = (GuestPixelFormat)UnifiedFormats[(((words[1] >> 20) & 63) << 4) | ((words[1] >> 26) & 15)];
            if (ColorTargetViews.TryGetValue(new ColorView(addressBase, pitch, tile, width, height, format), out var recorded))
            {
                if (store && recorded.Storage && hasLatest && target.HostAddress == addressBase &&
                    (!target.Storage || target.Pitch != pitch || target.HostHeight != height ||
                     target.Words.Width + 1 != width || target.Words.Info != recorded.Words.Info))
                {
                    if (!allowPreparation)
                        throw new SerialResolveRequiredException("gcn storage image writer");
                    if (PublishStorageSource(addressBase, recorded, format))
                        InvalidateNormalizations(NormalizationInvalidation.Color);
                }
                target = recorded;
                return true;
            }
        }

        if (matchesLatest)
            return true;
        if (tile != 10 ||
            !GnmVideoOutExports.TryGetDisplayTarget(addressBase, pitch, height, out _, out var hostAddress, out var displayHeight))
            return false;
        target = new ColorLayout(pitch, height, 10, GuestTileMode.RenderTarget, hostAddress, displayHeight, default);
        return true;
    }

    private static bool IsUntraced(ReadOnlySpan<uint> original, ulong shaderHash) =>
        Volatile.Read(ref _traceCount) <= MaxTraces && !TracedLayouts.ContainsKey(Fingerprint(original, shaderHash));

    private static ulong Fingerprint(ReadOnlySpan<uint> original, ulong shaderHash)
    {
        // One entry per shader/descriptor layout. Address-only variations are omitted.
        ulong fingerprint = shaderHash ^ 14695981039346656037UL;
        for (var index = 1; index < original.Length; index++)
        {
            // W1[5:0] holds the upper address bits, not part of the format.
            var layoutWord = index == 1 ? original[index] & ~63u : original[index];
            fingerprint = unchecked((fingerprint ^ layoutWord) * 1099511628211UL);
        }
        return fingerprint;
    }

    private static uint[] Trace(ReadOnlySpan<uint> original, ShaderStage stage, ulong shaderHash,
        string source, string outcome, uint[] normalized)
    {
        var result = normalized.Length == 8 ? normalized : new uint[8];
        var converted = outcome.StartsWith("converted-", StringComparison.Ordinal);
        if (converted && !GnmDiagnostics.LogImages) return result;
        var layouts = converted ? TracedLayouts : WarnedLayouts;
        ref var count = ref (converted ? ref _traceCount : ref _warningCount);
        if (Volatile.Read(ref count) > MaxTraces) return result;
        var fingerprint = Fingerprint(original, shaderHash);
        if (layouts.ContainsKey(fingerprint) || !layouts.TryAdd(fingerprint, 0)) return result;
        var number = Interlocked.Increment(ref count);
        if (number > MaxTraces)
        {
            layouts.TryRemove(fingerprint, out _);
            if (number == MaxTraces + 1)
                Console.Error.WriteLine($"[GNMMODE][{(converted ? "GPU" : "WARN")}] GCN T# translation {(converted ? "trace" : "warning")} limit reached ({MaxTraces} distinct layouts).");
            return result;
        }

        var w0 = original.Length > 0 ? original[0] : 0;
        var w1 = original.Length > 1 ? original[1] : 0;
        var w2 = original.Length > 2 ? original[2] : 0;
        var w3 = original.Length > 3 ? original[3] : 0;
        var w4 = original.Length > 4 ? original[4] : 0;
        var w5 = original.Length > 5 ? original[5] : 0;
        var gcnTile = (w3 >> 20) & 31;
        if (!converted && gcnTile == 14 && w3 >> 28 == 9 &&
            ColorTargets.TryGetValue(((ulong)w0 | ((ulong)(w1 & 63) << 32)) << 8, out var known))
            outcome += $" observed={known.Pitch}x{known.Height}/{known.HostHeight},tile={known.GcnTile},info=0x{known.Words.Info:X},samples={known.Words.SamplesLog2}";
        if (!GnmDiagnostics.LogImages)
        {
            Console.Error.WriteLine($"[GNMMODE][WARN] GCN T# -> AGC stage={stage} shader=0x{shaderHash:X16} source={source} " +
                $"outcome={outcome} format={(w1 >> 20) & 63}/{(w1 >> 26) & 15} " +
                $"extent={(w2 & 0x3FFF) + 1}x{((w2 >> 14) & 0x3FFF) + 1} tile={gcnTile} type={w3 >> 28} " +
                $"raw=[{string.Join(" ", original.ToArray().Select(word => $"{word:X8}"))}].");
            return result;
        }
        var level = original.Length > 3 ? $"{(w3 >> 12) & 15}-{(w3 >> 16) & 15}" : "?";
        var before = string.Join(" ", original.ToArray().Select(word => $"{word:X8}"));
        var after = string.Join(" ", result.Select(word => $"{word:X8}"));
        var tag = converted ? "TRACE" : "WARN";
        var tileName = gcnTile switch { 8 => "linear-aligned", 13 => "thin-1d-microtiled", 31 => "linear-general", _ => "tiled-or-unknown" };
        var agcFormat = (result[1] >> 20) & 0x1FF;
        var agcFormatName = Enum.GetName((GuestPixelFormat)agcFormat) ?? "unknown";
        var agcWidth = (((result[1] >> 30) & 3) | ((result[2] & 0xFFF) << 2)) + 1;
        var agcHeight = ((result[2] >> 14) & 0x3FFF) + 1;
        Console.Error.WriteLine($"[GNMMODE][{tag}] GCN T# -> AGC stage={stage} shader=0x{shaderHash:X16} source={source} " +
            $"outcome={outcome} gcn.format={((w1 >> 20) & 63)}/{((w1 >> 26) & 15)} " +
            $"gcn.extent={(w2 & 0x3FFF) + 1}x{((w2 >> 14) & 0x3FFF) + 1} " +
            $"gcn.pitch={((w4 >> 13) & 0x3FFF) + 1} gcn.tile={gcnTile}({tileName}) " +
            $"gcn.type={w3 >> 28} gcn.mips={level} gcn.array={(w5 & 0x1FFF)}-{((w5 >> 13) & 0x1FFF)} " +
            $"agc.format={agcFormat}({agcFormatName}) agc.extent={agcWidth}x{agcHeight} agc.tile={(result[3] >> 20) & 31} " +
            $"gcn.base=0x{(((ulong)w0 | ((ulong)(w1 & 63) << 32)) << 8):X16} " +
            $"agc.base=0x{(((ulong)result[0] | ((ulong)(result[1] & 63) << 32)) << 8):X16} " +
            $"raw=[{before}] agc=[{after}]");
        return result;
    }

    private static uint BytesPerTexel(uint data) => data switch
    {
        1 => 1,
        2 or 3 or 16 => 2,
        4 or 5 or 6 or 7 or 8 or 9 or 10 => 4,
        11 or 12 => 8,
        13 => 12,
        14 => 16,
        35 or 38 => 8,
        36 or 37 or 39 or 40 or 41 => 16,
        _ => 0,
    };

    private static uint BlockWidth(uint data) => data is >= 35 and <= 41 ? 4u : 1u;

    private static uint[] BuildFormats()
    {
        var formats = new uint[64 * 16];
        Array.Fill(formats, uint.MaxValue);
        for (uint unified = 1; unified <= 154; unified++)
            if (Gfx10UnifiedFormat.TryDecode(unified, out var data, out var number) && data < 64 && number < 16)
            {
                // Prefer the legacy-compatible encoding when a later image-only
                // format aliases the same pair (e.g. R32_FLOAT: 22 vs 140).
                var index = (data << 4) | number;
                if (formats[index] == uint.MaxValue)
                    formats[index] = unified;
            }
        // GCN BC formats use DATA_FORMAT 35..41; RDNA uses image-only FORMATs.
        (uint Data, uint Number, GuestPixelFormat Format)[] compressed =
        [
            (35, 0, GuestPixelFormat.Bc1UNorm), (35, 9, GuestPixelFormat.Bc1Srgb),
            (36, 0, GuestPixelFormat.Bc2UNorm), (36, 9, GuestPixelFormat.Bc2Srgb),
            (37, 0, GuestPixelFormat.Bc3UNorm), (37, 9, GuestPixelFormat.Bc3Srgb),
            (38, 0, GuestPixelFormat.Bc4UNorm), (38, 1, GuestPixelFormat.Bc4SNorm),
            (39, 0, GuestPixelFormat.Bc5UNorm), (39, 1, GuestPixelFormat.Bc5SNorm),
            (40, 0, GuestPixelFormat.Bc6UFloat), (40, 1, GuestPixelFormat.Bc6SFloat),
            (41, 0, GuestPixelFormat.Bc7UNorm), (41, 9, GuestPixelFormat.Bc7Srgb),
        ];
        foreach (var (data, number, format) in compressed)
            formats[(data << 4) | number] = (uint)format;
        formats[16 << 4] = (uint)GuestPixelFormat.Bits5_6_5UNorm;
        return formats;
    }
}
