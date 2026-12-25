// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SharpEmu.Core.Cpu.Native;

public sealed unsafe partial class DirectExecutionBackend
{
    private const uint ContextAmd64ControlIntegerFloatingPoint = 0x0010000Bu;
    private const int ContextVectorsOffset = 0x1A0;
    private const int IdleCodeRangeSeconds = 5;

    private static readonly int[] _capturedRegisterOffsets =
        [CTX_RAX, CTX_RCX, CTX_RDX, CTX_RBX, CTX_RSP, CTX_RBP, CTX_RSI, CTX_RDI, CTX_R8, CTX_R9, CTX_R10, CTX_R11, CTX_R12, CTX_R13, CTX_R14, CTX_R15];

    private IdleThreadMonitor? _idleThreadMonitor;
    private IReadOnlyList<(ulong Start, ulong End)> _idleCodeRanges = [];
    private long _idleCodeRangesTaken;

    private void StartIdleThreadMonitor()
    {
        if (!IdleWaitHooks.IsSupported || _idleThreadMonitor is not null)
        {
            return;
        }

        if (_guestTlsBaseTlsIndex >= WindowsTebTlsSlotCount)
        {
            Console.Error.WriteLine("[LOADER][WARN] Idle guest loops keep spinning: no inline TLS slot for the guest thread pointer.");
            return;
        }

        _idleThreadMonitor = new IdleThreadMonitor(
            SnapshotRunningGuestThreads, SnapshotGuestCodeRanges, WindowsTebTlsSlotsOffset + sizeof(ulong) * _guestTlsBaseTlsIndex);
        _idleThreadMonitor.Start();
    }

    private void StopIdleThreadMonitor() => Interlocked.Exchange(ref _idleThreadMonitor, null)?.Stop();

    private List<IdleThreadMonitor.GuestThread> SnapshotRunningGuestThreads()
    {
        using (LockGate("SnapshotRunningGuestThreads"))
        {
            var running = new List<IdleThreadMonitor.GuestThread>(_guestThreads.Count + _externalGuestThreads.Count);
            foreach (var thread in _guestThreads.Values)
            {
                if (Volatile.Read(ref thread.HostThreadId) is var hostThreadId and not 0)
                {
                    running.Add(new(hostThreadId, thread.Context.FsBase, thread.StackBase, thread.StackBase + thread.StackSize, thread.Name));
                }
            }

            foreach (var thread in _externalGuestThreads.Values)
            {
                if (Volatile.Read(ref thread.HostThreadId) is var hostThreadId and not 0)
                {
                    running.Add(new(hostThreadId, thread.Context.FsBase, 0, 0, thread.Name));
                }
            }

            return running;
        }
    }

    private IReadOnlyList<(ulong Start, ulong End)> SnapshotGuestCodeRanges()
    {
        if (_idleCodeRangesTaken != 0 && Stopwatch.GetElapsedTime(_idleCodeRangesTaken).TotalSeconds < IdleCodeRangeSeconds)
        {
            return _idleCodeRanges;
        }

        var ranges = new List<(ulong Start, ulong End)>();
        if (_cpuContext is not null && TryGetVirtualMemory(_cpuContext, out var memory))
        {
            ranges.AddRange(BuildTlsPatchScanRanges(memory.SnapshotRegions()).Select(static range => (range.Start, range.End)));
        }

        lock (_tlsPatchRangeGate)
        {
            ranges.AddRange(_tlsLoadSlabs.Select(static slab => ((ulong)slab, (ulong)slab + AllocationGranularity)));
        }

        _idleCodeRangesTaken = Stopwatch.GetTimestamp();
        return _idleCodeRanges = ranges;
    }

    internal static bool TryReadGuestBytes(ulong address, Span<byte> destination)
    {
        if (!IsCanonicalUserAddress(address))
        {
            return false;
        }

        fixed (byte* target = destination)
        {
            return ReadProcessMemory(-1, (nint)address, target, (nuint)destination.Length, out var read) != 0 &&
                read == (nuint)destination.Length;
        }
    }

    internal static bool TryReadThreadCycles(SafeWaitHandle thread, out ulong cycles) =>
        QueryThreadCycleTime(thread.DangerousGetHandle(), out cycles) != 0;

    internal static bool TryCaptureGuestState(SafeWaitHandle thread, GuestMachineState state)
    {
        var captureCode = ThreadCaptureCode.Value;
        if (captureCode.IsInvalid)
        {
            return false;
        }

        var storage = stackalloc byte[Win64ContextSize + 15];
        var record = (void*)(((nuint)storage + 15) & ~(nuint)15);
        new Span<byte>(record, Win64ContextSize).Clear();
        WriteCtxU32(record, Win64ContextFlagsOffset, ContextAmd64ControlIntegerFloatingPoint);
        if (((delegate* unmanaged<nint, void*, int>)captureCode.DangerousGetHandle())(thread.DangerousGetHandle(), record) == 0)
        {
            return false;
        }

        for (var index = 0; index < _capturedRegisterOffsets.Length; index++)
        {
            state.Registers[index] = ReadCtxU64(record, _capturedRegisterOffsets[index]);
            state.Vectors[index * GuestMachineState.LanesPerVector] = ReadCtxU64(record, ContextVectorsOffset + index * 16);
            state.Vectors[index * GuestMachineState.LanesPerVector + 1] = ReadCtxU64(record, ContextVectorsOffset + index * 16 + 8);
        }

        state.KnownVectorHalves = GuestMachineState.AllLowHalvesKnown;
        state.InstructionPointer = ReadCtxU64(record, CTX_RIP);
        state.Flags = ReadCtxU32(record, ContextEflagsOffset);
        return true;
    }

    internal static bool TryRedirectCall(ulong call, ulong target, ulong newTarget)
    {
        var expected = (long)(target - (call + 5));
        var displacement = (long)(newTarget - (call + 5));
        if (displacement != (int)displacement)
        {
            return false;
        }

        lock (ImportStubPatchGate)
        {
            uint protection = 0;
            if (!VirtualProtect((void*)(call + 1), sizeof(int), 64u, &protection))
            {
                return false;
            }

            var redirected = *(byte*)call == 0xE8 &&
                Interlocked.CompareExchange(ref *(int*)(call + 1), (int)displacement, (int)expected) == expected;
            VirtualProtect((void*)(call + 1), sizeof(int), protection, &protection);
            FlushInstructionCache(GetCurrentProcess(), (void*)call, 5);
            return redirected;
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int QueryThreadCycleTime(nint thread, out ulong cycles);
}
