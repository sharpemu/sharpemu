// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.Vulkan;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private struct DirectMemory(DirectMemoryReader owner) : IDirectTableMemory
    {
        private readonly DirectMemoryReader _owner = owner;
        private readonly DirectMemoryReader.Page* _pages = owner.Pages;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte* Resolve(ulong address, uint bytes)
        {
            var page = address >> DirectMemoryReader.PageShift;
            var offset = (uint)address & (DirectMemoryReader.PageBytes - 1);
            var entry = _pages + (page & (DirectMemoryReader.PageSlots - 1));
            return entry->Tag == page && offset + bytes <= DirectMemoryReader.PageBytes && entry->Stamp == GuestChangeStamps.OfPage(page)
                ? entry->Pointer + offset
                : _owner.Resolve(address, bytes);
        }
    }

    private sealed class DirectMemoryReader : IDisposable
    {
        internal const int PageShift = 12;
        internal const uint PageBytes = 1 << PageShift;
        internal const ulong PageSlots = 1 << 13;
        private const int RangeBits = 13;
        private const nuint ArenaBytes = 4 << 20;

        [StructLayout(LayoutKind.Sequential, Size = 32)]
        internal struct Page
        {
            public ulong Tag;
            public byte* Pointer;
            public int Stamp;
        }

        [StructLayout(LayoutKind.Sequential, Size = 32)]
        private struct Range
        {
            public ulong Address;
            public byte* Pointer;
            public uint Bytes;
            public int Stamp;
            public long Order;
        }

        private readonly Presenter _presenter;
        private readonly Range* _ranges;
        private readonly byte* _arena;
        private nuint _arenaUsed;
        private object? _snapshot;
        private int _lease;
        private bool _leased;
        private long _submissions;
        private long _order;

        internal readonly Page* Pages;

        internal DirectMemoryReader(Presenter presenter)
        {
            _presenter = presenter;
            Pages = (Page*)NativeMemory.AlignedAlloc((nuint)PageSlots * (nuint)sizeof(Page), 64);
            _ranges = (Range*)NativeMemory.AlignedAlloc((1 << RangeBits) * (nuint)sizeof(Range), 64);
            _arena = (byte*)NativeMemory.AlignedAlloc(ArenaBytes, 64);
            Forget();
        }

        public void Dispose()
        {
            NativeMemory.AlignedFree(Pages);
            NativeMemory.AlignedFree(_ranges);
            NativeMemory.AlignedFree(_arena);
        }

        internal void NoteSubmission() => _submissions++;

        private void Forget()
        {
            NativeMemory.Clear(Pages, (nuint)PageSlots * (nuint)sizeof(Page));
            ForgetRanges();
        }

        private void ForgetRanges()
        {
            NativeMemory.Clear(_ranges, (1 << RangeBits) * (nuint)sizeof(Range));
            _arenaUsed = 0;
        }

        internal bool Begin()
        {
            _order = _presenter.DirectOrder + _submissions;
            return Enter();
        }

        internal void End()
        {
            if (!_leased) return;
            _leased = false;
            _presenter.LeaveDirectBacking(_lease);
        }

        private bool Enter()
        {
            if (!_presenter.TryEnterDirectBacking(out _lease, out var snapshot)) return false;
            _leased = true;
            if (!ReferenceEquals(snapshot, _snapshot))
            {
                Forget();
                _snapshot = snapshot;
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal byte* Resolve(ulong address, uint bytes)
        {
            if (!_leased) return null;
            var page = address >> PageShift;
            var last = (address + bytes - 1) >> PageShift;
            var stamp = GuestChangeStamps.OfPage(page);
            if (last != page) stamp = unchecked(stamp + GuestChangeStamps.OfPage(last));
            var range = _ranges + ((((address >> 2) * 0x9E37_79B9_7F4A_7C15ul) ^ (bytes * 0xC2B2_AE3D_27D4_EB4Ful)) >> (64 - RangeBits));
            if (range->Address == address && range->Bytes == bytes && range->Stamp == stamp && range->Order == _order) return range->Pointer;

            End();
            try
            {
                if (last == page && _presenter.TryResolveDirectPage(page << PageShift, out var alias))
                {
                    var entry = Pages + (page & (PageSlots - 1));
                    entry->Tag = page;
                    entry->Pointer = (byte*)alias;
                    entry->Stamp = stamp;
                }
                else
                {
                    var size = (bytes + 63u) & ~63u;
                    if (_arenaUsed + size > ArenaBytes) ForgetRanges();
                    var target = _arena + _arenaUsed;
                    if (!_presenter.TryReadDirectRange(address, new Span<byte>(target, (int)bytes))) return null;
                    _arenaUsed += size;
                    range->Address = address;
                    range->Pointer = target;
                    range->Bytes = bytes;
                    range->Stamp = stamp;
                    range->Order = _order;
                }
            }
            finally
            {
                if (!Enter()) _snapshot = null;
            }

            if (!_leased) return null;
            var resolved = Pages + (page & (PageSlots - 1));
            if (resolved->Tag == page && resolved->Stamp == stamp && last == page) return resolved->Pointer + (address & (PageBytes - 1));
            return range->Address == address && range->Bytes == bytes && range->Stamp == stamp && range->Order == _order ? range->Pointer : null;
        }
    }

    private sealed partial class Presenter
    {
        private DirectMemoryReader? _directMemory;

        public long DirectOrder => _commandThread!.OrderPoints;

        public void RunBetweenDirectDraws() => RunRelayBetweenCommandItems();

        internal bool TryEnterDirectBacking(out int lease, out object? snapshot)
        {
            lease = 0;
            snapshot = null;
            if (_guestBacking is not { } backing || !backing.TryEnterBackingAliasAccess(out lease)) return false;
            snapshot = backing.BackingAliasSnapshot;
            if (snapshot is not null) return true;
            backing.ExitBackingAliasAccess(lease);
            return false;
        }

        internal void LeaveDirectBacking(int lease) => _guestBacking.ExitBackingAliasAccess(lease);

        internal bool TryResolveDirectPage(ulong address, out ulong alias)
        {
            alias = 0;
            return new GuestSpan(address, CleanReadPageBytes).IsValid && !HasPendingMemoryPublication(address, CleanReadPageBytes) && MayBeCleanReadPage(address) &&
                _guestMemory.CanRead(address, CleanReadPageBytes) && !_bufferCache.HasGpuDirtyBytes(address, CleanReadPageBytes) &&
                !IsPendingOnCommandThread(address, CleanReadPageBytes) &&
                _guestBacking.TryResolveBackingAlias(address, CleanReadPageBytes, out alias) && alias != 0;
        }

        internal bool TryReadDirectRange(ulong address, Span<byte> destination)
        {
            if (TryPeekResidentGuestBytes(address, destination)) return true;
            if (RenderPhaseProfile.Enabled) DirectDrawTally.NoteUnread(UnreadReason(address, (ulong)destination.Length), address);
            return false;
        }

        private string UnreadReason(ulong address, ulong size) =>
            HasPendingMemoryPublication(address, size) ? "publication"
            : !_guestMemory.CanRead(address, size) ? "unmapped"
            : _commandThread!.HasPendingRange(address, size) ? "queued_range"
            : IsPendingOnCommandThread(address, size) ? "queued_write"
            : IsGpuOwnedForWorkerRead(address, size) ? "gpu_owned"
            : "changed";

        public void NoteDirectSubmission() => _directMemory?.NoteSubmission();

        private byte[]? _dispatchWords;

        // Keep a live alias only for this dispatch. Where something is queued over the page, the command reader
        // looks at the bytes themselves; the table takes them before it asks for the next group.
        private struct DispatchMemory(Presenter owner, object? mapping) : IDirectTableMemory
        {
            private ulong _page = ulong.MaxValue;
            private byte* _alias;
            private int _lease;

            public byte* Resolve(ulong address, uint bytes)
            {
                if (TryGetCleanReadPage(address, bytes, out var page, out _))
                {
                    if (page == _page) return _alias + (address - page);
                    End();
                    if (owner.TryResolveDirectPage(page, out var alias) && !owner._bufferCache.MayHoldShaderStores(page, CleanReadPageBytes) &&
                        !owner._imageCache.HasGpuModifiedImageBytes(page, CleanReadPageBytes) && owner.TryEnterDirectBacking(out _lease, out var snapshot))
                    {
                        _alias = (byte*)alias;
                        if (!ReferenceEquals(mapping, snapshot)) return null;
                        _page = page;
                        return _alias + (address - page);
                    }
                }

                End();
                var words = owner._dispatchWords ??= GC.AllocateUninitializedArray<byte>(DirectTable.MaximumGroupBytes, pinned: true);
                return owner.TryReadDirectRange(address, words.AsSpan(0, (int)bytes)) ? (byte*)Unsafe.AsPointer(ref words[0]) : null;
            }

            public void End()
            {
                if (_alias != null) owner.LeaveDirectBacking(_lease);
                _alias = null;
                _page = ulong.MaxValue;
            }
        }

        public bool TryEvaluateDirect(DirectTable table, ReadOnlySpan<uint> userData, ulong shaderBase, uint* output, ulong* registers, DirectVertexInput? vertices)
        {
            if (table.Compute)
            {
                if (!ReferenceEquals(_guestMemory, _guestBacking) || _gpuCommandProfile is { PerCommandMarkers: true } || GpuHangReport.Enabled)
                    return false;
                var live = new DispatchMemory(this, _guestBacking.BackingAliasSnapshot);
                try
                {
                    fixed (uint* words = userData) return table.TryEvaluate(ref live, words, userData.Length, shaderBase, output, registers);
                }
                finally { live.End(); }
            }

            var reader = _directMemory ??= new DirectMemoryReader(this);
            if (!reader.Begin()) return false;
            try
            {
                var memory = new DirectMemory(reader);
                fixed (uint* words = userData)
                    return table.TryEvaluate(ref memory, words, userData.Length, shaderBase, output, registers) && (vertices is null || vertices.TryEvaluate(ref memory, words, output));
            }
            finally
            {
                reader.End();
            }
        }
    }
}
