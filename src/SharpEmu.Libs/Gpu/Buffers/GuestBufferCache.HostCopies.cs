// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.Gpu.Buffers;

public sealed unsafe partial class GuestBufferCache
{
    private const ulong GuestMappingUnit = 16 * 1024;

    private static readonly ParallelGuestCopy.Reader ReadAlias = static (alias, destination) =>
    {
        new ReadOnlySpan<byte>((void*)alias, destination.Length).CopyTo(destination);
        return true;
    };

    private readonly List<(ulong Begin, ulong End, bool Target)> _copyExtents = [];

    internal ulong SharedHostCopyBytes { get; private set; }

    private bool TryShareHostCopy(ulong destination, ulong source, ulong size)
    {
        if (size < ParallelImageCopyBytes || !_backing.TryEnterBackingAliasAccess(out var lease))
        {
            return false;
        }

        try
        {
            if (!TryCollectCopyPieces(destination, source, size, out var pieces) || CopyOrderMatters(pieces) ||
                !_sweepCopy.Run(_sweepPieces, pieces, parallel: true, ReadAlias))
            {
                return false;
            }
        }
        finally
        {
            _backing.ExitBackingAliasAccess(lease);
        }

        SharedHostCopyBytes += size;
        return true;
    }

    private bool TryCollectCopyPieces(ulong destination, ulong source, ulong size, out int count)
    {
        count = 0;
        for (ulong done = 0, bytes; done < size; done += bytes)
        {
            var (from, to) = (source + done, destination + done);
            bytes = Math.Min(SweepPieceBytes, size - done);
            if (!TryResolveCopyPiece(to, from, bytes, out var piece))
            {
                bytes = Math.Min(bytes, GuestMappingUnit - Math.Max(from % GuestMappingUnit, to % GuestMappingUnit));
                if (!TryResolveCopyPiece(to, from, bytes, out piece)) return false;
            }

            if (count == _sweepPieces.Length) Array.Resize(ref _sweepPieces, Math.Max(256, count * 2));
            _sweepPieces[count++] = piece;
        }

        return true;
    }

    private bool TryResolveCopyPiece(ulong destination, ulong source, ulong size, out ParallelGuestCopy.Piece piece)
    {
        var resolved = _backing.TryResolveBackingAlias(source, size, out var from) & _backing.TryResolveBackingAlias(destination, size, out var to);
        piece = new ParallelGuestCopy.Piece(from, (nint)to, (int)size);
        return resolved && from != 0 && to != 0;
    }

    private bool CopyOrderMatters(int pieces)
    {
        _copyExtents.Clear();
        AddCopyExtents(pieces, target: false);
        AddCopyExtents(pieces, target: true);
        _copyExtents.Sort();
        ulong sourceEnd = 0, targetEnd = 0;
        foreach (var (begin, end, target) in _copyExtents)
        {
            if (begin < targetEnd || (target && begin < sourceEnd)) return true;
            if (target) targetEnd = end;
            else sourceEnd = Math.Max(sourceEnd, end);
        }

        return false;
    }

    private void AddCopyExtents(int pieces, bool target)
    {
        ulong begin = 0, end = 0;
        for (var index = 0; index < pieces; index++)
        {
            ref readonly var piece = ref _sweepPieces[index];
            var start = target ? (ulong)piece.Destination : piece.Address;
            if (start != end)
            {
                if (end != 0) _copyExtents.Add((begin, end, target));
                begin = start;
            }

            end = start + (ulong)piece.Length;
        }

        _copyExtents.Add((begin, end, target));
    }

    private void PublishSharedCopy(ulong destination, ulong size)
    {
        var overlaps = _registry.HasOverlap(destination, size);
        var bytes = overlaps ? System.Buffers.ArrayPool<byte>.Shared.Rent((int)SweepPieceBytes) : [];
        try
        {
            for (ulong done = 0; done < size; done += SweepPieceBytes)
            {
                var length = Math.Min(SweepPieceBytes, size - done);
                NoteHostWrite(destination + done, length);
                if (!overlaps) continue;
                var piece = bytes.AsSpan(0, (int)length);
                if (!_backing.TryReadBacking(destination + done, piece))
                {
                    throw SubmissionScheduler.Fatal($"The host DMA destination has no direct backing: addr=0x{destination + done:X16} size=0x{length:X}");
                }

                WriteRegisteredBuffers(destination + done, piece);
            }
        }
        finally
        {
            if (overlaps) System.Buffers.ArrayPool<byte>.Shared.Return(bytes);
        }
    }
}
