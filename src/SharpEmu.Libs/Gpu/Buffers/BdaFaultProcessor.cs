// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Vulkan;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Buffers;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct KeptStore(ulong Address, uint Value, uint Mask);

// Turns the GPU fault bitmap into buffers: a compute pass lists faulted pages per area.
public sealed unsafe class BdaFaultProcessor : IDisposable
{
    private const int MaxPendingFaults = 16;
    private const uint MaxPageFaults = 1024;
    private const ulong PageFaultAreaSize = MaxPageFaults * sizeof(ulong);
    // The write bitmap after the fault bitmap: pages that device-address stores and atomics wrote. Each scan lists them and
    // the cache takes their bytes as GPU data (downloaded before a collection, not uploaded over by a CPU sync); pages that
    // do not fit stay for the next scan.
    private const uint MaxPageWrites = 16384;
    private const ulong PageWriteAreaSize = MaxPageWrites * sizeof(ulong);
    public static long DeviceAddressWritePages;

    // Between the write bitmap and the trace records: the stores of shaders to pages no buffer covered (see the translator's
    // KeepMissingStore). Four counter words, then address, value and mask per store.
    // A scene change can make close to two million of them before the pages get their buffers.
    internal const uint MaxKeptStores = 1 << 21;
    internal const ulong KeptStoreHeaderBytes = 16;
    internal const ulong KeptStoreBytes = 16;
    private const ulong KeptStoreAreaSize = KeptStoreHeaderBytes + MaxKeptStores * KeptStoreBytes;
    public static long KeptStores;
    public static long KeptStoresDropped;
    internal ulong KeptStoreOffset => 2 * _faultBufferSize;

    // The trace records after the fault and write bitmaps and the kept stores, in words: [16..23] the first device-address fault, [24..31] the
    // first unlinked call; [0..15] are unused. Shaders address them, and the write bitmap before them, from the buffer's end
    // and the page table's length.
    private const ulong TraceRecordBytes = 128;
    private static long _reportedFaults;
    private static long _unlinkedCalls;
    public static long FaultsOnGuestMemory;
    public static long FaultsOffGuestMemory;
    private static readonly bool StrictCompute = Environment.GetEnvironmentVariable("SHARPEMU_STRICT_COMPUTE") != "0";
    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    private readonly GuestBufferCache _cache;
    private readonly SpanSet _faultRanges = new();
    private readonly List<GuestSpan> _faultWindows = new();
    private readonly ulong _pageSize;
    private readonly ulong _pageCount;
    private readonly ulong _faultBufferSize;
    private readonly GpuBuffer _faultBuffer;
    private readonly GpuBuffer _downloadBuffer;
    private readonly GpuBuffer _writeDownloadBuffer;
    private readonly SpanSet _writeRanges = new();
    private readonly DescriptorSet[] _writeSets = new DescriptorSet[MaxPendingFaults];
    private readonly Pipeline _writePipeline;
    private bool _bitmapInitialized;
    private ulong TraceOffset => KeptStoreOffset + KeptStoreAreaSize;
    private readonly GpuBuffer _traceDownloadBuffer;
    private readonly ulong[] _faultAreas = new ulong[MaxPendingFaults];
    private readonly DescriptorSet[] _sets = new DescriptorSet[MaxPendingFaults];
    private readonly DescriptorSetLayout _layout;
    private readonly PipelineLayout _pipelineLayout;
    private readonly Pipeline _pipeline;
    private readonly DescriptorPool _pool;
    private uint _currentArea;

    // The scheduler tick of the newest scan recorded, and of the newest scan whose lists the host has processed. Writes of
    // dispatches recorded before a scan are known once its tick is processed.
    public ulong LastRecordedScanTick { get; private set; }
    public ulong LastProcessedScanTick { get; private set; }
    private volatile bool _writeScanRequested;
    private volatile int _writeScansInFlight;
    private bool _retryFaultScan;
    private bool _writeListOverflowed;
    public bool ScanPending => _writeScansInFlight != 0;
    // The stores of the list that are in guest memory already, and how often the list was emptied. A scan recorded before the
    // newest emptying counted stores the emptying took along.
    private uint _keptStoresApplied;
    private int _keptListEmptied;
    // Half the list is used: it is emptied before the next scan.
    private bool _keptListFilling;
    // The count of the list behind each submission with a program that stores through addresses. The scan comes with a later submission, but once this
    // one has ended the guest may use the memory for something else.
    private const int MaxKeptCounts = 1024;
    private readonly GpuBuffer _keptCountBuffer;
    // Reading a count back takes the whole atom it lies in, while the submissions behind it still write theirs.
    private readonly ulong _keptCountStride;
    internal static ulong KeptCountStride(ulong nonCoherentAtomSize) => Math.Max(KeptStoreHeaderBytes, nonCoherentAtomSize);
    private readonly Queue<(ulong Tick, int Slot, int List)> _keptCounts = new();
    private int _nextKeptCount;
    private bool _landsKeptStores;
    private ulong _landedKeptTick;
    // The last submission whose stores are not in guest memory yet, or 0.
    internal ulong KeptStoresOnTheWay => _writerTick > _landedKeptTick ? _writerTick : 0;

    private void NoteLanded(ulong tick)
    {
        _landedKeptTick = Math.Max(_landedKeptTick, tick);
        _cache.ForgetWrittenBehindStores(tick);
    }

    // A scan looks at the GiB of the address space that hold or held a GPU mapping or a buffer: every address a shader may use
    // lies there. The bits of stray addresses elsewhere wait for the next whole scan.
    internal const int WholeScanInterval = 64;
    private const ulong ScanGroupBytes = 1UL << 30;
    private readonly bool[] _bufferGroups;
    private readonly List<(uint First, uint Count)> _scanRuns = [];
    private int _scansUntilWhole;

    internal void NoteBuffer(ulong address, ulong size)
    {
        for (var group = address / ScanGroupBytes; group <= (address + size - 1) / ScanGroupBytes; group++) _bufferGroups[group] = true;
    }

    // The runs of bitmap groups the next scan looks at.
    internal List<(uint First, uint Count)> PlanScan()
    {
        var memory = _cache.GpuMemory;
        var whole = memory is null || _scansUntilWhole == 0;
        _scansUntilWhole = whole ? WholeScanInterval - 1 : _scansUntilWhole - 1;
        _scanRuns.Clear();
        for (var group = 0u; group < _bufferGroups.Length; group++)
        {
            if (!whole && !_bufferGroups[group] && !memory!.HeldMapping(group * ScanGroupBytes)) continue;
            if (_scanRuns.Count != 0 && _scanRuns[^1] is var run && run.First + run.Count == group)
                _scanRuns[^1] = (run.First, run.Count + 1);
            else
                _scanRuns.Add((group, 1));
        }

        return _scanRuns;
    }

    public BdaFaultProcessor(GpuDeviceInfo device, SubmissionScheduler scheduler, GuestBufferCache cache, int pageBits, ulong pageCount)
    {
        _device = device;
        _scheduler = scheduler;
        _cache = cache;
        _pageSize = 1UL << pageBits;
        _pageCount = pageCount;
        _faultBufferSize = pageCount / 8;
        _bufferGroups = new bool[(pageCount << pageBits) / ScanGroupBytes];
        _faultBuffer = new GpuBuffer(device, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags,
            2 * _faultBufferSize + KeptStoreAreaSize + TraceRecordBytes);
        _traceDownloadBuffer = new GpuBuffer(device, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, MaxPendingFaults * 256);
        _keptCountStride = KeptCountStride(device.NonCoherentAtomSize);
        _keptCountBuffer = new GpuBuffer(device, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, MaxKeptCounts * _keptCountStride);
        _downloadBuffer = new GpuBuffer(device, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, MaxPendingFaults * PageFaultAreaSize);
        _writeDownloadBuffer = new GpuBuffer(device, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, MaxPendingFaults * PageWriteAreaSize);

        var vk = device.Vk;
        var bindings = stackalloc DescriptorSetLayoutBinding[2];
        for (uint index = 0; index < 2; index++)
        {
            bindings[index] = new DescriptorSetLayoutBinding
            {
                Binding = index,
                DescriptorType = DescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.ComputeBit,
            };
        }

        var layoutInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 2,
            PBindings = bindings,
        };
        RequireSuccess(vk.CreateDescriptorSetLayout(device.Device, &layoutInfo, null, out _layout), "Fault-buffer descriptor layout creation");

        var spirv = SpirvFixedShaders.CreateFaultBufferProcess();
        ShaderModule module;
        fixed (byte* code = spirv)
        {
            var moduleInfo = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)spirv.Length,
                PCode = (uint*)code,
            };
            RequireSuccess(vk.CreateShaderModule(device.Device, &moduleInfo, null, out module), "Fault-buffer shader module creation");
        }

        var setLayout = _layout;
        var pipelineLayoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout,
        };
        RequireSuccess(vk.CreatePipelineLayout(device.Device, &pipelineLayoutInfo, null, out _pipelineLayout), "Fault-buffer pipeline layout creation");

        ReadOnlySpan<byte> entryPoint = "main\0"u8;
        Result created;
        fixed (byte* entry = entryPoint)
        {
            var pipelineInfo = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Flags = PipelineCreateFlags.CreateDispatchBaseBit,
                Layout = _pipelineLayout,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = module,
                    PName = entry,
                },
            };
            created = vk.CreateComputePipelines(device.Device, default, 1, &pipelineInfo, null, out _pipeline);
        }

        vk.DestroyShaderModule(device.Device, module, null);
        RequireSuccess(created, "Fault-buffer pipeline creation");
        _writePipeline = CreateProcessPipeline(SpirvFixedShaders.CreateFaultBufferProcess(MaxPageWrites));

        // One pre-written set per area replaces push descriptors; the bindings never change.
        var poolSize = new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = 4 * MaxPendingFaults };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = 2 * MaxPendingFaults,
            PoolSizeCount = 1,
            PPoolSizes = &poolSize,
        };
        RequireSuccess(vk.CreateDescriptorPool(device.Device, &poolInfo, null, out _pool), "Fault-buffer descriptor pool creation");
        var layouts = stackalloc DescriptorSetLayout[MaxPendingFaults];
        for (var index = 0; index < MaxPendingFaults; index++)
        {
            layouts[index] = _layout;
        }

        var allocateInfo = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = MaxPendingFaults,
            PSetLayouts = layouts,
        };
        fixed (DescriptorSet* sets = _sets)
        {
            RequireSuccess(vk.AllocateDescriptorSets(device.Device, &allocateInfo, sets), "Fault-buffer descriptor set allocation");
        }
        fixed (DescriptorSet* sets = _writeSets)
        {
            RequireSuccess(vk.AllocateDescriptorSets(device.Device, &allocateInfo, sets), "Write-bitmap descriptor set allocation");
        }

        var infos = stackalloc DescriptorBufferInfo[2 * MaxPendingFaults];
        var writes = stackalloc WriteDescriptorSet[2 * MaxPendingFaults];
        for (var area = 0; area < MaxPendingFaults; area++)
        {
            infos[2 * area] = new DescriptorBufferInfo(_faultBuffer.Handle, 0, _faultBufferSize);
            infos[2 * area + 1] = new DescriptorBufferInfo(_downloadBuffer.Handle, (ulong)area * PageFaultAreaSize, PageFaultAreaSize);
            for (uint binding = 0; binding < 2; binding++)
            {
                writes[2 * area + binding] = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = _sets[area],
                    DstBinding = binding,
                    DescriptorCount = 1,
                    DescriptorType = DescriptorType.StorageBuffer,
                    PBufferInfo = infos + 2 * area + binding,
                };
            }
        }

        vk.UpdateDescriptorSets(device.Device, 2 * MaxPendingFaults, writes, 0, null);
        for (var area = 0; area < MaxPendingFaults; area++)
        {
            infos[2 * area] = new DescriptorBufferInfo(_faultBuffer.Handle, _faultBufferSize, _faultBufferSize);
            infos[2 * area + 1] = new DescriptorBufferInfo(_writeDownloadBuffer.Handle, (ulong)area * PageWriteAreaSize, PageWriteAreaSize);
            for (uint binding = 0; binding < 2; binding++)
            {
                writes[2 * area + binding] = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = _writeSets[area],
                    DstBinding = binding,
                    DescriptorCount = 1,
                    DescriptorType = DescriptorType.StorageBuffer,
                    PBufferInfo = infos + 2 * area + binding,
                };
            }
        }

        vk.UpdateDescriptorSets(device.Device, 2 * MaxPendingFaults, writes, 0, null);
    }

    private Pipeline CreateProcessPipeline(byte[] spirv)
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
            RequireSuccess(vk.CreateShaderModule(_device.Device, &moduleInfo, null, out module), "Write-bitmap shader module creation");
        }

        ReadOnlySpan<byte> entryPoint = "main\0"u8;
        Result created;
        Pipeline pipeline;
        fixed (byte* entry = entryPoint)
        {
            var pipelineInfo = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Flags = PipelineCreateFlags.CreateDispatchBaseBit,
                Layout = _pipelineLayout,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = module,
                    PName = entry,
                },
            };
            created = vk.CreateComputePipelines(_device.Device, default, 1, &pipelineInfo, null, out pipeline);
        }

        vk.DestroyShaderModule(_device.Device, module, null);
        RequireSuccess(created, "Write-bitmap pipeline creation");
        return pipeline;
    }

    public GpuBuffer FaultBuffer
    {
        get
        {
            if (!Volatile.Read(ref _bitmapInitialized))
            {
                if (SubmissionScheduler.ReadOnlyThread)
                    throw SubmissionScheduler.ReadOnlyViolation("fault bitmap initialization");
                _faultBuffer.Fill(0, _faultBuffer.Size, 0);
                Volatile.Write(ref _bitmapInitialized, true);
            }
            return _faultBuffer;
        }
    }

    internal bool NeedsRescan => _retryFaultScan || _writeScanRequested;
    internal bool WriteScanRequiredForRetirement => _writeScanRequested || _writeListOverflowed;
    internal bool HasUnpublishedWrites => _writeScanRequested || ScanPending;
    // Whether the cache knows every store through a device address that was recorded up to the tick.
    internal bool HasPublishedWrites(ulong tick) => Volatile.Read(ref _oldestWriterTick) > tick;

    // forBindings: a binding would have told of the stores when it was recorded.
    internal void NoteDeviceAddressWriter(bool forBindings)
    {
        SettleWriters();
        if (_cache.ReportsRunLater) (_laterWriterTick, _laterForBindings) = (_scheduler.CurrentTick, _laterForBindings | forBindings);
        else (_writerInFrontTick, _boundInFront) = (_scheduler.CurrentTick, _boundInFront | forBindings);
        _writerTick = _scheduler.CurrentTick;
        _firstWriterTick = Math.Min(_firstWriterTick, _writerTick);
        PublishOldestWriter();
        _writeScanRequested = true;
    }

    // The first submissions with such a program: for each scan under way, behind the last of them, and of all.
    private readonly Queue<ulong> _scannedWriterTicks = new();
    private ulong _firstWriterTick = ulong.MaxValue;
    private ulong _oldestWriterTick = ulong.MaxValue;
    private ulong _writerTick;

    // Behind a full list the tick of an older program stands behind that of a younger one.
    private void PublishOldestWriter()
    {
        var oldest = _firstWriterTick;
        foreach (var tick in _scannedWriterTicks) oldest = Math.Min(oldest, tick);
        Volatile.Write(ref _oldestWriterTick, oldest);
    }

    // The submission of the last such program, zero when a scan has told of all their stores.
    internal ulong UnpublishedWriterTick => HasUnpublishedWrites ? _writerTick : 0;

    // The last submission with such a program in front of the end of the open command buffer, and whether stores for bindings (NoteDeviceAddressWriter) are
    // there that no scan has yet. The program of a segment runs behind that end, in the same submission, and is in front from the next one on.
    private ulong _writerInFrontTick;
    private bool _boundInFront;
    private ulong _laterWriterTick;
    private bool _laterForBindings;

    private void SettleWriters()
    {
        if (_laterWriterTick == 0 || _laterWriterTick == _scheduler.CurrentTick) return;
        _writerInFrontTick = Math.Max(_writerInFrontTick, _laterWriterTick);
        _boundInFront |= _laterForBindings;
        (_laterWriterTick, _laterForBindings) = (0, false);
    }

    // Whether the scan of stores for a binding is still to come.
    internal bool AwaitsBoundStores => _boundInFront || _laterForBindings;

    // Whether a scan is due at the end of the command buffer: behind all such programs, or behind stores for a binding, since a label that comes after those
    // may not pass their report. The scan need not wait for an older one.
    // Neither may it empty the kept stores: that runs completed work, and the buffers it merges can be those of what is submitted with this one.
    internal bool ScansHere()
    {
        SettleWriters();
        return _writeScanRequested && (_boundInFront || _writerTick != _scheduler.CurrentTick) && _faultAreas[_currentArea] == 0 && !_keptListFilling;
    }

    // At the end of a submission.
    internal void CountKeptStores()
    {
        var tick = _scheduler.CurrentTick;
        if (!_writeScanRequested || _writerTick != tick || _keptCounts.Count == MaxKeptCounts) return;
        var slot = _nextKeptCount;
        _nextKeptCount = (slot + 1) % MaxKeptCounts;
        _keptCountBuffer.CopyFrom(_scheduler.Current, FaultBuffer, KeptStoreOffset, (ulong)slot * _keptCountStride, KeptStoreHeaderBytes, destinationAfter: AccessFlags.HostReadBit);
        _keptCounts.Enqueue((tick, slot, _keptListEmptied));
        _scheduler.QueueCompletionAction(() => LandKeptStores(tick), releases: false);
    }

    // What the scans of the completed submissions found, once each.
    private readonly Queue<(ulong Tick, Action Land)> _writeLists = new();

    // In front of the first label or signal that tells the guest of the end of a submission.
    internal void LandStores(ulong completed)
    {
        LandKeptStores(completed);
        LandWriteLists(completed);
    }

    private void LandWriteLists(ulong completed)
    {
        while (_writeLists.TryPeek(out var list) && list.Tick <= completed)
        {
            _writeLists.Dequeue();
            list.Land();
        }
    }

    // Puts the stores of the completed submissions into guest memory.
    private void LandKeptStores(ulong completed)
    {
        if (_landsKeptStores) return;
        _landsKeptStores = true;
        try
        {
            while (_keptCounts.TryPeek(out var count) && count.Tick <= completed)
            {
                _keptCounts.Dequeue();
                // Of a list that was emptied since, the copy in front of that has the stores.
                if (count.List != _keptListEmptied) continue;
                var offset = (ulong)count.Slot * _keptCountStride;
                _keptCountBuffer.Invalidate(offset, KeptStoreHeaderBytes);
                ApplyCompletedKeptStores(MemoryMarshal.Read<uint>(_keptCountBuffer.Mapped[(int)offset..]), count.Tick, count.Tick);
                NoteLanded(count.Tick);
            }
        }
        finally
        {
            _landsKeptStores = false;
        }
    }

    public void ProcessFaultBuffer()
    {
        var waitTick = _faultAreas[_currentArea];
        if (waitTick != 0)
        {
            _scheduler.Wait(waitTick);
            _scheduler.RunCompletedOperations();
            if (_faultAreas[_currentArea] != 0)
            {
                _retryFaultScan = true;
                return;
            }
        }

        // The list is emptied once no scan is in flight, since those still take their stores from it, and scans can follow
        // each other without a gap: wait for them here. That is once per half a list, at a scene change.
        if (_keptListFilling && LastRecordedScanTick < _scheduler.CurrentTick)
        {
            _scheduler.Wait(_scheduler.CurrentTick - 1);
            _scheduler.RunCompletedOperations();
            if (_keptListFilling && !ScanPending) EmptyKeptStores(_keptStoresApplied);
        }

        _retryFaultScan = false;
        var scanWrites = _writeScanRequested;

        var offset = _currentArea * PageFaultAreaSize;
        _downloadBuffer.Mapped.Slice((int)offset, sizeof(ulong)).Clear();
        _downloadBuffer.Flush(offset, sizeof(ulong));
        var writeOffset = _currentArea * PageWriteAreaSize;
        if (scanWrites)
        {
            _writeDownloadBuffer.Mapped.Slice((int)writeOffset, sizeof(ulong)).Clear();
            _writeDownloadBuffer.Flush(writeOffset, sizeof(ulong));
        }

        _ = FaultBuffer;
        // Only the count of the kept stores: there are none in almost every scan, and the list is read once there are.
        var traceOffset = _currentArea * 256UL;
        var keptOffset = traceOffset + TraceRecordBytes;
        var before = stackalloc BufferMemoryBarrier2[3];
        // The scan reads and clears the words; the next markers read and modify them.
        before[0] = ScanBarrier(_faultBuffer, 0, scanWrites ? 2 * _faultBufferSize : _faultBufferSize,
            AccessFlags2.ShaderWriteBit, AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit);
        before[1] = ScanBarrier(_faultBuffer, TraceOffset, TraceRecordBytes, AccessFlags2.ShaderWriteBit,
            AccessFlags2.TransferReadBit | AccessFlags2.TransferWriteBit);
        before[2] = ScanBarrier(_faultBuffer, KeptStoreOffset, KeptStoreHeaderBytes, AccessFlags2.ShaderWriteBit | AccessFlags2.TransferWriteBit,
            AccessFlags2.TransferReadBit);

        _scheduler.EndRendering();
        var vk = _device.Vk;
        var command = new CommandBuffer(_scheduler.Current.Handle);
        _scheduler.Current.NoteMappedMemoryWrite();
        _faultBuffer.NoteGpuWrite(TraceOffset, TraceRecordBytes, PipelineStageFlags.TransferBit);
        _traceDownloadBuffer.NoteGpuWrite(traceOffset, 256, PipelineStageFlags.TransferBit);
        VulkanSynchronization.PipelineBarrier(vk,
            command, PipelineStageFlags.AllCommandsBit, PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.TransferBit, DependencyFlags.ByRegionBit,
            0, null, scanWrites ? 3u : 2u, before, 0, null);
        var runs = PlanScan();
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            RecordScan(command, _pipeline, _sets[_currentArea], runs);
            if (scanWrites) RecordScan(command, _writePipeline, _writeSets[_currentArea], runs);
            var copies = stackalloc BufferCopy[2];
            copies[0] = new BufferCopy(TraceOffset, traceOffset, TraceRecordBytes);
            copies[1] = new BufferCopy(KeptStoreOffset, keptOffset, KeptStoreHeaderBytes);
            vk.CmdCopyBuffer(command, _faultBuffer.Handle, _traceDownloadBuffer.Handle, scanWrites ? 2u : 1u, copies);
        }
        NativeBindingEpoch.Advance();
        var clear = ScanBarrier(_faultBuffer, TraceOffset, TraceRecordBytes, 0, AccessFlags2.TransferWriteBit);
        VulkanSynchronization.PipelineBarrier(vk, command, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, 0, 0, null, 1, &clear, 0, null);
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            vk.CmdFillBuffer(command, _faultBuffer.Handle, TraceOffset, TraceRecordBytes, 0);
        }
        // The next shaders see the cleared bitmaps and records and the host sees the completed lists after the tick.
        var after = stackalloc BufferMemoryBarrier2[5];
        after[0] = before[0];
        after[1] = ScanBarrier(_faultBuffer, TraceOffset, TraceRecordBytes, AccessFlags2.TransferWriteBit, AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit);
        after[2] = ScanBarrier(_downloadBuffer, offset, PageFaultAreaSize, AccessFlags2.ShaderWriteBit, AccessFlags2.HostReadBit);
        after[3] = ScanBarrier(_traceDownloadBuffer, traceOffset, 256, AccessFlags2.TransferWriteBit, AccessFlags2.HostReadBit);
        if (scanWrites) after[4] = ScanBarrier(_writeDownloadBuffer, writeOffset, PageWriteAreaSize, AccessFlags2.ShaderWriteBit, AccessFlags2.HostReadBit);
        VulkanSynchronization.PipelineBarrier(vk,
            command, PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.TransferBit, PipelineStageFlags.AllCommandsBit | PipelineStageFlags.HostBit, 0,
            0, null, scanWrites ? 5u : 4u, after, 0, null);

        var area = _currentArea;
        var scanTick = _scheduler.CurrentTick;
        var keptList = _keptListEmptied;
        // The stores of a program behind this command buffer are for the next scan.
        SettleWriters();
        var runsLater = _laterWriterTick != 0;
        var writer = _writerInFrontTick;
        uint keptStores = 0;
        var inMemory = true;
        var quiet = false;
        if (scanWrites)
        {
            LastRecordedScanTick = scanTick;
            _writeScansInFlight++;
            _writeScanRequested = runsLater;
            _scannedWriterTicks.Enqueue(_firstWriterTick);
            _firstWriterTick = runsLater ? scanTick : ulong.MaxValue;
            _boundInFront = false;
            _writeLists.Enqueue((scanTick, LandWrites));
        }

        void LandWrites()
        {
            // Before the reports: a report names a page, and the kept stores beside the reported ones would then count as
            // older than bytes the GPU wrote.
            _traceDownloadBuffer.Invalidate(keptOffset, KeptStoreHeaderBytes);
            keptStores = MemoryMarshal.Read<uint>(_traceDownloadBuffer.Mapped[(int)keptOffset..]);
            if (keptList == _keptListEmptied)
            {
                var applied = _keptStoresApplied;
                ApplyCompletedKeptStores(keptStores, scanTick, writer);
                NoteLanded(writer);
                quiet = keptStores != 0 && applied == _keptStoresApplied;
                _keptListFilling = keptStores >= MaxKeptStores / 2;
            }
            else
            {
                inMemory = keptStores == 0;
            }

            _writeDownloadBuffer.Invalidate(writeOffset, PageWriteAreaSize);
            var pages = MemoryMarshal.Cast<byte, ulong>(_writeDownloadBuffer.Mapped.Slice((int)writeOffset, (int)PageWriteAreaSize));
            _writeListOverflowed = pages[0] >= MaxPageWrites;
            if (_writeListOverflowed) _writeScanRequested = true;
            var written = Math.Min((uint)pages[0], MaxPageWrites - 1);
            _writeRanges.Clear();
            for (var index = 1; index <= written; index++)
                _writeRanges.Add(pages[index], _pageSize);
            Interlocked.Add(ref DeviceAddressWritePages, written);
            _writeRanges.ForEach((start, size) => _cache.NoteDeviceAddressWrites(start, size));
            _writeRanges.Clear();
            LastProcessedScanTick = Math.Max(LastProcessedScanTick, scanTick);
            _writeScansInFlight--;
            var firstWriter = _scannedWriterTicks.Dequeue();
            if (_writeListOverflowed) _firstWriterTick = Math.Min(_firstWriterTick, firstWriter);
            PublishOldestWriter();
            _cache.NoteStoresReported();
        }

        _scheduler.QueueCompletionAction(() =>
        {
            _traceDownloadBuffer.Invalidate(area * 256UL, TraceRecordBytes);
            var record = MemoryMarshal.Cast<byte, uint>(_traceDownloadBuffer.Mapped.Slice((int)area * 256, (int)TraceRecordBytes));
            if (record[24] == 2)
            {
                var message = $"The shader called an unlinked function: hash=0x{((ulong)record[26] << 32 | record[25]):X16} pc=0x{record[27]:X} target=0x{((ulong)record[29] << 32 | record[28]):X16}.";
                if (StrictCompute) throw SubmissionScheduler.Fatal(message);
                // The wave that found no record ended at the call; like any other compute failure outside strict mode
                // the dispatch's result can be incomplete.
                var unlinked = Interlocked.Increment(ref _unlinkedCalls);
                if (unlinked <= 16 || (unlinked & (unlinked - 1)) == 0)
                    Console.Error.WriteLine($"[GPU][WARN][UNLINKED_CALL] {message} count={unlinked}. The waves that made the call were ended; images can be incorrect. SHARPEMU_STRICT_COMPUTE=0 is set.");
            }
            if (record[16] != 0)
                Console.Error.WriteLine($"[GPU][DEVICE_ADDRESS_FAULT] scan_tick={scanTick} hash=0x{((ulong)record[18] << 32 | record[17]):X16} pc=0x{record[19]:X} address=0x{((ulong)record[21] << 32 | record[20]):X16} stage={record[22]}");
            LandWriteLists(scanTick);
            _downloadBuffer.Invalidate(offset, PageFaultAreaSize);
            _faultWindows.Clear();
            var faults = MemoryMarshal.Cast<byte, ulong>(_downloadBuffer.Mapped.Slice((int)offset, (int)PageFaultAreaSize));
            var count = Math.Min((uint)faults[0], MaxPageFaults - 1);
            for (var index = 1; index <= count; index++)
            {
                if (_cache.NotePageRead(faults[index])) continue;
                var range = _cache.DeviceAddressFaultRange(faults[index], _pageSize);
                _faultWindows.Add(range);
                GuestGpuMemoryHook.SelectDeviceFaultTracePage(faults[index]);
                if (SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Traces(faults[index], _pageSize))
                    SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Trace(faults[index], _pageSize,
                        $"device-address-fault scan_tick={scanTick} callback_tick={_scheduler.CurrentTick} registered={_cache.IsRegionRegistered(faults[index], _pageSize)} reported_count={(uint)faults[0]} retained_count={count}");
                var reported = Interlocked.Increment(ref _reportedFaults);
                // Whether the faulted page is guest memory at all: a page that is mapped lost its reads and stores until
                // now; one that is not is an address no mapping backs.
                var guest = _cache.CanReadGuest(faults[index], _pageSize);
                if (guest) Interlocked.Increment(ref FaultsOnGuestMemory);
                else Interlocked.Increment(ref FaultsOffGuestMemory);
                if (reported <= 16 || (reported & (reported - 1)) == 0)
                {
                    Console.Error.WriteLine($"[GPU][INFO] Accessed non-GPU cached memory at 0x{faults[index]:X16} count={reported} guest={(guest ? 1 : 0)}");
                }
            }

            // The kept stores go into guest memory before their pages get buffers, whose first upload then carries them.
            if (inMemory)
            {
                MapFaultedPages(_faultWindows, scanTick);
                // A scan still in flight takes its stores from the list. A quiet one waits for the writers no scan has seen
                // as well, whose stores may not fit the copy.
                if (_keptListFilling && !ScanPending && _keptCounts.Count == 0 || quiet && !HasUnpublishedWrites) EmptyKeptStores(keptStores);
            }
            else
            {
                // The copy that emptied the list has these stores; it completes first.
                var windows = _faultWindows.ToArray();
                _scheduler.QueueCompletionAction(() => MapFaultedPages(windows, scanTick), releases: false);
            }

            _faultAreas[area] = 0;
        }, releases: false);

        _faultAreas[_currentArea++] = _scheduler.CurrentTick;
        _currentArea %= MaxPendingFaults;
    }

    private void RecordScan(CommandBuffer command, Pipeline pipeline, DescriptorSet set, List<(uint First, uint Count)> runs)
    {
        var vk = _device.Vk;
        vk.CmdBindPipeline(command, PipelineBindPoint.Compute, pipeline);
        vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, _pipelineLayout, 0, 1, &set, 0, null);
        foreach (var (first, count) in runs) vk.CmdDispatchBase(command, first, 0, 0, count, 1, 1);
    }

    private static BufferMemoryBarrier2 ScanBarrier(GpuBuffer buffer, ulong offset, ulong size, AccessFlags2 source, AccessFlags2 destination) => new()
    {
        SType = StructureType.BufferMemoryBarrier2,
        SrcAccessMask = source,
        DstAccessMask = destination,
        SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
        DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
        Buffer = buffer.Handle,
        Offset = offset,
        Size = size,
    };

    private void MapFaultedPages(IReadOnlyList<GuestSpan> windows, ulong scanTick)
    {
        _faultRanges.Clear();
        foreach (var window in windows)
            _faultRanges.Add(window.Address, window.Size);
        _faultRanges.ForEach((start, size) =>
        {
            if (size > uint.MaxValue)
            {
                throw SubmissionScheduler.Fatal("The fault range exceeds the buffer.");
            }

            // Adjacent fault ranges of two mappings join into a range one read cannot cover; each keeps its own buffer.
            if (_cache.CanReadGuest(start, size))
            {
                _ = _cache.FindBuffer(start, size);
            }
            else
            {
                foreach (var window in windows)
                {
                    if (window.Address >= start && window.End <= start + size)
                    {
                        _ = _cache.FindBuffer(window.Address, window.Size);
                    }
                }
            }

            if (SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Traces(start, size))
                SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Trace(start, size,
                    $"device-address-fault-prepared scan_tick={scanTick} submission_tick={_scheduler.CurrentTick} registered={_cache.IsRegionRegistered(start, size)}");
        });
    }

    // The guest may reuse memory once the submission that stored to it has completed, and it writes a page without a buffer
    // unseen. So the stores of a completed scan go into guest memory at once: they stay as they are in the list until it is
    // emptied, and the readback queue reads them past the frames still queued.
    // writer: the last submission that made any of them.
    private void ApplyCompletedKeptStores(uint reported, ulong scanTick, ulong writer)
    {
        const uint piece = 65536;
        var end = Math.Min(reported, MaxKeptStores);
        while (_keptStoresApplied < end)
        {
            var count = Math.Min(end - _keptStoresApplied, piece);
            var offset = KeptStoreOffset + KeptStoreHeaderBytes + _keptStoresApplied * KeptStoreBytes;
            ReadbackPiece[] pieces = [new ReadbackPiece(_faultBuffer, offset, count * KeptStoreBytes)];
            // Outside the queue's lock: the stores wait for writes the guest is making through the emulator.
            if (_cache.AsyncReadback is not { } readback)
            {
                var stores = new byte[count * KeptStoreBytes];
                ReadOnMainQueue(offset, stores);
                _cache.ApplyKeptStores(MemoryMarshal.Cast<byte, KeptStore>(stores), writer);
            }
            else if (readback.TryBegin(pieces, scanTick, out var ticket))
            {
                var stores = new byte[count * KeptStoreBytes];
                readback.Wait(ticket!);
                readback.Complete(ticket!, (_, bytes) => bytes.CopyTo(stores));
                _cache.ApplyKeptStores(MemoryMarshal.Cast<byte, KeptStore>(stores), writer);
            }
            else
            {
                // Every slot is taken, as slow frames can have it: the synchronous one is free on this thread.
                var stores = new byte[count * KeptStoreBytes];
                readback.Read(pieces, scanTick, (_, bytes) => bytes.CopyTo(stores));
                _cache.ApplyKeptStores(MemoryMarshal.Cast<byte, KeptStore>(stores), writer);
            }

            Interlocked.Add(ref KeptStores, count);
            _keptStoresApplied += count;
        }
    }

    // For a device without a queue for readbacks. The copy waits behind all that is queued, but only where shaders have kept stores. It is a
    // submission without a tick: the scheduler can be in the middle of one of its own here.
    private IGpuCommandBufferSource? _storeCommands;
    private nint _storeCommand;
    private Silk.NET.Vulkan.Semaphore _storeTimeline;
    private ulong _storeCopies;

    private void ReadOnMainQueue(ulong offset, Span<byte> stores)
    {
        var vk = _device.Vk;
        var queue = _scheduler.RecordingDevice;
        if (_storeCommands is null)
        {
            var typeInfo = new SemaphoreTypeCreateInfo { SType = StructureType.SemaphoreTypeCreateInfo, SemaphoreType = SemaphoreType.Timeline };
            var semaphoreInfo = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo, PNext = &typeInfo };
            RequireSuccess(vk.CreateSemaphore(_device.Device, &semaphoreInfo, null, out _storeTimeline), "Kept-store semaphore creation");
            _storeCommands = queue.CreateBufferSource();
            _storeCommand = _storeCommands.AllocateBuffers(1)[0];
        }

        var size = (ulong)stores.Length;
        using var download = new GpuBuffer(_device, _scheduler, GpuBufferUsage.Download, 0, BufferUsageFlags.TransferDstBit, size);
        _storeCommands.BeginBuffer(_storeCommand);
        var command = new CommandBuffer(_storeCommand);
        var before = ScanBarrier(_faultBuffer, offset, size, AccessFlags2.ShaderWriteBit | AccessFlags2.TransferWriteBit, AccessFlags2.TransferReadBit);
        VulkanSynchronization.PipelineBarrier(vk, command, PipelineStageFlags.AllCommandsBit, PipelineStageFlags.TransferBit, 0, 0, null, 1, &before, 0, null);
        var copy = new BufferCopy(offset, 0, size);
        vk.CmdCopyBuffer(command, _faultBuffer.Handle, download.Handle, 1, &copy);
        _storeCommands.EndBuffer(_storeCommand, hostRead: true);

        var value = ++_storeCopies;
        var bundle = new SubmitBundle();
        bundle.AddSignal(_storeTimeline.Handle, value);
        lock (queue.QueueGate)
        {
            if (!queue.TrySubmit([_storeCommand], bundle, out var failure))
                throw SubmissionScheduler.Fatal($"The kept-store copy was not submitted: {failure}.");
        }

        var timeline = _storeTimeline;
        var waitInfo = new SemaphoreWaitInfo { SType = StructureType.SemaphoreWaitInfo, SemaphoreCount = 1, PSemaphores = &timeline, PValues = &value };
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.GpuCompletionWait))
            RequireSuccess(vk.WaitSemaphores(_device.Device, &waitInfo, ulong.MaxValue), "The wait for the kept-store copy");
        download.ReadMapped(0, size).CopyTo(stores);
    }

    // Empties the list. The copy before that takes the stores not in guest memory yet and puts them there.
    private void EmptyKeptStores(uint reported)
    {
        var first = _keptStoresApplied;
        // Programs may have added any number since the count was read, unless none has run.
        var stores = (HasUnpublishedWrites ? MaxKeptStores : Math.Min(reported, MaxKeptStores)) - first;
        var size = KeptStoreHeaderBytes + stores * KeptStoreBytes;
        var download = new GpuBuffer(_device, _scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, size);
        download.CopyFrom(_scheduler.Current, _faultBuffer, KeptStoreOffset, 0, KeptStoreHeaderBytes, destinationAfter: AccessFlags.HostReadBit);
        if (stores != 0)
            download.CopyFrom(_scheduler.Current, _faultBuffer, KeptStoreOffset + KeptStoreHeaderBytes + first * KeptStoreBytes, KeptStoreHeaderBytes,
                stores * KeptStoreBytes, destinationAfter: AccessFlags.HostReadBit);
        _faultBuffer.Fill(KeptStoreOffset, KeptStoreHeaderBytes, 0);
        _keptStoresApplied = 0;
        _keptListEmptied++;
        _keptListFilling = false;
        var writer = _writerTick;
        _scheduler.QueueCompletionAction(() =>
        {
            download.Invalidate(0, size);
            ApplyKeptStores(MemoryMarshal.Cast<byte, uint>(download.Mapped[..(int)size]), first, (uint)stores, writer);
            NoteLanded(writer);
            download.Dispose();
        }, releases: false);
    }

    private void ApplyKeptStores(ReadOnlySpan<uint> list, uint first, uint capacity, ulong writer)
    {
        var total = list[0];
        var count = (int)Math.Min(total - Math.Min(first, total), capacity);
        Interlocked.Add(ref KeptStores, count);
        if (total > first + capacity)
        {
            var lost = total - first - capacity;
            var dropped = Interlocked.Add(ref KeptStoresDropped, lost);
            Console.Error.WriteLine($"[GPU][WARN] Shader stores to memory without a buffer exceeded the list: kept={first + capacity} dropped={lost} total_dropped={dropped}");
        }

        _cache.ApplyKeptStores(MemoryMarshal.Cast<uint, KeptStore>(list.Slice((int)(KeptStoreHeaderBytes / 4), count * 4)), writer);
    }

    public void Dispose()
    {
        var vk = _device.Vk;
        vk.DestroyPipeline(_device.Device, _pipeline, null);
        vk.DestroyPipeline(_device.Device, _writePipeline, null);
        vk.DestroyPipelineLayout(_device.Device, _pipelineLayout, null);
        vk.DestroyDescriptorPool(_device.Device, _pool, null);
        vk.DestroyDescriptorSetLayout(_device.Device, _layout, null);
        if (_storeCommands is not null)
        {
            vk.DestroySemaphore(_device.Device, _storeTimeline, null);
            _scheduler.RecordingDevice.ReleaseBufferSource(_storeCommands);
        }

        _downloadBuffer.Dispose();
        _writeDownloadBuffer.Dispose();
        _traceDownloadBuffer.Dispose();
        _keptCountBuffer.Dispose();
        _faultBuffer.Dispose();
    }

    private static void RequireSuccess(Result result, string operation)
    {
        if (result != Result.Success)
        {
            throw SubmissionScheduler.Fatal($"{operation} failed with {result}");
        }
    }
}
