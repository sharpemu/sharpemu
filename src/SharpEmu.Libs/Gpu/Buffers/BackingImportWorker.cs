// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using SharpEmu.HLE;
using SharpEmu.Logging;

namespace SharpEmu.Libs.Gpu.Buffers;

// Imports the guest backing into the device, one 256 MiB piece at a time, on a thread of its own.
// A driver blocks about 50 ms per import whatever its size (70 to 105 ms when the GPU thread does it,
// as Kyty measured), so neither the command thread nor the render thread may import. A piece lives for
// the session: it is freed with the device, not when a mapping goes away.
public sealed class BackingImportWorker : IDisposable
{
    // Returns the piece or null with a reason; runs on the worker thread.
    public delegate IBackingPiece? PieceImporter(int pieceIndex, out string failure);

    private static readonly SharpEmuLogger Log = SharpEmuLog.For("GPU");

    private readonly PieceImporter _import;
    private readonly ConcurrentDictionary<int, byte> _requested = new();
    private readonly ConcurrentQueue<int> _pending = new();
    private readonly ConcurrentDictionary<int, IBackingPiece> _pieces = new();
    private readonly ConcurrentQueue<int> _ready = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Thread _thread;
    private volatile bool _stopping;
    private long _piecesImported;
    private long _bytesImported;
    private long _failedImports;
    private long _importTicks;

    public BackingImportWorker(PieceImporter import)
    {
        _import = import;
        _thread = new Thread(Run) { IsBackground = true, Name = "BackingImport" };
        _thread.Start();
    }

    // Builds the worker for the device and the guest backing, or null (with one warning) when the device
    // cannot import host memory or the space has no backing.
    public static BackingImportWorker? Create(GpuDeviceInfo device, IGuestBackedSpace backing)
    {
        var alignment = device.HostPointerImportAlignment;
        if (alignment == 0)
        {
            Log.Warn("The device lacks VK_EXT_external_memory_host: guest memory a shader reads without a cache buffer reads zero until it is uploaded");
            return null;
        }

        var aliasBase = backing.BackingAliasBase;
        var backingSize = backing.BackingSize;
        if (aliasBase == 0 || backingSize == 0)
        {
            Log.Warn("The guest backing has no host mirror to import: guest memory a shader reads without a cache buffer reads zero until it is uploaded");
            return null;
        }

        return new BackingImportWorker(ImportPiece) { BackingSize = backingSize };

        IBackingPiece? ImportPiece(int index, out string failure)
        {
            failure = string.Empty;
            var size = BackingPieces.Size(index, backingSize, alignment);
            if (size == 0)
            {
                failure = "the piece is outside the backing";
                return null;
            }

            unsafe
            {
                var piece = ImportedHostBuffer.TryImport(device, (void*)(aliasBase + BackingPieces.Offset(index)), size, out var result, out var reason);
                failure = piece is null ? $"{reason}: {result}" : string.Empty;
                return piece;
            }
        }
    }

    // The size of the backing this worker serves; set by Create.
    public ulong BackingSize { get; private init; }

    public long PiecesImported => Volatile.Read(ref _piecesImported);

    public long BytesImported => Volatile.Read(ref _bytesImported);

    public long FailedImports => Volatile.Read(ref _failedImports);

    public double ImportMilliseconds => Volatile.Read(ref _importTicks) * 1000.0 / Stopwatch.Frequency;

    // Asks for a piece. Asking again for one that is queued, imported or failed does nothing.
    public void Request(int pieceIndex)
    {
        if (_stopping || !_requested.TryAdd(pieceIndex, 0))
        {
            return;
        }

        _pending.Enqueue(pieceIndex);
        _wake.Release();
    }

    public bool IsRequested(int pieceIndex) => _requested.ContainsKey(pieceIndex);

    public bool TryGetPiece(int pieceIndex, out IBackingPiece piece)
    {
        if (_pieces.TryGetValue(pieceIndex, out var found))
        {
            piece = found;
            return true;
        }

        piece = null!;
        return false;
    }

    // Takes the next piece that finished importing since the last call, oldest first.
    public bool TryTakeReady(out int pieceIndex, out IBackingPiece piece)
    {
        while (_ready.TryDequeue(out pieceIndex))
        {
            if (_pieces.TryGetValue(pieceIndex, out var found))
            {
                piece = found;
                return true;
            }
        }

        piece = null!;
        return false;
    }

    public string Summary() =>
        FormattableString.Invariant($"bda_import pieces={PiecesImported} bytes={BytesImported} failed={FailedImports} ms={ImportMilliseconds:F0}");

    private void Run()
    {
        while (!_stopping)
        {
            _wake.Wait();
            while (!_stopping && _pending.TryDequeue(out var index))
            {
                var started = Stopwatch.GetTimestamp();
                IBackingPiece? piece = null;
                var failure = string.Empty;
                try
                {
                    piece = _import(index, out failure);
                }
                catch (Exception exception)
                {
                    failure = exception.Message;
                }

                Interlocked.Add(ref _importTicks, Stopwatch.GetTimestamp() - started);
                if (piece is null)
                {
                    Interlocked.Increment(ref _failedImports);
                    Log.Warn(FormattableString.Invariant($"Importing backing piece {index} failed: {failure}"));
                    continue;
                }

                // Queued before the counters move: a reader that sees the count also finds the piece ready.
                _pieces[index] = piece;
                _ready.Enqueue(index);
                Interlocked.Add(ref _bytesImported, (long)piece.Size);
                Interlocked.Increment(ref _piecesImported);
            }
        }
    }

    // Stops the thread, then frees every piece. The device must still be alive and idle.
    public void Dispose()
    {
        _stopping = true;
        _wake.Release();
        _thread.Join();
        foreach (var piece in _pieces.Values)
        {
            piece.Dispose();
        }

        _pieces.Clear();
    }
}
