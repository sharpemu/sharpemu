// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Logging;

namespace SharpEmu.Libs.Agc;

public static partial class AgcExports
{
    private const int MaximumPrepassScanDepth = 8;
    private const uint MaximumPrepassTableEntries = 0x0FFF_FFFF;

    private static readonly bool _deferPrepass =
        Environment.GetEnvironmentVariable("SHARPEMU_AGC_DEFERRED_PREPASS") != "0";

    private static readonly bool _orderedSuspendReset =
        Environment.GetEnvironmentVariable("SHARPEMU_AGC_ORDERED_SUSPEND_RESET") != "0";

    private static readonly SharpEmuLogger PrepassLog = SharpEmuLog.For("Agc");

    private static SubmittedGeometrySnapshots? CaptureOrDeferSubmittedGeometry(
        CpuContext ctx,
        SubmittedGpuState gpuState,
        ulong commandAddress,
        uint dwordCount,
        ReadOnlySpan<byte> commands,
        byte[]? commandBytes = null,
        SubmittedTableBlock? tables = null)
    {
        if (!_retainSubmittedIndexData && !_retainSubmittedVertexData)
        {
            return null;
        }

        if (_deferPrepass && commandAddress != 0 && dwordCount != 0)
        {
            var captured = CapturedPrepassMemory.Rent(ctx.TargetGeneration);
            if (tables is null ? TryScanPrepassBuffer(ctx, captured, commandAddress, dwordCount, commands, 0)
                : TryScanOtherPackets(ctx, captured, MemoryMarshal.Cast<byte, uint>(commands), tables.OtherPackets))
            {
                gpuState.Prepass.Enqueue(gpuState, captured.Context, commandAddress, dwordCount, tables);
                return null;
            }

            captured.Release();
        }

        gpuState.Prepass.Drain();
        return CaptureSubmittedGeometry(ctx, gpuState, commandAddress, dwordCount, commandBytes, tables);
    }

    private static bool TryScanOtherPackets(CpuContext ctx, CapturedPrepassMemory captured, ReadOnlySpan<uint> words, List<int> packets)
    {
        foreach (var word in packets)
        {
            if (!TryCapturePrepassPacket(ctx, captured, words.Slice(word, (int)PacketHeader.Length(words[word])), 0)) return false;
        }

        return true;
    }

    private static bool TryScanPrepassBuffer(
        CpuContext ctx,
        CapturedPrepassMemory captured,
        ulong address,
        uint dwordCount,
        ReadOnlySpan<byte> known,
        int depth)
    {
        if (address == 0 || dwordCount == 0 || depth > MaximumPrepassScanDepth || !captured.Visited.Add((address, dwordCount)))
        {
            return true;
        }

        if ((ulong)dwordCount * sizeof(uint) > MaximumDcbWindowBytes)
        {
            return false;
        }

        var length = (int)dwordCount * sizeof(uint);
        var bytes = captured.Reserve(length);
        if (known.Length == length)
        {
            known.CopyTo(bytes);
        }
        else if (!ctx.Memory.TryRead(address, bytes))
        {
            captured.Unreserve(length);
            return false;
        }

        captured.AddBuffer(address, length);
        var words = MemoryMarshal.Cast<byte, uint>(bytes);
        var offset = 0u;
        while (offset < dwordCount)
        {
            var header = words[(int)offset];
            var packetType = header >> 30;
            if (packetType == 2)
            {
                offset++;
                continue;
            }

            if (packetType != 3)
            {
                return true;
            }

            var packetLength = PacketHeader.Length(header);
            if (offset + packetLength > dwordCount)
            {
                return true;
            }

            if (!TryCapturePrepassPacket(ctx, captured, words.Slice((int)offset, (int)packetLength), depth)) return false;
            offset += packetLength;
        }

        return true;
    }

    private static bool TryCapturePrepassPacket(CpuContext ctx, CapturedPrepassMemory captured, ReadOnlySpan<uint> packet, int depth)
    {
        var opcode = (packet[0] >> 8) & 0xFFu;
        var register = (packet[0] >> 2) & 0x3Fu;
        if ((opcode == ItDrawIndex2 && packet.Length >= 6) || (opcode == ItDrawIndexAuto && packet.Length >= 3))
        {
            return false;
        }

        if (opcode is ItSetShRegIndirect or ItSetUconfigRegIndirect && packet.Length >= 5 &&
            !TryCapturePrepassTable(ctx, captured, (packet[1] | ((ulong)packet[2] << 32)) & ~0x3UL, packet[4] & 0x3FFFu))
        {
            return false;
        }

        if (opcode == ItNop && register is RShRegsIndirect or RUcRegsIndirect && packet.Length >= 4 &&
            !TryCapturePrepassTable(ctx, captured, packet[2] | ((ulong)packet[3] << 32), packet[1]))
        {
            return false;
        }

        return opcode != ItIndirectBuffer || packet.Length < 4 ||
            TryScanPrepassBuffer(ctx, captured, ((ulong)(packet[2] & 0xFFFFu) << 32) | packet[1], packet[3] & 0xFFFFFu, default, depth + 1);
    }

    private static bool TryCapturePrepassTable(CpuContext ctx, CapturedPrepassMemory captured, ulong address, uint entries)
    {
        if (entries == 0)
        {
            return true;
        }

        if (entries > MaximumPrepassTableEntries)
        {
            return false;
        }

        var length = (int)entries * 8;
        if (captured.HasTable(address, length))
        {
            return true;
        }

        var bytes = captured.Reserve(length);
        if (!ctx.Memory.TryRead(address, bytes))
        {
            captured.Unreserve(length);
            return false;
        }

        captured.AddTable(address, length);
        return true;
    }

    private static long _deferredPrepassWalks;

    internal static long DeferredPrepassWalksForTests => Interlocked.Read(ref _deferredPrepassWalks);

    private static void DrainDeferredPrepass(SubmittedGpuState gpuState) => gpuState.Prepass.Drain();

    internal static long CreatedPrepassCapturesForTests => CapturedPrepassMemory.Created;

    internal static void HoldPrepassWalksForTests(ICpuMemory memory, ManualResetEventSlim? hold) =>
        _submittedGpuStates.GetValue(CanonicalMemory(memory), static _ => new SubmittedGpuState()).Prepass.WalkHold = hold;

    private sealed class CapturedPrepassMemory : ICpuMemory
    {
        private const int PooledCount = 8;
        private const int RetainedEntries = 1 << 16;
        private const int RetainedBytes = 8 << 20;
        private const int InitialBytes = 256 * 1024;
        private static readonly System.Collections.Concurrent.ConcurrentQueue<CapturedPrepassMemory> Pool = new();
        private static int _pooled;
        private static long _created;
        private readonly List<(ulong Address, int Offset, int Length)> _buffers = [];
        private readonly Dictionary<ulong, (int Offset, int Length)> _tables = [];
        private byte[] _bytes = new byte[InitialBytes];
        private int _used;

        private CapturedPrepassMemory(Generation generation)
        {
            Context = new CpuContext(this, generation);
            Interlocked.Increment(ref _created);
        }

        public static long Created => Interlocked.Read(ref _created);

        public CpuContext Context { get; }

        public HashSet<(ulong, uint)> Visited { get; } = [];

        public static CapturedPrepassMemory Rent(Generation generation)
        {
            while (Pool.TryDequeue(out var captured))
            {
                Interlocked.Decrement(ref _pooled);
                if (captured.Context.TargetGeneration == generation)
                {
                    return captured;
                }
            }

            return new CapturedPrepassMemory(generation);
        }

        public Span<byte> Reserve(int length)
        {
            if (_bytes.Length - _used < length)
            {
                Array.Resize(ref _bytes, (int)Math.Min(Array.MaxLength, Math.Max((long)_bytes.Length * 2, (long)_used + length)));
            }

            _used += length;
            return _bytes.AsSpan(_used - length, length);
        }

        public void Unreserve(int length) => _used -= length;

        public void AddBuffer(ulong address, int length) => _buffers.Add((address, _used - length, length));

        public bool HasTable(ulong address, int length) => _tables.TryGetValue(address, out var table) && table.Length >= length;

        public void AddTable(ulong address, int length) => _tables[address] = (_used - length, length);

        public bool TryRead(ulong virtualAddress, Span<byte> destination)
        {
            if (_tables.TryGetValue(virtualAddress, out var table) && destination.Length <= table.Length)
            {
                _bytes.AsSpan(table.Offset, destination.Length).CopyTo(destination);
                return true;
            }

            foreach (var (address, offset, length) in _buffers)
            {
                if (virtualAddress >= address && virtualAddress - address <= (ulong)length &&
                    (ulong)destination.Length <= (ulong)length - (virtualAddress - address))
                {
                    _bytes.AsSpan(offset + (int)(virtualAddress - address), destination.Length).CopyTo(destination);
                    return true;
                }
            }

            return false;
        }

        public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source) => false;

        public void Release()
        {
            var retained = _bytes.Length <= RetainedBytes && _tables.Count <= RetainedEntries && Visited.Count <= RetainedEntries;
            _used = 0;
            _buffers.Clear();
            _tables.Clear();
            Visited.Clear();
            if (!retained)
            {
                return;
            }

            if (Interlocked.Increment(ref _pooled) > PooledCount)
            {
                Interlocked.Decrement(ref _pooled);
                return;
            }

            Pool.Enqueue(this);
        }
    }

    private sealed class DeferredPrepassQueue
    {
        private readonly object _gate = new();
        private readonly Queue<(SubmittedGpuState State, CpuContext? Context, ulong Address, uint Dwords, SubmittedTableBlock? Tables)> _pending = new();
        private Thread? _worker;
        private bool _walking;

        public ManualResetEventSlim? WalkHold { get; set; }

        public void Enqueue(SubmittedGpuState state, CpuContext context, ulong address, uint dwords, SubmittedTableBlock? tables)
        {
            Interlocked.Increment(ref _deferredPrepassWalks);
            tables?.AddUser();
            lock (_gate)
            {
                _pending.Enqueue((state, context, address, dwords, tables));
                if (_worker is null)
                {
                    _worker = new Thread(Run)
                    {
                        IsBackground = true,
                        Name = "AGC prepass",
                    };
                    _worker.Start();
                }

                Monitor.PulseAll(_gate);
            }
        }

        public void EnqueueReset(SubmittedGpuState state)
        {
            lock (_gate)
            {
                if (_pending.Count == 0 && !_walking)
                {
                    ResetGeometryCapture(state.GeometryCapture);
                    return;
                }

                _pending.Enqueue((state, null, 0, 0, null));
                Monitor.PulseAll(_gate);
            }
        }

        public void Drain()
        {
            lock (_gate)
            {
                while (_pending.Count != 0 || _walking)
                {
                    Monitor.Wait(_gate);
                }
            }
        }

        private void Run()
        {
            while (true)
            {
                (SubmittedGpuState State, CpuContext? Context, ulong Address, uint Dwords, SubmittedTableBlock? Tables) item;
                lock (_gate)
                {
                    _walking = false;
                    Monitor.PulseAll(_gate);
                    while (_pending.Count == 0)
                    {
                        Monitor.Wait(_gate);
                    }

                    item = _pending.Dequeue();
                    _walking = true;
                }

                WalkHold?.Wait();

                if (item.Context is null)
                {
                    ResetGeometryCapture(item.State.GeometryCapture);
                    continue;
                }

                try
                {
                    _ = CaptureSubmittedGeometry(item.Context, item.State, item.Address, item.Dwords, item.Tables?.Commands, item.Tables);
                }
                catch (Exception exception)
                {
                    PrepassLog.Error(
                        FormattableString.Invariant($"[AGC] The deferred geometry prepass of the submission at 0x{item.Address:X16} failed: ") +
                        exception.Message,
                        exception);
                }
                finally
                {
                    ((CapturedPrepassMemory)item.Context.Memory).Release();
                    item.Tables?.Dispose();
                }
            }
        }
    }
}
