// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Kernel;

namespace SharpEmu.Libs.Gpu.Buffers;

// A read binding over a range the title maps only in pieces: it reserves a large range of address space and maps parts of
// it, and a buffer descriptor covers the whole reserve. A shader reads the mapped pages and finds their data; a page
// between them reads zeros. A Vulkan buffer cannot span pages without memory, so such a binding goes to one sparse arena
// over the whole span: every mapped run lives in the arena (its blocks bound to real memory), and the blocks between
// runs stay on the arena's zero block.
public sealed unsafe partial class GuestBufferCache
{
    internal delegate bool SparseSpanResolver(ulong address, ulong size, ulong limit, List<GuestSpan> mapped, out ulong begin, out ulong end);

    // The largest span one arena takes for such a binding.
    internal const ulong SparseSpanLimit = 16UL << 30;

    // Where the mapped runs and the span come from: the kernel's mapping table, unless a test supplies its own.
    internal SparseSpanResolver ResolveSparseSpan { get; set; } = KernelMemoryCompatExports.TryResolveSparseSpan;

    // Marks a binding source kept whole over unmapped pages: it has no single cache buffer until ObtainSparseBinding.
    public static readonly ResourceSlotIdentifier SparseBindingId = new(uint.MaxValue, uint.MaxValue);

    private readonly List<GuestSpan> _sparseRuns = [];

    // How the render thread bound such a range: the runs in their arena, or without runs the mapped prefix.
    internal sealed record SparseBinding(GuestSpan[] Runs, ulong Prefix);

    private const int RememberedSparseBindings = 4096;
    private readonly ConcurrentDictionary<GuestSpan, SparseBinding> _sparseBindings = new();

    // A worker binds the range the same way, and the join asks whether the render thread still would.
    internal SparseBinding? RememberedSparseBinding(GuestSpan range) => _sparseBindings.GetValueOrDefault(range);

    internal void RememberMappedPrefix(GuestSpan range, ulong prefix)
    {
        if (RememberedSparseBinding(range) is { Runs.Length: 0 } known && known.Prefix == prefix) return;
        var binding = new SparseBinding([], prefix);
        if (SparseBindingHolds(range, binding)) RememberSparseBinding(range, binding);
    }

    private void RememberSparseBinding(GuestSpan range, SparseBinding binding)
    {
        if (_sparseBindings.Count >= RememberedSparseBindings) _sparseBindings.Clear();
        _sparseBindings[range] = binding;
    }

    // Forgets one that does not.
    internal bool SparseBindingHolds(GuestSpan range, SparseBinding binding)
    {
        var holds = TryResolveSparseBinding(range.Address, range.Size, _sparseRuns, out var begin, out var end) && (binding.Runs.Length != 0
            ? FindArena(begin, end) is not null && _sparseRuns.SequenceEqual(binding.Runs)
            : FindArena(begin, end) is null && !CanCreateArena(begin, end) && _sparseRuns[0] == new GuestSpan(range.Address, binding.Prefix));
        if (!holds) _sparseBindings.TryRemove(range, out _);
        return holds;
    }

    // The size a read binding over [guestAddress, guestAddress + size) keeps when the range is not mapped throughout:
    // size itself when the range lies in a span of mapped runs and reservations, or 0 when the caller keeps the mapped
    // prefix. Whether an arena takes the span is settled when the range is bound (ObtainSparseBinding).
    public ulong SparseBindingSize(ulong guestAddress, ulong size) =>
        TryResolveSparseBinding(guestAddress, size, _sparseRuns, out _, out _) ? size : 0;

    // Binds [guestAddress, guestAddress + size) as one range of its span's arena. Every mapped run is brought into the
    // arena and synchronized as for a read binding. Null when the span or a run cannot be placed in an arena; the caller
    // then binds the mapped prefix.
    public (GpuBuffer Buffer, ulong Offset, ulong Available)? ObtainSparseBinding(ulong guestAddress, ulong size, bool isTexelBuffer = false)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("sparse buffer obtain");
        }

        if (_scheduler.Current.IsInvalid)
        {
            throw SubmissionScheduler.Fatal("A sparse buffer request requires a command buffer that is recording.");
        }

        var runs = new List<GuestSpan>();
        if (!TryResolveSparseBinding(guestAddress, size, runs, out var begin, out var end) || ObtainSpanArena(begin, end) is not { } arena)
        {
            return null;
        }

        GpuBuffer? owner = null;
        foreach (var run in runs)
        {
            CompleteGuestPublications?.Invoke(run.Address, run.Size, PublicationAccess.OverlaidRead);
            var identifier = _registry.FindContainingBuffer(run.Address, run.Size);
            if (!identifier.IsValid || !ReferenceEquals(_registry.GetBuffer(identifier).Arena, arena))
            {
                identifier = CreateBuffer(run.Address, run.Size, arena);
                if (!identifier.IsValid)
                {
                    return null;
                }
            }

            var buffer = _registry.GetBuffer(identifier);
            TouchBuffer(identifier);
            _ = SynchronizeBuffer(buffer, run.Address, run.Size, isWritten: false, isTexelBuffer, preserveCpuWriteHotPages: false);
            OverlayGuestPublications?.Invoke(buffer, buffer.Offset(run.Address), run.Address, run.Size);
            owner = buffer;
        }

        if (owner is null)
        {
            return null;
        }

        var range = new GuestSpan(guestAddress, size);
        if (RememberedSparseBinding(range) is not { } known || !runs.SequenceEqual(known.Runs)) RememberSparseBinding(range, new SparseBinding([.. runs], 0));
        // Every arena buffer names the arena's handle with CpuAddress = the arena base, so any of them addresses the span.
        return (owner, owner.Offset(guestAddress), arena.Base + arena.Size - guestAddress);
    }

    private bool TryResolveSparseBinding(ulong guestAddress, ulong size, List<GuestSpan> runs, out ulong begin, out ulong end)
    {
        begin = end = 0;
        if (!SparseArenasEnabled || !SparseGuestArena.IsSupported(_device) || !IsValidRange(guestAddress, size) ||
            !ResolveSparseSpan(guestAddress, size, SparseSpanLimit, runs, out begin, out end) || runs.Count == 0)
        {
            return false;
        }

        foreach (var run in runs)
        {
            // A mapped run without backing has no bytes to upload; the binding keeps its mapped prefix.
            if (!_backing.IsBackedRange(run.Address, run.Size))
            {
                return false;
            }
        }

        return true;
    }

    private SparseGuestArena? FindArena(ulong begin, ulong end)
    {
        foreach (var arena in _arenas.Values)
        {
            if (arena.Contains(begin, end))
            {
                return arena;
            }
        }

        return null;
    }

    // The guest range the arena for [begin, end) covers: the mapping that holds the range, or, when the range runs out of it,
    // that mapping joined with the backed ones that touch it. It joins past the range too, up to SparseSpanLimit, because
    // arenas never grow or overlap: a later range that runs further would otherwise need a standalone copy. It stops at a gap
    // and at another arena.
    private (ulong Begin, ulong End) ArenaSpan(ulong begin, ulong end, ulong mappingBegin, ulong mappingEnd)
    {
        if (begin >= (mappingBegin & ~(CachingPageSize - 1)) && end <= mappingEnd)
        {
            return (mappingBegin, mappingEnd);
        }

        var (first, last) = (mappingBegin, mappingEnd);
        // The part the range needs comes first, so the limit cannot spend itself on the other side.
        JoinMappings(ref first, ref last, begin, end);
        JoinMappings(ref first, ref last, 0, ulong.MaxValue);
        return (first, last);
    }

    private void JoinMappings(ref ulong first, ref ulong last, ulong begin, ulong end)
    {
        while (last < end && _backing.TryGetMappingBounds(last, out var nextBegin, out var nextEnd) && nextBegin == last &&
               nextEnd - first <= SparseSpanLimit && _backing.IsBackedView(nextBegin) && !OverlapsArena(nextBegin, nextEnd))
        {
            last = nextEnd;
        }

        while (first > begin && _backing.TryGetMappingBounds(first - 1, out var previousBegin, out var previousEnd) && previousEnd == first &&
               last - previousBegin <= SparseSpanLimit && _backing.IsBackedView(previousBegin) && !OverlapsArena(previousBegin, previousEnd))
        {
            first = previousBegin;
        }
    }

    // Arenas never overlap: a guest byte lives in at most one of them.
    private bool OverlapsArena(ulong begin, ulong end)
    {
        foreach (var arena in _arenas.Values)
        {
            if (begin < arena.Base + arena.Size && arena.Base < end)
            {
                return true;
            }
        }

        return false;
    }

    private bool CanCreateArena(ulong begin, ulong end) => !_arenasRefused.Contains(begin) && !OverlapsArena(begin, end);

    private SparseGuestArena? ObtainSpanArena(ulong begin, ulong end)
    {
        if (FindArena(begin, end) is { } existing)
        {
            return existing;
        }

        if (!CanCreateArena(begin, end))
        {
            return null;
        }

        // Small spans lie side by side, and an arena is some blocks long. From the start of its first block it also holds the spans in front of
        // this one, for which there would be no room before it.
        var first = begin & ~(SparseGuestArena.MinGranule - 1);
        if (OverlapsArena(first, begin)) first = begin;
        var created = SparseGuestArena.TryCreate(_device, _scheduler, first, end);
        if (created is null || OverlapsArena(created.Base, created.Base + created.Size))
        {
            created?.Release();
            _arenasRefused.Add(begin);
            Console.Error.WriteLine(
                $"[GPU][WARN] No sparse arena for the partly mapped span 0x{begin:X}-0x{end:X}; its bindings keep their mapped prefix.");
            return null;
        }

        _arenas[created.Base] = created;
        Console.Error.WriteLine(
            $"[GPU][INFO] Sparse arena for the partly mapped span 0x{begin:X}-0x{end:X}: size=0x{created.Size:X} device_address=0x{created.DeviceAddress:X}");
        return created;
    }
}
