// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Diagnostics;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelMemoryCompatExports
{
    private const int StatusNonBlocking = 0x0004;
    private const int StatusWriteOnly = 0x0001;
    private const int StatusReadWrite = 0x0002;
    private const short PollReadNormal = 0x0040;
    private const short PollHangUp = 0x0010;
    private const int PollFdSize = 8;
    private const int PollMaxDescriptors = 4096;

    private static bool TryGetPipeEnd(int descriptor, out GuestPipeEndStream pipeEnd)
    {
        lock (_fdGate)
        {
            if (_openFiles.TryGetValue(descriptor, out var stream) && stream is GuestPipeEndStream end)
            {
                pipeEnd = end;
                return true;
            }
        }

        pipeEnd = null!;
        return false;
    }

    private static int ReadGuestPipe(CpuContext ctx, GuestPipeEndStream pipeEnd, ulong bufferAddress, int requested)
    {
        if (pipeEnd.ReadPipe is not { } pipe)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        var buffer = GC.AllocateUninitializedArray<byte>(requested);
        if (pipe.Read(buffer, pipeEnd.NonBlocking, out var read) == GuestPipeReadOutcome.WouldBlock)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TRY_AGAIN;
        }

        if (read > 0 && !TryWriteCompat(ctx, bufferAddress, buffer.AsSpan(0, read)))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)read);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static short PipePollEvents(GuestPipeEndStream pipeEnd, short requested)
    {
        short events = 0;
        if (pipeEnd.ReadPipe is { } readPipe)
        {
            events |= readPipe.HasData ? (short)(requested & (POLLIN | PollReadNormal)) : (short)0;
            events |= readPipe.WriterClosed ? PollHangUp : (short)0;
        }

        if (pipeEnd.WritePipe is { } writePipe)
        {
            events |= writePipe.ReaderClosed ? PollHangUp : (short)(requested & POLLOUT);
        }

        return events;
    }

    private static int PollDescriptors(CpuContext ctx)
    {
        var fdsAddress = ctx[CpuRegister.Rdi];
        var count = (int)Math.Min(unchecked((uint)ctx[CpuRegister.Rsi]), PollMaxDescriptors);
        var timeoutMilliseconds = unchecked((int)ctx[CpuRegister.Rdx]);
        if (fdsAddress == 0 || count == 0)
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        var entries = new byte[count * PollFdSize];
        if (!ctx.Memory.TryRead(fdsAddress, entries))
        {
            return PosixFailure(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        var deadline = timeoutMilliseconds < 0 ? long.MaxValue : Stopwatch.GetTimestamp() + timeoutMilliseconds * Stopwatch.Frequency / 1000;
        while (true)
        {
            var version = GuestPipe.ActivityVersion;
            var ready = 0;
            for (var index = 0; index < count; index++)
            {
                var entry = entries.AsSpan(index * PollFdSize, PollFdSize);
                var descriptor = BinaryPrimitives.ReadInt32LittleEndian(entry);
                var requested = BinaryPrimitives.ReadInt16LittleEndian(entry[4..]);
                short returned = 0;
                if (descriptor >= 0)
                {
                    returned = TryGetPipeEnd(descriptor, out var pipeEnd)
                        ? PipePollEvents(pipeEnd, requested)
                        : (short)(requested & (POLLIN | POLLOUT));
                }

                BinaryPrimitives.WriteInt16LittleEndian(entry[6..], returned);
                if (returned != 0)
                {
                    ready++;
                }
            }

            var now = Stopwatch.GetTimestamp();
            if (ready != 0 || timeoutMilliseconds == 0 || now >= deadline)
            {
                if (!ctx.Memory.TryWrite(fdsAddress, entries))
                {
                    return PosixFailure(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
                }

                ctx[CpuRegister.Rax] = unchecked((ulong)ready);
                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }

            var remaining = deadline == long.MaxValue
                ? 100
                : (int)Math.Clamp((deadline - now) * 1000 / Stopwatch.Frequency, 1, 100);
            GuestPipe.WaitForActivity(version, remaining);
        }
    }
}
