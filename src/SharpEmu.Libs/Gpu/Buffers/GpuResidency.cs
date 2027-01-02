// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Buffers;

// One entry per local VkDeviceMemory, including one for a whole slab. Free and priority
// updates share a lock so a delayed touch cannot change the priority of a recycled handle.
internal sealed class GpuResidency(Action<DeviceMemory, float> setPriority) : IDisposable
{
    // Scan every eight frames. Active bindings refresh their age on use.
    internal const long ColdFrames = 120;
    internal const string PriorityExtension = "VK_EXT_memory_priority";
    internal const string PageableExtension = "VK_EXT_pageable_device_local_memory";
    internal static unsafe bool QueryFeatures(Vk vk, PhysicalDevice physical, PhysicalDeviceMemoryPriorityFeaturesEXT* priority,
        PhysicalDevicePageableDeviceLocalMemoryFeaturesEXT* pageable)
    {
        *pageable = new() { SType = StructureType.PhysicalDevicePageableDeviceLocalMemoryFeaturesExt };
        *priority = new() { SType = StructureType.PhysicalDeviceMemoryPriorityFeaturesExt, PNext = pageable };
        var features = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = priority };
        vk.GetPhysicalDeviceFeatures2(physical, &features);
        return priority->MemoryPriority && pageable->PageableDeviceLocalMemory;
    }
    internal enum Role { Other, Buffer, BoundBuffer, Slab, EmptySlab, Upload, Readback, Texture, Color, Depth, WrittenImage, Flip, Scratch, IdleBuffer, IdleImage }
    internal enum Band { Low, Default, High }
    private readonly object _gate = new();
    private readonly Dictionary<DeviceMemory, Entry> _entries = new();
    private long _frame;
    internal long Frame => Volatile.Read(ref _frame);

    // The driver takes tens of microseconds for a change and nobody waits for its effect: once started, a thread of its own makes the
    // calls, one for all the changes of a memory it has not come to yet.
    private readonly Queue<Entry> _changed = new();
    private Thread? _thread;
    private Entry? _calling;
    private bool _stopping;

    internal sealed class Entry(GpuResidency owner, DeviceMemory memory, Role role, Band applied)
    {
        internal readonly DeviceMemory Memory = memory;
        internal Role Kind = role;
        internal Band Applied = applied;
        internal Band Told = applied;
        internal bool Queued;
        internal long LastUse = -1;
        internal bool Live = true;

        internal bool UseIsCurrent(Role kind)
        {
            var frame = Volatile.Read(ref owner._frame);
            return Volatile.Read(ref LastUse) == frame && Kind == kind;
        }

        internal void Use(Role kind)
        {
            var frame = Volatile.Read(ref owner._frame);
            var last = Volatile.Read(ref LastUse);
            if (Kind == kind)
            {
                if (last == frame) return;
                // A warm allocation keeps its priority. A concurrent advance may have aged it during the refresh.
                if (frame - last is > 0 and < ColdFrames && Live &&
                    Interlocked.CompareExchange(ref LastUse, frame, last) == last && Volatile.Read(ref owner._frame) == frame) return;
            }

            lock (owner._gate)
            {
                if (!Live) return;
                Kind = kind;
                Volatile.Write(ref LastUse, owner._frame);
                owner.Apply(this);
            }
        }
    }

    internal static Role PresenterBufferRole(BufferUsageFlags usage) => usage switch
    {
        BufferUsageFlags.TransferDstBit => Role.Readback,
        BufferUsageFlags.TransferSrcBit or (BufferUsageFlags.TransferSrcBit | BufferUsageFlags.TransferDstBit) => Role.Upload,
        _ => Role.Buffer,
    };

    private static Band Desired(Role role, bool cold) => role switch
    {
        Role.IdleImage or Role.IdleBuffer or Role.EmptySlab or Role.Upload or Role.Readback => Band.Low,
        Role.Texture or Role.Color or Role.Depth or Role.WrittenImage or Role.Scratch when cold => Band.Low,
        Role.Slab or Role.BoundBuffer when cold => Band.Default,
        Role.Color or Role.Depth or Role.WrittenImage or Role.BoundBuffer or Role.Slab or Role.Flip or Role.Scratch => Band.High,
        _ => Band.Default,
    };

    internal static float Value(Band band) => band switch { Band.High => 1f, Band.Low => 0f, _ => 0.5f };
    internal Band Initial(Role role) => Desired(role, false);

    internal Entry Add(DeviceMemory memory, Role role, Band initial)
    {
        lock (_gate)
        {
            var entry = new Entry(this, memory, role, initial) { LastUse = _frame };
            _entries.Add(memory, entry);
            Apply(entry);
            return entry;
        }
    }

    internal Entry? Find(DeviceMemory memory)
    {
        lock (_gate) return _entries.GetValueOrDefault(memory);
    }

    internal void Remove(DeviceMemory memory)
    {
        lock (_gate)
        {
            if (!_entries.Remove(memory, out var entry)) return;
            entry.Live = false;
            while (ReferenceEquals(_calling, entry)) Monitor.Wait(_gate);
        }
    }

    internal void Advance(long frame)
    {
        if (frame == _frame) return;
        lock (_gate)
        {
            bool rescan = frame / 8 != _frame / 8;
            Volatile.Write(ref _frame, frame);
            if (rescan)
                foreach (var entry in _entries.Values) Apply(entry);
        }
    }

    private void Apply(Entry entry)
    {
        var band = Desired(entry.Kind, _frame - entry.LastUse >= ColdFrames);
        if (entry.Applied == band) return;
        entry.Applied = band;
        if (_thread is null)
        {
            entry.Told = band;
            setPriority(entry.Memory, Value(band));
        }
        else if (!entry.Queued)
        {
            entry.Queued = true;
            _changed.Enqueue(entry);
            Monitor.PulseAll(_gate);
        }
    }

    internal void Start()
    {
        lock (_gate)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu memory priority" };
            _thread.Start();
        }
    }

    private void Run()
    {
        SharpEmu.HLE.Host.HostLaneReservation.ApplyToHostWorkerThread();
        lock (_gate)
        {
            while (true)
            {
                while (_changed.Count == 0)
                {
                    if (_stopping) return;
                    Monitor.Wait(_gate);
                }

                var entry = _changed.Dequeue();
                entry.Queued = false;
                if (!entry.Live || entry.Told == entry.Applied) continue;
                var band = entry.Told = entry.Applied;
                _calling = entry;
                Monitor.Exit(_gate);
                try
                {
                    setPriority(entry.Memory, Value(band));
                }
                finally
                {
                    Monitor.Enter(_gate);
                    _calling = null;
                    Monitor.PulseAll(_gate);
                }
            }
        }
    }

    // Before the device goes. A later change is made where it comes up.
    public void Dispose()
    {
        Thread? thread;
        lock (_gate)
        {
            (thread, _thread) = (_thread, null);
            _stopping = true;
            Monitor.PulseAll(_gate);
        }

        thread?.Join();
    }
}
