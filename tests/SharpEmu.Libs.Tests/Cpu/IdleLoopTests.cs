// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using Iced.Intel;
using SharpEmu.Core.Cpu.Native;
using SharpEmu.HLE;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Libs.Tests.Cpu;

public sealed unsafe class IdleLoopTests : IDisposable
{
    private const int CodeBytes = 4096;
    private const int DataBytes = 4096;
    private const int StackBytes = 8192;
    private const int LockOffset = 0;
    private const int WorkOffset = 8;
    private const int DoneOffset = 16;
    private const int JobOffset = 24;
    private const int OutputOffset = 1024;
    private const int ResultOffset = 1024;
    private const int FlagsOffset = 15 * sizeof(ulong);
    private const int ResultBytes = 768;

    private static readonly AssemblerRegister64[] _checkedRegisters = [rax, rcx, rdx, rbx, rbp, rsi, rdi, r8, r9, r10, r11, r12, r13, r14, r15];

    private readonly byte* _code;
    private readonly byte* _data;
    private readonly byte* _stack;
    private ulong _codeEnd;

    public IdleLoopTests()
    {
        _code = (byte*)HostMemory.Alloc(null, CodeBytes + DataBytes + StackBytes, HostMemory.MEM_COMMIT | HostMemory.MEM_RESERVE, HostMemory.PAGE_EXECUTE_READWRITE);
        _data = _code + CodeBytes;
        _stack = _data + DataBytes;
    }

    public void Dispose() => HostMemory.Free(_code, 0, HostMemory.MEM_RELEASE);

    [Fact]
    public void FindsTheCallOfAPollingLoopAndTheCallThatRunsWork()
    {
        if (!IsSupportedHost) return;
        var loop = Prove(static (a, poll, work) =>
        {
            var again = a.CreateLabel();
            a.Label(ref again);
            a.call(poll);
            a.test(al, al);
            a.je(again);
            a.call(work);
            a.jmp(again);
        }, PollUnderLock, out var labels, out var reason);

        Assert.Equal("", reason);
        Assert.Equal([labels.Start], loop!.WaitCalls);
        Assert.Equal([labels.Start + 9], loop.WorkCalls);
    }

    [Fact]
    public void WaitsOnlyWhereTheLoopHoldsNoLock()
    {
        if (!IsSupportedHost) return;
        var loop = Prove(static (a, poll, work) =>
        {
            var again = a.CreateLabel();
            a.Label(ref again);
            a.xor(eax, eax);
            a.mov(ecx, 1);
            a.@lock.cmpxchg(__qword_ptr[rbx + LockOffset], rcx);
            a.jne(again);
            a.call(poll);
            a.xor(eax, eax);
            a.xchg(__qword_ptr[rbx + LockOffset], rax);
            a.call(work);
            a.jmp(again);
        }, ReadWork, out var labels, out var reason);

        Assert.Equal("", reason);
        Assert.Equal(1, loop!.WaitCalls.Length);
        Assert.Equal(labels.Second, loop.WaitCalls[0]);
    }

    [Fact]
    public void RefusesALoopThatCallsOnlyWhileItHoldsALock()
    {
        if (!IsSupportedHost) return;
        Assert.Null(Prove(static (a, poll, _) =>
        {
            var again = a.CreateLabel();
            a.Label(ref again);
            a.xor(eax, eax);
            a.mov(ecx, 1);
            a.@lock.cmpxchg(__qword_ptr[rbx + LockOffset], rcx);
            a.jne(again);
            a.call(poll);
            a.xor(eax, eax);
            a.xchg(__qword_ptr[rbx + LockOffset], rax);
            a.jmp(again);
        }, ReadWork, out _, out var reason));
        Assert.Contains("holds a lock", reason);
    }

    [Fact]
    public void RefusesALoopThatMakesProgress()
    {
        if (!IsSupportedHost) return;
        Assert.Null(Prove(static (a, poll, _) =>
        {
            var again = a.CreateLabel();
            a.Label(ref again);
            a.call(poll);
            a.inc(r12);
            a.jmp(again);
        }, ReadWork, out _, out var reason));
        Assert.Equal("no repetition", reason);
    }

    [Fact]
    public void RefusesALoopThatWaitsOnlyForTime()
    {
        if (!IsSupportedHost) return;
        Assert.Null(Prove(static (a, poll, _) =>
        {
            var again = a.CreateLabel();
            a.Label(ref again);
            a.call(poll);
            a.cmp(eax, r13d);
            a.jne(again);
            a.ret();
        }, static a => { a.rdtsc(); a.ret(); }, out _, out var reason));
        Assert.Contains("only for time", reason);
    }

    [Fact]
    public void RefusesALoopThatLeavesGuestCode()
    {
        if (!IsSupportedHost) return;
        Assert.Null(Prove(static (a, poll, _) =>
        {
            var again = a.CreateLabel();
            a.Label(ref again);
            a.call(poll);
            a.jmp(again);
        }, static a => { a.mov(rax, 0x7FF0_0000_0000); a.jmp(rax); }, out _, out var reason));
        Assert.Contains("left guest code", reason);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(100_000, false)]
    public void SeesWorkThatTheCallRunsByItself(int pending, bool waits)
    {
        if (!IsSupportedHost) return;
        var loop = Prove(static (a, poll, _) =>
        {
            var again = a.CreateLabel();
            a.Label(ref again);
            a.call(poll);
            a.jmp(again);
        }, static a =>
        {
            var idle = a.CreateLabel();
            a.cmp(__qword_ptr[rbx + WorkOffset], 0);
            a.je(idle);
            a.dec(__qword_ptr[rbx + WorkOffset]);
            a.inc(__qword_ptr[rbx + DoneOffset]);
            a.call(__qword_ptr[rbx + JobOffset]);
            a.Label(ref idle);
            a.ret();
        }, out var labels, out var reason);
        Assert.Equal("", reason);
        Assert.Equal([labels.Start], loop!.WaitCalls);
        Assert.Empty(loop.WorkCalls);

        *(long*)(_data + WorkOffset) = pending;
        *(ulong*)(_data + JobOffset) = _codeEnd - 2;
        Assert.Equal(waits, IdleLoopProver.StillWaits(
            CreateMachine(loop.WaitCalls[0]), loop.Instructions, (ulong)_stack, (ulong)_stack + StackBytes));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WaitingKeepsEveryRegister(bool worked)
    {
        if (!IsSupportedHost || !IdleWaitHooks.IsSupported) return;
        var calls = AssembleRegisterCheck(worked);
        *(long*)(_data + WorkOffset) = 1;
        var result = (ulong)_data + OutputOffset + ResultOffset;
        var run = (delegate* unmanaged<void>)_code;
        run();
        var expected = new Span<byte>((void*)result, ResultBytes).ToArray();
        Assert.True(IdleWaitHooks.TryInstall(new IdleLoop(1_000_000, [calls[^1]], calls[..^1]), new IdleWaitHooks.Policy(0, 0, 1, 100, 100)));
        var before = IdleWaitHooks.CountSleeps();
        for (var round = 0; round < 20; round++)
        {
            new Span<byte>((void*)result, ResultBytes).Clear();
            run();
            Assert.Equal(expected, new Span<byte>((void*)result, ResultBytes).ToArray());
        }

        var sleeps = IdleWaitHooks.CountSleeps() - before;
        if (worked) Assert.Equal(0, sleeps);
        else Assert.InRange(sleeps, 1, 19);
    }

    [Fact]
    public void ASleepingThreadShowsItsRegistersAndCanBeKeptAwake()
    {
        if (!IsSupportedHost || !IdleWaitHooks.IsSupported) return;
        var call = AssembleRegisterCheck(false)[0];
        var code = (nint)_code;
        ((delegate* unmanaged<void>)code)();
        var savedFlags = *(uint*)(_data + OutputOffset + ResultOffset + FlagsOffset);
        Assert.True(IdleWaitHooks.TryInstall(new IdleLoop(1_000_000, [call], []), new IdleWaitHooks.Policy(0, 0, 1, 5000, 5000)));
        var stopping = false;
        var rounds = 0;
        var thread = new Thread(() =>
        {
            while (!Volatile.Read(ref stopping))
            {
                ((delegate* unmanaged<void>)code)();
                Interlocked.Increment(ref rounds);
            }
        });
        try
        {
            thread.Start();
            var state = new GuestMachineState();
            IdleWaitHooks.Sleeper sleeper = default;
            var index = -1;
            Assert.True(SpinWait.SpinUntil(
                () => IdleWaitHooks.TryFindSleeper(ref index) &&
                    IdleWaitHooks.TryReadSleeper(index, state, out sleeper) && sleeper.WaitCall == call, 5000));

            Assert.Equal(call, state.InstructionPointer);
            Assert.Equal(1_000_000, sleeper.Instructions);
            Assert.Equal(call + 5, *(ulong*)(state.Registers[4] - sizeof(ulong)));
            Assert.Equal((savedFlags >> 8 & 0xFF | (savedFlags & 1) << 11) & GuestCodeInterpreter.StatusFlags, state.Flags & GuestCodeInterpreter.StatusFlags);
            for (var checkedIndex = 0; checkedIndex < _checkedRegisters.Length; checkedIndex++)
            {
                Assert.Equal(Pattern(checkedIndex), state.Registers[((Register)_checkedRegisters[checkedIndex]).GetNumber()]);
            }

            Assert.Equal(Enumerable.Range(100, state.Vectors.Length).Select(Pattern), state.Vectors);

            IdleWaitHooks.AllowSleep(index, call, false);
            Assert.True(SpinWait.SpinUntil(() => IdleWaitHooks.CountSleepers(call) == 0, 5000));
            var sleeps = IdleWaitHooks.CountSleeps();
            var before = Volatile.Read(ref rounds);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref rounds) > before + 1000, 5000));
            Assert.Equal(sleeps, IdleWaitHooks.CountSleeps());
            IdleWaitHooks.AllowSleep(index, call, true);
            Assert.True(SpinWait.SpinUntil(() => IdleWaitHooks.CountSleepers(call) == 1, 5000));
        }
        finally
        {
            Volatile.Write(ref stopping, true);
            if (thread.IsAlive) thread.Join();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneWorkerOfAPoolStaysAwake(bool afterOneThatEnds)
    {
        if (!IsSupportedHost || !IdleWaitHooks.IsSupported) return;
        var call = AssembleRegisterCheck(false)[0];
        var code = (nint)_code;
        Assert.True(IdleWaitHooks.TryInstall(new IdleLoop(1_000_000, [call], []), IdleWaitHooks.SingleWaiter));
        IdleWaitHooks.SetPolicy(call, new IdleWaitHooks.Policy(0, 0, 1, 5000, 5000));
        if (afterOneThatEnds)
        {
            var first = new Thread(() =>
            {
                for (var round = 0; round < 1000; round++) ((delegate* unmanaged<void>)code)();
            });
            first.Start();
            first.Join();
            Thread.Sleep(5);
        }

        // On a busy host the workers can begin too far apart: then a later one takes over. One try in which they begin together is enough.
        var rounds = new int[4];
        Assert.True(Enumerable.Range(0, 50).Any(_ => OneStaysAwake(code, rounds)), string.Join(' ', rounds));
    }

    // The one that stays awake takes work. Its place is free at once for the next that begins to wait.
    [Fact]
    public void AWorkerThatTakesWorkGivesItsPlaceAway()
    {
        if (!IsSupportedHost || !IdleWaitHooks.IsSupported) return;
        var calls = AssembleRegisterCheck(true);
        Assert.True(IdleWaitHooks.TryInstall(new IdleLoop(1_000_000, [calls[1]], [calls[0]]), IdleWaitHooks.SingleWaiter));
        IdleWaitHooks.SetPolicy(calls[1], new IdleWaitHooks.Policy(0, 0, 1, 100, 100));
        bool StaysAwakeAfter(int times, bool work)
        {
            *(long*)(_data + WorkOffset) = work ? 1 : 0;
            for (var time = 0; time < times; time++) ((delegate* unmanaged<void>)_code)();
            return IdleWaitHooks.HasAwakeWorker(calls[1]);
        }

        Assert.Equal([true, false, true], new[] { StaysAwakeAfter(10, work: false), StaysAwakeAfter(1, work: true), StaysAwakeAfter(10, work: false) });
    }

    private static bool OneStaysAwake(nint code, int[] rounds)
    {
        Array.Clear(rounds);
        var stopping = false;
        using var start = new Barrier(rounds.Length);
        var threads = Enumerable.Range(0, rounds.Length).Select(index => new Thread(() =>
        {
            start.SignalAndWait();
            while (!Volatile.Read(ref stopping))
            {
                ((delegate* unmanaged<void>)code)();
                Interlocked.Increment(ref rounds[index]);
            }
        })).ToArray();
        foreach (var thread in threads) thread.Start();
        SpinWait.SpinUntil(() => rounds.Max() > 500, 100);
        var alone = rounds.Max() > 500 && rounds.Order().ElementAt(2) * 4 < rounds.Max();
        Volatile.Write(ref stopping, true);
        foreach (var thread in threads) thread.Join();
        return alone;
    }

    private static bool IsSupportedHost =>
        OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    private static ulong Pattern(int index) => 0x9E37_79B9_7F4A_7C15UL * (ulong)(index + 1);

    private ulong[] AssembleRegisterCheck(bool worked)
    {
        var output = (ulong)_data + OutputOffset;
        for (var index = 0; index < 64; index++) ((ulong*)output)[index] = Pattern(100 + index);
        return Assemble(a =>
        {
            var target = a.CreateLabel();
            var work = a.CreateLabel();
            var wait = a.CreateLabel();
            AssemblerRegister64[] preserved = [rbx, rbp, rsi, rdi, r12, r13, r14, r15];
            foreach (var register in preserved) a.push(register);
            a.sub(rsp, 168);
            for (var index = 6; index < 16; index++) a.movups(__xmmword_ptr[rsp + (index - 6) * 16], new AssemblerRegisterXMM(Register.XMM0 + index));
            a.mov(rax, output);
            for (var index = 0; index < 16; index++) a.vmovups(new AssemblerRegisterYMM(Register.YMM0 + index), __ymmword_ptr[rax + index * 32]);
            if (worked)
            {
                var idle = a.CreateLabel();
                a.cmp(__qword_ptr[rax + (WorkOffset - OutputOffset)], 0);
                a.je(idle);
                a.Label(ref work);
                a.call(target);
                a.Label(ref idle);
            }

            for (var index = 0; index < _checkedRegisters.Length; index++) a.mov(_checkedRegisters[index], Pattern(index));
            a.cmp(al, 0x80);
            a.Label(ref wait);
            a.call(target);
            a.push(rax);
            a.mov(rax, output + ResultOffset);
            for (var index = 1; index < _checkedRegisters.Length; index++) a.mov(__qword_ptr[rax + index * 8], _checkedRegisters[index]);
            a.pop(__qword_ptr[rax]);
            a.lahf();
            a.seto(al);
            a.movzx(ecx, ax);
            a.mov(rax, output + ResultOffset);
            a.mov(__qword_ptr[rax + FlagsOffset], rcx);
            for (var index = 0; index < 16; index++) a.vmovups(__ymmword_ptr[rax + 256 + index * 32], new AssemblerRegisterYMM(Register.YMM0 + index));
            for (var index = 6; index < 16; index++) a.movups(new AssemblerRegisterXMM(Register.XMM0 + index), __xmmword_ptr[rsp + (index - 6) * 16]);
            a.vzeroupper();
            a.add(rsp, 168);
            foreach (var register in preserved.Reverse()) a.pop(register);
            a.ret();
            a.Label(ref target);
            a.nop();
            a.ret();
            return worked ? [work, wait] : [wait];
        });
    }

    private static void PollUnderLock(Assembler a)
    {
        a.mov(ecx, 1);
        a.xchg(__qword_ptr[rbx + LockOffset], rcx);
        a.cmp(__qword_ptr[rbx + WorkOffset], 0);
        a.setne(al);
        a.mov(__qword_ptr[rbx + LockOffset], 0);
        a.ret();
    }

    private static void ReadWork(Assembler a)
    {
        a.mov(rdx, __qword_ptr[rbx + WorkOffset]);
        a.ret();
    }

    private IdleLoop? Prove(
        Action<Assembler, Label, Label> emitLoop, Action<Assembler> emitPoll, out (ulong Start, ulong Second) labels, out string reason)
    {
        var addresses = Assemble(a =>
        {
            var start = a.CreateLabel();
            var poll = a.CreateLabel();
            var work = a.CreateLabel();
            a.Label(ref start);
            a.nop();
            emitLoop(a, poll, work);
            a.int3();
            a.Label(ref poll);
            emitPoll(a);
            a.Label(ref work);
            a.nop();
            a.ret();
            return [start, work];
        });
        var loop = IdleLoopProver.Prove(CreateMachine(addresses[0]), (ulong)_stack, (ulong)_stack + StackBytes, out reason);
        labels = (addresses[0] + 1, FindCallTo(addresses[1]));
        return loop;
    }

    private GuestCodeInterpreter CreateMachine(ulong instructionPointer)
    {
        var state = new GuestMachineState { InstructionPointer = instructionPointer };
        state.Registers[3] = (ulong)_data;
        state.Registers[4] = (ulong)_stack + StackBytes / 2;
        state.Registers[13] = 1;
        return new GuestCodeInterpreter(
            state, DirectExecutionBackend.TryReadGuestBytes, address => address >= (ulong)_code && address < _codeEnd,
            static target => target, 0, 0, 12345);
    }

    private ulong FindCallTo(ulong target)
    {
        var decoder = Decoder.Create(64, new ReadOnlySpan<byte>(_code, CodeBytes).ToArray(), (ulong)_code);
        while (decoder.IP < _codeEnd)
        {
            var instruction = decoder.Decode();
            if (instruction.Code == Code.Call_rel32_64 && instruction.NearBranchTarget == target) return instruction.IP;
        }

        return 0;
    }

    private ulong[] Assemble(Func<Assembler, Label[]> emit)
    {
        var a = new Assembler(64);
        var labels = emit(a);
        using var stream = new MemoryStream();
        var result = a.Assemble(new StreamCodeWriter(stream), (ulong)_code, BlockEncoderOptions.ReturnNewInstructionOffsets);
        stream.ToArray().CopyTo(new Span<byte>(_code, CodeBytes));
        _codeEnd = (ulong)_code + (ulong)stream.Length;
        return labels.Select(label => result.GetLabelRIP(label)).ToArray();
    }
}
