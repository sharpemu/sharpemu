// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Vulkan;

using System.Text;
using Silk.NET.Vulkan;

/// <summary>
/// Opt-in device-lost diagnostic: SHARPEMU_GPU_CHECKPOINTS=1 enables VK_NV_device_diagnostic_checkpoints
/// and, through DeviceFaultReport, VK_EXT_device_fault when the device has them. Every recorded draw and dispatch then writes a
/// record (kind, vertex/pixel or compute shader hash, pipeline id) into a lock-free ring and sets a
/// checkpoint whose marker is that record's sequence number. When the device is lost, <see cref="Dump"/>
/// reads each queue's checkpoints back (the last markers the GPU reached), decodes them through the ring,
/// and prints the device fault info, once per process. Disabled, each draw only tests one static readonly bool.
/// </summary>
internal static unsafe class GpuHangReport
{
    internal const int RingBits = 20;
    internal const int RingSize = 1 << RingBits;
    private const int RingMask = RingSize - 1;
    private const int FallbackRecords = 16;

    internal static readonly bool Enabled =
        Environment.GetEnvironmentVariable("SHARPEMU_GPU_CHECKPOINTS") == "1";

    internal enum RecordKind : uint
    {
        None = 0,
        Draw,
        DrawIndexed,
        DrawIndexedIndirect,
        DrawIndirect,
        MeshDraw,
        Dispatch,
        DispatchIndirect,
    }

    internal struct Record
    {
        public ulong VertexOrComputeHash;
        public ulong PixelHash;
        public ulong PipelineId;
        public uint Kind;
        public uint Sequence;
    }

    private static Record[]? s_ring;
    private static long s_sequence = -1;
    private static int s_dumped;

    private static Vk? s_vk;
    private static Device s_device;
    // VK_NV_device_diagnostic_checkpoints is loaded by address: Silk.NET's NV extension package is not referenced.
    private static delegate* unmanaged<CommandBuffer, void*, void> s_cmdSetCheckpoint;
    private static delegate* unmanaged<Queue, uint*, CheckpointDataNV*, void> s_getQueueCheckpointData;
    private static (string Name, Queue Queue)[] s_queues = [];

    // The marker is the sequence plus one so that zero never names a record.
    internal static nuint EncodeMarker(long sequence) => (nuint)(sequence + 1);

    internal static bool TryDecodeMarker(nuint marker, out long sequence)
    {
        sequence = (long)marker - 1;
        return sequence >= 0;
    }

    internal static void Register(Vk vk, Device device, bool checkpoints,
        params (string Name, Queue Queue)[] queues)
    {
        s_vk = vk;
        s_device = device;
        if (checkpoints)
        {
            s_cmdSetCheckpoint = (delegate* unmanaged<CommandBuffer, void*, void>)
                vk.GetDeviceProcAddr(device, "vkCmdSetCheckpointNV").Handle;
            s_getQueueCheckpointData = (delegate* unmanaged<Queue, uint*, CheckpointDataNV*, void>)
                vk.GetDeviceProcAddr(device, "vkGetQueueCheckpointDataNV").Handle;
        }

        s_queues = queues;
        s_ring ??= new Record[RingSize];
    }

    /// <summary>Appends a record and returns its marker; used by tests and <see cref="Mark"/>.</summary>
    internal static nuint Append(RecordKind kind, ulong vertexOrComputeHash, ulong pixelHash, ulong pipelineId)
    {
        var ring = s_ring ??= new Record[RingSize];
        var sequence = Interlocked.Increment(ref s_sequence);
        ref var record = ref ring[sequence & RingMask];
        record.VertexOrComputeHash = vertexOrComputeHash;
        record.PixelHash = pixelHash;
        record.PipelineId = pipelineId;
        record.Sequence = (uint)sequence;
        Volatile.Write(ref record.Kind, (uint)kind);
        return EncodeMarker(sequence);
    }

    /// <summary>Records the draw or dispatch about to be recorded into <paramref name="command"/>.</summary>
    internal static void Mark(CommandBuffer command, RecordKind kind, ulong vertexOrComputeHash, ulong pixelHash, ulong pipelineId)
    {
        if (!Enabled || s_cmdSetCheckpoint == null)
        {
            return;
        }

        // The record is complete before its marker reaches the GPU.
        var marker = Append(kind, vertexOrComputeHash, pixelHash, pipelineId);
        s_cmdSetCheckpoint(command, (void*)marker);
    }

    internal static bool TryGetRecord(long sequence, out Record record)
    {
        record = default;
        var ring = s_ring;
        if (ring is null || sequence < 0 || sequence > Volatile.Read(ref s_sequence))
        {
            return false;
        }

        record = ring[sequence & RingMask];
        // A wrapped slot holds a newer sequence than the one asked for.
        return record.Kind != 0 && record.Sequence == (uint)sequence;
    }

    internal static string Describe(nuint marker)
    {
        if (!TryDecodeMarker(marker, out var sequence))
        {
            return $"marker=0x{(ulong)marker:X} (no record)";
        }

        if (!TryGetRecord(sequence, out var record))
        {
            return $"marker={sequence} (record overwritten or unknown)";
        }

        return FormatRecord(sequence, in record);
    }

    internal static string FormatRecord(long sequence, in Record record)
    {
        var kind = (RecordKind)record.Kind;
        return kind is RecordKind.Dispatch or RecordKind.DispatchIndirect
            ? $"marker={sequence} kind={KindName(kind)} cs=0x{record.VertexOrComputeHash:X16} pipeline={record.PipelineId}"
            : $"marker={sequence} kind={KindName(kind)} vs=0x{record.VertexOrComputeHash:X16} ps=0x{record.PixelHash:X16} pipeline={record.PipelineId}";
    }

    private static string KindName(RecordKind kind) => kind switch
    {
        RecordKind.Draw => "draw",
        RecordKind.DrawIndexed => "draw_indexed",
        RecordKind.DrawIndexedIndirect => "draw_indexed_indirect",
        RecordKind.DrawIndirect => "draw_indirect",
        RecordKind.MeshDraw => "mesh_draw",
        RecordKind.Dispatch => "dispatch",
        RecordKind.DispatchIndirect => "dispatch_indirect",
        _ => "unknown",
    };

    /// <summary>The newest records, oldest first.</summary>
    internal static List<string> RecentRecords(int count)
    {
        var lines = new List<string>();
        var last = Volatile.Read(ref s_sequence);
        for (var sequence = Math.Max(0, last - count + 1); sequence <= last; sequence++)
        {
            if (TryGetRecord(sequence, out var record))
            {
                lines.Add(FormatRecord(sequence, in record));
            }
        }

        return lines;
    }

    /// <summary>
    /// Prints what the GPU was executing when the device was lost. Runs at most once per process and never throws.
    /// </summary>
    internal static void Dump(string reason)
    {
        if (!Enabled || s_vk is null || Interlocked.Exchange(ref s_dumped, 1) != 0)
        {
            return;
        }

        try
        {
            Console.Error.WriteLine($"[GPU][HANG] device lost: {reason}");
            DumpCheckpoints();
            // VK_EXT_device_fault is shared with SHARPEMU_DEVICE_FAULT_REPORT: its report names the fault address and buffers.
            DeviceFaultReport.Write();
            Console.Error.WriteLine($"[GPU][HANG] last {FallbackRecords} recorded draws/dispatches (oldest first):");
            foreach (var line in RecentRecords(FallbackRecords))
            {
                Console.Error.WriteLine($"[GPU][HANG]   {line}");
            }

            Console.Error.Flush();
        }
        catch (Exception exception)
        {
            try
            {
                Console.Error.WriteLine($"[GPU][HANG] report failed: {exception.Message}");
            }
            catch
            {
            }
        }
    }

    /// <summary>When a read of a completed query is NotReady, the device may already be lost; report it if so.</summary>
    internal static void DumpIfDeviceLost(string reason)
    {
        if (!Enabled || s_vk is not { } vk)
        {
            return;
        }

        try
        {
            if (vk.DeviceWaitIdle(s_device) == Result.ErrorDeviceLost)
            {
                Dump(reason);
            }
        }
        catch
        {
        }
    }

    private static void DumpCheckpoints()
    {
        if (s_getQueueCheckpointData == null)
        {
            Console.Error.WriteLine("[GPU][HANG] checkpoints unavailable (VK_NV_device_diagnostic_checkpoints not enabled)");
            return;
        }

        foreach (var (name, queue) in s_queues)
        {
            try
            {
                uint count = 0;
                s_getQueueCheckpointData(queue, &count, null);
                if (count == 0)
                {
                    Console.Error.WriteLine($"[GPU][HANG] queue={name} no checkpoint data");
                    continue;
                }

                var data = new CheckpointDataNV[count];
                for (var index = 0; index < data.Length; index++)
                {
                    data[index].SType = StructureType.CheckpointDataNV;
                }

                fixed (CheckpointDataNV* pointer = data)
                {
                    s_getQueueCheckpointData(queue, &count, pointer);
                }

                for (var index = 0; index < count; index++)
                {
                    var entry = data[index];
                    Console.Error.WriteLine(
                        $"[GPU][HANG] queue={name} stage={entry.Stage} {Describe((nuint)entry.PCheckpointMarker)}");
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"[GPU][HANG] queue={name} checkpoint read failed: {exception.Message}");
            }
        }
    }
}
