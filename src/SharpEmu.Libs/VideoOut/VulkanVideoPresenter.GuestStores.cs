// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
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
        private Action<ReadOnlySpan<PendingGuestPublications.Entry>>? _landStores;

        // A label can be taken back as soon as it lands. Retire it before writing the next range.
        private void LandStores(ReadOnlySpan<PendingGuestPublications.Entry> entries)
        {
            if (entries.IsEmpty) return;
            var wakes = false;
            try
            {
                _guestPublications.ThrowIfFailed();
                for (int first = 0, next; first < entries.Length; first = next)
                {
                    var (start, end) = (entries[first].Address, entries[first].End);
                    for (next = first + 1; next < entries.Length && !entries[next - 1].DeferredLabel && !entries[next - 1].InStream && !entries[next].InStream; next++)
                    {
                        var entry = entries[next];
                        var low = Math.Min(start, entry.Address);
                        var high = Math.Max(end, entry.End);
                        if ((entry.Address > end || entry.End < start) && !SparesBytesBetween(low, high - low)) break;
                        (start, end) = (low, high);
                    }
                    var together = entries[first..next];
                    foreach (var entry in together)
                    {
                        if (entry is { DumpMask: not 0, Counted: false }) throw SubmissionScheduler.Fatal("The occlusion result is not complete.");
                        entry.Publishing = true;
                        wakes |= !entry.DeferredLabel || entry.InStream;
                    }

                    if (together[0].InStream || !TryStoreTogether(start, end - start, together))
                        foreach (var entry in together) StoreAlone(entry);
                    _guestPublications.Complete(together);
                    NoteStreamWrite(start, end - start);
                }
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }

            // The command processor already sees deferred label values, so labels wake nobody but who waits for the last of their queue.
            if (wakes || Interlocked.Exchange(ref _partialLabelReadBlocked, 0) != 0 || !_guestPublications.HasQueue(entries[^1].Queue)) WakePublicationConsumers();
        }

        private bool TryStoreTogether(ulong address, ulong size, ReadOnlySpan<PendingGuestPublications.Entry> stores)
        {
            if (_guestBacking is not { } backing || !ReachesOnlyBuffers(address, size)) return false;
            using var write = GuestGpuMemoryHook.BeginCpuWrite(address, size, emulatorWrite: true);
            if (!backing.TryEnterBackingAliasAccess(out var lease)) return false;
            try
            {
                if (!backing.TryResolveBackingAlias(address, size, out var place) || place == 0) return false;
                foreach (var entry in stores) entry.Store((byte*)place + (entry.Address - address));
                return true;
            }
            finally
            {
                backing.ExitBackingAliasAccess(lease);
            }
        }

        private void StoreAlone(PendingGuestPublications.Entry entry)
        {
            if (entry.DumpMask != 0)
            {
                PublishOcclusionDump(entry.Address, entry.DumpMask, entry.DumpStride, entry.Value);
                return;
            }

            Span<byte> value = stackalloc byte[sizeof(ulong)];
            BinaryPrimitives.WriteUInt64LittleEndian(value, entry.Value);
            if (!TryLand(entry, entry.Payload is { } payload ? payload : value[..(int)entry.Size]))
                throw SubmissionScheduler.Fatal($"Cannot publish a deferred write of the queue: address=0x{entry.Address:X16}.");
        }

        private bool TryLand(PendingGuestPublications.Entry entry, ReadOnlySpan<byte> bytes) =>
            entry.InStream ? _bufferCache.TryLandBehindProgram(entry.Address, bytes) : TryWritePublication(entry.Address, bytes);

        private bool ReachesOnlyBuffers(ulong address, ulong size) =>
            !GuestWriteWatch.Armed && !_bufferCache.MayHaveGpuDirtyPages(address, size) && !_bufferCache.MayHoldShaderStores(address, size);

        // One write over two stores counts the bytes between them as written, which only matters to images.
        private bool SparesBytesBetween(ulong address, ulong size) =>
            address >> StorePageShift == (address + size - 1) >> StorePageShift && _bufferCache is { ImageCache: not null } && _imageCache.IgnoresCpuWrites(address, size);
    }
}
