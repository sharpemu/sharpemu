// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed partial class DeviceAddressShaderTests
{
    // A typed load whose V# takes its record count from the lanes reads the V# on the device. It converts with the
    // instruction format, 32_FLOAT here: Y, Z and W, which that format lacks, read zero as through a binding, not the
    // dwords after X or a constant one. The V#'s own format still says whether it is bound: with word 3 zero nothing is
    // read, though the address is mapped and the record count covers the element. The linked program takes the compact
    // lowering.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void TypedLoadWithALaneRecordCount_ReadsOnlyItsFormatsComponentsOfABoundDescriptor(bool bound, bool linked)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var load = BufferAccess(32, "TBufferLoadFormatXyzw", 8, 16, 4, vectorData: 5);
        load = load with { Control = ((Gen5BufferMemoryControl)load.Control!) with { Typed = true, TypedFormat = 22 } };
        var program = Program(
            MoveVector(0, OffsetRegister, 0),
            GlobalMemory(4, "GlobalLoadDword", AddressLow, OffsetRegister, 1, 1, 0),
            ReadFirstLane(12, 10, 1),
            MoveScalarRegister(16, 8, AddressLow),
            MoveScalarRegister(20, 9, AddressHigh),
            MoveScalar(24, 11, bound ? 0x16204u : 0u),
            load,
            BufferAccess(40, "BufferStoreDwordx4", ResultRegister, 0, 4, vectorData: 5),
            EndProgram(48));
        if (linked)
        {
            var caller = Program(MoveScalar(0, 14, 0x2000), MoveScalar(4, 15, 0),
                MoveScalar(8, 20, 0), MoveScalar(12, 21, 0),
                Sop1(16, "SSwappcB64", 14, Gen5Operand.Scalar(14)),
                BufferAccess(20, "BufferStoreDwordx4", ResultRegister, 0, 4, vectorData: 5), EndProgram(28));
            var callee = Program([.. program.Instructions.Take(program.Instructions.Count - 2),
                Sop1(40, "SSetpcB64", 0, Gen5Operand.Scalar(14))]);
            program = Gen5ShaderCallLinker.Link(caller,
                [new(16, 14, 20, 14, caller.Address + 20, [new(0x2000, 0, callee)])]);
        }

        var run = new Run(vulkan, program);
        Assert.True(Assert.Single(run.Plan.Memory.Entries, access => access.Opcode == "TBufferLoadFormatXyzw").DeviceDescriptor);
        var data = new byte[64];
        WriteWord(data, 0, 32);
        WriteWord(data, 16, BitConverter.SingleToUInt32Bits(1.5f));
        WriteWord(data, 20, 0x11111111);
        WriteWord(data, 24, 0x22222222);
        WriteWord(data, 28, 0x33333333);
        run.MapPage(GuestBase, data);
        run.Dispatch(GuestBase);
        var actual = Enumerable.Range(0, 4).Select(i => run.ResultWord((uint)i * 4)).ToArray();
        var faults = run.FaultWords();
        run.Finish(output, nameof(TypedLoadWithALaneRecordCount_ReadsOnlyItsFormatsComponentsOfABoundDescriptor));
        Assert.All(faults, word => Assert.Equal(0u, word));
        uint[] expected = bound ? [BitConverter.SingleToUInt32Bits(1.5f), 0, 0, 0] : [0, 0, 0, 0];
        Assert.Equal(expected, actual);
    }
}
