// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Iced.Intel;
using SharpEmu.Core.Cpu.Native;
using SharpEmu.HLE;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Libs.Tests.Cpu;

public sealed unsafe class GuestCodeInterpreterTests
{
    private const uint C = GuestCodeInterpreter.CarryFlag;
    private const uint P = GuestCodeInterpreter.ParityFlag;
    private const uint Z = GuestCodeInterpreter.ZeroFlag;
    private const uint S = GuestCodeInterpreter.SignFlag;
    private const uint O = GuestCodeInterpreter.OverflowFlag;
    private const uint All = GuestCodeInterpreter.StatusFlags;
    private const int Rounds = 200;

    private static readonly (string Name, uint Flags, Action<Assembler> Emit)[] _cases =
    [
        ("mov64", All, static a => a.mov(rax, rbx)),
        ("mov32", All, static a => a.mov(eax, ebx)),
        ("mov16", All, static a => a.mov(ax, bx)),
        ("mov8", All, static a => a.mov(ah, bl)),
        ("mov load", All, static a => a.mov(rcx, __qword_ptr[rsi + 24])),
        ("mov load indexed", All, static a => { a.and(edx, 7); a.mov(cx, __word_ptr[rsi + rdx * 8 + 3]); }),
        ("mov store", All, static a => a.mov(__dword_ptr[rsi + 61], ecx)),
        ("mov store immediate", All, static a => a.mov(__qword_ptr[rsi + 8], -5)),
        ("mov immediate", All, static a => a.mov(r9, 0x1122334455667788)),
        ("movzx", All, static a => a.movzx(ecx, __word_ptr[rsi + 5])),
        ("movzx high", All, static a => a.movzx(edx, ch)),
        ("movsx", All, static a => a.movsx(rcx, __byte_ptr[rsi + 5])),
        ("movsxd", All, static a => a.movsxd(rcx, r10d)),
        ("movbe", All, static a => a.movbe(ecx, __dword_ptr[rsi + 5])),
        ("bswap", All, static a => a.bswap(r11)),
        ("lea", All, static a => a.lea(rcx, __[rbx + r9 * 4 + 17])),
        ("lea32", All, static a => a.lea(ecx, __[rbx + r9 * 2 - 9])),
        ("xchg", All, static a => a.xchg(__qword_ptr[rsi + 16], rdx)),
        ("cbw cwde cdqe", All, static a => { a.cbw(); a.cwde(); a.cdqe(); }),
        ("cwd", All, static a => a.cwd()),
        ("cdq", All, static a => a.cdq()),
        ("cqo", All, static a => a.cqo()),
        ("push pop", All, static a => { a.push(rbx); a.push(-7); a.pop(rcx); a.pop(__qword_ptr[rsi + 8]); }),
        ("add64", All, static a => a.add(rax, rbx)),
        ("add32", All, static a => a.add(eax, __dword_ptr[rsi + 4])),
        ("add16", All, static a => a.add(ax, bx)),
        ("add8", All, static a => a.add(__byte_ptr[rsi + 9], cl)),
        ("adc", All, static a => a.adc(rax, rbx)),
        ("adc32", All, static a => a.adc(ecx, -1)),
        ("sub", All, static a => a.sub(rax, rbx)),
        ("sub32", All, static a => a.sub(ecx, 77)),
        ("sbb", All, static a => a.sbb(rax, rbx)),
        ("sbb same", All, static a => a.sbb(ecx, ecx)),
        ("cmp", All, static a => a.cmp(__byte_ptr[rsi + 9], 0x80)),
        ("neg", All, static a => a.neg(ecx)),
        ("inc", All, static a => a.inc(__dword_ptr[rsi + 4])),
        ("dec", All, static a => a.dec(bl)),
        ("and", All, static a => a.and(rax, rbx)),
        ("or", All, static a => a.or(ax, bx)),
        ("xor", All, static a => a.xor(ecx, edx)),
        ("xor same", All, static a => a.xor(ecx, ecx)),
        ("test", All, static a => a.test(cl, dl)),
        ("not", All, static a => a.not(r9)),
        ("andn", C | Z | S | O, static a => a.andn(rcx, rbx, rdx)),
        ("blsr", C | Z | S | O, static a => a.blsr(rcx, rbx)),
        ("blsi", C | Z | S | O, static a => a.blsi(ecx, ebx)),
        ("blsmsk", C | Z | S | O, static a => a.blsmsk(rcx, rbx)),
        ("bzhi", C | Z | S | O, static a => a.bzhi(rcx, rbx, rdx)),
        ("bzhi32", C | Z | S | O, static a => { a.and(edx, 63); a.bzhi(ecx, ebx, edx); }),
        ("bextr", C | Z | O, static a => { a.and(edx, 0x3F3F); a.bextr(rcx, rbx, rdx); }),
        ("bextr32", C | Z | O, static a => { a.and(edx, 0x3F3F); a.bextr(ecx, ebx, edx); }),
        ("shl", C | P | Z | S, static a => a.shl(rax, cl)),
        ("shl 1", All, static a => a.shl(eax, 1)),
        ("shl32", C | P | Z | S, static a => a.shl(eax, cl)),
        ("shl8", P | Z | S, static a => a.shl(al, cl)),
        ("shr", C | P | Z | S, static a => a.shr(rax, cl)),
        ("shr 1", All, static a => a.shr(rax, 1)),
        ("shr16", P | Z | S, static a => a.shr(ax, cl)),
        ("sar", C | P | Z | S, static a => a.sar(rax, cl)),
        ("sar 1", All, static a => a.sar(eax, 1)),
        ("sar8", P | Z | S, static a => a.sar(al, cl)),
        ("rol", C | P | Z | S, static a => a.rol(rax, cl)),
        ("rol 1", All, static a => a.rol(eax, 1)),
        ("rol16", C | P | Z | S, static a => a.rol(ax, cl)),
        ("ror", C | P | Z | S, static a => a.ror(eax, cl)),
        ("ror 1", All, static a => a.ror(rax, 1)),
        ("shld", C | P | Z | S, static a => a.shld(rax, rbx, cl)),
        ("shrd", C | P | Z | S, static a => a.shrd(eax, ebx, cl)),
        ("shlx", All, static a => a.shlx(rax, rbx, rcx)),
        ("shrx", All, static a => a.shrx(eax, ebx, ecx)),
        ("sarx", All, static a => a.sarx(eax, ebx, ecx)),
        ("rorx", All, static a => a.rorx(eax, ebx, 13)),
        ("bt", C | Z, static a => a.bt(rbx, rcx)),
        ("bt memory", C | Z, static a => { a.and(ecx, 255); a.bt(__dword_ptr[rsi + 32], ecx); }),
        ("bts memory", C | Z, static a => { a.or(rcx, -64); a.bts(__qword_ptr[rsi + 32], rcx); }),
        ("btr", C | Z, static a => a.btr(ebx, 9)),
        ("btc", C | Z, static a => a.btc(bx, cx)),
        ("bsf", Z, static a => a.bsf(rcx, rbx)),
        ("bsr", Z, static a => a.bsr(ecx, ebx)),
        ("tzcnt", C | Z, static a => a.tzcnt(ecx, ebx)),
        ("lzcnt", C | Z, static a => a.lzcnt(cx, bx)),
        ("popcnt", All, static a => a.popcnt(rcx, rbx)),
        ("imul2", C | O, static a => a.imul(rax, rbx)),
        ("imul3", C | O, static a => a.imul(eax, ebx, -200)),
        ("imul16", C | O, static a => a.imul(ax, bx)),
        ("imul1", C | O, static a => a.imul(rbx)),
        ("imul1 8", C | O, static a => a.imul(bl)),
        ("mul", C | O, static a => a.mul(rbx)),
        ("mul32", C | O, static a => a.mul(__dword_ptr[rsi + 4])),
        ("mul8", C | O, static a => a.mul(bl)),
        ("mulx", All, static a => a.mulx(rcx, r8, rbx)),
        ("mulx32", All, static a => a.mulx(ecx, r8d, ebx)),
        ("div", 0, static a => { a.or(rbx, 1); a.xor(edx, edx); a.div(rbx); }),
        ("div32", 0, static a => { a.or(ebx, 1); a.xor(edx, edx); a.div(ebx); }),
        ("idiv", 0, static a => { a.or(rbx, 2); a.and(rbx, 0x7FFFFFFF); a.cqo(); a.idiv(rbx); }),
        ("idiv32", 0, static a => { a.or(ebx, 2); a.and(ebx, 0x7FFFFFFF); a.cdq(); a.idiv(ebx); }),
        ("xadd", All, static a => a.@lock.xadd(__dword_ptr[rsi + 12], ecx)),
        ("cmpxchg", All, static a => a.@lock.cmpxchg(__qword_ptr[rsi + 16], rcx)),
        ("cmpxchg equal", All, static a => { a.mov(eax, __dword_ptr[rsi + 16]); a.@lock.cmpxchg(__dword_ptr[rsi + 16], ecx); }),
        ("cmpxchg8", All, static a => a.@lock.cmpxchg(__byte_ptr[rsi + 16], cl)),
        ("cmpxchg16b", All, static a => a.@lock.cmpxchg16b(__xmmword_ptr[rsi + 16])),
        ("cmpxchg16b equal", All, static a =>
        {
            a.mov(rax, __qword_ptr[rsi + 16]);
            a.mov(rdx, __qword_ptr[rsi + 24]);
            a.@lock.cmpxchg16b(__xmmword_ptr[rsi + 16]);
        }),
        ("conditions", All, static a => EmitConditions(a)),
        ("cmov32 keeps", All, static a => a.cmovo(ecx, ebx)),
        ("vmovups load", All, static a => a.vmovups(ymm3, __ymmword_ptr[rsi + 7])),
        ("vmovdqu store", All, static a => a.vmovdqu(__ymmword_ptr[rsi + 9], ymm2)),
        ("vmovaps 128", All, static a => a.vmovaps(xmm3, xmm2)),
        ("movups 128", All, static a => a.movups(xmm3, __xmmword_ptr[rsi + 7])),
        ("vzeroupper", All, static a => a.vzeroupper()),
        ("vmovq", All, static a => { a.vmovq(xmm4, rbx); a.vmovq(rcx, xmm1); }),
        ("movd", All, static a => { a.movd(xmm4, ebx); a.movd(ecx, xmm1); }),
        ("movq vectors", All, static a => a.movq(xmm4, xmm1)),
        ("movss load", All, static a => a.movss(xmm4, __dword_ptr[rsi + 8])),
        ("vmovsd store", All, static a => a.vmovsd(__qword_ptr[rsi + 8], xmm1)),
        ("vmovss merge", All, static a => a.vmovss(xmm4, xmm1, xmm2)),
        ("movsd merge", All, static a => a.movsd(xmm4, xmm2)),
        ("vpxor", All, static a => a.vpxor(ymm4, ymm1, ymm2)),
        ("vxorps zero", All, static a => a.vxorps(xmm4, xmm4, xmm4)),
        ("pandn", All, static a => a.pandn(xmm4, xmm2)),
        ("vpor", All, static a => a.vpor(xmm4, xmm1, __xmmword_ptr[rsi + 16])),
        ("vpcmpeqd", All, static a => a.vpcmpeqd(ymm4, ymm1, ymm2)),
        ("pcmpeqb", All, static a => a.pcmpeqb(xmm4, xmm4)),
        ("vpunpcklqdq", All, static a => a.vpunpcklqdq(ymm4, ymm1, ymm2)),
        ("vpmovmskb", All, static a => a.vpmovmskb(ecx, ymm2)),
        ("vptest", All, static a => a.vptest(ymm1, ymm2)),
        ("ptest zero", All, static a => { a.pxor(xmm5, xmm5); a.ptest(xmm5, xmm5); }),
        ("vpextrq", All, static a => { a.vpextrq(rcx, xmm2, 1); a.vpextrd(__dword_ptr[rsi + 4], xmm2, 2); }),
        ("vpinsrq", All, static a => { a.vpinsrq(xmm4, xmm2, rbx, 1); a.pinsrd(xmm5, ebx, 3); }),
        ("vextractf128", All, static a => a.vextractf128(xmm4, ymm2, 1)),
        ("vinserti128", All, static a => { a.vinserti128(ymm4, ymm2, xmm1, 1); a.vinsertf128(ymm5, ymm2, xmm1, 0); }),
    ];

    public static TheoryData<string> CaseNames() => new(_cases.Select(static entry => entry.Name));

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void MatchesTheProcessor(string name)
    {
        if (!IsSupportedHost) return;
        var (_, flags, emit) = _cases.Single(entry => entry.Name == name);
        using var harness = new Harness(emit);
        var random = new System.Random(name.Length * 7919 + name[0]);
        for (var round = 0; round < Rounds; round++)
        {
            harness.Randomize(random);
            harness.Compare(flags);
        }
    }

    [Fact]
    public void StopsAtAnUnsupportedInstruction()
    {
        if (!IsSupportedHost) return;
        using var harness = new Harness(static a => a.vpblendd(ymm5, ymm5, ymm1, 0x5A));
        harness.Randomize(new System.Random(1));
        Assert.Contains("Vpblendd", harness.Interpret(out _));
    }

    private static void EmitConditions(Assembler a)
    {
        a.seto(__byte_ptr[rsi]);
        a.setno(__byte_ptr[rsi + 1]);
        a.setb(__byte_ptr[rsi + 2]);
        a.setae(__byte_ptr[rsi + 3]);
        a.sete(__byte_ptr[rsi + 4]);
        a.setne(__byte_ptr[rsi + 5]);
        a.setbe(__byte_ptr[rsi + 6]);
        a.seta(__byte_ptr[rsi + 7]);
        a.sets(__byte_ptr[rsi + 8]);
        a.setns(__byte_ptr[rsi + 9]);
        a.setp(__byte_ptr[rsi + 10]);
        a.setnp(__byte_ptr[rsi + 11]);
        a.setl(__byte_ptr[rsi + 12]);
        a.setge(__byte_ptr[rsi + 13]);
        a.setle(__byte_ptr[rsi + 14]);
        a.setg(__byte_ptr[rsi + 15]);
        a.cmovl(rcx, rbx);
        a.cmovne(dx, bx);
    }

    private static bool IsSupportedHost =>
        OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        Bmi1.X64.IsSupported && Bmi2.X64.IsSupported && Avx2.IsSupported && Popcnt.IsSupported && Lzcnt.IsSupported;

    private sealed class Harness : IDisposable
    {
        private const int CodeBytes = 4096;
        private const int RegisterSlots = 16;
        private const int VectorSlots = 6;
        private const int FlagsSlot = RegisterSlots;
        private const int HostStackSlot = RegisterSlots + 1;
        private const int VectorBase = 32;
        private const int DataBytes = 128;
        private static readonly AssemblerRegister64[] _general = [rax, rcx, rdx, rbx, rsp, rbp, rsi, rdi, r8, r9, r10, r11, r12, r13, r14, r15];

        private readonly byte* _code;
        private readonly ulong* _input;
        private readonly ulong* _output;
        private readonly byte* _data;
        private readonly byte[] _initialData = new byte[DataBytes];
        private readonly ulong _body;
        private readonly ulong _bodyEnd;

        public Harness(Action<Assembler> emit)
        {
            _code = (byte*)HostMemory.Alloc(null, 4 * CodeBytes, HostMemory.MEM_COMMIT | HostMemory.MEM_RESERVE, HostMemory.PAGE_EXECUTE_READWRITE);
            _input = (ulong*)(_code + CodeBytes);
            _output = _input + 128;
            _data = _code + 2 * CodeBytes;
            var a = new Assembler(64);
            var body = a.CreateLabel();
            var end = a.CreateLabel();
            AssemblerRegister64[] preserved = [rbx, rbp, rsi, rdi, r12, r13, r14, r15];
            foreach (var register in preserved) a.push(register);
            a.sub(rsp, 168);
            for (var index = 6; index < 16; index++) a.movups(__xmmword_ptr[rsp + (index - 6) * 16], new AssemblerRegisterXMM(Register.XMM0 + index));
            a.mov(rax, (ulong)_input);
            a.mov(__qword_ptr[rax + HostStackSlot * 8], rsp);
            a.push(__qword_ptr[rax + FlagsSlot * 8]);
            for (var index = 0; index < VectorSlots; index++)
                a.vmovups(new AssemblerRegisterYMM(Register.YMM0 + index), __ymmword_ptr[rax + (VectorBase + index * 4) * 8]);
            a.popfq();
            for (var index = 1; index < RegisterSlots; index++) a.mov(_general[index], __qword_ptr[rax + index * 8]);
            a.mov(rax, __qword_ptr[rax]);
            a.Label(ref body);
            emit(a);
            a.Label(ref end);
            a.db(0x48, 0xA3);
            a.dq((ulong)_output);
            a.mov(rax, (ulong)_output);
            for (var index = 1; index < RegisterSlots; index++) a.mov(__qword_ptr[rax + index * 8], _general[index]);
            a.pushfq();
            a.pop(__qword_ptr[rax + FlagsSlot * 8]);
            for (var index = 0; index < VectorSlots; index++)
                a.vmovups(__ymmword_ptr[rax + (VectorBase + index * 4) * 8], new AssemblerRegisterYMM(Register.YMM0 + index));
            a.mov(rax, (ulong)_input);
            a.mov(rsp, __qword_ptr[rax + HostStackSlot * 8]);
            for (var index = 6; index < 16; index++) a.movups(new AssemblerRegisterXMM(Register.XMM0 + index), __xmmword_ptr[rsp + (index - 6) * 16]);
            a.vzeroupper();
            a.add(rsp, 168);
            foreach (var register in preserved.Reverse()) a.pop(register);
            a.ret();
            using var stream = new MemoryStream();
            var result = a.Assemble(new StreamCodeWriter(stream), (ulong)_code, BlockEncoderOptions.ReturnNewInstructionOffsets);
            stream.ToArray().CopyTo(new Span<byte>(_code, CodeBytes));
            _body = result.GetLabelRIP(body);
            _bodyEnd = result.GetLabelRIP(end);
        }

        public void Randomize(System.Random random)
        {
            for (var index = 0; index < 128; index++) _input[index] = NextValue(random);
            _input[4] = (ulong)(_code + 4 * CodeBytes - 256);
            _input[6] = (ulong)_data;
            _input[FlagsSlot] = 0x202 | ((uint)random.Next() & GuestCodeInterpreter.StatusFlags);
            random.NextBytes(_initialData);
        }

        public string? Interpret(out GuestCodeInterpreter machine)
        {
            var state = new GuestMachineState { InstructionPointer = _body, Flags = (uint)_input[FlagsSlot] };
            for (var index = 0; index < RegisterSlots; index++) state.Registers[index] = _input[index];
            for (var index = 0; index < VectorSlots * 4; index++) state.Vectors[index] = _input[VectorBase + index];
            state.KnownVectorHalves = (1u << (VectorSlots * 2)) - 1;
            _initialData.CopyTo(new Span<byte>(_data, DataBytes));
            machine = new GuestCodeInterpreter(
                state, DirectExecutionBackend.TryReadGuestBytes, address => address >= _body && address < _bodyEnd,
                static target => target, 0, 0, 0);
            while (state.InstructionPointer != _bodyEnd && machine.Step())
            {
            }

            return machine.Failure;
        }

        public void Compare(uint comparedFlags)
        {
            Assert.Null(Interpret(out var machine));
            var state = machine.State;
            ((delegate* unmanaged<void>)_code)();
            for (var index = 0; index < RegisterSlots; index++) Assert.Equal((index, _output[index]), (index, state.Registers[index]));
            for (var index = 0; index < VectorSlots * 4; index++) Assert.Equal((index, _output[VectorBase + index]), (index, state.Vectors[index]));
            Assert.Equal((uint)_output[FlagsSlot] & comparedFlags, state.Flags & comparedFlags);
            Assert.Equal(new ReadOnlySpan<byte>(_data, DataBytes).ToArray(), machine.CopyMemory((ulong)_data, DataBytes));
        }

        public void Dispose() => HostMemory.Free(_code, 0, HostMemory.MEM_RELEASE);

        private static ulong NextValue(System.Random random) => random.Next(6) switch
        {
            0 => 0,
            1 => ulong.MaxValue,
            2 => 1UL << random.Next(64),
            3 => (ulong)random.Next(256),
            _ => (ulong)random.NextInt64(long.MinValue, long.MaxValue),
        };
    }
}
