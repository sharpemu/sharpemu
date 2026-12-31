// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Reflection;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using Silk.NET.Vulkan;
using Xunit;
using Guest = SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;
using static SharpEmu.Libs.Tests.Gpu.Rendering.RenderExecutorFixtures;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

// Draw entry points over a recording host: skips, topology, indices, offsets, vertex ranges and emission.
[Collection(SchedulingStateCollection.Name)]
public sealed class RenderExecutorDrawTests : IDisposable
{
    private readonly RecordingRenderHost _host = new();
    private readonly FakePipelineProvider _pipelines = new();
    private readonly RenderExecutor _executor;
    private readonly FatalScope _fatal = new();

    public RenderExecutorDrawTests() => _executor = new RenderExecutor(_host, _pipelines);

    public void Dispose() => _fatal.Dispose();

    [Theory]
    [InlineData(0x800000)] // Same builder cache slot as the volume.
    [InlineData(0x801000)] // The volume stays cached.
    public void CountsRealExclusiveColorRequestsWhetherTheBuilderMemoHitsOrMisses(uint offset)
    {
        var banks = Banks();
        var slots = banks.ColorTargetsForWrite;
        slots[0] = RegisterWords.Color(ColorBase, 64, 64, GuestTileMode.RenderTarget, dimension: 2, depth: 7, sliceMax: 8);
        slots[1] = RegisterWords.Color(ColorBase + offset, 64, 64);
        banks.Context.RenderTargetMask = 0xFF;
        var counter = typeof(ImageRequestBuilders).GetField("_normalizedSliceRanges", BindingFlags.NonPublic | BindingFlags.Static)!;
        var expected = (long)counter.GetValue(null)!;
        Assert.True(_executor.DrawHasTargets(banks));
        Assert.Equal(++expected, (long)counter.GetValue(null)!);

        banks.MarkWritten(1u << (int)RegisterStamp.ShaderPrograms);
        Assert.True(_executor.DrawHasTargets(banks));
        if (RenderTrace.Enabled) expected++;
        Assert.Equal(expected, (long)counter.GetValue(null)!);

        slots[1] = RegisterWords.Color(ColorBase + offset, 32, 32);
        banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        Assert.True(_executor.DrawHasTargets(banks));
        Assert.Equal(++expected, (long)counter.GetValue(null)!);

        slots[0] = RegisterWords.Color(ColorBase, 64, 64, GuestTileMode.RenderTarget, dimension: 2, depth: 7, sliceMax: 7);
        banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        Assert.True(_executor.DrawHasTargets(banks));
        Assert.Equal(expected, (long)counter.GetValue(null)!);

        // The range is exclusive, but a linear mip chain is rejected after decoding the range.
        var rejected = RegisterWords.Color(ColorBase, 64, 64, GuestTileMode.Linear, dimension: 2, depth: 7, sliceMax: 8, maxMip: 1);
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.ColorTarget(rejected, 0xF, 0, false));
        Assert.Equal(expected, (long)counter.GetValue(null)!);
    }

    private void AssertOrder(params string[] prefixes)
    {
        var last = -1;
        foreach (var prefix in prefixes)
        {
            var index = _host.Calls.FindIndex(last + 1, c => c.StartsWith(prefix, StringComparison.Ordinal));
            Assert.True(index >= 0, $"missing '{prefix}' after index {last} in: {string.Join(" | ", _host.Calls)}");
            last = index;
        }
    }

    [Fact]
    public void DrawUsesSnapshotOcclusionControlAfterLiveRegistersChange()
    {
        var banks = Banks();
        banks.Context.DepthCountControl = 0x100;
        var snapshot = banks.Snapshot();
        banks.PrepareContextWrite();
        banks.Context.DepthCountControl = 1;
        banks.MarkWritten(RegisterStamps.ContextBits);

        _executor.DrawAuto(1, snapshot, Auto(3));
        _executor.DrawAuto(2, banks, Auto(3));

        Assert.Equal(new uint[] { 0x100, 1 }, _host.DynamicStates.Select(state => state.DepthCountControl));
    }

    [Fact]
    public void IndexedDraw_RecordsTheFullSequenceInOrder()
    {
        _pipelines.Graphics = Programs(vertexBuffers: [new VertexInputBuffer(VertexBase, 16, 4)]);
        _executor.DrawIndexed(7, Banks(), Indexed(6, instances: 2, baseVertex: 3));

        AssertOrder(
            "pending",
            "debug DrawIndex 7 6 0 1 2",
            "find_image 100000000 ColorTarget",
            "bind_target 1",
            "prepare_bindings Vertex -> 1",
            "prepare_bindings Pixel -> 2",
            "bind_resources 1",
            "bind_resources 2",
            "obtain 100400000 40 written=False -> 100:0",
            "obtain 100500000 C written=False",
            "acquire_color 0 100000000 image=1",
            "debug DrawIndex 7 100 6 0 2 0",
            "bind_vertex 100:0",
            "commit Graphics A1 [1,2]",
            "bind_index",
            "dynamic_state",
            "begin_rendering 64x64x1 colors=1 samples=1",
            "bind_pipeline Graphics A1",
            "draw_indexed 6 2 0 3 0",
            "reset_bindings");
        Assert.Single(_pipelines.PipelineRequests);
        Assert.Equal((PrimitiveTopology.TriangleList, false, true), _pipelines.PipelineRequests[0]);
        Assert.DoesNotContain("end_rendering", _host.Calls);
        Assert.DoesNotContain("prepare_device_addresses", _host.Calls);
        Assert.Contains("create_graphics_pipeline colors=1 depth=False topology=TriangleList restart=False", _pipelines.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADrawRepeatingThePreviousTargetsInItsScopeKeepsTheirAcquisitions(bool markWritten)
    {
        _pipelines.Graphics = Programs(vertexBuffers: [new VertexInputBuffer(VertexBase, 16, 4)]);
        _host.Scope = new DrawScopeToken(1, 1, 1);
        var banks = Banks();
        _executor.DrawIndexed(7, banks, Indexed(6));
        _host.Calls.Clear();
        if (markWritten)
            banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        _executor.DrawIndexed(8, banks, Indexed(6));

        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("find_image", StringComparison.Ordinal) || call.StartsWith("acquire_color", StringComparison.Ordinal));
        AssertOrder("bind_target 1", "prepare_bindings Vertex", "commit Graphics", "begin_rendering", "draw_indexed 6 1 0 0 0");
    }

    [Fact]
    public void DrawsOfOneScopeKeepTheirOwnTargetsWhenOneBetweenThemDropsATarget()
    {
        static GraphicsPrograms Exporting(uint masks) =>
            Programs(pixelStage: Stage(new ShaderProgramInfo { Stage = ShaderStageKind.Pixel, PixelColorExportMasks = masks }));
        _host.Scope = new DrawScopeToken(1, 1, 1);
        var banks = Banks(withDepth: true);
        banks.Context.ColorTargets[1] = RegisterWords.Color(SecondColorBase, 64, 64);
        banks.Context.RenderTargetMask = 0xFF;
        banks.Context.ShaderInterface.ColorShaderMask = 0xFF;
        foreach (var masks in (uint[])[0xFF, 0xFF, 0xF0, 0xFF, 0xFF, 0x0F, 0x0F, 0xFF])
        {
            _pipelines.Graphics = Exporting(masks);
            _executor.DrawIndexed(7, banks, Indexed(6));
        }

        var both = _host.BegunRenderings[0];
        Assert.Equal(2u, both.ColorAttachmentCount);
        Assert.NotEqual(both.ColorAttachments[0].View.Handle, both.ColorAttachments[1].View.Handle);
        foreach (var index in (int[])[1, 3, 4, 7]) Assert.Equal(both, _host.BegunRenderings[index]);
        Assert.Equal((1u, both.ColorAttachments[1].View.Handle), (_host.BegunRenderings[2].ColorAttachmentCount, _host.BegunRenderings[2].ColorAttachments[0].View.Handle));
        foreach (var index in (int[])[5, 6])
            Assert.Equal((1u, both.ColorAttachments[0].View.Handle), (_host.BegunRenderings[index].ColorAttachmentCount, _host.BegunRenderings[index].ColorAttachments[0].View.Handle));
        Assert.Equal(3, _host.Calls.Count(static call => call.StartsWith("find_image", StringComparison.Ordinal)));
        Assert.Equal(8, _host.Calls.Count(static call => call.StartsWith("bind_target 2", StringComparison.Ordinal)));
    }

    [Fact]
    public void DroppingTheOnlyColorRestoresTheFullDepthView()
    {
        _host.Scope = new DrawScopeToken(1, 1, 1);
        var banks = Banks(withDepth: true);
        banks.Context.DepthTarget = banks.Context.DepthTarget with { DepthView = 1u << 13 };
        foreach (var mask in (uint[])[0xF, 0])
        {
            _pipelines.Graphics = Programs(pixelStage: Stage(new ShaderProgramInfo { Stage = ShaderStageKind.Pixel, PixelColorExportMasks = mask }));
            _executor.DrawIndexed(7, banks, Indexed(6));
        }

        Assert.Equal((1u, 1u), (_host.BegunRenderings[0].ColorAttachmentCount, _host.BegunRenderings[0].Layers));
        Assert.Equal((0u, 2u), (_host.BegunRenderings[1].ColorAttachmentCount, _host.BegunRenderings[1].Layers));
    }

    [Fact]
    public void ADrawAcquiresItsTargetsAgainOnceTheScopeOrTheTargetChanges()
    {
        _pipelines.Graphics = Programs(vertexBuffers: [new VertexInputBuffer(VertexBase, 16, 4)]);
        _host.Scope = new DrawScopeToken(1, 1, 1);
        var banks = Banks();
        _executor.DrawIndexed(7, banks, Indexed(6));
        _host.Scope = new DrawScopeToken(2, 1, 1);
        _host.Calls.Clear();
        _executor.DrawIndexed(8, banks, Indexed(6));
        Assert.Contains(_host.Calls, call => call.StartsWith("find_image", StringComparison.Ordinal));
        Assert.Contains(_host.Calls, call => call.StartsWith("acquire_color", StringComparison.Ordinal));

        _host.Calls.Clear();
        banks.Context.ColorTargets[0] = RegisterWords.Color(SecondColorBase, 64, 64);
        banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        _executor.DrawIndexed(9, banks, Indexed(6));
        Assert.Contains("acquire_color 0 100100000 image=2", _host.Calls);
    }

    [Fact]
    public void ADrawAfterATwoTargetDrawBindsOnlyItsOwnTarget()
    {
        _pipelines.Graphics = Programs(vertexBuffers: [new VertexInputBuffer(VertexBase, 16, 4)]);
        var banks = Banks();
        banks.Context.ColorTargets[1] = RegisterWords.Color(SecondColorBase, 64, 64);
        banks.Context.RenderTargetMask = 0xFF;
        banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        _executor.DrawIndexed(7, banks, Indexed(6));
        Assert.Equal(2, _host.Calls.Count(call => call.StartsWith("acquire_color", StringComparison.Ordinal)));
        Assert.Contains("begin_rendering 64x64x1 colors=2 samples=1", _host.Calls);

        _host.Calls.Clear();
        banks.Context.RenderTargetMask = 0xF;
        banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        _executor.DrawIndexed(8, banks, Indexed(6));

        Assert.Single(_host.Calls, call => call.StartsWith("acquire_color", StringComparison.Ordinal));
        Assert.Contains("begin_rendering 64x64x1 colors=1 samples=1", _host.Calls);
    }

    private const ulong IndirectArguments = RecordingRenderHost.MemoryBase + 0x60_0000;

    // A GPU-culled automatic draw of a mesh program reads its counts on the GPU; without the
    // indirect mesh command it reads them here and draws from them.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AutoIndirectMeshDrawReadsItsArgumentsOnTheGpu(bool gpuIndirect)
    {
        _host.SupportsIndirectMeshDraw = gpuIndirect;
        _pipelines.MeshShadersSupported = true;
        _pipelines.Graphics = new GraphicsPrograms
        {
            Vertex = new ShaderProgram(0x11), Pixel = new ShaderProgram(0x22),
            VertexInput = new VertexInputInfo { Stage = Stage(Program(ShaderStageKind.Mesh)) },
            PixelInput = new PixelInputInfo { Stage = Stage(Program(ShaderStageKind.Pixel)) },
            MeshInput = new MeshDrawConfiguration
            {
                Geometry = new GuestGeometryConfiguration { InputPrimitiveCountPerWorkgroup = 1, InputPointList = true },
                Execution = new MeshExecutionLimits
                {
                    MaxGroupCountX = 65535, MaxGroupCountY = 65535, MaxGroupTotalCount = 65535,
                },
            },
        };
        MeshDrawParameters? parameters = null;
        _host.PreparationFailure = stage =>
        {
            if (stage.Program?.Stage == ShaderStageKind.Mesh) parameters = stage.MeshDraw;
            return null;
        };
        var banks = Banks(primitiveType: 1, withDepth: true);
        banks.Context.ShaderStages = 0x2030u;
        WriteIndirectArguments(6, 2, 4, 5);

        _executor.DrawAuto(1, banks, Auto(0, source: DrawOffsetSource.IndirectArguments) with { IndirectArgumentsAddress = IndirectArguments });

        if (gpuIndirect)
        {
            Assert.Equal(0, _host.GuestReads);
            var request = _host.IndirectMeshRequest!.Value;
            Assert.True(request.Automatic);
            Assert.Equal((IndirectArguments, true, 1u), (request.ArgumentsAddress, request.PointList, request.PrimitivesPerGroup));
            Assert.Equal(new MeshDrawParameters(0, 0, 0, uint.MaxValue, 0x9000), parameters);
            AssertOrder("preparation_begin", "acquire_indirect_mesh", "prepare_bindings",
                "prepare_indirect_mesh", "draw_indirect_mesh", "dispose_indirect_mesh", "preparation_end");
            return;
        }

        Assert.Null(_host.IndirectMeshRequest);
        Assert.Equal(new MeshDrawParameters(6, 4, 5, 0, 0), parameters);
        AssertOrder("preparation_begin", "prepare_bindings", "draw_mesh 6 2 1", "preparation_end");
    }

    private void WriteIndirectArguments(params uint[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (var i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        }

        _host.WriteGuest(IndirectArguments, bytes);
    }

    [Fact]
    public void IndirectIndexedDraw_LetsTheGpuReadTheArguments()
    {
        _pipelines.Graphics = Programs(vertexBuffers: [new VertexInputBuffer(VertexBase, 16, 4)]);
        var arguments = Indexed(40, source: DrawOffsetSource.IndirectArguments) with { IndirectArgumentsAddress = IndirectArguments };
        _executor.DrawIndexed(7, Banks(), arguments);

        AssertOrder(
            "obtain 100500000 50 written=False",
            "obtain 100600000 14 written=False",
            "begin_rendering",
            "bind_pipeline Graphics A1",
            "draw_indexed_indirect",
            "reset_bindings");
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("draw_indexed ", StringComparison.Ordinal));
    }

    // A declared index buffer up to the GPU path's bound is bound whole; a larger one reads its arguments on the CPU.
    [Theory]
    [InlineData(0x2A0_0000u, true)]
    [InlineData(0x800_0001u, false)]
    public void IndirectIndexedDraw_BindsADeclaredIndexBufferUpToTheBound(uint indexCount, bool gpu)
    {
        WriteIndirectArguments(6, 2, 4, 3, 1);
        _pipelines.Graphics = Programs(vertexBuffers: [new VertexInputBuffer(VertexBase, 16, 4)]);
        var arguments = Indexed(indexCount, source: DrawOffsetSource.IndirectArguments) with { IndirectArgumentsAddress = IndirectArguments };
        _executor.DrawIndexed(7, Banks(), arguments);

        Assert.Equal(gpu, _host.Calls.Any(c => c.StartsWith("draw_indexed_indirect", StringComparison.Ordinal)));
    }

    // A GPU-culled automatic draw reads its four arguments on the GPU, so nothing here waits for the culling pass. So does a
    // triangle strip whose state cannot make it a metadata clear quad (RenderExecutorAdaptationTests).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndirectAutoDraw_LetsTheGpuReadTheArguments(bool strip)
    {
        WriteIndirectArguments(6, 2, 4, 3);
        var arguments = Auto(0, source: DrawOffsetSource.IndirectArguments) with { IndirectArgumentsAddress = IndirectArguments };
        _executor.DrawAuto(7, strip ? Banks(PrimitiveTriangleStrip) : Banks(), arguments);

        Assert.Equal(0, _host.GuestReads);
        AssertOrder(
            "obtain 100600000 10 written=False",
            "begin_rendering",
            "bind_pipeline Graphics A1",
            "draw_indirect",
            "reset_bindings");
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("draw ", StringComparison.Ordinal));
    }

    [Fact]
    public void IndirectIndexedStrip_ReadsTheArgumentsOnTheCpu()
    {
        WriteIndirectArguments(6, 2, 4, 3, 1);
        var arguments = Indexed(40, source: DrawOffsetSource.IndirectArguments) with { IndirectArgumentsAddress = IndirectArguments };
        _executor.DrawIndexed(7, Banks(PrimitiveTriangleStrip), arguments);

        AssertOrder("obtain 100500008 C written=False", "draw_indexed 6 2 0 3 1", "reset_bindings");
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("draw_indexed_indirect", StringComparison.Ordinal));
    }

    // An index buffer over the GPU path's bound reads its arguments on the CPU; they get the GPU guard's clamps.
    // Ghost of Yotei: fill or torn records drew 2172748161 or 16579847 instances and hung the GPU.
    [Theory]
    [InlineData(0x81818181u, 0x81818181u, 0u)]
    [InlineData(6912u, 0x00FCFD07u, 0u)]
    [InlineData(6u, 2u, 0x1000_0000u)]
    public void IndirectIndexedDrawReadOnTheCpu_GetsTheGuardClamps(uint indexCount, uint instances, uint firstIndex)
    {
        WriteIndirectArguments(indexCount, instances, firstIndex, 0, 0);
        var arguments = Indexed(0x1000_0000, source: DrawOffsetSource.IndirectArguments) with { IndirectArgumentsAddress = IndirectArguments };

        _executor.DrawIndexed(7, Banks(), arguments);

        Assert.Equal(1, _host.GuestReads);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("draw_indexed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void UnmappedIndexRange_SkipsTheDraw(bool indirect, bool cpuArguments)
    {
        var arguments = Indexed(40, source: indirect ? DrawOffsetSource.IndirectArguments : DrawOffsetSource.Packet) with
        {
            IndirectArgumentsAddress = indirect ? IndirectArguments : 0,
        };
        if (cpuArguments) WriteIndirectArguments(6, 2, 4, 3, 1);
        var firstIndexAddress = IndexBase + (cpuArguments ? 8ul : 0);
        _host.ClampOverride = (address, size) => address == firstIndexAddress ? 0 : size;

        _executor.DrawIndexed(7, cpuArguments ? Banks(PrimitiveTriangleStrip) : Banks(), arguments);

        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("draw_indexed", StringComparison.Ordinal));
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith($"obtain {firstIndexAddress:X} ", StringComparison.Ordinal));
        Assert.Empty(_pipelines.PipelineRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartiallyMappedIndexRange_ClampsToCompleteIndices(bool cpuArguments)
    {
        var arguments = Indexed(40, source: cpuArguments ? DrawOffsetSource.IndirectArguments : DrawOffsetSource.Packet) with
        {
            IndirectArgumentsAddress = cpuArguments ? IndirectArguments : 0,
        };
        if (cpuArguments) WriteIndirectArguments(6, 2, 4, 3, 1);
        var firstIndexAddress = IndexBase + (cpuArguments ? 8ul : 0);
        _host.ClampOverride = (address, size) => address == firstIndexAddress ? Math.Min(size, 7ul) : size;

        _executor.DrawIndexed(7, cpuArguments ? Banks(PrimitiveTriangleStrip) : Banks(), arguments);

        AssertOrder($"obtain {firstIndexAddress:X} 6 written=False",
            cpuArguments ? "draw_indexed 3 2 0 3 1" : "draw_indexed 3 1 0 0 0", "reset_bindings");
    }

    [Fact]
    public void TargetlessIndirectDraw_ChecksTheCpuSelectedIndexRange()
    {
        var banks = Banks();
        banks.Context.RenderTargetMask = 0;
        banks.Context.ColorTargets[0] = default;
        banks.Context.ShaderInterface.DepthShaderControl = new DepthShaderControlRegisters { KillEnable = true };
        var arguments = Indexed(40, source: DrawOffsetSource.IndirectArguments) with { IndirectArgumentsAddress = IndirectArguments };
        WriteIndirectArguments(6, 2, 4, 3, 1);
        _host.ClampOverride = (address, size) => address == IndexBase ? 0 : size;

        _executor.DrawIndexed(7, banks, arguments);

        AssertOrder("obtain 100500008 C written=False", "draw_indexed 6 2 0 3 1", "reset_bindings");
        Assert.Equal(1, _host.GuestReads);
    }

    [Fact]
    public void PartiallyMappedGpuIndirectIndexRange_UsesTheMappedGuardBound()
    {
        _host.GuardsIndirectArguments = true;
        _host.ClampOverride = (address, size) => address == IndexBase ? Math.Min(size, 12ul) : size;
        var arguments = Indexed(40, source: DrawOffsetSource.IndirectArguments) with { IndirectArgumentsAddress = IndirectArguments };

        _executor.DrawIndexed(7, Banks(), arguments);

        AssertOrder("obtain 100500000 C written=False", "guard_indexed bound=6 ",
            "draw_indexed_indirect", "reset_bindings");
        Assert.Equal(0, _host.GuestReads);
    }

    // Index bytes [IndexBase + mappedStart, IndexBase + mappedEnd) are mapped, the rest of the index range is not.
    private void MapIndices(ulong mappedStart, ulong mappedEnd) =>
        _host.ClampOverride = (address, size) => address < IndexBase || address >= IndexBase + 0x1000 ? size
            : address < IndexBase + mappedStart || address >= IndexBase + mappedEnd ? 0
            : Math.Min(size, IndexBase + mappedEnd - address);

    [Theory]
    [InlineData(4u, 2u)]
    [InlineData(6u, 0u)]
    public void PartiallyMappedGpuIndirectIndexRange_WithoutAGuardUsesTheMappedCapacity(uint firstIndex, uint count)
    {
        MapIndices(0, 12);
        WriteIndirectArguments(20, 2, firstIndex, 3, 1);
        var arguments = Indexed(40, source: DrawOffsetSource.IndirectArguments) with { IndirectArgumentsAddress = IndirectArguments };

        _executor.DrawIndexed(7, Banks(), arguments);

        Assert.Equal(1, _host.GuestReads);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("draw_indexed_indirect", StringComparison.Ordinal));
        if (count == 0)
            Assert.DoesNotContain(_host.Calls, call => call.StartsWith("draw_indexed ", StringComparison.Ordinal));
        else
            AssertOrder("obtain 100500008 4 written=False", $"draw_indexed {count} 2 0 3 1", "reset_bindings");
    }

    // Review5 #3: the binding's base is unmapped, but the record selects indices 10..15 in a span mapped past the gap. A
    // record the CPU knows (no GPU work wrote it) is read and draws its own window; one the window does not reach draws
    // nothing. The guard is not needed for either: the CPU draws the record's counts.
    [Theory]
    [InlineData(10u, 6u)]
    [InlineData(2u, 0u)]
    public void GpuIndirectRecordTheCpuKnows_DrawsItsMappedWindowPastAGap(uint firstIndex, uint drawn)
    {
        _host.GuardsIndirectArguments = true;
        _host.GpuWrittenRanges = false;
        MapIndices(16, 80);
        WriteIndirectArguments(6, 2, firstIndex, 3, 1);
        var arguments = Indexed(40, source: DrawOffsetSource.IndirectArguments) with { IndirectArgumentsAddress = IndirectArguments };

        _executor.DrawIndexed(7, Banks(), arguments);

        Assert.Equal(1, _host.GuestReads);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("guard_indexed", StringComparison.Ordinal));
        if (drawn == 0)
            Assert.DoesNotContain(_host.Calls, call => call.StartsWith("draw_indexed", StringComparison.Ordinal));
        else
            AssertOrder($"obtain {IndexBase + firstIndex * 2:X} C written=False", $"draw_indexed {drawn} 2 0 3 1", "reset_bindings");
    }

    // A record GPU work writes keeps the guard: with the base unmapped its bound is 0 and nothing is read on the CPU
    // (a window past the gap draws nothing; a known limitation of GPU-written records).
    [Fact]
    public void GpuIndirectRecordTheGpuWrites_KeepsTheGuardOverAnUnmappedBase()
    {
        _host.GuardsIndirectArguments = true;
        MapIndices(16, 80);
        var arguments = Indexed(40, source: DrawOffsetSource.IndirectArguments) with { IndirectArgumentsAddress = IndirectArguments };

        _executor.DrawIndexed(7, Banks(), arguments);

        Assert.Equal(0, _host.GuestReads);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("draw_indexed", StringComparison.Ordinal));
    }

    [Fact]
    public void AutoDraw_RecordsThePhasesAndTheVertexOffsets()
    {
        _executor.DrawAuto(3, Banks(), Auto(3, instances: 1, firstVertex: 5));

        AssertOrder(
            "debug DrawIndexAuto 3 3 0 5 1 0",
            "debug DrawIndexAuto 3 200 3 0 1 0",
            "debug DrawIndexAuto 3 300 3 0 1 0",
            "debug DrawIndexAuto 3 400 3 0 1 0",
            "begin_rendering",
            "debug DrawIndexAuto 3 500 3 0 1 0",
            "draw 3 1 5 0",
            "debug DrawIndexAuto 3 600 3 0 1 0",
            "debug DrawIndexAuto 3 700 3 0 1 0",
            "reset_bindings");
        Assert.Contains("bind_vertex ", _host.Calls);
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("bind_index", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0ul, false)]
    [InlineData(0x3000ul, false)]
    [InlineData(0ul, true)]
    [InlineData(0ul, true, 7u)]
    [InlineData(0ul, true, 8u)]
    [InlineData(0ul, false, 65535u, 0x2000u)]
    [InlineData(0ul, true, 65535u, 0x2000u)]
    public void MeshAutoDraw_RecordsMeshGroupsAndDrawParameters(ulong geometryAddress, bool triangleStrip,
        uint totalLimit = 65535, uint stages = 0x20)
    {
        var meshStage = Stage(Program(ShaderStageKind.Mesh));
        _pipelines.MeshShadersSupported = true;
        _pipelines.Graphics = new GraphicsPrograms
        {
            Vertex = new ShaderProgram(0x11),
            Pixel = new ShaderProgram(0x22),
            VertexInput = new VertexInputInfo { Stage = meshStage },
            MeshInput = new MeshDrawConfiguration
            {
                Geometry = new GuestGeometryConfiguration
                {
                    InputPrimitiveCountPerWorkgroup = 8,
                    InputTriangleStrip = triangleStrip,
                },
                Execution = new MeshExecutionLimits
                {
                    MaxGroupCountX = 65535,
                    MaxGroupCountY = 65535,
                    MaxGroupTotalCount = totalLimit,
                },
            },
            PixelInput = new PixelInputInfo { Stage = Stage(Program(ShaderStageKind.Pixel)) },
        };
        MeshDrawParameters? parameters = null;
        _host.PreparationFailure = stage =>
        {
            if (stage.Program?.Stage == ShaderStageKind.Mesh) parameters = stage.MeshDraw;
            return null;
        };
        var banks = Banks();
        banks.UserConfig.PrimitiveType = triangleStrip ? 6u : 4u;
        banks.Context.ShaderStages = stages;
        banks.Shader.Vertex.GeometryAddress = geometryAddress;

        if (totalLimit < (triangleStrip ? 8u : 4u))
        {
            // A draw over the device group limits is left out, as the GPU preparation leaves out an indirect one.
            _executor.DrawAuto(1, banks, Auto(30, instances: 2, firstVertex: 5));
            Assert.DoesNotContain(_host.Calls, call => call.StartsWith("draw_mesh", StringComparison.Ordinal));
            return;
        }
        _executor.DrawAuto(1, banks, Auto(30, instances: 2, firstVertex: 5));

        Assert.Contains("get_mesh_programs pixelActive=True", _pipelines.Calls);
        Assert.Contains(triangleStrip ? "draw_mesh 4 2 1" : "draw_mesh 2 2 1", _host.Calls);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("bind_vertex", StringComparison.Ordinal));
        Assert.Equal(new MeshDrawParameters(30, 5, 0, 0, 0), parameters);
        Assert.Equal(triangleStrip ? 6u : 4u, _pipelines.MeshPrimitiveType);
    }

    [Theory]
    [InlineData(0x20u, false)]
    [InlineData(0x2030u, false)]
    [InlineData(0x2030u, true)]
    [InlineData(0x2000u, false)]
    [InlineData(0x2000u, true)]
    [InlineData(0x00402000u, false)]
    [InlineData(0x2030u, false, true)]
    [InlineData(0x2030u, true, true)]
    [InlineData(0x2030u, false, true, true)]
    [InlineData(0x2030u, true, true, true)]
    [InlineData(0x2030u, false, true, true, true)]
    [InlineData(0x2030u, false, true, true, true, true)]
    [InlineData(0x2030u, false, true, false, false, true)]
    public void IndexedMeshDrawUploadsIndicesWithinPreparation(uint stages, bool strip, bool indirect = false,
        bool gpuIndirect = false, bool unbounded = false, bool restartBit = false)
    {
        _host.SupportsIndirectMeshDraw = gpuIndirect;
        _pipelines.MeshShadersSupported = true;
        _pipelines.Graphics = new GraphicsPrograms
        {
            Vertex = new ShaderProgram(0x11), Pixel = new ShaderProgram(0x22),
            VertexInput = new VertexInputInfo { Stage = Stage(Program(ShaderStageKind.Mesh)) },
            PixelInput = new PixelInputInfo { Stage = Stage(Program(ShaderStageKind.Pixel)) },
            MeshInput = new MeshDrawConfiguration
            {
                Geometry = new GuestGeometryConfiguration { InputPrimitiveCountPerWorkgroup = 1 },
                Execution = new MeshExecutionLimits
                {
                    MaxGroupCountX = 65535, MaxGroupCountY = 65535, MaxGroupTotalCount = 65535,
                },
            },
        };
        MeshDrawParameters? parameters = null;
        _host.PreparationFailure = stage =>
        {
            if (stage.Program?.Stage == ShaderStageKind.Mesh) parameters = stage.MeshDraw;
            return null;
        };
        var banks = Banks(withDepth: indirect);
        banks.Context.ShaderStages = stages;
        banks.UserConfig.PrimitiveType = strip ? 6u : 4u;
        // Restart has no effect on a list, so the enable bit must not change the path or the indices.
        if (restartBit) banks.UserConfig.PrimitiveResetControl = 1;
        _host.WriteGuest(IndexBase + (indirect ? 8ul : 0), [7, 0, 2, 0, 7, 0, 9, 0, 4, 0, 2, 0]);
        var arguments = Indexed(6, instances: 2, baseVertex: -1);
        if (indirect)
        {
            WriteIndirectArguments(6, 2, 4, unchecked((uint)-1), 5);
            arguments = Indexed(40, source: DrawOffsetSource.IndirectArguments) with
            {
                IndirectArgumentsAddress = IndirectArguments,
                UnboundedIndexBuffer = unbounded,
            };
        }
        _executor.DrawIndexed(1, banks, arguments);
        if (gpuIndirect && !strip)
        {
            Assert.Equal(0, _host.GuestReads);
            Assert.Null(_host.MeshIndices);
            Assert.Equal(new MeshDrawParameters(0, 0, 0, uint.MaxValue, 0x9000), parameters);
            Assert.Equal(40u, _host.IndirectMeshRequest!.Value.IndexCapacity);
            AssertOrder("preparation_begin", "acquire_indirect_mesh", "prepare_bindings",
                "prepare_indirect_mesh", "draw_indirect_mesh", "dispose_indirect_mesh", "preparation_end");
            return;
        }
        Assert.Null(_host.IndirectMeshRequest);
        Assert.Equal(strip ? new uint[] { 6, 1, 6, 1, 8, 6, 6, 8, 3, 8, 1, 3 }
            : [6, 1, 6, 8, 3, 1], _host.MeshIndices);
        Assert.Equal(new MeshDrawParameters(strip ? 12u : 6u, 0, indirect ? 5u : 0u, 4, 0x8000), parameters);
        AssertOrder("preparation_begin", "upload_mesh_indices", "prepare_bindings",
            strip ? "draw_mesh 4 2 1" : "draw_mesh 2 2 1", "preparation_end");
        Assert.Equal(4u, _pipelines.MeshPrimitiveType);
        Assert.Equal(indirect, _pipelines.MeshDepthBound);
        Assert.Contains("get_mesh_programs pixelActive=True", _pipelines.Calls);
        Assert.Equal(strip ? 6u : 4u, banks.UserConfig.PrimitiveType);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("bind_index", StringComparison.Ordinal));
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("draw_indexed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrimitiveGenerationWithHullStageRemainsRejectedWithMeshSupport(bool indexed)
    {
        _pipelines.MeshShadersSupported = true;
        var banks = Banks();
        banks.Context.ShaderStages = 0x2004;
        if (indexed) _executor.DrawIndexed(1, banks, Indexed(6));
        else _executor.DrawAuto(1, banks, Auto(6));
        Assert.Empty(_pipelines.Calls);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("draw", StringComparison.Ordinal));
        Assert.Null(_host.MeshIndices);
    }

    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(6u, 0u)]
    [InlineData(0u, 1u)]
    public void ZeroCountOrInstances_ReturnBeforeAnyResolution(uint count, uint instances)
    {
        _executor.DrawIndexed(1, Banks(), Indexed(count, instances));
        _executor.DrawAuto(1, Banks(), Auto(count, instances));

        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("find_image", StringComparison.Ordinal));
        Assert.DoesNotContain("reset_bindings", _host.Calls);
        Assert.Empty(_pipelines.Calls);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(6)]
    public void ColorMetadataModes_ConsumeTheDrawAndResetBindings(byte mode)
    {
        var banks = Banks();
        banks.Context.ColorControl.Mode = mode;
        _executor.DrawIndexed(1, banks, Indexed(3));
        _executor.DrawAuto(1, banks, Auto(3));

        Assert.Equal(2, _host.Calls.Count(c => c == "reset_bindings"));
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("find_image", StringComparison.Ordinal));
        Assert.True(RenderExecutor.ConsumesColorMetadataOperation(banks.Context));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    public void ColorMetadataModes_AcquireATargetWithAPendingFastClearOnlyForEliminateFastClear(byte mode, bool acquires)
    {
        var banks = Banks();
        var words = RegisterWords.Color(ColorBase, 64, 64, GuestTileMode.RenderTarget);
        banks.Context.ColorTargets[0] = words with { Info = words.Info | (1u << 13), CmaskAddress = ColorBase + 0x40_0000 };
        banks.Context.ColorControl.Mode = mode;
        _executor.DrawAuto(1, banks, Auto(3));

        Assert.Equal(acquires, _host.Calls.Contains("find_image 100000000 ColorTarget exact=False -> 1"));
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("draw", StringComparison.Ordinal));
        Assert.Contains("reset_bindings", _host.Calls);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(6)]
    public void ColorMetadataModes_DoNotResolveUnusedDepthStateBeforeTheDraw(byte mode)
    {
        var banks = Banks(withDepth: true);
        banks.Context.ColorControl.Mode = mode;
        banks.Context.DepthTarget = banks.Context.DepthTarget with { ZInfo = 2 };

        Assert.False(_executor.DrawHasTargets(banks));
        _executor.DrawIndexed(1, banks, Indexed(3));
        _executor.DrawAuto(1, banks, Auto(3));

        Assert.Equal(2, _host.Calls.Count(call => call == "reset_bindings"));
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("find_image", StringComparison.Ordinal));
        Assert.Empty(_pipelines.Calls);
    }

    [Fact]
    public void NormalDraws_StillRejectAnUnsupportedDepthFormat()
    {
        var banks = Banks(withDepth: true);
        banks.Context.DepthTarget = banks.Context.DepthTarget with { ZInfo = 2 };

        var exception = Assert.Throws<SchedulerFatalException>(() => _executor.DrawHasTargets(banks));

        Assert.Contains("zFormat=2 stencil=False", exception.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void OtherColorModes_AreNormalDraws(byte mode)
    {
        var context = new ContextRegisters { ColorControl = new ColorControlRegisters { Mode = mode } };
        Assert.False(RenderExecutor.ConsumesColorMetadataOperation(context));
    }

    [Fact]
    public void MissingVertexShader_SkipsWithoutResettingBindings()
    {
        var banks = Banks();
        banks.Shader.Vertex.ExportAddress = 0;
        _executor.DrawIndexed(1, banks, Indexed(3));

        Assert.DoesNotContain("reset_bindings", _host.Calls);
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("find_image", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Tessellation_UnavailableProgramsSkipWithoutDispatchOrPipelineCreation(bool indexed)
    {
        _host.SupportsTessellation = true;
        _pipelines.Graphics = new GraphicsPrograms { Available = false };
        var banks = Banks();
        banks.Context.ShaderStages = 0x0200210D;
        banks.Context.ShaderInterface.TessellationFactorParameter = 2u | (3u << 5);
        banks.Context.ShaderInterface.LocalHullConfiguration = 16u | (4u << 8) | (4u << 14);

        if (indexed) _executor.DrawIndexed(1, banks, Indexed(4));
        else _executor.DrawAuto(1, banks, Auto(4));

        Assert.Contains("reset_bindings", _host.Calls);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("dispatch", StringComparison.Ordinal));
        Assert.DoesNotContain(_pipelines.Calls, call => call.StartsWith("create_", StringComparison.Ordinal));
    }

    public static TheoryData<string, Action<RegisterBanks>> UnsupportedGeometryStages => new()
    {
        { "stage mask", banks => banks.Context.ShaderStages = 0x1 },
        { "geometry shader outside the primitive path", banks => banks.Shader.Vertex.GeometryAddress = 0x3000 },
        { "subgroup control", banks => banks.Context.ShaderInterface.PrimitiveShaderSubgroupControl = 2 },
        { "max vertices out", banks => banks.Context.ShaderInterface.GeometryMaxVerticesOut = 4 },
        { "output primitive", banks => banks.Context.ShaderInterface.GeometryOutputPrimitiveType = 5 },
        { "max output per subgroup", banks => banks.Context.ShaderInterface.MaxOutputPerSubgroup = 0x41 },
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Tessellation_UnsupportedHostSkipsWithoutPreparingResources(bool indexed)
    {
        var banks = Banks();
        banks.Context.ShaderStages = 0x0200210D;
        banks.Context.ShaderInterface.TessellationFactorParameter = 2u | (3u << 5);
        banks.Context.ShaderInterface.LocalHullConfiguration = 1u | (4u << 8) | (4u << 14);

        if (indexed) _executor.DrawIndexed(1, banks, Indexed(4));
        else _executor.DrawAuto(1, banks, Auto(4));

        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("find_image", StringComparison.Ordinal));
        Assert.Empty(_pipelines.Calls);
    }

    [Theory]
    [InlineData(2u | (1u << 2) | (3u << 5), 1u | (4u << 8) | (4u << 14))]
    [InlineData(2u | (3u << 5), 0u)]
    public void Tessellation_UnsupportedConfigurationSkipsWithoutPreparingResources(uint parameter, uint hullConfiguration)
    {
        _host.SupportsTessellation = true;
        var banks = Banks();
        banks.Context.ShaderStages = 0x0200210D;
        banks.Context.ShaderInterface.TessellationFactorParameter = parameter;
        banks.Context.ShaderInterface.LocalHullConfiguration = hullConfiguration;

        _executor.DrawIndexed(1, banks, Indexed(4));

        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("find_image", StringComparison.Ordinal));
        Assert.Empty(_pipelines.Calls);
    }

    [Theory]
    [MemberData(nameof(UnsupportedGeometryStages))]
    public void UnsupportedGeometryStage_SkipsTheDraw(string reason, Action<RegisterBanks> mutate)
    {
        var banks = Banks();
        mutate(banks);
        _executor.DrawIndexed(1, banks, Indexed(3));

        Assert.True(!_host.Calls.Exists(c => c.StartsWith("find_image", StringComparison.Ordinal)), reason);
        Assert.Empty(_pipelines.Calls);
    }

    [Theory]
    [InlineData(0x02002000u, 0u)]
    [InlineData(0x02002000u, 1u)]
    [InlineData(0x00002000u, 0u)]
    [InlineData(0x00002000u, 1u)]
    public void PrimitiveShaderVertexPath_WithDefaultGeometryStateDraws(uint stageMask, uint subgroupControl)
    {
        var banks = Banks();
        banks.Context.ShaderStages = stageMask;
        banks.Shader.Vertex.GeometryAddress = 0x3000;
        banks.Context.ShaderInterface.PrimitiveShaderSubgroupControl = subgroupControl;
        banks.Context.ShaderInterface.MaxOutputPerSubgroup = 0x40;
        _executor.DrawIndexed(1, banks, Indexed(3));

        Assert.Contains(_host.Calls, c => c.StartsWith("draw_indexed", StringComparison.Ordinal));
    }

    [Fact]
    public void PrimitiveShaderVertexPath_WithFixedNggStateAndNoGeometryShaderDraws()
    {
        var banks = Banks();
        banks.Context.ShaderStages = 0x00002030;
        banks.Context.ShaderInterface.PrimitiveShaderSubgroupControl = 1;
        banks.Context.ShaderInterface.MaxOutputPerSubgroup = 0xC0;
        banks.Context.ShaderInterface.GeometryMaxVerticesOut = 3;
        banks.Context.ShaderInterface.GeometryOutputPrimitiveType = 2;

        _executor.DrawIndexed(1, banks, Indexed(3));

        Assert.Contains(_host.Calls, c => c.StartsWith("draw_indexed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NggPassthroughWithAnExportStageAndPrimitiveGroupsUsesVertexDraws(bool indexed)
    {
        _pipelines.MeshShadersSupported = true;
        var banks = Banks();
        banks.Context.ShaderStages = 0x02012010;
        banks.Context.ShaderInterface.PrimitiveShaderSubgroupControl = 1;
        banks.Context.ShaderInterface.MaxOutputPerSubgroup = 128;
        banks.Context.ShaderInterface.GeometryOutputPrimitiveType = 3;

        if (indexed) _executor.DrawIndexed(1, banks, Indexed(6));
        else _executor.DrawAuto(1, banks, Auto(6));

        Assert.Contains("get_graphics_programs pixelActive=True", _pipelines.Calls);
        Assert.Contains(_host.Calls, call => call.StartsWith(indexed ? "draw_indexed " : "draw ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0x2000u, false)]
    [InlineData(0x2000u, true)]
    [InlineData(0x2030u, false)]
    [InlineData(0x2030u, true)]
    [InlineData(0x00402000u, false)]
    [InlineData(0x00402000u, true)]
    [InlineData(0x00C02030u, false)]
    [InlineData(0x00C02030u, true)]
    public void PrimitiveShaderWithoutMeshSupportUsesVertexPrograms(uint stages, bool indexed)
    {
        _pipelines.MeshShadersSupported = false;
        var banks = Banks();
        banks.Context.ShaderStages = stages;
        banks.UserConfig.PrimitiveType = (uint)GuestPrimitiveType.TriangleStrip;

        if (indexed) _executor.DrawIndexed(1, banks, Indexed(6));
        else _executor.DrawAuto(1, banks, Auto(6));

        Assert.Contains("get_graphics_programs pixelActive=True", _pipelines.Calls);
        Assert.DoesNotContain(_pipelines.Calls, call => call.StartsWith("get_mesh_programs", StringComparison.Ordinal));
        Assert.Null(_host.MeshIndices);
        Assert.NotEmpty(_pipelines.PipelineRequests);
        Assert.All(_pipelines.PipelineRequests, request => Assert.Equal(PrimitiveTopology.TriangleStrip, request.Topology));
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("draw_mesh", StringComparison.Ordinal));
        Assert.Contains(_host.Calls, call => call.StartsWith(indexed ? "draw_indexed " : "draw ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1u, PrimitiveTopology.PointList)]
    [InlineData(2u, PrimitiveTopology.LineList)]
    [InlineData(3u, PrimitiveTopology.LineStrip)]
    [InlineData(4u, PrimitiveTopology.TriangleList)]
    [InlineData(5u, PrimitiveTopology.TriangleFan)]
    [InlineData(6u, PrimitiveTopology.TriangleStrip)]
    [InlineData(7u, PrimitiveTopology.PatchList)]
    [InlineData(19u, PrimitiveTopology.TriangleFan)]
    public void ResolveTopology_MapsEveryPrimitiveType(uint primitiveType, PrimitiveTopology expected)
    {
        var userConfig = new UserConfigRegisters { PrimitiveType = primitiveType };
        Assert.True(_executor.ResolveTopology(userConfig, autoDraw: false, out var topology));
        Assert.Equal(expected, topology);
    }

    [Fact]
    public void ResolveTopology_HandlesNoneAndTheLegacyRectangleList()
    {
        Assert.False(_executor.ResolveTopology(new UserConfigRegisters { PrimitiveType = 0 }, autoDraw: false, out _));
        Assert.True(_executor.ResolveTopology(new UserConfigRegisters { PrimitiveType = 17 }, autoDraw: true, out var topology));
        Assert.Equal(PrimitiveTopology.TriangleStrip, topology);
        var fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.ResolveTopology(new UserConfigRegisters { PrimitiveType = 17 }, autoDraw: false, out _));
        Assert.Contains("primitiveType=17", fatal.Message);
        fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.ResolveTopology(new UserConfigRegisters { PrimitiveType = 9 }, autoDraw: true, out _));
        Assert.Contains("primitiveType=9", fatal.Message);
    }

    [Fact]
    public void PrimitiveTypeNone_SkipsTheDrawAfterTheValidation()
    {
        _executor.DrawIndexed(1, Banks(primitiveType: 0), Indexed(3));
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("find_image", StringComparison.Ordinal));

        _executor.DrawAuto(1, Banks(primitiveType: 0), Auto(3));
        Assert.Contains(_host.Calls, c => c.StartsWith("find_image", StringComparison.Ordinal));
        Assert.Contains("reset_bindings", _host.Calls);
        Assert.Empty(_pipelines.Calls);
    }

    [Fact]
    public void PrimitiveRestart_FollowsTheControlBitsThePrimitiveTypeAndTheIndexMask()
    {
        var banks = Banks(primitiveType: PrimitiveTriangleStrip);
        banks.UserConfig.PrimitiveResetControl = 0;
        Assert.False(_executor.ResolvePrimitiveRestart(banks, PrimitiveTopology.TriangleStrip, 0));

        banks.UserConfig.PrimitiveResetControl = 1;
        banks.Context.PrimitiveResetIndex = 0xFFFF;
        Assert.True(_executor.ResolvePrimitiveRestart(banks, PrimitiveTopology.TriangleStrip, 0));
        Assert.False(_executor.ResolvePrimitiveRestart(banks, PrimitiveTopology.TriangleList, 0));

        banks.UserConfig.PrimitiveType = PrimitiveTriangleList;
        Assert.False(_executor.ResolvePrimitiveRestart(banks, PrimitiveTopology.TriangleStrip, 0));

        banks.UserConfig.PrimitiveType = PrimitiveTriangleStrip;
        banks.Context.PrimitiveResetIndex = 0xFFFF_FFFF;
        banks.UserConfig.PrimitiveResetControl = 3;
        Assert.False(_executor.ResolvePrimitiveRestart(banks, PrimitiveTopology.TriangleStrip, 0));
        Assert.True(_executor.ResolvePrimitiveRestart(banks, PrimitiveTopology.TriangleStrip, 1));

        banks.UserConfig.PrimitiveResetControl = 1;
        banks.Context.PrimitiveResetIndex = 0xFF;
        Assert.True(_executor.ResolvePrimitiveRestart(banks, PrimitiveTopology.TriangleStrip, 2));
        Assert.True(_executor.ResolvePrimitiveRestart(banks, PrimitiveTopology.TriangleStrip, 0));

        banks.UserConfig.PrimitiveResetControl = 4;
        var fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.ResolvePrimitiveRestart(banks, PrimitiveTopology.TriangleStrip, 0));
        Assert.Contains("control=0x00000004", fatal.Message);

        banks.UserConfig.PrimitiveResetControl = 1;
        fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.ResolvePrimitiveRestart(banks, PrimitiveTopology.TriangleStrip, 3));
        Assert.Contains("indexTypeAndSize=3", fatal.Message);
    }

    [Theory]
    [InlineData(0u, 6u, "C", "Uint16")]
    [InlineData(1u, 6u, "18", "Uint32")]
    public void IndexTypes_ObtainTheGuestRangeWithTheirStride(uint indexType, uint count, string size, string type)
    {
        _executor.DrawIndexed(1, Banks(), Indexed(count, indexType: indexType));

        Assert.Contains($"obtain 100500000 {size} written=False -> 100:0", _host.Calls);
        Assert.Contains(_host.Calls, c => c.StartsWith($"bind_index 100:0 {type}", StringComparison.Ordinal));
    }

    [Fact]
    public void Index8_ExpandsToTransient16BitIndicesAndMapsTheRestartValue()
    {
        _host.WriteGuest(IndexBase, [1, 2, 0xFF, 3]);
        var banks = Banks(primitiveType: PrimitiveTriangleStrip);
        banks.UserConfig.PrimitiveResetControl = 1;
        banks.Context.PrimitiveResetIndex = 0xFF;
        _executor.DrawIndexed(1, banks, Indexed(4, indexType: 2));

        Assert.Equal(new byte[] { 1, 0, 2, 0, 0xFF, 0xFF, 3, 0 }, _host.LastTransient);
        Assert.Contains("upload_transient 8 align=16 -> 50:0", _host.Calls);
        Assert.Contains("bind_index 50:0 Uint16", _host.Calls);
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("obtain 100500000", StringComparison.Ordinal));
        Assert.True(_pipelines.PipelineRequests[0].Restart);
    }

    [Fact]
    public void Index8_WithoutRestartKeepsTheRestartValueAsAnIndex()
    {
        _host.WriteGuest(IndexBase, [0xFF]);
        _executor.DrawIndexed(1, Banks(), Indexed(1, indexType: 2));

        Assert.Equal(new byte[] { 0xFF, 0 }, _host.LastTransient);
    }

    [Theory]
    [InlineData(0u, 7u, 0xFFFFu)]
    [InlineData(1u, 0xFFFFu, 0x10000u)]
    [InlineData(2u, 7u, 0xFFu)]
    public void CustomRestart_ConvertsOnlyTheMarkerAndPreservesDrawArguments(uint indexType, uint restartIndex, uint ordinaryIndex)
    {
        var sourceStride = indexType == 0 ? 2 : indexType == 1 ? 4 : 1;
        uint[] values = [1, restartIndex, ordinaryIndex, restartIndex, 2];
        var source = new byte[values.Length * sourceStride];
        for (var index = 0; index < values.Length; index++)
        {
            if (sourceStride == 4)
                BinaryPrimitives.WriteUInt32LittleEndian(source.AsSpan(index * sourceStride), values[index]);
            else if (sourceStride == 2)
                BinaryPrimitives.WriteUInt16LittleEndian(source.AsSpan(index * sourceStride), (ushort)values[index]);
            else
                source[index] = (byte)values[index];
        }

        _host.WriteGuest(IndexBase, source);
        var banks = Banks(primitiveType: PrimitiveTriangleStrip);
        banks.UserConfig.PrimitiveResetControl = 1;
        banks.Context.PrimitiveResetIndex = restartIndex;
        _executor.DrawIndexed(1, banks, Indexed(5, instances: 3, indexType: indexType, baseVertex: 4));

        var resultStride = indexType == 2 ? 2 : 4;
        var expected = new byte[values.Length * resultStride];
        for (var index = 0; index < values.Length; index++)
        {
            var value = values[index] == restartIndex ? uint.MaxValue : values[index];
            if (resultStride == 4)
                BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(index * resultStride), value);
            else
                BinaryPrimitives.WriteUInt16LittleEndian(expected.AsSpan(index * resultStride), (ushort)value);
        }

        Assert.Equal(expected, _host.LastTransient);
        Assert.Contains($"bind_index 50:0 {(indexType == 2 ? "Uint16" : "Uint32")}", _host.Calls);
        Assert.Contains("draw_indexed 5 3 0 4 0", _host.Calls);
        Assert.True(_pipelines.PipelineRequests[0].Restart);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("obtain 100500000", StringComparison.Ordinal));
    }

    [Fact]
    public void CustomRestart_RejectsA32BitMarkerCollisionBeforeRecording()
    {
        _host.WriteGuest(IndexBase, [0xFF, 0xFF, 0xFF, 0xFF]);
        var banks = Banks(primitiveType: PrimitiveTriangleStrip);
        banks.UserConfig.PrimitiveResetControl = 1;
        banks.Context.PrimitiveResetIndex = 0xFFFF;
        var failure = Assert.Throws<RenderExecutorFatalException>(() =>
            _executor.DrawIndexed(1, banks, Indexed(1, indexType: 1)));
        Assert.Contains("conflicts", failure.Message);
        Assert.Empty(_pipelines.PipelineRequests);
    }

    [Fact]
    public void CustomRestart_RejectsUnreadableIndices()
    {
        var banks = Banks(primitiveType: PrimitiveTriangleStrip);
        banks.UserConfig.PrimitiveResetControl = 1;
        banks.Context.PrimitiveResetIndex = 0xFFFF;
        var failure = Assert.Throws<RenderExecutorFatalException>(() =>
            _executor.DrawIndexed(1, banks, Indexed(1, indexType: 1, indexAddress: 0)));
        Assert.Contains("unreadable", failure.Message);
    }

    [Fact]
    public void Index8_WithoutAnAddressIsFatal()
    {
        var fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.DrawIndexed(1, Banks(), Indexed(4, indexType: 2, indexAddress: 0)));
        Assert.Contains("count=4", fatal.Message);
    }

    [Fact]
    public void UnknownIndexType_IsFatal()
    {
        var fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.DrawIndexed(1, Banks(), Indexed(3, indexType: 7)));
        Assert.Contains("indexTypeAndSize=7", fatal.Message);
    }

    [Fact]
    public void VertexOffset_UsesTheIndexOffsetRegisterThenTheEmbeddedFetchScalar()
    {
        var plain = Programs().VertexInput;
        Assert.Equal(5, RenderExecutor.ResolveVertexOffset(5, plain));
        Assert.Equal(0, RenderExecutor.ResolveVertexOffset(0, plain));
        Assert.Equal(0u, RenderExecutor.ResolveInstanceOffset(plain));

        var program = Program(ShaderStageKind.Vertex, userDataBase: 4, vertexOffsetScalar: 6, instanceOffsetScalar: 7);
        var embedded = Programs(fetchEmbedded: true, vertexStage: Stage(program, userData: [10, 11, 12, 13])).VertexInput;
        Assert.Equal(9, RenderExecutor.ResolveVertexOffset(9, embedded));
        Assert.Equal(12, RenderExecutor.ResolveVertexOffset(0, embedded));
        Assert.Equal(13u, RenderExecutor.ResolveInstanceOffset(embedded));

        var outOfRange = Programs(fetchEmbedded: true, vertexStage: Stage(program, userData: [10, 11])).VertexInput;
        Assert.Equal(0, RenderExecutor.ResolveVertexOffset(0, outOfRange));
        Assert.Equal(0u, RenderExecutor.ResolveInstanceOffset(outOfRange));

        var belowBase = Programs(fetchEmbedded: true, vertexStage: Stage(Program(ShaderStageKind.Vertex, userDataBase: 8, vertexOffsetScalar: 6), userData: [1, 2, 3])).VertexInput;
        Assert.Equal(0, RenderExecutor.ResolveVertexOffset(0, belowBase));
    }

    [Fact]
    public void PacketOffsets_AddTheBaseVertexToTheRegisterAndIndirectOnesUseThePacketAlone()
    {
        var program = Program(ShaderStageKind.Vertex, userDataBase: 0, vertexOffsetScalar: 1, instanceOffsetScalar: 2);
        _pipelines.Graphics = Programs(fetchEmbedded: true, vertexStage: Stage(program, userData: [0, 20, 30]));
        var banks = Banks();
        banks.UserConfig.IndexOffset = 0;
        _executor.DrawIndexed(1, banks, Indexed(3, baseVertex: 4));
        Assert.Contains("draw_indexed 3 1 0 24 30", _host.Calls);

        banks.UserConfig.IndexOffset = 7;
        _executor.DrawAuto(1, banks, Auto(3, firstVertex: 2));
        Assert.Contains("draw 3 1 9 30", _host.Calls);

        _executor.DrawIndexed(1, banks, Indexed(3, baseVertex: 4, firstInstance: 9, source: DrawOffsetSource.IndirectArguments));
        Assert.Contains("draw_indexed 3 1 0 4 9", _host.Calls);

        _executor.DrawAuto(1, banks, Auto(3, firstVertex: 2, firstInstance: 5, source: DrawOffsetSource.IndirectArguments));
        Assert.Contains("draw 3 1 2 5", _host.Calls);
    }

    [Fact]
    public void PacketDrawWithFirstInstance_IsFatal()
    {
        var fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.DrawIndexed(1, Banks(), Indexed(3, firstInstance: 2)));
        Assert.Contains("firstInstance=2", fatal.Message);
        fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.DrawAuto(1, Banks(), Auto(3, firstInstance: 2)));
        Assert.Contains("firstInstance=2", fatal.Message);
    }

    [Fact]
    public void NoRecordingCommandBuffer_IsFatal()
    {
        _host.Recording = false;
        Assert.Throws<RenderExecutorFatalException>(() => _executor.DrawIndexed(1, Banks(), Indexed(3)));
        Assert.Throws<RenderExecutorFatalException>(() => _executor.DrawAuto(1, Banks(), Auto(3)));
        Assert.Throws<RenderExecutorFatalException>(() => _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41));
    }

    [Fact]
    public void VertexRanges_MergeOverlappingAndTouchingRangesAndOffsetEverySlot()
    {
        _pipelines.Graphics = Programs(vertexBuffers:
        [
            new VertexInputBuffer(VertexBase + 0x100, 16, 8),
            new VertexInputBuffer(VertexBase, 0, 0x100),
            new VertexInputBuffer(VertexBase + 0x1000, 32, 2),
            new VertexInputBuffer(VertexBase + 0x40, 0, 0),
            new VertexInputBuffer(VertexBase + 0x180, 8, 4),
        ]);
        _executor.DrawAuto(1, Banks(), Auto(3));

        var obtains = _host.Calls.Where(c => c.StartsWith("obtain", StringComparison.Ordinal)).ToList();
        Assert.Equal(["obtain 100400000 1A0 written=False -> 100:0", "obtain 100401000 40 written=False -> 101:0"], obtains);
        Assert.Contains("bind_vertex 100:100,100:0,101:0,1:0,100:180", _host.Calls);
    }

    [Theory]
    [InlineData(0u, 1u, 2u, 74u, 0u, 12ul)]
    [InlineData(0u, 1u, 2u, 74u, 4u, 16ul)]
    [InlineData(0u, 1u, 2u, 29u, 0u, 4ul)]
    [InlineData(0u, 1u, 2u, 50u, 0u, 4ul)]
    [InlineData(0u, 0u, 2u, 74u, 0u, 0ul)]
    [InlineData(0u, 1u, 0u, 74u, 0u, 1ul)]
    [InlineData(0u, 1u, 1u, 74u, 0u, 1ul)]
    [InlineData(0u, 1u, 3u, 74u, 0u, 1ul)]
    [InlineData(16u, 2u, 2u, 74u, 0u, 32ul)]
    public void ConstantVertexRange_CoversTheFormatOnlyWhenBoundsPermitIt(
        uint stride, uint records, uint bounds, uint format, uint offset, ulong expected)
    {
        var defaults = Programs();
        var descriptor = new BufferDescriptorWords((uint)(VertexBase + offset),
            (uint)(VertexBase >> 32) | (stride << 16), records, (bounds << 28) | (format << 12) | 0x3AC);
        _pipelines.Graphics = new GraphicsPrograms
        {
            Vertex = defaults.Vertex, Pixel = defaults.Pixel, PixelInput = defaults.PixelInput,
            VertexInput = new VertexInputInfo
            {
                Stage = defaults.VertexInput.Stage,
                Buffers = [new VertexInputBuffer(VertexBase, stride, records)],
                Attributes = [new VertexAttributeResource(descriptor, 0, 3, 11, 0, 0, offset)],
            },
        };
        _executor.DrawAuto(1, Banks(), Auto(3));
        var obtains = _host.Calls.Where(call => call.StartsWith("obtain", StringComparison.Ordinal)).ToArray();
        if (expected == 0) Assert.Empty(obtains);
        else Assert.Equal($"obtain {VertexBase:X} {expected:X} written=False -> 100:0", Assert.Single(obtains));
    }

    [Fact]
    public void VertexRanges_ClampToTheMappedSizeAndFailForAnAddressOutsideTheAcquiredRange()
    {
        _host.ClampOverride = (address, size) => Math.Min(size, 0x20);
        _pipelines.Graphics = Programs(vertexBuffers: [new VertexInputBuffer(VertexBase, 16, 4), new VertexInputBuffer(VertexBase + 0x30, 16, 1)]);
        var fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.DrawAuto(1, Banks(), Auto(3)));

        Assert.Contains("obtain 100400000 20 written=False -> 100:0", _host.Calls);
        Assert.Contains("address=0x0000000100400030", fatal.Message);
    }

    [Fact]
    public void VertexRange_WithoutAnAddressIsFatal()
    {
        _pipelines.Graphics = Programs(vertexBuffers: [new VertexInputBuffer(0, 16, 4)]);
        var fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.DrawAuto(1, Banks(), Auto(3)));
        Assert.Contains("address=0x0000000000000000 size=0x0000000000000040", fatal.Message);
    }

    [Fact]
    public void LegacyRectangleList_DrawsFourVerticesAndRejectsOtherShapes()
    {
        _executor.DrawAuto(1, Banks(primitiveType: 17), Auto(3, instances: 2));
        Assert.Contains("draw 4 2 0 0", _host.Calls);

        var fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.DrawAuto(1, Banks(primitiveType: 17), Auto(6)));
        Assert.Contains("count=6 buffers=0", fatal.Message);

        fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.DrawIndexed(1, Banks(primitiveType: 17), Indexed(3)));
        Assert.Contains("primitiveType=17", fatal.Message);
    }

    [Theory]
    [InlineData(3u)]
    [InlineData(6u)]
    [InlineData(63u)]
    public void LegacyRectangleList_NativeFillPreservesGuestDrawArguments(uint count)
    {
        _host.SupportsNativeRectangles = true;
        Assert.True(_executor.ResolveTopology(new UserConfigRegisters { PrimitiveType = 17 }, autoDraw: true, out var topology));
        Assert.Equal(PrimitiveTopology.PatchList, topology);
        _executor.DrawAuto(1, Banks(primitiveType: 17), Auto(count, instances: 2, firstVertex: 9, firstInstance: 4, source: DrawOffsetSource.IndirectArguments));
        Assert.Contains($"draw {count} 2 9 4", _host.Calls);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(4u)]
    [InlineData(5u)]
    [InlineData(7u)]
    [InlineData(8u)]
    public void LegacyRectangleList_NativeFillPreservesIncompleteGroups(uint count)
    {
        _host.SupportsNativeRectangles = true;
        _executor.DrawAuto(1, Banks(primitiveType: 17), Auto(count, instances: 2));
        Assert.Contains($"draw {count} 2 0 0", _host.Calls);
    }

    [Fact]
    public void LegacyQuadList_EmitsOneDrawPerQuad()
    {
        _executor.DrawIndexed(1, Banks(primitiveType: 19), Indexed(8, baseVertex: 1));
        Assert.Contains("draw_indexed 4 1 0 1 0", _host.Calls);
        Assert.Contains("draw_indexed 4 1 4 1 0", _host.Calls);

        _executor.DrawAuto(1, Banks(primitiveType: 19), Auto(8, firstVertex: 2));
        Assert.Contains("draw 4 1 2 0", _host.Calls);
        Assert.Contains("draw 4 1 6 0", _host.Calls);

        var fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.DrawAuto(1, Banks(primitiveType: 19), Auto(6)));
        Assert.Contains("count=6", fatal.Message);
    }

    [Fact]
    public void RectangleListWithoutParameterExportsAndPixelInputs_IsSkipped()
    {
        _pipelines.Graphics = Programs(vertexStage: Stage(Program(ShaderStageKind.Vertex, parameterExportMask: 0)), pixelInputs: 2);
        _executor.DrawAuto(1, Banks(primitiveType: 7), Auto(3));

        Assert.Contains("reset_bindings", _host.Calls);
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("draw", StringComparison.Ordinal));
        Assert.Empty(_pipelines.PipelineRequests);

        _pipelines.Graphics = Programs(vertexStage: Stage(Program(ShaderStageKind.Vertex, parameterExportMask: 0)), pixelInputs: 0);
        _executor.DrawAuto(1, Banks(primitiveType: 7), Auto(3));
        Assert.Contains("draw 3 1 0 0", _host.Calls);
        Assert.Equal(PrimitiveTopology.PatchList, _pipelines.PipelineRequests[0].Topology);
    }

    [Fact]
    public void DrawWithoutTargetsOrAnActivePixelShader_IsSkipped()
    {
        var banks = Banks(withPixel: false);
        banks.Context.RenderTargetMask = 0;
        _executor.DrawIndexed(1, banks, Indexed(3));

        Assert.Contains("reset_bindings", _host.Calls);
        // The vertex stage is resolved to see whether it stores to memory, but nothing is drawn.
        Assert.Empty(_pipelines.PipelineRequests);
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("begin_rendering", StringComparison.Ordinal));
    }

    [Fact]
    public void PixelShaderWithDepthSideEffects_KeepsADrawWithoutColorOutput()
    {
        var banks = Banks();
        banks.Context.RenderTargetMask = 0;
        banks.Context.ShaderInterface.DepthShaderControl = new DepthShaderControlRegisters { KillEnable = true };
        _executor.DrawIndexed(1, banks, Indexed(3));

        Assert.Contains("begin_rendering 16384x8192x1 colors=0 samples=1", _host.Calls);
        Assert.True(_pipelines.PipelineRequests[0].PixelActive);
    }

    [Fact]
    public void InactivePixelShader_PreparesOnlyTheVertexStage()
    {
        var banks = Banks();
        banks.Context.ShaderInterface.ColorShaderMask = 0;
        _executor.DrawIndexed(1, banks, Indexed(3));

        Assert.Contains("commit Graphics A1 [1]", _host.Calls);
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("prepare_bindings Pixel", StringComparison.Ordinal));
        Assert.False(_pipelines.PipelineRequests[0].PixelActive);
        Assert.Contains("get_graphics_programs pixelActive=False", _pipelines.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DepthOnlyDraw_WithRetainedExportFormat_DoesNotActivatePixelShader(bool indexed)
    {
        var banks = Banks(withDepth: true);
        banks.Context.RenderTargetMask = 0;
        banks.Context.ShaderInterface.DepthExportFormat = 4;
        banks.Context.ShaderInterface.DepthShaderControl = default;

        if (indexed)
        {
            _executor.DrawIndexed(1, banks, Indexed(3));
        }
        else
        {
            _executor.DrawAuto(1, banks, Auto(3));
        }

        Assert.Single(_host.BegunRenderings);
        Assert.False(Assert.Single(_pipelines.PipelineRequests).PixelActive);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("prepare_bindings Pixel", StringComparison.Ordinal));
    }

    // Alpha to mask gates the depth write by MRT0's alpha, so a depth-only cutout keeps its pixel shader unless the shader's
    // ALPHA_TO_MASK_DISABLE turns alpha to mask off.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void DepthOnlyDraw_WithAlphaToMask_KeepsItsPixelShader(bool shaderDisablesAlphaToMask, bool pixelActive)
    {
        var banks = Banks(withDepth: true);
        banks.Context.RenderTargetMask = 0;
        banks.Context.ShaderInterface.DepthShaderControl = new DepthShaderControlRegisters { AlphaToMaskDisable = shaderDisablesAlphaToMask };
        banks.Context.ShaderInterface.AlphaToMaskEnable = true;
        _executor.DrawIndexed(1, banks, Indexed(3));

        Assert.Single(_host.BegunRenderings);
        Assert.Equal(pixelActive, Assert.Single(_pipelines.PipelineRequests).PixelActive);
    }

    [Theory]
    [InlineData(true, false, ImageAspectFlags.DepthBit)]
    [InlineData(false, true, ImageAspectFlags.StencilBit)]
    [InlineData(true, true, ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit)]
    public void DepthStencilCopyModeRecordsOnlyTheRequestedAspects(bool depth, bool stencil, ImageAspectFlags aspects)
    {
        var banks = Banks();
        var context = banks.Context;
        context.ColorControl.Mode = 0;
        context.DepthRenderOverride = new DepthRenderOverrideRegisters
        {
            ForceZDirty = depth,
            ForceZValid = depth,
            ForceStencilDirty = stencil,
            ForceStencilValid = stencil
        };
        const ulong destination = DepthBase + 0x10000;
        context.DepthTarget = RegisterWords.Depth(DepthBase, 64, 64, stencilBase: DepthBase + 0x20000) with
        {
            ZWriteBase = destination,
            StencilWriteBase = DepthBase + 0x30000
        };

        _executor.DrawIndexed(1, banks, Indexed(3));

        var source = _host.ImageOf(DepthBase);
        var target = _host.ImageOf(destination);
        Assert.Contains($"mark_written {target.Index}", _host.Calls);
        Assert.Contains($"copy_depth_stencil {source.Index} -> {target.Index} {aspects}", _host.Calls);
    }

    [Fact]
    public void MultisampleResolveMode_ResolvesSlotZeroIntoSlotOneInsteadOfDrawing()
    {
        var banks = Banks();
        banks.Context.ColorControl.Mode = 3;
        banks.Context.ColorTargets[1] = RegisterWords.Color(SecondColorBase, 64, 64);
        _executor.DrawIndexed(1, banks, Indexed(3));

        AssertOrder("find_image 100000000 ColorTarget exact=True -> 1", "bind_target 1", "find_image 100100000 ColorTarget exact=True -> 2", "bind_target 2", "mark_written 2", "resolve 1:0:0 -> 2:0:0", "reset_bindings");
        Assert.Empty(_pipelines.Calls);
    }

    [Fact]
    public void DrawAndResolveUseTheBackingSubresourceReturnedByLookup()
    {
        var banks = Banks();
        _host.ResolvedAttachment = (1, 2, new Extent2D(16, 8));
        _host.Scope = new DrawScopeToken(1, 1, 1);
        _executor.DrawIndexed(1, banks, Indexed(3));
        _host.Calls.Clear();
        _executor.DrawIndexed(2, banks, Indexed(3));
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("find_image", StringComparison.Ordinal));
        Assert.All(_host.BegunRenderings, state => Assert.Equal((16u, 8u), (state.Width, state.Height)));

        banks.Context.ColorControl.Mode = 3;
        banks.Context.ColorTargets[1] = RegisterWords.Color(SecondColorBase, 64, 64);
        banks.MarkWritten(RegisterStamps.ContextBits);
        _executor.DrawIndexed(3, banks, Indexed(3));
        Assert.Contains("resolve 1:1:2 -> 2:1:2", _host.Calls);
    }

    [Fact]
    public void MultisampleResolveMode_WithTheSameTargetConsumesTheDraw()
    {
        var banks = Banks();
        banks.Context.ColorControl.Mode = 3;
        banks.Context.ColorTargets[1] = RegisterWords.Color(ColorBase, 64, 64);
        _executor.DrawIndexed(1, banks, Indexed(3));

        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("resolve", StringComparison.Ordinal));
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("draw", StringComparison.Ordinal));
        Assert.Contains("reset_bindings", _host.Calls);
    }

    [Fact]
    public void MultisampleResolveMode_WithoutASecondTargetDrawsNormally()
    {
        var banks = Banks();
        banks.Context.ColorControl.Mode = 3;
        _executor.DrawIndexed(1, banks, Indexed(3));

        Assert.Contains(_host.Calls, c => c.StartsWith("draw_indexed", StringComparison.Ordinal));
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("resolve", StringComparison.Ordinal));
    }

    [Fact]
    public void SecondColorSlot_NeedsItsMaskNibbleAndAddress()
    {
        var banks = Banks();
        banks.Context.ColorTargets[1] = RegisterWords.Color(SecondColorBase, 32, 32);
        _executor.DrawIndexed(1, banks, Indexed(3));
        Assert.Contains("begin_rendering 64x64x1 colors=1 samples=1", _host.Calls);

        banks.Context.RenderTargetMask = 0xFF;
        banks.MarkWritten(RegisterStamps.ContextBits);
        _executor.DrawIndexed(1, banks, Indexed(3));
        Assert.Contains("begin_rendering 32x32x1 colors=2 samples=1", _host.Calls);
        Assert.Contains("create_graphics_pipeline colors=2 depth=False topology=TriangleList restart=False", _pipelines.Calls);
    }

    [Fact]
    public void TargetLayout_IsKeptUntilAContextRegisterIsWritten()
    {
        var banks = Banks(withDepth: true);
        _executor.DrawIndexed(1, banks, Indexed(3));
        var resolved = TargetLayoutVersion();

        _executor.DrawIndexed(1, banks, Indexed(3));
        Assert.Equal(resolved, TargetLayoutVersion());
        Assert.Equal(2, _host.Calls.Count(static call => call.StartsWith("begin_rendering 64x64x1 colors=1", StringComparison.Ordinal)));

        banks.MarkWritten(RegisterStamps.ContextBits);
        _executor.DrawIndexed(1, banks, Indexed(3));
        Assert.Equal(resolved + 1, TargetLayoutVersion());

        if (RenderTrace.Enabled) return;
        var depth = banks.Context.DepthTarget;
        banks.PrepareContextWrite();
        banks.Context.DepthTarget = default;
        banks.MarkWritten(1u << (int)RegisterStamp.DepthTargets);
        Assert.True(_executor.DrawHasTargets(banks));
        Assert.NotEqual(resolved + 1, TargetLayoutVersion());
        banks.Context.DepthTarget = depth;
        banks.MarkWritten(1u << (int)RegisterStamp.DepthTargets);
        Assert.True(_executor.DrawHasTargets(banks));
        Assert.Equal(resolved + 1, TargetLayoutVersion());
    }

    [Fact]
    public void TargetLayout_ResolvesIndependentRegisterChangesAndOlderSnapshots()
    {
        var banks = Banks(withDepth: true);
        var original = banks.Snapshot();
        Assert.True(_executor.DrawHasTargets(banks));

        banks.PrepareContextWrite();
        banks.Context.DepthTarget = default;
        banks.MarkWritten(1u << (int)RegisterStamp.DepthTargets);
        Assert.True(_executor.DrawHasTargets(banks));
        banks.Context.RenderTargetMask = 0;
        banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        Assert.False(_executor.DrawHasTargets(banks));

        Assert.True(_executor.DrawHasTargets(original));
        _executor.DrawIndexed(1, original, Indexed(3));
        Assert.Contains("begin_rendering 64x64x1 colors=1 samples=1", _host.Calls);
        Assert.Contains("create_graphics_pipeline colors=1 depth=True topology=TriangleList restart=False", _pipelines.Calls);
        Assert.False(_executor.DrawHasTargets(banks));
    }

    [Fact]
    public void PredictCurrentWritesAndRejectDifferentResolvedRanges()
    {
        var pair = (VertexShader, PixelShader);
        var banks = Banks();
        banks.Shader.Pixel.UserScalars.SetRange(0, [0x1000, 0], UserScalarKind.Unknown);
        var memory = new TestWordMemory { Words = BufferDescriptor(0x20000, 4, 16) };
        var plan = Guest.Extract(Guest.Program(Guest.ScalarLoad(0, 0, 4, 4), Guest.BufferStore(8, 4), Guest.EndProgram(16)),
            userDataCount: 2, stage: ShaderStage.Pixel);
        var userData = banks.Shader.Pixel.UserScalars.ValueSpan(2).ToArray();
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Guest.Inputs(userData, memory.Read, memory.Read), ref snapshot, ref specialization,
            out var failure), failure.ToString());
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var program = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Pixel, UserDataCount = (uint)userData.Length, Plan = plan, Resources = resources,
            Buffers = [.. resources.Info.Buffers.Select(static buffer =>
                new BufferResourceInfo(buffer.Read, buffer.Written, buffer.Atomic, buffer.Formatted, buffer.Scalar, buffer.MaxByteExtent))],
        };
        var record = new ResolvedDraw { Kind = ResolvedDrawKind.Draw };
        record.State.PixelActive = true;
        record.State.Programs = Programs(pixelStage: new ShaderStageResources(program, snapshot));
        var inputs = new AgcExports.HeldWriterTemplates.Inputs(1, 0, banks.Context.ShaderStages, -1, -1, _executor.ProgramTargets(banks));
        var templates = new AgcExports.HeldWriterTemplates(memory.Read, null);
        templates.Learn(pair, inputs, record);
        Assert.Equal(new PendingMark(0x20000, 64, PendingWriteKind.Buffer), Assert.Single(templates.Predict(pair, inputs, banks, out _)!));
        // The V# bounds the index alone, and the store stays in its record.
        memory.Words[3] |= 1u << 28;
        Assert.Equal(new PendingMark(0x20000, 64, PendingWriteKind.Buffer), Assert.Single(templates.Predict(pair, inputs, banks, out _)!));
        memory.FailAddress = 0x1008;
        Assert.Null(templates.Predict(pair, inputs, banks, out _));
        memory.FailAddress = ulong.MaxValue;
        BufferDescriptor(0x30000, 4, 8).CopyTo(memory.Words, 0);
        var marks = templates.Predict(pair, inputs, banks, out var template);
        Assert.Equal(new PendingMark(0x30000, 32, PendingWriteKind.Buffer), Assert.Single(marks!));
        var draw = new AgcExports.DeferredDraw { PredictedMarks = marks, PredictedFrom = template, Record = record };
        AgcExports.CommandStreamTranslation.ConfirmHeldWriter(_executor, [], new RecordPool(), draw);
        Assert.NotNull(draw.SerialReason);
        Assert.Null(draw.Record);
        Assert.Null(templates.Predict(pair, inputs, banks, out _));
    }

    // The guest can put a function into a call table later. So each draw of a linked program reads the table, also of one that holds no function yet.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADrawOfALinkedProgramIsNeitherKeptNorPredicted(bool linked)
    {
        var (pair, banks) = ((VertexShader, PixelShader), Banks());
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Vertex, Bindings = new BindingLayout(), IsLinked = linked };
        var record = new ResolvedDraw { Kind = ResolvedDrawKind.Draw };
        (record.State.ColorCount, record.State.PixelActive) = (1, false);
        record.State.Programs = Programs(vertexStage: Stage(program));
        Assert.Equal(linked ? "vertex_calls" : null, SharpEmu.Libs.Gpu.Direct.DirectDraws.Refuses(record, indirect: false));
        Assert.Equal(!linked, RenderExecutor.StoresNothing(program));

        var inputs = new AgcExports.HeldWriterTemplates.Inputs(1, 0, banks.Context.ShaderStages, -1, -1, _executor.ProgramTargets(banks));
        var templates = new AgcExports.HeldWriterTemplates(new TestWordMemory().Read, null);
        templates.Learn(pair, inputs, record);
        Assert.Equal(linked, templates.Predict(pair, inputs, banks, out _) is null);
    }

    [Fact]
    public void TargetRestoreWitnessFollowsRebuiltAttachmentsAndResetsWithTheDraw()
    {
        var banks = Banks(withDepth: true);
        Assert.True(_executor.DrawHasTargets(banks));
        var layout = (DrawResolution)typeof(RenderExecutor).GetField("_drawResolution", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_executor)!;
        var first = layout.Targets;
        Assert.NotNull(first.Epoch);
        banks.MarkWritten(1u << (int)RegisterStamp.ShaderPrograms);
        Assert.True(_executor.DrawHasTargets(banks));
        if (!RenderTrace.Enabled) Assert.Equal(first, layout.Targets);
        banks.MarkWritten(1u << (int)RegisterStamp.DepthTargets);
        Assert.True(_executor.DrawHasTargets(banks));
        Assert.NotEqual(first, layout.Targets);
        var wrapped = (first with { Revision = uint.MaxValue }).Next();
        Assert.NotSame(first.Epoch, wrapped.Epoch);
        var state = DrawState.Create();
        state.Targets = wrapped;
        state.Begin(-1);
        Assert.Null(state.Targets.Epoch);
    }

    [Theory]
    [InlineData("unadjusted")]
    [InlineData("epoch")]
    [InlineData("revision")]
    [InlineData("unstamped")]
    [InlineData("filtered")]
    [InlineData("dcc")]
    [InlineData("trace")]
    [InlineData("mip")]
    [InlineData("depth")]
    public void RestoreFoundAttachmentsKeepsAliasMetadataAndCurrentDepthState(string change)
    {
        var recorder = new RenderRecorder(_host, _pipelines, strictDrawResources: false);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var note = typeof(RenderRecorder).GetMethod("NoteFoundTargets", flags)!;
        var restore = typeof(RenderRecorder).GetMethod("RestoreFoundTargets", flags)!;
        var original = DrawState.Create();
        original.Targets = new TargetLayoutStamp(new object(), 1);
        original.ColorCount = 1;
        original.DepthResolved = true;
        original.Depth.Target = new DepthTargetState(default(DepthTargetResolution) with { Format = Format.D32Sfloat, Width = 64 }, default);
        var found = original;
        found.Colors[0].Image = new(12, 1);
        found.Depth.Image = new(14, 1);
        var foundRequest = found.Colors[0].Resolution.Request;
        if (change == "dcc") foundRequest.Description.Metadata.DccClearWord = 7;
        if (change == "trace") foundRequest.TraceTextureDescriptor = "alias";
        found.Colors[0].Resolution = found.Colors[0].Resolution with { Request = foundRequest, BaseMipLevel = change == "mip" ? 1u : 0u };
        if (change == "depth") found.Depth.Target = found.Depth.Target with { Target = found.Depth.Target.Target with { Width = 32 } };
        note.Invoke(recorder, [original, found]);
        var current = original;
        if (change is "epoch" or "revision" or "unstamped" or "filtered")
        {
            if (change == "epoch") current.Targets = new TargetLayoutStamp(new object(), 1);
            if (change == "revision") current.Targets = current.Targets.Next();
            if (change == "unstamped") current.Targets = default;
            if (change == "filtered") current.Colors[0].Slot = 3;
            var request = current.Colors[0].Resolution.Request;
            request.Description.Metadata.DccClearWord = 99;
            current.Colors[0].Resolution = current.Colors[0].Resolution with { Request = request };
        }
        current.Depth.Target = current.Depth.Target with { State = default(DepthStencilState) with { DepthMaxBounds = 0.75f } };
        var kept = typeof(RenderRecorder).GetField("_inPlace", flags)!.GetValue(recorder)!;
        var token = new DrawScopeToken(1, 2, 3);
        kept.GetType().GetField("Valid")!.SetValue(kept, true);
        kept.GetType().GetField("PixelActive")!.SetValue(kept, current.PixelActive);
        kept.GetType().GetField("Token")!.SetValue(kept, token);
        object?[] predicate = [new ResolvedDraw(), current, token, 0u];
        var byTargets = (bool)typeof(RenderRecorder).GetField("InPlaceByTargets", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        uint mask = uint.MaxValue;
        if (byTargets)
        {
            var matched = (bool)typeof(RenderRecorder).GetMethod("RepeatsPreviousTargets", flags)!.Invoke(recorder, predicate)!;
            if (change == "filtered") { Assert.False(matched); return; }
            Assert.True(matched);
            mask = (uint)predicate[3]!;
        }
        object?[] args = [current, mask];
        restore.Invoke(recorder, args);
        current = (DrawState)args[0]!;
        Assert.Equal(found.Colors[0].Resolution.Request.Description.Metadata.DccClearWord, current.Colors[0].Resolution.Request.Description.Metadata.DccClearWord);
        Assert.Same(found.Colors[0].Resolution.Request.TraceTextureDescriptor, current.Colors[0].Resolution.Request.TraceTextureDescriptor);
        Assert.Equal(found.Colors[0].Resolution.BaseMipLevel, current.Colors[0].Resolution.BaseMipLevel);
        Assert.Equal(found.Depth.Target.Target.Width, current.Depth.Target.Target.Width);
        Assert.Equal(0.75f, current.Depth.Target.State.DepthMaxBounds);
        Assert.Equal(found.Colors[0].Image, current.Colors[0].Image);
        Assert.Equal(found.Depth.Image, current.Depth.Image);
        Assert.Equal(["bind_target 12", "bind_target 14"], _host.Calls);
    }

    [Fact]
    public void LayoutWitnessRespectsScopeSlotAndTheOriginalRequestedAttachment()
    {
        var recorder = new RenderRecorder(_host, _pipelines, strictDrawResources: false);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        if (!(bool)typeof(RenderRecorder).GetField("InPlaceByTargets", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!) return;
        var original = DrawState.Create();
        original.Targets = new TargetLayoutStamp(new object(), 1);
        original.ColorCount = 1;
        original.Colors[0].Slot = 2;
        var found = original;
        found.Colors[0].Resolution = found.Colors[0].Resolution with { Extent = new(64, 32) };
        typeof(RenderRecorder).GetMethod("NoteFoundTargets", flags)!.Invoke(recorder, [original, found]);
        var kept = typeof(RenderRecorder).GetField("_inPlace", flags)!.GetValue(recorder)!;
        var token = new DrawScopeToken(1, 2, 3);
        kept.GetType().GetField("Valid")!.SetValue(kept, true);
        kept.GetType().GetField("PixelActive")!.SetValue(kept, original.PixelActive);
        kept.GetType().GetField("Token")!.SetValue(kept, token);
        var match = typeof(RenderRecorder).GetMethod("RepeatsPreviousTargets", flags)!;
        bool Repeats(DrawState draw, DrawScopeToken scope) => (bool)match.Invoke(recorder, [new ResolvedDraw(), draw, scope, 0u])!;
        Assert.True(Repeats(original, token));
        Assert.False(Repeats(original, token with { Metadata = 4 }));
        var current = original;
        current.Colors[0].Slot = 3;
        Assert.False(Repeats(current, token));
        current = original;
        current.Targets = current.Targets.Next();
        Assert.True(Repeats(current, token));
        current.Colors[0].Resolution = found.Colors[0].Resolution;
        Assert.False(Repeats(current, token));
        var nonreflexive = original.Colors[0].Resolution.Request;
        nonreflexive.View = nonreflexive.View with { MinLod = float.NaN };
        original.Colors[0].Resolution = original.Colors[0].Resolution with { Request = nonreflexive };
        typeof(RenderRecorder).GetMethod("NoteFoundTargets", flags)!.Invoke(recorder, [original, original]);
        Assert.False(Repeats(original, token));
    }

    private uint TargetLayoutVersion() =>
        ((DrawResolution)typeof(RenderExecutor).GetField("_drawResolution", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(_executor)!).TargetVersion;

    [Fact]
    public void Pipeline_IsKeptUntilSomethingItIsBuiltFromChanges()
    {
        var banks = Banks(withDepth: true);
        _executor.DrawIndexed(1, banks, Indexed(3));
        _executor.DrawIndexed(1, banks, Indexed(3));
        Assert.Single(_pipelines.PipelineRequests);
        Assert.Equal(2, _host.Calls.Count(static call => call.StartsWith("bind_pipeline", StringComparison.Ordinal)));

        banks.MarkWritten(RegisterStamps.ContextBits);
        _executor.DrawIndexed(1, banks, Indexed(3));
        Assert.Equal(2, _pipelines.PipelineRequests.Count);

        _executor.DrawIndexed(1, Banks(withDepth: true), Indexed(3));
        Assert.Equal(3, _pipelines.PipelineRequests.Count);
    }

    // A draw reaches the slices after the first one of a view only when the shader or the draw selects a slice.
    [Theory]
    [InlineData(5u, 35u, 6u)]
    [InlineData(0x1005u, 0x1FFFu, 0x1006u)]
    [InlineData(5u, 5u, 0u)]
    public void TargetLayout_KnowsTheSlicesTheDrawCanReach(uint first, uint last, uint reachedLayers)
    {
        var banks = Banks(withDepth: true);
        banks.Context.ColorTargets[0] = RegisterWords.Color(ColorBase, 64, 64, sliceStart: first, sliceMax: last);
        banks.Context.DepthTarget = banks.Context.DepthTarget with
        {
            DepthView = (first & 0x1FFF) | ((last & 0x7FF) << 13) | ((last >> 11) << 30),
        };
        foreach (var (vertexOutput, drawPayload, reached) in new[] { (0u, 0u, reachedLayers), (1u << 18, 0u, 0u), (0u, 1u, reachedLayers), (0u, 1u << 1, 0u) })
        {
            banks.Context.ShaderInterface.VertexOutputControl = vertexOutput;
            banks.Context.ShaderInterface.DrawPayloadControl = drawPayload;
            banks.MarkWritten(1u << (int)RegisterStamp.ShaderInterface);
            Assert.True(_executor.DrawHasTargets(banks));
            var layout = (DrawResolution)typeof(RenderExecutor).GetField("_drawResolution", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_executor)!;
            foreach (var request in new[] { layout.Colors[0].Request, layout.Depth!.Value.Target.Request })
            {
                Assert.Equal((reached, last + 1), (request.ReachedLayers, request.Description.Resources.Layers));
            }
        }
    }

    [Fact]
    public void TargetLayout_BelongsToItsBanks()
    {
        var first = Banks();
        var second = Banks();
        second.Context.ColorTargets[0] = RegisterWords.Color(SecondColorBase, 32, 32);
        _executor.DrawIndexed(1, first, Indexed(3));
        _executor.DrawIndexed(1, second, Indexed(3));
        _executor.DrawIndexed(1, first, Indexed(3));

        Assert.Equal(2, _host.Calls.Count(static call => call.StartsWith("begin_rendering 64x64x1", StringComparison.Ordinal)));
        Assert.Single(_host.Calls, static call => call.StartsWith("begin_rendering 32x32x1", StringComparison.Ordinal));
    }

    [Fact]
    public void DynamicState_FollowsAViewportWrite()
    {
        var banks = Banks();
        _executor.DrawIndexed(1, banks, Indexed(3));
        _executor.DrawIndexed(1, banks, Indexed(3));
        Assert.Equal(_host.DynamicStates[0], _host.DynamicStates[1]);

        banks.Context.ScreenViewport.Primary = banks.Context.ScreenViewport.Primary with { XScale = 16, XOffset = 16 };
        banks.MarkWritten(1u << (int)RegisterStamp.ContextDynamic);
        _executor.DrawIndexed(1, banks, Indexed(3));

        Assert.Equal(3, _host.DynamicStates.Count);
        Assert.Equal(32f, _host.DynamicStates[2].ViewportWidth);
        Assert.NotEqual(_host.DynamicStates[1], _host.DynamicStates[2]);
    }

    // The next flush or wait of the guest orders what a draw stores, unless the guest orders the pixels of its draws without one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShaderBufferWrites_EndRenderingAndBarrierAfterADrawWithOrderedPixels(bool ordered)
    {
        var written = new BufferResourceInfo(false, true, false, false, false, 4);
        var descriptor = BufferDescriptor(VertexBase, 4, 16);
        _pipelines.Graphics = Programs(
            vertexStage: Stage(Program(ShaderStageKind.Vertex, buffers: [written]), buffers: [descriptor]),
            pixelStage: Stage(Program(ShaderStageKind.Pixel, buffers: [written]), buffers: [descriptor]));
        var banks = Banks();
        banks.Context.ShaderInterface.DepthShaderControl = DepthShaderControlRegisters.Decode(ordered ? 1u << 16 : 0);
        _executor.DrawIndexed(1, banks, Indexed(3));

        if (ordered) AssertOrder("draw_indexed 3 1 0 0 0", "end_rendering", $"write_barrier {PipelineStageFlags.VertexShaderBit | PipelineStageFlags.FragmentShaderBit}", "reset_bindings");
        else Assert.DoesNotContain(_host.Calls, call => call.StartsWith("write_barrier", StringComparison.Ordinal));
    }

    [Fact]
    public void ShaderBufferWrites_WithoutAnAddressOrFootprintNeedNoBarrier()
    {
        var written = new BufferResourceInfo(false, true, false, false, false, 4);
        _pipelines.Graphics = Programs(vertexStage: Stage(Program(ShaderStageKind.Vertex, buffers: [written]), buffers: [BufferDescriptor(0, 4, 16)]));
        _executor.DrawIndexed(1, Banks(), Indexed(3));
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("write_barrier", StringComparison.Ordinal));

        _pipelines.Graphics = Programs(vertexStage: Stage(Program(ShaderStageKind.Vertex, buffers: [written]), buffers: [BufferDescriptor(VertexBase, 4, 0)]));
        _executor.DrawIndexed(1, Banks(), Indexed(3));
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("write_barrier", StringComparison.Ordinal));
    }

    [Fact]
    public void DeviceAddresses_ArePreparedAfterBindingPreparationAndBeforeResources()
    {
        _pipelines.Graphics = Programs(pixelStage: Stage(Program(ShaderStageKind.Pixel, usesDeviceAddresses: true)));
        _executor.DrawIndexed(1, Banks(), Indexed(3));

        AssertOrder("prepare_bindings Vertex", "prepare_bindings Pixel", "prepare_device_addresses", "bind_resources 1", "bind_resources 2", "obtain");
    }
}
