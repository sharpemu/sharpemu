// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Pipelines;

// One writing of a set. A set that went back and was written again for the same content is another one: a command buffer recorded with the first is not valid.
internal sealed class KeptDescriptorSet(DescriptorSet set)
{
    internal readonly DescriptorSet Set = set;
}

internal sealed unsafe class KeptDescriptorSets(GpuDeviceInfo device, SubmissionScheduler scheduler) : IDisposable
{
    private const int SlotBits = 13;

    private struct Slot
    {
        public int Content;
        public ulong Layout;
        public long Generation;
        public ulong Tick;
        public KeptDescriptorSet? Set;
    }

    private readonly Slot[] _slots = new Slot[1 << SlotBits];
    private readonly Queue<(ulong Layout, DescriptorSet Set, ulong Tick)> _retired = new();
    private readonly Dictionary<ulong, Stack<DescriptorSet>> _free = new();
    private readonly List<DescriptorPool> _pools = new();
    private readonly DescriptorSet[] _allocated = new DescriptorSet[DescriptorHeap.SetBatch];
    private DescriptorSetDemand _remaining;
    private uint _remainingSets;

    internal long Writes;

    // A content has two slots to go to and takes the one used less recently, so that two contents of one frame do not replace each other's set on every use.
    private ref Slot SlotOf(int content)
    {
        var pair = _slots.AsSpan((int)((uint)content * 2654435769u >> (32 - SlotBits)) & ~1, 2);
        return ref pair[pair[0].Content != content && (pair[1].Content == content || pair[1].Tick < pair[0].Tick) ? 1 : 0];
    }

    internal bool Keeps(int content, bool imagesOnly, KeptDescriptorSet? set)
    {
        ref var slot = ref SlotOf(content);
        if (slot.Content != content || !ReferenceEquals(slot.Set, set) || slot.Generation != (imagesOnly ? 0 : device.DescriptorGeneration)) return false;
        slot.Tick = scheduler.CurrentTick;
        return true;
    }

    internal KeptDescriptorSet Find(int content, bool imagesOnly, DescriptorSetLayout layout, in DescriptorSetDemand demand, WriteDescriptorSet* writes, int count)
    {
        ref var slot = ref SlotOf(content);
        var generation = imagesOnly ? 0 : device.DescriptorGeneration;
        var tick = scheduler.CurrentTick;
        if (slot.Content == content && slot.Generation == generation)
        {
            slot.Tick = tick;
            return slot.Set!;
        }

        if (slot.Set is { } former) _retired.Enqueue((slot.Layout, former.Set, slot.Tick));
        slot.Set = null;
        slot.Set = new KeptDescriptorSet(Take(layout, in demand));
        slot.Layout = layout.Handle;
        slot.Content = content;
        slot.Generation = generation;
        slot.Tick = tick;
        Writes++;
        DescriptorHeap.WriteSet(device, slot.Set.Set, new Span<WriteDescriptorSet>(writes, count));
        return slot.Set;
    }

    private DescriptorSet Take(DescriptorSetLayout layout, in DescriptorSetDemand demand)
    {
        while (_retired.TryPeek(out var oldest) && scheduler.Timeline.IsTickComplete(oldest.Tick))
        {
            _retired.Dequeue();
            FreeOf(oldest.Layout).Push(oldest.Set);
        }

        var free = FreeOf(layout.Handle);
        if (free.TryPop(out var set)) return set;
        var allocation = 8u;
        if (_pools.Count == 0 || !DescriptorHeap.TryAllocateBatch(device, _pools[^1], layout, in demand, _allocated, ref allocation, ref _remainingSets, ref _remaining))
        {
            _pools.Add(DescriptorHeap.CreatePool(device));
            _remaining = DescriptorHeap.PoolCapacity;
            _remainingSets = DescriptorHeap.SetsPerPool;
            allocation = 8;
            if (!DescriptorHeap.TryAllocateBatch(device, _pools[^1], layout, in demand, _allocated, ref allocation, ref _remainingSets, ref _remaining))
            {
                throw SubmissionScheduler.Fatal("A fresh descriptor pool cannot hold a kept descriptor set.");
            }
        }

        for (var index = 1; index < allocation; index++) free.Push(_allocated[index]);
        return _allocated[0];
    }

    private Stack<DescriptorSet> FreeOf(ulong layout)
    {
        if (!_free.TryGetValue(layout, out var free)) _free.Add(layout, free = new Stack<DescriptorSet>());
        return free;
    }

    public void Dispose()
    {
        foreach (var pool in _pools) device.Vk.DestroyDescriptorPool(device.Device, pool, null);
        _pools.Clear();
    }
}
