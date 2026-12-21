// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5ComputeLdsSizeTests
{
    // Ghost of Yotei's cloth solver (292D503E3264D620) declares 127 granules (16256 dwords) of LDS and keeps each lane's
    // BVH traversal stack at 0x6D08 + 4 * lane + 0x800 * depth, up to 0xFD08. Its LDS was cut to 32 KB: a push above
    // 0x8000 was dropped and the pop read solver data from the wrapped address, a float that became a leaf index past the
    // end of the leaf table, and the walk over its zero entries never ended (GPU reset on New Game).
    [Fact]
    public void ComputeLdsAbove32KilobytesKeepsItsDeclaredSize()
    {
        Assert.Equal(16256u, WorkgroupLdsDwords(16256, 64 * 1024));
    }

    // A 40 KB allocation takes 40 KB on a 48 KB device and on a 64 KB one alike: rounded up to 64 KB and cut to the
    // device, it took 48 KB on one and 64 KB on the other.
    [Theory]
    [InlineData(48 * 1024u)]
    [InlineData(64 * 1024u)]
    public void ComputeLdsThatFitsTakesTheSameSizeOnEveryDevice(uint deviceBytes)
    {
        Assert.Equal(10240u, WorkgroupLdsDwords(10240, deviceBytes));
    }

    [Fact]
    public void ComputeLdsWithin32KilobytesIsUnchanged()
    {
        Assert.Equal(4096u, WorkgroupLdsDwords(4000, 64 * 1024));
    }

    // An out-of-range DS read must not load the word its address wraps onto: a load whose value a select then discards
    // still races with another wave's valid write to that word. The one LDS load sits in a block entered only when the
    // bound check (index < 256 dwords) holds.
    [Fact]
    public void DsReadOnlyLoadsLdsOnTheInRangeBranch()
    {
        var program = Program(
            DataShare(0, "DsReadB32", false, [Gen5Operand.Vector(0)], [1]), EndProgram(8));
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = 32, WaveSize = 32, LocalDataShareDwords = 256,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);

        var words = new uint[shader.Spirv.Length / sizeof(uint)];
        Buffer.BlockCopy(shader.Spirv, 0, words, 0, shader.Spirv.Length);
        var ldsVariables = new HashSet<uint>();
        var ldsPointers = new HashSet<uint>();
        var ldsLoadBlocks = new List<uint>();
        var bounds = new HashSet<uint>();
        var comparisons = new HashSet<uint>();
        var conditionsWithBoundsCheck = new HashSet<uint>();
        var guardedBlocks = new HashSet<uint>();
        uint block = 0;
        for (var index = 5; index < words.Length; index += (int)(words[index] >> 16))
        {
            var instruction = words.AsSpan(index, (int)(words[index] >> 16));
            switch (instruction[0] & 0xFFFF)
            {
                case 43 when instruction.Length == 4 && instruction[3] == 256: bounds.Add(instruction[2]); break; // OpConstant
                case 59 when instruction[3] == 4: ldsVariables.Add(instruction[2]); break; // OpVariable Workgroup
                case 65 when ldsVariables.Contains(instruction[3]): ldsPointers.Add(instruction[2]); break; // OpAccessChain
                case 61 when ldsPointers.Contains(instruction[3]): ldsLoadBlocks.Add(block); break; // OpLoad
                case 176 when bounds.Contains(instruction[4]): comparisons.Add(instruction[2]); break; // OpULessThan
                case 167 when comparisons.Contains(instruction[3]) || comparisons.Contains(instruction[4]):
                    conditionsWithBoundsCheck.Add(instruction[2]); break; // OpLogicalAnd
                case 248: block = instruction[1]; break; // OpLabel
                case 250 when comparisons.Contains(instruction[1]) || conditionsWithBoundsCheck.Contains(instruction[1]):
                    guardedBlocks.Add(instruction[2]); break; // OpBranchConditional
            }
        }

        Assert.Contains(Assert.Single(ldsLoadBlocks), guardedBlocks);
    }

    private static uint WorkgroupLdsDwords(uint declaredDwords, uint deviceBytes)
    {
        var program = Program(
            DataShare(0, "DsWriteB32", false, [Gen5Operand.Vector(0), Gen5Operand.Vector(1)], []),
            DataShare(8, "DsReadB32", false, [Gen5Operand.Vector(2)], [3u]),
            EndProgram(16));
        var (plan, resources, layout) = Prepare(program, ShaderStage.Compute, 0, 64, 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = 64, LocalDataShareDwords = declaredDwords, MaxComputeSharedMemoryBytes = deviceBytes,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return WorkgroupArrayLength(shader.Spirv);
    }

    // The element count of the module's Workgroup array (the guest LDS).
    private static uint WorkgroupArrayLength(byte[] spirv)
    {
        var words = new uint[spirv.Length / 4];
        Buffer.BlockCopy(spirv, 0, words, 0, words.Length * 4);
        Dictionary<uint, uint> constants = [], arrayLengths = [], pointees = [];
        uint length = 0;
        for (var index = 5; index < words.Length;)
        {
            var opcode = words[index] & 0xFFFF;
            var count = (int)(words[index] >> 16);
            switch (opcode)
            {
                case 43: constants[words[index + 2]] = words[index + 3]; break; // OpConstant
                case 28: arrayLengths[words[index + 1]] = words[index + 3]; break; // OpTypeArray
                case 32: pointees[words[index + 1]] = words[index + 3]; break; // OpTypePointer
                case 59 when words[index + 3] == 4: // OpVariable Workgroup
                    if (arrayLengths.TryGetValue(pointees[words[index + 1]], out var lengthId))
                        length = Math.Max(length, constants[lengthId]);
                    break;
            }

            index += count;
        }

        Assert.NotEqual(0u, length);
        return length;
    }
}
