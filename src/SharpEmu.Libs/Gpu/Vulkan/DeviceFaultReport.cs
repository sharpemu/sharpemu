// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Vulkan;

// Device fault report (SHARPEMU_DEVICE_FAULT_REPORT=1): on a lost device, print the driver's fault report
// (VK_EXT_device_fault), the live and released buffers around each reported address, and recent BDA table writes.
internal static unsafe class DeviceFaultReport
{
    internal static readonly bool Requested = Environment.GetEnvironmentVariable("SHARPEMU_DEVICE_FAULT_REPORT") == "1";

    internal enum ReleaseReason
    {
        DirectDispose,
        CollectionClean,
        CollectionDownloaded,
        OverlapMerge,
        Shutdown,
        ShutdownDownloaded,
    }

    private readonly record struct TickSnapshot(ulong Current, ulong Submitted, ulong KnownCompleted)
    {
        public static TickSnapshot Capture(SubmissionScheduler scheduler)
        {
            var current = scheduler.CurrentTick;
            return new(current, scheduler.LastSubmittedTickInLedger(current), scheduler.CompletedTick);
        }

        public override string ToString() => $"current={Current},submitted={Submitted},known_completed={KnownCompleted}";
    }

    private readonly record struct BufferEvent(long Sequence, DateTimeOffset Time, TickSnapshot Ticks)
    {
        public static BufferEvent Capture(SubmissionScheduler scheduler) =>
            new(Interlocked.Increment(ref _sequence), DateTimeOffset.UtcNow, TickSnapshot.Capture(scheduler));

        public override string ToString() => $"{Time:O} {Ticks}";
    }

    private readonly record struct TrackedBuffer(ulong Size, GpuBufferUsage Usage, ulong CpuAddress, BufferEvent Created,
        ReleaseReason Reason = ReleaseReason.DirectDispose, ulong ClearTick = 0);
    private readonly record struct ReleasedBuffer(ulong Address, TrackedBuffer Buffer, BufferEvent Released);
    private readonly record struct BdaWrite(ulong FirstPage, ulong PageCount, ulong FirstAddress, ulong Tick)
    {
        public bool Covers(ulong page) => page >= FirstPage && page - FirstPage < PageCount;
        public ulong AddressAt(ulong page) => FirstAddress == 0 ? 0 : FirstAddress + (page - FirstPage) * GuestBufferCache.CachingPageSize;
    }

    private static class History
    {
        internal static readonly ConcurrentDictionary<ulong, TrackedBuffer> Buffers = new();
        internal static readonly ConcurrentQueue<ReleasedBuffer> Released = new();
        internal static readonly ConcurrentQueue<BdaWrite> BdaWrites = new();
        internal static readonly ManualResetEventSlim Done = new(false);
    }

    private static Vk? _vk;
    private static Device _device;
    private static SubmissionScheduler? _scheduler;
    private static int _written;
    private static long _sequence;

    internal static void Attach(Vk vk, Device device, bool vendorBinary)
    {
        _device = device;
        _written = 0;
        History.Done.Reset();
        _vk = vk;
        Console.Error.WriteLine($"[GPU][FAULT] VK_EXT_device_fault enabled vendor_binary={(vendorBinary ? 1 : 0)}");
    }

    internal static void Detach(Device device)
    {
        if (_vk is null || _device.Handle != device.Handle) return;
        _vk = null;
        _scheduler = null;
        History.Buffers.Clear();
        History.Released.Clear();
        History.BdaWrites.Clear();
    }

    internal static void SetScheduler(Device device, SubmissionScheduler scheduler)
    {
        if (_device.Handle == device.Handle)
            Volatile.Write(ref _scheduler, scheduler);
    }

    // The history is read only by a report the driver can give (Attach): without VK_EXT_device_fault none is kept.
    internal static void Track(ulong deviceAddress, ulong size, GpuBufferUsage usage, ulong cpuAddress, SubmissionScheduler scheduler)
    {
        if (_vk is not null)
            History.Buffers[deviceAddress] = new(size, usage, cpuAddress, BufferEvent.Capture(scheduler));
    }

    internal static void MarkRetirement(ulong deviceAddress, ReleaseReason reason, ulong clearTick)
    {
        if (_vk is not null && History.Buffers.TryGetValue(deviceAddress, out var buffer))
            History.Buffers.TryUpdate(deviceAddress, buffer with { Reason = reason, ClearTick = clearTick }, buffer);
    }

    internal static void Untrack(ulong deviceAddress, SubmissionScheduler scheduler)
    {
        if (_vk is null || !History.Buffers.TryRemove(deviceAddress, out var buffer)) return;
        History.Released.Enqueue(new(deviceAddress, buffer, BufferEvent.Capture(scheduler)));
        while (History.Released.Count > 4096 && History.Released.TryDequeue(out _))
        {
        }
    }

    internal static void NoteBdaWrite(ulong firstPage, ulong pageCount, ulong firstAddress, ulong tick)
    {
        if (_vk is null) return;
        History.BdaWrites.Enqueue(new(firstPage, pageCount, firstAddress, tick));
        while (History.BdaWrites.Count > 262144 && History.BdaWrites.TryDequeue(out _))
        {
        }
    }

    // Every lost-device fatal waits here, so the first report is complete before any of them stops the process.
    internal static void Write()
    {
        var vk = _vk;
        if (vk is null) return;
        if (Interlocked.Exchange(ref _written, 1) != 0)
        {
            History.Done.Wait(TimeSpan.FromSeconds(20));
            return;
        }

        var report = new StringBuilder();
        try
        {
            var now = Volatile.Read(ref _scheduler) is { } scheduler ? TickSnapshot.Capture(scheduler) : (TickSnapshot?)null;
            report.AppendLine($"[GPU][FAULT] now={DateTimeOffset.UtcNow:O} {now?.ToString() ?? "scheduler unavailable"}");
            var get = (delegate* unmanaged<Device, DeviceFaultCountsEXT*, DeviceFaultInfoEXT*, Result>)
                vk.GetDeviceProcAddr(_device, "vkGetDeviceFaultInfoEXT").Handle;
            if (get is null)
            {
                report.AppendLine("[GPU][FAULT] vkGetDeviceFaultInfoEXT is unavailable");
                return;
            }

            var counts = new DeviceFaultCountsEXT { SType = StructureType.DeviceFaultCountsExt };
            var result = get(_device, &counts, null);
            report.AppendLine($"[GPU][FAULT] counts result={result} addresses={counts.AddressInfoCount} vendor={counts.VendorInfoCount} binary={counts.VendorBinarySize}");
            if (result != Result.Success && result != Result.Incomplete) return;
            var addresses = new DeviceFaultAddressInfoEXT[Math.Max(1, checked((int)counts.AddressInfoCount))];
            var vendors = new DeviceFaultVendorInfoEXT[Math.Max(1, checked((int)counts.VendorInfoCount))];
            var binary = new byte[Math.Max(1, checked((int)counts.VendorBinarySize))];
            fixed (DeviceFaultAddressInfoEXT* addressInfos = addresses)
            fixed (DeviceFaultVendorInfoEXT* vendorInfos = vendors)
            fixed (byte* binaryData = binary)
            {
                var info = new DeviceFaultInfoEXT
                {
                    SType = StructureType.DeviceFaultInfoExt,
                    PAddressInfos = counts.AddressInfoCount != 0 ? addressInfos : null,
                    PVendorInfos = counts.VendorInfoCount != 0 ? vendorInfos : null,
                    PVendorBinaryData = counts.VendorBinarySize != 0 ? binaryData : null,
                };
                result = get(_device, &counts, &info);
                report.AppendLine($"[GPU][FAULT] info result={result} description=\"{Text(info.Description)}\"");
                if (result != Result.Success && result != Result.Incomplete) return;
                var live = History.Buffers.ToArray();
                Array.Sort(live, (left, right) => left.Key.CompareTo(right.Key));
                var released = History.Released.ToArray();
                var bdaWrites = History.BdaWrites.ToArray();
                var seen = new HashSet<(DeviceFaultAddressTypeEXT, ulong)>();
                for (var index = 0u; index < counts.AddressInfoCount; index++)
                {
                    var address = addressInfos[index];
                    if (!seen.Add((address.AddressType, address.ReportedAddress))) continue;
                    report.AppendLine(
                        $"[GPU][FAULT] address[{index}] type={address.AddressType} reported=0x{address.ReportedAddress:X16} precision=0x{address.AddressPrecision:X}");
                    DescribeBuffers(report, live, released, bdaWrites, now, address.ReportedAddress);
                    DescribeTableWritersOf(report, bdaWrites, address.ReportedAddress, address.AddressPrecision);
                }

                for (var index = 0u; index < counts.VendorInfoCount; index++)
                {
                    var vendor = vendorInfos[index];
                    report.AppendLine(
                        $"[GPU][FAULT] vendor code=0x{vendor.VendorFaultCode:X} data=0x{vendor.VendorFaultData:X} description=\"{Text(vendor.Description)}\"");
                }

                if (counts.VendorBinarySize != 0)
                {
                    var path = Path.Combine(Path.GetTempPath(), $"sharpemu-device-fault-{Environment.ProcessId}.bin");
                    File.WriteAllBytes(path, binary.AsSpan(0, checked((int)counts.VendorBinarySize)).ToArray());
                    report.AppendLine($"[GPU][FAULT] vendor binary written: {path}");
                }
            }
        }
        catch (Exception exception)
        {
            report.AppendLine($"[GPU][FAULT] report failed: {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            try
            {
                Console.Error.Write(report.ToString());
                Console.Error.Flush();
            }
            finally
            {
                History.Done.Set();
            }
        }
    }

    private static void DescribeBuffers(StringBuilder report, KeyValuePair<ulong, TrackedBuffer>[] live,
        ReleasedBuffer[] released, BdaWrite[] bdaWrites, TickSnapshot? now, ulong address)
    {
        var low = 0;
        var high = live.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (live[middle].Key <= address) low = middle + 1;
            else high = middle;
        }

        for (var index = Math.Max(0, low - 2); index < low; index++)
        {
            var (start, buffer) = (live[index].Key, live[index].Value);
            var end = start + buffer.Size;
            var relation = address < end ? "inside" : $"past_end_by=0x{address - end:X}";
            report.AppendLine(
                $"[GPU][FAULT]   buffer 0x{start:X16}..0x{end:X16} size=0x{buffer.Size:X} usage={buffer.Usage} cpu=0x{buffer.CpuAddress:X16} seq={buffer.Created.Sequence} {relation} created={buffer.Created}");
        }

        if (low < live.Length)
        {
            var (start, buffer) = (live[low].Key, live[low].Value);
            report.AppendLine(
                $"[GPU][FAULT]   next buffer 0x{start:X16} size=0x{buffer.Size:X} usage={buffer.Usage} cpu=0x{buffer.CpuAddress:X16} gap=0x{start - address:X} seq={buffer.Created.Sequence} created={buffer.Created}");
        }

        foreach (var entry in released)
        {
            var buffer = entry.Buffer;
            if (address >= entry.Address && address - entry.Address < buffer.Size)
            {
                report.AppendLine(
                    $"[GPU][FAULT]   released buffer 0x{entry.Address:X16} size=0x{buffer.Size:X} usage={buffer.Usage} cpu=0x{buffer.CpuAddress:X16} seq={buffer.Created.Sequence}..{entry.Released.Sequence} created={buffer.Created} released={entry.Released} reason={buffer.Reason} bda_clear_tick={buffer.ClearTick}");
                if (buffer.CpuAddress != 0)
                    DescribeBdaWrites(report, bdaWrites, now, buffer.CpuAddress + (address - entry.Address));
            }
        }
    }

    // Which guest pages' device-address table entries were last written to point at the faulting device page, and whether
    // a later write (unregistration zero fill or another buffer) replaced each of them. Entries map one guest caching page.
    private static void DescribeTableWritersOf(StringBuilder report, BdaWrite[] writes, ulong address, ulong precision)
    {
        var page = GuestBufferCache.CachingPageSize;
        var low = address & ~(Math.Max(precision, 1) - 1);
        var high = low + Math.Max(precision, 1);
        var found = 0;
        for (var index = writes.Length - 1; index >= 0 && found < 8; index--)
        {
            var write = writes[index];
            if (write.FirstAddress == 0) continue;
            var end = write.FirstAddress + write.PageCount * page;
            if (high <= write.FirstAddress || low >= end) continue;
            var slot = write.FirstPage + (low > write.FirstAddress ? (low - write.FirstAddress) / page : 0);
            var replaced = "none";
            for (var later = index + 1; later < writes.Length; later++)
            {
                if (writes[later].Covers(slot))
                {
                    replaced = $"0x{writes[later].AddressAt(slot):X16}@{writes[later].Tick}";
                    break;
                }
            }
            found++;
            report.AppendLine($"[GPU][FAULT]   table writer slot=0x{slot:X} guest=0x{slot * page:X16} wrote=0x{write.AddressAt(slot):X16}@{write.Tick} " +
                $"run=0x{write.FirstAddress:X16}+{write.PageCount}p later={replaced}");
        }

        if (found == 0)
            report.AppendLine($"[GPU][FAULT]   table writer none of the last {writes.Length} table writes pointed at this page");
    }

    private static void DescribeBdaWrites(StringBuilder report, BdaWrite[] writes, TickSnapshot? now, ulong inferredGuestAddress)
    {
        var page = inferredGuestAddress >> GuestBufferCache.CachingPageBits;
        BdaWrite? recorded = null;
        BdaWrite? submitted = null;
        BdaWrite? completed = null;
        for (var index = writes.Length - 1; index >= 0; index--)
        {
            var write = writes[index];
            if (!write.Covers(page)) continue;
            recorded ??= write;
            if (now is not { } ticks) break;
            if (write.Tick <= ticks.Submitted) submitted ??= write;
            if (write.Tick <= ticks.KnownCompleted)
            {
                completed = write;
                break;
            }
        }

        string Describe(BdaWrite? write) => write is { } entry ? $"0x{entry.AddressAt(page):X16}@{entry.Tick}" : "unknown";
        report.AppendLine($"[GPU][FAULT]     bda slot=0x{page:X} inferred_guest=0x{inferredGuestAddress:X16} " +
            $"last_recorded={Describe(recorded)} last_submitted={Describe(submitted)} last_known_completed={Describe(completed)}");
    }

    private static string Text(byte* text) => Marshal.PtrToStringUTF8((nint)text) ?? string.Empty;
}
