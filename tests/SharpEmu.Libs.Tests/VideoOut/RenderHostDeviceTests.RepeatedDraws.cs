// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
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
        private int _inline;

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
            _commands = Presenter.Run(() => new ShortSliceTests.Cutter(Presenter, record: work =>
            {
                var batch = (DirectBatch)work;
                _inline++;
                Assert.Equal(batch.Published, Presenter.InvokeMethod("RecordDirect", batch, 0, batch.Published, _recorder));
            }));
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

        public int Add(RegisterBanks banks, params uint[] user) => Add(banks, user, new DirectDraw { Count = VertexCount, Instances = 1, ObjectId = banks.UserConfig.ObjectId });

        // An indexed draw for each of the records at these offsets from the arguments.
        public int AddIndirect(RegisterBanks banks, uint[] user, ulong indices, ulong arguments, uint[] offsets) =>
            Add(banks, user, new DirectDraw { IndexAddress = indices, Arguments = arguments, Offsets = offsets, Count = VertexCount, Instances = 1 });

        private int Add(RegisterBanks banks, uint[] user, DirectDraw draw)
        {
            _provider.Use(user, banks.Context.RenderTargetMask > 0xF ? 2 : 1, ObjectIdOutput.SlotFor(banks.Context) != ObjectIdOutput.NoSlot);
            Presenter.Run(() =>
            {
                if (draw.Arguments == 0) _executor.DrawAuto(1, banks, Draw());
                else _executor.DrawIndexedCore(1, banks, new DrawIndexedArguments(0, 0, draw.Count, draw.IndexAddress, 1, 1, 0, 0, DrawOffsetSource.IndirectArguments, draw.Arguments), draw.Offsets);
            });
            var key = new DirectKey((ulong)Interlocked.Increment(ref _keys), 0xD1EC7);
            var state = new DirectState(key, draw.Arguments != 0);
            state.Learn(_sink.Draw);
            Assert.Null(state.Refusal);
            var words = _batch.Words + _batch.Used;
            Evaluate(state.Vertex!, _provider.VertexUser, words, state.VertexInput);
            Evaluate(state.Pixel!, user, words);
            Assert.Null(DirectDraws.Mismatch(state, words, _sink.Draw));
            DirectDraws.Complete(new DirectCandidate(state, key, new ReadOnlySpan<uint>(words, state.WordCount).ToArray()), _sink.Draw, _executor);
            _batch.Draws[_batch.Count] = draw with { Variant = Assert.IsType<DirectVariant>(DirectDraws.Find(key)), Words = _batch.Used };
            _batch.Used += state.WordCount;
            Assert.True(_batch.TryPublish());
            return _batch.Count - 1;
        }

        // From now on a buffer with these corners belongs to the draws, four floats for each. To be called before the first draw.
        public ulong Fetch(params float[] corners)
        {
            const uint format32x4Float = 77;
            var address = Map(MemoryMarshal.Cast<float, uint>(corners).ToArray());
            var descriptor = PipelineTestGuest.BufferDescriptor(address, 16, (uint)corners.Length / 4, format32x4Float);
            _provider.Fetch(Map([0, 0, 0, 0, .. descriptor]), descriptor);
            return address;
        }

        // The draw gets the targets of another one, as when a title goes on with its next buffer.
        public void Retarget(int index, int other) => _batch.Draws[index].Variant.Template.CopyFrom(_batch.Draws[other].Variant.Template);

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

        // The same draw with another object id.
        public int AgainAs(int index, uint objectId, uint[] user)
        {
            var again = Again(index, user);
            _batch.Draws[again].ObjectId = objectId;
            return again;
        }

        public object Recipe(int index) => _batch.Draws[index].Variant.Recipe!;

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

        // The draws from their recipes one after another, as a batch that has no strand.
        public void RecordTogether(int first, int end) => Assert.Equal(end - first, Presenter.InvokeMethod("RecordDirect", _batch, first, end, _recorder));

        // How often a persistent buffer was asked for by its range.
        public long Obtained => (long)typeof(GuestBufferCache).GetField("_obtainMemoClock", PresenterUnderTest.InstanceMembers)!.GetValue(Harness.Cache)!;

        // Whether the render thread has looked for the buffer of this descriptor by itself.
        public bool Resolved(uint[] descriptor)
        {
            var table = new ReadOnlySpan<uint>((uint*)System.Reflection.Pointer.Unbox(PresenterUnderTest.PresenterType.GetProperty("DirectBufferTable", PresenterUnderTest.InstanceMembers)!.GetValue(Presenter.Instance)!), 16 << 16);
            for (var entry = 0; entry < table.Length; entry += 16)
                if (table.Slice(entry, 4).SequenceEqual(descriptor)) return true;
            return false;
        }

        // The draws recorded apart from their pass, as one strand and not in a slice behind other work, and then run in it. Returns the pieces of the strand.
        public int RecordStrand(params int[] indices) => RecordStrand(indices, static () => { }, indices.Length);

        public int RecordStrand(int[] indices, Action beforeRun, int spliced)
        {
            Harness.Cache.RefreshSnapshot();
            var batch = BatchOf(indices);
            _commands.Call(static () => { });
            _commands.Add(batch);
            _commands.Call(static () => { });
            Assert.Empty(_commands.Cut());
            var strand = Assert.IsType<DirectStrand>(batch.Strands[0]);
            Assert.True(SpinWait.SpinUntil(() => strand.Record is not null, TimeSpan.FromSeconds(10)));
            var pieces = (int)strand.Record!.GetType().GetField("PieceCount", PresenterUnderTest.InstanceMembers)!.GetValue(strand.Record)!;
            beforeRun();
            _ = SharpEmu.Libs.VideoOut.VulkanVideoPresenter.TakeDirectReport();
            _commands.Run();
            var report = SharpEmu.Libs.VideoOut.VulkanVideoPresenter.TakeDirectReport();
            Assert.True(report.Contains($" spliced={spliced} ", StringComparison.Ordinal), $"Expected {spliced} spliced draws,{report[report.IndexOf(" misses=", StringComparison.Ordinal)..]}");
            Presenter.InvokeMethod("ReleaseDirectStrands", batch);
            return pieces;
        }

        private DirectBatch BatchOf(params int[] indices)
        {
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

            return batch;
        }

        // Each draw as a batch of its own with a label behind it, all in one slice, far behind what the render thread runs. Returns how many of them it recorded itself.
        public int RecordApart(params int[] indices)
        {
            Harness.Cache.RefreshSnapshot();
            _inline = 0;
            for (var call = 0; call < 6 * 96; call++) _commands.Call(static () => { });
            foreach (var index in indices)
            {
                _commands.Add(BatchOf(index));
                _commands.InSlice(static () => { });
            }

            _commands.Call(static () => { });
            var (_, done, _) = Assert.Single(_commands.Cut());
            Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
            _commands.Run();
            return _inline;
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

            // The hardware writes the object id to the last target.
            public void Use(uint[] user, int targets, bool objectId)
            {
                var attributes = _descriptor is null ? [] : VertexInputResolver.ApplySemantics([4u << 16], new VertexTableWords { AttributeCount = 1, BufferCount = 1, Words = [0, .. _descriptor] });
                var buffers = VertexInputResolver.MergeBuffers(attributes, 0);
                _programs = new GraphicsPrograms
                {
                    VertexInput = new VertexInputInfo
                    {
                        Stage = Stage(ShaderStage.Vertex, [], VertexUser, 1, false, out var vertex), FetchEmbedded = _descriptor is not null, FetchBufferRegister = 2,
                        Attributes = [.. attributes], Buffers = buffers,
                    },
                    PixelInput = new PixelInputInfo { Stage = Stage(ShaderStage.Pixel, pixel, user, targets, objectId, out var fragment) },
                    Vertex = vertex, Pixel = fragment,
                };
            }

            private ShaderStageResources Stage(ShaderStage stage, Gen5ShaderInstruction[] instructions, uint[] user, int targets, bool objectId, out ShaderProgram program)
            {
                var known = _stages.TryGetValue((stage, targets), out var entry);
                var decoded = Program([.. instructions.Append(EndProgram(0)).Select(static (instruction, index) => instruction with { Pc = (uint)index * 8 })]);
                var id = (ulong)stage + 1 + ((ulong)targets << 8);
                var hash = 0xD1EC_7000 + id;
                var reads = heap && stage == ShaderStage.Pixel;
                var plan = known ? entry.Info.Plan! : ShaderResourcePlan.Extract(decoded, stage, hash, 0, (uint)user.Length, waveSize: 64, bindlessHeap: reads,
                    scalarDataOnDevice: reads ? false : null, preferHeapRecords: true, hostBoundsConstants: reads);
                var snapshot = new ResourceSnapshot();
                var specialization = new ResourceSpecialization();
                Assert.True(ResourceMaterializer.Materialize(plan, Inputs(user), ref snapshot, ref specialization));
                if (!known)
                {
                    var resources = ResourceMaterializer.ApplyTo(plan, specialization);
                    var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(decoded, 0, (uint)user.Length, plan.Graph.ExcludedUserDataRegisters),
                        false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), BindingLayout.ReadsShaderBase(decoded), 0, usesObjectId: objectId, tableBlock: heap);
                    var reach = new ShaderCompileRequest(plan, resources, layout).ConstantReach;
                    var spirv = _descriptor is null ? SpirvFixedShaders.CreateFullscreenVertex(0) : CreateInputVertex();
                    if (stage == ShaderStage.Pixel)
                    {
                        var outputs = Enumerable.Range(0, targets).Select(static index => new Gen5PixelOutputBinding((uint)index, (uint)index, Gen5PixelOutputKind.Float)).ToArray();
                        if (objectId) outputs[^1] = outputs[^1] with { Kind = Gen5PixelOutputKind.Uint, ExportTarget = ContextRegisters.ColorTargetCount + (uint)targets - 1, ObjectId = Gen5PixelObjectId.ObjectId };
                        var request = new ShaderCompileRequest(plan, resources, layout) { PixelOutputs = outputs };
                        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var error), error);
                        spirv = compiled.Spirv;
                    }

                    entry = (new ShaderProgram(id, host.CreateShaderModule(new VulkanCompiledGuestShader(spirv), stage, hash, id)), new ShaderProgramInfo
                    {
                        Stage = stage == ShaderStage.Vertex ? ShaderStageKind.Vertex : ShaderStageKind.Pixel, Hash = hash, Plan = plan, Resources = resources, Bindings = layout,
                        UserDataCount = (uint)user.Length, WaveSize = 64, UsesDeviceAddresses = resources.Info.UsesDeviceAddresses,
                        DeviceAddressReadsBounded = plan.DeviceAddressReadsBounded, DeviceAddressReadsWindowed = plan.DeviceAddressReadsWindowed,
                        DeviceAddressWindowBytes = plan.DeviceAddressWindowBytes,
                        Images = [.. resources.Info.Images.Select(static image =>
                            new ImageResourceInfo(image.Written ? Libs.Gpu.Rendering.ImageResourceClass.Storage : Libs.Gpu.Rendering.ImageResourceClass.Sampled, image.Written))],
                        Buffers = [.. resources.Info.Buffers.Select((buffer, index) => new BufferResourceInfo(buffer.Read, buffer.Written, buffer.Atomic, buffer.Formatted, buffer.Scalar,
                            buffer.MaxByteExtent, index < reach.Length ? reach[index] : 0))],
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

    // The image of the record that the first buffer names, from a table of images in the user data.
    private static Gen5ShaderInstruction[] ExportTableRecord() => [BufferAccess(0, "BufferLoadDword", 4, vectorData: 7, vectorAddress: 20), ReadFirstLane(0, 106, 7),
        Sop2(0, "SLshlB32", 106, Gen5Operand.Scalar(106), Operand(5)), ScalarBufferLoad(0, 0, destination: 16, count: 8, dynamicOffsetRegister: 106), Image(0, "ImageLoad", 16, dmask: 1),
        MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0)];

    private static uint[] TableUser(ulong table, ulong record) => [(uint)table, (uint)(table >> 32) | 32u << 16, 2, 0, (uint)record, (uint)(record >> 32), 4, 0];

    // The record can be empty until the feedback of the first draw arrives.
    private static void RecordUntilRed(RepeatedDraws draws, int draw, ColorTargetWords target)
    {
        draws.Submit(() => draws.Record(draw));
        for (var attempt = 0; draws.Halves(target).Left != Red; attempt++)
        {
            Assert.True(attempt < 50);
            Thread.Sleep(25);
            draws.Submit(() => draws.Record(draw));
        }
    }

    // A record of the image table begins to name the draw's own target. The record finds the image before the target is acquired, so the image stays an
    // attachment for the pass and for the barrier of the next reader.
    [Theory]
    [InlineData(true, 1, false)]
    [InlineData(false, 1, false)]
    [InlineData(false, 5, false)]
    [InlineData(false, 8, true)]
    public void ADrawKeepsATargetThatItsImageTableNames(bool general, int count, bool strand)
    {
        using var vulkan = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true) || !vulkan.SupportsDynamicRendering || (strand && !vulkan.SupportsSecondaryScopes)) return;
        using var draws = new RepeatedDraws(vulkan, true, ExportTableRecord());
        var record = draws.Map(0u);
        var table = draws.Map(RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1));
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var draw = draws.Add(Banks(target), TableUser(table, record));
        RecordUntilRed(draws, draw, target);

        int[] together = [.. Enumerable.Range(0, count).Select(_ => draws.Again(draw, TableUser(table, record)))];
        draws.Write(table + 32, RegisterWords.Texture(target.BaseAddress, GuestPixelFormat.Bits8_8_8_8UNorm, Size, Size));
        draws.Presenter.Run(() => draws.Presenter.InvokeMethod("NoteHeapMemoryChanged"));
        var image = TargetImage(draws.Presenter, target);
        Assert.Null(image.HeapChanged);
        var access = AccessFlags.None;
        draws.Submit(() =>
        {
            if (strand) Assert.Equal(1, draws.RecordStrand(together));
            else if (count == 1) draws.Record(draw, general);
            else draws.RecordTogether(together[0], together[^1] + 1);
            access = image.Backing.State.Access;
        });
        Assert.NotNull(image.HeapChanged);
        Assert.Same(image, TargetImage(draws.Presenter, target));
        Assert.True((access & AccessFlags.ColorAttachmentWriteBit) != 0, $"access={access}");
    }

    [Theory]
    [InlineData("general")]
    [InlineData("recipe")]
    [InlineData("strand")]
    public void ConstantsPastTheEndOfTheirBufferReadZero(string path)
    {
        const uint yellow = 0xFF00FFFF;
        const uint black = 0xFF000000;
        using var vulkan = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true) || !vulkan.SupportsDynamicRendering || (path == "strand" && !vulkan.SupportsSecondaryScopes)) return;
        using var draws = new RepeatedDraws(vulkan, true, ScalarBufferLoad(0, 0, 16), ScalarBufferLoad(0, 0, 17, immediateOffset: 16), MoveVectorFromScalar(0, 0, 16),
            MoveVectorFromScalar(0, 1, 17), MoveVector(0, 2, 0), MoveVector(0, 3, 0x3F800000), ExportColor(0, 1, 2, 3));
        var words = draws.Map(0x3F800000, 0, 0, 0, 0x3F800000);
        uint[] Constants(uint bytes) => bytes == 0 ? [0, 0, 0, 0] : [(uint)words, (uint)(words >> 32), bytes, 0];
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var (left, right) = (draws.Add(HalfBanks(target, right: false), Constants(20)), draws.Add(HalfBanks(target, right: true), Constants(4)));
        for (var pass = 0; pass < 3; pass++)
        {
            draws.Submit(() => Array.ForEach([left, right], draw => draws.Record(draw, path == "general")));
            Assert.Equal((yellow, Red), draws.Halves(target));
        }

        foreach (var (first, second, seen) in new[] { (4u, 20u, (Red, yellow)), (0u, 4u, (black, Red)), (20u, 0u, (yellow, black)), (4u, 0u, (Red, black)) })
        {
            int[] order = [.. Enumerable.Range(0, 8).Select(index => index % 2 == 0 ? draws.Again(left, Constants(first)) : draws.Again(right, Constants(second)))];
            draws.Submit(() =>
            {
                if (path == "strand") Assert.Equal(1, draws.RecordStrand(order));
                else if (path == "recipe") draws.RecordTogether(order[0], order[^1] + 1);
                else Array.ForEach(order, draw => draws.Record(draw, general: true));
            });
            Assert.Equal(seen, draws.Halves(target));
        }
    }

    [Theory]
    [InlineData(4u, Red)]
    [InlineData(20u, 0xFF00FFFF)]
    public void ConstantsOfTheGpuPastTheEndOfTheirBufferReadZero(uint bytes, uint seen)
    {
        using var vulkan = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true) || !vulkan.SupportsDynamicRendering) return;
        using var draws = new RepeatedDraws(vulkan, true, ScalarBufferLoad(0, 0, 16), ScalarBufferLoad(0, 0, 17, immediateOffset: 16), MoveVectorFromScalar(0, 0, 16),
            MoveVectorFromScalar(0, 1, 17), MoveVector(0, 2, 0), MoveVector(0, 3, 0x3F800000), ExportColor(0, 1, 2, 3));
        var words = draws.Map(0, 0, 0, 0, 0);
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var draw = draws.Add(Banks(target), (uint)words, (uint)(words >> 32), bytes, 0);
        for (var pass = 0; pass < 3; pass++)
        {
            draws.Submit(() => draws.Record(draw));
            Assert.Equal(0xFF000000, draws.Halves(target).Left);
        }

        var ones = draws.Map([.. Enumerable.Repeat(0x3F800000u, 5)]);
        draws.Submit(() =>
        {
            var command = draws.Harness.Scheduler.Current;
            var (source, sourceOffset) = draws.Harness.Cache.ObtainBuffer(ones, 20, false);
            var (written, offset) = draws.Harness.Cache.ObtainBuffer(words, 20, true);
            written.CopyFrom(command, source, sourceOffset, offset, 20);
            Assert.True(draws.Harness.Cache.HasGpuDirtyPages(words, 20));
            draws.Record(draw, general: true);
        });
        Assert.Equal(seen, draws.Halves(target).Left);
    }

    // Draws of a strand read the records of their tables as they are when the strand runs.
    [Fact]
    public void AStrandReadsTheImageTablesOfItsDraws()
    {
        using var vulkan = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true) || vulkan is not { SupportsDynamicRendering: true, SupportsSecondaryScopes: true }) return;
        using var draws = new RepeatedDraws(vulkan, true, ExportTableRecord());
        uint[] Texel(float value) => RegisterWords.Texture(draws.Map(BitConverter.SingleToUInt32Bits(value)), GuestPixelFormat.Bits32Float, 1, 1);
        var (red, black) = (Texel(1), Texel(0));
        var record = draws.Map(0u);
        var (one, two) = (draws.Map(red), draws.Map(red));
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var (left, right) = (draws.Add(HalfBanks(target, right: false), TableUser(one, record)), draws.Add(HalfBanks(target, right: true), TableUser(two, record)));
        RecordUntilRed(draws, left, target);
        for (var attempt = 0; attempt < 2 || draws.Halves(target).Right != Red; attempt++)
        {
            Assert.True(attempt < 50);
            Thread.Sleep(25);
            draws.Submit(() => Array.ForEach([left, right], draw => draws.Record(draw)));
        }

        int[] order = [left, right, left, right, left, right, left, right];
        foreach (var (first, second, seen) in new[] { (red, black, (Red, 0xFF000000u)), (black, red, (0xFF000000u, Red)), (red, red, (Red, Red)) })
        {
            draws.Write(one, first);
            draws.Write(two, second);
            draws.Presenter.Run(() => draws.Presenter.InvokeMethod("NoteHeapMemoryChanged"));
            draws.Submit(() => Assert.Equal(1, draws.RecordStrand(order)));
            Assert.Equal(seen, draws.Halves(target));
        }

        // The guest goes on with tables at other addresses.
        var (next, last) = (draws.Map(black), draws.Map(red));
        order = [.. Enumerable.Range(0, 8).Select(index => index % 2 == 0 ? draws.Again(left, TableUser(next, record)) : draws.Again(right, TableUser(last, record)))];
        draws.Submit(() => Assert.Equal(1, draws.RecordStrand(order)));
        Assert.Equal((0xFF000000u, Red), draws.Halves(target));
    }

    // One draw stores to an image and a later one reads it through its table. That takes a barrier, which a piece of a strand cannot hold.
    [Fact]
    public void AStrandDoesNotReadAnImageOfItsTablesThatItStoresTo()
    {
        using var vulkan = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true) || vulkan is not { SupportsDynamicRendering: true, SupportsSecondaryScopes: true }) return;
        var pixel = ExportTableRecord();
        using var draws = new RepeatedDraws(vulkan, true, [.. pixel[..5], Image(0, "ImageStore", 8, dmask: 1), .. pixel[5..]]);
        uint[] Texel(ulong address) => RegisterWords.Texture(address, GuestPixelFormat.Bits32Float, 1, 1);
        var (stored, other) = (Texel(draws.Map(0u)), Texel(draws.Map(0u)));
        var record = draws.Map(0u);
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var store = draws.Add(HalfBanks(target, right: false), [.. TableUser(draws.Map(Texel(draws.Map(0x3F800000))), record), .. stored]);
        var read = draws.Add(HalfBanks(target, right: true), [.. TableUser(draws.Map(stored), record), .. other]);
        for (var attempt = 0; attempt < 2 || draws.Halves(target) != (Red, Red); attempt++)
        {
            Assert.True(attempt < 50);
            Thread.Sleep(25);
            draws.Submit(() => Array.ForEach([store, read], draw => draws.Record(draw)));
        }

        draws.Submit(() => Assert.Equal(1, draws.RecordStrand([store, store, store, store, read, read, read, read], static () => { }, spliced: 0)));
        Assert.Equal((Red, Red), draws.Halves(target));
    }

    // Draws that read guest memory by its address find what was there when they run.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedDrawsReadGuestMemoryByAddress(bool strand)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || (strand && !_vulkan!.SupportsSecondaryScopes)) return;
        using var draws = new RepeatedDraws(_vulkan!, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 20, 0), GlobalMemory(0, "GlobalLoadDword", 8, 20, 5, 5),
            Vop2(0, "VAddF32", 4, Gen5Operand.Vector(5), Gen5Operand.Vector(4)), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0));
        var black = RegisterWords.Texture(draws.Map(0u), GuestPixelFormat.Bits32Float, 1, 1);
        var (one, two) = (draws.Map(0x3F800000), draws.Map(0u));
        uint[] User(ulong address) => [.. black, (uint)address, (uint)(address >> 32)];
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var (left, right) = (draws.Add(HalfBanks(target, right: false), User(one)), draws.Add(HalfBanks(target, right: true), User(two)));
        for (var pass = 0; pass < 3; pass++)
        {
            draws.Submit(() =>
            {
                draws.Record(left);
                draws.Record(right);
            });
        }

        Assert.Equal((Red, 0xFF000000), draws.Halves(target));
        int[] order = [.. Enumerable.Range(0, 8).Select(index => index % 2 == 0 ? draws.Again(left, User(one)) : draws.Again(right, User(two)))];
        foreach (var (first, second, seen) in new[] { (0u, 0x3F800000u, (0xFF000000u, Red)), (0x3F800000u, 0u, (Red, 0xFF000000u)) })
        {
            draws.Write(one, first);
            draws.Write(two, second);
            draws.Submit(() =>
            {
                if (strand) Assert.Equal(1, draws.RecordStrand(order));
                else draws.RecordTogether(order[0], order[^1] + 1);
            });
            Assert.Equal(seen, draws.Halves(target));
        }
    }

    // The count passes of a piece all run before its draws. It has only one: the slots of a second can come round to those of the first.
    [Theory]
    [InlineData(IndirectGuardPipeline.BatchRecords / 8, 1)]
    [InlineData(IndirectGuardPipeline.BatchRecords / 4, 2)]
    public void APieceOfAStrandHasOneCountPass(int records, int pieces)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || !_vulkan!.SupportsSecondaryScopes) return;
        using var draws = new RepeatedDraws(_vulkan, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0));
        var red = RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1);
        const uint bytes = (uint)RenderExecutor.IndexedIndirectArgumentsSize;
        var arguments = draws.Map([.. Enumerable.Repeat(new uint[] { VertexCount, 1, 0, 0, 0 }, records).SelectMany(static record => record)]);
        draws.Presenter.Run(() => draws.Harness.Cache.ObtainBuffer(arguments, (ulong)records * bytes, isWritten: true));
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var draw = draws.AddIndirect(Banks(target), red, draws.Map(0, 1, 2), arguments, [.. Enumerable.Range(0, records).Select(static record => (uint)record * bytes)]);
        for (var pass = 0; pass < 2; pass++) draws.Submit(() => draws.Record(draw));
        Assert.Equal((Red, Red), draws.Halves(target));

        draws.Submit(() => Assert.Equal(pieces, draws.RecordStrand([.. Enumerable.Repeat(draw, DirectStrand.MinimumDraws)])));
    }

    // Draws to one target and draws to that and another are one piece of a strand, and the piece runs in the pass with both.
    [Fact]
    public void DrawsWithFewerTargetsShareThePieceOfAStrand()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || _vulkan is not { SupportsSecondaryScopes: true, SupportsUnusedAttachments: true }) return;
        using var draws = new RepeatedDraws(_vulkan, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0),
            ExportTarget(1, false, 4, 1, 1, 0), ExportColor(4, 1, 1, 0));
        draws.Presenter.SetField("_supportsUnusedAttachments", true);
        uint[] Texel(float value) => RegisterWords.Texture(draws.Map(BitConverter.SingleToUInt32Bits(value)), GuestPixelFormat.Bits32Float, 1, 1);
        var (red, black) = (Texel(1), Texel(0));
        var (first, second) = (RegisterWords.Color(draws.Map(), Size, Size), RegisterWords.Color(draws.Map(), Size, Size));
        var both = HalfBanks(first, right: false);
        both.Context.ColorTargets[1] = second;
        both.Context.RenderTargetMask = both.Context.ShaderInterface.ColorShaderMask = 0xFF;
        var (one, two) = (draws.Add(HalfBanks(first, right: true), red), draws.Add(both, red));
        for (var pass = 0; pass < 2; pass++)
        {
            draws.Submit(() =>
            {
                draws.Record(one);
                draws.Record(two);
            });
        }

        Assert.Equal(((Red, Red), (Red, 0u)), (draws.Halves(first), draws.Halves(second)));
        int[] wipes = [draws.Add(Banks(first), black), draws.Add(Banks(second), black)];
        draws.Submit(() => Array.ForEach(wipes, wipe => draws.Record(wipe, general: true)));
        draws.Submit(() => Assert.Equal(1, draws.RecordStrand(one, one, one, one, two, two, two, two)));
        Assert.Equal(((Red, Red), (Red, 0xFF000000)), (draws.Halves(first), draws.Halves(second)));
    }

    // The first draw of a pass loads the clear that waits in the metadata of a target, with its own clear color. The widest draw leads the piece, and one
    // with another clear color must not load it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheLeadOfAStrandHasTheClearColorOfItsDraws(bool same)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || _vulkan is not { SupportsSecondaryScopes: true, SupportsUnusedAttachments: true }) return;
        using var draws = new RepeatedDraws(_vulkan, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0),
            ExportTarget(1, false, 4, 1, 1, 0), ExportColor(4, 1, 1, 0));
        draws.Presenter.SetField("_supportsUnusedAttachments", true);
        const uint green = 0xFF00FF00;
        var red = RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1);
        var metadata = draws.Map([.. Enumerable.Repeat(uint.MaxValue, 0x1000)]);
        var target = RegisterWords.Color(draws.Map(), Size, Size, GuestTileMode.RenderTarget);
        target = target with { Info = target.Info | (1u << 28), DccAddress = metadata, ClearWord0 = green };
        var both = HalfBanks(target with { ClearWord0 = same ? green : 0xFFFF0000 }, right: false);
        both.Context.ColorTargets[1] = RegisterWords.Color(draws.Map(), Size, Size);
        both.Context.RenderTargetMask = both.Context.ShaderInterface.ColorShaderMask = 0xFF;
        var (one, two) = (draws.Add(HalfBanks(target, right: false), red), draws.Add(both, red));
        for (var pass = 0; pass < 2; pass++)
        {
            draws.Submit(() => draws.Record(one));
            draws.Submit(() => draws.Record(two));
        }

        draws.Submit(() =>
        {
            Assert.True(draws.Presenter.RenderHost.TryFillDccMetadata(metadata, 0x1000, 0x20202020));
            Assert.Equal(same ? 1 : 2, draws.RecordStrand(one, one, one, one, two, two, two, two));
        });
        Assert.Equal((Red, green), draws.Halves(target));
    }

    // The targets of all draws have changed since their recipes were made. A draw that reads what the lead draws to now stays apart from it.
    [Fact]
    public void AStrandGoesOnWithChangedTargets()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || _vulkan is not { SupportsSecondaryScopes: true, SupportsUnusedAttachments: true }) return;
        using var draws = new RepeatedDraws(_vulkan, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0),
            ExportTarget(1, false, 4, 1, 1, 0), ExportColor(4, 1, 1, 0));
        draws.Presenter.SetField("_supportsUnusedAttachments", true);
        uint[] Texel(float value) => RegisterWords.Texture(draws.Map(BitConverter.SingleToUInt32Bits(value)), GuestPixelFormat.Bits32Float, 1, 1);
        var (red, black) = (Texel(1), Texel(0));
        var targets = Enumerable.Range(0, 4).Select(_ => RegisterWords.Color(draws.Map(), Size, Size)).ToArray();
        var last = RegisterWords.Texture(targets[3].BaseAddress, GuestPixelFormat.Bits8_8_8_8UNorm, Size, Size);
        int[] Add(int first)
        {
            var both = HalfBanks(targets[first], right: false);
            both.Context.ColorTargets[1] = targets[first + 1];
            both.Context.RenderTargetMask = both.Context.ShaderInterface.ColorShaderMask = 0xFF;
            var right = HalfBanks(targets[first], right: true);
            return [draws.Add(both, red), draws.Add(right, red), draws.Add(right, last)];
        }

        var (known, next) = (Add(0), Add(2));
        for (var pass = 0; pass < 2; pass++) draws.Submit(() => Array.ForEach(known, draw => draws.Record(draw)));
        for (var index = 0; index < known.Length; index++) draws.Retarget(known[index], next[index]);
        draws.Submit(() => Array.ForEach(known, draw => draws.Record(draw)));
        int[] wipes = [draws.Add(Banks(targets[2]), black), draws.Add(Banks(targets[3]), black)];
        draws.Submit(() => Array.ForEach(wipes, wipe => draws.Record(wipe, general: true)));
        var (two, one, reader) = (known[0], known[1], known[2]);
        draws.Submit(() => Assert.Equal(1, draws.RecordStrand(one, one, one, one, two, two, two, two)));
        Assert.Equal(((Red, Red), (Red, 0xFF000000)), (draws.Halves(targets[2]), draws.Halves(targets[3])));

        draws.Submit(() => draws.Record(wipes[0], general: true));
        draws.Submit(() => Assert.Equal(2, draws.RecordStrand(two, two, two, two, reader, reader, reader, reader)));
        Assert.Equal((Red, Red), draws.Halves(targets[2]));
    }

    // Batches of one draw go to a worker with the labels between them, and their draws keep their order.
    [Fact]
    public void BatchesOfOneDrawAreRecordedByAWorker()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || !_vulkan!.SupportsSecondaryScopes) return;
        using var draws = new RepeatedDraws(_vulkan, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0));
        uint[] Texel(float value) => RegisterWords.Texture(draws.Map(BitConverter.SingleToUInt32Bits(value)), GuestPixelFormat.Bits32Float, 1, 1);
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var (red, black) = (draws.Add(Banks(target), Texel(1)), draws.Add(HalfBanks(target, right: true), Texel(0)));
        for (var pass = 0; pass < 2; pass++) draws.Submit(() => Array.ForEach([red, black], draw => draws.Record(draw)));
        Assert.Equal((Red, 0xFF000000), draws.Halves(target));
        draws.Submit(() => Assert.Equal(0, draws.RecordApart(black, red, black, red)));
        Assert.Equal((Red, Red), draws.Halves(target));
        draws.Submit(() => Assert.Equal(0, draws.RecordApart(red, red, red, black)));
        Assert.Equal((Red, 0xFF000000), draws.Halves(target));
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

    // The CPU writes the corners behind the worker that has bound their buffer. The strand runs with that buffer, which has the new corners by then.
    [Fact]
    public void AStrandKeepsAVertexBufferTheCpuWritesBeforeItRuns()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || !_vulkan!.SupportsSecondaryScopes) return;
        using var draws = new RepeatedDraws(_vulkan, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0));
        float[] Side(float x) => [x, -1, 0.5f, 1, x, 1, 0.5f, 1, -0.2f * x, 0, 0.5f, 1];
        var corners = draws.Fetch(Side(-1));
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var draw = draws.Add(Banks(target), RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1));
        draws.Submit(() => draws.Harness.Cache.ObtainBuffer(corners, 48, isWritten: false, allowStream: false));
        for (var pass = 0; pass < 2; pass++) draws.Submit(() => draws.Record(draw));
        Assert.Equal((Red, 0u), draws.Halves(target));
        draws.Submit(() => Assert.Equal(1, draws.RecordStrand([.. Enumerable.Repeat(draw, DirectStrand.MinimumDraws)],
            () => draws.Write(corners, MemoryMarshal.Cast<float, uint>(Side(1)).ToArray()), DirectStrand.MinimumDraws)));
        Assert.Equal((Red, Red), draws.Halves(target));
    }

    // Draws read the memory of a target as a buffer. Those behind one another find the buffer once, and again after a draw into the target.
    [Fact]
    public void RepeatedDrawsFindABufferUnderAnImageOnceBetweenItsUses()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready()) return;
        using var draws = new RepeatedDraws(_vulkan!, false, ExportRed(0));
        uint[] Dword(ulong address) => [(uint)address, (uint)(address >> 32), 4, 0];
        var source = RegisterWords.Color(draws.Map(), Size, Size, layout: ChannelLayout.Bits32, type: ChannelType.Float);
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var (one, zero) = (draws.One, Dword(draws.Map(0u)));
        var (fill, wipe, read) = (draws.Add(Banks(source), one), draws.Add(Banks(source), zero), draws.Add(Banks(target), Dword(source.BaseAddress)));
        for (var pass = 0; pass < 3; pass++) draws.Submit(() => Array.ForEach([wipe, fill, read], draw => draws.Record(draw)));
        Assert.Equal((Red, Red), draws.Halves(target));

        const int count = 16;
        int[] Reads() => [.. Enumerable.Range(0, count).Select(_ => draws.Again(read, Dword(source.BaseAddress)))];
        var before = Reads();
        var between = draws.Again(wipe, zero);
        var after = Reads();
        long found = 0;
        draws.Submit(() =>
        {
            found = draws.Obtained;
            draws.RecordTogether(before[0], before[^1] + 1);
            found = draws.Obtained - found;
        });
        Assert.Equal((Red, Red), draws.Halves(target));
        Assert.InRange(found, 0, 2);

        draws.Submit(() => draws.RecordTogether(before[0], after[^1] + 1));
        Assert.Equal((0u, 0u), draws.Halves(target));
    }

    // Draws name other parts of a page each time. While nothing wrote the page, its buffer is taken without a request to the cache.
    [Fact]
    public void RepeatedDrawsTakeACleanBufferAsItIs()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready()) return;
        using var draws = new RepeatedDraws(_vulkan!, false, ExportRed(0));
        const int count = 16;
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        // The page tables of the images count by the megabyte.
        for (var gap = 0; gap < 32; gap++) draws.Map();
        var page = draws.Map([.. Enumerable.Repeat(0x3F800000u, count)]);
        uint[] Dword(int index) => [(uint)page + (uint)index * sizeof(uint), (uint)(page >> 32), 4, 0];
        var first = draws.Add(Banks(target), Dword(0));
        draws.Submit(() => draws.Harness.Cache.ObtainBuffer(page, 0x10000, isWritten: false, allowStream: false));
        for (var pass = 0; pass < 2; pass++) draws.Submit(() => draws.Record(first));

        int[] others = [.. Enumerable.Range(1, count - 1).Select(index => draws.Again(first, Dword(index)))];
        long found = 0;
        draws.Submit(() =>
        {
            found = draws.Obtained;
            draws.RecordTogether(others[0], others[^1] + 1);
            found = draws.Obtained - found;
        });
        Assert.Equal((Red, Red), draws.Halves(target));
        Assert.Equal(0, found);

        // A store beside the ranges, in memory of the same buffer.
        draws.Write(page + 0x8000, 0u);
        draws.Submit(() =>
        {
            found = draws.Obtained;
            draws.RecordTogether(others[0], others[^1] + 1);
            found = draws.Obtained - found;
        });
        Assert.Equal((Red, Red), draws.Halves(target));
        Assert.Equal(0, found);

        draws.Write(page + (count - 1) * sizeof(uint), 0u);
        draws.Submit(() => draws.RecordTogether(others[0], others[^1] + 1));
        Assert.Equal((0u, 0u), draws.Halves(target));
    }

    // The ranges that the draws of a strand name in one page hold together. They are looked up one by one when the page was written behind the worker, or
    // when another buffer holds it by then.
    [Theory]
    [InlineData("nothing")]
    [InlineData("store")]
    [InlineData("other buffer")]
    public void AStrandLooksOnceAtThePageOfItsRanges(string between)
    {
        using var vulkan = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true) || vulkan is not { SupportsDynamicRendering: true, SupportsSecondaryScopes: true }) return;
        using var draws = new RepeatedDraws(vulkan, true, ExportRed(0));
        const int count = DirectStrand.MinimumDraws;
        const uint bufferBytes = 0x4000;
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        // The page tables of the images count by the megabyte.
        for (var gap = 0; gap < 32; gap++) draws.Map();
        var page = draws.Map([.. Enumerable.Repeat(0x3F800000u, count + 1)]);
        uint[] Dword(int index) => [(uint)page + (uint)index * sizeof(uint), (uint)(page >> 32), 4, 0];
        void Obtain(uint bytes) => draws.Harness.Cache.ObtainBuffer(page, bytes, isWritten: false, allowStream: false);
        var first = draws.Add(Banks(target), Dword(0));
        draws.Submit(() => Obtain(bufferBytes));
        for (var pass = 0; pass < 2; pass++) draws.Submit(() => draws.Record(first));
        Assert.Equal((Red, Red), draws.Halves(target));

        int[] others = [.. Enumerable.Range(1, count).Select(index => draws.Again(first, Dword(index)))];
        draws.Submit(() => Assert.Equal(1, draws.RecordStrand(others, () =>
        {
            if (between == "nothing") return;
            draws.Write(page + count * sizeof(uint), 0u);
            if (between == "other buffer") Obtain(4 * bufferBytes);
        }, count)));
        Assert.Equal(between == "nothing" ? (Red, Red) : (0u, 0u), draws.Halves(target));
        Assert.Equal(between != "nothing", draws.Resolved(Dword(count)));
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

    // The hardware writes the object id of a draw to a target of its own (ObjectIdOutput). Each draw brings another one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARepeatedDrawWritesItsOwnObjectId(bool strand)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || (strand && !_vulkan!.SupportsSecondaryScopes)) return;
        using var draws = new RepeatedDraws(_vulkan!, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0));
        var red = RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1);
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var ids = RegisterWords.Color(draws.Map(), Size, Size, layout: ChannelLayout.Bits32, type: ChannelType.UInt);
        int Add(bool right)
        {
            var banks = HalfBanks(target, right);
            banks.Context.ColorTargets[1] = ids;
            banks.Context.RenderTargetMask = 0xFF;
            banks.Context.ShaderInterface.DrawPayloadControl = 1;
            banks.UserConfig.ObjectId = right ? 6u : 5u;
            return draws.Add(banks, red);
        }

        var (left, right) = (Add(false), Add(true));
        for (var pass = 0; pass < 2; pass++)
        {
            draws.Submit(() =>
            {
                draws.Record(left);
                draws.Record(right);
            });
        }

        Assert.Equal(((Red, Red), (5u, 6u)), (draws.Halves(target), draws.Halves(ids)));
        int[] order = [.. Enumerable.Range(0, 8).Select(index => draws.AgainAs(index % 2 == 0 ? left : right, 0x1234560u + (uint)index, red))];
        draws.Submit(() =>
        {
            if (strand) Assert.Equal(1, draws.RecordStrand(order));
            else Array.ForEach(order, draw => draws.Record(draw));
        });
        Assert.Equal((0x1234566u, 0x1234567u), draws.Halves(ids));
    }

    // The first draw that uses a plane of a depth target loads the clear that waits for it, with its own value. A later draw with more color targets leads the
    // piece only if it would load the same.
    [Theory]
    [InlineData(false, 0f, 6)]
    [InlineData(true, 1f, 5)]
    [InlineData(true, 1f, 6)]
    [InlineData(true, 0f, 5)]
    public void TheFirstDrawOfAStrandSuppliesTheClearOfTheDepthTarget(bool strand, float laterDepth, byte laterStencil)
    {
        if (DrawBehindAClear(strand, (1, 5, true), (laterDepth, laterStencil, true)) is not { } seen) return;
        Assert.Equal((Red, Red), seen.Halves);
        if (strand) Assert.Equal((laterDepth, laterStencil) == (1, 5) ? 1 : 2, seen.Pieces);
    }

    // DB_STENCIL_INFO.TILE_STENCIL_DISABLE: the first draws test the plane as it was and leave its clear to the later ones.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADrawOfAStrandTestsStencilWithoutTheClearThatWaits(bool strand)
    {
        if (DrawBehindAClear(strand, (1, 5, false), (1, 5, true)) is not { } seen) return;
        Assert.Equal((0u, Red), seen.Halves);
        if (strand) Assert.Equal(2, seen.Pieces);
    }

    // Two zeros of different sign. Not every device keeps the sign, so the draws in their order are the measure.
    [Fact]
    public void AStrandKeepsTheSignOfADepthClear()
    {
        if (DrawBehindAClear(false, (-0f, 5, true), (0, 5, true)) is not { } ordered || DrawBehindAClear(true, (-0f, 5, true), (0, 5, true)) is not { } seen) return;
        Assert.Equal((ordered.Depth, 2), (seen.Depth, seen.Pieces));
    }

    // Four draws on the left half and four with one more target on the right behind a pending clear of their depth target. Each brings its own values of the clear
    // and passes where the depth is above 0 and the stencil is 5. Also the depth they leave.
    private ((uint, uint) Halves, uint Depth, int Pieces)? DrawBehindAClear(bool strand, (float Depth, byte Stencil, bool LoadsStencil) first, (float Depth, byte Stencil, bool LoadsStencil) later)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || _vulkan is not { SupportsSecondaryScopes: true, SupportsUnusedAttachments: true }) return null;
        using var draws = new RepeatedDraws(_vulkan, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0),
            ExportTarget(1, false, 4, 1, 1, 0), ExportColor(4, 1, 1, 0));
        draws.Presenter.SetField("_supportsUnusedAttachments", true);
        var red = RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1);
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var surface = draws.Harness.MapBacked(0x50000, ReadWrite);
        var depth = RegisterWords.Depth(surface, Size, Size, stencilBase: surface + 0x10000);
        depth = depth with { ZInfo = depth.ZInfo | (1u << 29), HtileBase = surface + 0x30000, DepthControl = 3u | (1u << 4) | (2u << 8) | (2u << 20) };
        int Add(bool wide, (float Depth, byte Stencil, bool LoadsStencil) clear)
        {
            var banks = HalfBanks(target, right: wide);
            (banks.Context.DepthClearValue, banks.Context.StencilClearValue) = (clear.Depth, clear.Stencil);
            banks.Context.DepthTarget = clear.LoadsStencil ? depth : depth with { StencilInfo = depth.StencilInfo | (1u << 29) };
            banks.Context.StencilMask = new StencilMaskRegisters { TestValue = 5, Mask = 0xFF, TestValueBack = 5, MaskBack = 0xFF };
            if (!wide) return draws.Add(banks, red);
            banks.Context.ColorTargets[1] = RegisterWords.Color(draws.Map(), Size, Size);
            banks.Context.RenderTargetMask = banks.Context.ShaderInterface.ColorShaderMask = 0xFF;
            return draws.Add(banks, red);
        }

        var (one, two) = (Add(false, first), Add(true, later));
        for (var pass = 0; pass < 2; pass++)
        {
            draws.Submit(() => draws.Record(one));
            draws.Submit(() => draws.Record(two));
        }

        Assert.Equal((0u, 0u), draws.Halves(target));
        int[] order = [one, one, one, one, two, two, two, two];
        var pieces = 0;
        draws.Submit(() =>
        {
            Assert.True(draws.Presenter.RenderHost.ClearMetadata(depth.HtileBase, 0, 0x8000));
            if (strand) pieces = draws.RecordStrand(order);
            else Array.ForEach(order, draw => draws.Record(draw));
        });
        var plane = draws.Presenter.Run(() =>
        {
            var request = ImageRequestBuilders.DepthTarget(depth, _vulkan.DeviceInfo)!.Value.Request;
            return draws.Harness.Images.GetImage(draws.Harness.Images.FindImage(ref request));
        });
        return (draws.Halves(target), BitConverter.ToUInt32(draws.Harness.ReadImageBytes(plane, ImageAspectFlags.DepthBit)), pieces);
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
