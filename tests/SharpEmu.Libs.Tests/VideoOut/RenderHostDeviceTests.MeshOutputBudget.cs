// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    // POS1 as four clip distances (the first distance vector) or as the misc vector's point size.
    private const uint ClipDistanceControl = (1u << 22) | 0xFu;
    private const uint PointSizeControl = (1u << 21) | (1u << 16);

    // 128 vertices and primitives with fourteen parameters, a position and one auxiliary location (four clip distances or a
    // point size) take 32,768 bytes of mesh output (Vulkan "Mesh Shader Output"), all a device of that limit has, so the
    // program culls with degenerate indices; with thirteen parameters a CullPrimitiveEXT output still fits. Lane 0 draws the
    // corner triangle (1, 2, 3). Lane 1 culls the full-target triangle (4, 5, 6) with the null flag and lane 2 by an index
    // past the vertex count. Culled by indices, both name vertex 0 alone, on the center of pixel (48, 48), and must leave
    // no fragment there or anywhere else.
    [Theory]
    [InlineData(14, true, ClipDistanceControl)]
    [InlineData(14, true, PointSizeControl)]
    [InlineData(13, false, ClipDistanceControl)]
    public void MeshOutputBudgetCullsPrimitivesWithoutFragments(int parameters, bool degenerate, uint positionControl)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        if (!_vulkan.SupportsMeshShaders || !_vulkan.SupportsDynamicRendering || _vulkan.SubgroupSize != 32 ||
            !_vulkan.SupportsClipDistance)
        {
            Assert.False(GatePrerequisites.DeviceRequired, "This test requires mesh rendering with 32-lane subgroups and clip distances.");
            return;
        }
        var program = OutputBudgetMeshProgram(parameters);
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Mesh, 1, 0, 0, waveSize: 32);
        var resources = ResourceMaterializer.ApplyTo(plan, ResourceSpecialization.Default(plan.Info));
        var layout = BindingLayout.Allocate(resources.Info, [], false, false, false, 0, usesMeshDrawParameters: true);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = 32, LocalSizeX = 32, PositionExportControl = positionControl,
            Mesh = new MeshShaderConfiguration(128, 128, 0, 1, 3, 0, false, 32, CullsByDegenerateIndices: degenerate),
        };
        var limits = new PhysicalDeviceMeshShaderPropertiesEXT { SType = StructureType.PhysicalDeviceMeshShaderPropertiesExt };
        var properties = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &limits };
        _vulkan.Vk.GetPhysicalDeviceProperties2(_vulkan.Physical, &properties);
        var outputs = Gen5SpirvTranslator.ScanAuxPositionOutputs(program, request.PositionExportControl);
        Assert.Equal(1u, outputs.VertexLocations);
        var bytes = request.Mesh!.Value.OutputMemoryBytes(parameters, limits.MeshOutputPerVertexGranularity,
            limits.MeshOutputPerPrimitiveGranularity, outputs.VertexLocations, outputs.Layer, outputs.Viewport);
        Assert.True(bytes <= limits.MaxMeshOutputMemorySize, $"bytes={bytes} limit={limits.MaxMeshOutputMemorySize}");
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var error), error);

        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_supportsMeshShader", true);
        var command = (IntPtr)(void*)_vulkan.Vk.GetDeviceProcAddr(_vulkan.Device, "vkCmdDrawMeshTasksEXT");
        Assert.NotEqual(IntPtr.Zero, command);
        presenter.SetField("_cmdDrawMeshTasks", command);
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        var banks = Banks(words);
        banks.Context.ShaderStages = 0x20;
        var provider = new OutputBudgetProgramProvider((IShaderPipelineHost)presenter.Instance, compiled.Spirv, resources, layout);
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        presenter.Run(() => executor.DrawAuto(1, banks, Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        presenter.Run(() => presenter.InvokeMethod("WaitForAllGuestSubmissions"));
        var pixels = harness.ReadImageBytes(TargetImage(presenter, words));

        // The corner triangle covers the pixel centers with x + y <= 31, as the viewport maps y down or up.
        bool Matches(Func<uint, uint, bool> covered)
        {
            for (var y = 0u; y < Size; y++)
            for (var x = 0u; x < Size; x++)
                if (Pixel(pixels, x, y) != (covered(x, y) ? Red : 0u)) return false;
            return true;
        }
        Assert.True(Matches((x, y) => x + y <= 31) || Matches((x, y) => x + (Size - 1 - y) <= 31),
            $"red={Enumerable.Range(0, (int)(Size * Size)).Count(index => BitConverter.ToUInt32(pixels, index * 4) == Red)} " +
            $"pixel48={Pixel(pixels, 48, 48):X8}/{Pixel(pixels, 48, Size - 1 - 48):X8}");
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    private static Gen5ShaderProgram OutputBudgetMeshProgram(int parameters)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        void Add(Gen5ShaderInstruction instruction) => instructions.Add(instruction with { Pc = (uint)instructions.Count * 8 });
        void Export(uint target, uint mask, uint x, uint y, uint z, uint w, bool done = false) =>
            Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Exp, "Exp", [0, 0],
                [Gen5Operand.Vector(x), Gen5Operand.Vector(y), Gen5Operand.Vector(z), Gen5Operand.Vector(w)], [],
                new Gen5ExportControl(target, mask, false, done, false)));
        static uint Bits(float value) => BitConverter.SingleToUInt32Bits(value);
        // Each listed lane takes its value; every other lane keeps the first.
        void PerLane(uint register, uint value, params (uint Lane, uint Value)[] lanes)
        {
            Add(MoveVector(0, register, value));
            foreach (var (lane, laneValue) in lanes)
            {
                Add(Vopc(0, "VCmpEqU32", Operand(lane), 2));
                Add(Vop2(0, "VCndmaskB32", register, Gen5Operand.Vector(register), Operand(laneValue)));
            }
        }

        Add(MoveScalar(0, 126, uint.MaxValue));
        Add(MoveScalar(0, 127, uint.MaxValue));
        Add(Vop3(0, "VMbcntLoU32B32", 2, Operand(uint.MaxValue), Operand(0)));
        // Vertex 0 at the center of pixel (48, 48) of the 64-pixel target: 97 / 64 - 1.
        PerLane(10, Bits(0.515625f), (1, Bits(-1)), (2, Bits(0.01f)), (3, Bits(-1)), (4, Bits(-1)), (5, Bits(3)), (6, Bits(-1)));
        PerLane(11, Bits(0.515625f), (1, Bits(-1)), (2, Bits(-1)), (3, Bits(0.01f)), (4, Bits(-1)), (5, Bits(-1)), (6, Bits(3)));
        Add(MoveVector(0, 12, 0));
        Add(MoveVector(0, 13, Bits(1)));
        Export(12, 15, 10, 11, 12, 13);
        // POS1 of 1.0: four clip distances that keep every vertex, or a point size of one pixel.
        Export(13, 15, 13, 13, 13, 13);
        for (var location = 0u; location < parameters; location++)
            Export(32 + location, 15, 12, 12, 12, 13);
        PerLane(14, 1 | (2u << 10) | (3u << 20), (1, 4 | (5u << 10) | (6u << 20) | (1u << 31)), (2, 4 | (5u << 10) | (200u << 20)));
        Export(20, 1, 14, 14, 14, 14, done: true);
        Add(MoveScalar(0, 124, 7 | (3u << 12)));
        Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Sopp, "SSendmsg", [0xBF900009], [], [], null));
        Add(EndProgram(0));
        return Program([.. instructions]);
    }

    private sealed class OutputBudgetProgramProvider(IShaderPipelineHost host, byte[] spirv, SpecializedResourceInfo resources,
        BindingLayout layout) : IShaderPipelineProvider
    {
        public bool MeshShadersSupported => true;

        public GraphicsPrograms GetMeshGraphicsPrograms(RegisterBanks banks, UserConfigRegisters userConfig,
            ReadOnlySpan<ColorComponentMap> targetExportMapping, bool pixelActive, bool depthBound) => new()
        {
            Vertex = new ShaderProgram(1, host.CreateShaderModule(new VulkanCompiledGuestShader(spirv), ShaderStage.Mesh, 1, 1)),
            Pixel = new ShaderProgram(2, host.CreateShaderModule(new VulkanCompiledGuestShader(
                SpirvFixedShaders.CreateSolidFragment(1, 0, 0, 1)), ShaderStage.Pixel, 2, 2)),
            VertexInput = new VertexInputInfo
            {
                Stage = new ShaderStageResources(new ShaderProgramInfo
                {
                    Stage = ShaderStageKind.Mesh, Hash = 1, Resources = resources, Bindings = layout,
                }, new() { UserData = [] }),
            },
            PixelInput = new PixelInputInfo
            {
                Stage = new ShaderStageResources(FixedProgramProvider.EmptyProgram(ShaderStageKind.Pixel, 2), new() { UserData = [] }),
            },
            MeshInput = new MeshDrawConfiguration
            {
                Geometry = new GuestGeometryConfiguration { WaveSize = 32, ThreadsPerGroup = 32, InputPrimitiveCountPerWorkgroup = 1 },
                Execution = new MeshExecutionLimits { MaxGroupCountX = 65535, MaxGroupCountY = 65535, MaxGroupTotalCount = 65535 },
            },
        };

        public GraphicsPrograms GetGraphicsPrograms(RegisterBanks banks, ReadOnlySpan<ColorComponentMap> targetExportMapping,
            bool pixelActive, bool depthBound) => throw new InvalidOperationException("The test requires mesh programs.");

        public PipelineHandle CreateGraphicsPipeline(ReadOnlySpan<ColorTargetState> colors, in DepthAttachmentState depth,
            VertexInputInfo vertexInput, PixelInputInfo? pixelInput, ContextRegisters context, in RenderingState rendering,
            PrimitiveTopology topology, bool primitiveRestartEnabled, bool disableBlending, ShaderProgram vertexProgram,
            ShaderProgram pixelProgram) => host.CreateGraphicsPipeline(ShaderPipelineCache.BuildGraphicsDescription(
                colors, in depth, vertexInput, pixelInput, context, in rendering, topology, primitiveRestartEnabled,
                disableBlending, vertexProgram, pixelProgram, host.NoAttachmentSampleCounts));

        public ComputeProgram GetComputeProgram(ComputeStageRegisters compute, ShaderInterfaceRegisters shaderInterface,
            uint dispatchInitiator, uint dimensionX, uint dimensionY, uint dimensionZ) => throw new NotSupportedException();

        public PipelineHandle CreateComputePipeline(ComputeInputInfo input, ShaderProgram program) => throw new NotSupportedException();
    }
}
