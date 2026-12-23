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

    // SHARPEMU_CHAIN_SAME_PROGRAM_WRITES (on unless "0"): inside a chain whose dispatches all run one program, a dispatch
    // whose only overlaps with the chain are plain writes over plain writes, or atomic accesses over atomic accesses,
    // takes no barrier. The guest orders compute dispatches only with its own wait and cache events, which end the chain
    // with a full barrier; it put none between these dispatches, so it does not rely on their order (an append through
    // an atomic counter is the common case). A read of a chain write, a write over a chain read, an atomic access against
    // a plain one, image conflicts and a different program keep the barrier.
    internal static bool SameProgramWrites { get; set; } =
        !string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_CHAIN_SAME_PROGRAM_WRITES"), "0", StringComparison.Ordinal);

    // The rule below (NeedsHazardBarrier up to EndSegment) decides where a barrier may be: EndSegment is its only barrier,
    // so a dispatch that took none before takes none now. There, the barrier is dropped when buffer overlaps between
    // shader accesses are all that asks for it: the guest orders compute dispatches only with its own wait and cache
    // events, which end the chain, so on the GPU these dispatches run concurrently and it does not rely on their order.
    // The barrier stays when the dispatches before it used what the emulator itself must order (an image one of them or
    // this one writes, unguarded indirect arguments, accesses of unknown extent), when the dispatch reads its arguments from bytes written
    // since the last barrier, or when the guest waited or released a completion since the last barrier (it may rely on
    // the order across those). A dropped barrier leaves the earlier dispatches unordered against every later one, and no
    // later barrier makes up for it, with one exception: the first dispatch behind a guest wait or release takes the
    // barrier when one was dropped in front of it, so every order the rule before gave across a wait is still given.
    private readonly List<GuestSpan> _unordered = new();
    private readonly List<GuestSpan> _recordArguments = new();
    private bool _unknownAccesses;
    private bool _indirect;
    private bool _recordUnknownAccesses;
    private bool _recordArgumentsGuarded;
    private bool _dropped;
    private bool _guestSynced;
    private long _guestSyncs;

    private readonly List<GuestSpan> _read = new();
    private readonly List<GuestSpan> _written = new();
    private readonly List<GuestSpan> _atomic = new();
    private readonly List<GuestSpan> _recordRead = new();
    private readonly List<GuestSpan> _recordWritten = new();
    private readonly List<GuestSpan> _recordAtomic = new();
    private readonly List<GuestSpan> _writtenSinceGuard = new();
    private bool _unknownSinceGuard = true;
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

    public bool NeedsHazardBarrier(ResolvedDispatch record, in ShaderStageResources stage, long promotions, bool argumentsGuarded = false)
    {
        _recordArgumentsGuarded = argumentsGuarded;
        if (_open && promotions != _promotions)
        {
            Reset();
        }

        _guestSynced |= _open && record.GuestSyncs != _guestSyncs;
        _guestSyncs = record.GuestSyncs;
        // A dropped barrier is only followed by a guest wait or release here: none is dropped behind one in its segment.
        var orderAcrossGuestSync = _guestSynced && _dropped;
        if (orderAcrossGuestSync)
        {
            _dropped = false;
            _unordered.Clear();
        }

        Collect(record, in stage);
        if (!_open)
        {
            GpuSyncProfile.CountChain(record.HasStorageWrites ? ChainDecision.Start : ChainDecision.Open);
            return record.HasStorageWrites;
        }

        var images = (_recordReadsImages && _wroteImages) || (_recordWritesImages && (_wroteImages || _readImages));
        if (_conservative || _recordConservative || _read.Count > MaxSpans || _written.Count > MaxSpans || _atomic.Count > MaxSpans)
        {
            return EndSegment(ChainDecision.Conservative, images);
        }

        // An atomic access against a plain one is ordered like any other read and write.
        var readAfterWrite = Overlaps(_recordRead, _written) || Overlaps(_recordRead, _atomic) || Overlaps(_recordAtomic, _written);
        var writeAfterRead = Overlaps(_recordWritten, _read) || Overlaps(_recordWritten, _atomic) || Overlaps(_recordAtomic, _read);
        if (!images && !readAfterWrite && !writeAfterRead)
        {
            if (!Overlaps(_recordWritten, _written) && !Overlaps(_recordAtomic, _atomic))
            {
                return NoSegmentEnd(ChainDecision.Skipped, orderAcrossGuestSync);
            }

            // A program without a hash is never "the same program".
            if (SameProgramWrites && _oneProgram && _recordProgram != 0 && _recordProgram == _program)
            {
                return NoSegmentEnd(ChainDecision.SameProgramWrites, orderAcrossGuestSync);
            }
        }

        return EndSegment(ChainDecision.Overlap, images);
    }

    // The rule before takes no barrier here. The barrier taken for a guest wait orders every dispatch in front of it, so
    // the next barrier of the segment may be dropped again.
    private bool NoSegmentEnd(ChainDecision decision, bool orderAcrossGuestSync)
    {
        if (orderAcrossGuestSync)
        {
            _guestSynced = false;
        }

        GpuSyncProfile.CountChain(orderAcrossGuestSync ? ChainDecision.Overlap : decision);
        return orderAcrossGuestSync;
    }

    private bool EndSegment(ChainDecision decision, bool images)
    {
        var keep = _guestSynced || _unknownAccesses || _recordUnknownAccesses || images || _indirect || _unordered.Count > MaxSpans ||
            Overlaps(_recordArguments, _written) || Overlaps(_recordArguments, _atomic) || Overlaps(_recordArguments, _unordered);
        _dropped = !keep;
        if (keep)
        {
            _unordered.Clear();
        }
        else
        {
            AddMerged(_unordered, _written);
            AddMerged(_unordered, _atomic);
        }

        GpuSyncProfile.CountChain(keep ? decision : ChainDecision.Skipped);
        var (readImages, wroteImages) = (_readImages && !keep, _wroteImages && !keep);
        EndSegment();
        _readImages = readImages;
        _wroteImages = wroteImages;
        return keep;
    }

    public bool HoldsGuardedArguments(ulong address, ulong size)
    {
        if (_unknownSinceGuard)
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

    public void NoteGuardPass()
    {
        _writtenSinceGuard.Clear();
        _unknownSinceGuard = false;
    }

    private void NoteWritesSinceGuard()
    {
        if (_unknownSinceGuard)
        {
            return;
        }

        AddMerged(_writtenSinceGuard, _recordWritten);
        AddMerged(_writtenSinceGuard, _recordAtomic);
        _unknownSinceGuard = _recordUnknownAccesses || _writtenSinceGuard.Count > MaxSpans;
    }

    public void Commit(bool deferred, long promotions)
    {
        NoteWritesSinceGuard();
        if (!deferred)
        {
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

        AddMerged(_read, _recordRead);
        AddMerged(_written, _recordWritten);
        AddMerged(_atomic, _recordAtomic);
        _readImages |= _recordReadsImages;
        _wroteImages |= _recordWritesImages;
        _conservative |= _recordConservative;
        _unknownAccesses |= _recordUnknownAccesses;
        _indirect |= _recordArguments.Count != 0 && !_recordArgumentsGuarded;
        _open = true;
        _promotions = promotions;
    }

    private void Reset()
    {
        _dropped = false;
        _unordered.Clear();
        EndSegment();
    }

    private void EndSegment()
    {
        _guestSynced = false;
        _unknownAccesses = false;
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
        if (stage.Program is not { } program)
        {
            _recordConservative = true;
            _recordUnknownAccesses = true;
            return;
        }

        _recordProgram = program.Hash;
        var resources = stage.Resources;
        // Runtime callees and heap accesses can touch resources outside the snapshot below.
        // Keep their barriers until the chain can account for that complete access set.
        if (program.CallRecordCallees.Count != 0 || program.Bindings is { UsesBindlessHeap: true } ||
            stage.CallRecordRanges is { Length: > 0 })
        {
            _recordConservative = true;
            _recordUnknownAccesses = true;
            return;
        }

        // Consecutive dispatches of programs whose LDS is in device memory use the same slots (LocalDataShareSpill).
        if (program.Bindings?.Find(DescriptorBindingKind.GlobalDataShare) is not null ||
            program.Bindings?.Find(DescriptorBindingKind.LocalDataShareSpill) is not null)
        {
            _recordConservative = true;
            _recordUnknownAccesses = true;
        }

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

            if (descriptor.Footprint() is not { } footprint || footprint == 0)
            {
                // No records (a zero footprint): every access is out of range, so loads return zero and stores drop.
                _recordConservative = true;
                _recordUnknownAccesses |= descriptor.Footprint() is null;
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

        if (program.UsesDeviceAddresses && resources.DeviceAddressRanges.Length == 0)
        {
            _recordConservative = true;
            _recordUnknownAccesses = true;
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
