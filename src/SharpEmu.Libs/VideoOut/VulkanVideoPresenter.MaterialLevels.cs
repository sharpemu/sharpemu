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
        bool MaterializationProgram.ILevelReader.CanSkipFullGuard =>
            OnCommandThread && !OnResolveWorker && _guestPublications.NoPendingRanges;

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
