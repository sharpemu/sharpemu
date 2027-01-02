// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;

using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Gpu.Images;

// Guest-to-image uploads, image-to-guest downloads and the buffer/image hand-overs.
public sealed unsafe partial class GuestImageCache
{
    private enum TransferDirection
    {
        Upload,
        Download,
    }

    private sealed class ColorTransferPlan
    {
        public TextureTransferLayout Layout = null!;
        public List<BufferImageCopy> Regions = new();
        public List<TileTransfer> Tiles = new();
        public ulong LinearSize;
        public bool Tiled;
        public bool SwapBgra16;
        public bool Valid;
    }

    private sealed class ImageDownloadPlan
    {
        public ColorTransferPlan Color = new();
        public bool Depth;
        public bool Valid;
    }

    private static ulong LinearSizeOf(List<TileTransfer> tiles)
    {
        ulong size = 0;
        foreach (var tile in tiles)
        {
            size = Math.Max(size, tile.LinearOffset + tile.LinearSize);
        }

        return size;
    }

    // The leading bytes of the image's guest range its levels read. A streamed texture's image holds
    // only the levels from FirstLevel, and a tiled chain lays those at the start of the range with
    // level 0 last, so the mapped prefix is all the upload needs: it neither reads nor invents the
    // rest. Every other image reads its whole range.
    // One warning per distinct unbacked read (address, size, format, extent), with no total cap.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Address, ulong ReadSize, GuestPixelFormat Format, uint Width, uint Height, uint Depth), byte> _unbackedReadsReported = new();

    private static ulong GuestReadSize(in ImageDescription info, ColorTransferPlan plan)
    {
        if (info.FirstLevel == 0 || !plan.Valid || !plan.Tiled || plan.Tiles.Count == 0)
        {
            return info.Data.Size;
        }

        ulong end = 0;
        foreach (var tile in plan.Tiles)
        {
            end = Math.Max(end, tile.TiledOffset + tile.TiledSize);
        }

        return Math.Min(end, info.Data.Size);
    }

    private static ulong GuestReadSize(CachedImage image, in ImageRequest request) =>
        image.Description.FirstLevel == 0 || request.Role == ImageRole.DepthTarget || image.DepthOwner.IsValid
            ? image.Description.Data.Size
            : GuestReadSize(image.Description, PlanColorTransfer(image, request.Role, TransferDirection.Upload));

    private static ColorTransferPlan PlanColorTransfer(CachedImage image, ImageRole role, TransferDirection direction) =>
        PlanColorTransfer(image.Description, role, direction, image.Backing.Samples, image.Backing.MipLevels);

    // The plan of an image of the description: its host image has hostSamples samples and hostLevels levels.
    private static ColorTransferPlan PlanColorTransfer(in ImageDescription info, ImageRole role, TransferDirection direction,
        uint hostSamples, uint hostLevels)
    {
        var format = info.GuestFormat;
        var layers = info.TransferLayers;
        var volume = info.IsVolume;
        var allowDepthTile = direction == TransferDirection.Upload;
        var owner = direction == TransferDirection.Upload ? "texture upload" : "image readback";
        var plan = new ColorTransferPlan();
        if (direction == TransferDirection.Upload)
        {
            switch (role)
            {
                case ImageRole.Texture:
                    break;
                case ImageRole.StorageImage:
                    owner = "storage image upload";
                    break;
                case ImageRole.ColorTarget:
                    if (info.Resources.Layers == 0 || info.Data.Size % info.Resources.Layers != 0 || info.Samples != 1 || hostSamples != 1)
                    {
                        throw InvalidAttachmentUpload(info, hostSamples);
                    }

                    format = ImageDescription.RenderTargetTransferFormat(info.BytesPerBlock);
                    allowDepthTile = true;
                    plan.SwapBgra16 = info.Bgra16;
                    owner = "color target upload";
                    break;
                case ImageRole.DisplaySurface:
                    if (info.Resources.Layers == 0 || info.Data.Size % info.Resources.Layers != 0 || info.Samples != 1 || hostSamples != 1 ||
                        info.Metadata.Compression != DisplayCompression.Uncompressed)
                    {
                        throw InvalidAttachmentUpload(info, hostSamples);
                    }

                    format = info.GuestFormat;
                    layers = info.Resources.Layers;
                    volume = false;
                    allowDepthTile = false;
                    plan.SwapBgra16 = info.Bgra16;
                    owner = "display surface upload";
                    break;
                case ImageRole.DepthTarget:
                    return plan;
            }
        }
        else
        {
            if (role == ImageRole.DepthTarget)
            {
                return plan;
            }

            format = role == ImageRole.ColorTarget ? ImageDescription.RenderTargetTransferFormat(info.BytesPerBlock) : info.GuestFormat;
            // A readback takes the tiling its upload took. A texture in the depth tiling holds GPU contents when it
            // was filled from a depth image over the same memory (GTA V's 16-bit shadow textures), and it publishes
            // them before a write over part of that memory.
            allowDepthTile = role is not ImageRole.DisplaySurface;
            plan.SwapBgra16 = info.Bgra16;
        }

        // The layout covers the whole guest chain; the levels before FirstLevel are dropped below.
        var guestLevels = info.FirstLevel + info.Resources.Levels;
        var rowPitch = direction == TransferDirection.Upload && role == ImageRole.Texture ? info.Pitch : 0u;
        plan.Layout = TextureTransferLayout.Compute(format, info.Extent.Width, info.Extent.Height, guestLevels, layers, info.TileMode, info.Data.Size, allowDepthTile, volume, owner, rowPitch);
        plan.Layout.PipeBankXor = info.PipeBankXor;
        plan.Regions = plan.Layout.BuildCopies();
        if (info.IsDepth)
        {
            for (var index = 0; index < plan.Regions.Count; index++)
            {
                var region = plan.Regions[index];
                region.ImageSubresource.AspectMask = ImageAspectFlags.DepthBit;
                plan.Regions[index] = region;
            }
        }
        plan.Tiled = plan.Layout.Surface.Description.TileMode != GuestTileMode.Linear;
        if (plan.Tiled)
        {
            if (!plan.Layout.TryBuildTileTransfers(info.Data.Size, plan.Regions, guestLevels, out var tiles))
            {
                return plan;
            }

            plan.Tiles = tiles;
        }

        if (info.FirstLevel != 0)
        {
            KeepResidentLevels(plan, info.FirstLevel);
        }

        // Guest levels past the host mip chain (CachedImage.MipChainLevels) have no host level to move:
        // an upload leaves them out, a download leaves their guest bytes as they are.
        DropLevelsWithoutHostLevel(plan, hostLevels);
        if (plan.Tiled)
        {
            plan.LinearSize = LinearSizeOf(plan.Tiles);
        }

        plan.Valid = true;
        return plan;
    }

    // The regions run level by level, so the levels to drop are the last ones. A tile starts at the linear
    // offset of its first region (a volume tile spans several slices of one level).
    private static void DropLevelsWithoutHostLevel(ColorTransferPlan plan, uint hostLevels)
    {
        var kept = plan.Regions.Count;
        while (kept > 0 && plan.Regions[kept - 1].ImageSubresource.MipLevel >= hostLevels)
        {
            kept--;
        }

        if (kept == plan.Regions.Count)
        {
            return;
        }

        plan.Regions.RemoveRange(kept, plan.Regions.Count - kept);
        if (!plan.Tiled)
        {
            return;
        }

        var offsets = new HashSet<ulong>(plan.Regions.Count);
        foreach (var region in plan.Regions)
        {
            offsets.Add(region.BufferOffset);
        }

        plan.Tiles.RemoveAll(tile => !offsets.Contains(tile.LinearOffset));
    }

    // Only the resident levels have host levels: guest level L lands on host level L - firstLevel.
    // The levels before it drop from the front; their tile transfers go by linear offset, as in
    // DropLevelsWithoutHostLevel, and the remaining ones keep their linear offsets.
    private static void KeepResidentLevels(ColorTransferPlan plan, uint firstLevel)
    {
        var kept = 0;
        for (var index = 0; index < plan.Regions.Count; index++)
        {
            var region = plan.Regions[index];
            if (region.ImageSubresource.MipLevel < firstLevel)
            {
                continue;
            }

            region.ImageSubresource.MipLevel -= firstLevel;
            plan.Regions[kept++] = region;
        }

        plan.Regions.RemoveRange(kept, plan.Regions.Count - kept);
        if (!plan.Tiled)
        {
            return;
        }

        var offsets = new HashSet<ulong>(plan.Regions.Count);
        foreach (var region in plan.Regions)
        {
            offsets.Add(region.BufferOffset);
        }

        plan.Tiles.RemoveAll(tile => !offsets.Contains(tile.LinearOffset));
    }

    private static Exception InvalidAttachmentUpload(in ImageDescription info, uint backingSamples) =>
        SubmissionScheduler.Fatal(
            $"The color-attachment upload is invalid: address=0x{info.Data.Address:X16} size=0x{info.Data.Size:X} layers={info.Resources.Layers} samples={info.Samples} backingSamples={backingSamples} compression={info.Metadata.Compression}.");

    private static ImageDownloadPlan PlanDownload(CachedImage image)
    {
        ref readonly var info = ref image.Description;
        var plan = new ImageDownloadPlan { Depth = info.IsDepth };
        // An image of a streamed texture's resident levels does not hold the guest chain it would write back.
        if (info.Samples != 1 || image.Backing.Samples != 1 || info.FirstLevel != 0)
        {
            return plan;
        }

        if (plan.Depth)
        {
            plan.Valid = info.IsSupportedDepthPlaneReadback && info.Resources.Layers != 0 && info.Data.Size % info.Resources.Layers == 0 &&
                         GuestPixelFormats.BytesPerElement(info.GuestFormat) == info.BytesPerBlock;
            return plan;
        }

        if (info.Metadata.Compression != DisplayCompression.Uncompressed)
        {
            return plan;
        }

        plan.Color = PlanColorTransfer(image, UploadRole(image), TransferDirection.Download);
        plan.Valid = plan.Color.Valid;
        return plan;
    }

    private static List<TileTransfer> DepthTileTransfers(in ImageDescription info, in TileBlockLayout block, ulong fullSliceSize)
    {
        var tiles = new List<TileTransfer>((int)info.Resources.Layers);
        for (uint layer = 0; layer < info.Resources.Layers; layer++)
        {
            var offset = fullSliceSize * layer;
            tiles.Add(new TileTransfer
            {
                Kind = block.Kind,
                BytesPerElement = block.BytesPerElement,
                LinearOffset = offset,
                LinearSize = fullSliceSize,
                TiledOffset = offset,
                TiledSize = fullSliceSize,
                LinearSliceStride = 0,
                Width = info.Extent.Width,
                Height = info.Extent.Height,
                Depth = 1,
                Pitch = info.Pitch,
                SurfaceZ = layer,
            });
        }

        return tiles;
    }

    private static BufferImageCopy[] DepthCopies(in ImageDescription info, ulong sliceSize, ImageAspectFlags aspect = ImageAspectFlags.DepthBit)
    {
        var copies = new BufferImageCopy[info.Resources.Layers];
        for (uint layer = 0; layer < info.Resources.Layers; layer++)
        {
            copies[layer] = new BufferImageCopy
            {
                BufferOffset = sliceSize * layer,
                BufferRowLength = info.Pitch,
                BufferImageHeight = info.Extent.Height,
                ImageSubresource = new ImageSubresourceLayers(aspect, 0, layer, 1),
                ImageExtent = new Extent3D(info.Extent.Width, info.Extent.Height, 1),
            };
        }

        return copies;
    }

    private static TileBlockLayout DepthBlock(in ImageDescription info)
    {
        if (!TileGeometry.TryGetBlockLayout(TileBlockKind.Depth64KB, info.BytesPerBlock, out var block))
        {
            throw SubmissionScheduler.Fatal($"The depth tile layout is not supported: bytesPerBlock={info.BytesPerBlock}.");
        }

        return block;
    }

    private static void UploadRegions(CachedImage image, List<BufferImageCopy> copies, TilerBufferSpan linear)
    {
        for (var index = 0; index < copies.Count; index++)
        {
            var copy = copies[index];
            copy.BufferOffset += linear.Offset;
            copies[index] = copy;
        }

        image.UploadFromBuffer(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(copies), linear.Buffer, linear.Offset, linear.Size);
    }

    private void DetileIntoImage(CachedImage image, List<BufferImageCopy> copies, GpuBuffer source, ulong sourceOffset, ulong size, ulong linearSize, List<TileTransfer> tiles)
    {
        var transfers = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tiles);
        if (!_tiler.TryDetileImage(image, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(copies), source.Handle, sourceOffset, size, linearSize, transfers, expandBlocks: false))
        {
            UploadRegions(image, copies, _tiler.Detile(source.Handle, sourceOffset, size, linearSize, transfers, immediateUpload: true));
        }
    }

    private static ImageDescription StencilPlaneDescription(CachedImage association, CachedImage destination)
    {
        var info = destination.Description;
        info.Data = association.Description.Data;
        info.GuestFormat = GuestPixelFormat.Bits8UInt;
        info.BytesPerBlock = 1;
        if (info.IsTiled)
        {
            info.Pitch = TileGeometry.DepthPitch(info.Extent.Width, 1);
        }

        if (info.Samples != 1 || destination.Backing.Samples != 1 || info.Resources.Layers == 0 || info.Data.Size % info.Resources.Layers != 0)
        {
            throw SubmissionScheduler.Fatal(
                $"The stencil transfer is invalid: address=0x{info.Data.Address:X16} size=0x{info.Data.Size:X} layers={info.Resources.Layers} samples={info.Samples} backingSamples={destination.Backing.Samples}.");
        }

        var fullSliceSize = info.Data.Size / info.Resources.Layers;
        var rowHeight = info.IsTiled ? DepthBlock(info).BlockHeight : 1u;
        var rowBytes = (ulong)info.Pitch * rowHeight;
        var fittingHeight = rowBytes == 0 ? 0 : fullSliceSize / rowBytes * rowHeight;
        if (fittingHeight == 0)
        {
            throw SubmissionScheduler.Fatal(
                $"The stencil plane is smaller than one row: address=0x{info.Data.Address:X16} size=0x{info.Data.Size:X} pitch={info.Pitch} layers={info.Resources.Layers}.");
        }

        if (fittingHeight < info.Extent.Height)
        {
            info.Extent.Height = (uint)fittingHeight;
        }

        return info;
    }

    private void UploadStencilPlane(CachedImage association, GpuBuffer source, ulong sourceOffset)
    {
        var destination = _slots[association.DepthOwner];
        var info = StencilPlaneDescription(association, destination);
        var fullSliceSize = info.Data.Size / info.Resources.Layers;
        var copies = DepthCopies(info, fullSliceSize, ImageAspectFlags.StencilBit);
        var linear = new TilerBufferSpan(source.Handle, sourceOffset, source.RangeEndOffset - sourceOffset);
        if (info.IsTiled)
        {
            var tiles = DepthTileTransfers(info, DepthBlock(info), fullSliceSize);
            linear = _tiler.Detile(source.Handle, sourceOffset, info.Data.Size, info.Data.Size, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tiles), immediateUpload: true);
        }

        UploadRegions(destination, copies.ToList(), linear);
    }

    private bool TryDownloadStencilToBuffer(CachedImage association, GpuBuffer buffer)
    {
        var depth = _slots.TryGet(association.DepthOwner);
        if (depth == null || !depth.Backing.Exists || depth.Description.Metadata.StencilCompressed ||
            depth.Description.Samples != 1 || depth.Backing.Samples != 1 ||
            !buffer.IsInBounds(association.Description.Data.Address, association.Description.Data.Size))
            return StencilDownloadRefused(depth, association, buffer);

        var info = StencilPlaneDescription(association, depth);
        var fullSliceSize = info.Data.Size / info.Resources.Layers;
        var copies = DepthCopies(info, fullSliceSize, ImageAspectFlags.StencilBit);
        var offset = buffer.Offset(info.Data.Address);
        if (info.IsTiled)
        {
            var tiles = DepthTileTransfers(info, DepthBlock(info), fullSliceSize);
            _tiler.TileImage(depth, copies, buffer.Handle, offset, info.Data.Size, info.Data.Size,
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tiles));
        }
        else
        {
            for (var index = 0; index < copies.Length; index++) copies[index].BufferOffset += offset;
            depth.DownloadToBuffer(copies, buffer.Handle, offset, info.Data.Size);
        }

        buffer.NoteGpuWrite(offset, info.Data.Size);
        _bufferCache.NoteBufferDiffers(info.Data.Address, info.Data.Size);
        association.MarkBufferHoldsGpuContents();
        association.StencilPublishedSequence = depth.GpuWriteSequence;
        NoteBytesChangedUnderOtherImages(association, association.Description.Data.Address, association.Description.Data.Size);
        return true;
    }

    // Vulkan copies whole texels from an offset that is a multiple of one. The 256-byte rows of a 96-bit texture promise neither.
    private TilerBufferSpan PackRows(TilerBufferSpan source, ColorTransferPlan plan)
    {
        var rows = new List<BufferCopy>();
        var packed = 0UL;
        foreach (ref var region in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(plan.Regions))
        {
            ref readonly var mip = ref plan.Layout.Mips[region.ImageSubresource.MipLevel];
            var rowBytes = (ulong)region.ImageExtent.Width * plan.Layout.Element.Bytes;
            var first = source.Offset + region.BufferOffset;
            (region.BufferOffset, region.BufferRowLength, region.BufferImageHeight) = (packed, 0, 0);
            for (var row = 0u; row < region.ImageExtent.Height; row++, packed += rowBytes)
            {
                rows.Add(new BufferCopy(first + row * (mip.Size / mip.ImageHeight), packed, rowBytes));
            }
        }

        return _tiler.Pack(source, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rows), packed);
    }

    private void UploadColor(CachedImage image, ColorTransferPlan plan, GpuBuffer source, ulong sourceOffset, ulong readSize,
        bool expandBlocks = false, byte[]? backingBytes = null)
    {
        var linear = new TilerBufferSpan(source.Handle, sourceOffset, readSize);
        if (plan.Tiled)
        {
            var tiles = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(plan.Tiles);
            if (!plan.SwapBgra16 && backingBytes is null && _tiler.TryDetileImage(image, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(plan.Regions),
                source.Handle, sourceOffset, readSize, plan.LinearSize, tiles, expandBlocks)) return;
            linear = _tiler.Detile(source.Handle, sourceOffset, readSize, plan.LinearSize, tiles, immediateUpload: !expandBlocks, expandBlocks);
        }

        if (plan.SwapBgra16)
        {
            linear = _tiler.SwapBgra16(linear);
        }

        if (image.Description.BytesPerBlock == 12)
        {
            linear = PackRows(linear, plan);
        }

        DumpVolumeUpload(image, source, sourceOffset, linear, plan, backingBytes);
        UploadRegions(image, plan.Regions, linear);
    }

    private void UploadFromBuffer(CachedImage image, in ImageRequest request, GpuBuffer source, ulong sourceOffset, byte[]? backingBytes = null, uint firstLayer = 0,
        IReadOnlyList<SharpEmu.HLE.GpuMemory.GuestSpan>? notResident = null)
    {
        if (image.DepthOwner.IsValid)
        {
            UploadStencilPlane(image, source, sourceOffset);
            return;
        }

        ref readonly var info = ref image.Description;
        if (request.Role != ImageRole.DepthTarget)
        {
            var plan = PlanColorTransfer(image, request.Role, TransferDirection.Upload);
            if (ImageClearTrace.Enabled && info.IsVolume) ReportVolumeProvenance(image);
            if (ImageClearTrace.Enabled && IsTracedImage(info))
            {
                TraceVolumeState("upload", image, request,
                    $"sourceBuffer=0x{source.Handle.Handle:X} sourceOffset=0x{sourceOffset:X} tiled={plan.Tiled} linearSize=0x{plan.LinearSize:X} regions={plan.Regions.Count} tiles={plan.Tiles.Count}");
                foreach (var region in plan.Regions)
                    TraceVolumeState("upload-region", image, request,
                        $"offset=0x{region.BufferOffset:X} rowLength={region.BufferRowLength} imageHeight={region.BufferImageHeight} mip={region.ImageSubresource.MipLevel} depth={region.ImageExtent.Depth}");
            }
            if (!plan.Valid)
            {
                throw SubmissionScheduler.Fatal(
                    $"The color upload is invalid: role={request.Role} address=0x{info.Data.Address:X16} size=0x{info.Data.Size:X16} format={(uint)info.GuestFormat} tile={(uint)info.TileMode} " +
                    $"kind={(uint)plan.Layout.Surface.Texture.Block.Kind} extent={info.Extent.Width}x{info.Extent.Height}x{info.Extent.Depth} pitch={info.Pitch} levels={info.Resources.Levels} layers={info.Resources.Layers} samples={info.Samples}.");
            }

            if (firstLayer != 0)
            {
                if (info.Resources.Levels != 1 || firstLayer >= info.Resources.Layers ||
                    plan.Regions.Count != info.Resources.Layers || (plan.Tiled && plan.Tiles.Count != plan.Regions.Count))
                    throw SubmissionScheduler.Fatal("The partial array upload layout is invalid.");
                // Keep the original offsets and slice indices for the tiling equations.
                plan.Regions.RemoveRange(0, checked((int)firstLayer));
                if (plan.Tiled) plan.Tiles.RemoveRange(0, checked((int)firstLayer));
            }

            if (image.KeepDrawnLayers() is { } drawn && plan.Tiles.Count == plan.Regions.Count)
            {
                for (var index = plan.Regions.Count - 1; index >= 0; index--)
                {
                    if (drawn.Contains(plan.Regions[index].ImageSubresource.BaseArrayLayer))
                    {
                        plan.Regions.RemoveAt(index);
                        plan.Tiles.RemoveAt(index);
                    }
                }
            }

            // A level the guest unmapped is not read from the source (a buffer over the range still holds its old
            // bytes); the detile scratch starts cleared, so the level uploads as zero.
            if (notResident != null)
            {
                plan.Tiles.RemoveAll(tile => notResident.Contains(new SharpEmu.HLE.GpuMemory.GuestSpan(tile.TiledOffset, tile.TiledSize)));
            }

            if (plan.Tiled) TraceDetilePath(image, true, plan.Tiles.Count, plan.LinearSize);
            UploadColor(image, plan, source, sourceOffset, GuestReadSize(info, plan), backingBytes: backingBytes);
            return;
        }

        if (info.Samples != 1 || image.Backing.Samples != 1 || info.Resources.Layers == 0 || info.Data.Size % info.Resources.Layers != 0 ||
            GuestPixelFormats.BytesPerElement(info.GuestFormat) != info.BytesPerBlock)
        {
            throw SubmissionScheduler.Fatal(
                $"The depth upload is invalid: address=0x{info.Data.Address:X16} size=0x{info.Data.Size:X} layers={info.Resources.Layers} samples={info.Samples} backingSamples={image.Backing.Samples} guestFormat={(uint)info.GuestFormat} bytesPerBlock={info.BytesPerBlock}.");
        }

        var block = DepthBlock(info);
        var layers = info.Resources.Layers;
        var fullSliceSize = info.Data.Size / layers;
        var copies = DepthCopies(info, fullSliceSize);
        var depthLinear = new TilerBufferSpan(source.Handle, sourceOffset, source.RangeEndOffset - sourceOffset);
        if (info.TileMode != GuestTileMode.Linear)
        {
            var tiles = DepthTileTransfers(info, block, fullSliceSize);
            depthLinear = _tiler.Detile(source.Handle, sourceOffset, info.Data.Size, info.Data.Size, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tiles), immediateUpload: true);
        }

        var transferBytes = DepthFormatRule.AspectTransferBytes(info.PixelFormat);
        if (transferBytes != info.BytesPerBlock)
        {
            var texelsPerSlice = (ulong)info.Pitch * info.Extent.Height;
            if (info.BytesPerBlock != sizeof(ushort) || transferBytes != sizeof(uint) || texelsPerSlice > uint.MaxValue || texelsPerSlice > ulong.MaxValue / transferBytes)
            {
                throw SubmissionScheduler.Fatal($"The depth upload conversion is not supported: bytesPerBlock={info.BytesPerBlock} transferBytes={transferBytes} texelsPerSlice={texelsPerSlice}.");
            }

            var transferSlice = texelsPerSlice * transferBytes;
            if (transferSlice > ulong.MaxValue / layers)
            {
                throw SubmissionScheduler.Fatal($"The depth upload conversion size overflows: transferSlice={transferSlice} layers={layers}.");
            }

            var widened = _tiler.GetScratchBuffer(transferSlice * layers);
            _tiler.WidenDepth(depthLinear, widened, info.PixelFormat == Format.D32SfloatS8Uint, new DepthConversionLayout
            {
                Width = info.Extent.Width,
                Height = info.Extent.Height,
                Layers = layers,
                SourceRowStride = (ulong)info.Pitch * sizeof(ushort),
                TargetRowStride = (ulong)info.Pitch * sizeof(uint),
                SourceSliceStride = fullSliceSize,
                TargetSliceStride = transferSlice,
            });
            depthLinear = widened;
            for (uint layer = 0; layer < layers; layer++)
            {
                copies[layer].BufferOffset = transferSlice * layer;
            }
        }

        UploadRegions(image, copies.ToList(), depthLinear);
    }

    // Uploads the guest bytes when the guest or a buffer owns them; watches the image first.
    private void PopulateFromGuest(ResourceSlotIdentifier imageIdentifier, in ImageRequest request, string uploadPath, uint firstLayer = 0)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageUpload);
        var image = _slots[imageIdentifier];
        if (ImageDescription.IsEmptyRange(image.Description.Data))
        {
            return;
        }

        var measureUpload = RenderPhaseProfile.ImageUploadDetailsEnabled;
        ReportImageLifetime(image, "populate-attempt");
        var watchStarted = measureUpload ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        WatchImage(imageIdentifier);
        var watchFinished = measureUpload ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (image.Description.Metadata.Compression != DisplayCompression.Uncompressed)
        {
            if (image.IsCpuDirty)
            {
                image.RefreshComplete();
            }

            return;
        }

        if (image.Description.Samples > 1)
        {
            return;
        }

        var dataImported = false;
        var upload = image.IsBufferModified || image.IsCpuDirty;
        if (upload)
        {
            if (MeshDrawTrace.Enabled) MeshDrawTrace.Range("image-upload", image.Description.Data.Address, image.Description.Data.Size, $"cpuDirty={image.IsCpuDirty} bufferDirty={image.IsBufferModified}");
            var reason = image.IsBufferModified
                ? (image.IsCpuDirty ? "buffer-and-cpu-dirty" : "buffer-dirty")
                : (image.IsMaybeCpuDirty ? "maybe-cpu-dirty" : "cpu-dirty");
            if (TracesGuestUpload(image, request.Role)) TraceGuestUpload(imageIdentifier, image, request, reason, uploadPath);
            var sourceStarted = measureUpload ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            dataImported = true;
            long sourceFinished;
            if (firstLayer == 0 && (TryUploadLayers(image, request) || TryUploadLevels(image, request) || TryUploadChangedPieces(image, request) || TryRefreshBufferRanges(image, request)))
            {
                sourceFinished = measureUpload ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            }
            else
            {
                // Hash before staging: a write racing the copy then shows up as a changed piece next time.
                var piecePlan = firstLayer == 0 && !image.IsBufferModified && !_bufferCache.HasGpuDirtyBytes(image.Description.Data.Address, image.Description.Data.Size)
                    ? PieceHashPlan(image, request)
                    : null;
                var pieceHashes = piecePlan != null ? HashGuestPieces(image.Description.Data, piecePlan.Tiles) : null;
                var backingBytes = SnapshotVolumeBacking(image);
                var readSize = GuestReadSize(image, request);
                _tiler.RelieveScratchPressure();
                var unmappedLevels = SortUnmappedLevels(image, request, readSize, firstLayer, out var heldEnd);
                // Every change leaves out fewer of these transfers, so they bound the passes.
                var leftOutTransfers = unmappedLevels?.Count ?? 0;
                GpuBuffer source;
                ulong sourceOffset;
                for (var attempt = 1; ; attempt++)
                {
                    // Hashes and changed-piece uploads read only the held levels' bytes.
                    image.GuestReadSize = unmappedLevels != null ? heldEnd : readSize;
                    if (unmappedLevels != null)
                    {
                        pieceHashes = null;
                    }

                    WarnUnbackedRead(image, request, readSize, unmappedLevels);
                    MarkRemappedPagesWritten(image.Description.Data.Address, readSize);
                    (source, sourceOffset) = _bufferCache.ObtainBufferForImage(image.Description.Data.Address, readSize, unmappedLevels);
                    if (unmappedLevels == null)
                    {
                        break;
                    }

                    // A fixed map on a guest thread can back a left-out level between the sorting and the staging (its
                    // invalidation is still queued): staging is kept only when the levels sort the same afterwards.
                    // Unmaps run on this queue, so backing only grows here: each change backs at least one left-out
                    // transfer, and the loop ends within one pass per transfer left out at the start.
                    var current = SortUnmappedLevels(image, request, readSize, firstLayer, out heldEnd);
                    if (current != null && current.SequenceEqual(unmappedLevels))
                    {
                        break;
                    }

                    if (attempt > leftOutTransfers)
                    {
                        throw SubmissionScheduler.Fatal(
                            $"The image's unmapped levels kept changing during the upload: address=0x{image.Description.Data.Address:X16} size=0x{readSize:X}.");
                    }

                    unmappedLevels = current;
                }

                sourceFinished = measureUpload ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                UploadFromBuffer(image, request, source, sourceOffset, backingBytes, firstLayer, unmappedLevels);
                image.SetGuestPieceHashes(pieceHashes);
            }

            if (measureUpload)
            {
                RenderPhaseProfile.RecordImageUpload(image.Description, reason,
                    watchFinished - watchStarted, sourceFinished - sourceStarted,
                    System.Diagnostics.Stopwatch.GetTimestamp() - sourceFinished,
                    uploadPath, image.LastCpuWriteAddress, image.LastCpuWriteSize);
            }
        }

        if (dataImported)
        {
            image.ClearBufferModified();
        }

        if (image.IsCpuDirty)
        {
            image.RefreshComplete();
        }
    }

    private void WarnUnbackedRead(CachedImage image, in ImageRequest request, ulong readSize, List<SharpEmu.HLE.GpuMemory.GuestSpan>? unmappedLevels)
    {
        if (unmappedLevels == null && !_backing.IsBackedRange(image.Description.Data.Address, readSize) &&
            !Kernel.KernelMemoryCompatExports.IsPrtBacking(_backing, image.Description.Data.Address, readSize) &&
            _unbackedReadsReported.TryAdd((image.Description.Data.Address, readSize, image.Description.GuestFormat,
                image.Description.Extent.Width, image.Description.Extent.Height, image.Description.Extent.Depth), 0))
        {
            var warnDescription = image.Description;
            Console.Error.WriteLine(
                $"[GPU][WARN] Image read range is not backed: address=0x{warnDescription.Data.Address:X} readSize=0x{readSize:X} dataSize=0x{warnDescription.Data.Size:X} " +
                $"format={warnDescription.PixelFormat} extent={warnDescription.Extent.Width}x{warnDescription.Extent.Height}x{warnDescription.Extent.Depth} " +
                $"levels={warnDescription.Resources.Levels} firstLevel={warnDescription.FirstLevel} viewBase={request.View.BaseLevel} " +
                $"viewLevels={request.View.LevelCount} minLod={request.View.MinLod} role={request.Role}");
        }
    }

    private bool RefreshFromGuest(ResourceSlotIdentifier imageIdentifier, in ImageRequest request)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageRefresh);
        if (!NeedsRefresh(imageIdentifier, out var cpuWritten)) return false;
        PopulateFromGuest(imageIdentifier, request, "refresh");
        return cpuWritten;
    }

    // The depth of a target. Where the HTile reads as cleared, the memory behind it does not count, whoever wrote it.
    private void RefreshDepth(ResourceSlotIdentifier imageIdentifier, CachedImage image, in ImageRequest request, float? clearedTo)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageRefresh);
        if (clearedTo is not { } depth)
        {
            PopulateFromGuest(imageIdentifier, request, "refresh");
            return;
        }

        image.ClearDepth(depth);
        image.ClearBufferModified();
        if (image.IsCpuDirty) image.RefreshComplete();
    }

    // A maybe-dirty image resolves through its edge hash first; a dirty one is populated again.
    private bool NeedsRefresh(ResourceSlotIdentifier imageIdentifier, out bool cpuWritten)
    {
        cpuWritten = false;
        WatchImage(imageIdentifier);
        var image = _slots[imageIdentifier];
        if (image.IsMaybeCpuDirty)
        {
            var hash = image.HashGuestEdges();
            if (image.NeedsMaybeCpuHash)
            {
                image.SetMaybeCpuHash(hash);
                return false;
            }

            _ = image.ResolveMaybeCpuHash(hash);
        }

        cpuWritten = image.IsDefinitelyCpuDirty;
        var cpuDirty = image.IsBufferModified || cpuWritten;
        if (image.Description.Metadata.Compression != DisplayCompression.Uncompressed)
        {
            if (cpuDirty)
            {
                throw SubmissionScheduler.Fatal($"A compressed guest image cannot be refreshed from guest memory: address=0x{image.Description.Data.Address:X16} bufferModified={image.IsBufferModified} cpuDirty={image.IsDefinitelyCpuDirty}.");
            }

            return false;
        }

        if (!cpuDirty)
        {
            return false;
        }

        image.HtileClear = default;
        return true;
    }

    private void DownloadDepthToBuffer(CachedImage image, GpuBuffer destination, ulong destinationOffset)
    {
        ref readonly var info = ref image.Description;
        var layers = info.Resources.Layers;
        var fullSliceSize = info.Data.Size / layers;
        var transferBytes = DepthFormatRule.AspectTransferBytes(info.PixelFormat);
        var texelsPerSlice = (ulong)info.Pitch * info.Extent.Height;
        if (transferBytes == 0 || texelsPerSlice > uint.MaxValue || texelsPerSlice > ulong.MaxValue / transferBytes || texelsPerSlice > ulong.MaxValue / info.BytesPerBlock)
        {
            throw SubmissionScheduler.Fatal($"The depth readback layout is not supported: transferBytes={transferBytes} texelsPerSlice={texelsPerSlice} bytesPerBlock={info.BytesPerBlock}.");
        }

        var guestSlice = texelsPerSlice * info.BytesPerBlock;
        if (guestSlice > fullSliceSize)
        {
            throw SubmissionScheduler.Fatal($"The depth readback slice exceeds the guest slice: guestSlice={guestSlice} fullSlice={fullSliceSize}.");
        }

        if (transferBytes == info.BytesPerBlock)
        {
            var copies = DepthCopies(info, fullSliceSize);
            if (!info.IsTiled)
            {
                for (var index = 0; index < copies.Length; index++)
                {
                    copies[index].BufferOffset += destinationOffset;
                }

                image.DownloadToBuffer(copies, destination.Handle, destinationOffset, info.Data.Size);
                return;
            }

            var tiledTiles = DepthTileTransfers(info, DepthBlock(info), fullSliceSize);
            _tiler.TileImage(image, copies, destination.Handle, destinationOffset, info.Data.Size, info.Data.Size, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tiledTiles));
            return;
        }

        if (info.BytesPerBlock != sizeof(ushort) || transferBytes != sizeof(uint))
        {
            throw SubmissionScheduler.Fatal($"The depth readback conversion is not supported: bytesPerBlock={info.BytesPerBlock} transferBytes={transferBytes}.");
        }

        var tiled = info.IsTiled;
        var guestLinear = tiled ? _tiler.GetScratchBuffer(info.Data.Size) : new TilerBufferSpan(destination.Handle, destinationOffset, destination.RangeEndOffset - destinationOffset);
        var d32 = DepthFormatRule.AspectTransferFormat(image.Backing.Format) == Format.D32Sfloat;
        _tiler.NarrowDepth(image, guestLinear, d32, info.Pitch, fullSliceSize, info.Extent, info.Resources.Layers);
        if (!tiled)
        {
            return;
        }

        var tiles = DepthTileTransfers(info, DepthBlock(info), fullSliceSize);
        _tiler.Tile(guestLinear.Buffer, guestLinear.Offset, info.Data.Size, destination.Handle, destinationOffset, info.Data.Size, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tiles));
    }

    private void DownloadToBuffer(CachedImage image, GpuBuffer destination, ulong destinationOffset, ulong destinationSize, ImageDownloadPlan plan)
    {
        if (MeshDrawTrace.Enabled) MeshDrawTrace.Range("image-to-buffer", image.Description.Data.Address, image.Description.Data.Size, $"destinationOffset=0x{destinationOffset:X} destinationSize=0x{destinationSize:X}");
        if (!plan.Valid)
        {
            throw SubmissionScheduler.Fatal($"The image download plan is invalid: address=0x{image.Description.Data.Address:X16} size=0x{image.Description.Data.Size:X}.");
        }

        if (plan.Depth)
        {
            if (destinationSize != image.Description.Data.Size)
            {
                throw SubmissionScheduler.Fatal($"A partial depth image download is not supported: requested=0x{destinationSize:X} image=0x{image.Description.Data.Size:X}.");
            }

            DownloadDepthToBuffer(image, destination, destinationOffset);
            return;
        }

        var color = plan.Color;
        var swap = color.SwapBgra16 ? ColorChannelSwap.SwapBgra16 : ColorChannelSwap.None;
        if (!color.Tiled)
        {
            if (swap == ColorChannelSwap.SwapBgra16)
            {
                var linear = _tiler.GetScratchBuffer(destinationSize);
                image.DownloadToBuffer(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(color.Regions), linear.Buffer, 0, linear.Size);
                _tiler.SwapBgra16(linear, new TilerBufferSpan(destination.Handle, destinationOffset, destinationSize));
                return;
            }

            for (var index = 0; index < color.Regions.Count; index++)
            {
                var copy = color.Regions[index];
                copy.BufferOffset += destinationOffset;
                color.Regions[index] = copy;
            }

            image.DownloadToBuffer(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(color.Regions), destination.Handle, destinationOffset, destinationSize);
            return;
        }

        _tiler.TileImage(image, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(color.Regions), destination.Handle, destinationOffset, destinationSize, color.LinearSize, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(color.Tiles), swap);
    }

    // Copies image data into the buffer without transferring GPU ownership to the buffer.
    public bool MayHaveImageBytes(ulong address, ulong size) => _pageOwners.MayHaveOwners(address, size);

    public bool TrySynchronizeBufferFromImage(GpuBuffer buffer, ulong address, ulong size)
    {
        // Only an image beginning at address qualifies. Validate the entire caller range before narrowing the lookup.
        if (!ImagePageOwnerTable.TryGetPageRange(address, size, out _, out _) || !MayOwnPages(address, 1))
        {
            return false;
        }

        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageDownload);
        using var held = _lock.Hold();
        // Only an image that starts at the address qualifies, and it owns the address's page: the query reads that page.
        if (!_registeredStarts.ContainsKey(address)) return false;
        var matches = new ImageQueryResults();
        var owners = FindImagesInRange(address, 1, pageOverlap: false);
        for (var i = 0; i < owners.Count; i++)
        {
            var imageIdentifier = owners[i];
            var owner = _slots.TryGet(imageIdentifier);
            if (owner == null || owner.Description.Data.Address != address)
            {
                continue;
            }

            if (CanReadBack(owner))
            {
                matches.Add(imageIdentifier);
            }
        }

        var selected = ResourceSlotIdentifier.Invalid;
        if (matches.Count == 1)
        {
            selected = matches[0];
        }
        else
        {
            // Images of equal size over the range (a colour and a depth target kept apart): the newest writer holds the bytes.
            for (var i = 0; i < matches.Count; i++)
            {
                var imageIdentifier = matches[i];
                if (_slots[imageIdentifier].Description.Data.Size == size &&
                    (!selected.IsValid || _slots[imageIdentifier].GpuWriteSequence > _slots[selected].GpuWriteSequence))
                {
                    selected = imageIdentifier;
                }
            }
        }

        if (!selected.IsValid)
        {
            return false;
        }

        return TryDownloadImageToBuffer(_slots[selected], buffer);
    }

    // Copies the levels of an image that fit into the buffer over the image's own range.
    private bool TryDownloadImageToBuffer(CachedImage image, GpuBuffer buffer)
    {
        if (image.DepthOwner.IsValid)
            return TryDownloadStencilToBuffer(image, buffer);

        ref readonly var info = ref image.Description;
        if (!buffer.IsInBounds(info.Data.Address, 1))
        {
            return DownloadRefused("image start outside the buffer");
        }

        var bufferOffset = buffer.Offset(info.Data.Address);
        var available = buffer.RangeEndOffset - bufferOffset;
        uint levels = 0;
        ulong copySize = 0;
        if (info.IsVolume)
        {
            // Volume mips hold strided block slices; only a whole image proves every slice fits.
            if (!buffer.IsInBounds(info.Data.Address, info.Data.Size))
            {
                return DownloadRefused("volume does not fit the buffer");
            }

            levels = info.Resources.Levels;
            copySize = info.Data.Size;
        }
        else
        {
            for (; levels < info.Resources.Levels; levels++)
            {
                var mip = info.MipLayout[(int)levels];
                if (mip.Size == 0 || mip.Offset > available || mip.Size > available - mip.Offset)
                {
                    break;
                }

                copySize = Math.Max(copySize, mip.Offset + mip.Size);
            }
        }

        if (copySize == 0)
        {
            return DownloadRefused("no mip level fits the buffer");
        }

        var plan = PlanDownload(image);
        if (!plan.Valid || (plan.Depth && copySize != info.Data.Size))
        {
            return DownloadRefused(!plan.Valid ? "download plan invalid" : "depth image does not fit whole");
        }

        if (!plan.Depth && levels < info.Resources.Levels)
        {
            var color = plan.Color;
            var limit = levels;
            color.Regions.RemoveAll(region => region.ImageSubresource.MipLevel >= limit);
            if (color.Regions.Count == 0)
            {
                return DownloadRefused("no copy region left after trimming levels");
            }

            if (color.Tiled)
            {
                if (!color.Layout.TryBuildTileTransfers(copySize, color.Regions, levels, out var tiles))
                {
                    return DownloadRefused("tile transfers cannot be built for the trimmed levels");
                }

                color.Tiles = tiles;
                color.LinearSize = LinearSizeOf(color.Tiles);
            }
        }

        // A linear array's copy regions follow its slice stride and can end past the mip layout as well: cover
        // them when the buffer holds them; otherwise keep the guest bytes.
        if (!plan.Depth && !plan.Color.Tiled)
        {
            var linearEnd = TextureTransferLayout.CopyFootprint(plan.Color.Regions, plan.Color.Layout.Element);
            if (linearEnd > copySize)
            {
                if (linearEnd > available)
                {
                    return DownloadRefused("linear copy footprint past the buffer");
                }

                copySize = linearEnd;
            }
        }

        // The mip layout can end before the tile plan does (Silent Hill: a 128x128 slice planned at
        // the exact end of the mip chain aborted the process). Cover the whole plan when the buffer
        // holds it; otherwise keep the guest bytes instead of copying a partial image.
        if (!plan.Depth && plan.Color.Tiled)
        {
            var tiledEnd = TiledEndOf(plan.Color.Tiles);
            if (tiledEnd > copySize)
            {
                if (tiledEnd > available)
                {
                    return DownloadRefused("tiled plan end past the buffer");
                }

                copySize = tiledEnd;
            }
        }

        DownloadToBuffer(image, buffer, bufferOffset, copySize, plan);
        buffer.NoteGpuWrite(bufferOffset, copySize, PipelineStageFlags.AllCommandsBit, imageWritten: image.GpuWriteSequence);
        _bufferCache.NoteBufferDiffers(image.Description.Data.Address, copySize);
        image.MarkBufferHoldsGpuContents();
        NoteBytesChangedUnderOtherImages(image, info.Data.Address, copySize);
        return true;
    }

    private static ulong TiledEndOf(List<TileTransfer> tiles)
    {
        var end = 0UL;
        foreach (var tile in tiles)
        {
            end = Math.Max(end, tile.TiledOffset + tile.TiledSize);
        }

        return end;
    }

    // Publishes a GPU-owned image to guest memory after its tick completes; false when it cannot.
    // A guest store into the range before then is newer than the readback and keeps its page.
    private bool TryDownloadToGuest(ResourceSlotIdentifier imageIdentifier)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageDownload);
        var image = _slots[imageIdentifier];
        if (image.DepthOwner.IsValid)
        {
            return false;
        }

        var plan = PlanDownload(image);
        if (!plan.Valid || !CanReadBack(image))
        {
            return false;
        }

        var range = image.Description.Data;
        var ring = _bufferCache.GetTransferRing(GpuBufferUsage.Download, range.Size);
        GpuBuffer download = ring;
        if (MeshDrawTrace.Enabled) MeshDrawTrace.Range("image-to-guest-planned", range.Address, range.Size, "");
        if (ring.TryMap(range.Size, out var offset, Math.Max(image.Description.BytesPerBlock, 4u)))
        {
            ring.Commit();
        }
        else
        {
            download = new GpuBuffer(_device, _scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, range.Size);
        }

        if (!_backing.TryReadBacking(range.Address, download.Mapped.Slice((int)offset, (int)range.Size)))
        {
            if (download != ring) download.Dispose();
            return false;
        }

        if (_bufferCache.HasGpuDirtyBytes(range.Address, range.Size) &&
            !_bufferCache.TakeGpuBytesIntoReadback(range.Address, range.Size, download, offset))
        {
            if (download != ring) download.Dispose();
            return false;
        }

        var ownership = image.ReadbackOwnership;
        foreach (var otherId in FindImagesInRange(range.Address, range.Size, pageOverlap: false, includeParked: true))
        {
            if (otherId == imageIdentifier || _slots.TryGet(otherId) is not { IsGpuModified: true } other ||
                !other.Overlaps(range.Address, range.Size)) continue;
            ownership.KeepNewer(other.Description.Data, other.GpuWriteSequence);
            if (other.GpuWriteSequence < ownership.Sequence)
                other.ReadbackOwnership.KeepNewer(range, ownership.Sequence);
        }
        var landing = _readbackLandings.Queue(range.Address, download.Mapped.Slice((int)offset, (int)range.Size), ownership);
        download.Flush(offset, range.Size);
        DownloadToBuffer(image, download, offset, range.Size, plan);
        NoteBytesChangedUnderOtherImages(image, range.Address, range.Size);
        var barrier = new BufferMemoryBarrier2
        {
            SType = StructureType.BufferMemoryBarrier2,
            SrcAccessMask = AccessFlags2.MemoryWriteBit | AccessFlags2.TransferWriteBit | AccessFlags2.ShaderWriteBit,
            DstAccessMask = AccessFlags2.HostReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = download.Handle,
            Offset = offset,
            Size = range.Size,
        };
        _scheduler.EndRendering();
        VulkanSynchronization.PipelineBarrier(_device.Vk,new CommandBuffer(_scheduler.Current.Handle), PipelineStageFlags.AllCommandsBit, PipelineStageFlags.HostBit, 0, 0, null, 1, &barrier, 0, null, BarrierSource.Download);
        var backing = _backing;
        var landingDecided = LandingDecidedForTest;
        var (guard, write) = (NoteReadsQueued(image), image.GpuWriteSequence);
        _scheduler.QueuePriorityCompletionAction(() =>
        {
            download.Invalidate(offset, range.Size);
            var published = download.Mapped.Slice((int)offset, (int)range.Size);
            _bufferCache.BeforeImageBackingWrite();
            if (!landing.TryLand(backing, published, landingDecided))
            {
                throw SubmissionScheduler.Fatal($"The image readback could not be written to guest memory: address=0x{range.Address:X16} size=0x{range.Size:X}.");
            }

            // A clean resolve page checks host writes even when the buffer has no GPU write history.
            _bufferCache.HostWrites.Note(range.Address, range.Size);
            _bufferCache.NoteImageBytesLanded(range.Address, range.Size);
            if (guard is not null) NoteReadsLanded(guard, write);
            if (MeshDrawTrace.Enabled) MeshDrawTrace.Range("image-published", range.Address, range.Size, "completion-callback=true");
        });
        // Completion actions wait for the priority readback before freeing spill buffers.
        if (download != ring) _scheduler.QueueCompletionAction(download.Dispose);
        return true;
    }

    // Clears the one image that owns exactly this range; false when no single owner or clear value fits.
    public bool TryClearImageFromBuffer(ulong address, ulong size, uint packedClear)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("image clear");
        }

        var command = _scheduler.Current;
        if (command.IsInvalid || !IsValidRange(address, size))
        {
            throw SubmissionScheduler.Fatal($"The image clear is invalid: address=0x{address:X16} size=0x{size:X16} recording={!command.IsInvalid}.");
        }

        // The words beside the image are still read from the memory.
        PublishStaleHtiles(address, size);
        if (!MayOwnPages(address, size)) return false;
        using var held = _lock.Hold();
        var selected = ResourceSlotIdentifier.Invalid;
        ImageAspectFlags aspect = 0;
        uint firstLayer = 0;
        uint layerCount = 0;
        foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap: false, includeParked: true))
        {
            var owner = _slots.TryGet(imageIdentifier);
            if (owner == null)
            {
                continue;
            }

            ImageAspectFlags candidate = 0;
            var candidateId = imageIdentifier;
            uint candidateFirstLayer = 0;
            uint candidateLayerCount = 0;
            if (owner.DepthOwner.IsValid && owner.Description.Data.Address == address && owner.Description.Data.Size == size)
            {
                candidate = ImageAspectFlags.StencilBit;
                candidateId = owner.DepthOwner;
                owner = _slots.TryGet(candidateId);
                if (owner == null || !owner.Backing.Exists || !owner.Description.HasStencil)
                {
                    continue;
                }
            }
            else if (!owner.DepthOwner.IsValid && owner.Description.Data.Address == address && owner.Description.Data.Size == size)
            {
                candidate = owner.Description.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit;
            }
            else if (TryFindClearedLayers(owner, address, size, out candidateFirstLayer, out candidateLayerCount))
            {
                candidate = ImageAspectFlags.ColorBit;
            }

            if (candidate == 0)
            {
                continue;
            }

            if (selected.IsValid && selected != candidateId)
            {
                return false;
            }

            selected = candidateId;
            aspect = candidate;
            firstLayer = candidateFirstLayer;
            layerCount = candidateLayerCount;
        }

        if (!selected.IsValid)
        {
            return false;
        }

        var image = _slots[selected];
        var colorClear = default(ClearColorValue);
        var depthClear = 0.0f;
        byte stencilClear = 0;
        if (aspect == ImageAspectFlags.ColorBit)
        {
            if (!TryDecodeWholeFill(image.Description, packedClear, out colorClear))
            {
                return false;
            }
        }
        else if ((aspect == ImageAspectFlags.DepthBit && !PackedClearValue.TryDecodeDepth(image.Description.PixelFormat, packedClear, out depthClear)) ||
                 (aspect == ImageAspectFlags.StencilBit && !PackedClearValue.TryDecodeStencil(packedClear, out stencilClear)))
        {
            return false;
        }

        if (aspect == ImageAspectFlags.ColorBit && layerCount == 0)
        {
            // The full color clear replaces all texels. Keep the watch without copying old data.
            WatchImage(selected);
        }
        else if (image.IsBufferModified || image.IsCpuDirty)
        {
            PopulateFromGuest(selected, RefreshRequest(image), "before-clear");
            if (image.Description.Samples == 1 && (image.IsBufferModified || image.IsCpuDirty))
            {
                throw SubmissionScheduler.Fatal($"The image clear left guest ownership in place: address=0x{address:X16} bufferModified={image.IsBufferModified} cpuDirty={image.IsCpuDirty}.");
            }
        }

        command.EndRendering();
        var native = new CommandBuffer(command.Handle);
        image.Transition(AccessFlags.TransferWriteBit, null, native);
        var range = layerCount == 0
            ? new ImageSubresourceRange(aspect, 0, Vk.RemainingMipLevels, 0, image.Backing.Layers)
            : new ImageSubresourceRange(aspect, 0, 1, firstLayer, layerCount);
        if (aspect == ImageAspectFlags.ColorBit)
        {
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _device.Vk.CmdClearColorImage(native, image.Backing.Handle, ImageLayout.General, &colorClear, 1, &range);
            }
        }
        else
        {
            var clear = new ClearDepthStencilValue(depthClear, stencilClear);
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _device.Vk.CmdClearDepthStencilImage(native, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
            }
        }

        TakeGpuOwnership(image);
        if (aspect == ImageAspectFlags.StencilBit)
        {
            TakeStencilOwnership(selected, image);
        }

        return true;
    }

    private static bool TryDecodeWholeFill(in ImageDescription description, uint word, out ClearColorValue clear) =>
        PackedClearValue.TryDecodeBufferColor(description.PixelFormat, word, out clear) || TryDecodeFill(description, [word], out clear);

    private static bool TryFindClearedLayers(CachedImage image, ulong address, ulong size, out uint firstLayer, out uint layerCount)
    {
        firstLayer = 0;
        layerCount = 0;
        ref readonly var description = ref image.Description;
        var layers = description.Resources.Layers;
        if (image.DepthOwner.IsValid || description.IsDepth || description.IsVolume || description.HasMetadata ||
            description.Resources.Levels != 1 || description.Samples != 1 || layers < 2 || description.Data.Size % layers != 0 ||
            address < description.Data.Address || size > description.Data.End - address)
        {
            return false;
        }

        var layerSize = description.Data.Size / layers;
        var offset = address - description.Data.Address;
        if (offset % layerSize != 0 || size % layerSize != 0 || size == description.Data.Size)
        {
            return false;
        }

        firstLayer = (uint)(offset / layerSize);
        layerCount = (uint)(size / layerSize);
        return true;
    }
}
