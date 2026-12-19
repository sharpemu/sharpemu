// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// A decoupled look-back over packed words with 64 thread groups, the shape of 32ACC45FB7017511 (the boss scene's TLAS
// scan, pc 160-1348): each group takes a ticket with a returning GLC atomic, stores its own word GLC (aggregate flag in
// bits 30-31, value below), then reads the previous groups' words GLC in a loop until a flag is set and stores its
// inclusive word. Every group must see the words before it. The wait after the loop's read is the acquire
// (Gen5ReadOrderAnalysis): without it the boss scene's large trees broke (13433, 4120c35ae), with it they did not (13432).
// On an RTX 4070 this test also passes without that acquire (4120c35ae, 070723e9d); the module test
// Gen5SpirvMemoryOrderTests.ALookBackLoopOrdersItsReadOfThePreviousWord is the one that fails there.
public sealed class LookBackDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    // Byte offsets in the one bound buffer (V# s[4:7]): ticket counter, the groups' words, their results.
    private const int Groups = 64;
    private const int Words = 16;
    private const int Results = Words + 4 * Groups;
    private const uint Timeout = 0xDEAD0000;

    [Fact]
    public void EachGroupSeesThePreviousGroupsWords()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var (plan, resources, layout) = Prepare(LookBack());
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 32, ThreadCountX = 32 * Groups, WaveSize = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var registers = new uint[256];
        registers[6] = Results + 4 * Groups;
        var wrong = new List<string>();
        for (var round = 0; round < 64; round++)
        {
            var buffer = runner.CreateBuffer(new byte[Results + 4 * Groups]);
            harness.Run(() => runner.Dispatch(registers,
                new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [buffer] }, Groups));
            var bytes = runner.ReadBack(buffer, Results, 4 * Groups);
            for (var group = 0; group < Groups; group++)
            {
                var result = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4 * group));
                var expected = (uint)(100 * (group + 1) + group * (group + 1) / 2);
                if (result != expected) wrong.Add($"round {round} group {group}: {result:X8}, not {expected:X8}");
            }
        }

        Assert.Empty(wrong);
        harness.AssertNoValidationMessages();
    }

    // Group t (its ticket) has the aggregate 100 + t; its inclusive word is the sum of the aggregates up to t. A read that
    // finds no flag polls again (bounded: Timeout is stored instead of the sum after 2^20 polls).
    // One lane per group (EXEC=1) takes the ticket, so the tickets count the groups.
    internal static Gen5ShaderProgram LookBack() => Program(
        MoveScalar(0, 126, 1),
        MoveVector(4, 1, 0),
        MoveVector(8, 2, 1),
        // buffer_atomic_add v2, v1, s[4:7], 0 offen glc: the ticket.
        Decode(0xE0C85000, 0x80010201) with { Pc = 16 },
        Wait(24),
        ReadFirstLane(28, 70, 2),
        Sop2(32, "SAddU32", 71, Gen5Operand.Scalar(70), Operand(100)),
        Sop2(40, "SLshlB32", 72, Gen5Operand.Scalar(70), Operand(2)),
        Sop2(44, "SAddU32", 72, Gen5Operand.Scalar(72), Operand(Words)),
        Sop2(48, "SOrB32", 73, Gen5Operand.Scalar(71), Operand(0x40000000)),
        MoveVectorFromScalar(56, 3, 72),
        MoveVectorFromScalar(60, 4, 73),
        Glc(BufferAccess(64, "BufferStoreDword", 4, offsetEnabled: true, vectorAddress: 3, vectorData: 4)),
        MoveScalar(72, 74, 0),
        Sopc(76, "SCmpEqU32", Gen5Operand.Scalar(70), Operand(0)),
        Branch(80, "SCbranchScc1", 22),
        Sop2(84, "SSubU32", 75, Gen5Operand.Scalar(72), Operand(4)),
        MoveScalar(88, 76, 0x100000),
        // The look-back: read the previous word until its flag is set.
        MoveVectorFromScalar(96, 5, 75),
        Glc(BufferAccess(100, "BufferLoadDword", 4, offsetEnabled: true, vectorAddress: 5, vectorData: 6)),
        Wait(108),
        ReadFirstLane(112, 77, 6),
        Sop2(116, "SLshrB32", 78, Gen5Operand.Scalar(77), Operand(30)),
        Sop2(120, "SSubU32", 76, Gen5Operand.Scalar(76), Operand(1)),
        Sopc(124, "SCmpEqU32", Gen5Operand.Scalar(76), Operand(0)),
        Branch(128, "SCbranchScc1", 18),
        Sopc(132, "SCmpEqU32", Gen5Operand.Scalar(78), Operand(0)),
        Branch(136, "SCbranchScc1", -11),
        Sop2(140, "SAndB32", 79, Gen5Operand.Scalar(77), Operand(0x3FFFFFFF)),
        Sop2(148, "SAddU32", 74, Gen5Operand.Scalar(74), Gen5Operand.Scalar(79)),
        Sopc(152, "SCmpEqU32", Gen5Operand.Scalar(78), Operand(2)),
        Branch(156, "SCbranchScc1", 3),
        Sop2(160, "SSubU32", 75, Gen5Operand.Scalar(75), Operand(4)),
        Sopc(164, "SCmpLtU32", Gen5Operand.Scalar(75), Operand(Words)),
        Branch(168, "SCbranchScc0", -19),
        // The inclusive word, then the group's result.
        Sop2(172, "SAddU32", 80, Gen5Operand.Scalar(74), Gen5Operand.Scalar(71)),
        Sop2(176, "SOrB32", 81, Gen5Operand.Scalar(80), Operand(0x80000000)),
        MoveVectorFromScalar(184, 7, 81),
        Glc(BufferAccess(188, "BufferStoreDword", 4, offsetEnabled: true, vectorAddress: 3, vectorData: 7)),
        MoveVectorFromScalar(196, 8, 80),
        Branch(200, "SBranch", 2),
        MoveVector(204, 8, Timeout),
        Sop2(212, "SLshlB32", 82, Gen5Operand.Scalar(70), Operand(2)),
        MoveVectorFromScalar(216, 9, 82),
        BufferAccess(220, "BufferStoreDword", 4, offset: Results, offsetEnabled: true, vectorAddress: 9, vectorData: 8),
        EndProgram(228));

    // S_WAITCNT VMCNT(0).
    private static Gen5ShaderInstruction Wait(uint pc) => new(pc, Gen5ShaderEncoding.Sopp, "SWaitcnt", [0xBF8C3F70], [], [], null);

    private static Gen5ShaderInstruction Glc(Gen5ShaderInstruction instruction) =>
        instruction with { Control = ((Gen5BufferMemoryControl)instruction.Control!) with { Glc = true } };

    private static Gen5ShaderInstruction Decode(uint first, uint second)
    {
        uint[] words = [first, second, 0xBF810000];
        var bytes = new byte[words.Length * sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)), words[index]);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(new CpuContext(new InstructionMemory(bytes), Generation.Gen5),
            0x1000, out var program, out var error), error);
        return program.Instructions[0];
    }

    private sealed class InstructionMemory(byte[] bytes) : ICpuMemory
    {
        public bool TryRead(ulong address, Span<byte> destination)
        {
            var offset = address - 0x1000;
            if (address < 0x1000 || offset + (ulong)destination.Length > (ulong)bytes.Length) return false;
            bytes.AsSpan((int)offset, destination.Length).CopyTo(destination);
            return true;
        }

        public bool TryWrite(ulong address, ReadOnlySpan<byte> source) => false;
    }
}
