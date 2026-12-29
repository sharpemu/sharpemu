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

// Checks atomic instructions after decoding and resource-plan compilation.
public sealed class Gen5SpirvAtomicTranslationTests
{
    private const ulong ShaderAddress = 0x1_0000_0000;
    private const ulong BufferAddress = 0x1_0000_1000;

    // SPIR-V decorations 20 and 23.
    private const uint AliasedDecoration = 20;
    private const uint CoherentDecoration = 23;

    [Fact]
    public void BufferAtomics_EmitAtomicOpcodes()
    {
        // BUFFER_ATOMIC_UMAX v1, BUFFER_ATOMIC_CMPSWAP v[1:2], BUFFER_ATOMIC_INC v1,
        // all against the V# in s[0:3].
        var opcodes = CompileComputeOpcodes(
            [
                0xE0E04008, 0x80000100,
                0xE0C44000, 0x80000100,
                0xE0F00000, 0x80000100,
            ],
            BufferDescriptorRegisters());

        Assert.Contains((ushort)SpirvOp.AtomicUMax, opcodes);
        Assert.Contains((ushort)SpirvOp.AtomicCompareExchange, opcodes);
        Assert.Contains((ushort)SpirvOp.AtomicIIncrement, opcodes);
    }

    [Theory]
    [InlineData(0xE0FC4000u, SpirvOp.FOrdLessThan)]
    [InlineData(0xE1004000u, SpirvOp.FOrdGreaterThan)]
    public void BufferFloatAtomics_EmitCompareExchangeLoop(uint word, SpirvOp compareOp)
    {
        var opcodes = CompileComputeOpcodes(
            [word, 0x80000100],
            BufferDescriptorRegisters());

        Assert.Contains((ushort)SpirvOp.AtomicLoad, opcodes);
        Assert.Contains((ushort)SpirvOp.AtomicCompareExchange, opcodes);
        Assert.Contains((ushort)compareOp, opcodes);
    }

    [Fact]
    public void BufferAtomicOrX2_EmitsAtomicOr()
    {
        var opcodes = CompileComputeOpcodes(
            [0xE1684000, 0x80000100],
            BufferDescriptorRegisters());

        Assert.Contains((ushort)SpirvOp.AtomicOr, opcodes);
    }

    [Fact]
    public void BufferAtomicSwapX2_EmitsAtomicExchange()
    {
        var opcodes = CompileComputeOpcodes(
            [0xE1404000, 0x80000100],
            BufferDescriptorRegisters());

        Assert.Contains((ushort)SpirvOp.AtomicExchange, opcodes);
    }

    [Fact]
    public void DataShareAtomics_EmitAtomicOpcodes()
    {
        // DS_ADD_RTN_U32 v3, v0, v1; DS_CMPST_RTN_B32 v3, v0, v1, v2; DS_MAX_U32 v0, v1.
        var opcodes = CompileComputeOpcodes(
            [
                0xD8800000, 0x03000100,
                0xD8C00000, 0x03020100,
                0xD8200000, 0x00000100,
            ],
            new Dictionary<uint, uint>());

        Assert.Contains((ushort)SpirvOp.AtomicIAdd, opcodes);
        Assert.Contains((ushort)SpirvOp.AtomicCompareExchange, opcodes);
        Assert.Contains((ushort)SpirvOp.AtomicUMax, opcodes);
    }

    [Fact]
    public void DataShareSingleAddressOffset_UsesBothEncodedBytes()
    {
        // DS_WRITE_B32 v0, v1 offset:0x0808.
        var spirv = CompileComputeSpirv(
            [0xD8340808, 0x00000100],
            new Dictionary<uint, uint>());

        Assert.True(ContainsConstant(spirv, 0x0808u));
    }

    [Fact]
    public void DataShareWaveCounters_EmitOneWaveAtomicAndBroadcast()
    {
        var opcodes = CompileComputeOpcodes(
            [
                0xD8F80014, 0x07000000,
                0xD8F40014, 0x08000000,
            ],
            new Dictionary<uint, uint>());

        Assert.Contains((ushort)SpirvOp.AtomicIAdd, opcodes);
        Assert.Contains((ushort)SpirvOp.AtomicISub, opcodes);
        Assert.Contains((ushort)SpirvOp.BitCount, opcodes);
        Assert.Contains((ushort)SpirvOp.GroupNonUniformShuffle, opcodes);
        Assert.Contains((ushort)SpirvOp.ShiftRightLogical, opcodes);
        Assert.Contains((ushort)SpirvOp.ULessThan, opcodes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataShareWaveCounters_InVertexStageUseWaveCountAndBroadcast(bool global)
    {
        var gdsBit = global ? 1u << 17 : 0u;
        var opcodes = CompileVertexOpcodes(
            [
                0xD8F80014 | gdsBit, 0x07000000,
                0xD8F40014 | gdsBit, 0x08000000,
            ]);

        // GDS uses shared atomics; graphics LDS uses private storage.
        // Each active lane receives the value from before the update.
        Assert.Contains((ushort)SpirvOp.GroupNonUniformBallot, opcodes);
        Assert.Contains((ushort)SpirvOp.BitCount, opcodes);
        Assert.Contains((ushort)SpirvOp.GroupNonUniformShuffle, opcodes);
        Assert.Contains((ushort)SpirvOp.IAdd, opcodes);
        if (global)
        {
            Assert.Contains((ushort)SpirvOp.AtomicIAdd, opcodes);
            Assert.Contains((ushort)SpirvOp.AtomicISub, opcodes);
        }
        else
        {
            Assert.Contains((ushort)SpirvOp.ISub, opcodes);
            Assert.DoesNotContain((ushort)SpirvOp.AtomicIAdd, opcodes);
            Assert.DoesNotContain((ushort)SpirvOp.AtomicISub, opcodes);
        }
    }

    [Fact]
    public void ImageAtomicAdd_EmitsTexelPointerAndAtomicAdd()
    {
        // IMAGE_ATOMIC_ADD v2, v[0:1], s[4:11] dmask:0x1 dim:2D glc against an R32ui T#.
        var opcodes = CompileComputeOpcodes(
            [0xF0442100, 0x00010200],
            new Dictionary<uint, uint>
            {
                // A one-pixel unsigned image with identity component selection.
                [4] = (uint)(BufferAddress >> 8),
                [5] = 20u << 20,
                [7] = (9u << 28) | 0xFACu,
            });

        Assert.Contains((ushort)SpirvOp.ImageTexelPointer, opcodes);
        Assert.Contains((ushort)SpirvOp.AtomicIAdd, opcodes);
    }

    [Fact]
    public void BufferAtomics_MakeGuestBuffersCoherent()
    {
        // BUFFER_ATOMIC_UMAX v1 against the V# in s[0:3]. A shader that publishes through an atomic shares that memory with the
        // other thread groups, so its plain loads must not be served from a cache that predates their stores.
        var spirv = CompileComputeSpirv(
            [0xE0E04008, 0x80000100],
            BufferDescriptorRegisters());

        Assert.True(HasDecoration(spirv, CoherentDecoration));
    }

    [Fact]
    public void BufferLoadsWithoutAtomics_KeepGuestBuffersNonCoherent()
    {
        // BUFFER_LOAD_DWORD v1 against the V# in s[0:3]: nothing in this program communicates through the buffer.
        var spirv = CompileComputeSpirv(
            [0xE0300000, 0x80000100],
            BufferDescriptorRegisters());

        Assert.False(HasDecoration(spirv, CoherentDecoration));
    }

    [Fact]
    public void GlcBufferLoads_AreVolatileReads()
    {
        // BUFFER_LOAD_DWORD v1 glc and BUFFER_STORE_DWORD v1 against the V# in s[0:3]. The load must read the word each time it
        // runs. It decides no branch, so nothing orders a read after another thread group's store, and the guest buffers stay
        // non-coherent (Gen5SpirvMemoryOrderTests covers the polls, whose buffers are coherent).
        var spirv = CompileComputeSpirv(
            [0xE0304000, 0x80000100, 0xE0700004, 0x80000100],
            BufferDescriptorRegisters());

        Assert.False(HasDecoration(spirv, CoherentDecoration));
        Assert.True(HasVolatileLoad(spirv));
    }

    // DS_ADD_RTN_U32, DS_CMPST_RTN_B32, DS_APPEND and DS_ADD_U32 on the LDS in front of the same load. The value the first three
    // return can be a lock or a ticket, behind which the load reads what the lane before stored; DS_ADD_U32 returns none.
    [Theory]
    [InlineData(0xD8800000u, 0x03000201u, true)]
    [InlineData(0xD8C00000u, 0x03040201u, true)]
    [InlineData(0xD8F80000u, 0x03000000u, true)]
    [InlineData(0xD8000000u, 0x00000201u, false)]
    public void GlcBufferLoadsBehindAReturningDataShareAtomic_ReadCoherentBuffers(uint word0, uint word1, bool coherent)
    {
        var spirv = CompileComputeSpirv(
            [word0, word1, 0xE0304000, 0x80000100, 0xE0700004, 0x80000100],
            BufferDescriptorRegisters());

        Assert.Equal(coherent, HasDecoration(spirv, CoherentDecoration));
    }

    [Fact]
    public void BufferLoadsWithoutGlc_AreNotVolatile()
    {
        var spirv = CompileComputeSpirv(
            [0xE0300000, 0x80000100],
            BufferDescriptorRegisters());

        Assert.False(HasVolatileLoad(spirv));
    }

    [Fact]
    public void GlcDwordPairs_AreOneAccessThroughAnAliasedPairView()
    {
        // BUFFER_STORE_DWORDX2 v[2:3] glc, then BUFFER_LOAD_DWORDX2 v[2:3] glc, against the V# in s[0:3]. The GPU does an
        // aligned DWORDX2 as one 64-bit access, so a thread group polling another's {flag, value} pair never sees half of it.
        var spirv = CompileComputeSpirv(
            [0xE0744000, 0x80000200, 0xE0344000, 0x80000200],
            BufferDescriptorRegisters());

        Assert.True(HasDecoration(spirv, AliasedDecoration));
        Assert.True(LoadsDwordPair(spirv));
        Assert.True(HasVolatileLoad(spirv));
    }

    [Fact]
    public void DwordPairsWithoutGlc_StayDwordAccesses()
    {
        // The same accesses without GLC: no other thread group polls them.
        var spirv = CompileComputeSpirv(
            [0xE0740000, 0x80000200, 0xE0340000, 0x80000200],
            BufferDescriptorRegisters());

        Assert.False(HasDecoration(spirv, AliasedDecoration));
        Assert.False(LoadsDwordPair(spirv));
    }

    private static Dictionary<uint, uint> BufferDescriptorRegisters() => new()
    {
        // V# in s[0:3]: base=BufferAddress, stride=0, numRecords=64 bytes, type=0.
        [0] = unchecked((uint)BufferAddress),
        [1] = (uint)(BufferAddress >> 32),
        [2] = 64,
        [3] = 0,
    };

    private static HashSet<ushort> CompileComputeOpcodes(
        uint[] programWords,
        Dictionary<uint, uint> userDataRegisters) =>
        CollectOpcodes(CompileComputeSpirv(programWords, userDataRegisters));

    private static byte[] CompileComputeSpirv(
        uint[] programWords,
        Dictionary<uint, uint> userDataRegisters)
    {
        var memory = new FakeCpuMemory(ShaderAddress, 0x2000);
        var context = new CpuContext(memory, Generation.Gen5);
        Gen5ShaderAtomicDecodeTests.WriteProgram(memory, ShaderAddress, programWords);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(context, ShaderAddress, out var program, out var error), error);
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, 1, 0, 16);
        var userData = new uint[16];
        foreach (var (registerIndex, value) in userDataRegisters)
        {
            userData[registerIndex] = value;
        }

        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, ResourceTestProgram.Inputs(userData),
            ref snapshot, ref specialization, out var failure), failure.ToString());
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info,
            BindingLayout.CollectUserDataRegisters(program, 0, 16),
            BindingLayout.UsesGlobalDataShare(program),
            ShaderCompileRequest.RequiresFlattenedTable(plan, resources),
            BindingLayout.ReadsShaderBase(program), 0);
        var request = new ShaderCompileRequest(plan, resources, layout);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out error), error);
        return shader.Spirv;
    }

    private static HashSet<ushort> CompileVertexOpcodes(uint[] programWords)
    {
        var memory = new FakeCpuMemory(ShaderAddress, 0x2000);
        var context = new CpuContext(memory, Generation.Gen5);
        Gen5ShaderAtomicDecodeTests.WriteProgram(memory, ShaderAddress, programWords);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(context, ShaderAddress, out var program, out var error), error);
        var request = ResourceTestProgram.Request(program, ShaderStage.Vertex, userDataCount: 16);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out error), error);
        return CollectOpcodes(shader.Spirv);
    }

    private static HashSet<ushort> CollectOpcodes(byte[] spirv)
    {
        var opcodes = new HashSet<ushort>();
        // 5-word SPIR-V header, then (wordCount << 16 | opcode) packed instructions.
        for (var offset = 5 * sizeof(uint); offset + sizeof(uint) <= spirv.Length;)
        {
            var word = BinaryPrimitives.ReadUInt32LittleEndian(
                spirv.AsSpan(offset, sizeof(uint)));
            opcodes.Add((ushort)word);
            offset += Math.Max((int)(word >> 16), 1) * sizeof(uint);
        }

        return opcodes;
    }

    private static bool HasDecoration(byte[] spirv, uint decoration)
    {
        for (var offset = 5 * sizeof(uint); offset + sizeof(uint) <= spirv.Length;)
        {
            var word = BinaryPrimitives.ReadUInt32LittleEndian(
                spirv.AsSpan(offset, sizeof(uint)));
            var wordCount = Math.Max((int)(word >> 16), 1);
            // OpDecorate <target> <decoration> [operands].
            if ((ushort)word == (ushort)SpirvOp.Decorate &&
                wordCount >= 3 &&
                BinaryPrimitives.ReadUInt32LittleEndian(
                    spirv.AsSpan(offset + (2 * sizeof(uint)), sizeof(uint))) == decoration)
            {
                return true;
            }

            offset += wordCount * sizeof(uint);
        }

        return false;
    }

    // An OpLoad with the Volatile memory access bit (OpLoad <type> <id> <pointer> <access> ...).
    private static bool HasVolatileLoad(byte[] spirv)
    {
        for (var offset = 5 * sizeof(uint); offset + sizeof(uint) <= spirv.Length;)
        {
            var word = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset, sizeof(uint)));
            var wordCount = Math.Max((int)(word >> 16), 1);
            if ((ushort)word == (ushort)SpirvOp.Load && wordCount >= 5 &&
                (BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset + (4 * sizeof(uint)), sizeof(uint))) & 1) != 0)
            {
                return true;
            }

            offset += wordCount * sizeof(uint);
        }

        return false;
    }

    // An OpLoad whose result is a two-component 32-bit unsigned vector.
    private static bool LoadsDwordPair(byte[] spirv)
    {
        var instructions = new List<uint[]>();
        for (var offset = 5 * sizeof(uint); offset + sizeof(uint) <= spirv.Length;)
        {
            var wordCount = Math.Max((int)(BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset, sizeof(uint))) >> 16), 1);
            var words = new uint[wordCount];
            for (var index = 0; index < wordCount; index++)
            {
                words[index] = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset + (index * sizeof(uint)), sizeof(uint)));
            }

            instructions.Add(words);
            offset += wordCount * sizeof(uint);
        }

        // OpTypeInt <id> 32 0, OpTypeVector <id> <component> 2, OpLoad <type> <id> <pointer>.
        var uintTypes = instructions.Where(words => (ushort)words[0] == (ushort)SpirvOp.TypeInt && words.Length >= 4 &&
            words[2] == 32 && words[3] == 0).Select(words => words[1]).ToHashSet();
        var pairTypes = instructions.Where(words => (ushort)words[0] == (ushort)SpirvOp.TypeVector && words.Length >= 4 &&
            uintTypes.Contains(words[2]) && words[3] == 2).Select(words => words[1]).ToHashSet();
        return instructions.Any(words => (ushort)words[0] == (ushort)SpirvOp.Load && words.Length >= 4 && pairTypes.Contains(words[1]));
    }

    private static bool ContainsConstant(byte[] spirv, uint expected)
    {
        for (var offset = 5 * sizeof(uint); offset + sizeof(uint) <= spirv.Length;)
        {
            var word = BinaryPrimitives.ReadUInt32LittleEndian(
                spirv.AsSpan(offset, sizeof(uint)));
            var wordCount = Math.Max((int)(word >> 16), 1);
            if ((ushort)word == (ushort)SpirvOp.Constant &&
                wordCount >= 4 &&
                BinaryPrimitives.ReadUInt32LittleEndian(
                    spirv.AsSpan(offset + (3 * sizeof(uint)), sizeof(uint))) == expected)
            {
                return true;
            }

            offset += wordCount * sizeof(uint);
        }

        return false;
    }
}
