// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private const int StorePageShift = 12;

        private List<PendingGuestPublications.Entry>? _publishedEntries;
        private List<GuestWordStore>? _pageStores;
        private ulong _pageStoresBegin;
        private ulong _pageStoresEnd;

        private readonly record struct GuestPublication(PendingGuestPublications.Entry Entry, OcclusionDump? Dump, ulong Value, Action? Publish);

        private void PublishStores(ReadOnlySpan<GuestPublication> publications)
        {
            var entries = _publishedEntries ??= new();
            var stores = _pageStores ??= new();
            var wakes = false;
            try
            {
                entries.Clear();
                stores.Clear();
                foreach (ref readonly var publication in publications)
                {
                    entries.Add(publication.Entry);
                    wakes |= publication.Dump is not null;
                }

                _guestPublications.BeginPublishing(entries);
                foreach (ref readonly var publication in publications)
                {
                    if (publication.Dump is { } dump) AddStores(dump);
                    else AddStore(publication.Entry.Address, publication.Value, (int)publication.Entry.Size);
                }

                LandStores();
                _guestPublications.FinishPublishing(entries);
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }

            wakes |= Interlocked.Exchange(ref _partialLabelReadBlocked, 0) != 0;
            if (wakes || !_guestPublications.HasQueue(publications[0].Entry.Queue)) WakePublicationConsumers();
        }

        private void AddStore(ulong address, ulong value, int size)
        {
            var stores = _pageStores!;
            var end = address + (ulong)size;
            if (stores.Count != 0 && (Math.Min(address, _pageStoresBegin) >> StorePageShift != (Math.Max(end, _pageStoresEnd) - 1) >> StorePageShift)) LandStores();
            _pageStoresBegin = stores.Count == 0 ? address : Math.Min(address, _pageStoresBegin);
            _pageStoresEnd = stores.Count == 0 ? end : Math.Max(end, _pageStoresEnd);
            stores.Add(new GuestWordStore(address, value, size));
        }

        private void LandStores()
        {
            var stores = CollectionsMarshal.AsSpan(_pageStores);
            if (stores.Length == 0) return;
            var size = _pageStoresEnd - _pageStoresBegin;
            if (stores.Length == 1 || !ReachesOnlyBuffers(_pageStoresBegin, size) || GuestGpuMemoryHook.Current?.TryStoreWords(stores, _pageStoresBegin, size) != true)
            {
                Span<byte> bytes = stackalloc byte[sizeof(ulong)];
                foreach (ref readonly var store in stores)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(bytes, store.Value);
                    if (!_guestMemory.TryWrite(store.Address, bytes[..store.Size]))
                        throw SubmissionScheduler.Fatal($"Cannot publish a GPU result or label: address=0x{store.Address:X16} size={store.Size}.");
                }
            }

            _pageStores!.Clear();
        }

        private bool ReachesOnlyBuffers(ulong address, ulong size) =>
            !GuestWriteWatch.Armed && _bufferCache is { ImageCache: not null } && !_bufferCache.MayHaveGpuDirtyPages(address, size) && _imageCache.IgnoresCpuWrites(address, size);
    }
}
