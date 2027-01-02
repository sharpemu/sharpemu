// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Agc;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using Xunit.Abstractions;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// Device-address loads, stores and atomics compiled through a compile request and run
// against a page table on the device.
public sealed partial class DeviceAddressShaderTests(HeadlessVulkanFixture fixture, ITestOutputHelper output) : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong PageSize = Gen5SpirvTranslator.DeviceAddressPageSize;
    private const ulong GuestBase = 64 * PageSize;
    private const ulong TableEntries = 4096;
    private const uint ResultRegister = 4;
    private const uint ResultBytes = 256;
    private const uint AddressLow = 0;
    private const uint AddressHigh = 1;
    private const uint OffsetRegister = 3;

    [Theory]
    [InlineData(0x2000u, 0u, 10u, 77u)]
    [InlineData(0x2000u, 0u, 11u, 99u)]
    [InlineData(0x2000u, 0u, 12u, 0u)]
    [InlineData(0x3000u, 0u, 10u, 55u)]
    [InlineData(0x2000u, 1u, 10u, 0u)]
    public void LinkedCalls_SelectArgumentsPreserveSccAndReportUnknownTargets(uint addressLow, uint addressHigh, uint argument, uint expected)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var caller = Program(MoveScalar(0, 14, addressLow), MoveScalar(4, 15, addressHigh),
            MoveScalar(8, 16, argument), MoveScalar(12, 17, 0),
            Sopc(16, "SCmpEqU32", Operand(1), Operand(1)),
            Sop1(20, "SSwappcB64", 14, Gen5Operand.Scalar(14)),
            Sop2(24, "SCselectB32", 8, Operand(123), Operand(9)),
            Vop1(28, "VMovB32", 2, Gen5Operand.Scalar(8)),
            Vop1(32, "VMovB32", 3, Gen5Operand.Scalar(14)),
            Vop1(36, "VMovB32", 4, Gen5Operand.Scalar(15)),
            BufferAccess(40, "BufferStoreDwordx4", ResultRegister, dwords: 4, vectorData: 1), EndProgram(48));
        Gen5ShaderProgram Function(uint value) => Program(
            Vop1(0, "VMovB32", 1, Operand(value)),
            Sop1(4, "SSetpcB64", 0, Gen5Operand.Scalar(14)));
        var linked = Gen5ShaderCallLinker.Link(caller,
            [new(20, 14, 16, 14, caller.Address + 24,
                [new(0x2000, 10, Function(77)), new(0x2000, 11, Function(99)), new(0x3000, 10, Function(55))])]);
        var run = new Run(vulkan, linked);
        run.Dispatch(GuestBase);
        Assert.Equal(expected, run.ResultWord(0));
        if (expected != 0)
        {
            Assert.Equal(123u, run.ResultWord(4));
            Assert.Equal(24u, run.ResultWord(8));
            Assert.Equal(0u, run.ResultWord(12));
            Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        }
        else Assert.Equal(new uint[] { 2, (uint)run.Request.Hash, (uint)(run.Request.Hash >> 32),
            20, addressLow, addressHigh, (uint)ShaderStage.Compute, 1 }, run.FaultWords()[^8..]);
        run.Finish(output, nameof(LinkedCalls_SelectArgumentsPreserveSccAndReportUnknownTargets));
    }

    [Fact]
    public void LinkedCalls_SelectTheLastRecordBeyondSixtyFourEntries()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var caller = Program(MoveScalar(0, 14, 0x2000), MoveScalar(4, 15, 0),
            MoveScalar(8, 16, 64), MoveScalar(12, 17, 0),
            Sop1(16, "SSwappcB64", 14, Gen5Operand.Scalar(14)),
            BufferAccess(20, "BufferStoreDword", ResultRegister, vectorData: 1), EndProgram(28));
        var function = Program(Vop1(0, "VMovB32", 1, Gen5Operand.Scalar(16)),
            Sop1(4, "SSetpcB64", 0, Gen5Operand.Scalar(14)));
        var targets = Enumerable.Range(0, 65).Select(index => new ShaderCallTarget(0x2000, (ulong)index, function)).ToArray();
        var linked = Gen5ShaderCallLinker.Link(caller, [new(16, 14, 16, 14, 20, targets)]);
        var run = new Run(vulkan, linked);
        run.Dispatch(GuestBase);
        Assert.Equal(64u, run.ResultWord(0));
        Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        run.Finish(output, nameof(LinkedCalls_SelectTheLastRecordBeyondSixtyFourEntries));
    }

    // The first site's call runs the second site's copy of the callee. The first site calls with lanes 4-7 inactive and
    // the second with every lane, so the shared body must keep the inactive lanes' registers, as the first site's own copy
    // would.
    [Fact]
    public void LinkedCalls_SitesShareOneCalleeAndKeepTheirExec()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var caller = Program(MoveScalar(0, 14, 0x2000), MoveScalar(4, 15, 0), MoveScalar(8, 16, 10), MoveScalar(12, 17, 0),
            MoveVector(16, 1, 0xDEAD),
            Sop1(20, "SMovB32", 20, Gen5Operand.Scalar(126)),
            Vopc(24, "VCmpxGtU32", Operand(4), 0),
            Sop1(28, "SSwappcB64", 14, Gen5Operand.Scalar(14)),
            Sop1(32, "SMovB32", 126, Gen5Operand.Scalar(20)),
            Vop1(36, "VMovB32", 2, Gen5Operand.Vector(1)),
            MoveScalar(40, 14, 0x2000), MoveScalar(44, 15, 0), MoveScalar(48, 16, 11),
            Sop1(52, "SSwappcB64", 14, Gen5Operand.Scalar(14)),
            Vop1(56, "VMovB32", 3, Gen5Operand.Vector(1)),
            Vop2(60, "VLshlrevB32", 4, Operand(3), Gen5Operand.Vector(0)),
            BufferAccess(64, "BufferStoreDwordx2", ResultRegister, 0, 2, vectorData: 2, offsetEnabled: true, vectorAddress: 4),
            EndProgram(72));
        var function = Program(Vop1(0, "VMovB32", 1, Gen5Operand.Scalar(16)),
            Sop1(4, "SSetpcB64", 0, Gen5Operand.Scalar(14)));
        ShaderCallTarget[] Records() => [new(0x2000, 10, function), new(0x2000, 11, function)];
        var linked = Gen5ShaderCallLinker.Link(caller,
            [new(28, 14, 16, 14, caller.Address + 32, Records()), new(52, 14, 16, 14, caller.Address + 56, Records())]);
        var run = new Run(vulkan, linked, threadCount: 8);
        run.Dispatch(GuestBase);
        for (uint lane = 0; lane < 8; lane++)
        {
            Assert.Equal(lane < 4 ? 10u : 0xDEADu, run.ResultWord(lane * 8));
            Assert.Equal(11u, run.ResultWord(lane * 8 + 4));
        }

        Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        run.Finish(output, nameof(LinkedCalls_SitesShareOneCalleeAndKeepTheirExec));
    }

    // A function reads its program address with S_GETPC_B64, above or below the caller. The module takes the callees'
    // addresses from the dispatch: a function the game placed elsewhere than at link time is still found by the call and
    // reads the address it now has, and the return address follows the shader base.
    [Theory]
    [InlineData(0x8000ul, 0x8000ul)]
    [InlineData(0x20000ul, 0x20000ul)]
    [InlineData(0x8000ul, 0x5_0000_0400ul)]
    public void LinkedCalls_FunctionReadsItsOwnProgramAddress(ulong function, ulong placed)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        const ulong callerAddress = 0x10000;
        const ulong shaderBase = 0x3_0040_0000;
        var caller = Program(MoveScalar(0, 14, (uint)placed), MoveScalar(4, 15, (uint)(placed >> 32)), MoveScalar(8, 16, 10),
            MoveScalar(12, 17, 0),
            Sop1(16, "SSwappcB64", 14, Gen5Operand.Scalar(14)),
            Vop1(20, "VMovB32", 3, Gen5Operand.Scalar(14)), Vop1(24, "VMovB32", 4, Gen5Operand.Scalar(15)),
            BufferAccess(28, "BufferStoreDwordx4", ResultRegister, dwords: 4, vectorData: 1), EndProgram(36)) with { Address = callerAddress };
        var body = Program(Nop(0), Sop1(4, "SGetpcB64", 2, Gen5Operand.Scalar(0)),
            Vop1(8, "VMovB32", 1, Gen5Operand.Scalar(2)), Vop1(12, "VMovB32", 2, Gen5Operand.Scalar(3)),
            Sop1(16, "SSetpcB64", 0, Gen5Operand.Scalar(14)));
        var linked = Gen5ShaderCallLinker.Link(caller, [new(16, 14, 16, 14, callerAddress + 20, [new(function, 10, body)])]);
        var run = new Run(vulkan, linked);
        run.Dispatch(GuestBase, shaderBase: shaderBase, callTargets: [placed]);
        Assert.Equal((uint)(placed + 8), run.ResultWord(0));
        Assert.Equal((uint)((placed + 8) >> 32), run.ResultWord(4));
        Assert.Equal(unchecked((uint)(shaderBase + 20)), run.ResultWord(8));
        Assert.Equal((uint)(shaderBase >> 32), run.ResultWord(12));
        Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        run.Finish(output, nameof(LinkedCalls_FunctionReadsItsOwnProgramAddress));
    }

    // The caller reads its program address with S_GETPC_B64 after a call, as a program does to address the constants placed
    // after its code: it reads the shader base plus the instruction's offset in its own code, although the callee body linked
    // before it moved the instruction.
    [Fact]
    public void LinkedCalls_CallerReadsItsOwnProgramAddressAfterACall()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        const ulong shaderBase = 0x3_0040_0000;
        var caller = Program(MoveScalar(0, 14, 0x2000), MoveScalar(4, 15, 0), MoveScalar(8, 16, 10), MoveScalar(12, 17, 0),
            Sop1(16, "SSwappcB64", 14, Gen5Operand.Scalar(14)),
            Sop1(20, "SGetpcB64", 2, Gen5Operand.Scalar(0)),
            Vop1(24, "VMovB32", 3, Gen5Operand.Scalar(2)), Vop1(28, "VMovB32", 4, Gen5Operand.Scalar(3)),
            BufferAccess(32, "BufferStoreDwordx4", ResultRegister, dwords: 4, vectorData: 1), EndProgram(40));
        var function = Program(Vop1(0, "VMovB32", 1, Gen5Operand.Scalar(16)), Vop1(4, "VMovB32", 2, Operand(7)),
            Sop1(8, "SSetpcB64", 0, Gen5Operand.Scalar(14)));
        var linked = Gen5ShaderCallLinker.Link(caller, [new(16, 14, 16, 14, caller.Address + 20, [new(0x2000, 10, function)])]);
        var run = new Run(vulkan, linked);
        run.Dispatch(GuestBase, shaderBase: shaderBase);
        Assert.Equal(10u, run.ResultWord(0));
        Assert.Equal(7u, run.ResultWord(4));
        Assert.Equal(unchecked((uint)(shaderBase + 24)), run.ResultWord(8));
        Assert.Equal((uint)(shaderBase >> 32), run.ResultWord(12));
        Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        run.Finish(output, nameof(LinkedCalls_CallerReadsItsOwnProgramAddressAfterACall));
    }

    // A partial wave: the lanes past the dispatch's thread count do not run, and the others run a call body, with or without
    // a wave operation over the running lanes. The lanes past the thread count end before main's first block, so none
    // skips a block whose warp syncs would wait for it.
    [Theory]
    [InlineData(1u, true)]
    [InlineData(13u, true)]
    [InlineData(20u, true)]
    [InlineData(31u, true)]
    [InlineData(1u, false)]
    [InlineData(13u, false)]
    [InlineData(20u, false)]
    [InlineData(31u, false)]
    public void LinkedCalls_PartialWaveRunsTheCallBody(uint threads, bool waveOperation)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var run = new Run(vulkan, PartialWaveCall(waveOperation ? WaveCountCallBody() : LaneLocalCallBody()),
            threadCount: threads, localSize: 32);
        Assert.True(HasOutlinedBody(run.Spirv));
        Assert.True(ReturnsBeforeOutlinedCall(run.Spirv));
        run.Dispatch(GuestBase);
        for (uint lane = 0; lane < 32; lane++)
        {
            Assert.Equal(lane >= threads ? 0u : lane < 8 ? 10u : waveOperation ? 8u : 99u, run.ResultWord(lane * 4));
        }

        Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        run.Finish(output, nameof(LinkedCalls_PartialWaveRunsTheCallBody));
    }

    // A partial wave64 whose host lanes work together, two guest lanes to a host lane or the two halves of a wave meeting
    // in workgroup memory: the invocations past the thread count keep running beside the others while any invocation of
    // their host subgroup runs, their lanes out of EXEC, so a call body's branches stay uniform across the subgroup.
    // Invocations that skipped the call body's blocks left the driver's warp syncs inside them waiting, and the dispatch
    // never finished; the module is checked for the uniform flag before it is dispatched.
    [Theory]
    [InlineData(1u, true)]
    [InlineData(13u, true)]
    [InlineData(31u, true)]
    [InlineData(33u, true)]
    [InlineData(45u, true)]
    [InlineData(1u, false)]
    [InlineData(13u, false)]
    [InlineData(31u, false)]
    [InlineData(33u, false)]
    [InlineData(45u, false)]
    public void LinkedCalls_PartialWave64RunsTheCallBody(uint threads, bool pairedLanes)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        // Paired lanes run each wave64 of a two-wave group in 32 invocations (a one-wave group is emulated), an emulated
        // wave64 in 64.
        var run = new Run(vulkan, PartialWaveCall(WaveCountCallBody()), threadCount: threads, localSize: pairedLanes ? 128u : 64u,
            waveSize: 64, subgroup32: pairedLanes);
        Assert.Equal(64u, LocalSizeX(run.Spirv));
        Assert.Equal(pairedLanes, HasName(run.Spirv, "vccUpperHalf"));
        Assert.True(HasOutlinedBody(run.Spirv));
        Assert.True(HasInstruction(run.Spirv, SpirvOp.GroupNonUniformAny));
        run.Dispatch(GuestBase);
        for (uint lane = 0; lane < 64; lane++)
        {
            Assert.Equal(lane >= threads ? 0u : lane < 8 ? 10u : 8u, run.ResultWord(lane * 4));
        }

        Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        run.Finish(output, nameof(LinkedCalls_PartialWave64RunsTheCallBody));
    }

    // A partial wave64 of lane-local halves, each guest lane an invocation of its own: as in a wave32, the invocations past
    // the thread count end before main's first block.
    [Theory]
    [InlineData(1u)]
    [InlineData(13u)]
    [InlineData(31u)]
    [InlineData(33u)]
    [InlineData(45u)]
    public void LinkedCalls_PartialLaneLocalWave64RunsTheCallBody(uint threads)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var run = new Run(vulkan, PartialWaveCall(LaneLocalCallBody()), threadCount: threads, localSize: 64, waveSize: 64,
            subgroup32: true);
        Assert.Equal(64u, LocalSizeX(run.Spirv));
        Assert.True(HasOutlinedBody(run.Spirv));
        Assert.True(ReturnsBeforeOutlinedCall(run.Spirv));
        run.Dispatch(GuestBase);
        for (uint lane = 0; lane < 64; lane++)
        {
            Assert.Equal(lane >= threads ? 0u : lane < 8 ? 10u : 99u, run.ResultWord(lane * 4));
        }

        Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        run.Finish(output, nameof(LinkedCalls_PartialLaneLocalWave64RunsTheCallBody));
    }

    // A caller that calls 0x2000 with argument 10 and stores v1 at its lane's slot; two records share the function, so its
    // body is outlined.
    private static Gen5ShaderProgram PartialWaveCall(Gen5ShaderProgram function)
    {
        var caller = Program(MoveScalar(0, 14, 0x2000), MoveScalar(4, 15, 0), MoveScalar(8, 16, 10), MoveScalar(12, 17, 0),
            Sop1(16, "SSwappcB64", 14, Gen5Operand.Scalar(14)),
            Vop2(20, "VLshlrevB32", 4, Operand(2), Gen5Operand.Vector(0)),
            BufferAccess(24, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 1, offsetEnabled: true, vectorAddress: 4),
            EndProgram(32));
        return Gen5ShaderCallLinker.Link(caller,
            [new(16, 14, 16, 14, caller.Address + 20, [new(0x2000, 10, function), new(0x2000, 11, function)])]);
    }

    // The lanes below 8 keep the argument; the others take the number of lanes below 8, a count over the whole wave.
    private static Gen5ShaderProgram WaveCountCallBody() =>
        Program(Vop1(0, "VMovB32", 1, Gen5Operand.Scalar(16)),
            Vopc(4, "VCmpGtU32", Operand(8), 0),
            Sop1(8, "SBcnt1I32B64", 20, Gen5Operand.Scalar(106)),
            Vop2(12, "VCndmaskB32", 1, Gen5Operand.Scalar(20), Gen5Operand.Vector(1)),
            Sop1(16, "SSetpcB64", 0, Gen5Operand.Scalar(14)));

    // The lanes below 8 keep the argument, the others take 99.
    private static Gen5ShaderProgram LaneLocalCallBody() =>
        Program(Vop1(0, "VMovB32", 1, Gen5Operand.Scalar(16)),
            Vopc(4, "VCmpGtU32", Operand(8), 0),
            Vop2(8, "VCndmaskB32", 1, Operand(99), Gen5Operand.Vector(1)),
            Sop1(12, "SSetpcB64", 0, Gen5Operand.Scalar(14)));

    // A site finds its caller's record among several callees' records once and runs that callee; a target and argument
    // that no record holds still faults.
    [Theory]
    [InlineData(0x2000u, 10u, 110u)]
    [InlineData(0x2000u, 11u, 111u)]
    [InlineData(0x3000u, 10u, 210u)]
    [InlineData(0x3000u, 11u, 211u)]
    [InlineData(0x3000u, 12u, 0u)]
    public void LinkedCalls_SiteLookupFindsTheRecordOfEachCallee(uint address, uint argument, uint expected)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var caller = Program(MoveScalar(0, 14, address), MoveScalar(4, 15, 0), MoveScalar(8, 16, argument), MoveScalar(12, 17, 0),
            Sop1(16, "SSwappcB64", 14, Gen5Operand.Scalar(14)),
            BufferAccess(20, "BufferStoreDword", ResultRegister, vectorData: 1), EndProgram(28));
        Gen5ShaderProgram Function(uint add) => Program(
            Vop1(0, "VMovB32", 1, Gen5Operand.Scalar(16)),
            Vop2(4, "VAddU32", 1, Operand(add), Gen5Operand.Vector(1)),
            Sop1(8, "SSetpcB64", 0, Gen5Operand.Scalar(14)));
        var first = Function(100);
        var second = Function(200);
        var linked = Gen5ShaderCallLinker.Link(caller, [new(16, 14, 16, 14, 20,
            [new(0x2000, 10, first), new(0x3000, 10, second), new(0x2000, 11, first), new(0x3000, 11, second)])]);
        var run = new Run(vulkan, linked);
        run.Dispatch(GuestBase);
        Assert.Equal(expected, run.ResultWord(0));
        if (expected != 0) Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        else Assert.Equal(new uint[] { 2, (uint)run.Request.Hash, (uint)(run.Request.Hash >> 32),
            16, address, 0, (uint)ShaderStage.Compute, 1 }, run.FaultWords()[^8..]);
        run.Finish(output, nameof(LinkedCalls_SiteLookupFindsTheRecordOfEachCallee));
    }

    // A game reallocates its hit-group tables a block of records at a time. The module compares a site's argument with
    // the arguments the dispatch pushes, so a table one of whose blocks moved keeps the module and selects by the moved
    // arguments; a null argument stays absolute, and the block's old addresses fault.
    [Theory]
    [InlineData(0x2000u, 0x500010u, 0x500010u + 100)]
    [InlineData(0x3000u, 0x900000u, 0x900000u + 200)]
    [InlineData(0x3000u, 0u, 200u)]
    [InlineData(0x2000u, 0x100010u, 0u)]
    [InlineData(0x3000u, 0x500010u, 0u)]
    public void LinkedCalls_MovedTableKeepsTheModule(uint address, uint argument, uint expected)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var caller = Program(MoveScalar(0, 14, address), MoveScalar(4, 15, 0), MoveScalar(8, 16, argument), MoveScalar(12, 17, 0),
            Sop1(16, "SSwappcB64", 14, Gen5Operand.Scalar(14)),
            BufferAccess(20, "BufferStoreDword", ResultRegister, vectorData: 1), EndProgram(28));
        Gen5ShaderProgram Function(uint add) => Program(
            Vop1(0, "VMovB32", 1, Gen5Operand.Scalar(16)),
            Vop2(4, "VAddU32", 1, Operand(add), Gen5Operand.Vector(1)),
            Sop1(8, "SSetpcB64", 0, Gen5Operand.Scalar(14)));
        var first = Function(100);
        var second = Function(200);
        Gen5ShaderProgram Link(ulong block) => Gen5ShaderCallLinker.Link(caller, [new(16, 14, 16, 14, 20,
            [new(0x2000, block, first), new(0x3000, 0x900000, second), new(0x2000, block + 0x10, first), new(0x3000, 0, second)])]);
        var moved = Link(0x500000);
        Assert.Equal(Translate(Link(0x100000)), Translate(moved));
        var run = new Run(vulkan, moved);
        run.Dispatch(GuestBase);
        Assert.Equal(expected, run.ResultWord(0));
        if (expected != 0) Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        else Assert.Equal(new uint[] { 2, (uint)run.Request.Hash, (uint)(run.Request.Hash >> 32),
            16, address, 0, (uint)ShaderStage.Compute, 1 }, run.FaultWords()[^8..]);
        run.Finish(output, nameof(LinkedCalls_MovedTableKeepsTheModule));
    }

    private static IEnumerable<uint[]> Instructions(uint[] spirv)
    {
        for (var index = 5; index < spirv.Length && spirv[index] >> 16 != 0; index += (int)(spirv[index] >> 16))
        {
            yield return spirv[index..(index + (int)(spirv[index] >> 16))];
        }
    }

    private static bool HasInstruction(uint[] spirv, SpirvOp opcode) =>
        Instructions(spirv).Any(instruction => (instruction[0] & 0xFFFF) == (uint)opcode);

    // A call body's DontInline function: the only one that returns nothing.
    private static bool HasOutlinedBody(uint[] spirv)
    {
        var voidType = Instructions(spirv).Single(instruction => (instruction[0] & 0xFFFF) == (uint)SpirvOp.TypeVoid)[1];
        return Instructions(spirv).Any(instruction => (instruction[0] & 0xFFFF) == (uint)SpirvOp.Function &&
            instruction[1] == voidType && (instruction[3] & 2) != 0);
    }

    // Whether main returns before it first calls a call body's function: the lanes past the thread count end there.
    private static bool ReturnsBeforeOutlinedCall(uint[] spirv)
    {
        var voidType = Instructions(spirv).Single(instruction => (instruction[0] & 0xFFFF) == (uint)SpirvOp.TypeVoid)[1];
        var bodies = Instructions(spirv)
            .Where(instruction => (instruction[0] & 0xFFFF) == (uint)SpirvOp.Function && instruction[1] == voidType &&
                (instruction[3] & 2) != 0)
            .Select(instruction => instruction[2])
            .ToHashSet();
        var functions = 0;
        foreach (var instruction in Instructions(spirv))
        {
            var opcode = (SpirvOp)(instruction[0] & 0xFFFF);
            if (opcode == SpirvOp.Function && ++functions > 1) break;
            if (functions == 0) continue;
            if (opcode == SpirvOp.Return) return true;
            if (opcode == SpirvOp.FunctionCall && bodies.Contains(instruction[3])) return false;
        }

        return false;
    }

    private static uint LocalSizeX(uint[] spirv) =>
        Instructions(spirv).Single(instruction =>
            (instruction[0] & 0xFFFF) == (uint)SpirvOp.ExecutionMode && instruction[2] == 17)[3];

    private static bool HasName(uint[] spirv, string name) =>
        Instructions(spirv).Any(instruction => (instruction[0] & 0xFFFF) == (uint)SpirvOp.Name &&
            System.Text.Encoding.ASCII.GetString(System.Runtime.InteropServices.MemoryMarshal.AsBytes(instruction.AsSpan(2))).TrimEnd('\0') == name);

    private static byte[] Translate(Gen5ShaderProgram program)
    {
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 1, ThreadCountX = 1, ScratchDwords = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }

    [Theory]
    [InlineData(0x10000u)]
    [InlineData(0x80000000u)]
    public void SharedFlatAddressReadAtRunTime_UsesLocalStorage(uint segment)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var program = Program(
            MoveVector(0, 2, 0),
            GlobalMemory(8, "GlobalLoadDword", AddressLow, 2, 3, 3),
            MoveVector(16, 4, 0x12345678),
            GlobalMemory(24, "FlatStoreDword", 125, 2, 4, 4),
            GlobalMemory(32, "FlatLoadDword", 125, 2, 5, 5),
            BufferAccess(40, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 5),
            EndProgram(48));
        var run = new Run(vulkan, program);
        var data = new byte[16];
        WriteWord(data, 0, segment);
        run.MapPage(GuestBase, data);
        run.Dispatch(GuestBase);
        var result = run.ResultWord(0);
        var faults = run.FaultWords();
        run.Finish(output, nameof(SharedFlatAddressReadAtRunTime_UsesLocalStorage));
        Assert.All(faults, word => Assert.Equal(0u, word));
        Assert.Equal(0x12345678u, result);
    }

    [Theory]
    [InlineData(235u, 0u)]
    [InlineData(237u, 0u)]
    [InlineData(235u, 131072u)]
    [InlineData(237u, 131072u)]
    [InlineData(0x80000000u, 0u)]
    [InlineData(0x70000000u, 0u)]
    [InlineData(0x80000000u, 131072u)]
    [InlineData(0x70000000u, 131072u)]
    public void FlatApertures_UseLocalStorageAndRejectOutOfRange(uint aperture, uint offset)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var read = aperture is 235 or 0x80000000
            ? new Gen5ShaderInstruction(32, Gen5ShaderEncoding.Ds, "DsReadB32", [0u, 0u],
                [Gen5Operand.Vector(2)], [Gen5Operand.Vector(5)], new Gen5DataShareControl(0, 0, false))
            : new Gen5ShaderInstruction(32, Gen5ShaderEncoding.Flat, "ScratchLoadDword", [0u, 0u],
                [Gen5Operand.Vector(2)], [Gen5Operand.Vector(5)], new Gen5GlobalMemoryControl(1, 2, 0, 5, 125, 0, false, false, false));
        var program = Program(
            aperture < 256 ? Sop1(0, "SMovB64", 8, Gen5Operand.Source(aperture)) : MoveScalar(0, 9, aperture),
            MoveVector(4, 2, offset),
            Vop1(12, "VMovB32", 3, Gen5Operand.Scalar(9)),
            MoveVector(16, 4, 0x12345678),
            GlobalMemory(24, "FlatStoreDword", 125, 2, 4, 4, 0),
            offset == 0 ? read : GlobalMemory(32, "FlatLoadDword", 125, 2, 5, 5, 0),
            BufferAccess(40, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 5),
            EndProgram(48));
        var run = new Run(vulkan, program);
        run.Dispatch(GuestBase);
        Assert.Equal(offset == 0 ? 0x12345678u : 0u, run.ResultWord(0));
        Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        run.Finish(output, nameof(FlatApertures_UseLocalStorageAndRejectOutOfRange));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0x78000000u)]
    public void FlatSegments_DoNotAliasGlobalMemory(uint segment)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var program = Program(
            MoveVector(0, 2, (uint)GuestBase),
            MoveVector(8, 3, segment),
            MoveVector(16, 4, 0x12345678),
            GlobalMemory(24, "FlatStoreDword", 125, 2, 4, 4),
            GlobalMemory(32, "FlatLoadDword", 125, 2, 5, 5),
            BufferAccess(40, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 5),
            EndProgram(48));
        var run = new Run(vulkan, program);
        run.MapPage(GuestBase, new byte[16]);
        if (segment == 0)
        {
            Assert.Single(run.Plan.WrittenRangeSlotByHandle);
            run.Dispatch(GuestBase, (GuestBase, 16));
        }
        else
        {
            Assert.Empty(run.Plan.WrittenRangeSlotByHandle);
            run.Dispatch(GuestBase);
        }
        var expected = segment == 0 ? 0x12345678u : 0u;
        Assert.Equal(expected, run.PageWord(GuestBase, 0));
        Assert.Equal(expected, run.ResultWord(0));
        Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        // Only the global store writes guest memory.
        Assert.Equal(segment == 0, run.PageWritten(GuestBase));
        run.Finish(output, nameof(FlatSegments_DoNotAliasGlobalMemory));
    }

    [Theory]
    [InlineData("VPkAddI16", false, 0x80008000u)]
    [InlineData("VPkAddI16", true, 0x7FFF7FFFu)]
    [InlineData("VPkSubI16", false, 0x7FFE7FFEu)]
    public void PackedSignedArithmetic_HandlesBothHalves(string opcode, bool clamp, uint expected)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var program = Program(
            MoveVector(0, 3, 0),
            GlobalMemory(8, "GlobalLoadDword", AddressLow, 3, 1, 1, 0),
            new Gen5ShaderInstruction(16, Gen5ShaderEncoding.Vop3p, opcode, [0u, 0u],
                [Operand(0x7FFF7FFF), Operand(0x00010001)], [Gen5Operand.Vector(1)],
                new Gen5Vop3pControl(0, 3, 0, 0, clamp)),
            BufferAccess(24, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 1),
            EndProgram(32));
        var run = new Run(vulkan, program);
        run.MapPage(GuestBase, new byte[16]);
        run.Dispatch(GuestBase);
        Assert.Equal(expected, run.ResultWord(0));
        run.Finish(output, nameof(PackedSignedArithmetic_HandlesBothHalves));
    }

    [Fact]
    public void PageBits_MatchTheHostCache() =>
        Assert.Equal(GuestBufferCache.CachingPageBits, Gen5SpirvTranslator.DeviceAddressPageBits);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrivateFlatStores_AreIsolatedBetweenInvocations(bool explicitAperture)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var program = Program(
            explicitAperture ? MoveScalar(0, 9, 0x70000000) : Sop1(0, "SMovB64", 8, Gen5Operand.Source(237)),
            MoveVector(4, 2, 0),
            Vop1(8, "VMovB32", 3, Gen5Operand.Scalar(9)),
            Vop2(12, "VAddU32", 4, Operand(16), Gen5Operand.Vector(0)),
            GlobalMemory(16, "FlatStoreDword", 125, 2, 4, 4),
            new Gen5ShaderInstruction(24, Gen5ShaderEncoding.Flat, "ScratchLoadDword", [0u, 0u],
                [Gen5Operand.Vector(2)], [Gen5Operand.Vector(5)], new Gen5GlobalMemoryControl(1, 2, 0, 5, 125, 0, false, false, false)),
            Vop2(32, "VLshlrevB32", 2, Operand(2), Gen5Operand.Vector(0)),
            BufferAccess(36, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 5, offsetEnabled: true, vectorAddress: 2),
            EndProgram(44));
        var run = new Run(vulkan, program, threadCount: 8);
        run.Dispatch(GuestBase);
        for (uint lane = 0; lane < 8; lane++) Assert.Equal(16 + lane, run.ResultWord(lane * 4));
        run.Finish(output, nameof(PrivateFlatStores_AreIsolatedBetweenInvocations));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void WaterfallReadsTheBufferDescriptorEachLaneSelected(bool branch, bool subgroup32)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var ops = new List<Gen5ShaderInstruction>();
        uint Add(Gen5ShaderInstruction i)
        {
            var pc = (uint)ops.Count * 8;
            ops.Add(i with { Pc = pc });
            return pc;
        }
        Add(MoveVector(0, 2, 0));
        Add(GlobalMemory(0, "GlobalLoadDwordx4", AddressLow, 2, 8, 8, 0, dwords: 4));
        Add(GlobalMemory(0, "GlobalLoadDwordx4", AddressLow, 2, 12, 12, 16, dwords: 4));
        Add(Vop2(0, "VAndB32", 3, Operand(1), Gen5Operand.Vector(0)));
        Add(Vopc(0, "VCmpEqU32", Operand(0), 3));
        Add(Sop1(0, "SMovB64", 30, Gen5Operand.Scalar(126)));
        if (branch)
        {
            Add(Sop1(0, "SAndSaveexecB64", 26, Gen5Operand.Scalar(106)));
            for (uint i = 0; i < 4; i++) Add(Vop1(0, "VMovB32", 20 + i, Gen5Operand.Vector(8 + i)));
            Add(Sop2(0, "SXorB64", 126, Gen5Operand.Scalar(26), Gen5Operand.Scalar(126)));
            for (uint i = 0; i < 4; i++) Add(Vop1(0, "VMovB32", 20 + i, Gen5Operand.Vector(12 + i)));
            Add(Sop1(0, "SMovB64", 126, Gen5Operand.Scalar(30)));
        }
        else
        {
            for (uint i = 0; i < 4; i++)
                Add(Vop3(0, "VCndmaskB32", 20 + i, Gen5Operand.Vector(12 + i), Gen5Operand.Vector(8 + i), Gen5Operand.Scalar(106)));
        }

        var loop = Add(ReadFirstLane(0, 16, 20));
        for (uint i = 1; i < 4; i++) Add(ReadFirstLane(0, 16 + i, 20 + i));
        Add(Vopc(0, "VCmpEqU32", Gen5Operand.Scalar(16), 20));
        Add(Sop1(0, "SAndSaveexecB64", 28, Gen5Operand.Scalar(106)));
        Add(BufferAccess(0, "BufferLoadDword", 16, vectorData: 24));
        Add(Sop2(0, "SXorB64", 126, Gen5Operand.Scalar(28), Gen5Operand.Scalar(126)));
        var back = (uint)ops.Count * 8;
        Add(Branch(0, "SCbranchExecnz", (short)(((int)loop - (int)back - 4) / 4)));
        Add(Sop1(0, "SMovB64", 126, Gen5Operand.Scalar(30)));
        Add(Vop2(0, "VLshlrevB32", 3, Operand(2), Gen5Operand.Vector(0)));
        Add(BufferAccess(0, "BufferStoreDword", ResultRegister, vectorData: 24, offsetEnabled: true, vectorAddress: 3));
        Add(EndProgram(0));
        var run = new Run(vulkan, Program([.. ops]), 64, waveSize: 64, subgroup32: subgroup32);
        var data = new byte[96];
        for (int i = 0; i < 2; i++)
        {
            WriteWord(data, i * 16, (uint)GuestBase + 64 + (uint)i * 4);
            WriteWord(data, i * 16 + 4, (uint)(GuestBase >> 32) | 0x40000);
            WriteWord(data, i * 16 + 8, 1);
            WriteWord(data, i * 16 + 12, 0x16204);
            WriteWord(data, 64 + i * 4, i == 0 ? 31u : 97u);
        }
        run.MapPage(GuestBase, data);
        run.Dispatch(GuestBase);
        var values = run.ResultWords();
        for (var i = 0; i < 64; i++) Assert.Equal(i % 2 == 0 ? 31u : 97u, values[i]);
        run.Finish(output, nameof(WaterfallReadsTheBufferDescriptorEachLaneSelected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    public void ScalarReadOfAStoredDescriptorUsesItsNewAddress(bool buffer, bool strideFirst = false)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;

        var high = Gen5Operand.Scalar(AddressHigh);
        var stride = Operand(0x40000);
        var program = Program(
            MoveScalarRegister(0, 4, AddressLow),
            Sop2(4, "SOrB32", 5, strideFirst ? stride : high, strideFirst ? high : stride),
            MoveScalar(12, 6, 64),
            MoveScalar(16, 7, 0x16204),
            MoveVector(20, 2, (uint)GuestBase + 64),
            BufferAccess(28, "BufferStoreDword", 4, 16, vectorData: 2),
            buffer ? ScalarBufferLoad(36, 4, 8, immediateOffset: 16) : ScalarLoad(36, AddressLow, 8, immediateOffset: 16),
            MoveScalar(44, 9, 0x40000),
            MoveScalar(48, 10, 1),
            MoveScalar(52, 11, 0x16204),
            MoveVector(56, 3, 123),
            BufferAccess(60, "BufferStoreDword", 8, vectorData: 3),
            EndProgram(68));
        var run = new Run(vulkan, program);
        run.MapResult(GuestBase);
        run.Dispatch(GuestBase);
        Assert.Equal(123u, run.ResultWord(64));
        Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        run.Finish(output, nameof(ScalarReadOfAStoredDescriptorUsesItsNewAddress));
    }

    [Fact]
    public void DescriptorLoadedThroughRuntimeScalarAddress_ReadsTheBuffer()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var program = Program(
            Vop2(0, "VAddU32", 2, Operand((uint)GuestBase), Gen5Operand.Vector(0)),
            ReadFirstLane(8, 12, 2),
            MoveScalar(12, 13, (uint)(GuestBase >> 32)),
            ScalarLoad(16, 12, 16, count: 4),
            BufferAccess(24, "BufferLoadDword", 16, 0, 1, vectorData: 5),
            BufferAccess(32, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 5),
            EndProgram(40));
        var run = new Run(vulkan, program);
        Assert.True(run.Plan.Memory.Find(24)!.DeviceDescriptor);
        var data = new byte[64];
        WriteWord(data, 0, (uint)(GuestBase + 32));
        WriteWord(data, 4, (uint)(GuestBase >> 32) | 0x40000);
        WriteWord(data, 8, 4);
        WriteWord(data, 12, 0x16204);
        WriteWord(data, 32, 0x12345678);
        run.MapPage(GuestBase, data);
        run.Dispatch(GuestBase);
        var result = run.ResultWord(0);
        var faults = run.FaultWords();
        run.Finish(output, nameof(DescriptorLoadedThroughRuntimeScalarAddress_ReadsTheBuffer));
        Assert.All(faults, word => Assert.Equal(0u, word));
        Assert.Equal(0x12345678u, result);
    }

    [Theory]
    [InlineData(false, 77u, false)]
    [InlineData(true, 119u, false)]
    [InlineData(true, 111u, false)]
    [InlineData(false, 77u, true)]
    [InlineData(true, 119u, true)]
    [InlineData(true, 111u, true)]
    public void RuntimeFormattedDescriptorsRespectTheirFormatEncoding(bool split, uint format, bool linked)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var load = BufferAccess(24, "BufferLoadFormatXyzw", 16, 0, 4, vectorData: 5);
        load = load with { Control = ((Gen5BufferMemoryControl)load.Control!) with { SplitDescriptorFormat = split } };
        var program = Program(
            Vop2(0, "VAddU32", 2, Operand((uint)GuestBase), Gen5Operand.Vector(0)),
            ReadFirstLane(8, 12, 2),
            MoveScalar(12, 13, (uint)(GuestBase >> 32)),
            ScalarLoad(16, 12, 16, count: 4),
            load,
            BufferAccess(32, "BufferStoreDwordx4", ResultRegister, 0, 4, vectorData: 5),
            EndProgram(40));
        if (linked)
        {
            var caller = Program(MoveScalar(0, 14, 0x2000), MoveScalar(4, 15, 0),
                MoveScalar(8, 20, 0), MoveScalar(12, 21, 0),
                Sop1(16, "SSwappcB64", 14, Gen5Operand.Scalar(14)),
                BufferAccess(20, "BufferStoreDwordx4", ResultRegister, 0, 4, vectorData: 5), EndProgram(28));
            var callee = Program([.. program.Instructions.Take(program.Instructions.Count - 2),
                Sop1(32, "SSetpcB64", 0, Gen5Operand.Scalar(14))]);
            program = Gen5ShaderCallLinker.Link(caller,
                [new(16, 14, 20, 14, caller.Address + 20, [new(0x2000, 0, callee)])]);
        }
        var run = new Run(vulkan, program);
        Assert.Contains(run.Plan.Memory.Entries, access => access.DeviceDescriptor);
        var data = new byte[64];
        WriteWord(data, 0, (uint)(GuestBase + 32));
        WriteWord(data, 4, (uint)(GuestBase >> 32) | (16u << 16));
        WriteWord(data, 8, 1);
        WriteWord(data, 12, (format << 12) | 0xFAC);
        float[] expected = [0.25f, -2.5f, 123.75f, 1f];
        for (var i = 0; i < expected.Length; i++)
            WriteWord(data, 32 + i * 4, BitConverter.SingleToUInt32Bits(expected[i]));
        run.MapPage(GuestBase, data);
        run.Dispatch(GuestBase);
        var actual = Enumerable.Range(0, 4).Select(i => BitConverter.UInt32BitsToSingle(run.ResultWord((uint)i * 4))).ToArray();
        var faults = run.FaultWords();
        run.Finish(output, nameof(RuntimeFormattedDescriptorsRespectTheirFormatEncoding));
        Assert.All(faults, word => Assert.Equal(0u, word));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(8u, 1u)]
    [InlineData(4u, 1u)]
    [InlineData(8u, 2u)]
    [InlineData(4u, 2u)]
    public void DeviceRecordCount_ControlsIndexedStoreBounds(uint recordCount, uint iterations)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;

        var program = Program(
            MoveVector(0, OffsetRegister, 0),
            GlobalMemory(4, "GlobalLoadDword", AddressLow, OffsetRegister, 1, 1, 0),
            ReadFirstLane(12, 10, 1),
            MoveScalarRegister(16, 8, AddressLow),
            Vop2(20, "VOrB32", 2, Gen5Operand.Scalar(AddressHigh), Operand(0x40000)) with
            {
                Control = new Gen5SdwaControl(6, 0, 6, 6, false, false, 0, 0, 0, false, null),
            },
            ReadFirstLane(28, 9, 2),
            MoveScalar(32, 11, 0x16204),
            MoveScalar(36, 12, 0),
            MoveVector(40, 2, 0x12345678),
            BufferAccess(48, "BufferStoreDword", 8, 16, 1, vectorData: 2, indexEnabled: true),
            Vop2(56, "VLshlrevB32", 3, Operand(2), Gen5Operand.Vector(0)),
            BufferAccess(60, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 1,
                offsetEnabled: true, vectorAddress: 3),
            Sop2(68, "SAddU32", 12, Gen5Operand.Scalar(12), Operand(1)),
            Sopc(72, "SCmpLtU32", Gen5Operand.Scalar(12), Operand(iterations)),
            Branch(76, "SCbranchScc1", -8),
            EndProgram(80));
        var run = new Run(vulkan, program, threadCount: 8);
        // The indexed store's V# is built on the device and carries its own stride; the layout carries none.
        Assert.Equal(0u, run.Request.Bindings.BufferStrideCount);
        var data = new byte[64];
        WriteWord(data, 0, recordCount);
        run.MapPage(GuestBase, data);
        run.Dispatch(GuestBase);

        Assert.Equal(recordCount, run.ResultWord(0));
        for (uint index = 0; index < 8; index++)
        {
            Assert.Equal(index + 4 < recordCount ? 0x12345678u : 0u,
                run.PageWord(GuestBase, 16 + index * 4));
        }
        Assert.Equal(0u, run.FaultWord(GuestBase));
        run.Finish(output, nameof(DeviceRecordCount_ControlsIndexedStoreBounds));
    }

    [Fact]
    public void GlobalLoadThroughThePageTable_ReturnsTheGuestBytes()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var program = LoadProgram("GlobalLoadDword", offset: 8);
        var run = new Run(vulkan, program);
        var data = run.MapPage(GuestBase, Pattern(64));
        run.Dispatch(GuestBase);
        Assert.Equal(ReadWord(data, 8), run.ResultWord(0));
        Assert.Equal(0u, run.FaultWord(GuestBase));
        run.Finish(output, nameof(GlobalLoadThroughThePageTable_ReturnsTheGuestBytes));
    }

    [Fact]
    public void WatchedPage_ReturnsTheGuestBytesAndIsReported()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var run = new Run(vulkan, LoadProgram("GlobalLoadDword", offset: 8));
        var data = run.MapPage(GuestBase, Pattern(64), watched: true);
        run.Dispatch(GuestBase);
        Assert.Equal(ReadWord(data, 8), run.ResultWord(0));
        Assert.Equal(1u << (int)((GuestBase >> Gen5SpirvTranslator.DeviceAddressPageBits) & 31), run.FaultWord(GuestBase));
        run.Finish(output, nameof(WatchedPage_ReturnsTheGuestBytesAndIsReported));
    }

    [Fact]
    public void MissingPage_RecordsAFaultAndReadsZero()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var run = new Run(vulkan, LoadProgram("GlobalLoadDword", offset: 8));
        run.Dispatch(GuestBase);
        Assert.Equal(0u, run.ResultWord(0));
        Assert.Equal(1u << (int)((GuestBase >> Gen5SpirvTranslator.DeviceAddressPageBits) & 31), run.FaultWord(GuestBase));
        run.Finish(output, nameof(MissingPage_RecordsAFaultAndReadsZero));
    }

    // The page of a store gets its buffer only after the dispatch, so the store itself is kept for it.
    [Theory]
    [InlineData("GlobalStoreDword", 8, 0x12345678u, 8u, 0x12345678u, uint.MaxValue)]
    [InlineData("GlobalStoreByte", 9, 0x12345678u, 8u, 0x00007800u, 0x0000FF00u)]
    public void MissingPage_KeepsTheStore(string opcode, int offset, uint value, uint wordOffset, uint word, uint mask)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var run = new Run(vulkan, Program(
            MoveVector(0, OffsetRegister, 0),
            MoveVector(8, 1, value),
            GlobalMemory(16, opcode, AddressLow, OffsetRegister, 1, 1, offset),
            BufferAccess(24, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 1),
            EndProgram(32)));
        run.Dispatch(GuestBase, writtenRange: (GuestBase, PageSize));
        var address = GuestBase + wordOffset;
        Assert.Equal([1u, 0u, 0u, 0u, (uint)address, (uint)(address >> 32), word, mask], run.KeptStores(1));
        Assert.False(run.PageWritten(GuestBase));
        run.Finish(output, nameof(MissingPage_KeepsTheStore));
    }

    // Both halves of a paired wave read one address through a constant offset: every lane that runs gets the value, in its own
    // half of the register for a D16 load, the others keep theirs, and a page is reported only when some lane runs.
    [Theory]
    [InlineData("GlobalLoadShortD16Hi", 6, 1u)]
    [InlineData("GlobalLoadShortD16", 5, 1u)]
    [InlineData("GlobalLoadSbyte", 7, 1u)]
    [InlineData("GlobalLoadDword", 8, 1u)]
    [InlineData("GlobalLoadDwordx3", 12, 3u)]
    public void ALoadThatBothHalvesShare_ReachesTheLanesThatRun(string opcode, int offset, uint dwords)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;

        const uint preset = 0x11223344;
        var program = Program(
            Sop1(0, "SMovB64", 20, Gen5Operand.Scalar(126)),
            MoveVector(4, OffsetRegister, 0),
            MoveVector(12, 10, preset), MoveVector(20, 11, preset), MoveVector(28, 12, preset),
            Vop2(36, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(0)),
            // The lanes from s2 to s3 of the first wave.
            Vopc(40, "VCmpxLeU32", Gen5Operand.Scalar(2), 0),
            Vopc(44, "VCmpxGtU32", Gen5Operand.Scalar(3), 0),
            GlobalMemory(48, opcode, AddressLow, OffsetRegister, 10, 10, offset, dwords),
            Sop1(56, "SMovB64", 126, Gen5Operand.Scalar(20)),
            BufferAccess(60, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 10 + dwords - 1, offsetEnabled: true, vectorAddress: 5),
            // A read of another lane keeps the halves of the wave together.
            ReadFirstLane(68, 30, 5),
            MoveVectorFromScalar(72, 6, 30),
            BufferAccess(76, "BufferStoreDword", ResultRegister, (int)ResultBytes - 4, 1, vectorData: 5, offsetEnabled: true, vectorAddress: 6),
            EndProgram(84));
        foreach (var (first, end) in new[] { (0u, 64u), (3u, 20u), (40u, 64u), (20u, 40u), (64u, 64u) })
        {
            foreach (var mapped in new[] { true, false })
            {
                var run = new Run(vulkan, program, threadCount: 128, waveSize: 64, subgroup32: true);
                Assert.True(HasName(run.Spirv, "execUpperHalf"));
                var page = Pattern(64);
                if (mapped) run.MapPage(GuestBase, page);
                run.Dispatch(GuestBase, lanes: (first, end));
                var raw = mapped ? ReadWord(page, offset + 4 * ((int)dwords - 1)) : 0;
                var loaded = opcode switch
                {
                    "GlobalLoadShortD16Hi" => raw << 16 | (preset & 0xFFFF),
                    "GlobalLoadShortD16" => (raw & 0xFFFF) | (preset & 0xFFFF0000),
                    "GlobalLoadSbyte" => (uint)(sbyte)raw,
                    _ => raw,
                };
                for (uint lane = 0; lane < 63; lane++)
                    Assert.Equal(lane >= first && lane < end ? loaded : preset, run.ResultWord(lane * 4));
                Assert.Equal(!mapped && first < end, run.FaultWord(GuestBase) != 0);
                run.Finish(output, nameof(ALoadThatBothHalvesShare_ReachesTheLanesThatRun));
            }
        }
    }

    // The address register of a lane that does not run can name any page. A load through a V# from memory asks EXEC first.
    [Theory]
    [InlineData("BufferLoadDwordx4", 4u)]
    [InlineData("BufferLoadFormatXyzw", 4u)]
    [InlineData("BufferLoadFormatX", 1u)]
    [InlineData("BufferLoadUbyte", 1u)]
    public void ALaneThatDoesNotRun_ReportsNoPageOfARunTimeBuffer(string opcode, uint dwords)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;

        var run = new Run(vulkan, Program(
            Vop2(0, "VAddU32", 2, Operand((uint)GuestBase), Gen5Operand.Vector(0)),
            ReadFirstLane(4, 12, 2),
            MoveScalar(8, 13, (uint)(GuestBase >> 32)),
            ScalarLoad(12, 12, 20, count: 4),
            Sop1(20, "SMovB64", 24, Gen5Operand.Scalar(126)),
            // Lanes from 24 on hold an offset in the next page, which has no buffer, and do not run.
            MoveVector(24, 7, 64),
            Vopc(32, "VCmpGtU32", Operand(24), 0),
            Vop2(40, "VCndmaskB32", 6, Operand((uint)PageSize), Gen5Operand.Vector(7)),
            Vopc(48, "VCmpxGtU32", Operand(24), 0),
            BufferAccess(60, opcode, 20, dwords: dwords, vectorData: 8, offsetEnabled: true, vectorAddress: 6),
            Sop1(68, "SMovB64", 126, Gen5Operand.Scalar(24)),
            Vop2(72, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(0)),
            BufferAccess(76, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 8, offsetEnabled: true, vectorAddress: 5),
            EndProgram(84)), threadCount: 128, waveSize: 64, subgroup32: true);
        Assert.True(HasName(run.Spirv, "execUpperHalf"));
        var page = Pattern(256);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(0), (uint)GuestBase);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(4), (uint)(GuestBase >> 32));
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(8), (uint)PageSize * 2);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(12), 0xFACu | (75u << 12));
        run.MapPage(GuestBase, page);
        run.Dispatch(GuestBase);
        var expected = opcode == "BufferLoadUbyte" ? page[64] : ReadWord(page, 64);
        for (uint lane = 0; lane < 24; lane++) Assert.Equal(expected, run.ResultWord(lane * 4));
        Assert.Equal(0u, run.FaultWord(GuestBase + PageSize));
        run.Finish(output, nameof(ALaneThatDoesNotRun_ReportsNoPageOfARunTimeBuffer));
    }

    // A D16 load through a V# from memory fills one half of its register. The other stays in the lanes that run, past the end
    // of the buffer too, and in the others, whether later code reads the whole register or only that half.
    [Theory]
    [InlineData("BufferLoadShortD16Hi", 64, 0x5678u)]
    [InlineData("BufferLoadShortD16", 64, 0x5678u)]
    [InlineData("BufferLoadUbyteD16Hi", 65, 0x56u)]
    [InlineData("BufferLoadSbyteD16", 66, 0xFF84u)]
    [InlineData("BufferLoadShortD16Hi", 128, 0u)]
    [InlineData("BufferLoadShortD16", 128, 0u)]
    public void AHalfLoadThroughARunTimeBuffer_KeepsTheOtherHalfInEveryLane(string opcode, int offset, uint loaded)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;

        const uint preset = 0x3C003C00;
        var high = opcode.EndsWith("Hi", StringComparison.Ordinal);
        foreach (var whole in new[] { true, false })
        {
            var run = new Run(vulkan, Program(
                Vop2(0, "VAddU32", 2, Operand((uint)GuestBase), Gen5Operand.Vector(0)),
                ReadFirstLane(4, 12, 2),
                MoveScalar(8, 13, (uint)(GuestBase >> 32)),
                ScalarLoad(12, 12, 20, count: 4),
                MoveVector(20, 8, preset),
                Vop2(28, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(0)),
                Sop1(36, "SMovB32", 24, Gen5Operand.Scalar(126)),
                Vopc(40, "VCmpxGtU32", Operand(8), 0),
                BufferAccess(48, opcode, 20, offset, vectorData: 8),
                Sop1(56, "SMovB32", 126, Gen5Operand.Scalar(24)),
                Vop1(60, "VMovB32", 10, Gen5Operand.Vector(8)) with
                {
                    Control = whole ? null : new Gen5SdwaControl(6, 0, high ? 4u : 5u, 6, false, false, 0, 0, 0, false, null),
                },
                BufferAccess(68, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 10, offsetEnabled: true, vectorAddress: 5),
                EndProgram(76)), threadCount: 32);
            Assert.True(Assert.Single(run.Plan.Memory.Entries, access => access.Opcode == opcode).DeviceDescriptor);
            var page = new byte[256];
            WriteWord(page, 0, (uint)GuestBase);
            WriteWord(page, 4, (uint)(GuestBase >> 32));
            WriteWord(page, 8, 128);
            WriteWord(page, 12, 0xFACu | (75u << 12));
            WriteWord(page, 64, 0x12845678);
            WriteWord(page, 128, 0x11111111);
            run.MapPage(GuestBase, page);
            run.Dispatch(GuestBase);
            for (uint lane = 0; lane < 32; lane++)
            {
                var value = lane >= 8 ? preset : high ? loaded << 16 | (preset & 0xFFFF) : loaded | (preset & 0xFFFF0000);
                Assert.Equal(whole ? value : 0x3C00u, run.ResultWord(lane * 4));
            }

            run.Finish(output, nameof(AHalfLoadThroughARunTimeBuffer_KeepsTheOtherHalfInEveryLane));
        }
    }

    // Lanes that store neighbouring bytes and shorts, half of them what is there already: every element arrives, the bytes
    // around them stay and the page is marked. Shorts at odd addresses lie in two dwords, the last one in two pages.
    [Theory]
    [InlineData("GlobalStoreByte", 1, 9u)]
    [InlineData("GlobalStoreByte", 1, 512u)]
    [InlineData("GlobalStoreShort", 2, 8u)]
    [InlineData("GlobalStoreShort", 2, 511u)]
    [InlineData("GlobalStoreShort", 2, (uint)PageSize - 63)]
    public void NeighbouringSubwordStores_AllArrive(string opcode, int bytes, uint start)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;

        const int lanes = 32;
        var run = new Run(vulkan, Program(
            Vop2(0, "VMulU32U24", OffsetRegister, Operand((uint)bytes), Gen5Operand.Vector(0)),
            Vop2(8, "VMulU32U24", 1, Operand(0x1357), Gen5Operand.Vector(0)),
            GlobalMemory(16, opcode, AddressLow, OffsetRegister, 1, 1),
            BufferAccess(24, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 1),
            EndProgram(32)), threadCount: lanes);
        var before = Pattern((int)(2 * PageSize), seed: 5);
        var expected = (byte[])before.Clone();
        for (var lane = 0; lane < lanes; lane++)
        {
            for (var part = 0; part < bytes; part++)
            {
                var at = (int)start + lane * bytes + part;
                expected[at] = (byte)((uint)lane * 0x1357 >> (8 * part));
                if (lane % 2 == 0) before[at] = expected[at];
            }
        }

        run.MapPage(GuestBase, before[..(int)PageSize]);
        run.MapPage(GuestBase + PageSize, before[(int)PageSize..]);
        run.Dispatch(GuestBase + start, writtenRange: (GuestBase, 2 * PageSize));
        Assert.Equal(expected[..(int)PageSize], run.PageBytes(GuestBase));
        Assert.Equal(expected[(int)PageSize..], run.PageBytes(GuestBase + PageSize));
        Assert.True(run.PageWritten(GuestBase));
        Assert.Equal(start + (uint)(lanes * bytes) > PageSize, run.PageWritten(GuestBase + PageSize));
        run.Finish(output, nameof(NeighbouringSubwordStores_AllArrive));
    }

    // All lanes store one byte: the same value, over another one and over itself. The page is marked either way.
    [Theory]
    [InlineData(0xA5, 1)]
    [InlineData(1, 1)]
    public void OneByteFromEveryLane_ArrivesOnce(byte before, byte value)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;

        var run = new Run(vulkan, Program(
            MoveVector(0, OffsetRegister, 6),
            MoveVector(8, 1, value),
            GlobalMemory(16, "GlobalStoreByte", AddressLow, OffsetRegister, 1, 1),
            BufferAccess(24, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 1),
            EndProgram(32)), threadCount: 64, waveSize: 64, subgroup32: true);
        var page = Pattern((int)PageSize, seed: 6);
        page[6] = before;
        run.MapPage(GuestBase, page);
        run.Dispatch(GuestBase, writtenRange: (GuestBase, PageSize));
        page[6] = value;
        Assert.Equal(page, run.PageBytes(GuestBase));
        Assert.True(run.PageWritten(GuestBase));

        // The compare-exchange lies behind the loop's first exit, which a word that holds the value takes.
        var opcodes = new List<SpirvOp>();
        for (var word = 5; word < run.Spirv.Length; word += (int)(run.Spirv[word] >> 16)) opcodes.Add((SpirvOp)(run.Spirv[word] & 0xFFFF));
        var exchange = opcodes.IndexOf(SpirvOp.AtomicCompareExchange);
        Assert.True(exchange > 0);
        Assert.True(opcodes.LastIndexOf(SpirvOp.LoopMerge, exchange) > opcodes.LastIndexOf(SpirvOp.Phi, exchange));
        run.Finish(output, nameof(OneByteFromEveryLane_ArrivesOnce));
    }

    [Fact]
    public void MissingPagesSharingOneBitmapWord_AllRecordFaults()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        // Each lane loads from its own page; the 32 pages share one fault word.
        var program = Program(
            Vop2(0, "VLshlrevB32", OffsetRegister, Operand(Gen5SpirvTranslator.DeviceAddressPageBits), Gen5Operand.Vector(0)),
            GlobalMemory(4, "GlobalLoadDword", AddressLow, OffsetRegister, 1, 1),
            Vop2(12, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(0)),
            BufferAccess(16, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 1, offsetEnabled: true, vectorAddress: 5),
            EndProgram(24));
        var run = new Run(vulkan, program, threadCount: 32);
        run.Dispatch(GuestBase);
        Assert.Equal(uint.MaxValue, run.FaultWord(GuestBase));
        for (uint lane = 0; lane < 32; lane++)
        {
            Assert.Equal(0u, run.ResultWord(lane * 4));
        }

        run.Finish(output, nameof(MissingPagesSharingOneBitmapWord_AllRecordFaults));
    }

    [Fact]
    public void AddressAboveTheTable_ReadsZeroWithoutTouchingEitherBuffer()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var run = new Run(vulkan, LoadProgram("GlobalLoadDword", offset: 0));
        run.Dispatch(0x0000_1000_0000_0000);
        Assert.Equal(0u, run.ResultWord(0));
        Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        run.Finish(output, nameof(AddressAboveTheTable_ReadsZeroWithoutTouchingEitherBuffer));
    }

    [Fact]
    public void LoadCrossingAPageBoundary_ResolvesBothPages()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var program = LoadProgram("GlobalLoadUshort", offset: (int)PageSize - 1);
        var run = new Run(vulkan, program);
        var first = run.MapPage(GuestBase, Pattern((int)PageSize, seed: 1));
        var second = run.MapPage(GuestBase + PageSize, Pattern(64, seed: 2));
        run.Dispatch(GuestBase);
        Assert.Equal((uint)(first[PageSize - 1] | (second[0] << 8)), run.ResultWord(0));

        var missingSecond = new Run(vulkan, program);
        var only = missingSecond.MapPage(GuestBase, Pattern((int)PageSize, seed: 3));
        missingSecond.Dispatch(GuestBase);
        Assert.Equal((uint)only[PageSize - 1], missingSecond.ResultWord(0));
        Assert.NotEqual(0u, missingSecond.FaultWord(GuestBase + PageSize));
        run.Finish(output, nameof(LoadCrossingAPageBoundary_ResolvesBothPages));
        missingSecond.Finish(output, nameof(LoadCrossingAPageBoundary_ResolvesBothPages));
    }

    [Fact]
    public void MisalignedSubwordLoads_MergeTwoDwords()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var run = new Run(vulkan, LoadProgram("GlobalLoadUshort", offset: 3));
        var data = run.MapPage(GuestBase, Pattern(64));
        run.Dispatch(GuestBase);
        Assert.Equal((uint)(data[3] | (data[4] << 8)), run.ResultWord(0));
        run.Finish(output, nameof(MisalignedSubwordLoads_MergeTwoDwords));
    }

    [Fact]
    public void GpuComputedAddress_LoadsThroughThePageTable()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        // The full address pair is per lane: base + lane * 4 with a carried high dword.
        var program = Program(
            Vop2(0, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(0)),
            Vop2(4, "VAddCoU32", 6, Gen5Operand.Scalar(AddressLow), Gen5Operand.Vector(5)),
            Vop2(8, "VAddCoCiU32", 7, Gen5Operand.Scalar(AddressHigh), Operand(0)),
            GlobalMemory(12, "GlobalLoadDword", NullOperand, 6, 1, 1),
            BufferAccess(20, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 1, offsetEnabled: true, vectorAddress: 5),
            EndProgram(28));
        var run = new Run(vulkan, program, threadCount: 8);
        Assert.Contains(run.Plan.DeviceAddressRanges, range => !range.Plannable);
        var data = run.MapPage(GuestBase, Pattern(64));
        run.Dispatch(GuestBase);
        for (uint lane = 0; lane < 8; lane++)
        {
            Assert.Equal(ReadWord(data, (int)lane * 4), run.ResultWord(lane * 4));
        }

        run.Finish(output, nameof(GpuComputedAddress_LoadsThroughThePageTable));
    }

    [Fact]
    public void GlobalStoreThroughThePageTable_Lands()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var run = new Run(vulkan, StoreProgram("GlobalStoreDword", offset: 8, value: 0xCAFE_F00D));
        Assert.Single(run.Plan.WrittenRangeSlotByHandle);
        run.MapPage(GuestBase, new byte[64]);
        run.Dispatch(GuestBase, writtenRange: (GuestBase, 64));
        Assert.Equal(0xCAFE_F00Du, run.PageWord(GuestBase, 8));
        run.Finish(output, nameof(GlobalStoreThroughThePageTable_Lands));
    }

    // One subgroup marks a page once for the lanes that share it, so lanes storing to other pages than the first lane's
    // must still mark theirs: lane n stores to page n % 4.
    [Fact]
    public void StoresOfOneSubgroupToSeveralPages_MarkEveryPage()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var program = Program(
            Vop2(0, "VAndB32", 4, Operand(3), Gen5Operand.Vector(0)),
            Vop2(4, "VLshlrevB32", OffsetRegister, Operand(Gen5SpirvTranslator.DeviceAddressPageBits), Gen5Operand.Vector(4)),
            MoveVector(8, 1, 0xCAFE_F00D),
            GlobalMemory(16, "GlobalStoreDword", AddressLow, OffsetRegister, 1, 1, 8),
            EndProgram(24));
        var run = new Run(vulkan, program, threadCount: 32);
        for (ulong page = 0; page < 4; page++)
        {
            run.MapPage(GuestBase + page * PageSize, new byte[64]);
        }

        run.Dispatch(GuestBase, writtenRange: (GuestBase, 4 * PageSize));
        for (ulong page = 0; page < 4; page++)
        {
            Assert.Equal(0xCAFE_F00Du, run.PageWord(GuestBase + page * PageSize, 8));
            Assert.True(run.PageWritten(GuestBase + page * PageSize));
        }

        run.Finish(output, nameof(StoresOfOneSubgroupToSeveralPages_MarkEveryPage));
    }

    [Fact]
    public void AtomicThroughThePageTable_ReturnsTheOldValue()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var run = new Run(vulkan, AtomicProgram(offset: 4, value: 5));
        var initial = new byte[64];
        WriteWord(initial, 4, 100);
        run.MapPage(GuestBase, initial);
        run.Dispatch(GuestBase, writtenRange: (GuestBase, 64));
        Assert.Equal(100u, run.ResultWord(0));
        Assert.Equal(105u, run.PageWord(GuestBase, 4));
        run.Finish(output, nameof(AtomicThroughThePageTable_ReturnsTheOldValue));
    }

    [Fact]
    public void OutOfRangeWrite_IsSkippedWhenTheNeighbouringPageIsMapped()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var run = new Run(vulkan, StoreProgram("GlobalStoreDword", offset: (int)PageSize, value: 0xDEAD_BEEF));
        run.MapPage(GuestBase, new byte[64]);
        var neighbour = run.MapPage(GuestBase + PageSize, Pattern(64, seed: 7));
        run.Dispatch(GuestBase, writtenRange: (GuestBase, PageSize));
        Assert.Equal(ReadWord(neighbour, 0), run.PageWord(GuestBase + PageSize, 0));
        run.Finish(output, nameof(OutOfRangeWrite_IsSkippedWhenTheNeighbouringPageIsMapped));
    }

    [Fact]
    public void SkippedAtomic_LeavesTheDestinationRegisterUnchanged()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var run = new Run(vulkan, AtomicProgram(offset: 64, value: 5, preset: 0x1234));
        var initial = new byte[128];
        WriteWord(initial, 64, 100);
        run.MapPage(GuestBase, initial);
        run.Dispatch(GuestBase, writtenRange: (GuestBase, 64));
        Assert.Equal(0x1234u, run.ResultWord(0));
        Assert.Equal(100u, run.PageWord(GuestBase, 64));
        run.Finish(output, nameof(SkippedAtomic_LeavesTheDestinationRegisterUnchanged));
    }

    [Theory]
    [InlineData("GlobalStoreDword", 60, 64ul, true)]
    [InlineData("GlobalStoreDword", 0, 4ul, true)]
    [InlineData("GlobalStoreDwordx2", 0, 4ul, false)]
    [InlineData("GlobalStoreDwordx2", 60, 64ul, false)]
    public void WrittenRangeBounds_AdmitOnlyWritesInsideTheRange(string opcode, int offset, ulong rangeSize, bool lands)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        var run = new Run(vulkan, StoreProgram(opcode, offset, value: 0x5A5A_0001));
        run.MapPage(GuestBase, new byte[128]);
        run.Dispatch(GuestBase, writtenRange: (GuestBase, rangeSize));
        Assert.Equal(lands ? 0x5A5A_0001u : 0u, run.PageWord(GuestBase, (ulong)offset));
        if (opcode.EndsWith("x2", StringComparison.Ordinal))
        {
            Assert.Equal(lands ? 0x5A5A_0002u : 0u, run.PageWord(GuestBase, (ulong)offset + 4));
        }

        run.Finish(output, nameof(WrittenRangeBounds_AdmitOnlyWritesInsideTheRange));
    }

    [Fact]
    public void WriteAddressNearTheTopOfTheLowSpace_DoesNotWrap()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        // A 32-bit sum of base and offset would wrap to a small address; the 64-bit check does not.
        const ulong topBase = 0xFFFF_FFF0;
        var skipped = new Run(vulkan, StoreProgram("GlobalStoreDwordx2", offset: 12, value: 0x7777_0001), tableEntries: (topBase >> Gen5SpirvTranslator.DeviceAddressPageBits) + 1);
        skipped.MapPage(topBase & ~(PageSize - 1), new byte[(int)PageSize]);
        skipped.Dispatch(topBase, writtenRange: (topBase, 16));
        Assert.Equal(0u, skipped.PageWord(topBase, 12));

        var lands = new Run(vulkan, StoreProgram("GlobalStoreDword", offset: 12, value: 0x7777_0001), tableEntries: (topBase >> Gen5SpirvTranslator.DeviceAddressPageBits) + 1);
        lands.MapPage(topBase & ~(PageSize - 1), new byte[(int)PageSize]);
        lands.Dispatch(topBase, writtenRange: (topBase, 16));
        Assert.Equal(0x7777_0001u, lands.PageWord(topBase, 12));
        skipped.Finish(output, nameof(WriteAddressNearTheTopOfTheLowSpace_DoesNotWrap));
        lands.Finish(output, nameof(WriteAddressNearTheTopOfTheLowSpace_DoesNotWrap));
    }

    [Fact]
    public void LaneSelectedBufferAddress_UsesBothHalvesAndChecksBounds()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        const uint payload = 0xaabbccdd;
        var target = GuestBase + PageSize;
        var program = Program(
            MoveVector(0, OffsetRegister, 0),
            GlobalMemory(8, "GlobalLoadDwordx2", AddressLow, OffsetRegister, 20, 20, dwords: 2),
            ReadFirstLane(16, 8, 20),
            ReadFirstLane(20, 9, 21),
            Sop2(24, "SOrB32", 9, Gen5Operand.Scalar(9), Operand(4u << 16)),
            MoveScalar(28, 10, 1),
            MoveScalar(32, 11, 0x16204),
            MoveVector(36, 22, payload),
            BufferAccess(44, "BufferStoreDword", 8, vectorData: 22),
            BufferAccess(52, "BufferStoreDword", 8, 4, vectorData: 22),
            BufferAccess(60, "BufferLoadDword", 8, vectorData: 23),
            BufferAccess(68, "BufferStoreDword", ResultRegister, vectorData: 23),
            EndProgram(76));
        var source = new byte[PageSize];
        WriteWord(source, 0, (uint)target);
        WriteWord(source, 4, (uint)(target >> 32));
        var run = new Run(vulkan, program);
        Assert.True(run.Plan.Memory.Find(44)!.DeviceDescriptor);
        Assert.False(run.Plan.DeviceAddressReadsBounded);
        run.MapPage(GuestBase, source);
        run.MapPage(target, new byte[PageSize]);
        run.Dispatch(GuestBase);
        Assert.Equal(payload, run.ResultWord(0));
        Assert.Equal(payload, run.PageWord(target, 0));
        Assert.Equal(0u, run.PageWord(target, 4));
        Assert.All(run.FaultWords(), value => Assert.Equal(0u, value));
        // The store through the lane-selected address marks its page; the page it read the address from stays unmarked.
        Assert.True(run.PageWritten(target));
        Assert.False(run.PageWritten(GuestBase));
        run.Finish(output, nameof(LaneSelectedBufferAddress_UsesBothHalvesAndChecksBounds));
    }

    // ---- programs ----

    // v3 = 0; v1 = load(s[0:1] + v3 + offset); result[0] = v1.
    private static Gen5ShaderProgram LoadProgram(string opcode, int offset) => Program(
        MoveVector(0, OffsetRegister, 0),
        GlobalMemory(4, opcode, AddressLow, OffsetRegister, 1, 1, offset),
        BufferAccess(12, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 1),
        EndProgram(20));

    // v3 = 0; v1 (and v2) = value (+1); store to s[0:1] + v3 + offset.
    private static Gen5ShaderProgram StoreProgram(string opcode, int offset, uint value)
    {
        var dwords = opcode.EndsWith("x2", StringComparison.Ordinal) ? 2u : 1u;
        return Program(
            MoveVector(0, OffsetRegister, 0),
            MoveVector(8, 1, value),
            MoveVector(16, 2, value + 1),
            GlobalMemory(24, opcode, AddressLow, OffsetRegister, 1, 1, offset, dwords),
            EndProgram(32));
    }

    // v3 = 0; v2 = value; v1 = preset; v1 = atomic_add(s[0:1] + offset, v2) glc; result[0] = v1.
    private static Gen5ShaderProgram AtomicProgram(int offset, uint value, uint preset = 0) => Program(
        MoveVector(0, OffsetRegister, 0),
        MoveVector(8, 2, value),
        MoveVector(16, 1, preset),
        GlobalMemory(24, "GlobalAtomicAdd", AddressLow, OffsetRegister, 1, 2, offset, glc: true),
        BufferAccess(32, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 1),
        EndProgram(40));

    // AMD's GPURT builds BVH T#s with a base of zero and node pointers that hold the whole node address
    // (CalculateRawBvh64NodePointer); the type field of the T# (8) marks it a BVH. A null T# holds no BVH: nothing is read,
    // and every result dword is invalid.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RayIntersect_ABvhBasedAtZero_ReadsTheNodeItsPointerAddresses(bool typed)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        const uint NodeOffset = 0x40;
        const uint TriangleId = 0x04030201;
        const float Depth = 10f;
        (float X, float Y)[] vertices = [(0, 0), (4, 0), (0, 4)];
        var node = new byte[(int)PageSize];
        for (var vertex = 0; vertex < vertices.Length; vertex++)
        {
            WriteWord(node, (int)NodeOffset + vertex * 12, BitConverter.SingleToUInt32Bits(vertices[vertex].X));
            WriteWord(node, (int)NodeOffset + vertex * 12 + 4, BitConverter.SingleToUInt32Bits(vertices[vertex].Y));
            WriteWord(node, (int)NodeOffset + vertex * 12 + 8, BitConverter.SingleToUInt32Bits(Depth));
        }

        WriteWord(node, (int)NodeOffset + 60, TriangleId);
        // The ray starts under the middle of the triangle and runs along +z: extent, origin, direction, inverse direction.
        float[] ray = [1000f, 4f / 3, 4f / 3, 0f, 0f, 0f, 1f, float.PositiveInfinity, float.PositiveInfinity, 1f];
        // The first load only makes the program one that reads through the page table, as every traversal does.
        var instructions = new List<Gen5ShaderInstruction>
        {
            MoveVector(0, OffsetRegister, 0),
            GlobalMemory(8, "GlobalLoadDword", AddressLow, OffsetRegister, 20, 20),
            MoveVector(16, 0, typed ? (uint)((GuestBase + NodeOffset) >> 3) : 0),
        };
        for (var index = 0; index < ray.Length; index++)
        {
            instructions.Add(MoveVector((uint)(24 + index * 8), (uint)(1 + index), BitConverter.SingleToUInt32Bits(ray[index])));
        }

        // A base of zero, then every node index valid and the type in bits [127:124]; or a T# of zeros.
        instructions.Add(MoveScalar(104, 8, 0));
        instructions.Add(MoveScalar(112, 9, 0));
        instructions.Add(MoveScalar(120, 10, typed ? uint.MaxValue : 0));
        instructions.Add(MoveScalar(128, 11, typed ? 0x8000_03FFu : 0));
        instructions.Add(RayIntersect(136));
        instructions.Add(MoveVector(144, 11, 0));
        instructions.Add(BufferAccess(152, "BufferStoreDwordx4", ResultRegister, 0, 4, vectorData: 12, offsetEnabled: true, vectorAddress: 11));
        instructions.Add(EndProgram(160));
        var run = new Run(vulkan, Program([.. instructions]));
        run.MapPage(GuestBase, node);
        run.Dispatch(GuestBase);
        if (typed)
        {
            Assert.Equal(1u, run.ResultWord(12));
            Assert.Equal(TriangleId, run.ResultWord(8));
            Assert.Equal(Depth, BitConverter.UInt32BitsToSingle(run.ResultWord(0)) / BitConverter.UInt32BitsToSingle(run.ResultWord(4)), 3);
        }
        else
        {
            foreach (var offset in new uint[] { 0, 4, 8, 12 })
            {
                Assert.Equal(uint.MaxValue, run.ResultWord(offset));
            }
        }

        run.Finish(output, nameof(RayIntersect_ABvhBasedAtZero_ReadsTheNodeItsPointerAddresses));
    }

    // A float32 box node takes two 64-byte units. In the last unit of a page its second unit, with the bounds of
    // children 2 and 3, is on the next page, which can be another buffer; each unit is resolved on its own. With
    // either page missing the node is not tested: every result dword is invalid.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RayIntersect_AFloat32BoxAcrossTwoPages_ReadsEachUnitFromItsPage(bool firstPageMapped, bool secondPageMapped)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true))
        {
            return;
        }

        const ulong NodeAddress = GuestBase + PageSize - 64;
        uint[] children = [0x1000, 0x2000, 0x3000, 0x4000];
        // Child bounds as min xyz, max xyz. Children 0 and 2 contain the ray, 2 nearer; 1 and 3 lie beside it.
        float[][] bounds =
        [
            [0, 0, 5, 2, 2, 6],
            [5, 5, 5, 6, 6, 6],
            [0, 0, 2, 2, 2, 3],
            [5, 5, 2, 6, 6, 3],
        ];
        var first = new byte[(int)PageSize];
        var second = new byte[(int)PageSize];
        void WriteNodeWord(uint dword, uint value)
        {
            var offset = (int)(PageSize - 64) + (int)dword * 4;
            if (offset < (int)PageSize)
                WriteWord(first, offset, value);
            else
                WriteWord(second, offset - (int)PageSize, value);
        }

        for (var child = 0u; child < 4; child++)
        {
            WriteNodeWord(child, children[child]);
            for (var bound = 0u; bound < 6; bound++)
                WriteNodeWord(4 + child * 6 + bound, BitConverter.SingleToUInt32Bits(bounds[child][bound]));
        }

        // The ray starts at (1, 1, -10) and runs along +z: extent, origin, direction, inverse direction. The inverse
        // direction's 1e30 stands in for an axis-parallel ray's infinity: this harness compiles without the
        // SignedZeroInfNanPreserve mode the game enables, so the driver need not keep an infinity.
        float[] ray = [1000f, 1f, 1f, -10f, 0f, 0f, 1f, 1e30f, 1e30f, 1f];
        var instructions = new List<Gen5ShaderInstruction>
        {
            MoveVector(0, OffsetRegister, 0),
            GlobalMemory(8, "GlobalLoadDword", AddressLow, OffsetRegister, 20, 20),
            MoveVector(16, 0, (uint)(NodeAddress >> 3) | 5),
        };
        for (var index = 0; index < ray.Length; index++)
        {
            instructions.Add(MoveVector((uint)(24 + index * 8), (uint)(1 + index), BitConverter.SingleToUInt32Bits(ray[index])));
        }

        // A base of zero with box sorting, every node index valid and the BVH type in bits [127:124].
        instructions.Add(MoveScalar(104, 8, 0));
        instructions.Add(MoveScalar(112, 9, 0x8000_0000));
        instructions.Add(MoveScalar(120, 10, uint.MaxValue));
        instructions.Add(MoveScalar(128, 11, 0x8000_03FFu));
        instructions.Add(RayIntersect(136));
        instructions.Add(MoveVector(144, 11, 0));
        instructions.Add(BufferAccess(152, "BufferStoreDwordx4", ResultRegister, 0, 4, vectorData: 12, offsetEnabled: true, vectorAddress: 11));
        instructions.Add(EndProgram(160));
        var run = new Run(vulkan, Program([.. instructions]));
        if (firstPageMapped)
        {
            run.MapPage(GuestBase, first);
        }

        if (secondPageMapped)
        {
            run.MapPage(GuestBase + PageSize, second);
        }

        run.Dispatch(GuestBase);
        uint[] expected = firstPageMapped && secondPageMapped
            ? [children[2], children[0], uint.MaxValue, uint.MaxValue]
            : [uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue];
        for (var index = 0u; index < 4; index++)
        {
            Assert.Equal(expected[index], run.ResultWord(index * 4));
        }

        run.Finish(output, nameof(RayIntersect_AFloat32BoxAcrossTwoPages_ReadsEachUnitFromItsPage));
    }

    // IMAGE_BVH_INTERSECT_RAY v[12:15], v[0:10], s[8:11].
    private static Gen5ShaderInstruction RayIntersect(uint pc, bool wide = false)
    {
        const ulong Address = 0x1_0000_0000;
        var memory = new FakeCpuMemory(Address, 0x1000);
        Gen5ShaderAtomicDecodeTests.WriteProgram(memory, Address, [wide ? 0xF19C0F01u : 0xF1980F01u, 0x00020C00]);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(new CpuContext(memory, Generation.Gen5), Address, out var program, out var error), error);
        return program.Instructions[0] with { Pc = pc };
    }

    private static byte[] Pattern(int length, uint seed = 5) => ImageTestHarness.Pattern(length, seed);

    private static uint ReadWord(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));

    private static void WriteWord(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);

    // One compiled program with its harness, page table, fault buffer and result buffer.
    private sealed class Run
    {
        private readonly ImageTestHarness _harness;
        private readonly LayoutComputeRunner _runner;
        private readonly GpuBuffer _result;
        private readonly GpuBuffer _fault;
        private readonly Dictionary<ulong, GpuBuffer> _pages = [];
        private readonly ulong _tableEntries;
        private readonly ulong[] _callArguments;
        private readonly ulong[] _callTargets;
        private GpuBuffer? _pageTable;
        private readonly HashSet<ulong> _watched = [];

        public Run(HeadlessVulkan vulkan, Gen5ShaderProgram program, uint threadCount = 1, ulong tableEntries = TableEntries,
            uint localSize = 0, uint waveSize = 32, bool subgroup32 = false, bool preserveFloat = false)
        {
            var (plan, resources, layout) = Prepare(program);
            Plan = plan;
            Request = new ShaderCompileRequest(plan, resources, layout)
            {
                LocalSizeX = localSize == 0 ? threadCount : localSize, ThreadCountX = threadCount, ScratchDwords = 32,
                WaveSize = waveSize, HostComputeSubgroup32 = subgroup32, ShaderSignedZeroInfNanPreserveFloat32Supported = preserveFloat,
                ShaderRoundingModeRteFloat32Supported = preserveFloat && vulkan.ShaderRoundingModeRteFloat32,
            };
            Assert.True(resources.Info.UsesDeviceAddresses);
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(Request, out var shader, out var error), error);
            Spirv = new uint[shader.Spirv.Length / sizeof(uint)];
            System.Buffer.BlockCopy(shader.Spirv, 0, Spirv, 0, shader.Spirv.Length);
            _harness = new ImageTestHarness(vulkan);
            _runner = new LayoutComputeRunner(_harness, Request, shader.Spirv);
            _result = _runner.CreateBuffer(ResultBytes);
            // As BdaFaultProcessor lays it out: the fault bitmap, a write bitmap of the same size, the kept stores, then 32 words of trace records.
            _fault = _runner.CreateBuffer(2 * BitmapBytes(tableEntries) + KeptStoreListBytes + 128);
            _tableEntries = tableEntries;
            _callArguments = Gen5ShaderCallLinker.CallEntryArguments(program);
            _callTargets = Gen5ShaderCallLinker.CallTargets(program);
        }

        public ShaderResourcePlan Plan { get; }

        public ShaderCompileRequest Request { get; }

        public uint[] Spirv { get; }

        public void MapResult(ulong guestPage) => _pages[guestPage] = _result;

        public byte[] MapPage(ulong guestPage, byte[] bytes, bool watched = false)
        {
            if (watched) _watched.Add(guestPage);
            _pages[guestPage] = _runner.CreateBuffer(bytes, PageSize);
            return bytes;
        }

        public void Dispatch(ulong guestAddress, (ulong Base, ulong Size)? writtenRange = null, ulong shaderBase = 0,
            ulong[]? callTargets = null, (uint First, uint End) lanes = default)
        {
            _pageTable = _runner.CreatePageTable(_tableEntries, _pages.Select(page => (page.Key, page.Value, _watched.Contains(page.Key) ? Gen5SpirvTranslator.WatchedPageBit : 0ul)));
            var registers = new uint[256];
            registers[AddressLow] = (uint)guestAddress;
            registers[AddressHigh] = (uint)(guestAddress >> 32);
            registers[ResultRegister + 2] = ResultBytes;
            (registers[2], registers[3]) = lanes;
            var table = new uint[Math.Max(Plan.FlattenedTableReservedCount, 1)];
            if (writtenRange is { } range)
            {
                var slot = Plan.WrittenRangeSlotByHandle.Values.Single();
                table[slot] = (uint)range.Base;
                table[slot + 1] = (uint)(range.Base >> 32);
                table[slot + 2] = (uint)range.Size;
            }

            var bound = new Dictionary<DescriptorBindingKind, GpuBuffer[]>
            {
                [DescriptorBindingKind.Buffers] = [_result],
                [DescriptorBindingKind.DeviceAddressPageTable] = [_pageTable],
                [DescriptorBindingKind.FaultBuffer] = [_fault],
            };
            _harness.Run(() => _runner.Dispatch(registers, bound, 1, flattenedTable: table, shaderBase: shaderBase,
                callArguments: _callArguments, callTargets: callTargets ?? _callTargets));
        }

        public uint ResultWord(uint offset) => ReadWord(_runner.ReadBack(_result, 0, ResultBytes), (int)offset);

        public uint[] ResultWords() => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(_runner.ReadBack(_result, 0, ResultBytes)).ToArray();

        public uint PageWord(ulong guestAddress, ulong offset)
        {
            var page = guestAddress & ~(PageSize - 1);
            var inPage = guestAddress - page + offset;
            return ReadWord(_runner.ReadBack(_pages[page], 0, _pages[page].Size), (int)inPage);
        }

        public byte[] PageBytes(ulong guestPage) => _runner.ReadBack(_pages[guestPage], 0, PageSize);

        public uint FaultWord(ulong guestAddress)
        {
            var pageIndex = guestAddress >> Gen5SpirvTranslator.DeviceAddressPageBits;
            return ReadWord(_runner.ReadBack(_fault, 0, _fault.Size), (int)(pageIndex / 32) * 4);
        }

        private const ulong KeptStoreListBytes = 16 + 16 * 64;

        private static ulong BitmapBytes(ulong tableEntries) => (tableEntries + 31) / 32 * 4;

        // The header and the first count entries of the kept stores, after the two bitmaps.
        public uint[] KeptStores(int count) => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(
            _runner.ReadBack(_fault, 2 * BitmapBytes(_tableEntries), (ulong)(16 + 16 * count))).ToArray();

        // The fault bitmap and the trace records; the write bitmap and the kept stores between them have their own readers.
        public uint[] FaultWords()
        {
            var bytes = _runner.ReadBack(_fault, 0, _fault.Size);
            var bitmapBytes = (int)BitmapBytes(_tableEntries);
            var words = new List<uint>();
            for (var offset = 0; offset < bytes.Length; offset += 4)
            {
                if (offset < bitmapBytes || offset >= 2 * bitmapBytes + (int)KeptStoreListBytes) words.Add(ReadWord(bytes, offset));
            }

            return words.ToArray();
        }

        // Whether a device-address store or atomic marked the page of guestAddress as GPU-written.
        public bool PageWritten(ulong guestAddress)
        {
            var pageIndex = guestAddress >> Gen5SpirvTranslator.DeviceAddressPageBits;
            var word = ReadWord(_runner.ReadBack(_fault, 0, _fault.Size), (int)(BitmapBytes(_tableEntries) + pageIndex / 32 * 4));
            return ((word >> (int)(pageIndex % 32)) & 1) != 0;
        }

        public void Finish(ITestOutputHelper output, string name)
        {
            _harness.AssertNoValidationMessages();
            _runner.Dispose();
            _harness.Dispose();
            output.WriteLine($"Verified {name} on {_harness.Vulkan.DeviceName}; validation={_harness.Vulkan.ValidationEnabled}.");
        }
    }
}
