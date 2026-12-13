// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.Gpu.Buffers;

// One sparse Vulkan buffer over a span of guest addresses. The span follows the buffers that live in it, never the guest's
// mappings: a title grows a heap with one mapping after another, and its buffers and images lie across their edges.
// Address space costs no device memory; that is bound only for the ranges the cache registers (Cover). A guest buffer
// that lives here is a GpuBuffer that names this handle with CpuAddress = Base, so merging two such buffers moves nothing:
// the bytes are already where the merged range needs them.
// A range that leaves the span gets a wider arena, which binds the same device memory at the same guest addresses: the
// bytes stay where they are, and nothing is copied or held twice.
// Blocks no Cover has reached stay bound to one shared zeroed block, so a stray read of them returns zeros: a driver can
// report strict non-resident reads and still fault on them (see SparseAddressTable).
// Memory no live buffer lies on goes back to the device (TrimIdle).
internal sealed unsafe class SparseGuestArena
{
    // Memory is bound in units of this size at least.
    internal const ulong Granule = 2UL << 20;
    // Device memory is allocated and given back in pieces that never cross a multiple of this guest size. The zero block has
    // this size too, so one bind stands for a whole piece.
    private const ulong MaxChunk = 32UL << 20;

    // One piece of device memory and the guest range it holds. A wider arena shares the pieces of the ones it replaces.
    private sealed class Chunk(DeviceMemory memory, GpuResidency.Entry? residency, ulong address, ulong size)
    {
        public readonly DeviceMemory Memory = memory;
        public readonly GpuResidency.Entry? Residency = residency;
        public readonly ulong Address = address;
        public readonly ulong Size = size;
        // Buffers that lie on it, in any arena, until the GPU is done with them.
        public int Users;
        // Arenas that bind it; the last one frees it.
        public int Arenas = 1;
        public long IdleSince;
    }

    private static long _boundBytes;

    // Device memory bound across every arena (reported with the buffer statistics).
    internal static long BoundBytes => Interlocked.Read(ref _boundBytes);

    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    private readonly uint _memoryType;
    // The memory behind each granule; null while it is on the zero block.
    private readonly Chunk?[] _chunks;
    // Pieces a submitted bind has taken out of the arena; freed once that bind is done.
    private readonly List<Chunk> _unbound = [];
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
        uint memoryType, ulong deviceAddress)
    {
        _device = device;
        _scheduler = scheduler;
        _handle = handle;
        Base = begin;
        Size = size;
        _memoryType = memoryType;
        _chunks = new Chunk?[size / Granule];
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

    internal bool Contains(ulong begin, ulong end) => begin >= Base && end <= Base + Size && begin < end;

    // Whether this device can host an arena at all: a sparse queue, and memory bound to more than one place (the zero block,
    // and the arena that replaces another).
    internal static bool IsSupported(GpuDeviceInfo device) => device.SparseQueue.Handle != 0 && device.SparseAliasing;

    // An arena over [begin, end), widened to whole granules, that takes over the memory of the replaced arenas (all inside the
    // span). Null when the device cannot make it: unsupported tells a limit of the device, which any larger span meets too,
    // from a failure that can pass (out of memory).
    internal static SparseGuestArena? TryCreate(GpuDeviceInfo device, SubmissionScheduler scheduler, ulong begin, ulong end,
        IReadOnlyList<SparseGuestArena> replaced, out bool unsupported)
    {
        unsupported = true;
        if (!IsSupported(device) || end <= begin) return null;
        var vk = device.Vk;
        begin &= ~(Granule - 1);
        var size = ((end + Granule - 1) & ~(Granule - 1)) - begin;
        vk.GetPhysicalDeviceProperties(device.PhysicalDevice, out var properties);
        if (properties.Limits.SparseAddressSpaceSize < size) return null;

        var sharedFamilies = device.SharedQueueFamilies;
        VkBuffer handle;
        const BufferUsageFlags flags = GpuBuffer.AddressedFlags;
        fixed (uint* families = sharedFamilies)
        {
            var create = new BufferCreateInfo
            {
                SType = StructureType.BufferCreateInfo,
                Size = size,
                Usage = flags,
                // The memory can be bound to the arena that replaces this one at the same time.
                Flags = BufferCreateFlags.SparseBindingBit | BufferCreateFlags.SparseResidencyBit | BufferCreateFlags.SparseAliasedBit,
                SharingMode = sharedFamilies is { Length: > 1 } ? SharingMode.Concurrent : SharingMode.Exclusive,
                QueueFamilyIndexCount = sharedFamilies is { Length: > 1 } ? (uint)sharedFamilies.Length : 0,
                PQueueFamilyIndices = sharedFamilies is { Length: > 1 } ? families : null,
            };
            if (vk.CreateBuffer(device.Device, &create, null, out handle) != Result.Success) return null;
        }

        vk.GetBufferMemoryRequirements(device.Device, handle, out var requirements);
        if (requirements.Alignment <= Granule)
        {
            foreach (var type in GpuBuffer.RankMemoryTypes(device, requirements.MemoryTypeBits, GpuBufferUsage.DeviceLocal))
            {
                if ((device.GetMemoryTypeFlags(type) & MemoryPropertyFlags.DeviceLocalBit) == 0) continue;
                if (replaced.Count != 0 && replaced[0]._memoryType != type) continue;
                var addressInfo = new BufferDeviceAddressInfo { SType = StructureType.BufferDeviceAddressInfo, Buffer = handle };
                var address = vk.GetBufferDeviceAddress(device.Device, &addressInfo);
                if (address == 0) break;
                unsupported = false;
                var arena = new SparseGuestArena(device, scheduler, handle, begin, size, type, address);
                try
                {
                    arena.BindInitial(replaced);
                    arena._creating = false;
                    if (SharpEmu.HLE.BranchPathCounters.Enabled)
                        SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.SparseArenas);
                    return arena;
                }
                catch (InvalidOperationException error)
                {
                    Console.Error.WriteLine($"[GPU][WARN] {error.Message}");
                    arena.Destroy();
                    return null;
                }
            }
        }

        vk.DestroyBuffer(device.Device, handle, null);
        return null;
    }

    // Binds real memory to every block of [begin, end) that is still on the zero block. When this returns, the commands
    // recorded from now on (and every submission after the bind) see resident memory there, zeroed where it is new.
    internal void Cover(ulong begin, ulong end)
    {
        if (!Contains(begin, end))
        {
            throw SubmissionScheduler.Fatal($"The arena range is outside the arena: begin=0x{begin:X} end=0x{end:X} base=0x{Base:X} size=0x{Size:X}.");
        }

        var first = (int)((begin - Base) / Granule);
        var last = (int)((end - 1 - Base) / Granule);
        List<Chunk>? added = null;
        var submitted = false;
        try
        {
            for (var index = first; index <= last;)
            {
                if (_chunks[index] is not null)
                {
                    index++;
                    continue;
                }

                var address = Base + (ulong)index * Granule;
                var limit = (address & ~(MaxChunk - 1)) + MaxChunk;
                var runEnd = index + 1;
                while (runEnd <= last && _chunks[runEnd] is null && Base + (ulong)runEnd * Granule < limit) runEnd++;
                var size = (ulong)(runEnd - index) * Granule;
                var memory = Allocate(size);
                (added ??= []).Add(new Chunk(memory, _device.Residency?.Find(memory), address, size));
                index = runEnd;
            }

            if (added is null) return;
            var binds = new SparseMemoryBind[added.Count];
            for (var i = 0; i < binds.Length; i++) binds[i] = BindOf(added[i], added[i].Memory);
            Submit(binds, binds, ref submitted);
        }
        finally
        {
            if (added is not null)
            {
                foreach (var chunk in added)
                {
                    // Memory a bind was submitted for belongs to the arena even if the call failed; it is freed with it.
                    if (submitted) Place(chunk);
                    else _device.FreeMemory(chunk.Memory);
                }
            }
        }
    }

    private void Place(Chunk chunk)
    {
        chunk.IdleSince = Environment.TickCount64;
        lock (Gate)
        {
            _chunks.AsSpan((int)((chunk.Address - Base) / Granule), (int)(chunk.Size / Granule)).Fill(chunk);
        }

        Interlocked.Add(ref _boundBytes, (long)chunk.Size);
        if (SharpEmu.HLE.BranchPathCounters.Enabled)
            SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.SparseBoundBytes, (long)chunk.Size);
    }

    private SparseMemoryBind BindOf(Chunk chunk, DeviceMemory memory) =>
        new() { ResourceOffset = chunk.Address - Base, Size = chunk.Size, Memory = memory };

    // Gives back the memory no buffer has lain on for minimumAge milliseconds: its blocks return to the zero block, and the
    // memory is freed once that bind is done. Never waits for the GPU; a bind still in flight leaves the work to a later call.
    internal void TrimIdle(long now, long minimumAge)
    {
        if (_pending)
        {
            if (_device.Vk.GetFenceStatus(_device.Device, _fence) != Result.Success) return;
            WaitPrevious();
        }

        List<Chunk>? idle = null;
        lock (Gate)
        {
            for (var index = 0; index < _chunks.Length;)
            {
                if (_chunks[index] is not { } chunk)
                {
                    index++;
                    continue;
                }

                var count = (int)(chunk.Size / Granule);
                if (chunk.Users == 0 && now - chunk.IdleSince >= minimumAge)
                {
                    (idle ??= []).Add(chunk);
                }

                index += count;
            }
        }

        if (idle is null) return;
        var binds = new SparseMemoryBind[idle.Count];
        var widest = 0;
        for (var i = 0; i < binds.Length; i++)
        {
            binds[i] = BindOf(idle[i], _zero);
            if (binds[i].Size > binds[widest].Size) widest = i;
        }

        var submitted = false;
        // A run can be wider than any the zero block was cleared through before.
        Submit(binds, binds.AsSpan(widest, 1), ref submitted);
        lock (Gate)
        {
            foreach (var chunk in idle)
            {
                _chunks.AsSpan((int)((chunk.Address - Base) / Granule), (int)(chunk.Size / Granule)).Clear();
            }
        }

        _unbound.AddRange(idle);
    }

    private DeviceMemory Allocate(ulong size)
    {
        var flags = new MemoryAllocateFlagsInfo { SType = StructureType.MemoryAllocateFlagsInfo, Flags = MemoryAllocateFlags.DeviceAddressBit };
        var info = new MemoryAllocateInfo { SType = StructureType.MemoryAllocateInfo, PNext = &flags, AllocationSize = size, MemoryTypeIndex = _memoryType };
        Check(_device.AllocateMemory(info, out var memory, GpuResidency.Role.Buffer), $"allocating 0x{size:X} bytes");
        return memory;
    }

    // Before the arena is first used, binds every block to the memory a replaced arena holds for it, or to one zeroed block.
    private void BindInitial(IReadOnlyList<SparseGuestArena> replaced)
    {
        _zero = Allocate(MaxChunk);
        foreach (var old in replaced)
        {
            lock (Gate)
            {
                for (var index = 0; index < old._chunks.Length; index++)
                {
                    if (old._chunks[index] is not { } chunk) continue;
                    var address = old.Base + (ulong)index * Granule;
                    if (address == chunk.Address) Interlocked.Increment(ref chunk.Arenas);
                    _chunks[(address - Base) / Granule] = chunk;
                }
            }
        }

        var binds = new List<SparseMemoryBind>();
        var zeroed = default(SparseMemoryBind);
        for (var index = 0; index < _chunks.Length;)
        {
            if (_chunks[index] is { } chunk)
            {
                binds.Add(BindOf(chunk, chunk.Memory));
                index += (int)(chunk.Size / Granule);
                continue;
            }

            var end = index + 1;
            while (end < _chunks.Length && _chunks[end] is null && end - index < (int)(MaxChunk / Granule)) end++;
            var bind = new SparseMemoryBind { ResourceOffset = (ulong)index * Granule, Size = (ulong)(end - index) * Granule, Memory = _zero };
            if (bind.Size > zeroed.Size) zeroed = bind;
            binds.Add(bind);
            index = end;
        }

        var submitted = false;
        // The widest run on the zero block clears every part of it that any run reads.
        Submit(binds.ToArray(), zeroed.Size == 0 ? default : [zeroed], ref submitted);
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
        foreach (var chunk in _unbound) Drop(chunk);
        _unbound.Clear();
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

    // All arenas share this gate: they share memory.
    private static readonly Lock Gate = new();

    // A buffer that lives in the arena holds one reference and the memory under its range; the cache holds the first reference.
    internal void Retain(ulong begin, ulong size)
    {
        Interlocked.Increment(ref _references);
        CountUsers(begin, size, 1);
    }

    internal void Release(ulong begin, ulong size)
    {
        CountUsers(begin, size, -1);
        Release();
    }

    // Reports a use of the memory under [begin, begin + size), so the driver keeps it in video memory like other buffers in use.
    internal void Touch(ulong begin, ulong size)
    {
        var last = (int)((begin + size - 1 - Base) / Granule);
        lock (Gate)
        {
            for (var index = (int)((begin - Base) / Granule); index <= last;)
            {
                if (_chunks[index] is not { } chunk)
                {
                    index++;
                    continue;
                }

                chunk.Residency?.Use(GpuResidency.Role.BoundBuffer);
                index = (int)((chunk.Address + chunk.Size - Base) / Granule);
            }
        }
    }

    internal IEnumerable<GpuResidency.Entry?> ResidencyForTest => _chunks.Where(static chunk => chunk is not null).Distinct().Select(static chunk => chunk!.Residency);

    private void CountUsers(ulong begin, ulong size, int change)
    {
        var last = (int)((begin + size - 1 - Base) / Granule);
        lock (Gate)
        {
            for (var index = (int)((begin - Base) / Granule); index <= last;)
            {
                var chunk = _chunks[index] ?? throw SubmissionScheduler.Fatal(
                    $"An arena buffer has no memory: address=0x{Base + (ulong)index * Granule:X} range=0x{begin:X}+0x{size:X}.");
                if ((chunk.Users += change) == 0) chunk.IdleSince = Environment.TickCount64;
                index = (int)((chunk.Address + chunk.Size - Base) / Granule);
            }
        }
    }

    // The last reference destroys the buffer and gives up its memory.
    internal void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0) Destroy();
    }

    private void Drop(Chunk chunk)
    {
        if (Interlocked.Decrement(ref chunk.Arenas) != 0) return;
        Interlocked.Add(ref _boundBytes, -(long)chunk.Size);
        _device.FreeMemory(chunk.Memory);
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
        for (var index = 0; index < _chunks.Length; index++)
        {
            if (_chunks[index] is { } chunk && chunk.Address == Base + (ulong)index * Granule) Drop(chunk);
        }

        Array.Clear(_chunks);
        foreach (var chunk in _unbound) Drop(chunk);
        _unbound.Clear();
        if (_zero.Handle != 0) _device.FreeMemory(_zero);
        _zero = default;
    }

    private void Check(Result result, string operation)
    {
        if (result == Result.Success) return;
        var message = $"Vulkan sparse guest arena operation failed ({operation}): {result}.";
        throw _creating ? new InvalidOperationException(message) : SubmissionScheduler.Fatal(message);
    }
}
