// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private const int MostOverlays = 16;
        private StoreOverlay? _storeOverlay;
        private (ulong Address, ulong Size, long Newest) _lastOverlay;
        private string? _handOverRefusal;

        private sealed class StoreOverlay
        {
            private readonly HashSet<ulong> _words = [];
            private readonly List<byte> _bytes = [];
            private readonly List<BufferCopy> _known = [];
            private readonly List<BufferCopy> _times = [];

            public ReadOnlySpan<byte> Bytes => CollectionsMarshal.AsSpan(_bytes);
            public Span<BufferCopy> Known => CollectionsMarshal.AsSpan(_known);
            public ReadOnlySpan<BufferCopy> Times => CollectionsMarshal.AsSpan(_times);

            public void Begin()
            {
                _words.Clear();
                _bytes.Clear();
                _known.Clear();
                _times.Clear();
            }

            public void AddBehind(PendingGuestPublications.Entry store, ulong targetOffset, ulong address, ulong size)
            {
                Span<byte> value = stackalloc byte[sizeof(ulong)];
                BinaryPrimitives.WriteUInt64LittleEndian(value, store.Value);
                ReadOnlySpan<byte> bytes = store.Payload is { } payload ? payload : value[..(int)store.Size];
                var end = Math.Min(store.End, address + size);
                for (var next = Math.Max(store.Address, address); next < end; next += sizeof(uint))
                {
                    var first = next;
                    while (next < end && _words.Add(next / sizeof(uint))) next += sizeof(uint);
                    if (next == first) continue;
                    var inStore = first - store.Address;
                    if (store.Clock) _times.Add(new BufferCopy((ulong)store.GpuSlot + inStore, targetOffset + (first - address), next - first));
                    else
                    {
                        _known.Add(new BufferCopy((ulong)_bytes.Count, targetOffset + (first - address), next - first));
                        _bytes.AddRange(bytes[(int)inStore..(int)(next - store.Address)]);
                    }
                }
            }
        }

        private bool TryHandOver(ulong address, ulong size, bool isWritten)
        {
            _handOverRefusal = null;
            if (!_guestPublications.HasPendingClocks || _endOfPipeClock is not { StoresTimes: true } clock || OnCommandThread || _scheduler.PublishesMemory) return false;
            // The query of a time that has been read already can belong to another clock by now.
            LandTimes(address, size);
            var stores = _guestPublications.StoresWithClock(address, size);
            if (stores.Length == 0) return false;
            var isPending = false;
            foreach (var store in stores)
            {
                _handOverRefusal = HandOverRefusal(store, address, size, isWritten);
                if (_handOverRefusal is not null) return false;
                isPending |= store.Clock && !_scheduler.IsTickKnownComplete(store.Tick);
            }

            if (!isPending) return false;
            foreach (var store in stores)
            {
                if (!store.Clock || store.GpuSlot >= 0 || IsReplaced(store, stores)) continue;
                if (clock.TryStoreTime(store.Query, out store.GpuSlot)) continue;
                _handOverRefusal = "slots";
                return false;
            }

            var overlay = (address, size, stores[^1].Ordinal);
            if (!isWritten && _lastOverlay != overlay) _bufferCache.ForgetStreamCopy(address, size);
            if (!isWritten) _lastOverlay = overlay;
            return true;
        }

        private string? HandOverRefusal(PendingGuestPublications.Entry store, ulong address, ulong size, bool isWritten)
        {
            if (!store.Clock && !store.DeferredLabel && store is not { HeldWrite: true, Payload: not null }) return "unknown bytes";
            var (first, end) = (Math.Max(store.Address, address), Math.Min(store.End, address + size));
            if (((store.Address | store.Size | first | end) & (sizeof(uint) - 1)) != 0) return "alignment";
            if (!isWritten) return store.Overlays < MostOverlays ? null : "overlays";
            if (first != store.Address || end != store.End) return "outside";
            return _bufferCache.CanStoreInStream(store.Address, store.Size) && !_imageCache.MayOverlapMetadata(store.Address, store.Size) ? null : "image or shader stores";
        }

        private bool IsReplaced(PendingGuestPublications.Entry time, ReadOnlySpan<PendingGuestPublications.Entry> stores)
        {
            if (!time.Time) return false;
            foreach (var store in stores)
                if (!store.Time && store.Ordinal < time.Ordinal && store.Address == time.Address && store.Size == time.Size && store.Value == time.Value) return false;
            return !HoldsPacketTime(time);
        }

        private bool TryOverlayStores(GpuBuffer target, ulong targetOffset, ulong address, ulong size)
        {
            var stores = _guestPublications.StoresWithClock(address, size);
            if (!TryRecordStores(target, targetOffset, address, size, stores)) return false;
            foreach (var store in stores)
                if (store.Clock) store.Overlays++;
            Interlocked.Increment(ref GuestBufferCache.OverlaidReads);
            return true;
        }

        private void StoreInProgramBuffer(GpuBuffer target, ulong targetOffset, ulong address, ulong size)
        {
            if (_scheduler.PublishesMemory) return;
            var stores = _guestPublications.StoresWithClock(address, size);
            if (!TryRecordStores(target, targetOffset, address, size, stores)) return;
            foreach (var store in stores)
            {
                if (!store.Time || store.IsGpuTime) _bufferCache.NoteStoredInStream(target, store.Address, store.Size);
                _guestPublications.TakeIntoStream(store);
            }
        }

        private bool TryRecordStores(GpuBuffer target, ulong targetOffset, ulong address, ulong size, ReadOnlySpan<PendingGuestPublications.Entry> stores)
        {
            if (stores.IsEmpty) return false;
            var overlay = _storeOverlay ??= new();
            overlay.Begin();
            for (var index = stores.Length - 1; index >= 0; index--)
            {
                var store = stores[index];
                if (IsReplaced(store, stores)) continue;
                if (store is { Clock: true, IsGpuTime: false }) return false;
                overlay.AddBehind(store, targetOffset, address, size);
            }

            if (!overlay.Bytes.IsEmpty)
            {
                var (staging, offset) = _bufferCache.StageBytes(overlay.Bytes);
                foreach (ref var region in overlay.Known) region.SrcOffset += offset;
                RecordDumpOverlay(staging, target, overlay.Known);
            }

            if (!overlay.Times.IsEmpty) RecordDumpOverlay(_endOfPipeClock!.Times, target, overlay.Times);
            return true;
        }
    }
}
