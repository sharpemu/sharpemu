// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Gpu.Images;

// How a request relates to the images that already cover its range, and the copies that follow.
public sealed partial class GuestImageCache
{
    // Adjacent streamed textures can each describe an entire chain while only their disjoint tails are resident.
    private static bool ReplacesResidentLevels(in ImageDescription requested, CachedImage cached)
    {
        if (cached.Description.FirstLevel == 0 || cached.IsGpuModified)
            return false;
        var old = cached.Description.HeldGuestRange;
        var next = requested.HeldGuestRange;
        return old.Address < next.End && next.Address < old.End;
    }

    private readonly record struct OverlapResolution(ResourceSlotIdentifier Image, int Mip = -1, int Layer = -1);

    private static bool SameExtent(in Extent3D left, in Extent3D right) => left.Width == right.Width && left.Height == right.Height && left.Depth == right.Depth;

    private static bool HasSameBacking(in ImageDescription cached, in ImageDescription requested, bool exactFormat)
    {
        if (cached.Data.Address != requested.Data.Address || cached.Data.Size != requested.Data.Size ||
            !SameExtent(cached.Extent, requested.Extent) || cached.Samples != requested.Samples ||
            cached.BytesPerBlock != requested.BytesPerBlock || !cached.SameTiling(requested) ||
            !ViewFormatRules.AreCompatible(cached.PixelFormat, requested.PixelFormat))
        {
            return false;
        }

        if (cached.Type != requested.Type && !SameExtent(requested.Extent, new Extent3D(1, 1, 1)))
        {
            return false;
        }

        return !exactFormat || cached.PixelFormat == requested.PixelFormat;
    }

    // A block-compressed image is never a target or a display surface: its guest bytes keep the texture
    // layout, also when it grew out of a target of the same memory and took that target's uses.
    private static ImageRole UploadRole(CachedImage image)
    {
        if (image.Description.IsDepth)
        {
            return ImageRole.DepthTarget;
        }

        if (image.Uses.RenderTarget && !image.Description.IsBlock)
        {
            return ImageRole.ColorTarget;
        }

        if (image.Uses.VideoOut && !image.Description.IsBlock)
        {
            return ImageRole.DisplaySurface;
        }

        return image.Uses.Storage ? ImageRole.StorageImage : ImageRole.Texture;
    }

    // GPU-written buffer bytes under the image block its readback only while they may be newer than its contents. Bytes
    // every buffer wrote in a submission before the image's last write are older: the readback takes them under its own
    // (TakeGpuBytesIntoReadback). A write in the same submission has no order to compare and blocks it.
    private bool CanReadBack(CachedImage image)
    {
        // After a raw write over it, the image's contents are not known to be newer than the buffer's or guest memory's.
        if (!image.SafeToDownload || image.RawWriteAfterGpuWrite)
        {
            return false;
        }

        var range = image.Description.Data;
        return !_bufferCache.HasGpuDirtyBytes(range.Address, range.Size) ||
               _bufferCache.GpuBytesWrittenBefore(range.Address, range.Size, image.GpuWriteTick);
    }

    private static void PrepareCopyTarget(CachedImage image)
    {
        if (image.IsCpuDirty)
        {
            image.RefreshComplete();
        }
    }

    private void RefreshCopySource(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots[imageIdentifier];
        RefreshFromGuest(imageIdentifier, RefreshRequest(image));
        if (image.IsDefinitelyCpuDirty)
        {
            throw SubmissionScheduler.Fatal($"An image copy source stayed CPU-dirty after its refresh: address=0x{image.Description.Data.Address:X16} size=0x{image.Description.Data.Size:X}.");
        }
    }

    // Pack or unpack a 16-bit guest surface when its depth/stencil attachment has a wider host depth plane.
    private bool CopyDepth16(CachedImage destination, CachedImage source)
    {
        var sourceWide = DepthFormatRule.AspectTransferBytes(source.Backing.Format) == sizeof(uint);
        var wide = sourceWide ? source : destination;
        var narrow = sourceWide ? destination : source;
        var transferBytes = DepthFormatRule.AspectTransferBytes(wide.Backing.Format);
        if (wide.Description.BytesPerBlock != sizeof(ushort) || narrow.Description.BytesPerBlock != sizeof(ushort) ||
            transferBytes != sizeof(uint) || (narrow.Description.IsDepth && narrow.Backing.Format != Format.D16Unorm))
            return false;

        if (source.Backing.Samples != 1 || destination.Backing.Samples != 1 ||
            source.Description.Resources.Levels != 1 || destination.Description.Resources.Levels != 1 ||
            !SameExtent(source.Description.Extent, destination.Description.Extent) ||
            source.Description.Resources.Layers != destination.Description.Resources.Layers)
        {
            throw SubmissionScheduler.Fatal(
                $"A 16-bit depth conversion copy needs single-sample, single-level images of one extent and layer count: sourceSamples={source.Backing.Samples} destinationSamples={destination.Backing.Samples} " +
                $"sourceLevels={source.Description.Resources.Levels} destinationLevels={destination.Description.Resources.Levels} sourceLayers={source.Description.Resources.Layers} destinationLayers={destination.Description.Resources.Layers}.");
        }

        var layers = wide.Description.Resources.Layers;
        var wideSlice = (ulong)wide.Description.Pitch * wide.Description.Extent.Height * transferBytes;
        var narrowSlice = ((ulong)narrow.Description.Pitch * narrow.Description.Extent.Height * sizeof(ushort) + 3) & ~3UL;
        if (layers == 0 || wideSlice > ulong.MaxValue / layers || narrowSlice > ulong.MaxValue / layers)
        {
            throw SubmissionScheduler.Fatal($"The 16-bit depth conversion size overflows: layers={layers} wideSlice={wideSlice} narrowSlice={narrowSlice}.");
        }

        if (!sourceWide && layers == 1 && !narrow.Description.IsDepth && narrow.Backing.ImageType == ImageType.Type2D &&
            wide.Backing.ImageType == ImageType.Type2D && (narrow.Backing.Usage & ImageUsageFlags.SampledBit) != 0 &&
            ViewFormatRules.AreImageViewFormatsCompatible(narrow.Backing.Format, Format.R16Uint, narrow.Backing.Flags))
        {
            _blit.Blit(source, destination, Format.R16Uint);
            return true;
        }

        var wideSize = wideSlice * layers;
        var narrowSize = narrowSlice * layers;
        var narrowCopies = DepthCopies(narrow.Description, narrowSlice, narrow.Description.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit);
        var narrowBuffer = _tiler.GetScratchBuffer(narrowSize);
        var useFloat32Depth = DepthFormatRule.AspectTransferFormat(wide.Backing.Format) == Format.D32Sfloat;
        if (sourceWide)
        {
            _tiler.NarrowDepth(source, narrowBuffer, useFloat32Depth, narrow.Description.Pitch, narrowSlice);
            destination.UploadFromBuffer(narrowCopies, narrowBuffer.Buffer, narrowBuffer.Offset, narrowBuffer.Size);
        }
        else
        {
            var wideBuffer = _tiler.GetScratchBuffer(wideSize);
            source.DownloadToBuffer(narrowCopies, narrowBuffer.Buffer, narrowBuffer.Offset, narrowBuffer.Size);
            _tiler.WidenDepth(narrowBuffer, wideBuffer, useFloat32Depth, new DepthConversionLayout
            {
                Width = wide.Description.Extent.Width,
                Height = wide.Description.Extent.Height,
                Layers = layers,
                SourceRowStride = (ulong)narrow.Description.Pitch * sizeof(ushort),
                TargetRowStride = (ulong)wide.Description.Pitch * transferBytes,
                SourceSliceStride = narrowSlice,
                TargetSliceStride = wideSlice,
            });
            destination.UploadFromBuffer(DepthCopies(wide.Description, wideSlice), wideBuffer.Buffer, wideBuffer.Offset, wideBuffer.Size);
        }

        return true;
    }

    private static readonly bool DirectDepthColorCopies = Environment.GetEnvironmentVariable("SHARPEMU_DEPTH_COLOR_COPY") != "0";

    private void CopyWholeImage(ResourceSlotIdentifier destinationImageIdentifier, ResourceSlotIdentifier sourceImageIdentifier)
    {
        RefreshCopySource(sourceImageIdentifier);
        var destination = _slots[destinationImageIdentifier];
        var source = _slots[sourceImageIdentifier];
        WatchImage(destinationImageIdentifier);
        if (source.Backing.Samples != destination.Backing.Samples)
        {
            throw SubmissionScheduler.Fatal($"An image copy needs equal sample counts: source={source.Backing.Samples} destination={destination.Backing.Samples}.");
        }

        PrepareCopyTarget(destination);
        if (source.IsBufferModified)
        {
            if (source.Description.Data == destination.Description.Data)
            {
                destination.MarkBufferModified();
            }

            return;
        }

        var sourceDepth = source.Description.IsDepth;
        var destinationDepth = destination.Description.IsDepth;
        if (sourceDepth && !destinationDepth && SampleClearsDepth(source))
            ClearDepthBeforeSample(source);
        var sourceType = source.Backing.ImageType;
        var destinationType = destination.Backing.ImageType;
        var compatibleTypes = sourceType == destinationType ||
                              (sourceType == ImageType.Type2D && destinationType == ImageType.Type3D) ||
                              (sourceType == ImageType.Type3D && destinationType == ImageType.Type2D);
        var directCopy = compatibleTypes &&
                         (source.Backing.Format == destination.Backing.Format ||
                          (!sourceDepth && !destinationDepth && ViewFormatRules.BlockBytes(source.Backing.Format) == ViewFormatRules.BlockBytes(destination.Backing.Format)));
        if (directCopy || (DirectDepthColorCopies && _device.DepthColorCopySupported && compatibleTypes && sourceDepth != destinationDepth &&
            (sourceDepth
                ? ViewFormatRules.CopiesBetweenDepthAndColor(source.Backing.Format, destination.Backing.Format)
                : ViewFormatRules.CopiesBetweenDepthAndColor(destination.Backing.Format, source.Backing.Format))))
        {
            CopyImage(source, destination);
        }
        else if (!CopyDepth16(destination, source) && !_depthPlanes.TryCopy(source, destination))
        {
            if (source.Backing.Samples != 1 || destination.Backing.Samples != 1)
            {
                throw SubmissionScheduler.Fatal($"A cross-format multisample image copy is not supported: sourceFormat={(int)source.Backing.Format} destinationFormat={(int)destination.Backing.Format} samples={source.Backing.Samples}.");
            }

            destination.CopyThroughBuffer(source, _bufferCache.GetTransferRing(GpuBufferUsage.DeviceLocal, Math.Min(source.Description.Data.Size, destination.Description.Data.Size)));
        }

        if (source.IsGpuModified)
        {
            // Over the same bytes the copy moves the source's contents, nothing newer: a readback of the source still to
            // land carries them too and keeps its pages.
            InheritGpuWrite(destination, source, "overlap-copy", supersedesReadbacks: source.Description.Data != destination.Description.Data);
        }

        destination.ClearBufferModified();
    }

    // Two formats of one surface with the same layout are separate images over the same guest
    // bytes, which the GPU writes through either of them. Before one is used, it copies the
    // newest GPU contents among them, as unified guest memory would show them (the alias
    // synchronization of other unified-memory emulators). Depth keeps its reinterpretation path.
    private void SynchronizeAliases(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots[imageIdentifier];
        if (image.Description.IsDepth || ImageDescription.IsEmptyRange(image.Description.Data) || !SharesStartWithAnotherImage(image))
        {
            return;
        }

        var newest = ResourceSlotIdentifier.Invalid;
        var newestContents = image.ContentSequence;
        var newestStencil = ResourceSlotIdentifier.Invalid;
        var newestStencilContents = newestContents;
        foreach (var aliasIdentifier in FindImagesInRange(image.Description.Data.Address, 1, pageOverlap: false))
        {
            // A depth image's stencil plane of exactly this span, which the GPU wrote after this
            // image last changed, is newer than the image (the guest memory under both is stale).
            if (aliasIdentifier != imageIdentifier && _slots.TryGet(aliasIdentifier) is { DepthOwner.IsValid: true, IsGpuModified: true } plane &&
                plane.Description.Data == image.Description.Data && plane.ContentSequence > newestStencilContents)
            {
                newestStencil = aliasIdentifier;
                newestStencilContents = plane.ContentSequence;
            }

            if (aliasIdentifier == imageIdentifier || _slots.TryGet(aliasIdentifier) is not { } alias || !alias.Registered ||
                alias.DepthOwner.IsValid || !alias.SafeToDownload || alias.ContentSequence <= newestContents ||
                !IsSameLayoutAlias(image.Description, alias.Description))
            {
                continue;
            }

            newest = aliasIdentifier;
            newestContents = alias.ContentSequence;
        }

        if (newestStencil.IsValid && newestStencilContents > newestContents)
        {
            // Only an 8-bit single-level image can show the plane; its values come from the owner.
            var owner = _slots[_slots[newestStencil].DepthOwner];
            if (image.Backing.Exists && image.Backing.Format == Format.R8Uint && CanWriteBackStencilPlane(owner) &&
                image.Backing.MipLevels == 1 && image.Backing.Layers == owner.Backing.Layers &&
                image.Backing.Extent.Width <= owner.Backing.Extent.Width && image.Backing.Extent.Height <= owner.Backing.Extent.Height)
            {
                owner.CopyStencilStorage(image, _bufferCache.GetUtilityBuffer(GpuBufferUsage.DeviceLocal), writeBack: false);
                // The copy is newer than guest memory, which a refresh must not paint over it.
                TakeGpuOwnership(image);
                image.ContentSequence = newestStencilContents;
                return;
            }
        }

        if (!newest.IsValid)
        {
            return;
        }

        CopyWholeImage(imageIdentifier, newest);
        image.ContentSequence = newestContents;
    }

    // Whether the depth image's stencil aspect can be copied now: a single-sample native image while commands are recorded.
    private bool CanWriteBackStencilPlane(CachedImage depth) =>
        _scheduler.Active && !depth.DepthOwner.IsValid && depth.Description.IsDepth && depth.Description.HasStencil &&
        depth.Backing.Exists && depth.Description.Samples == 1 && depth.Backing.Samples == 1;

    private static bool IsSameLayoutAlias(in ImageDescription image, in ImageDescription alias) =>
        !alias.IsDepth && alias.Data == image.Data && SameExtent(alias.Extent, image.Extent) && alias.Type == image.Type &&
        alias.Samples == image.Samples && alias.BytesPerBlock == image.BytesPerBlock && alias.SameTiling(image) &&
        alias.Resources == image.Resources && SameMipLayout(alias, image);

    // Two sizes of one surface, as a dynamic-resolution title alternates between them. A deeper volume at the same address
    // replaces the shallower one instead (its slices share the layout).
    private static bool IsResizeSibling(in ImageDescription image, in ImageDescription candidate) =>
        !candidate.IsDepth && !image.IsVolume && candidate.Data.Address == image.Data.Address && candidate.Data.Size != image.Data.Size &&
        !SameExtent(candidate.Extent, image.Extent) && candidate.Type == image.Type &&
        candidate.Samples == image.Samples && candidate.BytesPerBlock == image.BytesPerBlock &&
        candidate.SameTiling(image) && candidate.Resources == image.Resources &&
        candidate.PixelFormat == image.PixelFormat;

    // A freshly created size of a surface copies the shared rectangle of the newest
    // GPU-written sibling, so switching the render resolution keeps the previous
    // frame's content instead of starting from stale guest bytes.
    private bool SyncResizedSibling(ResourceSlotIdentifier imageIdentifier)
    {
        var newest = FindNewerResizedSibling(imageIdentifier);
        if (!newest.IsValid)
        {
            return false;
        }

        var image = _slots[imageIdentifier];
        var source = _slots[newest];
        var width = Math.Min(source.Description.Extent.Width, image.Description.Extent.Width);
        var height = Math.Min(source.Description.Extent.Height, image.Description.Extent.Height);
        WatchImage(imageIdentifier);
        image.CopyRegionFrom(source, 0, 0, 0, 0, width, height);
        image.MarkGpuModified();
        return true;
    }

    private bool TakeGrownTarget(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots[imageIdentifier];
        if (image.Description.Resources.Levels == 1 || image.Description.IsDepth || image.IsBufferModified ||
            !GrownTargets.TryTake(image.Description.Data.Address, out var address))
        {
            return false;
        }

        CachedImage? newest = null;
        foreach (var identifier in FindImagesInRange(address, 1, pageOverlap: false))
        {
            if (identifier != imageIdentifier && _slots.TryGet(identifier) is { Registered: true, IsGpuModified: true, IsCpuDirty: false, IsBufferModified: false } candidate &&
                !candidate.DepthOwner.IsValid && candidate.Description.Data.Address == address && candidate.Description.Resources.Levels == 1 &&
                candidate.Description.Resources.Layers == 1 && image.Description.Resources.Layers == 1 &&
                candidate.Backing.Samples == 1 && image.Backing.Samples == 1 && candidate.Backing.Format == image.Backing.Format &&
                SameExtent(candidate.Description.Extent, image.Description.Extent) &&
                (newest is null || candidate.GpuWriteSequence > newest.GpuWriteSequence))
            {
                newest = candidate;
            }
        }

        if (newest is null)
        {
            return false;
        }

        WatchImage(imageIdentifier);
        image.CopyFrom(newest);
        image.Uses = newest.Uses;
        image.MarkGpuModified();
        return true;
    }

    // The newest GPU-written other size of this surface that the GPU wrote after the image, when its shared rectangle can
    // be copied. Sizes share their start address, so only the images over the first byte are candidates. With refreshed, the
    // one an image would take that no longer waits for its refresh.
    private ResourceSlotIdentifier FindNewerResizedSibling(ResourceSlotIdentifier imageIdentifier, bool refreshed = false)
    {
        var image = _slots[imageIdentifier];
        if (image.Description.IsDepth || ImageDescription.IsEmptyRange(image.Description.Data) ||
            image.Description.Resources.Layers != 1 || image.Backing.Samples != 1)
        {
            return ResourceSlotIdentifier.Invalid;
        }

        var newest = ResourceSlotIdentifier.Invalid;
        var newestWrite = image.GpuWriteSequence;
        foreach (var candidateIdentifier in FindImagesInRange(image.Description.Data.Address, 1, pageOverlap: false))
        {
            if (candidateIdentifier == imageIdentifier || _slots.TryGet(candidateIdentifier) is not { } candidate || !candidate.Registered ||
                candidate.DepthOwner.IsValid || candidate.GpuWriteSequence <= newestWrite || !candidate.IsGpuModified ||
                !IsResizeSibling(image.Description, candidate.Description))
            {
                continue;
            }

            newest = candidateIdentifier;
            newestWrite = candidate.GpuWriteSequence;
        }

        if (!newest.IsValid)
        {
            return ResourceSlotIdentifier.Invalid;
        }

        var source = _slots[newest];
        // Newer guest bytes reach the image through its own refresh; copying the sibling
        // would paint stale GPU contents over them.
        if (source.Backing.Format != image.Backing.Format || source.IsBufferModified || source.IsCpuDirty || (image.IsBufferModified && !refreshed) ||
            Math.Min(source.Description.Extent.Width, image.Description.Extent.Width) == 0 ||
            Math.Min(source.Description.Extent.Height, image.Description.Extent.Height) == 0)
        {
            return ResourceSlotIdentifier.Invalid;
        }

        return newest;
    }

    // The destination now holds the source's contents: after a raw write over them they are no newer than the buffer's.
    private void InheritGpuWrite(CachedImage destination, CachedImage source, string by, bool supersedesReadbacks = true)
    {
        MarkImageGpuWrite(destination, supersedesReadbacks: supersedesReadbacks, by: by);
        if (!supersedesReadbacks) HandOverReads(source, destination);
        destination.GpuWriteTick = source.GpuWriteTick;
        if (source.RawWriteAfterGpuWrite)
        {
            destination.MarkRawWriteAfterGpuWrite();
        }
    }

    private void CopyIntoMip(ResourceSlotIdentifier destinationImageIdentifier, ResourceSlotIdentifier sourceImageIdentifier, uint mip, uint layer)
    {
        RefreshCopySource(sourceImageIdentifier);
        var destination = _slots[destinationImageIdentifier];
        var source = _slots[sourceImageIdentifier];
        WatchImage(destinationImageIdentifier);
        // A description can match the source at a level its backing does not hold (CachedImage keeps no more levels
        // than the backing's extent has): the destination keeps what it read from the guest.
        if (mip >= destination.Backing.MipLevels)
        {
            return;
        }

        if (source.IsBufferModified || source.Backing.Samples != destination.Backing.Samples)
        {
            throw SubmissionScheduler.Fatal($"The mip copy source ownership or sample count is invalid: bufferModified={source.IsBufferModified} sourceSamples={source.Backing.Samples} destinationSamples={destination.Backing.Samples}.");
        }

        destination.CopyMipFrom(source, mip, layer);
        if (source.IsGpuModified)
        {
            destination.MarkBufferWritesWhole();
            InheritGpuWrite(destination, source, "mip-copy");
        }
    }

    // The last slice of a target's view is an upper limit that can lie past the end of the array. A draw that selects no slice
    // reaches the first one alone, so the later ones are left out where the target's image lacks them or where they are not mapped.
    public void LeaveOutUnreachedLayers(ref ImageRequest request)
    {
        var fitted = request.Description;
        if (request.ReachedLayers == 0 || request.ReachedLayers >= fitted.Resources.Layers ||
            (!FitsHeldLayers(request, ref fitted) &&
             (!LacksTexels(request.Description) || !TrySetLayers(ref fitted, request.ReachedLayers))))
        {
            return;
        }

        request.Description = fitted;
        request.View = request.View with { LayerCount = 1 };
    }

    private bool FitsHeldLayers(in ImageRequest request, ref ImageDescription fitted)
    {
        using var held = _lock.Read();
        foreach (var candidate in CollectImagesInRange(request.Description.Data.Address, 1))
        {
            ref readonly var image = ref _slots[candidate].Description;
            var resized = request.Description;
            if (image.Resources.Layers >= request.ReachedLayers && image.Resources.Layers < resized.Resources.Layers &&
                TrySetLayers(ref resized, image.Resources.Layers) && HasSameBacking(image, resized, exactFormat: false))
            {
                fitted = resized;
                return true;
            }
        }

        return false;
    }

    private static bool GrowImageToLayers(ref ImageDescription info, uint layers) =>
        info.Resources.Levels == 1 && layers > info.Resources.Layers &&
        info.MipLayout[0].Offset == 0 && info.MipLayout[0].Size == info.Data.Size && TrySetLayers(ref info, layers);

    private static bool TrySetLayers(ref ImageDescription info, uint layers)
    {
        var current = info.Resources.Layers;
        if (current == 0)
        {
            return false;
        }

        static bool TryStretch(ref GuestSpan range, uint currentLayers, uint newLayers)
        {
            if (range.Size == 0)
            {
                return true;
            }

            if (range.Size % currentLayers != 0)
            {
                return false;
            }

            range = new GuestSpan(range.Address, range.Size / currentLayers * newLayers);
            return true;
        }

        var grown = info;
        if (!TryStretch(ref grown.Data, current, layers) ||
            !TryStretch(ref grown.Stencil, current, layers) ||
            !TryStretch(ref grown.Metadata.Range, current, layers))
        {
            return false;
        }

        for (var level = 0; level < grown.Resources.Levels; level++)
        {
            grown.MipLayout[level].Size = grown.MipLayout[level].Size / current * layers;
        }

        grown.Resources = grown.Resources with { Layers = layers };
        info = grown;
        return true;
    }

    // A block-compressed image states its pitch and height in texels, and the uncompressed view of its blocks states them in blocks,
    // so a side that is compressed is compared in blocks.
    private static bool SameMipLayout(in ImageDescription left, in ImageDescription right, int levels = ImageDescription.MaxLevels)
    {
        var leftShift = left.IsBlock ? 2 : 0;
        var rightShift = right.IsBlock ? 2 : 0;
        for (var level = 0; level < levels; level++)
        {
            var a = left.MipLayout[level];
            var b = right.MipLayout[level];
            if (a.Offset != b.Offset || a.Size != b.Size || (a.Pitch >> leftShift) != (b.Pitch >> rightShift) ||
                (a.Height >> leftShift) != (b.Height >> rightShift))
            {
                return false;
            }
        }

        return true;
    }

    // Whether an image lacks levels or layers of the request. A depth image that took over another one keeps the larger counts of
    // the two in their order (ResolveDepthOverlap).
    private static bool LacksSubresources(in ImageDescription image, in ImageDescription requested) =>
        image.IsDepth ? image.Resources < requested.Resources : !image.Resources.Covers(requested.Resources);

    // Whether the memory of a cached texture now holds another texture that its image cannot serve. A narrower one in rows of the
    // same pitch would show the padding of its rows. In one with another number of levels the smaller levels lie first, so the
    // levels both have lie elsewhere. An image the GPU wrote last keeps serving its aliases, and the resident levels of a streamed
    // chain are matched by their guest levels.
    private static bool HoldsAnotherTexture(in ImageDescription requested, ImageRole role, CachedImage cached)
    {
        ref readonly var held = ref cached.Description;
        if (role != ImageRole.Texture || (cached.IsGpuModified && !cached.IsDefinitelyCpuDirty && !cached.IsBufferModified) ||
            requested.FirstLevel != 0 || held.FirstLevel != 0)
        {
            return false;
        }

        if (requested.IsBlock == held.IsBlock && requested.Extent.Width < held.Extent.Width) return true;
        if (requested.Resources.Levels == held.Resources.Levels) return false;

        // The levels of a tail block all have the block's offset. Level 0 of a small chain lies inside it, not at its start as the
        // only level of a texture does.
        ref readonly var chain = ref requested.Resources.Levels > held.Resources.Levels ? ref requested : ref held;
        var shared = (int)Math.Min(requested.Resources.Levels, held.Resources.Levels);
        return !SameMipLayout(requested, held, shared) || (shared == 1 && chain.MipLayout[0].Offset == chain.MipLayout[1].Offset);
    }

    private static bool DepthOverlapRecreates(in ImageDescription requested, ImageRole role, CachedImage cached, bool exactFormat)
    {
        ref readonly var cachedInfo = ref cached.Description;
        var stencilMatch = requested.HasStencil == cachedInfo.HasStencil;
        var bppMatch = requested.BytesPerBlock == cachedInfo.BytesPerBlock;
        var rawD16Texture =
            role == ImageRole.Texture && cachedInfo.IsDepth &&
            cachedInfo.GuestFormat == GuestPixelFormat.Bits16UNorm && requested.GuestFormat == GuestPixelFormat.Bits16UInt &&
            requested.PixelFormat == Format.R16Uint && cached.Backing.Samples == 1 && requested.Samples == 1 &&
            requested.Data == cachedInfo.Data && SameExtent(requested.Extent, cachedInfo.Extent) && requested.Resources == cachedInfo.Resources &&
            requested.Type == cachedInfo.Type && requested.Pitch == cachedInfo.Pitch && requested.SameTiling(cachedInfo) &&
            !requested.HasStencil && !cachedInfo.HasStencil && !requested.HasMetadata && !cachedInfo.HasMetadata;
        // A uint sample reads the float's bits. A Vulkan depth view would return a float to the integer sampler.
        var rawD32Texture =
            role == ImageRole.Texture && cachedInfo.IsDepth &&
            cachedInfo.GuestFormat == GuestPixelFormat.Bits32Float && requested.GuestFormat == GuestPixelFormat.Bits32UInt &&
            requested.PixelFormat == Format.R32Uint && cached.Backing.Samples == 1 && requested.Samples == 1 &&
            requested.Data == cachedInfo.Data && SameExtent(requested.Extent, cachedInfo.Extent) && requested.Resources == cachedInfo.Resources &&
            requested.Type == cachedInfo.Type && requested.Pitch == cachedInfo.Pitch && requested.SameTiling(cachedInfo) &&
            !requested.HasStencil && !cachedInfo.HasStencil && !requested.HasMetadata &&
            (!cachedInfo.HasMetadata || (cachedInfo.Metadata.Kind == MetadataKind.Htile && cachedInfo.Resources == SubresourceCount.Single));
        var recreate = cachedInfo.Resources < requested.Resources;
        switch (role)
        {
            case ImageRole.Texture:
                recreate |= requested.IsDepth && !cachedInfo.IsDepth;
                recreate |= rawD16Texture;
                recreate |= rawD32Texture;
                // A color texture that reads neither the depth nor the stencil plane
                // reinterprets the memory as color, so its bytes move to a color image.
                recreate |= cachedInfo.IsDepth && !requested.IsDepth &&
                            !ViewFormatRules.IsDepthCompatible(requested.PixelFormat) &&
                            !ViewFormatRules.IsStencilViewFormat(requested.PixelFormat);
                break;
            case ImageRole.StorageImage:
            case ImageRole.ColorTarget:
            case ImageRole.DisplaySurface:
                recreate |= cachedInfo.IsDepth;
                break;
            case ImageRole.DepthTarget:
                recreate |= !cachedInfo.IsDepth;
                // A matching combined image can keep its stencil plane while a depth-only view is bound.
                // A widened host depth format still needs conversion to preserve the requested precision.
                var depthAspectOnly = !exactFormat && !requested.HasStencil && cachedInfo.HasStencil &&
                    DepthFormatRule.AspectTransferFormat(cached.Backing.Format) == requested.PixelFormat &&
                    requested.GuestFormat == cachedInfo.GuestFormat && requested.Data == cachedInfo.Data &&
                    requested.Type == cachedInfo.Type && requested.SameTiling(cachedInfo) &&
                    requested.Resources == cachedInfo.Resources && requested.Samples == cachedInfo.Samples &&
                    requested.Pitch == cachedInfo.Pitch && SameExtent(requested.Extent, cachedInfo.Extent) &&
                    SameMipLayout(requested, cachedInfo, (int)requested.Resources.Levels);
                recreate |= cachedInfo.IsDepth && (!bppMatch || (!stencilMatch && !depthAspectOnly));
                break;
        }

        return recreate;
    }

    private static readonly bool DepthStorageCopies = Environment.GetEnvironmentVariable("SHARPEMU_DEPTH_STORAGE_COPIES") != "0";

    // A run of stores without a depth use between them is cheaper on an image of its own.
    private const int MaxDepthStorageCopies = 4;

    // A shader that stores to a depth target's memory writes a color copy of it (AcquireDepthStorage). The depth image stays the
    // one image of the memory, so nothing recorded with it has to be found again.
    private bool StoresThroughDepthCopy(in ImageDescription requested, ImageRole role, CachedImage cached, bool exactFormat) =>
        DepthStorageCopies && role == ImageRole.StorageImage && !exactFormat && _device.DepthColorCopySupported &&
        cached.Uses.DepthTarget && !cached.Binding.IsTarget && cached.DepthStorageCopies < MaxDepthStorageCopies &&
        cached.Description.IsDepth && !requested.IsDepth && !cached.Description.HasStencil && !requested.HasStencil &&
        cached.Backing.ImageType == ImageType.Type2D && cached.Backing.Samples == 1 && cached.Backing.MipLevels == 1 &&
        // A store must supersede the old clear. A copy can consume only a known, single-layer clear.
        (cached.MetadataRegistration is not { Kind: SurfaceMetadataKind.HTile, Invalidated: false } htile ||
            (cached.Description.Resources.Layers <= 32 && (htile.ClearMask & SliceBits(0, cached.Description.Resources.Layers)) == 0) ||
            (cached.Description.Resources.Layers == 1 && SampleClearsDepth(cached))) &&
        ViewFormatRules.CopiesBetweenDepthAndColor(cached.Backing.Format, requested.PixelFormat) &&
        requested.Data == cached.Description.Data && SameExtent(requested.Extent, cached.Description.Extent) &&
        requested.Resources == cached.Description.Resources && requested.Type == cached.Description.Type &&
        requested.Pitch == cached.Description.Pitch && requested.SameTiling(cached.Description);

    internal CachedImage AcquireDepthStorage(ResourceSlotIdentifier imageIdentifier, in ImageRequest request)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("depth storage");
        }

        using var held = _lock.Hold();
        var depth = _slots[imageIdentifier];
        TouchImage(depth);
        MarkImageGpuWrite(depth, by: "storage");
        var cpuWritten = RefreshFromGuest(imageIdentifier, RefreshRequest(depth));
        if (SampleClearsDepth(depth))
        {
            ClearDepthBeforeSample(depth);
        }

        TakeGpuOwnership(depth);
        ScheduleReadbackAfterCpuWrite(imageIdentifier, depth, cpuWritten);
        if (++depth.DepthStorageCopies == MaxDepthStorageCopies)
        {
            InvalidateLookups(depth.Description.Data.Address, depth.Description.Data.End);
        }

        var description = request.Description;
        description.Data = default;
        description.Metadata = default;
        var storage = new CachedImage(_device, _scheduler, _backing, description, _backingPool, _reportAllocationFailure);
        CopyImage(depth, storage);
        return storage;
    }

    // Copies the levels both images have; the stencil plane is never copied and stays as it is.
    internal void CopyImage(CachedImage source, CachedImage destination)
    {
        if (!_depthPlanes.TryCopy(source, destination))
        {
            destination.CopyFrom(source);
        }
    }

    private ResourceSlotIdentifier ResolveDepthOverlap(in ImageDescription requested, ImageRole role, ResourceSlotIdentifier cachedImageIdentifier, bool exactFormat)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageOverlap);
        var cached = _slots[cachedImageIdentifier];
        ref var cachedInfo = ref cached.Description;
        if (!cachedInfo.IsDepth && !requested.IsDepth)
        {
            return ResourceSlotIdentifier.Invalid;
        }

        if (KeepsTargetAliasApart(requested, role, cached))
        {
            _keptApartTarget = cached;
            return ResourceSlotIdentifier.Invalid;
        }

        if (StoresThroughDepthCopy(requested, role, cached, exactFormat) || !DepthOverlapRecreates(requested, role, cached, exactFormat))
        {
            return cachedImageIdentifier;
        }

        // Colour bits are no depth. A depth target with HTile over them starts like one in unused memory, cleared by its HTile.
        var startsCleared = role == ImageRole.DepthTarget && requested.Metadata.Kind == MetadataKind.Htile &&
            !cachedInfo.IsDepth && !ViewFormatRules.IsDepthCompatible(cachedInfo.PixelFormat);
        if (startsCleared && requested.Data.Size >= cachedInfo.Data.Size)
        {
            PublishScheduledReadbackBeforeReplacement(cachedImageIdentifier);
            var cleared = InsertImage(requested);
            if (cached.Binding.IsBound || cached.Binding.IsTarget)
            {
                cached.Binding.NeedsRebind = true;
                BumpStateEpoch();
            }

            ReleaseImage(cachedImageIdentifier);
            return cleared;
        }

        // The surface keeps its one depth image, which takes the colour bits. A second one beside it would go on serving the reads
        // after the next depth write.
        if (role == ImageRole.Texture && requested.IsDepth && !cachedInfo.IsDepth && FindDepthImage(requested) is { IsValid: true } depthImage)
        {
            if (cached.GpuWriteSequence > _slots[depthImage].GpuWriteSequence) CopyWholeImage(depthImage, cachedImageIdentifier);
            return depthImage;
        }

        // HTile belongs to the attachment view; it does not change the shared depth slice stride.
        var separateDepthMetadata = role == ImageRole.DepthTarget && requested.Metadata.Kind == MetadataKind.Htile &&
            requested.Metadata.Compression == DisplayCompression.Uncompressed && !requested.Metadata.StencilCompressed;
        var retainCachedLayout =
            requested.Samples == 1 && cachedInfo.Samples == 1 && cached.Backing.Samples == 1 &&
            requested.BytesPerBlock == cachedInfo.BytesPerBlock && requested.Data.Address == cachedInfo.Data.Address &&
            requested.Data.Size < cachedInfo.Data.Size && SameExtent(requested.Extent, cachedInfo.Extent) &&
            requested.Resources.Levels == 1 && cachedInfo.Resources.Levels == 1 &&
            requested.Resources.Layers != 0 && cachedInfo.Resources.Layers != 0 &&
            requested.Resources.Layers < cachedInfo.Resources.Layers &&
            requested.Type == cachedInfo.Type && requested.Pitch == cachedInfo.Pitch && requested.SameTiling(cachedInfo) &&
            requested.MipLayout[0].Offset == 0 && cachedInfo.MipLayout[0].Offset == 0 &&
            requested.MipLayout[0].Size == requested.Data.Size && cachedInfo.MipLayout[0].Size == cachedInfo.Data.Size &&
            requested.Data.Size % requested.Resources.Layers == 0 && cachedInfo.Data.Size % cachedInfo.Resources.Layers == 0 &&
            requested.Data.Size / requested.Resources.Layers == cachedInfo.Data.Size / cachedInfo.Resources.Layers &&
            !requested.HasStencil && !cachedInfo.HasStencil && (!requested.HasMetadata || separateDepthMetadata) && !cachedInfo.HasMetadata;
        RefreshFromGuest(cachedImageIdentifier, RefreshRequest(cached));
        PublishScheduledReadbackBeforeReplacement(cachedImageIdentifier);
        var replacementInfo = requested;
        if (retainCachedLayout)
        {
            replacementInfo.Data = cachedInfo.Data;
            replacementInfo.Resources = cachedInfo.Resources;
            replacementInfo.MipLayout = cachedInfo.MipLayout;
        }
        else
        {
            var merged = SubresourceCount.Max(requested.Resources, cachedInfo.Resources);
            if (merged.Layers > requested.Resources.Layers && !GrowImageToLayers(ref replacementInfo, merged.Layers))
            {
                merged = merged with { Layers = requested.Resources.Layers };
            }

            replacementInfo.Resources = merged;
        }

        // A partial depth bind leaves the other layers in guest memory intact.
        replacementInfo.HtileClearMask = startsCleared ? requested.HtileClearMask & SliceBits(0, requested.Resources.Layers) : 0;
        var replacementImageIdentifier = InsertImage(replacementInfo);
        var replacement = _slots[replacementImageIdentifier];
        replacement.Uses = cached.Uses;
        if (cached.Binding.IsBound || cached.Binding.IsTarget)
        {
            cached.Binding.NeedsRebind = true;
            BumpStateEpoch();
        }

        if (cached.Backing.Samples == replacement.Backing.Samples)
        {
            var copySupported = cached.Backing.Samples == 1 || cached.Backing.Format == replacement.Backing.Format ||
                                (!cachedInfo.IsDepth && !replacement.Description.IsDepth && ViewFormatRules.AreCompatible(cached.Backing.Format, replacement.Backing.Format));
            if (copySupported)
            {
                CopyWholeImage(replacementImageIdentifier, cachedImageIdentifier);
            }
            else
            {
                Console.Error.WriteLine($"[GPU][WARN] A cross-format multisample depth copy is not supported: cachedFormat={(int)cached.Backing.Format} replacementFormat={(int)replacement.Backing.Format} samples={cached.Backing.Samples}.");
            }
        }
        else if (cached.Backing.Samples == 1 && replacement.Backing.Samples > 1 && replacement.Description.IsDepth)
        {
            RefreshCopySource(cachedImageIdentifier);
            if (cached.IsBufferModified || cached.IsDefinitelyCpuDirty)
            {
                throw SubmissionScheduler.Fatal($"The multisample depth conversion source is not native-current: address=0x{cachedInfo.Data.Address:X16} bufferModified={cached.IsBufferModified} cpuDirty={cached.IsDefinitelyCpuDirty}.");
            }

            PrepareCopyTarget(replacement);
            _blit.Reinterpret(cached, replacement);
            TakeGpuOwnership(replacement);
            if (cached.RawWriteAfterGpuWrite)
            {
                replacement.MarkRawWriteAfterGpuWrite();
            }
        }
        else
        {
            Console.Error.WriteLine($"[GPU][WARN] An unequal-sample depth overlap copy is not supported: cachedSamples={cached.Backing.Samples} replacementSamples={replacement.Backing.Samples}.");
        }

        if (cachedInfo.IsDepth && cachedInfo.HasStencil && !requested.HasStencil)
            PreserveStencilBeforeDepthSplit(cachedImageIdentifier, cached);

        MoveHtileRegistration(cached, replacementImageIdentifier);
        ReleaseImage(cachedImageIdentifier);
        return replacementImageIdentifier;
    }

    // An HTile record belongs to the surface, not to the image that stands for it: a clear the guest wrote into the HTile and
    // no bind has consumed yet must reach the depth image that takes over, or the next pass tests against the depth before it.
    // The words a read still has to generate come from that image too, which holds the same depth. While there are such words, a color
    // image takes the record as well (a title samples its depth as R32 or writes it from a compute shader) and hands it to the next
    // depth image: without it, a read would find the words of an older frame.
    private void MoveHtileRegistration(CachedImage source, ResourceSlotIdentifier replacementIdentifier)
    {
        var replacement = _slots[replacementIdentifier];
        if (source.MetadataRegistration is not { Kind: SurfaceMetadataKind.HTile } registration ||
            (!replacement.Description.IsDepth && registration.StaleMask == 0))
        {
            return;
        }

        var metadata = source.Description.IsDepth ? source.Description.Metadata : registration.DepthDescription;
        var address = metadata.Range.Address;
        if ((replacement.Description.HasMetadata && replacement.Description.Metadata.Range.Address != address) ||
            !_surfaceMetadata.TryGetValue(address, out var registered) || !ReferenceEquals(registered, registration))
        {
            return;
        }

        if (!replacement.Description.IsDepth)
        {
            // Metadata in the description of a color image would stand for its DCC.
            registration.DepthDescription = metadata;
        }
        else if (!replacement.Description.HasMetadata)
        {
            replacement.Description.Metadata = metadata;
            replacement.Description.Metadata.StencilCompressed &= replacement.Description.HasStencil;
        }

        registration.StaleImage = replacementIdentifier;
        replacement.MetadataRegistration = registration;
        source.MetadataRegistration = null;
    }

    private void PreserveStencilBeforeDepthSplit(ResourceSlotIdentifier depthId, CachedImage depth)
    {
        var range = depth.Description.Stencil;
        if (depth.Backing.Samples != 1 || depth.Backing.MipLevels != 1) return;
        foreach (var id in FindImagesInRange(range.Address, range.Size, pageOverlap: false))
        {
            var plane = _slots[id];
            if (plane.DepthOwner != depthId || plane.Description.Data != range || !plane.IsGpuModified ||
                plane.IsDefinitelyCpuDirty || plane.IsBufferModified || plane.RawWriteAfterGpuWrite) continue;
            // The release of the depth copies the plane into this proxy's own image (KeepStencilPlanesInProxies), but not the
            // stencil of a depth whose HTile holds stencil (NeedsStencilDownload).
            if (ProxyHoldsStencilNatively(plane, depth) && !depth.Description.Metadata.StencilCompressed) continue;

            var info = StencilPlaneDescription(plane, depth);
            info.PixelFormat = Format.R8Uint;
            info.Stencil = default;
            info.Metadata = default;
            info.MipLayout[0] = new MipLevelLayout { Size = range.Size, Pitch = info.Pitch, Height = info.Extent.Height };
            var retainedId = InsertImage(info);
            var retained = _slots[retainedId];
            retained.HoldsSplitStencil = true;
            depth.CopyStencilStorage(retained, _bufferCache.GetTransferRing(GpuBufferUsage.DeviceLocal, range.Size), writeBack: false);
            WatchImage(retainedId);
            TakeGpuOwnership(retained, advanceOrder: false);
            // Another depth may have written the memory since: the copy is as old as the plane.
            retained.TakeWriteOrder(plane);
            break;
        }
    }

    // A depth image bound again with another stencil plane keeps the stencil the GPU wrote to its former plane as an image of
    // its own, as a depth split does, and lets go of the former plane's association: a view of that plane then finds the kept
    // image instead of leading to the depth image, whose stencil aspect now holds the other plane.
    private void DetachMovedStencilPlane(ResourceSlotIdentifier depthId, CachedImage depth, GuestSpan plane)
    {
        var former = depth.Description.Stencil;
        if (!depth.Description.HasStencil || !ImageDescription.IsValidRange(former) || former == plane)
        {
            return;
        }

        PreserveStencilBeforeDepthSplit(depthId, depth);
        foreach (var id in FindImagesInRange(former.Address, former.Size, pageOverlap: false))
        {
            var record = _slots[id];
            if (record.DepthOwner == depthId && record.Description.Data == former)
            {
                ReleaseImage(id);
                break;
            }
        }
    }

    // Whether an overlapping cached image counts as used this frame, so it is not safe to park or delete. A recurring alias
    // counts too, one used in each of the two frames before this one: two aliases of the same memory that a title uses every
    // frame both stay registered instead of swapping at each one's first use. An image the frame before used but the one
    // before it did not is parked as before, so the one-off images a title places in the same memory frame after frame do
    // not pile up (each registered image watches its pages, and a page holds at most 127 watches). The serial overlap and
    // the render workers' read-only overlap must agree.
    private bool UsedThisFrameForOverlap(CachedImage cached)
    {
        if (!cached.Registered)
        {
            return false;
        }

        // The images of the bindless heap are touched in turns while their view is read.
        var lastUse = _recencyQueue.GetLastUseTick(cached.RecencyEntryIndex);
        return lastUse + (cached.HeapChanged is null ? 0 : HeapTouchTurns) >= _collectionTick ||
               (lastUse + 1 == _collectionTick && cached.PreviousUseTick != ulong.MaxValue && cached.PreviousUseTick + 2 == _collectionTick);
    }

    // How many frames it takes to touch each image of a heap view once. Collection and the budget leave the images of the heap alone.
    internal const ulong HeapTouchTurns = 8;

    // A title can place a color target and a depth target in the same memory and draw to both every frame. While the other
    // target is in use, each keeps its own image, as two color aliases do (UsedThisFrameForOverlap). Replacing one with the
    // other at each switch would refresh and copy the whole surface twice a frame, and the color target would show the
    // copied depth bits as color. A color format that holds depth values (R32, R16) still moves between the two images, so
    // each starts with the other's values. The serial overlap and the render workers' read-only overlap must agree. The serial
    // lookup links the two images (CachedImage.KeptAlias), and a read that is neither target goes through the one the GPU wrote
    // last, as the memory would read (NewerKeptAlias).
    private bool KeepsTargetAliasApart(in ImageDescription requested, ImageRole role, CachedImage cached)
    {
        ref readonly var cachedInfo = ref cached.Description;
        if (role is not (ImageRole.ColorTarget or ImageRole.DepthTarget) || requested.IsDepth == cachedInfo.IsDepth)
        {
            return false;
        }

        var colorFormat = requested.IsDepth ? cachedInfo.PixelFormat : requested.PixelFormat;
        var cachedTarget = cachedInfo.IsDepth ? cached.Uses.DepthTarget : cached.Uses.RenderTarget;
        return cachedTarget && !ViewFormatRules.IsDepthCompatible(colorFormat) && UsedThisFrameForOverlap(cached);
    }

    // A read converts an image of the other kind, colour bits to depth or back. Of the images laid out as the read is, only the one the GPU
    // wrote last holds its texels: the others over the start are left out. An image of another size or tiling does not count, as it can
    // neither serve the read nor tell which image does.
    private ImageQueryResults LeaveOutOverwrittenKind(in ImageDescription requested, in ImageQueryResults candidates)
    {
        var newest = ResourceSlotIdentifier.Invalid;
        var depth = requested.IsDepth;
        foreach (var candidate in candidates)
        {
            var cached = _slots[candidate];
            depth |= cached.Description.IsDepth && cached.Description.Data.Address == requested.Data.Address;
            if (!cached.DepthOwner.IsValid && HoldsSurface(cached.Description, requested) &&
                (!newest.IsValid || cached.GpuWriteSequence > _slots[newest].GpuWriteSequence)) newest = candidate;
        }

        if (!depth || !newest.IsValid) return candidates;
        var remaining = default(ImageQueryResults);
        foreach (var candidate in candidates)
        {
            if (candidate == newest || _slots[candidate].Description.Data.Address != requested.Data.Address) remaining.Add(candidate);
        }

        return remaining;
    }

    private static bool HoldsSurface(in ImageDescription held, in ImageDescription surface) =>
        held.Data.Address == surface.Data.Address && held.Data.Size >= surface.Data.Size && held.Pitch == surface.Pitch &&
        held.Extent.Height == surface.Extent.Height && held.BytesPerBlock == surface.BytesPerBlock && held.Samples == surface.Samples &&
        held.Type == surface.Type && held.SameTiling(surface) && held.Resources.Covers(surface.Resources);

    private ResourceSlotIdentifier FindDepthImage(in ImageDescription surface)
    {
        foreach (var identifier in FindImagesInRange(surface.Data.Address, 1, pageOverlap: false))
        {
            ref readonly var held = ref _slots[identifier].Description;
            if (held.IsDepth && HoldsSurface(held, surface)) return identifier;
        }

        return ResourceSlotIdentifier.Invalid;
    }

    // The target the serial lookup kept apart from the requested one, linked to the image the lookup ends with.
    private CachedImage? _keptApartTarget;

    // The kept-apart target of the other kind that the GPU wrote after this image, for a read that is neither target.
    private static CachedImage? NewerKeptAlias(ImageRole role, CachedImage image) =>
        role is not (ImageRole.ColorTarget or ImageRole.DepthTarget) &&
        image.KeptAlias is { Registered: true, IsGpuModified: true } alias && alias.GpuWriteSequence > image.GpuWriteSequence
            ? alias
            : null;

    private OverlapResolution ResolveOverlap(in ImageDescription requested, ImageRole role, ResourceSlotIdentifier cachedImageIdentifier, ResourceSlotIdentifier mergedImageIdentifier, bool exactFormat)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageOverlap);
        var cached = _slots.TryGet(cachedImageIdentifier);
        if (cached == null)
        {
            return new OverlapResolution(mergedImageIdentifier);
        }

        ref var cachedInfo = ref cached.Description;
        var currentTick = _scheduler.CurrentTick;
        // A title submits dozens of command buffers per frame, so an image it writes early in a frame and reads late
        // in it is past the removal window in between. As in collection, an image used this frame is not stale.
        var usedThisFrame = UsedThisFrameForOverlap(cached);
        var safeToDelete = !usedThisFrame && currentTick - Math.Min(currentTick, cached.LastAccessTick) > TicksBeforeRemoval;
        if (requested.FirstLevel != 0 || cachedInfo.FirstLevel != 0)
        {
            // An image of a streamed chain's resident levels is a copy of guest memory that a lookup recreates cheaply.
            // A texture over the same streamed area as another texture is a second read-only copy of the same guest
            // bytes, so both stay coherent side by side; replacing one at each lookup of the other recreated and
            // reuploaded streamed textures thousands of times a frame. A target or storage image over the levels it
            // holds writes the range, so the copy goes. The levels a streamed chain does not hold lie in memory its
            // neighbours own, so a resource over only those leaves it in place (ReplacesResidentLevels compares the
            // held ranges).
            if (role != ImageRole.Texture && ReplacesResidentLevels(requested, cached))
            {
                cached.Binding.NeedsRebind |= cached.Binding.IsBound || cached.Binding.IsTarget;
                ReleaseImage(cachedImageIdentifier);
            }

            TraceOverlapNoCopy(requested, role, cached, "streamed chain: resident levels are recreated from guest memory");
            return new OverlapResolution(mergedImageIdentifier);
        }
        var requestedBlock = requested.BytesPerBlock * requested.Samples;
        var cachedBlock = cachedInfo.BytesPerBlock * cachedInfo.Samples;
        var requestedBlockExtent = requested.BlockExtent;
        var cachedBlockExtent = cachedInfo.BlockExtent;

        if (requested.Data.Address == cachedInfo.Data.Address &&
            requestedBlockExtent.Width == cachedBlockExtent.Width && requestedBlockExtent.Height == cachedBlockExtent.Height &&
            requestedBlock == cachedBlock)
        {
            var depthImageIdentifier = ResolveDepthOverlap(requested, role, cachedImageIdentifier, exactFormat);
            if (depthImageIdentifier.IsValid)
            {
                return new OverlapResolution(depthImageIdentifier);
            }

            // An image of the other block class holds the requested image's blocks (or texels) only in the same tiling with
            // every level both hold in the same place, as a compressor's view of a texture's blocks is. Otherwise the memory
            // now holds another resource: a texture's level 0 lies after its smaller levels, where a one-level image has its
            // own bytes. The image is neither viewed in the other format nor copied across, as a layout mismatch is not.
            // A view of one level and layer that starts where the image does is a view of that subresource (the first layer of a
            // one-level array), as a view of any later one is.
            if (requested.IsBlock != cachedInfo.IsBlock &&
                (!requested.SameTiling(cachedInfo) ||
                 !SameMipLayout(requested, cachedInfo, (int)Math.Min(requested.Resources.Levels, cachedInfo.Resources.Levels))))
            {
                if (requested.FindMatchingMipLevel(cachedInfo) is var viewMip and >= 0)
                {
                    return new OverlapResolution(cachedImageIdentifier, viewMip, requested.FindMatchingArraySlice(cachedInfo, viewMip));
                }

                if (safeToDelete)
                {
                    ParkOrReleaseImage(cachedImageIdentifier);
                }

                TraceOverlapNoCopy(requested, role, cached, !requested.SameTiling(cachedInfo) ? "block class differs and different tile mode" : "block class differs and mip layout differs");
                return new OverlapResolution(mergedImageIdentifier);
            }

            if (requested.IsBlock && !cachedInfo.IsBlock)
            {
                return new OverlapResolution(GrowImage(requested, cachedImageIdentifier));
            }

            if (requested.Data.Size == cachedInfo.Data.Size && (requested.IsVolume || cachedInfo.IsVolume))
            {
                return new OverlapResolution(GrowImage(requested, cachedImageIdentifier));
            }

            if (!requested.SameTiling(cachedInfo) || HoldsAnotherTexture(requested, role, cached) ||
                (requested.Resources == cachedInfo.Resources && !SameMipLayout(requested, cachedInfo)))
            {
                if (safeToDelete)
                {
                    ParkOrReleaseImage(cachedImageIdentifier);
                }

                TraceOverlapNoCopy(requested, role, cached, !requested.SameTiling(cachedInfo) ? "different tile mode" : "another mip layout or width");
                return new OverlapResolution(mergedImageIdentifier);
            }

            if (requested.Data.Size == cachedInfo.Data.Size && requested.Resources == cachedInfo.Resources && requested.Type == cachedInfo.Type &&
                requested.Extent.Width > cachedInfo.Extent.Width && requested.Extent.Height >= cachedInfo.Extent.Height &&
                requested.Extent.Depth >= cachedInfo.Extent.Depth && ViewFormatRules.AreCompatible(cachedInfo.PixelFormat, requested.PixelFormat))
            {
                return new OverlapResolution(GrowImage(requested, cachedImageIdentifier));
            }

            // Dynamic resolution: the same surface at another size. Both sizes stay alive,
            // and the lookup syncs the requested one from the most recently written sibling,
            // so a size switch neither drops the other image nor reuses it with the wrong
            // extent (which would paint the target at a mismatched resolution). An equal
            // allocation re-described with another extent is the growth case above, not a
            // resolution switch, and so is a deeper volume, whose slices share the layout.
            if (!requested.IsVolume && requested.Data.Size != cachedInfo.Data.Size && requested.PixelFormat == cachedInfo.PixelFormat &&
                requested.Type == cachedInfo.Type && requested.Samples == cachedInfo.Samples &&
                requested.TileMode == cachedInfo.TileMode && requested.Resources == cachedInfo.Resources &&
                !SameExtent(requested.Extent, cachedInfo.Extent))
            {
                return new OverlapResolution(ResourceSlotIdentifier.Invalid);
            }

            // The memory holds another resource.
            if (requested.Type == cachedInfo.Type && LieApart(requested.Resources, cachedInfo.Resources))
            {
                if (safeToDelete)
                {
                    ParkOrReleaseImage(cachedImageIdentifier);
                }

                TraceOverlapNoCopy(requested, role, cached, "more levels versus more layers");
                return new OverlapResolution(mergedImageIdentifier);
            }

            // The GPU wrote the first layers of an array through a view of another format of the same texels (the faces of a cube
            // through a raw integer view). The whole array keeps them, as an array of the same format does below.
            if (!exactFormat && !mergedImageIdentifier.IsValid && cached.IsGpuModified && !cachedInfo.IsBlock &&
                requested.PixelFormat != cachedInfo.PixelFormat && ViewFormatRules.AreCompatible(cachedInfo.PixelFormat, requested.PixelFormat) &&
                requested.Type == cachedInfo.Type && SameExtent(requested.Extent, cachedInfo.Extent) &&
                requested.Resources.Levels == cachedInfo.Resources.Levels && requested.Resources.Layers > cachedInfo.Resources.Layers)
            {
                return new OverlapResolution(GrowImage(requested, cachedImageIdentifier));
            }

            if (requested.PixelFormat != cachedInfo.PixelFormat || requested.Data.Size <= cachedInfo.Data.Size)
            {
                var resultImageIdentifier = mergedImageIdentifier.IsValid ? mergedImageIdentifier : cachedImageIdentifier;
                var result = _slots.TryGet(resultImageIdentifier);
                var compatible = result != null && ViewFormatRules.AreCompatible(result.Description.PixelFormat, requested.PixelFormat);
                if (!compatible) TraceOverlapNoCopy(requested, role, cached, "format incompatible");
                else if (!ReferenceEquals(result, cached)) TraceOverlapNoCopy(requested, role, cached, "merged image already chosen; cached image not copied");
                return new OverlapResolution(compatible ? resultImageIdentifier : ResourceSlotIdentifier.Invalid);
            }

            if (requested.Type == cachedInfo.Type && requested.Resources > cachedInfo.Resources)
            {
                return new OverlapResolution(GrowImage(requested, cachedImageIdentifier));
            }

            if (requested.Type != cachedInfo.Type)
            {
                if (safeToDelete)
                {
                    ReleaseImage(cachedImageIdentifier);
                }

                TraceOverlapNoCopy(requested, role, cached, "another number of dimensions");
                return new OverlapResolution(mergedImageIdentifier);
            }

            // A volume that gained slices keeps the layout of the slices it had: the deeper image starts with the contents of the shallower one.
            if (requested.IsVolume && requested.Type == cachedInfo.Type && requested.Resources == cachedInfo.Resources &&
                requested.Extent.Width >= cachedInfo.Extent.Width && requested.Extent.Height >= cachedInfo.Extent.Height &&
                requested.Extent.Depth > cachedInfo.Extent.Depth && ViewFormatRules.AreCompatible(cachedInfo.PixelFormat, requested.PixelFormat))
            {
                return new OverlapResolution(GrowImage(requested, cachedImageIdentifier));
            }

            throw SubmissionScheduler.Fatal(
                $"An equal-address image overlap cannot be resolved: address=0x{requested.Data.Address:X16} requested={requested.Resources.Levels}x{requested.Resources.Layers} " +
                $"cached={cachedInfo.Resources.Levels}x{cachedInfo.Resources.Layers} requestedSize=0x{requested.Data.Size:X16} cachedSize=0x{cachedInfo.Data.Size:X16} " +
                $"type={(uint)requested.Type}/{(uint)cachedInfo.Type} tile={(uint)requested.TileMode}/{(uint)cachedInfo.TileMode}.");
        }

        var requestedMip = requested.FindMatchingMipLevel(cachedInfo);
        if (requestedMip >= 0)
        {
            var layer = requested.FindMatchingArraySlice(cachedInfo, requestedMip);
            return new OverlapResolution(cachedImageIdentifier, requestedMip, layer);
        }

        var containedMip = cachedInfo.FindMatchingMipLevel(requested);
        if (containedMip >= 0)
        {
            var containedLayer = cachedInfo.FindMatchingArraySlice(requested, containedMip);
            if (!mergedImageIdentifier.IsValid)
            {
                return new OverlapResolution(GrowImage(requested, cachedImageIdentifier));
            }

            cached.Binding.NeedsRebind |= cached.Binding.IsBound || cached.Binding.IsTarget;
            _slots[mergedImageIdentifier].Binding.IsTarget |= cached.Binding.IsTarget;
            CopyIntoMip(mergedImageIdentifier, cachedImageIdentifier, (uint)containedMip, (uint)containedLayer);
            ReleaseImage(cachedImageIdentifier);
            return new OverlapResolution(mergedImageIdentifier);
        }

        if (requested.Data.Address >= cachedInfo.Data.Address && safeToDelete)
        {
            ParkOrReleaseImage(cachedImageIdentifier);
        }

        if (GuestUploadTraceEnabled)
        {
            var why = requested.Data.Address != cachedInfo.Data.Address
                ? "address differs and no mip level matches (size mismatch)"
                : requestedBlockExtent.Width != cachedBlockExtent.Width || requestedBlockExtent.Height != cachedBlockExtent.Height
                    ? "block extent mismatch"
                    : "bytes per block mismatch";
            TraceOverlapNoCopy(requested, role, cached, why + (cached.IsGpuModified ? "" : "; cached not gpu modified"));
        }

        return new OverlapResolution(mergedImageIdentifier);
    }

    // Releases the images that a GPU write to their dimension twin left stale; true when one was released.
    private bool ReleaseStaleDimensionTwins(in ImageQueryResults candidates)
    {
        var released = false;
        foreach (var candidate in candidates)
        {
            if (_slots.TryGet(candidate) is { Registered: true, DimensionTwinStale: true })
            {
                ReleaseImage(candidate);
                released = true;
            }
        }

        return released;
    }

    // The image's registered twin when it gives the requested view.
    private ResourceSlotIdentifier FindDimensionTwin(in ImageQueryResults candidates, CachedImage image, in ImageViewDescription view)
    {
        if (image.DimensionTwin is not { Registered: true, DimensionTwinStale: false } twin || !twin.SupportsViewType(view))
        {
            return ResourceSlotIdentifier.Invalid;
        }

        foreach (var candidate in candidates)
        {
            if (ReferenceEquals(_slots.TryGet(candidate), twin))
            {
                return candidate;
            }
        }

        return ResourceSlotIdentifier.Invalid;
    }

    // An image of the other dimensional type beside the partner, filled from guest memory like any new image, or with the
    // partner's contents when the GPU wrote the partner (guest memory does not hold them).
    private ResourceSlotIdentifier InsertDimensionTwin(in ImageDescription description, ResourceSlotIdentifier partnerIdentifier)
    {
        var partner = _slots[partnerIdentifier];
        if (partner.DimensionTwin is { } previous)
        {
            previous.DimensionTwin = null;
        }

        var twinIdentifier = InsertImage(description);
        var twin = _slots[twinIdentifier];
        twin.Uses = partner.Uses;
        if (partner.IsGpuModified || partner.IsBufferModified)
        {
            // As GrowImage fills its replacement; the twins are linked after the copy, which dates the twin's contents.
            PopulateFromGuest(twinIdentifier, ImageRequest.Refresh(description, UploadRole(twin)), "dimension-twin");
            CopyWholeImage(twinIdentifier, partnerIdentifier);
        }
        else if (_bufferCache.HasGpuDirtyBytes(twin.Description.Data.Address, twin.Description.Data.Size))
        {
            twin.MarkBufferModified();
        }
        else
        {
            PopulateFromGuest(twinIdentifier, ImageRequest.Refresh(description, UploadRole(twin)), "dimension-twin");
        }

        twin.DimensionTwin = partner;
        partner.DimensionTwin = twin;
        return twinIdentifier;
    }

    // Replaces the source with a larger image that starts with the source contents.
    private ResourceSlotIdentifier GrowImage(in ImageDescription description, ResourceSlotIdentifier sourceImageIdentifier)
    {
        RefreshCopySource(sourceImageIdentifier);
        var expandedImageIdentifier = InsertImage(description);
        var expanded = _slots[expandedImageIdentifier];
        var source = _slots[sourceImageIdentifier];
        expanded.Uses = source.Uses;
        var firstLayer = !source.IsBufferModified && !source.IsCpuDirty && source.Backing.Exists &&
            CanUploadArrayGrowthSuffix(source.Description, description)
            ? source.Description.Resources.Layers : 0;
        try
        {
            PopulateFromGuest(expandedImageIdentifier, ImageRequest.Refresh(description, UploadRole(expanded)),
                firstLayer == 0 ? "expand" : "expand-partial", firstLayer);
            var mip = source.Description.FindMatchingMipLevel(description);
            var layer = source.Description.FindMatchingArraySlice(description, mip);
            if (layer >= 0)
            {
                CopyIntoMip(expandedImageIdentifier, sourceImageIdentifier, (uint)mip, (uint)layer);
            }
            else
            {
                CopyWholeImage(expandedImageIdentifier, sourceImageIdentifier);
            }
        }
        catch
        {
            ReleaseImage(expandedImageIdentifier);
            throw;
        }

        if (source.Binding.IsBound || source.Binding.IsTarget)
        {
            source.Binding.NeedsRebind = true;
            BumpStateEpoch();
        }

        ReleaseImage(sourceImageIdentifier);
        return expandedImageIdentifier;
    }

    internal static bool CanUploadArrayGrowthSuffix(in ImageDescription source, in ImageDescription destination) =>
        source.Type == GuestImageType.Color2D && destination.Type == GuestImageType.Color2D &&
        !source.IsDepth && !destination.IsDepth && !source.IsBlock && !destination.IsBlock &&
        !source.HasMetadata && !destination.HasMetadata && !source.HasStencil && !destination.HasStencil &&
        !source.Bgra16 && !destination.Bgra16 &&
        source.Metadata.Compression == DisplayCompression.Uncompressed && destination.Metadata.Compression == DisplayCompression.Uncompressed &&
        source.Samples == 1 && destination.Samples == 1 && source.Resources.Levels == 1 && destination.Resources.Levels == 1 &&
        source.Resources.Layers > 0 && source.Resources.Layers < destination.Resources.Layers &&
        source.Data.Address == destination.Data.Address && source.GuestFormat == destination.GuestFormat &&
        source.Pitch == destination.Pitch && SameExtent(source.Extent, destination.Extent) &&
        source.FindMatchingArraySlice(destination, 0) == 0;

    // A shader reaches the blocks of a compressed image through an uncompressed view the image
    // cannot give: storage usage the driver refused, or more than one level or layer (Vulkan views
    // blocks in an uncompressed format one level and one layer at a time). The blocks move to an
    // uncompressed image of the same memory; the next compressed request copies them back (the
    // IsBlock branch of ResolveOverlap).
    private ResourceSlotIdentifier ReplaceCompressedForStorage(in ImageDescription requested, ResourceSlotIdentifier cachedImageIdentifier)
    {
        var replacementImageIdentifier = InsertImage(requested);
        var replacement = _slots[replacementImageIdentifier];
        var cached = _slots[cachedImageIdentifier];
        replacement.Uses = cached.Uses;
        if (cached.Binding.IsBound || cached.Binding.IsTarget)
        {
            cached.Binding.NeedsRebind = true;
            BumpStateEpoch();
        }

        CopyWholeImage(replacementImageIdentifier, cachedImageIdentifier);
        ReleaseImage(cachedImageIdentifier);
        return replacementImageIdentifier;
    }

    private static bool CanHoldStencilPlane(CachedImage image) =>
        image.Description.PixelFormat is Format.Undefined or Format.R8Uint or Format.R8Unorm;

    private static bool CopiesStencilPlane(CachedImage depth, CachedImage plane) =>
        plane.Backing.Exists && plane.Backing.Format is Format.R8Uint or Format.R8Unorm &&
        plane.Backing.ImageType == ImageType.Type2D && depth.Backing.Samples == 1 && plane.Backing.Samples == 1 &&
        depth.Backing.MipLevels == 1 && plane.Backing.MipLevels == 1 && plane.Backing.Layers == depth.Backing.Layers &&
        plane.Backing.Extent.Width <= depth.Backing.Extent.Width && plane.Backing.Extent.Height <= depth.Backing.Extent.Height;

    private void ReturnStencilPlaneToColor(ResourceSlotIdentifier planeId)
    {
        using var held = _lock.Hold();
        var plane = _slots[planeId];
        if (!plane.DepthOwner.IsValid)
        {
            return;
        }

        var depth = _slots.TryGet(plane.DepthOwner);
        plane.AssociateDepth(ResourceSlotIdentifier.Invalid);
        InvalidateLookups(plane.Description.Data.Address, plane.Description.Data.End);
        if (depth is null || plane.IsDefinitelyCpuDirty || plane.IsBufferModified || !CopiesStencilPlane(depth, plane))
        {
            // As a released proxy (ReleaseStencilProxy): its own bytes predate the aspect's writes, so they reload from
            // guest memory instead of publishing as GPU-written.
            plane.ClearGpuModified();
            plane.MarkBufferModified();
            return;
        }

        depth.CopyStencilStorage(plane, _bufferCache.GetTransferRing(GpuBufferUsage.DeviceLocal, plane.Description.Data.Size), writeBack: false);
        WatchImage(planeId);
        if (plane.IsGpuModified)
        {
            TakeGpuOwnership(plane);
        }
    }

    private ResourceSlotIdentifier AssociateStencilRange(ResourceSlotIdentifier depthImageIdentifier, GuestSpan stencil, bool restoreNativeStencil = false)
    {
        if (!ImageDescription.IsValidRange(stencil))
        {
            throw SubmissionScheduler.Fatal($"The stencil association range is invalid: address=0x{stencil.Address:X16} size=0x{stencil.Size:X16}.");
        }

        var depth = _slots[depthImageIdentifier];
        if (!depth.Description.IsDepth || !depth.Description.HasStencil)
        {
            throw SubmissionScheduler.Fatal($"A stencil association needs a depth/stencil image: address=0x{depth.Description.Data.Address:X16} format={(int)depth.Description.PixelFormat}.");
        }

        var association = FindStencilAssociation(depthImageIdentifier, depth, stencil);
        if (!association.IsValid)
        {
            var description = ImageDescription.Create();
            description.Data = stencil;
            description.Extent = depth.Description.Extent;
            association = InsertImage(description);
        }

        var record = _slots[association];
        TouchImage(record);
        // A current ordinary image becomes an S8 proxy below. Preserve its native
        // bytes before changing the owner; clean flags alone cannot refresh S8.
        // Definite CPU/buffer updates instead use the normal stencil upload. A
        // maybe-dirty hash may resolve unchanged, so it still needs preservation.
        if (restoreNativeStencil && !record.DepthOwner.IsValid && record.Backing.Exists &&
            !record.IsDefinitelyCpuDirty && !record.IsBufferModified &&
            (!depth.Description.Metadata.StencilCompressed || record.HoldsSplitStencil) && depth.Backing.Samples == 1 &&
            record.Backing.Format is Format.R8Uint or Format.R8Unorm &&
            record.Backing.ImageType == ImageType.Type2D && record.Backing.Samples == 1 &&
            record.Backing.MipLevels == 1 && depth.Backing.MipLevels == 1 &&
            record.Backing.Layers == depth.Backing.Layers && (SameExtent(record.Backing.Extent, depth.Backing.Extent) ||
                record.HoldsSplitStencil && record.Backing.Extent.Width == depth.Backing.Extent.Width && record.Backing.Extent.Height <= depth.Backing.Extent.Height))
        {
            depth.CopyStencilStorage(record, _bufferCache.GetTransferRing(GpuBufferUsage.DeviceLocal, record.Description.Data.Size), writeBack: true);
        }

        // Release the former image watch on conversion. Keep an active stencil watch on reuse.
        if (!record.DepthOwner.IsValid)
        {
            UnwatchImage(association);
        }
        if (record.DepthOwner.IsValid && record.DepthOwner != depthImageIdentifier)
        {
            // Another depth's aspect holds the plane: its bytes go to guest memory, and this depth loads them from there.
            ReleaseStencilProxy(association, StencilProxyFate.Keep);
        }

        record.HoldsSplitStencil = false;
        if (record.DepthOwner != depthImageIdentifier)
        {
            // Reads of the plane go to the depth from now on, also those that found another image over the same memory before.
            InvalidateLookups(stencil.Address, stencil.End);
        }

        AssociateStencilProxy(association, record, depthImageIdentifier);
        BumpStateEpoch();
        return association;
    }
}
