// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Kernel;

internal enum GuestPipeReadOutcome
{
    Data,
    EndOfFile,
    WouldBlock,
}

internal sealed class GuestPipe
{
    private static readonly object _activityGate = new();
    private static long _activityVersion;

    private readonly object _gate = new();
    private byte[] _buffer = new byte[4096];
    private int _head;
    private int _count;
    private bool _writerClosed;
    private bool _readerClosed;

    public static long ActivityVersion => Interlocked.Read(ref _activityVersion);

    public bool HasData
    {
        get
        {
            lock (_gate)
            {
                return _count != 0;
            }
        }
    }

    public int Available
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    public static void NotifyActivity() => SignalActivity();

    public bool WriterClosed
    {
        get
        {
            lock (_gate)
            {
                return _writerClosed;
            }
        }
    }

    public bool ReaderClosed
    {
        get
        {
            lock (_gate)
            {
                return _readerClosed;
            }
        }
    }

    public static bool WaitForActivity(long observedVersion, int timeoutMilliseconds)
    {
        lock (_activityGate)
        {
            if (Interlocked.Read(ref _activityVersion) != observedVersion)
            {
                return true;
            }

            return Monitor.Wait(_activityGate, timeoutMilliseconds);
        }
    }

    public GuestPipeReadOutcome Read(Span<byte> destination, bool nonBlocking, out int read)
    {
        lock (_gate)
        {
            while (_count == 0)
            {
                if (_writerClosed)
                {
                    read = 0;
                    return GuestPipeReadOutcome.EndOfFile;
                }

                if (nonBlocking)
                {
                    read = 0;
                    return GuestPipeReadOutcome.WouldBlock;
                }

                Monitor.Wait(_gate);
            }

            read = Math.Min(destination.Length, _count);
            var first = Math.Min(read, _buffer.Length - _head);
            _buffer.AsSpan(_head, first).CopyTo(destination);
            _buffer.AsSpan(0, read - first).CopyTo(destination[first..]);
            _head = (_head + read) % _buffer.Length;
            _count -= read;
            return GuestPipeReadOutcome.Data;
        }
    }

    public bool Write(ReadOnlySpan<byte> source)
    {
        lock (_gate)
        {
            if (_readerClosed)
            {
                return false;
            }

            if (_count + source.Length > _buffer.Length)
            {
                var grown = new byte[Math.Max(_buffer.Length * 2, _count + source.Length)];
                var first = Math.Min(_count, _buffer.Length - _head);
                _buffer.AsSpan(_head, first).CopyTo(grown);
                _buffer.AsSpan(0, _count - first).CopyTo(grown.AsSpan(first));
                _buffer = grown;
                _head = 0;
            }

            var tail = (_head + _count) % _buffer.Length;
            var firstPart = Math.Min(source.Length, _buffer.Length - tail);
            source[..firstPart].CopyTo(_buffer.AsSpan(tail));
            source[firstPart..].CopyTo(_buffer);
            _count += source.Length;
            Monitor.PulseAll(_gate);
        }

        SignalActivity();
        return true;
    }

    public void CloseReader()
    {
        lock (_gate)
        {
            _readerClosed = true;
            _count = 0;
            Monitor.PulseAll(_gate);
        }

        SignalActivity();
    }

    public void CloseWriter()
    {
        lock (_gate)
        {
            _writerClosed = true;
            Monitor.PulseAll(_gate);
        }

        SignalActivity();
    }

    private static void SignalActivity()
    {
        lock (_activityGate)
        {
            Interlocked.Increment(ref _activityVersion);
            Monitor.PulseAll(_activityGate);
        }
    }
}

internal sealed class GuestPipeEndStream(GuestPipe? readPipe, GuestPipe? writePipe) : Stream
{
    private int _disposed;

    public GuestPipe? ReadPipe { get; } = readPipe;

    public GuestPipe? WritePipe { get; } = writePipe;

    public bool NonBlocking { get; set; }

    public override bool CanRead => ReadPipe is not null;

    public override bool CanWrite => WritePipe is not null;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (ReadPipe is null)
        {
            throw new NotSupportedException();
        }

        return ReadPipe.Read(buffer.AsSpan(offset, count), nonBlocking: false, out var read) == GuestPipeReadOutcome.Data ? read : 0;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (WritePipe is null || !WritePipe.Write(buffer.AsSpan(offset, count)))
        {
            throw new IOException("The pipe has no reader.");
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ReadPipe?.CloseReader();
            WritePipe?.CloseWriter();
        }

        base.Dispose(disposing);
    }
}
