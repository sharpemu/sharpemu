// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.Gpu.Images;

// Layout transitions and the buffer/image copies the image cache records.
public sealed unsafe partial class CachedImage
{
    private const AccessFlags WriteAccess = AccessFlags.TransferWriteBit | AccessFlags.ShaderWriteBit | AccessFlags.MemoryWriteBit;
    private const AccessFlags TransferAccess = AccessFlags.TransferReadBit | AccessFlags.TransferWriteBit;
    private const AccessFlags MemoryAccess = AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit;
    private const ImageLayout ReadyLayout = ImageLayout.General;
    private const AccessFlags ReadyAccess = AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit;

    private ImageMemoryBarrier2 MakeBarrier(in ImageAccessState from, AccessFlags access, uint baseLevel, uint levelCount, uint baseLayer, uint layerCount) => new()
    {
        SType = StructureType.ImageMemoryBarrier2,
        SrcAccessMask = VulkanSynchronization.Access(from.Access),
        DstAccessMask = VulkanSynchronization.Access(access),
        OldLayout = from.Layout,
        NewLayout = ReadyLayout,
        SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
        DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
        Image = Backing.Handle,
        SubresourceRange = new ImageSubresourceRange(ViewFormatRules.FullAspects(Backing.Format), baseLevel, levelCount, baseLayer, layerCount),
    };

    // What a state that needs no barrier returns, so the common case allocates nothing. Callers only read it.
    private static readonly List<ImageMemoryBarrier2> NoBarriers = [];

    // Barriers for the requested state; a repeated write always gets a barrier.
    public (List<ImageMemoryBarrier2> Barriers, PipelineStageFlags SourceStages) GetBarriers(AccessFlags access, PipelineStageFlags stage, SubresourceRange? range, bool guest = false,
        DepthAspectUse depth = default)
    {
        List<ImageMemoryBarrier2>? barriers = null;
        PipelineStageFlags sourceStages = 0;
        PipelineStageFlags keptStages = 0;
        AccessFlags keptAccess = 0;
        if ((access & (WriteAccess | AccessFlags.ColorAttachmentWriteBit | AccessFlags.DepthStencilAttachmentWriteBit)) != 0)
        {
            // Any GPU write, the guest upload included, leaves contents the piece hashes do not describe.
            _guestPieceHashes = null;
            SyncedColor = null;
        }

        if (range is { } && Description.IsVolume)
        {
            range = range.Value with { BaseLayer = 0, LayerCount = 1 };
        }

        // Barriers name host levels; the guest's levels past the host mip chain map to the last host level.
        var levels = Backing.MipLevels;
        var guestLevels = Description.Resources.Levels;
        if (range is { } requested && levels != 0 && levels < guestLevels && requested.LevelCount != 0 &&
            requested.BaseLevel < guestLevels && requested.LevelCount <= guestLevels - requested.BaseLevel &&
            requested.BaseLevel + requested.LevelCount > levels)
        {
            range = requested.BaseLevel >= levels
                ? requested with { BaseLevel = levels - 1, LevelCount = 1 }
                : requested with { LevelCount = levels - requested.BaseLevel };
        }
        var layers = Description.Resources.Layers;
        var partial = range is { } window &&
                      (window.BaseLevel != 0 || window.LevelCount != levels || window.BaseLayer != 0 || window.LayerCount != layers);
        var states = Backing.SubresourceStates;
        // an access that does not name its aspects, or not of the whole image,
        // makes the state forget them; one that names them decides by them on a named state.
        var whole = !partial && states is null;
        var named = depth.Known && whole && DepthAspectRule.Names(access);
        if (Backing.State.AspectsKnown && !named)
        {
            Backing.State = Backing.State.WithoutAspects();
        }
        else if (named && DepthAspectRule.Decides(Backing.State, access))
        {
            var current = Backing.State;
            if (!DepthAspectRule.Conflicts(current, depth))
            {
                Backing.State = DepthAspectRule.Join(current, access, stage, depth);
                ImageAccessState.BarriersElided.Increment();
                return (NoBarriers, sourceStages);
            }

            // Named aspects conflict: a barrier even where the access masks alone would take none.
            ImageAccessState.Barriers.Increment();
            Backing.State = DepthAspectRule.Begin(new ImageAccessState(stage, access, ReadyLayout, guest), depth);
            return (new List<ImageMemoryBarrier2> { MakeBarrier(current, access, 0, Vk.RemainingMipLevels, 0, Vk.RemainingArrayLayers) }, current.Stage);
        }

        // A valid slice of an already uniform sampled image has the same state before and after the read.
        if (partial && states is null && range is { } read &&
            read.LevelCount != 0 && read.BaseLevel < levels && read.LevelCount <= levels - read.BaseLevel &&
            read.LayerCount != 0 && read.BaseLayer < layers && read.LayerCount <= layers - read.BaseLayer &&
            access == AccessFlags.ShaderReadBit && Backing.State == new ImageAccessState(stage, access, ReadyLayout, guest))
        {
            return (NoBarriers, sourceStages);
        }
        if (partial || states != null)
        {
            if (states == null)
            {
                states = new List<ImageAccessState>((int)(levels * layers));
                for (var index = 0; index < levels * layers; index++)
                {
                    states.Add(Backing.State);
                }

                Backing.SubresourceStates = states;
            }

            var baseLevel = partial ? range!.Value.BaseLevel : 0;
            var levelCount = partial ? range!.Value.LevelCount : levels;
            var baseLayer = partial ? range!.Value.BaseLayer : 0;
            var layerCount = partial ? range!.Value.LayerCount : layers;
            for (var level = baseLevel; level < baseLevel + levelCount; level++)
            {
                for (var layer = baseLayer; layer < baseLayer + layerCount; layer++)
                {
                    var index = (int)(level * layers + layer);
                    if (index >= states.Count)
                    {
                        throw SubmissionScheduler.Fatal($"The subresource index is outside the image: level={level} layer={layer} levels={levels} layers={layers}.");
                    }

                    var state = states[index];
                    if (state.RepeatsGuestStorageAccess(access, guest))
                    {
                        ImageAccessState.BarriersElided.Increment();
                        states[index] = state with { Stage = state.Stage | stage };
                        keptStages |= state.Stage;
                        continue;
                    }

                    var repeatedWrite = (state.Access & WriteAccess) != 0;
                    if (state.Layout != ReadyLayout || state.Access != access || repeatedWrite)
                    {
                        if (state.ReadsAfterRead(access) || state.CoversRead(access, stage))
                        {
                            CountReadAfterRead(in state, access);
                            states[index] = state with { Stage = state.Stage | stage, Access = state.Access | access };
                            keptStages |= state.Stage;
                            keptAccess |= state.Access;
                            continue;
                        }

                        (barriers ??= []).Add(MakeBarrier(state, access, level, 1, layer, 1));
                        ImageAccessState.Barriers.Increment();
                        sourceStages |= state.Stage;
                        states[index] = new ImageAccessState(stage, access, ReadyLayout, guest);
                    }
                    else if (state.Stage != stage)
                    {
                        states[index] = state with { Stage = state.Stage | stage };
                        keptStages |= state.Stage;
                    }
                }
            }

            if (!partial)
            {
                Backing.SubresourceStates = null;
            }
        }
        else
        {
            var state = Backing.State;
            if (state.RepeatsGuestStorageAccess(access, guest))
            {
                ImageAccessState.BarriersElided.Increment();
                Backing.State = state with { Stage = state.Stage | stage };
                return (NoBarriers, sourceStages);
            }

            var repeatedWrite = (state.Access & WriteAccess) != 0;
            if (state.Layout == ReadyLayout && state.Access == access && !repeatedWrite)
            {
                if (state.Stage != stage) Backing.State = state with { Stage = state.Stage | stage };
                return (NoBarriers, sourceStages);
            }

            if (state.ReadsAfterRead(access) || state.CoversRead(access, stage))
            {
                CountReadAfterRead(in state, access);
                Backing.State = state with { Stage = state.Stage | stage, Access = state.Access | access };
                return (NoBarriers, sourceStages);
            }

            (barriers ??= []).Add(MakeBarrier(state, access, 0, Vk.RemainingMipLevels, 0, Vk.RemainingArrayLayers));
            ImageAccessState.Barriers.Increment();
            sourceStages |= state.Stage;
        }

        Backing.State = new ImageAccessState(stage | keptStages, access | keptAccess, ReadyLayout, guest);
        // the whole-image barrier above starts the named aspects afresh.
        if (named)
        {
            Backing.State = DepthAspectRule.Begin(Backing.State, depth);
        }

        return (barriers ?? NoBarriers, sourceStages);
    }

    private static void CountReadAfterRead(in ImageAccessState state, AccessFlags access)
    {
        ImageAccessState.BarriersElided.Increment();
        if (GpuSyncProfile.Enabled)
        {
            BarrierTally.CountAvoidableImageBarrier(in state, access);
        }
    }

    public void Transition(AccessFlags access, SubresourceRange? range, CommandBuffer command, bool guest = false, DepthAspectUse depth = default)
    {
        PipelineStageFlags stage = 0;
        if ((access & TransferAccess) != 0)
        {
            stage |= PipelineStageFlags.TransferBit;
        }

        if (access == 0 || (access & ~TransferAccess) != 0)
        {
            stage |= PipelineStageFlags.AllGraphicsBit | PipelineStageFlags.ComputeShaderBit;
        }

        var (barriers, sourceStages) = GetBarriers(access, stage, range, guest, depth);
        if (barriers.Count == 0)
        {
            return;
        }

        // The bindless heap reads in these states itself, so an upload that ends in one is no change for it.
        if (access is not (AccessFlags.ShaderReadBit or ReadyAccess))
        {
            HeapChanged?.Invoke(this);
        }

        // Attachment accesses inside one rendering scope are already ordered by rasterization
        // order, so a barrier that only repeats an attachment write in the same layout matters
        // only to what runs after the scope; it waits for the scope to end instead of ending it.
        if (OnlyRepeatsAttachmentAccess(barriers) &&
            _scheduler.TryDeferUntilRenderingEnds(sourceStages == 0 ? PipelineStageFlags.TopOfPipeBit : sourceStages, stage, barriers))
        {
            return;
        }

        _scheduler.EndRendering(ScopeBreak.Image);
        RecordBarriers(command, sourceStages, stage, null, barriers);
    }

    private const AccessFlags2 AttachmentAccess =
        AccessFlags2.ColorAttachmentReadBit | AccessFlags2.ColorAttachmentWriteBit |
        AccessFlags2.DepthStencilAttachmentReadBit | AccessFlags2.DepthStencilAttachmentWriteBit;

    internal static bool OnlyRepeatsAttachmentAccess(List<ImageMemoryBarrier2> barriers)
    {
        foreach (var barrier in barriers)
        {
            if (barrier.OldLayout != barrier.NewLayout ||
                barrier.SrcAccessMask == 0 ||
                (barrier.SrcAccessMask & ~AttachmentAccess) != 0 ||
                (barrier.DstAccessMask & ~AttachmentAccess) != 0)
            {
                return false;
            }
        }

        return true;
    }

    private void RecordBarriers(CommandBuffer command, PipelineStageFlags sourceStages, PipelineStageFlags destinationStages, BufferMemoryBarrier2* bufferBarrier, List<ImageMemoryBarrier2> imageBarriers)
    {
        var images = imageBarriers.ToArray();
        fixed (ImageMemoryBarrier2* imagePointer = images)
        {
            VulkanSynchronization.PipelineBarrier(_device.Vk,
                command, sourceStages == 0 ? PipelineStageFlags.TopOfPipeBit : sourceStages, destinationStages, DependencyFlags.ByRegionBit,
                0, null, bufferBarrier == null ? 0u : 1u, bufferBarrier, (uint)images.Length, imagePointer, BarrierSource.Image);
        }
    }

    private static BufferMemoryBarrier2 BufferBarrier(VkBuffer buffer, ulong offset, ulong size, AccessFlags source, AccessFlags destination) => new()
    {
        SType = StructureType.BufferMemoryBarrier2,
        SrcAccessMask = VulkanSynchronization.Access(source),
        DstAccessMask = VulkanSynchronization.Access(destination),
        SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
        DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
        Buffer = buffer,
        Offset = offset,
        Size = size,
    };

    private CommandBuffer BeginTransfer(ReadOnlySpan<BufferImageCopy> copies, VkBuffer buffer, ulong size)
    {
        if (copies.IsEmpty || buffer.Handle == 0 || size == 0)
        {
            throw SubmissionScheduler.Fatal($"The image transfer needs copy regions, a buffer and a size: regions={copies.Length} size={size}.");
        }

        _scheduler.EndRendering();
        return new CommandBuffer(_scheduler.Current.Handle);
    }

    private BufferImageCopy[]? SanitizeUploadCopies(ReadOnlySpan<BufferImageCopy> copies)
    {
        BufferImageCopy[]? sanitized = null;
        for (var index = 0; index < copies.Length; index++)
        {
            var copy = copies[index];
            var mip = (int)copy.ImageSubresource.MipLevel;
            var width = Math.Max(Backing.Extent.Width >> mip, 1u);
            var height = Math.Max(Backing.Extent.Height >> mip, 1u);
            var depth = Backing.ImageType == ImageType.Type3D
                ? Math.Max(Backing.Extent.Depth >> mip, 1u)
                : 1u;
            if (copy.ImageOffset.X < 0 || copy.ImageOffset.Y < 0 || copy.ImageOffset.Z < 0 ||
                (uint)copy.ImageOffset.X >= width || (uint)copy.ImageOffset.Y >= height ||
                (uint)copy.ImageOffset.Z >= depth)
            {
                throw SubmissionScheduler.Fatal(
                    $"The image upload offset is outside the backing image: mip={mip} " +
                    $"offset={copy.ImageOffset.X},{copy.ImageOffset.Y},{copy.ImageOffset.Z} extent={width}x{height}x{depth}.");
            }

            var availableWidth = width - (uint)copy.ImageOffset.X;
            var availableHeight = height - (uint)copy.ImageOffset.Y;
            var availableDepth = depth - (uint)copy.ImageOffset.Z;
            var clamped = new Extent3D(
                Math.Min(copy.ImageExtent.Width, availableWidth),
                Math.Min(copy.ImageExtent.Height, availableHeight),
                Math.Min(copy.ImageExtent.Depth, availableDepth));
            if (clamped.Width == copy.ImageExtent.Width &&
                clamped.Height == copy.ImageExtent.Height &&
                clamped.Depth == copy.ImageExtent.Depth)
            {
                continue;
            }

            sanitized ??= copies.ToArray();
            sanitized[index].ImageExtent = clamped;
        }

        return sanitized;
    }

    public void UploadFromBuffer(ReadOnlySpan<BufferImageCopy> copies, VkBuffer buffer, ulong offset, ulong size)
    {
        var command = BeginTransfer(copies, buffer, size);
        var sanitized = SanitizeUploadCopies(copies);
        var uploadCopies = sanitized is null ? copies : sanitized.AsSpan();
        var bufferBarrier = BufferBarrier(buffer, offset, size, AccessFlags.MemoryWriteBit, AccessFlags.TransferReadBit);
        var (imageBarriers, sourceStages) = GetBarriers(AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, null);
        RecordBarriers(command, sourceStages | PipelineStageFlags.AllCommandsBit, PipelineStageFlags.TransferBit, &bufferBarrier, imageBarriers);
        fixed (BufferImageCopy* regions = uploadCopies)
        {
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _device.Vk.CmdCopyBufferToImage(command, buffer, Backing.Handle, ImageLayout.General, (uint)uploadCopies.Length, regions);
            }
        }

        bufferBarrier = BufferBarrier(buffer, offset, size, AccessFlags.TransferReadBit, MemoryAccess);
        VulkanSynchronization.PipelineBarrier(_device.Vk,command, PipelineStageFlags.TransferBit, PipelineStageFlags.AllCommandsBit, DependencyFlags.ByRegionBit, 0, null, 1, &bufferBarrier, 0, null);
        Transition(ReadyAccess, null, command);
    }

    // Gives every layer's depth the value. The stencil plane stays.
    internal void ClearDepth(float depth)
    {
        _scheduler.EndRendering();
        var command = new CommandBuffer(_scheduler.Current.Handle);
        Transition(AccessFlags.TransferWriteBit, null, command);
        var value = new ClearDepthStencilValue(depth, 0);
        var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, 0, Backing.Layers);
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            _device.Vk.CmdClearDepthStencilImage(command, Backing.Handle, ImageLayout.General, &value, 1, &range);
        }
    }

    // For a program that stores an upload's texels. EndTexelStores returns the image to the ready state, so this is no change for the bindless heap either.
    internal void BeginTexelStores(CommandBuffer command)
    {
        var (barriers, sourceStages) = GetBarriers(AccessFlags.ShaderWriteBit, PipelineStageFlags.ComputeShaderBit, null);
        RecordBarriers(command, sourceStages, PipelineStageFlags.ComputeShaderBit, null, barriers);
    }

    internal void EndTexelStores(CommandBuffer command) => Transition(ReadyAccess, null, command);

    public void DownloadToBuffer(ReadOnlySpan<BufferImageCopy> copies, VkBuffer buffer, ulong offset, ulong size, SubresourceRange? range = null)
    {
        var command = BeginTransfer(copies, buffer, size);
        var bufferBarrier = BufferBarrier(buffer, offset, size, MemoryAccess, AccessFlags.TransferWriteBit);
        var (imageBarriers, sourceStages) = GetBarriers(AccessFlags.TransferReadBit, PipelineStageFlags.TransferBit, range);
        RecordBarriers(command, sourceStages | PipelineStageFlags.AllCommandsBit, PipelineStageFlags.TransferBit, &bufferBarrier, imageBarriers);
        fixed (BufferImageCopy* regions = copies)
        {
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _device.Vk.CmdCopyImageToBuffer(command, Backing.Handle, ImageLayout.General, buffer, (uint)copies.Length, regions);
            }
        }

        bufferBarrier = BufferBarrier(buffer, offset, size, AccessFlags.TransferWriteBit, MemoryAccess);
        VulkanSynchronization.PipelineBarrier(_device.Vk,command, PipelineStageFlags.TransferBit, PipelineStageFlags.AllCommandsBit, DependencyFlags.ByRegionBit, 0, null, 1, &bufferBarrier, 0, null);
    }

    // The texels on a side of one block: 4 for the BC formats, 1 for the others.
    internal static uint CompressedBlockSide(Format format) =>
        format is >= Format.BC1RgbUnormBlock and <= Format.BC7SrgbBlock ? 4u : 1u;

    private static (uint SourceLayers, uint DestinationLayers) SanitizeCopyLayers(CachedImage source, CachedImage destination, uint depth)
    {
        var sourceType = source.Backing.ImageType;
        var destinationType = destination.Backing.ImageType;
        var sourceLayers = sourceType == ImageType.Type3D ? 1 : source.Backing.Layers;
        var destinationLayers = destinationType == ImageType.Type3D ? 1 : destination.Backing.Layers;
        if (sourceType == destinationType)
        {
            sourceLayers = destinationLayers = Math.Min(sourceLayers, destinationLayers);
        }
        else if (sourceType == ImageType.Type2D && destinationType == ImageType.Type3D)
        {
            // An array fills at most as many slices as it has layers, and a volume at most as many layers as it has
            // slices.
            sourceLayers = Math.Min(depth, source.Backing.Layers);
        }
        else if (sourceType == ImageType.Type3D && destinationType == ImageType.Type2D)
        {
            destinationLayers = Math.Min(depth, destination.Backing.Layers);
        }

        return (sourceLayers, destinationLayers);
    }

    // Copies every shared mip level of the source; stencil is never copied here.
    public void CopyFrom(CachedImage source)
    {
        if (source.Backing.Samples != Backing.Samples)
        {
            throw SubmissionScheduler.Fatal($"An image copy needs equal sample counts: source={source.Backing.Samples} destination={Backing.Samples}.");
        }

        _scheduler.EndRendering();
        var levels = Math.Min(source.Backing.MipLevels, Backing.MipLevels);
        var baseDepth = Backing.ImageType == ImageType.Type3D ? Backing.Extent.Depth : source.Backing.Extent.Depth;
        if (source.Backing.ImageType == ImageType.Type3D)
        {
            // A deeper destination has slices the source never had.
            baseDepth = Math.Min(baseDepth, source.Backing.Extent.Depth);
        }

        var sourceAspect = ViewFormatRules.FullAspects(source.Backing.Format) & ~ImageAspectFlags.StencilBit;
        var destinationAspect = ViewFormatRules.FullAspects(Backing.Format) & ~ImageAspectFlags.StencilBit;
        var copies = new ImageCopy[levels];
        var sourceBlock = CompressedBlockSide(source.Backing.Format);
        var destinationBlock = CompressedBlockSide(Backing.Format);
        for (uint level = 0; level < levels; level++)
        {
            // The region is the part both images have: a copy past the smaller one writes outside its memory (Little
            // Nightmares II recreates a 251x141x64 volume at 136x77x64 and lost the device here). The extent counts
            // source texels, so the destination's is scaled when one format is block-compressed and the other is not.
            // A partial block at the destination edge still consumes a whole uncompressed source texel.
            var width = Math.Min(Math.Max(source.Backing.Extent.Width >> (int)level, 1),
                (Math.Max(Backing.Extent.Width >> (int)level, 1) * sourceBlock + destinationBlock - 1) / destinationBlock);
            var height = Math.Min(Math.Max(source.Backing.Extent.Height >> (int)level, 1),
                (Math.Max(Backing.Extent.Height >> (int)level, 1) * sourceBlock + destinationBlock - 1) / destinationBlock);
            var depth = Math.Max(baseDepth >> (int)level, 1);
            var (sourceLayers, destinationLayers) = SanitizeCopyLayers(source, this, depth);
            var copy = new ImageCopy
            {
                SrcSubresource = new ImageSubresourceLayers(sourceAspect, level, 0, 1),
                DstSubresource = new ImageSubresourceLayers(destinationAspect, level, 0, 1),
            };
            if (source.Backing.ImageType == Backing.ImageType)
            {
                if (source.Backing.ImageType == ImageType.Type3D)
                {
                    copy.Extent = new Extent3D(width, height, depth);
                }
                else
                {
                    var layerCount = Math.Min(sourceLayers, destinationLayers);
                    copy.SrcSubresource.LayerCount = layerCount;
                    copy.DstSubresource.LayerCount = layerCount;
                    copy.Extent = new Extent3D(width, height, 1);
                }
            }
            else if (source.Backing.ImageType == ImageType.Type2D)
            {
                copy.SrcSubresource.LayerCount = sourceLayers;
                copy.Extent = new Extent3D(width, height, sourceLayers);
            }
            else
            {
                copy.DstSubresource.LayerCount = destinationLayers;
                copy.Extent = new Extent3D(width, height, destinationLayers);
            }

            copies[level] = copy;
        }

        if (copies.Length == 0)
        {
            return;
        }

        var command = new CommandBuffer(_scheduler.Current.Handle);
        source.Transition(AccessFlags.TransferReadBit, null, command);
        Transition(AccessFlags.TransferWriteBit, null, command);
        fixed (ImageCopy* regions = copies)
        {
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _device.Vk.CmdCopyImage(command, source.Backing.Handle, ImageLayout.General, Backing.Handle, ImageLayout.General, (uint)copies.Length, regions);
            }
        }

        Transition(ReadyAccess, null, command);
    }

    internal void CopyRowsFrom(CachedImage source, uint firstRow, uint rows)
    {
        _scheduler.EndRendering();
        var layers = new ImageSubresourceLayers(ViewFormatRules.FullAspects(Backing.Format), 0, 0, 1);
        var copy = new ImageCopy
        {
            SrcSubresource = layers,
            DstSubresource = layers,
            SrcOffset = new Offset3D(0, (int)firstRow, 0),
            DstOffset = new Offset3D(0, (int)firstRow, 0),
            Extent = new Extent3D(Backing.Extent.Width, rows, 1),
        };
        var command = new CommandBuffer(_scheduler.Current.Handle);
        source.Transition(AccessFlags.TransferReadBit, null, command);
        Transition(AccessFlags.TransferWriteBit, null, command);
        _device.Vk.CmdCopyImage(command, source.Backing.Handle, ImageLayout.General, Backing.Handle, ImageLayout.General, 1, &copy);
        if (firstRow + rows == Backing.Extent.Height) Transition(ReadyAccess, null, command);
    }

    // Resolves or copies one mip of the source into one mip of this single-sample image.
    public void ResolveFrom(CachedImage source, in SubresourceRange sourceRange, in SubresourceRange destinationRange)
    {
        if (Backing.Samples != 1 || source.Backing.ImageType != ImageType.Type2D || Backing.ImageType != ImageType.Type2D ||
            sourceRange.LevelCount != 1 || destinationRange.LevelCount != 1 ||
            sourceRange.BaseLevel >= source.Backing.MipLevels || destinationRange.BaseLevel >= Backing.MipLevels ||
            sourceRange.BaseLayer >= source.Backing.Layers || destinationRange.BaseLayer >= Backing.Layers)
        {
            throw SubmissionScheduler.Fatal(
                $"The resolve subresources are invalid: sourceMip={sourceRange.BaseLevel}+{sourceRange.LevelCount} sourceLayer={sourceRange.BaseLayer} destinationMip={destinationRange.BaseLevel}+{destinationRange.LevelCount} destinationLayer={destinationRange.BaseLayer} destinationSamples={Backing.Samples}.");
        }

        var layers = Math.Min(Math.Min(sourceRange.LayerCount, destinationRange.LayerCount), Math.Min(source.Backing.Layers - sourceRange.BaseLayer, Backing.Layers - destinationRange.BaseLayer));
        var sourceWidth = Math.Max(source.Backing.Extent.Width >> (int)sourceRange.BaseLevel, 1);
        var sourceHeight = Math.Max(source.Backing.Extent.Height >> (int)sourceRange.BaseLevel, 1);
        var destinationWidth = Math.Max(Backing.Extent.Width >> (int)destinationRange.BaseLevel, 1);
        var destinationHeight = Math.Max(Backing.Extent.Height >> (int)destinationRange.BaseLevel, 1);
        var copy = source.Backing.Samples == 1;
        var formatsAgree = copy ? ViewFormatRules.AreCompatible(source.Backing.Format, Backing.Format) : source.Backing.Format == Backing.Format;
        if (layers == 0 || Description.Extent.Width > sourceWidth || Description.Extent.Height > sourceHeight ||
            Description.Extent.Width > destinationWidth || Description.Extent.Height > destinationHeight || !formatsAgree)
        {
            throw SubmissionScheduler.Fatal(
                $"The resolve extent or formats do not agree: extent={Description.Extent.Width}x{Description.Extent.Height} source={sourceWidth}x{sourceHeight} destination={destinationWidth}x{destinationHeight} layers={layers} sourceFormat={(int)source.Backing.Format} destinationFormat={(int)Backing.Format}.");
        }

        var resolvedSource = sourceRange with { LayerCount = layers };
        var resolvedDestination = destinationRange with { LayerCount = layers };
        var extent = new Extent3D(Description.Extent.Width, Description.Extent.Height, 1);
        _scheduler.EndRendering();
        var command = new CommandBuffer(_scheduler.Current.Handle);
        source.Transition(AccessFlags.TransferReadBit, resolvedSource, command);
        Transition(AccessFlags.TransferWriteBit, resolvedDestination, command);
        var sourceLayers = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, resolvedSource.BaseLevel, resolvedSource.BaseLayer, layers);
        var destinationLayers = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, resolvedDestination.BaseLevel, resolvedDestination.BaseLayer, layers);
        if (copy)
        {
            var region = new ImageCopy { SrcSubresource = sourceLayers, DstSubresource = destinationLayers, Extent = extent };
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _device.Vk.CmdCopyImage(command, source.Backing.Handle, ImageLayout.General, Backing.Handle, ImageLayout.General, 1, &region);
            }
        }
        else
        {
            var region = new ImageResolve { SrcSubresource = sourceLayers, DstSubresource = destinationLayers, Extent = extent };
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _device.Vk.CmdResolveImage(command, source.Backing.Handle, ImageLayout.General, Backing.Handle, ImageLayout.General, 1, &region);
            }
        }
    }

    public void CopyDepthStencilFrom(CachedImage source, in SubresourceRange range, in Extent3D extent, ImageAspectFlags aspects)
    {
        var requested = aspects & (ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit);
        var available = ViewFormatRules.FullAspects(Backing.Format);
        if (requested == 0 || (requested & ~available) != 0 || source.Backing.Format != Backing.Format ||
            source.Backing.ImageType != ImageType.Type2D || Backing.ImageType != ImageType.Type2D ||
            source.Backing.Samples != Backing.Samples || range.LevelCount != 1 ||
            range.BaseLevel >= source.Backing.MipLevels || range.BaseLevel >= Backing.MipLevels ||
            range.BaseLayer >= source.Backing.Layers || range.BaseLayer >= Backing.Layers ||
            range.LayerCount == 0 || range.LayerCount > source.Backing.Layers - range.BaseLayer ||
            range.LayerCount > Backing.Layers - range.BaseLayer)
        {
            throw SubmissionScheduler.Fatal(
                $"The depth/stencil copy is invalid: aspects={(uint)aspects:X} format={(int)Backing.Format} sourceFormat={(int)source.Backing.Format} " +
                $"range={range.BaseLevel}+{range.LevelCount}/{range.BaseLayer}+{range.LayerCount} samples={source.Backing.Samples}->{Backing.Samples}.");
        }

        _scheduler.EndRendering();
        var command = new CommandBuffer(_scheduler.Current.Handle);
        source.Transition(AccessFlags.TransferReadBit, range, command);
        Transition(AccessFlags.TransferWriteBit, range, command);

        // One region for both planes: with a region for each, an NVIDIA driver splits the interleaved format and took 0.67 ms
        // instead of 0.04 ms for 1920x1080 (RTX 4070 Laptop).
        var layers = new ImageSubresourceLayers(requested, range.BaseLevel, range.BaseLayer, range.LayerCount);
        var region = new ImageCopy { SrcSubresource = layers, DstSubresource = layers, Extent = extent };
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            _device.Vk.CmdCopyImage(
                command,
                source.Backing.Handle,
                ImageLayout.General,
                Backing.Handle,
                ImageLayout.General,
                1,
                &region);
        }
    }

    public static uint CalculateRowsPerCopy(ulong rowSize, uint rows, ulong capacity)
    {
        if (rowSize == 0 || rows == 0 || rowSize > capacity)
        {
            return 0;
        }

        return (uint)Math.Min(rows, capacity / rowSize);
    }

    // A storage image holds the stencil bytes while the shader runs; the attachment stays the owner.
    // `width` x `height` is the storage view the shader binds, which can cover only the top-left
    // part of the attachment (a dynamic-resolution pass): the shader then sees that size.
    public CachedImage CreateStencilStorageImage(uint width, uint height)
    {
        if ((ViewFormatRules.FullAspects(Backing.Format) & ImageAspectFlags.StencilBit) == 0 ||
            Backing.ImageType != ImageType.Type2D || Backing.Samples != 1 || Backing.MipLevels != 1 ||
            width == 0 || height == 0 || width > Backing.Extent.Width || height > Backing.Extent.Height)
        {
            throw SubmissionScheduler.Fatal(
                $"Stencil storage needs a single-sample, single-level 2D stencil image covering the view: " +
                $"view={width}x{height} attachment={Backing.Extent.Width}x{Backing.Extent.Height} mips={Backing.MipLevels} samples={Backing.Samples}.");
        }

        if (_pool?.TakeStencilStorage(width, height, Backing.Layers) is { } completed)
        {
            return completed;
        }

        var description = ImageDescription.Create();
        description.PixelFormat = Format.R8Uint;
        description.GuestFormat = GuestPixelFormat.Bits8UInt;
        description.Extent = new Extent3D(width, height, 1);
        description.Resources = new SubresourceCount(1, Backing.Layers);
        description.Pitch = width;
        description.BytesPerBlock = 1;
        return new CachedImage(_device, _scheduler, _guestBacking, description, _pool);
    }

    // Called by the existing completion action, after all descriptors and both transfers have finished on the GPU.
    internal void RetireStencilStorage()
    {
        if (_pool is not null && _pool.TryReturnStencilStorage(this)) return;
        Dispose();
    }

    public void CopyStencilStorage(CachedImage storage, GpuBuffer buffer, bool writeBack)
    {
        if ((ViewFormatRules.FullAspects(Backing.Format) & ImageAspectFlags.StencilBit) == 0 ||
            Backing.ImageType != ImageType.Type2D || Backing.Samples != 1 || Backing.MipLevels != 1 ||
            storage.Backing.Format is not (Format.R8Uint or Format.R8Unorm) || storage.Backing.ImageType != ImageType.Type2D ||
            storage.Backing.Samples != 1 || storage.Backing.MipLevels != 1 || storage.Backing.Layers != Backing.Layers ||
            storage.Backing.Extent.Width > Backing.Extent.Width || storage.Backing.Extent.Height > Backing.Extent.Height)
        {
            throw SubmissionScheduler.Fatal("The stencil storage image does not match its attachment.");
        }

        // Only the storage's region moves: the rest of the plane keeps its stencil values.
        if (writeBack)
            CopyThroughBuffer(storage, buffer, ImageAspectFlags.ColorBit, ImageAspectFlags.StencilBit);
        else
            storage.CopyThroughBuffer(this, buffer, ImageAspectFlags.StencilBit, ImageAspectFlags.ColorBit);
    }

    // Reinterprets the source through a staging buffer, one row band at a time.
    public void CopyThroughBuffer(CachedImage source, GpuBuffer buffer) =>
        CopyThroughBuffer(source, buffer, ViewFormatRules.FullAspects(source.Backing.Format) & ~ImageAspectFlags.StencilBit,
            ViewFormatRules.FullAspects(Backing.Format) & ~ImageAspectFlags.StencilBit);

    private void CopyThroughBuffer(CachedImage source, GpuBuffer buffer, ImageAspectFlags sourceAspect, ImageAspectFlags destinationAspect)
    {
        if (buffer.Handle.Handle == 0 || source.Backing.Samples != 1 || Backing.Samples != 1)
        {
            throw SubmissionScheduler.Fatal($"A copy through a buffer needs single-sample images and a buffer: sourceSamples={source.Backing.Samples} destinationSamples={Backing.Samples}.");
        }

        _scheduler.EndRendering();
        var levels = Math.Min(source.Backing.MipLevels, Backing.MipLevels);
        var sourceBytes = sourceAspect == ImageAspectFlags.StencilBit ? 1u :
            DepthFormatRule.AspectTransferBytes(source.Backing.Format) is var sourceTransfer && sourceTransfer != 0 ? sourceTransfer : source.Description.BytesPerBlock;
        var destinationBytes = destinationAspect == ImageAspectFlags.StencilBit ? 1u :
            DepthFormatRule.AspectTransferBytes(Backing.Format) is var destinationTransfer && destinationTransfer != 0 ? destinationTransfer : Description.BytesPerBlock;
        var sourceBlock = source.Description.IsBlock ? 4u : 1u;
        var destinationBlock = Description.IsBlock ? 4u : 1u;
        if (levels == 0 || sourceBytes == 0 || sourceBytes != destinationBytes || sourceBlock != destinationBlock)
        {
            throw SubmissionScheduler.Fatal($"The images cannot be copied through a buffer: levels={levels} sourceBytes={sourceBytes} destinationBytes={destinationBytes} sourceBlock={sourceBlock} destinationBlock={destinationBlock}.");
        }

        var command = new CommandBuffer(_scheduler.Current.Handle);
        source.Transition(AccessFlags.TransferReadBit, null, command);
        Transition(AccessFlags.TransferWriteBit, null, command);
        for (uint level = 0; level < levels; level++)
        {
            // The copy covers the region both images have, from their top-left corner.
            var width = Math.Max(Math.Min(source.Backing.Extent.Width, Backing.Extent.Width) >> (int)level, 1);
            var height = Math.Max(Math.Min(source.Backing.Extent.Height, Backing.Extent.Height) >> (int)level, 1);
            var sourceDepth = source.Backing.ImageType == ImageType.Type3D ? Math.Max(source.Backing.Extent.Depth >> (int)level, 1) : source.Backing.Layers;
            var destinationDepth = Backing.ImageType == ImageType.Type3D ? Math.Max(Backing.Extent.Depth >> (int)level, 1) : Backing.Layers;
            var slices = Math.Min(sourceDepth, destinationDepth);
            var blockRows = (height + sourceBlock - 1) / sourceBlock;
            var rowSize = (ulong)((width + sourceBlock - 1) / sourceBlock) * sourceBytes;
            var rowsPerCopy = CalculateRowsPerCopy(rowSize, blockRows, buffer.Size);
            if (slices == 0 || rowsPerCopy == 0)
            {
                throw SubmissionScheduler.Fatal($"The staging buffer cannot hold one row of the image: level={level} rowSize={rowSize} capacity={buffer.Size}.");
            }

            for (uint slice = 0; slice < slices; slice++)
            {
                for (uint blockRow = 0; blockRow < blockRows; blockRow += rowsPerCopy)
                {
                    var copyRows = Math.Min(rowsPerCopy, blockRows - blockRow);
                    var y = blockRow * sourceBlock;
                    var copyHeight = Math.Min(copyRows * sourceBlock, height - y);
                    var copySize = rowSize * copyRows;
                    var sourceCopy = new BufferImageCopy
                    {
                        ImageSubresource = new ImageSubresourceLayers(sourceAspect, level, source.Backing.ImageType == ImageType.Type3D ? 0 : slice, 1),
                        ImageOffset = new Offset3D(0, (int)y, source.Backing.ImageType == ImageType.Type3D ? (int)slice : 0),
                        ImageExtent = new Extent3D(width, copyHeight, 1),
                    };
                    var destinationCopy = sourceCopy;
                    destinationCopy.ImageSubresource = new ImageSubresourceLayers(destinationAspect, level, Backing.ImageType == ImageType.Type3D ? 0 : slice, 1);
                    destinationCopy.ImageOffset.Z = Backing.ImageType == ImageType.Type3D ? (int)slice : 0;
                    var barrier = BufferBarrier(buffer.Handle, 0, copySize, AccessFlags.TransferReadBit, AccessFlags.TransferWriteBit);
                    VulkanSynchronization.PipelineBarrier(_device.Vk,command, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, DependencyFlags.ByRegionBit, 0, null, 1, &barrier, 0, null);
                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                    {
                        _device.Vk.CmdCopyImageToBuffer(command, source.Backing.Handle, ImageLayout.General, buffer.Handle, 1, &sourceCopy);
                    }
                    barrier = BufferBarrier(buffer.Handle, 0, copySize, AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
                    VulkanSynchronization.PipelineBarrier(_device.Vk,command, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, DependencyFlags.ByRegionBit, 0, null, 1, &barrier, 0, null);
                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                    {
                        _device.Vk.CmdCopyBufferToImage(command, buffer.Handle, Backing.Handle, ImageLayout.General, 1, &destinationCopy);
                    }
                }
            }
        }

        Transition(ReadyAccess, null, command);
    }

    // Copies a whole standalone image into one mip and layer of this image.
    public void CopyMipFrom(CachedImage source, uint mip, uint layer)
    {
        if (source.Backing.Samples != Backing.Samples || mip >= Backing.MipLevels || layer >= Backing.Layers)
        {
            throw SubmissionScheduler.Fatal($"The mip copy target is invalid: mip={mip} layer={layer} levels={Backing.MipLevels} layers={Backing.Layers} sourceSamples={source.Backing.Samples} destinationSamples={Backing.Samples}.");
        }

        _scheduler.EndRendering();
        var width = Math.Max(Backing.Extent.Width >> (int)mip, 1);
        var height = Math.Max(Backing.Extent.Height >> (int)mip, 1);
        var depth = Math.Max(Backing.Extent.Depth >> (int)mip, 1);
        // An uncompressed image of a compressed level's blocks (ImageDescription.ViewsBlocksOf) matches it in blocks. Vulkan
        // measures a copy between the two classes in the source's texels.
        var blockView = Description.IsBlock != source.Description.IsBlock;
        var shift = blockView && Description.IsBlock ? 2 : 0;
        var sourceShift = blockView && source.Description.IsBlock ? 2 : 0;
        if ((width + (1u << shift) - 1) >> shift != (source.Backing.Extent.Width + (1u << sourceShift) - 1) >> sourceShift ||
            (height + (1u << shift) - 1) >> shift != (source.Backing.Extent.Height + (1u << sourceShift) - 1) >> sourceShift)
        {
            throw SubmissionScheduler.Fatal($"The mip copy source extent does not match the target mip: source={source.Backing.Extent.Width}x{source.Backing.Extent.Height} mip={width}x{height}.");
        }

        var (sourceLayers, destinationLayers) = SanitizeCopyLayers(source, this, depth);
        var aspects = ViewFormatRules.FullAspects(source.Backing.Format);
        if (aspects != ViewFormatRules.FullAspects(Backing.Format))
        {
            throw SubmissionScheduler.Fatal($"The mip copy aspects differ: source=0x{(uint)aspects:x} destination=0x{(uint)ViewFormatRules.FullAspects(Backing.Format):x}.");
        }

        var copies = stackalloc ImageCopy[2];
        uint copyCount = 0;
        foreach (var aspect in new[] { ImageAspectFlags.ColorBit, ImageAspectFlags.DepthBit, ImageAspectFlags.StencilBit })
        {
            if ((aspects & aspect) == 0)
            {
                continue;
            }

            copies[copyCount++] = new ImageCopy
            {
                SrcSubresource = new ImageSubresourceLayers(aspect, 0, 0, sourceLayers),
                DstSubresource = new ImageSubresourceLayers(aspect, mip, layer, destinationLayers),
                Extent = blockView ? new Extent3D(source.Backing.Extent.Width, source.Backing.Extent.Height, depth) : new Extent3D(width, height, depth),
            };
        }

        var command = new CommandBuffer(_scheduler.Current.Handle);
        Transition(AccessFlags.TransferWriteBit, null, command);
        source.Transition(AccessFlags.TransferReadBit, null, command);
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            _device.Vk.CmdCopyImage(command, source.Backing.Handle, ImageLayout.General, Backing.Handle, ImageLayout.General, copyCount, copies);
        }
        Transition(ReadyAccess, null, command);
    }

    // Copies a rectangle of the source's first mip into one mip of one layer of this image, at its origin.
    public void CopyRegionFrom(CachedImage source, uint sourceX, uint sourceY, uint mip, uint layer, uint width, uint height)
    {
        if (mip >= Backing.MipLevels || layer >= Backing.Layers ||
            sourceX + width > source.Backing.Extent.Width || sourceY + height > source.Backing.Extent.Height)
        {
            throw SubmissionScheduler.Fatal(
                $"The region copy is out of range: mip={mip} levels={Backing.MipLevels} layer={layer} layers={Backing.Layers} region={sourceX},{sourceY} {width}x{height} " +
                $"source={source.Backing.Extent.Width}x{source.Backing.Extent.Height}.");
        }

        _scheduler.EndRendering();
        var copy = new ImageCopy
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            SrcOffset = new Offset3D((int)sourceX, (int)sourceY, 0),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, mip, layer, 1),
            Extent = new Extent3D(width, height, 1),
        };
        var command = new CommandBuffer(_scheduler.Current.Handle);
        Transition(AccessFlags.TransferWriteBit, null, command);
        source.Transition(AccessFlags.TransferReadBit, null, command);
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            _device.Vk.CmdCopyImage(command, source.Backing.Handle, ImageLayout.General, Backing.Handle, ImageLayout.General, 1, &copy);
        }
        Transition(ReadyAccess, null, command);
        source.Transition(ReadyAccess, null, command);
    }
}
