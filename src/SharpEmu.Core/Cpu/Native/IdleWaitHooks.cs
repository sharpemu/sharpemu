// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Iced.Intel;
using SharpEmu.Libs.Kernel;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Core.Cpu.Native;

internal static unsafe class IdleWaitHooks
{
    internal readonly record struct Policy(
        double YieldAfterMicroseconds,
        double SleepAfterMicroseconds,
        double WaitedPerSlept,
        double MinimumSleepMicroseconds,
        double MaximumSleepMicroseconds);

    internal readonly record struct Sleeper(int Index, long Sleep, int HostThreadId, ulong WaitCall, int Instructions);

    internal static readonly Policy SingleWaiter = new(50, 1000, 16, 100, 2500);
    internal static readonly Policy WorkerPool = new(20, 50, 1, 500, 2500);

    private const double RoundMarginMicroseconds = 5;
    private const int CyclesPerInstruction = 4;
    private const int AwakePerWorkedShift = 4;
    private const int LoopIdentifierShift = 24;
    private const int RegionBytes = 0x10000;
    private const int CellCount = 1024;
    private const int CacheLineBytes = 64;
    private const int CallBytes = 5;
    private const uint HighResolutionTimer = 2;
    private const uint TimerAllAccess = 0x1F0003;
    private const int WaitLimitMilliseconds = 8;
    private const uint TebThreadIdOffset = 0x48;

    private const int YieldOffset = 0;
    private const int SleepOffset = 8;
    private const int ScaleOffset = 16;
    private const int MinimumOffset = 24;
    private const int MaximumOffset = 32;
    // The cell of the one worker of a pool that waits like a single waiter, or 0. Other loops have no seat.
    private const int SeatOffset = 40;
    private const int NoSeat = 1;

    private const int PlaceOffset = 0;
    private const int StartOffset = 8;
    private const int LastOffset = 16;
    private const int WorkedOffset = 24;
    private const int LoopOffset = 28;
    private const int TimerOffset = 32;
    private const int FrameOffset = 40;
    private const int SleepsOffset = 48;
    private const int AwakeLoopsOffset = 56;

    private const int ScratchOffset = 56;
    private const int HostThreadOffset = 64;
    private const int VectorOffset = 96;
    private const int VectorBytes = 32;
    private const int VectorCount = 16;
    private const int FrameBytes = VectorOffset + VectorCount * VectorBytes;

    private static readonly AssemblerRegister64[] _checkRegisters = [rcx, rdx, r8, r9];
    private static readonly AssemblerRegister64[] _waitRegisters = [rbx, rbp, rsi, rdi, r10, r11, r12, r13, r14, r15];

    private readonly record struct Loop(ulong WaitCall, int Instructions, ulong Policy);

    private static readonly object _gate = new();
    private static readonly List<Loop> _loops = [];
    private static readonly Dictionary<ulong, ulong> _targets = [];
    private static readonly List<(ulong Start, int Used)> _regions = [];
    private static byte* _cells;
    private static ulong _singleWaiter;
    private static int* _attachedCells;
    private static uint _tlsSlot;

    internal static bool IsSupported { get; } = TryInitialize();

    internal static bool IsInUse => CellsInUse != 0;

    private static int CellsInUse => Math.Min(Volatile.Read(ref *_attachedCells), CellCount);

    internal static bool IsInstalled(IdleLoop loop)
    {
        lock (_gate)
        {
            return _loops.Exists(known => loop.WaitCalls.Contains(known.WaitCall));
        }
    }

    internal static ulong ResolveTarget(ulong target)
    {
        lock (_gate)
        {
            while (_targets.TryGetValue(target, out var original))
            {
                target = original;
            }

            return target;
        }
    }

    internal static bool TryInstall(IdleLoop loop, in Policy policy)
    {
        lock (_gate)
        {
            var policyAddress = AllocatePolicy(policy);
            *(ulong*)(policyAddress + SeatOffset) = NoSeat;
            _loops.Add(new Loop(loop.WaitCalls[0], loop.Instructions, policyAddress));
            var identifier = _loops.Count;
            foreach (var work in loop.WorkCalls)
            {
                if (!TryRedirect(work, target => EmitWorkStub(target, identifier, policyAddress))) return false;
            }

            var roundLimit = (int)Ticks(RoundMarginMicroseconds) + loop.Instructions * CyclesPerInstruction;
            return TryRedirect(loop.WaitCalls[0], target => EmitWaitStub(target, identifier, roundLimit, policyAddress));
        }
    }

    internal static void SetPolicy(ulong waitCall, in Policy policy)
    {
        lock (_gate)
        {
            var address = _loops[FindLoop(waitCall)].Policy;
            WritePolicy(address, policy);
            Interlocked.CompareExchange(ref *(ulong*)(address + SeatOffset), 0, NoSeat);
        }
    }

    internal static void AllowSleep(int index, ulong waitCall, bool allowed)
    {
        lock (_gate)
        {
            ref var awakeLoops = ref *(ulong*)(Cell(index) + AwakeLoopsOffset);
            var loop = 1UL << AwakeLoopBit(FindLoop(waitCall) + 1);
            Volatile.Write(ref awakeLoops, allowed ? awakeLoops & ~loop : awakeLoops | loop);
        }
    }

    internal static int CountSleepers(ulong waitCall)
    {
        lock (_gate)
        {
            var identifier = FindLoop(waitCall) + 1;
            return Enumerable.Range(0, CellsInUse).Count(index => IsAsleep(index) && Volatile.Read(ref *(int*)(Cell(index) + LoopOffset)) == identifier);
        }
    }

    // Whether a worker of the pool holds the place of the one that waits like a single waiter.
    internal static bool HasAwakeWorker(ulong waitCall)
    {
        lock (_gate)
        {
            return Volatile.Read(ref *(ulong*)(_loops[FindLoop(waitCall)].Policy + SeatOffset)) is not (0 or NoSeat);
        }
    }

    internal static long CountSleeps() =>
        Enumerable.Range(0, CellsInUse).Sum(static index => Volatile.Read(ref *(long*)(Cell(index) + SleepsOffset)));

    internal static bool TryFindSleeper(ref int index)
    {
        var cells = CellsInUse;
        for (var visited = 0; visited < cells; visited++)
        {
            index = (index + 1) % cells;
            if (IsAsleep(index))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryReadSleeper(int index, GuestMachineState state, out Sleeper sleeper)
    {
        sleeper = default;
        var cell = Cell(index);
        var sleep = Volatile.Read(ref *(long*)(cell + SleepsOffset));
        var frame = Volatile.Read(ref *(ulong*)(cell + FrameOffset));
        if (frame == 0)
        {
            return false;
        }

        var start = (frame - FrameBytes) & ~(ulong)(VectorBytes - 1);
        var savedOffset = (int)(frame - start);
        var savedWords = _waitRegisters.Length + _checkRegisters.Length + 3;
        Span<byte> bytes = stackalloc byte[savedOffset + savedWords * sizeof(ulong)];
        if (!DirectExecutionBackend.TryReadGuestBytes(start, bytes) ||
            Volatile.Read(ref *(ulong*)(cell + FrameOffset)) != frame ||
            Volatile.Read(ref *(long*)(cell + SleepsOffset)) != sleep)
        {
            return false;
        }

        var saved = MemoryMarshal.Cast<byte, ulong>(bytes[savedOffset..]);
        for (var word = 0; word < _waitRegisters.Length; word++)
        {
            state.Registers[NumberOf(_waitRegisters[^(word + 1)])] = saved[word];
        }

        for (var word = 0; word < _checkRegisters.Length; word++)
        {
            state.Registers[NumberOf(_checkRegisters[^(word + 1)])] = saved[_waitRegisters.Length + word];
        }

        var flags = saved[^3];
        state.Flags = (uint)((flags >> 8) & 0xFF | (flags & 1) << 11);
        state.Registers[0] = saved[^2];
        state.Registers[4] = frame + (ulong)savedWords * sizeof(ulong);
        state.InstructionPointer = saved[^1] - CallBytes;
        MemoryMarshal.Cast<byte, ulong>(bytes.Slice(VectorOffset, VectorCount * VectorBytes)).CopyTo(state.Vectors);
        state.KnownVectorHalves = uint.MaxValue;

        lock (_gate)
        {
            var loop = FindLoop(state.InstructionPointer);
            if (loop < 0)
            {
                return false;
            }

            sleeper = new Sleeper(index, sleep, BitConverter.ToInt32(bytes[HostThreadOffset..]), _loops[loop].WaitCall, _loops[loop].Instructions);
            return true;
        }
    }

    private static byte* Cell(int index) => _cells + index * CacheLineBytes;

    private static bool IsAsleep(int index) => Volatile.Read(ref *(ulong*)(Cell(index) + FrameOffset)) != 0;

    private static int FindLoop(ulong waitCall) => _loops.FindLastIndex(loop => loop.WaitCall == waitCall);

    private static int NumberOf(Register register) => register.GetNumber();

    private static int AwakeLoopBit(int identifier) => identifier % 64;

    private static ulong Ticks(double microseconds) => (ulong)(microseconds * KernelRuntimeCompatExports.HostTscFrequency / 1_000_000);

    private static ulong AllocatePolicy(in Policy policy)
    {
        var address = (ulong)NativeMemory.AlignedAlloc(CacheLineBytes, CacheLineBytes);
        WritePolicy(address, policy);
        return address;
    }

    private static void WritePolicy(ulong address, in Policy policy)
    {
        Volatile.Write(ref *(ulong*)(address + ScaleOffset),
            (ulong)(10_000_000.0 / KernelRuntimeCompatExports.HostTscFrequency / policy.WaitedPerSlept * ulong.MaxValue));
        Volatile.Write(ref *(ulong*)(address + MinimumOffset), (ulong)(policy.MinimumSleepMicroseconds * 10));
        Volatile.Write(ref *(ulong*)(address + MaximumOffset), (ulong)(policy.MaximumSleepMicroseconds * 10));
        Volatile.Write(ref *(ulong*)(address + SleepOffset), Ticks(policy.SleepAfterMicroseconds));
        Volatile.Write(ref *(ulong*)(address + YieldOffset), Ticks(policy.YieldAfterMicroseconds));
    }

    private static bool TryInitialize()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            !Avx.IsSupported || !KernelRuntimeCompatExports.HostTscIsRdtsc)
        {
            return false;
        }

        _tlsSlot = ReservedTlsSlots.Take();
        if (_tlsSlot >= DirectExecutionBackend.WindowsTebTlsSlotCount)
        {
            Console.Error.WriteLine("[LOADER][WARN] Idle guest loops keep spinning: no TLS slot for their state.");
            return false;
        }

        _cells = (byte*)NativeMemory.AlignedAlloc(CellCount * CacheLineBytes, CacheLineBytes);
        NativeMemory.Clear(_cells, CellCount * CacheLineBytes);
        _attachedCells = (int*)NativeMemory.AllocZeroed(sizeof(int));
        _singleWaiter = AllocatePolicy(SingleWaiter);
        return true;
    }

    private static bool TryRedirect(ulong call, Func<ulong, byte[]> emit)
    {
        var target = call + CallBytes + (ulong)(long)*(int*)(call + 1);
        var stub = emit(target);
        var address = Reserve(call, stub.Length);
        if (address == 0)
        {
            return false;
        }

        stub.CopyTo(new Span<byte>((void*)address, stub.Length));
        _targets[address] = target;
        return DirectExecutionBackend.TryRedirectCall(call, target, address);
    }

    private static ulong Reserve(ulong call, int bytes)
    {
        for (var index = 0; index < _regions.Count; index++)
        {
            var (start, used) = _regions[index];
            if (used + bytes <= RegionBytes && Math.Abs((long)(start - call)) < int.MaxValue - RegionBytes)
            {
                _regions[index] = (start, (used + bytes + CacheLineBytes - 1) & -CacheLineBytes);
                return start + (ulong)used;
            }
        }

        var region = (ulong)DirectExecutionBackend.TryAllocateNearAddress(call, RegionBytes);
        if (region != 0)
        {
            _regions.Add((region, (bytes + CacheLineBytes - 1) & -CacheLineBytes));
        }

        return region;
    }

    private static byte[] EmitWorkStub(ulong target, int identifier, ulong policyAddress)
    {
        var a = new Assembler(64);
        var unknown = a.CreateLabel();
        var stays = a.CreateLabel();
        a.push(rcx);
        EmitReadCell(a, 0x48, 0x0C);
        a.jrcxz(unknown);
        a.mov(__dword_ptr[rcx + WorkedOffset], identifier);
        a.pushfq();
        a.push(rax);
        a.mov(rax, policyAddress);
        a.cmp(__qword_ptr[rax + SeatOffset], rcx);
        a.jne(stays);
        // Another worker can take it in this moment.
        a.push(rdx);
        a.xor(edx, edx);
        a.xchg(rax, rcx);
        a.@lock.cmpxchg(__qword_ptr[rcx + SeatOffset], rdx);
        a.pop(rdx);
        a.Label(ref stays);
        a.pop(rax);
        a.popfq();
        a.Label(ref unknown);
        a.pop(rcx);
        EmitJump(a, target);
        return Assemble(a);
    }

    private static byte[] EmitWaitStub(ulong target, int identifier, int roundLimit, ulong policyAddress)
    {
        var a = new Assembler(64);
        var attached = a.CreateLabel();
        var attach = a.CreateLabel();
        var restart = a.CreateLabel();
        var worked = a.CreateLabel();
        var longWait = a.CreateLabel();
        var free = a.CreateLabel();
        var seated = a.CreateLabel();
        var sleeper = a.CreateLabel();
        var done = a.CreateLabel();

        a.push(rax);
        a.lahf();
        a.seto(al);
        a.push(rax);
        foreach (var register in _checkRegisters)
        {
            a.push(register);
        }

        a.mov(rcx, policyAddress);
        EmitReadCell(a, 0x4C, 0x04);
        a.test(r8, r8);
        a.jz(attach);

        a.Label(ref attached);
        EmitReadCounter(a);
        a.mov(r9, rax);
        a.sub(r9, __qword_ptr[r8 + LastOffset]);
        a.mov(__qword_ptr[r8 + LastOffset], rax);
        a.lea(rdx, __[rsp + (identifier << LoopIdentifierShift)]);
        a.cmp(rdx, __qword_ptr[r8 + PlaceOffset]);
        a.jne(restart);
        a.cmp(__dword_ptr[r8 + WorkedOffset], identifier);
        a.je(worked);
        a.cmp(r9, roundLimit);
        a.ja(worked);
        a.mov(rdx, rax);
        a.sub(rdx, __qword_ptr[r8 + StartOffset]);
        a.cmp(rdx, __qword_ptr[rcx + YieldOffset]);
        a.jae(longWait);

        a.Label(ref done);
        foreach (var register in _checkRegisters.Reverse())
        {
            a.pop(register);
        }

        a.pop(rax);
        a.add(al, 0x7F);
        a.sahf();
        a.pop(rax);
        EmitJump(a, target);

        a.Label(ref restart);
        a.mov(__qword_ptr[r8 + PlaceOffset], rdx);
        a.mov(__qword_ptr[r8 + StartOffset], rax);
        a.mov(__dword_ptr[r8 + WorkedOffset], 0);
        a.mov(__dword_ptr[r8 + LoopOffset], identifier);
        a.jmp(done);

        a.Label(ref worked);
        a.mov(__dword_ptr[r8 + WorkedOffset], 0);
        a.mov(rdx, rax);
        a.sub(rdx, __qword_ptr[r8 + StartOffset]);
        a.cmp(rdx, __qword_ptr[rcx + SleepOffset]);
        a.cmova(rdx, __qword_ptr[rcx + SleepOffset]);
        a.shl(r9, AwakePerWorkedShift);
        a.xor(ecx, ecx);
        a.sub(rdx, r9);
        a.cmovb(rdx, rcx);
        a.sub(rax, rdx);
        a.mov(__qword_ptr[r8 + StartOffset], rax);
        a.jmp(done);

        a.Label(ref attach);
        a.mov(eax, 1);
        a.mov(r8, (ulong)_attachedCells);
        a.@lock.xadd(__dword_ptr[r8], eax);
        a.and(eax, CellCount - 1);
        a.imul(eax, eax, CacheLineBytes);
        a.mov(r8, (ulong)_cells);
        a.add(r8, rax);
        a.db(0x65, 0x4C, 0x89, 0x04, 0x25);
        a.dd(DirectExecutionBackend.WindowsTebTlsSlotsOffset + _tlsSlot * sizeof(ulong));
        a.jmp(attached);

        a.Label(ref longWait);
        a.bt(__qword_ptr[r8 + AwakeLoopsOffset], (byte)AwakeLoopBit(identifier));
        a.jc(done);
        // One worker of a pool waits like a single waiter: work that follows other work finds it awake instead of waiting for a timer.
        a.mov(rax, __qword_ptr[rcx + SeatOffset]);
        a.cmp(rax, r8);
        a.je(seated);
        a.cmp(rax, NoSeat);
        a.je(sleeper);
        a.jb(free);
        a.cmp(__dword_ptr[rax + LoopOffset], identifier);
        a.jne(free);
        // A holder that sleeps by now, or never comes back, loses it to one that has begun to wait since.
        a.mov(r9, __qword_ptr[r8 + StartOffset]);
        a.sub(r9, __qword_ptr[rax + StartOffset]);
        a.cmp(r9, (int)Ticks(SingleWaiter.SleepAfterMicroseconds));
        a.jle(sleeper);
        a.Label(ref free);
        a.@lock.cmpxchg(__qword_ptr[rcx + SeatOffset], r8);
        a.jne(sleeper);
        a.Label(ref seated);
        a.mov(rcx, _singleWaiter);
        a.cmp(rdx, __qword_ptr[rcx + YieldOffset]);
        a.jb(done);
        a.Label(ref sleeper);
        EmitLongWait(a, NativeLibrary.Load("kernel32.dll"));
        a.jmp(done);
        return Assemble(a);
    }

    private static void EmitLongWait(Assembler a, nint kernel32)
    {
        var sleeping = a.CreateLabel();
        var armed = a.CreateLabel();
        var coarse = a.CreateLabel();
        var resume = a.CreateLabel();
        foreach (var register in _waitRegisters)
        {
            a.push(register);
        }

        a.mov(rbx, r8);
        a.mov(rsi, rcx);
        a.mov(rdi, rdx);
        a.mov(rbp, rsp);
        a.sub(rsp, FrameBytes);
        a.and(rsp, -VectorBytes);
        for (var index = 0; index < VectorCount; index++)
        {
            a.vmovaps(__ymmword_ptr[rsp + VectorOffset + index * VectorBytes], new AssemblerRegisterYMM(Register.YMM0 + index));
        }

        a.cmp(rdi, __qword_ptr[rsi + SleepOffset]);
        a.jae(sleeping);
        EmitCall(a, kernel32, "SwitchToThread");
        a.jmp(resume);

        a.Label(ref sleeping);
        a.db(0x65, 0x8B, 0x04, 0x25);
        a.dd(TebThreadIdOffset);
        a.mov(__dword_ptr[rsp + HostThreadOffset], eax);
        a.inc(__qword_ptr[rbx + SleepsOffset]);
        a.mov(__qword_ptr[rbx + FrameOffset], rbp);
        a.mov(rax, rdi);
        a.mul(__qword_ptr[rsi + ScaleOffset]);
        a.mov(rax, __qword_ptr[rsi + MaximumOffset]);
        a.cmp(rdx, rax);
        a.cmova(rdx, rax);
        a.mov(rax, __qword_ptr[rsi + MinimumOffset]);
        a.cmp(rdx, rax);
        a.cmovb(rdx, rax);
        a.neg(rdx);
        a.mov(__qword_ptr[rsp + ScratchOffset], rdx);
        a.mov(rcx, __qword_ptr[rbx + TimerOffset]);
        a.test(rcx, rcx);
        a.jnz(armed);
        a.xor(edx, edx);
        a.mov(r8d, HighResolutionTimer);
        a.mov(r9d, TimerAllAccess);
        EmitCall(a, kernel32, "CreateWaitableTimerExW");
        a.test(rax, rax);
        a.jz(coarse);
        a.mov(__qword_ptr[rbx + TimerOffset], rax);
        a.mov(rcx, rax);

        a.Label(ref armed);
        a.lea(rdx, __[rsp + ScratchOffset]);
        a.xor(r8d, r8d);
        a.xor(r9d, r9d);
        a.mov(__qword_ptr[rsp + 32], r8);
        a.mov(__qword_ptr[rsp + 40], r8);
        a.mov(__qword_ptr[rsp + 48], r8);
        EmitCall(a, kernel32, "SetWaitableTimerEx");
        a.test(eax, eax);
        a.jz(coarse);
        a.mov(rcx, __qword_ptr[rbx + TimerOffset]);
        a.mov(edx, WaitLimitMilliseconds);
        EmitCall(a, kernel32, "WaitForSingleObject");
        a.jmp(resume);

        a.Label(ref coarse);
        a.mov(ecx, 1);
        EmitCall(a, kernel32, "Sleep");

        a.Label(ref resume);
        a.mov(__qword_ptr[rbx + FrameOffset], 0);
        EmitReadCounter(a);
        a.mov(__qword_ptr[rbx + LastOffset], rax);
        for (var index = 0; index < VectorCount; index++)
        {
            a.vmovaps(new AssemblerRegisterYMM(Register.YMM0 + index), __ymmword_ptr[rsp + VectorOffset + index * VectorBytes]);
        }

        a.mov(rsp, rbp);
        foreach (var register in _waitRegisters.Reverse())
        {
            a.pop(register);
        }
    }

    private static void EmitReadCell(Assembler a, byte prefix, byte register)
    {
        a.db(0x65, prefix, 0x8B, register, 0x25);
        a.dd(DirectExecutionBackend.WindowsTebTlsSlotsOffset + _tlsSlot * sizeof(ulong));
    }

    private static void EmitCall(Assembler a, nint library, string export)
    {
        a.mov(rax, (ulong)NativeLibrary.GetExport(library, export));
        a.call(rax);
    }

    private static void EmitReadCounter(Assembler a)
    {
        a.rdtsc();
        a.shl(rdx, 32);
        a.or(rax, rdx);
    }

    private static void EmitJump(Assembler a, ulong target)
    {
        a.db(0xFF, 0x25, 0, 0, 0, 0);
        a.dq(target);
    }

    private static byte[] Assemble(Assembler a)
    {
        using var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), 0);
        return stream.ToArray();
    }
}
