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
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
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
    [InlineData(false, true, false, MetadataKind.Dcc)]
    [InlineData(false, true, false, MetadataKind.Cmask)]
    [InlineData(false, null, true, MetadataKind.Dcc)]
    [InlineData(false, null, false, MetadataKind.None, true)]
    [InlineData(false, null, false)]
    [InlineData(false, null, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public void DirectDrawReadsCurrentBuffersArgumentsAndHeap(bool heap, bool? launch, bool worker,
        MetadataKind metadata = MetadataKind.None, bool rectangles = false)
    {
        var task = launch == true;
        using var device = heap ? HeadlessVulkan.TryCreate(bindlessHeap: true) : null;
        var vulkan = heap ? device : _vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        if ((worker && !vulkan.SupportsSecondaryScopes) || !vulkan.SupportsDynamicRendering ||
            (!rectangles && (!vulkan.SupportsMeshShaders || (task && !vulkan.SupportsTaskShaders) || vulkan.SubgroupSize != 32)))
        {
            Assert.False(GatePrerequisites.DeviceRequired, "Task shaders with 32-lane subgroups required.");
            return;
        }

        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(vulkan);
        if (heap && !presenter.Run(() => BindlessHeapDeviceTests.CreateHeap(presenter))) return;
        if (!heap) presenter.LoadRenderingCommands();
        presenter.SetField("_supportsSecondaryScopes", worker);
        presenter.SetField("_queueFamilyIndex", vulkan.QueueFamily);
        if (rectangles && !vulkan.SupportsFillRectangle) presenter.SetField("_supportsRectangleGeometry", true);
        presenter.SetField("_supportsMeshShader", !rectangles);
        presenter.SetField("_supportsTaskShader", task);
        presenter.SetField("_minStorageBufferOffsetAlignment", 32UL);
        presenter.SetField("_cmdDrawMeshTasks", (IntPtr)(void*)vulkan.Vk.GetDeviceProcAddr(vulkan.Device, "vkCmdDrawMeshTasksEXT"));
        presenter.SetField("_cmdDrawMeshTasksIndirect", (IntPtr)(void*)vulkan.Vk.GetDeviceProcAddr(vulkan.Device, "vkCmdDrawMeshTasksIndirectEXT"));
        presenter.SetField("_meshShaderLimits", new MeshShaderLimits(128, 256, 256, 28672, 65535, 65535, 1u << 22, 128, 32768, 49152, 1, 1, 128));
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var harness = presenter.Harness;
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            ulong Map() => harness.MapBacked(0x10000, ReadWrite);
            void Write(ulong address, params uint[] data)
            {
                harness.Write(address, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
                harness.Store.MarkCpuWrite(address, (ulong)data.Length * 4);
            }
            var positions = harness.MapBacked(0x20000, ReadWrite);
            var shifts = Map();
            var arguments = launch.HasValue ? Map() : 0;
            var source = Map();
            var table = Map();
            var record = table + 0x1000;
            if (arguments != 0) Write(arguments, 3, 1, 0, 0);
            Write(record, 0);
            Write(shifts, 0);
            void SetTexture(ulong address, float value)
            {
                Write(address, BitConverter.SingleToUInt32Bits(value));
                Write(table, RegisterWords.Texture(address, GuestPixelFormat.Bits32Float, 1, 1, GuestImageType.Color2D));
                presenter.Run(() => presenter.InvokeMethod("NoteHeapMemoryChanged"));
            }
            if (heap) SetTexture(Map(), 0.25f);
            uint[] Pixel() => heap ? [(uint)table, (uint)(table >> 32) | 32u << 16, 1, 0, (uint)record, (uint)(record >> 32), 4, 0] : [(uint)shifts, (uint)(shifts >> 32)];
            uint[] Mesh(ulong address, ulong? shift = null) => [(uint)address, (uint)(address >> 32) | 8u << 16, 3, 0, (uint)(shift ?? shifts), (uint)((shift ?? shifts) >> 32),
                .. (rectangles ? new uint[10] : Array.Empty<uint>())];
            void Triangle(ulong address, float height) => Write(address, MemoryMarshal.Cast<float, uint>((ReadOnlySpan<float>)[-1, -1, rectangles ? 0.5f : 1, -1, -1, height]).ToArray());
            Triangle(positions, -0.5f);
            var shaders = (IShaderPipelineHost)presenter.Instance;
            var provider = new MeshFrameProgramProvider(shaders, 32, programs: DirectMeshPrograms(shaders, Mesh(positions), Pixel(), task, rectangles));
            var recorder = new RenderRecorder(presenter.RenderHost, provider, true, returnsRecords: false);
            var sink = new SliceDrawSink();
            var executor = new RenderExecutor(presenter.RenderHost, provider, sink);
            var inline = 0;
            Action<DirectBatch, int>? recordInline = null;
            using var cutter = presenter.Run(() => new ShortSliceTests.Cutter(presenter, record: worker ? work =>
            {
                if (work is not DirectBatch run)
                {
                    inline++;
                    translation.RunDeferred(work);
                }
                else for (var index = run.First; index < run.Published; index++, inline++) recordInline?.Invoke(run, index);
            } : null));
            presenter.Run(cutter.BindToPresenter);
            var targets = new[] { RegisterWords.Color(Map(), Size, Size), RegisterWords.Color(Map(), Size, Size) };
            if (rectangles) targets = [.. targets, RegisterWords.Color(Map(), Size, Size)];
            const uint clear = 0xFF33AA55;
            var keys = 0ul;
            if (metadata != MetadataKind.None)
            {
                var dcc = metadata == MetadataKind.Dcc;
                keys = Map();
                var target = RegisterWords.Color(harness.MapBacked(0x20000, ReadWrite), Size, Size, GuestTileMode.RenderTarget, sliceMax: 1, depth: 1);
                targets[1] = target with
                {
                    Info = target.Info | (dcc ? 1u << 28 : 1u << 13), CmaskAddress = keys, DccAddress = dcc ? keys : 0, ClearWord0 = clear,
                };
                harness.Write(keys, Enumerable.Repeat((byte)0xFF, 0x10000).ToArray());
            }
            var registers = new ulong[ushort.MaxValue + 1];
            void Evaluate(DirectStage stage, uint[] data, uint* words)
            {
                fixed (ulong* scratch = registers)
                    Assert.True(host.TryEvaluateDirect(stage.Table, data, stage.ShaderBase, words + stage.WordOffset, scratch));
                data.AsSpan(0, stage.UserDataWords).CopyTo(new Span<uint>(words + stage.UserDataOffset, stage.UserDataWords));
            }
            var batch = new DirectBatch();
            for (var i = 0; i < targets.Length; i++)
            {
                var banks = Banks(targets[i]);
                if (rectangles)
                {
                    banks.UserConfig.PrimitiveType = 7;
                    banks.Context.ShaderInterface.GeometryOutputPrimitiveType = 3;
                }
                else banks.Context.ShaderStages = 0x20;
                presenter.Run(() => executor.DrawAuto(1, banks, Draw() with { IndirectArgumentsAddress = arguments }));
                var key = new DirectKey((ulong)Environment.TickCount64, (ulong)i);
                var state = new DirectState(key, launch.HasValue);
                state.Learn(sink.Draw);
                Assert.Null(state.Refusal);
                var words = batch.Words + batch.Used;
                Evaluate(state.Vertex!, Mesh(positions), words);
                Evaluate(state.Pixel!, Pixel(), words);
                DirectDraws.Complete(new DirectCandidate(state, key, new ReadOnlySpan<uint>(words, state.WordCount).ToArray()), sink.Draw, executor);
                batch.Draws[i] = new DirectDraw { Variant = Assert.IsType<DirectVariant>(DirectDraws.Find(key)), Arguments = arguments, Count = VertexCount, Instances = 2, Words = batch.Used };
                batch.Used += state.WordCount;
                Assert.True(batch.TryPublish());
            }

            byte[] Pixels(int index) => harness.ReadImageBytes(TargetImage(presenter, targets[index]));
            void Record(int index) => RecordOf(batch, index);
            void RecordOf(DirectBatch from, int index)
            {
                ref var draw = ref from.Draws[index];
                var resolved = new ResolvedDraw();
                DirectDraws.Fill(resolved, in draw, from.Words + draw.Words);
                var captured = index != 0 || (worker && keys != 0);
                if (captured) presenter.InvokeMethod("BeginDirectCapture", draw.Variant);
                recorder.Record(resolved);
                if (captured) presenter.InvokeMethod("EndDirectCapture");
            }
            byte[] last = [];
            if (keys != 0)
            {
                var description = ImageRequestBuilders.ColorTarget(targets[1], 0xF, 0, false)!.Value.Request.Description;
                Assert.Equal(metadata, description.Metadata.Kind);
                var bytes = description.Metadata.Range.Size / 2;
                // Only the second layer has been cleared while the first stays attached.
                void ClearSecond() => Write(keys + bytes, Enumerable.Repeat(metadata == MetadataKind.Dcc ? 0x20202020u : 0, (int)bytes / 4).ToArray());
                presenter.Run(() =>
                {
                    if (worker) Record(0);
                    Record(1);
                    Assert.True(presenter.RenderHost.DrawScope.IsActive);
                    if (!worker)
                    {
                        ClearSecond();
                        Assert.Equal(1, presenter.InvokeMethod("RecordDirect", batch, 1, 2, recorder));
                    }

                    presenter.InvokeMethod("FlushBatchedGuestCommands");
                });
                harness.Finish();
                recordInline = RecordOf;
                // The draws in front read the keys by address. The clear comes behind them, also when the render thread runs them itself, and when a fill is
                // still to write the keys, in front of the recording or between other draws and these, which may clear the target themselves. The join clears
                // what a fill left that no worker knew of, also when another image lies over the keys.
                foreach (var (way, height) in worker ? new[] { ("cleared", 0f), ("refused", 0.25f), ("filled in front", 0.5f), ("filled between", 0.75f),
                    ("cleared, filled between", 0.875f), ("filled unseen", 0.875f), ("filled unseen, under an image", 0.875f) } : [])
                {
                    last = Pixels(0);
                    var unseen = way.StartsWith("filled unseen", StringComparison.Ordinal);
                    if (!way.StartsWith("filled", StringComparison.Ordinal)) ClearSecond();
                    Triangle(positions + 48, height);
                    presenter.Run(() =>
                    {
                        if (way.EndsWith("image", StringComparison.Ordinal))
                        {
                            var over = LinearRequest(keys + bytes, 4096, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(32, 32, 1), 1, 4, 1);
                            _ = harness.Images.FindImage(ref over);
                        }

                        harness.Cache.ObtainBuffer(keys, 0x10000, isWritten: false, allowStream: false);
                        Evaluate(batch.Draws[0].Variant.State.Vertex!, Mesh(positions + 48, keys + bytes), batch.Words + batch.Draws[0].Words);
                        var draws = Repeat(which: unseen ? static _ => 1 : static index => index / 4);
                        var between = way.EndsWith("filled between", StringComparison.Ordinal);
                        Assert.Equal(way == "refused" ? 4 : between ? 1 : 0, RunInSlice(between ? [Repeat(which: static _ => 1), draws] : [draws],
                            refused: way == "refused" ? 1 : 0, filled: way is "cleared" or "refused" ? null : (keys + bytes, bytes), announced: !unseen));
                        presenter.InvokeMethod("FlushBatchedGuestCommands");
                    });
                    harness.Finish();
                    if (!unseen) Assert.NotEqual(last, Pixels(0));
                    Assert.Equal(uint.MaxValue, harness.ReadUInt32(keys + bytes));
                }

                var pixels = Pixels(1);
                Assert.Equal(clear, BitConverter.ToUInt32(pixels, pixels.Length / 2));
                Assert.NotEqual(clear, BitConverter.ToUInt32(pixels));
                return;
            }
            DirectBatch Repeat(int draws = 8, Func<int, int>? which = null)
            {
                harness.Cache.RefreshSnapshot();
                var repeated = new DirectBatch(small: true);
                new ReadOnlySpan<uint>(batch.Words, batch.Used).CopyTo(new Span<uint>(repeated.Words, batch.Used));
                for (var index = 0; index < draws; index++)
                {
                    repeated.Draws[index] = batch.Draws[which?.Invoke(index) ?? 1];
                    Assert.True(repeated.TryPublish());
                }

                return repeated;
            }
            // How many draws the workers leave to the render thread.
            int RunInSlice(DirectBatch[] batches, int refused = 0, (ulong Keys, ulong Size)? filled = null, bool announced = true)
            {
                inline = 0;
                presenter.InvokeMethod("FlushBatchedGuestCommands");
                if (filled is not { } fill || batches.Length != 1) cutter.Call(static () => { });
                else if (!announced) cutter.Call(Fill);
                else cutter.Fill(fill.Keys, fill.Size, Fill);
                void Fill() => harness.Cache.FillDccMetadata(filled.Value.Keys, filled.Value.Size, 0x20202020);
                foreach (var each in batches)
                {
                    if (each != batches[0] && filled is { } between) cutter.AddFill(between.Keys, between.Size, 0x20202020);
                    cutter.Add(each);
                }

                cutter.AsProducer(host.FlushSlice);
                var (_, done, slice) = Assert.Single(cutter.Cut());
                Assert.All(batches, static each => Assert.Null(each.Strands[0]));
                Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
                if (refused != 0) RefuseRecordings(slice, refused);
                cutter.Run();
                return inline;
            }
            void Compare(bool? changed = true, bool sliced = false)
            {
                presenter.Run(() =>
                {
                    presenter.InvokeMethod("NoteObservation");
                    // Once it can, the second draw goes first: nobody has brought the card what it reads by address.
                    foreach (var i in batch.Draws[1].Variant.Recipe is null ? [0, 1] : (int[])[1, 0])
                    {
                        if (i == 1 && batch.Draws[1].Variant.Recipe is not null)
                        {
                            // Each stage reads one word by its address. The other pages are left to those who read them.
                            var sweeps = Interlocked.Read(ref GuestBufferCache.BdaSweeps);
                            if (sliced) Assert.Equal(0, RunInSlice([Repeat()]));
                            else Assert.Equal(1, presenter.InvokeMethod("RecordDirect", batch, i, 2, recorder));
                            Assert.Equal(sweeps, Interlocked.Read(ref GuestBufferCache.BdaSweeps));
                            continue;
                        }
                        Record(i);
                    }

                    presenter.InvokeMethod("FlushBatchedGuestCommands");
                });
                harness.Finish();
                Assert.NotNull(batch.Draws[1].Variant.Recipe);
                var pixels = Pixels(0);
                Assert.Equal(pixels, Pixels(1));
                if (changed.HasValue) Assert.Equal(changed.Value, !pixels.AsSpan().SequenceEqual(last));
                last = pixels;
            }

            Compare();
            // Two instances shared a group; one of them has it for itself.
            void Instances(uint count) => batch.Draws[0].Instances = batch.Draws[1].Instances = count;
            Instances(1);
            if (heap)
            {
                // A heap record can be empty until feedback from the first draw arrives.
                for (var attempt = 0; !MemoryMarshal.Cast<byte, uint>(last).ToArray().Any(pixel => (pixel & 0xFFFFFF) != 0); attempt++)
                {
                    Assert.True(attempt < 50);
                    Thread.Sleep(25);
                    Compare(changed: null);
                }
                SetTexture(Map(), 0.75f);
                Compare();
            }
            if (rectangles)
            {
                batch.Draws[1].Variant.Template.CopyFrom(batch.Draws[2].Variant.Template);
                targets[1] = targets[2];
                Compare(changed: false);
            }
            Triangle(positions + 48, 0.25f);
            for (var i = 0; i < 2; i++) Evaluate(batch.Draws[i].Variant.State.Vertex!, Mesh(positions + 48), batch.Words + batch.Draws[i].Words);
            Compare();
            // The targets keep what earlier draws covered, so each step reaches further.
            void Shift(float distance = 0.25f) => Write(shifts, BitConverter.SingleToUInt32Bits(distance));
            Shift();
            Compare();
            if (worker)
            {
                Shift(0.5f);
                Compare(sliced: true);
                // What a recording found unmapped has been mapped since. The render thread runs eight items, and a second slice gives the workers the others.
                // It takes those as well where they come late.
                long Slices() => (long)harness.Scheduler.GetType().GetField("_cutGeneration", PresenterUnderTest.InstanceMembers)!.GetValue(harness.Scheduler)!;
                var slices = Slices();
                presenter.Run(() => Assert.InRange(RunInSlice([.. Enumerable.Range(0, 24).Select(_ => Repeat(1))], refused: 1), 8, 24));
                Assert.Equal(slices + 2, Slices());
                if (arguments != 0)
                {
                    // A worker cannot record the second draw, whose arguments are still to be written and lie over the end of a buffer. It keeps the first
                    // one, and the render thread goes on behind it.
                    Shift(0.75f);
                    var unknown = harness.MapBacked(0x200000, ReadWrite) + GuestBufferCache.CachingPageSize - 8;
                    presenter.Run(() => harness.Cache.ObtainBuffer(unknown - 0x100, 0x100, isWritten: false, allowStream: false));
                    Write(unknown, 3, 1, 0, 0);
                    translation.PendingWrites!.Mark(unknown, 16, 1000);
                    presenter.Run(() =>
                    {
                        var refused = Repeat();
                        refused.Draws[1].Arguments = unknown;
                        Assert.Equal((7, 1), (RunInSlice([refused]), refused.First));
                        presenter.InvokeMethod("FlushBatchedGuestCommands");
                    });
                    harness.Finish();
                    Assert.NotEqual(last, Pixels(1));
                    Compare();
                }
            }
            Triangle(source, 1);
            presenter.Run(() => harness.Cache.CopyBuffer(positions + 48, source, 24, false, false));
            if (rectangles) { Compare(); return; }
            if (arguments == 0)
            {
                batch.Draws[0].Count = batch.Draws[1].Count = 2;
                Compare(changed: false);
                batch.Draws[0].Count = batch.Draws[1].Count = 3;
                Compare();
                Instances(2);
                Compare(sliced: worker);
                return;
            }
            Write(source + 64, 0, 1, 0, 0);
            presenter.Run(() => harness.Cache.CopyBuffer(arguments, source + 64, 16, false, false));
            Compare(changed: false);
            Write(source + 128, 3, 2, 0, 0);
            presenter.Run(() => harness.Cache.CopyBuffer(arguments, source + 128, 16, false, false));
            Compare();
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
            presenter.Run(() =>
            {
                if (harness.Scheduler.Active) harness.Scheduler.Finish();
                presenter.InvokeMethod("DisposeDirect");
                if (heap) presenter.InvokeMethod("DestroyBindlessHeap");
                presenter.SetField("_commandThread", null!);
            });
        }
        harness.Shutdown();
    }

    private static GraphicsPrograms DirectMeshPrograms(IShaderPipelineHost host, uint[] vertex, uint[] fragment, bool task, bool rectangles)
    {
        var heap = fragment.Length > 2;
        var instructions = new List<Gen5ShaderInstruction>();
        void Add(Gen5ShaderInstruction instruction) => instructions.Add(instruction with { Pc = (uint)instructions.Count * 8 });
        Add(BufferAccess(0, "BufferLoadDwordx2", 8, 0, 2, 10, indexEnabled: true, vectorAddress: 5));
        Add(MoveVector(0, 16, 0));
        Add(GlobalMemory(0, "GlobalLoadDword", 12, 16, 17, 17));
        Add(Vop2(0, "VAddF32", 10, Gen5Operand.Vector(10), Gen5Operand.Vector(17)));
        if (!rectangles)
        {
            // The second instance stands above the first.
            Add(Vop1(0, "VCvtF32U32", 18, Gen5Operand.Vector(8)));
            Add(Vop2(0, "VAddF32", 11, Gen5Operand.Vector(11), Gen5Operand.Vector(18)));
        }
        Add(MoveVector(0, 12, 0));
        if (rectangles) Add(Image(0, "ImageLoad", 16, dmask: 1, vectorAddress: 12));
        Add(MoveVector(0, 13, BitConverter.SingleToUInt32Bits(1)));
        Add(Export(12, 15, [10, 11, rectangles ? 4u : 12, 13], done: rectangles));
        if (!rectangles)
        {
            Add(Vop3(0, "VBfeU32", 14, Gen5Operand.Vector(0), Operand(2), Operand(9)));
            Add(Vop3(0, "VBfeU32", 19, Gen5Operand.Vector(0), Operand(18), Operand(9)));
            Add(Vop3(0, "VLshlOrU32", 14, Gen5Operand.Vector(19), Operand(10), Gen5Operand.Vector(14)));
            Add(Vop3(0, "VLshlOrU32", 14, Gen5Operand.Vector(1), Operand(18), Gen5Operand.Vector(14)));
            Add(Export(20, 1, [14, 14, 14, 14], done: true));
            Add(Sop2(0, "SBfeU32", 4, Gen5Operand.Scalar(2), Operand((9u << 16) | 12)));
            Add(Sop2(0, "SBfeU32", 5, Gen5Operand.Scalar(2), Operand((9u << 16) | 22)));
            Add(Sop2(0, "SLshlB32", 5, Gen5Operand.Scalar(5), Operand(12)));
            Add(Sop2(0, "SOrB32", 124, Gen5Operand.Scalar(4), Gen5Operand.Scalar(5)));
            Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Sopp, "SSendmsg", [0xBF900009], [], [], null));
        }
        Add(EndProgram(0));
        var mesh = Stage(Program([.. instructions]), rectangles ? ShaderStage.Vertex : ShaderStage.Mesh, 8, vertex, out var meshProgram);
        instructions.Clear();
        Add(MoveVector(0, 0, heap ? 0 : BitConverter.SingleToUInt32Bits(1)));
        Add(MoveVector(0, 1, 0));
        if (!heap) Add(GlobalMemory(0, "GlobalLoadDword", 0, 1, 1, 1));
        else
        {
            // An address register nobody wrote: the host cannot know what is loaded.
            Add(BufferAccess(0, "BufferLoadDword", 4, vectorData: 7, vectorAddress: 20));
            Add(ReadFirstLane(0, 106, 7));
            Add(Sop2(0, "SLshlB32", 106, Gen5Operand.Scalar(106), Operand(5)));
            Add(ScalarBufferLoad(0, 0, destination: 16, count: 8, dynamicOffsetRegister: 106));
            Add(Image(0, "ImageLoad", 16, dmask: 1));
            Add(MoveVector(0, 0, BitConverter.SingleToUInt32Bits(1)));
        }

        Add(Export(0, 15, [heap ? 4u : 0, 1, 1, 0], done: true));
        Add(EndProgram(0));
        var pixel = Stage(Program([.. instructions]), ShaderStage.Pixel, 0, fragment, out var pixelProgram);
        return new GraphicsPrograms
        {
            Vertex = meshProgram, Pixel = pixelProgram,
            VertexInput = new VertexInputInfo { Stage = mesh },
            PixelInput = new PixelInputInfo { Stage = pixel },
            MeshInput = rectangles ? null : new MeshDrawConfiguration
            {
                Geometry = new GuestGeometryConfiguration { WaveSize = 32, ThreadsPerGroup = 32, InputPrimitiveCountPerWorkgroup = 2, InputVertexCountPerWorkgroup = 6, TaskLaunched = task },
                Execution = new MeshExecutionLimits { MaxGroupCountX = 65535, MaxGroupCountY = 65535, MaxGroupTotalCount = 65535 },
            },
        };

        static Gen5ShaderInstruction Export(uint target, uint mask, uint[] sources, bool done) =>
            new(0, Gen5ShaderEncoding.Exp, "Exp", [0, 0], [.. sources.Select(Gen5Operand.Vector)], [], new Gen5ExportControl(target, mask, false, done, ValidMask: target < 8));

        ShaderStageResources Stage(Gen5ShaderProgram decoded, ShaderStage stage, uint userDataBase, uint[] user, out ShaderProgram program)
        {
            var hash = stage == ShaderStage.Vertex ? 0xD15EA5E4ul : stage == ShaderStage.Mesh ? 0xD15EA5E1ul : 0xD15EA5E2ul;
            var plan = ShaderResourcePlan.Extract(decoded, stage, hash, userDataBase, (uint)user.Length, waveSize: stage == ShaderStage.Mesh ? 32u : 64u,
                bindlessHeap: heap && stage == ShaderStage.Pixel, scalarDataOnDevice: heap ? false : null, preferHeapRecords: true);
            var snapshot = new ResourceSnapshot();
            var specialization = new ResourceSpecialization();
            Assert.True(ResourceMaterializer.Materialize(plan, Inputs(user), ref snapshot, ref specialization));
            var resources = ResourceMaterializer.ApplyTo(plan, specialization);
            var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(decoded, userDataBase, (uint)user.Length, plan.Graph.ExcludedUserDataRegisters),
                false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), BindingLayout.ReadsShaderBase(decoded), stage == ShaderStage.Mesh ? (task ? PushData.DwordCount : 16u) : 0,
                usesMeshDrawParameters: stage == ShaderStage.Mesh, uniformShaderData: stage == ShaderStage.Mesh,
                uniformFlattenedTable: stage == ShaderStage.Mesh && ShaderCompileRequest.NamesFlattenedWords(plan, resources));
            var request = stage == ShaderStage.Mesh
                ? new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32, LocalSizeX = 32, Mesh = new MeshShaderConfiguration(6, 2, 0, 2, 6, 0, false, 32, TaskLaunched: task) }
                : stage == ShaderStage.Vertex ? new ShaderCompileRequest(plan, resources, layout)
                : new ShaderCompileRequest(plan, resources, layout) { PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)] };
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var error), error);
            var id = stage == ShaderStage.Pixel ? 2ul : 1ul;
            program = new ShaderProgram(id, host.CreateShaderModule(new VulkanCompiledGuestShader(compiled.Spirv), stage, hash, id));
            return new ShaderStageResources(new ShaderProgramInfo
            {
                Stage = stage == ShaderStage.Vertex ? ShaderStageKind.Vertex : stage == ShaderStage.Mesh ? ShaderStageKind.Mesh : ShaderStageKind.Pixel, Hash = hash, Plan = plan, Resources = resources, Bindings = layout,
                UserDataBase = userDataBase, UserDataCount = (uint)user.Length, WaveSize = request.WaveSize,
                UsesDeviceAddresses = resources.Info.UsesDeviceAddresses, WritesDeviceAddresses = resources.Info.WritesDeviceAddresses,
                DeviceAddressReadsBounded = plan.DeviceAddressReadsBounded, DeviceAddressReadsWindowed = plan.DeviceAddressReadsWindowed,
                DeviceAddressWindowBytes = plan.DeviceAddressWindowBytes,
                Buffers = [.. resources.Info.Buffers.Select(static buffer => new BufferResourceInfo(buffer.Read, buffer.Written, buffer.Atomic, buffer.Formatted, buffer.Scalar, buffer.MaxByteExtent))],
                Images = [.. resources.Info.Images.Select(static _ => new ImageResourceInfo(SharpEmu.Libs.Gpu.Rendering.ImageResourceClass.Sampled, false))],
                MeshTask = task && stage == ShaderStage.Mesh ? new MeshTaskLaunchInfo(2, false, PackInstances: true) : null,
            }, snapshot);
        }
    }
}
