// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using Xunit;

namespace SharpEmu.Libs.Tests.Agc;

public sealed class AgcDmaPacketTests
{
    [Theory]
    [InlineData(0u, 2u, 0UL)]
    [InlineData(3u, 2u, 0UL)]
    [InlineData(3u, 2u, 0x12345678UL)]
    [InlineData(3u, 3u, StreamRunner.DataAddress)]
    public void AsyncDmaPreservesArgumentSelectorsAndControls(uint destinationSelector, uint sourceSelector, ulong source)
    {
        const ulong memoryAddress = 0x2_1000_0000;
        const ulong commandBufferAddress = memoryAddress + 0x80;
        const ulong packetAddress = memoryAddress + 0x200;
        const ulong stackAddress = memoryAddress + 0x500;
        var memory = new FakeCpuMemory(memoryAddress, 0x1000);
        var context = new CpuContext(memory, Generation.Gen5);
        WriteQword(memory, commandBufferAddress + 0x10, packetAddress);
        WriteQword(memory, commandBufferAddress + 0x18, packetAddress + 28);
        WriteQword(memory, stackAddress + 8, source);
        WriteQword(memory, stackAddress + 16, 4);
        WriteQword(memory, stackAddress + 24, 1);
        WriteQword(memory, stackAddress + 32, 1);
        context[CpuRegister.Rdi] = commandBufferAddress;
        context[CpuRegister.Rsi] = destinationSelector;
        context[CpuRegister.Rdx] = 1;
        context[CpuRegister.Rcx] = StreamRunner.LabelAddress;
        context[CpuRegister.R8] = sourceSelector;
        context[CpuRegister.R9] = 2;
        context[CpuRegister.Rsp] = stackAddress;

        AgcExports.AcbDmaData(context);
        Assert.Equal(packetAddress, context[CpuRegister.Rax]);
        Span<byte> packetBytes = stackalloc byte[28];
        Assert.True(memory.TryRead(packetAddress, packetBytes));
        var packet = new uint[7];
        for (var index = 0; index < packet.Length; index++)
        {
            packet[index] = BinaryPrimitives.ReadUInt32LittleEndian(packetBytes[(index * 4)..]);
        }
        Assert.Equal(PacketHeader.Make(7, PacketOpcode.DmaData), packet[0]);
        Assert.Equal((2u << 13) | (destinationSelector << 20) | (1u << 25) | (sourceSelector << 29), packet[1]);
        Assert.Equal((uint)source, packet[2]);
        Assert.Equal((uint)(source >> 32), packet[3]);
        Assert.Equal(0xC000_0004u, packet[6]);
        AgcExports.AcbDmaDataGetSize(context);
        Assert.Equal((ulong)packetBytes.Length, context[CpuRegister.Rax]);
        Span<byte> cursorBytes = stackalloc byte[8];
        Assert.True(memory.TryRead(commandBufferAddress + 0x10, cursorBytes));
        Assert.Equal(packetAddress + 28, BinaryPrimitives.ReadUInt64LittleEndian(cursorBytes));

        var runner = new StreamRunner();
        runner.Host.WriteDword(StreamRunner.DataAddress, 0xABCDEF01);
        runner.Host.WriteDword(StreamRunner.LabelAddress, uint.MaxValue);
        Assert.Equal(SubmissionProgress.Complete, runner.Run(packet));
        Assert.Equal(sourceSelector == 2 ? (uint)source : 0xABCDEF01u,
            runner.Host.ReadDword(StreamRunner.LabelAddress));
        Assert.StartsWith(sourceSelector == 2 ? "fill " : "copy ", Assert.Single(runner.Host.Calls));
    }

    [Theory]
    [InlineData(0xC0055000u, 8u, 16u)]
    [InlineData(0xC0051064u, 12u, 4u)]
    [InlineData(0xC0061064u, 24u, 16u)]
    public void DmaAddressPatchesRespectThePacketLayout(uint header, uint sourceOffset, uint destinationOffset)
    {
        const ulong packet = 0x1100;
        var ctx = new CpuContext(new FakeCpuMemory(0x1000, 0x1000), Generation.Gen5);
        Assert.True(ctx.TryWriteUInt32(packet, header));
        ctx[CpuRegister.Rdi] = packet;
        ctx[CpuRegister.Rsi] = 0x12_3456_7800;
        Assert.Equal(0, AgcExports.DmaDataPatchSetSrcAddressOrOffsetOrImmediate(ctx));
        ctx[CpuRegister.Rsi] = 0x54_FEDC_BA90;
        Assert.Equal(0, AgcExports.DmaDataPatchSetDstAddressOrOffset(ctx));
        Assert.True(ctx.TryReadUInt64(packet + sourceOffset, out var source));
        Assert.Equal(0x12_3456_7800UL, source);
        Assert.True(ctx.TryReadUInt64(packet + destinationOffset, out var destination));
        Assert.Equal(0x54_FEDC_BA90UL, destination);
    }

    // DMA_DATA counts bytes in 26 bits. A longer request has no packet: both builders refuse it before taking room, so the
    // cursor stays where it was. Zero bytes is a packet that moves nothing (the interpreter skips it), as the builders emit it.
    [Theory]
    [InlineData(false, 0x03FF_FFFFu, true)]
    [InlineData(false, 0x0400_0000u, false)]
    [InlineData(false, 0xFFFF_FFFFu, false)]
    [InlineData(false, 0u, true)]
    [InlineData(true, 0x03FF_FFFFu, true)]
    [InlineData(true, 0x0400_0000u, false)]
    [InlineData(true, 0u, true)]
    public void DmaCountsPastThePacketFieldAreRefusedBeforeTheCursorMoves(bool asynchronous, uint byteCount, bool built)
    {
        const ulong memoryAddress = 0x2_1000_0000;
        const ulong commandBufferAddress = memoryAddress + 0x80;
        const ulong packetAddress = memoryAddress + 0x200;
        const ulong stackAddress = memoryAddress + 0x500;
        var memory = new FakeCpuMemory(memoryAddress, 0x1000);
        var context = new CpuContext(memory, Generation.Gen5);
        WriteQword(memory, commandBufferAddress + 0x10, packetAddress);
        WriteQword(memory, commandBufferAddress + 0x18, packetAddress + 28);
        context[CpuRegister.Rdi] = commandBufferAddress;
        context[CpuRegister.Rsp] = stackAddress;
        if (asynchronous)
        {
            // Memory to memory: destination selector, address and source selector in registers, the source and count on the stack.
            WriteQword(memory, stackAddress + 8, memoryAddress + 0x800);
            WriteQword(memory, stackAddress + 16, byteCount);
            context[CpuRegister.Rsi] = 0;
            context[CpuRegister.Rcx] = memoryAddress + 0x900;
            context[CpuRegister.R8] = 0;
            AgcExports.AcbDmaData(context);
        }
        else
        {
            WriteQword(memory, stackAddress + 16, memoryAddress + 0x800);
            WriteQword(memory, stackAddress + 24, byteCount);
            context[CpuRegister.Rdx] = 0;
            context[CpuRegister.R8] = memoryAddress + 0x900;
            context[CpuRegister.R9] = 0;
            AgcExports.DcbDmaData(context);
        }

        Assert.True(context.TryReadUInt64(commandBufferAddress + 0x10, out var cursor));
        if (!built)
        {
            Assert.Equal(0UL, context[CpuRegister.Rax]);
            Assert.Equal(packetAddress, cursor);
            return;
        }

        Assert.Equal(packetAddress, context[CpuRegister.Rax]);
        Assert.Equal(packetAddress + 28, cursor);
        Assert.True(context.TryReadUInt32(packetAddress + 24, out var command));
        Assert.Equal(byteCount, command & AgcExports.MaxDmaDataBytes);
    }

    private static void WriteQword(FakeCpuMemory memory, ulong address, ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        Assert.True(memory.TryWrite(address, bytes));
    }
}
