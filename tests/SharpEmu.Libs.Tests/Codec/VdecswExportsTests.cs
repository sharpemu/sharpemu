// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.Codec;
using Xunit;

namespace SharpEmu.Libs.Tests.Codec;

public sealed class VdecswExportsTests
{
    private const ulong BaseAddress = 0x10000;
    private const ulong Info = BaseAddress + 0x100;
    private const ulong Other = BaseAddress + 0x200;
    private const ulong Out = BaseAddress + 0x300;
    private const int StructSize = unchecked((int)0x81510101);
    private const int ArgumentPointer = unchecked((int)0x81510102);
    private const int DecoderInstance = unchecked((int)0x81510103);
    private const int CodecType = unchecked((int)0x81510204);

    [Fact]
    public void ComputeMemoryQueryReportsASizeAndNoMemory()
    {
        var (memory, ctx) = Create();
        WriteUInt64(memory, Info, 0x18);
        WriteUInt64(memory, Info + 0x10, 0xDEAD);
        ctx[CpuRegister.Rdi] = Info;

        Assert.Equal(0, VdecswExports.VdecswQueryComputeMemoryInfo(ctx));
        Assert.NotEqual(0UL, ReadUInt64(memory, Info + 0x08));
        Assert.Equal(0UL, ReadUInt64(memory, Info + 0x10));
    }

    [Fact]
    public void ComputeMemoryQueryChecksItsArguments()
    {
        var (memory, ctx) = Create();
        ctx[CpuRegister.Rdi] = 0;
        Assert.Equal(ArgumentPointer, VdecswExports.VdecswQueryComputeMemoryInfo(ctx));

        WriteUInt64(memory, Info, 0x20);
        ctx[CpuRegister.Rdi] = Info;
        Assert.Equal(StructSize, VdecswExports.VdecswQueryComputeMemoryInfo(ctx));
    }

    // The queue handle is the compute memory the caller provides.
    [Fact]
    public void AComputeQueueIsTheCallersComputeMemory()
    {
        var (memory, ctx) = Create();
        WriteUInt64(memory, Info, 0x10);
        WriteUInt64(memory, Other, 0x18);
        WriteUInt64(memory, Other + 0x10, 0x1234_5000);
        ctx[CpuRegister.Rdi] = Info;
        ctx[CpuRegister.Rsi] = Other;
        ctx[CpuRegister.Rdx] = Out;

        Assert.Equal(0, VdecswExports.VdecswAllocateComputeQueue(ctx));
        Assert.Equal(0x1234_5000UL, ReadUInt64(memory, Out));
    }

    [Fact]
    public void DecoderMemoryQueryHoldsAFrameOfTheConfiguredSize()
    {
        var (memory, ctx) = Create();
        WriteDecoderConfig(memory, codecType: 1, width: 1920, height: 1080);
        WriteUInt64(memory, Other, 0x48);
        ctx[CpuRegister.Rdi] = Info;
        ctx[CpuRegister.Rsi] = Other;

        Assert.Equal(0, VdecswExports.VdecswQueryDecoderMemoryInfo(ctx));
        // A 2048-byte pitch over 1088 rows, with half as many chroma rows.
        Assert.Equal(2048UL * 1088 * 3 / 2, ReadUInt64(memory, Other + 0x38));
        Assert.Equal(0x100u, ReadUInt32(memory, Other + 0x40));
    }

    [Fact]
    public void ADecoderOfAnUnknownCodecIsRejected()
    {
        var (memory, ctx) = Create();
        WriteDecoderConfig(memory, codecType: 2, width: 1920, height: 1080);
        WriteUInt64(memory, Other, 0x48);
        ctx[CpuRegister.Rdi] = Info;
        ctx[CpuRegister.Rsi] = Other;
        ctx[CpuRegister.Rdx] = Out;

        Assert.Equal(CodecType, VdecswExports.VdecswCreateDecoder(ctx));
    }

    [Fact]
    public void AnUnknownDecoderInstanceIsRejected()
    {
        var (_, ctx) = Create();
        ctx[CpuRegister.Rdi] = 0x1234;
        ctx[CpuRegister.Rsi] = Info;

        Assert.Equal(DecoderInstance, VdecswExports.VdecswSetDecodeInput(ctx));
        Assert.Equal(DecoderInstance, VdecswExports.VdecswTrySyncDecodeOutput(ctx));
        Assert.Equal(DecoderInstance, VdecswExports.VdecswDeleteDecoder(ctx));
    }

    private static (FakeCpuMemory Memory, CpuContext Context) Create()
    {
        var memory = new FakeCpuMemory(BaseAddress, 0x1000);
        return (memory, new CpuContext(memory, Generation.Gen5));
    }

    private static void WriteDecoderConfig(FakeCpuMemory memory, uint codecType, uint width, uint height)
    {
        WriteUInt64(memory, Info, 0x50);
        WriteUInt32(memory, Info + 0x0C, codecType);
        WriteUInt32(memory, Info + 0x18, width);
        WriteUInt32(memory, Info + 0x1C, height);
    }

    private static void WriteUInt64(FakeCpuMemory memory, ulong address, ulong value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        Assert.True(memory.TryWrite(address, bytes));
    }

    private static void WriteUInt32(FakeCpuMemory memory, ulong address, uint value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        Assert.True(memory.TryWrite(address, bytes));
    }

    private static ulong ReadUInt64(FakeCpuMemory memory, ulong address)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        Assert.True(memory.TryRead(address, bytes));
        return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }

    private static uint ReadUInt32(FakeCpuMemory memory, ulong address)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        Assert.True(memory.TryRead(address, bytes));
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }
}
