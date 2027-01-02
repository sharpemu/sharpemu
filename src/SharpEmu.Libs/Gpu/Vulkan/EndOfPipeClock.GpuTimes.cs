// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Vulkan;

internal sealed unsafe partial class EndOfPipeClock
{
    internal static long TimesStored;

    private const byte Copying = 1;
    private const byte Unread = 2;
    private readonly Queue<(uint Query, ulong Tick)> _copies = [];
    private readonly byte[] _uses;
    private SubmissionScheduler? _scheduler;
    private GpuBuffer? _times;
    private DeviceTimePipeline? _conversion;

    public bool StoresTimes => _conversion is not null;

    public GpuBuffer Times => _times ?? throw SubmissionScheduler.Fatal("The GPU does not store the times of the end-of-pipe clock.");

    public void EnableGpuTimes(GpuDeviceInfo device, SubmissionScheduler scheduler)
    {
        if (_conversion is not null) return;
        _times ??= new GpuBuffer(device, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, (ulong)_capacity * sizeof(ulong));
        _conversion = new DeviceTimePipeline(device, _times);
        _scheduler = scheduler;
    }

    public bool TryStoreTime(uint query, out long offset)
    {
        offset = -1;
        if (_conversion is not { } conversion || _scheduler is not { } scheduler) return false;
        while (_copies.TryPeek(out var oldest) && scheduler.IsTickKnownComplete(oldest.Tick))
        {
            _copies.Dequeue();
            EndUse(oldest.Query, Copying);
        }

        if (_copies.Count >= _capacity / 4) return false;
        CalibrateWhenOld();
        var recording = scheduler.Current;
        recording.EndRendering();
        var command = new CommandBuffer(recording.Handle);
        var slot = (ulong)query * sizeof(ulong);
        Volatile.Write(ref _uses[query], Copying | Unread);
        _copies.Enqueue((query, scheduler.CurrentTick));
        Barrier(command, PipelineStageFlags.AllCommandsBit, PipelineStageFlags.TransferBit);
        _vk.CmdCopyQueryPoolResults(command, _pool, query, 1, Times.Handle, slot, sizeof(ulong),
            QueryResultFlags.Result64Bit | QueryResultFlags.ResultWaitBit);
        Barrier(command, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit);
        conversion.Record(command, _scale, slot);
        Times.NoteGpuWrite(slot, sizeof(ulong));
        Barrier(command, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit | PipelineStageFlags.ComputeShaderBit);
        Interlocked.Increment(ref TimesStored);
        offset = (long)slot;
        return true;
    }

    private void EndUse(uint query, byte use) => Volatile.Write(ref _uses[query], (byte)(_uses[query] & ~use));

    private void Barrier(CommandBuffer command, PipelineStageFlags sourceStages, PipelineStageFlags destinationStages)
    {
        var barrier = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit,
            DstAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit,
        };
        VulkanSynchronization.PipelineBarrier(_vk, command, sourceStages, destinationStages, 0, 1, &barrier, 0, null, 0, null);
    }

    private void DisposeGpuTimes()
    {
        _conversion?.Dispose();
        _times?.Dispose();
        _conversion = null;
        _times = null;
    }
}
