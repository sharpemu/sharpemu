// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using TestProgram = SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// A compute program starts with the words its host reads. Once the host keeps waiting for the GPU to write them, a version
// whose shader reads its words itself is made in the background, and serves from the dispatch at which it is ready.
[Collection(SchedulingStateCollection.Name)]
public sealed class DeviceWordSwitchTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>, IDisposable
{
    private const ulong Code = PipelineTestGuest.MemoryBase + 0x1000;
    private const ulong Header = PipelineTestGuest.MemoryBase + 0x8000;
    private const ulong Srt = PipelineTestGuest.MemoryBase + 0x10000;
    private const ulong Data = PipelineTestGuest.MemoryBase + 0x20000;

    private static uint Load(uint op, uint destination, uint source) => 0xF4000000 | (op << 18) | (destination << 6) | (source >> 1);

    // s_load_dwordx2 s[4:5], s[0:1], 8; s_load_dword s16, s[4:5], 0; v_mov_b32 v0, s16; s_load_dword s20, s[0:1], 64;
    // v_mov_b32 v1, s20: the shader reads the word at 64 itself, so the program cannot replay.
    private static readonly uint[] Words =
    [
        Load(1, 4, 0), (125u << 25) | 8, Load(0, 16, 4), 125u << 25, 0x7E000210, Load(0, 20, 0), (125u << 25) | 64, 0x7E020214, 0xBF810000,
    ];

    // The same without the word at 64: nothing keeps its dispatches from replaying.
    private static readonly uint[] ReplayableWords = [Load(1, 4, 0), (125u << 25) | 8, Load(0, 16, 4), 125u << 25, 0x7E000210, 0xBF810000];

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SharpEmuTests", Guid.NewGuid().ToString("N"));
    private readonly FatalScope _fatal = new();
    private readonly HashSet<ulong> _pipelines = [];
    private bool _pipelinesReady = true;

    public void Dispose()
    {
        _fatal.Dispose();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private PipelineTestGuest Guest(uint[] words, ShaderPrewarmList? list = null)
    {
        var guest = new PipelineTestGuest();
        guest.Host.ShaderPrewarm = list;
        guest.RegisterProgram(Code, Header, words);
        guest.WriteWords(Srt + 8, unchecked((uint)Data), (uint)(Data >> 32));
        guest.WriteWords(Data, 7);
        guest.Programs.TryComputePipeline = (program, _, _) =>
        {
            _pipelines.Add(program.Id);
            return _pipelinesReady;
        };
        return guest;
    }

    // The host waits for the GPU at each of the words the test names.
    private static void WaitForGpu(PipelineTestGuest guest, Func<ulong, bool> waits) =>
        guest.Host.WordRead = address => { if (waits(address)) ShaderProgramCache.NoteGpuWait(); };

    private static ShaderProgram Dispatch(PipelineTestGuest guest, uint pushDataCursor = 0, uint threadsX = 32)
    {
        Assert.True(TryDispatch(guest, out var program, pushDataCursor, threadsX));
        return program;
    }

    private static bool TryDispatch(PipelineTestGuest guest, out ShaderProgram program, uint pushDataCursor = 0, uint threadsX = 32) =>
        guest.Programs.TryGetProgramForOperation(
            guest.Source(Code, ShaderStage.Compute, [unchecked((uint)Srt), (uint)(Srt >> 32)]), PipelineTestGuest.ComputeOptions(threadsX),
            strictShaders: false, ref pushDataCursor, out program, out _, out _);

    private static bool ReadsItsWords(ShaderCompileRequest request) => request.Memory.Entries.Any(static memory => memory.DeviceOnly);

    // Dispatches in one frame after another until the condition holds; every dispatch finds a program.
    private static void DispatchUntil(PipelineTestGuest guest, Func<ShaderProgram, bool> done, uint pushDataCursor = 0) =>
        Assert.True(SpinWait.SpinUntil(() => { guest.Host.GuestFlips++; return done(Dispatch(guest, pushDataCursor)); }, TimeSpan.FromSeconds(30)));

    [Fact]
    public void AProgramWhoseHostNeverWaitsKeepsItsHostWords()
    {
        var guest = Guest(Words);
        var first = Dispatch(guest);
        for (var dispatch = 0; dispatch < 50; dispatch++) Assert.Equal(first.Id, Dispatch(guest).Id);
        Assert.False(ReadsItsWords(Assert.Single(guest.Compiler.Requests)));
        Assert.Null(ShaderProgramCache.LastEntry!.DeviceWords);
    }

    [Fact]
    public void WaitsInAFewFramesLeaveTheProgramItsHostWords()
    {
        var guest = Guest(Words);
        WaitForGpu(guest, address => address == Data);
        var host = Dispatch(guest);
        for (var frame = 0; frame < 10; frame++)
        {
            guest.Host.GuestFlips++;
            for (var dispatch = 0; dispatch < 50; dispatch++) Assert.Equal(host.Id, Dispatch(guest).Id);
        }

        guest.Host.WordRead = null;
        for (var dispatch = 0; dispatch < 50; dispatch++) Assert.Equal(host.Id, Dispatch(guest).Id);
        Assert.Null(ShaderProgramCache.LastEntry!.DeviceWords);
    }

    // 64 KiB of LDS does not fit the device's shared memory. Neither waiting frames nor the choice of an earlier session switch it.
    [Fact]
    public void AProgramWhoseLdsIsInDeviceMemoryKeepsItsHostWords()
    {
        var guest = Guest(Words);
        WaitForGpu(guest, address => address == Data);
        for (var frame = 0; frame < 200; frame++)
        {
            guest.Host.GuestFlips++;
            uint cursor = 0;
            var options = PipelineTestGuest.ComputeOptions(32, localDataShareDwords: 16384);
            Assert.True(guest.Programs.TryGetProgramForOperation(
                guest.Source(Code, ShaderStage.Compute, [unchecked((uint)Srt), (uint)(Srt >> 32)]), options,
                strictShaders: false, ref cursor, out _, out _, out _));
        }

        Assert.Null(ShaderProgramCache.LastEntry!.DeviceWords);
        Assert.DoesNotContain(guest.Compiler.Requests, ReadsItsWords);
    }

    // One dispatch waits in every so many frames, several times in each: the waiting frame at which the program switches.
    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 40)]
    [InlineData(4, 117)]
    [InlineData(5, null)]
    public void AProgramThatWaitsInMoreThanOneOfFiveFramesSwitches(int every, int? expected)
    {
        var frames = new WaitingFrames();
        int? switched = null;
        for (var waiting = 1; waiting <= 1000 && switched is null; waiting++)
        {
            for (var wait = 0; wait < 3; wait++) frames.Add(500 + (long)waiting * every);
            if (frames.Due) switched = waiting;
        }

        Assert.Equal(expected, switched);
    }

    [Fact]
    public void WaitsSwitchTheProgramOnceAndItsHostVersionServesUntilThePipelineIsReady()
    {
        var guest = Guest(Words);
        var waits = 0;
        WaitForGpu(guest, address => address == Data && ++waits > 0);
        _pipelinesReady = false;
        var host = Dispatch(guest);
        Assert.NotEqual(0, waits);

        // The version is planned on a worker, then its pipeline compiles.
        DispatchUntil(guest, program => { Assert.Equal(host.Id, program.Id); return _pipelines.Count != 0; });
        for (var dispatch = 0; dispatch < 20; dispatch++) Assert.Equal(host.Id, Dispatch(guest).Id);
        Assert.DoesNotContain(host.Id, _pipelines);

        _pipelinesReady = true;
        var device = Dispatch(guest);
        Assert.Contains(device.Id, _pipelines);
        waits = 0;
        for (var dispatch = 0; dispatch < 50; dispatch++) Assert.Equal(device.Id, Dispatch(guest).Id);
        Assert.Equal(0, waits);
        Assert.Equal([false, true], guest.Compiler.Requests.Select(ReadsItsWords));

        // It stays so when the host no longer waits for anything.
        guest.Host.WordRead = null;
        Assert.Equal(device.Id, Dispatch(guest).Id);
        Assert.Equal(2, guest.Compiler.Requests.Count);
    }

    // The game points a dispatch at the same words every frame and the GPU writes one of them in between, so the first read of
    // a frame waits for it and later ones do not. That read is the comparison with the words the dispatch kept.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WaitsWhileTheKeptWordsAreComparedSwitchTheProgram(bool newValue)
    {
        var guest = Guest(Words);
        var cache = new ShaderPipelineCache(guest.Context, guest.Host, guest.Compiler, guest.Registry);
        cache.Programs.TryComputePipeline = (_, _, _) => true;
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        var compute = banks.Shader.Compute;
        (compute.Address, compute.ThreadsX, compute.ThreadsY, compute.ThreadsZ, compute.UserScalarCount) = (Code, 1, 1, 1, 2);
        compute.UserScalars.Set(0, unchecked((uint)Srt), UserScalarKind.Unknown);
        compute.UserScalars.Set(1, (uint)(Srt >> 32), UserScalarKind.Unknown);
        var written = false;
        var waits = 0;
        WaitForGpu(guest, address =>
        {
            if (address != Data || !written) return false;
            written = false;
            waits++;
            return true;
        });
        ulong Frame()
        {
            guest.Host.GuestFlips++;
            if (newValue) guest.WriteWords(Data, (uint)guest.Host.GuestFlips);
            written = true;
            var program = cache.GetComputeProgram(banks, 0x8001, 1, 1, 1);
            Assert.True(program.Available);
            return program.Program.Id;
        }

        var host = Frame();
        for (var frame = 0; frame < 20; frame++) Assert.Equal(host, Frame());
        Assert.Equal(21, waits);
        Assert.True(SpinWait.SpinUntil(() => Frame() != host, TimeSpan.FromSeconds(30)));
        waits = 0;
        var device = Frame();
        for (var frame = 0; frame < 20; frame++) Assert.Equal(device, Frame());
        Assert.Equal(0, waits);
    }

    // The first dispatch of every third frame compares its kept words and waits; the others find the word landed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WaitsThatOnlyEverFallIntoTheComparisonSwitchTheProgram(bool newValue)
    {
        var guest = Guest(Words);
        var cache = new ShaderPipelineCache(guest.Context, guest.Host, guest.Compiler, guest.Registry);
        cache.Programs.TryComputePipeline = (_, _, _) => true;
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        var compute = banks.Shader.Compute;
        (compute.Address, compute.ThreadsX, compute.ThreadsY, compute.ThreadsZ, compute.UserScalarCount) = (Code, 1, 1, 1, 2);
        compute.UserScalars.Set(0, unchecked((uint)Srt), UserScalarKind.Unknown);
        compute.UserScalars.Set(1, (uint)(Srt >> 32), UserScalarKind.Unknown);
        var written = false;
        WaitForGpu(guest, address =>
        {
            if (address != Data || !written) return false;
            written = false;
            return true;
        });
        ulong Frame()
        {
            guest.Host.GuestFlips++;
            var third = guest.Host.GuestFlips % 3 == 0;
            if (newValue && third) guest.WriteWords(Data, (uint)guest.Host.GuestFlips);
            written = third;
            cache.GetComputeProgram(banks, 0x8001, 1, 1, 1);
            return cache.GetComputeProgram(banks, 0x8001, 1, 1, 1).Program.Id;
        }

        var host = Frame();
        for (var frame = 0; frame < 60; frame++) Assert.Equal(host, Frame());
        Assert.True(SpinWait.SpinUntil(() => Frame() != host, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void DispatchesThatAlternateBetweenTwoPermutationsGetBoth()
    {
        var guest = Guest(Words);
        WaitForGpu(guest, address => address == Data);
        uint[] cursors = [0, 4];
        var host = cursors.Select(cursor => Dispatch(guest, cursor).Id).ToArray();
        Assert.True(SpinWait.SpinUntil(() =>
        {
            guest.Host.GuestFlips++;
            var served = cursors.Select(cursor => Dispatch(guest, cursor).Id).ToArray();
            return !served.Intersect(host).Any();
        }, TimeSpan.FromSeconds(30)));
        Assert.Equal(4, guest.Compiler.Requests.Count);
    }

    [Fact]
    public void DispatchesThatAlternateBetweenTwoStaticVariantsGetBoth()
    {
        var guest = Guest(Words);
        WaitForGpu(guest, address => address == Data);
        uint[] threads = [32, 64];
        var host = threads.Select(threadsX => Dispatch(guest, threadsX: threadsX).Id).ToArray();
        Assert.True(SpinWait.SpinUntil(() =>
        {
            guest.Host.GuestFlips++;
            var served = threads.Select(threadsX => Dispatch(guest, threadsX: threadsX).Id).ToArray();
            return !served.Intersect(host).Any();
        }, TimeSpan.FromSeconds(30)));
        Assert.Equal(4, guest.Compiler.Requests.Count);
    }

    [Fact]
    public void AWorkerIsServedTheHostVersionWhileTheOtherIsMade()
    {
        var guest = Guest(Words);
        WaitForGpu(guest, address => address == Data);
        _pipelinesReady = false;
        var host = Dispatch(guest);
        DispatchUntil(guest, _ => _pipelines.Count != 0);
        var polled = _pipelines.Count;
        _pipelinesReady = true;
        ShaderProgramCache.SpeculativeResolve = true;
        try
        {
            Assert.Equal(host.Id, Dispatch(guest).Id);
        }
        finally
        {
            ShaderProgramCache.SpeculativeResolve = false;
        }

        Assert.Equal(polled, _pipelines.Count);
        var device = Dispatch(guest);
        Assert.NotEqual(host.Id, device.Id);
        ShaderProgramCache.SpeculativeResolve = true;
        try
        {
            Assert.Equal(device.Id, Dispatch(guest).Id);
        }
        finally
        {
            ShaderProgramCache.SpeculativeResolve = false;
        }
    }

    [Fact]
    public void AVersionThatCannotBeTranslatedLeavesTheHostVersionServing()
    {
        var guest = Guest(Words);
        var host = Dispatch(guest);
        guest.Compiler.Rejection = "no";
        WaitForGpu(guest, address => address == Data);
        DispatchUntil(guest, program =>
        {
            Assert.Equal(host.Id, program.Id);
            return ShaderProgramCache.LastEntry!.DeviceWords is { IsCompletedSuccessfully: true, Result: null };
        });
        Assert.Equal(2, guest.Compiler.Requests.Count);
        for (var dispatch = 0; dispatch < 20; dispatch++) Assert.Equal(host.Id, Dispatch(guest).Id);
        Assert.Equal(2, guest.Compiler.Requests.Count);
    }

    // On a host that translates with the pipeline, no dispatch translates the version, and its failure is none of a dispatch.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThePipelineWorkerTranslatesTheVersion(bool rejected)
    {
        var guest = Guest(Words);
        WaitForGpu(guest, address => address == Data);
        if (rejected) guest.Compiler.Rejection = "no";
        var failures = 0;
        Task<ulong>? compile = null;
        var programs = new ShaderProgramCache(guest.Context, guest.Compiler, guest.Host)
        {
            DeferLinking = true,
            ComputeTranslationFailed = (_, _) => failures++,
            TryComputePipeline = (_, stage, _) =>
            {
                Assert.True(stage.Program!.SpareCompile);
                compile ??= Task.Run(() => stage.Program!.ComputeModule!.Value);
                return compile.IsCompleted && compile.GetAwaiter().GetResult() != 0;
            },
        };
        ulong Frame()
        {
            guest.Host.GuestFlips++;
            var cursor = 0u;
            Assert.True(programs.TryGetProgramForOperation(
                guest.Source(Code, ShaderStage.Compute, [unchecked((uint)Srt), (uint)(Srt >> 32)]), PipelineTestGuest.ComputeOptions(32),
                strictShaders: false, ref cursor, out var program, out _, out _));
            return program.Id;
        }

        var host = Frame();
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var served = Frame();
            if (!rejected) return served != host;
            Assert.Equal(host, served);
            return ShaderProgramCache.LastEntry!.DeviceWords is { IsCompletedSuccessfully: true, Result: null };
        }, TimeSpan.FromSeconds(30)));
        Assert.Equal(0, failures);
        Assert.True(ReadsItsWords(Assert.Single(guest.Compiler.Requests)));
    }

    // A dispatch that evaluates its words ahead of a rebind (DirectDispatches) takes the version that serves.
    [Fact]
    public void TheEntryServesTheVersionOnceItsPipelineIsReady()
    {
        var guest = Guest(Words);
        WaitForGpu(guest, address => address == Data);
        _pipelinesReady = false;
        DispatchUntil(guest, _ => _pipelines.Count != 0);
        var entry = ShaderProgramCache.LastEntry!;
        Assert.Same(entry, entry.Serving);
        _pipelinesReady = true;
        Dispatch(guest);
        Assert.Same(entry, ShaderProgramCache.LastEntry);
        Assert.True(entry.Serving is { ServedByHostWords: true, Plan.DeviceWords: true });
    }

    [Fact]
    public void AProgramWhoseDispatchesCanReplayKeepsItsHostWordsThroughAWait()
    {
        var guest = Guest(ReplayableWords);
        WaitForGpu(guest, address => address == Data);
        var host = Dispatch(guest);
        for (var dispatch = 0; dispatch < 20; dispatch++) Assert.Equal(host.Id, Dispatch(guest).Id);
        Assert.Null(ShaderProgramCache.LastEntry!.DeviceWords);
        Assert.Single(guest.Compiler.Requests);
    }

    [Fact]
    public void AProgramWhoseDispatchesCanReplaySwitchesOnceItsHostKeepsWaiting()
    {
        var guest = Guest(ReplayableWords);
        WaitForGpu(guest, address => address == Data);
        var host = Dispatch(guest);
        DispatchUntil(guest, program => program.Id != host.Id);
        Assert.Contains(guest.Compiler.Requests, ReadsItsWords);
    }

    private ShaderPrewarmList Open() => ShaderPrewarmList.Open(_directory) ?? throw new InvalidOperationException("no list");

    [Fact]
    public void ALaterSessionStartsWithTheVersionAnEarlierOneSwitchedTo()
    {
        using (var list = Open())
        {
            var guest = Guest(Words, list);
            Dispatch(guest);
            WaitForGpu(guest, address => address == Data);
            DispatchUntil(guest, _ => guest.Compiler.Requests.Count == 2 && _pipelines.Count != 0);
        }

        using var reloaded = Open();
        var records = reloaded.LoadedComputes().ToArray();
        Assert.All(records, item => Assert.True(reloaded.UsesDeviceWords(item.Record.Hash, item.Record.CodeSize, 0)));
        Assert.Contains(records, item => ShaderProgramCache.TryCompilePrewarm(item.Record, item.Code, new FakeShaderCompiler(), false, true, false,
            out var shader, out _, out _, deviceWords: true) && ReadsItsWords(((FakeCompiledShader)shader!).Request));

        // No wait, no host version: the first dispatch is the version that reads its words.
        var later = Guest(Words, reloaded);
        var first = Dispatch(later);
        Assert.True(ReadsItsWords(Assert.Single(later.Compiler.Requests)));
        Assert.Equal(first.Id, Dispatch(later).Id);
    }

    // The earlier session never made the permutation for which the version cannot be translated. The dispatch that needs it gets the words its host reads,
    // as in the session that switched.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALaterSessionGoesBackToHostWordsWhereTheVersionCannotBeTranslated(bool onPipelineWorker)
    {
        using (var list = Open())
        {
            var guest = Guest(Words, list);
            WaitForGpu(guest, address => address == Data);
            DispatchUntil(guest, _ => guest.Compiler.Requests.Count == 2 && _pipelines.Count != 0);
        }

        using var reloaded = Open();
        var later = Guest(Words, reloaded);
        var failures = 0;
        var programs = new ShaderProgramCache(later.Context, later.Compiler, later.Host)
        {
            DeferLinking = true,
            ComputeTranslationFailed = onPipelineWorker ? (_, _) => failures++ : null,
        };
        ShaderStageResources Dispatch(uint cursor)
        {
            Assert.True(programs.TryGetProgramForOperation(
                later.Source(Code, ShaderStage.Compute, [unchecked((uint)Srt), (uint)(Srt >> 32)]), PipelineTestGuest.ComputeOptions(32),
                strictShaders: false, ref cursor, out var program, out var stage, out var rejection), rejection);
            Assert.NotEqual(0ul, stage.Program!.ComputeModule?.Value ?? program.Module);
            return stage;
        }

        Dispatch(0);
        Assert.True(ReadsItsWords(Assert.Single(later.Compiler.Requests)));
        (later.Compiler.Rejection, later.Compiler.Rejects) = ("no", ReadsItsWords);
        Dispatch(4);
        Assert.False(ReadsItsWords(later.Compiler.Requests[^1]));
        Dispatch(0);
        var requests = later.Compiler.Requests.Count;
        for (var dispatch = 0; dispatch < 5; dispatch++) (_, _) = (Dispatch(0), Dispatch(4));
        Assert.Equal(requests, later.Compiler.Requests.Count);
        Assert.Equal(0, failures);
    }

    [Fact]
    public void AListWithoutASwitchLoadsAndKeepsItsProgramsOnHostWords()
    {
        using (var list = Open()) Dispatch(Guest(Words, list));
        using var reloaded = Open();
        var (record, _) = Assert.Single(reloaded.LoadedComputes());
        Assert.False(reloaded.UsesDeviceWords(record.Hash, record.CodeSize, record.ContinuationAddressOffset));
        var later = Guest(Words, reloaded);
        Dispatch(later);
        Assert.False(ReadsItsWords(Assert.Single(later.Compiler.Requests)));
    }

    // Both versions of one program on the device, over the same guest bytes: the words, and a branch on one of them. The table of
    // the words the host reads is a descriptor or, as in the game, an address.
    [Theory]
    [InlineData(3u, false)]
    [InlineData(0u, false)]
    [InlineData(3u, true)]
    [InlineData(0u, true)]
    public void BothVersionsStoreTheSameResults(uint selector, bool tableAddress)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        const ulong page = Gen5SpirvTranslator.DeviceAddressPageSize;
        const ulong table = 64 * page;
        const ulong pointee = 66 * page + 0x40;
        var program = TestProgram.Program(TestProgram.ScalarLoad(0, 0, 12, 2, immediateOffset: 8), TestProgram.ScalarLoad(8, 12, 16, 4),
            TestProgram.ScalarLoad(16, 0, 20, immediateOffset: 64), TestProgram.MoveVectorFromScalar(24, 0, 16), TestProgram.MoveVectorFromScalar(28, 1, 17),
            TestProgram.MoveVectorFromScalar(32, 2, 18), TestProgram.MoveVectorFromScalar(36, 3, 20),
            TestProgram.Sopc(40, "SCmpEqU32", Gen5Operand.Scalar(19), TestProgram.Operand(0)), TestProgram.Branch(44, "SCbranchScc1", 1),
            TestProgram.MoveVectorFromScalar(48, 3, 17), TestProgram.BufferAccess(52, "BufferStoreDwordx4", 4, dwords: 4, vectorData: 0),
            TestProgram.EndProgram(60));
        var tableWords = new uint[page / sizeof(uint)];
        (tableWords[2], tableWords[3], tableWords[16]) = (unchecked((uint)pointee), (uint)(pointee >> 32), 0xCAFE);
        var pointeeWords = new uint[page / sizeof(uint)];
        new uint[] { 0x11, 0x22, 0x33, selector }.CopyTo(pointeeWords, 0x40 / sizeof(uint));
        bool Read(ulong address, out uint word)
        {
            var words = address / page == 64 ? tableWords : address / page == 66 ? pointeeWords : null;
            word = words is null ? 0 : words[address % page / sizeof(uint)];
            return words is not null;
        }

        var results = new List<uint[]>();
        foreach (var deviceWords in new[] { false, true })
        {
            var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, TestProgram.Hash, 0, 8, deviceWords: deviceWords);
            Assert.Equal(deviceWords, plan.DeviceWords);
            var resources = ResourceMaterializer.ApplyTo(plan, ResourceSpecialization.Default(plan.Info));
            var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 8, plan.Graph.ExcludedUserDataRegisters),
                false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false, tableAddress: tableAddress);
            Assert.Equal(tableAddress, layout.UsesTableAddress);
            var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32 };
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
            using var harness = new ImageTestHarness(fixture.Vulkan!);
            using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
            var result = runner.CreateBuffer(16);
            GpuBuffer Page(uint[] words) => runner.CreateBuffer(MemoryMarshal.AsBytes(words.AsSpan()).ToArray(), page);
            var registers = new uint[256];
            (registers[0], registers[1], registers[6]) = (unchecked((uint)table), (uint)(table >> 32), 16);
            var slots = new uint[Math.Max(plan.FlattenedTableReservedCount, 1)];
            foreach (var read in plan.TableReads)
            {
                var offset = plan.Memory[read.Value.MemoryIndex].Offset;
                Assert.True(Read((plan.Memory[read.Value.MemoryIndex].Pc == 8 ? pointee : table) + offset, out slots[read.FlatOffset]));
            }

            harness.Run(() => runner.Dispatch(registers, new Dictionary<DescriptorBindingKind, GpuBuffer[]>
            {
                [DescriptorBindingKind.Buffers] = [result],
                [DescriptorBindingKind.DeviceAddressPageTable] = [runner.CreatePageTable(4096, [(table, Page(tableWords), 0), (66 * page, Page(pointeeWords), 0)])],
                [DescriptorBindingKind.FaultBuffer] = [runner.CreateBuffer(4096 / 8 + 64)],
            }, 1, flattenedTable: slots));
            harness.Finish();
            results.Add(MemoryMarshal.Cast<byte, uint>(runner.ReadBack(result, 0, 16)).ToArray());
            harness.AssertNoValidationMessages();
        }

        Assert.Equal([0x11u, 0x22u, 0x33u, selector == 0 ? 0xCAFEu : 0x22u], results[0]);
        Assert.Equal(results[0], results[1]);
    }
}
