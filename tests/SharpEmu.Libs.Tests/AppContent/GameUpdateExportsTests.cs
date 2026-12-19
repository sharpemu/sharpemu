// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.GameUpdate;
using Xunit;

namespace SharpEmu.Libs.Tests.AppContent;

[CollectionDefinition("GameUpdateState", DisableParallelization = true)]
public sealed class GameUpdateStateCollection
{
    public const string Name = "GameUpdateState";
}

[Collection(GameUpdateStateCollection.Name)]
public sealed class GameUpdateExportsTests
{
    private const ulong MemoryBase = 0x1_2000_0000;
    private const ulong ParamAddress = MemoryBase + 0x100;
    private const ulong ResultAddress = MemoryBase + 0x200;

    private readonly FakeCpuMemory _memory = new(MemoryBase, 0x1000);
    private readonly CpuContext _ctx;

    public GameUpdateExportsTests()
    {
        GameUpdateExports.ResetForTests();
        _ctx = new CpuContext(_memory, Generation.Gen5);
    }

    // Rayman Legends Retold reports "update required" when the request cannot be created, and plays when the check
    // of a created request finds no update (the byte after the result's size is clear).
    [Fact]
    public void ACheckFindsNoUpdate()
    {
        Assert.Equal(0, GameUpdateExports.GameUpdateInitialize(_ctx));
        var id = GameUpdateExports.GameUpdateCreateRequest(_ctx);
        Assert.True(id > 0);
        Assert.Equal((ulong)id, _ctx[CpuRegister.Rax]);

        WriteStruct(ParamAddress, 0x30, 0x00);
        WriteStruct(ResultAddress, 0x30, 0xCC);
        Check(id);

        Assert.Equal(0, _ctx.Rax32());
        var result = new byte[0x38];
        Assert.True(_memory.TryRead(ResultAddress, result));
        Assert.Equal(0x30UL, BinaryPrimitives.ReadUInt64LittleEndian(result));
        Assert.All(result[8..0x30], value => Assert.Equal(0, value));
        Assert.All(result[0x30..], value => Assert.Equal(0xCC, value));

        _ctx[CpuRegister.Rdi] = (ulong)id;
        Assert.Equal(0, GameUpdateExports.GameUpdateDeleteRequest(_ctx));
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND, GameUpdateExports.GameUpdateDeleteRequest(_ctx));
        Assert.Equal(0, GameUpdateExports.GameUpdateTerminate(_ctx));
    }

    [Fact]
    public void ACheckNeedsALiveRequestAndAResult()
    {
        WriteStruct(ParamAddress, 0x30, 0x00);
        WriteStruct(ResultAddress, 0x30, 0x00);
        Check(1);
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND, _ctx.Rax32());

        var id = GameUpdateExports.GameUpdateCreateRequest(_ctx);
        _ctx[CpuRegister.Rdi] = (ulong)id;
        _ctx[CpuRegister.Rsi] = ParamAddress;
        _ctx[CpuRegister.Rdx] = 0;
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT, GameUpdateExports.GameUpdateCheck(_ctx));
    }

    private void Check(int id)
    {
        _ctx[CpuRegister.Rdi] = (ulong)id;
        _ctx[CpuRegister.Rsi] = ParamAddress;
        _ctx[CpuRegister.Rdx] = ResultAddress;
        GameUpdateExports.GameUpdateCheck(_ctx);
    }

    private void WriteStruct(ulong address, ulong size, byte fill)
    {
        var bytes = new byte[0x40];
        bytes.AsSpan().Fill(fill);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, size);
        Assert.True(_memory.TryWrite(address, bytes));
    }
}

internal static class GameUpdateTestContextExtensions
{
    public static int Rax32(this CpuContext ctx) => unchecked((int)ctx[CpuRegister.Rax]);
}
