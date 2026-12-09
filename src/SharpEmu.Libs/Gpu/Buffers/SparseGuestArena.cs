// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.Gpu.Buffers;

// One sparse Vulkan buffer over a whole guest mapping. Its address space is reserved once; device memory is bound to it
// only for the ranges the cache registers (Cover). A guest buffer that lives here is a GpuBuffer that names this
// handle with CpuAddress = Base, so merging two such buffers moves nothing: the bytes are already where the merged
// range needs them, and the Vulkan handle and device address never change.
// Blocks no Cover has reached stay bound to one shared zeroed block, so a stray read of them returns zeros: a driver can
// report strict non-resident reads and still fault on them (see SparseAddressTable).
// Bound memory is never given back before the arena is disposed.
internal sealed unsafe class SparseGuestArena
{
    // Memory is bound, and the zero block is shared, in units of this size at least.
    // 2 MiB keeps a 1 GiB range at 512 binds and one allocation per contiguous run, far below maxMemoryAllocationCount.
    private const ulong MinGranule = 2UL << 20;
    // One allocation never exceeds this, whatever the run.
    private const ulong MaxAllocation = 1UL << 30;

    private static long _boundBytes;

    // Device memory bound across every arena (reported with the buffer statistics).
    internal static long BoundBytes => Interlocked.Read(ref _boundBytes);

    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    private readonly uint _memoryType;
    private readonly ulong _granule;
    private readonly bool[] _resident;
    private readonly List<DeviceMemory> _memories = [];
    private DeviceMemory _zero;
    private CommandPool _clearPool;
    private CommandBuffer _clear;
    private VkSemaphore _prior, _boundSemaphore;
    private Fence _fence;
    private bool _pending, _incompleteSubmission;
    private int _references = 1;
    // While the arena is being made a failure is reported to the caller instead of ending the process.
    private bool _creating = true;
    private VkBuffer _handle;

    private SparseGuestArena(GpuDeviceInfo device, SubmissionScheduler scheduler, VkBuffer handle, ulong begin, ulong size,
        uint memoryType, ulong granule, ulong deviceAddress)
    {
        _device = device;
        _scheduler = scheduler;
        _handle = handle;
        Base = begin;
        Size = size;
        _memoryType = memoryType;
        _granule = granule;
        _resident = new bool[size / granule];
        DeviceAddress = deviceAddress;
    }

    internal GpuDeviceInfo Device => _device;
    internal SubmissionScheduler Scheduler => _scheduler;
    internal VkBuffer Handle => _handle;

    // The guest address of byte 0 of the buffer, and the byte size of the buffer.
    internal ulong Base { get; }
    internal ulong Size { get; }
    internal ulong DeviceAddress { get; }
    internal uint MemoryType => _memoryType;
    internal ulong BoundSize { get; private set; }

    internal bool Contains(ulong begin, ulong end) => begin >= Base && end <= Base + Size && begin < end;

    // Whether this device can host an arena at all (a sparse queue was enabled with the device).
    internal static bool IsSupported(GpuDeviceInfo device) => device.SparseQueue.Handle != 0;

    // Null when the device cannot make a sparse buffer that large; the caller then keeps standalone buffers.
    internal static SparseGuestArena? TryCreate(GpuDeviceInfo device, SubmissionScheduler scheduler, ulong mappingBegin, ulong mappingEnd)
    {
        if (!IsSupported(device) || mappingEnd <= mappingBegin) return null;
        var vk = device.Vk;
        var begin = mappingBegin & ~(GuestBufferCache.CachingPageSize - 1);
        vk.GetPhysicalDeviceProperties(device.PhysicalDevice, out var properties);
        var span = mappingEnd - begin;
        if (properties.Limits.SparseAddressSpaceSize < span) return null;

        var sharedFamilies = device.SharedQueueFamilies;
        VkBuffer handle;
        const BufferUsageFlags flags = GpuBuffer.AddressedFlags;
        var granule = MinGranule;
        var size = (span + granule - 1) & ~(granule - 1);
        fixed (uint* families = sharedFamilies)
        {
            var create = new BufferCreateInfo
            {
                SType = StructureType.BufferCreateInfo,
                Size = size,
                Usage = flags,
                Flags = BufferCreateFlags.SparseBindingBit | BufferCreateFlags.SparseResidencyBit,
                SharingMode = sharedFamilies is { Length: > 1 } ? SharingMode.Concurrent : SharingMode.Exclusive,
                QueueFamilyIndexCount = sharedFamilies is { Length: > 1 } ? (uint)sharedFamilies.Length : 0,
                PQueueFamilyIndices = sharedFamilies is { Length: > 1 } ? families : null,
            };
            if (vk.CreateBuffer(device.Device, &create, null, out handle) != Result.Success) return null;
        }

        vk.GetBufferMemoryRequirements(device.Device, handle, out var requirements);
        if (requirements.Alignment > granule)
        {
            // No driver is known to ask for more than 2 MiB of sparse alignment; keep standalone buffers if one does.
            vk.DestroyBuffer(device.Device, handle, null);
            return null;
        }

        foreach (var type in GpuBuffer.RankMemoryTypes(device, requirements.MemoryTypeBits, GpuBufferUsage.DeviceLocal))
        {
            if ((device.GetMemoryTypeFlags(type) & MemoryPropertyFlags.DeviceLocalBit) == 0) continue;
            var addressInfo = new BufferDeviceAddressInfo { SType = StructureType.BufferDeviceAddressInfo, Buffer = handle };
            var address = vk.GetBufferDeviceAddress(device.Device, &addressInfo);
            if (address == 0) break;
            SparseGuestArena? arena = null;
            try
            {
                arena = new SparseGuestArena(device, scheduler, handle, begin, size, type, granule, address);
                if (SharpEmu.HLE.BranchPathCounters.Enabled)
                    SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.SparseArenas);
                arena.BindZeroBlock();
                arena._creating = false;
                return arena;
            }
            catch
            {
                // The bind failed (out of memory, device error): standalone buffers stay in use.
                arena?.Destroy();
                return null;
            }
        }

        vk.DestroyBuffer(device.Device, handle, null);
        return null;
    }

    // Binds real memory to every block of [begin, end) that is still on the zero block. When this returns, the commands
    // recorded from now on (and every submission after the bind) see zeroed, resident memory there.
    internal void Cover(ulong begin, ulong end)
    {
        if (!Contains(begin, end))
        {
            throw SubmissionScheduler.Fatal($"The arena range is outside the arena: begin=0x{begin:X} end=0x{end:X} base=0x{Base:X} size=0x{Size:X}.");
        }

        var first = (int)((begin - Base) / _granule);
        var last = (int)((end - 1 - Base) / _granule);
        List<SparseMemoryBind>? binds = null;
        for (var index = first; index <= last;)
        {
            if (_resident[index])
            {
                index++;
                continue;
            }

            var runEnd = index;
            while (runEnd + 1 <= last && !_resident[runEnd + 1] && (ulong)(runEnd + 1 - index + 1) * _granule <= MaxAllocation)
            {
                runEnd++;
            }

            binds ??= [];
            binds.Add(new SparseMemoryBind { ResourceOffset = (ulong)index * _granule, Size = (ulong)(runEnd - index + 1) * _granule });
            index = runEnd + 1;
        }

        if (binds is null) return;
        var allocated = new List<DeviceMemory>();
        var submitted = false;
        try
        {
            for (var i = 0; i < binds.Count; i++)
            {
                var bind = binds[i];
                bind.Memory = Allocate(bind.Size);
                allocated.Add(bind.Memory);
                binds[i] = bind;
            }

            var array = binds.ToArray();
            Submit(array, array, ref submitted);
            foreach (var bind in array)
            {
                var firstBlock = (int)(bind.ResourceOffset / _granule);
                var count = (int)(bind.Size / _granule);
                for (var block = 0; block < count; block++) _resident[firstBlock + block] = true;
                BoundSize += bind.Size;
                Interlocked.Add(ref _boundBytes, (long)bind.Size);
                if (SharpEmu.HLE.BranchPathCounters.Enabled)
                    SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.SparseBoundBytes, (long)bind.Size);
            }

            _memories.AddRange(allocated);
            allocated.Clear();
        }
        finally
        {
            // Memory a bind was submitted for belongs to the arena even if the call failed; it is freed with it.
            if (submitted) _memories.AddRange(allocated);
            else foreach (var memory in allocated) _device.FreeMemory(memory);
        }
    }

    private DeviceMemory Allocate(ulong size)
    {
        var flags = new MemoryAllocateFlagsInfo { SType = StructureType.MemoryAllocateFlagsInfo, Flags = MemoryAllocateFlags.DeviceAddressBit };
        var info = new MemoryAllocateInfo { SType = StructureType.MemoryAllocateInfo, PNext = &flags, AllocationSize = size, MemoryTypeIndex = _memoryType };
        Check(_device.AllocateMemory(info, out var memory, GpuResidency.Role.Buffer), $"allocating 0x{size:X} bytes");
        return memory;
    }

    // Binds every block to one zeroed block before the arena is first used.
    private void BindZeroBlock()
    {
        _zero = Allocate(_granule);
        var binds = new SparseMemoryBind[_resident.Length];
        for (var i = 0; i < binds.Length; i++)
        {
            binds[i] = new SparseMemoryBind { ResourceOffset = (ulong)i * _granule, Size = _granule, Memory = _zero };
        }

        var submitted = false;
        // Every block aliases the zero block, so clearing the first clears it.
        Submit(binds, binds.AsSpan(0, 1), ref submitted);
        WaitPrevious();
    }

    // The same bracket as SparseAddressTable.Submit: sparse bindings have no implicit ordering with command buffers, so
    // earlier work finishes before the bind and every later submission on the queue waits for the zeroing that follows it.
    private void Submit(ReadOnlySpan<SparseMemoryBind> binds, ReadOnlySpan<SparseMemoryBind> cleared, ref bool submitted)
    {
        WaitPrevious();
        PrepareSync();
        RecordClear(cleared);
        fixed (SparseMemoryBind* p = binds)
        {
            var buffer = new SparseBufferMemoryBindInfo { Buffer = _handle, BindCount = (uint)binds.Length, PBinds = p };
            var prior = _prior;
            var bound = _boundSemaphore;
            var before = new SubmitInfo { SType = StructureType.SubmitInfo, SignalSemaphoreCount = 1, PSignalSemaphores = &prior };
            var submit = new BindSparseInfo { SType = StructureType.BindSparseInfo, BufferBindCount = 1, PBufferBinds = &buffer,
                WaitSemaphoreCount = 1, PWaitSemaphores = &prior, SignalSemaphoreCount = 1, PSignalSemaphores = &bound };
            var clear = _clear;
            var all = PipelineStageFlags.AllCommandsBit;
            var after = new SubmitInfo { SType = StructureType.SubmitInfo, WaitSemaphoreCount = 1, PWaitSemaphores = &bound,
                PWaitDstStageMask = &all, CommandBufferCount = 1, PCommandBuffers = &clear };
            // Staged submissions are earlier work too: they reach the queue first.
            SharpEmu.Libs.Gpu.Vulkan.StagedRecording.WaitIdle();
            lock (_scheduler.QueueGate)
            {
                Check(_device.Vk.QueueSubmit(_device.SparseQueue, 1, &before, default), "queue submit before the bind");
                _incompleteSubmission = true;
                Check(_device.Vk.QueueBindSparse(_device.SparseQueue, 1, &submit, default), "queue bind sparse");
                submitted = true;
                Check(_device.Vk.QueueSubmit(_device.SparseQueue, 1, &after, _fence), "queue submit after the bind");
                _pending = true;
                _incompleteSubmission = false;
            }
        }
    }

    private void PrepareSync()
    {
        if (_fence.Handle != 0) return;
        var info = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };
        Check(_device.Vk.CreateSemaphore(_device.Device, &info, null, out _prior), "creating a semaphore");
        Check(_device.Vk.CreateSemaphore(_device.Device, &info, null, out _boundSemaphore), "creating a semaphore");
        var fence = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
        Check(_device.Vk.CreateFence(_device.Device, &fence, null, out _fence), "creating a fence");
    }

    private void WaitPrevious()
    {
        if (!_pending) return;
        var fence = _fence;
        Check(_device.Vk.WaitForFences(_device.Device, 1, &fence, true, ulong.MaxValue), "waiting for the previous bind");
        _pending = false;
        Check(_device.Vk.ResetFences(_device.Device, 1, &fence), "resetting the bind fence");
    }

    private void RecordClear(ReadOnlySpan<SparseMemoryBind> binds)
    {
        var vk = _device.Vk;
        if (_clearPool.Handle == 0)
        {
            var info = new CommandPoolCreateInfo { SType = StructureType.CommandPoolCreateInfo,
                Flags = CommandPoolCreateFlags.TransientBit, QueueFamilyIndex = _device.SparseQueueFamily };
            Check(vk.CreateCommandPool(_device.Device, &info, null, out _clearPool), "creating the clear pool");
            var alloc = new CommandBufferAllocateInfo { SType = StructureType.CommandBufferAllocateInfo,
                CommandPool = _clearPool, Level = CommandBufferLevel.Primary, CommandBufferCount = 1 };
            Check(vk.AllocateCommandBuffers(_device.Device, &alloc, out _clear), "allocating the clear buffer");
        }
        else Check(vk.ResetCommandPool(_device.Device, _clearPool, 0), "resetting the clear pool");
        var begin = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
        Check(vk.BeginCommandBuffer(_clear, &begin), "beginning the clear buffer");
        foreach (var bind in binds) vk.CmdFillBuffer(_clear, _handle, bind.ResourceOffset, bind.Size, 0);
        var barrier = new MemoryBarrier { SType = StructureType.MemoryBarrier, SrcAccessMask = AccessFlags.TransferWriteBit,
            DstAccessMask = AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit };
        vk.CmdPipelineBarrier(_clear, PipelineStageFlags.TransferBit, PipelineStageFlags.AllCommandsBit, 0, 1, &barrier, 0, null, 0, null);
        Check(vk.EndCommandBuffer(_clear), "ending the clear buffer");
    }

    // A buffer that lives in the arena holds one reference; the cache holds the first.
    internal void Retain() => Interlocked.Increment(ref _references);

    // The last reference destroys the buffer and gives the memory back.
    internal void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0) Destroy();
    }

    private void Destroy()
    {
        if (_incompleteSubmission)
            lock (_scheduler.QueueGate) _device.Vk.QueueWaitIdle(_device.SparseQueue);
        try { WaitPrevious(); } catch (Exception) { /* device lost: still release what can be released */ }
        var vk = _device.Vk;
        if (_fence.Handle != 0) vk.DestroyFence(_device.Device, _fence, null);
        if (_prior.Handle != 0) vk.DestroySemaphore(_device.Device, _prior, null);
        if (_boundSemaphore.Handle != 0) vk.DestroySemaphore(_device.Device, _boundSemaphore, null);
        if (_clearPool.Handle != 0) vk.DestroyCommandPool(_device.Device, _clearPool, null);
        _device.InvalidateDescriptorResources();
        if (_handle.Handle != 0) vk.DestroyBuffer(_device.Device, _handle, null);
        _handle = default;
        foreach (var memory in _memories) _device.FreeMemory(memory);
        _memories.Clear();
        if (_zero.Handle != 0) _device.FreeMemory(_zero);
        _zero = default;
        Interlocked.Add(ref _boundBytes, -(long)BoundSize);
        BoundSize = 0;
    }

    private void Check(Result result, string operation)
    {
        if (result == Result.Success) return;
        var message = $"Vulkan sparse guest arena operation failed ({operation}): {result}.";
        throw _creating ? new InvalidOperationException(message) : SubmissionScheduler.Fatal(message);
    }
}
