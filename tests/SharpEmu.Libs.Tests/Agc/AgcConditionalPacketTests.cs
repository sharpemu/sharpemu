// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using Xunit;

namespace SharpEmu.Libs.Tests.Agc;

public sealed class AgcConditionalPacketTests
{
    [Fact]
    public void DisabledWritePreservesPacketBoundary()
    {
        var runner = new StreamRunner();
        var ctx = new CpuContext(runner.Host.Memory, Generation.Gen5);
        const ulong label = StreamRunner.LabelAddress;
        runner.Load(StreamRunner.Packet(PacketOpcode.WriteData, 5u << 8, (uint)label, 0, 17),
            StreamRunner.Packet(PacketOpcode.WriteData, 5u << 8, (uint)label + 4, 0, 23));
        ctx[CpuRegister.Rdi] = StreamRunner.CommandAddress;
        Assert.Equal(0, AgcExports.SetNop(ctx));
        Assert.Equal(PacketHeader.Make(5, PacketOpcode.Nop), runner.Host.ReadDword(StreamRunner.CommandAddress));
        runner.Run();
        Assert.Equal(0u, runner.Host.ReadDword(label));
        Assert.Equal(23u, runner.Host.ReadDword(label + 4));
    }

    // A one-dword NOP (0xFFFF1000, a type-3 NOP whose count field is all ones) disabled again stays one dword: the packet
    // right after it keeps its header and runs.
    [Fact]
    public void DisabledHeaderOnlyNopStaysOneDword()
    {
        var runner = new StreamRunner();
        var ctx = new CpuContext(runner.Host.Memory, Generation.Gen5);
        const ulong label = StreamRunner.LabelAddress;
        runner.Load([PacketHeader.HeaderOnlyNop], StreamRunner.Packet(PacketOpcode.WriteData, 5u << 8, (uint)label, 0, 17));
        var next = runner.Host.ReadDword(StreamRunner.CommandAddress + 4);
        ctx[CpuRegister.Rdi] = StreamRunner.CommandAddress;
        Assert.Equal(0, AgcExports.SetNop(ctx));
        Assert.Equal(PacketHeader.HeaderOnlyNop, runner.Host.ReadDword(StreamRunner.CommandAddress));
        Assert.Equal(next, runner.Host.ReadDword(StreamRunner.CommandAddress + 4));
        runner.Run();
        Assert.Equal(17u, runner.Host.ReadDword(label));
    }

    // One NOP over the 0x4001 dwords of a longest packet would read as a one-dword NOP, so the disabled packet becomes a NOP
    // of 0x4000 dwords and a one-dword NOP, and the packet after it runs.
    [Fact]
    public void DisabledLongestPacketKeepsItsLength()
    {
        var runner = new StreamRunner();
        var ctx = new CpuContext(runner.Host.Memory, Generation.Gen5);
        const ulong label = StreamRunner.CommandAddress + 0x20000;
        var longest = new uint[PacketHeader.MaxLength];
        longest[0] = PacketHeader.Make(PacketHeader.MaxLength, PacketOpcode.WriteData);
        runner.Load(longest, StreamRunner.Packet(PacketOpcode.WriteData, 5u << 8, StreamRunner.Low(label), StreamRunner.High(label), 23));
        ctx[CpuRegister.Rdi] = StreamRunner.CommandAddress;
        Assert.Equal(0, AgcExports.SetNop(ctx));
        Assert.Equal(PacketHeader.Make(PacketHeader.MaxLength - 1, PacketOpcode.Nop), runner.Host.ReadDword(StreamRunner.CommandAddress));
        Assert.Equal(PacketHeader.HeaderOnlyNop, runner.Host.ReadDword(StreamRunner.CommandAddress + (PacketHeader.MaxLength - 1) * 4));
        runner.Run();
        Assert.Equal(23u, runner.Host.ReadDword(label));
    }

    [Theory]
    [InlineData(false, 0u)]
    [InlineData(false, 1u)]
    [InlineData(true, 0u)]
    [InlineData(true, 1u)]
    public void PatchedEndControlsExactlyOneWrite(bool asynchronous, uint predicate)
    {
        var runner = new StreamRunner(asynchronous ? 1 : 0);
        var host = runner.Host;
        var ctx = new CpuContext(host.Memory, Generation.Gen5);
        const ulong packet = StreamRunner.CommandAddress;
        const ulong cb = StreamRunner.TableAddress;
        const ulong label = StreamRunner.LabelAddress;
        var conditional = StreamRunner.Packet(PacketOpcode.WriteData, 5u << 8, (uint)label + 4, 0, 17);
        var always = StreamRunner.Packet(PacketOpcode.WriteData, 5u << 8, (uint)label + 8, 0, 23);
        runner.Load(new uint[5], conditional, always);
        host.WriteQword(cb + 0x10, packet);
        host.WriteQword(cb + 0x18, packet + 128);
        host.WriteDword(label, predicate);
        ctx[CpuRegister.Rdi] = cb;
        ctx[CpuRegister.Rsi] = label;
        ctx[CpuRegister.Rdx] = 0;
        if (asynchronous)
            AgcExports.AcbCondExec(ctx);
        else
            AgcExports.DcbCondExec(ctx);
        Assert.Equal(packet, ctx[CpuRegister.Rax]);

        ctx[CpuRegister.Rdi] = packet;
        ctx[CpuRegister.Rsi] = packet + 20 + (uint)conditional.Length * 4;
        host.WriteDword(packet + 16, 0xABCD0000);
        Assert.Equal(0, asynchronous ? AgcExports.AsyncCondExecPatchSetEnd(ctx) : AgcExports.CondExecPatchSetEnd(ctx));
        Assert.Equal(0xABCD0005u, host.ReadDword(packet + 16));
        runner.Run();
        Assert.Equal(predicate == 0 ? 0u : 17u, host.ReadDword(label + 4));
        Assert.Equal(23u, host.ReadDword(label + 8));
    }
}
