// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Vulkan;

// End-of-pipe clock writes: a device timestamp where the release is recorded, converted to the guest's reference clock.
// Titles subtract two of these to time a pass, so both must be taken when the GPU reaches them, not when the packet is
// parsed. Render thread only.
internal sealed unsafe class GpuReferenceClock : IDisposable
{
    internal const string KhrExtension = "VK_KHR_calibrated_timestamps";
    internal const string ExtExtension = "VK_EXT_calibrated_timestamps";
    private const uint Capacity = 1024;
    private const long CalibrationIntervalMs = 1000;

    private sealed class Block(QueryPool pool)
    {
        public readonly QueryPool Pool = pool;
        public uint Used;
        public uint Read;
    }

    private readonly Vk _vk;
    private readonly Device _device;
    private readonly double _period;
    private readonly uint _validBits;
    private readonly delegate* unmanaged<Device, uint, CalibratedTimestampInfoEXT*, ulong*, ulong*, Result> _getTimestamps;
    private readonly List<Block> _blocks = new();
    private readonly Stack<Block> _available = new();
    private Block? _current;
    private ulong _deviceBase;
    private ulong _referenceBase;
    private long _nextCalibration;

    private GpuReferenceClock(Vk vk, Device device, double period, uint validBits, nint getTimestamps)
    {
        (_vk, _device, _period, _validBits) = (vk, device, period, validBits);
        _getTimestamps = (delegate* unmanaged<Device, uint, CalibratedTimestampInfoEXT*, ulong*, ulong*, Result>)getTimestamps;
    }

    // Null when the queue has no timestamps or the device clock cannot be related to the host's.
    internal static GpuReferenceClock? TryCreate(Vk vk, PhysicalDevice physical, Device device, uint queueFamily, string? extension)
    {
        if (extension is null) return null;
        var name = extension == KhrExtension ? "vkGetCalibratedTimestampsKHR" : "vkGetCalibratedTimestampsEXT";
        var proc = (nint)vk.GetDeviceProcAddr(device, name).Handle;
        if (proc == 0) return null;
        vk.GetPhysicalDeviceProperties(physical, out var properties);
        uint count = 0;
        vk.GetPhysicalDeviceQueueFamilyProperties(physical, &count, null);
        var families = new QueueFamilyProperties[count];
        fixed (QueueFamilyProperties* pointer = families)
            vk.GetPhysicalDeviceQueueFamilyProperties(physical, &count, pointer);
        var bits = families[queueFamily].TimestampValidBits;
        if (bits == 0 || properties.Limits.TimestampPeriod <= 0) return null;
        var clock = new GpuReferenceClock(vk, device, properties.Limits.TimestampPeriod, bits, proc);
        return clock.Calibrate() ? clock : null;
    }

    // The next record needs a pool reset, which is not allowed inside a render pass.
    internal bool NeedsReset => _current is null || _current.Used == Capacity;

    // Returns the read of this timestamp, valid once the recording's tick has completed.
    internal Func<ulong> Record(CommandBuffer command)
    {
        if (NeedsReset) _current = Rent(command);
        var block = _current!;
        var index = block.Used++;
        _vk.CmdWriteTimestamp2(command, PipelineStageFlags2.AllCommandsBit, block.Pool, index);
        return () => Read(block, index);
    }

    private Block Rent(CommandBuffer command)
    {
        if (!_available.TryPop(out var block))
        {
            var info = new QueryPoolCreateInfo
            {
                SType = StructureType.QueryPoolCreateInfo,
                QueryType = QueryType.Timestamp,
                QueryCount = Capacity,
            };
            var result = _vk.CreateQueryPool(_device, &info, null, out var pool);
            if (result != Result.Success)
                throw SubmissionScheduler.Fatal($"Cannot create a timestamp query pool: {result}.");
            _blocks.Add(block = new Block(pool));
        }

        (block.Used, block.Read) = (0, 0);
        _vk.CmdResetQueryPool(command, block.Pool, 0, Capacity);
        return block;
    }

    private ulong Read(Block block, uint index)
    {
        ulong value;
        var result = _vk.GetQueryPoolResults(_device, block.Pool, index, 1, sizeof(ulong), &value, sizeof(ulong), QueryResultFlags.Result64Bit);
        if (result != Result.Success)
            throw SubmissionScheduler.Fatal($"Cannot read a completed timestamp query: {result}.");
        if (++block.Read == Capacity) _available.Push(block);
        if (Environment.TickCount64 >= _nextCalibration) Calibrate();
        return Convert(value, _deviceBase, _referenceBase, _period, _validBits);
    }

    // The tightest of a few host reads around the device read bounds the error.
    private bool Calibrate()
    {
        _nextCalibration = Environment.TickCount64 + CalibrationIntervalMs;
        // Time domain zero is the device.
        var info = new CalibratedTimestampInfoEXT { SType = StructureType.CalibratedTimestampInfoExt, TimeDomain = default };
        var best = ulong.MaxValue;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            ulong device, deviation;
            var before = EndOfPipe.ReadReferenceClock();
            if (_getTimestamps(_device, 1, &info, &device, &deviation) != Result.Success) continue;
            var window = EndOfPipe.ReadReferenceClock() - before;
            if (window >= best) continue;
            best = window;
            (_deviceBase, _referenceBase) = (device, before + window / 2);
        }

        return best != ulong.MaxValue;
    }

    // The timestamp may precede the calibration, and may have wrapped in its valid bits.
    internal static ulong Convert(ulong timestamp, ulong deviceBase, ulong referenceBase, double period, uint validBits)
    {
        var shift = 64 - (int)validBits;
        var ticks = unchecked((long)((timestamp - deviceBase) << shift)) >> shift;
        return unchecked(referenceBase + (ulong)(long)(ticks * period * (EndOfPipe.ReferenceClockFrequency / 1e9)));
    }

    public void Dispose()
    {
        foreach (var block in _blocks) _vk.DestroyQueryPool(_device, block.Pool, null);
        _blocks.Clear();
        _available.Clear();
        _current = null;
    }
}
