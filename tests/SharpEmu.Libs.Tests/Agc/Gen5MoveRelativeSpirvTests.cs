// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Agc;

public sealed class Gen5MoveRelativeSpirvTests
{
    private const ulong ShaderAddress = 0x1_0000_0000;

    // VOP1: [31:25]=0b0111111, [24:17]=vdst, [16:9]=op, [8:0]=src0
    // (src0 >= 256 selects a VGPR).
    private const uint Vop1 = 0x7E000000;

    // SOP1 s_mov_b32 m0, <inline 2>: [31:23]=0b101111101, [22:16]=sdst,
    // [15:8]=op(0x03), [7:0]=ssrc0. m0 is SGPR 124, inline constant 2 is 130.
    private const uint SMovM0 = 0xBE800000u | (124u << 16) | (0x03u << 8) | 130u;

    // s_mov_b32 m0, s3: a value the translator cannot bound.
    private const uint SMovM0FromUserData = 0xBE800000u | (124u << 16) | (0x03u << 8) | 3u;

    [Theory]
    [InlineData(0x42u)]
    [InlineData(0x44u)]
    [InlineData(0x48u)]
    public void UnboundedDestinationMovesIndexOnlyTheReachablePrivateArray(uint opcode)
    {
        var spirv = Compile([SMovM0FromUserData, Vop1 | (5u << 17) | (opcode << 9) | (256u + 3u)]);
        // v3 through v5 plus the existing eight-register allowance for multi-dword operands.
        Assert.Equal(11u, Assert.Single(DynamicallyIndexedPrivateArrayLengths(spirv)));
    }

    [Theory]
    [InlineData(ShaderStage.Compute)]
    [InlineData(ShaderStage.Vertex)]
    [InlineData(ShaderStage.Pixel)]
    public void UnboundedSourceMovesShareOneReaderWithoutAnIndexedPrivateArray(ShaderStage stage)
    {
        var read = Vop1 | (5u << 17) | (0x43u << 9) | (256u + 3u);
        var spirv = Compile([SMovM0FromUserData, read, read], stage);
        Assert.Empty(DynamicallyIndexedPrivateArrayLengths(spirv));
        var ops = EnumerateInstructions(spirv).ToArray();
        Assert.Single(ops, entry => entry.Op == (ushort)SpirvOp.Switch);
        var calls = ops.Where(entry => entry.Op == (ushort)SpirvOp.FunctionCall).ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal(ReadWord(spirv, calls[0].Offset + 12), ReadWord(spirv, calls[1].Offset + 12));
    }

    [Theory]
    [InlineData(0x43u)]
    [InlineData(0x42u)]
    [InlineData(0x44u)]
    [InlineData(0x48u)]
    public void RelativeMovesWithAKnownM0_UseConstantRegisterNumbers(uint opcode)
    {
        // s_mov_b32 m0, 2 lets the translator pick the register directly, so the VGPR
        // array is never indexed at run time.
        var spirv = Compile([SMovM0, Vop1 | (5u << 17) | (opcode << 9) | (256u + 3u)]);

        Assert.Empty(DynamicallyIndexedPrivateArrayLengths(spirv));
    }

    [Fact]
    public void MovrelsB32_RejectsANonVectorSource()
    {
        // v_movrels_b32 v5, s3. The relative source is architecturally a VGPR;
        // an SGPR encoding is malformed and must fail translation rather than
        // silently read the wrong register file.
        Assert.False(
            TryCompile(
                [SMovM0, Vop1 | (5u << 17) | (0x43u << 9) | 3u],
                out _,
                out var error));
        Assert.Contains("vector register", error, StringComparison.Ordinal);
    }

    private static HashSet<uint> DynamicallyIndexedPrivateArrayLengths(byte[] spirv)
    {
        var constants = new Dictionary<uint, uint>();
        var arrays = new Dictionary<uint, uint>();
        var pointers = new Dictionary<uint, uint>();
        var variables = new Dictionary<uint, uint>();
        var lengths = new HashSet<uint>();
        foreach (var (op, words, offset) in EnumerateInstructions(spirv))
        {
            uint Word(int index) => ReadWord(spirv, offset + index * sizeof(uint));
            switch ((SpirvOp)op)
            {
                case SpirvOp.Constant when words == 4: constants[Word(2)] = Word(3); break;
                case SpirvOp.ConstantNull: constants[Word(2)] = 0; break;
                case SpirvOp.TypeArray: arrays[Word(1)] = constants[Word(3)]; break;
                case SpirvOp.TypePointer when Word(2) == (uint)SpirvStorageClass.Private && arrays.TryGetValue(Word(3), out var length):
                    pointers.Add(Word(1), length);
                    break;
                case SpirvOp.Variable when pointers.TryGetValue(Word(1), out var length):
                    variables.Add(Word(2), length);
                    break;
                case SpirvOp.AccessChain when variables.TryGetValue(Word(3), out var length) && !constants.ContainsKey(Word(4)):
                    lengths.Add(length);
                    break;
            }
        }
        return lengths;
    }

    private static IEnumerable<(ushort Op, int WordCount, int Offset)> EnumerateInstructions(
        byte[] spirv)
    {
        // 5-word SPIR-V header, then (wordCount << 16 | opcode) packed instructions.
        for (var offset = 5 * sizeof(uint); offset + sizeof(uint) <= spirv.Length;)
        {
            var word = ReadWord(spirv, offset);
            var wordCount = (int)(word >> 16);
            if (wordCount <= 0)
            {
                yield break;
            }

            yield return ((ushort)word, wordCount, offset);
            offset += wordCount * sizeof(uint);
        }
    }

    private static uint ReadWord(byte[] spirv, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset, sizeof(uint)));

    private static byte[] Compile(uint[] programWords, ShaderStage stage = ShaderStage.Compute)
    {
        Assert.True(TryCompile(programWords, out var spirv, out var error, stage), error);
        return spirv;
    }

    private static bool TryCompile(uint[] programWords, out byte[] spirv, out string error, ShaderStage stage = ShaderStage.Compute)
    {
        spirv = [];
        var memory = new FakeCpuMemory(ShaderAddress, 0x2000);
        var ctx = new CpuContext(memory, Generation.Gen5);
        Gen5ShaderAtomicDecodeTests.WriteProgram(memory, ShaderAddress, programWords);
        if (!Gen5ShaderTranslator.TryDecodeProgram(ctx, ShaderAddress, out var program, out error))
        {
            return false;
        }

        var request = ResourceTestProgram.Request(program, stage, userDataCount: 16);
        if (!Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out error))
        {
            return false;
        }

        spirv = shader.Spirv;
        return true;
    }
}
