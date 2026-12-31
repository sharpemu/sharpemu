// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Rendering;

internal sealed class DispatchChain
{
    private const int MaxSpans = 1024;
    private const ulong IndirectArgumentBytes = 12;

    // Between waits, dispatches of the same program can append through a shared atomic counter concurrently.
    internal static bool SameProgramWrites { get; set; } =
        !string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_CHAIN_SAME_PROGRAM_WRITES"), "0", StringComparison.Ordinal);

    // Keep earlier unordered writes until a guest wait, shared scratch or indirect arguments require a barrier.
    private readonly List<GuestSpan> _unordered = new();
    // The plain stores among them.
    private readonly List<GuestSpan> _unorderedStores = new();
    // Since the last barrier a dispatch may have stored anywhere.
    private bool _storedAnywhere;
    // The one program behind all stores since the last barrier, null when there is none and 0 when they are of several.
    private ulong? _storeProgram;
    private readonly List<GuestSpan> _recordArguments = new();
    private bool _sharesMemory;
    private bool _recordSharesMemory;
    private bool _indirect;
    private bool _recordUnknownAccesses;
    // It counts through an address.
    private bool _recordCountsAnywhere;
    private bool _recordArgumentsGuarded;
    private bool _dropped;
    private bool _guestSynced = true;

    private readonly List<GuestSpan> _read = new();
    private readonly List<GuestSpan> _written = new();
    private readonly List<GuestSpan> _atomic = new();
    private readonly List<GuestSpan> _recordRead = new();
    private readonly List<GuestSpan> _recordWritten = new();
    private readonly List<GuestSpan> _recordAtomic = new();
    private readonly List<GuestSpan> _writtenSinceGuard = new();
    // The guest's waits in front of the first store of unknown extent behind the pass, -1 when no count holds any more.
    private long? _unknownSinceGuard = -1;
    private bool _open;
    private bool _conservative;
    private bool _readImages;
    private bool _wroteImages;
    private bool _recordConservative;
    private bool _recordReadsImages;
    private bool _recordWritesImages;
    private long _promotions;
    private ulong _recordProgram;
    private ulong _program;
    private bool _oneProgram;

    // The chain's distinct spans (tests).
    internal int SpanCount => _read.Count + _written.Count + _atomic.Count;

    // The preceding recording of this worker may have been discarded.
    public void BeginRecording() => _guestSynced = true;

    public long GuestSyncs { get; private set; }

    // The waits and completion releases the guest passed in front of the next draw or dispatch.
    public void NoteGuestSyncs(long count)
    {
        _guestSynced |= count != GuestSyncs;
        GuestSyncs = count;
    }

    public void NoteGuestFlush()
    {
        if (_unknownSinceGuard is not null) _unknownSinceGuard = -1;
    }

    public bool NeedsHazardBarrier(ResolvedDispatch record, in ShaderStageResources stage, long promotions, bool argumentsGuarded = false)
    {
        _recordArgumentsGuarded = argumentsGuarded;
        if (_open && promotions != _promotions)
        {
            Reset();
        }

        NoteGuestSyncs(record.GuestSyncs);
        // A dropped barrier is only followed by a guest wait or release here: none is dropped behind one in its segment.
        var orderAcrossGuestSync = _guestSynced && _dropped;
        if (orderAcrossGuestSync)
        {
            _dropped = false;
            _unordered.Clear();
            _unorderedStores.Clear();
            _storedAnywhere = false;
            _storeProgram = null;
        }

        Collect(record, in stage);
        if (!_open)
        {
            // A promotion orders the preceding dispatches. Only a guest wait or shared scratch orders a new writer.
            var keep = record.HasStorageWrites && (_guestSynced || _recordSharesMemory);
            _dropped = record.HasStorageWrites && !keep;
            _guestSynced &= !keep;
            GpuSyncProfile.CountChain(keep ? ChainDecision.Start : ChainDecision.Open);
            return keep;
        }

        // A program that appends to its lists counts and stores in every dispatch. Where its addresses are unknown, its own stores
        // are taken to clear no counter of the next one.
        var ownStores = SameProgramWrites && _recordProgram != 0 && _storeProgram == _recordProgram;
        var countsOverStore = Overlaps(_recordAtomic, _written) || Overlaps(_recordAtomic, _unorderedStores) || (!ownStores &&
            ((_storedAnywhere && _recordAtomic.Count != 0) || (_recordCountsAnywhere && (_storedAnywhere || _written.Count != 0 || _unorderedStores.Count != 0))));
        var images = (_recordReadsImages && _wroteImages) || (_recordWritesImages && (_wroteImages || _readImages));
        if (_conservative || _recordConservative || _read.Count > MaxSpans || _written.Count > MaxSpans || _atomic.Count > MaxSpans)
        {
            return EndSegment(ChainDecision.Conservative, countsOverStore);
        }

        // An atomic access against a plain one is ordered like any other read and write.
        var readAfterWrite = Overlaps(_recordRead, _written) || Overlaps(_recordRead, _atomic) || countsOverStore;
        var writeAfterRead = Overlaps(_recordWritten, _read) || Overlaps(_recordWritten, _atomic) || Overlaps(_recordAtomic, _read);
        if (!images && !readAfterWrite && !writeAfterRead)
        {
            if (!Overlaps(_recordWritten, _written) && !Overlaps(_recordAtomic, _atomic))
            {
                return NoSegmentEnd(ChainDecision.Skipped, orderAcrossGuestSync);
            }

            // A program without a hash is never "the same program".
            if (!_guestSynced && SameProgramWrites && _oneProgram && _recordProgram != 0 && _recordProgram == _program)
            {
                return NoSegmentEnd(ChainDecision.SameProgramWrites, orderAcrossGuestSync);
            }
        }

        return EndSegment(ChainDecision.Overlap, countsOverStore);
    }

    private bool NoSegmentEnd(ChainDecision decision, bool orderAcrossGuestSync)
    {
        if (orderAcrossGuestSync)
        {
            _guestSynced = false;
        }

        GpuSyncProfile.CountChain(orderAcrossGuestSync ? ChainDecision.Overlap : decision);
        return orderAcrossGuestSync;
    }

    // Games clear counters and count into them right behind, without a wait. The counts are right only once the clear is through:
    // atomics over plain stores keep their barrier.
    private bool EndSegment(ChainDecision decision, bool countsOverStore = false)
    {
        var keep = countsOverStore || _guestSynced || _sharesMemory || _recordSharesMemory || _indirect || _unordered.Count > MaxSpans ||
            Overlaps(_recordArguments, _written) || Overlaps(_recordArguments, _atomic) || Overlaps(_recordArguments, _unordered);
        _dropped = !keep;
        if (keep)
        {
            _guestSynced = false;
            _unordered.Clear();
            _unorderedStores.Clear();
            _storedAnywhere = false;
            _storeProgram = null;
        }
        else
        {
            AddMerged(_unorderedStores, _written);
            AddMerged(_unordered, _written);
            AddMerged(_unordered, _atomic);
        }

        GpuSyncProfile.CountChain(keep ? decision : ChainDecision.Skipped);
        EndSegment();
        return keep;
    }

    // The command processor takes counts without waiting for shaders, so a store of unknown extent reaches them only behind a guest wait or flush.
    public bool HoldsGuardedArguments(ulong address, ulong size)
    {
        if (_unknownSinceGuard is { } syncs && syncs != GuestSyncs)
        {
            return false;
        }

        foreach (var span in _writtenSinceGuard)
        {
            if (span.Address < address + size && address < span.End)
            {
                return false;
            }
        }

        return true;
    }

    // The barrier in front of the pass is the one a dispatch takes behind a guest wait.
    public void NoteGuardPass()
    {
        _writtenSinceGuard.Clear();
        _unknownSinceGuard = null;
        _guestSynced = false;
    }

    public void NoteUnknownStore() => _unknownSinceGuard ??= GuestSyncs;

    private void NoteWritesSinceGuard()
    {
        if (_unknownSinceGuard is -1)
        {
            return;
        }

        AddMerged(_writtenSinceGuard, _recordWritten);
        AddMerged(_writtenSinceGuard, _recordAtomic);
        if (_writtenSinceGuard.Count > MaxSpans) _unknownSinceGuard = -1;
        else if (_recordUnknownAccesses) NoteUnknownStore();
    }

    public void Commit(bool deferred, long promotions)
    {
        NoteWritesSinceGuard();
        if (!deferred)
        {
            _guestSynced = true;
            Reset();
            return;
        }

        if (!_open)
        {
            _program = _recordProgram;
            _oneProgram = true;
        }
        else if (_recordProgram != _program)
        {
            _oneProgram = false;
        }

        if (_recordUnknownAccesses || _recordWritten.Count != 0)
            _storeProgram = _storeProgram is null || _storeProgram == _recordProgram ? _recordProgram : 0;

        AddMerged(_read, _recordRead);
        AddMerged(_written, _recordWritten);
        AddMerged(_atomic, _recordAtomic);
        _readImages |= _recordReadsImages;
        _wroteImages |= _recordWritesImages;
        _conservative |= _recordConservative;
        _sharesMemory |= _recordSharesMemory;
        _storedAnywhere |= _recordUnknownAccesses;
        _indirect |= _recordArguments.Count != 0 && !_recordArgumentsGuarded;
        _open = true;
        _promotions = promotions;
    }

    private void Reset()
    {
        _dropped = false;
        _unordered.Clear();
        _unorderedStores.Clear();
        _storedAnywhere = false;
        _storeProgram = null;
        EndSegment();
    }

    private void EndSegment()
    {
        _sharesMemory = false;
        _indirect = false;
        _read.Clear();
        _written.Clear();
        _atomic.Clear();
        _open = false;
        _conservative = false;
        _readImages = false;
        _wroteImages = false;
        _oneProgram = false;
    }

    private void Collect(ResolvedDispatch record, in ShaderStageResources stage)
    {
        _recordRead.Clear();
        _recordWritten.Clear();
        _recordAtomic.Clear();
        _recordConservative = false;
        _recordReadsImages = false;
        _recordWritesImages = false;
        _recordProgram = 0;
        _recordArguments.Clear();
        _recordUnknownAccesses = false;
        _recordCountsAnywhere = false;
        _recordSharesMemory = false;
        if (stage.Program is not { } program)
        {
            _recordConservative = true;
            _recordUnknownAccesses = true;
            _recordSharesMemory = true;
            return;
        }

        _recordProgram = program.Hash;
        var resources = stage.Resources;
        // Consecutive dispatches of programs whose LDS is in device memory use the same slots (LocalDataShareSpill).
        if (program.Bindings?.Find(DescriptorBindingKind.GlobalDataShare) is not null ||
            program.Bindings?.Find(DescriptorBindingKind.LocalDataShareSpill) is not null)
        {
            _recordConservative = true;
            _recordSharesMemory = true;
        }

        // Runtime callees can reach buffers outside the snapshot. It still names the counters of the program itself.
        if (program.CallRecordCallees.Count != 0 || stage.CallRecordRanges is { Length: > 0 })
        {
            _recordConservative = true;
            _recordUnknownAccesses = program.CallRecordCallees.Any(static callee => callee.Buffers.Any(static buffer => buffer.Written)) ||
                stage.CallRecordRanges?.Any(static range => range.Written) == true;
        }

        // The heap holds sampled images and samplers only (BindlessHeap.ImageClasses): which images the program reads is
        // unknown, but it writes none of them, and its buffers are in the snapshot below.
        _recordReadsImages = program.Bindings is { UsesBindlessHeap: true };

        var buffers = resources.Buffers;
        for (var index = 0; index < program.Buffers.Length && index < buffers.Length; index++)
        {
            var words = buffers[index];
            if (words.Length < 4)
            {
                continue;
            }

            var descriptor = BufferDescriptorWords.From(words);
            if (descriptor.Address == 0)
            {
                continue;
            }

            if (descriptor.Reach(program.Resources?.Info.Buffers[index]) is not { } footprint || footprint == 0)
            {
                // No records (a zero footprint): every access is out of range, so loads return zero and stores drop.
                _recordConservative = true;
                _recordUnknownAccesses |= descriptor.Footprint() is null && (program.Buffers[index].Written || program.Buffers[index].Atomic);
                continue;
            }

            // An atomic binding is its own kind. Otherwise only a buffer the program purely writes is not a read:
            // scalar loads and anything not marked written count as reads.
            var span = new GuestSpan(descriptor.Address, footprint);
            var access = program.Buffers[index];
            if (access.Atomic)
            {
                _recordAtomic.Add(span);
                continue;
            }

            if (!access.Written || access.Read || access.Scalar)
            {
                _recordRead.Add(span);
            }

            if (access.Written)
            {
                _recordWritten.Add(span);
            }
        }

        var images = resources.Images;
        for (var index = 0; index < program.Images.Length && index < images.Length; index++)
        {
            var words = images[index];
            if (program.Images[index].Class == ImageResourceClass.None || words.Length < 4 || new TextureDescriptorWords(words).BaseAddress == 0)
            {
                continue;
            }

            _recordReadsImages = true;
            if (program.Images[index].Written)
            {
                _recordWritesImages = true;
            }
        }

        // Device-address ranges always count as reads; written ones as writes too.
        foreach (var range in resources.DeviceAddressRanges)
        {
            if (!range.Planned || range.Size == 0)
            {
                // A read of unknown extent is one more access the guest left unordered; a write may reach indirect arguments.
                _recordConservative = true;
                _recordUnknownAccesses |= range.Written;
                continue;
            }

            var span = new GuestSpan(range.Base, range.Size);
            _recordRead.Add(span);
            if (range.Written)
            {
                _recordWritten.Add(span);
            }
        }

        // A runtime descriptor can read or write outside the listed ranges. Only a bounded
        // read plan proves that those ranges cover every device-address access.
        if (program.WritesDeviceAddresses || (program.UsesDeviceAddresses &&
            (!program.DeviceAddressReadsBounded || resources.DeviceAddressRanges.Length == 0)))
        {
            _recordConservative = true;
            _recordUnknownAccesses |= program.WritesDeviceAddresses;
            _recordCountsAnywhere = program.CountsThroughDeviceAddresses;
        }

        if (record.IndirectArgumentsAddress != 0)
        {
            _recordRead.Add(new GuestSpan(record.IndirectArgumentsAddress, IndirectArgumentBytes));
            _recordArguments.Add(new GuestSpan(record.IndirectArgumentsAddress, IndirectArgumentBytes));
        }
    }

    // Adds the spans, widening an overlapping or adjacent one instead of growing the list, so a long run of dispatches
    // over the same or neighbouring bytes keeps a short list.
    private static void AddMerged(List<GuestSpan> target, List<GuestSpan> spans)
    {
        foreach (var span in spans)
        {
            var merged = false;
            for (var index = 0; index < target.Count; index++)
            {
                var existing = target[index];
                if (span.Address <= existing.End && existing.Address <= span.End)
                {
                    var begin = Math.Min(span.Address, existing.Address);
                    target[index] = new GuestSpan(begin, Math.Max(span.End, existing.End) - begin);
                    merged = true;
                    break;
                }
            }

            if (!merged)
            {
                target.Add(span);
            }
        }
    }

    private static bool Overlaps(List<GuestSpan> left, List<GuestSpan> right)
    {
        foreach (var span in left)
        {
            foreach (var other in right)
            {
                if (span.Address < other.End && other.Address < span.End)
                {
                    return true;
                }
            }
        }

        return false;
    }
}

internal enum ChainDecision
{
    Open,
    Start,
    Skipped,
    Overlap,
    Conservative,
    SameProgramWrites,
    Count,
}
