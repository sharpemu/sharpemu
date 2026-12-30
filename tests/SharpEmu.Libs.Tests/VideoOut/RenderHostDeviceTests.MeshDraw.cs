// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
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
    [Theory]
    [InlineData(32u, false)]
    [InlineData(64u, false)]
    [InlineData(32u, true)]
    [InlineData(64u, true)]
    public void MeshDrawRendersGuestInputsWithoutUploadingIndices(uint waveSize, bool indexed)
        => RenderMeshDraw(waveSize, indexed);

    [Theory]
    [InlineData(32u, false)]
    [InlineData(64u, false)]
    [InlineData(32u, true)]
    [InlineData(64u, true)]
    public void IndirectMeshDrawRendersGuestInputs(uint waveSize, bool wideIndices)
        => RenderMeshDraw(waveSize, true, indirect: true, wideIndices: wideIndices);

    // A task-launched automatic indirect draw (MeshTaskLaunch): no conversion dispatch; the task stage reads the current
    // arguments, by device address when a GPU copy wrote them, and from the push words when the CPU wrote them (the host
    // ring holds them without a device address).
    [Theory]
    [InlineData(32u, true)]
    [InlineData(64u, true)]
    [InlineData(32u, false)]
    [InlineData(64u, false)]
    public void TaskLaunchedIndirectMeshDrawRendersGuestInputs(uint waveSize, bool gpuArguments)
        => RenderMeshDraw(waveSize, false, indirect: true, taskLaunched: true, gpuArguments: gpuArguments);

    [Fact]
    public void AWorkerLaunchesAnIndirectMeshDrawFromGpuCounts() =>
        RenderMeshDraw(32, indexed: false, indirect: true, gpuArguments: true);

    [Theory]
    [InlineData(32u, false)]
    [InlineData(64u, false)]
    [InlineData(32u, true)]
    [InlineData(64u, true)]
    public void TaskLaunchedIndexedMeshDrawRendersGuestInputs(uint waveSize, bool wideIndices)
        => RenderMeshDraw(waveSize, true, indirect: true, wideIndices: wideIndices, taskLaunched: true);

    // The index buffer itself covers nothing; only the records of its groups hold the covering triangle.
    [Theory]
    [InlineData(32u)]
    [InlineData(64u)]
    public void IndexedMeshDrawReadsTheRecordsOfItsGroups(uint waveSize)
        => RenderMeshDraw(waveSize, true, coveringInstance: 0, indexGroups: true);

    private sealed class FixedIndexSource(byte[] indices) : IMeshIndexSource
    {
        public MeshIndexStamp Stamp => default;
        public bool MayHaveUnpublishedWrites(ulong address, ulong size) => false;
        public bool WrittenSince(ulong address, ulong size, in MeshIndexStamp stamp) => false;
        public bool TryRead(ulong address, Span<byte> destination) => indices.AsSpan(0, destination.Length).TryCopyTo(destination);
    }

    // A primitive the guest culls (bit 31 of its export) draws nothing, whether it is culled through CullPrimitiveEXT or,
    // when that output would not fit the device's output memory, through degenerate indices; one it keeps covers the target.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void MeshDrawCullsThePrimitivesTheGuestCulls(bool culled, bool degenerateCulling) =>
        RenderMeshDraw(32, indexed: false, culled: culled, degenerateCulling: degenerateCulling);

    // Two instances share a workgroup and the third is alone in the next one: each of them covers the target, and the
    // instance after the last is not drawn.
    [Theory]
    [InlineData(0u, false, false)]
    [InlineData(1u, false, false)]
    [InlineData(2u, false, false)]
    [InlineData(3u, false, false)]
    [InlineData(1u, true, false)]
    [InlineData(2u, true, false)]
    [InlineData(3u, true, false)]
    [InlineData(1u, true, true)]
    [InlineData(2u, true, true)]
    [InlineData(3u, true, true)]
    public void MeshDrawPacksInstancesIntoAWorkgroup(uint coveringInstance, bool indirect, bool taskLaunched) =>
        RenderMeshDraw(64, indexed: false, indirect: indirect, taskLaunched: taskLaunched, gpuArguments: indirect,
            culled: coveringInstance == 3, coveringInstance: coveringInstance);

    private void RenderMeshDraw(uint waveSize, bool indexed, ulong? traceShaderAddress = null,
        bool indirect = false, bool wideIndices = false, bool taskLaunched = false, bool gpuArguments = false,
        bool culled = false, bool degenerateCulling = false, uint? coveringInstance = null, bool indexGroups = false)
    {
        var instances = (byte)(coveringInstance is null ? 1 : 3);
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        if (!_vulkan.SupportsMeshShaders || !_vulkan.SupportsDynamicRendering || _vulkan.SubgroupSize != 32 ||
            (taskLaunched && !_vulkan.SupportsTaskShaders))
        {
            Assert.False(GatePrerequisites.DeviceRequired, "This test requires mesh (and task) rendering with 32-lane subgroups.");
            return;
        }
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_supportsMeshShader", true);
        presenter.SetField("_supportsPreciseOcclusion", true);
        var command = (IntPtr)(void*)_vulkan.Vk.GetDeviceProcAddr(_vulkan.Device, "vkCmdDrawMeshTasksEXT");
        Assert.NotEqual(IntPtr.Zero, command);
        presenter.SetField("_cmdDrawMeshTasks", command);
        if (taskLaunched)
        {
            presenter.SetField("_supportsTaskShader", true);
            presenter.SetField("_meshShaderLimits", new MeshShaderLimits(128, 256, 256, 28672, 65535, 65535, 1u << 22, 128,
                32768, 49152, 1, 1, 128));
        }
        if (indirect)
        {
            var indirectCommand = (IntPtr)(void*)_vulkan.Vk.GetDeviceProcAddr(_vulkan.Device, "vkCmdDrawMeshTasksIndirectEXT");
            Assert.NotEqual(IntPtr.Zero, indirectCommand);
            presenter.SetField("_cmdDrawMeshTasksIndirect", indirectCommand);
        }
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        var banks = Banks(words);
        if (traceShaderAddress is { } shaderAddress) banks.Shader.Vertex.ExportAddress = shaderAddress;
        banks.Context.ShaderStages = 0x20;
        banks.Context.DepthCountControl = 0x100;
        var provider = new MeshFrameProgramProvider((IShaderPipelineHost)presenter.Instance, waveSize, taskLaunched, culled, degenerateCulling, coveringInstance, indexed, indexGroups);
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        if (indexed)
        {
            var indices = harness.MapBacked(0x10000, ReadWrite);
            if (indirect)
            {
                harness.Write(indices, wideIndices
                    ? [99, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0]
                    : [99, 0, 1, 0, 2, 0, 3, 0]);
                var arguments = harness.MapBacked(0x10000, ReadWrite);
                var sourceArguments = harness.MapBacked(0x10000, ReadWrite);
                harness.Write(sourceArguments, [3, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0,
                    255, 255, 255, 255, 0, 0, 0, 0]);
                presenter.Run(() => harness.Cache.CopyBuffer(arguments, sourceArguments, 20, false, false));
                var draw = new DrawIndexedArguments(0, 0, 4, indices, wideIndices ? 1u : 0u, 1, 0, 0,
                    DrawOffsetSource.Packet) with { IndirectArgumentsAddress = arguments };
                presenter.Run(() => executor.DrawIndexed(1, banks, draw));
                if (taskLaunched) RecordOnAWorker(presenter, provider, worker => worker.DrawIndexed(2, banks, draw));
            }
            else if (indexGroups)
            {
                harness.Write(indices, [.. Enumerable.Repeat(new byte[] { 9, 0 }, 15).SelectMany(index => index)]);
                var source = new FixedIndexSource([9, 0, 8, 0, 7, 0, 8, 0, 7, 0, 6, 0, 5, 0, 5, 0, 1, 0, 1, 0, 2, 0, 3, 0, 9, 0, 9, 0, 9, 0]);
                using var cache = new MeshIndexGroupCache(source, bytes => new GpuBuffer(_vulkan.DeviceInfo, harness.Scheduler,
                    GpuMemoryPlacement.StreamRing, 0, GpuBuffer.AddressedFlags, bytes), startThread: false);
                var request = new MeshIndexGroupRequest(indices, 15, 2, 4, 2);
                Assert.False(cache.TryGet(request, out _));
                cache.Update();
                Assert.False(cache.TryGet(request, out _));
                cache.BuildQueued();
                Assert.True(cache.TryGet(request, out var groups));
                Assert.Equal(3u, groups.GroupCount);
                presenter.SetField("_meshIndexGroups", cache);
                presenter.Run(() => executor.DrawIndexed(1, banks,
                    new DrawIndexedArguments(0, 0, 15, indices, 0, 1, -1, 0, DrawOffsetSource.Packet)));
                presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
                harness.Finish();
                presenter.SetField("_meshIndexGroups", null!);
            }
            else
            {
                harness.Write(indices, [1, 0, 2, 0, 3, 0]);
                presenter.Run(() => executor.DrawIndexed(1, banks,
                    new DrawIndexedArguments(0, 0, 3, indices, 0, 1, -1, 0, DrawOffsetSource.Packet)));
                Assert.Equal(0UL, presenter.HostBuffers.CachedBytes);
            }
        }
        else if (indirect)
        {
            var arguments = harness.MapBacked(0x10000, ReadWrite);
            if (gpuArguments)
            {
                var sourceArguments = harness.MapBacked(0x10000, ReadWrite);
                harness.Write(sourceArguments, [3, 0, 0, 0, instances, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
                presenter.Run(() => harness.Cache.CopyBuffer(arguments, sourceArguments, 16, false, false));
            }
            else
            {
                harness.Write(arguments, [3, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
            }

            var draw = Draw() with { IndirectArgumentsAddress = arguments };
            presenter.Run(() => executor.DrawAuto(1, banks, draw));
            if (gpuArguments) RecordOnAWorker(presenter, provider, worker => worker.DrawAuto(2, banks, draw));
        }
        else
        {
            presenter.Run(() => executor.DrawAuto(1, banks, Draw() with { InstanceCount = instances }));
        }
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        presenter.Run(() => presenter.InvokeMethod("WaitForAllGuestSubmissions"));
        if (indexed && !indirect) Assert.Equal(0UL, presenter.HostBuffers.CachedBytes);
        var pixels = harness.ReadImageBytes(TargetImage(presenter, words));
        Assert.All(Enumerable.Range(0, (int)(Size * Size)), index =>
        {
            if (culled) Assert.NotEqual(Red, BitConverter.ToUInt32(pixels, index * 4));
            else Assert.Equal(Red, BitConverter.ToUInt32(pixels, index * 4));
        });
        // The draw, and the eight that a worker repeats.
        var draws = indirect && (taskLaunched && indexed || gpuArguments) ? 9u : 1u;
        Assert.Equal(culled ? 0 : draws * Size * Size, CountedSamples(presenter));
        harness.Shutdown();
    }

    // Repeats a draw whose target and pipeline exist: a worker records it, so none is left to the render thread.
    private static void RecordOnAWorker(PresenterUnderTest presenter, IShaderPipelineProvider provider, Action<RenderExecutor> issue) =>
        presenter.Run(() =>
        {
            var host = (ICommandStreamHost)presenter.Instance;
            presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
            var sink = new SliceDrawSink();
            var executor = new RenderExecutor(presenter.RenderHost, provider, sink);
            var work = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDrawWork", System.Reflection.BindingFlags.NonPublic)!;
            var inline = 0;
            using var cutter = new ShortSliceTests.Cutter(presenter, record: _ => inline++);
            cutter.BindToPresenter();
            for (var index = 0; index < 8; index++)
            {
                issue(executor);
                cutter.Add((AgcExports.DeferredWork)Activator.CreateInstance(work, sink.Draw)!);
            }

            cutter.AsProducer(host.FlushSlice);
            Assert.True(Assert.Single(cutter.Cut()).Done.Wait(TimeSpan.FromSeconds(10)));
            cutter.Run();
            presenter.Harness.Scheduler.Finish();
            presenter.SetField("_commandThread", null!);
            Assert.Equal(0, inline);
        });

    private sealed class MeshFrameProgramProvider(IShaderPipelineHost host, uint waveSize, bool taskLaunched = false, bool culled = false,
        bool degenerateCulling = false, uint? coveringInstance = null, bool indexed = false, bool indexGroups = false, GraphicsPrograms? programs = null) : IShaderPipelineProvider
    {
        private GraphicsPrograms? _programs = programs;

        public bool MeshShadersSupported => true;

        public GraphicsPrograms GetMeshGraphicsPrograms(RegisterBanks banks, UserConfigRegisters userConfig,
            ReadOnlySpan<ColorComponentMap> targetExportMapping, bool pixelActive, bool depthBound)
        {
            if (_programs is not null) return _programs;
            var groupPrimitives = coveringInstance is null ? 1u : 2u;
            var instructions = new List<Gen5ShaderInstruction>();
            void Add(Gen5ShaderInstruction instruction) => instructions.Add(instruction with { Pc = (uint)instructions.Count * 8 });
            var vertex = 5u;
            if (coveringInstance is { } instance)
            {
                vertex = 15;
                Add(Vopc(0, "VCmpEqU32", Operand(instance), 8));
                Add(Vop2(0, "VCndmaskB32", vertex, Operand(0), Gen5Operand.Vector(5)));
            }
            Add(Vopc(0, "VCmpEqU32", Operand(1), vertex));
            Add(Vop2(0, "VCndmaskB32", 10, Operand(BitConverter.SingleToUInt32Bits(-1)), Operand(BitConverter.SingleToUInt32Bits(3))));
            Add(Vopc(0, "VCmpEqU32", Operand(2), vertex));
            Add(Vop2(0, "VCndmaskB32", 11, Operand(BitConverter.SingleToUInt32Bits(-1)), Operand(BitConverter.SingleToUInt32Bits(3))));
            Add(MoveVector(0, 12, 0));
            Add(MoveVector(0, 13, BitConverter.SingleToUInt32Bits(1)));
            Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Exp, "Exp", [0, 0],
                [Gen5Operand.Vector(10), Gen5Operand.Vector(11), Gen5Operand.Vector(12), Gen5Operand.Vector(13)], [],
                new Gen5ExportControl(12, 15, false, false, false)));
            if (coveringInstance is null)
            {
                Add(MoveVector(0, 14, (1u << 10) | (2u << 20) | (culled ? 0x80000000u : 0u)));
            }
            else
            {
                Add(Vop3(0, "VBfeU32", 14, Gen5Operand.Vector(0), Operand(2), Operand(9)));
                Add(Vop3(0, "VBfeU32", 16, Gen5Operand.Vector(0), Operand(18), Operand(9)));
                Add(Vop3(0, "VLshlOrU32", 14, Gen5Operand.Vector(16), Operand(10), Gen5Operand.Vector(14)));
                Add(Vop3(0, "VLshlOrU32", 14, Gen5Operand.Vector(1), Operand(18), Gen5Operand.Vector(14)));
            }
            Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Exp, "Exp", [0, 0],
                [Gen5Operand.Vector(14), Gen5Operand.Vector(14), Gen5Operand.Vector(14), Gen5Operand.Vector(14)], [],
                new Gen5ExportControl(20, 1, false, true, false)));
            if (coveringInstance is null)
            {
                Add(MoveScalar(0, 124, 3 | (1u << 12)));
            }
            else
            {
                Add(Sop2(0, "SBfeU32", 4, Gen5Operand.Scalar(2), Operand((9u << 16) | 12)));
                Add(Sop2(0, "SBfeU32", 5, Gen5Operand.Scalar(2), Operand((9u << 16) | 22)));
                Add(Sop2(0, "SLshlB32", 5, Gen5Operand.Scalar(5), Operand(12)));
                Add(Sop2(0, "SOrB32", 124, Gen5Operand.Scalar(4), Gen5Operand.Scalar(5)));
            }
            Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Sopp, "SSendmsg", [0xBF900009], [], [], null));
            Add(EndProgram(0));
            var program = Program([.. instructions]);
            var plan = ShaderResourcePlan.Extract(program, ShaderStage.Mesh, 1, 0, 0, waveSize: waveSize);
            var resources = ResourceMaterializer.ApplyTo(plan, ResourceSpecialization.Default(plan.Info));
            var layout = BindingLayout.Allocate(resources.Info, [], false, false, false, 0, usesMeshDrawParameters: true);
            var request = new ShaderCompileRequest(plan, resources, layout)
            {
                WaveSize = waveSize, LocalSizeX = waveSize,
                Mesh = new MeshShaderConfiguration(3 * groupPrimitives, groupPrimitives, 0, groupPrimitives, 3 * groupPrimitives, 0, false, 32, TaskLaunched: taskLaunched, TaskIndexed: taskLaunched && indexed,
                    CullsByDegenerateIndices: degenerateCulling, IndexGroups: indexGroups),
            };
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var error), error);
            var meshProgram = new ShaderProgram(1, host.CreateShaderModule(
                new VulkanCompiledGuestShader(compiled.Spirv), ShaderStage.Mesh, 1, 1));
            var pixelProgram = new ShaderProgram(2, host.CreateShaderModule(new VulkanCompiledGuestShader(
                SpirvFixedShaders.CreateSolidFragment(1, 0, 0, 1)), ShaderStage.Pixel, 2, 2));
            var meshInfo = new ShaderProgramInfo
            {
                Stage = ShaderStageKind.Mesh, Hash = 1, Resources = resources, Bindings = layout,
                MeshTask = taskLaunched ? new MeshTaskLaunchInfo(groupPrimitives, false, PackInstances: true, Indexed: indexed) : null,
            };
            return _programs = new GraphicsPrograms
            {
                Vertex = meshProgram, Pixel = pixelProgram,
                VertexInput = new VertexInputInfo { Stage = new ShaderStageResources(meshInfo, new() { UserData = [] }) },
                PixelInput = new PixelInputInfo
                {
                    Stage = new ShaderStageResources(FixedProgramProvider.EmptyProgram(ShaderStageKind.Pixel, 2), new() { UserData = [] }),
                },
                MeshInput = new MeshDrawConfiguration
                {
                    Geometry = new GuestGeometryConfiguration
                    {
                        WaveSize = waveSize, ThreadsPerGroup = waveSize, InputPrimitiveCountPerWorkgroup = groupPrimitives,
                        InputVertexCountPerWorkgroup = 3 * groupPrimitives,
                        TaskLaunched = taskLaunched,
                        TaskIndexed = taskLaunched && indexed,
                        SharedVertexCapacity = indexGroups ? 4u : 0,
                        SharedPrimitiveCapacity = indexGroups ? 2u : 0,
                    },
                    Execution = new MeshExecutionLimits { MaxGroupCountX = 65535, MaxGroupCountY = 65535, MaxGroupTotalCount = 65535 },
                },
            };
        }

        public GraphicsPrograms GetGraphicsPrograms(RegisterBanks banks, ReadOnlySpan<ColorComponentMap> targetExportMapping,
            bool pixelActive, bool depthBound) => _programs is { MeshInput: null } vertex ? vertex : throw new InvalidOperationException("The test requires mesh programs.");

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
