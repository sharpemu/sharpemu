// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Psml;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.Agc;

// The packet size getters a title uses to size command buffers, and the small exports that report the
// console as a retail one.
public sealed class AgcPacketSizeGetterTests
{
    [Theory]
    [InlineData(0xC0031000u, 0u, 4u, 16u)]
    [InlineData(0xC0031000u, 1u, 8u, 12u)]
    [InlineData(0xFFFF1000u, 0u, 0u, 0u)]
    public void DataPacketPayloadRangeReturnsItsAddressAndByteCount(uint header, uint type, uint offset, uint size)
    {
        const ulong packet = 0x2_0000_0000;
        const ulong output = packet + 0x100;
        const string nid = "s+VGAMDQ0AQ";
        var ctx = NewContext();
        Assert.True(ctx.TryWriteUInt32(packet, header));
        ctx[CpuRegister.Rdi] = output;
        ctx[CpuRegister.Rsi] = packet;
        ctx[CpuRegister.Rdx] = type;
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));

        Assert.True(manager.TryGetExport(nid, out _));
        Assert.Equal(OrbisGen2Result.ORBIS_GEN2_OK, manager.Dispatch(nid, ctx));
        Assert.True(ctx.TryReadUInt64(output, out var address));
        Assert.True(ctx.TryReadUInt64(output + sizeof(ulong), out var bytes));
        Assert.Equal(offset == 0 ? 0 : packet + offset, address);
        Assert.Equal((ulong)size, bytes);
    }

    [Fact]
    public void DebugExceptionReturnsToTheGuestOnRepeatedRequests()
    {
        var ctx = NewContext();
        Assert.Equal(0, AgcExports.DebugRaiseException(ctx));
        Assert.Equal(0, AgcExports.DebugRaiseException(ctx));
        Assert.Equal(0UL, ctx[CpuRegister.Rax]);
    }

    private static CpuContext NewContext() =>
        new(new FakeCpuMemory(0x2_0000_0000, 0x1000), Generation.Gen5);

    [Fact]
    public void ConditionalExecuteAndRewindSizesMatchTheirPackets()
    {
        var ctx = NewContext();
        Assert.Equal(20, AgcExports.DcbCondExecGetSize(ctx));
        Assert.Equal(20, AgcExports.AcbCondExecGetSize(ctx));
        Assert.Equal(8, AgcExports.AcbRewindGetSize(ctx));
        Assert.Equal(8, AgcExports.DcbRewindGetSize(ctx));
        Assert.Equal(36, AgcExports.DcbAtomicMemGetSize(ctx));
        Assert.Equal(36, AgcExports.AcbAtomicMemGetSize(ctx));
    }

    [Theory]
    [InlineData(7u, 0x407u)]
    [InlineData(0x16u, 0x16u)]
    [InlineData(0x38u, 0x38u)]
    [InlineData(0x39u, 0x39u)]
    [InlineData(0xA0u, 0x20u)]
    public void AcbEventWriteHasAFixedSizeAndFitsThatReservation(uint value, uint eventWord)
    {
        const ulong cb = 0x1000;
        const ulong packet = cb + 0x80;
        var ctx = new CpuContext(new FakeCpuMemory(cb, 0x1000), Generation.Gen5);
        ctx[CpuRegister.Rdi] = 0xDEAD_0000 | value;
        Assert.Equal(8, AgcExports.AcbEventWriteGetSize(ctx));
        Assert.Equal(8UL, ctx[CpuRegister.Rax]);
        Assert.True(ctx.TryWriteUInt64(cb + 0x10, packet));
        Assert.True(ctx.TryWriteUInt64(cb + 0x18, packet + ctx[CpuRegister.Rax]));
        ctx[CpuRegister.Rdi] = cb;
        ctx[CpuRegister.Rsi] = value;

        AgcExports.AcbEventWrite(ctx);

        Assert.Equal(packet, ctx[CpuRegister.Rax]);
        Assert.True(ctx.TryReadUInt32(packet, out var header));
        Assert.Equal(0xC000_4600u, header);
        Assert.True(ctx.TryReadUInt32(packet + 4, out var body));
        Assert.Equal(eventWord, body);
        Assert.True(ctx.TryReadUInt64(cb + 0x10, out var cursor));
        Assert.Equal(packet + 8, cursor);
    }

    // A title reserves what these report before it writes the packets. The offsets of the table are not consecutive, which takes the
    // most space: a packet for each register.
    [Theory]
    [InlineData("PxKWV2fVAps", "j3EtxFkSIhQ", 16)]
    [InlineData("yUBESvCCJ4I", "UZbQjYAwwXM", 36)]
    public void AReportedSizeIsWhatItsPacketsTake(string sizeNid, string writerNid, ulong size)
    {
        const ulong cb = 0x2_0000_0000, packet = cb + 0x80, table = cb + 0x400;
        var ctx = NewContext();
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        for (var index = 0u; index < 3; index++) Assert.True(ctx.TryWriteUInt64(table + (index * 8), 0x10 + (index * 2)));
        Assert.True(ctx.TryWriteUInt64(cb + 0x10, packet));
        Assert.True(ctx.TryWriteUInt64(cb + 0x18, table));

        ctx[CpuRegister.Rdi] = 3;
        manager.Dispatch(sizeNid, ctx);
        Assert.Equal(size, ctx[CpuRegister.Rax]);
        (ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi], ctx[CpuRegister.Rdx]) = (cb, table, 3);
        manager.Dispatch(writerNid, ctx);
        Assert.True(ctx.TryReadUInt64(cb + 0x10, out var cursor));
        Assert.Equal(packet + size, cursor);
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(0xDEAD_BEEFUL)]
    public void LodStatsGetterHasNoCounterCountArgument(ulong unused)
    {
        var ctx = NewContext();
        ctx[CpuRegister.Rdi] = unused;
        Assert.Equal(20, AgcExports.DcbGetLodStatsGetSize(ctx));
        Assert.Equal(20UL, ctx[CpuRegister.Rax]);
    }

    [Fact]
    public void Mfsr2InitReportsAnUnsupportedConsole()
    {
        var ctx = NewContext();
        Assert.Equal(unchecked((int)0x8A8A0012), PsmlExports.PsmlMfsr2Init(ctx));
    }

    [Fact]
    public void SetGlobalBlendSpaceRejectsAnUnknownHandle()
    {
        var ctx = NewContext();
        ctx[CpuRegister.Rdi] = 0x7FFF;
        Assert.Equal(unchecked((int)0x8029000B), VideoOutExports.VideoOutSetGlobalBlendSpace(ctx));
    }
}
