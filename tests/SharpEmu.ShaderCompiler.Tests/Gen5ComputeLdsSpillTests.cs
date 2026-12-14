// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5ComputeLdsSpillTests
{
    public const uint DeclaredDwords = 16256;
    public const uint DeviceBytes = 48 * 1024;
    public const uint HighValue = 2000, LowValue = 1000;

    // Ghost of Yotei's cloth solver (292D503E3264D620) declares 63.5 KB of LDS and keeps its BVH walk stacks up to 0xFD08.
    // On a device with 48 KB of shared memory the words above 48 KB wrapped onto the bottom of LDS: a push there overwrote
    // solver data and its pop returned a float, which the walk took as a leaf index past the end of the table and never
    // ended (GPU reset on New Game). The whole LDS now lives in a slot of device memory, and the program's barriers and
    // LDS atomics order that memory too.
    [Fact]
    public void ComputeLdsAboveTheDeviceLimitLivesInTheSlotBuffer()
    {
        Assert.True(LocalDataShareSpill.Required(DeclaredDwords, DeviceBytes));
        var module = new SpirvModule(Compile(DeviceBytes, spill: true));
        var binding = BindingLayout.NativeBindingIndex(ShaderStage.Compute, DescriptorBindingKind.LocalDataShareSpill);
        var slots = Assert.Single(module.Variables, variable =>
            variable.StorageClass == StorageBuffer && module.Decoration(variable.Id, Binding) == binding);
        Assert.True(module.HasDecoration(slots.Id, Coherent));
        Assert.True(module.WorkgroupBytes <= DeviceBytes / 4, $"workgroup bytes {module.WorkgroupBytes}");
        Assert.NotEmpty(module.BarrierSemantics);
        Assert.All(module.BarrierSemantics, semantics => Assert.True((semantics & UniformMemory) != 0, $"semantics 0x{semantics:X}"));
    }

    [Fact]
    public void ComputeLdsThatFitsStaysInSharedMemory()
    {
        Assert.False(LocalDataShareSpill.Required(DeclaredDwords, 64 * 1024));
        var module = new SpirvModule(Compile(64 * 1024, spill: false));
        Assert.DoesNotContain(module.Variables, variable => variable.StorageClass == StorageBuffer &&
            module.Decoration(variable.Id, Binding) ==
            BindingLayout.NativeBindingIndex(ShaderStage.Compute, DescriptorBindingKind.LocalDataShareSpill));
        Assert.True(module.WorkgroupBytes >= DeclaredDwords * sizeof(uint), $"workgroup bytes {module.WorkgroupBytes}");
    }

    // Lane L writes a high word at 0xF000 + 4 * L and a low word at 0x3000 + 4 * L, where the high word wraps with 48 KB
    // of LDS. After the barrier each lane reads its neighbor's high word. Each workgroup writes distinct data to its own
    // range of the output buffer (s[4:7]).
    public static Gen5ShaderProgram CreateHighLdsExchangeProgram() => Program(
        Vop2(0, "VLshlrevB32", 3, Operand(2), Gen5Operand.Vector(0)),
        Vop2(8, "VAddI32", 5, Operand(0xF000), Gen5Operand.Vector(3)),
        Vop2(16, "VAddI32", 6, Operand(0x3000), Gen5Operand.Vector(3)),
        Vop2(24, "VAddI32", 10, Operand(HighValue), Gen5Operand.Vector(0)),
        Vop2(32, "VAddI32", 11, Operand(LowValue), Gen5Operand.Vector(0)),
        Sop2(40, "SLshlB32", 8, Gen5Operand.Scalar(8), Operand(8)),
        Vop2(44, "VAddI32", 10, Gen5Operand.Scalar(8), Gen5Operand.Vector(10)),
        DataShare(48, "DsWriteB32", false, [Gen5Operand.Vector(5), Gen5Operand.Vector(10)], []),
        DataShare(56, "DsWriteB32", false, [Gen5Operand.Vector(6), Gen5Operand.Vector(11)], []),
        new Gen5ShaderInstruction(64, Gen5ShaderEncoding.Sopp, "SBarrier", [0], [], [], null),
        Vop2(68, "VAddI32", 7, Operand(1), Gen5Operand.Vector(0)),
        Vop2(76, "VAndB32", 7, Operand(63), Gen5Operand.Vector(7)),
        Vop2(84, "VLshlrevB32", 7, Operand(2), Gen5Operand.Vector(7)),
        Vop2(92, "VAddI32", 7, Operand(0xF000), Gen5Operand.Vector(7)),
        DataShare(100, "DsReadB32", false, [Gen5Operand.Vector(7)], [4]),
        Vop2(108, "VAddI32", 3, Gen5Operand.Scalar(8), Gen5Operand.Vector(3)),
        BufferAccess(112, "BufferStoreDword", 4, vectorData: 4, offsetEnabled: true, vectorAddress: 3),
        EndProgram(120));

    public static ShaderCompileRequest HighLdsExchangeRequest(uint waveSize, uint deviceBytes, bool spill)
    {
        var (plan, resources, layout) = Prepare(CreateHighLdsExchangeProgram(), usesLocalDataShareSpill: spill);
        return new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = 64, WaveSize = waveSize,
            LocalDataShareDwords = DeclaredDwords, MaxComputeSharedMemoryBytes = deviceBytes,
            ComputeSystemRegisters = new Gen5ComputeSystemRegisters(8, null, null, null),
        };
    }

    private static byte[] Compile(uint deviceBytes, bool spill)
    {
        var request = HighLdsExchangeRequest(32, deviceBytes, spill);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }

    private const uint StorageBuffer = 12, Workgroup = 4, Binding = 33, Coherent = 23, UniformMemory = 0x40;

    private sealed class SpirvModule
    {
        private readonly Dictionary<uint, uint> _constants = [], _arrayLengths = [], _pointees = [];
        private readonly List<(uint Target, uint Decoration, uint Value)> _decorations = [];

        public List<(uint Id, uint StorageClass, uint Type)> Variables { get; } = [];
        public List<uint> BarrierSemantics { get; } = [];
        public uint WorkgroupBytes { get; }

        public SpirvModule(byte[] spirv)
        {
            var words = new uint[spirv.Length / 4];
            Buffer.BlockCopy(spirv, 0, words, 0, words.Length * 4);
            for (var index = 5; index < words.Length;)
            {
                var opcode = words[index] & 0xFFFF;
                var count = (int)(words[index] >> 16);
                switch (opcode)
                {
                    case 43: _constants[words[index + 2]] = words[index + 3]; break; // OpConstant
                    case 28: _arrayLengths[words[index + 1]] = words[index + 3]; break; // OpTypeArray
                    case 32: _pointees[words[index + 1]] = words[index + 3]; break; // OpTypePointer
                    case 59: Variables.Add((words[index + 2], words[index + 3], _pointees[words[index + 1]])); break; // OpVariable
                    case 71: _decorations.Add((words[index + 1], words[index + 2], count > 3 ? words[index + 3] : 0)); break;
                    case 224: BarrierSemantics.Add(_constants[words[index + 3]]); break; // OpControlBarrier
                }

                index += count;
            }

            foreach (var variable in Variables.Where(variable => variable.StorageClass == Workgroup))
                WorkgroupBytes += (_arrayLengths.TryGetValue(variable.Type, out var lengthId) ? _constants[lengthId] : 1) * sizeof(uint);
        }

        public uint? Decoration(uint target, uint decoration) =>
            _decorations.Where(entry => entry.Target == target && entry.Decoration == decoration).Select(entry => (uint?)entry.Value).FirstOrDefault();

        public bool HasDecoration(uint target, uint decoration) => _decorations.Any(entry => entry.Target == target && entry.Decoration == decoration);
    }
}
