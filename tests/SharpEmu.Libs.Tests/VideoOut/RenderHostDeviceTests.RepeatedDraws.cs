// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Buffers;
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

public sealed unsafe partial class RenderHostDeviceTests
{
    // Draws of a triangle over the whole viewport. Each is recorded in the general way until it has a recipe, and from the recipe after that.
    private sealed class RepeatedDraws : IDisposable
    {
        private static long _keys;
        public readonly PresenterUnderTest Presenter;
        private readonly FatalScope _fatal = new();
        private readonly GuestGpuMemory? _previous = GuestGpuMemoryHook.Current;
        private readonly DirectBatch _batch = new();
        private readonly SliceDrawSink _sink = new();
        private readonly ShortSliceTests.Cutter _commands;
        private readonly RenderExecutor _executor;
        private readonly RenderRecorder _recorder;
        private readonly Provider _provider;
        private readonly bool _heap;

        // A buffer descriptor of the value one. A draw that reads no buffer and no image counts as a fill and is not recorded from a recipe.
        public readonly uint[] One;

        public RepeatedDraws(HeadlessVulkan vulkan, bool heap, params Gen5ShaderInstruction[] pixel)
        {
            Presenter = new PresenterUnderTest(vulkan);
            Presenter.SetField("_supportsSecondaryScopes", vulkan.SupportsSecondaryScopes);
            Presenter.SetField("_queueFamilyIndex", vulkan.QueueFamily);
            _heap = heap;
            if (!heap) Presenter.LoadRenderingCommands();
            else Assert.True(Presenter.Run(() => BindlessHeapDeviceTests.CreateHeap(Presenter)));
            Presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
            var stream = (ICommandStreamHost)Presenter.Instance;
            Presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(stream.Memory, stream));
            GuestGpuMemoryHook.Attach(Harness.Gpu);
            Harness.Cache.ObservationGated = true;
            _provider = new Provider((IShaderPipelineHost)Presenter.Instance, heap, pixel);
            _recorder = new RenderRecorder(Presenter.RenderHost, _provider, true, returnsRecords: false);
            _executor = new RenderExecutor(Presenter.RenderHost, _provider, _sink);
            var one = Map(0x3F800000);
            One = [(uint)one, (uint)(one >> 32), 4, 0];
            _commands = Presenter.Run(() => new ShortSliceTests.Cutter(Presenter, record: static _ => { }));
            Presenter.Run(_commands.BindToPresenter);
        }

        public CacheHarness Harness => Presenter.Harness;

        public ulong Map(params uint[] words)
        {
            var address = Harness.MapBacked(0x10000, ReadWrite);
            if (words.Length != 0) Write(address, words);
            return address;
        }

        public void Write(ulong address, params uint[] words)
        {
            Harness.Write(address, MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
            Harness.Store.MarkCpuWrite(address, (ulong)words.Length * sizeof(uint));
        }

        public int Add(RegisterBanks banks, params uint[] user)
        {
            _provider.Use(user, banks.Context.RenderTargetMask > 0xF ? 2 : 1);
            Presenter.Run(() => _executor.DrawAuto(1, banks, Draw()));
            var key = new DirectKey((ulong)Interlocked.Increment(ref _keys), 0xD1EC7);
            var state = new DirectState(key, false);
            state.Learn(_sink.Draw);
            Assert.Null(state.Refusal);
            var words = _batch.Words + _batch.Used;
            Evaluate(state.Vertex!, _provider.VertexUser, words, state.VertexInput);
            Evaluate(state.Pixel!, user, words);
            Assert.Null(DirectDraws.Mismatch(state, words, _sink.Draw));
            DirectDraws.Complete(new DirectCandidate(state, key, new ReadOnlySpan<uint>(words, state.WordCount).ToArray()), _sink.Draw, _executor);
            _batch.Draws[_batch.Count] = new DirectDraw { Variant = Assert.IsType<DirectVariant>(DirectDraws.Find(key)), Count = VertexCount, Instances = 1, Words = _batch.Used };
            _batch.Used += state.WordCount;
            Assert.True(_batch.TryPublish());
            return _batch.Count - 1;
        }

        // From now on a buffer with these corners belongs to the draws, four floats for each. To be called before the first draw.
        public void Fetch(params float[] corners)
        {
            const uint format32x4Float = 77;
            var descriptor = PipelineTestGuest.BufferDescriptor(Map(MemoryMarshal.Cast<float, uint>(corners).ToArray()), 16, (uint)corners.Length / 4, format32x4Float);
            _provider.Fetch(Map([0, 0, 0, 0, .. descriptor]), descriptor);
        }

        // The same draw with other user data.
        public int Again(int index, params uint[] user)
        {
            var draw = _batch.Draws[index] with { Words = _batch.Used };
            var state = draw.Variant.State;
            Evaluate(state.Vertex!, _provider.VertexUser, _batch.Words + _batch.Used, state.VertexInput);
            Evaluate(state.Pixel!, user, _batch.Words + _batch.Used);
            _batch.Draws[_batch.Count] = draw;
            _batch.Used += state.WordCount;
            Assert.True(_batch.TryPublish());
            return _batch.Count - 1;
        }

        private void Evaluate(DirectStage stage, uint[] user, uint* words, DirectVertexInput? vertices = null)
        {
            fixed (ulong* scratch = new ulong[ushort.MaxValue + 1])
                Assert.True(((ICommandStreamHost)Presenter.Instance).TryEvaluateDirect(stage.Table, user, stage.ShaderBase, words + stage.WordOffset, scratch, vertices));
            user.AsSpan(0, stage.UserDataWords).CopyTo(new Span<uint>(words + stage.UserDataOffset, stage.UserDataWords));
        }

        // On the render thread.
        public void Record(int index, bool general = false)
        {
            ref var draw = ref _batch.Draws[index];
            if (!general && draw.Variant.Recipe is not null)
            {
                Assert.Equal(1, Presenter.InvokeMethod("RecordDirect", _batch, index, index + 1, _recorder));
                return;
            }

            var resolved = new ResolvedDraw();
            DirectDraws.Fill(resolved, in draw, _batch.Words + draw.Words);
            Presenter.InvokeMethod("BeginDirectCapture", draw.Variant);
            _recorder.Record(resolved);
            Presenter.InvokeMethod("EndDirectCapture");
            Assert.True(general || draw.Variant.Recipe is not null);
        }

        // The draws recorded apart from their pass, as one strand, and then run in it. Returns the pieces of the strand.
        public int RecordStrand(params int[] indices)
        {
            Harness.Cache.RefreshSnapshot();
            var batch = new DirectBatch(small: true);
            foreach (var index in indices)
            {
                ref var draw = ref _batch.Draws[index];
                var words = draw.Variant.State.WordCount;
                new ReadOnlySpan<uint>(_batch.Words + draw.Words, words).CopyTo(new Span<uint>(batch.Words + batch.Used, words));
                batch.Draws[batch.Count] = draw with { Words = batch.Used };
                batch.Used += words;
                Assert.True(batch.TryPublish());
            }

            var strand = batch.Split(0, batch.Count);
            Presenter.InvokeMethod("DispatchDirectStrand", strand);
            Assert.True(SpinWait.SpinUntil(() => strand.Record is not null, TimeSpan.FromSeconds(10)));
            var pieces = (int)strand.Record!.GetType().GetField("PieceCount", PresenterUnderTest.InstanceMembers)!.GetValue(strand.Record)!;
            DirectDrawTally.Spliced.Take();
            Assert.Equal(indices.Length, Presenter.InvokeMethod("RecordDirect", batch, 0, indices.Length, _recorder));
            Assert.Equal(indices.Length, DirectDrawTally.Spliced.Take());
            Presenter.InvokeMethod("ReleaseDirectStrands", batch);
            return pieces;
        }

        // One observation of guest memory and the draws after it, as one submission.
        public void Submit(Action draws)
        {
            Presenter.Run(() =>
            {
                Presenter.InvokeMethod("NoteObservation");
                draws();
                Presenter.InvokeMethod("FlushBatchedGuestCommands");
            });
            Harness.Finish();
        }

        public (uint Left, uint Right) Halves(ColorTargetWords target)
        {
            var bytes = Harness.ReadImageBytes(TargetImage(Presenter, target));
            return (Pixel(bytes, Size / 4, Size / 2), Pixel(bytes, 3 * Size / 4, Size / 2));
        }

        public void Dispose()
        {
            GuestGpuMemoryHook.Attach(_previous);
            Presenter.Run(() =>
            {
                if (Harness.Scheduler.Active) Harness.Scheduler.Finish();
                Presenter.InvokeMethod("DisposeDirect");
                if (_heap) Presenter.InvokeMethod("DestroyBindlessHeap");
                Presenter.SetField("_commandThread", null!);
                _commands.Dispose();
            });
            Harness.Shutdown();
            Presenter.Dispose();
            _fatal.Dispose();
        }

        // The programs as the pipeline cache returns them for the user data of a draw.
        private sealed class Provider(IShaderPipelineHost host, bool heap, Gen5ShaderInstruction[] pixel) : IShaderPipelineProvider
        {
            private readonly Dictionary<(ShaderStage, int), (ShaderProgram Program, ShaderProgramInfo Info)> _stages = [];
            private GraphicsPrograms _programs = null!;
            private uint[]? _descriptor;

            // The addresses of the attribute table and the buffer table.
            public uint[] VertexUser { get; private set; } = [];

            public void Fetch(ulong tables, uint[] descriptor) =>
                (VertexUser, _descriptor) = ([(uint)tables, (uint)(tables >> 32), (uint)tables + 16, (uint)(tables >> 32)], descriptor);

            public void Use(uint[] user, int targets)
            {
                var attributes = _descriptor is null ? [] : VertexInputResolver.ApplySemantics([4u << 16], new VertexTableWords { AttributeCount = 1, BufferCount = 1, Words = [0, .. _descriptor] });
                var buffers = VertexInputResolver.MergeBuffers(attributes, 0);
                _programs = new GraphicsPrograms
                {
                    VertexInput = new VertexInputInfo
                    {
                        Stage = Stage(ShaderStage.Vertex, [], VertexUser, 1, out var vertex), FetchEmbedded = _descriptor is not null, FetchBufferRegister = 2,
                        Attributes = [.. attributes], Buffers = buffers,
                    },
                    PixelInput = new PixelInputInfo { Stage = Stage(ShaderStage.Pixel, pixel, user, targets, out var fragment) },
                    Vertex = vertex, Pixel = fragment,
                };
            }

            private ShaderStageResources Stage(ShaderStage stage, Gen5ShaderInstruction[] instructions, uint[] user, int targets, out ShaderProgram program)
            {
                var known = _stages.TryGetValue((stage, targets), out var entry);
                var decoded = Program([.. instructions.Append(EndProgram(0)).Select(static (instruction, index) => instruction with { Pc = (uint)index * 8 })]);
                var id = (ulong)stage + 1 + ((ulong)targets << 8);
                var hash = 0xD1EC_7000 + id;
                var reads = heap && stage == ShaderStage.Pixel;
                var plan = known ? entry.Info.Plan! : ShaderResourcePlan.Extract(decoded, stage, hash, 0, (uint)user.Length, waveSize: 64, bindlessHeap: reads,
                    scalarDataOnDevice: reads ? false : null, preferHeapRecords: true);
                var snapshot = new ResourceSnapshot();
                var specialization = new ResourceSpecialization();
                Assert.True(ResourceMaterializer.Materialize(plan, Inputs(user), ref snapshot, ref specialization));
                if (!known)
                {
                    var resources = ResourceMaterializer.ApplyTo(plan, specialization);
                    var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(decoded, 0, (uint)user.Length, plan.Graph.ExcludedUserDataRegisters),
                        false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), BindingLayout.ReadsShaderBase(decoded), 0);
                    var spirv = _descriptor is null ? SpirvFixedShaders.CreateFullscreenVertex(0) : CreateInputVertex();
                    if (stage == ShaderStage.Pixel)
                    {
                        var request = new ShaderCompileRequest(plan, resources, layout) { PixelOutputs = [.. Enumerable.Range(0, targets).Select(static index => new Gen5PixelOutputBinding((uint)index, (uint)index, Gen5PixelOutputKind.Float))] };
                        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var error), error);
                        spirv = compiled.Spirv;
                    }

                    entry = (new ShaderProgram(id, host.CreateShaderModule(new VulkanCompiledGuestShader(spirv), stage, hash, id)), new ShaderProgramInfo
                    {
                        Stage = stage == ShaderStage.Vertex ? ShaderStageKind.Vertex : ShaderStageKind.Pixel, Hash = hash, Plan = plan, Resources = resources, Bindings = layout,
                        UserDataCount = (uint)user.Length, WaveSize = 64, UsesDeviceAddresses = resources.Info.UsesDeviceAddresses,
                        DeviceAddressReadsBounded = plan.DeviceAddressReadsBounded, DeviceAddressReadsWindowed = plan.DeviceAddressReadsWindowed,
                        DeviceAddressWindowBytes = plan.DeviceAddressWindowBytes,
                        Images = heap ? [] : [.. resources.Info.Images.Select(static image => new ImageResourceInfo(Libs.Gpu.Rendering.ImageResourceClass.Sampled, image.Written))],
                        Buffers = [.. resources.Info.Buffers.Select(static buffer => new BufferResourceInfo(buffer.Read, buffer.Written, buffer.Atomic, buffer.Formatted, buffer.Scalar, buffer.MaxByteExtent))],
                    });
                    _stages.Add((stage, targets), entry);
                }

                program = entry.Program;
                return new ShaderStageResources(entry.Info, snapshot);
            }

            public GraphicsPrograms GetGraphicsPrograms(RegisterBanks banks, ReadOnlySpan<ColorComponentMap> targetExportMapping, bool pixelActive, bool depthBound) => _programs;

            public PipelineHandle CreateGraphicsPipeline(ReadOnlySpan<ColorTargetState> colors, in DepthAttachmentState depth, VertexInputInfo vertexInput, PixelInputInfo? pixelInput,
                ContextRegisters context, in RenderingState rendering, PrimitiveTopology topology, bool primitiveRestartEnabled, bool disableBlending, ShaderProgram vertexProgram,
                ShaderProgram pixelProgram) => host.CreateGraphicsPipeline(ShaderPipelineCache.BuildGraphicsDescription(colors, in depth, vertexInput, pixelInput, context, in rendering,
                    topology, primitiveRestartEnabled, disableBlending, vertexProgram, pixelProgram, host.NoAttachmentSampleCounts));

            public ComputeProgram GetComputeProgram(ComputeStageRegisters compute, ShaderInterfaceRegisters shaderInterface, uint dispatchInitiator, uint dimensionX, uint dimensionY,
                uint dimensionZ) => throw new InvalidOperationException();

            public PipelineHandle CreateComputePipeline(ComputeInputInfo input, ShaderProgram program) => throw new InvalidOperationException();
        }
    }

    // The first vertex input is the position.
    private static byte[] CreateInputVertex()
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        var voidType = module.TypeVoid();
        var vec4Type = module.TypeVector(module.TypeFloat(32), 4);
        var corner = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, vec4Type), SpirvStorageClass.Input);
        module.AddDecoration(corner, SpirvDecoration.Location, 0);
        var position = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Output, vec4Type), SpirvStorageClass.Output);
        module.AddDecoration(position, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.Position);
        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddLabel();
        module.AddStatement(SpirvOp.Store, position, module.AddInstruction(SpirvOp.Load, vec4Type, corner));
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.Vertex, main, "main", [corner, position]);
        return module.Build();
    }

    private static Gen5ShaderInstruction ExportColor(params uint[] vectors) => ExportTarget(0, true, vectors);

    private static Gen5ShaderInstruction ExportTarget(uint target, bool done, params uint[] vectors) =>
        new(0, Gen5ShaderEncoding.Exp, "Exp", [0, 0], [.. vectors.Select(Gen5Operand.Vector)], [], new Gen5ExportControl(target, 15, false, done, ValidMask: true));

    // Red with full alpha, from the buffer descriptor in the user data at the register.
    private static Gen5ShaderInstruction[] ExportRed(uint register) => [BufferAccess(0, "BufferLoadDword", register, vectorData: 0, vectorAddress: 20), MoveVector(0, 1, 0), ExportColor(0, 1, 1, 0)];

    private static RegisterBanks HalfBanks(ColorTargetWords target, bool right)
    {
        var banks = Banks(target);
        var whole = banks.Context.ScreenViewport.Primary;
        banks.Context.ScreenViewport.Primary = whole with { XScale = Size / 4f, XOffset = right ? 3 * Size / 4f : Size / 4f };
        return banks;
    }

    // A fill of a target's color metadata is taken as a clear and does not end the pass. The next draw loads the clear, also when it is recorded
    // from its recipe. The keys of a tiled target hold their clear themselves, for others the cache remembers it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARepeatedDrawLoadsTheClearOfAFillDuringItsPass(bool keys)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready()) return;
        using var draws = new RepeatedDraws(_vulkan!, false, ExportRed(0));
        var metadata = draws.Map([.. Enumerable.Repeat(uint.MaxValue, 0x1000)]);
        var target = RegisterWords.Color(draws.Map(), Size, Size, keys ? GuestTileMode.RenderTarget : GuestTileMode.Linear);
        target = target with { Info = target.Info | (1u << 28), DccAddress = metadata };
        var whole = draws.Add(Banks(target), draws.One);
        var left = draws.Add(HalfBanks(target, right: false), draws.One);
        for (var pass = 0; pass < 3; pass++)
        {
            draws.Submit(() =>
            {
                draws.Record(whole, general: true);
                var host = draws.Presenter.RenderHost;
                Assert.True(host.TryAbsorbDccFill(metadata, 0x1000, 0) || host.TryFillDccMetadata(metadata, 0x1000, 0));
                draws.Record(left);
            });
            Assert.Equal((Red, 0u), draws.Halves(target));
        }
    }

    // An HTile fill leaves the clear of the layers of a depth surface to their next use, which can be a sample of a repeated draw.
    [Fact]
    public void ARepeatedDrawSamplesTheClearOfADepthLayer()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready()) return;
        using var draws = new RepeatedDraws(_vulkan!, false, Image(0, "ImageLoad", 0, dimension: 5, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0));
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var surface = draws.Harness.MapBacked(0x50000, ReadWrite);
        var depth = RegisterWords.Depth(surface, Size, Size);
        depth = depth with { ZInfo = depth.ZInfo | (1u << 29), HtileBase = surface + 0x30000 };
        var passes = new int[2];
        for (var layer = 0u; layer < 2; layer++)
        {
            var banks = Banks(target);
            (banks.Context.DepthClearValue, banks.Context.DepthTarget) = (0.75f, depth with { DepthView = layer | (layer << 13) });
            passes[layer] = draws.Add(banks, RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1, GuestImageType.Color2DArray));
        }

        var words = RegisterWords.Texture(surface, GuestPixelFormat.Bits32Float, Size, Size, GuestImageType.Color2DArray, GuestTileMode.Depth, layers: 2, baseArray: 1);
        words[3] = (words[3] & ~0xFFFu) | ViewFormatRules.PackDestinationSelect(4, 0, 0, 1);
        words[6] = (1u << 21) | ((uint)(depth.HtileBase >> 8) << 24);
        words[7] = (uint)(depth.HtileBase >> 16);
        var sample = draws.Add(Banks(target), words);
        draws.Submit(() => Array.ForEach(passes, pass => draws.Record(pass, general: true)));
        for (var use = 0; use < 3; use++) draws.Submit(() => draws.Record(sample));
        var drawn = draws.Halves(target).Left;
        draws.Presenter.Run(() => draws.Harness.Cache.FillBuffer(depth.HtileBase, 2 * 0x8000, 0xFFFFFFF0, isGds: false));
        draws.Submit(() => draws.Record(sample));
        Assert.NotEqual(drawn, draws.Halves(target).Left);
        Assert.Equal(0xFF0000BFu, draws.Halves(target).Left);
    }

    // A record of the image table begins to name the draw's own target. The record finds the image before the target is acquired, so the image stays an
    // attachment for the pass and for the barrier of the next reader.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADrawKeepsATargetThatItsImageTableNames(bool general)
    {
        using var vulkan = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true) || !vulkan.SupportsDynamicRendering) return;
        using var draws = new RepeatedDraws(vulkan, true, BufferAccess(0, "BufferLoadDword", 4, vectorData: 7, vectorAddress: 20), ReadFirstLane(0, 106, 7),
            Sop2(0, "SLshlB32", 106, Gen5Operand.Scalar(106), Operand(5)), ScalarBufferLoad(0, 0, destination: 16, count: 8, dynamicOffsetRegister: 106), Image(0, "ImageLoad", 16, dmask: 1),
            MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0));
        var record = draws.Map(0u);
        var table = draws.Map(RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1));
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var draw = draws.Add(Banks(target), (uint)table, (uint)(table >> 32) | 32u << 16, 2, 0, (uint)record, (uint)(record >> 32), 4, 0);
        draws.Submit(() => draws.Record(draw));
        // The record can be empty until the feedback of the first draw arrives.
        for (var attempt = 0; draws.Halves(target).Left != Red; attempt++)
        {
            Assert.True(attempt < 50);
            Thread.Sleep(25);
            draws.Submit(() => draws.Record(draw));
        }

        draws.Write(table + 32, RegisterWords.Texture(target.BaseAddress, GuestPixelFormat.Bits8_8_8_8UNorm, Size, Size));
        draws.Presenter.Run(() => draws.Presenter.InvokeMethod("NoteHeapMemoryChanged"));
        var image = TargetImage(draws.Presenter, target);
        Assert.Null(image.HeapChanged);
        var access = AccessFlags.None;
        draws.Submit(() =>
        {
            access = image.Backing.State.Access;
        });
        Assert.NotNull(image.HeapChanged);
        Assert.Same(image, TargetImage(draws.Presenter, target));
        Assert.True((access & AccessFlags.ColorAttachmentWriteBit) != 0, $"access={access}");
    }

    // Samples count from the first draw of a pass on, and that draw can come from a recipe.
    [Fact]
    public void ARepeatedDrawCountsItsSamples()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || !_vulkan!.SupportsSecondaryScopes) return;
        using var draws = new RepeatedDraws(_vulkan, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0));
        draws.Presenter.SetField("_supportsPreciseOcclusion", true);
        var banks = Banks(RegisterWords.Color(draws.Map(), Size, Size));
        banks.Context.DepthCountControl = 0x100;
        var draw = draws.Add(banks, RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1));
        for (var pass = 0; pass < 2; pass++) draws.Submit(() => draws.Record(draw));
        Assert.Equal(2 * Size * Size, CountedSamples(draws.Presenter));
        draws.Submit(() => Assert.Equal(1, draws.RecordStrand([.. Enumerable.Repeat(draw, DirectStrand.MinimumDraws)])));
        Assert.Equal((2 + DirectStrand.MinimumDraws) * Size * Size, CountedSamples(draws.Presenter));
    }

    private static ulong CountedSamples(PresenterUnderTest presenter)
    {
        var samples = 0ul;
        presenter.Run(() => Assert.True(((ICommandStreamHost)presenter.Instance).TryReadOcclusionCounter(0, out samples)));
        return samples;
    }

    // A draw binds the vertex buffer that its tables name now, on the render thread and in a strand.
    [Fact]
    public void ARepeatedDrawTakesItsCornersFromTheBufferItNamesNow()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || !_vulkan!.SupportsSecondaryScopes) return;
        using var draws = new RepeatedDraws(_vulkan, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0));
        uint[] Texel(float value) => RegisterWords.Texture(draws.Map(BitConverter.SingleToUInt32Bits(value)), GuestPixelFormat.Bits32Float, 1, 1);
        void Side(float x) => draws.Fetch(x, -1, 0.5f, 1, x, 1, 0.5f, 1, -0.2f * x, 0, 0.5f, 1);
        var (red, black) = (Texel(1), Texel(0));
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        Side(-1);
        var left = draws.Add(Banks(target), red);
        for (var pass = 0; pass < 2; pass++) draws.Submit(() => draws.Record(left));
        Assert.Equal((Red, 0u), draws.Halves(target));
        Side(1);
        var right = draws.Again(left, red);
        draws.Submit(() => draws.Record(right));
        Assert.Equal((Red, Red), draws.Halves(target));

        draws.Fetch(-1, -1, 0.5f, 1, 3, -1, 0.5f, 1, -1, 3, 0.5f, 1);
        var wipe = draws.Add(Banks(target), black);
        draws.Submit(() => draws.Record(wipe, general: true));
        draws.Submit(() => Assert.Equal(1, draws.RecordStrand([.. Enumerable.Repeat(right, DirectStrand.MinimumDraws)])));
        Assert.Equal((0xFF000000, Red), draws.Halves(target));
    }

    // User data that does not fit into the push constants lies in a buffer. Each draw of a strand binds its own.
    [Fact]
    public void ADrawOfAStrandReadsItsOwnShaderData()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || !_vulkan!.SupportsSecondaryScopes) return;
        const int words = 96;
        // Red is the texel and all words behind its descriptor.
        using var draws = new RepeatedDraws(_vulkan, false, [Image(0, "ImageLoad", 0, dmask: 1),
            .. Enumerable.Range(8, words - 8).Select(static register => Vop2(0, "VAddF32", 4, Gen5Operand.Scalar((uint)register), Gen5Operand.Vector(4))),
            MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0)]);
        var black = RegisterWords.Texture(draws.Map(0u), GuestPixelFormat.Bits32Float, 1, 1);
        uint[] User(float red) => [.. black, .. new uint[words - 9], BitConverter.SingleToUInt32Bits(red)];
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var (left, right) = (draws.Add(HalfBanks(target, right: false), User(0)), draws.Add(HalfBanks(target, right: true), User(0)));
        for (var pass = 0; pass < 2; pass++)
        {
            draws.Submit(() =>
            {
                draws.Record(left);
                draws.Record(right);
            });
        }

        Assert.Equal((0xFF000000, 0xFF000000), draws.Halves(target));
        var (leftRed, rightRed) = (draws.Again(left, User(1)), draws.Again(right, User(1)));
        draws.Submit(() => Assert.Equal(1, draws.RecordStrand(left, rightRed, leftRed, right, leftRed, right, left, rightRed)));
        Assert.Equal((0xFF000000, Red), draws.Halves(target));
        draws.Submit(() => Assert.Equal(1, draws.RecordStrand(rightRed, left, rightRed, left, rightRed, left, right, leftRed)));
        Assert.Equal((Red, 0xFF000000), draws.Halves(target));
    }

    // Draws that use no stencil and draws that test it alone, in one strand. The targets are acquired once for a piece of a strand, and only a draw that
    // uses stencil loads its pending clear.
    [Fact]
    public void AStrandLoadsAStencilClearForItsDrawsThatTestStencil()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || !_vulkan!.SupportsSecondaryScopes) return;
        using var draws = new RepeatedDraws(_vulkan, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0));
        var red = RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1);
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var surface = draws.Harness.MapBacked(0x50000, ReadWrite);
        var depth = RegisterWords.Depth(surface, Size, Size, stencilBase: surface + 0x10000);
        depth = depth with { ZInfo = depth.ZInfo | (1u << 29), HtileBase = surface + 0x30000 };
        int Add(bool right, uint depthControl)
        {
            var banks = HalfBanks(target, right);
            (banks.Context.DepthClearValue, banks.Context.StencilClearValue, banks.Context.DepthTarget) = (1f, 5, depth with { DepthControl = depthControl });
            banks.Context.StencilMask = new StencilMaskRegisters { TestValue = 5, Mask = 0xFF, TestValueBack = 5, MaskBack = 0xFF };
            return draws.Add(banks, red);
        }

        // The left half writes depth. The right half passes where the stencil is 5.
        var (left, right) = (Add(false, depth.DepthControl), Add(true, 1u | (2u << 8) | (2u << 20)));
        for (var pass = 0; pass < 2; pass++)
        {
            draws.Submit(() =>
            {
                draws.Record(left);
                draws.Record(right);
            });
        }

        Assert.Equal((Red, 0u), draws.Halves(target));
        draws.Submit(() =>
        {
            Assert.True(draws.Presenter.RenderHost.ClearMetadata(depth.HtileBase, 0, 0x8000));
            draws.RecordStrand(left, left, left, left, right, right, right, right);
        });
        Assert.Equal((Red, Red), draws.Halves(target));
    }
}
