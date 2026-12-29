// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.GpuCommands;

public sealed class GpuCommandInterpreterRegisterTests
{
    private const uint Nop = PacketOpcode.Nop;
    private const ulong Table = StreamRunner.TableAddress;

    private static uint[] Table5(uint opcode, ulong table, uint count) =>
        StreamRunner.Packet(opcode, StreamRunner.Low(table), StreamRunner.High(table), 0, count);

    private static uint[] Pairs(params (uint Offset, uint Value)[] pairs)
    {
        var words = new uint[pairs.Length * 2];
        for (var index = 0; index < pairs.Length; index++)
        {
            words[index * 2] = pairs[index].Offset;
            words[(index * 2) + 1] = pairs[index].Value;
        }

        return words;
    }

    [Fact]
    public void DirectPackets_WriteTheRightBank()
    {
        var runner = new StreamRunner();

        // The target mask packet carries one value; the shader mask follows in its own packet.
        runner.Run(
            StreamRunner.Packet(PacketOpcode.SetContextRegister, 0x4000_008E, 0xF),
            StreamRunner.Packet(PacketOpcode.SetContextRegister, 0x4000_008F, 0x3),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, 0x10, 0xAA),
            StreamRunner.Packet(PacketOpcode.SetUserConfigRegister, 0x1000_0243, 0x1),
            StreamRunner.Packet(PacketOpcode.SetUserConfigRegisterIndex, 0x1000_0248, 0x2));

        Assert.Equal(0xFu, runner.Interpreter.TypedRegisters.Context.RenderTargetMask);
        Assert.Equal(0x3u, runner.Interpreter.TypedRegisters.Context.ShaderInterface.ColorShaderMask);
        Assert.Equal(0xAAu, runner.Interpreter.Registers.Shader[0x10]);
        Assert.Equal(1u, runner.Interpreter.IndexTypeAndSize);
        var typed = runner.Interpreter.TypedRegisters;
        Assert.Equal(0xFu, typed.Context.RenderTargetMask);
        Assert.Equal(0x3u, typed.Context.ShaderInterface.ColorShaderMask);
        Assert.Equal(0xAAu, typed.Shader.Pixel.UserScalars.Values[4]);
        Assert.Equal(1u, typed.IndexTypeAndSize);
        Assert.Equal(0x2u, typed.UserConfig.ObjectId);
    }

    [Fact]
    public void SampleLocationPacket_NeedsTheCentroidPriorityPacketBehindIt()
    {
        var runner = new StreamRunner();
        var locations = new uint[17];
        locations[0] = ContextRegisterOffset.PaScAaSampleLocations0;
        for (var index = 1; index < locations.Length; index++)
        {
            locations[index] = (uint)index;
        }

        runner.Run(
            StreamRunner.Packet(PacketOpcode.SetContextRegister, locations),
            StreamRunner.Packet(PacketOpcode.SetContextRegister, ContextRegisterOffset.PaScCentroidPriority0, 0x1122_3344, 0x5566_7788));
        var typed = runner.Interpreter.TypedRegisters;
        Assert.Equal(16u, typed.Context.SampleLocations.Locations[15]);
        Assert.Equal(0x5566_7788_1122_3344ul, typed.Context.SampleLocations.CentroidPriority);

        var alone = new StreamRunner();
        var fatal = Assert.Throws<CommandStreamFatalException>(() => alone.Run(StreamRunner.Packet(PacketOpcode.SetContextRegister, locations)));
        Assert.Contains("centroid priority packet", fatal.Message);
    }

    [Theory]
    [InlineData(ContextStateOperation.Push)]
    [InlineData(ContextStateOperation.PushClear)]
    public void PopRestoresTheSharedBankAndItsWriteStamps(ContextStateOperation operation)
    {
        var runner = new StreamRunner();
        var banks = runner.Interpreter.TypedRegisters;
        uint[] State(ContextStateOperation op) => StreamRunner.CustomPacket(Nop, PacketCustomCode.ContextState, (uint)op, 0);
        uint[] Mask(uint value) => StreamRunner.Packet(PacketOpcode.SetContextRegister, ContextRegisterOffset.CbTargetMask, value);
        runner.Host.WriteWords(Table, Pairs((ContextRegisterOffset.CbTargetMask, 15)));
        runner.Run(Table5(PacketOpcode.SetContextRegisterIndirect, Table, 1));
        var (bank, stamp) = (banks.Context, banks.ContextStamp);
        runner.Run(State(operation));
        Assert.Equal(operation == ContextStateOperation.Push, stamp == banks.ContextStamp);
        runner.Run(Mask(1));
        runner.Run(State(ContextStateOperation.Pop));
        runner.Run(Table5(PacketOpcode.SetContextRegisterIndirect, Table, 1));
        Assert.Same(bank, banks.Context);
        Assert.Equal(stamp, banks.ContextStamp);
        runner.Run(Mask(2));
        Assert.Equal(15u, bank.RenderTargetMask);
    }

    [Fact]
    public void RepeatedTableWritesStillApplyIgnoredDirectValuesAndClipPlaneChecks()
    {
        var runner = new StreamRunner();
        runner.Run(StreamRunner.Packet(PacketOpcode.SetContextRegister, ContextRegisterOffset.PaScModeCntl1, 0x10000));
        runner.Host.WriteWords(Table, Pairs((ContextRegisterOffset.PaScModeCntl1, 0x10000)));
        runner.Run(Table5(PacketOpcode.SetContextRegisterIndirect, Table, 1));
        Assert.Equal(0x10000u, runner.Interpreter.TypedRegisters.Context.ScanModeControl1);

        runner.Host.WriteWords(Table, Pairs((ContextRegisterOffset.PaClUserClipPlane0X, 0)));
        runner.Run(Table5(PacketOpcode.SetContextRegisterIndirect, Table, 1));
        runner.Run(StreamRunner.Packet(PacketOpcode.SetContextRegister, ContextRegisterOffset.PaClClipCntl, 1));
        Assert.Contains("User clip planes", runner.RunExpectingFatal(Table5(PacketOpcode.SetContextRegisterIndirect, Table, 1)).Message);
    }

    [Fact]
    public void QuadMask_IsWholeAfterAClearAndTakesTheFirstZeroOfATable()
    {
        var runner = new StreamRunner();
        ContextRegisters Context() => runner.Interpreter.TypedRegisters.Context;
        runner.Run(StreamRunner.Packet(PacketOpcode.SetContextRegister, ContextRegisterOffset.PaScAaMaskX0Y0X1Y0, 0xFFFE_0001, 0x0003_0002));
        Assert.Equal(0x0003_0002_FFFE_0001ul, Context().QuadMask);
        Assert.Equal(0xFF00_00FFu, Context().QuadCoverage);
        runner.Run(StreamRunner.Packet(PacketOpcode.SetContextRegister, ContextRegisterOffset.PaScAaConfig, 1));
        Assert.Equal(0xFF02_0201u, Context().QuadCoverage);

        runner.Run(StreamRunner.CustomPacket(Nop, PacketCustomCode.ContextState, (uint)ContextStateOperation.Clear, 0));
        Assert.Equal(uint.MaxValue, Context().QuadCoverage);
        runner.Host.WriteWords(Table, Pairs((ContextRegisterOffset.PaScAaMaskX0Y0X1Y0, 0), (ContextRegisterOffset.PaScAaMaskX0Y1X1Y1, 0)));
        runner.Run(Table5(PacketOpcode.SetContextRegisterIndirect, Table, 2));
        Assert.Equal(0u, Context().QuadCoverage);
    }

    [Fact]
    public void TypedBanks_FollowTheContextStateAndTheReset()
    {
        var runner = new StreamRunner();
        runner.Run(
            StreamRunner.Packet(PacketOpcode.SetContextRegister, 0x8E, 0xF),
            StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.ContextState, (uint)ContextStateOperation.PushClear, 0),
            StreamRunner.Packet(PacketOpcode.SetContextRegister, 0x8E, 0x1));
        Assert.Equal(0x1u, runner.Interpreter.TypedRegisters.Context.RenderTargetMask);
        Assert.True(runner.Interpreter.TypedRegisters.ContextPushed);

        runner.Run(StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.ContextState, (uint)ContextStateOperation.Pop, 0));
        Assert.Equal(0xFu, runner.Interpreter.TypedRegisters.Context.RenderTargetMask);

        var banks = runner.Interpreter.TypedRegisters;
        var previous = banks.ContextStamp;
        var other = banks.Clone();
        other.MarkWritten(RegisterStamps.ContextBits);
        runner.Run(StreamRunner.Packet(PacketOpcode.SetContextRegister, 0x8E, 2));
        Assert.True(banks.ContextStamp > other.ContextStamp && other.ContextStamp > previous);
        runner.Interpreter.Reset();
        Assert.Equal(0u, runner.Interpreter.TypedRegisters.Context.RenderTargetMask);
    }

    [Fact]
    public void NopRegistersAndInternalDataPackets_AreSkipped()
    {
        var runner = new StreamRunner();

        runner.Run(
            StreamRunner.Packet(PacketOpcode.SetContextRegister, RegisterBankLayout.ContextNop, 1),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, RegisterBankLayout.ShaderRegisterNop, 1),
            StreamRunner.Packet(PacketOpcode.SetUserConfigRegister, RegisterBankLayout.UserConfigNop, 1),
            StreamRunner.CustomPacket(PacketOpcode.SetUserConfigRegister, 1, 0x342, 0xC800_0000));

        Assert.Equal(0u, runner.Interpreter.TypedRegisters.Context.RenderTargetMask);
        Assert.Empty(runner.Interpreter.Registers.Shader);
        Assert.Equal(0u, runner.Interpreter.TypedRegisters.UserConfig.ObjectId);
    }

    [Fact]
    public void RegistersOutsideTheBank_AreFatal()
    {
        var runner = new StreamRunner();

        Assert.Contains("context register is outside", runner.RunExpectingFatal(StreamRunner.Packet(PacketOpcode.SetContextRegister, 0x400, 1)).Message);
        Assert.Contains("shader register is outside", runner.RunExpectingFatal(StreamRunner.Packet(PacketOpcode.SetShaderRegister, 0x300, 1)).Message);
        Assert.Contains("user-config register is outside", runner.RunExpectingFatal(StreamRunner.Packet(PacketOpcode.SetUserConfigRegister, 0x4000, 1)).Message);
        Assert.Contains("range leaves the bank", runner.RunExpectingFatal(StreamRunner.Packet(PacketOpcode.SetContextRegister, 0x3FF, 1, 2)).Message);
    }

    [Fact]
    public void DirectDepthWrites_ClearTheCompositeExtent()
    {
        var runner = new StreamRunner();
        runner.Interpreter.TypedRegisters.CompositeDepthSizeXy = 0x1234;

        runner.Run(StreamRunner.Packet(PacketOpcode.SetContextRegister, RegisterBankLayout.DepthZInfo, 5));

        Assert.Null(runner.Interpreter.TypedRegisters.CompositeDepthSizeXy);
    }

    [Theory]
    [InlineData(ContextStateOperation.Push)]
    [InlineData(ContextStateOperation.PushClear)]
    public void ContextState_RestoresTheSavedCompositeExtent(ContextStateOperation operation)
    {
        var registers = new RegisterBanks(message => new InvalidOperationException(message)) { CompositeDepthSizeXy = 0x1234 };
        registers.ApplyContextState(operation);

        Assert.Equal(operation == ContextStateOperation.Push ? 0x1234u : (uint?)null, registers.CompositeDepthSizeXy);
        registers.CompositeDepthSizeXy = 0x5678;
        registers.ApplyContextState(ContextStateOperation.Clear);
        Assert.Null(registers.CompositeDepthSizeXy);
        registers.ApplyContextState(ContextStateOperation.Pop);
        Assert.Equal(0x1234u, registers.CompositeDepthSizeXy);

        registers.CompositeDepthSizeXy = null;
        registers.ApplyContextState(operation);
        registers.CompositeDepthSizeXy = 0x5678;
        registers.ApplyContextState(ContextStateOperation.Pop);
        Assert.Null(registers.CompositeDepthSizeXy);
    }

    [Fact]
    public void Reset_DiscardsActiveAndSavedContextState()
    {
        var registers = new RegisterBanks(message => new InvalidOperationException(message)) { CompositeDepthSizeXy = 0x1234 };
        registers.ApplyContextState(ContextStateOperation.Push);

        registers.Reset();

        Assert.Null(registers.CompositeDepthSizeXy);
        Assert.False(registers.ContextPushed);
        Assert.Throws<InvalidOperationException>(() =>
            registers.ApplyContextState(ContextStateOperation.Pop));
        registers.ApplyContextState(ContextStateOperation.Push);
        registers.CompositeDepthSizeXy = 0x5678;
        registers.ApplyContextState(ContextStateOperation.Pop);
        Assert.Null(registers.CompositeDepthSizeXy);
    }

    [Fact]
    public void NativeTables_StampTheirGroupsOnce()
    {
        var runner = new StreamRunner();
        var banks = runner.Interpreter.TypedRegisters;
        runner.Host.WriteWords(Table, Pairs((0x8E, 0xF), (0x8E, 0x3)));
        var before = banks.Stamp(RegisterStamp.ColorTargets);
        var untouched = banks.Stamp(RegisterStamp.DepthTargets);

        runner.Run(Table5(PacketOpcode.SetContextRegisterIndirect, Table, 2));

        Assert.Equal(0x3u, banks.Context.RenderTargetMask);
        Assert.True(banks.Stamp(RegisterStamp.ColorTargets) > before);
        Assert.Equal(untouched, banks.Stamp(RegisterStamp.DepthTargets));

        const uint pixel = ShaderRegisterOffset.SpiShaderUserDataPs0;
        runner.Host.WriteWords(Table, Pairs((pixel, 1), (pixel + 1, 2), (pixel + 2, 3), (pixel + 3, 4)));
        runner.Run(StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, 1),
            Table5(PacketOpcode.SetShaderRegisterIndirect, Table, 4));
        Assert.Equal(banks.Stamp(RegisterStamp.ComputeUserData) + 1, banks.Stamp(RegisterStamp.PixelUserData));
        Assert.Equal(4u, runner.Interpreter.Registers.Shader[pixel + 3]);
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, banks.Shader.Pixel.UserScalars.ValueSpan(4).ToArray());
    }

    [Fact]
    public void NativeTables_SkipContextEntriesThatRepeatTheirValue()
    {
        var runner = new StreamRunner();
        var banks = runner.Interpreter.TypedRegisters;
        runner.Host.WriteWords(Table, Pairs((0x8E, 0xF)));
        runner.Run(Table5(PacketOpcode.SetContextRegisterIndirect, Table, 1));
        var stamp = banks.Stamp(RegisterStamp.ColorTargets);
        var snapshot = banks.Snapshot();

        runner.Run(Table5(PacketOpcode.SetContextRegisterIndirect, Table, 1));

        Assert.Equal(stamp, banks.Stamp(RegisterStamp.ColorTargets));
        Assert.Same(snapshot.Context, banks.Context);
        runner.Host.WriteWords(Table, Pairs((0x8E, 0x3)));
        runner.Run(Table5(PacketOpcode.SetContextRegisterIndirect, Table, 1));
        Assert.True(banks.Stamp(RegisterStamp.ColorTargets) > stamp);
        Assert.Equal(0x3u, banks.Context.RenderTargetMask);
        Assert.Equal(0xFu, snapshot.Context.RenderTargetMask);
    }

    [Fact]
    public void NativeTables_ApplyPairsWithSkipsAndBounds()
    {
        var runner = new StreamRunner();
        runner.Host.WriteWords(Table, Pairs((0x8E, 0xF), (0xFFFF_FFFF, 9), (RegisterBankLayout.ContextNop, 9), (0x400, 9), (0x7000_0202, 0x5)));

        runner.Run(Table5(PacketOpcode.SetContextRegisterIndirect, Table, 5));
        Assert.Equal(0xFu, runner.Interpreter.TypedRegisters.Context.RenderTargetMask);
        Assert.Equal(ColorControlRegisters.Decode(0x5), runner.Interpreter.TypedRegisters.Context.ColorControl);

        runner.Host.WriteWords(Table, Pairs((0x10, 1), (RegisterBankLayout.ShaderRegisterNop, 2), (0xFFFF_FFFF, 3)));
        runner.Run(Table5(PacketOpcode.SetShaderRegisterIndirect, Table, 3));
        Assert.Equal(1u, runner.Interpreter.Registers.Shader[0x10]);
        Assert.Single(runner.Interpreter.Registers.Shader);

        runner.Host.WriteWords(Table, Pairs((0x300, 1)));
        Assert.Contains("shader table register is outside", runner.RunExpectingFatal(Table5(PacketOpcode.SetShaderRegisterIndirect, Table, 1)).Message);

        runner.Host.WriteWords(Table, Pairs((RegisterBankLayout.UserConfigNop, 1), (RegisterBankLayout.DepthSizeXy, 0x77), (0x243, 2)));
        runner.Run(Table5(PacketOpcode.SetUserConfigRegisterIndirect, Table, 3));
        Assert.Equal(0x77u, runner.Interpreter.TypedRegisters.Context.DepthTarget.DepthSizeXy);
        Assert.Equal(2u, runner.Interpreter.IndexTypeAndSize);
        Assert.Equal(0u, runner.Interpreter.TypedRegisters.UserConfig.ObjectId);

        runner.Run(Table5(PacketOpcode.SetContextRegisterIndirect, 0, 0));
        Assert.Contains("table address is zero", runner.RunExpectingFatal(Table5(PacketOpcode.SetContextRegisterIndirect, 0, 1)).Message);
    }

    [Fact]
    public void PixelTableAddresses_AcceptDirectNativeAndWrappedWrites()
    {
        var runner = new StreamRunner();
        runner.Run(StreamRunner.Packet(PacketOpcode.SetShaderRegister,
            ShaderRegisterOffset.SpiShaderUserDataAddrLoPs, 0x528E9280, 1, 0x76543210, 0x43));
        Assert.Equal(0x1528E9280ul, runner.Interpreter.TypedRegisters.Shader.Pixel.UserDataAddress);
        Assert.Equal(0x4376543210ul, runner.Interpreter.TypedRegisters.Shader.Pixel.AuxiliaryTableAddress);
        var snapshot = runner.Interpreter.TypedRegisters.Snapshot();

        runner.Host.WriteWords(Table, Pairs(
            (ShaderRegisterOffset.SpiShaderUserDataAddrHiPs, 0x42),
            (ShaderRegisterOffset.SpiShaderUserDataAddrLoPs, 0x12345678),
            (ShaderRegisterOffset.SpiShaderPgmLoPs, 0x100),
            (ShaderRegisterOffset.SpiShaderUserDataPs0, 7)));
        runner.Run(Table5(PacketOpcode.SetShaderRegisterIndirect, Table, 4));
        var pixel = runner.Interpreter.TypedRegisters.Shader.Pixel;
        Assert.Equal(0x4212345678ul, pixel.UserDataAddress);
        Assert.Equal(0x4376543210ul, pixel.AuxiliaryTableAddress);
        Assert.Equal(0x10000ul, pixel.Address);
        Assert.Equal(7u, pixel.UserScalars.Values[0]);
        Assert.Equal(0x1528E9280ul, snapshot.Shader.Pixel.UserDataAddress);

        runner.Host.WriteWords(Table, Pairs(
            (ShaderRegisterOffset.SpiShaderAuxiliaryTableAddrHiPs, 0),
            (ShaderRegisterOffset.SpiShaderAuxiliaryTableAddrLoPs, 0),
            (ShaderRegisterOffset.SpiShaderUserDataAddrLoPs, 0),
            (ShaderRegisterOffset.SpiShaderUserDataAddrHiPs, 0)));
        runner.Run(StreamRunner.CustomPacket(Nop, PacketCustomCode.ShaderRegisterTable,
            4, StreamRunner.Low(Table), StreamRunner.High(Table)));
        pixel = runner.Interpreter.TypedRegisters.Shader.Pixel;
        Assert.Equal(0ul, pixel.UserDataAddress);
        Assert.Equal(0ul, pixel.AuxiliaryTableAddress);
        Assert.Equal(0x10000ul, pixel.Address);
        Assert.Equal(7u, pixel.UserScalars.Values[0]);
        Assert.Equal(0x4376543210ul, snapshot.Shader.Pixel.AuxiliaryTableAddress);
    }

    [Fact]
    public void HullTableAddress_PreservesByteAddressAndSnapshotAcrossDirectAndIndirectWrites()
    {
        var runner = new StreamRunner();
        runner.Run(StreamRunner.Packet(PacketOpcode.SetShaderRegister,
            ShaderRegisterOffset.SpiShaderUserDataAddrLoHs, 0x12345678, 0xABCD0042));
        Assert.Equal(0x4212345678ul, runner.Interpreter.TypedRegisters.Shader.Vertex.HullUserDataAddress);
        var snapshot = runner.Interpreter.TypedRegisters.Snapshot();

        runner.Host.WriteWords(Table, Pairs(
            (ShaderRegisterOffset.SpiShaderUserDataAddrHiHs, 0x77),
            (ShaderRegisterOffset.SpiShaderUserDataAddrLoHs, 0x87654321)));
        runner.Run(Table5(PacketOpcode.SetShaderRegisterIndirect, Table, 2));

        Assert.Equal(0x7787654321ul, runner.Interpreter.TypedRegisters.Shader.Vertex.HullUserDataAddress);
        Assert.Equal(0x4212345678ul, snapshot.Shader.Vertex.HullUserDataAddress);
    }

    [Fact]
    public void WrappedTables_CarryTheCountFirst()
    {
        var runner = new StreamRunner();
        runner.Host.WriteWords(Table, Pairs((0x8E, 0xA), (0x8F, 0xB)));

        runner.Run(StreamRunner.CustomPacket(Nop, PacketCustomCode.ContextRegisterTable, 2, StreamRunner.Low(Table), StreamRunner.High(Table)));

        Assert.Equal(0xAu, runner.Interpreter.TypedRegisters.Context.RenderTargetMask);
        Assert.Equal(0xBu, runner.Interpreter.TypedRegisters.Context.ShaderInterface.ColorShaderMask);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(128, false)]
    [InlineData(129, false)]
    [InlineData(257, false)]
    [InlineData(129, true)]
    public void Tables_ReadBoundedBlocksAndPreserveRepeatedWriteOrder(int entryCount, bool wrapped)
    {
        var runner = new StreamRunner();
        var entries = Enumerable.Range(0, entryCount).Select(index => (0x10u, (uint)index)).ToArray();
        runner.Host.WriteWords(Table, Pairs(entries));
        var packet = wrapped
            ? StreamRunner.CustomPacket(Nop, PacketCustomCode.ShaderRegisterTable, (uint)entryCount, StreamRunner.Low(Table), StreamRunner.High(Table))
            : Table5(PacketOpcode.SetShaderRegisterIndirect, Table, (uint)entryCount);

        runner.Run(packet);

        Assert.Equal((uint)entryCount - 1, runner.Interpreter.Registers.Shader[0x10]);
        var tableReads = runner.Host.GuestReads.Where(address => address >= Table && address < Table + (ulong)entryCount * 8).ToArray();
        var expectedAddresses = Enumerable.Range(0, (entryCount + 127) / 128).Select(index => Table + (ulong)index * 1024);
        Assert.Equal(expectedAddresses, tableReads);
    }

    [Fact]
    public void TableBlock_UsesSynchronizedExecutionTimeData()
    {
        var runner = new StreamRunner();
        runner.Host.WriteWords(Table, Pairs((0x10, 1)));
        runner.Host.PendingGpuValues[Table] = (2UL << 32) | 0x10;
        var packet = Table5(PacketOpcode.SetShaderRegisterIndirect, Table, 1);
        runner.Run(packet);
        Assert.Equal(2u, runner.Interpreter.Registers.Shader[0x10]);

        runner.Host.WriteWords(Table, Pairs((0x10, 3)));
        runner.Run(packet);
        Assert.Equal(3u, runner.Interpreter.Registers.Shader[0x10]);
    }

    [Fact]
    public void TableBlock_DoesNotReadPastTheRequestedRange()
    {
        var runner = new StreamRunner();
        var lastEntry = RecordingCommandStreamHost.MemoryBase + RecordingCommandStreamHost.MemorySize - 8UL;
        runner.Host.WriteWords(lastEntry, Pairs((0x10, 7)));
        runner.Run(Table5(PacketOpcode.SetShaderRegisterIndirect, lastEntry, 1));
        Assert.Equal(7u, runner.Interpreter.Registers.Shader[0x10]);
        Assert.Contains("register table cannot be read", runner.RunExpectingFatal(Table5(PacketOpcode.SetShaderRegisterIndirect, lastEntry, 2)).Message);
        Assert.Contains("exceeds the address space", runner.RunExpectingFatal(Table5(PacketOpcode.SetShaderRegisterIndirect, ulong.MaxValue - 3, 2)).Message);
    }
}
