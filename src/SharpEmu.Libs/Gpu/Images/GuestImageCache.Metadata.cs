// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.VideoOut;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

// Surface metadata (HTile, DCC, CMask, FMask) keyed by its guest address.
public sealed partial class GuestImageCache
{
    private static long _dccSyncs;
    private static long _dccSlicesUndecodable;
    private static long _dccSlicesMixed;
    private static long _dccSlicesCleared;

    public static string TakeDccReport() => FormattableString.Invariant(
        $"[PERF][DCC_SYNC] gpu_syncs={Interlocked.Exchange(ref _dccSyncs, 0)} cleared={Interlocked.Exchange(ref _dccSlicesCleared, 0)} mixed={Interlocked.Exchange(ref _dccSlicesMixed, 0)} undecodable={Interlocked.Exchange(ref _dccSlicesUndecodable, 0)} key_writes={TakeMetadataByteWrites()} key_write_joins={Interlocked.Exchange(ref _metadataByteWriteMatches, 0)} late_skipped={Interlocked.Exchange(ref _dccLateClearsSkipped, 0)}");

    // DCC keys of a sampled one-level image come in whole 4 KiB blocks per slice.
    private static bool HasDccSliceLayout(GuestSpan range, uint layers)
    {
        const ulong metadataBlockSize = 0x1000;
        return ImageDescription.IsValidRange(range) && range.Address % metadataBlockSize == 0 && layers != 0 &&
               range.Size % layers == 0 && (range.Size / layers) % metadataBlockSize == 0;
    }

    // Whether the cache can make an image of a T# without failing: its texels and the compression metadata it enables are
    // mapped, and DCC keys a sample reads (MaterializeDccClear) have their slice layout. The GPU reads a T# only when a
    // shader samples it, so words that fail this are no texture to anything that has not seen a shader read them.
    public bool CanMakeImageOf(in ImageRequest request)
    {
        var description = request.Description;
        if (!HoldsMappedTexels(description))
        {
            return false;
        }

        var metadata = description.Metadata;
        if (metadata.Kind == MetadataKind.None || metadata.Range.Size == 0)
        {
            return true;
        }

        return IsBackedImageRange(metadata.Range) &&
               (metadata.Kind != MetadataKind.Dcc || metadata.NativeColorClear || description.Resources.Levels != 1 ||
                HasDccSliceLayout(metadata.Range, description.TransferLayers));
    }

    // Whether the texels an image of this description reads are mapped. The upload reads the whole range of an image from
    // level 0 (GuestReadSize); a streamed texture (FirstLevel above 0) reads the mapped prefix its resident levels lie in.
    // A descriptor the guest left in a table names memory it may have unmapped since, whole or in part (Rayman Legends
    // Retold unmaps a texture's 64 KiB pages one by one and keeps its T# in the bindless heap). A chain whose largest
    // levels the guest unmapped whole (UnmappedLevels.cs) uploads the levels it holds.
    public bool HoldsMappedTexels(in ImageDescription description) =>
        IsBackedImageRange(description.Data) &&
        (description.FirstLevel != 0 || _backing.IsBackedRange(description.Data.Address, description.Data.Size) ||
         HoldsStreamedOutLevels(description));

    // Whether the image still needs guest bytes that are not mapped: the guest has unloaded the texture its T# names.
    public bool AwaitsUnmappedTexels(CachedImage image) => (image.IsCpuDirty || image.IsBufferModified) && LacksTexels(image.Description);

    // Whether reading the texels would fail: they are not all mapped. A partly resident range may have gaps.
    private bool LacksTexels(in ImageDescription description) =>
        !ImageDescription.IsEmptyRange(description.Data) && !HoldsMappedTexels(description) &&
        !Kernel.KernelMemoryCompatExports.IsPrtBacking(_backing, description.Data.Address, description.Data.Size);

    // Gives the image the DCC of the request. False when no key can hold a clear for the request to consume.
    private bool DescribeDcc(ResourceSlotIdentifier imageIdentifier, in ImageRequest request)
    {
        ref readonly var description = ref request.Description;
        var address = description.Metadata.Range.Address;
        using var held = _lock.Hold();
        var image = _slots.TryGet(imageIdentifier);
        if (image == null)
        {
            return false;
        }

        var previous = image.Description.Metadata;
        var described = previous.SameAs(description.Metadata);
        image.Description.Metadata = description.Metadata;
        // The request decides: a one-level view of an image that a texture grew into a mip chain still takes its fast clear on that level.
        if (description.Metadata.Range.Size == 0 || description.Resources.Levels != 1)
        {
            return false;
        }

        var removed = _surfaceMetadata.Remove(address, out var registration);
        if (!described || removed || !RedescribedDccKeepsJoins)
        {
            NoteMetadataChange(address, redescribed: RedescribesDcc(in previous, address, registration));
        }

        if (removed) RefreshHtileRanges(address);
        return true;
    }

    private unsafe void MaterializeDccClear(
        ResourceSlotIdentifier imageIdentifier,
        in ImageRequest request,
        uint metadataBaseLayer)
    {
        // Native clears use the view-aware DCC and CMASK path after texture owner validation.
        if (request.Description.Metadata.Kind != MetadataKind.Dcc || request.Description.Metadata.NativeColorClear)
        {
            return;
        }

        var description = request.Description;
        var range = description.Metadata.Range;
        if (!DescribeDcc(imageIdentifier, in request))
        {
            return;
        }

        var layers = description.TransferLayers;
        if (!HasDccSliceLayout(range, layers))
        {
            throw SubmissionScheduler.Fatal(
                $"DCC slices must contain aligned 4 KiB blocks: address=0x{range.Address:X16} size=0x{range.Size:X} layers={layers}.");
        }

        var view = request.View;
        var volume = description.IsVolume && view.Type == ImageViewType.Type3D;
        var first = volume ? 0u : metadataBaseLayer;
        var imageFirst = volume ? 0u : view.BaseLayer;
        var count = volume ? description.Extent.Depth : view.LayerCount;
        if (first >= layers || count == 0 || count > layers - first)
        {
            throw SubmissionScheduler.Fatal(
                $"The DCC view exceeds its metadata slices: first={first} count={count} layers={layers}.");
        }

        var sliceSize = range.Size / layers;
        var synchronizedAddress = range.Address + sliceSize * first;
        var synchronizedSize = sliceSize * count;

        // Each slice's GPU writes before this lookup (CachedImage.LayerWriteSequence). The clears and key fills below write
        // the surface too, so a later slice of the same host fill compares with these, not with the clear of the slice
        // before it; a clear at an earlier lookup of another slice dated that slice alone.
        Span<long> writtenBefore = count <= 16 ? stackalloc long[16] : new long[count];
        using (var held = _lock.Hold())
        {
            var image = _slots.TryGet(imageIdentifier);
            if (image == null)
            {
                return;
            }

            for (uint slice = 0; slice < count; slice++)
            {
                writtenBefore[(int)slice] = image.LayerWriteSequence(imageFirst + slice);
            }
        }

        if (_bufferCache.HasGpuDirtyBytes(synchronizedAddress, synchronizedSize))
        {
            _bufferCache.ReadMemory(synchronizedAddress, synchronizedSize, isWrite: false);
        }

        const int metadataScanChunkSize = 64 * 1024;
        var bytes = System.Buffers.ArrayPool<byte>.Shared.Rent(
            checked((int)Math.Min(sliceSize, (ulong)metadataScanChunkSize)));
        try
        {
            Span<byte> firstByte = stackalloc byte[1];
            for (uint slice = 0; slice < count; slice++)
            {
                var address = range.Address + sliceSize * (first + slice);
                if (!_backing.TryReadBacking(address, firstByte))
                {
                    throw SubmissionScheduler.Fatal(
                        $"Could not read DCC metadata key: address=0x{address:X16}.");
                }

                var code = firstByte[0];
                if (!PackedClearValue.TryDecodeDccColor(
                        request.ColorMetadataFormat,
                        code * 0x01010101u,
                        description.Metadata,
                        allowClearToRegister: request.Role == ImageRole.ColorTarget,
                        out var clear))
                {
                    Interlocked.Increment(ref _dccSlicesUndecodable);
                    continue;
                }

                var uniform = true;
                for (ulong position = 0; position < sliceSize && uniform;)
                {
                    var length = checked((int)Math.Min(
                        sliceSize - position,
                        (ulong)Math.Min(bytes.Length, metadataScanChunkSize)));
                    var chunk = bytes.AsSpan(0, length);
                    if (!_backing.TryReadBacking(address + position, chunk))
                    {
                        throw SubmissionScheduler.Fatal(
                            $"Could not read DCC metadata backing: address=0x{address + position:X16} size=0x{length:X}.");
                    }

                    uniform = chunk.IndexOfAnyExcept(code) < 0;
                    position += (ulong)length;
                }

                if (!uniform)
                {
                    Interlocked.Increment(ref _dccSlicesMixed);
                    continue;
                }

                // A fast clear stands for the state of the surface when its keys were written. When the host wrote them (a
                // compute clear turned into a fill) and the GPU wrote the surface after that, this lookup comes late: the clear
                // was due before those writes, and making it now would erase them (a G-buffer written by a prepass after its
                // keys were filled lost that pass's output for the frame). The keys are consumed without the clear.
                bool late;
                using (var held = _lock.Hold())
                {
                    var keys = _dccKeyFills.Newest(address, sliceSize);
                    late = keys >= 0 && writtenBefore[(int)slice] > keys;
                    if (RedescribedDccKeepsJoins)
                    {
                        NoteMetadataChange(range.Address, clearOnly: true);
                    }

                    // The fill below consumes the keys and their record; a display surface keeps both for its next lookup.
                    if (request.Role != ImageRole.DisplaySurface)
                    {
                        _dccKeyFills.Forget(address, sliceSize);
                    }
                }

                if (late)
                {
                    Interlocked.Increment(ref _dccLateClearsSkipped);
                }
                else
                {
                    Interlocked.Increment(ref _dccSlicesCleared);
                }

                // The fill that consumes the code is a GPU write into the surface's allocation. When the image's range covers the metadata it marks the image stale,
                // so it comes first: the clear, which takes the ownership, has the last word.
                if (request.Role != ImageRole.DisplaySurface)
                {
                    _bufferCache.FillDccMetadata(address, sliceSize, uint.MaxValue);
                }

                if (late)
                {
                    continue;
                }

                using (var held = _lock.Hold())
                {
                    if (_slots.TryGet(imageIdentifier) == null)
                    {
                        return;
                    }

                    ClearDccImage(
                        imageIdentifier,
                        request,
                        new SubresourceRange(view.BaseLevel, view.LevelCount, imageFirst + slice, 1),
                        clear);
                }
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private unsafe void ClearDccImage(
        ResourceSlotIdentifier imageIdentifier,
        in ImageRequest request,
        in SubresourceRange range,
        in ClearColorValue clear)
    {
        var image = _slots[imageIdentifier];
        ref readonly var description = ref image.Description;
        if (range.BaseLevel >= description.Resources.Levels || range.LevelCount == 0 ||
            range.LevelCount > description.Resources.Levels - range.BaseLevel)
        {
            throw SubmissionScheduler.Fatal(
                $"The DCC clear mip range is invalid: base={range.BaseLevel} count={range.LevelCount} levels={description.Resources.Levels}.");
        }

        var layers = description.IsVolume
            ? Math.Max(description.Extent.Depth >> (int)range.BaseLevel, 1)
            : image.Backing.Layers;
        if (range.LayerCount == 0 || range.BaseLayer >= layers || range.LayerCount > layers - range.BaseLayer)
        {
            throw SubmissionScheduler.Fatal(
                $"The DCC clear layer range is invalid: base={range.BaseLayer} count={range.LayerCount} layers={layers}.");
        }

        var fullImage = range.BaseLevel == 0 && range.LevelCount == description.Resources.Levels &&
                        range.BaseLayer == 0 && range.LayerCount == layers;
        WatchImage(imageIdentifier);
        if (!fullImage && (image.IsBufferModified || image.IsCpuDirty))
        {
            PopulateFromGuest(imageIdentifier, RefreshRequest(image), "before-dcc-clear");
            if (image.Description.Samples == 1 && (image.IsBufferModified || image.IsCpuDirty))
            {
                throw SubmissionScheduler.Fatal(
                    $"The DCC clear left guest ownership in place: address=0x{description.Data.Address:X16} bufferModified={image.IsBufferModified} cpuDirty={image.IsCpuDirty}.");
            }
        }

        var scheduled = _scheduler.Current;
        if (scheduled.IsInvalid)
        {
            throw SubmissionScheduler.Fatal("A DCC clear needs a command buffer that is recording.");
        }

        scheduled.EndRendering();
        var command = new CommandBuffer(scheduled.Handle);
        var clearFormat = request.ColorMetadataFormat;
        var needsAttachmentClear = clearFormat != image.Backing.Format ||
                                   (description.IsVolume && !fullImage);
        if (needsAttachmentClear)
        {
            var viewDescription = new ImageViewDescription(
                clearFormat,
                range.LayerCount == 1 ? ImageViewType.Type2D : ImageViewType.Type2DArray,
                ImageAspectFlags.ColorBit,
                range.BaseLevel,
                range.LevelCount,
                range.BaseLayer,
                range.LayerCount,
                default,
                ImageUsageFlags.ColorAttachmentBit);
            for (uint level = range.BaseLevel; level < range.BaseLevel + range.LevelCount; level++)
            {
                var extent = new Extent2D(Math.Max(description.Extent.Width >> (int)level, 1),
                    Math.Max(description.Extent.Height >> (int)level, 1));
                ClearAttachment(image, viewDescription with { BaseLevel = level, LevelCount = 1 }, extent, clear, command);
            }
        }
        else
        {
            image.Transition(AccessFlags.TransferWriteBit, range, command);
            var nativeRange = new ImageSubresourceRange(
                ImageAspectFlags.ColorBit,
                range.BaseLevel,
                range.LevelCount,
                description.IsVolume ? 0u : range.BaseLayer,
                description.IsVolume ? 1u : range.LayerCount);
            var nativeClear = clear;
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _device.Vk.CmdClearColorImage(
                    command,
                    image.Backing.Handle,
                    ImageLayout.General,
                    &nativeClear,
                    1,
                    &nativeRange);
            }
        }

        TakeGpuOwnership(image, firstLayer: range.BaseLayer, layerCount: range.LayerCount);
    }

    private readonly MetadataWriteRanges _metadataWriteRanges = new();
    private ulong _maximumMetadataSize = 1;

    // Publish coverage under the image lock before a registration grows.
    private void IncludeMetadataWriteRange(ulong address, ulong size)
    {
        _maximumMetadataSize = Math.Max(_maximumMetadataSize, size);
        _metadataWriteRanges.Include(address, size);
    }

    // Keep the bound after removals and shrinking fills. All growth passes through IncludeMetadataWriteRange.
    private int FirstPossibleMetadataOverlap(ulong address)
    {
        if (address < _maximumMetadataSize) return 0;
        var earliestExcluded = address - _maximumMetadataSize;
        var low = 0;
        var high = _surfaceMetadata.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_surfaceMetadata.GetKeyAtIndex(middle) <= earliestExcluded) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    public bool MayOverlapMetadata(ulong address, ulong size)
    {
        return _metadataWriteRanges.Overlaps(address, size);
    }

    // A target that binds metadata of another kind where a registration lies ends the use of the surface that
    // registered it: the guest reused that memory. The new kind starts as at an address nothing registered.
    private SurfaceMetadata ReplaceSurfaceMetadata(ulong address, SurfaceMetadata previous, SurfaceMetadata replacement)
    {
        RecordMetadataEvent("replace-other-kind", address);
        if (previous.Kind == SurfaceMetadataKind.HTile)
        {
            _maskedHtileDepthClears.Remove(address);
            previous.MaskedDepthClear = false;
            EndSampledHtileClears(address, previous);
        }
        previous.ClearMask = 0;
        previous.FillSize = 0;
        previous.Invalidated = true;
        _surfaceMetadata[address] = replacement;
        NoteMetadataChange(address);
        RefreshHtileRanges(address);
        return replacement;
    }

    private void InvalidateMetadataForCpuWrite(ulong address, ulong size)
    {
        ForgetDccKeyFillsForCpuWrite(address, size);
        ForgetMaskedHtileDepthClears(address, size);
        if (_surfaceMetadata.Count == 0 || !MayOverlapMetadata(address, size)) return;
        var end = address + size;
        for (var index = FirstPossibleMetadataOverlap(address); index < _surfaceMetadata.Count; index++)
        {
            var metadataAddress = _surfaceMetadata.GetKeyAtIndex(index);
            if (metadataAddress >= end) break;
            var metadata = _surfaceMetadata.GetValueAtIndex(index);
            var metadataSize = Math.Max(metadata.Size, Math.Max(RegisteredHtileSize(metadata), metadata.FillSize));
            if (metadataAddress >= address || address - metadataAddress < metadataSize)
            {
                RecordMetadataEvent("invalidate-cpu-write", metadataAddress);
                EndSampledHtileClears(metadataAddress, metadata);
                metadata.ClearMask = 0;
                metadata.FillSize = 0;
                metadata.Invalidated = true;
                NoteMetadataChange(metadataAddress);
                RefreshHtileRanges(metadataAddress);
            }
        }
    }

    private void TraceMetadataBinding(in ImageRequest request)
    {
        if (!ImageClearTrace.Enabled) return;
        if (!request.Description.HasMetadata)
        {
            return;
        }

        var description = request.Description;
        var address = description.Metadata.Range.Address;
        _metadataHistory.Record(address, description.Metadata.Range.Size,
            CreateMetadataEvent(request.Role == ImageRole.DepthTarget ? "bind-depth" : "bind-color",
                address, description.Metadata.Range.Size, description.Data.Address,
                description.Metadata.Kind == MetadataKind.Htile ? "HTile" : "Dcc"));
        _surfaceMetadata.TryGetValue(address, out var previous);
        var conflict = previous is not null && !previous.Invalidated && previous.Kind != SurfaceMetadataKind.PendingDcc &&
            ((description.Metadata.Kind == MetadataKind.Dcc && previous.Kind != SurfaceMetadataKind.Dcc) ||
             (request.Role == ImageRole.DepthTarget && previous.Kind != SurfaceMetadataKind.HTile));
        if (!conflict && !Rendering.RenderTrace.Enabled)
        {
            return;
        }

        var previousKind = previous?.Kind.ToString() ?? "unregistered";
        var message = $"MetadataBinding role={request.Role} " +
            $"image=0x{description.Data.Address:X16} size=0x{description.Data.Size:X} " +
            $"metadata=0x{address:X16} metadataSize=0x{description.Metadata.Range.Size:X} " +
            $"kind={description.Metadata.Kind} previousKind={previousKind} " +
            $"clearMask=0x{previous?.ClearMask ?? 0:X8} fill=0x{previous?.FillValue ?? 0:X8}";
        if (!conflict)
        {
            Rendering.RenderTrace.Write(message);
            return;
        }

        Console.Error.WriteLine($"[GPU][ERROR] {message}");
        PrintMetadataHistory(address);
        _slots.ForEach((identifier, owner) =>
        {
            if (owner.Description.HasMetadata && owner.Description.Metadata.Range.Address == address)
            {
                Console.Error.WriteLine($"[GPU][ERROR] MetadataOwner image=0x{owner.Description.Data.Address:X16} " +
                    $"size=0x{owner.Description.Data.Size:X} kind={owner.Description.Metadata.Kind} " +
                    $"registered={owner.Registered} gpuModified={owner.IsGpuModified} " +
                    $"needsRebind={owner.Binding.NeedsRebind} depthTarget={owner.Uses.DepthTarget} " +
                    $"colorTarget={owner.Uses.RenderTarget}");
            }
        });
    }

    private const int MetadataEventSlots = 1024;
    // ClearOnly marks an event that changed only clear state: a slice's clear bit, a register clear or a tracked DCC fill.
    // Size 0 names one registration by its address; a nonzero size is a range of metadata bytes written in guest memory
    // (NoteMetadataBytesWritten) and matches every metadata range it overlaps.
    private readonly (long Generation, ulong Address, ulong Size, bool ClearOnly, bool Redescribed)[] _metadataEvents =
        new (long, ulong, ulong, bool, bool)[MetadataEventSlots];
    private static readonly bool RedescribedDccKeepsJoins = Environment.GetEnvironmentVariable("SHARPEMU_JOIN_REDESCRIBED_DCC") != "0";
    private long _metadataGeneration = 1;
    private static long _metadataByteWrites;
    private static long _metadataByteWriteMatches;

    internal static long TakeMetadataByteWrites() => Interlocked.Exchange(ref _metadataByteWrites, 0);

    public long MetadataGeneration => Volatile.Read(ref _metadataGeneration);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _metadataChangeSites = new();

    internal static string TakeMetadataChangeReport()
    {
        var parts = new List<string>();
        foreach (var site in _metadataChangeSites.Keys)
        {
            if (_metadataChangeSites.TryRemove(site, out var count) && count != 0)
            {
                parts.Add(FormattableString.Invariant($"{site}:{count}"));
            }
        }

        return parts.Count == 0 ? "none" : string.Join(",", parts);
    }

    private void NoteMetadataChange(ulong address, bool clearOnly = false, bool redescribed = false,
        [System.Runtime.CompilerServices.CallerMemberName] string caller = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (RenderPhaseProfile.Enabled)
        {
            _metadataChangeSites.AddOrUpdate(FormattableString.Invariant($"{caller}@{line}"), 1, static (_, count) => count + 1);
        }

        AppendMetadataEvent(address, 0, clearOnly, redescribed);
    }

    private void AppendMetadataEvent(ulong address, ulong size, bool clearOnly, bool redescribed = false)
    {
        var generation = _metadataGeneration + 1;
        _metadataEvents[generation & (MetadataEventSlots - 1)] = (generation, address, size, clearOnly, redescribed);
        Volatile.Write(ref _metadataGeneration, generation);
    }

    // A host fill published key bytes, or a bounded GPU copy was recorded into them. GPU-owned keys require readback
    // before inspection (CanInspectDccKeys). A clear such keys hold is materialized at the next
    // lookup of the surface, which reads them. A slice segment a worker recorded before this write found no keys, so its use
    // of any surface whose metadata the range overlaps no longer holds at the join: the segment is recorded again in
    // stream order, where the lookup clears the surface before the segment writes it. Without this event the segment was
    // kept, the surface was written over its pending clear, and the next lookup (often a later pass's texture read) cleared
    // the new contents.
    public void NoteMetadataBytesWritten(ulong address, ulong size)
    {
        if (size == 0)
        {
            return;
        }

        Interlocked.Increment(ref _metadataByteWrites);
        if (_lock.IsWriteHeldByCurrentThread)
        {
            ForgetMaskedHtileDepthClears(address, size);
            EndSampledHtileClears(address, size);
            NoteDccKeyFill(address, size);
            AppendMetadataEvent(address, size, clearOnly: false);
            return;
        }

        using var held = _lock.Hold();
        ForgetMaskedHtileDepthClears(address, size);
        EndSampledHtileClears(address, size);
        NoteDccKeyFill(address, size);
        AppendMetadataEvent(address, size, clearOnly: false);
    }

    internal void NoteMetadataCopy(ulong address, ulong size)
    {
        if (MayOverlapMetadata(address, size)) NoteMetadataBytesWritten(address, size);
    }

    // The clear keys host fills wrote, with the GPU write sequence current then (caller holds the lock). A surface the GPU
    // wrote after that point holds contents newer than the fast clear the keys stand for (MaterializeDccClear). A record
    // lasts until a lookup consumes its keys, a newer fill replaces it, or a CPU write or an unmap ends it, however many
    // other fills come between; keys from the CPU have none. A CPU write on a page a record touches takes the lock
    // (MarkCpuWrite) and ends the records there.
    private readonly DccKeyFillRanges _dccKeyFills = new();
    private static long _dccLateClearsSkipped;

    private void NoteDccKeyFill(ulong address, ulong size) =>
        _dccKeyFills.Note(address, size, CachedImage.CurrentGpuWriteSequence);

    // Whether a guest store there must reach MarkCpuWrite: it covers surface metadata or lies on a page of clear keys.
    internal bool HoldsClearKeys(ulong address, ulong size) => MayOverlapMetadata(address, size) || MayHoldDccKeyFills(address, size);

    // Read without the lock.
    private bool MayHoldDccKeyFills(ulong address, ulong size) => _dccKeyFills.MayTouchPages(address, size);

    // A CPU write over keys a host fill wrote makes them the CPU's, so their clear is current at the next lookup. The write
    // leaves its whole page writable without another notification, so the records end on that page; a record's bytes on
    // other pages stay.
    private void ForgetDccKeyFillsForCpuWrite(ulong address, ulong size)
    {
        if (_dccKeyFills.Count == 0) return;
        var (first, end) = WholePages(address, size);
        _dccKeyFills.Forget(first, end - first);
    }

    private static (ulong First, ulong End) WholePages(ulong address, ulong size) =>
        (address & ~(TrackerLayout.PageBytes - 1),
            (address + Math.Max(size, 1UL) + TrackerLayout.PageBytes - 1) & ~(TrackerLayout.PageBytes - 1));

    // A byte-write event is clear keys a host fill wrote. DCC and native CMask clears are read from those bytes at the next
    // lookup (keyWrites); HTile reads no key bytes, so its state changes only through events at its registration's address.
    private static bool ReadsKeyBytes(MetadataKind kind) => kind != MetadataKind.Htile;

    private static bool EventMatches(in (long Generation, ulong Address, ulong Size, bool ClearOnly, bool Redescribed) entry, ulong address, ulong size,
        bool keyWrites = true) =>
        entry.Size == 0
            ? entry.Address == address
            : keyWrites && entry.Address < address + Math.Max(size, 1UL) && address < entry.Address + entry.Size;

    internal bool MetadataUnchangedSinceForTest(long generation, ulong address, ulong size = 0, bool keyWrites = true)
    {
        using var held = _lock.Read();
        return MetadataUnchangedSince(generation, address, size, keyWrites);
    }

    // Size is the metadata range's byte count (0 counts its first byte); it matters only for byte-write events.
    private bool MetadataUnchangedSince(long generation, ulong address, ulong size = 0, bool keyWrites = true)
    {
        var current = _metadataGeneration;
        if (generation == current)
        {
            return true;
        }

        if (current - generation >= MetadataEventSlots)
        {
            return false;
        }

        for (var at = current; at > generation; at--)
        {
            var entry = _metadataEvents[at & (MetadataEventSlots - 1)];
            if (EventMatches(entry, address, size, keyWrites))
            {
                if (entry.Size != 0)
                {
                    Interlocked.Increment(ref _metadataByteWriteMatches);
                }

                return false;
            }
        }

        return true;
    }

    // Whether every metadata event at the address since the generation changed only clear state.
    private bool OnlyClearsSince(long generation, ulong address, ulong size = 0, bool keyWrites = true, bool redescribedHolds = false)
    {
        var current = _metadataGeneration;
        if (current - generation >= MetadataEventSlots)
        {
            return false;
        }

        for (var at = current; at > generation; at--)
        {
            var entry = _metadataEvents[at & (MetadataEventSlots - 1)];
            if (EventMatches(entry, address, size, keyWrites) && !entry.ClearOnly && !(redescribedHolds && entry.Redescribed))
            {
                return false;
            }
        }

        return true;
    }

    // Whether a tracked clear waits on a slice the view covers (every slice for a 3D view). An entry that is missing,
    // invalidated or a pending DCC fill counts as waiting.
    private bool AnyCoveredSliceClear(ulong address, in ImageViewDescription view)
    {
        if (!_surfaceMetadata.TryGetValue(address, out var found) || found.Invalidated || found.Kind == SurfaceMetadataKind.PendingDcc)
        {
            return true;
        }

        var count = found.SliceCount;
        var first = 0u;
        var end = count;
        if (view.Type != ImageViewType.Type3D && view.LayerCount < count && view.BaseLayer < count)
        {
            first = view.BaseLayer;
            end = Math.Min(count, view.BaseLayer + view.LayerCount);
        }

        for (var slice = first; slice < end; slice++)
        {
            if (found.IsSliceClear(slice))
            {
                return true;
            }
        }

        return false;
    }

    // A slice segment can be recorded before a clear that an earlier stream item then runs and consumes. Its use still
    // holds when only clear-state events reached the metadata since the segment began and no slice the use's view covers
    // waits on a clear now: the recording worker stops at a pending clear, so it saw none, and the clear ran before the
    // segment. A use whose segment applies the view's pending clear at its join (clearApplied) may still find a covered
    // slice waiting on a clear.
    private bool ConsumedClearsOnly(in ImageDescription description, in ImageRequest request, long generation, bool clearApplied,
        ref InertDccKeys lastInert)
    {
        var metadata = description.Metadata;
        var address = metadata.Range.Address;
        if (OnlyClearsSince(generation, address, MetadataKeyRangeSize(description), ReadsKeyBytes(metadata.Kind)))
        {
            if (clearApplied || !AnyCoveredSliceClear(address, request.View)) return true;
            if (!RedescribedDccKeepsJoins || metadata.Kind != MetadataKind.Dcc) return false;
        }

        if (RedescribedDccKeepsJoins && metadata.Kind == MetadataKind.Dcc &&
            OnlyClearsSince(generation, address, MetadataKeyRangeSize(description), redescribedHolds: true))
        {
            return HoldsNoTrackedClear(_surfaceMetadata.GetValueOrDefault(address)) && DccKeysAreInert(description, request, ref lastInert);
        }

        if (metadata.Kind != MetadataKind.Dcc || request.Role is not (ImageRole.Texture or ImageRole.StorageImage) ||
            !OnlyClearsSince(generation, address, keyWrites: false))
            return false;

        // MaterializeDccClear removes this registration even when the sample cannot decode the key.
        var requested = request.Description;
        if (requested.Metadata.Kind == MetadataKind.Dcc && !requested.Metadata.NativeColorClear &&
            requested.Metadata.Range.Size != 0 && requested.Resources.Levels == 1 &&
            _surfaceMetadata.ContainsKey(requested.Metadata.Range.Address))
            return false;

        if (_surfaceMetadata.TryGetValue(address, out var registration))
        {
            if (registration.Kind != SurfaceMetadataKind.Dcc || AnyCoveredSliceClear(address, request.View))
                return false;
        }
        else if (metadata.Range.Size == 0 || !MetadataUnchangedSince(generation, address, keyWrites: false))
        {
            return false;
        }

        return DccKeysAreInert(description, request, ref lastInert);
    }

    // A target and a texture of one surface name the same keys with different fields: telling them apart changes no contents.
    private static bool RedescribesDcc(in MetadataDescription previous, ulong address, SurfaceMetadata? registration) =>
        previous.Kind == MetadataKind.Dcc && previous.Range.Address == address && HoldsNoTrackedClear(registration);

    private static bool HoldsNoTrackedClear(SurfaceMetadata? registration) =>
        registration is null || (registration.Kind == SurfaceMetadataKind.Dcc && !registration.Invalidated && registration.ClearMask == 0 && registration.FillSize == 0);

    // An implicit render-target DCC range has a key allocation for every physical layer.
    private static ulong MetadataKeyRangeSize(in ImageDescription description)
    {
        var range = description.Metadata.Range;
        if (range.Size != 0 || description.Metadata.Kind != MetadataKind.Dcc) return range.Size;
        var layers = description.TransferLayers;
        var slice = description.DccSliceSize;
        return layers != 0 && slice > (ulong.MaxValue - range.Address) / layers
            ? ulong.MaxValue - range.Address : slice * layers;
    }

    // Reuse only the last all-layer proof during this validation, while the cache read lock is held.
    private readonly record struct InertDccKeys(ulong Address, ulong SliceSize, uint Layers, Format Format, bool Native, bool ClearsToRegister);

    private bool DccKeysAreInert(in ImageDescription description, in ImageRequest request, ref InertDccKeys lastInert)
    {
        var metadata = description.Metadata;
        var range = metadata.Range;
        var layers = description.TransferLayers;
        if (description.Resources.Levels != 1 || layers == 0 || range.Size % layers != 0 || (metadata.NativeColorClear && range.Size == 0))
            return false;

        // Check every metadata slice: lookup can rebase the recorded view onto a different image layer.
        var sliceSize = range.Size == 0 ? description.DccSliceSize : range.Size / layers;
        if (sliceSize == 0 || sliceSize > int.MaxValue || ((range.Address | sliceSize) & 0xfff) != 0 ||
            sliceSize > (ulong.MaxValue - range.Address) / layers || !CanInspectDccKeys(range.Address, sliceSize * layers))
            return false;

        var format = range.Size == 0 ? description.PixelFormat : request.ColorMetadataFormat;
        var clearsToRegister = request.Role == ImageRole.ColorTarget;
        var keys = new InertDccKeys(range.Address, sliceSize, layers, format, metadata.NativeColorClear, clearsToRegister);
        if (keys == lastInert) return true;
        Span<byte> first = stackalloc byte[1];
        for (uint slice = 0; slice < layers; slice++)
        {
            var address = range.Address + sliceSize * slice;
            if (!_backing.TryReadBacking(address, first)) return false;
            var code = first[0];
            var decodes = metadata.NativeColorClear
                ? NativeColorClear.TryDecode(code, format, metadata.ColorAlphaOnLeastSignificantBits, out _)
                : PackedClearValue.TryDecodeDccColor(format, code * 0x01010101u, clearsToRegister ? request.Description.Metadata : metadata, clearsToRegister, out _);
            if (decodes && (!TryCheckUniformDccKey(address, sliceSize, code, out var uniform) || uniform)) return false;
        }

        lastInert = keys;
        return true;
    }

    internal bool ConsumedClearsOnlyForTest(long generation, ulong address, ImageViewDescription view)
    {
        using var held = _lock.Read();
        return !MetadataUnchangedSince(generation, address) && OnlyClearsSince(generation, address) && !AnyCoveredSliceClear(address, in view);
    }

    public bool IsMetadata(ulong address) => IsMetadata(address, null);

    // Whether a buffer of this size at the address is the metadata that is registered there, no less and no more.
    public bool IsWholeMetadata(ulong address, ulong size) => IsMetadata(address, size);

    private bool IsMetadata(ulong address, ulong? size)
    {
        using var held = _lock.Read();
        return _surfaceMetadata.TryGetValue(address, out var found) && !found.Invalidated && found.Kind != SurfaceMetadataKind.PendingDcc &&
            (size is not { } whole || whole == found.RangeSize);
    }

    // DCC tracks its own slice count. HTile tracks any slice (SurfaceMetadata keeps the slices past 31 apart): a depth
    // array can have more layers than 32 (a game can bind one of 36). CMask and FMask keep 32.
    private static uint SliceLimit(SurfaceMetadata metadata) => metadata.Kind switch
    {
        SurfaceMetadataKind.Dcc => metadata.SliceCount,
        SurfaceMetadataKind.HTile => uint.MaxValue,
        _ => 32,
    };

    public bool IsMetadataCleared(ulong address, uint slice, out uint fillValue)
    {
        fillValue = 0;
        using var held = _lock.Read();
        if (!_surfaceMetadata.TryGetValue(address, out var found) || found.Invalidated || found.Kind == SurfaceMetadataKind.PendingDcc ||
            slice >= SliceLimit(found))
        {
            return false;
        }

        fillValue = found.FillValue;
        return found.IsSliceClear(slice);
    }

    public bool IsMetadataCleared(ulong address, uint slice) => IsMetadataCleared(address, slice, out _);

    // The stencil memory and depth fields of an HTile word: 0 reads as the clear value. So does a depth field of 13, an expanded tile
    // that holds the clear value. 15 is an expanded tile, which shows the depth in memory, and the others are the plane counts of a
    // compressed one.
    private const uint HtileStencilField = 0x300;
    private const uint HtileDepthField = 0xF;

    private static bool HtileReadsAsClear(uint word) => (word & HtileDepthField) is 0 or 13;

    // A compressed tile keeps its depth as planes in the depth memory, which the host reads as plain texels. In an HTile without
    // stencil the word also bounds it (minimum in bits 17:4, maximum in 31:18): with both at 0 or both at 1 every texel has that depth.
    private static float? FixedHtileDepth(uint word) => (word & HtileDepthField) is >= 1 and <= 12
        ? (word >> 4) switch { 0 => 0f, 0xFFFFFFF => 1f, _ => null }
        : null;

    internal float? FixedHtileClear(ulong address, uint slice)
    {
        using var held = _lock.Read();
        return _surfaceMetadata.TryGetValue(address, out var found) && found is { Kind: SurfaceMetadataKind.HTile, Invalidated: false } &&
            found.IsSliceClear(slice) ? found.FixedDepth(slice) : null;
    }

    internal bool IsHtileSlice(ulong address, ulong size)
    {
        if (size == 0 || !MayOverlapMetadata(address, size)) return false;
        using var held = _lock.Read();
        return FindHtileSliceFill(address, size) is not null;
    }

    private static uint SliceBits(uint first, uint count) =>
        first >= 32 ? 0 : (uint)(((1UL << (int)Math.Min(count, 32)) - 1) << (int)first);

    // The planes of any of these slices, and of each, that an HTile clear is pending on. The halves are kept apart: a bind that leaves
    // stencil alone loads the depth clear only.
    internal ImageAspectFlags PendingHtileClears(ulong address, uint firstSlice, uint count, Span<ImageAspectFlags> slices = default)
    {
        using var held = _lock.Read();
        if (!_surfaceMetadata.TryGetValue(address, out var found) || found is not { Kind: SurfaceMetadataKind.HTile, Invalidated: false }) return 0;
        ImageAspectFlags all = 0;
        for (uint index = 0; index < count; index++)
        {
            var pending = found.IsSliceClear(firstSlice + index) ? ImageAspectFlags.DepthBit : 0;
            if ((found.StencilClearMask & SliceBits(firstSlice + index, 1)) != 0) pending |= ImageAspectFlags.StencilBit;
            if (!slices.IsEmpty) slices[(int)index] = pending;
            all |= pending;
        }

        return all;
    }

    // Ends the pending stencil clear of the slices a pass renders; true when the first of them had one.
    internal bool ConsumeStencilClear(ulong address, uint firstSlice, uint count)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("stencil clear");
        }

        using var held = _lock.Hold();
        if (!_surfaceMetadata.TryGetValue(address, out var found) || found is not { Kind: SurfaceMetadataKind.HTile, Invalidated: false } ||
            (found.StencilClearMask & SliceBits(firstSlice, count)) == 0)
        {
            return false;
        }

        NoteMetadataChange(address, clearOnly: true);
        var pending = (found.StencilClearMask & SliceBits(firstSlice, 1)) != 0;
        found.StencilClearMask &= ~SliceBits(firstSlice, count);
        return pending;
    }

    // The native compute dispatch updates HTILE bytes. Keep the corresponding depth clear until the
    // attachment consumes it, including dispatches that run before the first depth-target bind.
    private readonly Dictionary<ulong, (ulong Size, float Depth, bool Stencil)> _maskedHtileDepthClears = new();

    internal void NoteMaskedHtileDepthClear(ulong address, ulong size, float depth, bool stencil = false)
    {
        using var held = _lock.Hold();
        _surfaceMetadata.TryGetValue(address, out var metadata);
        // A clear of the depth alone keeps the stencil bits of the words, so a stencil clear that no bind has used stays pending.
        if (_maskedHtileDepthClears.TryGetValue(address, out var earlier) && earlier.Size == size)
        {
            stencil |= metadata is { MaskedDepthClear: true } ? (metadata.StencilClearMask & 1) != 0 : earlier.Stencil;
        }

        ForgetMaskedHtileDepthClears(address, size);
        IncludeMetadataWriteRange(address, size);
        _maskedHtileDepthClears[address] = (size, depth, stencil);
        if (metadata is { Kind: SurfaceMetadataKind.HTile })
        {
            ApplyMaskedHtileDepthClear(address, metadata);
        }
    }

    private void ApplyMaskedHtileDepthClear(ulong address, SurfaceMetadata metadata)
    {
        if (!_maskedHtileDepthClears.TryGetValue(address, out var clear) || metadata.SliceCount != 1 || metadata.RangeSize != clear.Size)
        {
            if (metadata.MaskedDepthClear)
            {
                ForgetMaskedHtileDepthClears(address, metadata.RangeSize);
            }
            return;
        }

        if (!metadata.MaskedDepthClear || metadata.Invalidated)
        {
            metadata.Invalidated = false;
            metadata.MaskedDepthClear = true;
            metadata.SetSliceClear(0, true);
            if (clear.Stencil) metadata.StencilClearMask |= 1;
            NoteHtileRegistered(address, metadata);
            NoteMetadataChange(address);
        }
    }

    private void ForgetMaskedHtileDepthClears(ulong address, ulong size)
    {
        foreach (var (start, clear) in _maskedHtileDepthClears)
        {
            if (start >= address + size || address >= start + clear.Size)
            {
                continue;
            }

            // Dictionary.Remove keeps active enumerators valid on the runtime used by SharpEmu.
            _maskedHtileDepthClears.Remove(start);
            if (_surfaceMetadata.TryGetValue(start, out var metadata) && metadata.MaskedDepthClear)
            {
                metadata.MaskedDepthClear = false;
                metadata.SetSliceClear(0, false);
                metadata.StencilClearMask &= ~1u;
                NoteMetadataChange(start);
            }
        }
    }

    // These bytes replace HTile words, so a texture read of their layers no longer finds the clear of an earlier fill (CachedImage.HtileClear).
    private void EndSampledHtileClears(ulong address, ulong size)
    {
        for (var index = FirstPossibleMetadataOverlap(address); index < _surfaceMetadata.Count && _surfaceMetadata.GetKeyAtIndex(index) < address + size; index++)
        {
            var start = _surfaceMetadata.GetKeyAtIndex(index);
            var found = _surfaceMetadata.GetValueAtIndex(index);
            if (found.StaleSliceSize == 0) continue;
            var first = address <= start ? 0 : (address - start) / found.StaleSliceSize;
            var last = (address + size - 1 - start) / found.StaleSliceSize;
            EndSampledHtileClears(start, found, SliceBits((uint)Math.Min(first, 32), (uint)Math.Min(last - first + 1, 32)));
        }
    }

    private void EndSampledHtileClears(ulong address, SurfaceMetadata metadata, uint layers = uint.MaxValue)
    {
        if (_slots.TryGet(metadata.StaleImage) is { } image && image.HtileClear.Htile == address) image.HtileClear.Layers &= ~layers;
    }

    public SurfaceMetadataKind? PeekSurfaceMetadataKind(ulong address)
    {
        using var held = _lock.Read();
        return _surfaceMetadata.TryGetValue(address, out var found) ? found.Kind : null;
    }

    // DCC metadata of a bound target, or the range of a DCC fill seen before its target: both are
    // filled on the host, which keeps them CPU-readable instead of GPU-written.
    public bool OverlapsDccMetadata(ulong address, ulong size)
    {
        if (!MayOverlapMetadata(address, size)) return false;
        using var held = _lock.Read();
        // Most fills start where their keys do.
        if (_surfaceMetadata.TryGetValue(address, out var filled) && KeyBytes(filled) != 0) return true;
        var end = address + size;
        for (var index = FirstPossibleMetadataOverlap(address); index < _surfaceMetadata.Count; index++)
        {
            var start = _surfaceMetadata.GetKeyAtIndex(index);
            if (start >= end) break;
            var extent = KeyBytes(_surfaceMetadata.GetValueAtIndex(index));
            if (extent != 0 && address < start + extent && start < address + size)
            {
                return true;
            }
        }

        return false;

        static ulong KeyBytes(SurfaceMetadata metadata) => metadata.Kind switch
        {
            SurfaceMetadataKind.Dcc => metadata.Size,
            SurfaceMetadataKind.PendingDcc => metadata.FillSize,
            _ => metadata.NativeColorClear ? metadata.Size : 0UL,
        };
    }

    // DCC needs a validated fill. HTile depth and stencil fields clear independently on the layers the fill covers.
    public bool ClearMetadata(ulong address, uint? word = null, ulong size = 0)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("metadata clear");
        }

        if (!MayOverlapMetadata(address, Math.Max(size, 1UL))) return false;
        using var held = _lock.Hold();
        var fillStart = address;
        var firstSlice = 0u;
        // A compute fill may have recorded a speculative DCC key at the slice address.
        // Only a live surface at that address takes precedence over the containing HTile.
        if (!_surfaceMetadata.TryGetValue(address, out var found) || found.Invalidated || found.Kind == SurfaceMetadataKind.PendingDcc)
        {
            if (word is not { } inside || size == 0 || !MayOverlapMetadata(address, size))
                return false;
            if (FindHtileSliceFill(address, size) is not { } fill)
            {
                if (!HtileReadsAsClear(inside)) EndSampledHtileClears(address, size);
                return false;
            }

            (address, found, firstSlice) = fill;
        }
        RecordMetadataEvent("clear-request", address);
        if (found.NativeColorClear || found.Kind == SurfaceMetadataKind.Dcc)
            return false;

        // True lets the caller leave the fill out. One that reaches past the HTile or over an image clears that memory too: a title
        // can place another surface in its heap where the HTile of an older one lay (Ghost of Yotei's second stencil plane).
        return FillMetadata(address, found, word, size, firstSlice) && (found.Kind != SurfaceMetadataKind.HTile || size == 0 ||
            (size <= found.RangeSize && FindImagesInRange(fillStart, size, pageOverlap: false).Count == 0));
    }

    private bool FillMetadata(ulong address, SurfaceMetadata found, uint? word, ulong size, uint firstSlice)
    {
        var fixedDepth = found is { Kind: SurfaceMetadataKind.HTile, HasStencil: false } && word is { } filled ? FixedHtileDepth(filled) : null;
        var clear = found.Kind != SurfaceMetadataKind.HTile || word is null || HtileReadsAsClear(word.Value) || fixedDepth is not null;
        var slices = found.StaleSliceSize != 0 ? size / found.StaleSliceSize : size >= found.RangeSize ? found.SliceCount : 0;
        var covered = SliceBits(firstSlice, (uint)Math.Min(slices, 32));
        // A clear shorter than a slice of the last bind belongs to a smaller surface and covers all of it.
        if (!clear || firstSlice != 0 || (found.Kind == SurfaceMetadataKind.HTile && slices != 0 && slices < found.SliceCount))
        {
            if (slices == 0) return false;
            var end = firstSlice + (uint)Math.Min(slices, found.SliceCount - firstSlice);
            for (var slice = firstSlice; slice < end; slice++)
                found.SetSliceClear(slice, clear);
            found.SetFixedDepth(covered, fixedDepth);
            found.ClearStale(covered);
            found.StencilClearMask = (word & HtileStencilField) == 0 ? found.StencilClearMask | covered : found.StencilClearMask & ~covered;
        }
        else
        {
            found.ClearMask = uint.MaxValue;
            found.SetFixedDepth(uint.MaxValue, fixedDepth);
            if ((word & HtileStencilField) == 0) found.StencilClearMask = uint.MaxValue;
        }

        // A layer can render through its own address. Keep the remaining clears on the image for texture reads.
        if (covered != 0 && found.Kind == SurfaceMetadataKind.HTile && _slots.TryGet(found.StaleImage) is { } image)
        {
            ref var pending = ref image.HtileClear;
            if (!clear && pending.Htile == address) pending.Layers &= ~covered;
            if (clear && word is not null && found is { StartsImage: true, StaleSliceSize: not 0 } &&
                image.Description.Resources.Layers is > 1 and <= 32 and var layers)
            {
                var kept = pending.Htile == address && pending.Sequence == image.ContentSequence ? pending.Layers : 0;
                pending = (address, (kept | covered) & SliceBits(0, layers), image.ContentSequence);
            }
        }

        _maskedHtileDepthClears.Remove(address);
        found.MaskedDepthClear = false;
        NoteMetadataChange(address, clearOnly: true);
        return clear;
    }

    // A fill that came before the depth target of its HTile: every layer that holds one word throughout takes it. Returns whether all did.
    private bool TakeFilledHtile(ulong address, SurfaceMetadata htile)
    {
        var size = htile.StaleSliceSize;
        if (size == 0 || !CanInspectDccKeys(address, htile.RangeSize)) return false;
        var taken = 0u;
        var bytes = System.Buffers.ArrayPool<byte>.Shared.Rent((int)size);
        try
        {
            var words = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(0, (int)size));
            for (var slice = 0u; slice < htile.SliceCount; slice++)
            {
                if (_backing.TryReadBacking(address + slice * size, bytes.AsSpan(0, (int)size)) && !words.ContainsAnyExcept(words[0]))
                {
                    _ = FillMetadata(address, htile, words[0], size, slice);
                    taken++;
                }
            }

            return taken == htile.SliceCount;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    // Whether the view binds the whole image, and every layer of it reads as cleared through the HTile.
    private static bool ClearsImage(SurfaceMetadata htile, CachedImage image, in ImageRequest request)
    {
        ref readonly var info = ref image.Description;
        var view = request.View;
        if (!htile.StartsImage || info.Resources.Levels != 1 || image.Backing.Samples != 1 || !info.Extent.Equals(request.Description.Extent) ||
            view.BaseLevel != 0 || view.BaseLayer != 0 || view.LayerCount != info.Resources.Layers)
        {
            return false;
        }

        for (var layer = 0u; layer < view.LayerCount; layer++)
        {
            if (!htile.IsSliceClear(layer)) return false;
        }

        return true;
    }

    // The guest can fill a complete layer through its own address while the depth target binds the array's HTile base.
    private (ulong Address, SurfaceMetadata Metadata, uint FirstSlice)? FindHtileSliceFill(ulong address, ulong size)
    {
        for (var index = FirstPossibleMetadataOverlap(address); index < _surfaceMetadata.Count; index++)
        {
            var start = _surfaceMetadata.GetKeyAtIndex(index);
            if (start >= address) break;
            var metadata = _surfaceMetadata.GetValueAtIndex(index);
            if (metadata is not { Kind: SurfaceMetadataKind.HTile, Invalidated: false, StartsImage: true, StaleSliceSize: > 0 and var sliceSize })
                continue;

            var offset = address - start;
            var first = offset / sliceSize;
            if (offset < metadata.RangeSize && size <= metadata.RangeSize - offset &&
                first < metadata.SliceCount && offset % sliceSize == 0 && size % sliceSize == 0 &&
                size / sliceSize <= metadata.SliceCount - first)
                return (start, metadata, (uint)first);
        }

        return null;
    }

    // A dispatch zeroed the ZMask of every dword of these bytes in place (AGC's masked fill; Ghost of Yotei clears the HTile
    // of its shadow maps so, RenderExecutor.DecodeHtileDepthClear). Over the whole HTile of a depth surface without stencil
    // that is a depth clear: the cache keeps no per-tile HTile state, so it records the clear for the next depth-target bind
    // as a write-only clear does, and replaces a masked clear still pending there (as ClearMetadata does). A fill of part of
    // the HTile (one layer of several) is not taken, nor one of a surface with stencil.
    public bool ClearRewrittenHtile(ulong address, ulong size)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("metadata clear");
        }

        using var held = _lock.Hold();
        if (!_surfaceMetadata.TryGetValue(address, out var found) || found.Invalidated || found.Kind != SurfaceMetadataKind.HTile ||
            found.HasStencil || found.RangeSize == 0 || size < found.RangeSize)
        {
            return false;
        }

        RecordMetadataEvent("htile-rewrite-clear", address, size);
        _maskedHtileDepthClears.Remove(address);
        found.MaskedDepthClear = false;
        found.ClearMask = uint.MaxValue;
        NoteMetadataChange(address, clearOnly: true);
        return true;
    }

    public bool TryAbsorbDccFill(ulong address, ulong size, uint fillValue)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("dcc fill");
        }

        if (!IsValidRange(address, size))
        {
            throw SubmissionScheduler.Fatal($"The DCC fill range is invalid: address=0x{address:X16} size=0x{size:X16}.");
        }

        // A DCC fill repeats one byte code; only the known deferred-clear codes count as clear.
        var code = (byte)fillValue;
        var dccClearMask = fillValue != code * 0x01010101u ? 0u : code switch
        {
            0x00 or 0x20 or 0x40 or 0x80 or 0xc0 => uint.MaxValue,
            _ => 0u,
        };
        using var held = _lock.Hold();
        RecordMetadataEvent("dcc-fill-request", address, size, fillValue);
        var known = _surfaceMetadata.TryGetValue(address, out var found);
        // Only a fill tracked on a registered DCC surface changes clear state alone.
        NoteMetadataChange(address, clearOnly: known && !found!.Invalidated && found.Kind == SurfaceMetadataKind.Dcc && !found.NativeColorClear);
        if (!known || found!.Invalidated)
        {
            IncludeMetadataWriteRange(address, size);
            // The fill may precede color-target discovery; a pending entry stays invisible until then.
            _surfaceMetadata[address] = new SurfaceMetadata { Kind = SurfaceMetadataKind.PendingDcc, ClearMask = dccClearMask, FillValue = fillValue, FillSize = size };
            return false;
        }

        if (found.Kind == SurfaceMetadataKind.PendingDcc)
        {
            IncludeMetadataWriteRange(address, size);
            found.ClearMask = dccClearMask;
            found.FillValue = fillValue;
            found.FillSize = size;
            return false;
        }

        if (found.Kind == SurfaceMetadataKind.Dcc)
        {
            if (found.NativeColorClear) return false;
            IncludeMetadataWriteRange(address, size);
            found.ClearMask = dccClearMask;
            found.FillValue = fillValue;
            found.FillSize = size;
            return true;
        }

        return false;
    }

    public static bool IsDccClearCode(byte code) => code is 0x00 or 0x20 or 0x40 or 0x80 or 0xc0;

    // A fill that writes one repeated DCC clear code; 0x10 is the register-clear code.
    internal static bool IsDccClearFill(uint value)
    {
        var code = (byte)value;
        return value == code * 0x01010101u && (IsDccClearCode(code) || code == 0x10);
    }

    public bool TryReadGuestDccClear(ulong metadataAddress, ulong sliceSize, uint slice, out ulong sliceAddress, out byte code)
    {
        sliceAddress = 0;
        code = 0;
        if (metadataAddress == 0 || sliceSize == 0 || (ulong)slice > (ulong.MaxValue - metadataAddress) / sliceSize)
        {
            return false;
        }

        var address = metadataAddress + (ulong)slice * sliceSize;
        Span<byte> first = stackalloc byte[1];
        if (sliceSize > int.MaxValue || !CanInspectDccKeys(address, sliceSize) || !_backing.TryReadBacking(address, first) ||
            !IsDccClearCode(first[0]) || !TryCheckUniformDccKey(address, sliceSize, first[0], out var uniform) || !uniform)
            return false;

        sliceAddress = address;
        code = first[0];
        return true;
    }

    private bool CanInspectDccKeys(ulong address, ulong size) =>
        IsValidRange(address, size) && !_bufferCache.HasGpuDirtyBytes(address, size);

    private bool TryCheckUniformDccKey(ulong address, ulong sliceSize, byte code, out bool uniform)
    {
        uniform = false;
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent((int)Math.Min(sliceSize, 64 * 1024));
        try
        {
            for (ulong position = 0; position < sliceSize;)
            {
                var span = buffer.AsSpan(0, (int)Math.Min(sliceSize - position, (ulong)buffer.Length));
                if (!_backing.TryReadBacking(address + position, span)) return false;
                if (span.IndexOfAnyExcept(code) >= 0) return true;

                position += (ulong)span.Length;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }

        uniform = true;
        return true;
    }

    public void SynchronizeGuestDccMetadata(ulong metadataAddress, ulong sliceSize, uint baseLayer, uint layerCount)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("dcc sync");
        }

        if (metadataAddress == 0 || sliceSize == 0 || layerCount == 0 ||
            (ulong)baseLayer + layerCount > (ulong.MaxValue - metadataAddress) / sliceSize)
        {
            return;
        }

        var address = metadataAddress + (ulong)baseLayer * sliceSize;
        var size = (ulong)layerCount * sliceSize;
        if (IsValidRange(address, size) && _bufferCache.HasGpuDirtyBytes(address, size))
        {
            Interlocked.Increment(ref _dccSyncs);
            if (Diagnostics.DccWriterTrace.Enabled)
            {
                Diagnostics.DccWriterTrace.ReportSync(address, size);
            }

            _ = _bufferCache.TrySynchronizeCpuRead(address, size);
        }
    }

    public bool SetMetadataSlice(ulong address, uint slice, bool isClear)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("metadata slice");
        }

        using var held = _lock.Hold();
        if (!_surfaceMetadata.TryGetValue(address, out var found) || found.Invalidated || found.Kind == SurfaceMetadataKind.PendingDcc ||
            slice >= SliceLimit(found))
        {
            return false;
        }

        NoteMetadataChange(address, clearOnly: true);
        if (slice == 0 && found.MaskedDepthClear)
        {
            _maskedHtileDepthClears.Remove(address);
            found.MaskedDepthClear = false;
        }
        found.SetSliceClear(slice, isClear);

        return true;
    }

    // The depth clear value of a depth-target bind: what a pending HTile clear loads at the next bind, and what a sample
    // reads before that bind (SampleClearsDepth).
    public void NoteDepthClearValue(ulong htileAddress, float value)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("depth clear value");
        }

        using var held = _lock.Hold();
        if (_surfaceMetadata.TryGetValue(htileAddress, out var found) && found.Kind == SurfaceMetadataKind.HTile)
        {
            found.DepthClearValue = value;
            found.HasDepthClearValue = true;
        }
    }

    // A depth surface the guest cleared through its HTile and then samples before binding it again: the texture unit reads
    // the cleared value through the HTile, so the clear the next depth-target bind would load is made before the sample.
    // One level only. Of a layered surface, the layers no pass has rendered since the fill (CachedImage.HtileClear), for a texture
    // read through that HTile: one read without it sees the memory, which the fill left alone. The next bind still loads their
    // clear. A pending masked clear loads its own value; any other clear the value of the last bind.
    private bool SampleClearsDepth(CachedImage image, ulong textureMetadata = 0, uint layers = uint.MaxValue)
    {
        ref readonly var description = ref image.Description;
        return image.MayClearDepthBeforeSample && description.Resources.Levels == 1 &&
               (description.Resources.Layers == 1 || (image.HtileClear.Htile == textureMetadata && (image.HtileClear.Layers & layers) != 0)) &&
               _surfaceMetadata.TryGetValue(description.Metadata.Range.Address, out var registered) &&
               ReferenceEquals(registered, image.MetadataRegistration);
    }

    private unsafe void ClearDepthBeforeSample(CachedImage image, uint layers = uint.MaxValue)
    {
        var command = _scheduler.Current;
        if (command.IsInvalid)
        {
            throw SubmissionScheduler.Fatal($"A sampled depth clear needs a command buffer that is recording: address=0x{image.Description.Data.Address:X16}.");
        }

        var metadata = image.MetadataRegistration!;
        var address = image.Description.Metadata.Range.Address;
        command.EndRendering();
        var native = new CommandBuffer(command.Handle);
        image.Transition(AccessFlags.TransferWriteBit, null, native);
        var pendingDepth =
            metadata.MaskedDepthClear && _maskedHtileDepthClears.TryGetValue(address, out var masked) ? masked.Depth : metadata.DepthClearValue;
        var layered = image.Description.Resources.Layers != 1;
        layers = layered ? layers & image.HtileClear.Layers : 1;
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            for (var left = layers; left != 0; left &= left - 1)
            {
                var layer = (uint)System.Numerics.BitOperations.TrailingZeroCount(left);
                var clear = new ClearDepthStencilValue(metadata.FixedDepth(layer) ?? pendingDepth, 0);
                var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, layer, 1);
                _device.Vk.CmdClearDepthStencilImage(native, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
            }
        }

        TakeGpuOwnership(image);
        if (layered)
        {
            // The clears of the layers this read does not see stay pending.
            image.HtileClear.Layers &= ~layers;
            image.HtileClear.Sequence = image.ContentSequence;
            return;
        }

        NoteMetadataChange(address, clearOnly: true);
        metadata.SetSliceClear(0, false);
        if (metadata.MaskedDepthClear)
        {
            _maskedHtileDepthClears.Remove(address);
            metadata.MaskedDepthClear = false;
        }
    }
}
