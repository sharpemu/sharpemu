// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Pipelines;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Tests.VideoOut;

// The executor over the presenter's render host on a real device: each draw renders the guest bytes it was recorded with.
[Collection(SchedulingStateCollection.Name)]
public sealed unsafe partial class RenderHostDeviceTests : IClassFixture<HeadlessVulkanFixture>
{
    private const uint Size = 64;
    private const uint VertexStride = 8;
    private const uint VertexCount = 3;
    private const uint Red = 0xFF0000FF;

    private readonly HeadlessVulkan? _vulkan;

    private static bool DefersGlobalBarriers =>
        (bool)PresenterUnderTest.RecordingHostType.GetField("DeferGlobalBarriers", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;

    private static (ShaderPipelineCache, RegisterBanks) DispatchWithScalars(uint[] shader, ReadOnlySpan<uint> scalars)
    {
        var guest = new PipelineTestGuest();
        const ulong code = PipelineTestGuest.MemoryBase + 0x1000;
        guest.RegisterProgram(code, code + 0x1000, shader);
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        var compute = banks.Shader.Compute;
        compute.Address = code;
        compute.ThreadsX = compute.ThreadsY = compute.ThreadsZ = 1;
        compute.UserScalarCount = (byte)scalars.Length;
        compute.UserScalars.SetRange(0, scalars, UserScalarKind.Unknown);
        return (new ShaderPipelineCache(guest.Context, guest.Host, guest.Compiler, guest.Registry), banks);
    }

    [Fact]
    public void DirectDispatchUpdatesThePointCopyOfASharedSampler()
    {
        if (_vulkan is null) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        // Two 2D images, one floating point and one integer, share s[16:19].
        static uint[] Image(uint address, uint format) =>
            [address, format << 20, 3 | 3 << 14, 9u << 28 | DescriptorConstants.IdentityDestinationSelect, 0, 0, 0, 0];
        var (cache, banks) = DispatchWithScalars([0xF09C0F08, 0x00800400, 0xF09C0F08, 0x00820800, 0xBF810000],
            [.. Image(0x1000, 22), .. Image(0x2000, 21), 0, 0xFFF000, 0, 0]);
        var compute = banks.Shader.Compute;
        var original = cache.GetComputeProgram(banks, 0x8041, 1, 1, 1).Input.Stage.Resources.Samplers;
        var kept = Assert.IsType<KeptComputeProgram>(cache.FindWorkerRebind(compute, 0x8041));
        compute.UserScalars.Set(17, 0xFFE000, UserScalarKind.Unknown);
        ComputeProgram? Resolve() => cache.TryDirectDispatch((ICommandStreamHost)presenter.Instance, kept, compute, 1, 1, 1, false);
        var changed = Assert.IsType<ComputeProgram>(Resolve());
        Assert.Same(changed, Resolve());
        var samplers = changed.Input.Stage.Resources.Samplers;
        Assert.Equal(0xFFF000u, original[1][1]);
        Assert.Equal(0xFFE000u, samplers[0][1]);
        Assert.Equal(0xFFE000u, samplers[1][1]);
    }

    // Images beside the exact extent of formatted stores stay where they are, however the dispatch is resolved.
    [Fact]
    public void DirectDispatchNamesTheExtentOfItsFormattedStores()
    {
        if (_vulkan is null) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        // Every thread copies one word from the records of s[0:3] to those of s[4:7].
        var (cache, banks) = DispatchWithScalars([0xD7460004, 0x04010C0C, 0xE00C2000, 0x80000004, 0xBF8C3F70, 0xE01C2000, 0x80010004, 0xBF810000],
            [0x10000, 4 << 16, 6400, 0x14004, 0x20000, 4 << 16, 6400, 0x14004, 0, 0, 0, 0]);
        var compute = banks.Shader.Compute;
        compute.ThreadsX = 64;
        compute.ThreadGroupIdXEnable = true;
        var full = cache.GetComputeProgram(banks, 0x8041, 2, 1, 1).BoundedWrite;
        Assert.Equal((0x20000UL, 512UL), (full!.Address, full.ByteCount));
        var kept = Assert.IsType<KeptComputeProgram>(cache.FindWorkerRebind(compute, 0x8041));
        foreach (var groups in new uint[] { 2, 3, 3 })
        {
            var direct = cache.TryDirectDispatch((ICommandStreamHost)presenter.Instance, kept, compute, groups, 1, 1, false)!.BoundedWrite;
            Assert.Equal((0x20000UL, groups * 256UL), (direct!.Address, direct.ByteCount));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectDispatchRechecksWriteRanges(bool addressStore)
    {
        if (_vulkan is null) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        const uint initiator = 0x8061;
        var (cache, banks) = DispatchWithScalars(addressStore
            ? [0x7E020281, 0xDCC88000, 0x00000100, 0xBF810000]
            : [0x7E000281, 0xE0C80000, 0x80000000, 0xBF810000], [0x1000, 1, 4, 0]);
        var compute = banks.Shader.Compute;
        var small = cache.GetComputeProgram(banks, initiator, 1, 1, 1);
        var kept = Assert.IsType<KeptComputeProgram>(cache.FindWorkerRebind(compute, initiator));
        ComputeProgram? Resolve(uint x) => cache.TryDirectDispatch((ICommandStreamHost)presenter.Instance, kept, compute, x, 1, 1, false);

        var first = Assert.IsType<ComputeProgram>(Resolve(2));
        compute.UserScalars.Set(0, 0x2000, UserScalarKind.Unknown);
        var moved = Assert.IsType<ComputeProgram>(Resolve(3));
        if (addressStore)
        {
            Assert.False(ShaderPipelineCache.CanDefer(kept));
            var range = Assert.Single(moved.Input.Stage.Resources.DeviceAddressRanges);
            Assert.True(range.Written && range.Planned);
            Assert.Equal((uint)range.Base, moved.Input.Stage.Resources.FlattenedResourceTable[^3]);
            Assert.NotEqual(first.Input.Stage.Resources.FlattenedResourceTable[^3], (uint)range.Base);
            var table = moved.Input.Stage.Program!.Bindings!.Find(DescriptorBindingKind.FlattenedResourceTable);
            Assert.Equal(DescriptorType.UniformBuffer, DescriptorWriter.DescriptorType(table!));
            return;
        }

        Assert.Equal(0x1000u, first.Input.Stage.Resources.Buffers[0][0]);
        Assert.Equal(0x2000u, moved.Input.Stage.Resources.Buffers[0][0]);
        compute.UserScalars.Set(2, 16u << 20, UserScalarKind.Unknown);
        Assert.Null(Resolve(3));
        var large = cache.GetComputeProgram(banks, initiator, 3, 1, 1);
        Assert.NotEqual(small.Program.Id, large.Program.Id);
        var repeated = Assert.IsType<ComputeProgram>(Resolve(3));
        Assert.Equal(large.Program.Id, repeated.Program.Id);
        Assert.NotNull(repeated.Input.Stage.Program!.Bindings!.Find(DescriptorBindingKind.StoredPages));
    }

    [Fact]
    public void IndirectCommandDataRechecksDirtyBytesAndPendingWritesOnTheSamePage()
    {
        if (_vulkan is null) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        presenter.Run(() =>
        {
            var pending = translation.PendingWrites!;
            _ = harness.Cache.ObtainBuffer(address + 32, 20, isWritten: true);
            Assert.True(host.HasGpuWrittenCommandData(address + 32, 20));
            Assert.True(host.HasGpuWrittenCommandData(address + 51, 4));
            Assert.False(host.HasGpuWrittenCommandData(address + 52, 4));

            pending.Mark(address + 64, 12, 1);
            Assert.True(host.HasGpuWrittenCommandData(address + 32, 20));
            Assert.True(host.HasGpuWrittenCommandData(address + 64, 12));
            pending.Release(1);
            Assert.False(host.HasGpuWrittenCommandData(address + 64, 12));

            harness.Cache.NoteKnownGpuContents(address + 32, [1u, 2u, 3u]);
            harness.Scheduler.Finish();
            Assert.True(host.HasGpuWrittenCommandData(address + 44, 8));
            Assert.False(host.HasGpuWrittenCommandData(address + 32, 12));

            Assert.True(harness.Store.MarkCpuWrite(address, 8));
            Assert.False(presenter.RenderHost.MayHoldGpuWrites(address, 8));
            harness.Cache.NoteDeviceAddressWrites(address, 8);
            Assert.False(host.HasGpuWrittenCommandData(address, 8));
            Assert.True(presenter.RenderHost.MayHoldGpuWrites(address, 8));
        });
        harness.Shutdown();
    }

    [Fact]
    public void GlobalBarrierEndsDynamicRendering()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        presenter.Run(() =>
        {
            var state = new RenderingState { Width = 1, Height = 1, Layers = 1, Samples = 1 };
            presenter.RenderHost.PrepareMemoryWritingDraw();
            presenter.RenderHost.BeginRendering(in state);
            ((ICommandStreamHost)presenter.Instance).EmitGlobalBarrier();
            Assert.False(presenter.GetField<bool>("_renderingActive"));
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void GlobalBarrierInAnAttachmentOnlyScopeWaitsForTheScopeToEnd()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        presenter.Run(() =>
        {
            var state = new RenderingState { Width = 1, Height = 1, Layers = 1, Samples = 1 };
            presenter.RenderHost.BeginRendering(in state);
            var chain = presenter.RenderHost.DispatchChain!;
            Gpu.Rendering.DispatchChainTests.StoreAnywhereBehindAGuardPass(chain);
            Assert.True(chain.HoldsGuardedArguments(0, 12));
            ((ICommandStreamHost)presenter.Instance).EmitGlobalBarrier();
            Assert.False(chain.HoldsGuardedArguments(0, 12));
            Assert.Equal(DefersGlobalBarriers, presenter.GetField<bool>("_renderingActive"));
            Assert.Equal(DefersGlobalBarriers, presenter.GetField<bool>("_globalBarrierAfterRendering"));

            presenter.RenderHost.PrepareMemoryWritingDraw();
            Assert.False(presenter.GetField<bool>("_renderingActive"));
            Assert.False(presenter.GetField<bool>("_globalBarrierAfterRendering"));

            var batches = PresenterUnderTest.RecordingHostType.GetField("BatchBarriers",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            if (!DefersGlobalBarriers || !(bool)batches.GetValue(null)!) return;
            var current = presenter.Harness.Scheduler.Current;
            // A wait of the guest ends the scope of a draw that stored, and what follows waits for it.
            presenter.RenderHost.BeginRendering(in state);
            var recorded = current.RecordedBarriers;
            presenter.InvokeMethod("NoteGuestSyncs", 1L);
            Assert.False(presenter.GetField<bool>("_renderingActive"));
            _ = current.Handle;
            Assert.Equal(recorded + 1, current.RecordedBarriers);
            ((ICommandStreamHost)presenter.Instance).EmitGlobalBarrier();
            presenter.SetField("_worker", true);
            presenter.SetField("_workerBuffer", current);
            presenter.SetField("_writerScopes", true);
            try
            {
                // A worker must record the entry barrier. Only the next writer can omit it.
                var entry = current.RecordedBarriers;
                for (var i = 0; i < 2; i++)
                {
                    presenter.RenderHost.PrepareMemoryWritingDraw();
                    presenter.RenderHost.BeginRendering(in state);
                    Assert.Equal(entry + i + 1, current.RecordedBarriers);
                    presenter.InvokeMethod("RecordGuestCacheFlush");
                    Assert.False(presenter.GetField<bool>("_renderingActive"));
                    _ = current.Handle;
                    Assert.Equal(entry + i + 2, current.RecordedBarriers);
                }
            }
            finally
            {
                presenter.SetField("_worker", false);
                presenter.SetField("_workerBuffer", null!);
            }
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void BeginPreparation_AcquiresMovieFrameOnceAndRetainsItUntilReplacement()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var bridgeType = typeof(SharpEmu.Libs.Media.HostMovieBridge);
        var fieldNames = new[] { "_activePath", "_activeInfo", "_frameBuffer", "_frameBufferPresented", "_playback", "_frameSerial" };
        var fields = fieldNames.Select(name => bridgeType.GetField(name,
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!).ToArray();
        var savedValues = fields.Select(field => field.GetValue(null)).ToArray();
        try
        {
            byte[] firstFrame = [10, 20, 30, 255];
            fields[0].SetValue(null, "movie.bk2");
            fields[1].SetValue(null, new SharpEmu.Libs.Media.HostMovieBridge.Bink2MovieInfo(1, 1, 30, 1));
            fields[2].SetValue(null, firstFrame);
            fields[3].SetValue(null, false);
            fields[4].SetValue(null, null);
            fields[5].SetValue(null, 100L);
            presenter.Run(() =>
            {
                using (presenter.RenderHost.BeginPreparation())
                {
                    Assert.Same(firstFrame, presenter.GetField<byte[]>("_hostMovieFramePixels"));
                    Assert.Equal(101L, presenter.GetField<long>("_hostMovieFrameSerial"));
                    Assert.Equal(1u, presenter.GetField<uint>("_hostMovieFrameWidth"));
                }

                using (presenter.RenderHost.BeginPreparation())
                {
                    Assert.Equal(101L, presenter.GetField<long>("_hostMovieFrameSerial"));
                }

                fields[2].SetValue(null, null);
                using (presenter.RenderHost.BeginPreparation())
                {
                    Assert.Same(firstFrame, presenter.GetField<byte[]>("_hostMovieFramePixels"));
                }

                byte[] nextFrame = [40, 50, 60, 255];
                fields[2].SetValue(null, nextFrame);
                fields[3].SetValue(null, false);
                using (presenter.RenderHost.BeginPreparation())
                {
                    Assert.Same(nextFrame, presenter.GetField<byte[]>("_hostMovieFramePixels"));
                    Assert.Equal(102L, presenter.GetField<long>("_hostMovieFrameSerial"));
                }
            });
        }
        finally
        {
            for (var index = 0; index < fields.Length; index++) fields[index].SetValue(null, savedValues[index]);
        }

        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    public RenderHostDeviceTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    // One float2 position program and one solid red pixel program over empty resource plans.
    private sealed class FixedProgramProvider(IShaderPipelineHost host, ulong vertexAddress, bool pushData = false,
        byte[]? interpolationShader = null, uint vertexCount = VertexCount,
        byte[]? vertexShader = null, uint vertexComponents = 2, uint vertexStride = VertexStride,
        bool announcePixelProgram = false, bool throughWorkers = false, ulong firstProgramId = 1,
        uint positionClipPlaneCount = 0) : IShaderPipelineProvider
    {
        private const uint Float2Format = 64;
        private static readonly uint[] UserRegisters = [0, 1];
        private readonly ShaderProgramInfo _vertex = EmptyProgram(ShaderStageKind.Vertex, 1, fetchComponents: vertexComponents,
            userDataRegisters: pushData ? UserRegisters : null, pushDataStart: 2, positionClipPlaneCount: positionClipPlaneCount);
        private readonly ShaderProgramInfo _pixel = EmptyProgram(ShaderStageKind.Pixel, 2, userDataRegisters: pushData ? UserRegisters : null);
        private readonly ResourceSnapshot _snapshot = new() { UserData = pushData ? [0x11, 0x22] : [] };
        private ShaderProgram _vertexProgram;
        private ShaderProgram _pixelProgram;

        internal static ShaderProgramInfo EmptyProgram(ShaderStageKind stage, ulong hash, ShaderResourceInfo? info = null,
            uint fetchComponents = 0, uint[]? userDataRegisters = null, uint pushDataStart = 0, uint positionClipPlaneCount = 0)
        {
            info ??= new ShaderResourceInfo();
            var program = new ShaderProgramInfo
            {
                Stage = stage,
                Hash = hash,
                UserDataCount = (uint)(userDataRegisters?.Length ?? 0),
                Resources = new SpecializedResourceInfo { Info = info },
                Bindings = BindingLayout.Allocate(info, userDataRegisters ?? [], usesGlobalDataShare: false,
                    usesFlattenedTable: false, usesShaderBase: false, pushDataStart, positionClipPlaneCount: positionClipPlaneCount),
            };
            program.VertexFetchComponents[0] = (byte)fetchComponents;
            return program;
        }

        public bool UsesPushData => _vertex.Bindings!.UsesPushData && _pixel.Bindings!.UsesPushData;

        // Modules are created on the worker with the first draw, like the cache does.
        private void EnsureModules()
        {
            if (_vertexProgram.IsValid)
            {
                return;
            }

            // A presenter takes each program id once: two providers on one presenter need distinct first ids.
            var pixelId = firstProgramId + 1;
            _vertexProgram = new ShaderProgram(firstProgramId, host.CreateShaderModule(new VulkanCompiledGuestShader(
                vertexShader ?? CreatePositionVertexShader(interpolationShader is not null)), ShaderStage.Vertex, firstProgramId, firstProgramId));
            _pixelProgram = new ShaderProgram(pixelId, host.CreateShaderModule(new VulkanCompiledGuestShader(
                interpolationShader ?? SpirvFixedShaders.CreateSolidFragment(1f, 0f, 0f, 1f)), ShaderStage.Pixel, pixelId, pixelId));
            if (announcePixelProgram)
            {
                host.PixelProgramCreated(_pixel, _pixelProgram.Module);
            }
        }

        public void CreateModules() => EnsureModules();

        public GraphicsPrograms GetGraphicsPrograms(
            RegisterBanks banks,
            ReadOnlySpan<ColorComponentMap> targetExportMapping,
            bool pixelActive,
            bool depthBound)
        {
            EnsureModules();
            return new()
            {
                Vertex = _vertexProgram,
                Pixel = _pixelProgram,
                VertexInput = new VertexInputInfo
                {
                    Buffers = [new VertexInputBuffer(vertexAddress, vertexStride, vertexCount)],
                    Attributes = [new VertexAttributeResource(new BufferDescriptorWords((uint)vertexAddress, (uint)(vertexAddress >> 32) | (vertexStride << 16), vertexCount, (vertexComponents == 4 ? 77u : Float2Format) << 12), 0, (int)vertexComponents, 0, 0, 0, 0)],
                    Stage = new ShaderStageResources(_vertex, _snapshot) { PositionClipPlanes = PositionClipPlanes },
                },
                PixelInput = new PixelInputInfo { InputCount = 0, Stage = FragmentResources ?? new ShaderStageResources(_pixel, _snapshot) },
            };
        }

        public PipelineHandle CreateGraphicsPipeline(
            ReadOnlySpan<ColorTargetState> colors,
            in DepthAttachmentState depth,
            VertexInputInfo vertexInput,
            PixelInputInfo? pixelInput,
            ContextRegisters context,
            in RenderingState rendering,
            PrimitiveTopology topology,
            bool primitiveRestartEnabled,
            bool disableBlending,
            ShaderProgram vertexProgram,
            ShaderProgram pixelProgram)
        {
            var description = ShaderPipelineCache.BuildGraphicsDescription(
                colors, in depth, vertexInput, pixelInput, context, in rendering, topology, primitiveRestartEnabled, disableBlending,
                vertexProgram, pixelProgram, host.NoAttachmentSampleCounts);
            if (!throughWorkers)
            {
                return host.CreateGraphicsPipeline(description);
            }

            // As the pipeline cache does: the pipeline builds on a worker and the draw waits for it.
            PipelineHandle handle;
            while (!host.TryCreateGraphicsPipeline(description, out handle))
            {
                host.WaitForGraphicsPipeline(description);
            }

            return handle;
        }

        public Vector4[]? PositionClipPlanes { get; init; }
        public ShaderStageResources? FragmentResources { get; set; }
        public ComputeProgram? Compute { get; init; }

        // Compute pipelines come from the presenter's TryCreateComputePipeline, one per program as the pipeline cache keeps
        // them, instead of a new pipeline from CreateComputePipeline for each dispatch.
        public bool ComputeThroughPresenter { get; init; }

        public int ComputePipelinesCreated { get; private set; }

        private readonly Dictionary<ulong, PipelineHandle> _computePipelines = [];

        public bool TryCreateComputePipeline(ComputeInputInfo input, ShaderProgram program, out PipelineHandle handle)
        {
            if (ComputeThroughPresenter)
            {
                if (_computePipelines.TryGetValue(program.Id, out handle)) return true;
                if (!host.TryCreateComputePipeline(new ComputePipelineDescription
                    {
                        Program = program, Stage = input.Stage.Program!, Input = input,
                    }, out handle))
                {
                    return false;
                }

                _computePipelines.Add(program.Id, handle);
                ComputePipelinesCreated++;
                return true;
            }
            handle = CreateComputePipeline(input, program);
            return true;
        }

        public ComputeProgram GetComputeProgram(ComputeStageRegisters compute, ShaderInterfaceRegisters shaderInterface, uint dispatchInitiator, uint dimensionX, uint dimensionY, uint dimensionZ) =>
            Compute ?? throw new InvalidOperationException("The test provider has no compute program.");

        public PipelineHandle CreateComputePipeline(ComputeInputInfo input, ShaderProgram program)
        {
            if (Compute is null) throw new InvalidOperationException("The test provider has no compute pipeline.");
            if (ComputeThroughPresenter)
            {
                PipelineHandle handle;
                while (!TryCreateComputePipeline(input, program, out handle)) Thread.Yield();
                return handle;
            }

            return host.CreateComputePipeline(new ComputePipelineDescription
            {
                Program = program, Stage = input.Stage.Program!, Input = input,
            });
        }
    }

    // position = (input.xy, z, 1)
    private static byte[] CreatePositionVertexShader(bool interpolationOutput = false, bool varyY = false, float z = 0f)
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        var voidType = module.TypeVoid();
        var floatType = module.TypeFloat(32);
        var vec2Type = module.TypeVector(floatType, 2);
        var vec4Type = module.TypeVector(floatType, 4);
        var inputPointer = module.TypePointer(SpirvStorageClass.Input, vec2Type);
        var outputPointer = module.TypePointer(SpirvStorageClass.Output, vec4Type);
        var input = module.AddGlobalVariable(inputPointer, SpirvStorageClass.Input);
        module.AddDecoration(input, SpirvDecoration.Location, 0);
        var position = module.AddGlobalVariable(outputPointer, SpirvStorageClass.Output);
        module.AddDecoration(position, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.Position);
        uint parameter = 0;
        if (interpolationOutput)
        {
            parameter = module.AddGlobalVariable(outputPointer, SpirvStorageClass.Output);
            module.AddDecoration(parameter, SpirvDecoration.Location, 0);
        }
        var functionType = module.TypeFunction(voidType);
        var main = module.BeginFunction(voidType, functionType);
        module.AddLabel();
        var value = module.AddInstruction(SpirvOp.Load, vec2Type, input);
        var x = module.AddInstruction(SpirvOp.CompositeExtract, floatType, value, 0);
        var y = module.AddInstruction(SpirvOp.CompositeExtract, floatType, value, 1);
        var composed = module.AddInstruction(
            SpirvOp.CompositeConstruct, vec4Type, x, y, module.ConstantFloat(floatType, z), module.ConstantFloat(floatType, 1f));
        module.AddStatement(SpirvOp.Store, position, composed);
        if (interpolationOutput)
        {
            var component = module.AddInstruction(SpirvOp.FAdd, floatType,
                module.AddInstruction(SpirvOp.FMul, floatType, varyY ? y : x, module.ConstantFloat(floatType, 0.125f)),
                module.ConstantFloat(floatType, 0.375f));
            var output = module.AddInstruction(SpirvOp.CompositeConstruct, vec4Type,
                component, component, component, component);
            module.AddStatement(SpirvOp.Store, parameter, output);
        }
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.Vertex, main, "main",
            interpolationOutput ? [input, position, parameter] : [input, position]);
        return module.Build();
    }

    private static byte[] Triangle(float x0, float y0, float x1, float y1, float x2, float y2)
    {
        var bytes = new byte[VertexCount * VertexStride];
        Span<float> values = [x0, y0, x1, y1, x2, y2];
        for (var index = 0; index < values.Length; index++)
        {
            BitConverter.TryWriteBytes(bytes.AsSpan(index * sizeof(float)), values[index]);
        }

        return bytes;
    }

    private static RegisterBanks Banks(ColorTargetWords target)
    {
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        var context = banks.Context;
        context.ColorTargets[0] = target;
        context.RenderTargetMask = 0xF;
        context.ShaderInterface.ColorShaderMask = 0xF;
        context.ScreenViewport.Primary = new ViewportRegisters
        {
            XScale = Size / 2f,
            XOffset = Size / 2f,
            YScale = Size / 2f,
            YOffset = Size / 2f,
            ZScale = 0.5f,
            ZOffset = 0.5f,
            MaxDepth = 1,
        };
        banks.Shader.Vertex.ExportAddress = 0x1000;
        banks.Shader.Pixel.Address = 0x2000;
        banks.UserConfig.PrimitiveType = 4;
        return banks;
    }

    private static DrawAutoArguments Draw() => new(0, 0, VertexCount, 1, 0, 0, DrawOffsetSource.Packet);

    private static uint Pixel(byte[] bytes, uint x, uint y) => BitConverter.ToUInt32(bytes, (int)(((y * Size) + x) * 4));

    [Theory]
    [InlineData(ChannelLayout.Bits5_6_5, false, 0x001F)]
    [InlineData(ChannelLayout.Bits5_5_5_1, true, 0x801F)]
    public void PackedTargetsBlendGuestRedIntoTheLowFiveBits(ChannelLayout layout, bool oneMinus, ushort expected)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var words = RegisterWords.Color(target, Size, Size, layout: layout);
        var banks = Banks(words);
        banks.Context.BlendColor = oneMinus ? new() { Green = 1, Blue = 1 } : new() { Red = 1, Alpha = 1 };
        banks.Context.BlendControls[0] = new() { Enable = true, SeparateAlpha = false, ColorSourceFactor = (byte)(oneMinus ? 14 : 13) };
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: SpirvFixedShaders.CreateSolidFragment(1, 1, 1, 1), vertexShader: CreatePositionVertexShader());
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        presenter.Run(() => executor.DrawAuto(1, banks, Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var pixels = harness.ReadImageBytes(TargetImage(presenter, words));
        Assert.Equal(expected, BitConverter.ToUInt16(pixels, (int)((Size / 2 * Size + Size / 2) * 2)));
        harness.Shutdown();
        _vulkan!.AssertNoValidationMessages();
    }

    private static CachedImage TargetImage(PresenterUnderTest presenter, ColorTargetWords words)
    {
        var resolution = ImageRequestBuilders.ColorTarget(words, 0xF, 0, ignoreTargetMask: false)!.Value;
        return presenter.Run(() =>
        {
            var request = resolution.Request;
            return presenter.Harness.Images.GetImage(presenter.Harness.Images.FindImage(ref request));
        });
    }

    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(_vulkan))]
    private bool Ready()
    {
        if (!GatePrerequisites.Ready(_vulkan))
        {
            return false;
        }

        if (!_vulkan.SupportsDynamicRendering)
        {
            Console.Error.WriteLine("[TEST][SKIP] The device lacks dynamic rendering or the extended dynamic state extensions.");
            return false;
        }

        return true;
    }

    [Theory]
    [InlineData(ShaderStageKind.Vertex, 1u)]
    [InlineData(ShaderStageKind.Pixel, 1u)]
    [InlineData(ShaderStageKind.Compute, 1u)]
    [InlineData(ShaderStageKind.Vertex, 64u)]
    [InlineData(ShaderStageKind.Pixel, 64u)]
    [InlineData(ShaderStageKind.Compute, 64u)]
    public void PrepareBindings_ReplacesAnIncompatibleImageType(ShaderStageKind stage, uint width)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var info = new ShaderResourceInfo
        {
            Images = [new ImageResource
            {
                Dimension = ImageDimension.Dim2D,
                ResourceClass = global::SharpEmu.ShaderCompiler.Resources.ImageResourceClass.Sampled,
                NumericClass = ImageNumericClass.Float,
                Read = true,
            }],
        };
        var program = FixedProgramProvider.EmptyProgram(stage, 0x1234, info);
        var words = RegisterWords.Texture(address, GuestPixelFormat.Bits8_8_8_8UNorm, width, 1);
        var snapshot = new ResourceSnapshot { Images = [words] };
        presenter.Run(() =>
        {
            using var preparation = presenter.RenderHost.BeginPreparation();
            var request = ImageRequestBuilders.Texture(words, new ShaderImageShape(false, false, false, false, TextureNumericClass.Float)).Request;
            var description = request.Description;
            description.Type = GuestImageType.Color1D;
            var identifier = harness.Images.InsertImageForTest(description);
            var image = harness.Images.GetImage(identifier);
            Assert.Equal(ImageType.Type1D, image.Backing.ImageType);
            Assert.Equal(ImageViewType.Type2D, request.View.Type);
            Assert.False(image.SupportsViewType(request.View));
            var prepared = presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot));
            presenter.RenderHost.BindResources(prepared);
            var replacementIdentifier = harness.Images.FindImage(ref request);
            Assert.NotEqual(identifier, replacementIdentifier);
            Assert.Equal(ImageType.Type2D, harness.Images.GetImage(replacementIdentifier).Backing.ImageType);
            Assert.True(harness.Images.GetImage(replacementIdentifier).SupportsViewType(request.View));
        });
        presenter.Run(presenter.RenderHost.ResetBindings);
        harness.Finish();
        harness.Shutdown();
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public void PrepareBindings_InvalidatesImagesAccordingToWriteTypeAndOwnership(bool formatted, bool writable, bool gpuOwned)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var image = TargetImage(presenter, RegisterWords.Color(address, Size, Size));
        var info = new ShaderResourceInfo { Buffers = [new BufferResource { Read = true, Written = writable, Formatted = formatted, MaxByteExtent = 0x10000 }] };
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 3, info);
        var snapshot = new ResourceSnapshot { Buffers = [[(uint)address, (uint)(address >> 32), 0x10000, 0]] };
        presenter.Run(() =>
        {
            if (gpuOwned) image.MarkGpuModified();
            Assert.False(image.IsBufferModified);
            using var preparation = presenter.RenderHost.BeginPreparation();
            var prepared = presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot));
            presenter.RenderHost.BindResources(prepared);
            Assert.Equal(writable && (formatted || !gpuOwned), image.IsBufferModified);
            Assert.Equal(gpuOwned && !(formatted && writable), image.IsGpuModified);
        });
        harness.Finish();
        harness.Shutdown();
    }

    // A formatted written binding can be a window much larger than what its shader writes. A GPU-written image it
    // covers whole without starting at it loses its ownership to the buffer, and its next acquisition uploads it from
    // there: the buffer must hold the image's contents, with only the shader's own bytes over them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrepareBindings_FormattedWriteOverAWholeGpuImageKeepsTheBytesItDoesNotWrite(bool shaderWritesPart)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var request = ImageRequestBuilders.ColorTarget(RegisterWords.Color(address + 0x8000, Size, Size), 0xF, 0, ignoreTargetMask: false)!.Value.Request;
        var identifier = presenter.Run(() => harness.Images.FindImage(ref request));
        var image = presenter.Run(() => harness.Images.GetImage(identifier));
        var range = image.Description.Data;
        Assert.True(presenter.Run(() => harness.Images.TryClearImageFromBuffer(range.Address, range.Size, 0x11111111)));
        Assert.True(image.IsGpuModified);
        var info = new ShaderResourceInfo { Buffers = [new BufferResource { Read = true, Written = true, Formatted = true, MaxByteExtent = 0x20000 }] };
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 3, info);
        var snapshot = new ResourceSnapshot { Buffers = [[(uint)address, (uint)(address >> 32), 0x20000, 0]] };
        presenter.Run(() =>
        {
            using var preparation = presenter.RenderHost.BeginPreparation();
            var prepared = presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot));
            presenter.RenderHost.BindResources(prepared);
            if (shaderWritesPart)
            {
                var (bound, offset) = harness.Cache.ObtainBuffer(range.Address + 0x100, 4, isWritten: true, isTexelBuffer: true);
                bound.Fill(offset, 4, 0x55667788);
            }
        });
        presenter.Run(() => harness.Images.RefreshImage(identifier));
        presenter.Run(presenter.RenderHost.ResetBindings);
        harness.Finish();

        var pixels = harness.ReadImageBytes(image);
        var values = Enumerable.Range(0, (int)(Size * Size)).Select(index => BitConverter.ToUInt32(pixels, index * 4)).ToArray();
        var written = shaderWritesPart ? 1 : 0;
        Assert.Equal(written, values.Count(value => value == 0x55667788u));
        Assert.Equal((int)(Size * Size) - written, values.Count(value => value == 0x11111111u));
        harness.Shutdown();
    }

    [Fact]
    public void ReusedStageSourcesRemainStableWhenAnotherStageChangesTheDescriptor()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var address = presenter.Harness.MapBacked(0x10000, ReadWrite);
        var memory = new PausingMemory(presenter.Harness.Memory, address, 0);
        presenter.SetField("_guestMemory", memory);
        var info = new ShaderResourceInfo { Buffers = [new BufferResource { Read = true, Source = 17, FirstUsePc = 0x4C }] };
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Pixel, 3, info);
        var first = new ResourceSnapshot { Buffers = [[0x600, 0xF000, 32, 0]] };
        var next = new ResourceSnapshot { Buffers = [[0x700, 0xF000, 32, 0]] };
        presenter.Run(() =>
        {
            using var preparation = presenter.RenderHost.BeginPreparation();
            (BufferDescriptorWords Descriptor, ResourceSlotIdentifier Buffer, ulong MappedSize)[] Prepare(ResourceSnapshot snapshot)
            {
                var stage = presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot));
                return Assert.IsType<(BufferDescriptorWords, ResourceSlotIdentifier, ulong)[]>(
                    stage.GetType().GetProperty("BufferSources")!.GetValue(stage));
            }
            // The second miss captures the content; the next two reuse it.
            _ = Prepare(first);
            _ = Prepare(first);
            var captured = Prepare(first);
            var again = Prepare(first);
            Assert.True(ReferenceEquals(captured, again));
            var updated = Prepare(next);
            Assert.Equal(BufferDescriptorWords.From(first.Buffers[0]), captured[0].Descriptor);
            Assert.Equal(BufferDescriptorWords.From(next.Buffers[0]), updated[0].Descriptor);
            var mapped = Prepare(new ResourceSnapshot { Buffers = [[(uint)address, (uint)(address >> 32), 32, 0]] });
            Assert.Equal(32UL, mapped[0].MappedSize);
            Assert.Equal(1, memory.RangeChecks);
        });
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void PrepareBindings_UnmappedBufferKeepsItsDescriptorAndBindsNull()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        var info = new ShaderResourceInfo
        {
            Buffers = [new BufferResource { Read = true, Source = 17, FirstUsePc = 0x4C }],
        };
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Pixel, 3, info);
        var snapshot = new ResourceSnapshot
        {
            Buffers = [[0x600, 0xF000, 32, 0]],
            UserData = [0x12345678],
        };
        presenter.Run(() =>
        {
            using var preparation = presenter.RenderHost.BeginPreparation();
            var prepared = presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot, 0x12340000));
            var sources = Assert.IsType<(BufferDescriptorWords Descriptor, ResourceSlotIdentifier Buffer, ulong MappedSize)[]>(
                prepared.GetType().GetProperty("BufferSources")!.GetValue(prepared));
            var source = Assert.Single(sources);
            Assert.Equal(BufferDescriptorWords.From(snapshot.Buffers[0]), source.Descriptor);
            Assert.Equal(default, source.Buffer);
            Assert.Equal(0UL, source.MappedSize);
        });
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void PrepareBindings_ReservedAnisotropyRatioClampsInsteadOfFailing()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        var info = new ShaderResourceInfo
        {
            Samplers = [new SamplerResource { Source = 17, FirstUsePc = 0x64 }],
        };
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Pixel, 3, info);
        var snapshot = new ResourceSnapshot
        {
            Samplers = [[0x65358C00, 0xC2400000, 0x002B813F, 0xA1B003AC]],
            UserData = [0x12345678],
        };
        presenter.Run(() =>
        {
            using var preparation = presenter.RenderHost.BeginPreparation();
            presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot, 0x12340000));
            Assert.Empty(fatal.Messages);
        });
        presenter.Harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClampMappedSize_AcceptsPrivateAndBackedRangesAndStopsAtTheirEnd(bool privateMemory)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        var harness = presenter.Harness;
        var address = privateMemory ? harness.MapPrivate(0x10000) : harness.MapBacked(0x10000, ReadWrite);
        presenter.Run(() =>
        {
            Assert.Equal(32UL, presenter.RenderHost.ClampMappedSize(address + 0x1DA0, 32));
            Assert.Equal(16UL, presenter.RenderHost.ClampMappedSize(address + 0xFFF0, 32));
            Assert.Throws<SchedulerFatalException>(() => presenter.RenderHost.ClampMappedSize(address + 0x10000, 32));
            Assert.Throws<SchedulerFatalException>(() => presenter.RenderHost.ClampMappedSize(address, 0));
            Assert.Throws<SchedulerFatalException>(() => presenter.RenderHost.ClampMappedSize(0, 32));
            Assert.Throws<SchedulerFatalException>(() => presenter.RenderHost.ClampMappedSize(ulong.MaxValue - 15, 32));
        });
        harness.Shutdown();
    }

    [Fact]
    public void ClampMappedSize_DoesNotCrossAnUnmappedGap()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var (first, granule, last) = presenter.Harness.MapBackedSandwich();
        presenter.Run(() => Assert.Equal(16UL,
            presenter.RenderHost.ClampMappedSize(first + granule - 16, last - first + 16)));
        presenter.Harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordedDeviceAddressDispatchGatesHostCopiesUntilItsWritesArePublished(bool writer)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        // Place the host copy below the shader's planned range, in a separate registered owner.
        var source = harness.MapBacked(0x20000, ReadWrite);
        var destination = source + 0x10000;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var cache = harness.Cache;
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                _ = cache.ObtainBuffer(address, 0x8000, false);
                _ = cache.ObtainBuffer(source, 0x8000, false);
                var pages = Interlocked.Read(ref BdaFaultProcessor.DeviceAddressWritePages);
                var decoded = Program(MoveVector(0, 4, 37),
                    GlobalMemory(4, writer ? "GlobalStoreDword" : "GlobalLoadDword", 0, 0, 1, 4), EndProgram(12));
                var stage = ShortSliceTests.MakeAtomicAddStage(presenter, address, out var module, decoded);
                var program = new ComputeProgram { Program = module, Input = new ComputeInputInfo
                    { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 } };
                var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, 0) { Compute = program };
                new RenderRecorder(presenter.RenderHost, provider, true).Record(new ResolvedDispatch
                    { Program = program, GroupsX = 1, GroupsY = 1, GroupsZ = 1 });
                Assert.Equal(!writer, cache.WouldCopyWordsOnHost(destination, source, 1, 1));
                Assert.Equal(!writer, cache.TryCopyWordsOnHost(destination, source, 1, 1));
                cache.ProcessPendingFaultBuffer();
                Assert.Equal(!writer, cache.WouldCopyWordsOnHost(destination, source, 1, 1));
                Assert.Equal(!writer, cache.TryCopyWordsOnHost(destination, source, 1, 1));
                harness.Scheduler.Finish();
                Assert.Equal(pages + (writer ? 1 : 0), Interlocked.Read(ref BdaFaultProcessor.DeviceAddressWritePages));
                Assert.True(cache.TryCopyWordsOnHost(destination, source, 1, 1));
            });
            Assert.True(cache.TrySynchronizeCpuRead(address, 4));
            Assert.Equal(writer ? 37u : 0u, BitConverter.ToUInt32(harness.Read(address, 4)));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
    }

    // Nothing of a function that the program does not hold runs. So no store keeps the host away from memory, and the record of the call arrives.
    [Fact]
    public void ACallOfAnUnknownFunctionStoresNothingAndIsReported()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                _ = harness.Cache.ObtainBuffer(address, 0x8000, false);
                // The program holds one function, and s[14:15] name none.
                var caller = Program(Sop1(0, "SSwappcB64", 14, Gen5Operand.Scalar(14)), EndProgram(4));
                var function = new ShaderCallTarget(0x2000, 0, Program(Sop1(0, "SSetpcB64", 0, Gen5Operand.Scalar(14))));
                var stage = ShortSliceTests.MakeAtomicAddStage(presenter, address, out var module, Gen5ShaderCallLinker.Link(caller, [new(0, 14, 16, 14, 4, [function])]));
                var program = new ComputeProgram { Program = module, Input = new ComputeInputInfo { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 } };
                var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, 0) { Compute = program };
                new RenderRecorder(presenter.RenderHost, provider, true).Record(new ResolvedDispatch { Program = program, GroupsX = 1, GroupsY = 1, GroupsZ = 1 });
                Assert.False(harness.Cache.HasUnreportedStores);
                harness.Cache.ProcessPendingFaultBuffer();
                Assert.Contains("unlinked function", Assert.Throws<SchedulerFatalException>(harness.Scheduler.Finish).Message);
            });
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
    }

    [Theory]
    [InlineData(0x40404040u, false)]
    [InlineData(0xababababu, true)]
    public void BoundedCopyToCachedDccKeysRevalidatesARecordedSample(uint pattern, bool shouldJoin)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        const uint slice = 4096;
        var address = harness.MapBacked(0x40000, ReadWrite);
        var keys = address + 0x20000;
        var source = keys - 256;
        harness.Write(source, Bytes(pattern));
        harness.Write(keys, Enumerable.Repeat((byte)0xff, (int)slice).ToArray());

        var color = RegisterWords.Color(address, 64, 64, GuestTileMode.RenderTarget);
        var target = ImageRequestBuilders.ColorTarget(color, 0xf, 0, false)!.Value.Request;
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(keys, 0);
        var id = harness.Acquire(ref target);
        Assert.True(harness.Images.IsMetadata(keys));
        var sample = target;
        sample.Role = ImageRole.Texture;
        sample.View = sample.View with { Usage = ImageUsageFlags.SampledBit };
        sample.Description.Metadata = default; // The cached color target supplies the sample's keys.
        Assert.Equal((ulong)slice, target.Description.DccSliceSize);
        Assert.True(harness.Images.TryFindImageForSlice(ref sample, false, out var recorded));
        Assert.Equal(id, recorded);
        Assert.True(harness.Images.TryPrepareTextureViewForSlice(id, sample, out _));
        List<ImageSliceUse> uses = [new(id, harness.Image(id), sample)];
        var lookup = harness.Images.LookupGeneration;
        var generation = harness.Images.MetadataGeneration;
        Assert.True(harness.Images.ValidateSliceImages(uses, lookup, generation));

        var (wouldCopy, gpuWrite) = presenter.Run(() =>
        {
            var cache = harness.Cache;
            _ = cache.ObtainBuffer(keys, 0x8000, false);
            cache.PrepareBoundedBda([new GuestSpan(keys, slice)], 0);
            var predicted = cache.WouldCopyWordsOnHost(keys, source, 1, slice / 4);
            // One invocation loads the source word and stores it across the entire key slice.
            var offset = SharpEmu.ShaderCompiler.Gen5Operand.Scalar(4);
            var copy = Program(BufferLoad(0, 0), MoveScalar(8, 4, 0), MoveVectorFromScalar(12, 0, 4),
                BufferAccess(16, "BufferStoreDword", 0, 256, offsetEnabled: true),
                Sop2(24, "SAddU32", 4, offset, Operand(4)), Sopc(28, "SCmpLtU32", offset, Operand(slice)),
                Branch(32, "SCbranchScc1", -6), EndProgram(36));
            var stage = ShortSliceTests.MakeAtomicAddStage(presenter, source, out var module, copy, 256 + slice);
            var program = new ComputeProgram { Program = module, Input = new ComputeInputInfo
                { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 } };
            var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, 0) { Compute = program };
            new RenderRecorder(presenter.RenderHost, provider, true).Record(new ResolvedDispatch
            {
                Program = program, GroupsX = 1, GroupsY = 1, GroupsZ = 1,
                BoundedCopy = new(keys, source, 1, slice / 4),
            });
            return (predicted, cache.HasGpuDirtyBytes(keys, slice));
        });

        if (!shouldJoin)
            Assert.False(harness.Images.ValidateSliceImages(uses, lookup, generation));
        Assert.True(harness.Cache.TrySynchronizeCpuRead(keys, slice));
        Assert.Equal(Enumerable.Repeat((byte)pattern, (int)slice), harness.Read(keys, (int)slice));
        Assert.Equal(!shouldJoin, harness.Images.TryReadGuestDccClear(keys, slice, 0, out _, out _));
        Assert.Equal(shouldJoin, harness.Images.ValidateSliceImages(uses, lookup, generation));
        Assert.False(wouldCopy);
        Assert.True(gpuWrite);
        harness.Shutdown();
    }

    [Fact]
    public void PostedCopyPublishesKeysRegisteredBeforeItsStoreLands()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x40000, ReadWrite);
        var keys = address + 0x20100;
        const int slice = 4096;
        var source = address + 0x30000;
        harness.Write(source, Bytes(0x40404040u));
        harness.Write(keys, Enumerable.Repeat((byte)0xff, slice).ToArray());
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        presenter.Run(() =>
        {
            using var cutter = new ShortSliceTests.Cutter(presenter);
            cutter.BindToPresenter();
            try
            {
                List<ImageSliceUse> uses = [];
                ulong lookup = 0;
                long generation = 0;
                cutter.Call(() =>
                {
                    var color = RegisterWords.Color(address, Size, Size, GuestTileMode.RenderTarget);
                    var target = ImageRequestBuilders.ColorTarget(color, 0xf, 0, false)!.Value.Request;
                    target.Description.Metadata.Kind = MetadataKind.Dcc;
                    target.Description.Metadata.Range = new GuestSpan(keys, 0);
                    var id = harness.Images.FindImage(ref target);
                    harness.Images.AcquireColorTargetView(id, target);
                    var sample = target;
                    sample.Role = ImageRole.Texture;
                    sample.View = sample.View with { Usage = ImageUsageFlags.SampledBit };
                    sample.Description.Metadata = default;
                    Assert.True(harness.Images.TryPrepareTextureViewForSlice(id, sample, out _));
                    uses.Add(new(id, harness.Images.GetImage(id), sample));
                    lookup = harness.Images.LookupGeneration;
                    generation = harness.Images.MetadataGeneration;
                    Assert.True(harness.Images.ValidateSliceImages(uses, lookup, generation));
                    _ = harness.Cache.ObtainBuffer(keys - 4, 4, isWritten: true);
                });
                cutter.AsProducer(() => Assert.True(presenter.RenderHost.TryPostWordCopy(keys, source, 1, slice / 4)));
                cutter.Run();
                Assert.Equal(Enumerable.Repeat((byte)0x40, slice), harness.ReadBacking(keys, slice));
                Assert.True(harness.Cache.HasGpuDirtyBytes(keys - 4, 4));
                Assert.False(harness.Images.ValidateSliceImages(uses, lookup, generation));
            }
            finally { presenter.SetField("_commandThread", null!); }
        });
        harness.Shutdown();
    }

    [Fact]
    public void BindResourcesMakesReadOnlyDeviceAddressRangesResidentOnFirstUse()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite) + 32;
        var expected = Enumerable.Range(0, 32).Select(index => (byte)(index + 17)).ToArray();
        harness.Write(address, expected);
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 3);
        var snapshot = new ResourceSnapshot
        {
            DeviceAddressRanges = [new DeviceAddressRange(0, address, 32, true, false)],
        };
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var buffer = presenter.Run(() =>
            {
                using var preparation = presenter.RenderHost.BeginPreparation();
                var prepared = presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot));
                presenter.RenderHost.PrepareDeviceAddresses();
                presenter.RenderHost.BindResources(prepared);
                Assert.True(harness.Cache.IsRegionRegistered(address, 32));
                Assert.False(harness.Cache.HasCpuDirtyPages(address, 32));
                Assert.False(harness.Cache.HasGpuDirtyPages(address, 32));
                return harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, 32));
            });
            Assert.Equal(expected, harness.ReadBack(buffer, buffer.Offset(address), 32));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }
        harness.Shutdown();
    }

    // One dispatch of a slice reads a word its scalars name, the other its whole window, since it reads the mask. The page between the two waits.
    // Handed another pointer than its window was planned with, the second takes all that a window of the slice reaches, its own pointer's included.
    [Theory]
    [InlineData(true, false, new[] { false, true, false })]
    [InlineData(false, false, new[] { false, false, false })]
    [InlineData(false, true, new[] { true, false, false })]
    public void PrepareDeviceAddresses_ASliceStaysNarrowWhileEveryPointerIsKnown(bool known, bool alone, bool[] waiting)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var address = presenter.Harness.MapBacked(0x30000, ReadWrite);
        uint[] Scalars(ulong pointer) => [(uint)pointer, (uint)(pointer >> 32), 0x40];
        ShaderStageResources Stage(ulong pointer, ulong planned, bool mask = false)
        {
            var load = ScalarLoad(mask ? 4u : 0, 0, 30, dynamicOffsetRegister: 2);
            var plan = Extract(mask ? Program(Sop1(0, "SAndSaveexecB64", 28, SharpEmu.ShaderCompiler.Gen5Operand.Scalar(2)), load, EndProgram(12)) : Program(load, EndProgram(8)), 0, 3);
            return new(WindowedProgram(plan, 3, usesFlattenedTable: false), new ResourceSnapshot
            {
                UserData = Scalars(pointer), DeviceAddressRanges = DeviceAddressRangePlanner.Evaluate(plan, Inputs(Scalars(planned))),
            });
        }

        var second = Stage(address + (known ? 0x20000u : 0x10000u), address + 0x20000, mask: known);
        Assert.Equal(waiting, PagesWaitingBehind(presenter, address, alone ? [second] : [Stage(address, address), second]));
        presenter.Harness.Shutdown();
    }

    // Both pointers of the dispatch are known, but only what it reads through the second. The page between the two waits.
    [Fact]
    public void PrepareDeviceAddresses_ADispatchIsNarrowThroughOneOfItsPointers()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var address = presenter.Harness.MapBacked(0x30000, ReadWrite);
        var plan = SharpEmu.Libs.Tests.Gpu.Buffers.ActiveAddressWindowTests.MixedLoads();
        var table = new uint[plan.TableReads.Count];
        var ranges = plan.DeviceAddressRanges.Select(range =>
        {
            var pointer = address + (range.Handle == 0 ? 0x28010u : 0x10u);
            (table[range.BaseLow.Payload], table[range.BaseHigh.Payload]) = ((uint)pointer, (uint)(pointer >> 32));
            return new DeviceAddressRange(range.Handle, unchecked(pointer + (ulong)range.FirstByte), DeviceAddressRangePlanner.MaxRangeBytes, true, false);
        }).ToArray();
        var stage = new ShaderStageResources(WindowedProgram(plan, 8, usesFlattenedTable: true), new ResourceSnapshot
        {
            UserData = new uint[8], FlattenedResourceTable = table, DeviceAddressRanges = ranges,
        });
        Assert.Equal([false, true, false], PagesWaitingBehind(presenter, address, stage));
        presenter.Harness.Shutdown();
    }

    private static ShaderProgramInfo WindowedProgram(ShaderResourcePlan plan, uint registers, bool usesFlattenedTable) => new()
    {
        Stage = ShaderStageKind.Compute, Hash = plan.Hash, Plan = plan, UserDataCount = registers, UsesDeviceAddresses = true,
        DeviceAddressReadsWindowed = plan.DeviceAddressReadsWindowed, DeviceAddressWindowBytes = plan.DeviceAddressWindowBytes,
        Resources = new SpecializedResourceInfo { Info = plan.Info },
        Bindings = BindingLayout.Allocate(plan.Info, Enumerable.Range(0, (int)registers).Select(static index => (uint)index).ToArray(), false, usesFlattenedTable, false, 0),
    };

    // Which of the pages at 0, 64 and 160 KiB still wait for their upload when a slice with these dispatches has swept what they read.
    private static bool[] PagesWaitingBehind(PresenterUnderTest presenter, ulong address, params ShaderStageResources[] stages)
    {
        var harness = presenter.Harness;
        ulong[] pages = [address, address + 0x10000, address + 0x28000];
        var waiting = new bool[pages.Length];
        presenter.SetField("_prologueWindowSpans", new List<GuestSpan>());
        var segment = Activator.CreateInstance(PresenterUnderTest.RecordingHostType.GetField("_segment", PresenterUnderTest.InstanceMembers)!.FieldType)!;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                _ = harness.Cache.ObtainBuffer(address, 0x30000, isWritten: false);
                presenter.SetField("_segment", segment);
                foreach (var stage in stages)
                {
                    using var preparation = presenter.RenderHost.BeginPreparation();
                    _ = presenter.RenderHost.PrepareBindings(stage);
                    presenter.SetField("_worker", true);
                    presenter.RenderHost.PrepareDeviceAddresses();
                    presenter.SetField("_worker", false);
                }

                foreach (var page in pages) Assert.True(harness.Store.MarkCpuWrite(page, 4));
                presenter.InvokeMethod("RecordSlicePrologue", segment.GetType().GetField("Requests")!.GetValue(segment));
                for (var index = 0; index < pages.Length; index++) waiting[index] = harness.Cache.HasCpuDirtyPages(pages[index], 4);
            });
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        return waiting;
    }

    // The guest has ordered nothing since the last sweep. Only a program that has not stored through addresses before makes another one.
    [Fact]
    public void PrepareDeviceAddresses_SweepsAgainForAProgramThatStoresForTheFirstTime()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Cache.ObservationGated = true;
        ShaderStageResources Writer() => new(new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, UsesDeviceAddresses = true, WritesDeviceAddresses = true,
            Resources = new SpecializedResourceInfo { Info = new ShaderResourceInfo() }, Bindings = BindingLayout.Allocate(new ShaderResourceInfo(), [], false, false, false, 0),
        }, new ResourceSnapshot());
        bool Sweeps(ShaderStageResources stage)
        {
            Assert.True(harness.Store.MarkCpuWrite(address, 4));
            using var preparation = presenter.RenderHost.BeginPreparation();
            _ = presenter.RenderHost.PrepareBindings(stage);
            presenter.RenderHost.PrepareDeviceAddresses();
            return !harness.Cache.HasCpuDirtyPages(address, 4);
        }

        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                _ = harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false);
                var (first, second) = (Writer(), Writer());
                Assert.Equal((true, false, true, false), (Sweeps(first), Sweeps(first), Sweeps(second), Sweeps(first)));

                // A worker records one new writer and gives the next one up. When its segment joins, only the first has stored.
                var (recorded, refused) = (Writer(), Writer());
                var segment = Activator.CreateInstance(PresenterUnderTest.RecordingHostType.GetField("_segment", PresenterUnderTest.InstanceMembers)!.FieldType)!;
                var requests = segment.GetType().GetField("Requests")!.GetValue(segment)!;
                presenter.SetField("_segment", segment);
                foreach (var stage in new[] { recorded, refused })
                {
                    presenter.SetField("_mark", Activator.CreateInstance(PresenterUnderTest.RecordingHostType.GetField("_mark", PresenterUnderTest.InstanceMembers)!.FieldType, requests)!);
                    using var preparation = presenter.RenderHost.BeginPreparation();
                    _ = presenter.RenderHost.PrepareBindings(stage);
                    presenter.SetField("_worker", true);
                    presenter.RenderHost.PrepareDeviceAddresses();
                    presenter.SetField("_worker", false);
                }

                presenter.InvokeMethod("DropRequests", requests);
                presenter.InvokeMethod("StoresFirst", requests.GetType().GetField("NewWriters")!.GetValue(requests));
                Assert.Equal((false, true), (Sweeps(recorded), Sweeps(refused)));
            });
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
    }

    [Fact]
    public void PrepareBindings_MergesDeviceAddressRangesBeforeBuffersAreBound()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var written = address + 0x100;
        var resource = new BufferResource { Read = true, Written = true, MaxByteExtent = 32 };
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 3,
            new ShaderResourceInfo { Buffers = [resource] });
        var snapshot = new ResourceSnapshot
        {
            Buffers = [[(uint)written, (uint)(written >> 32), 32, 0]],
            DeviceAddressRanges = [new DeviceAddressRange(0, address, 2 * GuestBufferCache.CachingPageSize, true, false)],
        };
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                using var preparation = presenter.RenderHost.BeginPreparation();
                var prepared = presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot));
                presenter.RenderHost.PrepareDeviceAddresses();
                var owner = harness.Cache.GetBuffer(harness.Cache.FindBuffer(written, 32));
                presenter.RenderHost.BindResources(prepared);
                Assert.Same(owner, harness.Cache.GetBuffer(harness.Cache.FindBuffer(written, 32)));
                Assert.Equal(1, harness.Cache.BufferCount);
            });
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }
        harness.Shutdown();
    }

    [Fact]
    public void PrepareBindings_PrivateBufferUploadsCurrentBytesAndStillRejectsGpuWrites()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        Assert.True(harness.Memory.TryAllocateAtOrAbove(0x2_0000_0000, 0x10000, executable: true, 0x4000, out var allocation));
        harness.Gpu.Register(allocation, 0x10000, ReadWrite | GuestPageProtection.Execute);
        var address = allocation + 0x1DA0;
        var resource = new BufferResource { Read = true, MaxByteExtent = 32 };
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 3,
            new ShaderResourceInfo { Buffers = [resource] });
        var snapshot = new ResourceSnapshot { Buffers = [[(uint)address, (uint)(address >> 32), 32, 0]] };
        Assert.False(harness.Memory.IsBackedView(address));
        Assert.True(harness.Memory.CanRead(address, 32));
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            foreach (byte seed in new byte[] { 17, 91 })
            {
                var expected = Enumerable.Range(0, 32).Select(index => (byte)(seed + index)).ToArray();
                Assert.True(harness.Memory.TryWrite(address, expected));
                var buffer = presenter.Run(() =>
                {
                    using var preparation = presenter.RenderHost.BeginPreparation();
                    var prepared = presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot));
                    presenter.RenderHost.BindResources(prepared);
                    return harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, 32));
                });
                Assert.Equal(expected, harness.ReadBack(buffer, buffer.Offset(address), 32));
                Assert.Equal(HostPageProtection.ReadExecute, harness.Protection(address));
            }

            resource.Written = true;
            presenter.Run(() =>
            {
                using var preparation = presenter.RenderHost.BeginPreparation();
                var prepared = presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot));
                Assert.Throws<SchedulerFatalException>(() => presenter.RenderHost.BindResources(prepared));
            });
            Assert.Contains(fatal.Messages, message => message.StartsWith("Could not write the required direct backing", StringComparison.Ordinal));
            Assert.False(harness.Cache.HasGpuDirtyPages(address, 32));
            Assert.Equal(HostPageProtection.ReadExecute, harness.Protection(address));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
        Assert.Equal(HostPageProtection.ReadWriteExecute, harness.Protection(address));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public void APixelProgramsPart_CompilesWhenTheProgramIsCreated_AndItsDrawLinksIt(bool throughWorkers, bool rectangle = false)
    {
        if (!Ready() || !_vulkan.SupportsGraphicsPipelineLibrary || (rectangle && !_vulkan.SupportsFillRectangle))
        {
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        DrawWithEarlyPixelLibrary(presenter, throughWorkers, rectangle);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AVertexProgramsPart_CompilesWhenItsFirstDrawIsResolved_AndTheDrawLinksIt(bool culled)
    {
        if (!Ready() || !_vulkan.SupportsGraphicsPipelineLibrary)
        {
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_graphicsPipelineLibraries", true);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices);
        var banks = Banks(words);
        banks.Context.RasterMode = banks.Context.RasterMode with { CullBack = culled, CullFront = culled };
        var sink = new SliceDrawSink();
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(provider.CreateModules);
            presenter.Run(() => new RenderExecutor(presenter.RenderHost, provider, sink).DrawAuto(1, banks, Draw()));
            var parts = presenter.GetField<Dictionary<string, Pipeline>>("_graphicsLibraries");
            Assert.Empty(parts);
            for (var repeat = 0; repeat < 2; repeat++)
            {
                ShaderPipelineCache.StartVertexPart((IShaderPipelineHost)presenter.Instance, sink.Draw);
                presenter.InvokeMethod("WaitForEarlyPixelLibraries");
            }

            var vertexPart = Assert.Single(parts.Values);
            presenter.Run(() => new RenderExecutor(presenter.RenderHost, provider).DrawAuto(1, banks, Draw()));
            presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
            harness.Finish();

            // The draw added the vertex input, pixel and output parts and linked the vertex part compiled before it.
            Assert.Equal(4, parts.Count);
            Assert.Contains(vertexPart, parts.Values);
            var pixels = harness.ReadImageBytes(TargetImage(presenter, words));
            Assert.All(Enumerable.Range(0, (int)(Size * Size)), index => Assert.Equal(culled ? 0u : Red, BitConverter.ToUInt32(pixels, index * 4)));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ShaderLibrariesUseBinariesUnlessAFileCacheIsActive(bool shared, bool fileCache)
    {
        using var vulkan = HeadlessVulkan.TryCreate(pipelineBinaries: true);
        if (!GatePrerequisites.Ready(vulkan) || !vulkan.SupportsGraphicsPipelineLibrary) return;
        vulkan.Vk.GetPhysicalDeviceProperties(vulkan.Physical, out var properties);
        var directory = Directory.CreateTempSubdirectory("SharpEmuLibrary");
        PipelineCache cache = default;
        try
        {
            for (var pass = 0; pass < 2; pass++)
            {
                using var presenter = new PresenterUnderTest(vulkan);
                presenter.InvokeMethod("InitializePipelineBinaries", directory.FullName);
                Assert.NotNull(presenter.GetField<object>("_pipelineBinaries"));
                presenter.SetField("_pipelineBinarySlowMilliseconds", 0.0);
                presenter.SetField("_physicalDeviceVendorId", properties.VendorID);
                if (shared) presenter.SetField("_sharedPipelineBinaryBytes", 1);
                if (fileCache)
                {
                    var info = new PipelineCacheCreateInfo { SType = StructureType.PipelineCacheCreateInfo };
                    Assert.Equal(Result.Success, vulkan.Vk.CreatePipelineCache(vulkan.Device, in info, null, out cache));
                    presenter.SetField("_pipelineCachePath", Path.Combine(directory.FullName, "driver.bin"));
                    presenter.SetField("_pipelineCache", cache);
                }

                DrawWithEarlyPixelLibrary(presenter, throughWorkers: true, rectangle: false);
                Assert.Equal(fileCache ? 0 : 2, directory.GetFiles("*.bin").Length);
                Assert.Equal(!fileCache && pass == 0 ? 2 : 0, presenter.GetField<int>("_pipelineBinaryStores"));
                Assert.Equal(pass == 1 ? 2 : 0, presenter.GetField<int>("_pipelineBinaryLoads"));
                if (fileCache)
                {
                    Assert.True(presenter.GetField<long>("_pipelineCacheChanges") > 0);
                    break;
                }
                if (!shared) continue;
                var release = OperatingSystem.IsWindows() && properties.VendorID == 0x10de;
                Assert.Equal(pass == 1 && release ? 2 : 0, presenter.GetField<int>("_releasedImports"));
                Assert.False(presenter.GetField<bool>("_disableImportCapture"));
            }
        }
        finally
        {
            if (cache.Handle != 0) vulkan.Vk.DestroyPipelineCache(vulkan.Device, cache, null);
            directory.Delete(recursive: true);
        }
    }

    private static void DrawWithEarlyPixelLibrary(PresenterUnderTest presenter, bool throughWorkers, bool rectangle)
    {
        presenter.SetField("_graphicsPipelineLibraries", true);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices, announcePixelProgram: true,
            throughWorkers: throughWorkers);
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(provider.CreateModules);
            presenter.InvokeMethod("WaitForEarlyPixelLibraries");
            var parts = presenter.GetField<Dictionary<string, Pipeline>>("_graphicsLibraries");
            var pixelPart = Assert.Single(parts.Values);

            // A new guest program ID can resolve to exactly the same remapped fragment SPIR-V and layout.
            var host = (IShaderPipelineHost)presenter.Instance;
            presenter.Run(() =>
            {
                var module = host.CreateShaderModule(new VulkanCompiledGuestShader(SpirvFixedShaders.CreateSolidFragment(1f, 0f, 0f, 1f)),
                    ShaderStage.Pixel, 3, 3);
                host.PixelProgramCreated(FixedProgramProvider.EmptyProgram(ShaderStageKind.Pixel, 3), module);
            });
            presenter.InvokeMethod("WaitForEarlyPixelLibraries");
            Assert.Equal(pixelPart, Assert.Single(parts.Values));

            var banks = Banks(words);
            if (rectangle)
            {
                banks.UserConfig.PrimitiveType = 7;
                banks.Context.ShaderInterface.GeometryOutputPrimitiveType = 3;
            }
            presenter.Run(() => executor.DrawAuto(1, banks, Draw()));
            presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
            harness.Finish();

            var pixels = harness.ReadImageBytes(TargetImage(presenter, words));
            Assert.All(Enumerable.Range(0, (int)(Size * Size)), index => Assert.Equal(Red, BitConverter.ToUInt32(pixels, index * 4)));
            // The draw added the vertex input, vertex and output parts and linked the pixel part compiled before it.
            Assert.Equal(4, parts.Count);
            Assert.Contains(pixelPart, parts.Values);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
    }

    // The bindless heap's set is visible to every graphics stage, so parts linked with independent sets all carry it, even when
    // only one stage reads it: here the vertex stage reads it and the pixel stage does not.
    [Fact]
    public void LinkedParts_AllCarryTheHeapSet_WhenOnlyTheVertexStageReadsIt()
    {
        if (!Ready() || !_vulkan.SupportsGraphicsPipelineLibrary)
        {
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_graphicsPipelineLibraries", true);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var host = (IShaderPipelineHost)presenter.Instance;
        var executor = new RenderExecutor(presenter.RenderHost, new FixedProgramProvider(host, vertices));
        // A stand-in for the heap's set layout, which needs descriptor indexing the test device leaves off.
        var binding = new DescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = DescriptorType.Sampler,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
        };
        var create = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = 1, PBindings = &binding };
        Assert.Equal(Result.Success, _vulkan.Vk.CreateDescriptorSetLayout(_vulkan.Device, &create, null, out var heap));
        var layouts = new List<DescriptorSetLayout[]>();
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            // A draw gives the pipeline state; new modules make every part of the second pipeline compile.
            presenter.Run(() => executor.DrawAuto(1, Banks(words), Draw()));
            var drawn = Assert.Single(presenter.GetField<System.Collections.IDictionary>("_pipelineEntries").Values.Cast<object>()
                .Select(entry => entry.GetType().GetField("Description")!.GetValue(entry)).OfType<GraphicsPipelineDescription>());
            presenter.SetField("_heapSetLayout", heap);
            presenter.SetField("LibraryLayoutCreatedForTest", (Action<DescriptorSetLayout, DescriptorSetLayout, DescriptorSetLayout>)(
                (vertexSet, heapSet, pixelSet) => layouts.Add([vertexSet, heapSet, pixelSet])));
            presenter.Run(() =>
            {
                var description = new GraphicsPipelineDescription
                {
                    Rendering = drawn.Rendering,
                    VertexInput = drawn.VertexInput,
                    VertexInfo = drawn.VertexInfo,
                    VertexProgram = new ShaderProgram(3, host.CreateShaderModule(new VulkanCompiledGuestShader(CreatePositionVertexShader()),
                        ShaderStage.Vertex, 3, 3)),
                    VertexStage = FixedProgramProvider.EmptyProgram(ShaderStageKind.Vertex, 3, new ShaderResourceInfo { UsesBindlessHeap = true },
                        fetchComponents: 2, userDataRegisters: [0, 1, 2, 3], pushDataStart: PushData.DwordCount),
                    PixelInfo = drawn.PixelInfo,
                    PixelProgram = new ShaderProgram(4, host.CreateShaderModule(new VulkanCompiledGuestShader(
                        SpirvFixedShaders.CreateSolidFragment(1f, 0f, 0f, 1f)), ShaderStage.Pixel, 4, 4)),
                    PixelStage = FixedProgramProvider.EmptyProgram(ShaderStageKind.Pixel, 4, userDataRegisters: [0, 1, 2, 3],
                        pushDataStart: PushData.DwordCount),
                    StaticParameters = drawn.StaticParameters,
                };
                var first = host.CreateGraphicsPipeline(description);
                var second = host.CreateGraphicsPipeline(description);
                Assert.NotEqual(first.Pipeline, second.Pipeline);
                Assert.NotEqual(0UL, first.Layout);
                Assert.Equal(first.Layout, second.Layout);
            });

            // The pipeline's own layout, its pre-rasterization part's (no pixel set) and its pixel part's (no vertex set).
            Assert.Contains(layouts, layout => layout[0].Handle != 0 && layout[2].Handle != 0);
            Assert.Contains(layouts, layout => layout[0].Handle != 0 && layout[2].Handle == 0);
            Assert.Contains(layouts, layout => layout[0].Handle == 0 && layout[2].Handle != 0);
            Assert.All(layouts, layout => Assert.Equal(heap.Handle, layout[1].Handle));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
            presenter.SetField("_heapSetLayout", default(DescriptorSetLayout));
        }

        harness.Shutdown();
        _vulkan.Vk.DestroyDescriptorSetLayout(_vulkan.Device, heap, null);
    }

    [Fact]
    public void RecordingDescriptorSetsRequireExactContentsLayoutAndRecording()
    {
        var cache = new SharpEmu.Libs.VideoOut.VulkanVideoPresenter.RecordingDescriptorSets();
        ulong[] values = [7, 8, 9];
        cache.Remember(1, values, new DescriptorSet(42));
        values[1] = 12;
        cache.Remember(1, values, new DescriptorSet(43));
        Assert.True(cache.TryGet(1, [7, 8, 9], out var set));
        Assert.Equal(42UL, set.Handle);
        Assert.False(cache.TryGet(2, values, out _));
        Assert.False(cache.TryGet(1, [7, 8, 10], out _));
        cache.Clear();
        Assert.False(cache.TryGet(1, values, out _));
    }

    private delegate bool DescriptorsAlreadyBoundCall(CommandBuffer command, PipelineBindPoint bindPoint, PipelineLayout layout,
        ReadOnlySpan<WriteDescriptorSet> writes, uint setIndex);

    // A set bound with another pipeline layout disturbs the sets bound before it, so committing the same pixel descriptors
    // again binds them again instead of reusing the earlier binding.
    [Fact]
    public void DescriptorShadow_BindsASetAgainAfterAnotherLayoutBindsASet()
    {
        var reuse = typeof(SharpEmu.Libs.VideoOut.VulkanVideoPresenter).GetField("NativeStateReuse",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        if (!Ready() || !(bool)reuse.GetValue(null)!)
        {
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        var method = PresenterUnderTest.RecordingHostType.GetMethod("DescriptorsAlreadyBound", PresenterUnderTest.InstanceMembers)!;
        var alreadyBound = (DescriptorsAlreadyBoundCall)Delegate.CreateDelegate(typeof(DescriptorsAlreadyBoundCall), presenter.Recording, method);
        presenter.Run(() =>
        {
            presenter.InvokeMethod("CurrentRecording");
            var command = presenter.Command;
            var info = new DescriptorBufferInfo { Buffer = new Silk.NET.Vulkan.Buffer(1), Offset = 0, Range = 16 };
            ReadOnlySpan<WriteDescriptorSet> writes =
            [
                new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, PBufferInfo = &info,
                },
            ];
            PipelineLayout first = new(1), second = new(2);

            Assert.False(alreadyBound(command, PipelineBindPoint.Graphics, first, writes, 2));
            Assert.True(alreadyBound(command, PipelineBindPoint.Graphics, first, writes, 2));
            Assert.False(alreadyBound(command, PipelineBindPoint.Graphics, second, writes, 0));
            Assert.False(alreadyBound(command, PipelineBindPoint.Graphics, first, writes, 2));

            // The bindless heap set binds without a descriptor commit and disturbs the other sets too.
            Assert.True(alreadyBound(command, PipelineBindPoint.Graphics, first, writes, 2));
            presenter.InvokeMethod("NoteSetBinding", command, PipelineBindPoint.Graphics, second);
            Assert.False(alreadyBound(command, PipelineBindPoint.Graphics, first, writes, 2));
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoDraws_RenderTheVertexVersionEachWasRecordedWith(bool libraries)
    {
        if (!Ready() || (libraries && !_vulkan.SupportsGraphicsPipelineLibrary))
        {
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_graphicsPipelineLibraries", libraries);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var firstTarget = harness.MapBacked(0x10000, ReadWrite);
        var secondTarget = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var firstWords = RegisterWords.Color(firstTarget, Size, Size);
        var secondWords = RegisterWords.Color(secondTarget, Size, Size);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var executor = new RenderExecutor(presenter.RenderHost, new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices));
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() => executor.DrawAuto(1, Banks(firstWords), Draw()));
            // The guarded write marks the pages dirty; the second obtain uploads the new bytes.
            Assert.True(harness.Memory.TryWrite(vertices, Triangle(-1f, -1f, -0.5f, -1f, -1f, -0.5f)));
            presenter.Run(() => executor.DrawAuto(2, Banks(secondWords), Draw()));
            presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
            harness.Finish();

            var first = harness.ReadImageBytes(TargetImage(presenter, firstWords));
            var second = harness.ReadImageBytes(TargetImage(presenter, secondWords));
            Assert.Equal(Size * Size * 4, (uint)first.Length);
            Assert.All(Enumerable.Range(0, (int)(Size * Size)), index => Assert.Equal(Red, BitConverter.ToUInt32(first, index * 4)));
            Assert.Equal(Red, Pixel(second, 1, 1));
            Assert.Equal(0u, Pixel(second, Size / 2, Size / 2));
            Assert.Equal(0u, Pixel(second, Size - 2, Size - 2));
            // Both draws share one pipeline: its vertex input, vertex, pixel and output parts.
            var parts = presenter.GetField<Dictionary<string, Pipeline>>("_graphicsLibraries");
            Assert.Equal(libraries ? 4 : 0, parts.Count);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    [InlineData(0, 0, true)]
    [InlineData(1, 0, true)]
    [InlineData(2, 0, true)]
    [InlineData(3, 0, true)]
    [InlineData(0, 1, true)]
    [InlineData(1, 1, true)]
    [InlineData(2, 1, true)]
    [InlineData(3, 1, true)]
    [InlineData(0, 2, true)]
    [InlineData(1, 2, true)]
    [InlineData(2, 2, true)]
    [InlineData(3, 2, true)]
    [InlineData(0, 0, false, 4u, 2u)]
    [InlineData(0, 1, false, 4u, 2u)]
    [InlineData(0, 2, false, 4u, 2u)]
    [InlineData(0, 0, true, 4u, 2u)]
    [InlineData(0, 1, true, 4u, 2u)]
    [InlineData(0, 2, true, 4u, 2u)]
    [InlineData(0, 0, false, 5u, 2u)]
    [InlineData(0, 1, false, 5u, 2u)]
    [InlineData(0, 2, false, 5u, 2u)]
    [InlineData(0, 0, true, 5u, 2u)]
    [InlineData(0, 1, true, 5u, 2u)]
    [InlineData(0, 2, true, 5u, 2u)]
    public void RectangleList_ThreeCornersCoverTheRectangleWithoutFetchingAFourthVertex(int omittedCorner, int drawKind,
        bool geometryFallback = false, uint drawCount = 3, uint instanceCount = 1)
    {
        if (!Ready()) return;
        if (!_vulkan.SupportsFillRectangle)
        {
            Assert.False(GatePrerequisites.DeviceRequired, "The required device lacks VK_NV_fill_rectangle.");
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        if (geometryFallback)
        {
            _vulkan.Vk.GetPhysicalDeviceFeatures(_vulkan.Physical, out var features);
            Assert.True(features.GeometryShader);
            presenter.SetField("_supportsFillRectangle", false);
            presenter.SetField("_supportsRectangleGeometry", true);
        }
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        (float X, float Y)[] corners = [(-1, -1), (1, -1), (-1, 1), (1, 1)];
        var supplied = corners.Where((_, index) => index != omittedCorner).ToArray();
        harness.Write(vertices, Triangle(supplied[0].X, supplied[0].Y,
            supplied[1].X, supplied[1].Y, supplied[2].X, supplied[2].Y));
        // Unrelated data immediately after the three guest vertices must not become a corner.
        harness.Write(vertices + VertexCount * VertexStride, Triangle(3.0556f, -1, 0, 0, 0, 0));
        var banks = Banks(words);
        banks.UserConfig.PrimitiveType = 7;
        banks.Context.ShaderInterface.GeometryOutputPrimitiveType = 3;
        var executor = new RenderExecutor(presenter.RenderHost,
            new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices, vertexCount: drawCount));
        if (drawKind != 0)
        {
            var indices = harness.MapBacked(0x10000, ReadWrite);
            harness.Write(indices, Bytes((ushort)0, (ushort)1, (ushort)2, (ushort)3, (ushort)4));
            var indirectArguments = drawKind == 2 ? harness.MapBacked(0x10000, ReadWrite) : 0;
            if (indirectArguments != 0)
                harness.Write(indirectArguments, Bytes(drawCount, instanceCount, 0u, 0u, 0u));
            presenter.Run(() => executor.DrawIndexed(1, banks,
                new DrawIndexedArguments(0, 0, drawCount, indices, 0, instanceCount, 0, 0, DrawOffsetSource.Packet,
                    IndirectArgumentsAddress: indirectArguments)));
        }
        else
        {
            presenter.Run(() => executor.DrawAuto(1, banks,
                new DrawAutoArguments(0, 0, drawCount, instanceCount, 0, 0, DrawOffsetSource.Packet)));
        }

        // Only the geometry fallback rewrites the code of its stages.
        Assert.Equal(geometryFallback ? 2 : 0, presenter.GetField<System.Collections.Concurrent.ConcurrentDictionary<ulong, byte[]>>("_rectangleStageCode").Count);
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var pixels = harness.ReadImageBytes(TargetImage(presenter, words));
        Assert.Equal((int)(Size * Size), Enumerable.Range(0, (int)(Size * Size))
            .Count(index => BitConverter.ToUInt32(pixels, index * 4) == Red));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void RectangleList_TwoRectanglesUseThreeVerticesEach()
    {
        if (!Ready()) return;
        if (!_vulkan.SupportsFillRectangle)
        {
            Assert.False(GatePrerequisites.DeviceRequired, "The required device lacks VK_NV_fill_rectangle.");
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        harness.Write(vertices, Triangle(-1, -1, 0, -1, -1, 1));
        harness.Write(vertices + VertexCount * VertexStride, Triangle(0, -1, 1, -1, 0, 1));
        var banks = Banks(words);
        banks.UserConfig.PrimitiveType = 7;
        banks.Context.ShaderInterface.GeometryOutputPrimitiveType = 3;
        var executor = new RenderExecutor(presenter.RenderHost,
            new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices, vertexCount: 6));
        presenter.Run(() => executor.DrawAuto(1, banks,
            new DrawAutoArguments(0, 0, 6, 1, 0, 0, DrawOffsetSource.Packet)));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var pixels = harness.ReadImageBytes(TargetImage(presenter, words));
        Assert.Equal((int)(Size * Size), Enumerable.Range(0, (int)(Size * Size))
            .Count(index => BitConverter.ToUInt32(pixels, index * 4) == Red));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void NewPreparation_ReusesRetiredStreamSpaceAfterTheRingFills()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var stream = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Stream);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, new byte[0x100]);

        for (var preparationIndex = 0; preparationIndex < GuestBufferCache.StreamUsesBeforeClean + 1; preparationIndex++)
        {
            var streamed = preparationIndex + 1 < GuestBufferCache.StreamUsesBeforeClean;
            presenter.Run(() =>
            {
                Assert.True(stream.TryMap(stream.Size, out _));
                stream.Commit();
            });
            harness.Finish();
            presenter.Run(() =>
            {
                using var preparation = presenter.RenderHost.BeginPreparation();
                var binding = presenter.RenderHost.ObtainBuffer(address, 0x100, false);
                if (streamed)
                {
                    Assert.Equal(stream.Handle.Handle, binding.Handle);
                    Assert.Equal(0UL, binding.Offset);
                }
                else
                {
                    Assert.NotEqual(stream.Handle.Handle, binding.Handle);
                }

                var transient = presenter.RenderHost.UploadTransient(new byte[0x100], 16);
                Assert.Equal(stream.Handle.Handle, transient.Handle);
            });
            harness.Finish();
        }

        harness.Shutdown();
    }

    [Fact]
    public void UploadTransient_TakesAHostBufferWhenTheRingWouldWrapOverThePreparation()
    {
        if (!Ready())
        {
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var stream = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Stream);
        var host = presenter.RenderHost;
        var chunk = new byte[stream.Size / 4];
        presenter.Run(() =>
        {
            using var preparation = host.BeginPreparation();
            var last = default(BufferBinding);
            for (var index = 0; index < 4; index++)
            {
                last = host.UploadTransient(chunk, 16);
                Assert.Equal(stream.Handle.Handle, last.Handle);
            }

            var overflow = host.UploadTransient(chunk, 16);
            Assert.NotEqual(stream.Handle.Handle, overflow.Handle);
            Assert.NotEqual(0UL, overflow.Handle);
            Assert.Equal(0UL, overflow.Offset);
        });
        harness.Finish();
        harness.Shutdown();
    }

    // A table block too large for a content upload goes to the stream ring; when the ring would wrap over the
    // preparation, a host buffer of the draw takes it.
    [Fact]
    public void TableBlock_TakesAHostBufferWhenTheRingWouldWrapOverThePreparation()
    {
        if (!Ready())
        {
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var stream = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Stream);
        var host = presenter.RenderHost;
        var upload = host.GetType().GetMethod("UploadTableBlock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .CreateDelegate<TableBlockUpload>(host);
        var chunk = new byte[stream.Size / 4];
        var block = new byte[128 * 1024];
        presenter.Run(() =>
        {
            using var preparation = host.BeginPreparation();
            for (var index = 0; index < 4; index++)
            {
                Assert.Equal(stream.Handle.Handle, host.UploadTransient(chunk, 16).Handle);
            }

            var address = upload(block, new ShaderProgramInfo());
            Assert.NotEqual(0UL, address);
            Assert.False(address >= stream.DeviceAddress && address < stream.DeviceAddress + stream.Size);
        });
        harness.Finish();
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TableBlock_RemainsReservedUntilTheDrawTickCompletes(bool cached)
    {
        if (!Ready()) return;

        using var presenter = new PresenterUnderTest(_vulkan!);
        var scheduler = presenter.Harness.Scheduler;
        using var arena = new ContentUploadArena(_vulkan!.DeviceInfo, scheduler, compact: true);
        presenter.SetField("_contentUploads", arena);
        presenter.LoadRenderingCommands();
        var host = presenter.RenderHost;
        var upload = host.GetType().GetMethod("UploadTableBlock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .CreateDelegate<TableBlockUpload>(host);

        presenter.Run(() =>
        {
            byte[] table = [1, 2, 3, 4];
            if (cached) Assert.True(arena.TryUploadAddress(table, 16, out _));

            const ulong arenaSize = 8UL << 20;
            ulong address;
            using (host.BeginPreparation())
            {
                address = upload(table, new ShaderProgramInfo());
                scheduler.Finish();
                // Force a rotation with a small allocation aligned to the whole arena.
                Assert.True(arena.TryUploadAddress([5], arenaSize, out var other));
                Assert.NotEqual(address, other);
                Assert.False(arena.TryUploadAddress([6], arenaSize, out _));
            }

            Assert.False(arena.TryUploadAddress([6], arenaSize, out _));
            scheduler.Finish();
            Assert.True(arena.TryUploadAddress([6], arenaSize, out var recycled));
            Assert.Equal(address, recycled);
        });
        presenter.Harness.Shutdown();
    }

    private delegate ulong TableBlockUpload(ReadOnlySpan<byte> bytes, ShaderProgramInfo program);

    // Retained ring bytes force expanded indices into a host buffer; the draw reads it before retirement.
    [Fact]
    public void OverflowIndexBuffer_IsConsumedByTheDrawAndRetiredWithIt()
    {
        if (!Ready())
        {
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var indices = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        harness.Write(indices, [0, 1, 2]);
        var stream = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Stream);
        presenter.Run(() =>
        {
            Assert.True(stream.TryMap(stream.Size, out _, 16));
            stream.Commit();
        });
        using var retention = stream.RetainContents();

        var executor = new RenderExecutor(presenter.RenderHost, new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices));
        presenter.Run(() => executor.DrawIndexed(1, Banks(words), new DrawIndexedArguments(0, 0, VertexCount, indices, 2, 1, 0, 0, DrawOffsetSource.Packet)));
        Assert.Equal(0UL, presenter.HostBuffers.CachedBytes);

        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        presenter.Run(() => presenter.InvokeMethod("WaitForAllGuestSubmissions"));
        Assert.Equal(8UL, presenter.HostBuffers.CachedBytes);
        var pixels = harness.ReadImageBytes(TargetImage(presenter, words));
        Assert.Equal(Red, Pixel(pixels, Size / 2, Size / 2));
        harness.Shutdown();
    }

    [Fact]
    public void PresenterDisposal_ReleasesPipelinesAndLayoutsAfterRecordedDraw()
    {
        if (!Ready()) return;
        var presenter = new PresenterUnderTest(_vulkan);
        var pipelines = presenter.GetField<System.Collections.IDictionary>("_pipelineEntries");
        var layouts = presenter.GetField<System.Collections.IDictionary>("_shaderModules");
        using (presenter)
        {
            presenter.LoadRenderingCommands();
            var target = presenter.Harness.MapBacked(0x10000, ReadWrite);
            var vertices = presenter.Harness.MapBacked(0x10000, ReadWrite);
            presenter.Harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
            var words = RegisterWords.Color(target, Size, Size);
            var executor = new RenderExecutor(presenter.RenderHost,
                new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices));
            presenter.Run(() => executor.DrawAuto(1, Banks(words), Draw()));
            var entry = Assert.Single(pipelines.Values.Cast<object>());
            var description = (GraphicsPipelineDescription)entry.GetType().GetField("Description")!.GetValue(entry)!;
            var layout = (PipelineLayout)entry.GetType().GetField("Layout")!.GetValue(entry)!;
            var second = presenter.Run(() => ((IShaderPipelineHost)presenter.Instance).CreateGraphicsPipeline(description));
            Assert.NotEqual(0UL, layout.Handle);
            Assert.Equal(layout.Handle, second.Layout);
            Assert.NotEmpty(layouts);
        }

        Assert.Empty(pipelines);
        Assert.Empty(layouts);
        _vulkan.AssertNoValidationMessages();
    }

    // Both stages push their blocks into the one 128-byte range; the validation layer checks the layout covers them.
    [Fact]
    public void PushConstants_CoverBothStagesOfADrawInOneRange()
    {
        if (!Ready())
        {
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices, pushData: true);
        Assert.True(provider.UsesPushData);
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        presenter.Run(() => executor.DrawAuto(1, Banks(words), Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var pixels = harness.ReadImageBytes(TargetImage(presenter, words));
        Assert.Equal(Red, Pixel(pixels, Size / 2, Size / 2));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GuestWordReaders_RejectUnmappedMemoryAndClearTheResult(bool cleanOnly)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var host = (IShaderPipelineHost)presenter.Instance;
        presenter.Run(() =>
        {
            const ulong unmappedAddress = 0x12340000;
            uint word = uint.MaxValue;
            var success = cleanOnly
                ? host.TryReadCleanGuestWord(unmappedAddress, out word)
                : host.TryReadGuestWord(unmappedAddress, out word);
            Assert.False(success);
            Assert.Equal(0u, word);
        });
    }

    // The plain reader downloads a GPU-written range first; the clean reader refuses it until the GPU is done.
    [Fact]
    public void GuestWordReaders_HonourGpuOwnershipOfTheRange()
    {
        if (!Ready())
        {
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, BitConverter.GetBytes(0xCAFEF00Du));
        var host = (IShaderPipelineHost)presenter.Instance;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                Assert.True(host.TryReadGuestWord(address, out var word));
                Assert.Equal(0xCAFEF00Du, word);
                Assert.True(host.TryReadCleanGuestWord(address, out word));
                Assert.Equal(0xCAFEF00Du, word);

                _ = harness.Cache.ObtainBuffer(address, 0x1000, isWritten: true);
                Assert.False(host.TryReadCleanGuestWord(address, out _));
                Assert.False(host.TryReadCleanGuestWord(address + 0x800, out _));
                Assert.True(host.TryReadCleanGuestWord(address + 0x2000, out _));
                Assert.True(host.TryReadGuestWord(address, out word));
                Assert.Equal(0xCAFEF00Du, word);
            });
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Finish();
        harness.Shutdown();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DrawsWithFewerTargetsGoOnInTheScopeUnlessTheyReadTheOthers(bool supported)
    {
        if (!Ready()) return;
        using var scene = new DepthScene(_vulkan);
        var presenter = scene.Presenter;
        var harness = scene.Harness;
        supported &= _vulkan.SupportsUnusedAttachments;
        presenter.SetField("_supportsUnusedAttachments", supported);
        var first = scene.Target;
        var last = harness.MapBacked(0x10000, ReadWrite);
        var both = Banks(first);
        both.Context.ColorTargets[1] = RegisterWords.Color(last, Size, Size);
        both.Context.RenderTargetMask = both.Context.ShaderInterface.ColorShaderMask = 0xFF;
        var two = scene.Executor(CreateSolidFragments(1f, 0x40 / 255f), 1);
        var one = scene.Executor(SpirvFixedShaders.CreateSolidFragment(1f, 0f, 0f, 1f), 3);
        var reader = scene.Executor(CreateInvertingFragment(), 5, new ShaderStageResources(
            FixedProgramProvider.EmptyProgram(ShaderStageKind.Pixel, 0x60, new ShaderResourceInfo { Images = [FloatSampledImage] }),
            new ResourceSnapshot { Images = [RegisterWords.Texture(last, GuestPixelFormat.Bits8_8_8_8UNorm, Size, Size)] }));
        long Scopes() => presenter.GetField<long>("_renderingScopesBegun");
        uint Center(ColorTargetWords words) => Pixel(harness.ReadImageBytes(TargetImage(presenter, words)), Size / 2, Size / 2);

        presenter.Run(() =>
        {
            // The first use of a buffer copies its bytes, which ends a scope.
            two.DrawAuto(1, both, Draw());
            one.DrawAuto(1, Banks(first), Draw());
            presenter.InvokeMethod("FlushBatchedGuestCommands");
            var begun = Scopes();
            for (var turn = 0; turn < 3; turn++)
            {
                two.DrawAuto(1, both, Draw());
                one.DrawAuto(1, Banks(first), Draw());
            }

            Assert.Equal(supported ? 1 : 6, Scopes() - begun);
            presenter.InvokeMethod("FlushBatchedGuestCommands");
        });
        harness.Finish();
        Assert.Equal((Red, 0x40404040u), (Center(first), Center(both.Context.ColorTargets[1])));

        presenter.Run(() =>
        {
            var begun = Scopes();
            two.DrawAuto(1, both, Draw());
            reader.DrawAuto(1, Banks(first), Draw());
            Assert.Equal(2, Scopes() - begun);
            presenter.InvokeMethod("FlushBatchedGuestCommands");
        });
        harness.Finish();
        Assert.Equal((0xBFBFBFBFu, 0x40404040u), (Center(first), Center(both.Context.ColorTargets[1])));
    }

    // Every component of location n has value n.
    private static byte[] CreateSolidFragments(params float[] values)
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        var voidType = module.TypeVoid();
        var floatType = module.TypeFloat(32);
        var vec4Type = module.TypeVector(floatType, 4);
        var outputs = new uint[values.Length];
        for (var index = 0; index < values.Length; index++)
        {
            outputs[index] = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Output, vec4Type), SpirvStorageClass.Output);
            module.AddDecoration(outputs[index], SpirvDecoration.Location, (uint)index);
        }

        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddLabel();
        for (var index = 0; index < values.Length; index++)
        {
            var value = module.ConstantFloat(floatType, values[index]);
            module.AddStatement(SpirvOp.Store, outputs[index], module.ConstantComposite(vec4Type, value, value, value, value));
        }

        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.Fragment, main, "main", outputs);
        module.AddExecutionMode(main, SpirvExecutionMode.OriginUpperLeft);
        return module.Build();
    }

    [Fact]
    public void ConsecutiveDraws_ShareOneRenderingScopeAndCloseItBeforeTheSubmit()
    {
        if (!Ready())
        {
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var executor = new RenderExecutor(presenter.RenderHost, new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices));
        var rendering = (IRenderingState)presenter.Instance;
        presenter.Run(() =>
        {
            executor.DrawAuto(1, Banks(words), Draw());
            Assert.True(rendering.IsRendering);
            executor.DrawAuto(2, Banks(words), Draw());
            Assert.True(rendering.IsRendering);
            Assert.Equal(1L, presenter.GetField<long>("_renderingScopesBegun"));
            presenter.InvokeMethod("FlushBatchedGuestCommands");
            Assert.False(rendering.IsRendering);
        });
        harness.Finish();
        var pixels = harness.ReadImageBytes(TargetImage(presenter, words));
        Assert.Equal(Red, Pixel(pixels, Size / 2, Size / 2));
        harness.Shutdown();
    }
}
