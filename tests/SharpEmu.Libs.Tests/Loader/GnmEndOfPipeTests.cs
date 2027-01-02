// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using System.Reflection;
using SharpEmu.GnmMode;
using SharpEmu.GnmMode.Gpu;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

public sealed class GnmEndOfPipeTests
{
    private const ulong Label = StreamRunner.LabelAddress;

    [Fact]
    public void ClipPlaneRegistersPreserveSparseCoefficientsAndPointSpriteMode()
    {
        var runner = new StreamRunner();
        runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        uint[] Plane(uint index, Vector4 value) => StreamRunner.Packet(PacketOpcode.SetContextRegister,
            ContextRegisterOffset.PaClUserClipPlane0X + index * 4, BitConverter.SingleToUInt32Bits(value.X),
            BitConverter.SingleToUInt32Bits(value.Y), BitConverter.SingleToUInt32Bits(value.Z), BitConverter.SingleToUInt32Bits(value.W));
        uint[] Control(uint value) => StreamRunner.Packet(PacketOpcode.SetContextRegister, ContextRegisterOffset.PaClClipCntl, value);
        var plane1 = new Vector4(1, -2, 0.5f, 4);
        var plane5 = new Vector4(-0.5f, 2, -1, -4);
        const uint activePlanes = (1u << 1) | (1u << 5) | (3u << 14);
        Assert.Equal(SubmissionProgress.Complete, runner.Run(Plane(0, Vector4.One), Plane(1, plane1), Plane(5, plane5), Control(activePlanes)));

        var frontend = new GcnShaderFrontend();
        var context = runner.Interpreter.TypedRegisters.Context;
        var planes = Assert.IsType<Vector4[]>(frontend.PositionClipPlanes(context));
        Assert.Equal([plane1, plane5], planes);
        Assert.True(frontend.SupportsPositionClipState(context.Clip, (uint)GuestPrimitiveType.TriangleList));
        Assert.False(frontend.SupportsPositionClipState(context.Clip, (uint)GuestPrimitiveType.PointList));

        Assert.Equal(SubmissionProgress.Complete, runner.Run(Control(activePlanes | (1u << 16))));
        Assert.Null(frontend.PositionClipPlanes(runner.Interpreter.TypedRegisters.Context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PixelShaderDoneWritesLowDwordOnlyInGnmMode(bool gnm)
    {
        var runner = new StreamRunner();
        if (gnm)
            runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        runner.Host.WriteQword(Label, 0xAABB_CCDD_FFFF_FFFFUL);
        uint[] packet = [0xC003_4802, 0x630, StreamRunner.Low(Label), StreamRunner.High(Label) | (2u << 29), 0x1234_5678];

        if (!gnm)
        {
            Assert.Contains("type=0x30", runner.RunExpectingFatal(packet).Message);
            return;
        }

        Assert.Equal(SubmissionProgress.Complete, runner.Run(packet));
        Assert.Equal(EndOfPipeWriteKind.Write32, Assert.Single(runner.Host.EndOfPipeWrites).Kind);
        Assert.Equal(0xAABB_CCDD_1234_5678UL, runner.Host.ReadQword(Label));
    }

    [Fact]
    public void GnmSingleBitStencilCompareKeepsTheReplacementAndRestoresGuestState()
    {
        var runner = new StreamRunner();
        runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        uint[] Register(uint offset, uint value) => StreamRunner.Packet(PacketOpcode.SetContextRegister, offset, value);
        runner.Run(Register(ContextRegisterOffset.DbStencilInfo, 1),
            Register(ContextRegisterOffset.DbDepthControl, 1 | ((uint)CompareOp.NotEqual << 8)),
            Register(ContextRegisterOffset.DbStencilControl, 4u << 4),
            Register(ContextRegisterOffset.DbStencilRefMask, 0x03FF0404));

        var context = runner.Interpreter.TypedRegisters.Context;
        var resolved = DepthTargetResolver.ResolveState(context, true, message => new InvalidOperationException(message));
        Assert.Equal(CompareOp.Equal, resolved.FrontOperations.Compare);
        Assert.Equal(StencilOp.Replace, resolved.FrontOperations.PassOperation);
        Assert.Equal(new StencilMasks(4, 0xFF, 3), resolved.FrontMasks);

        runner.Run(Register(ContextRegisterOffset.DbStencilControl, 0));
        resolved = DepthTargetResolver.ResolveState(context, true, message => new InvalidOperationException(message));
        Assert.Equal(CompareOp.NotEqual, resolved.FrontOperations.Compare);
        Assert.Equal(4u, resolved.FrontMasks.Reference);
    }

    [Fact]
    public void CompactGnmSemaphoreWaitConsumesOneSignalAndResumesTheStream()
    {
        var runner = new StreamRunner();
        runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        runner.Host.WriteQword(Label, 0);
        var high = StreamRunner.High(Label);
        var low = StreamRunner.Low(Label);
        runner.Run(StreamRunner.Packet(PacketOpcode.MemorySemaphore, low, high | (6u << 29)));
        Assert.Equal(1UL, runner.Host.ReadQword(Label));
        var wait = StreamRunner.Packet(PacketOpcode.MemorySemaphore, low, high | (7u << 29));
        Assert.Equal(SubmissionProgress.Complete, runner.Run(wait));
        Assert.Equal(0UL, runner.Host.ReadQword(Label));
        Assert.Equal(SubmissionProgress.Blocked, runner.Run(wait, StreamRunner.Packet(PacketOpcode.NumInstances, 3)));
        runner.Host.WriteQword(Label, 1);
        Assert.Equal(SubmissionProgress.Complete, runner.Run());
        Assert.Equal(0UL, runner.Host.ReadQword(Label));
        Assert.Equal(3u, runner.Interpreter.InstanceCount);
    }

    private static uint[] EventWriteEop(uint eventType, uint eventIndex, uint cacheAction, uint source, uint interruptSelector, ulong destination, ulong value) =>
        StreamRunner.Packet(
            PacketOpcode.EventWriteEndOfPipe,
            eventType | (eventIndex << 8) | (cacheAction << 12),
            StreamRunner.Low(destination),
            (StreamRunner.High(destination) & 0xFFFF) | (interruptSelector << 24) | (source << 29),
            StreamRunner.Low(value),
            StreamRunner.High(value));

    // A PS4 Unity title (Signalis) emits a 32-bit cache-flush timestamp with a full cache write-back.
    [Theory]
    [InlineData(0x04u, 0x00u, EndOfPipeWriteKind.Write32)]
    [InlineData(0x04u, 0x10u, EndOfPipeWriteKind.Write32)]
    [InlineData(0x28u, 0x10u, EndOfPipeWriteKind.Write32)]
    [InlineData(0x28u, 0x11u, EndOfPipeWriteKind.Write32)]
    [InlineData(0x04u, 0x38u, EndOfPipeWriteKind.WriteBack32)]
    [InlineData(0x28u, 0x03u, EndOfPipeWriteKind.WriteBack32)]
    [InlineData(0x28u, 0x38u, EndOfPipeWriteKind.WriteBack32)]
    public void GnmEndOfPipeLowDword_TimestampWritesThirtyTwoBits(uint eventType, uint cacheAction, EndOfPipeWriteKind expected)
    {
        var runner = new StreamRunner();
        var packets = typeof(GnmRuntime).Assembly.GetType("SharpEmu.GnmMode.Gpu.GnmCommandPackets")!;
        var handlers = (PacketHandler?[])packets.GetField("Handlers", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null)!;
        runner.Interpreter.SetPacketHandlers(handlers);
        runner.Host.WriteQword(Label, 0xFFFF_FFFF_FFFF_FFFF);

        runner.Run(EventWriteEop(eventType, 5, cacheAction, 1, 0, Label, 0x1122_3344_5566_7788));

        Assert.Equal(expected, Assert.Single(runner.Host.EndOfPipeWrites).Kind);
        Assert.Equal(0xFFFF_FFFF_5566_7788UL, runner.Host.ReadQword(Label));
    }

    [Theory]
    [InlineData(0u, 0u, EndOfPipeWriteKind.Write64)]
    [InlineData(0x38u, 0u, EndOfPipeWriteKind.WriteBack64)]
    [InlineData(0u, 2u, EndOfPipeWriteKind.Interrupt64)]
    [InlineData(0x38u, 2u, EndOfPipeWriteKind.InterruptWriteBack64)]
    public void GcnFlushAndInvalidatePreservesQwordAndCompletionMode(uint action, uint interrupt, EndOfPipeWriteKind kind)
    {
        var runner = new StreamRunner();
        runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        const ulong value = 0x1122_3344_5566_7788;
        var packet = EventWriteEop(0x14, 5, action, 2, interrupt, Label, value);
        Assert.Equal(SubmissionProgress.Complete, runner.Run(packet));
        Assert.Equal(kind, Assert.Single(runner.Host.EndOfPipeWrites).Kind);
        Assert.Equal(value, runner.Host.ReadQword(Label));
    }

    [Theory]
    [InlineData(0x04u)]
    [InlineData(0x14u)]
    [InlineData(0x28u)]
    public void GnmL1InvalidationKeepsTheQwordLabel(uint eventType)
    {
        var runner = new StreamRunner();
        runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        const ulong value = 0x1122_3344_5566_7788;
        Assert.Equal(SubmissionProgress.Complete, runner.Run(EventWriteEop(eventType, 5, 0x10, 2, 0, Label, value)));
        Assert.Equal(EndOfPipeWriteKind.Write64, Assert.Single(runner.Host.EndOfPipeWrites).Kind);
        Assert.Equal(value, runner.Host.ReadQword(Label));
    }

    [Fact]
    public void AgcRejectsAGcnL1InvalidationLabel()
    {
        var runner = new StreamRunner();
        var fatal = runner.RunExpectingFatal(EventWriteEop(0x28, 5, 0x10, 1, 0, Label, 1));
        Assert.Contains("type=0x28 action=0x10", fatal.Message);
        Assert.Empty(runner.Host.EndOfPipeWrites);
    }

    [Theory]
    [InlineData(0x00u, 0)]
    [InlineData(0x10u, 1)]
    [InlineData(0x38u, 1)]
    public void GnmReleaseMemoryReadsTheGcnCacheActions(uint cacheAction, int barriers)
    {
        var runner = new StreamRunner();
        runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        runner.Host.WriteQword(Label, ulong.MaxValue);
        runner.Run(ReleaseMemory(0x28 | (cacheAction << 12), 5, 2, Label));
        Assert.Equal(EndOfPipeWriteKind.Write64, Assert.Single(runner.Host.EndOfPipeWrites).Kind);
        Assert.Equal(0UL, runner.Host.ReadQword(Label));
        Assert.Equal(barriers, runner.Host.Calls.Count(call => call == "barrier"));
    }

    [Fact]
    public void AgcRejectsGcnFlushAndInvalidateIndex()
    {
        var runner = new StreamRunner();
        var fatal = runner.RunExpectingFatal(EventWriteEop(0x14, 5, 0, 2, 0, Label, 1));
        Assert.Contains("type=0x14", fatal.Message);
        Assert.Empty(runner.Host.EndOfPipeWrites);
    }

    private static uint[] ReleaseMemory(uint eventType, uint eventIndex, uint dataSelection, ulong destination, params uint[] trailer) =>
        StreamRunner.Packet(
            PacketOpcode.ReleaseMemory,
            [eventType | (eventIndex << 8), dataSelection << 29, StreamRunner.Low(destination), StreamRunner.High(destination), 0, 0, .. trailer]);

    [Theory]
    [InlineData(0x28u, 5u)]
    [InlineData(0x2Fu, 6u)]
    public void GnmReleaseMemoryCoreClock_WritesTheGpuCoreClockCounter(uint eventType, uint eventIndex)
    {
        var runner = new StreamRunner();
        var packets = typeof(GnmRuntime).Assembly.GetType("SharpEmu.GnmMode.Gpu.GnmCommandPackets")!;
        var handlers = (PacketHandler?[])packets.GetField("Handlers", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null)!;
        runner.Interpreter.SetPacketHandlers(handlers);
        runner.Host.WriteQword(Label, 0);

        var before = EndOfPipe.ReadReferenceClock() * 8;
        runner.Run(ReleaseMemory(eventType, eventIndex, 4, Label));
        var after = EndOfPipe.ReadReferenceClock() * 8;

        Assert.Equal(EndOfPipeWriteKind.Write64, Assert.Single(runner.Host.EndOfPipeWrites).Kind);
        Assert.InRange(runner.Host.ReadQword(Label), before, after);
    }

    [Fact]
    public void AgcReleaseMemoryCoreClock_StaysRejected()
    {
        var runner = new StreamRunner();

        var fatal = runner.RunExpectingFatal(ReleaseMemory(0x28, 5, 4, Label, 0));

        Assert.Contains("selection=4", fatal.Message);
    }

    [Fact]
    public void AgcEndOfPipeLowDword_WriteBackTimestampStaysRejected()
    {
        var runner = new StreamRunner();

        var fatal = runner.RunExpectingFatal(EventWriteEop(0x04, 5, 0x38, 1, 0, Label, 0x1122_3344_5566_7788));

        Assert.Contains("type=0x04", fatal.Message);
    }
}
