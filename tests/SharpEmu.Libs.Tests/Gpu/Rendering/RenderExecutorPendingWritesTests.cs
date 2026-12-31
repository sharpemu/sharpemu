// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Rendering.RenderExecutorFixtures;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

[Collection(SchedulingStateCollection.Name)]
public sealed class RenderExecutorPendingWritesTests : IDisposable
{
    private sealed class CapturingSink : IResolvedCommandSink
    {
        private long _sequence;

        public bool FailSequence { get; set; }

        public long NextSequence() => FailSequence ? throw new InvalidOperationException("sequence unavailable") : ++_sequence;

        public List<ResolvedDraw> Draws { get; } = [];

        public List<ResolvedDispatch> Dispatches { get; } = [];

        public void Record(ResolvedDraw record) => Draws.Add(record);

        public void Record(ResolvedDispatch record) => Dispatches.Add(record);
    }

    private sealed class TextureFrontend(TextureRequestResolution resolution) : IShaderFrontend
    {
        public ulong CacheDomain => 1;

        public int Resolutions { get; private set; }

        public TextureRequestResolution ResolveTexture(ReadOnlySpan<uint> words, in ShaderImageShape shape, ulong shaderHash, int imageIndex)
        {
            Resolutions++;
            return resolution;
        }

        public RegisteredShader ReadShader(CpuContext context, ulong codeAddress, string label, ReadOnlySpan<uint> userData = default) =>
            throw new NotSupportedException();

        public bool TryDecode(CpuContext context, RegisteredShader shader, out Gen5ShaderProgram program, out string error) =>
            throw new NotSupportedException();
    }

    private const ulong WrittenBuffer = RecordingRenderHost.MemoryBase + 0x70_0000;
    private readonly RecordingRenderHost _host = new();
    private readonly FakePipelineProvider _pipelines = new();
    private readonly CapturingSink _sink = new();
    private readonly PendingGpuWrites _pending = new();
    private readonly RenderExecutor _executor;
    private readonly FatalScope _fatal = new();

    public RenderExecutorPendingWritesTests() => _executor = new RenderExecutor(_host, _pipelines, _sink, _pending);

    public void Dispose() => _fatal.Dispose();

    [Fact]
    public void SpeculativeRetriesReuseOnlyUnsubmittedDraws()
    {
        var banks = Banks();
        _executor.DrawAuto(1, banks, Auto(3));
        _pipelines.RetryGraphics = true;
        void Retry()
        {
            try { _executor.DrawAuto(2, banks, Auto(6)); }
            catch (SerialResolveRequiredException) { return; }
            Assert.Fail("Expected a serial retry.");
        }

        Retry();
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 32; i++) Retry();
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - start, 0, 32 * 4096);
        Assert.Equal(3u, Assert.Single(_sink.Draws).Draw.Count);
    }

    private static BufferResourceInfo Written => new(false, true, false, false, false, 4);

    [Fact]
    public void ADrawMarksItsTargetAndItsWrittenBufferUntilTheRecorderFinishesIt()
    {
        _pipelines.Graphics = Programs(
            vertexBuffers: [new VertexInputBuffer(VertexBase, 16, 4)],
            pixelStage: Stage(Program(ShaderStageKind.Pixel, buffers: [Written]), buffers: [BufferDescriptor(WrittenBuffer, 4, 16)]));
        _executor.DrawIndexed(7, Banks(), Indexed(6));

        var record = Assert.Single(_sink.Draws);
        Assert.True(_pending.TryGetPending(WrittenBuffer + 0x20, 4, out var sequence));
        Assert.Equal(record.Sequence, sequence);
        Assert.True(_pending.TryGetPending(0x1_0000_0000, 4, out _));
        Assert.False(_pending.TryGetPending(WrittenBuffer + 0x40, 4, out _));
        Assert.False(_pending.TryGetPending(VertexBase, 4, out _));

        new RenderRecorder(_host, _pipelines, strictDrawResources: true, _pending).Record(record);

        Assert.False(_pending.TryGetPending(WrittenBuffer, 4, out _));
        Assert.False(_pending.TryGetPending(0x1_0000_0000, 4, out _));
        Assert.Equal(sequence, _pending.Released);
    }

    // The V# bounds the index alone. What lies right behind its records waits for the writer only if a store of the program can pass its record.
    [Theory]
    [InlineData(16, false)]
    [InlineData(20, true)]
    public void AWriterHoldsTheBytesBehindItsRecordsOnlyIfItCanReachThem(uint extent, bool holds)
    {
        var descriptor = BufferDescriptor(WrittenBuffer, 16, 4);
        descriptor[3] |= 1u << 28;
        var program = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, Buffers = [Written],
            Resources = new SpecializedResourceInfo { Info = new ShaderResourceInfo { Buffers = [new BufferResource { Written = true, RecordExtent = extent }] } },
        };
        _pipelines.Compute = ComputeProgram(Stage(program, buffers: [descriptor]));
        _executor.Dispatch(7, Banks(), 1, 1, 1, 0x41);

        Assert.True(_pending.TryGetPending(WrittenBuffer + 0x3C, 4, out _));
        Assert.Equal(holds, _pending.TryGetPending(WrittenBuffer + 0x40, 4, out _));
        Assert.False(_pending.TryGetPending(WrittenBuffer + 0x140, 4, out _));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AFailedWriterDoesNotTransferItsMarksToTheNextRecord(bool firstDraw, bool nextDraw)
    {
        _executor.IndirectArguments = new IndirectArgumentWindow(new RecordingCommandStreamHost());
        const ulong next = WrittenBuffer + 0x1000;
        void Issue(bool draw, ulong address)
        {
            if (draw)
            {
                _pipelines.Graphics = Programs(pixelStage: Stage(Program(ShaderStageKind.Pixel, buffers: [Written]),
                    buffers: [BufferDescriptor(address, 4, 16)]));
                _executor.DrawIndexed(7, Banks(), Indexed(6));
            }
            else
            {
                _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute, buffers: [Written]),
                    buffers: [BufferDescriptor(address, 4, 16)]));
                _executor.Dispatch(7, Banks(), 1, 1, 1, 0x41);
            }
        }

        _sink.FailSequence = true;
        Assert.Throws<InvalidOperationException>(() => Issue(firstDraw, WrittenBuffer));
        _sink.FailSequence = false;
        Issue(nextDraw, next);
        Assert.False(_pending.HasPending(WrittenBuffer, 1));
        Assert.True(_pending.TryGetPending(next, 1, out long sequence));
        Assert.Equal(1, sequence);
        _pending.Release(sequence);
        Assert.False(_pending.HasPending(next, 1));
    }

    private IndirectArgumentWindow SaveOperands(params ulong[] addresses)
    {
        var window = new IndirectArgumentWindow(new RecordingCommandStreamHost());
        _executor.IndirectArguments = window;
        foreach (var address in addresses)
        {
            window.Fetch(address, 16);
            Assert.True(window.BeforeShaderWrite(address, 16, (address, 16)));
            Assert.True(window.HasSaved(address, 16));
        }
        return window;
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void DrawRetiresDepthAndOnlyWritableStencilOperands(bool deferred, bool depthWrite, bool stencilClear)
    {
        const ulong depth = RecordingCommandStreamHost.MemoryBase;
        const ulong stencil = depth + 0x20000;
        var banks = Banks();
        banks.Context.DepthTarget = RegisterWords.Depth(depth, 64, 64, stencilBase: stencil, depthWrite: depthWrite)
            with { RenderControl = stencilClear ? 2u : 0u };
        var window = SaveOperands(depth, stencil);

        if (deferred)
        {
            Assert.False(_executor.PrepareDeferredTargetWrites(banks, depth));
            if (stencilClear) Assert.False(_executor.PrepareDeferredTargetWrites(banks, stencil));
            Assert.True(window.HasSaved(depth, 16));
            Assert.True(window.HasSaved(stencil, 16));
            Assert.True(_executor.PrepareDeferredTargetWrites(banks, stencilClear ? stencil + 0x20000 : stencil));
        }
        else
        {
            _executor.DrawAuto(1, banks, Auto(3));
            Assert.True(_pending.TryGetPending(depth, 16, out var sequence));
            Assert.Equal(Assert.Single(_sink.Draws).Sequence, sequence);
            Assert.Equal(stencilClear, _pending.TryGetPending(stencil, 16, out var stencilSequence));
            if (stencilClear) Assert.Equal(sequence, stencilSequence);
        }

        Assert.False(window.HasSaved(depth, 16));
        Assert.Equal(!stencilClear, window.HasSaved(stencil, 16));
    }

    [Fact]
    public void ChangingOnlyStencilClearInvalidatesTheCachedWriteDecision()
    {
        const ulong depth = RecordingCommandStreamHost.MemoryBase;
        const ulong stencil = depth + 0x20000;
        var banks = Banks();
        foreach (var clear in new[] { false, true, false })
        {
            banks.Context.DepthTarget = RegisterWords.Depth(depth, 64, 64, stencilBase: stencil)
                with { RenderControl = clear ? 2u : 0u };
            banks.MarkWritten(1u << (int)RegisterStamp.DepthTargets);
            var window = SaveOperands(stencil);
            Assert.Equal(!clear, _executor.PrepareDeferredTargetWrites(banks, stencil));
            _executor.DrawAuto(1, banks, Auto(3));
            Assert.Equal(!clear, window.HasSaved(stencil, 16));
            Assert.Equal(clear, _pending.TryGetPending(stencil, 16, out _));
            _pending.Release(_sink.Draws[^1].Sequence);
        }
    }

    [Fact]
    public void ReplacingOrDecliningDeferredTargetsPreservesOnlyTheWritesAlreadyIssued()
    {
        const ulong first = RecordingCommandStreamHost.MemoryBase + 0x20000;
        const ulong second = first + 0x20000;
        const ulong quiet = first - 0x10000;
        var banks = Banks();
        var window = SaveOperands(quiet);
        void SetTarget(ulong address)
        {
            banks.Context.ColorTargets[0] = RegisterWords.Color(address, 64, 64);
            banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        }

        SetTarget(first);
        Assert.True(_executor.PrepareDeferredTargetWrites(banks));
        SetTarget(second);
        Assert.False(_executor.PrepareDeferredTargetWrites(banks, second));
        window.Fetch(first, 16);
        window.Fetch(second, 16);
        Assert.False(window.Overlaps(first, 16));
        Assert.True(window.Overlaps(second, 16));
        Assert.True(window.HasSaved(quiet, 16));

        Assert.True(_executor.PrepareDeferredTargetWrites(banks));
        Assert.False(window.Overlaps(second, 16));
        window.Clear();
        window.Fetch(first, 16);
        window.Fetch(second, 16);
        Assert.True(window.Overlaps(first, 16));
        Assert.True(window.Overlaps(second, 16));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    public void DeferredTargetRetainsItsOwnOperandAndInvalidatesAnotherWriterAtThePageEdge(int prefix)
    {
        const ulong target = RecordingCommandStreamHost.MemoryBase + 0x40000;
        var address = target - (uint)prefix;
        var banks = Banks();
        banks.Context.ColorTargets[0] = RegisterWords.Color(target, 64, 64);
        banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        var window = new IndirectArgumentWindow(new RecordingCommandStreamHost());
        _executor.IndirectArguments = window;
        window.Fetch(address, 16);
        window.Executing = (address, 16);
        Assert.True(_executor.PrepareDeferredTargetWrites(banks));
        Assert.True(window.HasSaved(address, 16));
        window.Executing = default;
        Assert.True(_executor.PrepareDeferredTargetWrites(banks));
        Assert.False(window.Overlaps(address, 16));
    }

    [Fact]
    public void ReadOnlyDepthBindThatLoadsAnHtileClearRetiresTheDepthOperand()
    {
        const ulong depth = RecordingCommandStreamHost.MemoryBase;
        var banks = Banks();
        var words = RegisterWords.Depth(depth, 64, 64, depthWrite: false);
        banks.Context.DepthTarget = words with { ZInfo = words.ZInfo | (1u << 29), HtileBase = depth + 0x20000 };
        _host.DepthMetadataClear = true;
        var window = SaveOperands(depth);

        Assert.False(_executor.PrepareDeferredTargetWrites(banks, depth));
        Assert.True(window.HasSaved(depth, 16));
        _executor.DrawAuto(1, banks, Auto(3));
        var record = Assert.Single(_sink.Draws);
        Assert.True(_pending.TryGetPending(depth, 16, out var sequence));
        Assert.Equal(record.Sequence, sequence);
        Assert.False(window.HasSaved(depth, 16));

        new RenderRecorder(_host, _pipelines, strictDrawResources: true, _pending).Record(record);
        Assert.False(Assert.Single(_host.DynamicStates).DepthWriteEnabled);
        Assert.True(Assert.Single(_host.BegunRenderings).DepthStencilAttachment.DepthClear);
    }

    [Fact]
    public void ADeviceAddressProgramMarksOnlyItsWrittenRanges()
    {
        var program = Program(ShaderStageKind.Vertex, usesDeviceAddresses: true);
        var snapshot = new ResourceSnapshot
        {
            DeviceAddressRanges =
            [
                new DeviceAddressRange(1, 0x7_1234_5000, 0x1000, Planned: true, Written: true),
                new DeviceAddressRange(2, 0x7_2000_0000, 0x1000, Planned: true, Written: false),
            ],
        };
        _pipelines.Graphics = Programs(vertexStage: new ShaderStageResources(program, snapshot));
        _executor.DrawAuto(3, Banks(), Auto(3));

        Assert.True(_pending.TryGetPending(0x7_1234_5678, 4, out var sequence));
        Assert.Equal(Assert.Single(_sink.Draws).Sequence, sequence);
        Assert.False(_pending.TryGetPending(0x7_2000_0000, 4, out _));
        Assert.False(_pending.TryGetPending(0x7_FFFF_0000, 4, out _));
    }

    // The call records of a program place its stores once it is recorded. Those through descriptors it finds at run time are placed by a report of the GPU.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnIndirectDrawCanSkipZeroCountsOnlyAfterPendingStoresLand(bool reported)
    {
        Assert.False(_executor.DrawsNothing(WrittenBuffer));
        _host.GpuWrittenRanges = false;
        Assert.True(_executor.DrawsNothing(WrittenBuffer));

        _pipelines.Compute = ComputeProgram(Stage(reported
            ? new ShaderProgramInfo { Stage = ShaderStageKind.Compute, UsesDeviceAddresses = true, WritesDeviceAddresses = true }
            : new ShaderProgramInfo { Stage = ShaderStageKind.Compute, CallRecordCallees = [new([], [new(0, Written: true)], 16)] }));
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);
        Assert.True(_pending.HasUnplaced);
        Assert.False(_executor.DrawsNothing(WrittenBuffer));
        _host.HasUnreportedStores = reported;
        _pending.Release(Assert.Single(_sink.Dispatches).Sequence);
        Assert.False(_pending.HasUnplaced);
        Assert.Equal(!reported, _executor.DrawsNothing(WrittenBuffer));
        _host.HasUnreportedStores = false;
        Assert.True(_executor.DrawsNothing(WrittenBuffer));
        Assert.True(_host.GuestMemory.TryWrite(WrittenBuffer, [3, 0, 0, 0, 1, 0, 0, 0]));
        Assert.False(_executor.DrawsNothing(WrittenBuffer));
    }

    [Fact]
    public void ADispatchMarksItsWrittenBufferAndADispatchWithoutAProgramMarksNothing()
    {
        _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute, buffers: [Written]), buffers: [BufferDescriptor(WrittenBuffer, 4, 16)]));
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);
        Assert.True(_pending.TryGetPending(WrittenBuffer, 0x40, out var sequence));
        Assert.Equal(Assert.Single(_sink.Dispatches).Sequence, sequence);

        var banks = Banks();
        banks.Shader.Compute.Address = 0;
        _executor.Dispatch(2, banks, 1, 1, 1, 0x41);
        Assert.Equal(2, _sink.Dispatches.Count);
        Assert.Equal(2, _sink.Dispatches[1].Sequence);
        Assert.False(_pending.TryGetPending(WrittenBuffer + 0x40, 4, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StorageImageWritesUseTheFrontendFootprintAndPreserveItsGuestAddress(bool dispatch)
    {
        const ulong address = 0x170008000;
        var words = RegisterWords.Texture(address, GuestPixelFormat.Bits11_11_10Float, 256, 256, tile: GuestTileMode.RenderTarget);
        var original = words.ToArray();
        var shape = new ShaderImageShape(false, false, false, true, false, TextureNumericClass.Float);
        var aligned = RegisterWords.Texture(address + 0x8000, GuestPixelFormat.Bits11_11_10Float, 256, 256, tile: GuestTileMode.RenderTarget);
        var resolution = ImageRequestBuilders.Texture(aligned, shape);
        var request = resolution.Request;
        request.Description.Data = request.Description.Data with { Address = address };
        var frontend = new TextureFrontend(resolution with { Request = request });
        var image = new ImageResource
        {
            ResourceClass = SharpEmu.ShaderCompiler.Resources.ImageResourceClass.Storage,
            NumericClass = ImageNumericClass.Float,
            Dimension = ImageDimension.Dim2D,
            Written = true,
        };
        var program = new ShaderProgramInfo
        {
            Stage = dispatch ? ShaderStageKind.Compute : ShaderStageKind.Pixel,
            Frontend = frontend,
            Images = [new ImageResourceInfo(SharpEmu.Libs.Gpu.Rendering.ImageResourceClass.Storage, true)],
            Resources = new SpecializedResourceInfo { Info = new ShaderResourceInfo { Images = [image] } },
        };
        var stage = new ShaderStageResources(program, new ResourceSnapshot { Images = [words] });
        if (dispatch)
        {
            _pipelines.Compute = ComputeProgram(stage);
            _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);
        }
        else
        {
            _pipelines.Graphics = Programs(pixelStage: stage);
            _executor.DrawAuto(1, Banks(), Auto(3));
        }

        Assert.Equal(1, frontend.Resolutions);
        Assert.True(_pending.TryGetPending(address, request.Description.Data.Size, out var sequence));
        Assert.Equal(1, sequence);
        Assert.False(_pending.TryGetPending(address - 1, 1, out _));
        Assert.False(_pending.TryGetPending(address + request.Description.Data.Size, 1, out _));
        Assert.Equal(original, words);
    }

    [Fact]
    public void TheInThreadRecorderLeavesNothingPendingBehindADraw()
    {
        var host = new RecordingRenderHost();
        var pipelines = new FakePipelineProvider
        {
            Graphics = Programs(pixelStage: Stage(Program(ShaderStageKind.Pixel, buffers: [Written]), buffers: [BufferDescriptor(WrittenBuffer, 4, 16)])),
        };
        var executor = new RenderExecutor(host, pipelines);
        executor.DrawAuto(1, Banks(), Auto(3));

        Assert.False(executor.PendingWrites.TryGetPending(WrittenBuffer, 4, out _));
        Assert.Equal(1, executor.PendingWrites.Released);
    }
}
