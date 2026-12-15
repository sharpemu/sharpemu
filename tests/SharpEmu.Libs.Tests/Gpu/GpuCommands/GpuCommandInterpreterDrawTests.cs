// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.GpuCommands;

public sealed class GpuCommandInterpreterDrawTests
{
    private const uint Nop = PacketOpcode.Nop;
    private const ulong Indices = StreamRunner.DataAddress;
    private const ulong Arguments = StreamRunner.TableAddress;

    private static uint[] SetBase(ulong address, bool dispatch)
    {
        var packet = StreamRunner.Packet(PacketOpcode.SetBase, 1, StreamRunner.Low(address), StreamRunner.High(address));
        if (dispatch)
        {
            packet[0] |= 2u;
        }

        return packet;
    }

    [Fact]
    public void DrawIndex2_PassesTheIndexStateAndInstances()
    {
        var runner = new StreamRunner();

        runner.Run(
            StreamRunner.Packet(PacketOpcode.IndexType, 1),
            StreamRunner.Packet(PacketOpcode.NumInstances, 4),
            StreamRunner.Packet(PacketOpcode.DrawIndex2, 100, StreamRunner.Low(Indices), StreamRunner.High(Indices), 60, 0x20));

        var draw = Assert.Single(runner.Host.IndexedDraws);
        Assert.Equal(60u, draw.IndexCount);
        Assert.Equal(Indices, draw.IndexAddress);
        Assert.Equal(1u, draw.IndexTypeAndSize);
        Assert.Equal(4u, draw.InstanceCount);
        Assert.Equal(PacketOpcode.DrawIndex2, draw.Opcode);
        Assert.Equal(StreamRunner.CommandAddress + 16, draw.PacketAddress);
        Assert.Contains("indexed draw is not supported", runner.RunExpectingFatal(StreamRunner.Packet(PacketOpcode.DrawIndex2, 10, 0, 0, 60, 0)).Message);
    }

    [Fact]
    public void DrawPreamble_UsesTheLongForm()
    {
        var runner = new StreamRunner();

        runner.Run(StreamRunner.Packet(PacketOpcode.DispatchDrawPreamble, 30, StreamRunner.Low(Indices), StreamRunner.High(Indices), 8, 0, 0, 3, 0xA0));

        var draw = Assert.Single(runner.Host.IndexedDraws);
        Assert.Equal(30u, draw.IndexCount);
        Assert.Equal(3u, draw.InstanceCount);
    }

    [Fact]
    public void DrawIndexOffset_AddsTheScaledOffsetToTheIndexBase()
    {
        var runner = new StreamRunner();

        runner.Run(
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexType, 1),
            StreamRunner.Packet(PacketOpcode.DrawIndexOffset2, 100, 5, 20, 0));

        var draw = Assert.Single(runner.Host.IndexedDraws);
        Assert.Equal(Indices + 20, draw.IndexAddress);
        Assert.Equal(5u, runner.Interpreter.DrawIndexOffset);
    }

    [Theory]
    [InlineData(3u, 3u, 0x40000000u)]
    [InlineData(3u, 3u, 1u)]
    [InlineData(2u, 3u, 0u)]
    public void DrawIndexOffsetRejectsInvalidPacketFlagsAndCounts(uint maximumIndexCount, uint indexCount, uint initiator)
    {
        var runner = new StreamRunner();
        var failure = runner.RunExpectingFatal(StreamRunner.Packet(
            PacketOpcode.DrawIndexOffset2, maximumIndexCount, 0, indexCount, initiator));
        Assert.Contains("offset draw is not supported", failure.Message);
        Assert.Empty(runner.Host.IndexedDraws);
    }

    [Fact]
    public void DrawAuto_NativeWrappedAndMultiAuto()
    {
        var runner = new StreamRunner();

        runner.Run(
            StreamRunner.Packet(PacketOpcode.DrawIndexAuto, 12, 0x22),
            StreamRunner.CustomPacket(Nop, PacketCustomCode.DrawIndexAuto, 0, 0, 0, 0, 0, 0),
            StreamRunner.CustomPacket(Nop, PacketCustomCode.DrawIndexAuto, 7, 0, 0, 0, 0, 0),
            StreamRunner.Packet(PacketOpcode.DrawIndexMultiAuto, 0, 0, 3u << 21));

        Assert.Equal(new uint[] { 12, 7, 3 }, runner.Host.AutoDraws.Select(draw => draw.VertexCount));
        Assert.Contains("auto draw flags", runner.RunExpectingFatal(StreamRunner.Packet(PacketOpcode.DrawIndexAuto, 1, 0x1)).Message);
    }

    [Theory]
    // By default a record read on the CPU passes its instance count on, as hardware CP indirect draws do.
    [InlineData(null, 2u)]
    [InlineData("1", 2u)]
    // SHARPEMU_INDIRECT_INSTANCE_INHERIT=0: the direct draw after them keeps the explicit NUM_INSTANCES.
    [InlineData("0", 4u)]
    public void IndirectDraws_ReadArgumentsFromMemoryAndPassTheInstanceCountOn(string? mode, uint laterInstances)
    {
        var runner = new StreamRunner();
        runner.Interpreter.IndirectInstanceInherit = GpuCommandInterpreter.ParseIndirectInstanceInheritance(mode);
        runner.Host.WriteWords(Arguments, new uint[] { 9, 3, 1, 2 });
        runner.Host.WriteWords(Arguments + 16, new uint[] { 50, 2, 4, 7, 1 });

        runner.Run(
            StreamRunner.Packet(PacketOpcode.NumInstances, 4),
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexType, 0),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, 40),
            StreamRunner.Packet(PacketOpcode.DrawIndirect, 0, 0, 0, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 16, 0, 0, 0x22),
            StreamRunner.Packet(PacketOpcode.DrawIndexAuto, 5, 0));

        var auto = runner.Host.AutoDraws[0];
        Assert.Equal((9u, 3u, 1u, 2u, DrawOffsetSource.IndirectArguments), (auto.VertexCount, auto.InstanceCount, auto.FirstVertex, auto.FirstInstance, auto.OffsetSource));
        var indexed = Assert.Single(runner.Host.IndexedDraws);
        Assert.Equal(40u, indexed.IndexCount);
        Assert.Equal(Indices + 8, indexed.IndexAddress);
        Assert.Equal(7, indexed.BaseVertex);
        Assert.Equal(2u, indexed.InstanceCount);
        Assert.Equal(laterInstances, runner.Host.AutoDraws[1].InstanceCount);

        Assert.Contains("initiator is not supported", runner.RunExpectingFatal(StreamRunner.Packet(PacketOpcode.DrawIndirect, 0, 0, 0, 3)).Message);
        Assert.Contains("arguments base is zero", new StreamRunner().RunExpectingFatal(StreamRunner.Packet(PacketOpcode.DrawIndirect, 0, 0, 0, 2)).Message);
    }

    // The CP writes the start vertex or base vertex and the start instance to the registers the packet names (0x280
    // names none); the shader adds them to its vertex and instance ids, so the draw counts those from 0.
    [Fact]
    public void IndirectDraws_WriteTheRegistersThePacketNames()
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Host.WriteWords(Arguments, new uint[] { 9, 3, 1, 2 });
        runner.Host.WriteWords(Arguments + 16, new uint[] { 50, 2, 4, 7, 5 });
        var seen = new List<(uint BaseVertex, uint StartInstance)>();
        runner.Host.OnDraw = () => seen.Add((runner.Interpreter.Registers.Shader[0xA9], runner.Interpreter.Registers.Shader[0xA8]));

        runner.Run(
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexType, 0),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, 40),
            StreamRunner.Packet(PacketOpcode.DrawIndirect, 0, 0xA9, 0xA8, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 16, 0xA9, 0xA8, 0x22),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 16, 0x280, 0xA8, 0x22));

        Assert.Equal(new[] { (1u, 2u), (7u, 5u), (7u, 5u) }, seen);
        var auto = Assert.Single(runner.Host.AutoDraws);
        Assert.Equal((9u, 3u, 0u, 0u), (auto.VertexCount, auto.InstanceCount, auto.FirstVertex, auto.FirstInstance));
        // The registers need the arguments, so they are read here although the host could leave them on the GPU.
        Assert.All(runner.Host.IndexedDraws, draw => Assert.Equal(0ul, draw.IndirectArgumentsAddress));
        Assert.Equal((Indices + 8, 0, 0u), (runner.Host.IndexedDraws[0].IndexAddress, runner.Host.IndexedDraws[0].BaseVertex, runner.Host.IndexedDraws[0].FirstInstance));
        // A base the packet names no register for still reaches the draw.
        Assert.Equal((7, 0u), (runner.Host.IndexedDraws[1].BaseVertex, runner.Host.IndexedDraws[1].FirstInstance));
        // The draw says which values are in registers.
        Assert.Equal((true, true), (auto.FirstVertexInRegister, auto.FirstInstanceInRegister));
        Assert.Equal((true, true), (runner.Host.IndexedDraws[0].BaseVertexInRegister, runner.Host.IndexedDraws[0].FirstInstanceInRegister));
        Assert.Equal((false, true), (runner.Host.IndexedDraws[1].BaseVertexInRegister, runner.Host.IndexedDraws[1].FirstInstanceInRegister));
    }

    [Fact]
    public void IndirectMulti_WritesTheDrawIndexWhenEnabled()
    {
        var runner = new StreamRunner();
        runner.Host.WriteWords(Arguments, new uint[] { 1, 1, 0, 3, 2, 1, 0, 4 });
        var seen = new List<(uint StartInstance, uint DrawIndex)>();
        runner.Host.OnDraw = () => seen.Add((runner.Interpreter.Registers.Shader[0xA8], runner.Interpreter.Registers.Shader[0xAA]));

        runner.Run(
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.DrawIndirectMulti, 0, 0xAAu << 16 | 0x280, 0xA8u | 1u << 27, 0, 2, 0, 0, 16, 2));

        Assert.Equal(new[] { (3u, 0u), (4u, 1u) }, seen);
        Assert.Equal(new uint[] { 1, 2 }, runner.Host.AutoDraws.Select(draw => draw.VertexCount));
        Assert.All(runner.Host.AutoDraws, draw => Assert.Equal(0u, draw.FirstInstance));
    }

    // The draw index is the draw's ordinal, so a packet that names only it leaves the arguments on the GPU.
    [Fact]
    public void IndexedIndirectMulti_KeepsArgumentsOnTheGpuWhenOnlyTheDrawIndexIsNamed()
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        var seen = new List<uint>();
        runner.Host.OnDraw = () => seen.Add(runner.Interpreter.Registers.Shader[0xA8]);

        runner.Run(
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexType, 0),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, 40),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirectMulti, 16, 0xA8u << 16 | 0x280, 0x280u | 1u << 27, 0, 2, 0, 0, 32, 2));

        Assert.Equal(new uint[] { 0, 1 }, seen);
        Assert.Equal(new[] { Arguments + 16, Arguments + 48 }, runner.Host.IndexedDraws.Select(draw => draw.IndirectArgumentsAddress));
        Assert.DoesNotContain(runner.Host.GuestReads, address => address >= Arguments && address < Arguments + 80);
    }

    // A start instance in the vertex program's live user data leaves the arguments on the GPU as a draw index does, so the
    // draws never wait for the GPU work that wrote them.
    [Fact]
    public void IndirectMulti_KeepsArgumentsOnTheGpuWhenTheStartInstanceIsInLiveUserData()
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        const uint gs0 = ShaderRegisterOffset.SpiShaderUserDataGs0;

        runner.Run(
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.SpiShaderPgmRsrc2Gs, 4u << 1),
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexType, 0),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, 40),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirectMulti, 16, (gs0 + 3) << 16 | 0x280, (gs0 + 2) | 1u << 27, 0, 2, 0, 0, 32, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndirectMulti, 0, 0x280, gs0 + 1, 0, 2, 0, 0, 16, 2));

        Assert.Equal(new[] { Arguments + 16, Arguments + 48 }, runner.Host.IndexedDraws.Select(draw => draw.IndirectArgumentsAddress));
        Assert.All(runner.Host.IndexedDraws, draw => Assert.Equal((2, false), (draw.StartInstanceUserData, draw.FirstInstanceInRegister)));
        Assert.Equal(new[] { Arguments, Arguments + 16 }, runner.Host.AutoDraws.Select(draw => draw.IndirectArgumentsAddress));
        Assert.All(runner.Host.AutoDraws, draw => Assert.Equal((1, false), (draw.StartInstanceUserData, draw.FirstInstanceInRegister)));
        Assert.Equal(1u, runner.Interpreter.Registers.Shader[gs0 + 3]);
        Assert.DoesNotContain(runner.Host.GuestReads, address => address >= Arguments && address < Arguments + 80);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0x20u)]
    [InlineData(0x22u)]
    public void IndexedIndirectDraws_LeaveArgumentsOnTheGpuWhenTheHostCan(uint initiator)
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Host.WriteWords(Arguments + 16, new uint[] { 50, 2, 4, 7, 1 });

        runner.Run(
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexType, 0),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, 40),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 16, 0, 0, initiator));

        var indexed = Assert.Single(runner.Host.IndexedDraws);
        Assert.Equal((40u, Indices, Arguments + 16, DrawOffsetSource.IndirectArguments),
            (indexed.IndexCount, indexed.IndexAddress, indexed.IndirectArgumentsAddress, indexed.OffsetSource));
        Assert.DoesNotContain(runner.Host.GuestReads, address => address >= Arguments + 16 && address < Arguments + 36);

        // By default a later direct draw does not read a record resolved on the GPU and keeps its instance count.
        runner.Run(StreamRunner.Packet(PacketOpcode.DrawIndexAuto, 5, 0));
        Assert.Equal(1u, runner.Host.AutoDraws[0].InstanceCount);
        Assert.DoesNotContain(runner.Host.GuestReads, address => address >= Arguments + 16 && address < Arguments + 36);

        // 8-bit indices are expanded on the CPU, so their counts are read at once.
        runner.Run(
            StreamRunner.Packet(PacketOpcode.IndexType, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 16, 0, 0, initiator));
        Assert.Equal(0ul, runner.Host.IndexedDraws[1].IndirectArgumentsAddress);
        Assert.Equal(40u, runner.Host.IndexedDraws[1].IndexCount);
    }

    // A non-indexed indirect draw that names no register leaves its arguments on the GPU too.
    [Fact]
    public void AutoIndirectDraws_LeaveArgumentsOnTheGpuWhenTheHostCan()
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Host.WriteWords(Arguments, new uint[] { 9, 3, 1, 2 });

        runner.Run(
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.DrawIndirect, 0, 0x280, 0, 2));

        var auto = Assert.Single(runner.Host.AutoDraws);
        Assert.Equal((Arguments, DrawOffsetSource.IndirectArguments), (auto.IndirectArgumentsAddress, auto.OffsetSource));
        Assert.DoesNotContain(runner.Host.GuestReads, address => address >= Arguments && address < Arguments + 16);

        // By default a later direct draw does not read the record and keeps its instance count.
        runner.Run(StreamRunner.Packet(PacketOpcode.DrawIndexAuto, 5, 0));
        Assert.Equal(1u, runner.Host.AutoDraws[1].InstanceCount);
    }

    // SHARPEMU_INDIRECT_INSTANCE_INHERIT=1: a later draw inherits the count of a record resolved on the GPU, read from
    // the record only then.
    [Fact]
    public void IndirectInstanceInherit_PassesTheGpuRecordCountToLaterDraws()
    {
        var runner = new StreamRunner();
        runner.Interpreter.IndirectInstanceInherit = GpuCommandInterpreter.IndirectInstanceInheritance.All;
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Host.WriteWords(Arguments, new uint[] { 9, 3, 1, 2 });

        runner.Run(
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.DrawIndirect, 0, 0x280, 0, 2));
        Assert.DoesNotContain(runner.Host.GuestReads, address => address >= Arguments && address < Arguments + 16);

        runner.Run(StreamRunner.Packet(PacketOpcode.DrawIndexAuto, 5, 0));
        Assert.Equal(3u, runner.Host.AutoDraws[1].InstanceCount);
    }

    // A record read on the CPU with no instances draws nothing, rather than NUM_INSTANCES instances.
    [Fact]
    public void IndirectDraws_WithZeroInstancesDrawNothing()
    {
        var runner = new StreamRunner();
        runner.Host.WriteWords(Arguments, new uint[] { 9, 0, 1, 2 });
        runner.Host.WriteWords(Arguments + 16, new uint[] { 50, 0, 4, 7, 1 });

        runner.Run(
            StreamRunner.Packet(PacketOpcode.NumInstances, 4),
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexType, 0),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, 40),
            StreamRunner.Packet(PacketOpcode.DrawIndirect, 0, 0, 0, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 16, 0, 0, 0x22));

        Assert.Empty(runner.Host.AutoDraws);
        Assert.Empty(runner.Host.IndexedDraws);
    }

    [Fact]
    public void SubmittedRegisterTableFeedsTheFollowingIndexedRun()
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Host.IndexedRuns = [];
        runner.Host.WriteWords(Indices, [0x10u, 17u]);
        var stream = StreamRunner.Concat(SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.SetUserConfigRegister, UserConfigRegisterOffset.VgtPrimitiveType, 4),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, 40),
            StreamRunner.Packet(PacketOpcode.SetShaderRegisterIndirect, StreamRunner.Low(Indices), StreamRunner.High(Indices), 0, 1),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 64, 0, 0, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 96, 0, 0, 2));
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(stream.AsSpan()).ToArray();
        // The two draws straddle a page boundary in the submitted command bytes.
        var address = StreamRunner.CommandAddress + 4096 - (ulong)bytes.Length + 5 * sizeof(uint);
        Assert.Equal(SubmissionProgress.Complete, runner.Interpreter.Process(runner.Commands, address, (uint)stream.Length, bytes));
        Assert.Equal(17u, runner.Interpreter.Registers.Shader[0x10]);
        Assert.Equal(new uint[] { 0, 32 }, Assert.Single(runner.Host.IndexedRuns));
    }

    [Fact]
    public void IndexedRunKeepsArgumentOrderAndStopsBeforeAnotherPageOrRegisterWrite()
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Host.IndexedRuns = [];
        var address = (Arguments + 4095) & ~4095ul;
        runner.Host.WriteWords(address + 0x1000, new uint[] { 3, 1, 0, 0, 0 });

        runner.Run(
            SetBase(address, dispatch: false),
            StreamRunner.Packet(PacketOpcode.SetUserConfigRegister, UserConfigRegisterOffset.VgtPrimitiveType, 4),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, 40),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 0, 0, 0, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 64, 0, 0, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 32, 0, 0, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 32, 0, 0, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 0xFF0, 0, 0, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 0x1000, ShaderRegisterOffset.SpiShaderUserDataGs0, 0, 2));

        Assert.Equal(new uint[] { 0, 64, 32, 32 }, Assert.Single(runner.Host.IndexedRuns));
        Assert.Equal(new ulong[] { address + 0xFF0, 0 }, runner.Host.IndexedDraws.Select(draw => draw.IndirectArgumentsAddress));
        Assert.DoesNotContain(runner.Host.GuestReads, read => read >= address && read < address + 0xFF0);
    }

    [Fact]
    public void IndexedRunWithASelfOverwrittenOperandUsesItsSavedCountUntilSync()
    {
        var runner = new StreamRunner();
        runner.Host.ArgumentWrites = new();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Host.IndexedRuns = [];
        runner.Host.WriteWords(Arguments, [3, 1, 0, 0, 0]);
        runner.Host.OnDraw = () =>
        {
            runner.Host.OnDraw = null;
            Assert.True(runner.Interpreter.IndirectArguments!.BeforeShaderWrite(Arguments + 19, 1));
            runner.Host.PendingGpuValues[Arguments] = 7 | (1UL << 32);
        };
        var first = StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 0, 0, 0, 2);
        var next = StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 32, 0, 0, 2);
        var extent = StreamRunner.Packet(PacketOpcode.IndexBufferSize, 40);
        runner.Run(SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.SetUserConfigRegister, UserConfigRegisterOffset.VgtPrimitiveType, 4),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            extent, first, extent, first, next, StreamRunner.Packet(PacketOpcode.PfpSyncMe, 0), first, next);

        Assert.Equal([0u, 32u], Assert.Single(runner.Host.IndexedRuns));
        Assert.Equal(3, runner.Host.IndexedDraws.Count);
        Assert.Equal((0UL, 3u), (runner.Host.IndexedDraws[1].IndirectArgumentsAddress, runner.Host.IndexedDraws[1].IndexCount));
    }

    [Fact]
    public void RefusedIndexedRunLeavesEachIndirectDrawForTheNormalHandler()
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Run(
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.SetUserConfigRegister, UserConfigRegisterOffset.VgtPrimitiveType, 4),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, 40),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 16, 0, 0, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 48, 0, 0, 2));

        Assert.Equal(new ulong[] { Arguments + 16, Arguments + 48 }, runner.Host.IndexedDraws.Select(draw => draw.IndirectArgumentsAddress));
        Assert.Equal(runner.Host.IndexedDraws[0].PacketAddress + 20, runner.Host.IndexedDraws[1].PacketAddress);
    }

    [Theory]
    [InlineData(0u, 1u << 25)]
    [InlineData(1u, 1u << 24)]
    public void OversizedIndirectIndexRangesStayBounded(uint type, uint count)
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Run(SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexType, type),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, uint.MaxValue),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 16, 0, 0, 2));
        var draw = Assert.Single(runner.Host.IndexedDraws);
        Assert.Equal(count, draw.IndexCount);
        Assert.False(draw.UnboundedIndexBuffer);
        Assert.Equal(uint.MaxValue, runner.Interpreter.IndexBufferSize);
    }

    [Fact]
    public void UnsizedIndexedIndirectDraws_LearnTheIndexRangeBeforeUsingTheGpu()
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Host.WriteWords(Arguments + 16, new uint[] { 3, 1, 2, 0, 0 });
        var draw = new[]
        {
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexType, 0),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 16, 0, 0, 0x22),
        };

        runner.Run(draw);
        runner.Run(draw);

        Assert.Equal(2, runner.Host.IndexedDraws.Count);
        Assert.Equal((3u, Indices + 4, 0ul), (runner.Host.IndexedDraws[0].IndexCount, runner.Host.IndexedDraws[0].IndexAddress, runner.Host.IndexedDraws[0].IndirectArgumentsAddress));
        var learned = runner.Host.IndexedDraws[1];
        Assert.Equal((Arguments + 16, Indices, true), (learned.IndirectArgumentsAddress, learned.IndexAddress, learned.UnboundedIndexBuffer));
        Assert.Equal((uint)(((Indices + 10 + 0x3FFF) & ~0x3FFFul) - Indices) / 2, learned.IndexCount);
    }

    [Fact]
    public void IndirectMulti_LoopsOverTheStrideAndTheCountAddress()
    {
        var runner = new StreamRunner();
        var countAddress = StreamRunner.LabelAddress;
        runner.Host.WriteWords(Arguments, new uint[] { 1, 1, 0, 0, 0, 0, 0, 0, 2, 1, 0, 0, 0, 0, 0, 0, 3, 1, 0, 0 });
        runner.Host.WriteDword(countAddress, 2);

        runner.Run(
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.DrawIndirectMulti, 0, 0, 0, 1u << 30, 5, StreamRunner.Low(countAddress), StreamRunner.High(countAddress), 32, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndirectMulti, 0, 0, 0, 0, 0, 0, 0, 32, 2));

        Assert.Equal(new uint[] { 1, 2 }, runner.Host.AutoDraws.Select(draw => draw.VertexCount));
        Assert.Contains("stride is smaller", runner.RunExpectingFatal(StreamRunner.Packet(PacketOpcode.DrawIndirectMulti, 0, 0, 0, 0, 1, 0, 0, 8, 2)).Message);
    }

    // A base vertex or start instance in one of the vertex program's live user data registers stays in the arguments: the
    // draw names that user data (the program stores gl_BaseVertex or gl_BaseInstance there), the register is not written,
    // and the host can keep the arguments on the GPU, where a shader may have written them. A value named in a register
    // the program does not load is written as the CP would, so those draws read their arguments here.
    [Fact]
    public void IndirectDraws_NameTheLiveUserRegistersOfTheirBaseVertexAndStartInstance()
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Host.WriteWords(Arguments, new uint[] { 9, 3, 1, 2 });
        runner.Host.WriteWords(Arguments + 16, new uint[] { 50, 2, 4, 7, 1 });
        const uint gs0 = ShaderRegisterOffset.SpiShaderUserDataGs0;

        runner.Run(
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.SpiShaderPgmRsrc2Gs, 4u << 1),
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(Indices), StreamRunner.High(Indices)),
            StreamRunner.Packet(PacketOpcode.IndexType, 0),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, 40),
            StreamRunner.Packet(PacketOpcode.DrawIndirect, 0, gs0 + 3, gs0, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 16, 0x280, gs0 + 2, 0x22),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 16, 0x280, gs0 + 9, 0x22),
            StreamRunner.Packet(PacketOpcode.DrawIndirect, 0, gs0 + 9, 0x280, 2),
            StreamRunner.Packet(PacketOpcode.IndexType, 2),
            StreamRunner.Packet(PacketOpcode.DrawIndexIndirect, 16, gs0 + 3, gs0 + 1, 0x22));

        Assert.Equal(2, runner.Host.AutoDraws.Count);
        var gpu = runner.Host.AutoDraws[0];
        Assert.Equal((Arguments, false, 3), (gpu.IndirectArgumentsAddress, gpu.FirstVertexInRegister, gpu.BaseVertexUserData));
        Assert.Equal((false, 0), (gpu.FirstInstanceInRegister, gpu.StartInstanceUserData));
        // A base vertex in a register the program does not load: the arguments are read and the register written.
        var written = runner.Host.AutoDraws[1];
        Assert.Equal((0ul, 0u, true, -1), (written.IndirectArgumentsAddress, written.FirstVertex, written.FirstVertexInRegister, written.BaseVertexUserData));
        Assert.Equal(3, runner.Host.IndexedDraws.Count);
        var indexed = runner.Host.IndexedDraws;
        Assert.Equal((Arguments + 16, 0u, false, 2),
            (indexed[0].IndirectArgumentsAddress, indexed[0].FirstInstance, indexed[0].FirstInstanceInRegister, indexed[0].StartInstanceUserData));
        Assert.Equal((0ul, 0u, true, -1),
            (indexed[1].IndirectArgumentsAddress, indexed[1].FirstInstance, indexed[1].FirstInstanceInRegister, indexed[1].StartInstanceUserData));
        // Byte indices have no GPU index range, so the arguments are read; the base vertex and start instance still go to
        // the draw, which names their user data.
        Assert.Equal((0ul, 1u, false, 1),
            (indexed[2].IndirectArgumentsAddress, indexed[2].FirstInstance, indexed[2].FirstInstanceInRegister, indexed[2].StartInstanceUserData));
        Assert.Equal((7, false, 3), (indexed[2].BaseVertex, indexed[2].BaseVertexInRegister, indexed[2].BaseVertexUserData));
        var shader = runner.Interpreter.Registers.Shader;
        Assert.False(shader.ContainsKey(gs0) || shader.ContainsKey(gs0 + 1) || shader.ContainsKey(gs0 + 2) || shader.ContainsKey(gs0 + 3));
        Assert.Equal(1u, shader[gs0 + 9]);
    }

    // A tessellation or mesh stage reads the base vertex from its register, so a draw with one still writes it.
    [Fact]
    public void ATessellatedIndirectDraw_WritesTheBaseVertexRegisterInItsUserData()
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Host.WriteWords(Arguments, new uint[] { 9, 3, 1, 2 });
        const uint gs0 = ShaderRegisterOffset.SpiShaderUserDataGs0;

        runner.Run(
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.SpiShaderPgmRsrc2Gs, 4u << 1),
            StreamRunner.Packet(PacketOpcode.SetContextRegister, ContextRegisterOffset.VgtShaderStagesEn, 0x5),
            SetBase(Arguments, dispatch: false),
            StreamRunner.Packet(PacketOpcode.DrawIndirect, 0, gs0 + 3, 0x280, 2));

        var auto = Assert.Single(runner.Host.AutoDraws);
        Assert.Equal((0ul, true, -1), (auto.IndirectArgumentsAddress, auto.FirstVertexInRegister, auto.BaseVertexUserData));
        Assert.Equal(1u, runner.Interpreter.Registers.Shader[gs0 + 3]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverwrittenIndirectDrawUsesTheEntireFetchedRecord(bool indexed)
    {
        var runner = new StreamRunner();
        runner.Host.ArgumentWrites = new();
        runner.Host.ResolvesIndirectDrawOnGpu = true;
        runner.Host.WriteWords(Arguments, [3, 2, 1, 4, 5]);
        runner.Host.OnDraw = () =>
        {
            runner.Host.OnDraw = null;
            runner.Interpreter.IndirectArguments!.BeforeShaderWrite(Arguments + 3, 1);
            // The shader's write reaches GPU memory; the CPU-written record's backing keeps its counts until a read lands it.
            runner.Host.PendingGpuValues[Arguments] = 9 | (6UL << 32);
            runner.Host.PendingGpuValues[Arguments + 8] = 4 | (8UL << 32);
            runner.Host.PendingGpuValues[Arguments + 16] = 2;
        };
        var draw = StreamRunner.Packet(indexed ? PacketOpcode.DrawIndexIndirect : PacketOpcode.DrawIndirect, 0, 0, 0, 2);
        runner.Run(SetBase(Arguments, dispatch: false), StreamRunner.Packet(PacketOpcode.IndexBase, (uint)Indices, 0),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, 32), draw, draw);
        if (indexed)
        {
            var draws = runner.Host.IndexedDraws;
            Assert.Equal(Arguments, draws[0].IndirectArgumentsAddress);
            Assert.Equal((0UL, 3u, 2u, Indices + 2, 4, 5u), (draws[1].IndirectArgumentsAddress,
                draws[1].IndexCount, draws[1].InstanceCount, draws[1].IndexAddress, draws[1].BaseVertex, draws[1].FirstInstance));
        }
        else
        {
            var draws = runner.Host.AutoDraws;
            Assert.Equal(Arguments, draws[0].IndirectArgumentsAddress);
            Assert.Equal((0UL, 3u, 2u, 1u, 4u), (draws[1].IndirectArgumentsAddress,
                draws[1].VertexCount, draws[1].InstanceCount, draws[1].FirstVertex, draws[1].FirstInstance));
        }
    }

    [Fact]
    public void ArgumentWritesInvalidateOverlappingReadsAcrossQueues()
    {
        var first = new StreamRunner();
        first.Host.ArgumentWrites = new();
        var other = new StreamRunner(1, first.Host);
        var a = first.Interpreter.IndirectArguments!;
        var b = other.Interpreter.IndirectArguments!;
        first.Host.WriteWords(Arguments, [3, 1, 1]);
        Assert.Null(a.Fetch(Arguments, 12));
        Assert.True(a.BeforeShaderWrite(Arguments + 11, 1, (Arguments, 12)));
        Assert.Null(b.Fetch(Arguments, 12));
        Assert.False(b.BeforeShaderWrite(Arguments + 12, 4));
        first.Host.ArgumentWrites.Invalidate(Arguments + 12, 4);
        Assert.Equal(3u, BitConverter.ToUInt32(a.Fetch(Arguments, 12)!));
        // A same-value CPU store or a DMA landing invalidates every intersecting candidate.
        first.Host.ArgumentWrites.Invalidate(Arguments + 11, 4);
        Assert.Null(a.Fetch(Arguments, 12));
        Assert.False(b.BeforeShaderWrite(Arguments, 4));
        a.Clear();
        Assert.Null(a.Fetch(Arguments, 12));
        Assert.True(a.BeforeShaderWrite(Arguments, 12));
    }

    [Fact]
    public void FetchedArgumentsNoticeCpuStoresOnAnAlreadyWritablePage()
    {
        var runner = new StreamRunner();
        runner.Host.ArgumentWrites = new();
        var window = runner.Interpreter.IndirectArguments!;
        runner.Host.WriteWords(Arguments, [72, 1, 1]);
        var generation = window.Generation;
        Assert.Null(window.Fetch(Arguments, 12));
        Assert.True(window.BeforeShaderWrite(Arguments, 12, (Arguments, 12)));
        Assert.Equal(72u, BitConverter.ToUInt32(window.Fetch(Arguments, 12)!));
        runner.Host.WriteWords(Arguments, [3, 1, 1]);
        Assert.Null(window.Fetch(Arguments, 12));
        window.Clear();
        // A worker completing from the previous generation cannot claim the new operand.
        window.NoteWrite(Arguments, 12, generation);
        Assert.Null(window.Fetch(Arguments, 12));
        Assert.True(window.BeforeShaderWrite(Arguments, 12, (Arguments, 12)));
        Assert.Equal(3u, BitConverter.ToUInt32(window.Fetch(Arguments, 12)!));
    }

    // The command processor fetches a packet's operand while its queue's earlier shader work still runs. A dispatch that
    // overwrites the record it fetched leaves the next fetch of that record with the counts as they were, until a
    // synchronization orders the write before it.
    [Theory]
    [InlineData("none", 72u)]
    [InlineData("partial-flush", 7u)]
    [InlineData("cache-flush", 7u)]
    [InlineData("acquire", 7u)]
    [InlineData("pfp-sync", 7u)]
    [InlineData("flip-release", 7u)]
    [InlineData("display-wait", 7u)]
    public void AnOwnUnsynchronizedWriteKeepsTheFetchedCountsUntilASynchronization(string between, uint expected)
    {
        var runner = new StreamRunner();
        runner.Host.ArgumentWrites = new();
        runner.Host.WriteWords(Arguments, [72, 1, 1]);
        runner.Host.OnDispatch = () =>
        {
            runner.Host.OnDispatch = null;
            // The first dispatch's shader writes its own X count. The write reaches GPU memory, not the CPU backing the
            // CPU-written record is compared with; a read at execution lands it.
            Assert.True(runner.Interpreter.IndirectArguments!.BeforeShaderWrite(Arguments, 4));
            runner.Host.PendingGpuValues[Arguments] = 7 | (1UL << 32);
        };
        uint[] sync = between switch
        {
            "partial-flush" => StreamRunner.Packet(PacketOpcode.EventWrite, 0x07),
            "cache-flush" => StreamRunner.Packet(PacketOpcode.EventWrite, 0x16),
            "acquire" => StreamRunner.Packet(PacketOpcode.AcquireMemory, 0, 0, 0, 0, 0, 0),
            "pfp-sync" => StreamRunner.Packet(PacketOpcode.PfpSyncMe, 0),
            // The release that carries a flip, as the native flip packet writes it.
            "flip-release" => StreamRunner.Packet(PacketOpcode.ReleaseMemory, 0x06200504, 0x42010000,
                StreamRunner.Low(StreamRunner.LabelAddress), StreamRunner.High(StreamRunner.LabelAddress), 0, 0, 0x080000FFu),
            // The display wait's padding, for a video-out handle that holds no buffer.
            "display-wait" => StreamRunner.Packet(Nop, SharpEmu.Libs.VideoOut.VideoOutExports.WaitFlipPadMagic, 0x5A5A, 0, 0, 0,
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
            _ => [],
        };
        var dispatch = StreamRunner.Packet(PacketOpcode.DispatchIndirect, 0, 0x41);
        runner.Run(SetBase(Arguments, dispatch: true), dispatch, sync, dispatch);
        Assert.Equal([$"dispatch 0 72 1 1 41 @{Arguments:X}", $"dispatch 0 {expected} 1 1 41 @{Arguments:X}"],
            runner.Host.Calls.Where(call => call.StartsWith("dispatch", StringComparison.Ordinal)));
    }

    // Keeping a GPU-written record's operand would stall the command stream until the GPU finished and read it back. The
    // window leaves such a record on the GPU: every dispatch reads it when it executes, as without the window.
    [Fact]
    public void AGpuWrittenRecordIsNeverReadBackByTheWindow()
    {
        var runner = new StreamRunner();
        runner.Host.ArgumentWrites = new();
        runner.Host.ResolvesIndirectDispatchOnGpu = true;
        runner.Host.GpuWrittenCommandData = (_, _) => true;
        runner.Host.WriteWords(Arguments, [72, 1, 1]);
        var window = runner.Interpreter.IndirectArguments!;
        // The dispatch's shader resets its own counts, as a consumer that rearms its record does.
        runner.Host.OnDispatch = () => window.BeforeShaderWrite(Arguments, 12);
        var dispatch = StreamRunner.Packet(PacketOpcode.DispatchIndirect, 0, 0x41);
        runner.Run(SetBase(Arguments, dispatch: true), dispatch, dispatch);
        Assert.Empty(runner.Host.OperandReads);
        Assert.False(window.HasReads);
        Assert.Equal([$"dispatch 0 0 0 0 41 @{Arguments:X}", $"dispatch 0 0 0 0 41 @{Arguments:X}"],
            runner.Host.Calls.Where(call => call.StartsWith("dispatch", StringComparison.Ordinal)));
        // A record fetched while the CPU held it and then written by another queue's GPU work is not read back either.
        runner.Host.GpuWrittenCommandData = null;
        Assert.Null(window.Fetch(Arguments + 16, 12));
        runner.Host.GpuWrittenCommandData = (_, _) => true;
        Assert.True(window.BeforeShaderWrite(Arguments + 16, 12, (Arguments + 16, 12)));
        Assert.Empty(runner.Host.OperandReads);
        Assert.False(window.HasSaved(Arguments + 16, 12));
    }

    // Another packet's write over a fetched record is ordered before the packets after it, which read what it wrote: a
    // pass that produces the next dispatch's counts, for example.
    [Fact]
    public void AnotherPacketsWriteOverAFetchedRecordIsReadAtExecution()
    {
        var runner = new StreamRunner();
        runner.Host.ArgumentWrites = new();
        runner.Host.WriteWords(Arguments, [72, 1, 1]);
        var dispatches = 0;
        runner.Host.OnDispatch = () =>
        {
            if (++dispatches != 2) return;
            // The direct dispatch between the indirect ones writes their record.
            Assert.True(runner.Interpreter.IndirectArguments!.BeforeShaderWrite(Arguments, 12));
            runner.Host.WriteWords(Arguments, [5, 2, 1]);
        };
        var indirect = StreamRunner.Packet(PacketOpcode.DispatchIndirect, 0, 0x41);
        runner.Run(SetBase(Arguments, dispatch: true), indirect, StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 1, 1, 0x41), indirect);
        Assert.Equal([$"dispatch 0 72 1 1 41 @{Arguments:X}", "dispatch 0 1 1 1 41", $"dispatch 0 5 2 1 41 @{Arguments:X}"],
            runner.Host.Calls);
    }

    [Fact]
    public void Dispatches_DirectAndBothIndirectEncodings()
    {
        var runner = new StreamRunner();
        runner.Host.WriteWords(Arguments, new uint[] { 4, 5, 6 });

        runner.Run(
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 2, 3, 0x41),
            SetBase(Arguments, dispatch: true),
            StreamRunner.Packet(PacketOpcode.DispatchIndirect, 0, 0x41),
            StreamRunner.Packet(PacketOpcode.DispatchIndirect, StreamRunner.Low(Arguments), StreamRunner.High(Arguments), 0x43));

        Assert.Equal(new[] { "dispatch 0 1 2 3 41", $"dispatch 0 4 5 6 41 @{Arguments:X}", $"dispatch 0 4 5 6 43 @{Arguments:X}" }, runner.Host.Calls);
        Assert.Contains("indirect dispatch arguments base is zero", new StreamRunner().RunExpectingFatal(StreamRunner.Packet(PacketOpcode.DispatchIndirect, 0, 0x41)).Message);
        Assert.Contains("set-base packet is not supported", runner.RunExpectingFatal(StreamRunner.Packet(PacketOpcode.SetBase, 2, 0, 0)).Message);
    }

    // A host that dispatches indirectly on the GPU gets the arguments address without the
    // counts, so the interpreter never waits for a GPU readback of them. Thread-unit
    // dispatches (initiator bit 5) still read them to convert threads into groups, unless
    // the host converts them on the GPU too.
    [Fact]
    public void IndirectDispatches_LeaveWorkgroupCountsOnTheGpuWhenTheHostCan()
    {
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDispatchOnGpu = true;
        runner.Host.WriteWords(Arguments, new uint[] { 4, 5, 6 });

        runner.Run(
            SetBase(Arguments, dispatch: true),
            StreamRunner.Packet(PacketOpcode.DispatchIndirect, 0, 0x41),
            StreamRunner.Packet(PacketOpcode.DispatchIndirect, StreamRunner.Low(Arguments), StreamRunner.High(Arguments), 0x41));

        Assert.Equal(new[] { $"dispatch 0 0 0 0 41 @{Arguments:X}", $"dispatch 0 0 0 0 41 @{Arguments:X}" }, runner.Host.Calls);
        Assert.DoesNotContain(Arguments, runner.Host.GuestReads);

        runner.Host.Calls.Clear();
        runner.Run(
            SetBase(Arguments, dispatch: true),
            StreamRunner.Packet(PacketOpcode.DispatchIndirect, 0, 0x61));
        Assert.Equal(new[] { $"dispatch 0 4 5 6 61 @{Arguments:X}" }, runner.Host.Calls);

        var threads = new StreamRunner();
        threads.Host.ResolvesIndirectDispatchOnGpu = true;
        threads.Host.ResolvesIndirectThreadDispatchOnGpu = true;
        threads.Host.WriteWords(Arguments, new uint[] { 4, 5, 6 });
        threads.Run(
            SetBase(Arguments, dispatch: true),
            StreamRunner.Packet(PacketOpcode.DispatchIndirect, 0, 0x61));
        Assert.Equal(new[] { $"dispatch 0 0 0 0 61 @{Arguments:X}" }, threads.Host.Calls);
        Assert.DoesNotContain(Arguments, threads.Host.GuestReads);
    }

    [Fact]
    public void IndexCountPackets_SetTheBufferSize()
    {
        var runner = new StreamRunner();

        runner.Run(StreamRunner.CustomPacket(Nop, PacketCustomCode.IndexCount, 77), StreamRunner.Packet(PacketOpcode.IndexBufferSize, 88));

        Assert.Equal(88u, runner.Interpreter.IndexBufferSize);
    }
}
