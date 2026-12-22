// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.Gpu.Buffers;

public readonly record struct BufferSliceUse(ulong Address, ulong Size, bool Written, bool Texel, bool InvalidateImages, GpuBuffer Buffer);

// Built from the sealed worker journal before publication. A write or invalidation ends a run.
// Each owner covers a superset of its reads. A dirty page or a pending dump in a gap only forces a replay.
internal sealed class RecordedBufferReadPlan
{
    internal readonly record struct Run(int First, int End, int FirstOwner, int EndOwner, ulong BeginAddress, ulong EndAddress);
    internal readonly record struct Owner(GpuBuffer Buffer, ulong Start, ulong End, bool Texel);

    internal readonly List<Run> Runs = [];
    internal readonly List<Owner> Owners = [];
    private readonly Dictionary<GpuBuffer, int> _indices = new(ReferenceEqualityComparer.Instance);
    private List<BufferSliceUse>? _journal;
    private int _length;

    internal bool Matches(List<BufferSliceUse> journal) =>
        ReferenceEquals(_journal, journal) && _length == journal.Count && Runs.Count != 0;

    internal void Clear()
    {
        _journal = null;
        Runs.Clear();
        Owners.Clear();
        _indices.Clear();
    }

    private static bool CanGroup(in BufferSliceUse use) => !use.Written && !use.InvalidateImages &&
        use.Address != 0 && use.Size != 0 && use.Size <= ulong.MaxValue - use.Address &&
        use.Buffer is not null && use.Buffer.IsInBounds(use.Address, use.Size);

    internal void Build(List<BufferSliceUse> journal)
    {
        Clear();
        _journal = journal;
        _length = journal.Count;
        var uses = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(journal);
        for (var first = 0; first + 1 < uses.Length;)
        {
            if (!CanGroup(uses[first]) || !CanGroup(uses[first + 1]))
            {
                first++;
                continue;
            }
            _indices.Clear();
            var firstOwner = Owners.Count;
            var beginAddress = ulong.MaxValue;
            ulong endAddress = 0;
            var end = first;
            do
            {
                ref readonly var use = ref uses[end++];
                var finish = use.Address + use.Size;
                beginAddress = Math.Min(beginAddress, use.Address);
                endAddress = Math.Max(endAddress, finish);
                if (_indices.TryGetValue(use.Buffer, out var index))
                {
                    var owner = Owners[index];
                    Owners[index] = new(owner.Buffer, Math.Min(owner.Start, use.Address), Math.Max(owner.End, finish),
                        owner.Texel || use.Texel);
                }
                else
                {
                    _indices.Add(use.Buffer, Owners.Count);
                    Owners.Add(new(use.Buffer, use.Address, finish, use.Texel));
                }
            } while (end < uses.Length && CanGroup(uses[end]));
            Runs.Add(new(first, end, firstOwner, Owners.Count, beginAddress, endAddress));
            first = end;
        }
    }
}

// A frozen view of the registered buffers for recording threads that run ahead of the stream order,
// rebuilt by the render thread whenever a registration changed.
public sealed class BufferSnapshot
{
    public static readonly BufferSnapshot Empty = new([], [], [], [], -1);

    private readonly ulong[] _addresses;
    private readonly ulong[] _ends;
    private readonly GpuBuffer[] _buffers;
    private readonly ResourceSlotIdentifier[] _identifiers;

    internal BufferSnapshot(ulong[] addresses, ulong[] ends, GpuBuffer[] buffers, ResourceSlotIdentifier[] identifiers, long serial)
    {
        _addresses = addresses;
        _ends = ends;
        _buffers = buffers;
        _identifiers = identifiers;
        Serial = serial;
    }

    public long Serial { get; }

    public int Count => _addresses.Length;

    // Recording workers can resolve the immutable mapping to an ordered list of owners.
    // A newer registry snapshot owns a different plan. A mutable caller must still match every span.
    private sealed record TouchPlan(GuestSpan[] Spans, ResourceSlotIdentifier[] Owners);
    private TouchPlan? _touchPlan;

    internal void PrepareTouches(List<GuestSpan> spans)
    {
        if (TryGetTouches(spans, out _)) return;
        var copy = spans.ToArray();
        var owners = new List<ResourceSlotIdentifier>();
        var index = 0;
        ulong previousEnd = 0;
        foreach (var span in copy)
        {
            if (!span.IsValid || span.Size == 0 || span.Address < previousEnd) return;
            previousEnd = span.End;
            while (index < Count && _ends[index] <= span.Address) index++;
            for (var next = index; next < Count && _addresses[next] < span.End; next++)
            {
                if (owners.Count == 0 || owners[^1] != _identifiers[next])
                    owners.Add(_identifiers[next]);
            }
        }
        Volatile.Write(ref _touchPlan, new TouchPlan(copy, owners.ToArray()));
    }

    internal bool TryGetTouches(IReadOnlyList<GuestSpan> spans, out ResourceSlotIdentifier[] owners)
    {
        var plan = Volatile.Read(ref _touchPlan);
        if (plan is not null && spans is List<GuestSpan> list &&
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list).SequenceEqual(plan.Spans))
        {
            owners = plan.Owners;
            return true;
        }
        owners = [];
        return false;
    }

    internal bool Overlaps(ulong address, ulong size)
    {
        var index = Array.BinarySearch(_ends, address);
        index = index < 0 ? ~index : index + 1;
        return index < Count && _addresses[index] < address + size;
    }

    public bool TryFind(ulong address, ulong size, out GpuBuffer buffer, out ResourceSlotIdentifier identifier)
    {
        buffer = null!;
        identifier = ResourceSlotIdentifier.Invalid;
        var low = 0;
        var high = _addresses.Length - 1;
        var found = -1;
        while (low <= high)
        {
            var middle = (low + high) >> 1;
            if (_addresses[middle] <= address)
            {
                found = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        if (found < 0 || address + size > _ends[found] || address + size < address)
        {
            return false;
        }

        buffer = _buffers[found];
        identifier = _identifiers[found];
        return true;
    }
}

public sealed unsafe partial class GuestBufferCache
{
    private BufferSnapshot _snapshot = BufferSnapshot.Empty;

    public BufferSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public BufferSnapshot RefreshSnapshot()
    {
        var serial = _registry.RegistrationSerial;
        var current = _snapshot;
        if (current.Serial == serial)
        {
            return current;
        }

        var count = _registry.RegisteredCount;
        var addresses = new ulong[count];
        var ends = new ulong[count];
        var buffers = new GpuBuffer[count];
        var identifiers = new ResourceSlotIdentifier[count];
        for (var index = 0; index < count; index++)
        {
            var identifier = _registry.GetRegisteredIdentifier(index);
            var buffer = _registry.GetBuffer(identifier);
            addresses[index] = buffer.RangeBegin;
            ends[index] = buffer.RangeEnd;
            buffers[index] = buffer;
            identifiers[index] = identifier;
        }

        var snapshot = new BufferSnapshot(addresses, ends, buffers, identifiers, serial);
        Volatile.Write(ref _snapshot, snapshot);
        return snapshot;
    }

    // Whether today's obtain would copy the range into the stream ring instead of binding the cache.
    public bool PrefersStreamCopy(ulong guestAddress, ulong size, bool isTexelBuffer) =>
        _tracker.HasCpuDirtyPages(guestAddress, size) &&
        !(_tracker.MayHaveGpuDirtyPages(guestAddress, size) && _tracker.HasGpuDirtyPages(guestAddress, size)) &&
        (size <= CachingPageSize || (!isTexelBuffer && _tracker.IsCpuWriteHotRange(guestAddress, size))) &&
        !_storeDiff.AnyTracked(guestAddress, size);

    public bool MayHaveImageBytes(ulong guestAddress, ulong size) => RequireImageCache().MayHaveImageBytes(guestAddress, size);

    public bool MayHaveCpuDirtyPages(ulong guestAddress, ulong size) => _tracker.MayHaveCpuDirtyPages(guestAddress, size);

    public long RegionStamp(ulong guestAddress, ulong size) => _registry.RegionStamp(guestAddress, size);

    // Whether TryCopyWordsOnHost would copy, without copying.
    public bool WouldCopyWordsOnHost(ulong destination, ulong source, ulong sourceWords, ulong words) =>
        WouldCopyWordsOnHost(destination, source, sourceWords, words, null, false);

    internal bool WouldCopyWordsOnHost(ulong destination, ulong source, ulong sourceWords, ulong words,
        BufferSnapshot? snapshot, bool recordedWriter)
    {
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

        return CanCopyWordRangesOnHost(destination, size, source, sourceSize, snapshot, recordedWriter, out _);
    }

    internal bool HasBufferOwner(GuestSpan range) => FindOwner(range.Address, range.Size) is not null;

    internal bool HoldsSliceStore(GpuBuffer buffer, ulong address, ulong size)
    {
        var identifier = _registry.FindContainingBuffer(address, size);
        if (!ReferenceEquals(_registry.TryGetRegisteredBuffer(identifier), buffer) || !buffer.IsInBounds(address, size))
        {
            return false;
        }

        TouchBuffer(identifier);
        return true;
    }

    internal bool TryLandRecordedStore(ulong address, ReadOnlySpan<byte> data)
    {
        var size = (ulong)data.Length;
        if (_storeDiff.AnyTracked(address, size))
        {
            return false;
        }

        CompleteGuestPublications?.Invoke(address, size, PublicationAccess.Write);
        using var claim = ReserveGpuWrite(address, size);
        if (!_backing.TryWriteBacking(address, data))
        {
            return false;
        }

        if (_tracker.MayHaveGpuDirtyPages(address, size) && HasGpuDirtyBytes(address, size))
        {
            using (WriteGpuModified())
            {
                _gpuModifiedRanges.Remove(address, size);
            }

            BumpGpuModifiedVersion();
            ClearGpuDirtyPagesOfRemovedRange(address, size);
        }

        return true;
    }

    public bool ValidateSliceBuffers(List<BufferSliceUse> uses)
    {
        foreach (var use in uses)
        {
            var owner = _registry.TryGetRegisteredBuffer(_registry.FindContainingBuffer(use.Address, use.Size));
            if (!ReferenceEquals(owner, use.Buffer) || !use.Buffer.IsInBounds(use.Address, use.Size))
            {
                return false;
            }
        }

        return true;
    }

    private static readonly bool HeldSliceUses = Environment.GetEnvironmentVariable("SHARPEMU_HELD_SLICE_USES") != "0";
    private ObtainMemo[]? _sliceReadProofs;
    private static readonly ThreadCounter _heldSliceUses = new();
    private static readonly ThreadCounter _obtainedSliceUses = new();

    public static string TakeHeldSliceUseReport() =>
        FormattableString.Invariant($"held_uses={_heldSliceUses.Take()}/obtained:{_obtainedSliceUses.Take()}");

    private bool TryHoldSliceUse(in BufferSliceUse use)
    {
        if (!HeldSliceUses || use.Written || use.Texel || use.InvalidateImages || ObtainMemoUse != ObtainMemoMode.On || use.Buffer is null)
        {
            return false;
        }

        CompleteGuestPublications?.Invoke(use.Address, use.Size, PublicationAccess.OverlaidRead);
        var buffer = use.Buffer;
        ResourceSlotIdentifier identifier;
        _sliceReadProofs ??= new ObtainMemo[512];
        // Page-aligned buffers often have equal low address bits.
        var slot = ((ObtainMemoSet(use.Address, use.Size) >> 1) ^ (int)(use.Address >> 12)) & 511;
        ref var proof = ref _sliceReadProofs[slot];
        if (!proof.Holds(use.Address, use.Size) || !ReferenceEquals(proof.Buffer, buffer))
        {
            identifier = _registry.FindContainingBuffer(use.Address, use.Size);
            proof = new ObtainMemo(use.Address, use.Size, identifier, 0, buffer);
        }
        if (!IsCleanOwner(ref proof, use.Address, use.Size)) return false;
        identifier = proof.Identifier;

        TouchBuffer(identifier);
        OverlayGuestPublications?.Invoke(buffer, buffer.Offset(use.Address), use.Address, use.Size);
        _heldSliceUses.Increment();
        return true;
    }

    internal long CpuDirtyEpoch => _tracker.CpuDirtyEpoch;

    // Only the presenter supplies this proof. Its two read callbacks complete or overlay
    // overlapping dumps. Writes, texel reads and invalidations retain their ordered effects.
    internal int ApplyRecordedBufferUses(List<BufferSliceUse> uses, long serial, long? cleanEpoch,
        PendingGuestPublications publications, bool graphics = false, RecordedBufferReadPlan? readPlan = null)
    {
        if (!cleanEpoch.HasValue || !HeldSliceUses || ObtainMemoUse != ObtainMemoMode.On)
        {
            foreach (var use in uses) ApplySliceUse(in use);
            return 0;
        }

        var held = 0;
        var previousOwner = ResourceSlotIdentifier.Invalid;
        var journal = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(uses);
        var start = 0;
        if (graphics && readPlan is not null && readPlan.Matches(uses))
        {
            foreach (var run in readPlan.Runs)
            {
                // Execute earlier writes, uploads and overlays before asking whether this run has any remaining effects.
                ApplyReadSpan(journal[start..run.First], serial, cleanEpoch.Value, publications, graphics,
                    ref previousOwner, ref held);
                if (TrySkipReadRun(readPlan, run, serial, cleanEpoch.Value, publications))
                {
                    held += run.End - run.First;
                    // A full obtain or texel import in the ordinary path would reset this hint.
                    previousOwner = ResourceSlotIdentifier.Invalid;
                    start = run.End;
                }
                else start = run.First;
            }
        }
        ApplyReadSpan(journal[start..], serial, cleanEpoch.Value, publications, graphics,
            ref previousOwner, ref held);
        if (held != 0) _heldSliceUses.Add(held);
        return held;
    }

    private bool TrySkipReadRun(RecordedBufferReadPlan plan, in RecordedBufferReadPlan.Run run, long serial, long cleanEpoch,
        PendingGuestPublications publications)
    {
        if (serial != RegistrationSerial) return false;
        if (!publications.TryGetClearReadSnapshot(run.BeginAddress, run.EndAddress - run.BeginAddress, out var dumps)) return false;
        var epoch = CpuDirtyEpoch;
        for (var i = run.FirstOwner; i < run.EndOwner; i++)
        {
            var owner = plan.Owners[i];
            var buffer = owner.Buffer;
            if (!_registry.UseIsCurrent(buffer.CacheIdentifier, buffer, _retirementPolicy.CurrentTick) || !buffer.ResidencyUseIsCurrent) return false;
            var size = owner.End - owner.Start;
            if ((epoch != cleanEpoch || owner.Texel) && _tracker.MayHaveCpuDirtyPages(owner.Start, size)) return false;
            if (owner.Texel && MayHaveImageBytes(owner.Start, size)) return false;
        }
        // Nothing was touched or recorded while proving the run. If a writer arrived during the checks,
        // start the original path at the first use, including its first touch and its publication callback.
        if (!publications.ReadSnapshotIsCurrent(dumps)) return false;
        if (epoch != CpuDirtyEpoch) return false;
        return true;
    }

    private void ApplyReadSpan(ReadOnlySpan<BufferSliceUse> uses, long serial, long cleanEpoch, PendingGuestPublications publications,
        bool graphics, ref ResourceSlotIdentifier previousOwner, ref int held)
    {
        foreach (ref readonly var use in uses)
        {
            // A preceding full obtain can merge owners, submit or upload. Recheck at the position of each use.
            if (use.Written || (use.Texel && !graphics) || use.InvalidateImages || serial != RegistrationSerial ||
                !use.Buffer.CacheIdentifier.IsValid || !publications.TryGetClearReadSnapshot(use.Address, use.Size, out var readDumps) ||
                ((use.Texel || cleanEpoch != CpuDirtyEpoch) && _tracker.MayHaveCpuDirtyPages(use.Address, use.Size)))
            {
                ApplySliceUse(in use);
                previousOwner = ResourceSlotIdentifier.Invalid;
                continue;
            }

            // No collection tick can change between consecutive fast reads on this thread.
            if (previousOwner != use.Buffer.CacheIdentifier)
            {
                previousOwner = use.Buffer.CacheIdentifier;
                TouchBuffer(previousOwner);
            }
            if (use.Texel)
            {
                // The worker's clean epoch covers plain reads only. A texel read checked its pages above
                // and must still import any current image bytes before overlaying a newly posted dump.
                _ = RequireImageCache().TrySynchronizeBufferFromImage(use.Buffer, use.Address, use.Size);
                previousOwner = ResourceSlotIdentifier.Invalid;
            }
            // A dump may have arrived since the completion check, as in TryHoldSliceUse.
            if (publications.MayNeedNewOverlay(readDumps))
            {
                OverlayGuestPublications?.Invoke(use.Buffer, use.Buffer.Offset(use.Address), use.Address, use.Size);
                previousOwner = ResourceSlotIdentifier.Invalid;
            }
            held++;
        }
    }

    public void ApplySliceUse(in BufferSliceUse use)
    {
        if (TryHoldSliceUse(in use))
        {
            return;
        }

        _obtainedSliceUses.Increment();
        _ = ObtainBuffer(use.Address, use.Size, use.Written, use.Texel, allowStream: false);
        if (use.InvalidateImages)
        {
            RequireImageCache().InvalidateMemoryFromGpu(use.Address, use.Size);
        }
        else if (use.Written)
        {
            RequireImageCache().InvalidateMemoryCopiesFromGpu(use.Address, use.Size);
        }
    }
}
