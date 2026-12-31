// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Vulkan;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Gpu.Images;

public readonly record struct TilerBufferSpan(VkBuffer Buffer, ulong Offset, ulong Size);

public enum ColorChannelSwap
{
    None,
    SwapBgra16,
}

// What one HTile generation dispatch reads and compares against (TilerShaders.CreateHtileGeneration).
public struct HtileGenerationLayout
{
    public uint Width;
    public uint Height;
    public uint Slice;
    public uint ClearDepthStored;
    public uint ClearStencil;
    public uint ClearQuantized;
}

public struct DepthConversionLayout
{
    public uint Width;
    public uint Height;
    public uint Layers;
    public ulong SourceRowStride;
    public ulong TargetRowStride;
    public ulong SourceSliceStride;
    public ulong TargetSliceStride;
}

// The 16 dwords every tiler shader reads, as a uniform block or as push constants.
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct TileTransferArguments
{
    public uint SourceBase;
    public uint DestinationBase;
    public uint Width;
    public uint Height;
    public uint Depth;
    public uint SurfaceZ;
    public uint PitchBytes;
    public uint SliceBytes;
    public uint BlocksPerRow;
    public uint BlocksPerSlice;
    public uint TailX;
    public uint TailY;
    public uint Tail;
    public uint PipeBankXor;
    // Nonzero: a detile reads every 256-byte block of the tiled source as its first element (DCC key 0x10).
    public uint ExpandBlocks;
    public uint OriginY;

    public const uint Size = 64;
}

// Runs the tiling, detiling, depth conversion and channel swap compute passes.
public sealed unsafe class GpuTiler : IDisposable
{
    private const uint KindCount = 15;
    private const uint ElementSizeCount = 5;
    private const uint DirectionCount = 2;
    private const uint PipelineCount = KindCount * ElementSizeCount * DirectionCount;
    private const uint LinearSideCount = 4;
    private const uint SetsPerPool = 256;

    private struct TransferDispatch
    {
        public TileTransferArguments Arguments;
        public uint PipelineSlot;
        public uint ImageLevel;
        public VkBuffer ArgumentsBuffer;
        public ulong ArgumentsOffset;
    }

    private readonly record struct StorageBinding(DescriptorBufferInfo Info, uint Base);

    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    private readonly Func<ulong, GpuRingBuffer> _getStream;
    private readonly TickDescriptorPools _pools;
    private readonly Pipeline[] _pipelines = new Pipeline[LinearSideCount * PipelineCount];
    private DescriptorSetLayout _descriptorLayout;
    private PipelineLayout _pipelineLayout;
    private Pipeline _d16ToD24;
    private Pipeline _d16ToD32;
    private Pipeline _sampleD24;
    private Pipeline _sampleD32;
    private Pipeline _swapBgra16;
    private readonly Pipeline[] _htilePipelines = new Pipeline[6];

    public GpuTiler(GpuDeviceInfo device, SubmissionScheduler scheduler, GpuRingBuffer stream)
        : this(device, scheduler, _ => stream) { }

    internal GpuTiler(GpuDeviceInfo device, SubmissionScheduler scheduler, Func<ulong, GpuRingBuffer> getStream)
    {
        _device = device;
        _scheduler = scheduler;
        _getStream = getStream;
        var vk = device.Vk;
        var bindings = stackalloc DescriptorSetLayoutBinding[6];
        for (uint index = 0; index < 2; index++)
        {
            bindings[index] = new DescriptorSetLayoutBinding(index, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
        }

        bindings[2] = new DescriptorSetLayoutBinding(2, DescriptorType.UniformBuffer, 1, ShaderStageFlags.ComputeBit);
        bindings[3] = new DescriptorSetLayoutBinding(3, DescriptorType.SampledImage, 1, ShaderStageFlags.ComputeBit);
        bindings[4] = new DescriptorSetLayoutBinding(4, DescriptorType.SampledImage, 1, ShaderStageFlags.ComputeBit);
        bindings[5] = new DescriptorSetLayoutBinding(5, DescriptorType.StorageImage, 1, ShaderStageFlags.ComputeBit);
        var layoutInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 6,
            PBindings = bindings,
        };
        RequireSuccess(vk.CreateDescriptorSetLayout(device.Device, &layoutInfo, null, out _descriptorLayout), "vkCreateDescriptorSetLayout(tiler)");
        var pushRange = new PushConstantRange(ShaderStageFlags.ComputeBit, 0, TileTransferArguments.Size);
        fixed (DescriptorSetLayout* layout = &_descriptorLayout)
        {
            var pipelineLayoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 1,
                PSetLayouts = layout,
                PushConstantRangeCount = 1,
                PPushConstantRanges = &pushRange,
            };
            RequireSuccess(vk.CreatePipelineLayout(device.Device, &pipelineLayoutInfo, null, out _pipelineLayout), "vkCreatePipelineLayout(tiler)");
        }

        _pools = new TickDescriptorPools(device, scheduler,
        [
            new DescriptorPoolSize(DescriptorType.StorageBuffer, 2 * SetsPerPool),
            new DescriptorPoolSize(DescriptorType.UniformBuffer, SetsPerPool),
            new DescriptorPoolSize(DescriptorType.SampledImage, 2 * SetsPerPool),
            new DescriptorPoolSize(DescriptorType.StorageImage, SetsPerPool),
        ], SetsPerPool);
    }

    public void Dispose()
    {
        var vk = _device.Vk;
        foreach (var pipeline in _pipelines)
        {
            DestroyPipeline(pipeline);
        }

        DestroyPipeline(_d16ToD24);
        DestroyPipeline(_d16ToD32);
        DestroyPipeline(_sampleD24);
        DestroyPipeline(_sampleD32);
        DestroyPipeline(_swapBgra16);
        foreach (var pipeline in _htilePipelines)
        {
            DestroyPipeline(pipeline);
        }

        _pools.Dispose();
        lock (_scratchGate)
        {
            _scratchDisposed = true;
            foreach (var pooled in _scratchPool.Values)
            {
                foreach (var (buffer, _) in pooled)
                {
                    buffer.Dispose();
                }
            }

            _scratchPool.Clear();
            _scratchPooledBytes = 0;
            RetireTransferScratch();
            while (_scratchInUse.Count != 0)
            {
                _scratchInUse.Dequeue().Buffer.Dispose();
            }
        }

        vk.DestroyPipelineLayout(_device.Device, _pipelineLayout, null);
        vk.DestroyDescriptorSetLayout(_device.Device, _descriptorLayout, null);
        _pipelineLayout = default;
        _descriptorLayout = default;
    }

    private void DestroyPipeline(Pipeline pipeline)
    {
        if (pipeline.Handle != 0)
        {
            _device.Vk.DestroyPipeline(_device.Device, pipeline, null);
        }
    }

    private static void RequireSuccess(Result result, string operation)
    {
        if (result != Result.Success)
        {
            throw SubmissionScheduler.Fatal($"{operation} failed: result={result}.");
        }
    }

    private ulong StorageAlignment => Math.Max(_device.MinStorageBufferOffsetAlignment, 4);

    // Image uploads and downloads that tile or swap need a scratch every time, several
    // per frame; creating and allocating a Vulkan buffer each time cost ~4 ms per frame.
    // Scratches are pooled by power-of-two capacity and return to the pool when their tick
    // completes, so the GPU is done with them before anyone else records into them.
    private const int ScratchMinimumShift = 16;
    private const int ScratchBuffersPerSize = 8;
    private const ulong ScratchPoolBudget = 512UL << 20;
    private readonly object _scratchGate = new();
    private readonly Dictionary<int, List<(GpuBuffer Buffer, long ReturnedAt)>> _scratchPool = new();
    private ulong _scratchPooledBytes;

    // Scratches out of the pool wait for their tick to complete, so a burst of tiled uploads (a bindless heap seen
    // for the first time: ten thousand textures) held all their scratches at once: gigabytes of VRAM. Submitting
    // the tick alone does not bound them, as the recording runs ahead of the GPU. Past this many bytes in flight,
    // the image cache submits the tick between two uploads and waits for the oldest ticks until half are free.
    private const ulong ScratchInFlightBudget = 1UL << 30;
    // The tiler reclaims its own scratches by tick instead of through completion actions: those wait for every render
    // slice cut so far to join, so a burst inside one slice kept them all, and running the scheduler's other actions
    // from the middle of an upload re-enters locks the upload holds.
    private ulong _scratchInFlightBytes;
    // By the tick of their last use: the shared scratch of the transfers joins them long after it.
    private readonly PriorityQueue<(int Shift, GpuBuffer Buffer), ulong> _scratchInUse = new();
    // An immediate transfer records its last read of the scratch before the next one asks for a scratch, and its first write
    // behind a barrier that waits for every earlier command of the queue (CachedImage.DownloadToBuffer, Record). The scheduler
    // submits its command buffers in the order they are recorded, so one scratch, the largest asked for, serves all of these
    // transfers, whichever command buffers they are in. Tick is that of its last use.
    private (ulong Tick, int Shift, GpuBuffer? Buffer) _transferScratch;

    // Called between two uploads, when no scratch of the tick being recorded is still waiting to be read.
    public void RelieveScratchPressure()
    {
        bool currentHoldsScratch;
        lock (_scratchGate)
        {
            if (_scratchInFlightBytes <= ScratchInFlightBudget)
            {
                return;
            }

        }

        ReclaimScratch(_scheduler.RefreshCompletedTick());
        lock (_scratchGate)
        {
            if (_scratchInFlightBytes <= ScratchInFlightBudget)
            {
                return;
            }

            currentHoldsScratch = _scratchInUse.UnorderedItems.Any(scratch => scratch.Priority == _scheduler.CurrentTick);
        }

        if (!_scheduler.Active || _scheduler.InsideTickCallback || SubmissionScheduler.ReadOnlyThread)
        {
            return;
        }

        if (currentHoldsScratch)
        {
            _scheduler.Flush();
        }

        for (;;)
        {
            ReclaimScratch(_scheduler.RefreshCompletedTick());
            ulong oldest;
            lock (_scratchGate)
            {
                if (_scratchInFlightBytes <= ScratchInFlightBudget / 2 || !_scratchInUse.TryPeek(out _, out oldest))
                {
                    return;
                }
            }

            if (oldest >= _scheduler.CurrentTick)
            {
                return;
            }

            _scheduler.Wait(oldest);
        }
    }

    private void ReclaimScratch(ulong completed)
    {
        List<(int Shift, GpuBuffer Buffer)>? done = null;
        lock (_scratchGate)
        {
            while (_scratchInUse.TryPeek(out _, out var tick) && tick <= completed)
            {
                (done ??= []).Add(_scratchInUse.Dequeue());
            }
        }

        if (done is null) return;
        foreach (var scratch in done)
        {
            ReturnScratch(scratch.Shift, scratch.Buffer);
        }
    }

    // The scratch stays alive through the current tick; the caller sees exactly `size` bytes.
    private TilerBufferSpan AllocateScratch(ulong size, bool immediate = false)
    {
        if (size == 0)
        {
            throw SubmissionScheduler.Fatal("The tiler scratch size is zero.");
        }

        var tick = _scheduler.CurrentTick;
        if (immediate)
        {
            lock (_scratchGate)
            {
                if (_transferScratch.Buffer is { } shared && size <= shared.Size)
                {
                    _transferScratch.Tick = tick;
                    shared.Residency?.Use(GpuResidency.Role.Scratch);
                    return new TilerBufferSpan(shared.Handle, 0, size);
                }
            }
        }

        var shift = Math.Max(ScratchMinimumShift, 64 - BitOperations.LeadingZeroCount(size - 1));
        ReclaimScratch(_scheduler.CompletedTick);
        GpuBuffer? buffer = null;
        lock (_scratchGate)
        {
            if (_scratchPool.TryGetValue(shift, out var pooled) && pooled.Count != 0)
            {
                buffer = pooled[^1].Buffer;
                pooled.RemoveAt(pooled.Count - 1);
                _scratchPooledBytes -= buffer.Size;
            }
        }

        if (buffer is null)
        {
            // An idle one of another size goes for it before the device runs out of allocations.
            if (AllocationsRunShort) TrimIdleScratch(null, ulong.MaxValue, long.MaxValue, 1);
            buffer = new GpuBuffer(_device, _scheduler, GpuBufferUsage.DeviceLocal, 0,
                BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferSrcBit | BufferUsageFlags.TransferDstBit,
                shift >= 63 ? size : 1UL << shift);
        }

        buffer.Residency?.Use(GpuResidency.Role.Scratch);
        lock (_scratchGate)
        {
            _scratchInFlightBytes += buffer.Size;
            if (immediate)
            {
                RetireTransferScratch();
                _transferScratch = (tick, shift, buffer);
            }
            else
            {
                _scratchInUse.Enqueue((shift, buffer), tick);
            }
        }

        return new TilerBufferSpan(buffer.Handle, 0, size);
    }

    // The scratch goes back to the pool once its last use completes. The caller holds the gate.
    private void RetireTransferScratch()
    {
        if (_transferScratch is (var tick, var shift, { } buffer))
        {
            _scratchInUse.Enqueue((shift, buffer), tick);
            _transferScratch = default;
        }
    }

    // Each scratch is a device allocation of its own, and many devices allow only 4096 of these.
    private bool AllocationsRunShort => _device.LiveAllocations >= _device.MaxMemoryAllocationCount / 4 * 3;

    private void ReturnScratch(int shift, GpuBuffer buffer)
    {
        lock (_scratchGate)
        {
            _scratchInFlightBytes -= Math.Min(_scratchInFlightBytes, buffer.Size);

            if (!_scratchDisposed && _scratchPooledBytes + buffer.Size <= ScratchPoolBudget)
            {
                if (!_scratchPool.TryGetValue(shift, out var pooled))
                {
                    pooled = [];
                    _scratchPool[shift] = pooled;
                }

                // A few of each size stay then.
                if (pooled.Count < ScratchBuffersPerSize || !AllocationsRunShort)
                {
                    pooled.Add((buffer, Environment.TickCount64));
                    _scratchPooledBytes += buffer.Size;
                    return;
                }
            }
        }

        buffer.Dispose();
    }

    internal ulong TrimIdleScratch(uint? heap, ulong target, long returnedThrough, int limit = int.MaxValue)
    {
        if (target == 0 || limit <= 0)
            return 0;
        // The next transfer takes the size it needs, so that small ones do not keep a large scratch.
        lock (_scratchGate) RetireTransferScratch();
        ReclaimScratch(_scheduler.RefreshCompletedTick());
        ulong freed = 0;
        lock (_scratchGate)
        {
            // The largest first: a sweep gives back only so many, whatever their size.
            foreach (var (_, pooled) in _scratchPool.OrderByDescending(static size => size.Key))
            {
                for (var i = 0; i < pooled.Count;)
                {
                    var (buffer, returnedAt) = pooled[i];
                    if (returnedAt > returnedThrough)
                        break;
                    if (heap is not null && _device.GetMemoryHeapIndex(buffer.MemoryTypeIndex) != heap)
                    {
                        i++;
                        continue;
                    }
                    pooled.RemoveAt(i);
                    _scratchPooledBytes -= buffer.Size;
                    freed += buffer.AllocationSize;
                    buffer.Dispose();
                    if (freed >= target || --limit == 0)
                        return freed;
                }
            }
        }
        return freed;
    }

    private bool _scratchDisposed;

    private Pipeline CreateComputePipeline(byte[] spirv, string operation)
    {
        var vk = _device.Vk;
        ShaderModule module;
        fixed (byte* code = spirv)
        {
            var moduleInfo = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)spirv.Length,
                PCode = (uint*)code,
            };
            RequireSuccess(vk.CreateShaderModule(_device.Device, &moduleInfo, null, out module), $"vkCreateShaderModule({operation})");
        }

        var entry = (byte*)Marshal.StringToHGlobalAnsi("main");
        Pipeline pipeline;
        Result created;
        try
        {
            var pipelineInfo = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = module,
                    PName = entry,
                },
                Layout = _pipelineLayout,
            };
            created = vk.CreateComputePipelines(_device.Device, default, 1, &pipelineInfo, null, out pipeline);
        }
        finally
        {
            Marshal.FreeHGlobal((nint)entry);
            vk.DestroyShaderModule(_device.Device, module, null);
        }

        RequireSuccess(created, $"vkCreateComputePipelines({operation})");
        return pipeline;
    }

    private static bool HoldsFloatDepth(CachedImage image) => DepthFormatRule.AspectTransferFormat(image.Backing.Format) == Format.D32Sfloat;

    private static TilerLinearSide ImageSide(CachedImage image) =>
        image.Backing.ImageType == ImageType.Type3D ? TilerLinearSide.VolumeImage : HoldsFloatDepth(image) ? TilerLinearSide.DepthImage : TilerLinearSide.ArrayImage;

    private Pipeline GetPipeline(uint slot, TilerLinearSide side)
    {
        if (slot >= PipelineCount)
        {
            throw SubmissionScheduler.Fatal($"The tiler pipeline slot is out of range: slot={slot}.");
        }

        ref var pipeline = ref _pipelines[(uint)side * PipelineCount + slot];
        if (pipeline.Handle != 0) return pipeline;

        var elementIndex = slot % ElementSizeCount;
        var directionIndex = slot / (KindCount * ElementSizeCount);
        var kindIndex = (slot / ElementSizeCount) % KindCount;
        var spirv = TilerShaders.CreateBlockCopy((TilerBlockShape)kindIndex, 1u << (int)elementIndex, directionIndex != 0, side);
        pipeline = CreateComputePipeline(spirv, $"tiler kind={kindIndex} bytes={1u << (int)elementIndex} tile={directionIndex} side={side}");
        return pipeline;
    }

    private static bool TryMultiply(ulong left, ulong right, out ulong result)
    {
        result = left * right;
        return left == 0 || right <= ulong.MaxValue / left;
    }

    private static bool TryAdd(ulong left, ulong right, out ulong result)
    {
        result = left + right;
        return right <= ulong.MaxValue - left;
    }

    private static bool IsValidRange(ulong offset, ulong size, ulong capacity) => size != 0 && offset <= capacity && size <= capacity - offset;

    public const uint ExpandBlockBytes = 256;

    // Block expansion masks the source offset relative to the transfer, so the transfer must start on a block
    // boundary and cover whole blocks.
    public static bool CanExpandBlocks(in TileTransfer transfer) =>
        !transfer.Tail && (transfer.TiledOffset & (ExpandBlockBytes - 1)) == 0 &&
        transfer.BytesPerElement is 1 or 2 or 4 or 8 or 16;

    // Checks every transfer and writes its arguments to the stream ring.
    private void Prepare(bool tile, ulong tiledCapacity, ulong linearCapacity, ReadOnlySpan<TileTransfer> transfers, ulong sourceBase, ulong targetBase, List<TransferDispatch> dispatches, bool expandBlocks = false,
        ReadOnlySpan<BufferImageCopy> imageRegions = default)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageTiling);
        if (transfers.IsEmpty || tiledCapacity == 0 || linearCapacity == 0)
        {
            throw SubmissionScheduler.Fatal($"The tile transfer batch is empty or has no capacity: transfers={transfers.Length} tiledCapacity={tiledCapacity} linearCapacity={linearCapacity}.");
        }

        if (tiledCapacity > uint.MaxValue || linearCapacity > uint.MaxValue)
        {
            throw SubmissionScheduler.Fatal($"The tile transfer capacity exceeds 32 bits: tiledCapacity={tiledCapacity} linearCapacity={linearCapacity}.");
        }

        var groupLimit = _device.MaxComputeWorkGroupCount;
        dispatches.Clear();
        dispatches.EnsureCapacity(transfers.Length);
        var nextRegion = 0;
        foreach (ref readonly var transfer in transfers)
        {
            var tiledWidth = transfer.TiledWidth != 0 ? transfer.TiledWidth : transfer.Pitch;
            var tiledHeight = transfer.TiledHeight != 0 ? transfer.TiledHeight : transfer.Height;
            var groupsX = ((ulong)transfer.Width + 7) / 8;
            var groupsY = ((ulong)transfer.Height + 7) / 8;
            if (!TileGeometry.TryGetBlockLayout(transfer.Kind, transfer.BytesPerElement, out var block) || transfer.Width == 0 ||
                transfer.Height == 0 || transfer.Depth == 0 || transfer.Pitch < transfer.Width ||
                groupsX > groupLimit.X || groupsY > groupLimit.Y || transfer.Depth > groupLimit.Z ||
                (!transfer.Tail && (tiledWidth < transfer.Width || tiledHeight < transfer.Height)) ||
                (transfer.OriginY != 0 && (transfer.Tail || transfer.OriginY % block.BlockHeight != 0)) ||
                !IsValidRange(transfer.LinearOffset, transfer.LinearSize, linearCapacity) ||
                !IsValidRange(transfer.TiledOffset, transfer.TiledSize, tiledCapacity) ||
                (block.BlockDepth == 1 && transfer.Depth != 1))
            {
                throw SubmissionScheduler.Fatal(
                    $"The tile transfer is invalid: kind={(int)transfer.Kind} bytes={transfer.BytesPerElement} size={transfer.Width}x{transfer.Height}x{transfer.Depth} " +
                    $"pitch={transfer.Pitch} tiled={tiledWidth}x{tiledHeight} tail={transfer.Tail} linear=0x{transfer.LinearOffset:x}+0x{transfer.LinearSize:x}/0x{linearCapacity:x} " +
                    $"tiledRange=0x{transfer.TiledOffset:x}+0x{transfer.TiledSize:x}/0x{tiledCapacity:x}.");
            }

            if (!TryMultiply(transfer.Pitch, transfer.BytesPerElement, out var pitchBytes) || pitchBytes > uint.MaxValue)
            {
                throw SubmissionScheduler.Fatal($"The tile transfer pitch exceeds 32 bits: pitch={transfer.Pitch} bytes={transfer.BytesPerElement}.");
            }

            var sliceBytes = transfer.LinearSliceStride;
            if (!TryMultiply(pitchBytes, transfer.Height, out var minimumSlice))
            {
                throw SubmissionScheduler.Fatal($"The tile transfer slice size overflows: pitchBytes={pitchBytes} height={transfer.Height}.");
            }

            if (sliceBytes == 0)
            {
                sliceBytes = minimumSlice;
            }

            ulong linearUsed = 0;
            if ((transfer.Depth > 1 && sliceBytes < minimumSlice) ||
                !TryMultiply(transfer.Depth - 1u, sliceBytes, out var bytes) || !TryAdd(linearUsed, bytes, out linearUsed) ||
                !TryMultiply(transfer.Height - 1u, pitchBytes, out bytes) || !TryAdd(linearUsed, bytes, out linearUsed) ||
                !TryMultiply(transfer.Width, transfer.BytesPerElement, out bytes) || !TryAdd(linearUsed, bytes, out linearUsed) ||
                linearUsed > transfer.LinearSize || sliceBytes > uint.MaxValue)
            {
                throw SubmissionScheduler.Fatal(
                    $"The tile transfer linear extent does not fit its range: size={transfer.Width}x{transfer.Height}x{transfer.Depth} pitchBytes={pitchBytes} " +
                    $"sliceBytes={sliceBytes} minimumSlice={minimumSlice} used={linearUsed} linearSize={transfer.LinearSize}.");
            }

            var columns = ((ulong)tiledWidth + block.BlockWidth - 1) / block.BlockWidth;
            var rows = ((ulong)tiledHeight + block.BlockHeight - 1) / block.BlockHeight;
            if (!TryMultiply(columns, rows, out var blocksPerSlice) || columns > uint.MaxValue || blocksPerSlice > uint.MaxValue)
            {
                throw SubmissionScheduler.Fatal($"The tile transfer block grid exceeds 32 bits: columns={columns} rows={rows}.");
            }

            if (transfer.Tail)
            {
                if (transfer.Kind == TileBlockKind.Standard256B || transfer.Depth > block.BlockDepth ||
                    transfer.TailX >= block.BlockWidth || transfer.Width > block.BlockWidth - transfer.TailX ||
                    transfer.TailY >= block.BlockHeight || transfer.Height > block.BlockHeight - transfer.TailY ||
                    transfer.TiledSize < block.BlockSize)
                {
                    throw SubmissionScheduler.Fatal(
                        $"The tail tile transfer does not fit one block: kind={(int)transfer.Kind} tail={transfer.TailX},{transfer.TailY} size={transfer.Width}x{transfer.Height}x{transfer.Depth} " +
                        $"block={block.BlockWidth}x{block.BlockHeight}x{block.BlockDepth} blockSize={block.BlockSize} tiledSize={transfer.TiledSize}.");
                }
            }
            else
            {
                var slices = ((ulong)transfer.Depth + block.BlockDepth - 1) / block.BlockDepth;
                if (!TryMultiply(blocksPerSlice, slices, out var tiledUsed) || !TryMultiply(tiledUsed, block.BlockSize, out tiledUsed) || tiledUsed > transfer.TiledSize)
                {
                    throw SubmissionScheduler.Fatal(
                        $"The tile transfer tiled extent does not fit its range: blocksPerSlice={blocksPerSlice} slices={slices} blockSize={block.BlockSize} tiledSize={transfer.TiledSize}.");
                }
            }

            if (expandBlocks && (tile || !CanExpandBlocks(transfer)))
            {
                throw SubmissionScheduler.Fatal(
                    $"The block-expanding tile transfer is invalid: tile={tile} tail={transfer.Tail} tiled=0x{transfer.TiledOffset:x} bytes={transfer.BytesPerElement}.");
            }

            var alignment = Math.Min(transfer.BytesPerElement, 4u);
            if (((transfer.LinearOffset | transfer.TiledOffset | pitchBytes | sliceBytes) & (alignment - 1u)) != 0)
            {
                throw SubmissionScheduler.Fatal(
                    $"The tile transfer offsets are not aligned to the element: alignment={alignment} linear=0x{transfer.LinearOffset:x} tiled=0x{transfer.TiledOffset:x} pitchBytes={pitchBytes} sliceBytes={sliceBytes}.");
            }

            var source = sourceBase + (tile ? transfer.LinearOffset : transfer.TiledOffset);
            var destination = targetBase + (tile ? transfer.TiledOffset : transfer.LinearOffset);
            if (source > uint.MaxValue || destination > uint.MaxValue)
            {
                throw SubmissionScheduler.Fatal($"The tile transfer base exceeds 32 bits: source=0x{source:x} destination=0x{destination:x}.");
            }

            var kindIndex = (uint)transfer.Kind;
            var elementIndex = (uint)System.Numerics.BitOperations.TrailingZeroCount(transfer.BytesPerElement);
            if (kindIndex >= KindCount || elementIndex >= ElementSizeCount)
            {
                throw SubmissionScheduler.Fatal($"The tile transfer has no pipeline: kind={kindIndex} bytes={transfer.BytesPerElement}.");
            }

            uint imageLevel = 0;
            if (!imageRegions.IsEmpty)
            {
                ref readonly var region = ref imageRegions[nextRegion];
                imageLevel = region.ImageSubresource.MipLevel;
                sliceBytes = FirstSlice(region);
                nextRegion += (int)transfer.Depth;
            }

            dispatches.Add(new TransferDispatch
            {
                ImageLevel = imageLevel,
                PipelineSlot = ((tile ? KindCount : 0u) + kindIndex) * ElementSizeCount + elementIndex,
                Arguments = new TileTransferArguments
                {
                    SourceBase = (uint)source,
                    DestinationBase = (uint)destination,
                    Width = transfer.Width,
                    Height = transfer.Height,
                    Depth = transfer.Depth,
                    SurfaceZ = transfer.SurfaceZ,
                    PitchBytes = (uint)pitchBytes,
                    SliceBytes = (uint)sliceBytes,
                    BlocksPerRow = (uint)columns,
                    BlocksPerSlice = (uint)blocksPerSlice,
                    TailX = transfer.TailX,
                    TailY = transfer.TailY,
                    Tail = transfer.Tail ? 1u : 0u,
                    PipeBankXor = transfer.PipeBankXor,
                    ExpandBlocks = expandBlocks ? 1u : 0u,
                    OriginY = transfer.OriginY,
                },
            });
        }

        var uniformAlignment = Math.Max(_device.MinUniformBufferOffsetAlignment, 1);
        var stride = (TileTransferArguments.Size + uniformAlignment - 1) & ~(uniformAlignment - 1);
        if ((ulong)dispatches.Count > ulong.MaxValue / stride)
        {
            throw SubmissionScheduler.Fatal($"The tile transfer argument block overflows: dispatches={dispatches.Count} stride={stride}.");
        }

        var total = (ulong)dispatches.Count * stride;
        var stream = _getStream(total);
        GpuBuffer argumentBuffer = stream;
        if (!stream.TryMap(total, out var offset, uniformAlignment))
        {
            // Retained draw bindings can prevent wrapping; keep their bytes intact.
            argumentBuffer = new GpuBuffer(_device, _scheduler, GpuBufferUsage.Upload, 0,
                BufferUsageFlags.UniformBufferBit, total);
            offset = 0;
        }

        var mapped = argumentBuffer.Mapped;
        for (var index = 0; index < dispatches.Count; index++)
        {
            var dispatch = dispatches[index];
            var target = mapped.Slice((int)(offset + (ulong)index * stride), (int)TileTransferArguments.Size);
            MemoryMarshal.Write(target, in dispatch.Arguments);
            dispatch.ArgumentsBuffer = argumentBuffer.Handle;
            dispatch.ArgumentsOffset = offset + (ulong)index * stride;
            dispatches[index] = dispatch;
        }

        if (ReferenceEquals(argumentBuffer, stream))
        {
            stream.Commit();
        }
        else
        {
            argumentBuffer.Flush(0, total);
            _scheduler.QueueCompletionAction(argumentBuffer.Dispose);
        }
    }

    private static BufferMemoryBarrier2 Barrier(VkBuffer buffer, ulong offset, ulong size, AccessFlags source, AccessFlags destination) => new()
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

    private DescriptorSet WriteDescriptorSet(ReadOnlySpan<DescriptorBufferInfo> infos, int uniformIndex,
        ReadOnlySpan<DescriptorImageInfo> planes = default, bool storage = false)
    {
        var set = _pools.Allocate(_descriptorLayout);
        var writes = stackalloc WriteDescriptorSet[3];
        uint count = 0;
        fixed (DescriptorBufferInfo* pointer = infos)
        fixed (DescriptorImageInfo* images = planes)
        {
            for (var index = 0; index < infos.Length; index++)
            {
                if (infos[index].Buffer.Handle == 0) continue;
                writes[count++] = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = set,
                    DstBinding = (uint)index,
                    DescriptorCount = 1,
                    DescriptorType = index == uniformIndex ? DescriptorType.UniformBuffer : DescriptorType.StorageBuffer,
                    PBufferInfo = pointer + index,
                };
            }

            if (!planes.IsEmpty)
            {
                // Depth and stencil occupy consecutive sampled-image bindings.
                writes[count++] = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = storage ? 5u : 3u,
                    DescriptorCount = (uint)planes.Length, PImageInfo = images,
                    DescriptorType = storage ? DescriptorType.StorageImage : DescriptorType.SampledImage,
                };
            }

            _device.Vk.UpdateDescriptorSets(_device.Device, count, writes, 0, null);
        }

        return set;
    }

    private void BindDescriptorSet(CommandBuffer command, DescriptorSet set)
    {
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            _device.Vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, _pipelineLayout, 0, 1, &set, 0, null);
        }
        Vulkan.NativeBindingEpoch.Advance();
    }

    private void Record(bool tile, VkBuffer source, ulong sourceOffset, ulong sourceCapacity, VkBuffer target, ulong targetOffset, ulong targetCapacity, List<TransferDispatch> dispatches, bool clearTarget, CachedImage? image = null)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageTiling);
        var vk = _device.Vk;
        var descriptorAlignment = StorageAlignment;
        var sourceDescriptorOffset = sourceOffset & ~(descriptorAlignment - 1);
        var targetDescriptorOffset = targetOffset & ~(descriptorAlignment - 1);
        var sourceBase = sourceOffset - sourceDescriptorOffset;
        var targetBase = targetOffset - targetDescriptorOffset;
        var sourceRange = (sourceBase + sourceCapacity + 3) & ~3UL;
        var targetRange = (targetBase + targetCapacity + 3) & ~3UL;
        if (sourceRange > _device.MaxStorageBufferRange || targetRange > _device.MaxStorageBufferRange || targetOffset % 4 != 0 || targetCapacity % 4 != 0)
        {
            throw SubmissionScheduler.Fatal(
                $"The tile transfer buffers cannot be bound: sourceRange={sourceRange} targetRange={targetRange} limit={_device.MaxStorageBufferRange} targetOffset=0x{targetOffset:x} targetCapacity=0x{targetCapacity:x}.");
        }

        _scheduler.EndRendering();
        var command = new CommandBuffer(_scheduler.Current.Handle);
        var barriers = stackalloc BufferMemoryBarrier2[3];
        uint count = 0;
        if (target.Handle != 0)
        {
            barriers[count++] = Barrier(target, targetOffset, targetCapacity, AccessFlags.MemoryWriteBit | AccessFlags.HostWriteBit,
                clearTarget ? AccessFlags.TransferWriteBit : AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit);
        }
        if (source.Handle != 0)
        {
            barriers[count++] = Barrier(source, sourceOffset, sourceCapacity, AccessFlags.MemoryWriteBit | AccessFlags.HostWriteBit, AccessFlags.ShaderReadBit);
        }
        var first = dispatches[0].ArgumentsOffset;
        var last = dispatches[^1].ArgumentsOffset;
        barriers[count++] = Barrier(dispatches[0].ArgumentsBuffer, first, last - first + TileTransferArguments.Size, AccessFlags.HostWriteBit, AccessFlags.UniformReadBit);
        Span<DescriptorImageInfo> planes = stackalloc DescriptorImageInfo[image == null ? 0 : 1];
        if (tile) image?.Transition(AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit, null, command);
        else image?.BeginTexelStores(command);
        VulkanSynchronization.PipelineBarrier(vk, command, PipelineStageFlags.AllCommandsBit | PipelineStageFlags.HostBit,
            PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.TransferBit, 0, 0, null, count, barriers, 0, null, BarrierSource.Tiler);
        if (clearTarget)
        {
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                vk.CmdFillBuffer(command, target, targetOffset, targetCapacity, 0);
            }
            barriers[0].SrcAccessMask = AccessFlags2.TransferWriteBit;
            barriers[0].DstAccessMask = AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit;
            VulkanSynchronization.PipelineBarrier(vk,command, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit, 0, 0, null, 1, barriers, 0, null, BarrierSource.Tiler);
        }

        Span<DescriptorBufferInfo> infos = stackalloc DescriptorBufferInfo[3];
        infos[0] = new DescriptorBufferInfo(source, sourceDescriptorOffset, sourceRange);
        infos[1] = new DescriptorBufferInfo(target, targetDescriptorOffset, targetRange);
        var side = image != null ? ImageSide(image) : TilerLinearSide.Buffer;
        foreach (var dispatch in dispatches)
        {
            infos[2] = new DescriptorBufferInfo(dispatch.ArgumentsBuffer, dispatch.ArgumentsOffset, TileTransferArguments.Size);
            if (image != null)
            {
                planes[0] = new DescriptorImageInfo(default, TexelBitsView(image, dispatch.ImageLevel), ImageLayout.General);
            }
            BindDescriptorSet(command, WriteDescriptorSet(infos, 2, planes, storage: side != TilerLinearSide.DepthImage));
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                vk.CmdBindPipeline(command, PipelineBindPoint.Compute, GetPipeline(dispatch.PipelineSlot, side));
            }
            Vulkan.NativeBindingEpoch.Advance();
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                vk.CmdDispatch(command, (dispatch.Arguments.Width + 7) / 8, (dispatch.Arguments.Height + 7) / 8, dispatch.Arguments.Depth);
            }
        }

        if (image != null && !tile)
        {
            image.EndTexelStores(command);
            return;
        }
        barriers[0].SrcAccessMask = AccessFlags2.ShaderWriteBit;
        barriers[0].DstAccessMask = AccessFlags2.TransferReadBit | AccessFlags2.MemoryReadBit;
        VulkanSynchronization.PipelineBarrier(vk,command, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.AllCommandsBit, 0, 0, null, 1, barriers, 0, null, BarrierSource.Tiler);
    }

    // Detiles into a scratch buffer that lives through the current tick.
    // With expandBlocks every 256-byte block of the source reads as its first element (DCC key 0x10).
    public TilerBufferSpan Detile(VkBuffer tiled, ulong tiledOffset, ulong tiledCapacity, ulong linearCapacity, ReadOnlySpan<TileTransfer> transfers, bool expandBlocks = false) =>
        Detile(tiled, tiledOffset, tiledCapacity, linearCapacity, transfers, immediateUpload: false, expandBlocks);

    internal TilerBufferSpan Detile(VkBuffer tiled, ulong tiledOffset, ulong tiledCapacity, ulong linearCapacity, ReadOnlySpan<TileTransfer> transfers, bool immediateUpload,
        bool expandBlocks = false)
    {
        var sourceBase = tiledOffset & (StorageAlignment - 1);
        var dispatches = new List<TransferDispatch>();
        Prepare(false, tiledCapacity, linearCapacity, transfers, sourceBase, 0, dispatches, expandBlocks);
        var scratch = AllocateScratch((linearCapacity + 3) & ~3UL, immediateUpload);
        Record(false, tiled, tiledOffset, tiledCapacity, scratch.Buffer, 0, scratch.Size, dispatches, true);
        return new TilerBufferSpan(scratch.Buffer, 0, linearCapacity);
    }

    public void Detile(VkBuffer tiled, ulong tiledOffset, ulong tiledCapacity, VkBuffer linear, ulong linearOffset, ulong linearCapacity, ReadOnlySpan<TileTransfer> transfers)
    {
        var sourceBase = tiledOffset & (StorageAlignment - 1);
        var targetBase = linearOffset & (StorageAlignment - 1);
        var dispatches = new List<TransferDispatch>();
        Prepare(false, tiledCapacity, linearCapacity, transfers, sourceBase, targetBase, dispatches);
        Record(false, tiled, tiledOffset, tiledCapacity, linear, linearOffset, linearCapacity, dispatches, false);
    }

    public void Tile(VkBuffer linear, ulong linearOffset, ulong linearCapacity, VkBuffer tiled, ulong tiledOffset, ulong tiledCapacity, ReadOnlySpan<TileTransfer> transfers)
    {
        var sourceBase = linearOffset & (StorageAlignment - 1);
        var targetBase = tiledOffset & (StorageAlignment - 1);
        var dispatches = new List<TransferDispatch>();
        Prepare(true, tiledCapacity, linearCapacity, transfers, sourceBase, targetBase, dispatches);
        Record(true, linear, linearOffset, linearCapacity, tiled, tiledOffset, tiledCapacity, dispatches, false);
    }

    private static ImageView TexelBitsView(CachedImage image, uint level)
    {
        var volume = image.Backing.ImageType == ImageType.Type3D;
        var depth = HoldsFloatDepth(image);
        return image.GetOrCreateView(ImageViewDescription.Default with
        {
            Format = depth ? image.Backing.Format : ViewFormatRules.TexelBitsFormat(image.Backing.Format),
            Type = volume ? ImageViewType.Type3D : ImageViewType.Type2DArray,
            Aspect = depth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit,
            BaseLevel = level,
            LayerCount = volume ? 1 : image.Backing.Layers,
            Usage = depth ? ImageUsageFlags.SampledBit : ImageUsageFlags.StorageBit,
        });
    }

    private static uint FirstSlice(in BufferImageCopy region) => region.ImageSubresource.BaseArrayLayer + (uint)region.ImageOffset.Z;

    // Whether the transfers only move the regions' texel bits, so that no linear buffer has to stand between the image and the tiled bytes.
    private bool CanTileImage(CachedImage image, ReadOnlySpan<BufferImageCopy> regions, ReadOnlySpan<TileTransfer> transfers, bool tile)
    {
        var backing = image.Backing;
        var depth = HoldsFloatDepth(image);
        var format = depth ? Format.D32Sfloat : ViewFormatRules.TexelBitsFormat(backing.Format);
        if (format == Format.Undefined || backing.ImageType is not (ImageType.Type2D or ImageType.Type3D) || backing.Samples != 1)
        {
            return false;
        }

        // A depth plane is sampled and takes no stores.
        var reachable = depth
            ? tile && (backing.Usage & ImageUsageFlags.SampledBit) != 0
            : (backing.Usage & ImageUsageFlags.StorageBit) != 0 && _device.StoresTexelBits(format) &&
              (format == backing.Format || (backing.Flags & ImageCreateFlags.CreateMutableFormatBit) != 0);
        if (!reachable) return false;

        var aspect = depth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit;
        var bytes = ViewFormatRules.BlockBytes(format);
        var next = 0;
        foreach (ref readonly var transfer in transfers)
        {
            if (transfer.BytesPerElement != bytes || transfer.Depth == 0 || transfer.Depth > (uint)(regions.Length - next))
            {
                return false;
            }

            ref readonly var first = ref regions[next];
            for (uint slice = 0; slice < transfer.Depth; slice++, next++)
            {
                ref readonly var region = ref regions[next];
                var level = (int)region.ImageSubresource.MipLevel;
                var slices = backing.ImageType == ImageType.Type3D ? Math.Max(backing.Extent.Depth >> level, 1) : backing.Layers;
                if (region.ImageSubresource.AspectMask != aspect || region.ImageSubresource.LayerCount != 1 || level >= backing.MipLevels ||
                    region.ImageSubresource.MipLevel != first.ImageSubresource.MipLevel || FirstSlice(region) != FirstSlice(first) + slice || FirstSlice(region) >= slices ||
                    region.BufferOffset != transfer.LinearOffset + slice * transfer.LinearSliceStride ||
                    (region.BufferRowLength == 0 ? region.ImageExtent.Width : region.BufferRowLength) != transfer.Pitch ||
                    region.ImageOffset.X != 0 || region.ImageOffset.Y != transfer.OriginY ||
                    !region.ImageExtent.Equals(new Extent3D(transfer.Width, transfer.Height, 1)) ||
                    transfer.Width > Math.Max(backing.Extent.Width >> level, 1) || transfer.OriginY + transfer.Height > Math.Max(backing.Extent.Height >> level, 1))
                {
                    return false;
                }
            }
        }

        return next == regions.Length;
    }

    internal bool TryDetileImage(CachedImage image, ReadOnlySpan<BufferImageCopy> regions, VkBuffer tiled, ulong tiledOffset,
        ulong tiledCapacity, ulong linearCapacity, ReadOnlySpan<TileTransfer> transfers, bool expandBlocks)
    {
        if (!CanTileImage(image, regions, transfers, tile: false)) return false;
        var dispatches = new List<TransferDispatch>();
        Prepare(false, tiledCapacity, linearCapacity, transfers, tiledOffset & (StorageAlignment - 1), 0, dispatches, expandBlocks, regions);
        Record(false, tiled, tiledOffset, tiledCapacity, default, 0, 0, dispatches, false, image);
        return true;
    }

    public void TileImage(CachedImage image, ReadOnlySpan<BufferImageCopy> regions, VkBuffer tiled, ulong tiledOffset, ulong tiledCapacity, ulong linearCapacity, ReadOnlySpan<TileTransfer> transfers, ColorChannelSwap swap = ColorChannelSwap.None)
    {
        if (regions.IsEmpty)
        {
            throw SubmissionScheduler.Fatal("The image tiling has no copy regions.");
        }

        var targetBase = tiledOffset & (StorageAlignment - 1);
        var dispatches = new List<TransferDispatch>();
        if (swap == ColorChannelSwap.None && CanTileImage(image, regions, transfers, tile: true))
        {
            Prepare(true, tiledCapacity, linearCapacity, transfers, 0, targetBase, dispatches, imageRegions: regions);
            Record(true, default, 0, 0, tiled, tiledOffset, tiledCapacity, dispatches, false, image);
            return;
        }

        Prepare(true, tiledCapacity, linearCapacity, transfers, 0, targetBase, dispatches);
        var linear = AllocateScratch((linearCapacity + 3) & ~3UL, immediate: true);
        image.DownloadToBuffer(regions, linear.Buffer, 0, linear.Size);
        var source = linear;
        if (swap == ColorChannelSwap.SwapBgra16)
        {
            source = SwapBgra16(source);
        }

        Record(true, source.Buffer, source.Offset, linearCapacity, tiled, tiledOffset, tiledCapacity, dispatches, false);
    }

    public TilerBufferSpan GetScratchBuffer(ulong size) => AllocateScratch((size + 3) & ~3UL);

    public TilerBufferSpan GetZeroBuffer(ulong size)
    {
        var scratch = GetScratchBuffer(size);
        _scheduler.EndRendering();
        var command = new CommandBuffer(_scheduler.Current.Handle);
        var barrier = Barrier(scratch.Buffer, scratch.Offset, scratch.Size, AccessFlags.MemoryWriteBit | AccessFlags.HostWriteBit, AccessFlags.TransferWriteBit);
        VulkanSynchronization.PipelineBarrier(_device.Vk, command, PipelineStageFlags.AllCommandsBit | PipelineStageFlags.HostBit, PipelineStageFlags.TransferBit,
            0, 0, null, 1, &barrier, 0, null, BarrierSource.Tiler);
        _device.Vk.CmdFillBuffer(command, scratch.Buffer, scratch.Offset, scratch.Size, 0);
        return scratch;
    }

    // Copies the ranges into a new scratch buffer. Their offsets count from the start of the source buffer and of the scratch span.
    public TilerBufferSpan Pack(TilerBufferSpan source, Span<BufferCopy> copies, ulong size)
    {
        var scratch = GetScratchBuffer(size);
        foreach (ref var copy in copies) copy.DstOffset += scratch.Offset;
        _scheduler.EndRendering();
        var command = new CommandBuffer(_scheduler.Current.Handle);
        var barriers = stackalloc BufferMemoryBarrier2[2];
        barriers[0] = Barrier(source.Buffer, source.Offset, source.Size, AccessFlags.MemoryWriteBit | AccessFlags.HostWriteBit, AccessFlags.TransferReadBit);
        barriers[1] = Barrier(scratch.Buffer, scratch.Offset, scratch.Size, AccessFlags.MemoryWriteBit | AccessFlags.HostWriteBit, AccessFlags.TransferWriteBit);
        VulkanSynchronization.PipelineBarrier(_device.Vk, command, PipelineStageFlags.AllCommandsBit | PipelineStageFlags.HostBit, PipelineStageFlags.TransferBit,
            0, 0, null, 2, barriers, 0, null, BarrierSource.Tiler);
        fixed (BufferCopy* regions = copies)
        {
            _device.Vk.CmdCopyBuffer(command, source.Buffer, scratch.Buffer, (uint)copies.Length, regions);
        }

        return scratch;
    }

    private StorageBinding BindStorage(TilerBufferSpan buffer, ulong size)
    {
        var alignment = StorageAlignment;
        var descriptorOffset = buffer.Offset - buffer.Offset % alignment;
        var baseOffset = buffer.Offset - descriptorOffset;
        if (buffer.Buffer.Handle == 0 || size == 0 || buffer.Size < size || baseOffset > uint.MaxValue || size > ulong.MaxValue - baseOffset || baseOffset + size > ulong.MaxValue - 3)
        {
            throw SubmissionScheduler.Fatal($"The storage binding is invalid: offset=0x{buffer.Offset:x} size={size} bufferSize={buffer.Size}.");
        }

        var range = (baseOffset + size + 3) & ~3UL;
        if (range > _device.MaxStorageBufferRange || range > uint.MaxValue)
        {
            throw SubmissionScheduler.Fatal($"The storage binding range exceeds the device limit: range={range} limit={_device.MaxStorageBufferRange}.");
        }

        return new StorageBinding(new DescriptorBufferInfo(buffer.Buffer, descriptorOffset, range), (uint)baseOffset);
    }

    // Rows one conversion dispatch may cover without exceeding the descriptor range or group limit.
    public static uint ConversionRows(ulong offset, ulong rowStride, ulong active, uint remaining, ulong alignment, ulong maxRange, uint maxGroups)
    {
        if (rowStride == 0 || active == 0 || remaining == 0 || alignment == 0 || maxGroups == 0)
        {
            return 0;
        }

        var prefix = offset % alignment;
        if (prefix >= maxRange || active > maxRange - prefix)
        {
            return 0;
        }

        var descriptorRows = 1 + (maxRange - prefix - active) / rowStride;
        return (uint)Math.Min(Math.Min(remaining, descriptorRows), maxGroups);
    }

    private static ulong RequiredBytes(uint height, uint layers, ulong rowStride, ulong sliceStride, ulong active)
    {
        if (height == 0 || layers == 0 || rowStride < active || height - 1 > (ulong.MaxValue - active) / rowStride)
        {
            throw SubmissionScheduler.Fatal($"The depth conversion layout is invalid: height={height} layers={layers} rowStride={rowStride} active={active}.");
        }

        var slice = (ulong)(height - 1) * rowStride + active;
        if (sliceStride < slice || layers - 1 > (ulong.MaxValue - slice) / sliceStride)
        {
            throw SubmissionScheduler.Fatal($"The depth conversion slice stride is too small: sliceStride={sliceStride} slice={slice} layers={layers}.");
        }

        return (ulong)(layers - 1) * sliceStride + slice;
    }

    private void PushArguments(CommandBuffer command, in TileTransferArguments arguments)
    {
        fixed (TileTransferArguments* pointer = &arguments)
        {
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _device.Vk.CmdPushConstants(command, _pipelineLayout, ShaderStageFlags.ComputeBit, 0, TileTransferArguments.Size, pointer);
            }
            Vulkan.NativeBindingEpoch.Advance();
        }
    }

    public void WidenDepth(TilerBufferSpan source, TilerBufferSpan target, bool useFloat32Depth, in DepthConversionLayout layout)
    {
        ref var pipeline = ref (useFloat32Depth ? ref _d16ToD32 : ref _d16ToD24);
        if (pipeline.Handle == 0)
            pipeline = CreateComputePipeline(TilerShaders.CreateDepthWiden(useFloat32Depth), $"widen depth16 d32={useFloat32Depth}");

        var sourceActive = layout.Width * 2UL;
        var targetActive = layout.Width * 4UL;
        if (layout.Width == 0 || layout.SourceRowStride > uint.MaxValue || layout.TargetRowStride > uint.MaxValue)
        {
            throw SubmissionScheduler.Fatal($"The depth conversion layout is invalid: width={layout.Width} sourceRowStride={layout.SourceRowStride} targetRowStride={layout.TargetRowStride}.");
        }

        var sourceRequired = RequiredBytes(layout.Height, layout.Layers, layout.SourceRowStride, layout.SourceSliceStride, sourceActive);
        var targetRequired = RequiredBytes(layout.Height, layout.Layers, layout.TargetRowStride, layout.TargetSliceStride, targetActive);
        if (sourceRequired > ulong.MaxValue - 3 || targetRequired > ulong.MaxValue - 3)
        {
            throw SubmissionScheduler.Fatal($"The depth conversion size overflows: source={sourceRequired} target={targetRequired}.");
        }

        var sourceBarrierSize = (sourceRequired + 3) & ~3UL;
        var targetBarrierSize = (targetRequired + 3) & ~3UL;
        if (source.Size < sourceBarrierSize || target.Size < targetBarrierSize)
        {
            throw SubmissionScheduler.Fatal($"The depth conversion buffers are too small: source={source.Size}/{sourceBarrierSize} target={target.Size}/{targetBarrierSize}.");
        }

        var vk = _device.Vk;
        _scheduler.EndRendering();
        var command = new CommandBuffer(_scheduler.Current.Handle);
        var barriers = stackalloc BufferMemoryBarrier2[2];
        barriers[0] = Barrier(source.Buffer, source.Offset, sourceBarrierSize,
            AccessFlags.MemoryWriteBit | AccessFlags.HostWriteBit | AccessFlags.TransferWriteBit | AccessFlags.ShaderWriteBit, AccessFlags.ShaderReadBit);
        barriers[1] = Barrier(target.Buffer, target.Offset, targetBarrierSize,
            AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit | AccessFlags.HostWriteBit | AccessFlags.TransferWriteBit | AccessFlags.ShaderWriteBit,
            AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit);
        VulkanSynchronization.PipelineBarrier(vk,command, PipelineStageFlags.AllCommandsBit | PipelineStageFlags.HostBit, PipelineStageFlags.ComputeShaderBit, 0, 0, null, 2, barriers, 0, null, BarrierSource.Tiler);
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            vk.CmdBindPipeline(command, PipelineBindPoint.Compute, pipeline);
        }
        Vulkan.NativeBindingEpoch.Advance();

        var descriptorAlignment = StorageAlignment;
        var groupLimit = _device.MaxComputeWorkGroupCount;
        var groupsX = ((ulong)layout.Width + 63) / 64;
        if (groupsX == 0 || groupsX > groupLimit.X)
        {
            throw SubmissionScheduler.Fatal($"The depth conversion width exceeds the group limit: width={layout.Width} groups={groupsX} limit={groupLimit.X}.");
        }

        uint RowsFor(TilerBufferSpan buffer, ulong relative, ulong stride, ulong active, uint remaining)
        {
            if (relative > buffer.Size || buffer.Offset > ulong.MaxValue - relative)
            {
                throw SubmissionScheduler.Fatal($"The depth conversion row start is outside the buffer: relative={relative} size={buffer.Size} offset=0x{buffer.Offset:x}.");
            }

            return ConversionRows(buffer.Offset + relative, stride, active, remaining, descriptorAlignment, _device.MaxStorageBufferRange, groupLimit.Y);
        }

        Span<DescriptorBufferInfo> infos = stackalloc DescriptorBufferInfo[2];
        for (uint layer = 0; layer < layout.Layers; layer++)
        {
            for (uint row = 0; row < layout.Height;)
            {
                var sourceRelative = layout.SourceSliceStride * layer + layout.SourceRowStride * row;
                var targetRelative = layout.TargetSliceStride * layer + layout.TargetRowStride * row;
                var remaining = layout.Height - row;
                var rows = Math.Min(
                    RowsFor(source, sourceRelative, layout.SourceRowStride, sourceActive, remaining),
                    RowsFor(target, targetRelative, layout.TargetRowStride, targetActive, remaining));
                if (rows == 0)
                {
                    throw SubmissionScheduler.Fatal($"The depth conversion cannot bind one row: width={layout.Width} row={row} layer={layer}.");
                }

                var sourceSpan = (ulong)(rows - 1) * layout.SourceRowStride + sourceActive;
                var targetSpan = (ulong)(rows - 1) * layout.TargetRowStride + targetActive;
                var sourceBinding = BindStorage(new TilerBufferSpan(source.Buffer, source.Offset + sourceRelative, source.Size - sourceRelative), sourceSpan);
                var targetBinding = BindStorage(new TilerBufferSpan(target.Buffer, target.Offset + targetRelative, target.Size - targetRelative), targetSpan);
                infos[0] = sourceBinding.Info;
                infos[1] = targetBinding.Info;
                BindDescriptorSet(command, WriteDescriptorSet(infos, -1));
                PushArguments(command, new TileTransferArguments
                {
                    SourceBase = sourceBinding.Base,
                    DestinationBase = targetBinding.Base,
                    Width = layout.Width,
                    Height = rows,
                    PitchBytes = (uint)layout.SourceRowStride,
                    SliceBytes = (uint)layout.TargetRowStride,
                });
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    vk.CmdDispatch(command, (uint)groupsX, rows, 1);
                }
                row += rows;
            }
        }

        barriers[1].SrcAccessMask = AccessFlags2.ShaderWriteBit;
        barriers[1].DstAccessMask = AccessFlags2.TransferReadBit | AccessFlags2.MemoryReadBit;
        VulkanSynchronization.PipelineBarrier(vk,command, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.AllCommandsBit, 0, 0, null, 1, barriers + 1, 0, null, BarrierSource.Tiler);
    }

    public void GenerateHtile(CachedImage source, TilerBufferSpan htile, HtileDepthEncoding encoding, bool stencil, in HtileGenerationLayout layout)
    {
        var pipelineIndex = (int)encoding * 2 + (stencil ? 1 : 0);
        ref var pipeline = ref _htilePipelines[pipelineIndex];
        if (pipeline.Handle == 0)
        {
            pipeline = CreateComputePipeline(TilerShaders.CreateHtileGeneration(encoding, stencil), $"htile {encoding} stencil={stencil}");
        }

        var tilesX = (layout.Width + 7) / 8;
        var tilesY = (layout.Height + 7) / 8;
        var groupLimit = _device.MaxComputeWorkGroupCount;
        var groupsX = (tilesX + 7) / 8;
        var groupsY = (tilesY + 7) / 8;
        if (tilesX == 0 || tilesY == 0 || groupsX > groupLimit.X || groupsY > groupLimit.Y)
        {
            throw SubmissionScheduler.Fatal($"The HTile generation extent is invalid: width={layout.Width} height={layout.Height}.");
        }

        ReadDepth(source, htile, pipeline, stencil, groupsX, groupsY, new TileTransferArguments
        {
            Width = layout.Width,
            Height = layout.Height,
            Depth = layout.Slice,
            PitchBytes = layout.ClearDepthStored,
            SliceBytes = layout.ClearStencil,
            BlocksPerRow = layout.ClearQuantized,
        });
    }

    internal void NarrowDepth(CachedImage source, TilerBufferSpan target, bool d32, uint pitch, ulong sliceStride) =>
        NarrowDepth(source, target, d32, pitch, sliceStride, source.Description.Extent, source.Description.Resources.Layers);

    internal void NarrowDepth(CachedImage source, TilerBufferSpan target, bool d32, uint pitch, ulong sliceStride, Extent3D extent, uint layers)
    {
        ref var pipeline = ref (d32 ? ref _sampleD32 : ref _sampleD24);
        if (pipeline.Handle == 0)
            pipeline = CreateComputePipeline(TilerShaders.CreateDepthNarrow(d32), $"sample depth16 d32={d32}");

        var stride = (ulong)pitch * sizeof(ushort);
        var active = (ulong)extent.Width * sizeof(ushort);
        var groups = (extent.Width + 63) / 64;
        if (groups == 0 || groups > _device.MaxComputeWorkGroupCount.X || stride > uint.MaxValue ||
            RequiredBytes(extent.Height, layers, stride, sliceStride, active) > target.Size)
            throw SubmissionScheduler.Fatal("The sampled depth conversion exceeds its target or dispatch limits.");

        for (uint layer = 0; layer < layers; layer++)
        {
            for (uint y = 0; y < extent.Height;)
            {
                var offset = target.Offset + layer * sliceStride + y * stride;
                var rows = ConversionRows(offset, stride, active, extent.Height - y, StorageAlignment, _device.MaxStorageBufferRange, _device.MaxComputeWorkGroupCount.Y);
                if (rows == 0) throw SubmissionScheduler.Fatal("A depth conversion row exceeds the storage buffer range.");
                var range = new TilerBufferSpan(target.Buffer, offset, (rows - 1) * stride + active);
                ReadDepth(source, range, pipeline, false, groups, rows, new TileTransferArguments
                {
                    Width = extent.Width, Height = rows, Depth = layer, SourceBase = y, SliceBytes = (uint)stride,
                });
                y += rows;
            }
        }
    }

    private void ReadDepth(CachedImage source, TilerBufferSpan target, Pipeline pipeline, bool stencil, uint groupsX, uint groupsY, TileTransferArguments arguments)
    {
        var binding = BindStorage(target, target.Size);
        var info = binding.Info;
        arguments.DestinationBase = binding.Base;
        // A color image can hold the depth, with its bits in R32_UINT too (GuestImageCache.MoveHtileRegistration): the shaders read floats.
        var format = source.Backing.Format == Format.R32Uint ? Format.R32Sfloat : source.Backing.Format;
        var view = ImageViewDescription.Default with { Format = format, BaseLayer = arguments.Depth };
        DescriptorImageInfo Plane(ImageAspectFlags aspect) =>
            new(default, source.GetOrCreateView(view with { Aspect = aspect }), ImageLayout.General);
        Span<DescriptorImageInfo> planes = stackalloc DescriptorImageInfo[stencil ? 2 : 1];
        planes[0] = Plane(ViewFormatRules.FullAspects(source.Backing.Format) & ~ImageAspectFlags.StencilBit);
        if (stencil) planes[1] = Plane(ImageAspectFlags.StencilBit);

        var vk = _device.Vk;
        _scheduler.EndRendering();
        var command = new CommandBuffer(_scheduler.Current.Handle);
        source.Transition(AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit, new SubresourceRange(0, 1, arguments.Depth, 1), command);
        var barrier = Barrier(info.Buffer, info.Offset, info.Range,
            AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit | AccessFlags.HostWriteBit | AccessFlags.TransferWriteBit | AccessFlags.ShaderWriteBit,
            AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit);
        VulkanSynchronization.PipelineBarrier(vk, command, PipelineStageFlags.AllCommandsBit | PipelineStageFlags.HostBit, PipelineStageFlags.ComputeShaderBit, 0, 0, null, 1, &barrier, 0, null, BarrierSource.Tiler);
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            vk.CmdBindPipeline(command, PipelineBindPoint.Compute, pipeline);
        }

        Vulkan.NativeBindingEpoch.Advance();
        BindDescriptorSet(command, WriteDescriptorSet([default, info], -1, planes));
        PushArguments(command, arguments);
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            vk.CmdDispatch(command, groupsX, groupsY, 1);
        }

        barrier.SrcAccessMask = AccessFlags2.ShaderWriteBit;
        barrier.DstAccessMask = AccessFlags2.TransferReadBit | AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit;
        VulkanSynchronization.PipelineBarrier(vk, command, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.AllCommandsBit, 0, 0, null, 1, &barrier, 0, null, BarrierSource.Tiler);
    }

    private void SwapBgra16(TilerBufferSpan input, TilerBufferSpan output, uint pixels)
    {
        if (_swapBgra16.Handle == 0)
        {
            _swapBgra16 = CreateComputePipeline(TilerShaders.CreateBgra16Swap(), "bgra16 swap");
        }

        if (pixels == 0)
        {
            throw SubmissionScheduler.Fatal("The BGRA16 swap has no pixels.");
        }

        var bytes = (ulong)pixels * 8;
        var inputBinding = BindStorage(input, bytes);
        var outputBinding = BindStorage(output, bytes);
        Span<DescriptorBufferInfo> infos = stackalloc DescriptorBufferInfo[2];
        infos[0] = inputBinding.Info;
        infos[1] = outputBinding.Info;
        var barriers = stackalloc BufferMemoryBarrier2[2];
        barriers[0] = Barrier(infos[0].Buffer, infos[0].Offset, infos[0].Range, AccessFlags.MemoryWriteBit | AccessFlags.HostWriteBit | AccessFlags.ShaderWriteBit, AccessFlags.ShaderReadBit);
        barriers[1] = Barrier(infos[1].Buffer, infos[1].Offset, infos[1].Range, AccessFlags.MemoryReadBit, AccessFlags.ShaderWriteBit);
        var vk = _device.Vk;
        _scheduler.EndRendering();
        var command = new CommandBuffer(_scheduler.Current.Handle);
        VulkanSynchronization.PipelineBarrier(vk,command, PipelineStageFlags.AllCommandsBit | PipelineStageFlags.HostBit, PipelineStageFlags.ComputeShaderBit, 0, 0, null, 2, barriers, 0, null, BarrierSource.Tiler);
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            vk.CmdBindPipeline(command, PipelineBindPoint.Compute, _swapBgra16);
        }
        Vulkan.NativeBindingEpoch.Advance();
        BindDescriptorSet(command, WriteDescriptorSet(infos, -1));
        PushArguments(command, new TileTransferArguments { SourceBase = inputBinding.Base, DestinationBase = outputBinding.Base, Width = pixels });
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            vk.CmdDispatch(command, (pixels + 63) / 64, 1, 1);
        }
        barriers[1].SrcAccessMask = AccessFlags2.ShaderWriteBit;
        barriers[1].DstAccessMask = AccessFlags2.TransferReadBit;
        VulkanSynchronization.PipelineBarrier(vk,command, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit, 0, 0, null, 1, barriers + 1, 0, null, BarrierSource.Tiler);
    }

    public TilerBufferSpan SwapBgra16(TilerBufferSpan input)
    {
        if (input.Size == 0 || input.Size % 8 != 0 || input.Size / 8 > uint.MaxValue)
        {
            throw SubmissionScheduler.Fatal($"The BGRA16 swap input size is invalid: size={input.Size}.");
        }

        var result = AllocateScratch(input.Size);
        SwapBgra16(input, result, (uint)(input.Size / 8));
        return result;
    }

    public void SwapBgra16(TilerBufferSpan input, TilerBufferSpan output)
    {
        if (input.Size == 0 || input.Size % 8 != 0 || input.Size / 8 > uint.MaxValue || output.Size < input.Size)
        {
            throw SubmissionScheduler.Fatal($"The BGRA16 swap sizes are invalid: input={input.Size} output={output.Size}.");
        }

        SwapBgra16(input, output, (uint)(input.Size / 8));
    }
}
