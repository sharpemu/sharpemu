// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Reflection;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.VideoOut;
using SharpEmu.Libs.Tests.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// A scene brings hundreds of programs at once: they are prepared beside each other and beside the command stream.
[Collection(SchedulingStateCollection.Name)]
public sealed class NewProgramsTests : IDisposable
{
    private const ulong VertexCode = PipelineTestGuest.MemoryBase + 0x1000;
    private const ulong PixelCode = PipelineTestGuest.MemoryBase + 0x2000;
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly FatalScope _fatal = new();

    public void Dispose() => _fatal.Dispose();

    [Fact]
    public void OneProgramsTranslationDoesNotHoldAnother()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var held = Environment.CurrentManagedThreadId;
        var released = false;
        var guest = new PipelineTestGuest(_ =>
        {
            if (Environment.CurrentManagedThreadId != held) return [];
            started.Set();
            released = release.Wait(Patience);
            return [];
        });
        guest.RegisterProgram(VertexCode, PipelineTestGuest.MemoryBase + 0x8000, PipelineTestGuest.EndProgram);
        guest.RegisterProgram(PixelCode, PipelineTestGuest.MemoryBase + 0x8100, [0xBF800000, .. PipelineTestGuest.EndProgram]);
        void Compile(ulong code)
        {
            var cursor = 0u;
            Assert.True(guest.Programs.GetOrCompile(guest.Source(code, ShaderStage.Compute, []), PipelineTestGuest.ComputeOptions(), ref cursor, out _).IsValid);
        }

        var other = Task.Run(() =>
        {
            Assert.True(started.Wait(Patience));
            Compile(PixelCode);
            release.Set();
        });
        Compile(VertexCode);
        other.GetAwaiter().GetResult();
        Assert.True(released, "The second program waited for the first one's translation.");
        Assert.Equal(2, guest.Programs.ProgramCount);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void TheCodeOfAPairShowsThatItStoresNothing(bool stores, bool expected)
    {
        var guest = Guest(stores);
        var pipelines = new ShaderPipelineCache(guest.Context, guest.Host, guest.Compiler, guest.Registry);
        var banks = Banks();
        Assert.Equal(expected, pipelines.CodeStoresNothing(banks, pixelActive: true));
        // Without its pixel stage the draw does not run the pixel program.
        Assert.True(pipelines.CodeStoresNothing(banks, pixelActive: false));
        banks.Shader.Vertex.ExportAddress = VertexCode + 0x100;
        Assert.False(pipelines.CodeStoresNothing(banks, pixelActive: true));
        Assert.Empty(guest.Compiler.Requests);
    }

    // The command stream reads on while a worker translates the programs of a draw nothing is known about yet; the second draw
    // finds what the first one's resolve told about them.
    [Fact]
    public void TheFirstDrawOfAPairThatStoresNothingResolvesOnAWorker()
    {
        using var release = new ManualResetEventSlim();
        var threads = new ConcurrentQueue<string?>();
        var guest = Guest(stores: false, _ =>
        {
            threads.Enqueue(Thread.CurrentThread.Name);
            release.Wait(Patience);
            return [];
        });
        using var stream = new Stream(guest);
        stream.Draw(3);
        stream.Draw(4);
        Assert.False(release.IsSet);
        var first = Assert.IsType<AgcExports.DeferredDraw>(stream.Works[0]);
        var second = Assert.IsType<AgcExports.DeferredDraw>(stream.Works[1]);
        // A render worker cannot translate programs: a draw it took from the resolve workers would end up on the render thread.
        Assert.False(second.TryClaim());
        release.Set();
        Assert.True(first.Done.Wait(Patience));
        Assert.True(second.Done.Wait(Patience));
        Assert.Null(first.Failure);
        Assert.Null(first.SerialReason);
        Assert.Equal(2, threads.Count);
        Assert.All(threads, static name => Assert.StartsWith("SharpEmu resolve worker", name));
        Assert.Equal(ResolvedDrawKind.Draw, first.Record!.Kind);
        Assert.False(stream.Knows);
        // The worker also lets the host start the vertex part of the draw's pipeline.
        Assert.Equal(first.Record.State.Programs.Vertex.Module, Assert.Single(guest.Host.ResolvedVertexPrograms).Module);

        stream.Draw(6);
        Assert.True(stream.Knows);
        Assert.IsType<AgcExports.DeferredDraw>(stream.Works[2]);
        Assert.Single(guest.Host.ResolvedVertexPrograms);
        foreach (var work in stream.Works.ToArray()) stream.Translation.RunDeferred(work);
        Assert.Equal(["draw 3 1 0 0", "draw 4 1 0 0", "draw 6 1 0 0"], stream.Host.Calls.Where(static call => call.StartsWith("draw ", StringComparison.Ordinal)));
    }

    // The window's thread records the command stream: while a draw of it waits for a worker's translation the window still reads
    // its messages, as it did while the command stream translated and the thread had nothing to record.
    [Fact]
    public void TheWindowKeepsPumpingWhileADrawWaitsForItsPrograms()
    {
        using var release = new ManualResetEventSlim();
        var guest = Guest(stores: false, _ =>
        {
            release.Wait(Patience);
            return [];
        });
        using var stream = new Stream(guest);
        stream.Draw(3);
        var pumped = false;
        using (HostWindowPump.Register(() =>
               {
                   pumped = true;
                   release.Set();
               }, TimeSpan.FromMilliseconds(1)))
        {
            stream.Translation.RunDeferred(stream.Works[0]);
        }

        Assert.True(pumped);
    }

    // The workers can be refused every draw of a pair (bytes the GPU still owns): the resolve in order tells about it then, else its
    // draws would stay unknown, and a run of them could never be grouped.
    [Fact]
    public void AResolveInOrderTellsAboutAPairTheWorkersWereRefused()
    {
        var stream = Environment.CurrentManagedThreadId;
        var guest = Guest(stores: false, _ =>
            Environment.CurrentManagedThreadId == stream ? [] : throw new SerialResolveRequiredException("gpu owned read"));
        using var translation = new Stream(guest);
        translation.Draw(3);
        var first = Assert.IsType<AgcExports.DeferredDraw>(Assert.Single(translation.Works));
        Assert.True(first.Done.Wait(Patience));
        Assert.Equal("gpu owned read", first.SerialReason);
        translation.Translation.RunDeferred(first);

        translation.Draw(4);
        Assert.True(translation.Knows);
        var second = Assert.IsType<AgcExports.DeferredDraw>(translation.Works[1]);
        Assert.True(second.Done.Wait(Patience));
        translation.Translation.RunDeferred(second);
        Assert.Equal(["draw 3 1 0 0", "draw 4 1 0 0"], translation.Host.Calls.Where(static call => call.StartsWith("draw ", StringComparison.Ordinal)));
    }

    // What a draw stores must be known before the commands behind it are read, so the command stream resolves it itself.
    [Fact]
    public void TheFirstDrawOfAPairThatStoresResolvesInTheStream()
    {
        var threads = new ConcurrentQueue<int>();
        var guest = Guest(stores: true, _ =>
        {
            threads.Enqueue(Environment.CurrentManagedThreadId);
            return [];
        });
        using var stream = new Stream(guest);
        stream.Draw(3);
        Assert.IsNotType<AgcExports.DeferredDraw>(Assert.Single(stream.Works));
        Assert.All(threads, static thread => Assert.Equal(Environment.CurrentManagedThreadId, thread));
        Assert.NotEmpty(threads);
    }

    private static PipelineTestGuest Guest(bool stores, Func<SharpEmu.ShaderCompiler.ShaderCompileRequest, byte[]>? compile = null)
    {
        var guest = new PipelineTestGuest(compile);
        guest.RegisterProgram(VertexCode, PipelineTestGuest.MemoryBase + 0x8000, PipelineTestGuest.EndProgram,
            userDataAddress: PipelineTestGuest.MemoryBase + 0x9000);
        guest.RegisterProgram(PixelCode, PipelineTestGuest.MemoryBase + 0x8100,
            stores ? PipelineTestGuest.FormatStoreProgram : PipelineTestGuest.FormatLoadProgram);
        return guest;
    }

    private static RegisterBanks Banks()
    {
        var banks = RenderExecutorFixtures.Banks();
        banks.Shader.Vertex.ExportAddress = VertexCode;
        banks.Shader.Pixel.Address = PixelCode;
        var descriptor = PipelineTestGuest.BufferDescriptor(PipelineTestGuest.MemoryBase + 0x4_0000, 4, 64, BufferDescriptorWords.Format32UInt);
        for (var index = 0u; index < descriptor.Length; index++) banks.Shader.Pixel.UserScalars.Set(index, descriptor[index], UserScalarKind.Unknown);
        return banks;
    }

    // A command stream read on the test's thread, with one resolve worker behind it.
    private sealed class Stream : IDisposable, AgcExports.IDeferredWorkSink
    {
        private sealed class StreamHost(ICpuMemory memory, IRenderHost render) : AgcExports.TranslatingCommandStreamHost(memory), ICommandStreamHost
        {
            IRenderHost? ICommandStreamHost.RenderHost => render;
            int ICommandStreamHost.ResolveWorkerCount => 1;
        }

        private readonly int _thread = Environment.CurrentManagedThreadId;

        public Stream(PipelineTestGuest guest)
        {
            var host = new StreamHost(guest.Memory, Host);
            Translation = AgcExports.CreateCommandStreamTranslation(guest.Memory, host);
            var type = typeof(AgcExports.CommandStreamTranslation);
            void Set(string name, object value) => type.GetField(name, Members)!.SetValue(Translation, value);
            var pipelines = new ShaderPipelineCache(guest.Context, guest.Host, guest.Compiler, guest.Registry);
            var pool = new RecordPool();
            var sink = (IResolvedCommandSink)Activator.CreateInstance(type.GetNestedType("ExecutorSink", BindingFlags.NonPublic)!, Translation)!;
            var executor = new RenderExecutor(Host, pipelines, sink, pool: pool);
            Set("_pipelines", pipelines);
            Set("_pool", pool);
            Set("_executor", executor);
            Set("_recorder", new RenderRecorder(Host, pipelines, RenderExecutor.DefaultStrictDrawResources, executor.PendingWrites, pool));
            Translation.Sink = this;
            // A compute queue: only the graphics queue learns what a pair writes from its descriptors.
            Translation.BeginSubmission(1, 1, null, new GpuCommandInterpreter(host, 1, GpuCommandInterpreter.ComputeQueueBase));
            var state = type.GetField("_current", Members)!.GetValue(Translation)!;
            state.GetType().GetProperty("TypedRegisters", Members)!.SetValue(state, Banks());
        }

        public RecordingRenderHost Host { get; } = new();

        public AgcExports.CommandStreamTranslation Translation { get; }

        public List<AgcExports.DeferredWork> Works { get; } = [];

        public bool Knows =>
            ((System.Collections.IDictionary)typeof(AgcExports.CommandStreamTranslation).GetField("_drawWrites", Members)!.GetValue(Translation)!).Count != 0;

        public void Draw(uint vertices) => Translation.DrawAuto(1, RenderExecutorFixtures.Auto(vertices));

        public void Dispose() => Translation.Sink = null;

        bool AgcExports.IDeferredWorkSink.IsProducerThread => Environment.CurrentManagedThreadId == _thread;

        long AgcExports.IDeferredWorkSink.NextSequence => Works.Count + 1;

        long AgcExports.IDeferredWorkSink.EnqueueDeferred(AgcExports.DeferredWork work, bool isDraw)
        {
            Works.Add(work);
            return Works.Count;
        }

        void AgcExports.IDeferredWorkSink.WaitPending(long sequence)
        {
        }

        void AgcExports.IDeferredWorkSink.NoteKnownWrite(KnownGpuWrite known, long sequence)
        {
        }

        void AgcExports.IDeferredWorkSink.NoteDeviceCopy(ulong destination, ulong source, ulong bytes, long sequence)
        {
        }

        void AgcExports.IDeferredWorkSink.NoteMetadataWrite(long sequence, ulong address, ulong size, uint? fill)
        {
        }
    }
}
