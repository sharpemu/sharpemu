// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    [Fact]
    public void MeshLimitsMatchPhysicalDeviceProperties()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        if (!_vulkan.SupportsMeshShaders)
        {
            Assert.False(GatePrerequisites.DeviceRequired, "This test requires mesh shader support.");
            return;
        }
        using var presenter = new PresenterUnderTest(_vulkan);
        var fields = new[] { "_nativeSubgroupSize", "_nativeSubgroupShaderStages" }
            .Select(name => typeof(VulkanVideoPresenter).GetField(name,
                BindingFlags.Static | BindingFlags.NonPublic)!).ToArray();
        var saved = fields.Select(field => field.GetValue(null)).ToArray();
        try
        {
            var mesh = new PhysicalDeviceMeshShaderPropertiesEXT
            {
                SType = StructureType.PhysicalDeviceMeshShaderPropertiesExt,
            };
            var subgroup = new PhysicalDeviceSubgroupProperties
            {
                SType = StructureType.PhysicalDeviceSubgroupProperties, PNext = &mesh,
            };
            var properties = new PhysicalDeviceProperties2
            {
                SType = StructureType.PhysicalDeviceProperties2, PNext = &subgroup,
            };
            _vulkan.Vk.GetPhysicalDeviceProperties2(_vulkan.Physical, &properties);
            presenter.InvokeMethod("LoadComputeDeviceLimits");
            var host = (IShaderPipelineHost)presenter.Instance;
            Assert.Equal(new MeshShaderLimits(mesh.MaxMeshWorkGroupInvocations,
                mesh.MaxMeshOutputVertices, mesh.MaxMeshOutputPrimitives,
                Math.Min(mesh.MaxMeshSharedMemorySize, mesh.MaxMeshPayloadAndSharedMemorySize),
                mesh.MaxMeshWorkGroupCount[0], mesh.MaxMeshWorkGroupCount[1],
                mesh.MaxMeshWorkGroupTotalCount, mesh.MaxMeshWorkGroupSize[0],
                mesh.MaxMeshOutputMemorySize, mesh.MaxMeshPayloadAndOutputMemorySize,
                mesh.MeshOutputPerVertexGranularity, mesh.MeshOutputPerPrimitiveGranularity,
                mesh.MaxMeshOutputComponents)
            {
                MaxPayloadAndSharedMemoryBytes = mesh.MaxMeshPayloadAndSharedMemorySize,
                MaxClipDistances = properties.Properties.Limits.MaxClipDistances,
                MaxCullDistances = properties.Properties.Limits.MaxCullDistances,
                MaxCombinedClipAndCullDistances = properties.Properties.Limits.MaxCombinedClipAndCullDistances,
            }, host.MeshLimits);
            Assert.Equal(subgroup.SubgroupSize, host.MeshSubgroupSize);
            Assert.False(host.MeshShadersSupported);
            presenter.SetField("_supportsMeshShader", true);
            Assert.True(host.MeshShadersSupported);
        }
        finally
        {
            for (var index = 0; index < fields.Length; index++)
                fields[index].SetValue(null, saved[index]);
        }
        presenter.Harness.Shutdown();
    }

    // A mesh program that writes its primitives' layer and viewport index declares ShaderLayer and ShaderViewportIndex,
    // which name the shaderOutputLayer and shaderOutputViewportIndex features: a device without either rejects the
    // module before creating it.
    [Theory]
    [InlineData("_supportsShaderLayer", "shaderOutputLayer")]
    [InlineData("_supportsShaderViewportIndex", "shaderOutputViewportIndex")]
    public void MeshLayerAndViewport_RejectMissingDeviceFeatures(string feature, string expected)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var program = ResourceTestProgram.Program(
            new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Exp, "Exp", [0u, 0u],
                [Gen5Operand.Vector(0), Gen5Operand.Vector(1), Gen5Operand.Vector(2), Gen5Operand.Vector(3)], [],
                new Gen5ExportControl(13, 4, false, false, false)), ResourceTestProgram.EndProgram(8));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Mesh);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = 64, LocalSizeX = 64,
            PositionExportControl = (1u << 21) | (1u << 19) | (1u << 18),
            Mesh = new MeshShaderConfiguration(64, 16, 2, 8, 24, 0, true, 64),
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var compilationError), compilationError);
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_supportsShaderLayer", true);
        presenter.SetField("_supportsShaderViewportIndex", true);
        presenter.SetField(feature, false);
        presenter.Run(() =>
        {
            var error = Assert.Throws<NotSupportedException>(() =>
                ((IShaderPipelineHost)presenter.Instance).CreateShaderModule(
                    new VulkanCompiledGuestShader(compiled.Spirv), ShaderStage.Mesh, 1, 1));
            Assert.Contains(expected, error.Message);
        });
        presenter.Harness.Shutdown();
    }
}
