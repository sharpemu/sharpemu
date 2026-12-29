// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    // Page proofs never span a callback, a slow read, or another level.
    private sealed partial class Presenter : MaterializationProgram.ILevelReader
    {
        bool MaterializationProgram.ILevelReader.TryReadBeforeDispatch(ulong address, Span<byte> bytes)
        {
            var size = (ulong)bytes.Length;
            if (!OnCommandThread || OnResolveWorker || _translation.PendingWrites is not { } pending ||
                !TryGetCleanReadPage(address, size, out var page, out _) || !pending.HasPending(address, size)) return false;

            var thread = _commandThread!;
            var through = thread.OrderedThrough;
            var released = pending.Released;
            if (through == long.MaxValue || pending.HasUnknownExtent || _bufferCache.HasUnreportedStores ||
                (released < through && pending.HasPendingBetween(address, size, released, through + 1)) ||
                thread.HasPendingStores(address, size) || thread.HasShadow(address, size) || thread.HasPendingRange(address, size) ||
                HasPendingMemoryPublication(address, size) || _guestBacking?.BackingAliasSnapshot is not { } mapping) return false;

            // Ownership is published before marks retire. Discard the entire read if a writer lands during the copy.
            var version = _bufferCache.GpuModifiedVersion;
            var stamp = Gpu.Direct.GuestChangeStamps.OfPage(page >> 12);
            if (IsGpuOwnedForCleanRead(address, size) || _bufferCache.MayHoldShaderStores(address, size) ||
                !_guestMemory.CanRead(address, size) || !_guestMemory.TryRead(address, bytes)) return false;
            Thread.MemoryBarrier();
            return !HasPendingMemoryPublication(address, size) && !IsGpuOwnedForCleanRead(address, size) &&
                stamp == Gpu.Direct.GuestChangeStamps.OfPage(page >> 12) && ReferenceEquals(mapping, _guestBacking.BackingAliasSnapshot) &&
                !_bufferCache.MayHoldShaderStores(address, size) && released == pending.Released && version == _bufferCache.GpuModifiedVersion;
        }

        bool MaterializationProgram.ILevelReader.CanSkipFullGuard =>
            OnCommandThread && !OnResolveWorker && _guestPublications.NoPendingRanges;

        // Preparation batches round trips only across readback windows.
        bool MaterializationProgram.ILevelReader.NeedsPreparation(MaterializationProgram.WordRun[] runs, ulong[] addresses)
        {
            if (!OnCommandThread || OnResolveWorker) return false;
            var window = addresses[0] >> WordReadbackWindowShift;
            foreach (ref readonly var run in runs.AsSpan())
            {
                var start = addresses[run.Start];
                if (start >> WordReadbackWindowShift != window ||
                    (start + (uint)(run.Bytes - sizeof(uint))) >> WordReadbackWindowShift != window) return true;
            }
            return false;
        }

        bool MaterializationProgram.ILevelReader.TryLevel(MaterializationProgram.WordRun[] runs, ulong[] addresses,
            int[] targets, int[] offsets, ulong[] values, bool[] valid)
        {
            if (!OnCommandThread || OnResolveWorker || runs.Length > 128 || _commandReads is not { } pages ||
                _guestBacking is not { } backing || backing.BackingAliasSnapshot is not { } snapshot) return false;

            // Collect only previously resolved aliases. No dereference before the
            // lease and snapshot check. A miss leaves all registers untouched.
            Span<ulong> pointers = stackalloc ulong[runs.Length];
            ulong last = ulong.MaxValue, alias = 0;
            for (var r = 0; r < runs.Length; r++)
            {
                ref readonly var run = ref runs[r];
                var address = addresses[run.Start];
                if (!TryGetCleanReadPage(address, (uint)run.Bytes, out var page, out var slot)) return false;
                if (last != page)
                {
                    slot = TaggedSlot(pages, page, slot);
                    if (pages.Tags[slot] != page + 1 || !ReferenceEquals(snapshot, pages.Snapshots[slot]) ||
                        (alias = pages.Aliases[slot]) == 0 || HasPendingMemoryPublication(page, CleanReadPageBytes) ||
                        !MayBeCleanReadPage(page)) return false;
                    last = page;
                }
                pointers[r] = alias + (address - page);
            }

            if (!backing.TryEnterBackingAliasAccess(out var lease)) return false;
            try
            {
                if (!ReferenceEquals(snapshot, backing.BackingAliasSnapshot)) return false;
                for (var r = 0; r < runs.Length; r++)
                {
                    ref readonly var run = ref runs[r];
                    var source = (byte*)pointers[r];
                    for (var i = run.Start; i < run.End; i++)
                    {
                        var target = targets[i];
                        values[target] = Unsafe.ReadUnaligned<uint>(source + offsets[i]);
                        valid[target] = true;
                    }
                }
                return true;
            }
            finally { backing.ExitBackingAliasAccess(lease); }
        }

        bool MaterializationProgram.ILevelReader.TryGuard(ulong address, Span<uint> words)
        {
            const ulong size = 4 * sizeof(uint);
            if (!OnCommandThread || OnResolveWorker || words.Length != 4 ||
                !TryGetCleanReadPage(address, size, out var page, out _) || HasPendingMemoryPublication(page, CleanReadPageBytes) ||
                !_guestMemory.CanRead(address, size) || IsGpuOwnedForCleanRead(address, size) ||
                IsPendingOnCommandThread(address, size) || _commandThread!.HasPendingRange(address, size) ||
                _commandThread.HasPendingStores(address, size)) return false;
            return _commandThread.ReadOverlay(address, MemoryMarshal.AsBytes(words));
        }
    }
}
