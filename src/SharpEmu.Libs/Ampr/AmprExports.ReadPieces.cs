// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Diagnostics;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;

namespace SharpEmu.Libs.Ampr;

public static partial class AmprExports
{
    private const int PieceBytes = 256 * 1024;
    private const int MaxReadWorkers = 8;

    private sealed class PendingRead(ReadFileCommand command, int index)
    {
        public readonly ReadFileCommand Command = command;
        public readonly int Index = index;
        public readonly long Started = Stopwatch.GetTimestamp();
        public string? Path;
        public ulong Offset = command.FileOffset;
        public ulong Copied;
        public int Result;
        public bool EndOfFile;
    }

    private static PendingRead PrepareRead(ReadFileCommand command, int index)
    {
        var record = new PendingRead(command, index);
        var fileId = command.FileId;
        var size = command.Size;
        var fileOffset = command.FileOffset;
        if (!AmprFileRegistry.TryGetHostPath(fileId, out var hostPath))
        {
            var app0Root = KernelMemoryCompatExports.ResolveGuestPath("$/");
            if (!string.IsNullOrEmpty(app0Root))
            {
                AmprFileRegistry.EnsureApp0Indexed(app0Root);
            }

            if (!AmprFileRegistry.TryGetHostPath(fileId, out hostPath))
            {
                // An unknown id stalls the guest's stream silently, so warn even without tracing.
                if (Interlocked.Increment(ref _unknownReadFileIdWarnings) <= 16)
                {
                    Console.Error.WriteLine(
                        $"[LOADER][WARN] ampr.read_unknown_file_id id=0x{fileId:X8} size=0x{size:X} offset=0x{fileOffset:X}");
                }

                record.Result = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
                return record;
            }
        }

        // Resolve the sequential-read sentinel at execution time to preserve command order.
        if (fileOffset == unchecked((ulong)(long)-1))
        {
            fileOffset = PakDirectoryTracker.ResolveSequentialOffset(fileId, size);
        }
        else if (fileOffset > long.MaxValue)
        {
            fileOffset = 0;
        }

        if (fileOffset > long.MaxValue)
            record.Result = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        record.Path = hostPath;
        record.Offset = fileOffset;
        return record;
    }

    private static void FinishRead(CpuContext ctx, ulong commandBuffer, PendingRead read)
    {
        var command = read.Command;
        var ticks = Stopwatch.GetTimestamp() - read.Started;
        IoStats.Read(read.Copied, ticks);
        if (_traceAmpr) AmprActivity.Read(read.Copied, ticks);
        TraceAmprRead(ctx, commandBuffer, command.FileId, command.Destination, command.Size,
            read.Offset, read.Copied, read.Path, read.Result, ticks);
        if (read.Result == 0)
            PakDirectoryTracker.OnReadCompleted(ctx, command.FileId, command.Destination, read.Offset, read.Copied);
    }

    private sealed class ReadPiece(PendingRead record, CachedHostFile? file, ulong offset, int size, bool last)
    {
        public PendingRead Record => record;
        public bool Last => last;
        private bool _finished;
        public bool Ready => size == 0 || Volatile.Read(ref _finished);
        private byte[]? _data;
        private int _bytes;
        private int _result;

        public void Start(uint priority)
        {
            if (size == 0) return;
            _data = ArrayPool<byte>.Shared.Rent(size);
            file!.Retain();
            AprReadWorkers.Enqueue(this, priority);
        }

        public void Read(int worker)
        {
            try
            {
                BeforeAprPieceReadForTests?.Invoke(record.Command.FileId, offset);
                while (_bytes < size)
                {
                    int count = file!.Read(worker, _data.AsSpan(_bytes, size - _bytes), checked((long)(offset + (uint)_bytes)));
                    if (count == 0) break;
                    _bytes += count;
                }
            }
            catch (UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(record.Path);
                _result = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED;
            }
            catch (IOException) { _result = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND; }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[LOADER][ERROR] APR read at {offset:X} failed: {e}");
                _result = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
            }
            finally
            {
                file!.Dispose();
                lock (this)
                {
                    Volatile.Write(ref _finished, true);
                    Monitor.Pulse(this);
                }
            }
        }

        public void Retire(CpuContext ctx, bool publish)
        {
            if (size == 0) return;
            if (!Ready)
            {
                lock (this)
                    while (!_finished) Monitor.Wait(this);
            }
            try
            {
                if (!publish || offset - record.Offset != record.Copied) return;
                if (_bytes > 0 && !ctx.Memory.TryWrite(record.Command.Destination + record.Copied, _data.AsSpan(0, _bytes)))
                {
                    record.Result = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                    return;
                }
                record.Copied += (uint)_bytes;
                record.EndOfFile = _bytes != size;
                record.Result = _result;
            }
            finally
            {
                if (_data != null) ArrayPool<byte>.Shared.Return(_data);
            }
        }
    }

    internal static Action<uint, ulong>? BeforeAprPieceReadForTests { get; set; }

    private static IEnumerable<ReadPiece> GetReadPieces(CapturedCommands commands, int start)
    {
        for (var i = start; i < commands.Order.Length && commands.Order[i].Kind == 0; i++)
        {
            var command = commands.ReadCommands[commands.Order[i].Index];
            // Directory reads can set the cursor used by a later implicit-offset read.
            if (i != start && (command.FileOffset == ulong.MaxValue ||
                !SubmissionOrder.IsClear(commands.Ordered, i, command.Destination, command.Size, unmap: false, waive: true)))
                yield break;

            var record = PrepareRead(command, i);
            CachedHostFile? file = null;
            if (record.Result == 0 && command.Size != 0)
                TryGetCachedHostFile(record.Path!, out file, out record.Result);
            using var lease = file;
            ulong issued = 0;
            while (issued < command.Size && record.Result == 0 && !record.EndOfFile)
            {
                var offset = record.Offset + issued;
                var size = (int)Math.Min(command.Size - issued, PieceBytes - offset % PieceBytes);
                issued += (uint)size;
                yield return new ReadPiece(record, file, offset, size, issued == command.Size);
            }
            if (issued == 0 || issued < command.Size)
                yield return new ReadPiece(record, file, record.Offset, 0, true);
            if (command.FileOffset == ulong.MaxValue || record.Result != 0) yield break;
        }
    }

    // Host reads may run ahead. Only the queue owner touches guest memory, in record and byte order.
    private static int RunReadPieces(CpuContext ctx, CapturedCommands commands, ref int next)
    {
        using var pieces = GetReadPieces(commands, next).GetEnumerator();
        var pending = new Queue<ReadPiece>(MaxReadWorkers);
        var exhausted = false;
        try
        {
            while (true)
            {
                while (!exhausted && pending.Count < MaxReadWorkers &&
                    (!pending.TryPeek(out var oldest) || !oldest.Ready))
                {
                    exhausted = !pieces.MoveNext();
                    if (exhausted) break;
                    var piece = pieces.Current;
                    piece.Start(commands.Priority);
                    pending.Enqueue(piece);
                }
                if (!pending.TryDequeue(out var first)) return 0;
                first.Retire(ctx, publish: true);
                next = first.Record.Index;
                if (first.Last || first.Record.Result != 0)
                {
                    FinishRead(ctx, commands.CommandBuffer, first.Record);
                    SubmissionOrder.Retire(commands.Ordered, next);
                }
                if (first.Record.Result != 0) return first.Record.Result;
            }
        }
        finally
        {
            while (pending.TryDequeue(out var piece)) piece.Retire(ctx, publish: false);
        }
    }

    internal static (int Active, int Peak, int Pending) ReadPieceActivity(bool resetPeak = false) =>
        AprReadWorkers.Activity(resetPeak);

    private static class AprReadWorkers
    {
        private static readonly PriorityQueue<ReadPiece, (uint Priority, long Sequence)> _pending = new();
        private static long _sequence;
        private static int _workers, _busy, _peak;

        public static void Enqueue(ReadPiece piece, uint priority)
        {
            lock (_pending)
            {
                _pending.Enqueue(piece, (priority, ++_sequence));
                if (_workers < MaxReadWorkers && _pending.Count + _busy > _workers)
                {
                    var worker = _workers++;
                    new Thread(() => Run(worker)) { IsBackground = true, Name = $"SharpEmu-APR read {worker}" }.Start();
                }
                Monitor.Pulse(_pending);
            }
        }

        public static (int Active, int Peak, int Pending) Activity(bool resetPeak)
        {
            lock (_pending)
            {
                var peak = _peak;
                if (resetPeak) _peak = _busy;
                return (_busy, peak, _pending.Count);
            }
        }

        private static void Run(int worker)
        {
            while (true)
            {
                ReadPiece piece;
                lock (_pending)
                {
                    while (_pending.Count == 0) Monitor.Wait(_pending);
                    piece = _pending.Dequeue();
                    _peak = Math.Max(_peak, ++_busy);
                }
                try { piece.Read(worker); }
                finally { lock (_pending) _busy--; }
            }
        }
    }
}
