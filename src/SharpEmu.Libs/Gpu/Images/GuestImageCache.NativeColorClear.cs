// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

// What ApplyNativeColorClear would do for a request.
internal enum NativeColorClearPrediction : byte
{
    // Nothing: the registration is current and no slice holds a clear code.
    Settled,
    // A registration update only: no slice holds a clear code, so it records nothing.
    RegistrationOnly,
    // A clear to record.
    ClearCode,
    // Only the apply itself can tell or do it: a view outside its slices, metadata that cannot be read, a fill with the surface's own blocks.
    BadView,
}

public sealed unsafe partial class GuestImageCache
{
    internal void SynchronizeColorMetadata(in ImageRequest request)
    {
        var metadata = request.Description.Metadata;
        if (!metadata.NativeColorClear) return;
        var range = metadata.Range;
        // Native metadata writes must finish before image discovery and final draw uploads.
        if (_bufferCache.HasGpuDirtyBytes(range.Address, range.Size))
        {
            if (Diagnostics.DccWriterTrace.Enabled)
                Diagnostics.DccWriterTrace.ReportSync(range.Address, range.Size);
            _bufferCache.ReadMemory(range.Address, range.Size);
        }
    }

    [SkipLocalsInit]
    internal void ApplyNativeColorClear(ResourceSlotIdentifier imageIdentifier, in ImageRequest request)
    {
        ref readonly var description = ref request.Description;
        if (!description.Metadata.NativeColorClear) return;
        var metadata = description.Metadata;
        var metadataKind = metadata.Kind == MetadataKind.Cmask ? SurfaceMetadataKind.CMask : SurfaceMetadataKind.Dcc;
        var view = request.View;
        var layers = description.TransferLayers;
        var volumeTexture = description.IsVolume && view.Type == ImageViewType.Type3D;
        var layerCount = volumeTexture ? description.Extent.Depth : view.LayerCount;
        var sliceSize = metadata.Range.Size / layers;
        if (sliceSize == 0 || metadata.ColorMetadataBaseLayer >= layers ||
            layerCount > layers - metadata.ColorMetadataBaseLayer)
            throw SubmissionScheduler.Fatal("The native color metadata view is outside its slices.");

        bool registered;
        using (_lock.Read())
        {
            registered = NativeColorClearRegistered(imageIdentifier, in metadata, metadataKind, layers);
        }

        if (!registered)
        {
            using var held = _lock.Hold();
            IncludeMetadataWriteRange(metadata.Range.Address, metadata.Range.Size);
            // A new metadata use must not retain another surface's clear state or ownership.
            var changed = false;
            _surfaceMetadata.TryGetValue(metadata.Range.Address, out var registration);
            var redescribed = metadataKind == SurfaceMetadataKind.Dcc &&
                RedescribesDcc(in _slots[imageIdentifier].Description.Metadata, metadata.Range.Address, registration);
            if (registration is null ||
                registration.Invalidated || registration.Kind != metadataKind || !registration.NativeColorClear)
            {
                registration = new SurfaceMetadata { Kind = metadataKind };
                _surfaceMetadata[metadata.Range.Address] = registration;
                RefreshHtileRanges(metadata.Range.Address);
                changed = true;
            }
            changed |= !ReferenceEquals(_slots[imageIdentifier].MetadataRegistration, registration) || registration.SliceCount != layers ||
                registration.ClearMask != 0 || registration.FillSize != 0 || registration.FillValue != uint.MaxValue ||
                registration.RangeSize < metadata.Range.Size || registration.Size < metadata.Range.Size;
            registration.NativeColorClear = true;
            registration.SliceCount = layers;
            if (changed)
            {
                NoteMetadataChange(metadata.Range.Address, redescribed: redescribed);
            }
            // Native bytes own the clear state. Do not reuse deferred fill flags.
            registration.ClearMask = 0;
            registration.FillSize = 0;
            registration.FillValue = uint.MaxValue;
            registration.RangeSize = Math.Max(registration.RangeSize, metadata.Range.Size);
            registration.Size = Math.Max(registration.Size, metadata.Range.Size);
            _slots[imageIdentifier].Description.Metadata = metadata;
            _slots[imageIdentifier].MetadataRegistration = registration;
        }

        // A clear whose keys a host fill wrote in front of a later GPU write of the layer was due before that write (MaterializeDccClear). Only
        // integer targets ask: the other formats take every clear they find.
        var dated = metadataKind == SurfaceMetadataKind.Dcc && NativeColorClear.IsInteger(request.ColorMetadataFormat);
        bool IsLate(uint slice)
        {
            if (!dated) return false;
            using var held = _lock.Read();
            var filled = _dccKeyFills.Newest(metadata.Range.Address + sliceSize * (metadata.ColorMetadataBaseLayer + slice), sliceSize);
            return filled >= 0 && _slots[imageIdentifier].LayerWriteSequence(view.BaseLayer + slice) > filled;
        }

        Span<byte> bytes = stackalloc byte[4096];
        for (uint slice = 0; slice < layerCount; slice++)
        {
            var layer = view.BaseLayer + slice;
            var address = metadata.Range.Address + sliceSize * (metadata.ColorMetadataBaseLayer + slice);
            if (!TryInspectColorClear(request, layer, address, sliceSize, bytes, out var operation)) continue;
            var late = IsLate(slice);

            // One key fill and one attachment clear take a run of slices with the same code. While a write of the keys is still to
            // reach guest memory, each slice is looked at behind the fill of the one in front of it, which can bring the write in.
            uint count = 1;
            if (slice + 1 < layerCount && operation.Kind == ColorClearKind.Fill &&
                _bufferCache.HasGuestPublication?.Invoke(address, (layerCount - slice) * sliceSize) != true)
            {
                while (count < Math.Min(layerCount - slice, _device.MaxFramebufferLayers) && IsLate(slice + count) == late &&
                    TryInspectColorClear(request, layer + count, address + count * sliceSize, sliceSize, bytes, out _, operation.MetadataCode))
                    count++;
            }

            if (dated)
            {
                using var held = _lock.Hold();
                _dccKeyFills.Forget(address, count * sliceSize);
            }

            if (late) _bufferCache.FillDccMetadata(address, count * sliceSize, uint.MaxValue);
            else RecordColorClear(imageIdentifier, request, operation with { LayerCount = count });
            slice += count - 1;
        }
    }

    // True when ApplyNativeColorClear would change nothing: the registration is current and no slice holds a clear code.
    [SkipLocalsInit]
    internal bool NativeColorClearSettled(ResourceSlotIdentifier imageIdentifier, in ImageRequest request)
    {
        ref readonly var description = ref request.Description;
        ref readonly var metadata = ref description.Metadata;
        if (!metadata.NativeColorClear) return true;
        var metadataKind = metadata.Kind == MetadataKind.Cmask ? SurfaceMetadataKind.CMask : SurfaceMetadataKind.Dcc;
        var view = request.View;
        var layers = description.TransferLayers;
        var volumeTexture = description.IsVolume && view.Type == ImageViewType.Type3D;
        var layerCount = volumeTexture ? description.Extent.Depth : view.LayerCount;
        var sliceSize = metadata.Range.Size / layers;
        if (sliceSize == 0 || metadata.ColorMetadataBaseLayer >= layers ||
            layerCount > layers - metadata.ColorMetadataBaseLayer)
            return false;

        using (_lock.Read())
        {
            if (!NativeColorClearRegistered(imageIdentifier, in metadata, metadataKind, layers))
                return false;
        }

        Span<byte> bytes = stackalloc byte[4096];
        for (uint slice = 0; slice < layerCount; slice++)
        {
            var address = metadata.Range.Address + sliceSize * (metadata.ColorMetadataBaseLayer + slice);
            if (TryInspectColorClear(request, view.BaseLayer + slice, address, sliceSize, bytes, out _)) return false;
        }

        return true;
    }

    // What ApplyNativeColorClear would do for the request, read-only. Unlike the settled check it reads the slices of an
    // image whose registration is not current; metadata it cannot read is BadView, so the caller stops and the serial
    // apply decides.
    [SkipLocalsInit]
    internal NativeColorClearPrediction PredictNativeColorClear(ResourceSlotIdentifier imageIdentifier, in ImageRequest request)
    {
        ref readonly var description = ref request.Description;
        ref readonly var metadata = ref description.Metadata;
        if (!metadata.NativeColorClear) return NativeColorClearPrediction.Settled;
        var metadataKind = metadata.Kind == MetadataKind.Cmask ? SurfaceMetadataKind.CMask : SurfaceMetadataKind.Dcc;
        var view = request.View;
        var layers = description.TransferLayers;
        var volumeTexture = description.IsVolume && view.Type == ImageViewType.Type3D;
        var layerCount = volumeTexture ? description.Extent.Depth : view.LayerCount;
        var sliceSize = metadata.Range.Size / layers;
        if (sliceSize == 0 || metadata.ColorMetadataBaseLayer >= layers ||
            layerCount > layers - metadata.ColorMetadataBaseLayer)
            return NativeColorClearPrediction.BadView;

        bool registered;
        using (_lock.Read())
        {
            registered = NativeColorClearRegistered(imageIdentifier, in metadata, metadataKind, layers);
        }

        var prediction = registered ? NativeColorClearPrediction.Settled : NativeColorClearPrediction.RegistrationOnly;
        Span<byte> bytes = stackalloc byte[4096];
        for (uint slice = 0; slice < layerCount; slice++)
        {
            var address = metadata.Range.Address + sliceSize * (metadata.ColorMetadataBaseLayer + slice);
            if (!_backing.TryReadBacking(address, bytes[..1]))
                return NativeColorClearPrediction.BadView;
            if (!TryInspectColorClear(request, view.BaseLayer + slice, address, sliceSize, bytes, out var operation)) continue;
            if (operation.Kind != ColorClearKind.Fill) return NativeColorClearPrediction.BadView;
            prediction = NativeColorClearPrediction.ClearCode;
        }

        return prediction;
    }

    private bool NativeColorClearRegistered(ResourceSlotIdentifier imageIdentifier, in MetadataDescription metadata,
        SurfaceMetadataKind metadataKind, uint layers) =>
        _slots.TryGet(imageIdentifier) is { } image &&
        _surfaceMetadata.TryGetValue(metadata.Range.Address, out var registration) &&
        !registration.Invalidated && registration.Kind == metadataKind && registration.NativeColorClear &&
        ReferenceEquals(image.MetadataRegistration, registration) && registration.SliceCount == layers &&
        registration.ClearMask == 0 && registration.FillSize == 0 && registration.FillValue == uint.MaxValue &&
        registration.RangeSize >= metadata.Range.Size && registration.Size >= metadata.Range.Size &&
        _maximumMetadataSize >= metadata.Range.Size && _metadataWriteRanges.Contains(metadata.Range.Address, metadata.Range.Size) &&
        MemoryMarshal.AsBytes(new ReadOnlySpan<MetadataDescription>(in image.Description.Metadata))
            .SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<MetadataDescription>(in metadata)));

    // Whether a slice of the view begins with a clear code, without which it holds no clear.
    internal bool MayHoldNativeClear(in ImageRequest request)
    {
        ref readonly var description = ref request.Description;
        ref readonly var metadata = ref description.Metadata;
        var (layers, first) = (description.TransferLayers, metadata.ColorMetadataBaseLayer);
        var count = description.IsVolume && request.View.Type == ImageViewType.Type3D ? description.Extent.Depth : request.View.LayerCount;
        var code = (byte)0;
        for (var slice = first; slice < layers && slice - first < count; slice++)
        {
            if (_backing.TryReadBacking(metadata.Range.Address + metadata.Range.Size / layers * slice, new Span<byte>(ref code)) &&
                IsClearCode(request, code, out _, out _)) return true;
        }

        return false;
    }

    private static bool IsClearCode(in ImageRequest request, byte code, out ColorClearKind kind, out ClearColorValue color)
    {
        ref readonly var metadata = ref request.Description.Metadata;
        var cmask = metadata.Kind == MetadataKind.Cmask;
        (kind, color) = (ColorClearKind.Fill, default);
        if (NativeColorClear.IsBlockFirstElement(code, cmask))
            kind = ColorClearKind.BlockFirstElement;
        else if (code == (cmask ? 0 : 0x20) && request.Role == ImageRole.ColorTarget && metadata.PackedColorClearSupported)
            color = metadata.PackedColorClear;
        else
            return !cmask && NativeColorClear.TryDecode(code, request.ColorMetadataFormat, metadata.ColorAlphaOnLeastSignificantBits, out color);
        return true;
    }

    private bool TryInspectColorClear(in ImageRequest request, uint layer, ulong address,
        ulong sliceSize, Span<byte> bytes, out ColorClearOperation operation, byte? expected = null)
    {
        operation = default;
        // Metadata the guest has unmapped holds no clear to apply (a stale record can still name the image).
        if (!_backing.TryReadBacking(address, bytes[..1]))
            return false;
        var code = bytes[0];
        if (expected is { } wanted && code != wanted) return false;
        if (!IsClearCode(request, code, out var kind, out var color)) return false;

        var scan = new UniformMetadataScan(code, sliceSize);
        for (ulong offset = 0; offset < sliceSize; offset += (ulong)bytes.Length)
        {
            var chunk = bytes[..(int)Math.Min((ulong)bytes.Length, sliceSize - offset)];
            if (!_backing.TryReadBacking(address + offset, chunk))
                return false;
            if (!scan.Accept(chunk))
            {
                return false;
            }
        }
        if (!scan.Complete) return false;
        if (kind == ColorClearKind.BlockFirstElement &&
            NativeColorClear.BlockFirstElementRefusal(request) is { } refusal)
        {
            ReportBlockExpansionRefused(request, address, refusal);
            return false;
        }

        operation = new ColorClearOperation(layer, address, sliceSize, code, color, kind);
        return true;
    }

    private static readonly HashSet<string> ReportedBlockExpansionRefusals = [];

    // A uniform 0x10 slice the expansion cannot prove right keeps its keys and its image; say why once.
    private static void ReportBlockExpansionRefused(in ImageRequest request, ulong metadataAddress, string reason)
    {
        lock (ReportedBlockExpansionRefusals)
        {
            if (!ReportedBlockExpansionRefusals.Add(reason)) return;
        }

        Console.Error.WriteLine(
            $"[ImageClear] DCC key 0x10 (block reads as its first element) not applied: {reason}; " +
            $"image=0x{request.Description.Data.Address:X16} metadata=0x{metadataAddress:X16}.");
    }

    private static bool ClearCoversImage(CachedImage image, in ImageRequest request)
    {
        ref readonly var description = ref image.Description;
        return description.Resources.Levels == 1 && description.TransferLayers == 1 && request.View.BaseLevel == 0 &&
            request.Description.Extent.Width == description.Extent.Width && request.Description.Extent.Height == description.Extent.Height;
    }

    private void ClearAttachment(CachedImage image, ImageViewDescription view, Extent2D extent, ClearColorValue clear, CommandBuffer command)
    {
        PackedColorBinding? packed = null;
        if (!_device.SupportsColorAttachment(view.Format) && PackedColorTarget.TryEncoding(view.Format) is { } encoding)
        {
            packed = PackedAttachment(image, view, encoding);
            PackedColors.Prepare(command, packed, extent.Width, extent.Height, view.LayerCount, clear: true);
            clear = packed.Encoding.ConvertClear(clear);
        }
        else
        {
            image.Transition(AccessFlags.ColorAttachmentWriteBit,
                new SubresourceRange(view.BaseLevel, 1, view.BaseLayer, view.LayerCount), command);
        }
        var attachment = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo, ImageView = packed?.Attachment ?? image.GetOrCreateView(view),
            ImageLayout = ImageLayout.General, LoadOp = AttachmentLoadOp.Clear, StoreOp = AttachmentStoreOp.Store,
            ClearValue = new ClearValue { Color = clear },
        };
        var rendering = new RenderingInfo
        {
            SType = StructureType.RenderingInfo, RenderArea = new Rect2D(default, extent), LayerCount = view.LayerCount,
            ColorAttachmentCount = 1, PColorAttachments = &attachment,
        };
        _device.Vk.CmdBeginRendering(command, &rendering);
        _device.Vk.CmdEndRendering(command);
        if (packed != null) PackedColors.Convert(command, packed, extent.Width, extent.Height, view.LayerCount, pack: true, preserveEncoding: false);
    }

    private void RecordColorClear(ResourceSlotIdentifier imageIdentifier, in ImageRequest request,
        in ColorClearOperation operation)
    {
        if (operation.Kind == ColorClearKind.BlockFirstElement)
        {
            RecordBlockFirstElementFill(imageIdentifier, request, operation);
            return;
        }

        var description = request.Description;
        var view = request.View;
        var layer = operation.ImageLayer;
        var layers = operation.LayerCount;
        var address = operation.MetadataAddress;
        var size = operation.MetadataSize * layers;
        var code = operation.MetadataCode;
        var color = operation.Color;
        // Consume the code first: an image whose range covers the slice takes the fill as a write to its memory,
        // and the clear's ownership must have the last word. The consumed code must reach the backing: the next
        // inspection reads it there, and a fill left on the GPU (metadata that overlaps GPU-owned image bytes, as
        // transient-heap aliases do) let it read the old code and clear the slice again over newer writes.
        _bufferCache.FillDccMetadata(address, size, uint.MaxValue);
        using (var held = _lock.Hold())
        {
            var image = _slots[imageIdentifier];
            if (!ClearCoversImage(image, request))
            {
                RefreshFromGuest(imageIdentifier, request);
            }

            var clearView = view with
            {
                Format = request.ColorMetadataFormat, BaseLayer = layer, LayerCount = layers,
                Type = layers == 1 ? ImageViewType.Type2D : ImageViewType.Type2DArray,
                Mapping = default, Usage = ImageUsageFlags.ColorAttachmentBit, MinLod = 0,
            };
            var command = _scheduler.Current;
            command.EndRendering();
            ClearAttachment(image, clearView, new Extent2D(description.Extent.Width, description.Extent.Height), color,
                new CommandBuffer(command.Handle));
            WatchImage(imageIdentifier);
            TakeGpuOwnership(image, firstLayer: layer, layerCount: layers);
        }

        if (ImageClearTrace.Enabled)
            ImageClearTrace.Write($"applied image=0x{description.Data.Address:X16} metadata=0x{address:X16} size=0x{size:X} layer={layer} layers={layers} code=0x{code:X2}");
    }

    // Whether the image is a mip chain that serves the one-level surface with its first level.
    private static bool ServesFromAChain(in ImageDescription held, in ImageDescription surface) =>
        held.Resources.Levels > 1 && held.FirstLevel == 0 && surface.Resources == SubresourceCount.Single &&
        surface.BytesPerBlock == held.BytesPerBlock && SameExtent(surface.Extent, held.Extent);

    // The tile layout of one layer for a block-expanding detile, or null with the reason it cannot be proven right. The blocks of a surface lie in
    // its own layout. That of a chain differs: its smaller levels lie first, and an older chain can start where the surface starts.
    private static ColorTransferPlan? PlanBlockExpansion(CachedImage image, in ImageDescription surface, uint layer, out string reason)
    {
        var fromChain = ServesFromAChain(image.Description, surface);
        ref readonly var info = ref fromChain ? ref surface : ref image.Description;
        var slice = fromChain ? 0 : (int)layer;
        reason = "";
        if (image.DepthOwner.IsValid || info.Samples != 1 || image.Backing.Samples != 1 ||
            info.Resources.Levels != 1 || info.FirstLevel != 0 || info.Resources.Layers == 0 ||
            info.Data.Size % info.Resources.Layers != 0 || layer >= image.Description.Resources.Layers)
        {
            reason = "the image layout is not a single-level color surface";
            return null;
        }

        var plan = PlanColorTransfer(info, ImageRole.ColorTarget, TransferDirection.Upload, image.Backing.Samples, image.Backing.MipLevels);
        if (!plan.Valid || !plan.Tiled || plan.Regions.Count != info.Resources.Layers || plan.Tiles.Count != plan.Regions.Count)
        {
            reason = "the tile layout does not map one transfer to each layer";
            return null;
        }

        var tile = plan.Tiles[slice];
        if (!GpuTiler.CanExpandBlocks(tile))
        {
            reason = "the tile transfer does not start on a 256-byte block";
            return null;
        }

        var region = plan.Regions[slice];
        region.ImageSubresource.BaseArrayLayer = layer;
        plan.Regions = [region];
        plan.Tiles = [tile];
        return plan;
    }

    // DCC key 0x10: every element of a 256-byte block reads as the block's first element. The keys are consumed
    // as for any clear code, and the image is filled from the guest's block-first elements on the GPU, so the
    // image owns the expanded contents afterwards.
    private void RecordBlockFirstElementFill(ResourceSlotIdentifier imageIdentifier, in ImageRequest request,
        in ColorClearOperation operation)
    {
        var layer = operation.ImageLayer;
        ColorTransferPlan? plan;
        string reason;
        using (var held = _lock.Hold())
        {
            plan = PlanBlockExpansion(_slots[imageIdentifier], request.Description, layer, out reason);
        }

        if (plan == null)
        {
            ReportBlockExpansionRefused(request, operation.MetadataAddress, reason);
            return;
        }

        _bufferCache.FillBuffer(operation.MetadataAddress, operation.MetadataSize, uint.MaxValue, false);
        using (var held = _lock.Hold())
        {
            var image = _slots[imageIdentifier];
            if (!ClearCoversImage(image, request))
            {
                RefreshFromGuest(imageIdentifier, request);
            }

            var data = ServesFromAChain(image.Description, request.Description) ? request.Description.Data : image.Description.Data;
            WatchImage(imageIdentifier);
            var (source, sourceOffset) = _bufferCache.ObtainBufferForImage(data.Address, data.Size);
            UploadColor(image, plan, source, sourceOffset, data.Size, expandBlocks: true);
            TakeGpuOwnership(image, firstLayer: layer, layerCount: 1);
        }

        if (ImageClearTrace.Enabled)
            ImageClearTrace.Write($"applied image=0x{request.Description.Data.Address:X16} metadata=0x{operation.MetadataAddress:X16} size=0x{operation.MetadataSize:X} layer={layer} code=0x{operation.MetadataCode:X2} block-first-element");
    }
}
