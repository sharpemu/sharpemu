// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpEmu.HLE;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.GuestMemory;
using SharpEmu.Libs.Ampr;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.VideoOut;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Buffers;

public readonly record struct DownloadPiece(GpuBuffer Buffer, ulong SourceOffset, ulong Address, ulong Size);

// A large buffer a request runs into: the part of it on one side of Point stays with it, the rest goes to the request.
internal readonly record struct BufferTrim(ResourceSlotIdentifier Identifier, bool Tail, ulong Point);

internal readonly record struct OverlapSpan(int First, int Last, ulong Begin, ulong End, bool HasStreamLeap, List<BufferTrim>? Trims = null);

// Guest memory mirrored in device buffers: upload on use, download on CPU fault, page table for BDA.
public sealed unsafe partial class GuestBufferCache : IGuestBufferStore, IDisposable
{
    public const int CachingPageBits = 14;
    public const ulong CachingPageSize = 1UL << CachingPageBits;
    public const ulong CachingPageCount = 1UL << (40 - CachingPageBits);
    public const ulong BdaPageTableSize = CachingPageCount * sizeof(ulong);
    public static readonly ResourceSlotIdentifier NullBufferId = new(0, 1);

    private const ulong MiB = 1024 * 1024;
    private const ulong GdsBufferSize = 64 * 1024;
    private readonly record struct PlannedDownload(GpuBuffer Buffer, ulong Address, BufferDownloadPlacement Placement, ulong Writer);

    private enum ShutdownOutcome
    {
        Pending,
        Drained,
        Failed,
    }

    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    private readonly IGpuQueueRelay _relay;
    private GuestBufferUploader _uploader;
    private readonly IGuestBackedSpace _backing;
    private readonly ICpuMemory _guest;
    private readonly StoreDiffUploads _storeDiff;
    private readonly BdaFaultProcessor _faults;
    private readonly GpuBuffer _gds;
    internal GpuBuffer ZeroConstants { get; }
    private readonly Lazy<GpuBuffer> _imageAtomicLocks;
    private readonly Lazy<GpuBuffer> _storedPages;
    private readonly Lazy<GpuBuffer> _storedPageCopies;
    private readonly SparseAddressTable? _sparseTable;
    private readonly GpuBuffer _bdaPageTable;
    private GpuBuffer? _bdaFallback;
    private GpuBuffer? _bdaFallbackAddress;
    private GpuBuffer? _localDataShareSpill;
    private readonly GuestBufferRegistry<GpuBuffer> _registry = new(CachingPageSize, PageOwnerTable.AddressSpaceSize);
    private readonly AvlSpanSet _gpuModifiedRanges = new();
    private readonly ReaderWriterLockSlim _gpuModifiedGate = new(LockRecursionPolicy.NoRecursion);

    private GpuModifiedWrite WriteGpuModified()
    {
        _gpuModifiedGate.EnterWriteLock();
        return new GpuModifiedWrite(this);
    }

    private readonly ref struct GpuModifiedWrite(GuestBufferCache cache)
    {
        public void Dispose()
        {
            cache._gpuModifiedRanges.PublishChanges();
            cache._gpuModifiedGate.ExitWriteLock();
        }
    }
    private readonly GuestPageTracker _tracker;
    private readonly GuestWriteReservations _managedWrites;
    private readonly TransferRing _stageCapacity;
    private GpuRingBuffer _staging => _stageCapacity.Buffer;
    private readonly ParallelGuestCopy _sweepCopy;
    private readonly TransferRing _streamCapacity;
    private GpuRingBuffer _stream => _streamCapacity.Buffer;
    private readonly TransferRing _downloadCapacity;
    private readonly TransferRing _deviceCapacity;
    private GpuRingBuffer _download => _downloadCapacity.Buffer;
    private readonly List<GpuRingBuffer> _retiredRings = [];
    private readonly object _shutdownGate = new();
    private readonly BufferRetirementPolicy _retirementPolicy = new();
    private ShutdownOutcome _outcome;
    private bool _faultProcessPending;
    private bool _disposed;

    public GuestBufferCache(
        GpuDeviceInfo device,
        SubmissionScheduler scheduler,
        IGpuQueueRelay relay,
        PageGuard pages,
        ICpuMemory guest,
        IGuestBackedSpace backing)
    {
        _device = device;
        _scheduler = scheduler;
        _relay = relay;
        _backing = backing;
        _guest = guest;
        _storeDiff = new StoreDiffUploads(guest) { BlockNamed = () => _copiedBytes?.Remove(0, ulong.MaxValue) };
        _faults = new BdaFaultProcessor(device, scheduler, this, CachingPageBits, CachingPageCount);
        scheduler.BeforeMemoryPublication = _faults.LandStores;
        _gds = new GpuBuffer(device, scheduler, GpuBufferUsage.Stream, 0, GpuBuffer.AllFlags, GdsBufferSize);
        ZeroConstants = new GpuBuffer(device, scheduler, GpuBufferUsage.Stream, 0, GpuBuffer.AddressedFlags, SharpEmu.ShaderCompiler.ShaderCompileRequest.MaxConstantReach * sizeof(uint));
        ZeroConstants.Mapped.Clear();
        ZeroConstants.Flush(0, ZeroConstants.Size);
        _imageAtomicLocks = new(() =>
        {
            // Host initialization is visible on the first submission. Worker recordings can share this allocation.
            var buffer = new GpuBuffer(device, scheduler, GpuBufferUsage.Stream, 0, GpuBuffer.AllFlags, 4096 * sizeof(uint));
            buffer.Mapped.Clear();
            buffer.Flush(0, buffer.Size);
            return buffer;
        });
        _storedPages = new(() => new GpuBuffer(device, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, StoredPagesBytes));
        _storedPageCopies = new(() => new GpuBuffer(device, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, StoredPageCopiesBytes));
        _sparseTable = SparseAddressTable.TryCreate(device, scheduler);
        _bdaPageTable = _sparseTable?.Buffer ?? new GpuBuffer(device, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, BdaPageTableSize);
        _tracker = new GuestPageTracker(pages) { BeforeCpuStore = KeepBeforeCpuStore, TakenForUpload = _storeDiff.NoteTaken };
        if (LeavesUnreadPages) _tracker.UnreadPages = new UnreadPageRule(_tracker);
        _managedWrites = pages.ManagedWrites;
        _stageCapacity = new(this, GpuBufferUsage.Upload, 16 * MiB, 512 * MiB);
        // Up to three helper threads copy a large sweep's guest bytes with the render thread, and a large upload's.
        _sweepCopy = new ParallelGuestCopy(guest, Math.Clamp(Environment.ProcessorCount - 1, 0, 3));
        _uploader = new GuestBufferUploader(device, scheduler, guest, _staging, _sweepCopy);
        _scheduler.Submitting += FinishSweepCopy;
        _streamCapacity = new(this, GpuMemoryPlacement.StreamRing, 8 * MiB, 64 * MiB, GpuBuffer.AddressedFlags);
        _downloadCapacity = new(this, GpuBufferUsage.Download, 4 * MiB, 64 * MiB);
        _deviceCapacity = new(this, GpuBufferUsage.DeviceLocal, MiB, 128 * MiB);
        StreamOffsetAlignment = device.MinUniformBufferOffsetAlignment;
        MappedBudget = RenderDocCapture.IsAvailable ? 0 : device.MappedDeviceLocalBudget;
        AllocatesMappedBuffers = device.ResizableBar && MappedBudget != 0;
        _gds.Mapped.Clear();
        _gds.Flush(0, _gds.Size);
        var nullId = _registry.AllocateBuffer(new GpuBuffer(device, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AddressedFlags, 16), 0, 16);
        if (nullId != NullBufferId)
        {
            throw SubmissionScheduler.Fatal("The null buffer occupies the wrong slot.");
        }
    }

    public IGuestImageCache? ImageCache { get; set; }

    // An overlaid read gets pending dump values copied in by OverlayGuestPublications instead of waiting.
    internal enum PublicationAccess { Read, OverlaidRead, HostRead, Write, Overwrite }

    internal Action<ulong, ulong, PublicationAccess>? CompleteGuestPublications { get; set; }

    // Whether a label or query result has still to be published in the range.
    internal Func<ulong, ulong, bool>? HasGuestPublication { get; set; }

    // Arguments: buffer, offset of the guest address in that buffer, guest address, size.
    internal Action<GpuBuffer, ulong, ulong, ulong>? OverlayGuestPublications { get; set; }

    // Runs behind a device-address sweep.
    internal Action? OverlayHeldWrites { get; set; }

    internal Func<long>? PublicationOrdinal { get; set; }

    public bool DefersGpuWriteProtection
    {
        get => _tracker.DefersGpuWriteProtection;
        set => _tracker.DefersGpuWriteProtection = value;
    }

    internal IGpuQueueRelay Relay => _relay;

    public void ApplyPendingGpuProtections() => _tracker.ApplyPendingGpuProtections();

    public GpuBuffer GdsBuffer => _gds;

    public GpuBuffer ImageAtomicLocks => _imageAtomicLocks.Value;

    // One bit per block of guest memory, address modulo 16 GiB, set by programs that report what they store to
    // (BufferResource.ReportsPages) and taken out again by CopyStoredPages. The CPU's data often lies on the pages of a program's.
    public GpuBuffer StoredPages => _storedPages.Value;

    private const ulong StoredBlockBytes = 1ul << BindingLayout.StoredBlockBits;
    private const ulong StoredPagesBytes = 8 * MiB;
    private const ulong StoredPageCopiesBytes = 16 * MiB;
    // The guest bytes a word of it stands for.
    private const ulong StoredPagesSpan = 32 * StoredBlockBytes;

    public GpuBuffer BdaPageTableBuffer => _bdaPageTable;

    // Compact loads use zeros for out-of-range words and all ones for missing BVH nodes.
    public bool HasDeviceAddressFallback => Volatile.Read(ref _bdaFallbackAddress) is not null;

    public GpuBuffer DeviceAddressFallbackBuffer
    {
        get
        {
            if (_bdaFallbackAddress is null)
            {
                _bdaFallback = new GpuBuffer(_device, _scheduler, GpuBufferUsage.DeviceLocal, 0,
                    GpuBuffer.AddressedFlags, 2 * CachingPageSize);
                _bdaFallback.Fill(0, CachingPageSize, 0);
                _bdaFallback.Fill(CachingPageSize, CachingPageSize, uint.MaxValue);
                var fallbackAddress = new GpuBuffer(_device, _scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, 16);
                var address = _bdaFallback.DeviceAddress;
                fallbackAddress.Fill(0, sizeof(uint), (uint)address);
                fallbackAddress.Fill(sizeof(uint), sizeof(uint), (uint)(address >> 32));
                Volatile.Write(ref _bdaFallbackAddress, fallbackAddress);
            }

            return _bdaFallbackAddress;
        }
    }

    // The LDS of compute programs whose LDS does not fit the device's shared memory (DescriptorBindingKind.LocalDataShareSpill):
    // a power of two of slots, at most what one storage-buffer binding holds (LocalDataShareSpill.Capacity). It grows on the
    // render thread to the most slots a dispatch has needed; a replaced buffer is released once the work recorded so far,
    // and the slices cut so far, have completed (a slice recorded on a worker may still bind it).
    public bool HasLocalDataShareSpill(uint slots) =>
        Volatile.Read(ref _localDataShareSpill) is { } buffer && buffer.Size >= slots * ShaderCompiler.LocalDataShareSpill.SlotBytes;

    public GpuBuffer? LocalDataShareSpill => Volatile.Read(ref _localDataShareSpill);

    public GpuBuffer ReserveLocalDataShareSpill(uint slots)
    {
        if (!HasLocalDataShareSpill(slots))
        {
            var buffer = new GpuBuffer(_device, _scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags,
                slots * ShaderCompiler.LocalDataShareSpill.SlotBytes);
            var replaced = _localDataShareSpill;
            Volatile.Write(ref _localDataShareSpill, buffer);
            _device.InvalidateDescriptorResources();
            if (replaced is not null)
            {
                _scheduler.QueueCompletionAction(replaced.Dispose);
            }
        }

        return _localDataShareSpill!;
    }

    public GpuBuffer FaultBuffer => _faults.FaultBuffer;

    public ulong TotalUsedMemory => _registry.RegisteredBytes;

    public int BufferCount => _registry.RegisteredCount;

    // The stream fast path aligns to this; the presenter raises it to its descriptor alignment.
    public ulong StreamOffsetAlignment { get; set; }

    public void ForEachBuffer(Action<GpuBuffer> visit)
    {
        for (var index = 0; index < _registry.RegisteredCount; index++)
        {
            visit(_registry.GetBuffer(_registry.GetRegisteredIdentifier(index)));
        }
    }

    public GpuBuffer GetBuffer(ResourceSlotIdentifier bufferIdentifier) => _registry.GetBuffer(bufferIdentifier);

    public GpuRingBuffer GetUtilityBuffer(GpuBufferUsage usage) => SubmissionScheduler.ReadOnlyThread ? throw SubmissionScheduler.ReadOnlyViolation("utility buffer") : usage switch
    {
        GpuBufferUsage.Upload => _stageCapacity.Export(),
        GpuBufferUsage.Stream => _streamCapacity.Export(),
        GpuBufferUsage.Download => _downloadCapacity.Export(),
        GpuBufferUsage.DeviceLocal => _deviceCapacity.Export(),
        _ => throw SubmissionScheduler.Fatal("The utility buffer usage is invalid."),
    };

    internal GpuCommands.IndirectArgumentWrites IndirectArgumentWrites { get; } = new();

    bool IGuestBufferStore.MarkCpuWrite(ulong address, ulong size) => MarkCpuWrite(address, size, storeFollows: false);

    bool IGuestBufferStore.MarkCpuStore(ulong address, ulong size) => MarkCpuWrite(address, size, storeFollows: true);

    // The first store of the CPU to a page since its upload. A shader may store to the page before the next upload and no report tell of it by then: with
    // the bytes from before the store that upload sends what the CPU changed, not the page.
    private void KeepBeforeCpuStore(ulong page)
    {
        if (_storeDiff.ExpectsStores(page)) _storeDiff.KeepBeforeStore(page, _backing);
    }

    // The emulator writes through a view of its own and marks the pages behind that.
    void IGuestBufferStore.PrepareCpuStore(ulong address, ulong size)
    {
        for (var page = address & ~(StoreDiffUploads.PageBytes - 1UL); page < address + size; page += StoreDiffUploads.PageBytes)
        {
            if (_storeDiff.ExpectsStores(page) && !_tracker.MayHaveCpuDirtyPages(page, StoreDiffUploads.PageBytes) &&
                !_tracker.MayHaveGpuDirtyPages(page, StoreDiffUploads.PageBytes)) _storeDiff.KeepBeforeStore(page, _backing);
        }
    }

    // A CPU write fault: true when the range is tracked and any GPU data reached guest memory.
    private bool MarkCpuWrite(ulong address, ulong size, bool storeFollows)
    {
        IndirectArgumentWrites.Invalidate(address, size);
        var tracked = _tracker.InvalidateRegion(address, size, out var needsGpuFlush, storeFollows);
        if (needsGpuFlush && !_relay.IsGpuQueueThread && TryTakeUnstored(address, size)) _tracker.InvalidateRegion(address, size, out needsGpuFlush, storeFollows);
        var completed = !needsGpuFlush || ReadMemoryOrAwaitShutdown(address, size, isWrite: true,
            GuestMemoryProfile.ReadbackSource.CpuWriteInvalidation);
        if (GuestGpuMemoryHook.Traces(address, size))
            GuestGpuMemoryHook.Trace(address, size, $"buffer-write tracked={tracked} completed={completed}");
        return tracked && completed;
    }

    // Pages the guest mapped again whose queued mapping invalidation has not run (GuestImageCache.MarkRemappedPagesWritten):
    // the guest's bytes there are the new mapping's. A buffer's GPU ownership of them was taken after the unmap (an unmap
    // drains earlier owners) by work ordered before the invalidation, over bytes that predate the mapping, so it is
    // dropped instead of downloaded over the new bytes, and the pages turn CPU-written as the invalidation will mark them.
    internal bool MarkRemappedWithoutDownload(ulong address, ulong size)
    {
        using var gate = _reportGate.EnterScope();
        IndirectArgumentWrites.Invalidate(address, size);
        if (_tracker.MayHaveGpuDirtyPages(address, size) && _tracker.HasGpuDirtyPages(address, size))
        {
            WithdrawLandings(address, size);
            using (WriteGpuModified())
            {
                _gpuModifiedRanges.Remove(address, size);
            }

            BumpGpuModifiedVersion(address, size);
            ClearGpuDirtyPagesOfRemovedRange(address, size);
            NoteBufferDiffers(address, size);
        }

        // No page of the range is GPU-dirty now, so nothing waits for a download.
        return _tracker.InvalidateRegion(address, size, out _);
    }

    void IGuestBufferStore.NoteUnmapped(ulong address, ulong size)
    {
        FinishSweepCopy(ParallelGuestCopy.Cause.Unmap);
        NoteBufferDiffers(address, size);
    }

    // The buffer holds other bytes than guest memory, and no download will tell: the next upload of a page is whole.
    internal void NoteBufferDiffers(ulong address, ulong size)
    {
        WithdrawLandings(address, size);
        ForgetReadBack(address, size);
        _storeDiff.DropShadows(address, size);
    }

    // For bytes that the buffer holds, too, or takes in the same step of the queue.
    private bool TryWriteBacking(ulong address, ReadOnlySpan<byte> bytes)
    {
        FinishSweepCopy(ParallelGuestCopy.Cause.Backing);
        WithdrawLandings(address, (ulong)bytes.Length);
        if (!_backing.TryWriteBacking(address, bytes)) return false;
        _storeDiff.NoteDownloaded(address, bytes);
        return true;
    }

    // A managed write has landed: pages an upload cleaned between MarkCpuWrite and the write turn
    // CPU-dirty again. GPU-dirty pages stay as they are, since a download now would replace the new bytes.
    void IGuestBufferStore.MarkCpuWriteLanded(ulong address, ulong size)
    {
        IndirectArgumentWrites.Invalidate(address, size);
        _storeDiff.NoteReplaced(address, size);
        var tracked = _tracker.MarkLandedCpuWrite(address, size);
        if (GuestGpuMemoryHook.Traces(address, size))
            GuestGpuMemoryHook.Trace(address, size, $"buffer-write-landed tracked={tracked}");
    }

    void IGuestBufferStore.StoreOverGpuData(ulong address, ReadOnlySpan<byte> bytes)
    {
        while (_scheduler.Active && !bytes.IsEmpty)
        {
            var part = bytes[..(int)Math.Min((ulong)bytes.Length, TrackerLayout.PageBytes - address % TrackerLayout.PageBytes)];
            // Under an image the page comes back first, and the store lands over it.
            if (_tracker.HasGpuDirtyPages(address, (ulong)part.Length) && !TryWriteOverGpuBytes(address, part) &&
                ((IGuestBufferStore)this).MarkCpuWrite(address, (ulong)part.Length))
            {
                BeforeImageBackingWrite();
                _ = _backing.TryWriteBacking(address, part);
            }
            address += (ulong)part.Length;
            bytes = bytes[part.Length..];
        }
    }

    bool IGuestBufferStore.MayHoldGpuData(ulong address, ulong size) =>
        _tracker.MayHaveGpuDirtyPages(address, size) || MayHoldShaderStores(address, size);

    void IGuestBufferStore.NoteReplaced(ulong address, ulong size) => _storeDiff.NoteReplaced(address, size);

    bool IGuestBufferStore.NoteEmulatorWrite(ulong address, ulong size)
    {
        IndirectArgumentWrites.Invalidate(address, size);
        _storeDiff.NoteReplaced(address, size);
        var tracked = _tracker.MarkCpuWriteKeepingProtection(address, size, out var needsGpuFlush);
        return needsGpuFlush ? _tracker.MarkLandedCpuWrite(address, size) : tracked;
    }

    public bool TrySynchronizeCpuRead(ulong address, ulong size) =>
        TrySynchronizeCpuRead(address, size, GuestMemoryProfile.ReadbackSource.CpuReadSynchronization);

    public bool TrySynchronizeCpuRead(ulong address, ulong size, GuestMemoryProfile.ReadbackSource source) =>
        !_tracker.MayHaveGpuDirtyPages(address, size) ||
        !_tracker.HasGpuDirtyPages(address, size) ||
        ReadMemoryOrAwaitShutdown(address, size, isWrite: false, source);

    // A CPU read of a range that can cover several buffers, such as the rest of a command buffer: each caching page of it
    // synchronizes as a read inside that page would, so the range downloads through the buffers that hold it and no buffer
    // is created or merged for it. False only when a download could not complete.
    public bool TrySynchronizeCpuReadRange(ulong address, ulong size, GuestMemoryProfile.ReadbackSource source)
    {
        var end = address + size;
        for (var page = address; page < end;)
        {
            var next = Math.Min((page | (CachingPageSize - 1)) + 1, end);
            if (!TrySynchronizeCpuRead(page, next - page, source))
            {
                return false;
            }

            page = next;
        }

        return true;
    }

    // Lock-free on the GPU queue thread; see GuestPageTracker.MayHaveGpuDirtyPages.
    public bool MayHaveGpuDirtyPages(ulong address, ulong size) => _tracker.MayHaveGpuDirtyPages(address, size);

    // A CPU read fault: GPU-dirty pages download through the worker first.
    public bool DownloadToCpu(ulong address, ulong size)
    {
        var tracked = _tracker.HasRegion(address, size);
        var dirty = tracked && _tracker.HasGpuDirtyPages(address, size);
        var completed = tracked && (!dirty || ReadMemoryOrAwaitShutdown(address, size, isWrite: false,
            GuestMemoryProfile.ReadbackSource.StoreDownload));
        // What ReleaseUnstored gave back opens for the window of the first read.
        if (completed) _tracker.OpenForReads(address & ~(ReadbackWindowBytes - 1), ReadbackWindowBytes);
        if (GuestGpuMemoryHook.Traces(address, size))
            GuestGpuMemoryHook.Trace(address, size, $"buffer-read tracked={tracked} gpu_dirty={dirty} completed={completed}");
        return completed;
    }

    public void InvalidateMemory(ulong guestAddress, ulong size)
    {
        if (!IsValidRange(guestAddress, size))
        {
            throw SubmissionScheduler.Fatal("The memory invalidation range is invalid.");
        }

        _tracker.InvalidateRegion(guestAddress, size, () => ReadMemory(guestAddress, size, isWrite: true));
    }

    public void ReadMemory(ulong guestAddress, ulong size, bool isWrite = false)
    {
        if (!isWrite && _relay.IsGpuQueueThread && TryLandFills(guestAddress, size)) return;
        if (!ReadMemoryOrAwaitShutdown(guestAddress, size, isWrite))
        {
            throw SubmissionScheduler.Fatal($"Cannot download buffer data after a failed shutdown: addr=0x{guestAddress:X16} size=0x{size:X16}");
        }
    }

    public ResourceSlotIdentifier FindBuffer(ulong guestAddress, ulong size)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.BufferCacheLookup);
        if (guestAddress == 0)
        {
            return NullBufferId;
        }

        if (!IsValidRange(guestAddress, size))
        {
            throw SubmissionScheduler.Fatal("The buffer lookup range is invalid.");
        }

        var owner = _registry.FindContainingBuffer(guestAddress, size);
        // Behind the sweep in front of a program that stores through addresses a buffer takes only the pages asked for. Others would come without the bytes of
        // guest memory, and the next sweep would put those over what the program has stored there.
        if (!owner.IsValid && !_expectsWriter) owner = OwnBufferAhead(guestAddress, size);
        if (owner.IsValid) return owner;
        var range = _expectsWriter ? new GuestSpan(guestAddress, size) : NewBufferRange(guestAddress, size);
        return CreateBuffer(range.Address, range.Size);
    }

    // Resolve merges before tessellation captures physical pointers into these allocations.
    public void PrepareBufferAllocations(ReadOnlySpan<GuestSpan> ranges)
    {
        Span<GuestSpan> pages = ranges.Length <= 64 ? stackalloc GuestSpan[ranges.Length] : new GuestSpan[ranges.Length];
        for (var index = 0; index < ranges.Length; index++)
        {
            var range = ranges[index];
            if (!IsValidRange(range.Address, range.Size) ||
                !PageOwnerTable.TryGetPageRange(range.Address, range.Size, out var first, out var end))
                throw SubmissionScheduler.Fatal($"The prepared buffer allocation range is invalid: address=0x{range.Address:X16} size=0x{range.Size:X16}.");
            pages[index] = new GuestSpan(first * CachingPageSize, (end - first) * CachingPageSize);
        }
        pages.Sort(static (left, right) => left.Address.CompareTo(right.Address));

        for (var index = 0; index < pages.Length;)
        {
            var range = pages[index];
            var next = index + 1;
            while (next < pages.Length && pages[next].Address <= range.End)
            {
                range = new GuestSpan(range.Address, Math.Max(range.End, pages[next].End) - range.Address);
                next++;
            }

            if (next > index + 1 || _registry.HasOverlap(range.Address, range.Size))
                _ = FindBuffer(range.Address, range.Size);
            index = next;
        }
    }

    public (GpuBuffer Buffer, ulong Offset) ObtainBuffer(ulong guestAddress, ulong size, bool isWritten, bool isTexelBuffer = false,
        ResourceSlotIdentifier bufferIdentifier = default, ulong traceShaderHash = 0, bool allowStream = true, bool requiresDeviceAddress = false,
        bool reportsPages = false, bool alsoInGuestMemory = false, long imageWritten = long.MaxValue)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("buffer obtain");
        }

        CompleteGuestPublications?.Invoke(guestAddress, size, isWritten ? PublicationAccess.Write : PublicationAccess.OverlaidRead);
        if (isWritten && ImageClearTrace.Enabled) ImageCache?.TraceGuestWrite("shader-buffer-write", guestAddress, size, shaderHash: traceShaderHash);
        if (MeshDrawTrace.Active) MeshDrawTrace.Range("buffer-obtain", guestAddress, size, $"written={isWritten} texel={isTexelBuffer} hash=0x{traceShaderHash:X16}", remember: true);
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.BufferAcquisitionChecks);
        var command = _scheduler.Current;
        if (command.IsInvalid || !IsValidRange(guestAddress, size))
        {
            throw SubmissionScheduler.Fatal("A buffer request requires a command buffer that is recording.");
        }

        // Admission precedes all tracker/image/backing locks and lasts through GPU ownership publication.
        using var managedWriteClaim = isWritten ? _managedWrites.BeginGpuClaim(guestAddress, size) : default;

        var memoSet = -1;
        (GpuBuffer? Buffer, ulong Offset) remembered = default;
        if (!isWritten && ObtainMemoUse != ObtainMemoMode.Off)
        {
            memoSet = ObtainMemoSet(guestAddress, size);
            if (TryServeObtainMemo(memoSet, guestAddress, size, isTexelBuffer, out remembered))
            {
                return (remembered.Buffer!, remembered.Offset);
            }
        }

        // A page a shader stored to through a device address stays the CPU's while the CPU writes it, so it is never
        // GPU-dirty, yet guest memory lacks the shader's bytes until a download: only the resident buffer (whose uploads
        // of such pages send just the CPU's changes, StoreDiffUploads) holds both.
        if (!isWritten && allowStream && !requiresDeviceAddress &&
            PrefersStreamCopy(guestAddress, size, isTexelBuffer) &&
            ImageCache?.QueryRegion(guestAddress, size).GpuImageBytes != true)
        {
            if (StreamUseExceeded(guestAddress, size) && !_tracker.IsCpuWriteHotRange(guestAddress, size))
            {
                Interlocked.Increment(ref StreamCleaned);
                _streamCopyShares.Forget(guestAddress, size);
            }
            else
            {
                using var streamProfile = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.BufferStreamUpload);
                var tick = _scheduler.CurrentTick;
                var publications = PublicationOrdinal?.Invoke() ?? 0;
                if (ObservationGated && _streamCopyShares.TryShare(guestAddress, size, _observation, tick, publications, out var sharedOffset, _stream.Lap))
                {
                    _stream.TouchResidency();
                    return (_stream, sharedOffset);
                }

                var stream = _streamCapacity.Request(size);
                if (stream.TryMap(size, out var streamOffset, StreamOffsetAlignment, allowWait: false) &&
                    TryReadStreamSource(guestAddress, stream.Mapped.Slice((int)streamOffset, (int)size)))
                {
                    stream.Commit();
                    if (MeshDrawTrace.Active) MeshDrawTrace.Range("buffer-stream-upload", guestAddress, size, $"offset=0x{streamOffset:X}");
                    OverlayGuestPublications?.Invoke(stream, streamOffset, guestAddress, size);
                    if (ObservationGated && ReferenceEquals(stream, _stream))
                    {
                        _streamCopyShares.Remember(guestAddress, size, _observation, tick, publications, streamOffset, stream.Lap);
                    }

                    stream.TouchResidency();
                    return (stream, streamOffset);
                }
            }
        }

        // A GPU write into memory without backing could never download later; refuse it now.
        if (isWritten && !_backing.IsBackedRange(guestAddress, size))
        {
            throw SubmissionScheduler.Fatal($"Could not write the required direct backing: addr=0x{guestAddress:X16} size=0x{size:X16}");
        }

        var buffer = _registry.TryGetRegisteredBuffer(bufferIdentifier);
        if (buffer == null || !buffer.IsInBounds(guestAddress, size))
        {
            bufferIdentifier = FindBuffer(guestAddress, size);
            buffer = _registry.GetBuffer(bufferIdentifier);
        }

        TouchBuffer(bufferIdentifier);
        if (isWritten)
        {
            // Synchronization may take GPU ownership or skip the upload because it already holds it.
            // An old landing must not clear that page between this decision and TrackWrittenRange.
            using var gate = _reportGate.EnterScope();
            _beingBound.Add(new GuestSpan(guestAddress, size));
            WithdrawWriterPages(guestAddress, size);
        }
        // A persistent upload must track the next CPU write instead of uploading unchanged hot pages.
        // Streaming keeps hot pages writable; the fallback must restore protection before copying.
        _ = SynchronizeBuffer(buffer, guestAddress, size, isWritten, isTexelBuffer, preserveCpuWriteHotPages: false);
        if (isWritten)
        {
            buffer.NoteGpuWrite(buffer.Offset(guestAddress), size, PipelineStageFlags.AllCommandsBit, alsoInGuestMemory, imageWritten);
            if (Diagnostics.DccWriterTrace.Enabled)
            {
                if (traceShaderHash != 0)
                {
                    Diagnostics.DccWriterTrace.CurrentProgram = traceShaderHash;
                }

                Diagnostics.DccWriterTrace.Record(RequireImageCache(), guestAddress, size);
                Diagnostics.DccWriterTrace.RecordWrite(guestAddress, size);
            }

            TrackWrittenRange(buffer, guestAddress, size, AwaitReport(guestAddress, size, reportsPages), alsoInGuestMemory);
            lock (_reportGate) _beingBound.RemoveAt(_beingBound.Count - 1);
        }
        else OverlayGuestPublications?.Invoke(buffer, buffer.Offset(guestAddress), guestAddress, size);

        if (memoSet >= 0)
        {
            RememberObtain(memoSet, guestAddress, size, bufferIdentifier, buffer, remembered);
        }

        return (buffer, buffer.Offset(guestAddress));
    }

    // Binding marked the earlier tick. The shader was recorded after a submission boundary,
    // so a readback waiting on the binding could publish before this write.
    internal void NoteShaderWriteAfterSubmit(GpuBuffer buffer, ulong address, ulong size, bool reportsPages = false)
    {
        if (!ReferenceEquals(buffer, FindOwner(address, size))) return;
        _writtenAfterSubmit.Clear();
        NoteGpuWriteUnlessCpuDirty(buffer, address, size, _writtenAfterSubmit, AwaitReport(address, size, reportsPages));
        // The CPU wrote between these runs after the binding had uploaded the range.
        var next = address;
        foreach (var run in _writtenAfterSubmit)
        {
            NoteDeviceAddressWrites(next, run.Address - next);
            next = run.End;
        }

        NoteDeviceAddressWrites(next, address + size - next);
    }

    private readonly List<GuestSpan> _writtenAfterSubmit = [];

    private void NoteGpuWriteUnlessCpuDirty(GpuBuffer buffer, ulong address, ulong size, List<GuestSpan> accepted, bool reported)
    {
        using var claim = _managedWrites.BeginGpuClaim(address, size);
        WithdrawWriterPages(address, size);
        var first = accepted.Count;
        _tracker.MarkGpuDirtyUnlessCpuDirty(address, size, accepted);
        for (var range = first; range < accepted.Count; range++)
        {
            var run = accepted[range];
            buffer.NoteGpuWrite(buffer.Offset(run.Address), run.Size);
            TrackWrittenRange(buffer, run.Address, run.Size, reported);
        }
    }

    // Pages that device-address stores and atomics wrote (BdaFaultProcessor's write scan): each owner over them now holds GPU
    // data, as after a write through a binding, so a collection downloads it instead of dropping it and a CPU sync does not
    // upload guest bytes over it; the images over them take the new bytes. A page the CPU wrote since its upload stays the
    // CPU's: its bytes reach the GPU at the next sync.
    public static long DeviceAddressWriteRanges;
    internal void NoteDeviceAddressWrites(ulong address, ulong size)
    {
        if (size == 0) return;
        ForgetReadBack(address, size);
        var end = address + size;
        var accepted = new List<GuestSpan>();
        var index = _registry.FindFirstOverlappingIndex(address);
        for (; index < _registry.RegisteredCount && _registry.GetRegisteredAddress(index) < end; index++)
        {
            var id = _registry.GetRegisteredIdentifier(index);
            var buffer = _registry.GetBuffer(id);
            var start = Math.Max(buffer.RangeBegin, address);
            var finish = Math.Min(buffer.RangeEnd, end);
            if (start >= finish) continue;

            TouchBuffer(id);
            // Later uploads of the reported pages send only the bytes the CPU changed (see StoreDiffUploads), so a page
            // both the CPU and a shader wrote keeps the shader's bytes. That includes the pages the tracker leaves to the
            // CPU below: they are the ones that upload exists for.
            if (_backing.IsBackedRange(start, finish - start))
                TrackStorePages(start, finish - start);
            NoteGpuWriteUnlessCpuDirty(buffer, start, finish - start, accepted, reported: false);
            Direct.GuestChangeStamps.Note(start, finish - start);
        }

        for (var page = address & ~(StoreDiffUploads.PageBytes - 1UL); page < end; page += StoreDiffUploads.PageBytes)
        {
            if (accepted.Exists(span => span.Address < page + StoreDiffUploads.PageBytes && page < span.End)) continue;
            _storeDiff.SetUnmerged(page, true);
            if (AsyncReadback is not null) _waitingMerges.Add(page);
        }

        StartShaderByteMerges();
        if (accepted.Count == 0) return;
        Interlocked.Increment(ref DeviceAddressWriteRanges);
        if (ImageCache is { } images)
        {
            foreach (var run in accepted)
                images.InvalidateMemoryCopiesFromDeviceWrite(run.Address, run.Size);
        }
    }

    // What the queue wrote to guest memory while stores of shaders to pages without a buffer were on their way there, each with the last submission that
    // had made any by then. Behind the stores in the stream, they are newer, and no page that belongs to the GPU tells so any more.
    private readonly List<(GuestSpan Range, ulong Writer)> _writtenBehindStores = [];

    // through: the submission the bytes come from, for those that land when it has completed.
    private void NoteWrittenBehindStores(ulong address, ulong size, ulong through = ulong.MaxValue)
    {
        if (_relay.IsGpuQueueThread && _scheduler.PublishingTick is not 0 and var publishing) through = Math.Min(through, publishing);
        var writer = Math.Min(_faults.KeptStoresOnTheWay, through);
        if (writer == 0) return;
        lock (_writtenBehindStores) _writtenBehindStores.Add((new GuestSpan(address, size), writer));
    }

    internal void ForgetWrittenBehindStores(ulong writer)
    {
        lock (_writtenBehindStores) _writtenBehindStores.RemoveAll(write => write.Writer <= writer);
    }

    // Shader stores to pages that had no buffer (BdaFaultProcessor), in the order the shaders made them. They go into guest
    // memory, from where the page's buffer takes them with its next upload; a page that got a buffer the GPU has written
    // since has no such upload, and they go into the buffer as well. The buffer of a clean page may hold newer stores nobody
    // reported yet, so the next upload sends only what changed here.
    // writer: the last submission that made any of them.
    internal void ApplyKeptStores(ReadOnlySpan<KeptStore> stores, ulong writer)
    {
        const int pageBytes = StoreDiffUploads.PageBytes;
        var pages = new Dictionary<ulong, List<KeptStore>>();
        var lastPage = ulong.MaxValue;
        List<KeptStore> list = [];
        foreach (var store in stores)
        {
            var page = store.Address & ~(ulong)(pageBytes - 1);
            if (page != lastPage)
            {
                lastPage = page;
                if (!pages.TryGetValue(page, out list!))
                    pages.Add(page, list = []);
            }

            list.Add(store);
        }

        var bytes = new byte[pageBytes];
        var written = new bool[pageBytes];
        foreach (var (page, pageStores) in pages)
        {
            if (!_backing.IsBackedRange(page, pageBytes))
                continue;

            using var claim = ReserveGpuWrite(page, pageBytes);
            // A landing before withdrawal is in the list of newer writes below. After withdrawal
            // the claim excludes fresh reads and the GPU-owned bytes stay owned.
            WithdrawLandings(page, pageBytes);
            var buffer = HasGpuDirtyPages(page, pageBytes) ? FindOwner(page, pageBytes) : null;
            if (!_backing.TryReadBacking(page, bytes))
                continue;

            if (buffer is null && !_tracker.HasCpuDirtyPages(page, pageBytes) && FindOwner(page, pageBytes) is not null)
            {
                TrackStorePages(page, pageBytes);
                _storeDiff.KeepBeforeStore(page, _backing);
            }

            Array.Clear(written);
            foreach (var store in pageStores)
            {
                var offset = (int)(store.Address - page);
                for (var index = 0; index < sizeof(uint) && offset + index < pageBytes; index++)
                {
                    var mask = (byte)(store.Mask >> (8 * index));
                    if (mask == 0)
                        continue;
                    bytes[offset + index] = (byte)(bytes[offset + index] & ~mask | (byte)(store.Value >> (8 * index)) & mask);
                    written[offset + index] = true;
                }
            }

            // The stores ran before the page had a buffer, so what the GPU wrote through one is newer.
            if (buffer is not null)
            {
                using var gate = _reportGate.EnterScope();
                foreach (var owned in _gpuModifiedRanges.GetOverlappingRanges(page, pageBytes))
                    Array.Clear(written, (int)(owned.Address - page), (int)owned.Size);
            }

            lock (_writtenBehindStores)
            {
                foreach (var (range, tick) in _writtenBehindStores)
                {
                    if (tick < writer) continue;
                    var (from, to) = (Math.Max(range.Address, page), Math.Min(range.End, page + pageBytes));
                    if (from < to) Array.Clear(written, (int)(from - page), (int)(to - from));
                }
            }

            for (var start = 0; start < pageBytes; start++)
            {
                if (!written[start])
                    continue;
                var end = start + 1;
                while (end < pageBytes && written[end])
                    end++;
                var address = page + (ulong)start;
                var run = bytes.AsSpan(start, end - start);
                _backing.TryWriteBacking(address, run);
                HostWrites.Note(address, (ulong)run.Length);
                BumpGpuModifiedVersion(address, (ulong)run.Length);
                if (buffer is not null)
                {
                    WriteDataBuffer(buffer, address, run);
                    _storeDiff.NoteDownloaded(address, run);
                }

                start = end;
            }

            // Leaves a GPU-dirty page as it is.
            IndirectArgumentWrites.Invalidate(page, pageBytes);
            _tracker.MarkLandedCpuWrite(page, pageBytes);
            ImageCache?.InvalidateMemoryCopiesFromDeviceWrite(page, pageBytes);
        }
    }

    // A reported page the CPU keeps (not accepted above) whose uploads are diffed: read it back, so its shader bytes reach guest
    // memory and the shadow (StoreDiffUploads.TryMergeShaderBytes). The shadow holds what the last recorded upload brings, but
    // the read sees submitted work only: with that upload still to be submitted, the bytes it replaces would pass for a shader's
    // and go back over the CPU's new ones. So a page waits until its last write is submitted.
    private sealed record ShaderByteMerge(GpuBuffer Buffer, ulong Page, StoreDiffUploads.Shadow Shadow, byte[] Begin);
    private readonly List<(VulkanAsyncReadback.Ticket Ticket, ShaderByteMerge[] Pages)> _shaderMerges = new();
    private readonly HashSet<ulong> _waitingMerges = [];
    private const int MaxShaderMerges = 4;
    internal int PendingShaderMerges
    {
        get
        {
            lock (_shaderMerges) return _shaderMerges.Count + _waitingMerges.Count;
        }
    }

    private void StartShaderByteMerges()
    {
        if (AsyncReadback is not { } readback || _waitingMerges.Count == 0 || _shaderMerges.Count >= MaxShaderMerges || !readback.HasFreeSlot) return;
        const ulong pageBytes = StoreDiffUploads.PageBytes;
        var submitted = _scheduler.Timeline.LastSubmittedTick;
        var pages = new List<ShaderByteMerge>();
        _waitingMerges.RemoveWhere(page =>
        {
            // Without a shadow the next upload is whole.
            if (FindOwner(page, pageBytes) is not { } buffer || !_storeDiff.HasShadow(page))
            {
                _storeDiff.SetUnmerged(page, false);
                return true;
            }

            // A page with a read in flight waits for it, too: two tickets of one page could land out of order.
            if (buffer.LastGpuWriteTickIn(buffer.Offset(page), pageBytes) > submitted || ShaderMergePending(page)) return false;
            if (_storeDiff.BeginMerge(page, out var shadow) is { } begin) pages.Add(new ShaderByteMerge(buffer, page, shadow!, begin));
            return true;
        });
        if (pages.Count == 0) return;

        var pieces = pages.ConvertAll(merge => new ReadbackPiece(merge.Buffer, merge.Buffer.Offset(merge.Page), pageBytes)).ToArray();
        if (!readback.TryBegin(pieces, submitted, out var ticket) || ticket is null)
        {
            foreach (var merge in pages) _waitingMerges.Add(merge.Page);
            return;
        }

        foreach (var merge in pages)
            merge.Buffer.RetainForeignRead();
        lock (_shaderMerges)
            _shaderMerges.Add((ticket, pages.ToArray()));
    }

    private bool ShaderMergePending(ulong page)
    {
        lock (_shaderMerges)
            return _shaderMerges.Exists(entry => Array.Exists(entry.Pages, merge => merge.Page == page));
    }

    private void LandShaderByteMerges(VulkanAsyncReadback readback, bool abandon = false)
    {
        lock (_shaderMerges)
        {
            for (var index = _shaderMerges.Count - 1; index >= 0; index--)
            {
                var (ticket, pages) = _shaderMerges[index];
                if (!abandon && !readback.IsComplete(ticket))
                    continue;

                _shaderMerges.RemoveAt(index);
                if (abandon) readback.Wait(ticket);
                readback.Complete(ticket, abandon ? null : (piece, bytes) =>
                {
                    var (_, page, shadow, begin) = pages[piece];
                    WithdrawLandings(page, StoreDiffUploads.PageBytes);
                    if (!_storeDiff.TryMergeShaderBytes(page, shadow, begin, bytes, _backing)) _waitingMerges.Add(page);
                    else if (!_waitingMerges.Contains(page)) _storeDiff.SetUnmerged(page, false);
                    BumpGpuModifiedVersion(page, StoreDiffUploads.PageBytes);
                });
                foreach (var merge in pages)
                    merge.Buffer.ReleaseForeignRead();
            }
        }
    }

    // Bytes that are the same in guest memory and in their buffer unless the CPU wrote them since: an upload was recorded or a readback landed, and since
    // then only programs that report their stored pages were bound over them. A page that a report names leaves the set.
    private readonly ReadBackSet _readBack = new();
    // The bindings whose report is still to be read, in stream order, with the submission that copies their marks and the place of the copy. The tick is
    // zero until then.
    private readonly List<(GuestSpan Range, ulong Tick, ulong Copy)> _reports = [];
    private readonly GpuBuffer.CopyRun _storedPageRun = new();
    private ulong _nextStoredPageCopy;
    private bool _storedPagesCleared;
    // The programs of the newest bindings run behind the command buffer that is open.
    internal bool ReportsRunLater { get; set; }
    // Threads of the CPU take pages themselves (TryTakeUnstored) and store to them at once. So it covers both of these, the reports, and whatever lands
    // bytes of the GPU in guest memory because the GPU owns them.
    private readonly Lock _reportGate = new();
    // The ranges that are being bound for a write. Their pages become the GPU's in several steps, and an upload in between can submit the work so far.
    private readonly List<GuestSpan> _beingBound = [];

    // The ranges of _reports for readers without the gate. A report is published in front of the marks of its program and leaves behind the pages it names.
    private GuestSpan[] _awaitedReports = [];

    private void PublishReports() => Volatile.Write(ref _awaitedReports, _reports.Select(static report => report.Range).Distinct().ToArray());

    // Only a later scan tells of stores through device addresses (BdaFaultProcessor), so a page that had one stays out.
    private void NoteReadBack(ulong address, ulong size)
    {
        using var gate = _reportGate.EnterScope();
        _storeDiff.AddReadBack(_readBack, address, size);
    }

    // The ranges one readback brought in, published together.
    private void NoteReadBack(List<GuestSpan> ranges)
    {
        using var gate = _reportGate.EnterScope();
        foreach (var range in ranges)
            _storeDiff.AddReadBack(_readBack, range.Address, range.Size);
    }

    // A page cannot become tracked halfway through publishing an upload. Evict any
    // previous coverage too, including bytes outside a partial report.
    private void TrackStorePages(ulong address, ulong size)
    {
        using var gate = _reportGate.EnterScope();
        _storeDiff.Track(address, size);
        const ulong mask = StoreDiffUploads.PageBytes - 1;
        var first = address & ~mask;
        _readBack.Remove(first, ((address + size + mask) & ~mask) - first);
    }

    private void ForgetReadBack(ulong address, ulong size)
    {
        using var gate = _reportGate.EnterScope();
        _readBack.Remove(address, size);
    }

    // Leaving the gate publishes a whole change, including the exclusion of tracked pages. Readers on the command
    // thread and workers cannot wait for the gate. A miss keeps the GPU dependency (and the stream read's writer tick).
    private bool KnownReadBack(ulong address, ulong size)
    {
        if (!_reportGate.TryEnter()) return false;
        try
        {
            return _readBack.Contains(address, size);
        }
        finally
        {
            _reportGate.Exit();
        }
    }

    // Whether a copy made now would hold a store through an address that no scan has told of. With a queue of their own the copies run
    // beside the newest work, otherwise behind all of it.
    private bool CopiesHoldUnknownStores => AsyncReadback is null ? _faults.HasUnpublishedWrites : !_faults.HasPublishedWrites(_scheduler.CompletedTick);

    // For threads that read guest memory whatever its protection says: whether it may lack bytes the GPU owns. Asks the queued writes first.
    internal bool HasNewerBytes(ulong address, ulong size)
    {
        if (!HasGpuDirtyBytes(address, size)) return false;
        if (CopiesHoldUnknownStores) return true;
        foreach (var range in Volatile.Read(ref _awaitedReports))
            if (range.Address < address + size && address < range.End) return true;
        return !KnownReadBack(address, size);
    }

    // For a written binding: whether its bytes can stay in _readBack until the program's report names the pages it stored to.
    private bool AwaitReport(ulong address, ulong size, bool reportsPages)
    {
        using var gate = _reportGate.EnterScope();
        if (!reportsPages || !_readBack.Overlaps(address, size)) return false;
        if (!_storedPagesCleared) StoredPages.Fill(0, StoredPagesBytes, 0);
        _storedPagesCleared = true;
        var range = new GuestSpan(address, size);
        for (var index = _reports.Count - 1; index >= 0 && _reports[index].Tick == 0; index--)
            if (_reports[index].Range == range) return true;
        _reports.Add((range, 0, 0));
        if (!_awaitedReports.Contains(range)) Volatile.Write(ref _awaitedReports, [.. _awaitedReports, range]);
        return true;
    }

    // Where the marks of a range lie. A range that goes over the end of the bitmap takes all of it.
    private static (ulong Offset, ulong Bytes) MarksOf(GuestSpan range)
    {
        var offset = range.Address / StoredPagesSpan * sizeof(uint) % StoredPagesBytes;
        var bytes = ((range.End - 1) / StoredPagesSpan - range.Address / StoredPagesSpan + 1) * sizeof(uint);
        return offset + bytes <= StoredPagesBytes ? (offset, bytes) : (0, StoredPagesBytes);
    }

    // The marks of the programs in front of this point go to the host and leave the bitmap: a report names only what the programs of its own copy stored
    // to. Without room for all of them they stay for a later copy, since ranges can share words.
    internal void CopyStoredPages()
    {
        // An upload can submit while it holds the locks of tracked regions, and whoever holds the gate may wait for these. Then a later
        // copy takes the marks.
        if (!_reportGate.TryEnter()) return;
        try
        {
            CopyStoredPagesLocked();
        }
        finally
        {
            _reportGate.Exit();
        }
    }

    private void CopyStoredPagesLocked()
    {
        var first = _reports.FindIndex(static report => report.Tick == 0);
        if (first < 0 || ReportsRunLater) return;
        var bytes = 0ul;
        for (var index = first; index < _reports.Count; index++) bytes += MarksOf(_reports[index].Range).Bytes;
        // Together they are never more than the bitmap: ranges can share words, and one over the end of it takes all of it.
        var whole = bytes > StoredPagesBytes;
        if (whole) bytes = StoredPagesBytes;
        var begin = _nextStoredPageCopy + bytes <= StoredPageCopiesBytes ? _nextStoredPageCopy : 0;
        var end = begin + bytes;
        if (_reports.Exists(report => report.Tick != 0 && report.Copy < end && begin < report.Copy + MarksOf(report.Range).Bytes)) return;
        _nextStoredPageCopy = end;
        _storedPageRun.Begin(_scheduler.Current, destinationAfter: GpuBuffer.MemoryAccess | AccessFlags.HostReadBit);
        for (var index = first; index < _reports.Count; index++)
        {
            var range = _reports[index].Range;
            var marks = MarksOf(range);
            _reports[index] = (range, _scheduler.CurrentTick, whole ? begin + marks.Offset : begin);
            if (whole) continue;
            _storedPageRun.Add(StoredPages, marks.Offset, _storedPageCopies.Value, begin, marks.Bytes);
            begin += marks.Bytes;
        }

        if (whole) _storedPageRun.Add(StoredPages, 0, _storedPageCopies.Value, begin, bytes);

        _storedPageRun.End();
        for (var index = first; index < _reports.Count; index++)
        {
            var marks = MarksOf(_reports[index].Range);
            StoredPages.Fill(marks.Offset, marks.Bytes, 0);
        }
    }

    // Reads the reports of the programs that have run. The pages they do not name return when the CPU asks for them.
    private void LandReports()
    {
        using var gate = _reportGate.EnterScope();
        var count = 0;
        while (count < _reports.Count && _reports[count].Tick is not 0 and var tick && _scheduler.IsTickKnownComplete(tick) && _faults.HasPublishedWrites(tick)) count++;
        if (count == 0) return;
        var landed = _reports.GetRange(0, count);
        _reports.RemoveRange(0, count);
        foreach (var report in landed) TakeStoredPages(report.Range, report.Copy, report.Range, noteWrites: true);
        if (landed.Exists(report => !_reports.Exists(later => later.Range == report.Range))) PublishReports();
    }

    private static GuestSpan? Shared(GuestSpan range, ulong window)
    {
        var (first, end) = (Math.Max(range.Address, window), Math.Min(range.End, window + ReadbackWindowBytes));
        return first < end ? new GuestSpan(first, end - first) : null;
    }

    // Whether a program that is bound over the window has marks that no submission copies yet.
    private bool IsReportOpen(ulong window) => _beingBound.Exists(range => Shared(range, window) is not null) ||
        _reports.Exists(report => report.Tick == 0 && Shared(report.Range, window) is not null);

    // For an access of the CPU on a thread of its own: takes the pages of its window that are the same in both copies and that no program has stored to,
    // as the reports tell once the programs bound over them have run. It waits for them here. False when the GPU queue has to read the bytes back.
    internal bool TryTakeUnstored(ulong address, ulong size)
    {
        const ulong mask = TrackerLayout.PageBytes - 1;
        var window = address & ~(ReadbackWindowBytes - 1);
        var (first, end) = (address & ~mask, (address + size + mask) & ~mask);
        if (end > window + ReadbackWindowBytes) return false;
        for (var attempt = 0; attempt < MaxAsyncReadbackAttempts; attempt++)
        {
            ulong tick;
            using (_reportGate.EnterScope())
            {
                if (!_readBack.Contains(first, end - first)) return false;
                var over = _reports.FindAll(report => Shared(report.Range, window) is not null);
                tick = IsReportOpen(window) ? ulong.MaxValue : over.Count == 0 ? 0 : over[^1].Tick;
                if (_scheduler.IsTickKnownComplete(tick))
                {
                    // Of a store through an address only the scan behind it tells.
                    if (CopiesHoldUnknownStores || !_faults.HasPublishedWrites(tick)) return false;
                    foreach (var (range, _, copy) in over) TakeStoredPages(range, copy, Shared(range, window)!.Value, noteWrites: false);
                    GiveBackUnstored(window);
                    return _readBack.Contains(first, end - first);
                }
            }

            Pipelines.ShaderProgramCache.NoteGpuWait();
            // Only the GPU queue ends a submission. What it is binding now is bound when it gets to this.
            if (tick <= _scheduler.HandedOffTick) _scheduler.Timeline.Wait(tick);
            else if (!_relay.TryRunOnGpuQueue(() => _scheduler.HandOff(tick))) return false;
        }

        return false;
    }

    // As TryTakeUnstored for a read on the GPU queue, which waits for no report. Returns whether pages went back or wait for one.
    private bool ReleaseUnstored(ulong window)
    {
        using var gate = _reportGate.EnterScope();
        if (CopiesHoldUnknownStores) return false;
        return IsReportOpen(window) || _reports.Exists(report => Shared(report.Range, window) is not null) || GiveBackUnstored(window);
    }

    // Whole pages only: another part of one can belong to a write that is being bound.
    private bool GiveBackUnstored(ulong window)
    {
        var released = false;
        var block = window & ~(TrackerLayout.BlockBytes - 1);
        foreach (var (start, stop) in _readBack.FullPages(window, ReadbackWindowBytes))
        {
            var first = block + (ulong)start * TrackerLayout.PageBytes;
            var end = block + (ulong)stop * TrackerLayout.PageBytes;
            if (!_gpuModifiedRanges.PublishedOverlaps(first, end - first)) continue;
            WithdrawLandings(first, end - first);
            using (WriteGpuModified())
            {
                _gpuModifiedRanges.Remove(first, end - first);
            }

            BumpGpuModifiedVersion(first, end - first);
            _tracker.GiveBackGpuPages(first, end - first);
            released = true;
        }

        return released;
    }

    // The bytes of the blocks that a report names are only in the buffer now. part: where in its range.
    private void TakeStoredPages(GuestSpan range, ulong copy, GuestSpan part, bool noteWrites)
    {
        var marks = MarksOf(range);
        _storedPageCopies.Value.Invalidate(copy, marks.Bytes);
        var words = MemoryMarshal.Cast<byte, uint>(_storedPageCopies.Value.Mapped.Slice((int)copy, (int)marks.Bytes));
        var (begin, end) = (0ul, 0ul);
        for (var word = part.Address / StoredPagesSpan; word <= (part.End - 1) / StoredPagesSpan; word++)
        {
            var left = words[(int)((word * sizeof(uint) % StoredPagesBytes - marks.Offset) / sizeof(uint))..];
            if (left[0] == 0)
            {
                var skipped = left.IndexOfAnyExcept(0u);
                word += (uint)(skipped < 0 ? left.Length : skipped) - 1;
                continue;
            }

            for (var bits = left[0]; bits != 0;)
            {
                var first = BitOperations.TrailingZeroCount(bits);
                var count = BitOperations.TrailingZeroCount(~(bits >> first));
                bits &= (uint)(ulong.MaxValue << (first + count));
                var block = word * StoredPagesSpan + (ulong)first * StoredBlockBytes;
                if (block != end)
                {
                    TakeStoredBlocks(begin, end, noteWrites);
                    begin = block;
                }

                end = block + (ulong)count * StoredBlockBytes;
            }
        }

        TakeStoredBlocks(begin, end, noteWrites);
    }

    private void TakeStoredBlocks(ulong begin, ulong end, bool noteWrites)
    {
        if (begin == end) return;
        _readBack.Remove(begin, end - begin);
        if (!noteWrites) return;
        if (_relay.IsGpuQueueThread) NoteReportedWrite(begin, end);
        else _landingNotes.Enqueue(() => NoteReportedWrite(begin, end));
    }

    private void NoteReportedWrite(ulong begin, ulong end)
    {
        if (FindOwner(begin, end - begin) is { } owner) NoteHotWindowWrite(owner, begin, end - begin);
    }

    // alsoInGuestMemory: the caller writes the bytes there too, so no readback or read-ahead has to wait for this write.
    private void TrackWrittenRange(GpuBuffer buffer, ulong address, ulong size, bool reported, bool alsoInGuestMemory = false)
    {
        WrittenRangeMarks++;
        _copiedBytes?.Remove(address, size);
        if (!_gpuModifiedRanges.PublishedContains(address, size))
        {
            using (WriteGpuModified())
            {
                _gpuModifiedRanges.Add(address, size);
            }

            BumpGpuModifiedVersion(address, size);
        }

        if (reported) return;
        ForgetReadBack(address, size);
        if (!alsoInGuestMemory)
        {
            if (!_landingNotes.IsEmpty) DrainLandingNotes();
            NoteHotWindowWrite(buffer, address, size);
        }
    }

    // The image cache publishes an image's GPU-only contents into the buffer over the same bytes before a
    // partial write drops them; the buffer then owns them, as after any GPU write. Null without backing.
    [ThreadStatic]
    internal static string? LastWriteBackRefusal;

    // written: the last GPU write of the image (CachedImage.GpuWriteSequence). What was filled in its range since is in guest memory still where it was before
    // the copy (FilledRanges.Remove).
    public GpuBuffer? ObtainBufferForImageWriteBack(ulong guestAddress, ulong size, long written = long.MaxValue)
    {
        if (!IsValidRange(guestAddress, size) || !_backing.IsBackedRange(guestAddress, size))
        {
            if (SharpEmu.HLE.BranchPathCounters.Enabled)
            {
                LastWriteBackRefusal = !IsValidRange(guestAddress, size) ? "range not valid" : "range not backed by guest memory";
            }

            return null;
        }

        CompleteGuestPublications?.Invoke(guestAddress, size, PublicationAccess.Write);
        var bufferIdentifier = FindBuffer(guestAddress, size);
        List<GuestSpan>? inMemory = null;
        foreach (var fill in _registry.GetBuffer(bufferIdentifier).Fills.All)
        {
            var first = Math.Max(fill.Begin, guestAddress);
            var last = Math.Min(fill.End, guestAddress + size);
            if (first < last && fill.Order >= written && !HasGpuDirtyBytes(first, last - first) && !_tracker.HasCpuDirtyPages(first, last - first) &&
                !IsGuestMemoryBehind(first, last - first))
                (inMemory ??= []).Add(new GuestSpan(first, last - first));
        }

        var buffer = ObtainBuffer(guestAddress, size, isWritten: true, bufferIdentifier: bufferIdentifier, imageWritten: written).Buffer;
        foreach (var range in inMemory ?? [])
        {
            using (WriteGpuModified())
                _gpuModifiedRanges.Remove(range.Address, range.Size);
            BumpGpuModifiedVersion(range.Address, range.Size);
            ClearGpuDirtyPagesOfRemovedRange(range.Address, range.Size);
        }

        return buffer;
    }

    private const int UploadRunBudgetPages = 256;
    public static long WidenedUploads;
    public static long WidenedUploadBytes;
    private const int StreamUseSlots = 1024;
    internal const int StreamUsesBeforeClean = 3;
    private readonly (ulong Address, ulong Size, int Uses)[] _streamUses = new (ulong, ulong, int)[StreamUseSlots];
    private StreamCopyShares _streamCopyShares = new();
    public static long StreamCleaned;
    public static long StreamUses;

    // Cache the mapping only. Every upload still reads the current bytes under a fresh lease.
    private object? _streamSnapshot;
    private readonly (ulong Page, ulong Alias)[] _streamPages = new (ulong, ulong)[256];

    private bool TryReadStreamSource(ulong address, Span<byte> destination)
    {
        var offset = address & (CachingPageSize - 1);
        if (offset + (ulong)destination.Length <= CachingPageSize && _backing.TryEnterBackingAliasAccess(out var lease))
        {
            try
            {
                if (TryGetStreamPage(address - offset, out var alias))
                {
                    new ReadOnlySpan<byte>((void*)(alias + offset), destination.Length).CopyTo(destination);
                    return true;
                }
            }
            finally { _backing.ExitBackingAliasAccess(lease); }
        }

        // A multi-view read can wait for a copy reservation, so release the lease first.
        return _backing.TryReadBacking(address, destination);
    }

    private bool TryGetStreamPage(ulong page, out ulong alias)
    {
        alias = 0;
        if (_backing.BackingAliasSnapshot is not { } snapshot) return false;
        if (!ReferenceEquals(_streamSnapshot, snapshot))
        {
            Array.Clear(_streamPages);
            _streamSnapshot = snapshot;
        }

        ref var entry = ref _streamPages[(page >> CachingPageBits) & (uint)(_streamPages.Length - 1)];
        if (entry.Page == page && entry.Alias != 0)
        {
            alias = entry.Alias;
            return true;
        }

        if (!_backing.TryResolveBackingAlias(page, CachingPageSize, out alias) || alias == 0) return false;
        entry = (page, alias);
        return true;
    }

    private bool StreamUseExceeded(ulong guestAddress, ulong size)
    {
        if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref StreamUses);
        ref var slot = ref _streamUses[(int)(((guestAddress >> 4) ^ (guestAddress >> 17) ^ (size * 0x9E3779B1UL)) & (StreamUseSlots - 1))];
        if (slot.Address != guestAddress || slot.Size != size)
        {
            slot = (guestAddress, size, 1);
            return false;
        }

        if (++slot.Uses < StreamUsesBeforeClean)
        {
            return false;
        }

        slot = default;
        return true;
    }

    // notResident: ranges (offsets from guestAddress) of image levels the guest unmapped; they are not read and stage as zero.
    public (GpuBuffer Buffer, ulong Offset) ObtainBufferForImage(ulong guestAddress, ulong size, IReadOnlyList<GuestSpan>? notResident = null)
    {
        CompleteGuestPublications?.Invoke(guestAddress, size, PublicationAccess.Read);
        if (!IsValidRange(guestAddress, size))
        {
            throw SubmissionScheduler.Fatal("The image source range is invalid.");
        }

        var cpuModified = _tracker.HasCpuDirtyPages(guestAddress, size);
        var gpuModified = _tracker.HasGpuDirtyPages(guestAddress, size);
        var hasDirtyBufferSource = _gpuModifiedRanges.PublishedOverlaps(guestAddress, size);
        lock (_reportGate) _tracker.ValidateGpuDirtyOwnership(_gpuModifiedRanges, guestAddress, size, "image source");

        var owner = FindOwner(guestAddress, size);
        if (hasDirtyBufferSource && owner == null)
        {
            if (!IsRegionRegistered(guestAddress, size))
            {
                throw SubmissionScheduler.Fatal("The GPU-dirty image source has no device buffer.");
            }

            if (!RepeatsImageSource(guestAddress, size, Environment.TickCount64))
            {
                return StageImageOverBuffers(guestAddress, size, notResident);
            }

            owner = _registry.GetBuffer(FindBuffer(guestAddress, size));
        }

        // A buffer zero-fills pages that have no backing: its bytes stand for the image only where every held byte is
        // backed. Otherwise the strict read below reports the hole.
        if (owner != null && !cpuModified && (!gpuModified || hasDirtyBufferSource) && HeldRangesBacked(guestAddress, size, notResident))
        {
            TouchBuffer(owner);
            return (owner, owner.Offset(guestAddress));
        }

        var (staging, stageOffset) = StageImageSource(guestAddress, size, notResident);
        hasDirtyBufferSource = _gpuModifiedRanges.PublishedOverlaps(guestAddress, size);
        owner = FindOwner(guestAddress, size);
        if (hasDirtyBufferSource && owner == null)
        {
            throw SubmissionScheduler.Fatal("The GPU-dirty image source lost its device buffer owner.");
        }

        if (owner == null || (_tracker.HasGpuDirtyPages(guestAddress, size) && !hasDirtyBufferSource))
        {
            return (staging, stageOffset);
        }

        TouchBuffer(owner);
        // Tracking reports whole dirty pages, which can extend beyond the image's
        // staging slice. Upload those pages through the normal buffer uploader so
        // every byte marked clean is copied from its actual guest backing.
        // The not-resident ranges have no backing to read; the upload never reads them from the buffer.
        foreach (var (begin, end) in HeldRanges(size, notResident))
        {
            _ = SynchronizeBuffer(owner, guestAddress + begin, end - begin, false, false);
        }

        return (owner, owner.Offset(guestAddress));
    }

    // The source of an image whose range no single buffer covers: guest memory, and over it the bytes of the buffers that
    // hold parts of it, as a buffer merged over the whole image would have them. That buffer would stay, a second copy of
    // the image in device memory, joined with every buffer it touches.
    private (GpuBuffer Buffer, ulong Offset) StageImageOverBuffers(ulong guestAddress, ulong size, IReadOnlyList<GuestSpan>? notResident)
    {
        var parts = new List<(GpuBuffer Buffer, ulong Begin, ulong Size)>();
        foreach (var (heldBegin, heldEnd) in HeldRanges(size, notResident))
        {
            var end = guestAddress + heldEnd;
            for (var index = _registry.FindFirstOverlappingIndex(guestAddress + heldBegin);
                 index < _registry.RegisteredCount && _registry.GetRegisteredAddress(index) < end; index++)
            {
                var buffer = _registry.GetBuffer(_registry.GetRegisteredIdentifier(index));
                var begin = Math.Max(buffer.RangeBegin, guestAddress + heldBegin);
                if (begin < buffer.RangeEnd) parts.Add((buffer, begin, Math.Min(buffer.RangeEnd, end) - begin));
            }
        }

        // Before the staging of the image: these uploads take ring space of their own.
        var covered = 0UL;
        foreach (var (buffer, begin, bytes) in parts)
        {
            TouchBuffer(buffer);
            _ = SynchronizeBuffer(buffer, begin, bytes, false, false);
            covered += bytes;
        }

        var (staging, stageOffset) = StageImageSource(guestAddress, size, notResident, readsGuest: covered != size);
        foreach (var (buffer, begin, bytes) in parts)
        {
            staging.CopyFrom(_scheduler.Current, buffer, buffer.Offset(begin), stageOffset + (begin - guestAddress), bytes);
        }

        return (staging, stageOffset);
    }

    private const int ImageSourceUsesBeforeBuffer = 3;
    private readonly Dictionary<(ulong Address, ulong Size), (long Since, int Uses)> _imageSources = [];

    // Whether the title keeps making the range an image over buffer bytes, as a transient heap does every frame. Staging
    // would read its guest memory every time, so such a range gets its buffer.
    internal bool RepeatsImageSource(ulong guestAddress, ulong size, long now)
    {
        if (!_imageSources.TryGetValue((guestAddress, size), out var source) || now - source.Since > 1000)
        {
            if (_imageSources.Count >= 1024) _imageSources.Clear();
            source = (now, 0);
        }

        source.Uses++;
        _imageSources[(guestAddress, size)] = source;
        return source.Uses >= ImageSourceUsesBeforeBuffer;
    }

    private (GpuBuffer Buffer, ulong Offset) StageImageSource(ulong guestAddress, ulong size, IReadOnlyList<GuestSpan>? notResident,
        bool readsGuest = true)
    {
        var staging = _stageCapacity.Request(size);
        if (!staging.TryMap(size, out var stageOffset, 16))
        {
            throw SubmissionScheduler.Fatal(
                $"Cannot reserve image staging space: address=0x{guestAddress:X16} size=0x{size:X16} capacity=0x{staging.Size:X16} tick={_scheduler.CurrentTick}.");
        }
        if (readsGuest && !ReadImageSource(guestAddress, staging.Mapped.Slice((int)stageOffset, (int)size), notResident, staging.IsCoherent))
        {
            throw SubmissionScheduler.Fatal(
                $"Could not read the mapped guest image backing: address=0x{guestAddress:X16} size=0x{size:X16} range_backed={_backing.IsBackedRange(guestAddress, size)} first_byte_backed={_backing.IsBackedRange(guestAddress, 1)} last_byte_backed={_backing.IsBackedRange(guestAddress + size - 1, 1)} tick={_scheduler.CurrentTick}.");
        }

        staging.Commit();
        return (staging, stageOffset);
    }

    private bool HeldRangesBacked(ulong guestAddress, ulong size, IReadOnlyList<GuestSpan>? notResident)
    {
        if (notResident == null)
        {
            return _backing.IsBackedRange(guestAddress, size);
        }

        foreach (var (begin, end) in HeldRanges(size, notResident))
        {
            if (!_backing.IsBackedRange(guestAddress + begin, end - begin))
            {
                return false;
            }
        }

        return true;
    }

    // The ranges (offsets in [0, size)) outside the not-resident ones.
    private static List<(ulong Begin, ulong End)> HeldRanges(ulong size, IReadOnlyList<GuestSpan>? notResident)
    {
        var held = new List<(ulong Begin, ulong End)>();
        ulong offset = 0;
        foreach (var range in notResident?.OrderBy(static range => range.Address) ?? Enumerable.Empty<GuestSpan>())
        {
            var begin = Math.Min(Math.Max(range.Address, offset), size);
            if (begin > offset)
            {
                held.Add((offset, begin));
            }

            offset = Math.Max(offset, Math.Min(range.Address + range.Size, size));
        }

        if (offset < size)
        {
            held.Add((offset, size));
        }

        return held;
    }

    // Reads the image bytes except the not-resident ranges, which are cleared.
    private bool ReadImageSource(ulong guestAddress, Span<byte> destination, IReadOnlyList<GuestSpan>? notResident, bool coherent)
    {
        if (notResident is not { Count: > 0 })
        {
            return ReadImageBytes(guestAddress, destination, coherent && ObservationGated);
        }

        var read = 0;
        foreach (var (begin, end) in HeldRanges((ulong)destination.Length, notResident))
        {
            destination[read..(int)begin].Clear();
            if (!ReadImageBytes(guestAddress + begin, destination[(int)begin..(int)end]))
            {
                return false;
            }

            read = (int)end;
        }

        destination[read..].Clear();
        return true;
    }

    // Sparse reads fill gaps under one lock. Only a whole, backed image can outlive this call.
    private bool ReadImageBytes(ulong guestAddress, Span<byte> destination, bool defer = false) =>
        (ulong)destination.Length >= (defer ? HandedSweepCopyBytes : ParallelImageCopyBytes) &&
            _backing.IsBackedRange(guestAddress, (ulong)destination.Length) && ShareImageCopy(guestAddress, destination, defer) ||
        ResidentImageBacking.TryRead(_backing, guestAddress, destination);

    private bool ShareImageCopy(ulong guestAddress, Span<byte> destination, bool defer)
    {
        var size = (ulong)destination.Length;
        var pieces = (int)((size + SweepPieceBytes - 1) / SweepPieceBytes);
        if (_sweepPieces.Length < pieces)
            _sweepPieces = new ParallelGuestCopy.Piece[Math.Max(pieces, _sweepPieces.Length * 2)];
        fixed (byte* staged = destination)
        {
            var count = 0;
            for (ulong done = 0; done < size; done += SweepPieceBytes)
                _sweepPieces[count++] = new ParallelGuestCopy.Piece(guestAddress + done, (nint)(staged + done),
                    (int)Math.Min(SweepPieceBytes, size - done));

            var read = _readBacking ??= _backing.TryReadBacking;
            if (defer && _sweepCopy.TryStart(_sweepPieces, count, read, _retryImage ??= RetryImagePiece)) return true;
            return destination.Length >= ParallelImageCopyBytes && _sweepCopy.Run(_sweepPieces, count, parallel: true, read);
        }
    }

    internal const int ParallelImageCopyBytes = 1024 * 1024;
    private ParallelGuestCopy.Reader? _readBacking, _retryImage;
    private bool RetryImagePiece(ulong address, Span<byte> bytes) => ResidentImageBacking.TryRead(_backing, address, bytes);

    // A GPU-side write into guest memory waits out overlapping reserved managed CPU writes (GuestWriteReservations); entered
    // before the tracker, image and backing locks and held through the write's publication.
    private GuestWriteReservations.GpuClaim ReserveGpuWrite(ulong address, ulong size)
    {
        FinishSweepCopy(ParallelGuestCopy.Cause.Gpu);
        return IsValidRange(address, size) ? _managedWrites.BeginGpuClaim(address, size) : default;
    }

    public void WriteHostMemory(ulong guestAddress, ReadOnlySpan<byte> data)
    {
        CompleteGuestPublications?.Invoke(guestAddress, (ulong)data.Length, PublicationAccess.Overwrite);
        if (guestAddress == 0 || data.IsEmpty || (ulong)data.Length > ulong.MaxValue - guestAddress)
        {
            throw SubmissionScheduler.Fatal("The host DMA write range is invalid.");
        }

        using var managedWriteClaim = ReserveGpuWrite(guestAddress, (ulong)data.Length);
        WithdrawLandings(guestAddress, (ulong)data.Length);
        if (!_backing.TryWriteBacking(guestAddress, data))
        {
            throw SubmissionScheduler.Fatal($"Could not write the required direct backing: addr=0x{guestAddress:X16} size=0x{data.Length:X16}");
        }

        NoteHostWrite(guestAddress, (ulong)data.Length);
        WriteRegisteredBuffers(guestAddress, data);
    }

    private void NoteHostWrite(ulong guestAddress, ulong size)
    {
        NoteWrittenBehindStores(guestAddress, size);
        HostWrites.Note(guestAddress, size);
    }

    private void WriteRegisteredBuffers(ulong guestAddress, ReadOnlySpan<byte> data)
    {
        // Registered buffers are ordered and disjoint: walk only the ones the write overlaps.
        var end = guestAddress + (ulong)data.Length;
        for (var index = _registry.FindFirstOverlappingIndex(guestAddress);
             index < _registry.RegisteredCount && _registry.GetRegisteredAddress(index) < end;
             index++)
        {
            var address = _registry.GetRegisteredAddress(index);
            var bufferIdentifier = _registry.GetRegisteredIdentifier(index);
            var buffer = _registry.GetBuffer(bufferIdentifier);
            var begin = Math.Max(guestAddress, address);
            var rangeEnd = Math.Min(end, buffer.RangeEnd);
            if (begin >= rangeEnd)
            {
                continue;
            }

            var bytes = data.Slice((int)(begin - guestAddress), (int)(rangeEnd - begin));
            WriteDataBuffer(buffer, begin, bytes);
            _storeDiff.NoteDownloaded(begin, bytes);
            TouchBuffer(bufferIdentifier);
        }
    }

    public void FillBuffer(ulong guestAddress, ulong size, uint value, bool isGds) =>
        FillBuffer(guestAddress, size, value, isGds, publishFill: false);

    // A fill of a DCC clear code over registered DCC metadata writes keys a later lookup turns into a clear; the image
    // cache learns of the write once the keys are in guest memory (GuestImageCache.NoteMetadataBytesWritten).
    private void FillBuffer(ulong guestAddress, ulong size, uint value, bool isGds, bool publishFill)
    {
        var dccKeys = !isGds && !publishFill && guestAddress != 0 && size != 0 && GuestImageCache.IsDccClearFill(value) &&
                      RequireImageCache().OverlapsDccMetadata(guestAddress, size);
        FillBufferCore(guestAddress, size, value, isGds, publishFill);
        if (dccKeys)
        {
            RequireImageCache().NoteMetadataBytesWritten(guestAddress, size);
        }
    }

    private void FillBufferCore(ulong guestAddress, ulong size, uint value, bool isGds, bool publishFill)
    {
        if (!isGds) CompleteGuestPublications?.Invoke(guestAddress, size, PublicationAccess.Overwrite);
        if ((guestAddress & 3) != 0 || size == 0 || (size & 3) != 0 || size > ulong.MaxValue - guestAddress)
        {
            throw SubmissionScheduler.Fatal("The fill range must be aligned to four bytes.");
        }

        if (isGds)
        {
            if (guestAddress > _gds.Size || size > _gds.Size - guestAddress)
            {
                throw SubmissionScheduler.Fatal("The GDS fill range is outside the buffer.");
            }

            _gds.Fill(guestAddress, size, value);
            return;
        }

        if (guestAddress == 0)
        {
            throw SubmissionScheduler.Fatal("The fill memory address is invalid.");
        }

        var images = RequireImageCache();
        // HTile words the host has not written yet are older than the fill. Before the claim: they take one over the whole slice.
        images.PublishStaleHtiles(guestAddress, size, rewrites: true);
        using var managedWriteClaim = ReserveGpuWrite(guestAddress, size);
        if (ImageClearTrace.Enabled) images.TraceGuestWrite("command-fill", guestAddress, size, value);
        images.TraceMetadataFill(guestAddress, size, value);
        _ = images.ClearMetadata(guestAddress, value, size);
        var region = images.QueryRegion(guestAddress, size);
        if (!HasGpuDirtyBytes(guestAddress, size) && !region.GpuImageBytes)
        {
            if (region.ImageBytes)
            {
                images.InvalidateMemory(guestAddress, size);
            }

            // Labels and small clears dominate; fill a stack chunk once and repeat it.
            Span<uint> values = stackalloc uint[(int)Math.Min(size / sizeof(uint), 1024UL)];
            values.Fill(value);
            var bytes = MemoryMarshal.AsBytes(values);
            for (ulong offset = 0; offset < size;)
            {
                var chunk = (int)Math.Min(size - offset, (ulong)bytes.Length);
                WriteHostMemory(guestAddress + offset, bytes[..chunk]);
                offset += (ulong)chunk;
            }

            return;
        }

            images.InvalidateMemoryFromGpuFill(guestAddress, size);
        var bufferIdentifier = FindBuffer(guestAddress, size);
        if (Diagnostics.DccWriterTrace.Enabled)
        {
            Diagnostics.DccWriterTrace.CurrentKind = "fill";
        }

        var (destination, destinationOffset) = ObtainBuffer(guestAddress, size, true, true, bufferIdentifier);
        destination.Fill(destinationOffset, size, value);
        destination.Fills.Add(guestAddress, size, value, _scheduler.CurrentTick, CachedImage.CurrentGpuWriteSequence);
        images.CompleteFilledRows();
        // An image that takes the fill as its clear holds the bytes; a published fill still writes guest memory, which a
        // later metadata inspection reads.
        if (size >= 0x10000)
        {
            var taken = images.TryClearImageFromBuffer(guestAddress, size, value);
            // The other images inside the range (several shapes of one transient range) copy the buffer: they take the value too.
            images.ClearImagesUnderFill(guestAddress, size, [value]);
            if (taken && !publishFill)
            {
                return;
            }
        }

        if ((publishFill || images.OverlapsDccMetadata(guestAddress, size)) && TryWriteFillToBacking(guestAddress, size, value))
        {
            using (WriteGpuModified())
            {
                _gpuModifiedRanges.Remove(guestAddress, size);
            }

            BumpGpuModifiedVersion(guestAddress, size);
            ClearGpuDirtyPagesOfRemovedRange(guestAddress, size);
        }
    }

    // After a range left the GPU-modified set: the pages inside it are clean in one tracker walk,
    // and only a page the range shares at either end can still hold another GPU-modified range.
    private void ClearGpuDirtyPagesOfRemovedRange(ulong guestAddress, ulong size)
    {
        if (UnmodifiedPages(guestAddress, size) is { Size: not 0 } pages)
        {
            _tracker.ClearGpuDirtyPages(pages.Address, pages.Size);
        }
    }

    // The pages of a removed range without the first and last one if other bytes there are still GPU-modified.
    private GuestSpan UnmodifiedPages(ulong guestAddress, ulong size)
    {
        const ulong pageBytes = TrackerLayout.PageBytes;
        var end = guestAddress + size;
        var firstPage = guestAddress & ~(pageBytes - 1);
        var lastPage = (end - 1) & ~(pageBytes - 1);
        var begin = guestAddress != firstPage && _gpuModifiedRanges.PublishedOverlaps(firstPage, pageBytes) ? firstPage + pageBytes : firstPage;
        var finish = end != lastPage + pageBytes && _gpuModifiedRanges.PublishedOverlaps(lastPage, pageBytes) ? lastPage : lastPage + pageBytes;
        return begin < finish ? new GuestSpan(begin, finish - begin) : default;
    }

    // Surface state the GPU writes as it renders (the HTile words of a depth target): a GPU write of the range, not a guest
    // fill. Unlike FillBuffer it is no metadata clear, and the images over the range lose their bytes there as under a
    // shader store (InvalidateMemoryFromGpu) instead of as under a CPU store, which would also drop the registration of the
    // metadata it writes. Earlier GPU writes over the range publish first, so none lands over it later.
    public (GpuBuffer Buffer, ulong Offset) ObtainBufferForGpuSurfaceState(ulong guestAddress, ulong size)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("surface state write");
        }

        if (guestAddress == 0 || ((guestAddress | size) & 3) != 0 || size == 0 || size > ulong.MaxValue - guestAddress)
        {
            throw SubmissionScheduler.Fatal($"The surface state range is invalid: address=0x{guestAddress:X16} size=0x{size:X}.");
        }

        CompleteGuestPublications?.Invoke(guestAddress, size, PublicationAccess.Write);
        using var managedWriteClaim = ReserveGpuWrite(guestAddress, size);
        RequireImageCache().InvalidateMemoryFromGpu(guestAddress, size);
        return ObtainBuffer(guestAddress, size, true, true, FindBuffer(guestAddress, size));
    }

    public void FillDccMetadata(ulong guestAddress, ulong size, uint value)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("dcc metadata fill");
        }

        FillDccMetadataCore(guestAddress, size, value);
        // After the keys are in guest memory: a worker that reads the newer metadata generation also reads the keys.
        if (guestAddress != 0 && size != 0 && GuestImageCache.IsDccClearFill(value))
        {
            RequireImageCache().NoteMetadataBytesWritten(guestAddress, size);
        }
    }

    private void FillDccMetadataCore(ulong guestAddress, ulong size, uint value)
    {
        if (guestAddress == 0 || (guestAddress & 3) != 0 || size == 0 || (size & 3) != 0 || size > ulong.MaxValue - guestAddress)
        {
            FillBuffer(guestAddress, size, value, false, publishFill: true);
            return;
        }

        // The fill is a write: earlier GPU writes over the range publish before it, as for any fill, or one landing
        // later would put older keys back over the ones written here.
        CompleteGuestPublications?.Invoke(guestAddress, size, PublicationAccess.Write);
        // So do the HTile words the host has not written yet: the next kernel that binds the range would put them over the fill.
        RequireImageCache().PublishStaleHtiles(guestAddress, size, rewrites: true);
        if (HasGpuDirtyBytes(guestAddress, size))
        {
            FillBuffer(guestAddress, size, value, false, publishFill: true);
            return;
        }

        using var managedWriteClaim = ReserveGpuWrite(guestAddress, size);
        // Images over the range read it again; only GPU-owned image bytes need the general fill.
        // The buffer copy is filled on the GPU rather than uploaded from the written bytes.
        var images = RequireImageCache();
        var region = images.QueryRegion(guestAddress, size);
        if (region.GpuImageBytes)
        {
            FillBuffer(guestAddress, size, value, false, publishFill: true);
            return;
        }

        if (region.ImageBytes)
        {
            images.InvalidateMemory(guestAddress, size);
        }

        var (destination, destinationOffset) = ObtainBuffer(guestAddress, size, false, false, FindBuffer(guestAddress, size));
        destination.Fill(destinationOffset, size, value);
        if (!TryWriteFillToBacking(guestAddress, size, value))
        {
            FillBuffer(guestAddress, size, value, false, publishFill: true);
        }
        else if (images.OverlapsRegisteredHtile(guestAddress, size))
        {
            // A pending DCC candidate can be a layer of a depth array. The fallback above
            // already reports the write through FillBufferCore.
            _ = images.ClearMetadata(guestAddress, value, size);
        }
    }

    // The alias is leased by the caller. Stream whole cache lines of large metadata fills and
    // order them before updating shadows, publishing the keys or releasing the lease.
    internal static void FillBacking(uint* target, int count, uint value)
    {
        const int lineWords = 64 / sizeof(uint);
        if (count >= 1024 && ((nuint)target & 3) == 0 && Sse.IsSupported && Vector256.IsHardwareAccelerated)
        {
            for (; ((nuint)target & 63) != 0; count--) *target++ = value;
            var pattern = Vector256.Create(value);
            for (; count >= lineWords; count -= lineWords, target += lineWords)
            {
                pattern.StoreAlignedNonTemporal(target);
                pattern.StoreAlignedNonTemporal(target + Vector256<uint>.Count);
            }

            Sse.StoreFence();
        }

        new Span<uint>(target, count).Fill(value);
    }

    private bool TryWriteFillToBacking(ulong guestAddress, ulong size, uint value)
    {
        BeforeImageBackingWrite();
        WithdrawLandings(guestAddress, size);
        NoteWrittenBehindStores(guestAddress, size);
        if (size <= int.MaxValue && _backing.TryEnterBackingAliasAccess(out var lease))
        {
            try
            {
                // A fill can straddle adjacent mappings that have separate backing views.
                var length = size;
                while (true)
                {
                    if (!_backing.TryResolveBackingAlias(guestAddress, length, out var target))
                    {
                        if (length <= CachingPageSize || !_backing.TryResolveBackingAlias(guestAddress, CachingPageSize, out target)) break;
                        length = CachingPageSize;
                    }
                    FillBacking((uint*)target, (int)length / sizeof(uint), value);
                    _storeDiff.NoteDownloaded(guestAddress, new ReadOnlySpan<byte>((void*)target, (int)length));
                    HostWrites.Note(guestAddress, length);
                    if (length == size) return true;
                    guestAddress += length;
                    size -= length;
                    length = Math.Min(length, size);
                }
            }
            finally { _backing.ExitBackingAliasAccess(lease); }
        }

        var written = TryMirrorBounced(guestAddress, source: null, size, value);
        HostWrites.Note(guestAddress, size);
        return written;
    }

    public const ulong MaxHostCopyWords = 4 * 1024 * 1024;

    private bool _expectsWriter, _mustSweep;

    // In front of the sweep of a program that stores through addresses. The sweep takes the pages the guest has not stored to yet, too. A program that
    // stores for the first time can reach pages that no report has named: of those, only a clean one can become the GPU's.
    internal void ExpectDeviceAddressWriter(bool storesFirst = false)
    {
        _expectsWriter = true;
        _mustSweep |= _tracker.StopOpeningAhead() || storesFirst;
    }

    // forBindings: the stores are those of a binding that the host could not size (ShaderProgramInfo.UncountedBuffers).
    internal void NoteDeviceAddressWriter(bool forBindings = false)
    {
        _expectsWriter = false;
        _tracker.HasUnreportedStores = true;
        lock (_reportGate) _faults.NoteDeviceAddressWriter(forBindings);
    }

    internal bool AwaitsBoundStores => _faults.AwaitsBoundStores;

    internal void NoteStoresReported() => _tracker.HasUnreportedStores = _expectsWriter || _faults.HasUnpublishedWrites;

    internal bool HasUnreportedStores => _faults.HasUnpublishedWrites;

    private bool MayHaveUnpublishedDeviceWrite(ulong address, ulong size, BufferSnapshot? snapshot = null, bool recordedWriter = false) =>
        (recordedWriter || _faults.HasUnpublishedWrites) &&
        (snapshot is null ? _registry.HasOverlap(address, size) : snapshot.Overlaps(address, size) || OverlapsAhead(address, size));

    private bool CanCopyWordRangesOnHost(ulong destination, ulong size, ulong source, ulong sourceSize,
        BufferSnapshot? snapshot, bool recordedWriter, out ImageRegionInfo destinationRegion)
    {
        destinationRegion = default;
        var images = RequireImageCache();
        if (MayHaveUnpublishedDeviceWrite(source, sourceSize, snapshot, recordedWriter) || _storeDiff.AnyUnmerged(source, sourceSize) ||
            MayHaveUnpublishedDeviceWrite(destination, size, snapshot, recordedWriter) ||
            HasGpuDirtyBytes(source, sourceSize) || HasGpuDirtyBytes(destination, size) ||
            images.MayOverlapMetadata(destination, size) || images.QueryRegion(source, sourceSize).GpuImageBytes)
            return false;

        destinationRegion = images.QueryRegion(destination, size);
        return !destinationRegion.GpuImageBytes;
    }

    public bool TryCopyWordsOnHost(ulong destination, ulong source, ulong sourceWords, ulong words)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("host copy");
        }

        if (destination == 0 || source == 0 || sourceWords == 0 || words == 0 || ((destination | source) & 3) != 0 ||
            words > MaxHostCopyWords || sourceWords > MaxHostCopyWords)
        {
            return false;
        }

        var size = words * sizeof(uint);
        var sourceSize = Math.Min(sourceWords, words) * sizeof(uint);
        if (size > ulong.MaxValue - destination || sourceSize > ulong.MaxValue - source ||
            (source < destination + size && destination < source + sourceSize))
        {
            return false;
        }

        CompleteGuestPublications?.Invoke(source, sourceSize, PublicationAccess.HostRead);
        using var managedWriteClaim = ReserveGpuWrite(destination, size);
        if (!CanCopyWordRangesOnHost(destination, size, source, sourceSize, null, false, out var destinationRegion))
        {
            return false;
        }

        var pattern = System.Buffers.ArrayPool<byte>.Shared.Rent((int)sourceSize);
        var chunk = System.Buffers.ArrayPool<byte>.Shared.Rent((int)Math.Min(size, 64UL * 1024));
        try
        {
            if (!_backing.TryReadBacking(source, pattern.AsSpan(0, (int)sourceSize)))
            {
                return false;
            }

            if (destinationRegion.ImageBytes)
            {
                RequireImageCache().InvalidateMemory(destination, size);
            }

            var chunkLength = (ulong)(chunk.Length - chunk.Length % sizeof(uint));
            for (ulong offset = 0; offset < size;)
            {
                var length = (int)Math.Min(size - offset, chunkLength);
                for (var filled = 0; filled < length;)
                {
                    var patternOffset = (int)((offset + (ulong)filled) % sourceSize);
                    var copied = Math.Min(length - filled, (int)sourceSize - patternOffset);
                    pattern.AsSpan(patternOffset, copied).CopyTo(chunk.AsSpan(filled, copied));
                    filled += copied;
                }

                WriteHostMemory(destination + offset, chunk.AsSpan(0, length));
                offset += (ulong)length;
            }

            return true;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(pattern);
            System.Buffers.ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static readonly bool MirrorDeviceCopies = Environment.GetEnvironmentVariable("SHARPEMU_MIRROR_DEVICE_COPIES") != "0";
    private const int MirrorChunkBytes = 256 * 1024;
    private static long _mirroredCopies;
    private static long _mirroredBytes;
    private static long _mirrorTicks;

    internal static string TakeMirrorReport() => FormattableString.Invariant(
        $"mirrored_copies={Interlocked.Exchange(ref _mirroredCopies, 0)}/{Interlocked.Exchange(ref _mirroredBytes, 0)}B/{Interlocked.Exchange(ref _mirrorTicks, 0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1}ms");

    internal bool MirrorsDeviceCopy(ulong destination, ulong source, ulong size, BufferSnapshot? snapshot = null, bool recordedWriter = false)
    {
        if (!MirrorDeviceCopies || SharpEmu.HLE.Diagnostics.LiveComparison.IsActive(SharpEmu.HLE.Diagnostics.LiveComparison.NoCopyMirror) || !IsValidRange(destination, size) || !IsValidRange(source, size))
        {
            return false;
        }

        var images = RequireImageCache();
        return !MayHaveUnpublishedDeviceWrite(source, size, snapshot, recordedWriter) && !HasGpuDirtyBytes(source, size) &&
            !MayHoldShaderStores(source, size) && !images.QueryRegion(source, size).GpuImageBytes &&
            !images.MayOverlapMetadata(destination, size) && !images.QueryRegion(destination, size).ImageBytes;
    }

    internal void MirrorDeviceCopy(ulong destination, ulong source, ulong size)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("device copy mirror");
        }

        if (FindOwner(destination, size) is null || !_gpuModifiedRanges.PublishedContains(destination, size))
        {
            return;
        }

        var started = RenderPhaseProfile.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        using var managedWriteClaim = ReserveGpuWrite(destination, size);
        WithdrawLandings(destination, size);
        if (!TryMirrorAliases(destination, source, size) && !TryMirrorBounced(destination, source, size))
        {
            return;
        }

        using (WriteGpuModified())
        {
            _gpuModifiedRanges.Remove(destination, size);
        }

        NoteWrittenBehindStores(destination, size);
        BumpGpuModifiedVersion(destination, size);
        ClearGpuDirtyPagesOfRemovedRange(destination, size);
        Interlocked.Increment(ref _mirroredCopies);
        Interlocked.Add(ref _mirroredBytes, (long)size);
        if (started != 0) Interlocked.Add(ref _mirrorTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started);
    }

    private unsafe bool TryMirrorAliases(ulong destination, ulong source, ulong size)
    {
        if (size > int.MaxValue || (destination < source + size && source < destination + size) || !_backing.TryEnterBackingAliasAccess(out var lease)) return false;
        try
        {
            if (!_backing.TryResolveBackingAlias(source, size, out var from) || !_backing.TryResolveBackingAlias(destination, size, out var to) ||
                (to < from + size && from < to + size))
            {
                return false;
            }

            System.Buffer.MemoryCopy((void*)from, (void*)to, size, size);
            _storeDiff.NoteDownloaded(destination, new ReadOnlySpan<byte>((void*)to, (int)size));
            return true;
        }
        finally
        {
            _backing.ExitBackingAliasAccess(lease);
        }
    }

    private bool TryMirrorBounced(ulong destination, ulong? source, ulong size, uint fill = 0)
    {
        var capacity = source.HasValue ? MirrorChunkBytes : (int)Math.Min(size, CachingPageSize);
        var chunk = System.Buffers.ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            if (!source.HasValue) MemoryMarshal.Cast<byte, uint>(chunk.AsSpan(0, capacity)).Fill(fill);
            for (ulong offset = 0; offset < size;)
            {
                var bytes = chunk.AsSpan(0, (int)Math.Min(size - offset, (ulong)capacity));
                if ((source is { } from && !_backing.TryReadBacking(from + offset, bytes)) || !TryWriteBacking(destination + offset, bytes))
                {
                    return false;
                }

                offset += (ulong)bytes.Length;
            }

            return true;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    // What the GPU's copies for the command stream brought to their targets: the bytes that guest memory had at the source. The threads that read the stream and resolve
    // its draws need them before the GPU has made the copy, and take them here until something else writes there. Everybody else gets the target from the GPU. A scan
    // that names the first store of a block drops them all, since a source may lie in it.
    private CopiedBytes? _copiedBytes;

    // storesOnTheWay as for PrefersStreamCopy.
    internal bool TryReadCopiedBytes(ulong address, Span<byte> destination, bool storesOnTheWay) =>
        _copiedBytes?.TryRead(address, destination) == true && _gpuModifiedRanges.PublishedContains(address, (ulong)destination.Length) &&
        !MayHoldUnseenStores(address, (ulong)destination.Length, storesOnTheWay);

    public void CopyBuffer(ulong dstVaddr, ulong srcVaddr, ulong size, bool dstGds, bool srcGds, bool onGpu = false)
    {
        if (!dstGds) CompleteGuestPublications?.Invoke(dstVaddr, size, PublicationAccess.Overwrite);
        if (!srcGds) CompleteGuestPublications?.Invoke(srcVaddr, size, PublicationAccess.HostRead);
        var dstMemory = !dstGds;
        var srcMemory = !srcGds;
        if ((dstMemory && dstVaddr == 0) || (srcMemory && srcVaddr == 0) || size == 0 ||
            ((dstGds || srcGds) && ((dstVaddr | srcVaddr | size) & 3) != 0) ||
            size > ulong.MaxValue - dstVaddr || size > ulong.MaxValue - srcVaddr || (dstGds && srcGds) ||
            (dstGds && (dstVaddr > _gds.Size || size > _gds.Size - dstVaddr)) ||
            (srcGds && (srcVaddr > _gds.Size || size > _gds.Size - srcVaddr)))
        {
            throw SubmissionScheduler.Fatal(
                $"The buffer copy range is invalid: src=0x{srcVaddr:X16} dst=0x{dstVaddr:X16} size=0x{size:X16} src_gds={(srcGds ? 1 : 0)} dst_gds={(dstGds ? 1 : 0)}");
        }

        // HTile words the host has not written yet (GuestImageCache.PublishStaleHtiles) are what a copy out of them reads, and
        // older than a copy over them.
        if (srcMemory) RequireImageCache().PublishStaleHtiles(srcVaddr, size);
        if (dstMemory) RequireImageCache().PublishStaleHtiles(dstVaddr, size, rewrites: true);
        using var managedWriteClaim = dstMemory ? ReserveGpuWrite(dstVaddr, size) : default;
        var images = RequireImageCache();
        if (ImageClearTrace.Enabled && dstMemory) images.TraceGuestWrite("command-copy", dstVaddr, size, srcGds ? 0 : srcVaddr);
        var srcRegion = srcMemory ? images.QueryRegion(srcVaddr, size) : default;
        var dstRegion = dstMemory ? images.QueryRegion(dstVaddr, size) : default;
        // Only the buffer has what a program stored to the source through an address, until a scan tells of it, and on a page that the CPU owns until it is merged.
        if (!onGpu && srcMemory && dstMemory && !HasGpuDirtyBytes(srcVaddr, size) && !HasGpuDirtyBytes(dstVaddr, size) &&
            !MayHaveUnpublishedDeviceWrite(srcVaddr, size) && !_storeDiff.AnyUnmerged(srcVaddr, size) && !srcRegion.GpuImageBytes && !dstRegion.GpuImageBytes)
        {
            if (dstRegion.ImageBytes)
            {
                images.InvalidateMemory(dstVaddr, size);
            }

            if (TryShareHostCopy(dstVaddr, srcVaddr, size))
            {
                PublishSharedCopy(dstVaddr, size);
                return;
            }

            var bytes = System.Buffers.ArrayPool<byte>.Shared.Rent((int)Math.Min(size, 64UL * 1024));
            try
            {
                var backward = dstVaddr > srcVaddr && dstVaddr - srcVaddr < size;
                for (ulong copied = 0; copied < size;)
                {
                    var chunk = (int)Math.Min(size - copied, (ulong)bytes.Length);
                    var offset = backward ? size - copied - (ulong)chunk : copied;
                    if (!_backing.TryReadBacking(srcVaddr + offset, bytes.AsSpan(0, chunk)))
                    {
                        throw SubmissionScheduler.Fatal("The host DMA source has no direct backing.");
                    }

                    WriteHostMemory(dstVaddr + offset, bytes.AsSpan(0, chunk));
                    copied += (ulong)chunk;
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(bytes);
            }

            return;
        }

        if (srcMemory && dstMemory && images is GuestImageCache traced) traced.TraceDmaSource(srcVaddr, dstVaddr, size, srcRegion.GpuImageBytes);
        if (srcMemory && srcRegion.GpuImageBytes)
        {
            images.PublishImagesUnderRead(srcVaddr, size);
        }

        var command = _scheduler.Current;
        if (dstMemory)
        {
            images.InvalidateMemoryFromGpu(dstVaddr, size);
        }

        var srcId = srcMemory ? FindBuffer(srcVaddr, size) : default;
        var dstId = dstMemory ? FindBuffer(dstVaddr, size) : default;
        var (src, srcOffset) = srcMemory ? ObtainBuffer(srcVaddr, size, false, true, srcId) : (_gds, srcVaddr);
        if (Diagnostics.DccWriterTrace.Enabled)
        {
            Diagnostics.DccWriterTrace.CurrentKind = $"copy_from_0x{srcVaddr:X}";
        }

        var (dst, dstOffset) = dstMemory ? ObtainBuffer(dstVaddr, size, true, true, dstId) : (_gds, dstVaddr);
        if (ReferenceEquals(src, dst) && srcOffset < dstOffset + size && dstOffset < srcOffset + size)
        {
            if (srcOffset == dstOffset)
            {
                src.BarrierRange(command, srcVaddr, size);
                return;
            }

            // Vulkan forbids overlapping copies. Stage each chunk on the device, moving
            // from the far end when a forward write would overwrite unread source bytes.
            var scratch = _deviceCapacity.Buffer;
            for (ulong copied = 0; copied < size;)
            {
                var chunk = Math.Min(size - copied, scratch.Size);
                var offset = dstOffset > srcOffset ? size - copied - chunk : copied;
                scratch.CopyFrom(command, src, srcOffset + offset, 0, chunk);
                dst.CopyFrom(command, scratch, 0, dstOffset + offset, chunk);
                copied += chunk;
            }
            return;
        }

        dst.CopyFrom(command, src, srcOffset, dstOffset, size);
        // Guest memory has the same bytes at the source.
        if (!onGpu && srcMemory && dstMemory && size <= CopiedBytes.MaxSize && !srcRegion.GpuImageBytes && !dstRegion.ImageBytes &&
            !HasGpuDirtyBytes(srcVaddr, size) && !MayHoldUnseenStores(srcVaddr, size))
        {
            var copies = _copiedBytes ??= new CopiedBytes();
            if (_backing.TryReadBacking(srcVaddr, copies.Reserve((int)size))) copies.Add(dstVaddr, (int)size);
        }
    }

    internal bool TryReadBehindGpuWork(ulong address, Span<byte> destination)
    {
        if (AsyncReadback is not { } readback) return false;

        var (buffer, offset) = ObtainBuffer(address, (ulong)destination.Length, isWritten: false);
        var bytes = new byte[destination.Length];
        readback.Read([new ReadbackPiece(buffer, offset, (ulong)bytes.Length)], _scheduler.Flush(), (_, read) => read.CopyTo(bytes));
        bytes.CopyTo(destination);
        return true;
    }

    // Buffers are ordered and disjoint: the last one starting before the query end is the only candidate.
    public bool IsRegionRegistered(ulong guestAddress, ulong size)
    {
        if (!IsValidRange(guestAddress, size))
        {
            throw SubmissionScheduler.Fatal("The registered-region query is invalid.");
        }

        return _registry.HasOverlap(guestAddress, size);
    }

    bool IGuestBufferStore.IsRangeUncached(ulong address, ulong size) =>
        !IsRegionRegistered(address, size);

    // Readbacks and predicted words under way land only over bytes that the GPU copy still owns.
    bool IGuestBufferStore.AwaitsGuestWrites(ulong address, ulong size) =>
        HasGpuDirtyPages(address, size) || HasGuestPublication?.Invoke(address, size) == true;

    bool IGuestBufferStore.MayTakeShaderStores(ulong address, ulong size) =>
        !_faults.HasPublishedWrites(_scheduler.CurrentTick) || MayHoldShaderStores(address, size);

    public bool HasGpuDirtyPages(ulong guestAddress, ulong size) => _tracker.HasGpuDirtyPages(guestAddress, size);

    public bool HasGpuDirtyBytes(ulong guestAddress, ulong size)
    {
        if (size == 0 || guestAddress + size < guestAddress)
        {
            Environment.FailFast($"The address range is invalid: 0x{guestAddress:X16}, 0x{size:X16}.");
        }

        return _gpuModifiedRanges.PublishedOverlaps(guestAddress, size);
    }

    // Whether a page of the range may hold a reported shader store that guest memory lacks: such a page is not GPU-dirty
    // while the CPU owns it, and only the resident buffer has the bytes of both.
    internal bool MayHoldShaderStores(ulong guestAddress, ulong size) => _storeDiff.AnyTracked(guestAddress, size);

    // Whether only the buffer may have what a program stored there through an address: where programs store, until a scan has told of all their stores, and on the
    // pages that one named, until they are merged.
    internal bool MayHoldUnseenStores(ulong guestAddress, ulong size, bool storesOnTheWay = false) =>
        ((storesOnTheWay || HasUnreportedStores) && _storeDiff.ExpectsStores(guestAddress, size)) || _storeDiff.AnyUnmerged(guestAddress, size);

    public bool EverGpuWritten(ulong guestAddress, ulong size) => _tracker.MayHaveGpuWrittenPages(guestAddress, size);
    internal GuestPageTracker HistoryTracker => _tracker;

    public long GpuModifiedVersion => GpuRangeChanges.Ordinal;

    public HostWriteStamps HostWrites { get; } = new();

    private static long _gpuVersionBumps;

    // The changes of the GPU-modified ranges, by where they happened.
    internal HostWriteStamps GpuRangeChanges { get; } = new();

    // The range changed hands between the GPU and guest memory, or bytes of the GPU landed in it.
    private void BumpGpuModifiedVersion(ulong address, ulong size)
    {
        GpuRangeChanges.Note(address, size);
        Interlocked.Increment(ref _gpuVersionBumps);
    }

    // Bytes of a GPU image landed in guest memory. A buffer over the range holds what the memory was before.
    internal void NoteImageBytesLanded(ulong address, ulong size)
    {
        ((IGuestBufferStore)this).MarkCpuWriteLanded(address, size);
        BumpGpuModifiedVersion(address, size);
    }

    public static long TakeGpuVersionBumps() => Interlocked.Exchange(ref _gpuVersionBumps, 0);

    public long RegistrationSerial => _registry.RegistrationSerial;

    public bool HasCpuDirtyPages(ulong guestAddress, ulong size) => _tracker.HasCpuDirtyPages(guestAddress, size);

    public readonly record struct ContentMark(GpuBuffer? Buffer, ulong Tick, long Writes);

    public ContentMark MarkContents(ulong guestAddress, ulong size) =>
        FindOwner(guestAddress, size) is { } owner ? new(owner, _scheduler.CurrentTick, owner.GpuWrites) : default;

    public bool ContentsChangedSince(ulong guestAddress, ulong size, in ContentMark mark) =>
        mark.Buffer is not { } buffer || _tracker.HasCpuDirtyPages(guestAddress, size) ||
        !ReferenceEquals(FindOwner(guestAddress, size), buffer) ||
        buffer.GpuWrites != mark.Writes && buffer.LastGpuWriteTickIn(buffer.Offset(guestAddress), size) >= mark.Tick;

    public readonly record struct GuestBytesMark(long HostWrites, long GpuChanges);

    public GuestBytesMark MarkGuestBytes() => new(HostWrites.Ordinal, GpuRangeChanges.Ordinal);

    public bool GuestBytesChangedSince(ulong guestAddress, ulong size, in GuestBytesMark mark) =>
        HostWrites.WrittenSince(guestAddress, size, mark.HostWrites) || GpuRangeChanges.WrittenSince(guestAddress, size, mark.GpuChanges);

    public void ProcessFaultBuffer() => _faults.ProcessFaultBuffer();
    internal ulong KeptStoreOffset => _faults.KeptStoreOffset;

    // Differential uploads of reported pages (see StoreDiffUploads).
    public long ShadowPages => _storeDiff.ShadowPages;
    public long TrackedPages => _storeDiff.TrackedPages;

    // The registered guest memory; a device-address fault inside it brings in the window around the page.
    internal GuestGpuMemory? GpuMemory { get; set; }

    // A shader reaches some memory only through pointers it reads on the GPU, such as the nodes of a
    // ray-tracing structure, and walks it a page at a time. A page the cache does not hold reads zeros and
    // drops stores until the fault is processed, so a fault brings in the aligned window around the page,
    // clipped to its registered span. A window the guest cannot read in one piece keeps the single page.
    internal const ulong DeviceAddressFaultWindow = 2 * MiB;

    internal GuestSpan DeviceAddressFaultRange(ulong pageAddress, ulong pageSize)
    {
        if (GpuMemory is { } memory && memory.TryGetSpan(pageAddress, out var spanStart, out var spanEnd))
        {
            var windowStart = pageAddress & ~(DeviceAddressFaultWindow - 1);
            var start = Math.Max(windowStart, spanStart);
            var end = Math.Min(windowStart + DeviceAddressFaultWindow, spanEnd);
            if (pageAddress + pageSize <= end && _guest.CanRead(start, end - start))
            {
                return new GuestSpan(start, end - start);
            }
        }

        return new GuestSpan(pageAddress, pageSize);
    }

    internal bool CanReadGuest(ulong address, ulong size) => _guest.CanRead(address, size);

    // SHARPEMU_AMM_COVERAGE=0 leaves newly mapped GPU memory and what HoldDeviceAddressWindow holds to the fault pass again (its first
    // device-address accesses read zeros and drop stores).
    internal static bool EagerGpuMemoryCoverage { get; set; } =
        !string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_AMM_COVERAGE"), "0", StringComparison.Ordinal);

    public static long CoverageOwners;

    public static long RetiredBuffers;

    // AMM memory is GPU memory that shaders reach through device addresses, such as ray-tracing nodes and streamed data,
    // before any binding names it, so it gets its owners when it is mapped. A kernel direct or flexible map gets them from
    // its bindings and the device-address fault pass, as other memory does: covering every kernel map the GPU may write
    // would give a title's whole GPU heap owners at once.
    void IGuestBufferStore.EnsureDeviceAddressCoverage(ulong address, ulong size)
    {
        if (AmprExports.ContainsAmmRange(address, size))
        {
            CoverDeviceAddressWindows(address, size);
        }
    }

    // Cover the new mapping in window-sized pieces. A registered span can include adjacent mappings that did not
    // request coverage. Only a device-address fault needs to bring in pages on either side of its address.
    internal void CoverDeviceAddressWindows(ulong address, ulong size)
    {
        if (!EagerGpuMemoryCoverage || size == 0 || GpuMemory is not { } memory || !IsValidRange(address, size))
        {
            return;
        }

        var end = address + size;
        for (var cursor = address; cursor < end;)
        {
            var pageEnd = (cursor & ~(CachingPageSize - 1)) + CachingPageSize;
            if (!memory.TryGetSpan(cursor, out _, out var spanEnd))
            {
                cursor = Math.Min(pageEnd, end);
                continue;
            }

            var windowEnd = (cursor & ~(DeviceAddressFaultWindow - 1)) + DeviceAddressFaultWindow;
            var stop = Math.Min(end, Math.Min(windowEnd, spanEnd));
            // Adjacent mappings can form one registered span but require separate guest reads.
            if (stop > pageEnd && !_guest.CanRead(cursor, stop - cursor))
            {
                stop = pageEnd;
            }

            if (!_registry.FindContainingBuffer(cursor, stop - cursor).IsValid && _guest.CanRead(cursor, stop - cursor))
            {
                _ = FindBuffer(cursor, stop - cursor);
                Interlocked.Increment(ref CoverageOwners);
            }

            cursor = stop;
        }
    }

    // Where the memory ends that HoldDeviceAddressWindow holds: at most what a fault would bring in, and nothing outside of the mapped spans.
    internal ulong DeviceAddressWindowEnd(ulong address) =>
        EagerGpuMemoryCoverage && GpuMemory is { } memory && memory.TryGetSpan(address, out _, out var spanEnd)
            ? Math.Min(spanEnd, address + DeviceAddressFaultWindow) : 0;

    // The report of a fault comes too late for a store that the next dispatch reads. So where it is known from which address on a program
    // stores or loads, the pages there get their buffers before it runs. Those that have one keep it.
    internal void HoldDeviceAddressWindow(ulong address)
    {
        var end = DeviceAddressWindowEnd(address);
        OwnBuffersAheadIn(address, end);
        // A page that the sweeps leave alone has a buffer, but nothing in the page table.
        if (address < end && HasLeftPages) _tracker.NoteLeftPagesUsed(address, end - address);
        while (address < end)
        {
            if (FindOwner(address, 1) is { } owner)
            {
                address = owner.RangeEnd;
                continue;
            }

            var next = _registry.FindFirstOverlappingIndex(address);
            var stop = next < _registry.RegisteredCount ? Math.Min(end, _registry.GetRegisteredAddress(next)) : end;
            CoverDeviceAddressWindows(address, stop - address);
            address = stop;
        }
    }

    internal bool HasLeftPages => _tracker.UnreadPages is { LeavesPages: true };

    // Whether that has nothing left to do, for a thread that cannot make buffers. Pages left alone are for the join.
    internal bool HoldsDeviceAddressWindow(ulong address, BufferSnapshot buffers)
    {
        for (var end = DeviceAddressWindowEnd(address); (address = buffers.FindGap(address, end)) < end; address = (address | (CachingPageSize - 1)) + 1)
            if (_guest.CanRead(address, 1)) return false;
        return true;
    }

    // Uploads every mapped range before a BDA draw; the fault pass runs at the next collection.
    // Every device-address program prepares all GPU-mapped memory; visiting each registered
    // buffer per dispatch cost ~17 % of the Demon's Souls render thread. The same work is done
    // in two cheaper parts: the recency touch only notes the spans until the collector looks at
    // the buffers' age (new buffers register with the current tick), and uploads only visit
    // buffers in blocks the tracker does not know to be clean.
    // Hot pages stay dirty and writable, so every preparation still re-uploads them.
    // A program whose device-address reads reach only its handles' windows prepares just the mapped spans inside them. Each
    // set of prepared spans keeps its own state: the mapped spans one, reset when their key changes, and the windowed spans
    // one each in a small table, tied to the key of the mapped spans they were cut from.
    private sealed class BdaSweepState
    {
        public bool InUse;
        public ulong Mapping;
        public ulong FullMapping;
        public ulong NotedTick;
        public readonly List<GuestSpan> TouchSpans = [];
        public bool TouchPending;
        public bool Swept;
        public long Epoch = -1;
        public long Registrations = -1;
        // The time of the sweep (GuestClock): it found every store the guest made before.
        public long SweptAt = -1;
        public GuestPageTracker.SweepPlan? Plan;
        public bool PlanBuilt;

        // swept: the plan of an earlier sweep, which the next one goes on from.
        public void Reset(ulong mapping, ulong fullMapping, GuestPageTracker.SweepPlan? swept)
        {
            InUse = true;
            Mapping = mapping;
            FullMapping = fullMapping;
            NotedTick = 0;
            TouchSpans.Clear();
            TouchPending = false;
            Swept = false;
            Epoch = -1;
            Registrations = -1;
            SweptAt = -1;
            Plan = swept;
            PlanBuilt = false;
        }
    }

    private const int BdaWindowStateCount = 8;
    private readonly BdaSweepState _bdaFull = new();
    private readonly BdaSweepState[] _bdaWindowStates = Enumerable.Range(0, BdaWindowStateCount).Select(_ => new BdaSweepState()).ToArray();
    private int _bdaWindowNext;

    private BdaSweepState FullBdaState(ulong mapping)
    {
        if (!_bdaFull.InUse || _bdaFull.Mapping != mapping)
        {
            DeferTouches(_bdaFull);
            _bdaFull.Reset(mapping, mapping, _bdaFull.Plan);
        }

        return _bdaFull;
    }

    private BdaSweepState WindowBdaState(ulong mapping, ulong fullMapping)
    {
        foreach (var state in _bdaWindowStates)
        {
            if (state.InUse && state.Mapping == mapping && state.FullMapping == fullMapping)
            {
                return state;
            }
        }

        var fresh = _bdaWindowStates[_bdaWindowNext];
        _bdaWindowNext = (_bdaWindowNext + 1) % BdaWindowStateCount;
        DeferTouches(fresh);
        fresh.Reset(mapping, fullMapping, _bdaFull.Plan);
        return fresh;
    }

    public static ulong MappingKey(IReadOnlyCollection<GuestSpan> spans)
    {
        var mapping = (ulong)spans.Count;
        foreach (var span in spans)
            mapping = (mapping ^ span.Address ^ (span.Size << 17)) * 0x100000001B3UL;
        return mapping;
    }

    // The mapped spans (sorted and disjoint) cut to the union of the windows, which are sorted and merged in place.
    public static void ClipSpansToWindows(IReadOnlyList<GuestSpan> spans, List<(ulong Start, ulong End)> windows, List<GuestSpan> into)
    {
        into.Clear();
        if (windows.Count == 0)
        {
            return;
        }

        windows.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        var merged = 0;
        for (var index = 1; index < windows.Count; index++)
        {
            if (windows[index].Start <= windows[merged].End)
            {
                windows[merged] = (windows[merged].Start, Math.Max(windows[merged].End, windows[index].End));
            }
            else
            {
                windows[++merged] = windows[index];
            }
        }

        windows.RemoveRange(merged + 1, windows.Count - merged - 1);
        var spanIndex = 0;
        var count = spans.Count;
        foreach (var window in windows)
        {
            // Skip distant mappings in one search. Nearby and dense windows use the advancing cursor.
            if (count - spanIndex > 8 && spans[spanIndex + 8].End <= window.Start)
            {
                var low = spanIndex + 9;
                var high = count;
                while (low < high)
                {
                    var middle = low + ((high - low) >> 1);
                    if (spans[middle].End <= window.Start) low = middle + 1;
                    else high = middle;
                }
                spanIndex = low;
            }

            for (; spanIndex < count; spanIndex++)
            {
                var span = spans[spanIndex];
                if (span.Address >= window.End) break;
                var start = Math.Max(span.Address, window.Start);
                var end = Math.Min(span.End, window.End);
                if (start < end) into.Add(new GuestSpan(start, end - start));
                if (span.End > window.End) break; // A later window can intersect the same span.
            }
        }
    }

    public void PrepareBda(IEnumerable<GuestSpan> mapped)
    {
        var spans = mapped as IReadOnlyList<GuestSpan> ?? mapped.ToList();
        PrepareBda(spans, MappingKey(spans));
    }

    public void PrepareBda(IReadOnlyList<GuestSpan> spans, ulong mapping) => PrepareBda(spans, FullBdaState(mapping));

    // The windows are the mapped spans cut to a windowed program's handle windows (ClipSpansToWindows).
    public void PrepareWindowedBda(IReadOnlyList<GuestSpan> windows, ulong windowMapping, ulong fullMapping) =>
        PrepareBda(windows, WindowBdaState(windowMapping, fullMapping));

    private readonly BdaSweepState _finiteSweep = new();
    private readonly List<GuestSpan> _finiteSpans = [];

    internal void PrepareFiniteWindowedBda(List<GuestSpan> wide, ulong key, ulong mapping, List<GuestSpan> finite) =>
        PrepareBda(wide, WindowBdaState(key, mapping), finite);

    // A sweep waits for the helpers that have begun a part, also while the guest's threads have their processors. So few processors get few.
    // Outside of Windows one lock orders all changes of a page's protection, so helpers would only wait for each other.
    private static readonly int SweepHelpers = OperatingSystem.IsWindows() ? Math.Clamp(Environment.ProcessorCount / 4 - 1, 1, 3) : 0;
    private GuestPageTracker.SharedSweep? _sharedSweep;
    private Thread? _protectionThread;

    private void ProtectQuietPages()
    {
        SharpEmu.HLE.Host.HostLaneReservation.ApplyToGuestThread();
        const int quietMicroseconds = 400;
        var frequency = System.Diagnostics.Stopwatch.Frequency;
        var quiet = quietMicroseconds * frequency / 1_000_000;
        while (_tracker.PrearmTracking)
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            _tracker.ArmQuietPages(quiet, 4096);
            var busy = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            // Bound the duty cycle without making the guest spin on a low-priority lock owner.
            HostHighResolutionSleep.SleepMicroseconds((ulong)Math.Max(quietMicroseconds, (busy * 1_000_000 + frequency - 1) / frequency * 7));
        }
    }

    private void StopProtectionThread()
    {
        _tracker.PrearmTracking = false;
        _protectionThread?.Join();
        _protectionThread = null;
    }

    private void PrepareBda(IReadOnlyList<GuestSpan> spans, BdaSweepState state, List<GuestSpan>? finite = null)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("bda");
        }

        if (_protectionThread is null)
        {
            _tracker.PrearmTracking = true;
            _protectionThread = new Thread(ProtectQuietPages) { IsBackground = true, Name = "SharpEmu page protection" };
            _protectionThread.Start();
        }

        RestoreUsedPages();
        var traceAddress = GuestGpuMemoryHook.TraceAddress;
        var traceCovered = false;
        if (traceAddress != 0)
        {
            for (var index = 0; index < spans.Count; index++)
            {
                var span = spans[index];
                if (traceAddress != 0 && GuestGpuMemoryHook.Traces(span.Address, span.Size))
                    traceCovered = true;
                SynchronizeBuffersInRange(span.Address, span.Size);
            }
        }
        else
        {
            TouchDeviceAddressBuffers(spans, state);
            // An upload can run queued work, and that can store again.
            while (_ownStores.Count > MaxSingleOwnStores) SweepOwnStores();
            for (var index = 0; index < _ownStores.Count; index++) SynchronizeBuffersInRange(_ownStores[index].Address, _ownStores[index].Size);
            _ownStores.Clear();

            // Taken before anything of guest memory is looked at.
            var time = GpuCommands.GuestClock.Now;
            var epoch = _tracker.CpuDirtyEpoch;
            var registrations = _registrationGeneration;
            bool NeedsSweep(BdaSweepState previous) => !previous.Swept || registrations - previous.Registrations > _newOwners.Count ||
                (epoch != previous.Epoch && (!ObservationGated || _mustSweep || _guestStores > previous.SweptAt));

            var sweep = NeedsSweep(state);
            if ((sweep || registrations != state.Registrations) && finite is not null)
            {
                // The ordinary window received its residency touches and would sweep at this
                // observation. Leave its proof untouched: a later wide reader must see dirty
                // pages outside this shader's reach. The finite plan has its own exact span key.
                if (!_finiteSweep.InUse || _finiteSweep.Mapping != state.Mapping || _finiteSweep.FullMapping != state.FullMapping ||
                    !CollectionsMarshal.AsSpan(_finiteSpans).SequenceEqual(CollectionsMarshal.AsSpan(finite)))
                {
                    _finiteSpans.Clear();
                    _finiteSpans.AddRange(finite);
                    _finiteSweep.Reset(state.Mapping, state.FullMapping, _bdaFull.Plan);
                }
                state = _finiteSweep;
                spans = finite;
                sweep = NeedsSweep(state);
            }

            if (sweep)
            {
                if (!state.PlanBuilt)
                {
                    state.Plan = _tracker.PlanSweep(spans, state.Plan);
                    state.PlanBuilt = true;
                    // The plan noted what is new to it, and this sweep takes that.
                    epoch = _tracker.CpuDirtyEpoch;
                }

                SweepDirtyPages(state.Plan, spans, onHelper: !ReferenceEquals(state, _bdaFull));
                state.Swept = true;
                state.Epoch = epoch;
                state.Plan?.SweptEpoch = epoch;
                state.SweptAt = time;
            }
            else
            {
                // The last sweep still holds for all other buffers.
                if (registrations != state.Registrations) SweepNewOwners(spans, (int)(registrations - state.Registrations));
                if (epoch != state.Epoch) Interlocked.Increment(ref BdaSweepsSkipped);
            }

            state.Registrations = registrations;
            _mustSweep &= !ReferenceEquals(state, _bdaFull);
        }

        OverlayHeldWrites?.Invoke();
        _handleWindows.Clear();
        if (traceAddress != 0)
            GuestGpuMemoryHook.Trace(traceAddress, 1,
                $"device-address-preparation covered={traceCovered} registered={IsRegionRegistered(traceAddress, 1)} submission_tick={_scheduler.CurrentTick} collection_tick={_retirementPolicy.CurrentTick}");
        _faultProcessPending = true;
    }

    private const int MaxNewOwners = 256;
    // What the last buffers registered cover, the newest at the end (_registrationGeneration).
    private readonly List<GuestSpan> _newOwners = [];

    private void SweepNewOwners(IReadOnlyList<GuestSpan> spans, int count) => SweepWithin(spans, CollectionsMarshal.AsSpan(_newOwners)[^count..]);

    private static readonly GuestSpan[] AllOfMemory = [new(0, TrackerLayout.SpaceBytes)];

    private void SweepOwnStores()
    {
        var stores = _ownStores.ToArray();
        _ownStores.Clear();
        SweepWithin(AllOfMemory, stores);
    }

    private readonly List<(ulong Start, ulong End)> _sweepWindows = [];
    private readonly List<GuestSpan> _sweepSpans = [];

    // Any order, and they may overlap.
    private void SweepWithin(IReadOnlyList<GuestSpan> spans, ReadOnlySpan<GuestSpan> places)
    {
        _sweepWindows.Clear();
        foreach (var place in places) _sweepWindows.Add((place.Address, place.End));
        ClipSpansToWindows(spans, _sweepWindows, _sweepSpans);
        SweepDirtyPages(GuestPageTracker.PlanSweep(_sweepSpans), _sweepSpans, onHelper: false);
    }

    private void SweepDirtyPages(GuestPageTracker.SweepPlan? plan, IReadOnlyList<GuestSpan> spans, bool onHelper)
    {
        // The buffers' copies are collected as the sweep visits them and staged when it ends.
        _sweepActive = true;
        _inDeviceAddressSweep = true;
        try
        {
            if (plan is not null && _bufferPages.Complete)
            {
                _handleWindows.Sort();
                // Only a registered buffer has anything to upload, so only the pages buffers cover are looked at.
                _uploadClearedRun ??= UploadClearedRun;
                _flushClearedRuns ??= FlushClearedRuns;
                (_sharedSweep ??= new(_tracker, SweepHelpers, _sweepCopy.Run)).Sweep(plan, _bufferPages, _uploadClearedRun, _flushClearedRuns, onHelper);
            }
            else
            {
                var upload = _uploadDirtyBuffersInRange ??= UploadDirtyBuffersInRange;
                for (var index = 0; index < spans.Count; index++)
                    _tracker.ForEachPossiblyCpuDirtyRange(spans[index].Address, spans[index].Size, upload);
            }
        }
        finally
        {
            DiscardClearedRuns();
            _sweepActive = false;
            try
            {
                FlushSweepUploads();
            }
            finally
            {
                _inDeviceAddressSweep = false;
                if (_uploadBatchDepth == 0)
                {
                    CloseSweepBarrier();
                }
            }
        }

        Interlocked.Increment(ref BdaSweeps);
    }

    public void PrepareBoundedBda(IReadOnlyList<GuestSpan> spans, ulong mapping)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("bda");
        }

        RestoreUsedPages();
        var state = FullBdaState(mapping);
        TouchDeviceAddressBuffers(spans, state);

        _faultProcessPending = true;
        Interlocked.Increment(ref BdaBoundedPreparations);
    }

    private Action<ulong, ulong>? _uploadDirtyBuffersInRange;
    private bool _inDeviceAddressSweep;
    private int _uploadBatchDepth;

    public void BeginUploadBatch()
    {
        if (_uploadBatchDepth++ == 0) RestoreUsedPages();
    }

    public void EndUploadBatch()
    {
        // The dispatch behind the batch can use a page that a binding has just taken back.
        if (_uploadBatchDepth == 1) RestoreUsedPages();
        if (--_uploadBatchDepth == 0 && !_inDeviceAddressSweep)
        {
            CloseSweepBarrier();
        }
    }
    private CommandBuffer _sweepBarrierBuffer;

    internal long UploadsRecorded { get; private set; }

    internal long UploadBarrierPairs { get; private set; }

    private sealed class SweepTarget
    {
        public ulong Begin;
        public ulong End;
        public readonly List<(ulong Offset, ulong End)> Ranges = [];
    }

    private readonly Dictionary<ulong, SweepTarget> _sweepTargets = [];
    private readonly Stack<SweepTarget> _spareSweepTargets = new();

    private void OpenSweepBarrier(CommandBuffer native, ulong buffer, ReadOnlySpan<BufferCopy> copies)
    {
        if (_sweepBarrierBuffer.Handle == native.Handle && !RepeatsSweepWrite(buffer, copies))
        {
            NoteSweepWrites(buffer, copies);
            return;
        }

        CloseSweepBarrier();
        NoteSweepWrites(buffer, copies);
        _sweepBarrierBuffer = native;
        UploadBarrierPairs++;
        RecordSweepBarrier(native, PipelineStageFlags.AllCommandsBit, PipelineStageFlags.TransferBit,
            AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit | AccessFlags2.TransferReadBit | AccessFlags2.TransferWriteBit,
            AccessFlags2.TransferWriteBit);
    }

    private bool RepeatsSweepWrite(ulong buffer, ReadOnlySpan<BufferCopy> copies)
    {
        if (!_sweepTargets.TryGetValue(buffer, out var target))
        {
            return false;
        }

        foreach (var copy in copies)
        {
            var end = copy.DstOffset + copy.Size;
            if (end <= target.Begin || copy.DstOffset >= target.End)
            {
                continue;
            }

            foreach (var (offset, rangeEnd) in target.Ranges)
            {
                if (copy.DstOffset < rangeEnd && offset < end)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void NoteSweepWrites(ulong buffer, ReadOnlySpan<BufferCopy> copies)
    {
        if (!_sweepTargets.TryGetValue(buffer, out var target))
        {
            target = _spareSweepTargets.Count != 0 ? _spareSweepTargets.Pop() : new SweepTarget();
            target.Begin = ulong.MaxValue;
            target.End = 0;
            target.Ranges.Clear();
            _sweepTargets.Add(buffer, target);
        }

        foreach (var copy in copies)
        {
            var end = copy.DstOffset + copy.Size;
            target.Ranges.Add((copy.DstOffset, end));
            target.Begin = Math.Min(target.Begin, copy.DstOffset);
            target.End = Math.Max(target.End, end);
        }
    }

    private void ForgetSweepWrites()
    {
        foreach (var target in _sweepTargets.Values)
        {
            _spareSweepTargets.Push(target);
        }

        _sweepTargets.Clear();
    }

    private void CloseSweepBarrier()
    {
        ForgetSweepWrites();
        if (_sweepBarrierBuffer.Handle == 0)
        {
            return;
        }

        _sweepBarrierBuffer = default;
        var current = _scheduler.Current;
        current.EndRendering();
        RecordSweepBarrier(new CommandBuffer(current.Handle), PipelineStageFlags.TransferBit, PipelineStageFlags.AllCommandsBit,
            AccessFlags2.TransferWriteBit, AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit);
    }

    private void RecordSweepBarrier(CommandBuffer native, PipelineStageFlags sourceStages, PipelineStageFlags destinationStages,
        AccessFlags2 sourceAccess, AccessFlags2 destinationAccess)
    {
        var barrier = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcAccessMask = sourceAccess,
            DstAccessMask = destinationAccess,
        };
        VulkanSynchronization.PipelineBarrier(_device.Vk, native, sourceStages, destinationStages, 0, 1, &barrier, 0, null, 0, null, BarrierSource.Sweep);
    }

    // Every registration advances it: a new owner needs its first upload even when no CPU write moved the epoch.
    private long _registrationGeneration;
    private long _observation;
    private long _guestStores;
    public static long BdaSweeps;
    public static long BdaSweepsSkipped;
    public static long BdaBoundedPreparations;
    public static long BdaTouches;

    // With the command stream on its own thread, an item relies on the stores the guest made before the last point it orders them
    // against (NoteGuestStores) and on those of the stream itself. A device-address sweep taken since that point finds nothing new
    // of the first, and the pages of the others are known.
    public bool ObservationGated { get; set; }

    public void NoteObservation()
    {
        FinishSweepCopy(ParallelGuestCopy.Cause.Stream);
        _observation++;
    }

    // The items from here on rely on what the guest stored before this time (GuestClock).
    internal void NoteGuestStores(long before) => _guestStores = Math.Max(_guestStores, before);

    private const int MaxOwnStores = 4096;
    // So many are looked at one by one, more of them in one sweep of their pages.
    private const int MaxSingleOwnStores = 64;
    // The pages the stream stored into since the last device-address use.
    private readonly List<GuestSpan> _ownStores = [];

    internal void NoteOwnStore(ulong address, ulong size)
    {
        if (!_tracker.MayHaveCpuDirtyPages(address, size)) return;
        const ulong mask = TrackerLayout.PageBytes - 1;
        var pages = new GuestSpan(address & ~mask, ((address & mask) + size + mask) & ~mask);
        foreach (ref readonly var store in CollectionsMarshal.AsSpan(_ownStores)[Math.Max(0, _ownStores.Count - MaxSingleOwnStores)..])
            if (pages.Address >= store.Address && pages.End <= store.End) return;
        // With too many the next use looks at all of guest memory.
        if (_ownStores.Count < MaxOwnStores) _ownStores.Add(pages);
        else NoteGuestStores(GpuCommands.GuestClock.Step());
    }

    private readonly PageCoverage _bufferPages = new();

    // The uploads of the running sweep: each one's copies are a run of _sweepCopies, with source
    // offsets inside its own bytes until they are staged.
    private readonly record struct SweepUpload(GpuBuffer Buffer, ulong GuestAddress, ulong Size, int FirstCopy, int CopyCount, ulong TotalSize);
    private readonly List<SweepUpload> _sweepUploads = [];
    private readonly List<BufferCopy> _sweepCopies = [];
    private ParallelGuestCopy.Piece[] _sweepPieces = [];
    private readonly List<ParallelGuestCopy.Piece> _shadowPieces = [];
    private bool _sweepActive;

    internal const ulong HandedSweepCopyBytes = 64 * 1024;

    // A synchronous sweep shares the copy with all helpers at this size.
    internal const ulong ParallelSweepCopyBytes = 2 * 1024 * 1024;

    // Guest bytes per piece a copying thread takes.
    private const ulong SweepPieceBytes = 64 * 1024;

    // A sweep that stages more bytes stages each buffer on its own; tests lower it.
    internal ulong SweepStagingLimit { get; set; } = ulong.MaxValue;

    private const long ResidencyTouchFrames = 32;
    private long _residencyTouchFrame;

    private void TouchDeviceAddressBuffers(IReadOnlyList<GuestSpan> spans, BdaSweepState state)
    {
        if (state.TouchSpans.Count == 0)
        {
            state.TouchSpans.AddRange(spans);
        }

        state.NotedTick = _retirementPolicy.CurrentTick;
        state.TouchPending = true;
    }

    private void ApplyDeviceAddressTouches()
    {
        ApplyTouches(_bdaFull);
        foreach (var state in _bdaWindowStates) ApplyTouches(state);
        ApplyReplacedTouches();
    }

    private const ulong ReplacedTouchFrames = 64;
    private readonly PendingRangeTouches _replacedTouches = new();
    private Func<ulong, ulong, ulong, ulong>? _findPendingTouch;

    private void ApplyReplacedTouches()
    {
        if (_replacedTouches.IsEmpty) return;
        MarkTouched(_replacedTouches.Spans, _replacedTouches.Tick);
        _replacedTouches.Clear();
    }

    private void DeferTouches(BdaSweepState state)
    {
        if (!state.TouchPending) return;
        state.TouchPending = false;
        if (state.NotedTick >= _replacedTouches.FirstTick + ReplacedTouchFrames) ApplyReplacedTouches();
        _replacedTouches.Add(CollectionsMarshal.AsSpan(state.TouchSpans), state.NotedTick);
    }

    private void ApplyTouches(BdaSweepState state)
    {
        if (!state.TouchPending) return;
        state.TouchPending = false;
        MarkTouched(CollectionsMarshal.AsSpan(state.TouchSpans), state.NotedTick);
    }

    private ulong FindPendingTouch(ulong address, ulong size, ulong latestTick)
    {
        var newest = NewerTouch(_bdaFull, address, size, latestTick);
        foreach (var state in _bdaWindowStates) newest = NewerTouch(state, address, size, newest);
        return _replacedTouches.Tick > newest && PendingRangeTouches.Overlaps(_replacedTouches.Spans, address, size)
            ? _replacedTouches.Tick : newest;
    }

    private static ulong NewerTouch(BdaSweepState state, ulong address, ulong size, ulong newest) =>
        state.TouchPending && state.NotedTick > newest &&
        PendingRangeTouches.Overlaps(CollectionsMarshal.AsSpan(state.TouchSpans), address, size) ? state.NotedTick : newest;

    private void MarkTouched(ReadOnlySpan<GuestSpan> spans, ulong tick)
    {
        if (_device.Residency is not null)
        {
            foreach (var span in spans) TouchResidencyInRange(span.Address, span.Size);
        }

        _registry.MarkRangesUsed(spans, tick);
        Interlocked.Increment(ref BdaTouches);
    }

    private void TouchResidencyInRange(ulong guestAddress, ulong size)
    {
        var end = guestAddress + size;
        var index = _registry.FindFirstOverlappingIndex(guestAddress);
        for (; index < _registry.RegisteredCount && _registry.GetRegisteredAddress(index) < end; index++)
            _registry.GetBuffer(_registry.GetRegisteredIdentifier(index)).TouchResidency();
    }

    // The upload half of SynchronizeBuffersInRange, for a range that may hold CPU-dirty pages.
    private void UploadDirtyBuffersInRange(ulong guestAddress, ulong size)
    {
        var end = guestAddress + size;
        var index = _registry.FindFirstOverlappingIndex(guestAddress);
        for (; index < _registry.RegisteredCount && _registry.GetRegisteredAddress(index) < end; index++)
        {
            var buffer = _registry.GetBuffer(_registry.GetRegisteredIdentifier(index));
            var start = Math.Max(buffer.RangeBegin, guestAddress);
            var finish = Math.Min(buffer.RangeEnd, end);
            if (start < finish && _tracker.MayHaveCpuDirtyPages(start, finish - start))
                _ = SynchronizeBuffer(buffer, start, finish - start, false, false, preserveCpuWriteHotPages: false);
        }
    }

    // A visited buffer's copies wait for the end of the sweep. The tracker has protected its pages
    // by then, so the bytes staged later are as new as the visit or newer, and a later CPU write
    // marks the pages dirty again.
    private void DeferSweepUpload(GpuBuffer buffer, ulong guestAddress, ulong size, List<BufferCopy> copies, ulong totalSize)
    {
        if (copies.Count != 0)
        {
            _sweepUploads.Add(new SweepUpload(buffer, guestAddress, size, _sweepCopies.Count, copies.Count, totalSize));
            _sweepCopies.AddRange(copies);
        }
    }

    // A sweep visits many buffers with a few dirty pages each: they share one staging reservation and
    // one copy of their guest bytes. The commands may be recorded while staging is still in progress.
    private void FlushSweepUploads()
    {
        if (_sweepUploads.Count == 0)
        {
            return;
        }

        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.BufferDirtySyncUpload);
        try
        {
            var copies = CollectionsMarshal.AsSpan(_sweepCopies);
            ulong total = 0;
            foreach (var upload in _sweepUploads)
                total += upload.TotalSize;

            var staging = total <= SweepStagingLimit ? _stageCapacity.Request(total) : null;
            if (staging is not null && staging.TryMap(total, out var baseOffset, 4) && StageSweep(staging, copies, baseOffset, total))
            {
                staging.Commit();
                var uploadBase = baseOffset;
                foreach (var upload in _sweepUploads)
                {
                    var regions = copies.Slice(upload.FirstCopy, upload.CopyCount);
                    foreach (ref var copy in regions)
                        copy.SrcOffset += uploadBase;
                    RecordUpload(upload.Buffer, staging, regions, upload.GuestAddress, upload.Size, upload.TotalSize, sweepStaged: true);
                    uploadBase += upload.TotalSize;
                }

                return;
            }

            // More than the ring holds at once, or a read failed: each buffer stages on its own, as
            // outside a sweep, which also reports a failed read.
            foreach (var upload in _sweepUploads)
            {
                var regions = copies.Slice(upload.FirstCopy, upload.CopyCount);
                _stageCapacity.Request(upload.TotalSize);
                if (_uploader.PrepareSource(upload.Buffer.CpuAddress, regions, upload.TotalSize, upload.GuestAddress, upload.Size) is { } source)
                    RecordUpload(upload.Buffer, source, regions, upload.GuestAddress, upload.Size, upload.TotalSize);
            }
        }
        finally
        {
            _sweepUploads.Clear();
            _sweepCopies.Clear();
        }
    }

    private ParallelGuestCopy.Reader? _stagePiece;

    private bool StagePiece(ulong address, Span<byte> bytes)
    {
        _uploader.ReadGuestBytes(address, bytes, address, (ulong)bytes.Length);
        return true;
    }

    private void FinishSweepCopy() => FinishSweepCopy(ParallelGuestCopy.Cause.Submission);

    // A readback can write through an alias without going through TryWriteBacking.
    internal void BeforeImageBackingWrite()
    {
        if (_sweepCopy.HasImages) FinishSweepCopy(ParallelGuestCopy.Cause.Backing);
    }

    private void FinishSweepCopy(ParallelGuestCopy.Cause cause)
    {
        if (_sweepCopy.Finish(cause)) return;
        var piece = _sweepCopy.FailedPiece!.Value;
        throw SubmissionScheduler.Fatal($"Staging read failed before {cause}: address=0x{piece.Address:X16} size=0x{piece.Length:X}.");
    }

    internal void StopCopyWorkers() => _sweepCopy.Dispose();

    // A coherent ring needs no flush at Commit. Submission ends the copy before the GPU reads it, as do stream
    // stores (NoteObservation, ReserveGpuWrite), backing writes, unmaps and ring replacement. The tracker has closed
    // protection already: a guest store during the copy dirties the page again for the next upload.
    private bool StageSweep(GpuRingBuffer staging, Span<BufferCopy> copies, ulong baseOffset, ulong total)
    {
        var defer = total >= HandedSweepCopyBytes && ObservationGated && staging.IsCoherent;
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.BufferStagingUpload);
        var pieces = 0;
        foreach (var copy in copies)
            pieces += (int)((copy.Size + SweepPieceBytes - 1) / SweepPieceBytes);
        if (_sweepPieces.Length < pieces)
            _sweepPieces = new ParallelGuestCopy.Piece[Math.Max(pieces, _sweepPieces.Length * 2)];

        var count = 0;
        _shadowPieces.Clear();
        var uploadBase = baseOffset;
        fixed (byte* mapped = staging.Mapped)
        {
            foreach (var upload in _sweepUploads)
            {
                foreach (var copy in copies.Slice(upload.FirstCopy, upload.CopyCount))
                {
                    var guestAddress = upload.Buffer.CpuAddress + copy.DstOffset;
                    var staged = mapped + uploadBase + copy.SrcOffset;
                    for (ulong done = 0; done < copy.Size; done += SweepPieceBytes)
                    {
                        var address = guestAddress + done;
                        var length = (int)Math.Min(SweepPieceBytes, copy.Size - done);
                        // Only the render thread stages possible shadows, including pages kept before a
                        // report. A piece is smaller than an expected-store block, so check both ends.
                        if (_storeDiff.ExpectsStores(address) || _storeDiff.ExpectsStores(address + (ulong)length - 1))
                        {
                            if (length < StoreDiffUploads.PageBytes)
                                _shadowPieces.Add(new ParallelGuestCopy.Piece(address, (nint)(staged + done), length));
                            else if (!_storeDiff.StageSweepPiece(address, new Span<byte>(staged + done, length), _stagePiece ??= StagePiece))
                                return false;
                            total -= (ulong)length;
                            continue;
                        }

                        _sweepPieces[count++] = new ParallelGuestCopy.Piece(address, (nint)(staged + done), length);
                    }
                }

                uploadBase += upload.TotalSize;
            }

            var shadowed = CollectionsMarshal.AsSpan(_shadowPieces);
            foreach (var piece in shadowed[.._storeDiff.StageShadows(shadowed)])
            {
                if (!_storeDiff.StageSweepPiece(piece.Address, new Span<byte>((void*)piece.Destination, piece.Length), _stagePiece ??= StagePiece))
                    return false;
            }

            if (count == 0) return true;
            if (defer && total >= HandedSweepCopyBytes && _sweepCopy.TryStart(_sweepPieces, count, _stagePiece ??= StagePiece))
                return true;
            return _sweepCopy.Run(_sweepPieces, count, parallel: total >= ParallelSweepCopyBytes);
        }
    }

    private Action<ulong, ulong>? _uploadClearedRun;
    private Action? _flushClearedRuns;
    private readonly UploadCollector _clearedRuns = new();
    private GpuBuffer? _clearedRunsBuffer;
    private long _clearedRunsStarted;

    private void UploadClearedRun(ulong runAddress, ulong runSize)
    {
        CountSweptPages(runAddress, runSize);
        var runEnd = runAddress + runSize;
        var index = _registry.FindFirstOverlappingIndex(runAddress);
        for (; index < _registry.RegisteredCount && _registry.GetRegisteredAddress(index) < runEnd; index++)
        {
            var buffer = _registry.GetBuffer(_registry.GetRegisteredIdentifier(index));
            var start = Math.Max(buffer.RangeBegin, runAddress);
            var finish = Math.Min(buffer.RangeEnd, runEnd);
            if (start >= finish)
            {
                continue;
            }

            if (!ReferenceEquals(buffer, _clearedRunsBuffer))
            {
                FlushClearedRuns();
                _clearedRunsBuffer = buffer;
                _clearedRunsStarted = BufferUploadProfile.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                _clearedRuns.Begin(this, buffer, start, finish - start, defer: _sweepActive);
            }

            _clearedRuns.Extend(finish);
            _clearedRuns.Collect(start, finish - start);
        }
    }

    private void FlushClearedRuns()
    {
        if (_clearedRunsBuffer is not { } buffer)
        {
            return;
        }

        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.BufferDirtySyncUpload);
        try
        {
            var trackingStarted = RenderPhaseProfile.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            _clearedRuns.Upload();
            RecordCollectedUpload(_clearedRuns, buffer, _clearedRuns.GuestAddress, _clearedRuns.Size, trackingStarted, _clearedRunsStarted);
        }
        finally
        {
            DiscardClearedRuns();
        }
    }

    private void DiscardClearedRuns()
    {
        if (_clearedRunsBuffer is not null)
        {
            _clearedRunsBuffer = null;
            _clearedRuns.End();
        }
    }

    private readonly record struct CleanSync(ulong Address, ulong Size, long Serial, long Epoch, ulong Tick);
    private CleanSync[]? _cleanSyncs;

    public void SynchronizeBuffersInRange(ulong guestAddress, ulong size)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("buffer sync");
        }

        if (size != 0 && _tracker.UnreadPages is { LeavesPages: true }) _tracker.NoteLeftPagesUsed(guestAddress, size);
        RestoreUsedPages();

        var remember = _uploadBatchDepth != 0 && size != 0 && GuestGpuMemoryHook.TraceAddress == 0;
        var proof = default(CleanSync);
        var slot = 0;
        if (remember)
        {
            _cleanSyncs ??= new CleanSync[64];
            slot = (int)(((guestAddress >> 4) ^ (guestAddress >> 12) ^ size) & 63);
            proof = new CleanSync(guestAddress, size, RegistrationSerial, _tracker.CpuDirtyEpoch, _retirementPolicy.CurrentTick);
            if (_cleanSyncs[slot] == proof)
            {
                return;
            }
        }

        var end = guestAddress + size;
        var index = _registry.FindFirstOverlappingIndex(guestAddress);
        for (; index < _registry.RegisteredCount && _registry.GetRegisteredAddress(index) < end; index++)
        {
            var identifier = _registry.GetRegisteredIdentifier(index);
            var buffer = _registry.GetBuffer(identifier);
            var start = Math.Max(buffer.RangeBegin, guestAddress);
            var finish = Math.Min(buffer.RangeEnd, end);
            if (start < finish)
            {
                if (GuestGpuMemoryHook.Traces(start, finish - start))
                    GuestGpuMemoryHook.Trace(start, finish - start,
                        $"device-address-touch buffer={identifier} submission_tick={_scheduler.CurrentTick} collection_tick={_retirementPolicy.CurrentTick}");
                // Clean buffers remain in use through their device addresses.
                TouchBuffer(identifier);
                // Device-address reads reuse persistent buffers; track writes after each upload.
                // A range without CPU-dirty pages has nothing to upload (the same early exit
                // SynchronizeBuffer takes for this read-only call), and the block summary
                // answers that without a lock for the common all-clean case.
                if (_tracker.HasCpuDirtyPages(start, finish - start))
                {
                    remember = false;
                    _ = SynchronizeBuffer(buffer, start, finish - start, false, false, preserveCpuWriteHotPages: false);
                }
            }
        }
        if (remember) _cleanSyncs![slot] = proof;
    }

    // Tests use lower thresholds to check collection without large allocations.
    internal void SetCollectionThresholds(ulong collectionThreshold, ulong criticalThreshold)
    {
        _nextCollectionSample = long.MaxValue;
        _sampledDeviceUsage = null;
        _retirementPolicy.SetThresholds(collectionThreshold, criticalThreshold);
    }

    private const long CollectionSampleMilliseconds = 500;
    private long _nextCollectionSample;
    private ulong? _sampledDeviceUsage;

    private ulong MemoryUseForCollection(long now)
    {
        if (now >= _nextCollectionSample)
        {
            _nextCollectionSample = now + CollectionSampleMilliseconds;
            var (budget, usage) = Images.GuestImageCache.SelectBudget(_device.ReadLocalBudget(), _device.DxgiBudget?.Read() ?? default);
            var (collection, critical) = BufferRetirementPolicy.ThresholdsFor(budget);
            _retirementPolicy.SetThresholds(collection, critical);
            _sampledDeviceUsage = budget == 0 ? null : usage;
        }

        return _sampledDeviceUsage ?? _registry.RegisteredBytes;
    }

    // Runs before the image readback flush and both collectors; the order matches the render loop.
    public void ProcessPendingFaultBuffer()
    {
        if (_faultProcessPending || _faults.NeedsRescan)
        {
            _faultProcessPending = false;
            ProcessFaultBuffer();
        }
    }

    // Until the scan behind a store through an address readers keep away from every page (HasNewerBytes), and a guest submission can be long. So the scan
    // comes at the end of the first submission without such a program. The faults of what runs behind it still wait for theirs (_faultProcessPending).
    internal void ScanBehindDeviceAddressWriters()
    {
        _faults.CountKeptStores();
        if (_faults.ScansHere()) ProcessFaultBuffer();
    }

    public void RunGarbageCollector(bool endsFrame = true)
    {
        using var foreignRead = _device.Slabs.BeginForeignRead();
        MaintainTransferRings();
        ProcessPendingFaultBuffer();
        if (endsFrame && _tracker.UnreadPages is { } unread)
        {
            unread.EndFrame(_pageEntries);
            WritePageEntries();
        }

        ReleaseUnusedArenas();
        if (_device.Residency is { } residency && residency.Frame - _residencyTouchFrame >= ResidencyTouchFrames)
        {
            _residencyTouchFrame = residency.Frame;
            ApplyDeviceAddressTouches();
        }

        var now = Environment.TickCount64;
        if (!_retirementPolicy.TryBeginCollection(MemoryUseForCollection(now), out var retirement, endsFrame, now))
        {
            return;
        }

        if (!_registry.HasRetirementCandidate(retirement.LatestEligibleTick))
            return;

        _registry.RefreshRetirementCandidates(retirement.LatestEligibleTick, _findPendingTouch ??= FindPendingTouch);
        if (!_registry.HasRetirementCandidate(retirement.LatestEligibleTick))
            return;

        var dirtyBuffers = new List<ResourceSlotIdentifier>();
        var copies = new List<DownloadPiece>();
        var retireCount = 0;
        _registry.VisitRetirementCandidates(retirement.LatestEligibleTick, bufferIdentifier =>
        {
            var buffer = _registry.TryGetRegisteredBuffer(bufferIdentifier);
            if (buffer == null)
            {
                throw SubmissionScheduler.Fatal("The recency queue contains a deleted buffer.");
            }

            lock (_reportGate) _tracker.ValidateGpuDirtyOwnership(_gpuModifiedRanges, buffer.RangeBegin, buffer.RangeSize, "garbage collection");
            var dirty = _tracker.HasGpuDirtyPages(buffer.RangeBegin, buffer.RangeSize);
            if (dirty && !retirement.DownloadDirtyBuffers)
            {
                return false;
            }

            if (!dirty && WriteScanPending(bufferIdentifier))
            {
                Interlocked.Increment(ref RetirementsDeferredForWriteScan);
                return false;
            }

            if (GuestGpuMemoryHook.Traces(buffer.RangeBegin, buffer.RangeSize))
                GuestGpuMemoryHook.Trace(buffer.RangeBegin, buffer.RangeSize,
                    $"device-address-collection buffer={bufferIdentifier} dirty={dirty} aggressive={retirement.DownloadDirtyBuffers} cutoff_tick={retirement.LatestEligibleTick} collection_tick={_retirementPolicy.CurrentTick - 1} used_bytes={_registry.RegisteredBytes}");
            if (dirty)
            {
                var collected = copies.Count;
                CollectDirtyPieces(buffer, copies, "garbage collection");
                // A thread of the guest has just taken its last pages back. The next collection finds it clean.
                if (copies.Count == collected) return false;
                dirtyBuffers.Add(bufferIdentifier);
            }
            else
            {
                _tracker.UntrackMemory(buffer.RangeBegin, buffer.RangeSize);
                _storeDiff.DropShadows(buffer.RangeBegin, buffer.RangeSize);
                DeleteBuffer(bufferIdentifier);
            }

            Interlocked.Increment(ref RetiredBuffers);
            return ++retireCount == retirement.MaximumBufferCount;
        });
        if (dirtyBuffers.Count == 0)
        {
            return;
        }

        DownloadBufferMemory(copies);
        foreach (var bufferIdentifier in dirtyBuffers)
        {
            ReleaseDownloaded(bufferIdentifier);
        }
    }

    // A clean owner may still hold device-address stores that no scan has listed yet: its deletion waits until the newest
    // scan recorded when it was first chosen has been processed, then it is chosen again (dirty by then if it was written).
    public static long RetirementsDeferredForWriteScan;
    private readonly Dictionary<ResourceSlotIdentifier, ulong> _deferredRetirementScans = [];

    private bool WriteScanPending(ResourceSlotIdentifier bufferIdentifier)
    {
        // A recorded writer or the bits a full write list left still need a scan.
        if (_faults.WriteScanRequiredForRetirement) return true;
        var processed = _faults.LastProcessedScanTick;
        if (_deferredRetirementScans.TryGetValue(bufferIdentifier, out var scan))
        {
            if (scan > processed) return true;
            _deferredRetirementScans.Remove(bufferIdentifier);
            return false;
        }

        if (!_faults.ScanPending) return false;
        if (_deferredRetirementScans.Count >= 65536) _deferredRetirementScans.Clear();
        _deferredRetirementScans[bufferIdentifier] = _faults.LastRecordedScanTick;
        return true;
    }

    // Teardown: every GPU result reaches guest memory and every page returns to its guest protection.
    public void Shutdown()
    {
        var drained = false;
        try
        {
            StopProtectionThread();
            DrainFaultReadbacks();
            AbandonEagerReadbacks();
            lock (_reportGate) _readBack.Clear();
            if (_scheduler.Active)
            {
                _scheduler.Finish();
            }

            using var foreignRead = _device.Slabs.BeginForeignRead();
            for (;;)
            {
                var copies = new List<DownloadPiece>();
                var dirtyBuffers = new List<ResourceSlotIdentifier>();
                foreach (var id in _registry.SnapshotRegisteredIdentifiers())
                {
                    var buffer = _registry.GetBuffer(id);
                    if (_tracker.HasGpuDirtyPages(buffer.RangeBegin, buffer.RangeSize))
                    {
                        CollectDirtyPieces(buffer, copies, "shutdown");
                        dirtyBuffers.Add(id);
                    }
                }

                if (copies.Count == 0) break;
                DownloadBufferMemory(copies);
                foreach (var id in dirtyBuffers) ReleaseDownloaded(id);
            }

            foreach (var bufferIdentifier in _registry.SnapshotRegisteredIdentifiers())
            {
                var buffer = _registry.GetBuffer(bufferIdentifier);
                _tracker.UntrackMemory(buffer.RangeBegin, buffer.RangeSize);
                Unregister(bufferIdentifier);
                _registry.CompleteRetirement(bufferIdentifier);
            }

            if (_scheduler.Active)
            {
                _scheduler.Finish();
            }

            Dispose();
            drained = true;
        }
        finally
        {
            // A failed device wait can interrupt the drain with other readers still in flight.
            if (!drained)
            {
                StopCopyWorkers();
                WithdrawLandings(0, ulong.MaxValue);
            }
            lock (_shutdownGate)
            {
                _outcome = drained ? ShutdownOutcome.Drained : ShutdownOutcome.Failed;
                Monitor.PulseAll(_shutdownGate);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_reportGate) _stoppingLandings = true;
        StopProtectionThread();
        StopCopyWorkers();
        _scheduler.Submitting -= FinishSweepCopy;
        WithdrawLandings(0, ulong.MaxValue);
        _landingWorker.Dispose();
        _disposed = true;
        _tracker.ApplyPendingGpuProtections();
        DisposeBuffersAhead();
        _registry.Dispose();
        foreach (var arena in _arenas.Values) arena.Release();
        _arenas.Clear();
        foreach (var ring in _retiredRings) ring.Dispose();
        _retiredRings.Clear();
        _deviceCapacity.Buffer.Dispose();
        _download.Dispose();
        _stream.Dispose();
        _staging.Dispose();
        if (_sparseTable is null) _bdaPageTable.Dispose();
        else _sparseTable.Dispose();
        _bdaFallback?.Dispose();
        _bdaFallbackAddress?.Dispose();
        _localDataShareSpill?.Dispose();
        if (_imageAtomicLocks.IsValueCreated) _imageAtomicLocks.Value.Dispose();
        _reports.Clear();
        if (_storedPages.IsValueCreated) _storedPages.Value.Dispose();
        if (_storedPageCopies.IsValueCreated) _storedPageCopies.Value.Dispose();
        _gds.Dispose();
        ZeroConstants.Dispose();
        _faults.Dispose();
    }

    // False only when the store closed and its drain failed; the caller then declines the fault.
    private bool ReadMemoryOrAwaitShutdown(ulong guestAddress, ulong size, bool isWrite,
        GuestMemoryProfile.ReadbackSource source = GuestMemoryProfile.ReadbackSource.ExplicitReadback)
    {
        if (!_relay.IsGpuQueueThread && SubmissionScheduler.InDeferredOperation)
        {
            throw SubmissionScheduler.Fatal(
                $"unsupported buffer readback from an asynchronous GPU completion, addr=0x{guestAddress:X16} size=0x{size:X16}");
        }

        // Behind a resource read come clean reads of other pages. So it wants the whole window, as a readback brings it.
        if (!isWrite && !_relay.IsGpuQueueThread && TryTakeUnstored(guestAddress, size) &&
            (source != GuestMemoryProfile.ReadbackSource.ShaderResourceRead ||
             LandingRanges(guestAddress & ~(ReadbackWindowBytes - 1), ReadbackWindowBytes, _scheduler.CompletedTick, [new GuestSpan(guestAddress, size)]).Count == 0)) return true;
        Pipelines.ShaderProgramCache.NoteGpuWait();
        if (!_relay.IsGpuQueueThread && AsyncReadback is { } readback && GuestReadsAwaitOffQueue)
        {
            var guestFault = source == (isWrite ? GuestMemoryProfile.ReadbackSource.CpuWriteInvalidation : GuestMemoryProfile.ReadbackSource.StoreDownload);
            if (guestFault && FindSharedTransfer(guestAddress, size, readback) is { } running &&
                TryJoinFaultTransfer(running, guestAddress, size, isWrite, readback) is { } result) return result;

            var slotWaits = 0;
            for (var attempt = 0; ; attempt++)
            {
                var allowPending = attempt < MaxAsyncReadbackAttempts;
                var markHot = attempt == 0 && slotWaits == 0;
                var waitForSlot = slotWaits < MaxReadbackSlotWaits;
                PendingDownload? pending = null;
                PendingDownload? joined = null;
                var slotsBusy = false;
                var beginPosted = System.Diagnostics.Stopwatch.GetTimestamp();
                var beginStarted = 0L;
                var beginEnded = 0L;
                var completedAtBegin = 0UL;
                var frameAtBegin = 0L;
                if (guestFault && allowPending && TryTakeOffQueue(guestAddress, size, isWrite, source, readback) is { } taken)
                {
                    pending = taken;
                    beginStarted = beginPosted;
                    beginEnded = System.Diagnostics.Stopwatch.GetTimestamp();
                    completedAtBegin = _scheduler.CompletedTick;
                    frameAtBegin = FrameTicks.LatestSubmittedFrame + 1;
                }
                else if (!_relay.TryRunOnGpuQueue(() =>
                    {
                        beginStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                        // Threads that fault on one window together all get here: the first one's transfer serves the rest.
                        // A read-ahead is taken below and reserved for its first reader.
                        if (guestFault && allowPending && FindSharedTransfer(guestAddress, size, readback) is { } started)
                        {
                            joined = started;
                            return;
                        }

                        pending = BeginReadMemoryOnGpu(guestAddress, size, isWrite, source, allowPending, markHot, waitForSlot, out slotsBusy);
                        if (pending is not null)
                        {
                            pending.FaultState = FaultReadbackState.Pending;
                            if (guestFault) pending.SharedQueue = readback;
                            ReserveLanding(pending);
                        }
                        completedAtBegin = _scheduler.CompletedTick;
                        frameAtBegin = FrameTicks.LatestSubmittedFrame + 1;
                        beginEnded = System.Diagnostics.Stopwatch.GetTimestamp();
                    }))
                {
                    return AwaitShutdown();
                }
                else
                {
                    RelayHopBegin.Increment();
                    RelayHopBeginTicks.Add(System.Diagnostics.Stopwatch.GetTimestamp() - beginPosted);
                }

                if (joined is not null)
                {
                    if (TryJoinFaultTransfer(joined, guestAddress, size, isWrite, readback) is { } landed) return landed;
                    continue;
                }

                if (slotsBusy)
                {
                    Interlocked.Increment(ref ReadbacksSlotWaits);
                    slotWaits++;
                    attempt--;
                    readback.WaitForFreeSlot(1);
                    continue;
                }

                if (pending is null)
                {
                    return true;
                }

                var gpuWaitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                readback.Wait(pending.Ticket);
                NoteGuestReadback(pending, completedAtBegin, frameAtBegin, beginStarted - beginPosted, beginEnded - beginStarted,
                    System.Diagnostics.Stopwatch.GetTimestamp() - gpuWaitStarted, beginStarted);
                if (pending.FaultState == FaultReadbackState.Landed) return true;
                if (pending.FaultState == FaultReadbackState.Retry) continue;
                CopyLanding(pending, readback);
                if (TryPublishLanding(pending) is { } published)
                {
                    if (published) return true;
                    continue;
                }
                var complete = false;
                var completePosted = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!_relay.TryRunOnGpuQueue(() => complete = CompleteFaultReadback(pending)))
                {
                    return AwaitShutdown();
                }

                RelayHopComplete.Increment();
                RelayHopCompleteTicks.Add(System.Diagnostics.Stopwatch.GetTimestamp() - completePosted);

                if (complete)
                {
                    return true;
                }
            }
        }

        var onQueue = _relay.IsGpuQueueThread;
        if (_relay.TryRunOnGpuQueue(() => _ = BeginReadMemoryOnGpu(guestAddress, size, isWrite, source, allowPending: false, markHot: onQueue, waitForSlot: false,
                out _, useEager: onQueue)))
        {
            return true;
        }

        return AwaitShutdown();
    }

    private const ulong ReadbackWindowBytes = 512 * 1024;
    // Reads from a coherent PCI BAR can be slower than the transfer queue for larger pieces.
    private const ulong MaxMappedReadbackBytes = 256;
    private const ulong MaxWaitingMappedReadbackBytes = 128;
    private const long HotWindowLifetime = 4096;
    private const int MaxEagerReadbacks = 16;
    private const int MaxAsyncReadbackAttempts = 4;
    private const int MaxReadbackSlotWaits = 64;
    private const int EagerStrikeLimit = 3;
    private const long EagerMuteBatches = 4096;
    private static readonly long EagerLandCheckTicks = System.Diagnostics.Stopwatch.Frequency / 20_000;
    private readonly Dictionary<ulong, HotWindow> _hotWindows = new();
    private readonly HashSet<ulong> _eagerCandidates = new();
    // The tick of each candidate's newest write; the candidate is not looked at again before the GPU completes it.
    private readonly Dictionary<ulong, ulong> _eagerWaitTicks = new();
    private readonly List<PendingDownload> _eagerDownloads = new();
    // The completed tick at which the pump next looks at the candidates: the earliest one a candidate waits for, or 0 once a
    // landing freed a download.
    private ulong _nextEagerTick = ulong.MaxValue;
    // Submits still expire cold candidates while their writers wait. Both bounds can wake a scan early.
    private ulong _submitWriterTick = ulong.MaxValue;
    private long _submitExpiry = long.MaxValue;
    private readonly List<ulong> _settledCandidates = new();
    private long _lastEagerPump;
    private long _lastMappedWindowPoll;
    private ulong _lastMappedWindowProbe;
    private byte[]? _capturedBytes;
    private (ulong Address, ulong Size, ulong Writer, long Registration) _capturedWindow;
    private long _batchSerial;
    private static long _reportedEagerStarted;
    private static long _reportedEagerUsed;
    private static long _reportedEagerStale;
    private static long _reportedEagerMuted;
    internal static long MappedDemandReadbacks;
    internal long MappedWindowsCaptured { get; private set; }
    internal long MappedWindowsConsumed { get; private set; }
    private static long _reportedMappedWindowsConsumed;

    private readonly record struct HotWindow(ulong Key, ulong Address, ulong Size, long LastHit, int Strikes = 0, long MutedUntil = 0, long LastGuestFault = -1);

    // A window the guest read back is read ahead after its next GPU write, once that write's tick has completed: the copy
    // waits on nothing, and it usually lands before the guest reads the window again.
    internal bool EagerReadbacksEnabled { get; set; } = true;

    internal long EagerReadbacksStarted { get; private set; }

    internal long EagerReadbacksUsed { get; private set; }

    // A buffer of up to one window has a hot entry of its own, so a GPU write anywhere in it starts its readback. Its key is the
    // buffer address with bit 0 set: buffers are page aligned and window keys window aligned. A larger buffer keeps one entry
    // per aligned window.
    private ulong HotKeyFor(ulong guestAddress, ulong size) =>
        FindOwner(guestAddress, Math.Max(size, 1)) is { RangeSize: <= ReadbackWindowBytes } buffer
            ? buffer.RangeBegin | 1
            : guestAddress & ~(ReadbackWindowBytes - 1);

    // The write that makes a candidate is in the tick being recorded.
    private void AddEagerCandidate(HotWindow hot)
    {
        var key = hot.Key;
        _eagerCandidates.Add(key);
        var tick = _scheduler.CurrentTick;
        if (!_eagerWaitTicks.TryGetValue(key, out var waiting) || waiting < tick)
        {
            _eagerWaitTicks[key] = tick;
        }

        _nextEagerTick = Math.Min(_nextEagerTick, tick);
        _submitWriterTick = Math.Min(_submitWriterTick, tick);
        _submitExpiry = Math.Min(_submitExpiry, hot.LastHit + HotWindowLifetime + 1);
    }

    private void NoteHotReadback(ulong guestAddress, ulong size, bool guestFault = false)
    {
        var key = HotKeyFor(guestAddress, size);
        _hotWindows[key] = _hotWindows.TryGetValue(key, out var hot)
            ? hot with { Address = guestAddress, Size = size, LastHit = _batchSerial, LastGuestFault = guestFault ? _batchSerial : hot.LastGuestFault }
            : new HotWindow(key, guestAddress, size, _batchSerial, LastGuestFault: guestFault ? _batchSerial : -1);
    }

    internal long EagerReadbacksWasted { get; private set; }

    private void NoteEagerOutcome(ulong key, bool wasted)
    {
        if (wasted)
        {
            EagerReadbacksWasted++;
        }

        if (!_hotWindows.TryGetValue(key, out var hot))
        {
            return;
        }

        if (!wasted)
        {
            if (hot.Strikes != 0)
            {
                _hotWindows[key] = hot with { Strikes = 0 };
            }

            return;
        }

        var strikes = hot.Strikes + 1;
        _hotWindows[key] = strikes >= EagerStrikeLimit
            ? hot with { Strikes = 0, MutedUntil = _batchSerial + EagerMuteBatches }
            : hot with { Strikes = strikes };
        if (strikes >= EagerStrikeLimit)
        {
            Interlocked.Increment(ref _reportedEagerMuted);
        }
    }

    private void NoteHotWindowWrite(GpuBuffer buffer, ulong guestAddress, ulong size)
    {
        if (!EagerReadbacksEnabled || _hotWindows.Count == 0 || size == 0)
        {
            return;
        }

        if (buffer.RangeSize <= ReadbackWindowBytes)
        {
            NoteHotWrite(buffer.RangeBegin | 1);
            return;
        }

        var last = (guestAddress + size - 1) & ~(ReadbackWindowBytes - 1);
        for (var key = guestAddress & ~(ReadbackWindowBytes - 1); key <= last; key += ReadbackWindowBytes)
        {
            NoteHotWrite(key);
        }
    }

    private void NoteHotWrite(ulong key)
    {
        if (_hotWindows.TryGetValue(key, out var hot) && _batchSerial - hot.LastHit <= HotWindowLifetime &&
            _batchSerial >= hot.MutedUntil)
        {
            AddEagerCandidate(hot);
        }
    }

    public void OnBatchSubmitted()
    {
        _batchSerial++;
        PumpFaultReadbacks();
        if (AsyncReadback is not { } readback)
        {
            return;
        }

        if (_eagerDownloads.Count != 0) LandEagerReadbacks(readback);
        if (_shaderMerges.Count != 0) LandShaderByteMerges(readback);
        StartShaderByteMerges();
        if ((_batchSerial & 1023) == 0 && _hotWindows.Count != 0)
        {
            foreach (var (key, hot) in _hotWindows)
            {
                if (_batchSerial - hot.LastHit > HotWindowLifetime && _batchSerial >= hot.MutedUntil)
                    _hotWindows.Remove(key);
            }
        }

        if (_eagerCandidates.Count != 0 && _eagerDownloads.Count < MaxEagerReadbacks)
        {
            var completed = _scheduler.Timeline.CompletedTick;
            if (completed >= _submitWriterTick || _batchSerial >= _submitExpiry)
                StartEagerCandidates(completed);
            if (_eagerCandidates.Count == 1) TryStartSubmittedFaultWindow(readback, completed);
        }
    }

    // On the GPU queue thread between command items: lands the finished eager readbacks and starts the candidates whose
    // writer has completed. A single mapped candidate can capture completed bytes between timeline samples;
    // readbacks in flight are checked at most every EagerLandCheckTicks.
    internal void PumpEagerReadbacks()
    {
        PumpFaultReadbacks();
        LandReports();
        if (_shaderMerges.Count is not 0 and var reading && AsyncReadback is { } merges)
        {
            LandShaderByteMerges(merges);
            // The next page that waits may have a place now.
            if (_shaderMerges.Count != reading) StartShaderByteMerges();
        }

        if ((_eagerCandidates.Count == 0 && _eagerDownloads.Count == 0) || AsyncReadback is not { } readback)
        {
            return;
        }

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var due = _eagerCandidates.Count != 0 && _scheduler.Timeline.CompletedTick >= _nextEagerTick;
        if (!due && _eagerDownloads.Count == 0)
        {
            if (_eagerCandidates.Count == 1 && _nextEagerTick <= _scheduler.Timeline.LastSubmittedTick && HasMappedBuffers &&
                now - _lastMappedWindowPoll >= EagerLandCheckTicks)
            {
                _lastMappedWindowPoll = now;
                TryCaptureSubmittedWindow(readback);
            }
            return;
        }

        if (!due && now - _lastEagerPump < EagerLandCheckTicks) return;
        _lastEagerPump = now;
        if (LandEagerReadbacks(readback))
        {
            _nextEagerTick = 0;
        }

        if (_eagerCandidates.Count == 0)
        {
            return;
        }

        _scheduler.Timeline.RefreshCompletedTick();
        var capped = StartEagerCandidates(_scheduler.Timeline.CompletedTick);
        // Capped, the next landing frees a download; otherwise the pump waits for the earliest writer a candidate waits for.
        var next = ulong.MaxValue;
        if (!capped)
        {
            foreach (var key in _eagerCandidates)
            {
                next = Math.Min(next, _eagerWaitTicks.TryGetValue(key, out var waiting) ? waiting : 0);
            }
        }

        _nextEagerTick = next;
    }

    // Capture a completed mapped writer without starting a second-queue GPU read. A later writer can run
    // immediately. Only a matching on-queue demand may publish this private copy; normal eager tickets retain
    // their original admission, completion and publication order.
    private void TryCaptureSubmittedWindow(VulkanAsyncReadback readback)
    {
        var tail = _scheduler.CurrentTick - 1;
        if (tail <= _lastMappedWindowProbe || _scheduler.Timeline.LastSubmittedTick != tail || _faults.HasUnpublishedWrites) return;
        var entries = _eagerCandidates.GetEnumerator();
        if (!entries.MoveNext()) return;
        var key = entries.Current;
        if (!_hotWindows.TryGetValue(key, out var hot) || hot.Size > MaxMappedReadbackBytes || _batchSerial < hot.MutedUntil ||
            _batchSerial - hot.LastHit > HotWindowLifetime || !_eagerWaitTicks.TryGetValue(key, out var waiting) || waiting > tail ||
            FindOwner(hot.Address, hot.Size) is not { IsMapped: true, IsCoherent: true } buffer || buffer.LastGpuWriteTick > tail)
            return;

        if (!readback.TryAcquireHostRead(tail, wait: false)) return;
        // Inspect the dirty pieces at most once per completed submission, even for a fragmented window.
        _lastMappedWindowProbe = tail;
        var copies = CollectReadbackWindow(buffer, hot.Address, hot.Size, out var begin, out var end);
        if (copies.Count != 1 || copies[0].Size > MaxMappedReadbackBytes) return;
        var piece = copies[0];
        var writer = buffer.LastReadbackWriteTickIn(piece.SourceOffset, piece.Size);
        if (writer == 0 || writer > tail) return;
        _capturedBytes ??= new byte[MaxMappedReadbackBytes];
        buffer.MappedRange(piece.SourceOffset, (int)piece.Size).CopyTo(_capturedBytes);
        _capturedWindow = (piece.Address, piece.Size, writer, _registry.RegistrationSerial);
        MappedWindowsCaptured++;
    }

    private bool TryPublishCapturedWindow(DownloadPiece copy)
    {
        var captured = _capturedWindow;
        if (captured.Size == 0 || captured.Address != copy.Address || captured.Size != copy.Size ||
            captured.Registration != _registry.RegistrationSerial || _faults.HasUnpublishedWrites ||
            AsyncReadback is not { Idle: true }) return false;

        _capturedWindow = default;
        if (!TryPublishCurrentDownload(copy.Buffer, copy.Address, captured.Writer, _capturedBytes.AsSpan(0, (int)copy.Size))) return false;
        MappedWindowsConsumed++;
        Interlocked.Increment(ref _reportedMappedWindowsConsumed);
        return true;
    }

    // True when a readback landed.
    private bool LandEagerReadbacks(VulkanAsyncReadback readback)
    {
        if (_eagerDownloads.Count == 0) return false;
        var landed = false;
        for (var index = _eagerDownloads.Count - 1; index >= 0; index--)
        {
            var pending = _eagerDownloads[index];
            if (readback.IsComplete(pending.Ticket))
            {
                _eagerDownloads.RemoveAt(index);
                if (!ReclaimReadAhead(pending)) continue;
                HandOverLanding(pending, readback);
                landed = true;
            }
        }

        return landed;
    }

    // Starts the candidates whose newest write completed by the given tick; true when the readbacks in flight reached the cap
    // before every candidate was looked at.
    private bool StartEagerCandidates(ulong completed)
    {
        var batch = AsyncReadback;
        batch?.BeginBatch();
        try
        {
            return StartEagerCandidatesCore(completed);
        }
        finally
        {
            batch?.EndBatch();
        }
    }

    private bool StartEagerCandidatesCore(ulong completed)
    {
        var nextWriter = ulong.MaxValue;
        var nextExpiry = long.MaxValue;
        var settled = _settledCandidates;
        settled.Clear();
        var capped = false;
        foreach (var key in _eagerCandidates)
        {
            if (_eagerDownloads.Count >= MaxEagerReadbacks)
            {
                // The unvisited tail can be ready as soon as a guest takes or lands a ticket.
                nextWriter = 0;
                capped = true;
                break;
            }

            if (!_hotWindows.TryGetValue(key, out var hot) || _batchSerial - hot.LastHit > HotWindowLifetime)
            {
                settled.Add(key);
                continue;
            }

            if (_eagerWaitTicks.TryGetValue(key, out var waitTick) && waitTick > completed)
            {
                nextWriter = Math.Min(nextWriter, waitTick);
                nextExpiry = Math.Min(nextExpiry, hot.LastHit + HotWindowLifetime + 1);
                continue;
            }

            if (_batchSerial < hot.MutedUntil || StartEagerReadback(hot) != EagerStart.Deferred)
            {
                settled.Add(key);
            }
            else
            {
                // An occupied slot or overlapping transfer can become available without a new writer tick.
                nextWriter = 0;
            }
        }

        foreach (var key in settled)
        {
            _eagerCandidates.Remove(key);
            _eagerWaitTicks.Remove(key);
        }
        _submitWriterTick = nextWriter;
        _submitExpiry = nextExpiry;
        return capped;
    }

    private enum EagerStart
    {
        Started,
        Deferred,
        Nothing,
    }

    private EagerStart StartEagerReadback(HotWindow hot, ulong acquiredWriter = 0)
    {
        if (FindOwner(hot.Address, hot.Size) is not { } buffer)
        {
            return EagerStart.Nothing;
        }

        if (OverlapsEagerReadback(hot.Address, hot.Size))
        {
            return EagerStart.Deferred;
        }

        ReleaseUnstored(hot.Address & ~(ReadbackWindowBytes - 1));
        var copies = CollectReadbackWindow(buffer, hot.Address, hot.Size, out var windowBegin, out var windowEnd);
        if (copies.Count == 0)
        {
            return EagerStart.Nothing;
        }

        // The copy starts only once the window's newest writer has finished, so it never waits on the readback queue.
        var waitTick = PendingEagerWriter(buffer, copies);
        if (waitTick > acquiredWriter)
        {
            _eagerWaitTicks[hot.Key] = waitTick;
            _nextEagerTick = Math.Min(_nextEagerTick, waitTick);
            return EagerStart.Deferred;
        }

        if (!TryBeginDownloadAsync(copies, out var ticket, out var writeTicks, out _))
        {
            return EagerStart.Deferred;
        }

        foreach (var copy in copies)
        {
            copy.Buffer.RetainForeignRead();
        }

        var pending = new PendingDownload
        {
            HotKey = hot.Key,
            Ticket = ticket,
            Copies = copies,
            WriteTicks = writeTicks,
            WindowBegin = windowBegin,
            WindowEnd = windowEnd,
            GuestAddress = hot.Address,
            Size = hot.Size,
            IsWrite = false,
            Eager = true,
            Source = GuestMemoryProfile.ReadbackSource.ShaderResourceRead,
            Started = System.Diagnostics.Stopwatch.GetTimestamp(),
        };
        _eagerDownloads.Add(pending);
        OfferReadAhead(pending);
        EagerReadbacksStarted++;
        Interlocked.Increment(ref _reportedEagerStarted);
        return EagerStart.Started;
    }

    private ulong PendingEagerWriter(GpuBuffer buffer, List<DownloadPiece> copies)
    {
        // Every piece in this window belongs to buffer. The whole-buffer tick bounds all of its range ticks.
        if (buffer.LastGpuWriteTick <= _scheduler.Timeline.CompletedTick) return 0;
        var waitTick = 0UL;
        foreach (var copy in copies)
        {
            waitTick = Math.Max(waitTick, buffer.LastReadbackWriteTickIn(copy.SourceOffset, copy.Size));
        }
        return waitTick > _scheduler.Timeline.CompletedTick ? waitTick : 0;
    }

    private bool OverlapsEagerReadback(ulong guestAddress, ulong size)
    {
        foreach (var pending in _eagerDownloads)
        {
            if (guestAddress < pending.WindowEnd && pending.WindowBegin < guestAddress + size)
            {
                return true;
            }
        }

        return false;
    }

    private PendingDownload? TakeEagerReadback(ulong guestAddress, ulong size, bool guestFault = false)
    {
        for (var index = _eagerDownloads.Count - 1; index >= 0; index--)
        {
            var pending = _eagerDownloads[index];
            if (guestAddress >= pending.WindowBegin && size <= pending.WindowEnd - pending.WindowBegin &&
                guestAddress - pending.WindowBegin <= pending.WindowEnd - pending.WindowBegin - size &&
                !MayLackStore(pending.Ticket.WaitTick, guestAddress, size))
            {
                _eagerDownloads.RemoveAt(index);
                if (!ReclaimReadAhead(pending)) continue;
                NoteHotReadback(guestAddress, size, guestFault);
                return pending;
            }
        }

        return null;
    }

    private bool TryUseEagerReadback(ulong guestAddress, ulong size)
    {
        if (AsyncReadback is not { } readback || TakeEagerReadback(guestAddress, size) is not { } pending)
        {
            return false;
        }

        readback.Wait(pending.Ticket);
        return CompleteReadMemory(pending with { GuestAddress = guestAddress, Size = size }, consumed: true);
    }

    private void AbandonEagerReadbacks()
    {
        if (AsyncReadback is not { } readback)
        {
            return;
        }

        LandShaderByteMerges(readback, abandon: true);
        foreach (var pending in _eagerDownloads)
        {
            if (!ReclaimReadAhead(pending)) continue;
            readback.Wait(pending.Ticket);
            readback.Complete(pending.Ticket, null);
            foreach (var copy in pending.Copies)
            {
                copy.Buffer.ReleaseForeignRead();
            }
        }

        _eagerDownloads.Clear();
        _eagerCandidates.Clear();
        _eagerWaitTicks.Clear();
    }

    private static readonly bool GuestReadsAwaitOffQueue =
        Environment.GetEnvironmentVariable("SHARPEMU_ASYNC_GUEST_READBACK") != "0";

    // Whether a read off the GPU queue waits for its readback there (ReadMemoryOrAwaitShutdown) instead of on the queue.
    internal bool WaitsForReadbacksOffQueue => GuestReadsAwaitOffQueue && AsyncReadback is not null;

    private bool AwaitShutdown()
    {
        lock (_shutdownGate)
        {
            while (_outcome == ShutdownOutcome.Pending)
            {
                Monitor.Wait(_shutdownGate);
            }

            return _outcome == ShutdownOutcome.Drained;
        }
    }

    internal long PendingReadbacksApplied { get; private set; }

    internal long PendingReadbacksRetried { get; private set; }

    private static long _reportedApplied;
    private static long _reportedRetried;

    private static long _reportedStalePieces;
    private static long _reportedPublishedPieces;

    internal long StalePiecesKept { get; private set; }

    public static string TakeAsyncReadbackReport() => FormattableString.Invariant(
        $"[PERF][ASYNC_READBACK] applied={Interlocked.Exchange(ref _reportedApplied, 0)} retried={Interlocked.Exchange(ref _reportedRetried, 0)} published_pieces={Interlocked.Exchange(ref _reportedPublishedPieces, 0)} stale_pieces={Interlocked.Exchange(ref _reportedStalePieces, 0)} eager_started={Interlocked.Exchange(ref _reportedEagerStarted, 0)} eager_used={Interlocked.Exchange(ref _reportedEagerUsed, 0)} eager_stale={Interlocked.Exchange(ref _reportedEagerStale, 0)} eager_muted={Interlocked.Exchange(ref _reportedEagerMuted, 0)} mapped_demand={Interlocked.Exchange(ref MappedDemandReadbacks, 0)} mapped_prefetch_used={Interlocked.Exchange(ref _reportedMappedWindowsConsumed, 0)}");

    private sealed record PendingDownload
    {
        public VulkanAsyncReadback? SharedQueue;
        public volatile FaultReadbackState FaultState;
        public Landing? Landing;
        public long Writes;
        public bool OfferWithdrawn;
        public bool SubmittedWindow;
        // Words outside of the window came along (IncludeShaderWords).
        public bool ShaderWords;
        public volatile bool NeedsQueue;
        public volatile Exception? Failure;
        public bool HandedOver; // A read-ahead that lands without a reader.
        public required VulkanAsyncReadback.Ticket Ticket { get; init; }
        public required List<DownloadPiece> Copies { get; init; }
        public required ulong[] WriteTicks { get; init; }
        public required ulong WindowBegin { get; init; }
        public required ulong WindowEnd { get; init; }
        public required ulong GuestAddress { get; init; }
        public required ulong Size { get; init; }
        public required bool IsWrite { get; init; }
        public bool Eager { get; init; }
        public ulong HotKey { get; init; }
        public required GuestMemoryProfile.ReadbackSource Source { get; init; }
        public required long Started { get; init; }
        // What other threads of the guest wait for in it (TryJoinFaultTransfer), under its own lock.
        public List<GuestSpan> Joined { get; } = [];
    }

    private PendingDownload? BeginReadMemoryOnGpu(ulong guestAddress, ulong size, bool isWrite, GuestMemoryProfile.ReadbackSource source,
        bool allowPending, bool markHot, bool waitForSlot, out bool slotsBusy, bool useEager = false)
    {
        slotsBusy = false;
        if (MeshDrawTrace.Enabled) MeshDrawTrace.Range("cpu-synchronize", guestAddress, size, $"write={isWrite} source={source}");
        using var readbackScope = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.BufferReadback);
        using var foreignRead = _device.Slabs.BeginForeignRead();
        var readbackStarted = GuestMemoryProfile.ReadbackDetailsEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (isWrite && !IsRegionRegistered(guestAddress, size))
        {
            return null;
        }

        LandReports();
        FinishHandedLandings(guestAddress, size);
        if (ReleaseUnstored(guestAddress & ~(ReadbackWindowBytes - 1))) NoteHotReadback(guestAddress, size);
        var buffer = _registry.GetBuffer(FindBuffer(guestAddress, size));
        var copies = CollectReadbackWindow(buffer, guestAddress, size, out var windowBegin, out var windowEnd);

        if (allowPending && TakeEagerReadback(guestAddress, size, source == GuestMemoryProfile.ReadbackSource.StoreDownload) is { } eager)
        {
            return eager with { GuestAddress = guestAddress, Size = size, IsWrite = isWrite, Source = source };
        }

        if (useEager && !isWrite && _eagerDownloads.Count != 0)
        {
            if (TryUseEagerReadback(guestAddress, size))
            {
                return null;
            }

            buffer = _registry.GetBuffer(FindBuffer(guestAddress, size));
            copies = CollectReadbackWindow(buffer, guestAddress, size, out windowBegin, out windowEnd);
        }

        if (markHot && copies.Count != 0)
        {
            NoteHotReadback(guestAddress, size, source == GuestMemoryProfile.ReadbackSource.StoreDownload);
        }

        // Demand takes a real eager ticket first. A private snapshot never lands in a background poll.
        if (useEager && !isWrite && _capturedWindow.Size != 0 && copies.Count == 1 && TryPublishCapturedWindow(copies[0]))
        {
            if (!_tracker.HasGpuDirtyPages(guestAddress, size))
            {
                RecordReadback(windowBegin, windowEnd, isWrite, copies, readbackStarted, source);
                return null;
            }
            copies = CollectReadbackWindow(guestAddress, size, out windowBegin, out windowEnd);
        }

        if (copies.Count != 0 && !buffer.IsMapped)
        {
            buffer.NoteReadback();
        }

        var demandCount = copies.Count;
        var streamRead = allowPending && demandCount != 0 &&
            source is GuestMemoryProfile.ReadbackSource.CommandMemoryRead or GuestMemoryProfile.ReadbackSource.ShaderResourceRead &&
            !KnownReadBack(guestAddress, size);

        // Leave a single mapped read on the queue eligible for direct access.
        if (source == GuestMemoryProfile.ReadbackSource.ShaderResourceRead && size == sizeof(uint) && demandCount != 0 &&
            (markHot || !GuestReadsAwaitOffQueue) && AsyncReadback is not null &&
            !(useEager && buffer.IsMapped && demandCount == 1 && copies[0].Size <= MaxMappedReadbackBytes))
            IncludeShaderWords(guestAddress, windowBegin, windowEnd, copies, allowPending, streamRead);

        var busy = false;
        if (copies.Count != 0 && allowPending && TryBeginDownloadAsync(copies, out var ticket, out var writeTicks, out busy, submitOnWait: true, streamRead))
        {
            foreach (var copy in copies)
            {
                copy.Buffer.RetainForeignRead();
            }

            return new PendingDownload
            {
                Ticket = ticket,
                Copies = copies,
                ShaderWords = copies.Count > demandCount,
                WriteTicks = writeTicks,
                WindowBegin = windowBegin,
                WindowEnd = windowEnd,
                GuestAddress = guestAddress,
                Size = size,
                IsWrite = isWrite,
                Source = source,
                Started = readbackStarted,
            };
        }

        if (busy && waitForSlot)
        {
            slotsBusy = true;
            return null;
        }

        if (copies.Count != 0)
        {
            Interlocked.Increment(ref ReadbacksSynchronous);
            for (;;)
            {
                DownloadBufferMemory(copies, useEager && !isWrite, demandCount);
                if (!_tracker.HasGpuDirtyPages(guestAddress, size)) break;
                copies = CollectReadbackWindow(guestAddress, size, out windowBegin, out windowEnd);
                demandCount = copies.Count;
                if (demandCount == 0) break;
            }
        }

        if (isWrite)
        {
            _tracker.MarkCpuDirtyPages(guestAddress, size, storeFollows: true);
        }

        RecordReadback(windowBegin, windowEnd, isWrite, copies, readbackStarted, source);
        return null;
    }

    private ulong _promotedBytes;
    private ulong _promotionCeiling = ulong.MaxValue;

    internal ulong MappedBudget { get; set; }

    internal ulong PromotedBytes => _promotedBytes;

    private long _mappedBuffers;

    public bool HasMappedBuffers => Volatile.Read(ref _mappedBuffers) != 0;

    private static bool IsPromoted(GpuBuffer buffer) => buffer.Usage == GpuBufferUsage.MappedDeviceLocal && buffer.IsMapped;

    internal bool AllocatesMappedBuffers { get; set; }

    private bool FitsMappedBudget(ulong size, ulong released = 0) =>
        AllocatesMappedBuffers && _promotedBytes - released + size <= Math.Min(MappedBudget, _promotionCeiling);

    private void NotePromotion(GpuBuffer buffer, bool atCreation = false)
    {
        if (IsPromoted(buffer))
        {
            if (atCreation)
            {
                MappedCreations.Increment();
                return;
            }

            Promotions.Increment();
            PromotedBufferBytes.Add((long)buffer.Size);
            return;
        }

        _promotionCeiling = _promotedBytes;
        PromotionsBudgetFull.Increment();
    }

    private readonly List<GuestSpan> _landedPages = [];

    private bool CompleteReadMemory(PendingDownload pending, bool consumed)
    {
        using var readbackScope = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.BufferReadback);
        using var gate = _reportGate.EnterScope();
        var readback = AsyncReadback ?? throw SubmissionScheduler.Fatal("The pending readback lost its queue.");
        try
        {
            // Publish earlier reports first. A guest may have copied already, but the pages stay
            // protected and only the surviving ranges update the shadow and return to the CPU.
            _ = _scheduler.RefreshCompletedTick();
            LandReports();
            var copies = pending.Copies;
            var landing = pending.Landing;
            // The parts of each piece that are still GPU-owned.
            var owned = new List<GuestSpan>[copies.Count];
            var published = 0;
            GuestSpan[] asked;
            lock (pending.Joined) asked = consumed ? [new GuestSpan(pending.GuestAddress, pending.Size), .. pending.Joined] : [.. pending.Joined];
            for (var index = 0; index < copies.Count; index++)
            {
                var copy = copies[index];
                if ((_relay.IsGpuQueueThread || pending.SubmittedWindow) && !IsPieceCurrent(pending, index) ||
                    landing is not null && (!landing.Copied || Volatile.Read(ref landing.Withdrawn[index])))
                    owned[index] = [];
                else if (landing is null)
                    owned[index] = LandingRanges(copy.Address, copy.Size, pending.Ticket.WaitTick, asked);
                else
                {
                    // No ownership change can pass a live claim. A new unreported writer can narrow
                    // what may be released, but a later join or report must never widen what was copied.
                    var reserved = landing.Ranges[index];
                    if (!MayLackStore(pending.Ticket.WaitTick, copy.Address, copy.Size)) owned[index] = reserved;
                    else
                    {
                        owned[index] = [];
                        foreach (var span in reserved)
                            owned[index].AddRange(LandingRanges(span.Address, span.Size, pending.Ticket.WaitTick, asked));
                    }
                }
                if (owned[index].Count != 0)
                {
                    published++;
                }
            }

            readback.Complete(pending.Ticket, published == 0 ? null : (index, bytes) =>
            {
                foreach (var span in owned[index])
                {
                    var part = bytes.Slice((int)(span.Address - copies[index].Address), (int)span.Size);
                    if (landing is not null) _storeDiff.NoteDownloaded(span.Address, part, landing.Prepared[index]);
                    else if (!TryWriteBacking(span.Address, part))
                    {
                        throw SubmissionScheduler.Fatal($"Could not write the required direct backing: addr=0x{span.Address:X16} size=0x{span.Size:X16}");
                    }
                }
            });
            // Not under a copy that was withdrawn half-way: its thread can still add to the list.
            if (landing is { Copied: true }) foreach (var pages in landing.Prepared) _storeDiff.ReturnPrepared(pages);
            var landed = owned.SelectMany(static spans => spans).ToList();
            using (WriteGpuModified())
            {
                foreach (var span in landed) _gpuModifiedRanges.Remove(span.Address, span.Size);
            }

            foreach (var span in landed) NoteWrittenBehindStores(span.Address, span.Size, pending.Ticket.WaitTick);

            _landedPages.Clear();
            foreach (var span in landed)
            {
                BumpGpuModifiedVersion(span.Address, span.Size);
                if (UnmodifiedPages(span.Address, span.Size) is { Size: not 0 } pages) _landedPages.Add(pages);
            }

            _tracker.ClearGpuDirtyPages(_landedPages);
            NoteReadBack(landed);

            var stale = copies.Count - published;
            if (pending.Eager)
            {
                if (_relay.IsGpuQueueThread) NoteEagerOutcome(pending.HotKey, stale != 0);
                else _landingNotes.Enqueue(() => NoteEagerOutcome(pending.HotKey, stale != 0));
            }

            if (stale != 0)
            {
                StalePiecesKept += stale;
                Interlocked.Add(ref _reportedStalePieces, stale);
            }

            Interlocked.Add(ref _reportedPublishedPieces, published);
            var clean = pending.IsWrite || pending.Source == GuestMemoryProfile.ReadbackSource.StoreDownload
                ? !_tracker.HasGpuDirtyPages(pending.GuestAddress, pending.Size)
                : !HasGpuDirtyBytes(pending.GuestAddress, pending.Size);
            if (!consumed)
            {
                if (pending.Eager && stale != 0)
                {
                    Interlocked.Increment(ref _reportedEagerStale);
                }

                return clean;
            }

            if (!clean)
            {
                PendingReadbacksRetried++;
                Interlocked.Increment(ref _reportedRetried);
                if (pending.Eager)
                {
                    Interlocked.Increment(ref _reportedEagerStale);
                }

                return false;
            }

            PendingReadbacksApplied++;
            Interlocked.Increment(ref _reportedApplied);
            if (pending.Eager)
            {
                EagerReadbacksUsed++;
                Interlocked.Increment(ref _reportedEagerUsed);
            }

            if (pending.IsWrite)
            {
                _tracker.MarkCpuDirtyPages(pending.GuestAddress, pending.Size, storeFollows: true);
            }

            RecordReadback(pending.WindowBegin, pending.WindowEnd, pending.IsWrite, copies, pending.Started, pending.Source);
            return true;
        }
        finally
        {
            if (pending.Landing is not null)
            {
                Volatile.Write(ref _landings[pending.Ticket.Slot.Index], null);
                _landingCount--;
            }
            foreach (var copy in pending.Copies)
            {
                copy.Buffer.ReleaseForeignRead();
            }
        }
    }

    // Whether a copy that holds the stores up to the tick can lack one to the range: a store through an address, recorded behind it, of which no scan has
    // told yet. Programs that store so go back to the same pages.
    private bool MayLackStore(ulong tick, ulong address, ulong size) => _faults.UnpublishedWriterTick > tick && _storeDiff.AnyTracked(address, size);

    // The bytes of the GPU in a range that guest memory may take from such a copy. A page that can lack a store stays with the GPU unless it is asked for.
    private List<GuestSpan> LandingRanges(ulong address, ulong size, ulong tick, GuestSpan[] asked)
    {
        List<GuestSpan> ranges;
        _gpuModifiedGate.EnterReadLock();
        try
        {
            ranges = _gpuModifiedRanges.GetOverlappingRanges(address, size);
        }
        finally
        {
            _gpuModifiedGate.ExitReadLock();
        }

        if (ranges.Count == 0 || !MayLackStore(tick, address, size)) return ranges;
        var landing = new AvlSpanSet();
        foreach (var range in ranges) landing.Add(range.Address, range.Size);
        _storeDiff.VisitTracked(address, size, page =>
        {
            if (!Array.Exists(asked, span => page < span.End && span.Address < page + StoreDiffUploads.PageBytes)) landing.Remove(page, StoreDiffUploads.PageBytes);
        });
        return landing.GetOverlappingRanges(address, size);
    }

    private bool IsPieceCurrent(PendingDownload pending, int index)
    {
        var copy = pending.Copies[index];
        if (pending.SubmittedWindow) return copy.Buffer.GpuWrites == pending.Writes;
        // Only the extra shader words lie outside the demand window.
        if ((copy.Address < pending.WindowBegin || copy.Address >= pending.WindowEnd) && !CanReadShaderWord(copy.Address, copy.Size)) return false;
        return copy.Buffer.LastReadbackWriteTickIn(copy.SourceOffset, copy.Size) == pending.WriteTicks[index] &&
               ReferenceEquals(FindOwner(copy.Address, copy.Size), copy.Buffer);
    }

    private static void RecordReadback(ulong windowBegin, ulong windowEnd, bool isWrite, List<DownloadPiece> copies, long started,
        GuestMemoryProfile.ReadbackSource source)
    {
        if (!GuestMemoryProfile.ReadbackDetailsEnabled)
        {
            return;
        }

        var downloadedBytes = 0UL;
        foreach (var copy in copies)
            downloadedBytes += copy.Size;
        GuestMemoryProfile.RecordBufferReadback(windowBegin, windowEnd - windowBegin, isWrite, downloadedBytes,
            System.Diagnostics.Stopwatch.GetTimestamp() - started, source);
    }

    // The GPU-modified ranges to download for a read of the range, widened to a window so
    // nearby CPU reads share one GPU drain.
    private List<DownloadPiece> CollectReadbackWindow(ulong guestAddress, ulong size, out ulong windowBegin, out ulong windowEnd) =>
        CollectReadbackWindow(_registry.GetBuffer(FindBuffer(guestAddress, size)), guestAddress, size, out windowBegin, out windowEnd);

    private List<DownloadPiece> CollectReadbackWindow(GpuBuffer buffer, ulong guestAddress, ulong size, out ulong windowBegin, out ulong windowEnd)
    {
        using var gate = _reportGate.EnterScope();
        const ulong windowSize = ReadbackWindowBytes;
        var bufferEnd = buffer.RangeEnd;
        windowBegin = Math.Max(guestAddress & ~(windowSize - 1), buffer.RangeBegin);
        windowEnd = Math.Min(Math.Max(windowBegin + windowSize, guestAddress + size), bufferEnd);

        var copies = new List<DownloadPiece>();
        _tracker.ForEachDownloadRange(
            windowBegin,
            windowEnd - windowBegin,
            clear: false,
            (address, bytes) => _tracker.ValidateGpuDirtyPages(_gpuModifiedRanges, address, bytes, "memory invalidation"),
            (address, bytes) =>
            {
                foreach (var range in _gpuModifiedRanges.GetOverlappingRanges(address, bytes))
                {
                    copies.Add(new DownloadPiece(buffer, buffer.Offset(range.Address), range.Address, range.Size));
                }
            });
        return copies;
    }

    // Dispatches often read the same field in separate records written together. Remember missed
    // addresses on the GPU queue, never their contents or owners. A first miss only trains the list.
    private readonly ulong[] _shaderWords = new ulong[256];
    private uint _nextShaderWord;

    private void IncludeShaderWords(ulong address, ulong windowBegin, ulong windowEnd, List<DownloadPiece> copies, bool pending, bool streamRead)
    {
        if ((address & (sizeof(uint) - 1)) != 0) return;
        if (!_shaderWords.AsSpan().Contains(address))
        {
            _shaderWords[_nextShaderWord++ % _shaderWords.Length] = address;
            return;
        }

        // Limit the extra copies to writers the demand already waits for on this route.
        var through = pending ? _scheduler.CompletedTick : 0;
        if (!pending || streamRead) through = Math.Max(through, _faults.UnpublishedWriterTick);
        var bytes = 0UL;
        foreach (var copy in copies)
        {
            var tick = copy.Buffer.LastReadbackWriteTickIn(copy.SourceOffset, copy.Size);
            if (tick == 0) return;
            through = Math.Max(through, tick);
            bytes += copy.Size;
        }
        if (through < _faults.UnpublishedWriterTick || bytes + (ulong)_shaderWords.Length * StoredBlockBytes > AsyncReadbackLimit) return;

        foreach (var word in _shaderWords)
        {
            if (word == 0 || ((word ^ address) & (TrackerLayout.PageBytes - 1)) != 0 ||
                (word >= windowBegin && word < windowEnd) || !_gpuModifiedRanges.PublishedContains(word, sizeof(uint))) continue;

            // Neighbouring fields can come too only when the GPU owns every byte.
            var start = word & ~(StoredBlockBytes - 1);
            var size = StoredBlockBytes;
            if (!_gpuModifiedRanges.PublishedContains(start, size)) (start, size) = (word, sizeof(uint));
            if (FindOwner(start, size) is not { } owner) continue;
            var offset = owner.Offset(start);
            var writer = owner.LastReadbackWriteTickIn(offset, size);
            if (writer != 0 && writer <= through && CanReadShaderWord(start, size)) copies.Add(new(owner, offset, start, size));
        }
    }

    private bool CanReadShaderWord(ulong address, ulong size)
    {
        // A guest fault can take an eager ticket out of the read-ahead list before it lands.
        foreach (var pending in _landings)
            if (pending is not null && address < pending.WindowEnd && pending.WindowBegin < address + size) return false;

        return _beingBound.Count == 0 && _tracker.HasGpuDirtyPages(address, size) &&
            !IsGuestMemoryBehind(address, size) && _backing.IsBackedRange(address, size);
    }

    private void CollectDirtyPieces(GpuBuffer buffer, List<DownloadPiece> copies, string operation)
    {
        using var gate = _reportGate.EnterScope();
        _tracker.ForEachDownloadRange(
            buffer.RangeBegin,
            buffer.RangeSize,
            clear: false,
            (address, bytes) => _tracker.ValidateGpuDirtyPages(_gpuModifiedRanges, address, bytes, operation),
            (address, bytes) =>
            {
                foreach (var range in _gpuModifiedRanges.GetOverlappingRanges(address, bytes))
                {
                    copies.Add(new DownloadPiece(buffer, buffer.Offset(range.Address), range.Address, range.Size));
                }
            });
    }

    private void ReleaseDownloaded(ResourceSlotIdentifier bufferIdentifier)
    {
        // The fence wait may have run a publication that replaced or wrote the owner.
        var buffer = _registry.TryGetRegisteredBuffer(bufferIdentifier);
        if (buffer == null || _gpuModifiedRanges.PublishedOverlaps(buffer.RangeBegin, buffer.RangeSize)) return;
        _tracker.ClearGpuDirtyPages(buffer.RangeBegin, buffer.RangeSize);

        _tracker.UntrackMemory(buffer.RangeBegin, buffer.RangeSize);
        _storeDiff.DropShadows(buffer.RangeBegin, buffer.RangeSize);
        Unregister(bufferIdentifier);
        CompleteRetirementAfterSubmittedWork(bufferIdentifier);
    }

    private void WriteDataBuffer(GpuBuffer buffer, ulong address, ReadOnlySpan<byte> source, bool alsoInGuestMemory = false)
    {
        var staging = _stageCapacity.Request((ulong)source.Length);
        while (!source.IsEmpty)
        {
            var chunk = (int)Math.Min((ulong)source.Length, staging.Size);
            var offset = staging.Copy(source[..chunk], 4);
            buffer.CopyFrom(_scheduler.Current, staging, offset, buffer.Offset(address), (ulong)chunk, AccessFlags.HostWriteBit, alsoInGuestMemory: alsoInGuestMemory);
            source = source[chunk..];
            address += (ulong)chunk;
        }
    }

    internal void ForEachBufferOver(ulong address, ulong size, Action<GpuBuffer, ulong, ulong> visit)
    {
        var end = address + size;
        for (var index = _registry.FindFirstOverlappingIndex(address); index < _registry.RegisteredCount && _registry.GetRegisteredAddress(index) < end; index++)
        {
            var buffer = _registry.GetBuffer(_registry.GetRegisteredIdentifier(index));
            var (first, last) = (Math.Max(buffer.RangeBegin, address), Math.Min(buffer.RangeEnd, end));
            if (first < last) visit(buffer, first, last - first);
        }
    }

    // Bytes that guest memory takes later go into the buffers over the range.
    internal void OverlayBuffers(ulong address, ReadOnlySpan<byte> bytes)
    {
        var end = address + (ulong)bytes.Length;
        for (var index = _registry.FindFirstOverlappingIndex(address); index < _registry.RegisteredCount && _registry.GetRegisteredAddress(index) < end; index++)
        {
            var buffer = _registry.GetBuffer(_registry.GetRegisteredIdentifier(index));
            var (first, last) = (Math.Max(buffer.RangeBegin, address), Math.Min(buffer.RangeEnd, end));
            if (first >= last) continue;
            WriteDataBuffer(buffer, first, bytes[(int)(first - address)..(int)(last - address)]);
            UploadsRecorded++;
        }
    }

    private void Register(ResourceSlotIdentifier bufferIdentifier) => UpdateRegistration(bufferIdentifier, insert: true);

    private void Unregister(ResourceSlotIdentifier bufferIdentifier) => UpdateRegistration(bufferIdentifier, insert: false);

    private void UpdateRegistration(ResourceSlotIdentifier bufferIdentifier, bool insert)
    {
        var buffer = _registry.GetBuffer(bufferIdentifier);
        if (!PageOwnerTable.TryGetPageRange(buffer.RangeBegin, buffer.RangeSize, out var first, out var lastExclusive))
        {
            throw SubmissionScheduler.Fatal("The buffer is outside the page table.");
        }

        var sizePages = lastExclusive - first;
        if (IsPromoted(buffer))
        {
            _promotedBytes = insert ? _promotedBytes + buffer.Size : _promotedBytes - buffer.Size;
            Interlocked.Add(ref PromotedLiveBytes, insert ? (long)buffer.Size : -(long)buffer.Size);
        }

        if (buffer.IsMapped)
        {
            Interlocked.Add(ref _mappedBuffers, insert ? 1 : -1);
        }

        if (buffer.RangeSize >= LargeBufferSize)
        {
            _largeBuffers += insert ? 1 : -1;
        }

        if (GuestGpuMemoryHook.Traces(buffer.RangeBegin, buffer.RangeSize))
            GuestGpuMemoryHook.Trace(buffer.RangeBegin, buffer.RangeSize,
                $"device-address-registration insert={insert} buffer={bufferIdentifier} submission_tick={_scheduler.CurrentTick} collection_tick={_retirementPolicy.CurrentTick}");
        _tracker.UnreadPages?.Forget(buffer.RangeBegin, buffer.RangeSize);
        if (insert)
        {
            _bufferPages.Set(buffer.RangeBegin, buffer.RangeSize, covered: true);
            _tracker.NoteCovered(buffer.RangeBegin, buffer.RangeSize);
            _faults.NoteBuffer(buffer.RangeBegin, buffer.RangeSize);
            lock (_reportGate) _registry.RegisterBuffer(bufferIdentifier, _retirementPolicy.CurrentTick);
            buffer.CacheIdentifier = bufferIdentifier;
            NoteRegisteredAhead(buffer);
            _registrationGeneration++;
            if (_newOwners.Count == MaxNewOwners) _newOwners.RemoveRange(0, MaxNewOwners / 2);
            _newOwners.Add(new GuestSpan(buffer.RangeBegin, buffer.RangeSize));
            if (_sparseTable is null && !_denseTableCleared)
            {
                // A dense table's memory starts with whatever it held: it is zeroed before its first entry, so a page no
                // buffer covers reads as missing.
                _bdaPageTable.Fill(0, BdaPageTableSize, 0);
                _denseTableCleared = true;
            }

            _sparseTable?.Cover(first * sizeof(ulong), sizePages * sizeof(ulong));
            var addresses = new ulong[sizePages];
            for (ulong page = 0; page < sizePages; page++)
            {
                addresses[page] = buffer.DeviceAddressOf(buffer.RangeBegin + (page << CachingPageBits));
            }

            WriteDataBuffer(_bdaPageTable, first * sizeof(ulong), MemoryMarshal.AsBytes<ulong>(addresses));
        }
        else
        {
            _bufferPages.Set(buffer.RangeBegin, buffer.RangeSize, covered: false);
            using (_reportGate.EnterScope())
            {
                WithdrawLandings(buffer.RangeBegin, buffer.RangeSize, wait: false);
                _registry.BeginRetirement(bufferIdentifier);
            }
            buffer.CacheIdentifier = ResourceSlotIdentifier.Invalid;
            NoteUnregisteredAhead(buffer);
            _unregistrations++;
            _bdaPageTable.Fill(first * sizeof(ulong), sizePages * sizeof(ulong), 0);
        }
    }

    private void TouchBuffer(GpuBuffer buffer)
    {
        var identifier = _registry.FindContainingBuffer(buffer.RangeBegin, buffer.RangeSize);
        if (identifier.IsValid && ReferenceEquals(_registry.GetBuffer(identifier), buffer))
        {
            TouchBuffer(identifier);
        }
    }

    private void TouchBuffer(ResourceSlotIdentifier identifier)
    {
        if (_device.Residency is not null) _registry.GetBuffer(identifier).TouchResidency();
        _registry.MarkBufferUsed(identifier, _retirementPolicy.CurrentTick);
    }

    private void DeleteBuffer(ResourceSlotIdentifier bufferIdentifier)
    {
        if (_registry.TryGetRegisteredBuffer(bufferIdentifier) == null)
        {
            return;
        }

        Unregister(bufferIdentifier);
        CompleteRetirementAfterSubmittedWork(bufferIdentifier);
    }

    private long _unregistrations;
    private bool _denseTableCleared;
    private int _preparationsOpen;
    private readonly List<Action> _retireAfterPreparation = [];

    // Changes whenever an owner is unregistered. A binding made before a change may name a retired owner.
    internal long OwnerGeneration => _unregistrations;

    // A draw or dispatch being prepared can still name an owner unregistered during its own preparation, and a wait
    // inside the preparation can complete the tick a retirement was queued on. Such retirements are queued when the
    // preparation closes, behind everything it recorded.
    internal void BeginPreparation() => _preparationsOpen++;

    internal void EndPreparation()
    {
        if (--_preparationsOpen != 0 || _retireAfterPreparation.Count == 0)
        {
            return;
        }

        var retired = _retireAfterPreparation.ToArray();
        _retireAfterPreparation.Clear();
        foreach (var retirement in retired)
        {
            QueueResourceRetirement(retirement);
        }
    }

    // Unregistering clears the buffer's page-table entries only for work recorded from now
    // on. Work already recorded or in flight can still reach it through its device address
    // (an async readback waits only for its last recorded writer), so it is destroyed once
    // that work completes.
    private void CompleteRetirementAfterSubmittedWork(ResourceSlotIdentifier bufferIdentifier) =>
        QueueResourceRetirement(() => _registry.CompleteRetirement(bufferIdentifier));

    // Prepared buffer and image descriptors can both survive a wait before they are committed.
    internal void QueueResourceRetirement(Action retirement)
    {
        if (_preparationsOpen != 0)
        {
            _retireAfterPreparation.Add(retirement);
            return;
        }

        if (_scheduler.Active)
        {
            _scheduler.QueueCompletionAction(retirement);
        }
        else
        {
            retirement();
        }
    }

    // Set when a second queue can copy readbacks; null keeps every readback on the main queue.
    internal VulkanAsyncReadback? AsyncReadback { get; set; }

    private const ulong AsyncReadbackLimit = 64UL << 20;

    // Packs pieces into the download ring, waits for the copy, then writes each through the backing alias.
    private void DownloadBufferMemory(List<DownloadPiece> copies, bool allowMappedRead = false, int demandCount = int.MaxValue)
    {
        for (;;)
        {
            var retry = new List<DownloadPiece>();
            if (!TryDownloadAsync(copies, retry, allowMappedRead, demandCount))
            {
                if (copies.Count > demandCount) copies.RemoveRange(demandCount, copies.Count - demandCount);
                DownloadOnMainQueue(copies, retry);
            }
            if (retry.Count == 0) return;
            copies = retry;
            demandCount = copies.Count;
        }
    }

    private void DownloadOnMainQueue(List<DownloadPiece> copies, List<DownloadPiece> retry)
    {
        var batch = new List<PlannedDownload>();
        ulong required = 0;
        foreach (var copy in copies) required = Math.Min(64 * MiB, required + Math.Min(copy.Size, 64 * MiB));
        _downloadCapacity.Request(required);
        var planner = new BufferDownloadBatchPlanner(_download.Size);
        foreach (var piece in copies)
        {
            if (MeshDrawTrace.Enabled) MeshDrawTrace.Range("buffer-download-planned", piece.Address, piece.Size, $"sourceOffset=0x{piece.SourceOffset:X}");
            var copy = piece;
            while (copy.Size != 0)
            {
                var placement = planner.Append(copy.SourceOffset, copy.Size, copy.Buffer.Size);
                batch.Add(new PlannedDownload(copy.Buffer, copy.Address, placement,
                    copy.Buffer.LastReadbackWriteTickIn(copy.SourceOffset, placement.DataSize)));
                copy = copy with
                {
                    SourceOffset = copy.SourceOffset + placement.DataSize,
                    Address = copy.Address + placement.DataSize,
                    Size = copy.Size - placement.DataSize,
                };
                if (planner.IsFull)
                {
                    FlushDownloads(batch, planner.PackedSize, retry);
                    planner.Reset();
                }
            }
        }

        if (batch.Count != 0)
        {
            FlushDownloads(batch, planner.PackedSize, retry);
        }
    }

    private static long _reportedKnownApplied;
    private static long _reportedKnownUnbacked;

    private static readonly ThreadCounter SweptPages = new();
    private static readonly ThreadCounter SweptPagesInHandleWindows = new();
    private const ulong HandleWindowBytes = 16 * MiB;
    private readonly List<ulong> _handleWindows = [];

    public static string TakeDirtyTrackingReport() => GuestPageTracker.TakeDirtyTrackingReport() + " unread_pages=" + UnreadPageRule.TakeReport() + FormattableString.Invariant(
        $" swept_pages={SweptPages.Take()} pages_in_handle_windows={SweptPagesInHandleWindows.Take()} stream_copies={StreamCopyShares.Copies.Take()} stream_shared={StreamCopyShares.Shared.Take()}");

    public void NoteDeviceAddressWindow(ulong handleBase)
    {
        if (handleBase != 0 && _handleWindows.Count < 64)
        {
            _handleWindows.Add(handleBase);
        }
    }

    private void CountSweptPages(ulong runAddress, ulong runSize)
    {
        SweptPages.Add((long)(runSize / TrackerLayout.PageBytes));
        if (_handleWindows.Count == 0)
        {
            return;
        }

        var runEnd = runAddress + runSize;
        var covered = 0UL;
        var cursor = runAddress;
        foreach (var window in _handleWindows)
        {
            var start = Math.Max(window, cursor);
            var end = Math.Min(window + HandleWindowBytes, runEnd);
            if (start < end)
            {
                covered += end - start;
                cursor = end;
            }
        }

        SweptPagesInHandleWindows.Add((long)(covered / TrackerLayout.PageBytes));
    }

    public static string TakeKnownContentsReport() => FormattableString.Invariant(
        $"[PERF][KNOWN_GPU] applied={Interlocked.Exchange(ref _reportedKnownApplied, 0)} unbacked={Interlocked.Exchange(ref _reportedKnownUnbacked, 0)}");

    public void NoteKnownGpuContents(ulong address, ReadOnlySpan<uint> words)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("known contents");
        }

        var size = (ulong)words.Length * sizeof(uint);
        if (size == 0 || FindOwner(address, size) is not { } owner || !_gpuModifiedRanges.PublishedContains(address, size))
            return;

        var writes = owner.GpuWrites;
        // The command processor can forward its prediction. Guest memory takes it only after
        // this dispatch completes, while the same writer still owns every predicted byte.
        var payload = words.ToArray();
        _scheduler.QueueMemoryPublication(() =>
        {
            using var gate = _reportGate.EnterScope();
            if (!ReferenceEquals(owner, FindOwner(address, size)) || owner.GpuWrites != writes ||
                !_gpuModifiedRanges.PublishedContains(address, size))
                return;

            if (!TryWriteBacking(address, MemoryMarshal.AsBytes(payload.AsSpan())))
            {
                Interlocked.Increment(ref _reportedKnownUnbacked);
                return;
            }

            HostWrites.Note(address, size);
            using (WriteGpuModified())
                _gpuModifiedRanges.Remove(address, size);
            BumpGpuModifiedVersion(address, size);
            ClearGpuDirtyPagesOfRemovedRange(address, size);
            Interlocked.Increment(ref _reportedKnownApplied);
        });
    }

    // The write of the GPU noted last fills the range with the word. order: for a write that came before images were written.
    public void NoteGpuFill(ulong address, ulong size, uint value, long? order = null) =>
        FindOwner(address, size)?.Fills.Add(address, size, value, _scheduler.CurrentTick, order ?? CachedImage.CurrentGpuWriteSequence);

    // Guest memory lacks stores that the buffer holds, or has yet to take older bytes.
    private bool IsGuestMemoryBehind(ulong address, ulong size) => _storeDiff.AnyTracked(address, size) ||
        HasGuestPublication?.Invoke(address, size) == true || ImageCache?.AwaitsGuestWrites(address, size) == true;

    // A title clears the metadata of a surface on the GPU and uses the surface next. What it cleared is known, so the use need not wait for the GPU.
    private bool TryLandFills(ulong address, ulong size)
    {
        LandReports();
        if (FindOwner(address, size) is not { } owner || IsGuestMemoryBehind(address, size)) return false;
        using var gate = _reportGate.EnterScope();
        foreach (var span in _gpuModifiedRanges.GetOverlappingRanges(address, size))
        {
            var last = Math.Min(span.End, address + size);
            for (var next = Math.Max(span.Address, address); next < last;)
            {
                if (!owner.Fills.TryGet(next, out var end, out var value, behind: _faults.UnpublishedWriterTick)) return false;
                var length = Math.Min(end, last) - next;
                if (((next | length) & 3) != 0 || !TryWriteFillToBacking(next, length, value)) return false;
                using (WriteGpuModified())
                    _gpuModifiedRanges.Remove(next, length);
                BumpGpuModifiedVersion(next, length);
                ClearGpuDirtyPagesOfRemovedRange(next, length);
                next += length;
            }
        }

        return true;
    }

    // A store the command stream computed, over GPU-dirty pages: the GPU copy takes it behind the earlier GPU work
    // and the guest backing takes it as well, so its bytes leave GPU ownership while the bytes around them keep theirs.
    public bool TryWriteOverGpuBytes(ulong guestAddress, ReadOnlySpan<byte> data)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("kernel store");
        }

        var size = (ulong)data.Length;
        if (guestAddress == 0 || size == 0 || ((guestAddress | size) & 3) != 0 || size > ulong.MaxValue - guestAddress)
        {
            return false;
        }

        CompleteGuestPublications?.Invoke(guestAddress, size, PublicationAccess.Write);
        using var managedWriteClaim = ReserveGpuWrite(guestAddress, size);
        if (RequireImageCache().MayHaveImageBytes(guestAddress, size))
        {
            // What an image owns goes to guest memory in front of the store. One that owns nothing here reads the bytes again.
            var region = RequireImageCache().QueryRegion(guestAddress, size);
            if (region.GpuImageBytes) return false;
            if (region.ImageBytes) RequireImageCache().InvalidateMemory(guestAddress, size);
        }

        var (destination, _) = ObtainBuffer(guestAddress, size, isWritten: true, alsoInGuestMemory: true);
        WriteDataBuffer(destination, guestAddress, data, alsoInGuestMemory: true);
        // The store can be a label, which tells the guest that the work in front of it has run. While no scan has told of all stores
        // through device addresses in that work, a readback that shows the label has to hold them. A publication lands behind its work.
        var writer = _faults.UnpublishedWriterTick;
        if (_scheduler.PublishingTick is not 0 and var publishing) writer = Math.Min(writer, publishing);
        if (writer != 0) destination.HoldReadbacks(destination.Offset(guestAddress), size, writer);
        RequireImageCache().NoteStoreIntoBacking(guestAddress, size);
        if (!TryWriteBacking(guestAddress, data))
        {
            throw SubmissionScheduler.Fatal($"Could not write the required direct backing: addr=0x{guestAddress:X16} size=0x{size:X16}");
        }

        using (WriteGpuModified())
        {
            _gpuModifiedRanges.Remove(guestAddress, size);
        }

        NoteWrittenBehindStores(guestAddress, size);
        BumpGpuModifiedVersion(guestAddress, size);
        ClearGpuDirtyPagesOfRemovedRange(guestAddress, size);
        NoteReadBack(guestAddress, size);
        return true;
    }

    // The GPU-modified spans over the range, cut to it, with the buffer that owns each; false when one has no single owner.
    private bool TryCollectGpuModifiedSpans(ulong guestAddress, ulong size, out List<GuestSpan> spans, out GpuBuffer[] owners)
    {
        var end = guestAddress + size;
        lock (_reportGate) spans = _gpuModifiedRanges.GetOverlappingRanges(guestAddress, size);
        owners = new GpuBuffer[spans.Count];
        for (var index = 0; index < spans.Count; index++)
        {
            var begin = Math.Max(spans[index].Address, guestAddress);
            var finish = Math.Min(spans[index].Address + spans[index].Size, end);
            spans[index] = new GuestSpan(begin, finish - begin);
            if (FindOwner(begin, finish - begin) is not { } owner)
            {
                return false;
            }

            owners[index] = owner;
        }

        return true;
    }

    // Whether every GPU-modified byte over the range was last written in a submission before the given tick.
    public bool GpuBytesWrittenBefore(ulong guestAddress, ulong size, ulong tick)
    {
        if (!TryCollectGpuModifiedSpans(guestAddress, size, out var spans, out var owners))
        {
            return false;
        }

        for (var index = 0; index < spans.Count; index++)
        {
            if (owners[index].LastGpuOnlyWriteTickIn(owners[index].Offset(spans[index].Address), spans[index].Size) >= tick)
            {
                return false;
            }
        }

        return true;
    }

    // An image readback over bytes a buffer wrote before the image's last write (GpuBytesWrittenBefore): the staging takes
    // the buffer's bytes, the image's bytes are copied over them after this, and the buffer gives the range up to the
    // readback. Guest memory then ends as after the buffer's download followed by the image's. False, with nothing
    // recorded, when a GPU-modified byte has no single owning buffer.
    internal bool TakeGpuBytesIntoReadback(ulong guestAddress, ulong size, GpuBuffer staging, ulong stagingOffset)
    {
        using var gate = _reportGate.EnterScope();
        if (!TryCollectGpuModifiedSpans(guestAddress, size, out var spans, out var owners))
        {
            return false;
        }

        if (spans.Count == 0)
        {
            return true;
        }

        for (var index = 0; index < spans.Count; index++)
        {
            var span = spans[index];
            staging.CopyFrom(_scheduler.Current, owners[index], owners[index].Offset(span.Address), stagingOffset + (span.Address - guestAddress), span.Size);
        }

        WithdrawLandings(guestAddress, size);
        using (WriteGpuModified())
        {
            _gpuModifiedRanges.Remove(guestAddress, size);
        }

        BumpGpuModifiedVersion(guestAddress, size);
        ClearGpuDirtyPagesOfRemovedRange(guestAddress, size);
        NoteBufferDiffers(guestAddress, size);
        return true;
    }

    public static long ReadbacksStarted;
    public static long ReadbacksNoWriter;
    public static long ReadbacksTooLarge;
    public static long ReadbacksBusy;
    public static long ReadbacksSlotWaits;
    public static long ReadbacksSynchronous;
    public static readonly ThreadCounter Promotions = new();
    public static readonly ThreadCounter PromotedBufferBytes = new();
    public static readonly ThreadCounter PromotionsBudgetFull = new();
    public static readonly ThreadCounter LargeBufferTrims = new();
    public static readonly ThreadCounter MappedCreations = new();
    public static long PromotedLiveBytes;
    public static readonly ThreadCounter RelayHopBegin = new();
    public static readonly ThreadCounter RelayHopBeginTicks = new();
    public static readonly ThreadCounter RelayHopComplete = new();
    public static readonly ThreadCounter RelayHopCompleteTicks = new();
    public static readonly ThreadCounter GuestReadbacks = new();
    public static readonly ThreadCounter GuestReadbackQueueTicks = new();
    public static readonly ThreadCounter GuestReadbackBeginTicks = new();
    public static readonly ThreadCounter GuestReadbackGpuWaitTicks = new();
    public static readonly ThreadCounter GuestReadbacksBehind = new();
    public static readonly ThreadCounter GuestReadbackTicksBehind = new();
    public static readonly ThreadCounter[] GuestReadbackFrameAge = [new(), new(), new(), new()];

    public FrameTickLedger FrameTicks { get; } = new();

    public static readonly ThreadCounter WriterHeldReads = new();
    public static readonly ThreadCounter WriterHeldTicks = new();
    public static readonly ThreadCounter WriterSubmittedByRead = new();
    public static readonly ThreadCounter WriterAgeTicks = new();
    public static readonly ThreadCounter WriterSinceSubmitTicks = new();
    public static readonly ThreadCounter WriterTimedReads = new();

    private void NoteGuestReadback(PendingDownload pending, ulong completedAtBegin, long frameAtBegin, long queueTicks, long beginTicks, long gpuWaitTicks, long beginStarted)
    {
        var waitTick = 0UL;
        foreach (var tick in pending.WriteTicks)
        {
            waitTick = Math.Max(waitTick, tick);
        }

        var reservedAt = _scheduler.ReservedAt(waitTick);
        var submittedAt = _scheduler.SubmittedAt(waitTick);
        if (reservedAt != 0 && submittedAt != 0)
        {
            var done = System.Diagnostics.Stopwatch.GetTimestamp();
            WriterTimedReads.Increment();
            WriterAgeTicks.Add(beginStarted - reservedAt);
            WriterSinceSubmitTicks.Add(done - Math.Max(submittedAt, beginStarted));
            if (submittedAt > reservedAt)
            {
                WriterHeldReads.Increment();
                WriterHeldTicks.Add(submittedAt - reservedAt);
            }

            if (submittedAt >= beginStarted)
            {
                WriterSubmittedByRead.Increment();
            }
        }

        GuestReadbacks.Increment();
        GuestReadbackQueueTicks.Add(queueTicks);
        GuestReadbackBeginTicks.Add(beginTicks);
        GuestReadbackGpuWaitTicks.Add(gpuWaitTicks);
        if (waitTick > completedAtBegin)
        {
            GuestReadbacksBehind.Increment();
            GuestReadbackTicksBehind.Add((long)(waitTick - completedAtBegin));
        }

        var age = frameAtBegin - FrameTicks.FrameOf(waitTick);
        GuestReadbackFrameAge[(int)Math.Clamp(age, 0, GuestReadbackFrameAge.Length - 1)].Increment();
    }

    private bool TryBeginDownloadAsync(List<DownloadPiece> copies, out VulkanAsyncReadback.Ticket ticket, out ulong[] writeTicks,
        out bool busy, bool submitOnWait = false, bool streamRead = false)
    {
        ticket = null!;
        writeTicks = [];
        busy = false;
        if (AsyncReadback is not { } readback || copies.Count == 0)
        {
            return false;
        }

        // The stream reads in order what the GPU has stored to. A thread of the guest has seen a label behind the stores it reads.
        var waitTick = Math.Max(_scheduler.CompletedTick, streamRead ? _faults.UnpublishedWriterTick : 0);
        var total = 0UL;
        var ticks = new ulong[copies.Count];
        for (var index = 0; index < copies.Count; index++)
        {
            var written = copies[index].Buffer.LastReadbackWriteTickIn(copies[index].SourceOffset, copies[index].Size);
            if (written == 0)
            {
                Interlocked.Increment(ref ReadbacksNoWriter);
                return false;
            }

            ticks[index] = written;
            waitTick = Math.Max(waitTick, written);
            total += copies[index].Size;
        }

        if (total > AsyncReadbackLimit)
        {
            Interlocked.Increment(ref ReadbacksTooLarge);
            return false;
        }

        _scheduler.HandOff(waitTick);
        var pieces = new ReadbackPiece[copies.Count];
        for (var index = 0; index < pieces.Length; index++)
        {
            pieces[index] = new ReadbackPiece(copies[index].Buffer, copies[index].SourceOffset, copies[index].Size);
        }

        if (!readback.TryBegin(pieces, waitTick, out var started, submitOnWait) || started is null)
        {
            Interlocked.Increment(ref ReadbacksBusy);
            busy = true;
            return false;
        }

        Interlocked.Increment(ref ReadbacksStarted);

        ticket = started;
        writeTicks = ticks;
        return true;
    }

    // Copies the pieces on the readback queue after only the tick that last wrote their
    // buffers, instead of appending the copy to the main queue and draining all of it.
    private bool TryDownloadAsync(List<DownloadPiece> copies, List<DownloadPiece> retry, bool allowMappedRead, int demandCount)
    {
        if (AsyncReadback is not { } readback || copies.Count == 0)
        {
            return false;
        }

        var waitTick = _faults.UnpublishedWriterTick;
        var total = 0UL;
        var writers = new ulong[copies.Count];
        for (var index = 0; index < copies.Count; index++)
        {
            var copy = copies[index];
            var written = copy.Buffer.LastReadbackWriteTickIn(copy.SourceOffset, copy.Size);
            // A GPU-modified range with no recorded writer: keep the conservative path.
            if (written == 0)
            {
                return false;
            }

            writers[index] = written;
            waitTick = Math.Max(waitTick, written);
            total += copy.Size;
        }

        if (total > AsyncReadbackLimit)
        {
            return false;
        }

        // The last writer is still in the buffer being recorded; submit it (without
        // waiting) so the readback queue has a signal to wait for.
        if (waitTick >= _scheduler.CurrentTick)
        {
            allowMappedRead &= total <= MaxWaitingMappedReadbackBytes;
            _scheduler.Flush();
        }
        else
        {
            _scheduler.EnsureSubmitted(waitTick);
        }

        if (allowMappedRead && copies.Count == 1 && total <= MaxMappedReadbackBytes)
        {
            var copy = copies[0];
            var tail = _scheduler.CurrentTick - 1;
            // Ended guest recordings make device writes available to the host. Acquire the entire submitted tail
            // before touching its coherent mapping. Only block for the same writer the transfer would wait for.
            if (copy.Buffer.IsMapped && copy.Buffer.IsCoherent && !_faults.HasUnpublishedWrites &&
                _scheduler.Timeline.LastSubmittedTick == tail && (tail == waitTick || _scheduler.CompletedTick >= tail) &&
                copy.Buffer.LastGpuWriteTick <= tail && ReferenceEquals(FindOwner(copy.Address, copy.Size), copy.Buffer) &&
                readback.TryAcquireHostRead(tail, wait: total <= MaxWaitingMappedReadbackBytes))
            {
                Interlocked.Increment(ref MappedDemandReadbacks);
                PublishCurrentDownload(copy.Buffer, copy.Address, writers[0], copy.Buffer.MappedRange(copy.SourceOffset, (int)copy.Size), retry);
                return true;
            }
        }

        var pieces = new ReadbackPiece[copies.Count];
        for (var index = 0; index < pieces.Length; index++)
        {
            pieces[index] = new ReadbackPiece(copies[index].Buffer, copies[index].SourceOffset, copies[index].Size);
        }

        readback.Read(pieces, waitTick, (index, bytes) =>
        {
            var copy = copies[index];
            // An optional copy that went stale must not make the demand wait for its replacement.
            if (index < demandCount) PublishCurrentDownload(copy.Buffer, copy.Address, writers[index], bytes, retry);
            else if (CanReadShaderWord(copy.Address, copy.Size)) _ = TryPublishCurrentDownload(copy.Buffer, copy.Address, writers[index], bytes);
        });
        return true;
    }

    // Finish can run a memory publication that records a new writer in the next tick or
    // gives part of this range to the CPU. Retry only the bytes still owned by a GPU buffer.
    private void PublishCurrentDownload(GpuBuffer buffer, ulong address, ulong writer, ReadOnlySpan<byte> bytes, List<DownloadPiece> retry)
    {
        if (TryPublishCurrentDownload(buffer, address, writer, bytes)) return;
        List<GuestSpan> remaining;
        lock (_reportGate) remaining = _gpuModifiedRanges.GetOverlappingRanges(address, (ulong)bytes.Length);
        foreach (var span in remaining)
        {
            var current = _registry.GetBuffer(FindBuffer(span.Address, span.Size));
            retry.Add(new DownloadPiece(current, current.Offset(span.Address), span.Address, span.Size));
        }
    }

    private bool TryPublishCurrentDownload(GpuBuffer buffer, ulong address, ulong writer, ReadOnlySpan<byte> bytes)
    {
        var size = (ulong)bytes.Length;
        using var gate = _reportGate.EnterScope();
        if (ReferenceEquals(FindOwner(address, size), buffer) && _gpuModifiedRanges.PublishedContains(address, size) &&
            buffer.LastReadbackWriteTickIn(buffer.Offset(address), size) == writer)
        {
            if (!TryWriteBacking(address, bytes))
            {
                throw SubmissionScheduler.Fatal($"Could not write the required direct backing: addr=0x{address:X16} size=0x{size:X16}");
            }

            using (WriteGpuModified())
                _gpuModifiedRanges.Remove(address, size);
            BumpGpuModifiedVersion(address, size);
            ClearGpuDirtyPagesOfRemovedRange(address, size);
            return true;
        }

        return false;
    }

    private void FlushDownloads(List<PlannedDownload> batch, ulong packedSize, List<DownloadPiece> retry)
    {
        var download = _download;
        if (!download.TryMap(packedSize, out var baseOffset, BufferDownloadBatchPlanner.Alignment))
        {
            throw SubmissionScheduler.Fatal("The download ring could not map the batch.");
        }

        foreach (var copy in batch)
        {
            var placement = copy.Placement;
            download.CopyFrom(
                _scheduler.Current, copy.Buffer, placement.SourceOffset, baseOffset + placement.DestinationOffset, placement.TransferSize,
                AccessFlags.MemoryWriteBit, AccessFlags.None, AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit, AccessFlags.HostReadBit);
        }

        download.Commit();
        var completionTick = _scheduler.CurrentTick;
        _scheduler.Finish();
        _scheduler.WaitForPriorityOperations(completionTick);
        foreach (var copy in batch)
        {
            var placement = copy.Placement;
            var offset = baseOffset + placement.DataOffset;
            download.Invalidate(offset, placement.DataSize);
            if (GpuCommands.VisibilityResultTrace.Enabled)
                GpuCommands.VisibilityResultTrace.Download(copy.Address,
                    download.Mapped.Slice((int)offset, (int)placement.DataSize), _backing.TryReadBacking);
            PublishCurrentDownload(copy.Buffer, copy.Address, copy.Writer, download.Mapped.Slice((int)offset, (int)placement.DataSize), retry);
            if (MeshDrawTrace.Enabled) MeshDrawTrace.Range("buffer-published", copy.Address, placement.DataSize, $"tick={completionTick}");
        }

        batch.Clear();
    }

    // Without a sparse arena (see ObtainArena) a buffer of LargeBufferSize or more is never merged into a larger one: a request that only partly overlaps it
    // takes over the overlapped pages, and the large buffer keeps the rest (see CreateBuffer).
    internal ulong LargeBufferSize { get; set; } = BufferMergeRange.LargeBufferSize;

    private int _largeBuffers;

    // Large buffers near the request: a trim for each one the request runs into from one side, and the addresses growth
    // must not cross so that it never swallows a large neighbour.
    private void ClassifyLargeBuffers(ulong begin, ulong end, List<BufferTrim> trims, ref ulong floor, ref ulong ceiling)
    {
        var window = LargeBufferSize;
        for (var index = _registry.FindFirstOverlappingIndex(begin > window ? begin - window : 0);
             index < _registry.RegisteredCount && _registry.GetRegisteredAddress(index) < end + window; index++)
        {
            var identifier = _registry.GetRegisteredIdentifier(index);
            var buffer = _registry.GetBuffer(identifier);
            if (buffer.RangeSize < LargeBufferSize)
            {
                continue;
            }

            var bufferBegin = buffer.RangeBegin;
            var bufferEnd = buffer.RangeEnd;
            if (bufferEnd <= begin)
            {
                floor = Math.Max(floor, bufferEnd);
            }
            else if (bufferBegin >= end)
            {
                ceiling = Math.Min(ceiling, bufferBegin);
            }
            else if (bufferBegin < begin && bufferEnd < end)
            {
                trims.Add(new BufferTrim(identifier, Tail: true, begin));
                floor = Math.Max(floor, begin);
            }
            else if (bufferBegin > begin && bufferEnd > end)
            {
                trims.Add(new BufferTrim(identifier, Tail: false, end));
                ceiling = Math.Min(ceiling, end);
            }
        }
    }

    private OverlapSpan ResolveOverlaps(ulong guestAddress, ulong size, bool allowTrim = true, ulong inPlaceSize = ulong.MaxValue)
    {
        // Growth stays inside the guest mapping that holds the request.
        var hasBounds = _backing.TryGetMappingBounds(guestAddress, out var mappingBegin, out var mappingEnd);
        var trims = new List<BufferTrim>();
        var floor = 0UL;
        var ceiling = ulong.MaxValue;
        if (allowTrim && _largeBuffers != 0)
        {
            ClassifyLargeBuffers(guestAddress, guestAddress + size, trims, ref floor, ref ceiling);
        }

        var range = hasBounds
            ? new BufferMergeRange(guestAddress, guestAddress + size, mappingBegin, mappingEnd)
            {
                SizeLimit = LargeBufferSize, InPlaceSize = inPlaceSize, NeighborFloor = floor, NeighborCeiling = ceiling,
            }
            : new BufferMergeRange(guestAddress, guestAddress + size)
            {
                SizeLimit = LargeBufferSize, InPlaceSize = inPlaceSize, NeighborFloor = floor, NeighborCeiling = ceiling,
            };
        var first = _registry.FindFirstOverlappingIndex(range.Begin);
        var last = first;
        for (; last < _registry.RegisteredCount && _registry.GetRegisteredAddress(last) < range.End; last++)
        {
            var identifier = _registry.GetRegisteredIdentifier(last);
            if (IsTrimmed(trims, identifier))
            {
                continue;
            }

            var buffer = _registry.GetBuffer(identifier);
            if (range.IncludeBuffer(buffer.RangeBegin, buffer.RangeEnd, buffer.StreamScore))
            {
                first = _registry.FindFirstOverlappingIndex(range.Begin);
                if (first < _registry.RegisteredCount && !IsTrimmed(trims, _registry.GetRegisteredIdentifier(first)))
                {
                    range.IncludeEarlierBuffer(_registry.GetRegisteredAddress(first));
                }
            }
        }

        return new OverlapSpan(first, last, range.Begin, range.End, range.HasStreamExpansion, trims.Count == 0 ? null : trims);
    }

    private static bool IsTrimmed(List<BufferTrim> trims, ResourceSlotIdentifier identifier)
    {
        foreach (var trim in trims)
        {
            if (trim.Identifier == identifier)
            {
                return true;
            }
        }

        return false;
    }

    // The views that keep the part of each trimmed buffer the new buffer does not take. Null when any of them cannot
    // be made (or a trim does not fit the span), and every buffer is then merged as usual.
    private List<GpuBuffer>? TryCreateTrimViews(in OverlapSpan overlap)
    {
        var views = new List<GpuBuffer>();
        foreach (var trim in overlap.Trims!)
        {
            var buffer = _registry.GetBuffer(trim.Identifier);
            var bufferEnd = buffer.RangeEnd;
            var fits = trim.Tail
                ? trim.Point > buffer.RangeBegin && trim.Point < bufferEnd && overlap.Begin == trim.Point && overlap.End >= bufferEnd
                : trim.Point > buffer.RangeBegin && trim.Point < bufferEnd && overlap.End == trim.Point && overlap.Begin <= buffer.RangeBegin;
            GpuBuffer? view = null;
            if (fits)
            {
                view = trim.Tail
                    ? buffer.TryCreateView(0, trim.Point - buffer.RangeBegin)
                    : buffer.TryCreateView(trim.Point - buffer.RangeBegin, bufferEnd - trim.Point);
            }

            if (view is null)
            {
                foreach (var created in views)
                {
                    created.Dispose();
                }

                return null;
            }

            views.Add(view);
        }

        return views;
    }

    private void MergeOverlappingBuffer(ResourceSlotIdentifier newBufferIdentifier, ResourceSlotIdentifier overlappingBufferIdentifier, bool accumulateStreamScore)
    {
        var newBuffer = _registry.GetBuffer(newBufferIdentifier);
        var overlap = _registry.GetBuffer(overlappingBufferIdentifier);
        if (GuestGpuMemoryHook.Traces(overlap.RangeBegin, overlap.RangeSize))
            GuestGpuMemoryHook.Trace(overlap.RangeBegin, overlap.RangeSize,
                $"device-address-merge old={overlappingBufferIdentifier} replacement={newBufferIdentifier} submission_tick={_scheduler.CurrentTick}");
        if (accumulateStreamScore)
        {
            newBuffer.AddStreamScore(overlap.StreamScore + 1);
        }

        if (newBuffer.Arena is not null && ReferenceEquals(newBuffer.Arena, overlap.Arena))
        {
            // Both live in the same sparse buffer: the bytes are already where the merged range needs them. The new owner takes
            // over the ticks of the writes still in flight, and a barrier stands in for the ones a copy would have recorded.
            newBuffer.InheritGpuWrites(overlap);
            newBuffer.BarrierRange(_scheduler.Current, overlap.RangeBegin, overlap.RangeSize);
        }
        else
        {
            newBuffer.CopyFrom(_scheduler.Current, overlap, overlap.Offset(overlap.RangeBegin), newBuffer.Offset(overlap.RangeBegin), overlap.RangeSize);
        }

        newBuffer.InheritFills(overlap);
        DeleteBuffer(overlappingBufferIdentifier);
    }

    // Sparse arenas by the begin of the guest mapping they cover. Created the first time a merged range in the mapping
    // reaches ArenaBufferSize; a device without sparse binding keeps standalone buffers and the trim below.
    private readonly Dictionary<ulong, SparseGuestArena> _arenas = [];
    private readonly HashSet<ulong> _arenasRefused = [];

    // A range of this size grows in place, in the arena. A standalone buffer grows by a copy into a larger one, and both
    // copies stay allocated until the GPU is done with the old one: near the memory budget that pushes other memory out.
    internal ulong ArenaBufferSize { get => Math.Min(LargeBufferSize, field); set; } = 256UL << 20;

    // Off, every large buffer takes the trim path below (what a device without sparse binding does).
    internal bool SparseArenasEnabled { get; set; } = true;

    // The arena that holds the merged range, or null when the range stays in a standalone buffer: no arena in the mapping
    // and the range is below ArenaBufferSize, the mapping is unknown or has no arena the device can make, or the range runs
    // out of the arena (past the mappings ArenaSpan can join).
    private SparseGuestArena? ObtainArena(ulong begin, ulong end, ulong mappingBegin, ulong mappingEnd)
    {
        // Only a large range goes to the arena. A small one that overlaps an arena buffer already merged to its size; one that
        // does not stays a standalone buffer, which can be host-mapped and whose memory is freed on eviction.
        // The arena may be the mapping's or the one over a partly mapped span that holds the mapping (see SparseSpans).
        var pieced = end - begin >= PiecedRangeSize && (begin + CachingPageSize <= mappingBegin || end >= mappingEnd + CachingPageSize);
        var large = pieced || end - begin >= ArenaBufferSize;
        if (FindArena(begin, end) is { } existing)
        {
            return large ? existing : null;
        }

        if (!large || _arenasRefused.Contains(mappingBegin) || _arenas.ContainsKey(mappingBegin) ||
            OverlapsArena(mappingBegin, mappingEnd))
        {
            return null;
        }

        var span = pieced ? PiecedSpan(begin, end) : ArenaSpan(begin, end, mappingBegin, mappingEnd);
        var created = SparseGuestArena.TryCreate(_device, _scheduler, span.Begin, span.End);
        if (created is null || !created.Contains(begin, end) || OverlapsArena(created.Base, created.Base + created.Size))
        {
            created?.Release();
            _arenasRefused.Add(mappingBegin);
            Console.Error.WriteLine(
                $"[GPU][WARN] No sparse arena for the mapping 0x{mappingBegin:X}-0x{mappingEnd:X}; large guest buffers stay standalone.");
            return null;
        }

        _arenas[span.Begin] = created;
        Console.Error.WriteLine(
            $"[GPU][INFO] Sparse arena for the mapping 0x{span.Begin:X}-0x{span.End:X}: size=0x{created.Size:X} device_address=0x{created.DeviceAddress:X}");
        return created;
    }

    // Gives back the arenas no buffer is left in. A collection looks for them, since a readback of another thread can hold the last buffer for
    // longer than its retirement takes.
    private void ReleaseUnusedArenas()
    {
        foreach (var (begin, arena) in _arenas)
        {
            if (!arena.IsUnused) continue;
            _arenas.Remove(begin);
            arena.Release();
        }
    }

    // A range of this size that runs across guest mappings goes to an arena too. Growth ends with the mapping (see
    // BufferMergeRange), so a heap the title maps in small pieces would be made anew, copied and freed for every piece.
    internal ulong PiecedRangeSize { get; set; } = 16 * MiB;

    private const ulong PiecedArenaReach = 1UL << 30;

    internal Func<ulong, ulong, ulong, GuestSpan> JoinRegions { get; set; } = KernelMemoryCompatExports.JoinTouchingRegions;

    private (ulong Begin, ulong End) PiecedSpan(ulong begin, ulong end)
    {
        var joined = JoinRegions(begin, end, PiecedArenaReach);
        var (first, last) = (joined.Address, joined.Address + joined.Size);
        foreach (var arena in _arenas.Values)
        {
            if (arena.Base + arena.Size <= begin) first = Math.Max(first, arena.Base + arena.Size);
            if (arena.Base >= end) last = Math.Min(last, arena.Base);
        }

        return (first, last);
    }

    private const ulong LargeBufferTraceSize = 1UL << 30;
    // One trace per distinct merged range, with no total cap.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Begin, ulong Size), byte> _largeBufferTraces = new();

    // With required, the merged range must live in that arena whatever its size; Invalid when the arena cannot hold it.
    private ResourceSlotIdentifier CreateBuffer(ulong guestAddress, ulong size, SparseGuestArena? required = null)
    {
        if (_scheduler.Current.IsInvalid)
        {
            throw SubmissionScheduler.Fatal("Buffer creation requires a command buffer that is recording.");
        }

        var end = (guestAddress + size + CachingPageSize - 1) & ~(CachingPageSize - 1);
        guestAddress &= ~(CachingPageSize - 1);
        size = end - guestAddress;
        // With sparse binding a range this large lives in one arena per mapping and nothing is trimmed. Without it, or when
        // the arena cannot take the range, a large buffer is trimmed instead of merged: the fallback.
        var mappingKnown = _backing.TryGetMappingBounds(guestAddress, out var mappingBegin, out var mappingEnd);
        var arenaPossible = required is not null ||
            (mappingKnown && SparseArenasEnabled && SparseGuestArena.IsSupported(_device) && !_arenasRefused.Contains(mappingBegin));
        var overlap = ResolveOverlaps(guestAddress, size, allowTrim: !arenaPossible,
            inPlaceSize: arenaPossible ? ArenaBufferSize : ulong.MaxValue);
        var arena = required is not null
            ? required.Contains(overlap.Begin, overlap.End) ? required : null
            : arenaPossible ? ObtainArena(overlap.Begin, overlap.End, mappingBegin, mappingEnd) : null;
        if (required is not null && arena is null)
        {
            return ResourceSlotIdentifier.Invalid;
        }

        // The arena did not take a range of its size: it becomes a standalone buffer, which is trimmed and grows as one.
        if (arenaPossible && arena is null && overlap.End - overlap.Begin >= ArenaBufferSize)
        {
            overlap = ResolveOverlaps(guestAddress, size);
        }

        var views = overlap.Trims is null ? null : TryCreateTrimViews(overlap);
        if (overlap.Trims is not null && views is null)
        {
            overlap = ResolveOverlaps(guestAddress, size, allowTrim: false);
        }

        var overlapping = new List<ResourceSlotIdentifier>();
        var promotedOverlap = 0UL;
        for (var index = overlap.First; index < overlap.Last; index++)
        {
            var identifier = _registry.GetRegisteredIdentifier(index);
            if (views is not null && IsTrimmed(overlap.Trims!, identifier))
            {
                continue;
            }

            overlapping.Add(identifier);
            if (IsPromoted(_registry.GetBuffer(identifier)))
            {
                promotedOverlap += _registry.GetBuffer(identifier).Size;
            }
        }

        var mergedSize = overlap.End - overlap.Begin;
        if (mergedSize >= LargeBufferTraceSize && _largeBufferTraces.TryAdd((overlap.Begin, mergedSize), 0))
        {
            Console.Error.WriteLine(
                $"[GPU][INFO] Large guest buffer: request=0x{guestAddress:X}+0x{size:X} merged=0x{overlap.Begin:X}+0x{mergedSize:X} " +
                $"stream={overlap.HasStreamLeap} mapping={(mappingKnown ? $"0x{mappingBegin:X}-0x{mappingEnd:X}" : "unknown")} arena={(arena is not null ? "yes" : arenaPossible ? "refused" : "unsupported")} " +
                $"overlapping={overlapping.Count}");
            if (RenderTrace.Enabled || GuestGpuMemoryHook.Traces(overlap.Begin, mergedSize))
            {
                Console.Error.WriteLine(
                    $"[GPU][TRACE] Large guest buffer overlaps={string.Join(',', overlapping.Select(id => $"0x{_registry.GetBuffer(id).RangeBegin:X}+0x{_registry.GetBuffer(id).RangeSize:X}"))}" +
                    $"{Environment.NewLine}{Environment.StackTrace}");
            }
        }

        if (arena is not null)
        {
            // Bind memory for the whole merged range first (the submission that uses it waits for the bind), then copy in the
            // overlapped buffers that are not in the arena yet; the ones that are need nothing but a new owner.
            arena.Cover(overlap.Begin, overlap.End);
            var arenaBuffer = _registry.AllocateBuffer(new GpuBuffer(arena, overlap.Begin, mergedSize), overlap.Begin, mergedSize);
            foreach (var oldId in overlapping)
            {
                MergeOverlappingBuffer(arenaBuffer, oldId, !overlap.HasStreamLeap);
            }

            Register(arenaBuffer);
            return arenaBuffer;
        }

        var keepsPromotion = promotedOverlap != 0 && FitsMappedBudget(mergedSize, promotedOverlap);
        if (promotedOverlap != 0 && !keepsPromotion)
        {
            PromotionsBudgetFull.Increment();
        }

        var mappedAtCreation = !keepsPromotion && AllocatesMappedBuffers && FitsMappedBudget(mergedSize, promotedOverlap);
        var mapped = keepsPromotion || mappedAtCreation;
        var bufferIdentifier = _registry.AllocateBuffer(NewStandaloneBuffer(overlap.Begin, mergedSize, mapped), overlap.Begin, mergedSize);
        if (views is not null)
        {
            // The large buffer's overlapped pages are copied into the new buffer; the rest stays where it is, in a view
            // of the same memory that replaces the large buffer as the owner of its range.
            var newBuffer = _registry.GetBuffer(bufferIdentifier);
            for (var index = 0; index < views.Count; index++)
            {
                var trim = overlap.Trims![index];
                var old = _registry.GetBuffer(trim.Identifier);
                var oldBegin = old.RangeBegin;
                var oldEnd = old.RangeEnd;
                var takenBegin = trim.Tail ? trim.Point : oldBegin;
                var takenEnd = trim.Tail ? oldEnd : trim.Point;
                newBuffer.CopyFrom(_scheduler.Current, old, old.Offset(takenBegin), newBuffer.Offset(takenBegin), takenEnd - takenBegin);
                LargeBufferTrims.Increment();
                if (SharpEmu.HLE.BranchPathCounters.Enabled)
                    SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.LargeBufferTrims);
            }
        }

        foreach (var oldId in overlapping)
        {
            MergeOverlappingBuffer(bufferIdentifier, oldId, !overlap.HasStreamLeap);
        }

        if (views is not null)
        {
            for (var index = 0; index < views.Count; index++)
            {
                DeleteBuffer(overlap.Trims![index].Identifier);
                var view = views[index];
                Register(_registry.AllocateBuffer(view, view.CpuAddress, view.Size));
            }
        }

        Register(bufferIdentifier);
        if (mapped)
        {
            NotePromotion(_registry.GetBuffer(bufferIdentifier), mappedAtCreation);
        }

        return bufferIdentifier;
    }

    private bool SynchronizeBuffer(GpuBuffer buffer, ulong guestAddress, ulong size, bool isWritten, bool isTexelBuffer,
        bool preserveCpuWriteHotPages = true)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.BufferDirtySynchronization);
        var startedAt = BufferUploadProfile.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var nothingToUpload = isWritten
            ? _gpuModifiedRanges.PublishedContains(guestAddress, size)
            : !_tracker.MayHaveCpuDirtyPages(guestAddress, size);
        if (nothingToUpload)
        {
            if (BufferUploadProfile.Enabled)
                BufferUploadProfile.Record(guestAddress, size, 0, 0, 0, System.Diagnostics.Stopwatch.GetTimestamp() - startedAt);
            return isTexelBuffer && RequireImageCache().TrySynchronizeBufferFromImage(buffer, guestAddress, size);
        }

        if (isWritten && !isTexelBuffer && _tracker.IsGpuOwned(guestAddress, size))
        {
            return false;
        }

        profileScope.SwitchPhase(isWritten
            ? RenderPhaseProfile.Phase.BufferDirtySyncWritten
            : isTexelBuffer ? RenderPhaseProfile.Phase.BufferDirtySyncTexel : RenderPhaseProfile.Phase.BufferDirtySyncUpload);
        if (isTexelBuffer && !isWritten && !_tracker.MayHaveCpuDirtyPages(guestAddress, size))
        {
            if (BufferUploadProfile.Enabled)
                BufferUploadProfile.Record(guestAddress, size, 0, 0, 0, System.Diagnostics.Stopwatch.GetTimestamp() - startedAt);
            return RequireImageCache().TrySynchronizeBufferFromImage(buffer, guestAddress, size);
        }

        _tracker.UploadBatch = (long)_scheduler.CurrentTick;
        if (!isWritten && !isTexelBuffer)
        {
            var (runAddress, runSize) = _tracker.ExtendCpuDirtyRun(
                guestAddress, size, buffer.RangeBegin, buffer.RangeEnd, preserveCpuWriteHotPages, UploadRunBudgetPages);
            if (runSize != size && _backing.IsBackedRange(runAddress, runSize))
            {
                Interlocked.Increment(ref WidenedUploads);
                Interlocked.Add(ref WidenedUploadBytes, (long)(runSize - size));
                guestAddress = runAddress;
                size = runSize;
            }
        }

        var collector = _uploadCollector;
        if (collector is null || collector.InUse)
        {
            // The first call on a thread keeps its collector; a nested one gets its own.
            collector = new UploadCollector();
            _uploadCollector ??= collector;
        }

        collector.Begin(this, buffer, guestAddress, size, defer: _sweepActive && !isWritten && !isTexelBuffer);
        try
        {
            return SynchronizeBufferCore(collector, buffer, guestAddress, size, isWritten, isTexelBuffer, preserveCpuWriteHotPages, startedAt);
        }
        finally
        {
            collector.End();
        }
    }

    // The ranges of one synchronization. The delegates are bound once, so a call that has dirty
    // pages to upload allocates no closure and no list.
    private sealed class UploadCollector
    {
        private GuestBufferCache _cache = null!;
        private GpuBuffer _buffer = null!;
        private ulong _guestAddress;
        private ulong _size;
        private bool _defer;
        public readonly List<BufferCopy> Copies = new();
        public ulong TotalSize;
        public GpuBuffer? Source;
        public bool InUse;
        public readonly Action<ulong, ulong> Collect;
        public readonly Action Upload;

        public UploadCollector()
        {
            Collect = (address, bytes) =>
            {
                Copies.Add(new BufferCopy(TotalSize, _buffer.Offset(address), bytes));
                TotalSize += bytes;
            };
            // A sweep takes the copies to stage with its other buffers; Source then stays null.
            Upload = () =>
            {
                // The tracker cleared the pages' dirty state already; this only narrows the bytes of reported pages.
                _cache._storeDiff.Apply(_buffer.CpuAddress, Copies, ref TotalSize);
                _cache.StoreDiffAppliedForTest?.Invoke();
                if (_defer)
                    _cache.DeferSweepUpload(_buffer, _guestAddress, _size, Copies, TotalSize);
                else
                    Source = _cache.StageCollectedUpload(this, _buffer, _guestAddress, _size);
            };
        }

        public void Begin(GuestBufferCache cache, GpuBuffer buffer, ulong guestAddress, ulong size, bool defer)
        {
            InUse = true;
            _cache = cache;
            _buffer = buffer;
            _guestAddress = guestAddress;
            _size = size;
            _defer = defer;
        }

        public ulong GuestAddress => _guestAddress;

        public ulong Size => _size;

        public void Extend(ulong end) => _size = Math.Max(_size, end - _guestAddress);

        public void End()
        {
            InUse = false;
            _cache = null!;
            _buffer = null!;
            Copies.Clear();
            TotalSize = 0;
            Source = null;
        }
    }

    [ThreadStatic] private static UploadCollector? _uploadCollector;

    // Tests: runs after the store diff chose an upload's bytes and before they are staged from guest memory.
    internal Action? StoreDiffAppliedForTest;

    // An upload larger than the staging ring goes through the ring in pieces of half its size instead of through a new
    // buffer of the whole size, whose first writes fault in every page. Each piece is recorded before the next one is
    // staged, so staging a later piece may submit the earlier ones and wait for them. The last piece stays with the
    // collector for the caller to record.
    private GpuBuffer? StageCollectedUpload(UploadCollector collector, GpuBuffer buffer, ulong guestAddress, ulong size)
    {
        var copies = collector.Copies;
        _stageCapacity.Request(collector.TotalSize);
        var pieceBytes = _staging.Size / 2;
        if (collector.TotalSize <= _staging.Size || pieceBytes == 0)
        {
            return _uploader.PrepareSource(buffer.CpuAddress, CollectionsMarshal.AsSpan(copies), collector.TotalSize, guestAddress, size);
        }

        var pieces = SplitUploadPieces(CollectionsMarshal.AsSpan(copies), pieceBytes);
        for (var index = 0; index < pieces.Count - 1; index++)
        {
            var regions = CollectionsMarshal.AsSpan(pieces[index]);
            var bytes = UploadPieceBytes(regions);
            if (_uploader.PrepareSource(buffer.CpuAddress, regions, bytes, guestAddress, size) is { } source)
            {
                RecordUpload(buffer, source, regions, guestAddress, size, bytes, inRegions: true);
                BufferUploadProfile.NoteUpload(regions.Length, bytes, size);
            }
        }

        copies.Clear();
        copies.AddRange(pieces[^1]);
        collector.TotalSize = UploadPieceBytes(CollectionsMarshal.AsSpan(copies));
        return _uploader.PrepareSource(buffer.CpuAddress, CollectionsMarshal.AsSpan(copies), collector.TotalSize, guestAddress, size);
    }

    // Splits staged copies into pieces of at most pieceBytes staged bytes each; a copy that crosses a piece boundary is
    // split there. Source offsets restart at zero in every piece.
    internal static List<List<BufferCopy>> SplitUploadPieces(ReadOnlySpan<BufferCopy> copies, ulong pieceBytes)
    {
        var pieces = new List<List<BufferCopy>>();
        var piece = new List<BufferCopy>();
        ulong staged = 0;
        foreach (var copy in copies)
        {
            for (ulong done = 0; done < copy.Size;)
            {
                var take = Math.Min(copy.Size - done, pieceBytes - staged);
                piece.Add(new BufferCopy(staged, copy.DstOffset + done, take));
                staged += take;
                done += take;
                if (staged == pieceBytes)
                {
                    pieces.Add(piece);
                    piece = new List<BufferCopy>();
                    staged = 0;
                }
            }
        }

        if (piece.Count != 0)
        {
            pieces.Add(piece);
        }

        return pieces;
    }

    private static ulong UploadPieceBytes(ReadOnlySpan<BufferCopy> regions)
    {
        ulong bytes = 0;
        foreach (var region in regions)
        {
            bytes += region.Size;
        }

        return bytes;
    }

    private bool SynchronizeBufferCore(UploadCollector collector, GpuBuffer buffer, ulong guestAddress, ulong size, bool isWritten,
        bool isTexelBuffer, bool preserveCpuWriteHotPages, long startedAt)
    {
        var trackingStarted = RenderPhaseProfile.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        _tracker.ForEachUploadRange(guestAddress, size, isWritten, collector.Collect, collector.Upload, preserveCpuWriteHotPages);
        RecordCollectedUpload(collector, buffer, guestAddress, size, trackingStarted, startedAt);
        return isTexelBuffer && RequireImageCache().TrySynchronizeBufferFromImage(buffer, guestAddress, size);
    }

    private void RecordCollectedUpload(UploadCollector collector, GpuBuffer buffer, ulong guestAddress, ulong size, long trackingStarted, long startedAt)
    {
        var copies = collector.Copies;
        var recordStarted = trackingStarted != 0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var source = collector.Source;
        var totalSize = collector.TotalSize;
        if (source != null)
        {
            RecordUpload(buffer, source, CollectionsMarshal.AsSpan(copies), guestAddress, size, totalSize);
        }

        if (source != null)
        {
            BufferUploadProfile.NoteUpload(copies.Count, totalSize, size);
            if (recordStarted != 0)
            {
                BufferUploadProfile.NoteUploadShape(guestAddress, size, totalSize, recordStarted - trackingStarted, System.Diagnostics.Stopwatch.GetTimestamp() - recordStarted);
            }
        }

        if (BufferUploadProfile.Enabled)
        {
            var elapsedTicks = System.Diagnostics.Stopwatch.GetTimestamp() - startedAt;
            ulong hotBytes = 0;
            foreach (var copy in copies)
                hotBytes += _tracker.CountCpuWriteHotBytes(buffer.CpuAddress + copy.DstOffset, copy.Size);
            BufferUploadProfile.Record(guestAddress, size, copies.Count, totalSize, hotBytes, elapsedTicks);
        }
    }

    // Records the copy of staged guest bytes into the buffer, ordered after earlier work on the buffer
    // and before later reads of it.
    // inRegions: the caller holds the locks of the tracked regions, and whoever holds _reportGate may wait for these.
    private void RecordUpload(GpuBuffer buffer, GpuBuffer source, Span<BufferCopy> regions, ulong guestAddress, ulong size, ulong totalSize,
        bool inRegions = false, bool sweepStaged = false)
    {
        if (sweepStaged) _storeDiff.ReleaseStagedPages(buffer.CpuAddress, regions);
        else _storeDiff.StageFromShadows(buffer.CpuAddress, source, regions);
        foreach (var copy in regions)
            buffer.NoteGpuWrite(copy.DstOffset, copy.Size, PipelineStageFlags.TransferBit);

        // Publish the upload only after every copy has its write tick and readback waits.
        if (!inRegions)
        {
            using var gate = _reportGate.EnterScope();
            _storeDiff.AddReadBack(_readBack, buffer.CpuAddress, regions);
        }

        if (MeshDrawTrace.Active) MeshDrawTrace.Range("buffer-upload", guestAddress, size, $"bytes={totalSize} copies={regions.Length}");
        var command = _scheduler.Current;
        command.EndRendering();
        var native = new CommandBuffer(command.TransferHandle);
        var vk = _device.Vk;
        var sweep = _inDeviceAddressSweep || _uploadBatchDepth != 0;
        var before = new BufferMemoryBarrier2
        {
            SType = StructureType.BufferMemoryBarrier2,
            SrcAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit | AccessFlags2.TransferReadBit | AccessFlags2.TransferWriteBit,
            DstAccessMask = AccessFlags2.TransferWriteBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = buffer.Handle,
            Offset = buffer.Offset(buffer.RangeBegin),
            Size = buffer.RangeSize,
        };
        UploadsRecorded++;
        if (sweep)
        {
            OpenSweepBarrier(native, buffer.Handle.Handle, regions);
        }
        else
        {
            UploadBarrierPairs++;
            VulkanSynchronization.PipelineBarrier(vk,
                native, PipelineStageFlags.AllCommandsBit, PipelineStageFlags.TransferBit, DependencyFlags.ByRegionBit,
                0, null, 1, &before, 0, null, BarrierSource.Upload);
        }

        fixed (BufferCopy* pointer = regions)
        {
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                vk.CmdCopyBuffer(native, source.Handle, buffer.Handle, (uint)regions.Length, pointer);
            }
        }

        if (!sweep)
        {
            var after = before;
            after.SrcAccessMask = AccessFlags2.TransferWriteBit;
            after.DstAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit;
            VulkanSynchronization.PipelineBarrier(vk,
                native, PipelineStageFlags.TransferBit, PipelineStageFlags.AllCommandsBit, DependencyFlags.ByRegionBit,
                0, null, 1, &after, 0, null, BarrierSource.Upload);
        }
    }

    private GpuBuffer? FindOwner(ulong guestAddress, ulong size)
    {
        return _registry.TryGetRegisteredBuffer(_registry.FindContainingBuffer(guestAddress, size));
    }

    private IGuestImageCache RequireImageCache() =>
        ImageCache ?? throw SubmissionScheduler.Fatal("The image cache is not connected.");

    private static bool IsValidRange(ulong guestAddress, ulong size) => guestAddress != 0 && size != 0 && new GuestSpan(guestAddress, size).IsValid;

}
