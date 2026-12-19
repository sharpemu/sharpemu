// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelPosixCompatExports
{
    private const int KeventSize = 32;
    private const int MaximumKevents = 4096;
    private const short FilterRead = -1;
    private const short FilterWrite = -2;
    private const short FilterTimer = -7;
    private const short FilterUser = -11;
    private const ushort EventAdd = 0x0001;
    private const ushort EventDelete = 0x0002;
    private const ushort EventEnable = 0x0004;
    private const ushort EventDisable = 0x0008;
    private const ushort EventOneShot = 0x0010;
    private const ushort EventClear = 0x0020;
    private const ushort EventReceipt = 0x0040;
    private const ushort EventDispatch = 0x0080;
    private const ushort EventError = 0x4000;
    private const ushort EventEndOfFile = 0x8000;
    private const uint NoteTrigger = 0x01000000;
    private const uint NoteControlMask = 0xC0000000;
    private const uint NoteAnd = 0x40000000;
    private const uint NoteOr = 0x80000000;
    private const uint NoteCopy = 0xC0000000;
    private const uint NoteFlagsMask = 0x00FFFFFF;
    private const uint NoteSeconds = 0x01;
    private const uint NoteMicroseconds = 0x04;
    private const uint NoteNanoseconds = 0x08;
    private const int PipeWriteSpace = 65536;

    private sealed class KeventRegistration
    {
        public ulong Ident;
        public short Filter;
        public ushort Flags;
        public uint FilterFlags;
        public long Data;
        public ulong UserData;
        public bool Enabled = true;
        public bool Triggered;
        public long PeriodTicks;
        public long NextDeadline;
        public long ReportedActivity = -1;
    }

    private sealed class GuestKqueue : Stream
    {
        public readonly object Gate = new();
        public readonly Dictionary<(ulong Ident, short Filter), KeventRegistration> Registrations = [];

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [SysAbiExport(Nid = "nh2IFMgKTv8", ExportName = "kqueue", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Kqueue(CpuContext ctx) =>
        ReturnPosix(ctx, KernelMemoryCompatExports.RegisterOpenFileStream(new GuestKqueue()));

    [SysAbiExport(Nid = "RW-GEfpnsqg", ExportName = "kevent", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Kevent(CpuContext ctx)
    {
        var queueDescriptor = unchecked((int)ctx[CpuRegister.Rdi]);
        var changeList = ctx[CpuRegister.Rsi];
        var changeCount = unchecked((int)ctx[CpuRegister.Rdx]);
        var eventList = ctx[CpuRegister.Rcx];
        var eventCount = unchecked((int)ctx[CpuRegister.R8]);
        var timeoutAddress = ctx[CpuRegister.R9];
        if (!KernelMemoryCompatExports.TryGetOpenFileStream(queueDescriptor, out var stream) || stream is not GuestKqueue queue)
        {
            return PosixFailure(ctx, Ebadf);
        }

        if (changeCount is < 0 or > MaximumKevents || eventCount is < 0 or > MaximumKevents)
        {
            return PosixFailure(ctx, Einval);
        }

        long deadline = long.MaxValue;
        if (timeoutAddress != 0)
        {
            if (!GuestReadU64(ctx, timeoutAddress, out var seconds) || !GuestReadU64(ctx, timeoutAddress + 8, out var nanoseconds))
            {
                return PosixFailure(ctx, Efault);
            }

            if ((long)seconds < 0 || nanoseconds >= 1_000_000_000) return PosixFailure(ctx, Einval);
            var ticks = (double)seconds * Stopwatch.Frequency + (double)nanoseconds * Stopwatch.Frequency / 1_000_000_000;
            deadline = ticks >= long.MaxValue / 2 ? long.MaxValue : Stopwatch.GetTimestamp() + (long)ticks;
        }

        var output = new List<byte[]>();
        if (changeCount != 0)
        {
            var changes = new byte[changeCount * KeventSize];
            if (!GuestRead(ctx, changeList, changes)) return PosixFailure(ctx, Efault);
            lock (queue.Gate)
            {
                for (var index = 0; index < changeCount; index++)
                {
                    var change = changes.AsSpan(index * KeventSize, KeventSize);
                    var error = ApplyKeventChange(queue, change);
                    var flags = BinaryPrimitives.ReadUInt16LittleEndian(change[10..]);
                    if (error == 0 && (flags & EventReceipt) == 0) continue;
                    if (output.Count >= eventCount)
                    {
                        if (error != 0) return PosixFailure(ctx, error);
                        continue;
                    }

                    var entry = change.ToArray();
                    BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(10), EventError);
                    BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(16), error);
                    output.Add(entry);
                }
            }

            GuestPipe.NotifyActivity();
        }

        if (output.Count != 0 || eventCount == 0)
        {
            return WriteKevents(ctx, eventList, output);
        }

        while (true)
        {
            var version = GuestPipe.ActivityVersion;
            long nextTimer;
            bool polls;
            lock (queue.Gate)
            {
                CollectKevents(queue, eventCount, output, out nextTimer, out polls);
            }

            var now = Stopwatch.GetTimestamp();
            if (output.Count != 0 || now >= deadline)
            {
                return WriteKevents(ctx, eventList, output);
            }

            var wake = Math.Min(deadline, nextTimer);
            var waitMilliseconds = wake == long.MaxValue
                ? 100
                : (int)Math.Clamp((wake - now) * 1000 / Stopwatch.Frequency, 1, 100);
            if (polls) waitMilliseconds = Math.Min(waitMilliseconds, 10);
            GuestPipe.WaitForActivity(version, waitMilliseconds);
            GuestThreadExecution.Scheduler?.DeliverPendingGuestExceptionIfReady(ctx);
        }
    }

    private static int WriteKevents(CpuContext ctx, ulong eventList, List<byte[]> events)
    {
        for (var index = 0; index < events.Count; index++)
        {
            if (!GuestWrite(ctx, eventList + (ulong)(index * KeventSize), events[index])) return PosixFailure(ctx, Efault);
        }

        return ReturnPosix(ctx, events.Count);
    }

    private static int ApplyKeventChange(GuestKqueue queue, ReadOnlySpan<byte> change)
    {
        var ident = BinaryPrimitives.ReadUInt64LittleEndian(change);
        var filter = BinaryPrimitives.ReadInt16LittleEndian(change[8..]);
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(change[10..]);
        var filterFlags = BinaryPrimitives.ReadUInt32LittleEndian(change[12..]);
        var data = BinaryPrimitives.ReadInt64LittleEndian(change[16..]);
        var userData = BinaryPrimitives.ReadUInt64LittleEndian(change[24..]);
        if (filter is not (FilterRead or FilterWrite or FilterTimer or FilterUser))
        {
            ReportUnsupportedProcessCall($"kevent-filter-{filter}", $"filter {filter} is not supported; the change is reported with EV_ERROR EINVAL.");
            return Einval;
        }

        var key = (ident, filter);
        if ((flags & EventDelete) != 0)
        {
            return queue.Registrations.Remove(key) ? 0 : Enoent;
        }

        if (!queue.Registrations.TryGetValue(key, out var registration))
        {
            if ((flags & EventAdd) == 0) return Enoent;
            if (filter is FilterRead or FilterWrite && !IsKeventDescriptorOpen(unchecked((int)ident))) return Ebadf;
            registration = new KeventRegistration { Ident = ident, Filter = filter };
            queue.Registrations[key] = registration;
        }

        if ((flags & EventAdd) != 0)
        {
            registration.Flags = (ushort)(flags & (EventOneShot | EventClear | EventDispatch));
            registration.UserData = userData;
            registration.Enabled = true;
            if (filter == FilterTimer)
            {
                if (data <= 0) return Einval;
                registration.PeriodTicks = Math.Max(1, ConvertTimerPeriod(data, filterFlags));
                registration.NextDeadline = Stopwatch.GetTimestamp() + registration.PeriodTicks;
            }
            else if (filter != FilterUser)
            {
                registration.FilterFlags = filterFlags;
                registration.Data = data;
            }
        }

        if (filter == FilterUser)
        {
            var value = filterFlags & NoteFlagsMask;
            registration.FilterFlags = (filterFlags & NoteControlMask) switch
            {
                NoteAnd => registration.FilterFlags & value,
                NoteOr => registration.FilterFlags | value,
                NoteCopy => value,
                _ => registration.FilterFlags,
            };
            if ((filterFlags & NoteTrigger) != 0) registration.Triggered = true;
        }

        if ((flags & EventEnable) != 0) registration.Enabled = true;
        if ((flags & EventDisable) != 0) registration.Enabled = false;
        return 0;
    }

    private static long ConvertTimerPeriod(long data, uint filterFlags)
    {
        double seconds = (filterFlags & 0x0F) switch
        {
            NoteSeconds => data,
            NoteMicroseconds => data / 1_000_000.0,
            NoteNanoseconds => data / 1_000_000_000.0,
            _ => data / 1000.0,
        };
        return (long)Math.Min(seconds * Stopwatch.Frequency, long.MaxValue / 4);
    }

    private static bool IsKeventDescriptorOpen(int descriptor) =>
        KernelMemoryCompatExports.DescribeDescriptor(descriptor, out _) != KernelMemoryCompatExports.GuestDescriptorKind.None ||
        KernelSocketCompatExports.TryDescribeSocket(descriptor, out _, out _, out _, out _) ||
        descriptor is 0 or 1 or 2;

    private static void CollectKevents(GuestKqueue queue, int capacity, List<byte[]> output, out long nextTimer, out bool polls)
    {
        nextTimer = long.MaxValue;
        polls = false;
        var now = Stopwatch.GetTimestamp();
        var activity = GuestPipe.ActivityVersion;
        foreach (var (key, registration) in queue.Registrations.ToArray())
        {
            if (output.Count >= capacity) break;
            if (!registration.Enabled) continue;
            var ready = false;
            long data = 0;
            var endOfFile = false;
            var filterFlags = 0u;
            switch (registration.Filter)
            {
                case FilterRead:
                case FilterWrite:
                    ready = ProbeDescriptor(unchecked((int)registration.Ident), registration.Filter == FilterRead,
                        out data, out endOfFile, out var socketPoll);
                    polls |= socketPoll;
                    if (ready && (registration.Flags & EventClear) != 0)
                    {
                        if (registration.ReportedActivity == activity && !socketPoll)
                        {
                            ready = false;
                        }
                        else
                        {
                            registration.ReportedActivity = activity;
                        }
                    }

                    break;
                case FilterTimer:
                    if (now >= registration.NextDeadline)
                    {
                        var expirations = 1 + (now - registration.NextDeadline) / registration.PeriodTicks;
                        registration.NextDeadline += expirations * registration.PeriodTicks;
                        data = expirations;
                        ready = true;
                    }

                    nextTimer = Math.Min(nextTimer, registration.NextDeadline);
                    break;
                case FilterUser:
                    ready = registration.Triggered;
                    filterFlags = registration.FilterFlags;
                    if (ready && (registration.Flags & EventClear) != 0)
                    {
                        registration.Triggered = false;
                        registration.FilterFlags = 0;
                    }

                    break;
            }

            if (!ready) continue;
            var entry = new byte[KeventSize];
            BinaryPrimitives.WriteUInt64LittleEndian(entry, registration.Ident);
            BinaryPrimitives.WriteInt16LittleEndian(entry.AsSpan(8), registration.Filter);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(10), (ushort)(registration.Flags | (endOfFile ? EventEndOfFile : 0)));
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(12), filterFlags);
            BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(16), data);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(24), registration.UserData);
            output.Add(entry);
            if ((registration.Flags & EventOneShot) != 0) queue.Registrations.Remove(key);
            else if ((registration.Flags & EventDispatch) != 0) registration.Enabled = false;
        }
    }

    private static bool ProbeDescriptor(int descriptor, bool read, out long data, out bool endOfFile, out bool socketPoll)
    {
        data = 0;
        endOfFile = false;
        socketPoll = false;
        if (KernelMemoryCompatExports.TryGetPipeEndStream(descriptor, out var pipeEnd))
        {
            if (read)
            {
                if (pipeEnd.ReadPipe is not { } readPipe) return false;
                data = readPipe.Available;
                endOfFile = readPipe.WriterClosed;
                return data > 0 || endOfFile;
            }

            if (pipeEnd.WritePipe is not { } writePipe) return false;
            endOfFile = writePipe.ReaderClosed;
            data = endOfFile ? 0 : PipeWriteSpace;
            return true;
        }

        if (KernelSocketCompatExports.TryDescribeSocket(descriptor, out _, out _, out _, out var socket) && socket is not null)
        {
            socketPoll = true;
            try
            {
                if (read)
                {
                    if (!socket.Poll(0, SelectMode.SelectRead)) return false;
                    data = socket.Available;
                    endOfFile = data == 0 && socket.SocketType == SocketType.Stream && socket.Connected;
                    return true;
                }

                if (!socket.Poll(0, SelectMode.SelectWrite)) return false;
                data = socket.SendBufferSize;
                return true;
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                endOfFile = true;
                return true;
            }
        }

        if (KernelMemoryCompatExports.TryGetOpenFileStream(descriptor, out var stream) && read && stream.CanSeek)
        {
            try
            {
                data = Math.Max(0, stream.Length - stream.Position);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                data = 0;
            }
        }

        return true;
    }
}
