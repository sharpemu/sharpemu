// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.VideoOut;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Rendering.RenderExecutorFixtures;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

[Collection(SchedulingStateCollection.Name)]
public sealed class TessellationHullBatchTests : IDisposable
{
    private const uint PatchesPerGroup = 4;
    private const uint ControlPoints = 3;
    private const uint OffchipBuffers = 16;
    private const uint FactorBytesPerGroup = PatchesPerGroup * 4 * sizeof(uint);
    private readonly FatalScope _fatal = new();
    private readonly RecordingRenderHost _host = new() { SupportsTessellation = true, PreparedStages = [] };
    private readonly FakePipelineProvider _pipelines = new();
    private readonly RenderRecorder _recorder;

    private sealed class Sink : IResolvedCommandSink
    {
        private long _sequence;
        public List<ResolvedDraw> Draws { get; } = [];
        public long NextSequence() => ++_sequence;
        public void Record(ResolvedDraw record) => Draws.Add(record);
        public void Record(ResolvedDispatch record) => throw new InvalidOperationException();
    }

    public TessellationHullBatchTests()
    {
        TessellationOffchip.Configure(OffchipBuffers - 1);
        _recorder = new RenderRecorder(_host, _pipelines, strictDrawResources: true);
    }

    public void Dispose()
    {
        TessellationOffchip.Reset();
        _fatal.Dispose();
    }

    private ResolvedDraw[] Resolve(uint factorRecords, params uint[] patches) => Resolve(factorRecords, indexed: false, patches);

    private ResolvedDraw[] Resolve(uint factorRecords, bool indexed, uint[] patches)
    {
        var hull = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, Hash = 0x77, TessellationFactorBuffer = 0,
            Buffers = [new BufferResourceInfo(false, true, false, false, false, 4)],
        };
        var programs = Programs();
        _pipelines.Graphics = new GraphicsPrograms(programs.VertexInput, programs.PixelInput)
        {
            Vertex = programs.Vertex,
            Pixel = programs.Pixel,
            Tessellation = new TessellationDrawPrograms(
                new Gen5TessellationInfo { Domain = Gen5TessellationDomain.Triangles },
                new Gen5TessellationHullInfo(ControlPoints, ControlPoints, PatchesPerGroup, 0),
                ComputeProgram(Stage(hull, buffers: [BufferDescriptor(VertexBase, 4, factorRecords)]))),
        };
        var banks = Banks();
        banks.Context.ShaderStages = 0x0200210D;
        banks.Context.ShaderInterface.TessellationFactorParameter = 1u | (3u << 5);
        banks.Context.ShaderInterface.LocalHullConfiguration = PatchesPerGroup | (ControlPoints << 8) | (ControlPoints << 14);
        var sink = new Sink();
        var executor = new RenderExecutor(_host, _pipelines, sink);
        foreach (var count in patches)
        {
            if (indexed) executor.DrawIndexed(1, banks, Indexed(count * ControlPoints));
            else executor.DrawAuto(1, banks, Auto(count * ControlPoints));
        }

        _host.Calls.Clear();
        _host.PreparedStages!.Clear();
        Assert.All(sink.Draws, draw => Assert.Equal(ResolvedDrawKind.Tessellation, draw.Kind));
        return [.. sink.Draws];
    }

    private List<string> Steps() => _host.Calls.Where(static call =>
        call.StartsWith("dispatch", StringComparison.Ordinal) || call.StartsWith("draw", StringComparison.Ordinal) ||
        call.StartsWith("write_barrier", StringComparison.Ordinal) || call == "write_hazard_barrier")
        .Select(static call => call.Split(' ')[0]).ToList();

    private List<(uint Offchip, uint Factor, uint Patches)> Slots(ShaderStageKind stage) => _host.PreparedStages!
        .Where(prepared => prepared.Program?.Stage == stage && prepared.TessellationData is not null)
        .Select(static prepared => (prepared.TessellationData![Gen5TessellationData.OffchipOffset],
            prepared.TessellationData[Gen5TessellationData.FactorOffset], prepared.TessellationData[Gen5TessellationData.PatchCount])).ToList();

    [Fact]
    public void ConsecutiveDrawsRunTheirHullsTogetherInSlotsOfTheirOwn()
    {
        var draws = Resolve(1024, 9, 4, 2);
        Assert.Equal(3, _recorder.RecordHullBatch(draws));
        foreach (var draw in draws) _recorder.Record(draw);

        Assert.Equal(["dispatch", "dispatch", "dispatch", "write_barrier", "draw", "draw", "draw", "write_hazard_barrier"], Steps());
        var slot = TessellationOffchip.Configuration.SlotBytes;
        // 9 patches take three groups, 4 take one.
        List<(uint, uint, uint)> expected = [(0, 0, 9), (3 * slot, 3 * FactorBytesPerGroup, 4), (4 * slot, 4 * FactorBytesPerGroup, 2)];
        Assert.Equal(expected, Slots(ShaderStageKind.Compute));
        Assert.Equal(expected, Slots(ShaderStageKind.Vertex));
        var factors = _host.PreparedStages!.Where(static stage => stage.TessellationBuffers is not null).Select(static stage => stage.TessellationBuffers!.Factors).ToList();
        Assert.All(factors, range => Assert.Equal(VertexBase + 4096, range.Address + range.Size));
        Assert.Equal([VertexBase, VertexBase + 3 * FactorBytesPerGroup, VertexBase + 4 * FactorBytesPerGroup], factors.Take(3).Select(static range => range.Address));
    }

    [Theory]
    [InlineData(1024u, 2)]
    // The factor ring holds two groups.
    [InlineData(2 * FactorBytesPerGroup / 4, 0)]
    public void ABatchStopsWhereTheRingsAreFull(uint factorRecords, int batched)
    {
        // 8 + 8 of the 16 off-chip buffers, then one more; with the small ring the first draw alone fills it.
        var draws = Resolve(factorRecords, 32, 32, 4);
        if (batched == 0) draws = Resolve(factorRecords, 8, 8, 4);
        Assert.Equal(batched, _recorder.RecordHullBatch(draws));
        foreach (var draw in draws) _recorder.Record(draw);

        Assert.Equal(batched == 0
            ? ["dispatch", "write_barrier", "draw", "write_hazard_barrier", "dispatch", "write_barrier", "draw", "write_hazard_barrier", "dispatch", "write_barrier", "draw", "write_hazard_barrier"]
            : ["dispatch", "dispatch", "write_barrier", "draw", "draw", "write_hazard_barrier", "dispatch", "write_barrier", "draw", "write_hazard_barrier"], Steps());
    }

    // The second draw has no hull of the batch: it takes the first slots after a barrier, and the third draw's slots may be
    // overwritten.
    [Fact]
    public void ADrawWithoutAHullOfTheBatchEndsTheBatch()
    {
        var draws = Resolve(1024, 4, 4, 4);
        Assert.Equal(3, _recorder.RecordHullBatch(draws));
        draws[1].HullBatch = 0;
        draws[1].HullSlots = default;
        foreach (var draw in draws) _recorder.Record(draw);

        Assert.Equal(["dispatch", "dispatch", "dispatch", "write_barrier", "draw", "write_hazard_barrier",
            "dispatch", "write_barrier", "draw", "write_hazard_barrier", "dispatch", "write_barrier", "draw", "write_hazard_barrier"], Steps());
        Assert.Equal((0u, 0u, 4u), Slots(ShaderStageKind.Compute)[^1]);
        Assert.Equal((0u, 0u, 4u), Slots(ShaderStageKind.Vertex)[^1]);
    }

    // The images a hull samples count as bound until the bindings are reset: the draws behind the batch would take them for
    // textures of their own that are also their targets.
    [Fact]
    public void AHullOfABatchLeavesNoBindingsBehind()
    {
        var draws = Resolve(1024, 4, 4);
        Assert.Equal(2, _recorder.RecordHullBatch(draws));

        Assert.Equal(["dispatch", "reset_bindings", "dispatch", "reset_bindings"], _host.Calls.Select(static call => call.Split(' ')[0])
            .Where(static call => call is "dispatch" or "reset_bindings"));
    }

    // A worker can give a draw up behind its hull, and the render thread then records it from the start.
    [Fact]
    public void AnotherRecordingOfADrawRunsItsHullAgain()
    {
        var draws = Resolve(1024, 4, 4);
        var worker = new RenderRecorder(_host, _pipelines, strictDrawResources: true);
        Assert.Equal(2, _recorder.RecordHullBatch(Resolve(1024, 4, 4)));
        Assert.Equal(2, worker.RecordHullBatch(draws));
        _host.Calls.Clear();
        _recorder.Record(draws[0]);
        Assert.Equal(["dispatch", "write_barrier", "draw", "write_hazard_barrier"], Steps());

        // The hulls stay in the command buffer in front of the segment.
        _host.Calls.Clear();
        worker.BeginRecording();
        worker.Record(draws[1]);
        Assert.Equal(["dispatch", "write_barrier", "draw", "write_hazard_barrier"], Steps());
    }

    // Two workers can record draws that share their programs at once.
    [Fact]
    public void RecordingADrawLeavesItsProgramsAsTheyWere()
    {
        var draws = Resolve(1024, 4, 9);
        Assert.Same(draws[0].State.Programs, draws[1].State.Programs);
        var programs = draws[0].State.Programs;
        _host.PreparationFailure = stage =>
        {
            Assert.Null(programs.VertexInput.Stage.TessellationData);
            Assert.Null(programs.Tessellation!.Hull.Input.Stage.TessellationData);
            return null;
        };
        Assert.Equal(2, _recorder.RecordHullBatch(draws));
        foreach (var draw in draws) _recorder.Record(draw);
        Assert.Equal([4u, 9u], Slots(ShaderStageKind.Vertex).Select(static slot => slot.Patches));
    }

    // The draw is handed over when its turn comes. Those in front of it keep their hulls, and none of them waits for more.
    [Fact]
    public void AHullTheWorkerCannotRecordEndsTheBatchInFrontOfIt()
    {
        var draws = Resolve(1024, 4, 4, 4);
        var hulls = 0;
        _host.PreparationFailure = stage => stage.Program?.Stage == ShaderStageKind.Compute && ++hulls == 3 ? new SerialRequiredException("buffer lookup", resumable: true) : null;
        Assert.Equal(2, _recorder.RecordHullBatch(draws));
        foreach (var draw in draws.AsSpan(0, 2)) _recorder.Record(draw);
        Assert.Equal(["dispatch", "dispatch", "write_barrier", "draw", "draw", "write_hazard_barrier"], Steps());

        hulls = 2;
        Assert.Throws<SerialRequiredException>(() => _recorder.Record(draws[2]));
    }

    // A hull can run again behind its draws, so it must not start from what its first run left: a counter would count the patches twice, and a word that
    // it reads and stores would step twice. The tessellation outputs are only stored; those that the domain program reads count as such whatever range the
    // descriptors of the hull name.
    [Theory]
    [InlineData("outputs", true)]
    [InlineData("outputs under a long descriptor", true)]
    [InlineData("counter", false)]
    [InlineData("word it reads", false)]
    [InlineData("word it reads through another descriptor", false)]
    [InlineData("factor it reads", true)]
    [InlineData("word at an address", false)]
    public void AHullThatReadsWhatItStoresRunsOnlyWithItsDraw(string stores, bool joins)
    {
        const ulong output = VertexBase + 0x2000;
        var input = VertexBase + 0x4000;
        var draw = Assert.Single(Resolve(1024, 4));
        var hull = draw.State.Programs.Tessellation!.Hull.Input;
        var second = stores == "word it reads through another descriptor" ? input + 0x100 : output;
        if (stores == "outputs under a long descriptor")
        {
            input = VertexBase + 0x1000;
            draw.State.Programs.VertexInput.Stage = Stage(new ShaderProgramInfo
            {
                Stage = ShaderStageKind.Vertex, Buffers = [new BufferResourceInfo(true, false, false, false, false, 4)],
            }, buffers: [BufferDescriptor(output, 4, 1024)]);
        }

        hull.Stage = Stage(new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, Hash = 0x77, TessellationFactorBuffer = 0,
            UsesDeviceAddresses = true, WritesDeviceAddresses = stores == "word at an address",
            Buffers =
            [
                new BufferResourceInfo(stores == "factor it reads", true, false, false, false, 4),
                new BufferResourceInfo(stores is "counter" or "word it reads", true, stores == "counter", false, false, 4),
                new BufferResourceInfo(true, false, false, false, false, 4),
            ],
        }, buffers: [BufferDescriptor(VertexBase, 4, 1024), BufferDescriptor(second, 4, 1024), BufferDescriptor(input, 4, 0x1000)]);
        Assert.Equal(joins, _recorder.TryAddHull(draw));
    }

    [Fact]
    public void EveryPartOfASplitIndexedDrawReachesAllItsIndices()
    {
        var draw = Assert.Single(Resolve(2 * FactorBytesPerGroup / 4, indexed: true, [17]));
        _recorder.Record(draw);

        var hulls = _host.PreparedStages!.Where(static stage => stage.Program?.Stage == ShaderStageKind.Compute).ToList();
        Assert.Equal(3, hulls.Count);
        Assert.All(hulls, static hull => Assert.Equal((17ul * ControlPoints * 2 + 3) & ~3ul, hull.TessellationBuffers!.Indices.Size));
    }

    // The render thread records a draw that a worker gives up from the start: a part that the worker has drawn would be drawn twice.
    [Fact]
    public void AWorkerHandsADrawOfSeveralPartsOverBeforeItDrawsOne()
    {
        var draw = Assert.Single(Resolve(2 * FactorBytesPerGroup / 4, 17));
        var hulls = 0;
        _host.IsRecordingWorker = true;
        _host.PreparationFailure = stage => stage.Program?.Stage == ShaderStageKind.Compute && ++hulls == 2 ? new SerialRequiredException("arena", resumable: true) : null;
        Assert.True(Assert.Throws<SerialRequiredException>(() => _recorder.Record(draw)).Resumable);
        Assert.Empty(Steps());
    }

    // The hulls that a worker records ahead meet the conditions of the draw in front of them: no heap that only the render thread can make, and no
    // order point or wait in between.
    [Theory]
    [InlineData("nothing", 3)]
    [InlineData("missing heap", 2)]
    [InlineData("heap", 3)]
    [InlineData("order point", 2)]
    [InlineData("wait", 2)]
    public void AWorkerRecordsOnlyTheHullsAheadThatItCanRecordNow(string third, int hulls)
    {
        const BindingFlags Members = PresenterUnderTest.InstanceMembers;
        var draws = Resolve(1024, 4, 4, 4);
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.PresenterType);
        if (third is "heap") PresenterUnderTest.PresenterType.GetField("_heapSet", Members)!.SetValue(presenter, new Silk.NET.Vulkan.DescriptorSet(1));
        if (third is "heap" or "missing heap")
        {
            var programs = draws[2].State.Programs;
            var hull = programs.Tessellation!.Hull.Input.Stage;
            var reader = new ShaderProgramInfo
            {
                Stage = ShaderStageKind.Compute, Hash = 0x78, TessellationFactorBuffer = 0, Buffers = hull.Program!.Buffers,
                Bindings = new BindingLayout { UsesBindlessHeap = true },
            };
            draws[2].State.Programs = new GraphicsPrograms(programs.VertexInput, programs.PixelInput)
            {
                Vertex = programs.Vertex, Pixel = programs.Pixel,
                Tessellation = programs.Tessellation with { Hull = ComputeProgram(hull with { Program = reader }) },
            };
        }

        var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        PresenterUnderTest.RecordingHostType.GetField("_presenter", Members)!.SetValue(host, presenter);
        PresenterUnderTest.RecordingHostType.GetField("_workerRecorder", Members)!.SetValue(host, _recorder);
        var ahead = PresenterUnderTest.RecordingHostType.GetMethod("RecordHullsAhead", Members)!;
        var slice = Activator.CreateInstance(ahead.GetParameters()[0].ParameterType, nonPublic: true)!;
        var items = (System.Collections.IList)slice.GetType().GetField("Items")!.GetValue(slice)!;
        var itemType = items.GetType().GetGenericArguments()[0];
        for (var index = 0; index < draws.Length; index++)
        {
            var item = Activator.CreateInstance(itemType, nonPublic: true)!;
            itemType.GetField("Work")!.SetValue(item, DrawWork(draws[index]));
            if (index == 2 && third is "order point") itemType.GetField("OrderPoint")!.SetValue(item, 1L);
            if (index == 2 && third is "wait") itemType.GetField("GuestSyncs")!.SetValue(item, 1L);
            items.Add(item);
        }

        ahead.Invoke(host, [slice, 0]);
        Assert.Equal(hulls, Steps().Count(static step => step == "dispatch"));
    }

    // A wait met by a label of the CPU posts no item: the commands behind it read what the CPU wrote before the label. A wait met by another queue
    // counts only as a guest sync.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AGuestOrderPointOrWaitEndsTheBatch(bool orderPoint)
    {
        const BindingFlags Members = PresenterUnderTest.InstanceMembers;
        var draws = Resolve(1024, 4, 4, 4, 4);
        var presenter = PresenterProbeHost.Create(null!, null!, new PendingGpuWrites());
        var translation = (AgcExports.CommandStreamTranslation)presenter.GetType().GetField("_translation", Members)!.GetValue(presenter)!;
        typeof(AgcExports.CommandStreamTranslation).GetField("_recorder", Members)!.SetValue(translation, _recorder);
        typeof(AgcExports.CommandStreamTranslation).GetField("_executor", Members)!.SetValue(translation, new RenderExecutor(_host, _pipelines, new Sink()));
        var field = presenter.GetType().GetField("_commandThread", Members)!;
        var thread = Activator.CreateInstance(field.FieldType, Members, null,
            [presenter, null, null, (Action<AgcExports.DeferredWork>)translation.RunDeferred, null], null)!;
        field.SetValue(presenter, thread);

        var enqueue = field.FieldType.GetMethod("EnqueueDeferred", Members)!;
        PresenterUnderTest.AsCommandProducer(thread, () =>
        {
            for (var index = 0; index < draws.Length; index++)
            {
                if (index == 2 && orderPoint) presenter.NoteGuestOrderPoint(GuestClock.Step());
                else if (index == 2) presenter.NoteGuestSync();
                enqueue.Invoke(thread, [DrawWork(draws[index]), true]);
            }
        });

        var observations = presenter.GetType().GetProperty("Observations", Members)!;
        var seen = new List<long>();
        _host.PreparationFailure = stage =>
        {
            if (stage.Program?.Stage == ShaderStageKind.Compute) seen.Add((long)observations.GetValue(presenter)!);
            return null;
        };
        field.FieldType.GetMethod("RunBatch", Members)!.Invoke(thread, [long.MaxValue, int.MaxValue, (Action)(() => { })]);

        string[] batch = ["dispatch", "dispatch", "write_barrier", "draw", "draw", "write_hazard_barrier"];
        Assert.Equal([.. batch, .. batch], Steps());
        if (orderPoint) Assert.Equal([0L, 0, 1, 1], seen);
    }

    internal static AgcExports.DeferredWork DrawWork(ResolvedDraw draw) => (AgcExports.DeferredWork)Activator.CreateInstance(
        typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDrawWork", BindingFlags.NonPublic)!, draw)!;
}
