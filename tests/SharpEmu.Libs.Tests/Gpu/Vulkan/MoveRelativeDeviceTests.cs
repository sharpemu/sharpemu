// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class MoveRelativeDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    [Theory]
    [InlineData(32u, false, false)]
    [InlineData(64u, false, false)]
    [InlineData(64u, true, false)]
    [InlineData(64u, true, true)]
    public void RelativeReadObservesDirectWritesAndPreservesInactiveLanes(uint wave, bool paired, bool mesh)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        if ((paired && vulkan.SubgroupSize != 32) || (mesh && !vulkan.SupportsMeshShaders))
        {
            Assert.False(GatePrerequisites.DeviceRequired, "This case requires 32-lane subgroups and, for mesh draws, mesh shaders.");
            return;
        }
        var program = Program(
            Vop3(0, "VMbcntLoU32B32", 0, Operand(uint.MaxValue), Operand(0)),
            Vop3(8, "VMbcntHiU32B32", 0, Operand(uint.MaxValue), Gen5Operand.Vector(0)),
            Vop2(16, "VAddU32", 16, Operand(100), Gen5Operand.Vector(0)),
            Vop2(24, "VAddU32", 18, Operand(200), Gen5Operand.Vector(0)),
            Vop1(32, "VMovB32", 22, Operand(77)),
            Vop2(40, "VAndB32", 4, Operand(1), Gen5Operand.Vector(0)),
            Vopc(48, "VCmpxEqU32", Operand(0), 4),
            MoveScalarRegister(56, 124, 12),
            Vop1(64, "VMovrelsB32", 22, Gen5Operand.Vector(16)),
            Sop1(72, "SMovB64", 126, Gen5Operand.Source(193)),
            Vop2(80, "VLshlrevB32", 4, Operand(2), Gen5Operand.Vector(0)),
            BufferAccess(88, "BufferStoreDword", 8, 0, 1, 22, offsetEnabled: true, vectorAddress: 4),
            EndProgram(96));
        var (plan, resources, layout) = Prepare(program, mesh ? ShaderStage.Mesh : ShaderStage.Compute);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = wave, LocalSizeX = wave, ThreadCountX = wave, HostComputeSubgroup32 = paired && !mesh,
            Mesh = mesh ? new MeshShaderConfiguration(wave, 10, 0, 10, 30, 0, false, 32) : null,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var output = runner.CreateBuffer(new byte[wave * sizeof(uint)]);
        var bindings = new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [output] };
        var sgprs = new uint[256];
        sgprs[10] = (uint)output.Size;
        foreach (var offset in new[] { 0u, 1u, 2u, 6u, uint.MaxValue, 256u })
        {
            sgprs[12] = offset;
            harness.Run(() => runner.Dispatch(sgprs, bindings, 1, meshDrawParameters: mesh ? [3, 0, 0, 0, 0, 0] : null));
            var actual = MemoryMarshal.Cast<byte, uint>(runner.ReadBack(output, 0, output.Size));
            for (var lane = 0; lane < wave; lane++)
            {
                var expected = offset switch { 0 => 100u + (uint)lane, 2 => 200u + (uint)lane, 6 => 77u, _ => 0u };
                Assert.Equal((lane & 1) == 0 ? expected : 77u, actual[lane]);
            }
        }
        harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Wave64MovesPreserveRegistersAndInactiveLanes(bool paired, bool mesh)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        if ((paired && vulkan.SubgroupSize != 32) || (mesh && !vulkan.SupportsMeshShaders))
        {
            Assert.False(GatePrerequisites.DeviceRequired, "This case requires 32-lane subgroups and, for mesh draws, mesh shaders.");
            return;
        }

        using var harness = new ImageTestHarness(vulkan);
        foreach (var opcode in new[] { "VMovrelsB32", "VMovreldB32", "VMovrelsdB32", "VMovrelsd2B32" })
        {
            var (plan, resources, layout) = Prepare(MoveProgram(opcode), mesh ? ShaderStage.Mesh : ShaderStage.Compute);
            var request = new ShaderCompileRequest(plan, resources, layout)
            {
                WaveSize = 64, LocalSizeX = 64, ThreadCountX = 64, HostComputeSubgroup32 = paired && !mesh,
                Mesh = mesh ? new MeshShaderConfiguration(64, 10, 0, 10, 30, 0, false, 32) : null,
            };
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
            using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
            var output = runner.CreateBuffer(new byte[64 * 8 * sizeof(uint)]);
            var bindings = new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [output] };
            var sgprs = new uint[256];
            sgprs[14] = 24;
            sgprs[10] = (uint)output.Size;
            foreach (var (source, dest) in new (uint, uint)[] { (0, 0), (2, 1), (23, 23), (24, 24), (25, 0), (0, 25), (uint.MaxValue, 24) })
            {
                var split = opcode == "VMovrelsd2B32";
                sgprs[12] = split ? ((dest & 1023) << 16) | (source & 1023) | 0xFC00FC00u : source;
                sgprs[13] = split ? dest : opcode == "VMovrelsdB32" ? source + 1 : source;
                harness.Run(() => runner.Dispatch(sgprs, bindings, 1, meshDrawParameters: mesh ? [3, 0, 0, 0, 0, 0] : null));
                var actual = MemoryMarshal.Cast<byte, uint>(runner.ReadBack(output, 0, output.Size));
                for (uint lane = 0; lane < 64; lane++)
                {
                    var v = new uint[41];
                    foreach (var r in InitialRegisters) v[r] = r * 100 + lane;
                    v[19] = v[18];
                    v[18] = 0;
                    v[40] = v[32];
                    uint Read(uint r) => r is >= 16 and <= 40 ? v[r] : 0;
                    var src = 16 + (split ? source & 1023 : source);
                    var dst = 16 + sgprs[13];
                    if ((lane & 1) == 0)
                    {
                        if (opcode == "VMovrelsB32") v[20] = Read(src);
                        else if (dst is >= 16 and <= 40) v[dst] = opcode == "VMovreldB32" ? v[19] : Read(src);
                    }
                    uint[] expected = [v[15], v[16], v[17], v[18], v[20], Read(dst), v[40], v[32]];
                    Assert.Equal(expected, actual.Slice((int)lane * 8, 8).ToArray());
                }
            }
        }
        harness.AssertNoValidationMessages();
    }

    private static readonly uint[] InitialRegisters = [15, 16, 17, 18, 19, 20, 32];

    private static Gen5ShaderProgram MoveProgram(string opcode)
    {
        var ops = new List<Gen5ShaderInstruction>();
        void Add(Gen5ShaderInstruction op) => ops.Add(op with { Pc = (uint)ops.Count * 8 });
        Add(Vop3(0, "VMbcntLoU32B32", 0, Operand(uint.MaxValue), Operand(0)));
        Add(Vop3(0, "VMbcntHiU32B32", 0, Operand(uint.MaxValue), Gen5Operand.Vector(0)));
        foreach (var r in InitialRegisters) Add(Vop2(0, "VAddU32", r, Operand(r * 100), Gen5Operand.Vector(0)));

        // Constant split offsets must use independent fields and the same bounds as dynamic offsets.
        foreach (var offsets in new uint[] { (3u << 16) | 2, (1023u << 16), (2u << 16) | 512 })
        {
            Add(MoveScalar(0, 124, offsets));
            Add(Vop1(0, "VMovrelsd2B32", 16, Gen5Operand.Vector(16)));
        }

        // The relative span is v16-v40. Seed its last element using a relative store so no
        // direct operand extends the span, then execute the instruction on even lanes only.
        Add(MoveScalarRegister(0, 124, 14));
        Add(Vop1(0, "VMovreldB32", 16, Gen5Operand.Vector(32)));
        Add(Vop2(0, "VAndB32", 4, Operand(1), Gen5Operand.Vector(0)));
        Add(Vopc(0, "VCmpxEqU32", Operand(0), 4));
        Add(MoveScalarRegister(0, 124, 12));
        Add(Vop1(0, opcode, opcode == "VMovrelsB32" ? 20u : opcode == "VMovrelsdB32" ? 17u : 16u,
            Gen5Operand.Vector(opcode == "VMovreldB32" ? 19u : 16u)));
        Add(Sop1(0, "SMovB64", 126, Gen5Operand.Source(193)));

        Add(MoveScalarRegister(0, 124, 13));
        Add(Vop1(0, "VMovrelsB32", 21, Gen5Operand.Vector(16)));
        Add(MoveScalarRegister(0, 124, 14));
        Add(Vop1(0, "VMovrelsB32", 22, Gen5Operand.Vector(16)));
        uint result = 24;
        foreach (var r in new uint[] { 15, 16, 17, 18, 20, 21, 22, 32 })
            Add(Vop1(0, "VMovB32", result++, Gen5Operand.Vector(r)));
        Add(Vop2(0, "VLshlrevB32", 4, Operand(5), Gen5Operand.Vector(0)));
        Add(BufferAccess(0, "BufferStoreDwordx4", 8, 0, 4, 24, offsetEnabled: true, vectorAddress: 4));
        Add(BufferAccess(0, "BufferStoreDwordx4", 8, 16, 4, 28, offsetEnabled: true, vectorAddress: 4));
        Add(EndProgram(0));
        return Program([.. ops]);
    }
}
