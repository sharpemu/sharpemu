// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Iced.Intel;
using SharpEmu.Core.Loader;
using SharpEmu.HLE;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

public sealed unsafe class RdtscRewriteTests
{
    private const ulong RcxMarker = 0x0123_4567_89AB_CDEF;
    private const ulong RaxMarker = 0xDEAD_BEEF_DEAD_BEEF;
    private const ulong RdxMarker = 0xFEED_FACE_FEED_FACE;

    [Theory]
    [InlineData(Code.Rdtsc, 1UL << 32)]
    [InlineData(Code.Rdtsc, 1UL << 31)]
    [InlineData(Code.Rdtsc, 2_013_542_468UL)]
    [InlineData(Code.Rdtscp, 1UL << 31)]
    public void ExpansionScalesTheHostCounterAndKeepsOtherState(Code code, ulong multiplier)
    {
        if (!IsSupportedHost) return;
        using var harness = new Harness(Instruction.Create(code), multiplier);
        var before = ReadHostCounter();
        harness.Run();
        var after = ReadHostCounter();

        var output = harness.Output;
        Assert.Equal(0UL, output[0] >> 32);
        Assert.Equal(0UL, output[1] >> 32);
        var scaled = (output[1] << 32) | output[0];
        Assert.InRange(scaled, Scale(before, multiplier), Scale(after, multiplier));
        if (code == Code.Rdtsc)
        {
            Assert.Equal(RcxMarker, output[2]);
        }

        Assert.Equal(output[3], output[4]);
    }

    [Fact]
    public void OnlyTimeStampCounterReadsAreRewritten()
    {
        Assert.True(RdtscRewrite.CanRewrite(Instruction.Create(Code.Rdtsc)));
        Assert.True(RdtscRewrite.CanRewrite(Instruction.Create(Code.Rdtscp)));
        Assert.False(RdtscRewrite.CanRewrite(Instruction.Create(Code.Rdpid_r64, Register.RAX)));
        Assert.False(RdtscRewrite.CanRewrite(Instruction.Create(Code.Nopd)));
    }

    [Fact]
    public void ExpansionKeepsTheOriginalAddressOnItsFirstInstruction()
    {
        var read = Instruction.Create(Code.Rdtsc);
        read.IP = 0x8_0001_2340;
        var expanded = RdtscRewrite.Expand([read], 1UL << 31);
        Assert.Equal(read.IP, expanded[0].IP);
        Assert.Equal(Code.Rdtsc, expanded[0].Code);
        Assert.Equal(expanded.Count, expanded.Select(static instruction => instruction.IP).Distinct().Count());
    }

    private static ulong Scale(ulong counter, ulong multiplier) =>
        (ulong)(((UInt128)counter * multiplier) >> 32);

    private static bool IsSupportedHost =>
        RuntimeInformation.ProcessArchitecture == Architecture.X64 && Bmi2.X64.IsSupported;

    private static ulong ReadHostCounter()
    {
        using var reader = new Harness(null, 0);
        reader.Run();
        return (reader.Output[1] << 32) | reader.Output[0];
    }

    private sealed class Harness : IDisposable
    {
        private readonly nint _code;
        private readonly ulong* _buffer;

        public Harness(Instruction? read, ulong multiplier)
        {
            MemoryOperand Slot(int qword) => new(Register.R11, qword * 8);
            var instructions = new List<Instruction>
            {
                Instruction.Create(Code.Mov_r64_rm64, Register.R11,
                    OperatingSystem.IsWindows() ? Register.RCX : Register.RDI),
                Instruction.Create(Code.Mov_r64_imm64, Register.RCX, RcxMarker),
                Instruction.Create(Code.Mov_r64_imm64, Register.RAX, RaxMarker),
                Instruction.Create(Code.Mov_r64_imm64, Register.RDX, RdxMarker),
                Instruction.Create(Code.Cmp_rm64_r64, Register.RAX, Register.RDX),
                Instruction.Create(Code.Pushfq),
                Instruction.Create(Code.Pop_r64, Register.R9),
            };
            if (read is { } instruction)
            {
                instruction.IP = 0x1000;
                instructions.AddRange(RdtscRewrite.Expand([instruction], multiplier));
            }
            else
            {
                instructions.Add(Instruction.Create(Code.Rdtsc));
            }

            instructions.AddRange(
            [
                Instruction.Create(Code.Pushfq),
                Instruction.Create(Code.Pop_r64, Register.R10),
                Instruction.Create(Code.Mov_rm64_r64, Slot(0), Register.RAX),
                Instruction.Create(Code.Mov_rm64_r64, Slot(1), Register.RDX),
                Instruction.Create(Code.Mov_rm64_r64, Slot(2), Register.RCX),
                Instruction.Create(Code.Mov_rm64_r64, Slot(3), Register.R9),
                Instruction.Create(Code.Mov_rm64_r64, Slot(4), Register.R10),
                Instruction.Create(Code.Retnq),
            ]);
            for (var i = 0; i < instructions.Count; i++)
            {
                var copy = instructions[i];
                if (copy.IP == 0) copy.IP = 0x10_0000UL + (ulong)i;
                instructions[i] = copy;
            }

            _code = (nint)HostMemory.Alloc(null, 0x1000,
                HostMemory.MEM_RESERVE | HostMemory.MEM_COMMIT, HostMemory.PAGE_EXECUTE_READWRITE);
            Assert.NotEqual(0, _code);
            var writer = new BufferWriter();
            Assert.True(BlockEncoder.TryEncode(64, new InstructionBlock(writer, instructions, (ulong)_code),
                out var error, out _), error);
            Marshal.Copy(writer.Bytes.ToArray(), 0, _code, writer.Bytes.Count);
            _buffer = (ulong*)NativeMemory.AlignedAlloc(8 * 8, 64);
        }

        public ulong* Output => _buffer;

        public void Run()
        {
            for (var i = 0; i < 8; i++) _buffer[i] = 0;
            ((delegate* unmanaged<ulong*, void>)_code)(_buffer);
        }

        public void Dispose()
        {
            HostMemory.Free((void*)_code, 0, HostMemory.MEM_RELEASE);
            NativeMemory.AlignedFree(_buffer);
        }
    }

    private sealed class BufferWriter : CodeWriter
    {
        public List<byte> Bytes { get; } = new();

        public override void WriteByte(byte value) => Bytes.Add(value);
    }
}
