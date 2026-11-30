// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;

namespace SharpEmu.Libs.Gpu.Rendering;

internal enum IndirectGuardKind : uint
{
    Dispatch = 0,
    DrawIndexed = 1,
    DrawAuto = 2,
}

[Flags]
internal enum IndirectGuardReason : uint
{
    None = 0,
    CountClamped = 1u << 0,
    InstanceCap = 1u << 1,
    FirstIndexOutOfRange = 1u << 2,
}

internal readonly record struct DispatchClampResult(uint X, uint Y, uint Z, IndirectGuardReason Reason);

internal readonly record struct DrawIndexedClampResult(
    uint IndexCount,
    uint InstanceCount,
    uint FirstIndex,
    uint VertexOffset,
    uint FirstInstance,
    IndirectGuardReason Reason);

internal readonly record struct DrawAutoClampResult(
    uint VertexCount,
    uint InstanceCount,
    uint FirstVertex,
    uint FirstInstance,
    IndirectGuardReason Reason);

// Reference clamp rules, configuration, and ring-buffer constants for the GPU-side indirect argument guard.
// SpirvIndirectGuard implements the exact same rules on the GPU.
internal static class IndirectArgumentGuard
{
    public const uint MaxInstanceCount = 1u << 20;
    public const uint MaxAutoVertexCount = 1u << 25;
    public const uint SlotBytes = 32;
    public const uint SlotWords = SlotBytes / sizeof(uint);
    public const uint LogRingCapacity = 256;
    public const uint LogHeaderWords = 4;
    public const uint LogRecordWords = 12;
    public const ulong LogBufferBytes = (LogHeaderWords + LogRingCapacity * LogRecordWords) * sizeof(uint);

    // Default ON; SHARPEMU_INDIRECT_GUARD=0 disables the GPU guard for A/B testing only.
    public static bool Enabled { get; } = ParseEnabled(Environment.GetEnvironmentVariable("SHARPEMU_INDIRECT_GUARD"));

    // Default OFF; SHARPEMU_INDIRECT_GUARD_LOG=1 records clamped indirect arguments into a host-visible ring buffer.
    public static bool LogEnabled { get; } = ParseLogEnabled(Environment.GetEnvironmentVariable("SHARPEMU_INDIRECT_GUARD_LOG"));

    public static bool ParseEnabled(string? value) => !string.Equals(value, "0", StringComparison.Ordinal);

    public static bool ParseLogEnabled(string? value) => string.Equals(value, "1", StringComparison.Ordinal);

    // Dispatch group counts exceeding maxComputeWorkGroupCount on any axis violate Vulkan validity
    // (VUID-VkDispatchIndirectCommand-x/y/z-0041x), so all three output axes are zeroed.
    public static DispatchClampResult ClampDispatch(
        uint groupsX, uint groupsY, uint groupsZ,
        uint maxX, uint maxY, uint maxZ,
        int axisX = 0, int axisY = 1, int axisZ = 2)
    {
        if ((uint)axisX > 2 || (uint)axisY > 2 || (uint)axisZ > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(axisX), "Physical axis mapping must be in 0..2.");
        }

        ReadOnlySpan<uint> physicalLimits = [maxX, maxY, maxZ];
        var over = groupsX > physicalLimits[axisX] ||
                   groupsY > physicalLimits[axisY] ||
                   groupsZ > physicalLimits[axisZ];
        if (over)
        {
            return new DispatchClampResult(0, 0, 0, IndirectGuardReason.CountClamped);
        }

        Span<uint> output = stackalloc uint[3];
        output[axisX] = groupsX;
        output[axisY] = groupsY;
        output[axisZ] = groupsZ;
        return new DispatchClampResult(output[0], output[1], output[2], IndirectGuardReason.None);
    }

    // Indexed draw: clamp indexCount to boundIndexRange - firstIndex (0 if firstIndex >= boundIndexRange),
    // and drop instanceCount > maxInstanceCount to 0.
    public static DrawIndexedClampResult ClampDrawIndexed(
        uint indexCount, uint instanceCount, uint firstIndex, uint vertexOffset, uint firstInstance,
        uint boundIndexRange, uint maxInstanceCount = MaxInstanceCount)
    {
        var inRange = firstIndex < boundIndexRange;
        var room = inRange ? boundIndexRange - firstIndex : 0u;
        var indexOver = indexCount > room;
        var clampedIndex = indexOver ? room : indexCount;
        var clampedFirst = inRange ? firstIndex : 0u;
        var instOver = instanceCount > maxInstanceCount;
        var clampedInst = instOver ? 0u : instanceCount;

        var reason = IndirectGuardReason.None;
        if (indexOver)
        {
            reason |= IndirectGuardReason.CountClamped;
            if (!inRange)
            {
                reason |= IndirectGuardReason.FirstIndexOutOfRange;
            }
        }

        if (instOver)
        {
            reason |= IndirectGuardReason.InstanceCap;
        }

        return new DrawIndexedClampResult(clampedIndex, clampedInst, clampedFirst, vertexOffset, firstInstance, reason);
    }

    // Non-indexed indirect draw (DrawAuto): drop absurd vertexCount or instanceCount to 0.
    public static DrawAutoClampResult ClampDrawAuto(
        uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance,
        uint maxVertexCount = MaxAutoVertexCount, uint maxInstanceCount = MaxInstanceCount)
    {
        var vtxOver = vertexCount > maxVertexCount;
        var clampedVtx = vtxOver ? 0u : vertexCount;
        var instOver = instanceCount > maxInstanceCount;
        var clampedInst = instOver ? 0u : instanceCount;

        var reason = IndirectGuardReason.None;
        if (vtxOver) reason |= IndirectGuardReason.CountClamped;
        if (instOver) reason |= IndirectGuardReason.InstanceCap;

        return new DrawAutoClampResult(clampedVtx, clampedInst, firstVertex, firstInstance, reason);
    }
}

// Drains the GPU-written diagnostic ring buffer on the CPU without writing back to GPU memory,
// formatting rate-limited [GPU][IGUARD] diagnostic lines.
internal sealed class IndirectGuardLogDrainer
{
    private const int MaxTrackedKeys = 1024;

    private readonly (uint X, uint Y, uint Z) _maxComputeWorkGroupCount;
    private readonly uint _capacity;
    private readonly uint _mask;
    private readonly uint _maxInstanceCount;
    private readonly int _burstLimit;
    private readonly Dictionary<(IndirectGuardKind Kind, ulong ShaderHash), ulong> _hitsByKey = new();
    private uint _drainedSequence;
    private ulong _overflowHits;

    public IndirectGuardLogDrainer(
        (uint X, uint Y, uint Z) maxComputeWorkGroupCount,
        uint capacity = IndirectArgumentGuard.LogRingCapacity,
        uint maxInstanceCount = IndirectArgumentGuard.MaxInstanceCount,
        int burstLimit = 8)
    {
        if (capacity == 0 || (capacity & (capacity - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Log ring capacity must be a non-zero power of two.");
        }

        _maxComputeWorkGroupCount = maxComputeWorkGroupCount;
        _capacity = capacity;
        _mask = capacity - 1;
        _maxInstanceCount = maxInstanceCount;
        _burstLimit = Math.Max(1, burstLimit);
    }

    public ulong TotalEvents { get; private set; }

    public ulong TotalDropped { get; private set; }

    public int Drain(ReadOnlySpan<uint> words, Action<string> emit)
    {
        var requiredWords = checked((int)(IndirectArgumentGuard.LogHeaderWords + _capacity * IndirectArgumentGuard.LogRecordWords));
        if (words.Length < requiredWords)
        {
            return 0;
        }

        var totalWritten = words[0];
        var pending = unchecked(totalWritten - _drainedSequence);
        if (pending == 0)
        {
            return 0;
        }

        if (pending > _capacity)
        {
            var dropped = pending - _capacity;
            _drainedSequence = unchecked(totalWritten - _capacity);
            TotalDropped += dropped;
            emit(string.Create(CultureInfo.InvariantCulture,
                $"[GPU][IGUARD] ring_overflow dropped={dropped} total_dropped={TotalDropped} write_seq={totalWritten}"));
        }

        var drained = 0;
        while (_drainedSequence != totalWritten)
        {
            var seq = _drainedSequence;
            var expectedStamp = unchecked(seq + 1);
            var entry = (int)(IndirectArgumentGuard.LogHeaderWords + (seq & _mask) * IndirectArgumentGuard.LogRecordWords);
            var stamp = words[entry + 0];
            if (stamp != expectedStamp)
            {
                if (stamp == 0 || unchecked((int)(stamp - expectedStamp)) < 0)
                {
                    // This slot's GPU invocation has not finished writing its payload and stamp yet.
                    break;
                }

                // The ring wrapped past this slot while draining.
                TotalDropped++;
                _drainedSequence = unchecked(seq + 1);
                continue;
            }

            var kindAndReason = words[entry + 1];
            var kind = (IndirectGuardKind)(kindAndReason & 0xFFFFu);
            var reason = (IndirectGuardReason)(kindAndReason >> 16);
            var guestAddress = ((ulong)words[entry + 3] << 32) | words[entry + 2];
            var shaderHash = ((ulong)words[entry + 5] << 32) | words[entry + 4];
            var w0 = words[entry + 6];
            var w1 = words[entry + 7];
            var w2 = words[entry + 8];
            var w3 = words[entry + 9];
            var w4 = words[entry + 10];
            var limit0 = words[entry + 11];

            _drainedSequence = unchecked(seq + 1);
            drained++;
            TotalEvents++;

            var hit = CountHit(kind, shaderHash);
            if (ShouldEmit(hit))
            {
                emit(FormatLine(kind, reason, guestAddress, shaderHash, w0, w1, w2, w3, w4, limit0, hit, TotalEvents));
            }
        }

        return drained;
    }

    private ulong CountHit(IndirectGuardKind kind, ulong shaderHash)
    {
        var key = (kind, shaderHash);
        if (_hitsByKey.TryGetValue(key, out var hit))
        {
            hit++;
            _hitsByKey[key] = hit;
            return hit;
        }

        if (_hitsByKey.Count < MaxTrackedKeys)
        {
            _hitsByKey[key] = 1;
            return 1;
        }

        return ++_overflowHits;
    }

    private bool ShouldEmit(ulong hit) => hit <= (ulong)_burstLimit || (hit & (hit - 1)) == 0;

    private string FormatLine(
        IndirectGuardKind kind, IndirectGuardReason reason, ulong guestAddress, ulong shaderHash,
        uint w0, uint w1, uint w2, uint w3, uint w4, uint limit0, ulong hit, ulong total)
    {
        var reasonText = FormatReason(kind, reason);
        return kind switch
        {
            IndirectGuardKind.Dispatch => string.Create(CultureInfo.InvariantCulture,
                $"[GPU][IGUARD] kind=dispatch addr=0x{guestAddress:X16} shader=0x{shaderHash:X16} " +
                $"orig=({w0}/0x{w0:X8},{w1}/0x{w1:X8},{w2}/0x{w2:X8}) " +
                $"limit=({_maxComputeWorkGroupCount.X},{_maxComputeWorkGroupCount.Y},{_maxComputeWorkGroupCount.Z}) " +
                $"reason={reasonText} hit={hit} total={total}"),
            IndirectGuardKind.DrawIndexed => string.Create(CultureInfo.InvariantCulture,
                $"[GPU][IGUARD] kind=draw_indexed addr=0x{guestAddress:X16} shader=0x{shaderHash:X16} " +
                $"orig=(idx={w0}/0x{w0:X8},inst={w1}/0x{w1:X8},firstIdx={w2}/0x{w2:X8},vtxOff={unchecked((int)w3)},firstInst={w4}) " +
                $"bound={limit0} maxInst={_maxInstanceCount} reason={reasonText} hit={hit} total={total}"),
            IndirectGuardKind.DrawAuto => string.Create(CultureInfo.InvariantCulture,
                $"[GPU][IGUARD] kind=draw_auto addr=0x{guestAddress:X16} shader=0x{shaderHash:X16} " +
                $"orig=(vtx={w0}/0x{w0:X8},inst={w1}/0x{w1:X8},firstVtx={w2},firstInst={w3}) " +
                $"maxVtx={limit0} maxInst={_maxInstanceCount} reason={reasonText} hit={hit} total={total}"),
            _ => string.Create(CultureInfo.InvariantCulture,
                $"[GPU][IGUARD] kind={(uint)kind} addr=0x{guestAddress:X16} shader=0x{shaderHash:X16} " +
                $"orig=(0x{w0:X8},0x{w1:X8},0x{w2:X8},0x{w3:X8},0x{w4:X8}) reason=0x{(uint)reason:X} hit={hit} total={total}"),
        };
    }

    private static string FormatReason(IndirectGuardKind kind, IndirectGuardReason reason)
    {
        if (reason == IndirectGuardReason.None) return "none";
        var countName = kind switch
        {
            IndirectGuardKind.Dispatch => "group_limit",
            IndirectGuardKind.DrawIndexed => "index_range",
            IndirectGuardKind.DrawAuto => "vertex_cap",
            _ => "count",
        };
        var parts = new List<string>(3);
        if ((reason & IndirectGuardReason.CountClamped) != 0) parts.Add(countName);
        if ((reason & IndirectGuardReason.FirstIndexOutOfRange) != 0) parts.Add("first_index_oob");
        if ((reason & IndirectGuardReason.InstanceCap) != 0) parts.Add("instance_cap");
        return string.Join("|", parts);
    }
}
