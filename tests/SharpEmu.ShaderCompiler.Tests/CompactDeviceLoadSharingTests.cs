// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

// Which compact programs read device dwords through the shared DontInline load functions (SharedDeviceLoads) and decode
// run-time buffer formats in the shared decode function: a linked program (shader calls) does; any other compact program
// reads and decodes inline, so its independent loads stay in flight together instead of each call waiting for its dwords.
public sealed class CompactDeviceLoadSharingTests
{
    [Fact]
    public void AnUnlinkedCompactProgramReadsAndDecodesInline()
    {
        if (!Gen5SpirvTranslator.SharedDeviceLoads) return;
        var program = Program(
            ReadFirstLane(0, 12, 0),
            MoveScalar(4, 13, 0),
            ScalarLoad(8, 12, 16, count: 4),
            BufferLoad(16, 16, dwords: 4),
            BufferLoad(20, 16, formatted: true),
            BufferStore(24, 4),
            EndProgram(32));
        var plan = Extract(program, userDataCount: 8);
        Assert.True(plan.Memory.Find(16)!.DeviceDescriptor);
        plan.Info.UsesDeviceAddressFallback = true;
        var resources = ResourceMaterializer.ApplyTo(plan, ResourceSpecialization.Default(plan.Info));
        var layout = BindingLayout.Allocate(resources.Info,
            BindingLayout.CollectUserDataRegisters(program, plan.UserDataBase, plan.UserDataCount, plan.Graph.ExcludedUserDataRegisters),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false);

        var names = Names(new ShaderCompileRequest(plan, resources, layout));

        Assert.Contains("deviceAddressFallback", names);
        Assert.DoesNotContain(names, static name => name.StartsWith("loadDeviceDword", StringComparison.Ordinal));
        Assert.DoesNotContain("decodeTypedElement", names);
    }

    [Fact]
    public void ALinkedProgramReadsAndDecodesThroughTheSharedFunctions()
    {
        if (!Gen5SpirvTranslator.SharedDeviceLoads) return;
        var function = Program(Sop1(0, "SSetpcB64", 0, Gen5Operand.Scalar(14)));
        var program = Gen5ShaderCallLinker.Link(Program(
                MoveScalar(0, 14, 0x2000), MoveScalar(4, 15, 0), MoveScalar(8, 24, 1),
                Sop1(12, "SSwappcB64", 14, Gen5Operand.Scalar(14)),
                ReadFirstLane(16, 12, 0),
                MoveScalar(20, 13, 0),
                ScalarLoad(24, 12, 20, count: 4),
                BufferAccess(32, "BufferLoadDwordx4", 20, dwords: 4, vectorData: 8),
                BufferAccess(40, "BufferLoadFormatXyzw", 20, dwords: 4, vectorData: 12),
                EndProgram(48)),
            [new(12, 14, 24, 14, 16, [new ShaderCallTarget(0x2000, 1, function)])]);
        var (plan, resources, layout) = Prepare(program);

        var names = Names(new ShaderCompileRequest(plan, resources, layout) { ScratchDwords = 32 });

        Assert.Contains(names, static name => name.StartsWith("loadDeviceDword", StringComparison.Ordinal));
        Assert.Contains("decodeTypedElement", names);
    }

    private static HashSet<string> Names(ShaderCompileRequest request)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return [.. new SpirvModuleInspector(shader.Spirv).Names.Values];
    }
}
