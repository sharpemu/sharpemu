// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Vulkan;

internal sealed class CheckpointRing(int capacity = 1 << 20)
{
    internal sealed record Entry(ulong Sequence, RecordedOperation Operation, ulong SubmitId,
        uint Arg0, uint Arg1, uint Arg2, uint Arg3, ulong Arg4, ulong Vs, ulong Ps, ulong Cs);

    private readonly Entry?[] _entries = new Entry?[ValidateCapacity(capacity)];
    private long _sequence;

    internal ulong NewestSequence => unchecked((ulong)Volatile.Read(ref _sequence));

    private static int ValidateCapacity(int capacity) => capacity > 0 && (capacity & (capacity - 1)) == 0
        ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));

    internal ulong Add(RecordedOperation operation, ulong submitId, uint arg0, uint arg1, uint arg2, uint arg3, ulong arg4,
        ulong vs = 0, ulong ps = 0, ulong cs = 0)
    {
        var sequence = unchecked((ulong)Interlocked.Increment(ref _sequence));
        var entry = new Entry(sequence, operation, submitId, arg0, arg1, arg2, arg3, arg4, vs, ps, cs);
        ref var slot = ref _entries[(int)(sequence & (ulong)(_entries.Length - 1))];
        var previous = Volatile.Read(ref slot);
        // A delayed writer must not replace a newer generation of this slot.
        while (previous is null || previous.Sequence < sequence)
        {
            var observed = Interlocked.CompareExchange(ref slot, entry, previous);
            if (ReferenceEquals(observed, previous))
                break;
            previous = observed;
        }
        return sequence;
    }

    internal Entry? Decode(ulong sequence)
    {
        var entry = Volatile.Read(ref _entries[(int)(sequence & (ulong)(_entries.Length - 1))]);
        return entry?.Sequence == sequence ? entry : null;
    }

    internal string Describe(ulong sequence)
    {
        var entry = Decode(sequence);
        if (entry is null)
            return $"seq={sequence} evicted";
        var text = $"seq={sequence} op={entry.Operation} submit={entry.SubmitId} args={entry.Arg0},{entry.Arg1},{entry.Arg2},{entry.Arg3},0x{entry.Arg4:X16}";
        if (entry.Vs != 0 || entry.Ps != 0)
            text += $" vs=0x{entry.Vs:X16} ps=0x{entry.Ps:X16}";
        if (entry.Cs != 0)
            text += $" cs=0x{entry.Cs:X16}";
        return text;
    }
}

internal static unsafe class GpuCheckpoints
{
    internal const string ExtensionName = "VK_NV_device_diagnostic_checkpoints";
    internal static readonly bool Requested = Environment.GetEnvironmentVariable("SHARPEMU_VK_CHECKPOINTS") == "1";
    private static readonly object? DumpGate = Requested ? new object() : null;
    internal static bool Enabled => _enabled;
    private static volatile bool _enabled;
    private static delegate* unmanaged<CommandBuffer, void*, void> _setCheckpoint;
    private static delegate* unmanaged<Queue, uint*, CheckpointDataNV*, void> _getCheckpointData;
    private static CheckpointRing? _ring;
    private static (string Name, Queue Queue)[]? _queues;
    private static bool _dumped;

    internal static void Initialize(Vk vk, Device device, bool available, Queue main, Queue readback)
    {
        if (!Requested)
            return;
        try
        {
            if (available)
            {
                _setCheckpoint = (delegate* unmanaged<CommandBuffer, void*, void>)vk.GetDeviceProcAddr(device, "vkCmdSetCheckpointNV").Handle;
                _getCheckpointData = (delegate* unmanaged<Queue, uint*, CheckpointDataNV*, void>)vk.GetDeviceProcAddr(device, "vkGetQueueCheckpointDataNV").Handle;
                if (_setCheckpoint != null && _getCheckpointData != null)
                {
                    _ring = new CheckpointRing();
                    var queues = new List<(string, Queue)> { ("graphics/compute/present", main) };
                    if (readback.Handle != 0 && readback.Handle != main.Handle)
                        queues.Add(("readback/transfer", readback));
                    _queues = queues.ToArray();
                    _dumped = false;
                    _enabled = true;
                }
            }
            Console.Error.WriteLine($"[GPU][INFO] checkpoints {(Enabled ? "active" : available ? "inactive (entry points unavailable)" : "inactive (extension unavailable)")}");
        }
        catch (Exception exception)
        {
            _enabled = false;
            try { Console.Error.WriteLine($"[GPU][INFO] checkpoints inactive: {exception.Message}"); } catch { }
        }
    }

    // Called after the presenter's recording workers and asynchronous readback have stopped.
    internal static void Detach()
    {
        lock (DumpGate!)
        {
            _enabled = false;
            _ring = null;
            _queues = null;
        }
    }

    internal static ulong HashProgram(ReadOnlySpan<byte> spirv) =>
        Enabled ? System.IO.Hashing.XxHash3.HashToUInt64(spirv) : 0;

    internal static void RecordReadbackCopy(CommandBuffer buffer, ulong submitId, ulong sourceOffset, ulong destinationOffset, ulong size) =>
        Record(buffer, RecordedOperation.ReadbackCopy, submitId, (uint)sourceOffset, (uint)(sourceOffset >> 32),
            (uint)destinationOffset, (uint)(destinationOffset >> 32), size);

    internal static void Record(CommandBuffer buffer, RecordedOperation operation, ulong submitId,
        uint arg0, uint arg1, uint arg2, uint arg3, ulong arg4, ulong vs = 0, ulong ps = 0, ulong cs = 0)
    {
        try
        {
            var sequence = _ring!.Add(operation, submitId, arg0, arg1, arg2, arg3, arg4, vs, ps, cs);
            _setCheckpoint(buffer, (void*)(nuint)sequence);
        }
        catch { }
    }

    internal static void DumpOnce()
    {
        if (!Enabled)
            return;

        // A concurrent fatal caller must let the first dump finish before it can fail fast.
        // The lost-device query needs no external synchronization and takes no queue locks.
        lock (DumpGate!)
        {
            if (!Enabled || _dumped)
                return;
            _dumped = true;
            DumpQueues();
        }
    }

    private static void DumpQueues()
    {
        try
        {
            Console.Error.WriteLine($"[GPU][ERROR] checkpoints newest_seq={_ring!.NewestSequence}");
            if (_queues is null)
                return;
            foreach (var (name, queue) in _queues)
            {
                try
                {
                    uint count = 0;
                    _getCheckpointData(queue, &count, null);
                    // Bound allocation even if a broken driver returns an invalid count.
                    if (count > 4096)
                        throw new InvalidOperationException($"Invalid checkpoint count {count}");
                    var entries = new CheckpointDataNV[count];
                    for (var index = 0; index < entries.Length; index++)
                        entries[index].SType = StructureType.CheckpointDataNV;
                    fixed (CheckpointDataNV* pointer = entries)
                    {
                        var capacity = count;
                        if (capacity != 0)
                            _getCheckpointData(queue, &count, pointer);
                        Console.Error.WriteLine($"[GPU][ERROR] checkpoints queue={name} count={count}");
                        ulong lowest = ulong.MaxValue, highest = 0;
                        var stages = (PipelineStageFlags)0;
                        for (var index = 0; index < Math.Min(count, capacity); index++)
                        {
                            stages |= entries[index].Stage;
                            var sequence = (ulong)(nuint)entries[index].PCheckpointMarker;
                            lowest = Math.Min(lowest, sequence);
                            highest = Math.Max(highest, sequence);
                            Console.Error.WriteLine($"[GPU][ERROR] checkpoint queue={name} stage={entries[index].Stage} {_ring.Describe(sequence)}");
                        }

                        if ((stages & PipelineStageFlags.TopOfPipeBit) == 0)
                            Console.Error.WriteLine($"[GPU][ERROR] checkpoint queue={name} stage=TopOfPipeBit marker=unavailable");
                        if ((stages & PipelineStageFlags.BottomOfPipeBit) == 0)
                            Console.Error.WriteLine($"[GPU][ERROR] checkpoint queue={name} stage=BottomOfPipeBit marker=unavailable");

                        // Sequence numbers order CPU recording across all threads. Adjacent
                        // entries give context and need not have executed on this queue.
                        if (highest != 0)
                        {
                            var first = lowest > 2 ? lowest - 2 : 1;
                            var last = Math.Min(highest + 8, first + 63);
                            for (var sequence = first; sequence <= last; sequence++)
                                Console.Error.WriteLine($"[GPU][ERROR] checkpoint_window queue={name} {_ring.Describe(sequence)}");
                            // A compute dispatch recorded before the last finished marker may still be in flight
                            // without an intervening barrier; list prior compute dispatches as well.
                            var listed = 0;
                            for (var sequence = first - 1; sequence > 0 && first - sequence <= 16384 && listed < 48; sequence--)
                            {
                                if (_ring.Decode(sequence) is not { Cs: not 0 })
                                    continue;
                                listed++;
                                Console.Error.WriteLine($"[GPU][ERROR] checkpoint_prior_compute queue={name} {_ring.Describe(sequence)}");
                            }
                        }
                    }
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"[GPU][ERROR] checkpoints queue={name} unavailable: {exception.Message}");
                }
            }

        }
        catch { }
    }
}
