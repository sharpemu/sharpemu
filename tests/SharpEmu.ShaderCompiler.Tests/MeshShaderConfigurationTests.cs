// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Tests.Resources;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class MeshShaderConfigurationTests
{
    [Theory]
    [InlineData(1u, 1u, 0, 1u, 1u, 48ul)]
    [InlineData(33u, 9u, 2, 32u, 8u, 3584ul)]
    public void OutputStorageIncludesPaddedVerticesAndPrimitiveBuiltins(
        uint vertices, uint primitives, int parameters, uint vertexGranularity,
        uint primitiveGranularity, ulong expectedBytes)
    {
        var mesh = new MeshShaderConfiguration(vertices, primitives, 0, 1, 3, 0);
        Assert.Equal(expectedBytes, mesh.OutputMemoryBytes(parameters, vertexGranularity, primitiveGranularity));
    }

    [Theory]
    [InlineData(0u, true, 1536ul)]
    [InlineData(0u, false, 1024ul)]
    [InlineData(2u, false, 2048ul)]
    public void OutputStorageCountsAuxiliaryVertexLocationsAndAWrittenLayer(uint auxiliary, bool layer, ulong expectedBytes)
    {
        var mesh = new MeshShaderConfiguration(32, 32, 0, 1, 3, 0);
        Assert.Equal(expectedBytes, mesh.OutputMemoryBytes(0, 32, 32, auxiliary, layer));
    }

    // Both argument spellings of the auxiliary count: the unsigned one with layer and viewport, and the signed one with
    // writesLayer, which forwards to it and rejects a negative count. writesLayer alone leaves the count at zero.
    [Fact]
    public void OutputStorageAcceptsTheSignedAuxiliaryCount()
    {
        var mesh = new MeshShaderConfiguration(32, 32, 0, 1, 3, 0);
        Assert.Equal(2048ul, mesh.OutputMemoryBytes(0, 32, 32, auxiliaryVertexLocations: 2u, layer: false));
        Assert.Equal(2048ul, mesh.OutputMemoryBytes(0, 32, 32, 2, writesLayer: false));
        Assert.Equal(3072ul, mesh.OutputMemoryBytes(0, 32, 32, 2u, layer: true, viewport: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => mesh.OutputMemoryBytes(0, 32, 32, -1, writesLayer: false));
        Assert.Equal(1024ul, mesh.OutputMemoryBytes(0, 32, 32, writesLayer: false));
        Assert.Equal(1536ul, mesh.OutputMemoryBytes(0, 32, 32, writesLayer: true));
        Assert.Equal(1536ul, mesh.OutputMemoryBytes(0, 32, 32));
    }

    // Degenerate culling declares no CullPrimitive output, so its location per primitive is not charged.
    [Theory]
    [InlineData(false, false, 1024ul)]
    [InlineData(true, false, 512ul)]
    [InlineData(true, true, 1024ul)]
    public void OutputStorageLeavesOutTheCullLocationOfDegenerateCulling(bool degenerate, bool layer, ulong expectedBytes)
    {
        var mesh = new MeshShaderConfiguration(32, 32, 0, 1, 3, 0, CullsByDegenerateIndices: degenerate);
        Assert.Equal(expectedBytes, mesh.OutputMemoryBytes(0, 32, 32, 0, layer));
    }

    [Fact]
    public void OutputLocationsIncludeShaderExportsAndRequiredPixelInputsOnce()
    {
        var program = ResourceTestProgram.Program(
            new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Exp, "Exp", [0u, 0u], [], [],
                new Gen5ExportControl(32, 15, false, false, false)),
            new Gen5ShaderInstruction(8, Gen5ShaderEncoding.Exp, "Exp", [0u, 0u], [], [],
                new Gen5ExportControl(35, 15, false, false, false)), ResourceTestProgram.EndProgram(16));
        Assert.Equal(new uint[] { 0, 1, 3 }, MeshShaderConfiguration.ParameterLocations(program, 2));
    }

    [Theory]
    [InlineData(0u, 1u)]
    [InlineData(1u, 0u)]
    public void OutputStorageRejectsZeroAllocationGranularity(uint vertexGranularity, uint primitiveGranularity)
    {
        var mesh = new MeshShaderConfiguration(32, 16, 0, 1, 3, 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => mesh.OutputMemoryBytes(1, vertexGranularity, primitiveGranularity));
    }

    [Fact]
    public void OutputStorageRoundsLargeCountsWithoutWrapping()
    {
        var mesh = new MeshShaderConfiguration(uint.MaxValue, uint.MaxValue, 0, 1, 3, 0);
        Assert.Equal(274877906944ul, mesh.OutputMemoryBytes(1, 32, 32));
    }
}
