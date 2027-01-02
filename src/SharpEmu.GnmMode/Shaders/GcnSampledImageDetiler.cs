// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Numerics;
using System.Runtime.InteropServices;
using SharpEmu.GnmMode.Gpu;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.GnmMode.Shaders;

// A PS4-only bridge for GCN microtiles and linear-aligned mip chains. AGC's linear texture cache
// must see the result in guest-backed memory, not an ordinary private mapping.
internal sealed class GcnSampledImageDetiler(ICpuMemory memory, Func<ulong, ulong?> allocate)
{
    private const int MaxTextureBytes = 256 * 1024 * 1024;
    private const ulong PartBytes = 1024 * 1024;
    private const ulong MaxScratchBytes = 2048UL * 1024 * 1024;
    private const ulong ReleaseBatchBytes = MaxScratchBytes / 8;
    private const long UnusedEpochs = 30;
    private const long BusyEpochs = 6;
    private const int MaxSynchronizationTraces = 32;
    private const long SynchronizationSummaryInterval = 1000;
    private const int SampleCount = 16;
    private const int SampleBytes = 64;
    private const int MaxVerifyInterval = 16;
    private const int WatchPaysAfter = 8;
    private const int MaxWatchRest = 512;
    private static readonly ConcurrentDictionary<ulong, byte> SynchronizedSources = new();
    private static long _synchronized;
    private static long _epoch;
    private static long _retryEpoch;

    private readonly object _gate = new();
    private const ulong HostTargetAlignment = 0x10000;
    private readonly GcnShadowMemory _scratch = new(allocate, MaxScratchBytes);
    private readonly ConcurrentDictionary<ShadowKey, Shadow> _shadows = new();
    private readonly ConcurrentDictionary<ShadowKey, GpuShadow> _gpuShadows = new();
    private readonly ConcurrentDictionary<ShadowKey, Reservation> _preparedShadows = new();
    private readonly ConcurrentDictionary<ulong, Reservation> _reservations = new();
    private long _releaseEpoch;

    private readonly record struct ShadowKey(ulong Source, uint Width, uint Height, uint Pitch, uint Layers, uint SourceLayers, uint Levels,
        bool Pow2, GuestPixelFormat Format, bool Thick, bool Linear, bool BiasedPair, bool Volume);

    private readonly record struct Shadow(ulong Address, ulong Sample, ulong[] Contents, long Epoch, long Verified, int Interval);

    private enum CopyOutcome
    {
        Unchanged,
        Changed,
        Unreadable,
        Unwritable,
    }

    private readonly record struct GpuShadow(ulong Address, Geometry Geometry, GuestBufferCache.ContentMark Source);

    private sealed record SourceWatch(ulong Address, ulong Size, GuestBufferCache Buffers, GuestContentWatch? Pages,
        GuestBufferCache.GuestBytesMark Bytes, long Armed, long RestUntil, int Breaks)
    {
        public bool Holds => Pages is { Holds: true } && ReferenceEquals(GnmGpuWrites.Buffers, Buffers) &&
            !Buffers.GuestBytesChangedSince(Address, Size, Bytes) && !GnmGpuWrites.Overlap(Address, Size);
    }

    private sealed class Reservation(ulong address, ulong bytes, in ShadowKey key, bool prepared, long epoch)
    {
        public readonly ShadowKey Key = key;
        private long _lastUse = epoch;
        private SourceWatch? _watch;

        public ulong Address { get; } = address;

        public ulong Bytes { get; } = bytes;

        public bool Prepared { get; } = prepared;

        public long LastUse => Volatile.Read(ref _lastUse);

        public SourceWatch? Watch
        {
            get => Volatile.Read(ref _watch);
            set => Volatile.Write(ref _watch, value);
        }

        public void Use(long epoch)
        {
            if (Volatile.Read(ref _lastUse) != epoch)
                Volatile.Write(ref _lastUse, epoch);
        }
    }

    internal static void AdvanceEpoch()
    {
        var epoch = Interlocked.Increment(ref _epoch);
        var retry = Volatile.Read(ref _retryEpoch);
        if (retry != 0 && epoch >= retry && Interlocked.CompareExchange(ref _retryEpoch, 0, retry) == retry)
            GcnImageDescriptor.InvalidateNormalizations(NormalizationInvalidation.DetileReleased);
    }

    internal static long CurrentEpoch => Volatile.Read(ref _epoch);

    public bool TryDetile(ReadOnlySpan<uint> words, uint width, uint height, uint pitch, uint layers, uint levels,
        bool pow2, GuestPixelFormat format, out ulong destination, out string failure, bool deferPreparation = false,
        bool allowPreparation = true, uint sourceLayers = 0, uint firstLevel = 0)
    {
        destination = 0;
        failure = "";
        // A GCN T# base is encoded in 256-byte units across W0 and W1[5:0].
        var baseAddress = ((ulong)words[0] | ((ulong)words[1] & 63) << 32) << 8;
        if (baseAddress == 0)
        {
            failure = $"gcn-tile13-invalid-footprint:width={width},pitch={pitch},layers={layers},levels={levels}";
            return false;
        }
        var tile = (words[3] >> 20) & 31;
        if (sourceLayers == 0)
            sourceLayers = layers;
        if (firstLevel != 0)
        {
            baseAddress += ThinChainBytes(pitch, height, firstLevel, pow2, format) * sourceLayers;
            width = Math.Max(width >> (int)firstLevel, 1);
            height = Math.Max(height >> (int)firstLevel, 1);
            pitch = Math.Max(pitch >> (int)firstLevel, 1);
            levels -= firstLevel;
        }
        var key = new ShadowKey(baseAddress, width, height, pitch, layers, sourceLayers, levels, pow2, format,
            tile == 19, tile == 8, tile == 8 && ((words[1] >> 20) & 1023) == (5 | (10 << 6)), words[3] >> 28 == GcnImageDescriptor.VolumeImageType);
        var geometry = GeometryOf(key);
        if (geometry.Failure is { } invalid)
        {
            failure = invalid;
            return false;
        }
        return deferPreparation
            ? Reserve(key, geometry, allowPreparation, out destination, out failure)
            : Resolve(key, geometry, out destination, out failure);
    }

    private bool Reserve(ShadowKey key, Geometry geometry, bool allowPreparation, out ulong destination, out string failure)
    {
        destination = 0;
        failure = "";
        if (TryUsePrepared(key, out destination))
            return true;
        if (!allowPreparation)
            throw new SerialResolveRequiredException("gcn image backing allocation");
        Span<byte> probe = stackalloc byte[1];
        if (!memory.CanRead(key.Source, geometry.SourceBytes) &&
            (!memory.TryRead(key.Source, probe) || !memory.TryRead(key.Source + geometry.SourceBytes - 1, probe)))
        {
            failure = $"gcn-tile13-source-unreadable:0x{key.Source:X16}+0x{geometry.SourceBytes:X}";
            return false;
        }
        lock (_gate)
        {
            if (TryUsePrepared(key, out destination))
                return true;
            if (!TryReserve(key, geometry.DestinationBytes, prepared: true, out destination))
            {
                failure = $"gcn-tile13-backing-unavailable:0x{geometry.DestinationBytes:X}";
                return false;
            }
            return true;
        }
    }

    private bool TryUsePrepared(in ShadowKey key, out ulong address)
    {
        address = 0;
        if (!_preparedShadows.TryGetValue(key, out var reservation))
            return false;
        reservation.Use(CurrentEpoch);
        address = reservation.Address;
        return true;
    }

    private bool TryReserve(in ShadowKey key, ulong bytes, bool prepared, out ulong address)
    {
        var size = GcnShadowMemory.SizeOf(bytes);
        var epoch = CurrentEpoch;
        if (!_scratch.TryTake(size, out address) && !(TryReleaseUnused(size, epoch) && _scratch.TryTake(size, out address)))
        {
            Interlocked.CompareExchange(ref _retryEpoch, _releaseEpoch > epoch ? _releaseEpoch : epoch + BusyEpochs, 0);
            return false;
        }
        var reservation = new Reservation(address, size, key, prepared, epoch);
        _reservations[address] = reservation;
        if (prepared)
            _preparedShadows[key] = reservation;
        return true;
    }

    private bool TryReleaseUnused(ulong size, long epoch)
    {
        if (epoch < _releaseEpoch)
            return false;
        var target = Math.Max(size, ReleaseBatchBytes);
        var (released, largestRoom) = (0UL, 0UL);
        foreach (var reservation in _reservations.Values.Where(held => epoch - held.LastUse > BusyEpochs).OrderBy(held => held.LastUse))
        {
            if (largestRoom >= size && (released >= target || epoch - reservation.LastUse <= UnusedEpochs))
                break;
            largestRoom = Math.Max(largestRoom, Release(reservation));
            released += reservation.Bytes;
        }
        if (released == 0)
        {
            var oldest = _reservations.IsEmpty ? epoch + UnusedEpochs : _reservations.Values.Min(held => held.LastUse);
            _releaseEpoch = Math.Max(epoch, oldest + BusyEpochs) + 1;
            return false;
        }
        GcnImageDescriptor.InvalidateNormalizations(NormalizationInvalidation.DetileReleased);
        return true;
    }

    private ulong Release(Reservation reservation)
    {
        _reservations.TryRemove(new KeyValuePair<ulong, Reservation>(reservation.Address, reservation));
        _preparedShadows.TryRemove(new KeyValuePair<ShadowKey, Reservation>(reservation.Key, reservation));
        if (_shadows.TryGetValue(reservation.Key, out var shadow) && shadow.Address == reservation.Address)
            _shadows.TryRemove(reservation.Key, out _);
        if (_gpuShadows.TryGetValue(reservation.Key, out var gpuShadow) && gpuShadow.Address == reservation.Address)
            _gpuShadows.TryRemove(reservation.Key, out _);
        return _scratch.Return(reservation.Address, reservation.Bytes);
    }

    internal bool Prepare(ReadOnlySpan<uint> words)
    {
        if (words.Length < 2)
            return true;
        var address = ((ulong)words[0] | ((ulong)words[1] & 63) << 32) << 8;
        if (!_reservations.TryGetValue(address, out var reservation))
            return true;
        reservation.Use(CurrentEpoch);
        if (reservation.Watch is { Holds: true })
        {
            GnmImageProfile.DetileHit();
            return true;
        }
        ref readonly var key = ref reservation.Key;
        if (reservation.Prepared)
        {
            if (_gpuShadows.TryGetValue(key, out var existing) && existing.Address == address && existing.Source.Buffer is not null)
            {
                if (GnmGpuWrites.Buffers is not { } buffers)
                    return false;
                return !buffers.ContentsChangedSince(key.Source, existing.Geometry.SourceBytes, existing.Source) ||
                    TryDetileOnGpu(key, existing.Geometry, out _, address);
            }
            return Resolve(key, GeometryOf(key), out var destination, out _, address) && destination == address;
        }
        var gpu = _gpuShadows.TryGetValue(key, out var gpuShadow) && gpuShadow.Address == address;
        if (gpu)
        {
            if (GnmGpuWrites.Buffers is not { } buffers || gpuShadow.Source.Buffer is not null &&
                !buffers.ContentsChangedSince(key.Source, gpuShadow.Geometry.SourceBytes, gpuShadow.Source))
                return true;
            return TryDetileOnGpu(key, gpuShadow.Geometry, out _);
        }
        if (!Resolve(key, GeometryOf(key), out var resolved, out _) || resolved != address)
        {
            GcnImageDescriptor.InvalidateNormalizations(NormalizationInvalidation.DetileMiss);
            return false;
        }
        return true;
    }

    private static int NextVerifyInterval(in ShadowKey key, int interval) =>
        interval * 2 < MaxVerifyInterval ? interval * 2 : MaxVerifyInterval / 2 + (int)((uint)key.GetHashCode() % MaxVerifyInterval);

    internal bool IsPrepared(ReadOnlySpan<uint> words, bool ordered, out ulong source, out ulong sourceBytes)
    {
        var preparation = CheckPrepared(words, ordered, out source, out sourceBytes);
        if (preparation == TexturePreparation.Ready)
            return true;
        if (!ordered)
            GnmImageProfile.Unprepared(preparation);
        return false;
    }

    private TexturePreparation CheckPrepared(ReadOnlySpan<uint> words, bool ordered, out ulong source, out ulong sourceBytes)
    {
        source = sourceBytes = 0;
        if (words.Length < 2)
            return TexturePreparation.Ready;
        var address = ((ulong)words[0] | ((ulong)words[1] & 63) << 32) << 8;
        if (!_reservations.TryGetValue(address, out var reservation))
            return TexturePreparation.Ready;
        reservation.Use(CurrentEpoch);
        var watched = reservation.Watch;
        if (watched is { Holds: true })
        {
            source = watched.Address;
            sourceBytes = watched.Size;
            return TexturePreparation.Ready;
        }
        ref readonly var key = ref reservation.Key;
        var geometry = GeometryOf(key);
        source = key.Source;
        sourceBytes = geometry.SourceBytes;
        if (geometry.Failure is not null)
            return TexturePreparation.Geometry;
        if (!ordered && reservation.Prepared && HasShadow(key, address))
            return TexturePreparation.Ready;
        if (_gpuShadows.TryGetValue(key, out var gpuShadow) && gpuShadow.Address == address)
        {
            if (GnmGpuWrites.Buffers is not { } buffers)
                return reservation.Prepared ? TexturePreparation.GpuShadowChanged : TexturePreparation.Ready;
            return gpuShadow.Source.Buffer is not null &&
                (!ordered || !buffers.ContentsChangedSince(key.Source, gpuShadow.Geometry.SourceBytes, gpuShadow.Source))
                    ? TexturePreparation.Ready
                    : TexturePreparation.GpuShadowChanged;
        }
        if (GnmGpuWrites.Overlap(key.Source, geometry.SourceBytes))
            return TexturePreparation.GpuWritten;
        if (!_shadows.TryGetValue(key, out var current) || current.Address != address)
            return TexturePreparation.NoShadow;
        if (watched?.Pages is not null)
            return TexturePreparation.Written;
        var epoch = Volatile.Read(ref _epoch);
        if (current.Epoch == epoch)
            return TexturePreparation.Ready;
        if (TrySample(key.Source, geometry.SourceBytes, out var sample) && current.Sample == sample &&
            epoch - current.Verified < current.Interval && _shadows.TryUpdate(key, current with { Epoch = epoch }, current))
            return TexturePreparation.Ready;
        return TexturePreparation.StaleEpoch;
    }

    private bool HasShadow(in ShadowKey key, ulong address) =>
        _gpuShadows.TryGetValue(key, out var written) && written.Address == address && written.Source.Buffer is not null ||
        _shadows.TryGetValue(key, out var converted) && converted.Address == address;

    private Geometry GeometryOf(in ShadowKey key) => _geometries.GetOrAdd(
        new GeometryKey(key.Width, key.Height, key.Pitch, key.Layers, key.SourceLayers, key.Levels, key.Pow2, key.Format, key.Thick, key.Linear, key.Volume), BuildGeometry);

    private bool Resolve(ShadowKey key, Geometry geometry, out ulong destination, out string failure, ulong preparedAddress = 0)
    {
        destination = 0;
        failure = "";
        var baseAddress = key.Source;
        var sourceBytes = geometry.SourceBytes;
        var gpuWritten = GnmGpuWrites.Overlap(baseAddress, sourceBytes);
        if (gpuWritten)
        {
            if (_gpuShadows.TryGetValue(key, out var shadow) && shadow.Source.Buffer is not null &&
                (preparedAddress == 0 || shadow.Address == preparedAddress))
            {
                destination = shadow.Address;
                GnmImageProfile.GpuReused();
                return true;
            }
            if (SubmissionScheduler.ThrowsOnFatal)
            {
                GnmImageProfile.Abandoned();
                throw new SubmissionScheduler.AbandonedWorkException(
                    $"A GCN thin-1D texture reads GPU-written memory: 0x{baseAddress:X16}+0x{sourceBytes:X}.");
            }
            if (TryDetileOnGpu(key, geometry, out destination, preparedAddress))
                return true;
            if (GnmGpuWrites.Buffers?.TrySynchronizeCpuRead(baseAddress, sourceBytes) != true)
            {
                failure = $"gcn-tile13-source-sync-failed:0x{baseAddress:X16}+0x{sourceBytes:X}";
                return false;
            }
            if (GnmDiagnostics.LogImages)
            {
                var synchronized = Interlocked.Increment(ref _synchronized);
                if (SynchronizedSources.TryAdd(baseAddress, 0) && SynchronizedSources.Count <= MaxSynchronizationTraces)
                    Console.Error.WriteLine($"[GNMMODE][TRACE] GCN thin-1D texture 0x{baseAddress:X16}+0x{sourceBytes:X} " +
                        $"{key.Width}x{key.Height} {key.Format} is read back from GPU writes before detiling.");
                if (synchronized % SynchronizationSummaryInterval == 0)
                    Console.Error.WriteLine($"[GNMMODE][TRACE] GCN thin-1D readbacks: {synchronized} from " +
                        $"{SynchronizedSources.Count} textures; latest 0x{baseAddress:X16}.");
            }
        }

        var epoch = Volatile.Read(ref _epoch);
        // Published entries are immutable; ordinary cache reads need no allocation gate.
        SourceWatch? watched = null;
        if (!gpuWritten && _shadows.TryGetValue(key, out var current) && (preparedAddress == 0 || current.Address == preparedAddress) &&
            ((watched = UseWatch(current.Address, epoch))?.Pages is not null ? watched.Holds : current.Epoch == epoch))
        {
            destination = current.Address;
            GnmImageProfile.DetileHit();
            return true;
        }
        if (!TrySample(baseAddress, sourceBytes, out var sample))
        {
            failure = $"gcn-tile13-source-unreadable:0x{baseAddress:X16}+0x{sourceBytes:X}";
            return false;
        }
        if (!gpuWritten && watched?.Pages is null && _shadows.TryGetValue(key, out var cached) &&
            (preparedAddress == 0 || cached.Address == preparedAddress) && cached.Sample == sample &&
            epoch - cached.Verified < cached.Interval && _shadows.TryUpdate(key, cached with { Epoch = epoch }, cached))
        {
            destination = cached.Address;
            GnmImageProfile.DetileHit();
            return true;
        }

        var watch = WatchSource(baseAddress, sourceBytes, watched, epoch);
        var known = _shadows.TryGetValue(key, out cached) && (preparedAddress == 0 || cached.Address == preparedAddress);
        var contents = new ulong[geometry.Parts.Length];
        var outcome = CopyChanges(key, geometry, preparedAddress, known ? cached.Contents : null, contents);
        destination = outcome == CopyOutcome.Unchanged ? cached.Address : preparedAddress;
        var moved = false;
        if (outcome == CopyOutcome.Changed && preparedAddress == 0)
        {
            lock (_gate)
                moved = TryReserve(key, geometry.DestinationBytes, prepared: false, out destination);
            if (!moved && !known)
            {
                failure = $"gcn-tile13-backing-unavailable:0x{geometry.DestinationBytes:X}";
                return false;
            }
            if (!moved)
                destination = cached.Address;
            outcome = CopyChanges(key, geometry, destination, null, contents);
        }
        if (outcome is CopyOutcome.Unreadable or CopyOutcome.Unwritable)
        {
            failure = outcome == CopyOutcome.Unreadable
                ? $"gcn-tile13-source-unreadable:0x{baseAddress:X16}+0x{sourceBytes:X}"
                : $"gcn-tile13-shadow-unwritable:0x{destination:X16}+0x{geometry.DestinationBytes:X}";
            _shadows.TryRemove(key, out _);
            return false;
        }
        lock (_gate)
            _shadows[key] = new Shadow(destination, sample, contents, epoch, epoch,
                outcome == CopyOutcome.Unchanged ? NextVerifyInterval(key, cached.Interval) : 1);
        KeepSource(destination, watch);
        if (moved && known)
            GcnImageDescriptor.InvalidateNormalizations(NormalizationInvalidation.DetileMoved);
        return true;
    }

    private CopyOutcome CopyChanges(in ShadowKey key, Geometry geometry, ulong destination, ulong[]? known, ulong[] contents)
    {
        if (destination == 0 && known is null)
            return CopyOutcome.Changed;
        var outcome = CopyOutcome.Unchanged;
        var (hashedBytes, hashTicks, detileTicks) = (0UL, 0L, 0L);
        using var owner = MemoryPool<byte>.Shared.Rent(geometry.LargestPart);
        for (var index = 0; index < geometry.Parts.Length; index++)
        {
            ref readonly var part = ref geometry.Parts[index];
            var source = owner.Memory.Span[..part.Bytes];
            var hashStart = GnmImageProfile.Start();
            if (!memory.TryRead(key.Source + part.Offset, source))
                return CopyOutcome.Unreadable;
            contents[index] = XxHash3.HashToUInt64(source);
            hashTicks += GnmImageProfile.Since(hashStart);
            hashedBytes += (ulong)part.Bytes;
            if (known is not null && known[index] == contents[index])
                continue;
            outcome = CopyOutcome.Changed;
            if (destination == 0)
                break;
            var detileStart = GnmImageProfile.Start();
            if (!TryWritePart(key, geometry, part, source, destination))
                return CopyOutcome.Unwritable;
            detileTicks += GnmImageProfile.Since(detileStart);
        }
        GnmImageProfile.Hashed(hashTicks, hashedBytes);
        if (outcome == CopyOutcome.Changed && destination != 0)
            GnmImageProfile.CpuDetiled(detileTicks);
        return outcome;
    }

    private bool TryWritePart(in ShadowKey key, Geometry geometry, in SourcePart part, ReadOnlySpan<byte> source, ulong destination)
    {
        var whole = geometry.Parts.Length == 1;
        using var owner = MemoryPool<byte>.Shared.Rent(geometry.LargestOutput);
        var output = owner.Memory.Span[..geometry.LargestOutput];
        if (whole)
            output.Clear();
        for (var index = part.First; index < part.End; index++)
        {
            ref readonly var transfer = ref geometry.Transfers[index];
            var tiles = source.Slice((int)(transfer.TiledOffset - part.Offset), (int)transfer.TiledSize);
            var rows = output.Slice(whole ? (int)transfer.LinearOffset : 0, (int)transfer.LinearSize);
            if (!whole && (ulong)transfer.Width * transfer.Height * transfer.BytesPerElement != transfer.LinearSize)
                rows.Clear();
            if (key.Linear)
                CopyRows(tiles, rows, transfer, key.BiasedPair);
            else
                GcnMicroTiles.CopyToLinear(tiles, rows, transfer, key.Thick);
            if (HasLowTenBitRed(key.Format))
                MoveRedToElevenBits(MemoryMarshal.Cast<byte, uint>(rows));
            if (!whole && !memory.TryWrite(destination + transfer.LinearOffset, rows))
                return false;
        }
        return !whole || memory.TryWrite(destination, output);
    }

    internal static bool HasLowTenBitRed(GuestPixelFormat format) => format == GuestPixelFormat.Bits10_11_11Float;

    private static void MoveRedToElevenBits(Span<uint> texels)
    {
        foreach (ref var texel in texels)
            texel = ((texel & 0x1FFFFF) << 1) | (texel & 0xFFC00000);
    }

    private static void CopyRows(ReadOnlySpan<byte> source, Span<byte> rows, in TileTransfer transfer, bool biasedPair)
    {
        for (var row = 0u; row < transfer.Height; row++)
        {
            var output = rows.Slice((int)(row * transfer.Pitch * transfer.BytesPerElement), (int)(transfer.Width * transfer.BytesPerElement));
            source.Slice((int)(row * transfer.TiledWidth * transfer.BytesPerElement), output.Length).CopyTo(output);
            // UBNORM stores each signed 16-bit channel with a bias of 32768.
            if (biasedPair)
                for (var i = 1; i < output.Length; i += 2) output[i] ^= 0x80;
        }
    }

    private void KeepSource(ulong shadow, SourceWatch? watch)
    {
        if (_reservations.TryGetValue(shadow, out var reservation))
            reservation.Watch = watch;
    }

    private SourceWatch? UseWatch(ulong shadow, long epoch)
    {
        if (!_reservations.TryGetValue(shadow, out var reservation))
            return null;
        reservation.Use(epoch);
        return reservation.Watch;
    }

    private static SourceWatch? WatchSource(ulong address, ulong size, SourceWatch? previous, long epoch)
    {
        if (GuestGpuMemoryHook.Current is not { } memory || memory.Buffers is not GuestBufferCache buffers)
            return null;
        var breaks = previous?.Breaks ?? 0;
        if (previous is { Pages: null })
        {
            if (epoch < previous.RestUntil)
                return previous;
        }
        else if (previous is not null)
        {
            breaks = epoch - previous.Armed < WatchPaysAfter ? Math.Min(breaks + 1, 16) : 0;
            if (breaks > 1)
            {
                GnmImageProfile.SourceRested();
                return previous with { Pages = null, RestUntil = epoch + Math.Min(WatchPaysAfter << breaks, MaxWatchRest), Breaks = breaks };
            }
        }
        var bytes = buffers.MarkGuestBytes();
        if (memory.WatchContents(address, size) is not { } pages)
            return null;
        GnmImageProfile.SourceWatched();
        return new SourceWatch(address, size, buffers, pages, bytes, epoch, 0, breaks);
    }

    private readonly record struct GeometryKey(uint Width, uint Height, uint Pitch, uint Layers, uint SourceLayers, uint Levels, bool Pow2,
        GuestPixelFormat Format, bool Thick, bool Linear, bool Volume);

    private readonly record struct SourcePart(int First, int End, ulong Offset, int Bytes);

    private sealed record Geometry(ulong SourceBytes, ulong DestinationBytes, TileTransfer[] Transfers, uint ElementBytes,
        string? Failure)
    {
        public SourcePart[] Parts { get; init; } = [];

        public int LargestPart { get; init; }

        public int LargestOutput { get; init; }
    }

    private readonly ConcurrentDictionary<GeometryKey, Geometry> _geometries = new();

    private static Geometry Invalid(string failure) => new(0, 0, [], 0, failure);

    private static Geometry BuildGeometry(GeometryKey geometryKey)
    {
        var (width, height, pitch, layers, sourceLayers, levels, pow2, format, thick, linear, volume) = geometryKey;
        if (!TileGeometry.TryGetElementLayout(format, out var element))
            return Invalid($"gcn-tile13-unsupported-format:{format}");
        if (width == 0 || height == 0 || pitch < width || layers == 0 || sourceLayers < layers ||
            levels is 0 or > TiledSurfaceLayout.MaxLevels)
            return Invalid($"gcn-tile13-invalid-footprint:width={width},pitch={pitch},layers={layers},levels={levels}");
        if (thick && (element.TexelWidth != 1 || element.TexelHeight != 1 || element.Bytes is not (1 or 2 or 4 or 8 or 16)))
            return Invalid($"gcn-tile19-unsupported-footprint:format={format},levels={levels}");

        Span<ulong> sourceOffsets = stackalloc ulong[(int)levels];
        Span<uint> sourcePitches = stackalloc uint[(int)levels];
        Span<uint> sourceHeights = stackalloc uint[(int)levels];
        var sourceBytes = 0UL;
        var transfersNeeded = 0u;
        for (var level = 0; level < levels; level++)
        {
            var (alignedPitch, alignedHeight) = LevelFootprint(pitch, height, level, element, pow2, thick, linear);
            sourceOffsets[level] = sourceBytes;
            sourcePitches[level] = alignedPitch;
            sourceHeights[level] = alignedHeight;
            // A volume halves its slice count at every mip. Array layers stay constant.
            var sourceSlices = thick ? ThickSlices(layers, level, pow2) : volume ? Math.Max(sourceLayers >> level, 1) : sourceLayers;
            sourceBytes += (ulong)alignedPitch * alignedHeight * element.Bytes * sourceSlices;
            transfersNeeded += volume ? Math.Max(layers >> level, 1) : layers;
        }

        var spans = new TileLevelSpan[TiledSurfaceLayout.MaxLevels];
        var padded = new TilePaddedSize[TiledSurfaceLayout.MaxLevels];
        if (!TileGeometry.TryGetTextureSize(format, width, height, levels, GuestTileMode.Linear, out var total, spans, padded))
            return Invalid($"gcn-tile13-linear-layout-unsupported:format={format}");
        var destBytes = (ulong)total.Size * layers;
        if (sourceBytes > MaxTextureBytes || destBytes > MaxTextureBytes)
            return Invalid($"gcn-tile13-invalid-footprint:width={width},pitch={pitch},layers={layers},levels={levels}");

        var elementsWidth = Math.Max((width + element.TexelWidth - 1) / element.TexelWidth, 1);
        var elementsHeight = Math.Max((height + element.TexelHeight - 1) / element.TexelHeight, 1);
        var transfers = new TileTransfer[transfersNeeded];
        var next = 0;
        for (var level = 0; level < levels; level++)
        {
            var levelWidth = Math.Max((elementsWidth + (1u << level) - 1) >> level, 1);
            var levelRows = Math.Max((elementsHeight + (1u << level) - 1) >> level, 1);
            var targetPitch = padded[level].Width / element.TexelWidth;
            if (targetPitch < levelWidth || (ulong)targetPitch * levelRows * element.Bytes != spans[level].Size)
                return Invalid($"gcn-tile13-linear-layout-mismatch:level={level},pitch={targetPitch},rows={levelRows},size={spans[level].Size}");
            var sliceBytes = (ulong)sourcePitches[level] * sourceHeights[level] * element.Bytes;
            var slices = volume ? Math.Max(layers >> level, 1) : layers;
            for (var layer = 0u; layer < slices; layer++)
                transfers[next++] = new TileTransfer
                {
                    Kind = TileBlockKind.GcnThin1D,
                    BytesPerElement = element.Bytes,
                    TiledOffset = sourceOffsets[level] + (thick ? layer & ~3u : layer) * sliceBytes,
                    TiledSize = sliceBytes * (thick ? 4u : 1u),
                    LinearOffset = spans[level].Offset + (ulong)layer * total.Size,
                    LinearSize = spans[level].Size,
                    Width = Math.Min(levelWidth, sourcePitches[level]),
                    Height = Math.Min(levelRows, sourceHeights[level]),
                    Depth = 1,
                    Pitch = targetPitch,
                    TiledWidth = sourcePitches[level],
                    TiledHeight = sourceHeights[level],
                    SurfaceZ = thick ? layer & 3u : 0,
                };
        }
        var parts = SplitSource(transfers);
        return new Geometry(sourceBytes, destBytes, transfers, element.Bytes, null)
        {
            Parts = parts,
            LargestPart = parts.Max(part => part.Bytes),
            LargestOutput = (int)(parts.Length == 1 ? destBytes : transfers.Max(transfer => transfer.LinearSize)),
        };
    }

    private static uint ThickSlices(uint depth, int level, bool pow2)
    {
        var slices = Math.Max(depth >> level, 1);
        return ((pow2 ? BitOperations.RoundUpToPowerOf2(slices) : slices) + 3) & ~3u;
    }

    private static SourcePart[] SplitSource(TileTransfer[] transfers)
    {
        var parts = new List<SourcePart>();
        for (int first = 0, next = 1; next <= transfers.Length; next++)
        {
            var begin = transfers[first].TiledOffset;
            var end = transfers[next - 1].TiledOffset + transfers[next - 1].TiledSize;
            if (next < transfers.Length && (transfers[next].TiledOffset < end ||
                transfers[next].TiledOffset + transfers[next].TiledSize - begin <= PartBytes))
                continue;
            parts.Add(new SourcePart(first, next, begin, (int)(end - begin)));
            first = next;
        }
        return [.. parts];
    }

    private static (uint Pitch, uint Height) LevelFootprint(uint pitch, uint height, int level, in TileElementLayout element,
        bool pow2, bool thick, bool linear)
    {
        var levelPitch = Math.Max(((pitch >> level) + element.TexelWidth - 1) / element.TexelWidth, 1);
        var levelHeight = Math.Max(((height >> level) + element.TexelHeight - 1) / element.TexelHeight, 1);
        if (pow2)
        {
            levelPitch = BitOperations.RoundUpToPowerOf2(levelPitch);
            levelHeight = BitOperations.RoundUpToPowerOf2(levelHeight);
        }
        if (linear)
        {
            // Match the guest storage-image address calculation in GcnStorageImageLowering.
            var rowAlignment = Math.Max(8u, 64u / element.Bytes);
            var sliceAlignment = Math.Max(64u, 256u / element.Bytes) >> BitOperations.TrailingZeroCount(levelHeight);
            var alignment = Math.Max(rowAlignment, sliceAlignment);
            return (level == 0 ? pitch : (levelPitch + alignment - 1) & ~(alignment - 1), levelHeight);
        }
        var alignedPitch = (levelPitch + 7) & ~7u;
        var alignedHeight = (levelHeight + 7) & ~7u;
        while ((ulong)alignedPitch * alignedHeight * element.Bytes * (thick ? 4u : 1u) % 256 != 0)
            alignedPitch += 8;
        return (alignedPitch, alignedHeight);
    }

    internal bool TryAllocateStorageChain(ulong bytes, out ulong address)
    {
        lock (_gate)
            return _scratch.TryTake(GcnShadowMemory.SizeOf(bytes), out address);
    }

    internal static bool TryFindThinLevel(ulong offset, uint pitch, uint height, uint layers, uint levels, GuestPixelFormat format,
        out uint level, out uint levelPitch, out uint levelHeight)
    {
        level = levelPitch = levelHeight = 0;
        if (!TileGeometry.TryGetElementLayout(format, out var element))
            return false;
        var slices = BitOperations.RoundUpToPowerOf2(layers);
        for (ulong start = 0; level < levels && start <= offset; level++)
        {
            (levelPitch, levelHeight) = LevelFootprint(pitch, height, (int)level, element, pow2: true, thick: false, linear: false);
            if (start == offset)
                return true;
            start += (ulong)levelPitch * levelHeight * element.Bytes * slices;
        }
        return false;
    }

    internal bool TryAllocateAttachmentChain(ulong bytes, out ulong address)
    {
        if (!TryAllocateStorageChain(bytes + HostTargetAlignment - 1, out address))
            return false;
        address = (address + HostTargetAlignment - 1) & ~(HostTargetAlignment - 1);
        return true;
    }

    internal static ulong ThinChainBytes(uint pitch, uint height, uint levels, bool pow2, GuestPixelFormat format)
    {
        if (!TileGeometry.TryGetElementLayout(format, out var element))
            return 0;
        var bytes = 0UL;
        for (var level = 0; level < levels; level++)
        {
            var (levelPitch, levelHeight) = LevelFootprint(pitch, height, level, element, pow2, thick: false, linear: false);
            bytes += (ulong)levelPitch * levelHeight * element.Bytes;
        }
        return bytes;
    }

    private bool TryDetileOnGpu(ShadowKey key, Geometry geometry, out ulong destination, ulong preparedAddress = 0)
    {
        destination = 0;
        var lowTenBitRed = HasLowTenBitRed(key.Format);
        if (key.Thick || key.BiasedPair || (key.Linear && lowTenBitRed) || GnmGpuWrites.Buffers is not { ImageCache: { } images } buffers)
            return false;
        ulong address;
        lock (_gate)
        {
            if (preparedAddress != 0)
                address = preparedAddress;
            else if (_gpuShadows.TryGetValue(key, out var shadow))
                address = shadow.Address;
            else if (!TryReserve(key, geometry.DestinationBytes, prepared: false, out address))
                return false;
            _gpuShadows[key] = new GpuShadow(address, geometry, default);
        }
        if (key.Linear)
        {
            foreach (var transfer in geometry.Transfers)
            {
                var src = key.Source + transfer.TiledOffset;
                var dst = address + transfer.LinearOffset;
                if (transfer.TiledWidth == transfer.Pitch)
                    buffers.CopyBuffer(dst, src, transfer.LinearSize, false, false, onGpu: true);
                else
                    for (var row = 0u; row < transfer.Height; row++)
                        buffers.CopyBuffer(dst + row * transfer.Pitch * geometry.ElementBytes,
                            src + row * transfer.TiledWidth * geometry.ElementBytes, transfer.Width * geometry.ElementBytes,
                            false, false, onGpu: true);
            }
        }
        else if (!images.TryDetileMemory(key.Source, geometry.SourceBytes, address, (geometry.DestinationBytes + 3) & ~3UL,
                geometry.Transfers, lowTenBitRed))
            return false;
        lock (_gate)
            _gpuShadows[key] = new GpuShadow(address, geometry, buffers.MarkContents(key.Source, geometry.SourceBytes));
        KeepSource(address, null);
        GnmImageProfile.GpuDetiled();
        destination = address;
        return true;
    }

    private bool TrySample(ulong address, ulong size, out ulong sample)
    {
        sample = 0;
        Span<byte> bytes = stackalloc byte[SampleCount * SampleBytes];
        var span = Math.Max(size, SampleBytes) - SampleBytes;
        var filled = 0;
        for (var index = 0; index < SampleCount; index++)
        {
            var offset = span * (ulong)index / (SampleCount - 1) & ~3UL;
            var length = (int)Math.Min((ulong)SampleBytes, size - offset);
            if (!memory.TryRead(address + offset, bytes.Slice(filled, length)))
                return false;
            filled += length;
        }
        sample = XxHash3.HashToUInt64(bytes[..filled]);
        return true;
    }
}
