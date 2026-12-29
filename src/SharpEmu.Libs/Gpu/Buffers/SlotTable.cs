// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.Gpu.Buffers;

// Generation 0 never identifies a live slot, so the default slot identifier is invalid.
public readonly record struct ResourceSlotIdentifier(uint Index, uint Generation)
{
    public static ResourceSlotIdentifier Invalid => default;

    public bool IsValid => Generation != 0;
}

// An erased slot disposes its value and increases its generation.
public sealed class SlotTable<TResource> where TResource : class, IDisposable
{
    private struct Slot
    {
        public TResource? Value;
        public uint Generation;
    }

    private Slot[] _slots = new Slot[64];
    private int _used;
    private readonly List<uint> _freeSlotIndices = new();

    public int Count { get; private set; }

    public TResource this[ResourceSlotIdentifier slotIdentifier] =>
        TryGet(slotIdentifier) ?? throw SubmissionScheduler.Fatal($"The slot is not allocated: index={slotIdentifier.Index} generation={slotIdentifier.Generation}.");

    // Needs no lock against the one thread that inserts and erases: before another value comes into a slot, its generation has changed.
    public TResource? TryGet(ResourceSlotIdentifier slotIdentifier)
    {
        var slots = Volatile.Read(ref _slots);
        if (!slotIdentifier.IsValid || slotIdentifier.Index >= (uint)slots.Length) return null;
        ref var slot = ref slots[slotIdentifier.Index];
        var value = Volatile.Read(ref slot.Value);
        return Volatile.Read(ref slot.Generation) == slotIdentifier.Generation ? value : null;
    }

    public bool IsAllocated(ResourceSlotIdentifier slotIdentifier) => TryGet(slotIdentifier) is not null;

    public ResourceSlotIdentifier Insert(TResource value)
    {
        uint index;
        if (_freeSlotIndices.Count == 0)
        {
            index = (uint)_used++;
            if (index == _slots.Length) Array.Resize(ref _slots, 2 * _slots.Length);
            _slots[index].Generation = 1;
        }
        else
        {
            index = _freeSlotIndices[^1];
            _freeSlotIndices.RemoveAt(_freeSlotIndices.Count - 1);
            if (_slots[index].Value != null)
            {
                throw SubmissionScheduler.Fatal("The free list contains an allocated slot.");
            }
        }

        Volatile.Write(ref _slots[index].Value, value);
        Count++;
        return new ResourceSlotIdentifier(index, _slots[index].Generation);
    }

    public void Erase(ResourceSlotIdentifier slotIdentifier)
    {
        var value = this[slotIdentifier];
        ref var slot = ref _slots[slotIdentifier.Index];
        slot.Value = null;
        // A look-up takes no lock: after the exchange none finds the value any more, so it can be destroyed.
        Interlocked.Exchange(ref slot.Generation, Math.Max(slot.Generation + 1, 1));
        _freeSlotIndices.Add(slotIdentifier.Index);
        Count--;
        value.Dispose();
    }

    public void ForEach(Action<ResourceSlotIdentifier, TResource> visit)
    {
        for (var index = 0; index < _used; index++)
        {
            if (_slots[index].Value is { } value)
            {
                visit(new ResourceSlotIdentifier((uint)index, _slots[index].Generation), value);
            }
        }
    }
}
