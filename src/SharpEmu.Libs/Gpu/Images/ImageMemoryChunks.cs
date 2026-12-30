// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

// Only optimal images share these allocations. A block stays busy until its image is destroyed.
internal sealed class ImageMemoryChunks(GpuDeviceInfo device) : IDisposable
{
    internal const ulong Capacity = 32UL << 20;
    internal const ulong MaximumImage = 2UL << 20;
    private const ulong UnusedLimit = 2 * Capacity;
    // DIAG: set to 0 to compare with dedicated allocations.
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("SHARPEMU_DIAG_IMAGE_CHUNKS") != "0";

    private readonly Lock _gate = new();
    private readonly List<Chunk> _chunks = [];
    private ulong _unused;
    private ulong _pending;
    private bool _disposed;

    internal ulong UnusedBytes { get { lock (_gate) return _unused; } }
    internal ulong PendingBytes { get { lock (_gate) return _pending; } }

    internal readonly record struct Block(Chunk Chunk, ulong Offset, ulong Size)
    {
        internal void Release(bool keepWarm = true) => Chunk.Owner.Release(this, keepWarm);
    }

    internal sealed class Chunk(ImageMemoryChunks owner, uint type, DeviceMemory memory)
    {
        internal readonly ImageMemoryChunks Owner = owner;
        internal readonly uint Type = type;
        internal readonly DeviceMemory Memory = memory;
        internal ulong Available = Capacity;
        internal int Live;
        internal bool Draining;
        private readonly List<(ulong Start, ulong End)> _free = [(0, Capacity)];

        internal int Find(ulong size, ulong alignment)
        {
            for (var i = 0; i < _free.Count; i++)
            {
                var (start, end) = _free[i];
                var offset = (start + alignment - 1) & ~(alignment - 1);
                if (offset + size <= end) return i;
            }
            return -1;
        }

        internal Block Take(int i, ulong size, ulong alignment)
        {
            var (start, end) = _free[i];
            var offset = (start + alignment - 1) & ~(alignment - 1);
            _free.RemoveAt(i);
            if (start < offset) _free.Insert(i++, (start, offset));
            if (offset + size < end) _free.Insert(i, (offset + size, end));
            Available -= size;
            Live++;
            return new(this, offset, size);
        }

        internal void Return(Block block)
        {
            var start = block.Offset;
            var end = start + block.Size;
            var i = 0;
            while (i < _free.Count && _free[i].Start < start) i++;
            if (i > 0 && _free[i - 1].End == start)
            {
                start = _free[--i].Start;
                _free.RemoveAt(i);
            }
            if (i < _free.Count && _free[i].Start == end)
            {
                end = _free[i].End;
                _free.RemoveAt(i);
            }
            _free.Insert(i, (start, end));
            Available += block.Size;
            Live--;
        }
    }

    internal static bool CanPlace(ulong size, in MemoryDedicatedRequirements dedicated) =>
        size <= MaximumImage && !dedicated.PrefersDedicatedAllocation && !dedicated.RequiresDedicatedAllocation;

    internal bool TryTake(uint type, in MemoryRequirements requirements, out Block block)
    {
        block = default;
        lock (_gate)
        {
            if (_disposed || requirements.Size > Capacity) return false;
            // Fill the busiest chunk that fits so the others can empty.
            Chunk? best = null;
            var index = -1;
            foreach (var chunk in _chunks)
            {
                if (chunk.Type != type || chunk.Draining || chunk.Available < requirements.Size ||
                    (best != null && chunk.Available >= best.Available)) continue;
                var fit = chunk.Find(requirements.Size, requirements.Alignment);
                if (fit < 0) continue;
                best = chunk;
                index = fit;
            }
            if (best != null)
            {
                block = best.Take(index, requirements.Size, requirements.Alignment);
                _unused -= block.Size;
                return true;
            }

            // Live images can pin holes. Never grow past 64 MiB of unused space.
            if (_unused + Capacity > UnusedLimit) return false;
        }

        // An allocation retry can call Trim on this cache.
        var info = new MemoryAllocateInfo { SType = StructureType.MemoryAllocateInfo, AllocationSize = Capacity, MemoryTypeIndex = type };
        if (device.AllocateMemory(info, out var memory, GpuResidency.Role.Texture) != Result.Success) return false;
        lock (_gate)
        {
            if (!_disposed && _unused + Capacity <= UnusedLimit)
            {
                var chunk = new Chunk(this, type, memory);
                block = chunk.Take(0, requirements.Size, requirements.Alignment);
                _chunks.Add(chunk);
                _unused += chunk.Available;
                return true;
            }
        }
        device.FreeMemory(memory, Capacity);
        return false;
    }

    // The budget can count a whole chunk only when every occupant is going away.
    internal bool TryDrain(Chunk chunk, int candidates)
    {
        lock (_gate)
        {
            if (chunk.Draining || candidates != chunk.Live) return false;
            chunk.Draining = true;
            _pending += Capacity;
            return true;
        }
    }

    private void Release(Block block, bool keepWarm)
    {
        var chunk = block.Chunk;
        lock (_gate)
        {
            chunk.Return(block);
            _unused += block.Size;
            if (chunk.Live != 0)
            {
                // Holes in occupied chunks take the place of the warm reserve.
                if (_unused <= UnusedLimit || _unused - block.Size > UnusedLimit) return;
                if (_chunks.Find(static other => other.Live == 0) is not { } empty) return;
                chunk = empty;
            }
            else if (chunk.Draining) _pending -= Capacity;
            else if (keepWarm && !_disposed && _unused <= UnusedLimit)
            {
                var keep = true;
                foreach (var other in _chunks)
                    if (other != chunk && other.Type == chunk.Type && other.Live == 0) keep = false;
                if (keep)
                {
                    device.Residency?.Find(chunk.Memory)?.Use(GpuResidency.Role.IdleImage);
                    return;
                }
            }
            _chunks.Remove(chunk);
            _unused -= Capacity;
        }
        device.FreeMemory(chunk.Memory, Capacity);
    }

    internal ulong Trim(uint? heap)
    {
        ulong freed = 0;
        while (true)
        {
            Chunk? empty = null;
            lock (_gate)
            {
                foreach (var chunk in _chunks)
                {
                    if (chunk.Live != 0 || (heap != null && device.GetMemoryHeapIndex(chunk.Type) != heap)) continue;
                    empty = chunk;
                    break;
                }
                if (empty == null) return freed;
                _chunks.Remove(empty);
                _unused -= Capacity;
            }
            device.FreeMemory(empty.Memory, Capacity);
            freed += Capacity;
        }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Trim(null);
    }
}
