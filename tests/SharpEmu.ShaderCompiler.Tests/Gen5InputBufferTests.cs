// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

// A program with a buffer atomic has Coherent buffers. The host may still cache a load from a buffer the program does not
// store to, unless the load is GLC: the guest's own caches do not follow the stores of other thread groups either.
public sealed class Gen5InputBufferTests
{
    private const SpirvOp MemberDecorate = (SpirvOp)72;

    [Theory]
    [InlineData(8u, false, false, false)]
    [InlineData(8u, true, false, true)]
    [InlineData(4u, false, false, true)]
    [InlineData(8u, false, true, false)]
    [InlineData(8u, true, true, true)]
    [InlineData(4u, false, true, true)]
    public void OnlyLoadsOfStoredBuffersAndGlcLoadsAreCoherent(uint loaded, bool glc, bool tableBlock, bool coherent)
    {
        // The atomic works on the V# in s[4:7], the load on the one in s[4:7] or s[8:11].
        var load = BufferAccess(8, "BufferLoadDword", loaded, vectorData: 2, offsetEnabled: true, vectorAddress: 1);
        load = load with { Control = ((Gen5BufferMemoryControl)load.Control!) with { Glc = glc } };
        var program = Program(BufferAtomicAdd(0, 4), load, EndProgram(16));
        var (plan, resources, layout) = Prepare(program, userDataCount: 16, tableBlock: tableBlock);
        Assert.Equal(tableBlock, layout.UsesTableBlock);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(new ShaderCompileRequest(plan, resources, layout), out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);

        var module = Instructions(shader.Spirv);
        var marked = module.Where(static i => i.Op == SpirvOp.Decorate && i.Operands[1] == (uint)SpirvDecoration.Coherent ||
            i.Op == MemberDecorate && i.Operands[2] == (uint)SpirvDecoration.Coherent).Select(static i => i.Operands[0]).ToHashSet();
        // Of a table block, the pointers to a struct with a Coherent word.
        marked.UnionWith(module.Where(i => i.Op == SpirvOp.TypePointer && marked.Contains(i.Operands[2])).Select(static i => i.Operands[0]).ToArray());
        marked.UnionWith(module.Where(i => i.Op == SpirvOp.ConvertUToPtr && marked.Contains(i.Operands[0])).Select(static i => i.Operands[1]).ToArray());
        var words = module.Where(static i => i.Op is SpirvOp.AccessChain or SpirvOp.PtrAccessChain).ToDictionary(static i => i.Operands[1], static i => i.Operands[2]);
        // The guest's load is the last word read through either view.
        var pointer = module.Last(i => i.Op == SpirvOp.Load && words.TryGetValue(i.Operands[2], out var origin) && ReadsGuestWord(module, origin, tableBlock)).Operands[2];
        Assert.Equal(coherent, marked.Contains(words[pointer]));
    }

    private static bool ReadsGuestWord(List<(SpirvOp Op, uint[] Operands)> module, uint origin, bool tableBlock) => tableBlock
        ? module.Any(i => i.Op == SpirvOp.ConvertUToPtr && i.Operands[1] == origin)
        : module.Any(i => i.Op == SpirvOp.Variable && i.Operands[1] == origin && i.Operands[2] == (uint)SpirvStorageClass.StorageBuffer);

    private static List<(SpirvOp Op, uint[] Operands)> Instructions(byte[] spirv)
    {
        var words = new uint[spirv.Length / sizeof(uint)];
        Buffer.BlockCopy(spirv, 0, words, 0, spirv.Length);
        var instructions = new List<(SpirvOp, uint[])>();
        for (var offset = 5; offset < words.Length; offset += (int)(words[offset] >> 16))
        {
            instructions.Add(((SpirvOp)(words[offset] & 0xFFFF), words[(offset + 1)..(offset + (int)(words[offset] >> 16))]));
        }

        return instructions;
    }
}
