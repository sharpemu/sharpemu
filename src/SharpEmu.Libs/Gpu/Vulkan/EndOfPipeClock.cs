// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Vulkan;

// The times at which the GPU is done with the work in front of the guest's end-of-pipe clock writes, on the guest's reference clock.
// The command processor passes such a packet long before.
internal sealed unsafe partial class EndOfPipeClock : IDisposable
{
    internal static readonly string[] Extensions = ["VK_KHR_calibrated_timestamps", "VK_EXT_calibrated_timestamps"];

    private const ulong CalibrationAge = EndOfPipe.ReferenceClockFrequency;
    private const int CalibrationLooks = 4;

    private readonly Vk _vk;
    private readonly Device _device;
    private readonly delegate* unmanaged<Device, uint, CalibratedTimestampInfoKHR*, ulong*, ulong*, Result> _calibrate;
    private readonly QueryPool _pool;
    private readonly uint _capacity;
    private readonly DeviceTimeScale _scale;
    private uint _next;
    private ulong _referenceTime;
    private ulong _lastRead;

    private EndOfPipeClock(Vk vk, Device device, nint calibrate, float nanoseconds, uint validBits, uint capacity)
    {
        _vk = vk;
        _device = device;
        _calibrate = (delegate* unmanaged<Device, uint, CalibratedTimestampInfoKHR*, ulong*, ulong*, Result>)calibrate;
        _scale = new DeviceTimeScale(nanoseconds * EndOfPipe.ReferenceClockFrequency / 1e9, 64 - (int)validBits);
        _capacity = capacity;
        _uses = new byte[capacity];
        var info = new QueryPoolCreateInfo { SType = StructureType.QueryPoolCreateInfo, QueryType = QueryType.Timestamp, QueryCount = capacity };
        var result = vk.CreateQueryPool(device, &info, null, out _pool);
        if (result != Result.Success) throw SubmissionScheduler.Fatal($"vkCreateQueryPool failed for the end-of-pipe clock: {result}.");
    }

    // The device needs the extension and host query reset. No more than the capacity can be recorded and not read yet.
    public static EndOfPipeClock? Create(Vk vk, PhysicalDevice physical, Device device, uint queueFamily, string extension, uint capacity)
    {
        vk.GetPhysicalDeviceProperties(physical, out var properties);
        uint count = 0;
        vk.GetPhysicalDeviceQueueFamilyProperties(physical, &count, null);
        var families = new QueueFamilyProperties[count];
        fixed (QueueFamilyProperties* pointer = families) vk.GetPhysicalDeviceQueueFamilyProperties(physical, &count, pointer);
        var validBits = families[queueFamily].TimestampValidBits;
        var calibrate = (nint)vk.GetDeviceProcAddr(device, extension == Extensions[0] ? "vkGetCalibratedTimestampsKHR" : "vkGetCalibratedTimestampsEXT").Handle;
        if (validBits == 0 || calibrate == 0) return null;
        var clock = new EndOfPipeClock(vk, device, calibrate, properties.Limits.TimestampPeriod, validBits, capacity);
        if (clock.TryCalibrate()) return clock;
        clock.Dispose();
        return null;
    }

    // The query of the next time, to read once its recording has completed.
    public uint Take()
    {
        var query = _next;
        while (Volatile.Read(ref _uses[query]) != 0) query = (query + 1) % _capacity;
        _next = (query + 1) % _capacity;
        _vk.ResetQueryPool(_device, _pool, query, 1);
        return query;
    }

    public void Record(RecordingBuffer recording, uint query) =>
        _vk.CmdWriteTimestamp2(new CommandBuffer(recording.StateHandle), PipelineStageFlags2.AllCommandsBit, _pool, query);

    // The two clocks run apart between calibrations: no time is before the one read last, or after now.
    public ulong Read(uint query, bool storedByGpu = false)
    {
        ulong time;
        var result = _vk.GetQueryPoolResults(_device, _pool, query, 1, sizeof(ulong), &time, sizeof(ulong), QueryResultFlags.Result64Bit);
        if (result != Result.Success) throw SubmissionScheduler.Fatal($"vkGetQueryPoolResults failed for the end-of-pipe clock: {result}.");
        CalibrateWhenOld();
        var reached = _scale.Convert(time);
        var read = Math.Max(_lastRead, Math.Min(reached, EndOfPipe.ReadReferenceClock()));
        _lastRead = storedByGpu ? Math.Max(_lastRead, reached) : read;
        if (storedByGpu) EndUse(query, Unread);
        return read;
    }

    private void CalibrateWhenOld()
    {
        if (EndOfPipe.ReadReferenceClock() - _referenceTime > CalibrationAge) TryCalibrate();
    }

    // This thread can lose its core between the looks at the two clocks: the shortest of a few counts.
    private bool TryCalibrate()
    {
        var info = new CalibratedTimestampInfoKHR { SType = StructureType.CalibratedTimestampInfoKhr, TimeDomain = TimeDomainKHR.DeviceKhr };
        var (shortest, device, reference) = (ulong.MaxValue, 0UL, 0UL);
        for (var look = 0; look < CalibrationLooks; look++)
        {
            ulong time, deviation;
            var before = EndOfPipe.ReadReferenceClock();
            if (_calibrate(_device, 1, &info, &time, &deviation) != Result.Success) return false;
            var length = EndOfPipe.ReadReferenceClock() - before;
            if (length >= shortest) continue;
            (shortest, device, reference) = (length, time, before + length / 2);
        }

        _referenceTime = reference;
        _scale.Calibrate(device, reference);
        return true;
    }

    public void Dispose()
    {
        DisposeGpuTimes();
        _vk.DestroyQueryPool(_device, _pool, null);
    }
}
