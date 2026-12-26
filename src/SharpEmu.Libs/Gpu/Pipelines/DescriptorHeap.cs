// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Pipelines;

// The descriptors one set of a layout takes from a pool, per pool size.
public readonly record struct DescriptorSetDemand(uint StorageBuffers = 0, uint SampledImages = 0, uint StorageImages = 0, uint Samplers = 0,
    uint UniformBuffers = 0)
{
    public static DescriptorSetDemand Of(DescriptorType type, uint count) => type switch
    {
        DescriptorType.StorageBuffer => new DescriptorSetDemand(StorageBuffers: count),
        DescriptorType.SampledImage => new DescriptorSetDemand(SampledImages: count),
        DescriptorType.StorageImage => new DescriptorSetDemand(StorageImages: count),
        DescriptorType.Sampler => new DescriptorSetDemand(Samplers: count),
        DescriptorType.UniformBuffer => new DescriptorSetDemand(UniformBuffers: count),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "The descriptor type has no pool size."),
    };

    public DescriptorSetDemand Add(in DescriptorSetDemand other) => new(
        StorageBuffers + other.StorageBuffers, SampledImages + other.SampledImages, StorageImages + other.StorageImages, Samplers + other.Samplers,
        UniformBuffers + other.UniformBuffers);

    public DescriptorSetDemand Scale(uint sets) => new(StorageBuffers * sets, SampledImages * sets, StorageImages * sets, Samplers * sets,
        UniformBuffers * sets);

    public bool Fits(in DescriptorSetDemand remaining) =>
        StorageBuffers <= remaining.StorageBuffers && SampledImages <= remaining.SampledImages &&
        StorageImages <= remaining.StorageImages && Samplers <= remaining.Samplers && UniformBuffers <= remaining.UniformBuffers;

    public DescriptorSetDemand Subtract(in DescriptorSetDemand taken) => new(
        StorageBuffers - taken.StorageBuffers, SampledImages - taken.SampledImages, StorageImages - taken.StorageImages, Samplers - taken.Samplers,
        UniformBuffers - taken.UniformBuffers);
}

// Descriptor sets in batches per layout from one pool; a full pool retires with the current tick.
// The heap counts what each pool has left, so a batch is halved before it could exceed the pool.
public sealed unsafe class DescriptorHeap : IDisposable
{
    public const uint SetsPerPool = 1024;
    public const uint SetBatch = 32;

    private sealed class SetBatchState
    {
        public readonly DescriptorSet[] Sets = new DescriptorSet[SetBatch];
        public uint Size;
        public uint Allocation = 2;
    }

    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    internal static readonly DescriptorSetDemand PoolCapacity = new(8192, 8192, 1024, 1024, 2 * SetsPerPool);

    private readonly Queue<(DescriptorPool Pool, ulong Tick)> _pendingPools = new();
    private readonly Dictionary<ulong, SetBatchState> _sets = new();
    private DescriptorPool _currentPool;
    private DescriptorSetDemand _remaining = PoolCapacity;
    private uint _remainingSets = SetsPerPool;

    public DescriptorHeap(GpuDeviceInfo device, SubmissionScheduler scheduler)
    {
        _device = device;
        _scheduler = scheduler;
        _currentPool = CreatePool();
    }

    public int PendingPoolCount => _pendingPools.Count;

    public DescriptorPool CurrentPool => _currentPool;

    public DescriptorSet Commit(DescriptorSetLayout layout, in DescriptorSetDemand demand)
    {
        if (layout.Handle == 0)
        {
            throw SubmissionScheduler.Fatal("The descriptor heap needs a set layout.");
        }

        if (!_sets.TryGetValue(layout.Handle, out var batch))
        {
            batch = new SetBatchState();
            _sets.Add(layout.Handle, batch);
        }

        if (batch.Size != 0)
        {
            return batch.Sets[--batch.Size];
        }

        if (Allocate(layout, in demand, batch))
        {
            return batch.Sets[--batch.Size];
        }

        _pendingPools.Enqueue((_currentPool, _scheduler.CurrentTick));
        var (oldest, tick) = _pendingPools.Peek();
        _scheduler.Timeline.RefreshCompletedTick();
        if (_scheduler.Timeline.IsTickComplete(tick))
        {
            _pendingPools.Dequeue();
            _currentPool = oldest;
            var reset = _device.Vk.ResetDescriptorPool(_device.Device, _currentPool, 0);
            if (reset != Result.Success)
            {
                throw SubmissionScheduler.Fatal($"vkResetDescriptorPool failed: result={reset}.");
            }

            _remaining = PoolCapacity;
            _remainingSets = SetsPerPool;
        }
        else
        {
            _currentPool = CreatePool();
        }

        _sets.Clear();
        var freshBatch = new SetBatchState();
        _sets.Add(layout.Handle, freshBatch);
        if (!Allocate(layout, in demand, freshBatch))
        {
            throw SubmissionScheduler.Fatal(
                $"The descriptor heap cannot allocate a set from a fresh pool: buffers={demand.StorageBuffers} sampled={demand.SampledImages} storage={demand.StorageImages} samplers={demand.Samplers}.");
        }

        return freshBatch.Sets[--freshBatch.Size];
    }

    internal static void WriteSet(GpuDeviceInfo device, DescriptorSet set, Span<WriteDescriptorSet> writes)
    {
        foreach (ref var write in writes)
        {
            write.DstSet = set;
        }

        fixed (WriteDescriptorSet* pointer = writes)
        {
            device.Vk.UpdateDescriptorSets(device.Device, (uint)writes.Length, pointer, 0, null);
        }
    }

    // Halves the batch until the pool has room for it; false when one set does not fit.
    private bool Allocate(DescriptorSetLayout layout, in DescriptorSetDemand demand, SetBatchState batch)
    {
        if (!TryAllocateBatch(_device, _currentPool, layout, in demand, batch.Sets, ref batch.Allocation, ref _remainingSets, ref _remaining))
        {
            return false;
        }

        batch.Size = batch.Allocation;
        batch.Allocation = Math.Min(SetBatch, batch.Allocation * 2);
        return true;
    }

    internal static bool TryAllocateBatch(GpuDeviceInfo device, DescriptorPool pool, DescriptorSetLayout layout, in DescriptorSetDemand demand,
        DescriptorSet[] sets, ref uint allocation, ref uint remainingSets, ref DescriptorSetDemand remaining)
    {
        var layouts = stackalloc DescriptorSetLayout[(int)SetBatch];
        for (var index = 0; index < allocation; index++)
        {
            layouts[index] = layout;
        }

        for (;;)
        {
            if (allocation > remainingSets || !demand.Scale(allocation).Fits(in remaining))
            {
                if (allocation == 1)
                {
                    return false;
                }

                allocation /= 2;
                continue;
            }

            var allocate = new DescriptorSetAllocateInfo
            {
                SType = StructureType.DescriptorSetAllocateInfo,
                DescriptorPool = pool,
                DescriptorSetCount = allocation,
                PSetLayouts = layouts,
            };
            Result result;
            fixed (DescriptorSet* allocated = sets)
            {
                result = device.Vk.AllocateDescriptorSets(device.Device, &allocate, allocated);
            }

            if (result == Result.Success)
            {
                remaining = remaining.Subtract(demand.Scale(allocation));
                remainingSets -= allocation;
                return true;
            }

            if (result != Result.ErrorOutOfPoolMemory && result != Result.ErrorFragmentedPool)
            {
                throw SubmissionScheduler.Fatal($"vkAllocateDescriptorSets failed: result={result}.");
            }

            if (allocation == 1)
            {
                return false;
            }

            allocation /= 2;
        }
    }

    private DescriptorPool CreatePool()
    {
        var pool = CreatePool(_device);
        _remaining = PoolCapacity;
        _remainingSets = SetsPerPool;
        return pool;
    }

    internal static DescriptorPool CreatePool(GpuDeviceInfo device) => CreatePool(device, SetsPerPool, in PoolCapacity);

    internal static DescriptorPool CreatePool(GpuDeviceInfo device, uint sets, in DescriptorSetDemand capacity)
    {
        var poolSizes = stackalloc DescriptorPoolSize[]
        {
            new(DescriptorType.StorageBuffer, capacity.StorageBuffers),
            new(DescriptorType.SampledImage, capacity.SampledImages),
            new(DescriptorType.StorageImage, capacity.StorageImages),
            new(DescriptorType.Sampler, capacity.Samplers),
            new(DescriptorType.UniformBuffer, capacity.UniformBuffers),
        };
        var create = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = sets,
            // A size of zero descriptors is not valid.
            PoolSizeCount = capacity.UniformBuffers == 0 ? 4u : 5u,
            PPoolSizes = poolSizes,
        };
        var result = device.Vk.CreateDescriptorPool(device.Device, &create, null, out var pool);
        if (result != Result.Success)
        {
            throw SubmissionScheduler.Fatal($"vkCreateDescriptorPool failed: result={result}.");
        }

        return pool;
    }

    public void Dispose()
    {
        _device.Vk.DestroyDescriptorPool(_device.Device, _currentPool, null);
        while (_pendingPools.Count != 0)
        {
            var (pool, tick) = _pendingPools.Dequeue();
            _scheduler.Timeline.Wait(tick);
            _device.Vk.DestroyDescriptorPool(_device.Device, pool, null);
        }

        _sets.Clear();
    }
}
