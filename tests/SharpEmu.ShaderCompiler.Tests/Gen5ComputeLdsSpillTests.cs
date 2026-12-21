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
    // ended (GPU reset on New Game). The whole LDS now lives in the slot at the workgroup's linear ID in device memory, and
    // the program's barriers and LDS atomics order that memory too.
    [Fact]
    public void ComputeLdsAboveTheDeviceLimitLivesInTheSlotOfItsWorkgroup()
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
        // The slot comes from the workgroup's ID and the dispatch's group count, a slot's dwords apart.
        Assert.Contains((uint)WorkgroupIdBuiltIn, module.BuiltIns);
        Assert.Contains((uint)NumWorkgroupsBuiltIn, module.BuiltIns);
        Assert.Contains(LocalDataShareSpill.SlotDwords, module.MultipliedConstants);
        Assert.Contains(slots.Id, module.ArrayLengthBlocks);
    }

    // No workgroup waits for another: keeping the LDS in device memory adds no loop, no atomic and no barrier to the
    // program (the guest's own s_barrier stays its only barrier).
    [Fact]
    public void ComputeLdsInDeviceMemoryWaitsForNoOtherWorkgroup()
    {
        var spilled = new SpirvModule(Compile(DeviceBytes, spill: true));
        var shared = new SpirvModule(Compile(64 * 1024, spill: false));
        Assert.Equal(shared.LoopCount, spilled.LoopCount);
        Assert.Equal(shared.AtomicCount, spilled.AtomicCount);
        Assert.Equal(0, spilled.AtomicCount);
        Assert.Equal(shared.BarrierSemantics.Count, spilled.BarrierSemantics.Count);
    }

    // A wave exchanges values through LDS with only s_waitcnt lgkmcnt(0) between the writes and the reads (no s_barrier).
    // In shared memory the translator emits nothing for the wait and relies on the lanes of the wave's host subgroup
    // advancing together. The slot buffer takes the same ordering on every host: a wave32 with or without pinned 32-lane
    // subgroups, a wave64 native, split into 32-lane subgroups or emulated (whose halves keep their own barriers, as in
    // shared memory). A barrier at the wait ran in the per-lane loops of Ghost of Yotei's cloth solvers (292D503E3264D620,
    // 3A988F16F416723C), in non-uniform control flow, and corrupted their output (black shards over the fire in New Game).
    [Fact]
    public void LdsWaitInDeviceMemoryEmitsNothingAsInSharedMemory()
    {
        foreach (var (waveSize, subgroup32, wave64) in new[]
            { (32u, false, false), (32u, true, false), (64u, false, true), (64u, true, false), (64u, false, false) })
        {
            var spilled = new SpirvModule(Compile(DeviceBytes, spill: true, waveLocal: true, waveSize: waveSize,
                hostComputeSubgroup32: subgroup32, hostWave64: wave64));
            var shared = new SpirvModule(Compile(128 * 1024, spill: false, waveLocal: true, waveSize: waveSize,
                hostComputeSubgroup32: subgroup32, hostWave64: wave64));
            Assert.Empty(shared.MemoryBarriers);
            Assert.Empty(spilled.MemoryBarriers);
            Assert.Equal(shared.BarrierSemantics.Count, spilled.BarrierSemantics.Count);
            Assert.Contains("load", spilled.Accesses);
        }
    }

    // A wave64 program that declares exactly the device's 48 KB and needs the translator's wave exchange words in shared
    // memory (a host that can neither run wave64 in one subgroup nor split it into 32-lane subgroups): the guest words fit
    // but not beside the exchange, so its LDS goes to device memory; kept in shared memory it could not be compiled.
    [Fact]
    public void ComputeLdsThatFitsOnlyWithoutTheWaveExchangeLivesInDeviceMemory()
    {
        const uint declared = DeviceBytes / 4;
        Assert.False(LocalDataShareSpill.Required(declared, DeviceBytes));
        Assert.True(Gen5SpirvTranslator.ComputeLdsSpills(declared, 64, 64, hostWave64Supported: false, hostComputeSubgroup32: false, DeviceBytes));
        Assert.False(Gen5SpirvTranslator.ComputeLdsSpills(declared, 64, 64, hostWave64Supported: true, hostComputeSubgroup32: false, DeviceBytes));
        Assert.False(Gen5SpirvTranslator.ComputeLdsSpills(declared, 64, 64, hostWave64Supported: false, hostComputeSubgroup32: true, DeviceBytes));
        Assert.False(Gen5SpirvTranslator.ComputeLdsSpills(declared, 32, 64, hostWave64Supported: false, hostComputeSubgroup32: false, DeviceBytes));

        ShaderCompileRequest Request(bool spill)
        {
            var (plan, resources, layout) = Prepare(Program(
                Vop3(0, "VMbcntLoU32B32", 1, Operand(uint.MaxValue), Operand(0)),
                Vop2(8, "VLshlrevB32", 2, Operand(2), Gen5Operand.Vector(1)),
                DataShare(16, "DsWriteB32", false, [Gen5Operand.Vector(2), Gen5Operand.Vector(1)], []),
                EndProgram(24)), usesLocalDataShareSpill: spill);
            return new ShaderCompileRequest(plan, resources, layout)
            {
                LocalSizeX = 64, WaveSize = 64, LocalDataShareDwords = declared, MaxComputeSharedMemoryBytes = DeviceBytes,
            };
        }

        Assert.False(Gen5SpirvTranslator.TryCompileProgram(Request(spill: false), out _, out var error));
        Assert.Contains("wave exchange bytes", error);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(Request(spill: true), out _, out error), error);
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

    // s_waitcnt lgkmcnt(0) (vmcnt and expcnt left at their maximum).
    public const uint LdsWaitWord = 0xBF8C_C07F;

    // Lane L writes a high word at 0xF000 + 4 * L and a low word at 0x3000 + 4 * L, where the high word wraps with 48 KB
    // of LDS. After the barrier each lane reads its neighbor's high word (L + 1 in the workgroup). With waveLocal the lanes
    // only wait for their LDS accesses (s_waitcnt lgkmcnt) and each reads lane L ^ 1, in its own wave. Each workgroup
    // writes distinct data to its own range of the output buffer (s[4:7]).
    public static Gen5ShaderProgram CreateHighLdsExchangeProgram(bool waveLocal = false, bool groupsXyz = false)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        var pc = 0u;
        void Add(Func<uint, Gen5ShaderInstruction> instruction)
        {
            instructions.Add(instruction(pc));
            pc += 8;
        }

        if (groupsXyz)
        {
            // A 3 x 2 x N grid (s8, s9, s10 = group X, Y, Z): s8 = X + 3 * (Y + 2 * Z), the group's index.
            Add(at => Sop2(at, "SMulI32", 11, Gen5Operand.Scalar(10), Operand(2)));
            Add(at => Sop2(at, "SAddU32", 11, Gen5Operand.Scalar(9), Gen5Operand.Scalar(11)));
            Add(at => Sop2(at, "SMulI32", 11, Gen5Operand.Scalar(11), Operand(3)));
            Add(at => Sop2(at, "SAddU32", 8, Gen5Operand.Scalar(8), Gen5Operand.Scalar(11)));
        }

        Add(at => Vop2(at, "VLshlrevB32", 3, Operand(2), Gen5Operand.Vector(0)));
        Add(at => Vop2(at, "VAddI32", 5, Operand(0xF000), Gen5Operand.Vector(3)));
        Add(at => Vop2(at, "VAddI32", 6, Operand(0x3000), Gen5Operand.Vector(3)));
        Add(at => Vop2(at, "VAddI32", 10, Operand(HighValue), Gen5Operand.Vector(0)));
        Add(at => Vop2(at, "VAddI32", 11, Operand(LowValue), Gen5Operand.Vector(0)));
        Add(at => Sop2(at, "SLshlB32", 8, Gen5Operand.Scalar(8), Operand(8)));
        Add(at => Vop2(at, "VAddI32", 10, Gen5Operand.Scalar(8), Gen5Operand.Vector(10)));
        Add(at => DataShare(at, "DsWriteB32", false, [Gen5Operand.Vector(5), Gen5Operand.Vector(10)], []));
        Add(at => DataShare(at, "DsWriteB32", false, [Gen5Operand.Vector(6), Gen5Operand.Vector(11)], []));
        Add(at => waveLocal
            ? new Gen5ShaderInstruction(at, Gen5ShaderEncoding.Sopp, "SWaitcnt", [LdsWaitWord], [], [], null)
            : new Gen5ShaderInstruction(at, Gen5ShaderEncoding.Sopp, "SBarrier", [0], [], [], null));
        Add(at => Vop2(at, waveLocal ? "VXorB32" : "VAddI32", 7, Operand(1), Gen5Operand.Vector(0)));
        Add(at => Vop2(at, "VAndB32", 7, Operand(63), Gen5Operand.Vector(7)));
        Add(at => Vop2(at, "VLshlrevB32", 7, Operand(2), Gen5Operand.Vector(7)));
        Add(at => Vop2(at, "VAddI32", 7, Operand(0xF000), Gen5Operand.Vector(7)));
        Add(at => DataShare(at, "DsReadB32", false, [Gen5Operand.Vector(7)], [4]));
        Add(at => Vop2(at, "VAddI32", 3, Gen5Operand.Scalar(8), Gen5Operand.Vector(3)));
        Add(at => BufferAccess(at, "BufferStoreDword", 4, vectorData: 4, offsetEnabled: true, vectorAddress: 3));
        Add(EndProgram);
        return Program([.. instructions]);
    }

    public static ShaderCompileRequest HighLdsExchangeRequest(uint waveSize, uint deviceBytes, bool spill, bool waveLocal = false,
        bool groupsXyz = false, bool hostComputeSubgroup32 = false, bool hostWave64 = false)
    {
        var (plan, resources, layout) = Prepare(CreateHighLdsExchangeProgram(waveLocal, groupsXyz), usesLocalDataShareSpill: spill);
        return new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = 64, WaveSize = waveSize, HostComputeSubgroup32 = hostComputeSubgroup32, HostWave64Supported = hostWave64,
            LocalDataShareDwords = DeclaredDwords, MaxComputeSharedMemoryBytes = deviceBytes,
            ComputeSystemRegisters = groupsXyz ? new Gen5ComputeSystemRegisters(8, 9, 10, null) : new Gen5ComputeSystemRegisters(8, null, null, null),
        };
    }

    private static byte[] Compile(uint deviceBytes, bool spill, bool waveLocal = false, uint waveSize = 32,
        bool hostComputeSubgroup32 = false, bool hostWave64 = false)
    {
        var request = HighLdsExchangeRequest(waveSize, deviceBytes, spill, waveLocal,
            hostComputeSubgroup32: hostComputeSubgroup32, hostWave64: hostWave64);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }

    private const uint StorageBuffer = 12, Workgroup = 4, Binding = 33, Coherent = 23, BuiltIn = 11, UniformMemory = 0x40;
    private const int NumWorkgroupsBuiltIn = 24, WorkgroupIdBuiltIn = 26;

    private sealed class SpirvModule
    {
        private readonly Dictionary<uint, uint> _constants = [], _arrayLengths = [], _pointees = [];
        private readonly List<(uint Target, uint Decoration, uint Value)> _decorations = [];
        private readonly HashSet<uint> _slotPointers = [];

        private bool IsSlotPointer(uint id) => _slotPointers.Contains(id) || Variables.Any(variable => variable.Id == id &&
            variable.StorageClass == StorageBuffer && Decoration(id, Binding) ==
            BindingLayout.NativeBindingIndex(ShaderStage.Compute, DescriptorBindingKind.LocalDataShareSpill));

        public List<(uint Id, uint StorageClass, uint Type)> Variables { get; } = [];
        public List<uint> BarrierSemantics { get; } = [];
        public List<(uint Scope, uint Semantics)> MemoryBarriers { get; } = [];
        public List<uint> MultipliedConstants { get; } = [];
        public List<uint> ArrayLengthBlocks { get; } = [];

        // In program order: "store" and "load" through the slot buffer (binding of LocalDataShareSpill), and
        // "control <execution> <memory> <semantics>" for each OpControlBarrier.
        public List<string> Accesses { get; } = [];
        public IEnumerable<uint> BuiltIns => _decorations.Where(entry => entry.Decoration == BuiltIn).Select(entry => entry.Value);
        public int LoopCount { get; private set; }
        public int AtomicCount { get; private set; }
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
                    case 224: // OpControlBarrier
                        BarrierSemantics.Add(_constants[words[index + 3]]);
                        Accesses.Add($"control {_constants[words[index + 1]]} {_constants[words[index + 2]]} 0x{_constants[words[index + 3]]:X}");
                        break;
                    case 65 or 66: // OpAccessChain, OpInBoundsAccessChain
                        if (IsSlotPointer(words[index + 3])) _slotPointers.Add(words[index + 2]);
                        break;
                    case 62 when _slotPointers.Contains(words[index + 1]): Accesses.Add("store"); break; // OpStore
                    case 61 when _slotPointers.Contains(words[index + 3]): Accesses.Add("load"); break; // OpLoad
                    case 225: MemoryBarriers.Add((_constants[words[index + 1]], _constants[words[index + 2]])); break; // OpMemoryBarrier
                    case 246: LoopCount++; break; // OpLoopMerge
                    case >= 227 and <= 242: AtomicCount++; break; // OpAtomicLoad .. OpAtomicXor
                    case 68: ArrayLengthBlocks.Add(words[index + 3]); break; // OpArrayLength
                    case 132: // OpIMul
                        foreach (var operand in words.AsSpan(index + 3, 2).ToArray())
                            if (_constants.TryGetValue(operand, out var value)) MultipliedConstants.Add(value);
                        break;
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
