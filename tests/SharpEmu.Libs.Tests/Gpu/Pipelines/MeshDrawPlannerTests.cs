// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

public sealed class MeshDrawPlannerTests
{
    [Theory]
    [InlineData(32u)]
    [InlineData(64u)]
    public void FusedPointInputKeepsTriangleOutput(uint waveSize)
    {
        var banks = Banks();
        banks.Context.ShaderStages = 0x20u | (waveSize == 32 ? 1u << 22 : 0);
        banks.Context.ShaderInterface.MaxOutputPerSubgroup = 216;
        banks.Context.ShaderInterface.GeometryMaxVerticesOut = 72;
        banks.UserConfig.PrimitiveType = 1;
        banks.UserConfig.GeometryEngineControl.PrimitiveGroupSize = 3;
        banks.UserConfig.GeometryEngineControl.VertexGroupSize = 24;
        var plan = Assert.IsType<MeshDrawPlan>(Create(banks, Limits with { MaxInvocations = 256, MaxWorkGroupSizeX = 256 }));
        Assert.True(plan.Geometry.InputPointList);
        Assert.False(plan.Geometry.InputTriangleStrip);
        Assert.Equal(3u, plan.Geometry.InputPrimitiveCountPerWorkgroup);
        Assert.Equal(3u, plan.Geometry.InputVertexCountPerWorkgroup);
        Assert.Equal(216u, plan.Geometry.OutputVertexCapacity);
        Assert.Equal(210u, plan.Geometry.OutputPrimitiveCapacity);
        var pointKey = new List<uint>();
        var triangleKey = new List<uint>();
        var configuration = new SharpEmu.Libs.Gpu.Rendering.MeshDrawConfiguration { Geometry = plan.Geometry };
        StageStaticKey.Build(configuration, 0, pointKey);
        StageStaticKey.Build(configuration with { Geometry = plan.Geometry with { InputPointList = false } }, 0, triangleKey);
        Assert.False(pointKey.SequenceEqual(triangleKey));
    }

    private static readonly MeshShaderLimits Limits = new(128, 256, 256, 32768,
        65535, 65535, 65535, 128, 32768, 32768, 32, 32, 128);

    [Theory]
    [InlineData(false, 0x2000u, true)]
    [InlineData(true, 0x2000u, true)]
    [InlineData(true, 0x00012010u, true)]
    [InlineData(true, 0x02012010u, false)]
    [InlineData(false, 0x02002000u, false)]
    [InlineData(false, 0x2004u, false)]
    [InlineData(false, 0u, false)]
    public void PrimitiveShaderPlanValidatesStagesAndOutputCapacity(bool triangleStrip, uint stages, bool accepted)
    {
        var banks = Banks();
        banks.Context.ShaderStages = stages;
        banks.UserConfig.PrimitiveType = triangleStrip ? 6u : 4u;
        var plan = Create(banks);
        if (!accepted)
        {
            Assert.Null(plan);
            return;
        }
        Assert.NotNull(plan);
        Assert.Equal(triangleStrip ? 62u : 21u, plan.Value.Geometry.InputPrimitiveCountPerWorkgroup);
        Assert.Equal(triangleStrip ? 64u : 63u, plan.Value.Geometry.InputVertexCountPerWorkgroup);
        Assert.Equal(2304u, plan.Value.Geometry.LocalDataShareDwords);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(6u)]
    public void NggExportStageUsesTheProgrammedRingItemSize(uint itemSize)
    {
        var banks = Banks();
        banks.Context.ShaderStages = 0x00012010;
        banks.Context.ShaderInterface.ExportRingItemSize = 0x8000 | itemSize;

        var plan = Assert.IsType<MeshDrawPlan>(Create(banks, Limits));
        Assert.Equal(itemSize, plan.Geometry.ExportRingItemSize);
    }

    [Theory]
    [InlineData("invocations")]
    [InlineData("workgroup")]
    [InlineData("vertices")]
    [InlineData("primitives")]
    [InlineData("shared-memory")]
    [InlineData("subgroup")]
    public void HostLimitBelowTheRequiredSize_RejectsThePlan(string limit)
    {
        var limits = limit switch
        {
            "invocations" => Limits with { MaxInvocations = 31 },
            "workgroup" => Limits with { MaxWorkGroupSizeX = 31 },
            "vertices" => Limits with { OutputVertexCapacity = 63 },
            "primitives" => Limits with { OutputPrimitiveCapacity = 63 },
            "shared-memory" => Limits with { MaxSharedMemoryBytes = 9235 },
            _ => Limits,
        };
        Assert.Null(Create(Banks(), limits, limit == "subgroup" ? 16u : 32u));
    }

    [Fact]
    public void ExactHostLimits_AcceptThePlanAndKeepGroupLimits()
    {
        var limits = Limits with
        {
            MaxInvocations = 32, MaxWorkGroupSizeX = 32,
            OutputVertexCapacity = 64, OutputPrimitiveCapacity = 64, MaxSharedMemoryBytes = 9236,
            MaxGroupCountX = 17, MaxGroupCountY = 23, MaxGroupTotalCount = 101,
        };
        var plan = Assert.IsType<MeshDrawPlan>(Create(Banks(), limits));
        Assert.Equal(64u, plan.Geometry.ThreadsPerGroup);
        Assert.Equal(32u, plan.Execution.DeviceSubgroupLaneCount);
        Assert.Equal(17u, plan.Execution.MaxGroupCountX);
        Assert.Equal(23u, plan.Execution.MaxGroupCountY);
        Assert.Equal(101u, plan.Execution.MaxGroupTotalCount);
    }

    [Theory]
    [InlineData(64u, 32u, true)]
    [InlineData(64u, 64u, true)]
    [InlineData(32u, 32u, true)]
    [InlineData(32u, 64u, false)]
    public void DeviceSubgroupMustFitTheGuestWave(uint guestWave, uint subgroup, bool accepted)
    {
        var banks = Banks();
        if (guestWave == 32) banks.Context.ShaderStages |= 1u << 22;
        var plan = Create(banks, Limits, subgroup);
        if (!accepted) { Assert.Null(plan); return; }
        Assert.NotNull(plan);
        Assert.Equal(guestWave, plan.Value.Geometry.WaveSize);
        Assert.Equal(subgroup, plan.Value.Execution.DeviceSubgroupLaneCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FusedGeometry_KeepsTriangleAssemblyAndProvokingVertex(bool triangleStrip)
    {
        var banks = Banks();
        banks.Context.ShaderStages = 0x20;
        banks.Context.ShaderInterface.MaxOutputPerSubgroup = 192;
        banks.Context.ShaderInterface.GeometryMaxVerticesOut = 6;
        banks.Context.RasterMode.ProvokingVertexLast = true;
        banks.UserConfig.PrimitiveType = triangleStrip ? 6u : 4u;
        banks.UserConfig.GeometryEngineControl.PrimitiveGroupSize = 8;
        banks.UserConfig.GeometryEngineControl.VertexGroupSize = 24;
        var plan = Assert.IsType<MeshDrawPlan>(Create(banks));
        Assert.Equal(8u, plan.Geometry.InputPrimitiveCountPerWorkgroup);
        Assert.Equal(triangleStrip ? 10u : 24u, plan.Geometry.InputVertexCountPerWorkgroup);
        Assert.Equal(192u, plan.Geometry.OutputVertexCapacity);
        Assert.Equal(32u, plan.Geometry.OutputPrimitiveCapacity);
        Assert.Equal(2u, plan.Geometry.ProvokingVertex);
        Assert.Equal(triangleStrip, plan.Geometry.InputTriangleStrip);
    }

    // A mesh-style primitive shader: one input point per subgroup, 32 output vertices, VGT_GS_MAX_VERT_OUT 32 and
    // 48 output primitives (a 4x3 grid of cells, four triangles around each cell centre).
    [Theory]
    [InlineData(0u, 30u, 32u)]
    [InlineData(48u, 48u, 64u)]
    [InlineData(16u, 30u, 32u)]
    public void PrimitiveAmplificationSizesTheOutputAndTheLanes(uint amplification, uint primitives, uint threads)
    {
        var banks = MeshStyleBanks(amplification);
        var plan = Assert.IsType<MeshDrawPlan>(Create(banks));
        Assert.True(plan.Geometry.InputPointList);
        Assert.Equal(1u, plan.Geometry.InputPrimitiveCountPerWorkgroup);
        Assert.Equal(32u, plan.Geometry.OutputVertexCapacity);
        Assert.Equal(primitives, plan.Geometry.OutputPrimitiveCapacity);
        Assert.Equal(threads, plan.Geometry.ThreadsPerGroup);
    }

    [Theory]
    [InlineData("invocations")]
    [InlineData("primitives")]
    public void PrimitiveAmplificationBeyondTheDeviceKeepsTheStripPlan(string limit)
    {
        var limits = limit == "invocations" ? Limits with { MaxInvocations = 32, MaxWorkGroupSizeX = 32 }
            : Limits with { OutputPrimitiveCapacity = 40 };
        var plan = Assert.IsType<MeshDrawPlan>(Create(MeshStyleBanks(48), limits));
        Assert.Equal(30u, plan.Geometry.OutputPrimitiveCapacity);
        Assert.Equal(32u, plan.Geometry.ThreadsPerGroup);
    }

    private static RegisterBanks MeshStyleBanks(uint amplification)
    {
        var banks = Banks();
        banks.Context.ShaderStages = 0x20u | 1u << 22;
        banks.Context.ShaderInterface.MaxOutputPerSubgroup = 32;
        banks.Context.ShaderInterface.GeometryMaxVerticesOut = 32;
        banks.Context.ShaderInterface.PrimitiveShaderSubgroupControl = amplification;
        banks.UserConfig.PrimitiveType = 1;
        banks.UserConfig.GeometryEngineControl.PrimitiveGroupSize = 1;
        banks.UserConfig.GeometryEngineControl.VertexGroupSize = 1;
        return banks;
    }

    private static MeshDrawPlan? Create(RegisterBanks banks, MeshShaderLimits? limits = null, uint subgroup = 32) =>
        MeshDrawPlanner.Create(banks.Shader.Vertex, banks.Context.ShaderInterface,
            banks.Context, banks.UserConfig, limits ?? Limits, subgroup);

    private static RegisterBanks Banks()
    {
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        banks.Context.ShaderStages = 0x2000;
        banks.Context.ShaderInterface.MaxOutputPerSubgroup = 64;
        banks.Context.ShaderInterface.GeometryOutputPrimitiveType = 2;
        banks.Shader.Vertex.GeometryResource2.LocalDataShareSize = 18;
        banks.UserConfig.GeometryEngineControl.PrimitiveGroupSize = 64;
        banks.UserConfig.GeometryEngineControl.VertexGroupSize = 64;
        banks.UserConfig.PrimitiveType = 4;
        return banks;
    }
}
