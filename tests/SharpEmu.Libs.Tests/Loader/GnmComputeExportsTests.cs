// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.GnmMode;
using SharpEmu.GnmMode.Gpu;
using SharpEmu.GnmMode.Libraries.Gnm;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Agc;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

[Collection(AgcCommandBufferChainCollection.Name)]
public sealed class GnmComputeExportsTests
{
    private const ulong Base = 0x1_0000_0000;
    private const ulong Ring = Base + 0x1000;
    private const ulong ReadPointer = Base + 0x100;
    private const ulong Result = Base + 0x200;

    [Fact]
    public void GcnParameterPassthroughRequiresBothOffsetHighBitAndFlatShade()
    {
        var context = Context();
        var shader = new RegisteredShader(Base, 0, 4, 0, 0, 0, 0);
        var registers = new ShaderInterfaceRegisters { PixelInterpolatorWritten = 0xF };
        registers.PixelInterpolatorSettings[0] = 0;
        registers.PixelInterpolatorSettings[1] = 0x421;
        registers.PixelInterpolatorSettings[2] = 0x422;
        registers.PixelInterpolatorSettings[3] = 0x403;
        registers.PixelInterpolatorSettings[4] = 0x424;
        PixelInputInfo Resolve(RegisteredShader program) => PixelStageInputResolver.Resolve(context, program,
            registers, new byte[PixelInputInfo.TargetCount], new ColorComponentMap[PixelInputInfo.TargetCount], 5);

        var gcn = shader with { Frontend = new GcnShaderFrontend() };
        Assert.Equal(6u, Resolve(gcn).CustomInterpolationMask);
        Assert.Equal(0u, Resolve(shader).CustomInterpolationMask);
        registers.PixelInterpolatorSettings[2] = 0x22;
        Assert.Equal(2u, Resolve(gcn).CustomInterpolationMask);
    }

    [Fact]
    public void DmaL2PrefetchDoesNotPublishACopyOrConsumeTheNextPacket()
    {
        var runner = new StreamRunner();
        runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        var prefetch = StreamRunner.Packet(PacketOpcode.DmaData, 0x60300000, 0x4000, 1, 0x4000, 1, 0x00201000);
        var fill = StreamRunner.Packet(PacketOpcode.DmaData, 0x40000000, 42, 0, StreamRunner.Low(StreamRunner.DataAddress), 0, 4);
        Assert.Equal(SubmissionProgress.Complete, runner.Run(prefetch, fill));
        Assert.Single(runner.Host.Calls);
        Assert.Equal(42u, runner.Host.ReadDword(StreamRunner.DataAddress));
    }

    [Theory]
    [InlineData(0x60300000u, 0x00200004u, false)]
    [InlineData(0xE0300000u, 0x00200004u, true)]
    [InlineData(0x60300000u, 0x40200004u, true)]
    [InlineData(0x60300000u, 4u, true)]
    public void DmaCopiesKeepTheGcnCountAndSynchronization(uint control, uint command, bool sameAddress)
    {
        var runner = new StreamRunner();
        runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        var source = StreamRunner.DataAddress;
        var destination = sameAddress ? source : StreamRunner.LabelAddress;
        var packet = StreamRunner.Packet(PacketOpcode.DmaData, control, StreamRunner.Low(source), 0,
            StreamRunner.Low(destination), 0, command);
        Assert.Equal(SubmissionProgress.Complete, runner.Run(packet));
        Assert.Equal($"copy {destination:X} {source:X} 4 dstGds=False srcGds=False", Assert.Single(runner.Host.Calls));
    }

    [Fact]
    public void MecIndirectDispatchRegistersAndUsesAnAbsoluteArgumentsAddress()
    {
        var context = Context();
        var export = Assert.Single(GnmExportRegistry.CreateExports(), entry => entry.Nid == "wED4ZXCFJT0");
        var arguments = Base + 0x300;
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 8;
        context[CpuRegister.Rdx] = arguments;
        context[CpuRegister.Rcx] = 0x19;
        Assert.Equal(0, export.Function(context));

        Span<uint> commands = stackalloc uint[8];
        Assert.True(context.Memory.TryRead(Ring, MemoryMarshal.AsBytes(commands)));
        Assert.Equal([0xC0021603u, (uint)arguments, 1u, 0x19u, 0xC0021000u, 0u, 0u, 0u], commands.ToArray());
        context[CpuRegister.Rdx] = arguments + 2;
        Assert.Equal(-1, export.Function(context));
    }

    [Fact]
    public void RingCommandsExecuteOnTheSharedAgcComputeQueue()
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring, PacketHeader.Make(5, PacketOpcode.WriteData), 0x100, unchecked((uint)Result), (uint)(Result >> 32), 123);
        Assert.Equal(0, Ding(context, id, 5));
        Assert.True(context.TryReadUInt32(Result, out var result));
        Assert.Equal(123u, result);
        Assert.True(context.TryReadUInt32(ReadPointer, out var read));
        Assert.Equal(5u, read);
        Assert.Equal(1UL, AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.SubmissionsStarted);
        Assert.Equal(0, Ding(context, id, 5));
        Assert.Equal(1UL, AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.SubmissionsStarted);
    }

    [Fact]
    public void ReadPointerDoesNotAdvanceUntilBlockedCommandsAreConsumed()
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring, PacketHeader.Make(7, PacketOpcode.WaitRegisterMemory), 0x13,
            unchecked((uint)Result), (uint)(Result >> 32), 123, uint.MaxValue, 10);
        Assert.Equal(0, Ding(context, id, 7));
        Assert.True(context.TryReadUInt32(ReadPointer, out var read));
        Assert.Equal(0u, read);
        var stream = AgcExports.GetHeadlessCommandStreamForTests(context.Memory);
        Assert.Equal(1, stream.Queue.BlockedQueueCount);
        Assert.Equal(0, Ding(context, id, 7));
        Assert.True(context.TryWriteUInt32(Result, 123));
        stream.RetryBlocked();
        Assert.True(context.TryReadUInt32(ReadPointer, out read));
        Assert.Equal(7u, read);
        Assert.False(stream.Queue.HasPending);
        Assert.Equal(1UL, stream.Queue.SubmissionsStarted);
    }

    [Fact]
    public void RingWrapSubmitsTailThenHead()
    {
        var context = Context();
        var id = Map(context, dwords: 16);
        Write(context, Ring, PacketHeader.Make(12, PacketOpcode.Nop));
        Assert.Equal(0, Ding(context, id, 12));
        Write(context, Ring + 12 * 4, PacketHeader.Make(4, PacketOpcode.Nop));
        Write(context, Ring, PacketHeader.Make(5, PacketOpcode.WriteData), 0x100, unchecked((uint)Result), (uint)(Result >> 32), 456,
            PacketHeader.Make(3, PacketOpcode.Nop), 0, 0);
        Assert.Equal(0, Ding(context, id, 8));
        Assert.True(context.TryReadUInt32(Result, out var result));
        Assert.Equal(456u, result);
        Assert.True(context.TryReadUInt32(ReadPointer, out var read));
        Assert.Equal(8u, read);
        Assert.Equal(3UL, AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.SubmissionsStarted);
    }

    [Fact]
    public void GcnReleaseMemoryTranslatesToAgcWithoutChangingPs5Packets()
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring, PacketHeader.Make(7, PacketOpcode.ReleaseMemory) | 2,
            0x528, 1u << 29, unchecked((uint)Result), (uint)(Result >> 32), 789, 0);
        Assert.Equal(0, Ding(context, id, 7));
        Assert.True(context.TryReadUInt32(Result, out var result));
        Assert.Equal(789u, result);
        Assert.True(context.TryReadUInt32(ReadPointer, out var read));
        Assert.Equal(7u, read);
    }

    [Theory]
    [InlineData(0u, 0u, 0u)]
    [InlineData(6u, 0u, 3u)]
    [InlineData(6u, 1u, 2u)]
    [InlineData(6u, 2u, 0u)]
    public void GcnComputeDoneReleaseSamplesTheClockAndKeepsTheFollowingPacket(uint eventIndex, uint cachePolicy, uint interrupt)
    {
        var context = Context();
        var id = Map(context);
        var control = (3u << 29) | (interrupt << 24);
        var eventControl = 0x2Fu | (eventIndex << 8) | (cachePolicy << 25);
        Write(context, Ring, PacketHeader.Make(7, PacketOpcode.ReleaseMemory) | 2,
            eventControl, control, unchecked((uint)Result), (uint)(Result >> 32), uint.MaxValue, uint.MaxValue,
            PacketHeader.Make(5, PacketOpcode.WriteData), 0x100, unchecked((uint)(Result + 8)), (uint)(Result >> 32), 123);
        var before = EndOfPipe.ReadReferenceClock();
        Assert.Equal(0, Ding(context, id, 12));
        var after = EndOfPipe.ReadReferenceClock();
        Assert.True(context.TryReadUInt64(Result, out var clock));
        Assert.InRange(clock, before, after);
        Assert.True(context.TryReadUInt32(Result + 8, out var following));
        Assert.Equal(123u, following);
        Assert.True(context.TryReadUInt32(ReadPointer, out var read));
        Assert.Equal(12u, read);
        Assert.True(context.TryReadUInt32(Ring + 4, out var unchanged));
        Assert.Equal(eventControl, unchanged);
    }

    [Fact]
    public void GcnComputeDoneClockKeepsItsGpuCompletionDependency()
    {
        var runner = new StreamRunner(queueId: 3);
        var packets = typeof(GnmRuntime).Assembly.GetType("SharpEmu.GnmMode.Gpu.GnmCommandPackets")!;
        var handlers = (PacketHandler?[])packets.GetField("Handlers",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        runner.Interpreter.SetPacketHandlers(handlers);
        var deferred = new List<EndOfPipeWrite>();
        runner.Host.DeferredEndOfPipe = (queue, write) =>
        {
            Assert.Equal(3, queue);
            deferred.Add(write);
            return true;
        };
        var label = StreamRunner.LabelAddress;
        runner.Host.WriteQword(label, ulong.MaxValue);
        var before = EndOfPipe.ReadReferenceClock();
        Assert.Equal(SubmissionProgress.Complete, runner.Run(StreamRunner.Packet(PacketOpcode.ReleaseMemory,
            0x62F, (3u << 29) | (3u << 24), (uint)label, (uint)(label >> 32), uint.MaxValue, uint.MaxValue)));
        var after = EndOfPipe.ReadReferenceClock();
        var completion = Assert.Single(deferred);
        Assert.True(completion.WaitForGpu);
        Assert.Equal(EndOfPipeWriteKind.ClockWrite, completion.Kind);
        Assert.Equal(label, completion.Destination);
        Assert.InRange(completion.Value, before, after);
        Assert.Equal(ulong.MaxValue, runner.Host.ReadQword(label));
        Assert.Equal(new[] { "barrier" }, runner.Host.Calls);
        Assert.Empty(runner.Host.EndOfPipeWrites);
    }

    [Theory]
    [InlineData(1u, 0u, 0u, 0u)]
    [InlineData(1u, 0u, 2u, 0u)]
    [InlineData(2u, 0u, 2u, 0u)]
    [InlineData(2u, 1u, 2u, 0u)]
    [InlineData(2u, 0u, 3u, 0u)]
    [InlineData(2u, 0u, 0u, 0x38u)]
    [InlineData(2u, 2u, 2u, 0x38u)]
    public void GcnBottomOfPipeLabelsKeepTheirWidthAndFollowingPacket(uint source, uint cachePolicy, uint interrupt, uint cacheAction)
    {
        var context = Context();
        var id = Map(context);
        const ulong value = 0x1122334455667788;
        Assert.True(context.TryWriteUInt64(Result, 0xAABBCCDDEEFF0011));
        var eventControl = 0x528u | (cachePolicy << 25) | (cacheAction << 12);
        var control = (uint)(Result >> 32) | (source << 29) | (interrupt << 24);
        Write(context, Ring, PacketHeader.Make(6, PacketOpcode.EventWriteEndOfPipe), eventControl,
            unchecked((uint)Result), control, unchecked((uint)value), (uint)(value >> 32),
            PacketHeader.Make(5, PacketOpcode.WriteData), 0x100, unchecked((uint)(Result + 8)), (uint)(Result >> 32), 123);
        Assert.Equal(0, Ding(context, id, 11));
        Assert.True(context.TryReadUInt64(Result, out var label));
        Assert.Equal(source == 1 ? 0xAABBCCDD00000000UL | unchecked((uint)value) : value, label);
        Assert.True(context.TryReadUInt32(Result + 8, out var following));
        Assert.Equal(123u, following);
        Assert.True(context.TryReadUInt32(ReadPointer, out var read));
        Assert.Equal(11u, read);
        Assert.True(context.TryReadUInt32(Ring + 4, out var unchanged));
        Assert.Equal(eventControl, unchanged);
        Assert.True(context.TryReadUInt32(Ring + 12, out unchanged));
        Assert.Equal(control, unchanged);
    }

    [Theory]
    [InlineData(0, 1u, 0u, EndOfPipeWriteKind.Interrupt32)]
    [InlineData(3, 1u, 0u, EndOfPipeWriteKind.Interrupt32)]
    [InlineData(0, 2u, 0u, EndOfPipeWriteKind.Interrupt64)]
    [InlineData(3, 2u, 0u, EndOfPipeWriteKind.Interrupt64)]
    [InlineData(0, 2u, 0x38u, EndOfPipeWriteKind.InterruptWriteBack64)]
    [InlineData(3, 2u, 0x38u, EndOfPipeWriteKind.InterruptWriteBack64)]
    public void GcnBottomOfPipeInterruptWaitsForTheGpuLabel(int queueId, uint source, uint cacheAction, EndOfPipeWriteKind kind)
    {
        var runner = new StreamRunner(queueId);
        var packets = typeof(GnmRuntime).Assembly.GetType("SharpEmu.GnmMode.Gpu.GnmCommandPackets")!;
        var handlers = (PacketHandler?[])packets.GetField("Handlers",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        runner.Interpreter.SetPacketHandlers(handlers);
        var deferred = new List<EndOfPipeWrite>();
        runner.Host.DeferredEndOfPipe = (queue, write) =>
        {
            Assert.Equal(queueId, queue);
            deferred.Add(write);
            return true;
        };
        const ulong value = 0x1122334455667788;
        var label = StreamRunner.LabelAddress;
        runner.Host.WriteQword(label, ulong.MaxValue);
        Assert.Equal(SubmissionProgress.Complete, runner.Run(StreamRunner.Packet(PacketOpcode.EventWriteEndOfPipe,
            0x528u | (cacheAction << 12), (uint)label,
            (uint)(label >> 32) | (source << 29) | (2u << 24), unchecked((uint)value), (uint)(value >> 32))));
        var completion = Assert.Single(deferred);
        Assert.True(completion.WaitForGpu);
        Assert.Equal(kind, completion.Kind);
        Assert.Equal(label, completion.Destination);
        Assert.Equal(source == 1 ? unchecked((uint)value) : value, completion.Value);
        Assert.Equal(runner.Interpreter.InterruptEventId, completion.EventId);
        Assert.Equal(0u, completion.ContextId);
        Assert.Equal(ulong.MaxValue, runner.Host.ReadQword(label));
        Assert.Empty(runner.Host.Calls);
        Assert.Empty(runner.Host.EndOfPipeWrites);
    }

    [Theory]
    [InlineData(4u, 0u, 0u, 0u)]
    [InlineData(4u, 1u, 0u, 0u)]
    [InlineData(4u, 2u, 2u, 0u)]
    [InlineData(0x28u, 0u, 0u, 0u)]
    [InlineData(0x28u, 1u, 2u, 0u)]
    [InlineData(0x28u, 0u, 0u, 0x38u)]
    public void GcnEndOfPipeClockUsesTheSharedTimestampWriter(uint eventType, uint cachePolicy, uint interrupt, uint cacheAction)
    {
        var context = Context();
        var id = Map(context);
        var control = (uint)(Result >> 32) | (interrupt << 24) | (3u << 29);
        Write(context, Ring, PacketHeader.Make(6, PacketOpcode.EventWriteEndOfPipe),
            eventType | (5u << 8) | (cachePolicy << 25) | (cacheAction << 12), unchecked((uint)Result), control, 0x12345678, 0x9ABCDEF0);
        var before = EndOfPipe.ReadReferenceClock();
        Assert.Equal(0, Ding(context, id, 6));
        var after = EndOfPipe.ReadReferenceClock();
        Assert.True(context.TryReadUInt64(Result, out var clock));
        Assert.InRange(clock, before, after);
        Assert.True(context.TryReadUInt32(Ring + 12, out var unchanged));
        Assert.Equal(control, unchanged);
        Assert.True(context.TryReadUInt32(ReadPointer, out var read));
        Assert.Equal(6u, read);
    }

    [Fact]
    public void ComputeShaderPacketUsesSharedShaderRegisters()
    {
        var context = Context();
        var id = Map(context);
        Write(context, Base + 0x800, 0x1234, 0, 0x5678, 0x9ABC, 64, 1, 1);
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 25;
        context[CpuRegister.Rdx] = Base + 0x800;
        Assert.Equal(0, GnmDriverExports.SetCsShader(context));
        Assert.Equal(0, Ding(context, id, 25));
        var registers = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1).Registers.Shader;
        Assert.Equal(0x1234u, registers[ShaderRegisterOffset.ComputePgmLo]);
        Assert.Equal(0x5678u, registers[ShaderRegisterOffset.ComputePgmRsrc1]);
        Assert.Equal(64u, registers[ShaderRegisterOffset.ComputeNumThreadX]);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0x40u)]
    [InlineData(0x3C0u)]
    public void ComputeShaderModifierPreservesOtherResourceBits(uint modifier)
    {
        var context = Context();
        var id = Map(context);
        const uint original = 0xAABBFDFF;
        Write(context, Base + 0x800, 0x1234, 0, original, 0x9ABC, 64, 1, 1);
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 25;
        context[CpuRegister.Rdx] = Base + 0x800;
        context[CpuRegister.Rcx] = modifier;
        Assert.Equal(0, GnmDriverExports.SetCsShaderWithModifier(context));
        Assert.Equal(0, Ding(context, id, 25));
        var registers = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1).Registers.Shader;
        Assert.Equal(modifier == 0 ? original : (original & 0xFFFFFC3F) | modifier,
            registers[ShaderRegisterOffset.ComputePgmRsrc1]);
        Assert.True(context.TryReadUInt32(Base + 0x808, out var unchanged));
        Assert.Equal(original, unchanged);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(0x400u)]
    public void InvalidComputeShaderModifierLeavesTheCommandBufferUntouched(uint modifier)
    {
        var context = Context();
        Write(context, Ring, 0x12345678);
        Write(context, Base + 0x800, 0x1234, 0, 0x5678, 0x9ABC, 64, 1, 1);
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 25;
        context[CpuRegister.Rdx] = Base + 0x800;
        context[CpuRegister.Rcx] = modifier;
        Assert.Equal(-1, GnmDriverExports.SetCsShaderWithModifier(context));
        Assert.True(context.TryReadUInt32(Ring, out var unchanged));
        Assert.Equal(0x12345678u, unchanged);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(0x18u)]
    public void DirectDispatchEmitsACompleteComputePacketAndTrailingNop(uint flags)
    {
        var context = Context();
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 9;
        context[CpuRegister.Rdx] = 3;
        context[CpuRegister.Rcx] = 5;
        context[CpuRegister.R8] = 7;
        context[CpuRegister.R9] = flags;
        Write(context, Ring + 36, 0x12345678);
        Assert.Equal(0, GnmDriverExports.DispatchDirect(context));
        Span<byte> bytes = stackalloc byte[40];
        Assert.True(context.Memory.TryRead(Ring, bytes));
        Assert.Equal(PacketHeader.Make(5, PacketOpcode.DispatchDirect) | 2 | (flags & 1),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]));
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]));
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]));
        Assert.Equal((flags & 0x18) | 1, BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]));
        Assert.Equal(PacketHeader.Make(4, PacketOpcode.Nop), BinaryPrimitives.ReadUInt32LittleEndian(bytes[20..]));
        Assert.Equal(0x12345678u, BinaryPrimitives.ReadUInt32LittleEndian(bytes[36..]));
    }

    [Theory]
    [InlineData(0u, 0u, 0u, 0u)]
    [InlineData(2u, 3u, 5u, 1u)]
    [InlineData(4u, 3u, 5u, 0xE0000001u)]
    [InlineData(6u, 15u, 15u, 0u)]
    public void IndirectDrawEmitsStageRegisterLocationsAndPreservesTheReservation(
        uint stage, uint vertexOffset, uint instanceOffset, uint flags)
    {
        var context = Context();
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 9;
        context[CpuRegister.Rdx] = 0x80;
        context[CpuRegister.Rcx] = stage;
        context[CpuRegister.R8] = vertexOffset;
        context[CpuRegister.R9] = instanceOffset;
        context[CpuRegister.Rsp] = Base + 0x8000;
        Write(context, Base + 0x8008, flags);
        Write(context, Ring + 36, 0x12345678);
        Assert.Equal(0, GnmDriverExports.DrawIndirect(context));
        var scalarBase = stage switch { 2 => 0x4Cu, 4 => 0xCCu, 6 => 0x14Cu, _ => 0u };
        uint[] expected = [PacketHeader.Make(5, PacketOpcode.DrawIndirect) | (flags & 1), 0x80,
            vertexOffset == 0 ? 0 : scalarBase + vertexOffset,
            instanceOffset == 0 ? 0 : scalarBase + instanceOffset, 2,
            PacketHeader.Make(4, PacketOpcode.Nop), 0, 0, 0, 0x12345678];
        Span<byte> actual = stackalloc byte[40];
        Assert.True(context.Memory.TryRead(Ring, actual));
        Assert.Equal(MemoryMarshal.AsBytes<uint>(expected).ToArray(), actual.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DrawIndexIndirectExportExecutesAnIndexedDrawAndHonorsPredication(bool gpuArguments)
    {
        var context = Context();
        var export = Assert.Single(GnmExportRegistry.CreateExports(), entry => entry.Nid == "ED9-Fjr8Ta4");
        Assert.Equal("sceGnmDrawIndexIndirect", export.Name);
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 9;
        context[CpuRegister.Rdx] = 16;
        context[CpuRegister.Rcx] = 2;
        context[CpuRegister.R8] = 1;
        context[CpuRegister.R9] = 2;
        context[CpuRegister.Rsp] = Base + 0x8000;
        Write(context, Base + 0x8008, 1);
        Write(context, Ring + 36, 0x12345678);
        Assert.Equal(0, export.Function(context));

        var commands = new uint[10];
        Assert.True(context.Memory.TryRead(Ring, MemoryMarshal.AsBytes(commands.AsSpan())));
        const uint vertexData = ShaderRegisterOffset.SpiShaderUserDataVs0;
        Assert.Equal([0xC0032501u, 16u, vertexData + 1, vertexData + 2, 0u, 0xC0021000u, 0u, 0u, 0u, 0x12345678u], commands);
        context[CpuRegister.R8] = 16;
        Assert.Equal(-1, export.Function(context));
        Assert.True(context.TryReadUInt32(Ring, out var header));
        Assert.Equal(commands[0], header);

        var runner = new StreamRunner();
        runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        runner.Host.ResolvesIndirectDrawOnGpu = gpuArguments;
        const ulong args = StreamRunner.TableAddress;
        const ulong indices = StreamRunner.DataAddress;
        const ulong label = StreamRunner.LabelAddress;
        runner.Host.WriteWords(args + 16, [6, 2, 4, unchecked((uint)-3), 5]);
        runner.Host.WriteQword(label, 1);
        var drawPacket = commands[..9];
        Assert.Equal(SubmissionProgress.Complete, runner.Run(
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, vertexData - 1, 4u << 1),
            StreamRunner.Packet(PacketOpcode.SetBase, 1, StreamRunner.Low(args), StreamRunner.High(args)),
            StreamRunner.Packet(PacketOpcode.IndexType, 1),
            StreamRunner.Packet(PacketOpcode.IndexBase, StreamRunner.Low(indices), StreamRunner.High(indices)),
            StreamRunner.Packet(PacketOpcode.IndexBufferSize, 32),
            drawPacket,
            StreamRunner.Packet(PacketOpcode.SetPredication, StreamRunner.Low(label), StreamRunner.High(label) | (3u << 16), 0),
            drawPacket));

        var draw = Assert.Single(runner.Host.IndexedDraws);
        Assert.Equal(PacketOpcode.DrawIndexIndirect, draw.Opcode);
        Assert.Equal(DrawOffsetSource.IndirectArguments, draw.OffsetSource);
        Assert.Equal((1, 2), (draw.BaseVertexUserData, draw.StartInstanceUserData));
        if (gpuArguments)
            Assert.Equal((args + 16, indices, 32u), (draw.IndirectArgumentsAddress, draw.IndexAddress, draw.IndexCount));
        else
            Assert.Equal((indices + 16, 6u, 2u, -3, 5u),
                (draw.IndexAddress, draw.IndexCount, draw.InstanceCount, draw.BaseVertex, draw.FirstInstance));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(0x18u)]
    [InlineData(0x19u)]
    public void IndirectDispatchEmitsAComputeOffsetPacketAndPreservesTheReservation(uint flags)
    {
        var context = Context();
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 7;
        context[CpuRegister.Rdx] = 0x40;
        context[CpuRegister.Rcx] = flags;
        Write(context, Ring + 28, 0x12345678);
        Assert.Equal(0, GnmDriverExports.DispatchIndirect(context));
        uint[] expected = [PacketHeader.Make(3, PacketOpcode.DispatchIndirect) | 2 | (flags & 1), 0x40,
            (flags & 0x18) | 1, PacketHeader.Make(4, PacketOpcode.Nop), 0, 0, 0, 0x12345678];
        Span<byte> actual = stackalloc byte[32];
        Assert.True(context.Memory.TryRead(Ring, actual));
        Assert.Equal(MemoryMarshal.AsBytes<uint>(expected).ToArray(), actual.ToArray());
    }

    [Fact]
    public void GnmIndirectCommandsKeepSeparateBasesAndReachTheSharedInterpreter()
    {
        var context = Context();
        var id = Map(context);
        const ulong arguments = Base + 0x2000;
        Write(context, Ring, PacketHeader.Make(4, PacketOpcode.SetBase), 1, unchecked((uint)arguments), (uint)(arguments >> 32));
        Write(context, arguments + 0x40, 7, 3, 11, 13);
        context[CpuRegister.Rdi] = Ring + 16;
        context[CpuRegister.Rsi] = 9;
        context[CpuRegister.Rdx] = 0x40;
        context[CpuRegister.Rcx] = 2;
        context[CpuRegister.R8] = 0;
        context[CpuRegister.R9] = 0;
        context[CpuRegister.Rsp] = Base + 0x8000;
        Write(context, Base + 0x8008, 1);
        Assert.Equal(0, GnmDriverExports.DrawIndirect(context));
        const ulong dispatchArguments = arguments + 0x80;
        Write(context, Ring + 13 * 4, PacketHeader.Make(4, PacketOpcode.SetBase) | 2, 1,
            unchecked((uint)dispatchArguments), (uint)(dispatchArguments >> 32));
        Write(context, dispatchArguments + 0x20, 3, 5, 7);
        context[CpuRegister.Rdi] = Ring + 17 * 4;
        context[CpuRegister.Rsi] = 7;
        context[CpuRegister.Rdx] = 0x20;
        context[CpuRegister.Rcx] = 1;
        Assert.Equal(0, GnmDriverExports.DispatchIndirect(context));
        Assert.Equal(0, Ding(context, id, 24));
        var interpreter = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1);
        Assert.Equal(arguments, interpreter.DrawIndirectArgumentsBase);
        Assert.Equal(dispatchArguments, interpreter.DispatchIndirectArgumentsBase);
        Assert.Equal(3u, interpreter.InstanceCount);
        Assert.True(context.TryReadUInt32(ReadPointer, out var read));
        Assert.Equal(24u, read);
    }

    [Theory]
    [InlineData(false, 8u, 2u, 0u, 0u)]
    [InlineData(false, 10u, 2u, 0u, 0u)]
    [InlineData(false, 9u, 7u, 0u, 0u)]
    [InlineData(false, 9u, 2u, 16u, 0u)]
    [InlineData(false, 9u, 2u, 0u, 16u)]
    [InlineData(true, 6u, 0u, 0u, 0u)]
    [InlineData(true, 8u, 0u, 0u, 0u)]
    public void InvalidIndirectCommandsLeaveTheBufferUntouched(bool compute, uint size, uint stage, uint vertex, uint instance)
    {
        var context = Context();
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = size;
        context[CpuRegister.Rcx] = stage;
        context[CpuRegister.R8] = vertex;
        context[CpuRegister.R9] = instance;
        context[CpuRegister.Rsp] = Base + 0x8000;
        Write(context, Ring, 0x12345678);
        Assert.Equal(-1, compute ? GnmDriverExports.DispatchIndirect(context) : GnmDriverExports.DrawIndirect(context));
        Assert.True(context.TryReadUInt32(Ring, out var unchanged));
        Assert.Equal(0x12345678u, unchanged);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(0x100u)]
    [InlineData(0x101u)]
    [InlineData(0x11000100u)]
    public void GnmDepthCountControlReachesTheSharedOcclusionState(uint value)
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring, PacketHeader.Make(3, PacketOpcode.SetContextRegister), ContextRegisterOffset.DbCountControl, value);
        Assert.Equal(0, Ding(context, id, 3));
        Assert.Equal(value, AgcExports.GetHeadlessCommandStreamForTests(context.Memory)
            .Queue.GetInterpreter(1).TypedRegisters.Context.DepthCountControl);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    public void GnmPrimitiveRestartTranslatesToGeometryEngineState(uint enabled)
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring,
            PacketHeader.Make(4, PacketOpcode.SetContextRegister), 0x102, 7, 0xFFFF,
            PacketHeader.Make(3, PacketOpcode.SetContextRegister), 0x2A5, enabled);
        Assert.Equal(0, Ding(context, id, 7));
        var registers = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1).TypedRegisters;
        Assert.Equal(7u, registers.UserConfig.IndexOffset);
        Assert.Equal(0xFFFFu, registers.Context.PrimitiveResetIndex);
        Assert.Equal(enabled, registers.UserConfig.PrimitiveResetControl);
    }

    [Fact]
    public void GnmConfigRegisterWindowReachesTheContextIndexOffset()
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring, PacketHeader.Make(3, 0x68), 0x8102, 9);
        Assert.Equal(0, Ding(context, id, 3));
        Assert.Equal(9u, AgcExports.GetHeadlessCommandStreamForTests(context.Memory)
            .Queue.GetInterpreter(1).TypedRegisters.UserConfig.IndexOffset);
    }

    [Fact]
    public void GnmGraphicsResourceManagementRegistersAreAccepted()
    {
        var runner = new StreamRunner();
        var packets = typeof(GnmRuntime).Assembly.GetType("SharpEmu.GnmMode.Gpu.GnmCommandPackets")!;
        runner.Interpreter.SetPacketHandlers((PacketHandler?[])packets
            .GetField("Handlers", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!);
        uint[] offsets = [0x07, 0x46, 0x87, 0xC7, 0x107, 0x147, 0x47];

        runner.Run([.. offsets.Select((offset, index) => StreamRunner.Packet(PacketOpcode.SetShaderRegister, offset, 0xFFFF_0000u + (uint)index))]);

        foreach (var (offset, index) in offsets.Select((offset, index) => (offset, index)).Where(entry => entry.offset is 0x46 or 0x47 or 0xC7 or 0x147))
            Assert.Equal(0xFFFF_0000u + (uint)index, runner.Interpreter.Registers.Shader[offset]);
    }

    [Fact]
    public void GnmConfigRegisterOutsideTheContextWindowIsRejected()
    {
        var runner = new StreamRunner();
        var packets = typeof(GnmRuntime).Assembly.GetType("SharpEmu.GnmMode.Gpu.GnmCommandPackets")!;
        runner.Interpreter.SetPacketHandlers((PacketHandler?[])packets
            .GetField("Handlers", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!);

        var error = Assert.Throws<InvalidOperationException>(() => runner.Run(StreamRunner.Packet(0x68, 0x100, 1)));

        Assert.Contains("register=0x2100", error.Message);
    }

    [Fact]
    public void InsertWaitFlipDoneEmitsABlockingWaitWithoutOverwritingTheNextCommand()
    {
        var context = Context();
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 7;
        context[CpuRegister.Rdx] = 3;
        context[CpuRegister.Rcx] = 1;
        Write(context, Ring + 7 * sizeof(uint), 0x12345678);
        Assert.Equal(0, GnmDriverExports.InsertWaitFlipDone(context));
        Assert.True(context.TryReadUInt32(Ring + 7 * sizeof(uint), out var canary));
        Assert.Equal(0x12345678u, canary);
        var commands = new uint[7];
        Assert.True(context.Memory.TryRead(Ring, MemoryMarshal.AsBytes(commands.AsSpan())));
        var runner = new StreamRunner();
        runner.Host.FlipDone = false;
        Assert.Equal(SubmissionProgress.Blocked,
            runner.Run(commands, StreamRunner.Packet(PacketOpcode.NumInstances, 5)));
        Assert.Equal(new[] { "flush", "flip_done? 3 1" }, runner.Host.Calls);
        runner.Host.FlipDone = true;
        Assert.Equal(SubmissionProgress.Complete, runner.Run());
        Assert.Equal(5u, runner.Interpreter.InstanceCount);
    }

    [Theory]
    [InlineData(6u, 0u)]
    [InlineData(8u, 0u)]
    [InlineData(7u, 16u)]
    public void InvalidWaitFlipDoneLeavesTheCommandBufferUntouched(uint size, uint index)
    {
        var context = Context();
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = size;
        context[CpuRegister.Rdx] = 3;
        context[CpuRegister.Rcx] = index;
        Write(context, Ring, 0x12345678);
        Assert.Equal(-1, GnmDriverExports.InsertWaitFlipDone(context));
        Assert.True(context.TryReadUInt32(Ring, out var unchanged));
        Assert.Equal(0x12345678u, unchanged);
    }

    [Theory]
    [InlineData(8u, 1u, 1u, 1u)]
    [InlineData(10u, 1u, 1u, 1u)]
    [InlineData(9u, 0x80000000u, 1u, 1u)]
    [InlineData(9u, 1u, 0x80000000u, 1u)]
    [InlineData(9u, 1u, 1u, 0x80000000u)]
    public void InvalidDirectDispatchLeavesTheCommandBufferUntouched(uint size, uint x, uint y, uint z)
    {
        var context = Context();
        Write(context, Ring, 0x12345678);
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = size;
        context[CpuRegister.Rdx] = x;
        context[CpuRegister.Rcx] = y;
        context[CpuRegister.R8] = z;
        Assert.Equal(-1, GnmDriverExports.DispatchDirect(context));
        Assert.True(context.TryReadUInt32(Ring, out var unchanged));
        Assert.Equal(0x12345678u, unchanged);
    }

    [Theory]
    [InlineData(0x7Eu, 0u)]
    [InlineData(0x36u, 1u)]
    [InlineData(0x7Fu, 3u)]
    public void InvalidGcnDepthFormatsDisableStaleTestsAndRestoreRequestedControls(uint depthControl, uint renderControl)
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring, PacketHeader.Make(10, PacketOpcode.SetContextRegister), ContextRegisterOffset.DbZInfo,
            3, 1, 0x00400000, 0x00410000, 0x00400000, 0x00410000, 31u | (15u << 11), 511,
            PacketHeader.Make(3, PacketOpcode.SetContextRegister), ContextRegisterOffset.DbDepthControl, depthControl,
            PacketHeader.Make(3, PacketOpcode.SetContextRegister), ContextRegisterOffset.DbRenderControl, renderControl);
        Assert.Equal(0, Ding(context, id, 16));
        var interpreter = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1);
        Assert.Equal(depthControl, interpreter.TypedRegisters.Context.DepthTarget.DepthControl);
        Assert.Equal(renderControl, interpreter.TypedRegisters.Context.DepthTarget.RenderControl);

        Write(context, Ring + 16 * 4, PacketHeader.Make(4, PacketOpcode.SetContextRegister), ContextRegisterOffset.DbZInfo, 0, 0);
        Assert.Equal(0, Ding(context, id, 20));
        var depth = interpreter.TypedRegisters.Context.DepthTarget;
        Assert.Equal(depthControl & ~0xFu, depth.DepthControl);
        Assert.Equal(renderControl & ~0xFu, depth.RenderControl);
        Assert.Equal(0x40000000UL, depth.ZReadBase);
        Assert.Equal(0x40000000UL, depth.ZWriteBase);
        Assert.Null(ImageRequestBuilders.DepthTarget(in depth, null!));

        depthControl ^= 0x40u;
        renderControl ^= 0x40u;
        Write(context, Ring + 20 * 4,
            PacketHeader.Make(3, PacketOpcode.SetContextRegister), ContextRegisterOffset.DbDepthControl, depthControl,
            PacketHeader.Make(3, PacketOpcode.SetContextRegister), ContextRegisterOffset.DbRenderControl, renderControl);
        Assert.Equal(0, Ding(context, id, 26));
        depth = interpreter.TypedRegisters.Context.DepthTarget;
        Assert.Equal(depthControl & ~0xFu, depth.DepthControl);
        Assert.Equal(renderControl & ~0xFu, depth.RenderControl);
        Assert.Null(ImageRequestBuilders.DepthTarget(in depth, null!));

        interpreter.TypedRegisters.ApplyContextState(ContextStateOperation.Push);
        Write(context, Ring + 26 * 4, PacketHeader.Make(3, PacketOpcode.SetContextRegister), ContextRegisterOffset.DbDepthControl, 0);
        Assert.Equal(0, Ding(context, id, 29));
        interpreter.TypedRegisters.ApplyContextState(ContextStateOperation.Pop);
        Write(context, Ring + 29 * 4, PacketHeader.Make(4, PacketOpcode.SetContextRegister), ContextRegisterOffset.DbZInfo, 3, 1);
        Assert.Equal(0, Ding(context, id, 33));
        depth = interpreter.TypedRegisters.Context.DepthTarget;
        Assert.Equal(depthControl, depth.DepthControl);
        Assert.Equal(renderControl, depth.RenderControl);
        Assert.Equal(0x40000000UL, depth.ZReadBase);
        Assert.Equal(0x40000000UL, depth.ZWriteBase);
        Assert.Equal(0x41000000UL, depth.StencilReadBase);
        Assert.Equal(0x41000000UL, depth.StencilWriteBase);

        interpreter.TypedRegisters.ApplyContextState(ContextStateOperation.Clear);
        Write(context, Ring + 33 * 4, PacketHeader.Make(4, PacketOpcode.SetContextRegister), ContextRegisterOffset.DbZInfo, 3, 1);
        Assert.Equal(0, Ding(context, id, 37));
        depth = interpreter.TypedRegisters.Context.DepthTarget;
        Assert.Equal(0u, depth.DepthControl);
        Assert.Equal(0u, depth.RenderControl);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ComputeDepthLoadsResolveTheKnownGpuPlaneInsteadOfAZeroBufferProjection(bool writePlane)
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring, PacketHeader.Make(10, PacketOpcode.SetContextRegister), 0x10,
            3, 0, 0x00400000, 0, 0x00410000, 0, 31u | (15u << 11), 511);
        Assert.Equal(0, Ding(context, id, 10));
        const ulong codeAddress = Base + 0x4000;
        Write(context, codeAddress, 0xF0000100, 0x00020000, 0xBF810000);
        Assert.True(GcnShaderDecoder.TryDecode(context.Memory, codeAddress, 12, out var raw, out var error), error);
        Assert.True(GcnStorageImageLowering.TryLower(raw, out var lowered, out error), error);
        var frontend = new GcnShaderFrontend();
        var plan = ShaderResourcePlan.Extract(lowered, ShaderStage.Compute, 54321, 0, 16,
            normalizeBufferDescriptor: frontend.NormalizeBufferDescriptor,
            normalizeImageDescriptor: frontend.NormalizeImageDescriptor);
        uint[] descriptor = [writePlane ? 0x00410000u : 0x00400000u, 0x1C400000, 255u | (127u << 14),
            0x90000204, 255u << 13, 0, 0, 0];
        var user = new uint[16];
        descriptor.CopyTo(user, 8);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, new ResourceRuntimeInputs { UserData = user },
            ref snapshot, ref specialization, out var failure), failure.ToString());
        var native = new TextureDescriptorWords(Assert.Single(snapshot.Images));
        Assert.Equal(writePlane ? 0x41000000UL : 0x40000000UL, native.BaseAddress);
        Assert.Equal(GuestTileMode.Depth, native.TileMode);
        Assert.All(snapshot.Buffers, words => Assert.Equal(0UL, BufferDescriptorWords.From(words).Address));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(lowered, 0, 16),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(new ShaderCompileRequest(plan, resources, layout),
            out _, out error), error);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0x10000u)]
    [InlineData(0u, true)]
    [InlineData(0u, false, true)]
    [InlineData(0u, true, true)]
    public void FullGcnDepthCopyKeepsAlignedBackingForSamplingAndAttachmentRebinding(uint allocationPadding, bool compact = false, bool reuse = false)
    {
        var context = Context();
        var id = Map(context);
        const ulong source = 0x40000000;
        const ulong destination = 0x1B35D8000;
        const ulong shadow = 0x70000000;
        const ulong bytes = 256 * 128 * 4;
        Write(context, Ring, PacketHeader.Make(10, PacketOpcode.SetContextRegister), 0x10,
            3, 0, (uint)(source >> 8), 0, (uint)(source >> 8), 0, 31u | (15u << 11), 511);
        Assert.Equal(0, Ding(context, id, 10));
        const ulong codeAddress = Base + 0x4000;
        uint[] code = [0xBEEB03FF, 9, 0x936AC008, 0xD2BA0000, 0x0401006A, 0xE0002000, 0x80000100,
            0xD1A80000, 0x00020006, 0xBF8C0F70, 0xE0102000, 0x80010100, 0xBF810000];
        if (compact)
            code = [0xBEEB03FF, 6, 0x936AC008, 0x4A00006A, 0xE0002000, 0x80000100, 0x7DA80006,
                0xBF8C0F70, 0xE0102000, 0x80010100, 0xBF810000];
        if (reuse)
            GcnImageDescriptor.ObserveDepthTarget(destination, destination, 128, 128, 1, GuestPixelFormat.Bits32Float,
                65536, 65536, 0);
        Write(context, codeAddress, code);
        var shader = new RegisteredShader(codeAddress, 0, (uint)code.Length * 4, 0, 0, 0, 0);
        var allocations = 0;
        ulong? allocation = null;
        var frontend = new GcnShaderFrontend(context.Memory, size =>
        {
            Assert.Equal(bytes, size);
            allocations++;
            return allocation;
        });
        var copyBytes = (uint)bytes + allocationPadding;
        uint[] user = [(uint)source, 0x43000, copyBytes / 4, 0x24004,
            unchecked((uint)destination), 0x43000 | (uint)(destination >> 32), copyBytes / 4, 0x24004];
        var input = new ComputeInputInfo { ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1 };
        var system = new Gen5ComputeSystemRegisters(8, null, null, null);
        var groups = copyBytes / 256;
        Assert.True(frontend.MayCopyImage(shader));
        Assert.False(frontend.TryResolveImageCopy(context, shader, user, input, system, groups, 1, 1, out _, out _));
        allocation = shadow;
        Assert.True(frontend.TryResolveImageCopy(context, shader, user, input, system, groups, 1, 1, out var from, out var to));
        Assert.Equal(source, from.Description.Data.Address);
        Assert.Equal(shadow, to.Description.Data.Address);
        Assert.Equal(bytes, from.Description.Data.Size);
        Assert.Equal(bytes, to.Description.Data.Size);
        Assert.True(frontend.TryResolveImageCopy(context, shader, user, input, system, groups, 1, 1, out _, out var repeated));
        Assert.Equal(shadow, repeated.Description.Data.Address);
        Assert.Equal(2, allocations);

        uint[] descriptor = [(uint)(destination >> 8), 0x1C400000, 255u | (127u << 14),
            0x90000204, 255u << 13, 0, 0, 0];
        var normalized = frontend.NormalizeImageDescriptor(descriptor, ShaderStage.Pixel, 54322, "test-depth-copy");
        Assert.Equal(shadow, new TextureDescriptorWords(normalized).BaseAddress);
        var shape = new ShaderImageShape(false, false, false, false, false, TextureNumericClass.Float);
        var sampled = frontend.ResolveTexture(normalized, shape, 54322, 0);
        Assert.Equal(shadow, sampled.Request.Description.Data.Address);
        Assert.Equal(GuestTileMode.Depth, sampled.Request.Description.TileMode);

        user[2] = user[6] = (uint)bytes / 4 - 64;
        Assert.False(frontend.TryResolveImageCopy(context, shader, user, input, system, (uint)bytes / 256 - 1, 1, 1, out _, out _));
        Write(context, Ring + 10 * 4, PacketHeader.Make(10, PacketOpcode.SetContextRegister), 0x10,
            3, 0, (uint)(destination >> 8), 0, (uint)(destination >> 8), 0, 31u | (15u << 11), 511);
        Assert.Equal(0, Ding(context, id, 20));
        var depth = AgcExports.GetHeadlessCommandStreamForTests(context.Memory)
            .Queue.GetInterpreter(1).TypedRegisters.Context.DepthTarget;
        Assert.Equal(shadow, depth.ZReadBase);
        Assert.Equal(shadow, depth.ZWriteBase);
    }

    [Fact]
    public void CompactDepthCopyReplacesCoveredLayoutAndPreservesLargerDestinationOnPartialCopy()
    {
        var context = Context();
        var frontend = new GcnShaderFrontend(context.Memory);
        const ulong source = 0x2_0000_0000;
        const ulong destination = 0x2_0100_0000;
        const uint guestBytes = 2048 * 1152 * 4;
        const uint hostBytes = 2048 * 1080 * 4;
        const uint smallBytes = 768 * 512 * 4;
        const ulong codeAddress = Base + 0x4000;
        uint[] code = [0xBEEB03FF, 6, 0x936AC008, 0x4A00006A, 0xE0002000, 0x80000100, 0x7DA80006,
            0xBF8C0F70, 0xE0102000, 0x80010100, 0xBF810000];
        Write(context, codeAddress, code);
        var shader = new RegisteredShader(codeAddress, 0, (uint)code.Length * 4, 0, 0, 0, 0);
        var input = new ComputeInputInfo { ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1 };
        var system = new Gen5ComputeSystemRegisters(8, null, null, null);
        uint[] user = [unchecked((uint)source), 0x40002, guestBytes / 4, 0x20024004,
            unchecked((uint)destination), 0x43002, guestBytes / 4, 0x24004];
        GcnImageDescriptor.ObserveDepthTarget(source, source, 1920, 1080, 1, GuestPixelFormat.Bits32Float, guestBytes, hostBytes);
        GcnImageDescriptor.ObserveDepthTarget(destination, destination, 768, 512, 1, GuestPixelFormat.Bits32Float, smallBytes, smallBytes);

        Assert.True(frontend.MayCopyImage(shader));
        Assert.True(frontend.TryResolveImageCopy(context, shader, user, input, system, guestBytes / 256, 1, 1, out var from, out var to));
        Assert.Equal(hostBytes, from.Description.Data.Size);
        Assert.Equal(hostBytes, to.Description.Data.Size);
        Assert.Equal(destination, to.Description.Data.Address);

        GcnImageDescriptor.ObserveDepthTarget(source, source, 768, 512, 1, GuestPixelFormat.Bits32Float, smallBytes, smallBytes);
        user[2] = user[6] = smallBytes / 4;
        Assert.False(frontend.TryResolveImageCopy(context, shader, user, input, system, smallBytes / 256, 1, 1, out _, out _));
        uint[] descriptor = [(uint)(destination >> 8), 0x1C400000, 1919u | (1079u << 14), 0x90000204, 2047u << 13, 0, 0, 0];
        var normalized = frontend.NormalizeImageDescriptor(descriptor, ShaderStage.Pixel, 0, "test-resized-depth");
        Assert.Equal(destination, new TextureDescriptorWords(normalized).BaseAddress);
    }

    [Fact]
    public void UnversionedDrawInitReturnsTheDwordCountForTheNextPacket()
    {
        var context = Context();
        var export = Assert.Single(GnmExportRegistry.CreateExports(), entry => entry.Nid == "Idffwf3yh8s");
        Assert.Equal("sceGnmDrawInitDefaultHardwareState", export.Name);
        var id = Map(context, 512);
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 255;
        Write(context, Ring, 0x12345678);
        Assert.Equal(0, export.Function(context));
        Assert.True(context.TryReadUInt32(Ring, out var untouched));
        Assert.Equal(0x12345678u, untouched);

        context[CpuRegister.Rsi] = 0x2000;
        Assert.Equal(256, export.Function(context));
        var count = context[CpuRegister.Rax];
        Assert.Equal(256UL, count);
        Assert.True(context.TryReadUInt32(Ring, out var header));
        Assert.Equal(PacketHeader.Make(2, PacketOpcode.Nop, PacketCustomCode.DrawReset), header);
        Write(context, Ring + count * sizeof(uint), PacketHeader.Make(2, PacketOpcode.NumInstances), 3);
        Assert.Equal(0, Ding(context, id, 258));
        var interpreter = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1);
        Assert.Equal(3u, interpreter.InstanceCount);
    }

    [Theory]
    [InlineData(false, 200)]
    [InlineData(false, 350)]
    [InlineData(true, 0)]
    public void DefaultHardwareStateIsAnExecutableAgcReset(bool compute, int version)
    {
        var context = Context();
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 256;
        Assert.Equal(256, compute ? GnmDriverExports.DispatchInitDefaultHardwareState(context)
            : version == 350 ? GnmDriverExports.DrawInitDefaultHardwareState350(context)
            : GnmDriverExports.DrawInitDefaultHardwareState200(context));
        Assert.Equal(0, AgcExports.SubmitComputeCommands(context, 0x20, Ring, 256));
        Assert.False(AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.HasPending);
    }

    [Fact]
    public void GnmShaderExportsSelectWritableTargetsAndRestoreTheGuestMask()
    {
        var context = Context();
        var id = Map(context);
        var packet = PacketHeader.Make(3, PacketOpcode.SetContextRegister);
        Write(context, Ring,
            packet, ContextRegisterOffset.CbColor0Info, 10u << 2,
            packet, ContextRegisterOffset.CbColor0Info + 15, 10u << 2,
            packet, ContextRegisterOffset.CbColor0Attrib + 15, (1u << 12) | (1u << 15),
            packet, ContextRegisterOffset.CbTargetMask, 0x7F,
            packet, ContextRegisterOffset.CbShaderMask, 0xF,
            packet, ContextRegisterOffset.CbShaderMask, 0xF0,
            packet, ContextRegisterOffset.CbColorControl, 3u << 4,
            packet, ContextRegisterOffset.CbColorControl, 1u << 4,
            packet, ContextRegisterOffset.CbShaderMask, 0xFF);
        Assert.Equal(0, Ding(context, id, 15));
        var interpreter = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1);
        Assert.Equal(0xFu, interpreter.TypedRegisters.Context.RenderTargetMask);
        Assert.Equal(1u, interpreter.TypedRegisters.Context.ColorTargets[1].SamplesLog2);
        Assert.Equal(0, Ding(context, id, 18));
        Assert.Equal(0x70u, interpreter.TypedRegisters.Context.RenderTargetMask);
        Assert.Equal(0, Ding(context, id, 21));
        Assert.Equal(0x7Fu, interpreter.TypedRegisters.Context.RenderTargetMask);
        Assert.Equal(0, Ding(context, id, 24));
        Assert.Equal(0x70u, interpreter.TypedRegisters.Context.RenderTargetMask);
        Assert.Equal(0, Ding(context, id, 27));
        Assert.Equal(0x7Fu, interpreter.TypedRegisters.Context.RenderTargetMask);
    }

    [Fact]
    public void ContextInit400IsExecutableAndPreservesShaderRegisters()
    {
        var context = Context();
        var id = Map(context, 512);
        Write(context, Ring,
            PacketHeader.Make(3, PacketOpcode.SetContextRegister), ContextRegisterOffset.CbColor0Info, 10u << 2,
            PacketHeader.Make(3, PacketOpcode.SetContextRegister), ContextRegisterOffset.CbTargetMask, 0xF,
            PacketHeader.Make(4, PacketOpcode.SetShaderRegister), ShaderRegisterOffset.ComputePgmRsrc1, 0x1234, 0x5678,
            PacketHeader.Make(2, PacketOpcode.NumInstances), 4);
        Assert.Equal(0, Ding(context, id, 12));
        var interpreter = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1);
        var shader = interpreter.TypedRegisters.Shader;
        Assert.Equal(0xFu, interpreter.TypedRegisters.Context.RenderTargetMask);
        Assert.Equal(4u, interpreter.InstanceCount);
        context[CpuRegister.Rdi] = Ring + 12 * sizeof(uint);
        context[CpuRegister.Rsi] = 256;
        Assert.Equal(256, GnmDriverExports.DrawInitToDefaultContextState400(context));
        Assert.Equal(256UL, context[CpuRegister.Rax]);
        Assert.Equal(0, Ding(context, id, 268));
        Assert.Equal(0u, interpreter.TypedRegisters.Context.RenderTargetMask);
        Assert.Equal(1u, interpreter.InstanceCount);
        Assert.Same(shader, interpreter.TypedRegisters.Shader);
        Assert.Equal(0x1234u, interpreter.Registers.Shader[ShaderRegisterOffset.ComputePgmRsrc1]);
        Assert.True(context.TryReadUInt32(ReadPointer, out var read));
        Assert.Equal(268u, read);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void PixelShaderPacketsSupportBindingAndUnbinding(bool unbind, bool update, bool legacy)
    {
        var context = Context();
        var id = Map(context);
        Write(context, Base + 0x800, 0x1234, 0, 0, 0, 0, 0xF, 0, 0, 0, 0, 0, 0xF);
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 40;
        context[CpuRegister.Rdx] = unbind ? 0 : Base + 0x800;
        Assert.Equal(0, legacy
            ? update ? GnmDriverExports.UpdatePsShader(context) : GnmDriverExports.SetPsShader(context)
            : update ? GnmDriverExports.UpdatePsShader350(context) : GnmDriverExports.SetPsShader350(context));
        Assert.Equal(0, Ding(context, id, 40));
        var interpreter = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1);
        Assert.Equal(unbind ? 0u : 0x1234u, interpreter.Registers.Shader[ShaderRegisterOffset.SpiShaderPgmLoPs]);
        if (unbind && !legacy)
        {
            Assert.True(context.TryReadUInt32(Ring + 9 * sizeof(uint), out var mask));
            Assert.Equal(0xFu, mask);
        }
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(0xE0000001u)]
    public void AutoIndexDrawReachesTheSharedInterpreter(uint flags)
    {
        var host = new RecordingCommandStreamHost();
        var context = new CpuContext(host.Memory, Generation.Gen4);
        context[CpuRegister.Rdi] = RecordingCommandStreamHost.MemoryBase;
        context[CpuRegister.Rsi] = 7;
        context[CpuRegister.Rdx] = 3;
        context[CpuRegister.Rcx] = flags;
        Assert.Equal(0, GnmDriverExports.DrawIndexAuto(context));
        var interpreter = new GpuCommandInterpreter(host, 0, 0);
        _ = interpreter.Process(new PacketCursorStack(), RecordingCommandStreamHost.MemoryBase, 7);
        var draw = Assert.Single(host.AutoDraws);
        Assert.Equal(3u, draw.VertexCount);
        Assert.Equal(1u, draw.InstanceCount);
    }

    [Theory]
    [InlineData(0u, 2u)]
    [InlineData(1u, 4u)]
    public void IndexOffsetDrawUsesTheBoundIndexType(uint indexType, uint elementBytes)
    {
        var host = new RecordingCommandStreamHost();
        var context = new CpuContext(host.Memory, Generation.Gen4);
        var commands = RecordingCommandStreamHost.MemoryBase;
        var indices = commands + 0x1000;
        Write(context, commands, PacketHeader.Make(3, PacketOpcode.IndexBase), (uint)indices, 0,
            PacketHeader.Make(2, PacketOpcode.IndexType), indexType);
        context[CpuRegister.Rdi] = commands + 20;
        context[CpuRegister.Rsi] = 9;
        context[CpuRegister.Rdx] = 0x88;
        context[CpuRegister.Rcx] = 0x3C;
        Assert.Equal(0, GnmDriverExports.DrawIndexOffset(context));
        var interpreter = new GpuCommandInterpreter(host, 0, 0);
        _ = interpreter.Process(new PacketCursorStack(), commands, 14);
        var draw = Assert.Single(host.IndexedDraws);
        Assert.Equal(0x3Cu, draw.IndexCount);
        Assert.Equal(indices + 0x88 * elementBytes, draw.IndexAddress);
        Assert.Equal(indexType, draw.IndexTypeAndSize);
    }

    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(1u, 1u)]
    [InlineData(1u, 0xE0000001u)]
    public void IndexedDrawUsesItsExplicitAddressAndKeepsTheBoundIndexType(uint indexType, uint flags)
    {
        var host = new RecordingCommandStreamHost();
        var context = new CpuContext(host.Memory, Generation.Gen4);
        var commands = RecordingCommandStreamHost.MemoryBase;
        var indices = commands + 0x1000;
        Write(context, commands, PacketHeader.Make(3, PacketOpcode.IndexBase), (uint)(indices + 0x1000), 0,
            PacketHeader.Make(2, PacketOpcode.IndexType), indexType);
        Write(context, commands + 60, 0x12345678);
        context[CpuRegister.Rdi] = commands + 20;
        context[CpuRegister.Rsi] = 10;
        context[CpuRegister.Rdx] = 6;
        context[CpuRegister.Rcx] = indices;
        context[CpuRegister.R8] = flags;
        context[CpuRegister.R9] = 1;
        Assert.Equal(0, GnmDriverExports.DrawIndex(context));
        var interpreter = new GpuCommandInterpreter(host, 0, 0);
        _ = interpreter.Process(new PacketCursorStack(), commands, 15);
        var draw = Assert.Single(host.IndexedDraws);
        Assert.Equal(6u, draw.IndexCount);
        Assert.Equal(indices, draw.IndexAddress);
        Assert.Equal(indexType, draw.IndexTypeAndSize);
        Assert.True(context.TryReadUInt32(commands + 60, out var untouched));
        Assert.Equal(0x12345678u, untouched);
    }

    [Theory]
    [InlineData(0u, 0u, 0u)]
    [InlineData(255u, 1u, 0u)]
    [InlineData(246u, 0u, 1u)]
    public void VgtControlEmitsAnExecutableLegacyContextPacket(uint groupSizeMinusOne, uint partialWave, uint switchOnEop)
    {
        var context = Context();
        var id = Map(context);
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 3;
        context[CpuRegister.Rdx] = groupSizeMinusOne;
        context[CpuRegister.Rcx] = partialWave;
        context[CpuRegister.R8] = switchOnEop;
        Assert.Equal(0, GnmDriverExports.SetVgtControl(context));
        Assert.True(context.TryReadUInt32(Ring + 4, out var register));
        Assert.Equal(0x2AAu, register);
        Assert.True(context.TryReadUInt32(Ring + 8, out var value));
        Assert.Equal(groupSizeMinusOne | (partialWave << 16), value);
        Assert.Equal(0, Ding(context, id, 3));
        Assert.True(context.TryReadUInt32(ReadPointer, out var read));
        Assert.Equal(3u, read);
    }

    [Theory]
    [InlineData(256u, 0u, 0u)]
    [InlineData(255u, 2u, 0u)]
    [InlineData(255u, 0u, 2u)]
    public void InvalidVgtControlsLeaveTheCommandBufferUntouched(uint groupSizeMinusOne, uint partialWave, uint switchOnEop)
    {
        var context = Context();
        Write(context, Ring, 0x12345678);
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = 3;
        context[CpuRegister.Rdx] = groupSizeMinusOne;
        context[CpuRegister.Rcx] = partialWave;
        context[CpuRegister.R8] = switchOnEop;
        Assert.Equal(-1, GnmDriverExports.SetVgtControl(context));
        Assert.True(context.TryReadUInt32(Ring, out var untouched));
        Assert.Equal(0x12345678u, untouched);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ShaderUpdatesKeepContextRegistersUnchanged(bool vertex, bool legacy)
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring,
            PacketHeader.Make(3, PacketOpcode.SetContextRegister), ContextRegisterOffset.CbColor0Info, 10u << 2,
            PacketHeader.Make(3, PacketOpcode.SetContextRegister), ContextRegisterOffset.CbTargetMask, 0xF);
        Assert.Equal(0, Ding(context, id, 6));
        var interpreter = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1);
        var previous = interpreter.TypedRegisters.Context;
        Write(context, Base + 0x800, 0x1234, 0, 0xC0000, 4, 0, 4, 0, 0, 0, 0, 0, 0xF);
        context[CpuRegister.Rdi] = Ring + 24;
        context[CpuRegister.Rsi] = vertex ? 29UL : 40UL;
        context[CpuRegister.Rdx] = Base + 0x800;
        context[CpuRegister.Rcx] = 0xC0;
        Assert.Equal(0, vertex ? GnmDriverExports.UpdateVsShader(context)
            : legacy ? GnmDriverExports.UpdatePsShader(context) : GnmDriverExports.UpdatePsShader350(context));
        Assert.Equal(0, Ding(context, id, vertex ? 35u : 46u));
        Assert.Same(previous, interpreter.TypedRegisters.Context);
        Assert.Equal(0xFu, interpreter.TypedRegisters.Context.RenderTargetMask);
        Assert.Equal(0x1234u, interpreter.Registers.Shader[vertex ? 0xC8u : ShaderRegisterOffset.SpiShaderPgmLoPs]);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(3u)]
    [InlineData(7u)]
    public void GcnColorPitchAndSliceProduceATwoDimensionalAgcTarget(uint slot)
    {
        var context = Context();
        var id = Map(context);
        var offset = 0x318u + slot * 15;
        Write(context, Ring, PacketHeader.Make(17, PacketOpcode.SetContextRegister), offset,
            0x00400000, 239, 32639, 0, 10u << 2, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.Equal(0, Ding(context, id, 17));
        var target = AgcExports.GetHeadlessCommandStreamForTests(context.Memory)
            .Queue.GetInterpreter(1).TypedRegisters.Context.ColorTargets[slot];
        Assert.Equal(0x40000000UL, target.BaseAddress);
        Assert.Equal(1920u, target.Width + 1);
        Assert.Equal(1088u, target.Height + 1);
        Assert.Equal(1u, target.Dimension);
        Assert.Equal(GuestTileMode.Linear, target.TileMode);
        var resolved = ImageRequestBuilders.ColorTarget(in target, 15, 0, false);
        Assert.NotNull(resolved);
        Assert.Equal(1920u, resolved.Value.Extent.Width);
        Assert.Equal(1088u, resolved.Value.Extent.Height);

        Write(context, Ring + 17 * 4, PacketHeader.Make(3, PacketOpcode.SetContextRegister), offset + 2, 16319);
        Assert.Equal(0, Ding(context, id, 20));
        var updated = AgcExports.GetHeadlessCommandStreamForTests(context.Memory)
            .Queue.GetInterpreter(1).TypedRegisters.Context.ColorTargets[slot];
        Assert.Equal(544u, updated.Height + 1);
        Assert.Equal(1088u, target.Height + 1);
    }

    [Fact]
    public void AGcnColorTargetsCmaskHasTheSizeItsSliceRegisterGives()
    {
        var context = Context();
        var id = Map(context);
        const uint cmask = 0x00600008;
        Write(context, Ring, PacketHeader.Make(16, PacketOpcode.SetContextRegister), 0x318,
            0x00400000, 479, 130559, 0, 10u << 2 | 1u << 13, 14, 0, cmask, 575, 0, 0, 0xFF000000, 0, 0,
            PacketHeader.Make(2, PacketOpcode.Nop), 3840u | (2160u << 16));
        Assert.Equal(0, Ding(context, id, 18));
        var registers = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1).TypedRegisters;
        var target = registers.Context.ColorTargets[0];
        Assert.Equal(GuestTileMode.RenderTarget, target.TileMode);
        Assert.Equal(2160u, target.Height + 1);
        var metadata = ImageRequestBuilders.ColorTarget(in target, 15, 0, false)!.Value.Request.Description.Metadata;
        Assert.Equal(MetadataKind.Cmask, metadata.Kind);
        Assert.True(metadata.NativeColorClear);
        Assert.Equal(new SharpEmu.HLE.GpuMemory.GuestSpan((ulong)cmask << 8, 0x12000), metadata.Range);

        Write(context, Ring + 18 * 4, PacketHeader.Make(6, PacketOpcode.SetContextRegister), 0x318 + 7, cmask, 319, 0, 0);
        Assert.Equal(0, Ding(context, id, 24));
        target = registers.Context.ColorTargets[0];
        Assert.Equal(320u * 128, target.CmaskSliceBytes);
    }

    [Fact]
    public void AGcnColorTargetKeptLinearIsClearedThroughItsCmask()
    {
        var context = Context();
        var id = Map(context);
        const uint cmask = 0x00600008;
        Write(context, Ring, PacketHeader.Make(16, PacketOpcode.SetContextRegister), 0x318,
            0x00400000, 0x0EF000EF, 0x7F7F, 0, 0xA628, 0x1CE, 0, cmask, 0x9F, 0, 0, 0, 0, 0,
            PacketHeader.Make(2, PacketOpcode.Nop), 1920u | (1080u << 16));
        Assert.Equal(0, Ding(context, id, 18));
        var target = AgcExports.GetHeadlessCommandStreamForTests(context.Memory)
            .Queue.GetInterpreter(1).TypedRegisters.Context.ColorTargets[0];
        Assert.Equal(GuestTileMode.Linear, target.TileMode);
        var metadata = ImageRequestBuilders.ColorTarget(in target, 15, 0, false)!.Value.Request.Description.Metadata;
        Assert.Equal(MetadataKind.Cmask, metadata.Kind);
        Assert.True(metadata.NativeColorClear);
        Assert.Equal(new SharpEmu.HLE.GpuMemory.GuestSpan((ulong)cmask << 8, 0x5000), metadata.Range);
    }

    [Theory]
    [InlineData(10u)]
    [InlineData(14u)]
    public void SampledColorTargetKeepsItsGpuBackingAtAGcnOnlyAlignedAddress(uint tile)
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring, PacketHeader.Make(17, PacketOpcode.SetContextRegister), 0x318,
            0x00408080, 239, 32639, 0, 10u << 2, tile, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.Equal(0, Ding(context, id, 17));
        var target = AgcExports.GetHeadlessCommandStreamForTests(context.Memory)
            .Queue.GetInterpreter(1).TypedRegisters.Context.ColorTargets[0];
        var frontend = new GcnShaderFrontend();
        uint[] gcn = [0x00408080, 10u << 20, 1919u | (1079u << 14),
            (9u << 28) | (tile << 20) | 0xFAC, 1919u << 13, 0, 0, 0];
        var converted = frontend.NormalizeImageDescriptor(gcn, SharpEmu.ShaderCompiler.Resources.ShaderStage.Pixel, 123, "test-gpu-target");
        var shape = new ShaderImageShape(false, false, false, false, false, TextureNumericClass.Float);
        var sampled = frontend.ResolveTexture(converted, shape, 123, 0);
        var color = ImageRequestBuilders.ColorTarget(in target, 15, 0, false)!.Value;
        Assert.NotEqual(0u, color.Request.Description.GuestLayoutKey);
        Assert.Equal(color.Request.Description.GuestLayoutKey, sampled.Request.Description.GuestLayoutKey);
        Assert.Equal(target.BaseAddress, sampled.Request.Description.Data.Address);
        Assert.Equal(color.Request.Description.TileMode, sampled.Request.Description.TileMode);
        Assert.Equal(color.Request.Description.Pitch, sampled.Request.Description.Pitch);
        var colorMip = color.Request.Description.MipLayout[0];
        var textureMip = sampled.Request.Description.MipLayout[0];
        Assert.True(colorMip.Size == textureMip.Size && colorMip.Pitch == textureMip.Pitch,
            $"color={colorMip.Size:X}/{colorMip.Pitch}/{colorMip.Height} texture={textureMip.Size:X}/{textureMip.Pitch}/{textureMip.Height}");
        Assert.Equal(1920u, sampled.Request.Description.Extent.Width);
        Assert.Equal(target.Height + 1, sampled.Request.Description.Extent.Height);
        Assert.Equal(color.Request.Description.Data, sampled.Request.Description.Data);
        Assert.Equal(0x00408080u, gcn[0]);
    }

    [Theory]
    [InlineData(127u, 8703u)]
    [InlineData(239u, 32639u)]
    public void SampledColorTargetKeepsItsLayoutWhenTheAddressIsReusedAtAnotherSize(uint nextPitch, uint nextSlice)
    {
        var context = Context();
        var id = Map(context);
        const uint address = 0x00612300;
        Write(context, Ring, PacketHeader.Make(16, PacketOpcode.SetContextRegister), 0x318,
            address, 239, 32639, 0, (12u << 2) | (7u << 8), 14, 0, 0, 0, 0, 0, 0, 0, 0,
            PacketHeader.Make(2, PacketOpcode.Nop), 1920u | (1080u << 16));
        Assert.Equal(0, Ding(context, id, 18));
        var registers = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1).TypedRegisters;
        var original = registers.Context.ColorTargets[0];

        Write(context, Ring + 18 * 4, PacketHeader.Make(16, PacketOpcode.SetContextRegister), 0x318,
            address, nextPitch, nextSlice, 0, (12u << 2) | (7u << 8), 14, 0, 0, 0, 0, 0, 0, 0, 0,
            PacketHeader.Make(2, PacketOpcode.Nop), 960u | (540u << 16));
        Assert.Equal(0, Ding(context, id, 36));
        Assert.Equal(540u, registers.Context.ColorTargets[0].Height + 1);

        var frontend = new GcnShaderFrontend();
        uint[] gcn = [address, (12u << 20) | (7u << 26), 1919u | (1079u << 14),
            (9u << 28) | (14u << 20) | 0xF2E, 1919u << 13, 0, 0, 0];
        var converted = frontend.NormalizeImageDescriptor(gcn, SharpEmu.ShaderCompiler.Resources.ShaderStage.Pixel, 123, "test-gpu-target");
        Assert.Equal(8, converted.Length);
        var shape = new ShaderImageShape(false, false, false, false, false, TextureNumericClass.Float);
        var sampled = frontend.ResolveTexture(converted, shape, 123, 0).Request.Description;
        var target = ImageRequestBuilders.ColorTarget(in original, 15, 0, false)!.Value.Request.Description;
        Assert.Equal(1080u, target.Extent.Height);
        Assert.Equal(target.Extent.Height, sampled.Extent.Height);
        Assert.Equal(target.Data, sampled.Data);
        Assert.Equal(target.TileMode, sampled.TileMode);
        Assert.Equal(target.GuestLayoutKey, sampled.GuestLayoutKey);

        gcn[4] = 1951u << 13;
        Assert.Equal(new uint[8], frontend.NormalizeImageDescriptor(gcn, SharpEmu.ShaderCompiler.Resources.ShaderStage.Pixel, 123, "test-unobserved-pitch"));
    }

    [Theory]
    [InlineData(2u, 2u)]
    [InlineData(2u, 1u)]
    public void ResolveReadsUseTheStoredColorFragments(uint coverage, uint fragments)
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            var target = new ColorTargetWords
            {
                BaseAddress = 0x1_1000_0000, Info = (12u << 2) | (7u << 8),
                Attrib = 14 | (coverage << 12) | (fragments << 15),
                Attrib2 = 799 | (1919 << 14), Attrib3 = (1u << 24) | ((uint)GuestTileMode.RenderTarget << 14),
            };
            GcnImageDescriptor.ObserveColorTarget(target.BaseAddress, target, 1920, 832, 14);
            uint[] image = [(uint)(target.BaseAddress >> 8), 0x1CC00000, 1919 | (799 << 14),
                0xE4E00FAC | (fragments << 16), 1919 << 13, GcnImageDescriptor.NativeStorageMarker, 0, 0];
            var normalized = GcnImageDescriptor.Normalize(image, ShaderStage.Compute, 1, "test");
            Assert.Equal(target.BaseAddress, new TextureDescriptorWords(normalized).BaseAddress);
            var shape = new ShaderImageShape(false, false, false, false, false, TextureNumericClass.Float, Multisampled: true);
            var texture = GcnImageDescriptor.ResolveTexture(normalized, shape, 1, 0).Request.Description;
            var attachment = ImageRequestBuilders.ColorTarget(target, 15, 0, false)!.Value.Request.Description;
            Assert.Equal(attachment.Data, texture.Data);
            Assert.Equal(attachment.Samples, texture.Samples);
            Assert.Equal(attachment.MipLayout[0], texture.MipLayout[0]);
            image[3] = 0xE4E30FAC;
            Assert.Equal(new uint[8], GcnImageDescriptor.Normalize(image, ShaderStage.Compute, 1, "test"));
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Fact]
    public void MultisampleDepthViewsRequireTheObservedSampleCount()
    {
        const ulong guest = 0x1_1000_0000;
        const ulong shadow = 0x1_2000_0000;
        GcnImageDescriptor.ResetLayouts();
        try
        {
            uint[] image = [(uint)(guest >> 8), 0x1C400000, 1919 | (799 << 14), 0xE4110924, 1919 << 13, 0, 0, 0];
            GcnImageDescriptor.ObserveDepthTarget(guest, shadow, 1920, 800, 1, GuestPixelFormat.Bits32Float,
                12288000, 12288000, 1);
            var sampled = GcnImageDescriptor.Normalize(image, ShaderStage.Pixel, 1, "test");
            Assert.Equal(shadow, new TextureDescriptorWords(sampled).BaseAddress);
            Assert.Equal(14u, sampled[3] >> 28);
            Assert.Equal(1u, (sampled[3] >> 16) & 15);
            var shape = new ShaderImageShape(false, false, false, false, false, TextureNumericClass.Float, Multisampled: true);
            var texture = GcnImageDescriptor.ResolveTexture(sampled, shape, 1, 0).Request.Description;
            Assert.True(texture.IsDepth);
            Assert.Equal(2u, texture.Samples);
            Assert.Equal(shadow, texture.Data.Address);
            image[5] = GcnImageDescriptor.NativeStorageMarker;
            Assert.Equal(sampled, GcnImageDescriptor.Normalize(image, ShaderStage.Compute, 1, "test"));
            image[3] = 0xE4120924;
            Assert.Equal(new uint[8], GcnImageDescriptor.Normalize(image, ShaderStage.Compute, 1, "test"));
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ColorLayoutChangesInvalidateSampledAddressesIncludingMissesAndAliases(bool useAlias)
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const ulong guest = 0x1_1000_0000;
            const ulong alias = 0x1_2000_0000;
            const ulong unrelated = 0x1_3000_0000;
            var target = new ColorTargetWords
            {
                BaseAddress = alias, Info = (12u << 2) | (7u << 8),
                Attrib2 = (1919u << 14) | 1079, Attrib3 = (uint)GuestTileMode.RenderTarget << 14,
            };
            var other = target with { BaseAddress = unrelated };
            uint[] image = [(uint)((useAlias ? alias : guest) >> 8), (12u << 20) | (7u << 26), 1919u | (1079u << 14),
                (9u << 28) | (14u << 20) | 0xF2E, 1919u << 13, 0, 0, 0];
            uint[] Normalize() => GcnImageDescriptor.Normalize(image, ShaderStage.Pixel, 1, "test");

            Assert.Equal(new uint[8], Normalize());
            var before = GcnImageDescriptor.NormalizationVersion;
            GcnImageDescriptor.ObserveColorTarget(guest, in target, 1920, 1088, 14);
            Assert.True(GcnImageDescriptor.NormalizationVersion > before);
            Assert.Equal(alias, new TextureDescriptorWords(Normalize()).BaseAddress);

            var sampled = GcnImageDescriptor.NormalizationVersion;
            GcnImageDescriptor.ObserveColorTarget(unrelated, in other, 1920, 1088, 14);
            GcnImageDescriptor.ObserveColorTarget(unrelated, in other, 1920, 540, 14);
            GcnImageDescriptor.ObserveColorTarget(guest, in target, 1920, 1088, 14);
            Assert.Equal(sampled, GcnImageDescriptor.NormalizationVersion);
            GcnImageDescriptor.ObserveColorTarget(guest, in target, 1920, 540, 14);
            Assert.True(GcnImageDescriptor.NormalizationVersion > sampled);
            Assert.Equal(new uint[8], Normalize());
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Fact]
    public void ThinMicrotiledColorTargetAndTextureShareTheActualGuestSlice()
    {
        var context = Context();
        var id = Map(context);
        const uint address = 0x0040_A001;
        Write(context, Ring, PacketHeader.Make(16, PacketOpcode.SetContextRegister), 0x318,
            address, 0, 0, 0, 10u << 2, 13, 0, 0, 0, 0, 0, 0, 0, 0,
            PacketHeader.Make(2, PacketOpcode.Nop), 4u | (4u << 16));
        Assert.Equal(0, Ding(context, id, 18));
        var target = AgcExports.GetHeadlessCommandStreamForTests(context.Memory)
            .Queue.GetInterpreter(1).TypedRegisters.Context.ColorTargets[0];
        var attachment = ImageRequestBuilders.ColorTarget(in target, 15, 0, false)!.Value.Request.Description;
        Assert.Equal(4u, attachment.Extent.Width);
        Assert.Equal(4u, attachment.Extent.Height);
        Assert.Equal(8u, attachment.Pitch);
        Assert.Equal(256UL, attachment.Data.Size);

        var frontend = new GcnShaderFrontend();
        uint[] descriptor = [address, 10u << 20, 3u | (3u << 14), (9u << 28) | (13u << 20) | 0xFAC, 7u << 13, 0, 0, 0];
        var normalized = frontend.NormalizeImageDescriptor(descriptor, SharpEmu.ShaderCompiler.Resources.ShaderStage.Pixel, 0, "test");
        var texture = frontend.ResolveTexture(normalized, new ShaderImageShape(false, false, false, false, false, TextureNumericClass.Float),
            0, 0).Request.Description;
        Assert.Equal(attachment.Data, texture.Data);
        Assert.Equal(attachment.TileMode, texture.TileMode);
        Assert.Equal(attachment.MipLayout[0], texture.MipLayout[0]);
    }

    [Theory]
    [InlineData(512u, 16u)]
    [InlineData(1024u, 4u)]
    public void TiledArrayStoresExposeOnlyTheMatchingLayeredTexture(uint side, uint layers)
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const ulong address = 0x1_1000_0000;
            var last = layers - 1;
            uint[] words = [(uint)(address >> 8), 0x1CC00000, (side - 1) | ((side - 1) << 14),
                0xD4E00FAC, ((side - 1) << 13) | last, last << 13, 0, 0];
            uint[] Sample() => GcnImageDescriptor.Normalize(words, ShaderStage.Pixel, 1, "test");
            Assert.Equal(new uint[8], Sample());
            var writer = words.ToArray();
            writer[3] = 0xD0E00FAC;
            writer[5] |= GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker;
            var stored = GcnImageDescriptor.Normalize(writer, ShaderStage.Compute, 2, "test");
            var shape = new ShaderImageShape(false, true, false, false, false, TextureNumericClass.Float);
            var storage = GcnImageDescriptor.ResolveTexture(stored, shape with { Storage = true }, 2, 0).Request;
            var texture = GcnImageDescriptor.ResolveTexture(Sample(), shape, 1, 0).Request;
            Assert.Equal(address, storage.Description.Data.Address);
            Assert.Equal((ulong)side * side * layers * 8, storage.Description.Data.Size);
            Assert.Equal(storage.Description.Data, texture.Description.Data);
            Assert.Equal(layers, storage.View.LayerCount);
            Assert.Equal(layers, texture.View.LayerCount);
            Assert.False(GcnImageDescriptor.TryResolveColorCopy(address, address + 0x4000000, side * side * 8, out _, out _));
            words[5] |= 1;
            Assert.Equal(new uint[8], Sample());
            words[4]--;
            words[5] = (last - 1) << 13;
            Assert.Equal(new uint[8], Sample());
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Fact]
    public void HtileFillAndDepthAttachmentShareTheGuestAddress()
    {
        var context = Context();
        var id = Map(context);
        const uint htile = 0x00424040;
        Write(context, Ring, PacketHeader.Make(3, PacketOpcode.SetContextRegister), ContextRegisterOffset.DbHtileDataBase, htile,
            PacketHeader.Make(10, PacketOpcode.SetContextRegister), ContextRegisterOffset.DbZInfo,
            3 | (1u << 29), 0, 0x00400000, 0, 0x00400000, 0, 31u | (15u << 11), 511);
        Assert.Equal(0, Ding(context, id, 13));
        var depth = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1).TypedRegisters.Context.DepthTarget;
        Assert.True(depth.HtileAcceleration);
        Assert.Equal((ulong)htile << 8, depth.HtileBase);
        Assert.Equal(256u, depth.HtileAlignment);
    }

    [Theory]
    [InlineData(0xDC500040u, 0x7001C03Fu, 0x000FE000u, 6u, true)]
    [InlineData(0xC0A00040u, 0x703FC0FFu, 0x001FE000u, 7u, false)]
    [InlineData(0xC0100040u, 0x707FC1FFu, 0x003FE000u, 8u, false)]
    public void PaddedStorageMipsKeepOneBacking(uint format, uint extent, uint pitch, uint last, bool individual)
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const ulong address = 0x1_6000_0000;
            var allocations = 0;
            var detiler = new GcnSampledImageDetiler(Context().Memory, _ => { allocations++; return address + 0x1000000; });
            uint[] View(uint level, uint end, bool store) => GcnImageDescriptor.Normalize(
                [(uint)(address >> 8), format, extent, 0x92E00FAC | (end << 16) | (level << 12), pitch,
                    store ? GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker : 0, 0, 0],
                ShaderStage.Compute, 1, "test", detiler);
            var shape = new ShaderImageShape(false, false, false, false, false, TextureNumericClass.Float);
            var first = new TextureDescriptorWords(View(0, individual ? 0 : last, true));
            Assert.NotEqual(0UL, first.BaseAddress);
            Assert.Equal(last, first.MaxMip);
            for (uint level = 0; level <= last; level++)
            {
                var request = GcnImageDescriptor.ResolveTexture(View(level, level, true), shape with { Storage = true }, 1, 0).Request;
                Assert.Equal(first.BaseAddress, request.Description.Data.Address);
                Assert.Equal(level, request.View.BaseLevel);
                Assert.Equal(last + 1, request.Description.Resources.Levels);
            }
            Assert.Equal(first.BaseAddress, new TextureDescriptorWords(View(0, last, false)).BaseAddress);
            Assert.True(allocations <= 1);
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Fact]
    public void ComputeMipsOfAColorTargetJoinItsImage()
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const uint word = 0x00409680;
            var context = Context();
            var id = Map(context);
            var offset = Ring;
            var end = 0u;
            ColorTargetWords Bind()
            {
                Write(context, offset, PacketHeader.Make(16, PacketOpcode.SetContextRegister), 0x318,
                    word, 0x0FF000FF, 0x00007F7F, 0, 0x0000271C, 0x000001CE, 0, 0x00409000, 0x1F, 0, 0, 0, 0, 0,
                    0xC0001000, 1920u | (1080u << 16));
                offset += 18 * 4;
                end += 18;
                Assert.Equal(0, Ding(context, id, end));
                return AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1).TypedRegisters.Context.ColorTargets[0];
            }
            uint[] View(uint firstLevel, uint lastLevel, bool store) => GcnImageDescriptor.Normalize(
                [word, 0x1C700000, 0x710DC77F, 0x92E003AC | (lastLevel << 16) | (firstLevel << 12), 0x00FFE000,
                    store ? GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker : 0, 0, 0], ShaderStage.Compute, 1, "test");
            var shape = new ShaderImageShape(false, false, false, false, false, TextureNumericClass.Float);

            View(0, 10, true);
            var target = Bind();
            Assert.Equal((1920u, 1080u, 0u), (target.Width + 1, target.Height + 1, target.MaxMip));
            var single = ImageRequestBuilders.ColorTarget(in target, 15, 0, false)!.Value.Request;
            foreach (var store in new[] { true, false })
            {
                var request = GcnImageDescriptor.ResolveTexture(View(0, 10, store), shape with { Storage = store }, 1, 0).Request;
                Assert.Equal(single.Description.Data, request.Description.Data);
                Assert.Equal(single.Description.TileMode, request.Description.TileMode);
                Assert.Equal(single.Description.Resources, request.Description.Resources);
            }
            Assert.Equal(GuestTileMode.RenderTarget, target.TileMode);
            var sampled = new TextureDescriptorWords(View(0, 10, false));
            Assert.Equal(((ulong)word << 8, 0u, 0u), (sampled.BaseAddress, sampled.LastLevel, sampled.MaxMip));
            Assert.Equal(0u, Bind().MaxMip);

            Assert.Equal(10u, new TextureDescriptorWords(View(1, 1, true)).MaxMip);
            target = Bind();
            Assert.Equal(10u, target.MaxMip);
            var attachment = ImageRequestBuilders.ColorTarget(in target, 15, 0, false)!.Value.Request;
            Assert.Equal((0u, 1u), (attachment.View.BaseLevel, attachment.View.LevelCount));
            Assert.Equal((MetadataKind.Cmask, true, 0x40900000UL, 4096UL), (attachment.Description.Metadata.Kind,
                attachment.Description.Metadata.NativeColorClear, attachment.Description.Metadata.Range.Address, attachment.Description.Metadata.Range.Size));
            foreach (var (first, last, store) in new[] { (1u, 1u, true), (10u, 10u, true), (0u, 10u, false), (0u, 0u, false) })
            {
                var request = GcnImageDescriptor.ResolveTexture(View(first, last, store), shape with { Storage = store }, 1, 0).Request;
                Assert.Equal(attachment.Description.Data, request.Description.Data);
                Assert.Equal(attachment.Description.Resources, request.Description.Resources);
                Assert.Equal(attachment.Description.TileMode, request.Description.TileMode);
                Assert.Equal(attachment.Description.PixelFormat, request.Description.PixelFormat);
                for (var level = 0; level <= 10; level++)
                {
                    Assert.Equal(attachment.Description.MipLayout[level].Offset, request.Description.MipLayout[level].Offset);
                    Assert.Equal(attachment.Description.MipLayout[level].Pitch, request.Description.MipLayout[level].Pitch);
                }
                Assert.Equal((first, last - first + 1), (request.View.BaseLevel, request.View.LevelCount));
            }
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Fact]
    public void ComputeMipsJoinATargetThatIsNotBoundAgain()
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const uint word = 0x00409680;
            var context = Context();
            var id = Map(context);
            Write(context, Ring, PacketHeader.Make(16, PacketOpcode.SetContextRegister), 0x318,
                word, 0x0FF000FF, 0x00007F7F, 0, 0x0000071C, 0x000001CE, 0, 0, 0, 0, 0, 0, 0, 0,
                0xC0001000, 1920u | (1080u << 16));
            Assert.Equal(0, Ding(context, id, 18));
            uint[] Store(uint level) => GcnImageDescriptor.Normalize(
                [word, 0x1C700000, 0x710DC77F, 0x92E003AC | (level << 16) | (level << 12), 0x00FFE000,
                    GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker, 0, 0], ShaderStage.Compute, 1, "test");
            var stored = new TextureDescriptorWords(Store(1));
            Assert.Equal(((ulong)word << 8, 1u, 1u, 10u), (stored.BaseAddress, stored.BaseLevel, stored.LastLevel, stored.MaxMip));
            Assert.Equal(10u, new TextureDescriptorWords(Store(2)).MaxMip);
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Fact]
    public void ComputeMipsMoveATargetWhoseHostChainDoesNotFit()
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const uint word = 0x00409600;
            const ulong backing = 0x2_0000_4000;
            const ulong chain = 0x2_0001_0000;
            var context = Context();
            var id = Map(context);
            var offset = Ring;
            var end = 0u;
            var allocations = 0;
            var detiler = new GcnSampledImageDetiler(context.Memory, _ => { allocations++; return backing; });
            ColorTargetWords Bind()
            {
                Write(context, offset, PacketHeader.Make(16, PacketOpcode.SetContextRegister), 0x318,
                    word, 0x7F, 0x3FFF, 0, 0x0002A028, 14, 0, 0, 0, 0, 0, 0, 0, 0,
                    0xC0001000, 1024u | (1024u << 16));
                offset += 18 * 4;
                end += 18;
                Assert.Equal(0, Ding(context, id, end));
                return AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1).TypedRegisters.Context.ColorTargets[0];
            }
            TextureDescriptorWords View(uint firstLevel, uint lastLevel, bool store) => new(GcnImageDescriptor.Normalize(
                [word, 0x00A00000, 0x70FFC3FF, 0x92E00FAC | (lastLevel << 16) | (firstLevel << 12), 0x007FE000,
                    store ? GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker : 0, 0, 0], ShaderStage.Compute, 1, "test", detiler));

            Assert.Equal((ulong)word << 8, Bind().BaseAddress);
            foreach (var level in new[] { 1u, 2u, 10u })
            {
                var stored = View(level, level, true);
                Assert.Equal((chain, level, 10u), (stored.BaseAddress, stored.BaseLevel, stored.MaxMip));
            }
            Assert.Equal(1, allocations);
            Assert.Equal((chain, 10u, 10u), (View(0, 10, false).BaseAddress, View(0, 10, false).LastLevel, View(0, 10, false).MaxMip));
            var target = Bind();
            Assert.Equal((chain, 10u), (target.BaseAddress, target.MaxMip));
            Assert.True(GrownTargets.TryTake(chain, out var source));
            Assert.Equal((ulong)word << 8, source);
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(2u)]
    [InlineData(4u)]
    public void AColorSurfaceStoredInADepthTilingUsesAHostImage(uint tile)
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const ulong address = 0x1_6000_0000;
            Assert.Equal(0u, GcnBufferDescriptor.Normalize([0x60000000, 1, 0,
                GcnStorageImageLowering.ProjectionMarker | (1u << 26) | (tile << 20) | (9u << 16) | (7u << 6) | 14u])[2]);
            uint[] View(bool store) => GcnImageDescriptor.Normalize([(uint)(address >> 8), 0x1CE00000, 0x700FC0FF,
                0x90000FAC | (tile << 20), 0x001FE000, store ? GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker : 0, 0, 0],
                ShaderStage.Compute, 1, "test");
            Assert.Equal(new uint[8], View(false));
            var stored = new TextureDescriptorWords(View(true));
            Assert.Equal(address, stored.BaseAddress);
            Assert.Equal(GuestPixelFormat.Bits32_32_32_32Float, stored.Format);
            Assert.Equal(View(true), View(false));
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Fact]
    public void AFiveSixFiveColorTargetCanBeSampled()
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            var context = Context();
            var id = Map(context);
            Write(context, Ring, PacketHeader.Make(16, PacketOpcode.SetContextRegister), 0x318,
                0x00409680, 0xFF, 0x7FFF, 0, 0x40, 14, 0, 0, 0, 0, 0, 0, 0, 0,
                0xC0001000, 2048u | (1024u << 16));
            Assert.Equal(0, Ding(context, id, 18));
            var sampled = new TextureDescriptorWords(GcnImageDescriptor.Normalize(
                [0x00409680, 0x01000000, 0x70FFC7FF, 0x90E003AC, 0x00FFE000, 0, 0, 0], ShaderStage.Pixel, 1, "test"));
            Assert.Equal(0x40968000UL, sampled.BaseAddress);
            Assert.Equal(GuestPixelFormat.Bits5_6_5UNorm, sampled.Format);
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Fact]
    public void CubeArrayLevelsStoredByComputeShareOneBacking()
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const ulong address = 0x1_6000_0000;
            const ulong backing = 0x2_0000_0000;
            var allocations = 0;
            var detiler = new GcnSampledImageDetiler(Context().Memory, _ => { allocations++; return backing; });
            uint[] View(uint type, uint firstLevel, uint lastLevel, uint firstLayer, uint lastLayer, bool store, uint cubes = 21) =>
                GcnImageDescriptor.Normalize([(uint)(address >> 8), 0x1C700000, 0x707FC1FF,
                    (type << 28) | 0x02E00FAC | (lastLevel << 16) | (firstLevel << 12), 0x003FE000 | (type == 11 ? cubes - 1 : cubes * 6 - 1),
                    firstLayer | (lastLayer << 13) | (store ? GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker : 0), 0, 0],
                    ShaderStage.Compute, 1, "test", detiler);
            var faces = new ShaderImageShape(false, true, false, false, false, TextureNumericClass.Float);

            Assert.Equal(new uint[8], View(13, 0, 9, 12, 17, false));
            Assert.Equal(new uint[8], View(13, 0, 0, 6, 126, true));
            Assert.Equal(0, allocations);

            foreach (var (type, level, firstLayer, lastLayer) in new[] { (13u, 0u, 6u, 11u), (13u, 9u, 6u, 11u), (13u, 3u, 0u, 125u), (11u, 2u, 19u, 19u) })
            {
                var request = GcnImageDescriptor.ResolveTexture(View(type, level, level, firstLayer, lastLayer, true), faces with { Storage = true }, 1, 0).Request;
                Assert.Equal(backing, request.Description.Data.Address);
                Assert.Equal(GuestTileMode.RenderTarget, request.Description.TileMode);
                Assert.Equal(new SubresourceCount(10, lastLayer + 1), request.Description.Resources);
                Assert.Equal((level, 1u), (request.View.BaseLevel, request.View.LevelCount));
                Assert.Equal((firstLayer, lastLayer - firstLayer + 1), (request.View.BaseLayer, request.View.LayerCount));
            }

            foreach (var (type, level, firstLayer, lastLayer) in new[] { (13u, 0u, 12u, 17u), (11u, 1u, 18u, 23u), (11u, 0u, 0u, 125u) })
            {
                var request = GcnImageDescriptor.ResolveTexture(View(type, level, 9, firstLayer, lastLayer, false), faces, 1, 0).Request;
                Assert.Equal(backing, request.Description.Data.Address);
                Assert.Equal(new SubresourceCount(10, lastLayer + 1), request.Description.Resources);
                Assert.Equal((level, 10 - level), (request.View.BaseLevel, request.View.LevelCount));
                Assert.Equal((firstLayer, lastLayer - firstLayer + 1), (request.View.BaseLayer, request.View.LayerCount));
            }

            Assert.Equal(1, allocations);
            Assert.Equal(new uint[8], View(13, 0, 9, 0, 5, false, cubes: 20));
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Fact]
    public void AFaceRenderedIntoALevelOfACubeArrayReachesItsBacking()
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const ulong address = 0x1_6000_0000;
            const ulong backing = 0x2_0000_0000;
            var context = Context();
            var id = Map(context);
            var offset = Ring;
            var end = 0u;
            var detiler = new GcnSampledImageDetiler(context.Memory, _ => backing);
            uint[] View(uint type, uint level, uint firstLayer, uint lastLayer, bool store) => GcnImageDescriptor.Normalize(
                [(uint)(address >> 8), 0x1C700000, 0x707FC1FF, (type << 28) | 0x02E00FAC | (level << 16) | (level << 12), 0x003FE000 | (type == 11 ? 20u : 125u),
                    firstLayer | (lastLayer << 13) | (store ? GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker : 0), 0, 0],
                ShaderStage.Compute, 1, "test", detiler);
            ColorTargetWords Bind(ulong target, uint side, uint slice)
            {
                Write(context, offset, PacketHeader.Make(13, PacketOpcode.SetContextRegister), 0x318,
                    (uint)(target >> 8), side / 8 - 1, side * side / 64 - 1, slice | (slice << 13), 0x0006071C, 0x1CE, side | (side << 16), 0, 0, 0, 0);
                offset += 13 * 4;
                end += 13;
                Assert.Equal(0, Ding(context, id, end));
                return AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1).TypedRegisters.Context.ColorTargets[0];
            }

            Assert.Equal(address, Bind(address, 512, 2).BaseAddress);
            Assert.NotEqual(new uint[8], View(13, 0, 6, 11, true));
            var faces = new ShaderImageShape(false, true, false, false, false, TextureNumericClass.Float);
            foreach (var (level, side, slice, start) in new[] { (0u, 512u, 2u, 0UL), (1u, 256u, 23u, 0x800_0000UL) })
            {
                var target = Bind(address + start, side, slice);
                var attached = ImageRequestBuilders.ColorTarget(in target, 15, 0, false)!.Value;
                var sampled = GcnImageDescriptor.ResolveTexture(View(13, level, slice, slice, false), faces, 1, 0).Request;
                Assert.Equal(backing, attached.Request.Description.Data.Address);
                Assert.Equal(sampled.Description.Data, attached.Request.Description.Data);
                Assert.Equal(sampled.Description.Resources, attached.Request.Description.Resources);
                Assert.Equal(sampled.Description.TileMode, attached.Request.Description.TileMode);
                Assert.Equal(sampled.Description.PixelFormat, attached.Request.Description.PixelFormat);
                Assert.Equal((level, slice, 1u), (attached.Request.View.BaseLevel, attached.Request.View.BaseLayer, attached.Request.View.LayerCount));
                Assert.Equal((side, side), (attached.Extent.Width, attached.Extent.Height));
            }
            var other = Bind(address + 0x900_0000, 256, 3);
            Assert.Equal((address + 0x900_0000, 0u), (other.BaseAddress, other.MipLevel));
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Fact]
    public void AMipChainStoredByComputeIsSampledAsOneTexture()
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const ulong address = 0x1_6075_0000;
            uint[] sampled = [(uint)(address >> 8), 0x1C600000, 0x701FDFFF, 0x96E303AC, 0x03FFE000, 0, 0, 0];
            uint[] Store(uint level, uint last = 3) => GcnImageDescriptor.Normalize([(uint)(address >> 8), 0xDC600040, 0x701FDFFF,
                0x92E003AC | ((last + level) << 16) | (level << 12), 0x03FFE000,
                GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker, 0, 0], ShaderStage.Compute, 2, "test");
            uint[] Sample() => GcnImageDescriptor.Normalize(sampled, ShaderStage.Vertex, 1, "test");
            var shape = new ShaderImageShape(false, false, false, false, false, TextureNumericClass.Float);

            Assert.Equal(new uint[8], Sample());
            Assert.Equal(new uint[8], Store(1));
            var version = GcnImageDescriptor.NormalizationVersion;
            for (var level = 0u; level < 4; level++)
            {
                var storage = GcnImageDescriptor.ResolveTexture(Store(level), shape with { Storage = true }, 2, 0).Request;
                Assert.Equal(new SharpEmu.HLE.GpuMemory.GuestSpan(address, 0x550000), storage.Description.Data);
                Assert.Equal(GuestTileMode.Linear, storage.Description.TileMode);
                Assert.Equal(4u, storage.Description.Resources.Levels);
                Assert.Equal(level, storage.View.BaseLevel);
            }

            Assert.Equal(version + 1, GcnImageDescriptor.NormalizationVersion);
            var texture = GcnImageDescriptor.ResolveTexture(Sample(), shape, 1, 0).Request;
            Assert.Equal(new SharpEmu.HLE.GpuMemory.GuestSpan(address, 0x550000), texture.Description.Data);
            Assert.Equal((4u, 0u, 4u), (texture.Description.Resources.Levels, texture.View.BaseLevel, texture.View.LevelCount));
            Assert.Equal(GuestPixelFormat.Bits11_11_10Float, texture.Description.GuestFormat);

            Assert.Equal(4u, new TextureDescriptorWords(Store(0, last: 4)).MaxMip);
            Assert.Equal((3u, 4u), (new TextureDescriptorWords(Sample()).LastLevel, new TextureDescriptorWords(Sample()).MaxMip));
            sampled[2] = 0x701FCFFF;
            Assert.Equal(new uint[8], Sample());
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Fact]
    public void FullColorCopyCanReuseAMultisampleAttachmentForASingleSampleView()
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const ulong source = 0x1_1000_0000;
            const ulong destination = 0x1_1400_0000;
            const ulong size = 1920 * 832 * 8;
            uint[] words = [(uint)(source >> 8), 0x1CC00000, 1919 | (799 << 14), 0x94E00FAC, 1919 << 13,
                GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker, 0, 0];
            var stored = GcnImageDescriptor.Normalize(words, ShaderStage.Compute, 1, "test");
            var attachment = new ColorTargetWords
            {
                BaseAddress = destination, Info = 0x2E024, Attrib = 14 | (2 << 12) | (2 << 15),
                Attrib2 = 799 | (1919 << 14), Attrib3 = (1u << 24) | ((uint)GuestTileMode.RenderTarget << 14),
            };
            GcnImageDescriptor.ObserveColorTarget(destination, attachment, 1920, 832, 14);
            uint[] msaa = [(uint)(destination >> 8), 9 << 20, words[2], 0xE4E20FAC, words[4], 0, 0, 0];
            var original = GcnImageDescriptor.Normalize(msaa, ShaderStage.Compute, 1, "test");
            Assert.Equal(destination, new TextureDescriptorWords(original).BaseAddress);
            words[0] = (uint)(destination >> 8);
            words[5] = 0;
            Assert.False(GcnImageDescriptor.TryResolveColorCopy(source, destination, size - 4, out _, out _));
            Assert.Equal(new uint[8], GcnImageDescriptor.Normalize(words, ShaderStage.Pixel, 2, "test"));
            var before = GcnImageDescriptor.NormalizationVersion;
            Assert.True(GcnImageDescriptor.TryResolveColorCopy(source, destination, size, out var from, out var to));
            Assert.True(GcnImageDescriptor.NormalizationVersion > before);
            Assert.Equal(1u, to.Description.Samples);
            Assert.Equal(from.Description.PixelFormat, to.Description.PixelFormat);
            stored[0] = words[0];
            Assert.Equal(stored, GcnImageDescriptor.Normalize(words, ShaderStage.Pixel, 2, "test"));
            Assert.Equal(original, GcnImageDescriptor.Normalize(msaa, ShaderStage.Compute, 1, "test"));
            var version = GcnImageDescriptor.NormalizationVersion;
            Assert.True(GcnImageDescriptor.TryResolveColorCopy(source, destination, size, out _, out _));
            Assert.Equal(version, GcnImageDescriptor.NormalizationVersion);

            // A later CB binding supplies the padded allocation missing from the storage descriptor.
            var rendered = attachment with
            {
                BaseAddress = source, Info = 0x60730, Attrib = 14,
                GuestLayoutKey = GcnImageDescriptor.ColorLayoutKey(1920, 14, false),
            };
            GcnImageDescriptor.ObserveColorTarget(source, rendered, 1920, 832, 14);
            version = GcnImageDescriptor.NormalizationVersion;
            Assert.True(GcnImageDescriptor.TryResolveColorCopy(source, destination, size, out _, out to));
            Assert.True(GcnImageDescriptor.NormalizationVersion > version);
            var sampled = new TextureDescriptorWords(GcnImageDescriptor.Normalize(words, ShaderStage.Pixel, 2, "test"));
            Assert.Equal(destination, sampled.BaseAddress);
            Assert.Equal(GuestTileMode.RenderTarget, sampled.TileMode);
            Assert.Equal(to.Description.TileMode, sampled.TileMode);
            Assert.Equal(original, GcnImageDescriptor.Normalize(msaa, ShaderStage.Compute, 1, "test"));
            version = GcnImageDescriptor.NormalizationVersion;
            Assert.True(GcnImageDescriptor.TryResolveColorCopy(source, destination, size, out _, out _));
            Assert.Equal(version, GcnImageDescriptor.NormalizationVersion);
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0x60730u)]
    [InlineData(10u << 2)]
    public void PaddedCopiesOfComputeOutputPreserveTheVisibleSurfaceAcrossCopies(uint previousInfo)
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const ulong source = 0x1_1000_0000;
            const ulong first = 0x1_1200_0000;
            const ulong second = 0x1_1400_0000;
            const ulong size = 1920 * 832 * 8;
            var context = Context();
            var frontend = new GcnShaderFrontend();
            const ulong codeAddress = Base + 0x4000;
            uint[] code = [0x936AC008, 0x4A00006A, 0xE0002000, 0x80000100, 0x7DA80006,
                0xBF8C0F70, 0xE0102000, 0x80010100, 0xBF810000];
            Write(context, codeAddress, code);
            var shader = new RegisteredShader(codeAddress, 0, (uint)code.Length * 4, 0, 0, 0, 0);
            var input = new ComputeInputInfo { ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1 };
            var system = new Gen5ComputeSystemRegisters(8, null, null, null);
            const uint records = (uint)(size / 4);
            bool Copy(ulong src, ulong dst, uint groups, out ImageRequest read, out ImageRequest write)
            {
                uint[] user = [(uint)src, (uint)(src >> 32) | 0x40000, records, 0x20024004,
                    (uint)dst, (uint)(dst >> 32) | 0x43000, records, 0x24004];
                return frontend.TryResolveImageCopy(context, shader, user, input, system, groups, 1, 1, out read, out write);
            }
            uint[] words = [(uint)(source >> 8), 0x1CC00000, 1919 | (799 << 14), 0x94E00FAC, 1919 << 13,
                GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker, 0, 0];
            if (previousInfo != 0)
            {
                var previous = new ColorTargetWords
                {
                    BaseAddress = second, Info = previousInfo, Attrib = 14,
                    Attrib2 = 399 | (959 << 14), Attrib3 = (1u << 24) | ((uint)GuestTileMode.RenderTarget << 14),
                    GuestLayoutKey = GcnImageDescriptor.ColorLayoutKey(1024, 14, false),
                };
                GcnImageDescriptor.ObserveColorTarget(second, previous, 1024, 448, 14);
                var oldSource = previous with { BaseAddress = source };
                GcnImageDescriptor.ObserveColorTarget(source, oldSource, 1024, 448, 14);
            }
            var stored = GcnImageDescriptor.Normalize(words, ShaderStage.Compute, 1, "test");
            Assert.False(GcnImageDescriptor.TryResolveColorCopy(source, first, size - 4, out _, out _));
            Assert.False(Copy(source, first, records / 64 - 1, out _, out _));
            Assert.True(Copy(source, first, records / 64, out var from, out var middle));
            if (previousInfo != 0)
            {
                var attachment = new ColorTargetWords
                {
                    BaseAddress = source, Info = previousInfo, Attrib = 14,
                    Attrib2 = 399 | (959 << 14), Attrib3 = (1u << 24) | ((uint)GuestTileMode.RenderTarget << 14),
                };
                GcnImageDescriptor.ObserveColorTarget(source, attachment, 1024, 448, 14);
                words[5] = 0;
                Assert.Equal(stored, GcnImageDescriptor.Normalize(words, ShaderStage.Pixel, 2, "test"));
                Assert.False(Copy(source, first, records / 64, out _, out _));
                words[5] = GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker;
                Assert.Equal(stored, GcnImageDescriptor.Normalize(words, ShaderStage.Compute, 1, "test"));
                Assert.True(Copy(source, first, records / 64, out _, out _));
            }
            if (previousInfo != 0)
            {
                const ulong other = 0x1_1600_0000;
                var larger = new ColorTargetWords
                {
                    BaseAddress = other, Info = 0x60730, Attrib = 14,
                    Attrib2 = 1079 | (1919 << 14), Attrib3 = (1u << 24) | ((uint)GuestTileMode.RenderTarget << 14),
                };
                GcnImageDescriptor.ObserveColorTarget(other, larger, 1920, 1088, 14);
                Assert.False(Copy(first, other, records / 64, out _, out _));
                var widerTexels = larger with { Attrib2 = 799 | (1919 << 14), Info = (14u << 2) | (7u << 8) };
                GcnImageDescriptor.ObserveColorTarget(other, widerTexels, 1920, 832, 14);
                Assert.False(Copy(first, other, records / 64, out _, out _));
                var alias = larger with { Attrib2 = 399 | (959 << 14), BaseAddress = other + 0x1000000 };
                GcnImageDescriptor.ObserveColorTarget(other, alias, 1024, 448, 14);
                Assert.False(Copy(first, other, records / 64, out _, out _));
            }
            var before = GcnImageDescriptor.NormalizationVersion;
            Assert.True(Copy(first, second, records / 64, out var next, out var to));
            Assert.True(GcnImageDescriptor.NormalizationVersion > before);
            Assert.True(Copy(second, first, records / 64, out _, out _));
            code[4] ^= 1;
            Write(context, codeAddress, code);
            Assert.False(Copy(first, second, records / 64, out _, out _));
            Assert.Equal(middle.Description.Data, next.Description.Data);
            var shape = new ShaderImageShape(false, false, false, false, false, TextureNumericClass.Float);
            var original = GcnImageDescriptor.ResolveTexture(stored, shape with { Storage = true }, 1, 0).Request.Description;
            Assert.Equal(original.Data, from.Description.Data);
            Assert.Equal(original.TileMode, from.Description.TileMode);
            words[0] = (uint)(second >> 8);
            words[5] = 0;
            var sampled = GcnImageDescriptor.Normalize(words, ShaderStage.Pixel, 2, "test");
            var texture = GcnImageDescriptor.ResolveTexture(sampled, shape, 2, 0).Request.Description;
            Assert.Equal(second, texture.Data.Address);
            Assert.Equal(to.Description.Data, texture.Data);
            Assert.Equal(800u, texture.Extent.Height);
            Assert.Equal(to.Description.GuestLayoutKey, texture.GuestLayoutKey);
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Theory]
    [InlineData(1u, 1u)]
    [InlineData(120u, 50u)]
    [InlineData(128u, 128u)]
    public void ComputeStoreEstablishesOnlyItsExactTiledView(uint width, uint height)
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            var context = Context();
            Write(context, Base + 0x800, 0xF0200100, 0x00020400, 0xBF810000);
            Assert.True(GcnShaderDecoder.TryDecode(context.Memory, Base + 0x800, 12, out var raw, out var error), error);
            Assert.True(GcnStorageImageLowering.TryLower(raw, out var program, out error), error);
            var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, 0xD533, 0, 16,
                normalizeBufferDescriptor: GcnBufferDescriptor.Normalize,
                normalizeImageDescriptor: GcnImageDescriptor.Normalize);
            uint[] image = [0x01100000, 0x1C400000, (width - 1) | ((height - 1) << 14), 0x94E00204, 127 << 13, 0, 0, 0];
            uint[] Sample() => GcnImageDescriptor.Normalize(image, ShaderStage.Pixel, 1, "test");
            Assert.Equal(new uint[8], Sample());
            var version = GcnImageDescriptor.NormalizationVersion;
            var snapshot = new ResourceSnapshot();
            var specialization = new ResourceSpecialization();
            var inputs = new ResourceRuntimeInputs { UserData = [0, 0, 0, 0, 0, 0, 0, 0, .. image] };
            Assert.True(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization, out var failure), failure.ToString());
            var stored = Assert.Single(snapshot.Images);
            Assert.Equal(0x1_1000_0000UL, new TextureDescriptorWords(stored).BaseAddress);
            Assert.True(GcnImageDescriptor.NormalizationVersion > version);
            Assert.Equal(stored, Sample());
            image[4] = 255 << 13;
            Assert.Equal(new uint[8], Sample());
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Theory]
    [InlineData(4u, 7u, GuestPixelFormat.Bits32Float, 1u)]
    [InlineData(2u, 0u, GuestPixelFormat.Bits16UNorm, 1u)]
    [InlineData(4u, 7u, GuestPixelFormat.Bits32Float, 4u)]
    public void ComputeDepthStoreEstablishesTheSurfaceThatReadsAndDepthPassesShare(uint data, uint number, GuestPixelFormat format, uint layers)
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            const ulong address = 0x1_1000_0000;
            const uint load = GcnImageDescriptor.NativeStorageMarker;
            const uint store = load | GcnImageDescriptor.NativeStoreMarker;
            var last = layers - 1;
            uint[] image = [(uint)(address >> 8), (data << 20) | (number << 26), 959 | (539 << 14),
                ((layers == 1 ? 9u : 13u) << 28) | 0x924, (1023 << 13) | last, last << 13, 0, 0];
            uint[] Words(uint markers)
            {
                var words = image.ToArray();
                words[5] |= markers;
                return words;
            }
            uint[] Normalize(uint markers, ShaderStage stage) => GcnImageDescriptor.Normalize(Words(markers), stage, 1, "test");

            Assert.Equal(new uint[8], Normalize(0, ShaderStage.Pixel));
            Assert.Equal(new uint[8], Normalize(load, ShaderStage.Compute));
            Assert.Throws<SerialResolveRequiredException>(() =>
                new GcnShaderFrontend().NormalizeImageForResolution(Words(store), ShaderStage.Compute, 1, "test", allowPreparation: false));
            Assert.False(GcnImageDescriptor.IsGpuDepthAddress(address));

            var version = GcnImageDescriptor.NormalizationVersion;
            var stored = Normalize(store, ShaderStage.Compute);
            Assert.True(GcnImageDescriptor.NormalizationVersion > version);
            var texture = new TextureDescriptorWords(stored);
            Assert.Equal(address, texture.BaseAddress);
            Assert.Equal(GuestTileMode.Depth, texture.TileMode);
            Assert.Equal(format, texture.Format);
            Assert.Equal((960u, 540u), (texture.Width + 1, texture.Height + 1));
            Assert.Equal(stored, Normalize(load, ShaderStage.Compute));
            Assert.Equal(stored, Normalize(0, ShaderStage.Pixel));

            version = GcnImageDescriptor.NormalizationVersion;
            Assert.Equal(stored, Normalize(store, ShaderStage.Compute));
            Assert.Equal(version, GcnImageDescriptor.NormalizationVersion);
            image[2] = 1919 | (1079 << 14);
            image[4] = (2047 << 13) | last;
            Assert.Equal(new uint[8], Normalize(0, ShaderStage.Pixel));
            var replaced = new TextureDescriptorWords(Normalize(store, ShaderStage.Compute));
            Assert.True(GcnImageDescriptor.NormalizationVersion > version);
            Assert.Equal(address, replaced.BaseAddress);
            Assert.Equal((1920u, 1080u), (replaced.Width + 1, replaced.Height + 1));
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Theory]
    [InlineData(0x1C400000u, 0x90010924u)]
    [InlineData(0x00A00000u, 0x90000924u)]
    [InlineData(0x1C400000u, 0xA0000924u)]
    public void OnlyAWholeDepthSurfaceIsEstablishedByAComputeStore(uint format, uint layout)
    {
        GcnImageDescriptor.ResetLayouts();
        try
        {
            uint[] image = [0x01100000, format, 959 | (539 << 14), layout, 1023 << 13,
                GcnImageDescriptor.NativeStorageMarker | GcnImageDescriptor.NativeStoreMarker, 0, 0];
            Assert.Equal(new uint[8], GcnImageDescriptor.Normalize(image, ShaderStage.Compute, 1, "test"));
            Assert.False(GcnImageDescriptor.IsGpuDepthAddress(0x1_1000_0000));
        }
        finally
        {
            GcnImageDescriptor.ResetLayouts();
        }
    }

    [Theory]
    [InlineData(10u, false)]
    [InlineData(10u, true)]
    [InlineData(14u, false)]
    [InlineData(14u, true)]
    public void NativeColorImageAccessesMaterializeAndCompileWithoutATiledBufferProjection(uint tile, bool store)
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring, PacketHeader.Make(17, PacketOpcode.SetContextRegister), 0x318,
            0x00409090, 239, 32639, 0, 10u << 2, tile, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.Equal(0, Ding(context, id, 17));
        Write(context, Base + 0x800, store ? 0xF0200F00u : 0xF0000F00u, 0x00020400, 0xBF810000);
        Assert.True(GcnShaderDecoder.TryDecode(context.Memory, Base + 0x800, 12, out var raw, out var error), error);
        Assert.True(GcnStorageImageLowering.TryLower(raw, out var program, out error), error);
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, 0xD532, 0, 16,
            normalizeBufferDescriptor: GcnBufferDescriptor.Normalize,
            normalizeImageDescriptor: GcnImageDescriptor.Normalize);
        uint[] userData = [0, 0, 0, 0, 0, 0, 0, 0,
            0x00409090, 10u << 20, 1919u | (1079u << 14),
            (9u << 28) | (tile << 20) | 0xFAC, 1919u << 13, 0, 0, 0];
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, new ResourceRuntimeInputs { UserData = userData },
            ref snapshot, ref specialization, out var failure), failure.ToString());
        Assert.Equal(0u, Assert.Single(snapshot.Buffers)[2]);
        var image = new TextureDescriptorWords(Assert.Single(snapshot.Images));
        Assert.Equal(0x40909000UL, image.BaseAddress);
        Assert.Equal(GuestTileMode.Linear, image.TileMode);
        Assert.Equal(1920u, image.Width + 1);
        Assert.Equal(1088u, image.Height + 1);
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 16),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false, 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 8, LocalSizeY = 8, WaveSize = 64 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out error), error);
        Assert.NotEmpty(shader.Spirv);
    }

    [Fact]
    public void LegacyColorExtentWritesInvalidateCachedTargetsAndPreserveSnapshots()
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring, PacketHeader.Make(17, PacketOpcode.SetContextRegister), 0x318,
            0x00400000, 239, 32639, 0, 10u << 2, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.Equal(0, Ding(context, id, 17));
        var banks = AgcExports.GetHeadlessCommandStreamForTests(context.Memory).Queue.GetInterpreter(1).TypedRegisters;
        var snapshot = banks.Snapshot();
        var stamp = banks.Stamp(RegisterStamp.ColorTargets);

        Write(context, Ring + 17 * 4, PacketHeader.Make(3, PacketOpcode.SetContextRegister), 0x31A, 16319);
        Assert.Equal(0, Ding(context, id, 20));

        Assert.True(banks.Stamp(RegisterStamp.ColorTargets) > stamp);
        Assert.Equal(544u, banks.Context.ColorTargets[0].Height + 1);
        Assert.Equal(1088u, snapshot.Context.ColorTargets[0].Height + 1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void FullGcnSurfaceCopyUsesNativeImagesWithTheirHostLayout(bool threadDimensions, bool eightUserScalars)
    {
        var context = Context();
        var id = Map(context);
        var source = eightUserScalars ? 0x181500000UL : 0x0040808000UL;
        var destination = eightUserScalars ? 0x1853C0000UL : 0x0041800000UL;
        if (eightUserScalars)
        {
            Write(context, Ring, PacketHeader.Make(16, PacketOpcode.SetContextRegister), 0x318,
                (uint)(source >> 8), 239, 32639, 0, 0x28828, 14, 0, 0, 0, 0, 0, 0, 0, 0,
                0xC0001000, 1920u | (1080u << 16));
            Assert.Equal(0, Ding(context, id, 18));
        }
        else
        {
            Write(context, Ring, PacketHeader.Make(17, PacketOpcode.SetContextRegister), 0x318,
                (uint)(source >> 8), 239, 32639, 0, 0x28828, 14, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            Assert.Equal(0, Ding(context, id, 17));
        }
        const ulong codeAddress = Base + 0x4000;
        uint[] code = eightUserScalars
            ? [0xBEEB03FF, 9, 0x936AC008, 0xD2BA0000, 0x0401006A, 0xE0002000, 0x80000100,
                0xD1A80000, 0x00020006, 0xBF8C0F70, 0xE0102000, 0x80010100, 0xBF810000]
            : [0xBEEB03FF, 7, 0x8F00860C, 0x4A000000, 0xE0002000, 0x80010100,
                0x7D88000A, 0xBE80246A, 0xBF8C0F70, 0xE0102000, 0x80020100, 0xBF810000];
        Write(context, codeAddress, code);
        var shader = new RegisteredShader(codeAddress, 0, (uint)code.Length * 4, 0, 0, 0, 0);
        var frontend = new GcnShaderFrontend();
        var sourceRegister = eightUserScalars ? 0 : 4;
        var user = new uint[sourceRegister + 8];
        var descriptorFlags = eightUserScalars ? 0x43000u : 0x40000u;
        uint[] descriptors = [(uint)source, descriptorFlags | (uint)(source >> 32), 2088960, 0x24004,
            (uint)destination, descriptorFlags | (uint)(destination >> 32), 2088960, 0x24004];
        descriptors.CopyTo(user, sourceRegister);
        var input = new ComputeInputInfo { ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1,
            DispatchThreadDimensions = threadDimensions };
        var system = new Gen5ComputeSystemRegisters((uint)sourceRegister + 8, null, null, null);
        var x = threadDimensions ? 2088960u : 32640u;
        Assert.True(frontend.TryResolveImageCopy(context, shader, user, input, system, x, 1, 1, out var from, out var to));
        Assert.Equal(source, from.Description.Data.Address);
        Assert.Equal(destination, to.Description.Data.Address);
        if (eightUserScalars)
        {
            Assert.Equal(1080u, from.Description.Extent.Height);
            Assert.Equal(GuestTileMode.Linear, from.Description.TileMode);
            Assert.Equal(1920UL * 1080 * 4, from.Description.Data.Size);
        }
        else
        {
            Assert.Equal(GuestTileMode.Linear, from.Description.TileMode);
            Assert.Equal(2088960UL * 4, from.Description.Data.Size);
        }
        Assert.Equal(from.Description.Data.Size, to.Description.Data.Size);
        Assert.Equal(from.Description.Extent, to.Description.Extent);

        // Partial copies, modified kernels and mismatched descriptor lengths stay on the normal path.
        Assert.False(frontend.TryResolveImageCopy(context, shader, user, input, system, x - 1, 1, 1, out _, out _));
        user[sourceRegister + 6]--;
        Assert.False(frontend.TryResolveImageCopy(context, shader, user, input, system, x, 1, 1, out _, out _));
        user[sourceRegister + 6]++;
        Assert.False(frontend.TryResolveImageCopy(context, shader, user, input, system with { WorkGroupXRegister = 9 }, x, 1, 1, out _, out _));
        code[^1] ^= 1;
        Write(context, codeAddress, code);
        Assert.False(frontend.TryResolveImageCopy(context, shader, user, input, system, x, 1, 1, out _, out _));
    }

    [Theory]
    [InlineData(7u, 0u, 0u, 0x80D17000u)]
    [InlineData(0u, 8u, 0u, 0x80D17001u)]
    [InlineData(0u, 0u, 3u, 0x80D17002u)]
    public void InvalidQueueArgumentsReturnGnmErrors(uint pipe, uint queue, uint dwords, uint error)
    {
        var context = Context();
        SetMapArguments(context, dwords);
        context[CpuRegister.Rdi] = pipe;
        context[CpuRegister.Rsi] = queue;
        Assert.Equal(unchecked((int)error), GnmDriverExports.MapComputeQueue(context));
    }

    [Fact]
    public void QueueMappingsAndDeveloperServicesAreGnmOnly()
    {
        foreach (var nid in new[] { "29oKvKXzEZo", "bX5IbRvECXk", "iCO804ZgzdA", "KXltnCwEJHQ",
            "TLV4mswiZ4A", "Kx-h-nWQJ8A", "0BzLGljcwBo", "VOx8NGmHXTs", "hsZPf1lON7E", "yb2cRhagD1I",
            "5uFKckiJYRM", "GGsn7jMTxw4", "im2ZuItabu4", "+AFvOEXrKJk", "4v+otIIdjqg", "Z43vKp5k7r0",
            "oYM+YzfCm2Y", "mLVL7N7BVBg", "V31V01UiScY", "cFCp0NX8wf0", "HlTPoZ-oY7Y", "X9Omw9dwv5M",
            "1qXLHIpROPE", "b08AgtPlHPg", "jRcI8VcgTz4", "Ga6r7H6Y0RI", "byXlqupd8cE", "ffrNQOshows",
            "jiItzS6+22g", "nLM2i2+65hA", "GNlx+y7xPdE", "ZFqKFl23aMc", "nvEwfYAImTs", "9Mv61HaMhfA",
            "4Mv9OXypBG8", "k8EXkhIP+lM", "yhFCnaz5daw", "fhKwCVVj9nk" })
        {
            Assert.Single(GnmExportRegistry.CreateExports(), export => export.Nid == nid);
            Assert.DoesNotContain(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5), export => export.Nid == nid);
        }
        Assert.Equal(unchecked((int)0x80D13FFF), GnmDriverExports.ValidateCommandBuffers(Context()));
        Assert.Equal(unchecked((int)0x8EEE00FF), GnmDriverExports.RejectResourceRegistration(Context()));
        Assert.Equal(0, GnmDriverExports.DriverCaptureInProgress(Context()));
        Assert.Equal(1, GnmDriverExports.AreSubmitsAllowed(Context()));
    }

    [Fact]
    public void ComputeWaitOnAddressWritesAMemoryWaitBetweenNops()
    {
        var context = Context();
        context[CpuRegister.Rdi] = Result;
        context[CpuRegister.Rsi] = 14;
        context[CpuRegister.Rdx] = StreamRunner.LabelAddress;
        context[CpuRegister.Rcx] = 0xFFFF_FFFF;
        context[CpuRegister.R8] = 3;
        context[CpuRegister.R9] = 1;
        var export = Assert.Single(GnmExportRegistry.CreateExports(), export => export.Nid == "ffrNQOshows");

        Assert.Equal(0, export.Function(context));
        var bytes = new byte[14 * sizeof(uint)];
        Assert.True(context.Memory.TryRead(Result, bytes));
        var commands = MemoryMarshal.Cast<byte, uint>(bytes).ToArray();
        Assert.Equal(
            new[]
            {
                PacketHeader.Make(4, PacketOpcode.Nop), 0u, 0u, 0u,
                PacketHeader.Make(7, PacketOpcode.WaitRegisterMemory), 0x13u,
                StreamRunner.Low(StreamRunner.LabelAddress) & ~3u, StreamRunner.High(StreamRunner.LabelAddress), 1u, 0xFFFF_FFFFu, 10u,
                PacketHeader.Make(3, PacketOpcode.Nop), 0u, 0u,
            },
            commands);

        var runner = new StreamRunner();
        runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        runner.Host.WriteDword(StreamRunner.LabelAddress, 1);
        Assert.Equal(SubmissionProgress.Complete, runner.Run(commands));

        context[CpuRegister.Rsi] = 12;
        Assert.Equal(-1, export.Function(context));
    }

    [Fact]
    public void WorkloadDoorbellRunsTheMappedRing()
    {
        var context = Context();
        var id = Map(context);
        Write(context, Ring, PacketHeader.Make(5, PacketOpcode.WriteData), 0x100,
            unchecked((uint)Result), (uint)(Result >> 32), 123);
        var export = Assert.Single(GnmExportRegistry.CreateExports(), export => export.Nid == "byXlqupd8cE");
        context[CpuRegister.Rdi] = id;
        context[CpuRegister.Rsi] = 5;
        context[CpuRegister.Rdx] = 77;
        Assert.Equal(0, export.Function(context));
        Assert.True(context.TryReadUInt32(Result, out var written));
        Assert.Equal(123u, written);
        Assert.True(context.TryReadUInt32(ReadPointer, out var read));
        Assert.Equal(5u, read);
    }

    [Theory]
    [InlineData("GNlx+y7xPdE", 30u, 0x108u, 0xC01E0286u)]
    [InlineData("nLM2i2+65hA", 29u, 0x88u, 0xC01E02E5u)]
    public void HullAndGeometryUpdatesLeaveContextRegistersInNops(string nid, uint length, uint program, uint context0)
    {
        var context = Context();
        Write(context, Base + 0x800, 0x1234, 0, 1, 2, 3, 4, 5);
        context[CpuRegister.Rdi] = Ring;
        context[CpuRegister.Rsi] = length;
        context[CpuRegister.Rdx] = Base + 0x800;
        context[CpuRegister.Rcx] = 9;
        Assert.Equal(0, Assert.Single(GnmExportRegistry.CreateExports(), export => export.Nid == nid).Function(context));
        var bytes = new byte[length * sizeof(uint)];
        Assert.True(context.Memory.TryRead(Ring, bytes));
        var commands = MemoryMarshal.Cast<byte, uint>(bytes).ToArray();
        Assert.Equal(program, commands[1]);
        Assert.Equal(0x1234u, commands[2]);
        Assert.Equal(context0, commands[9]);
        var contextWrites = 0;
        for (var offset = 0u; offset < length; offset += PacketHeader.Length(commands[offset]))
            if (((commands[offset] >> 8) & 0xFF) == PacketOpcode.SetContextRegister)
                contextWrites++;
        Assert.Equal(0, contextWrites);
    }

    [Fact]
    public void PriorityQueueMappingMapsTheSameRingAsTheBaseMapping()
    {
        var context = Context();
        SetMapArguments(context, 256);
        context[CpuRegister.R9] = 1;
        var export = Assert.Single(GnmExportRegistry.CreateExports(), export => export.Nid == "A+uGq+3KFtQ");
        Assert.Equal(1, export.Function(context));
        Assert.Equal(unchecked((int)0x80D170FF), export.Function(context));
    }

    private static CpuContext Context()
    {
        GcnShaderFrontend.ResetVertexFetchTargets();
        return new(new FakeCpuMemory(Base, 0x10000), Generation.Gen4);
    }

    private static void SetMapArguments(CpuContext context, uint dwords)
    {
        context[CpuRegister.Rdi] = 0;
        context[CpuRegister.Rsi] = 0;
        context[CpuRegister.Rdx] = Ring;
        context[CpuRegister.Rcx] = dwords;
        context[CpuRegister.R8] = ReadPointer;
    }

    private static uint Map(CpuContext context, uint dwords = 256)
    {
        SetMapArguments(context, dwords);
        Assert.Equal(1, GnmDriverExports.MapComputeQueue(context));
        return (uint)context[CpuRegister.Rax];
    }

    private static int Ding(CpuContext context, uint id, uint offset)
    {
        context[CpuRegister.Rdi] = id;
        context[CpuRegister.Rsi] = offset;
        return GnmDriverExports.DingDong(context);
    }

    private static void Write(CpuContext context, ulong address, params uint[] values)
    {
        var bytes = new byte[values.Length * sizeof(uint)];
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * sizeof(uint)), values[i]);
        Assert.True(context.Memory.TryWrite(address, bytes));
    }
}
