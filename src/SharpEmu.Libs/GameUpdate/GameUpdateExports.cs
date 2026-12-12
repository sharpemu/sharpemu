// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading;
using SharpEmu.HLE;

namespace SharpEmu.Libs.GameUpdate;

// The system's check for a newer version of the running game. The emulator runs the game it was given, so the
// check finds no update: a request is created, and its result reports none found.
//
// Rayman Legends Retold (PPSA34056) shows how a game reads it: sceGameUpdateCreateRequest() returns a request id
// (a negative value is an error, which the game reports as "update required"), sceGameUpdateCheck(id, &param,
// &result) takes two structs that open with their u64 size (0x30), and the byte after the result's size is the
// update-found flag. The game then deletes the request.
public static class GameUpdateExports
{
    private const int ResultHeaderSize = sizeof(ulong);
    private const int MaxResultSize = 0x30;

    private static int _initialized;
    private static int _nextRequestId;
    private static readonly ConcurrentDictionary<int, byte> Requests = new();

    internal static void ResetForTests()
    {
        Interlocked.Exchange(ref _initialized, 0);
        Interlocked.Exchange(ref _nextRequestId, 0);
        Requests.Clear();
    }

    [SysAbiExport(
        Nid = "YJtKLttI9fM",
        ExportName = "sceGameUpdateInitialize",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceGameUpdate")]
    public static int GameUpdateInitialize(CpuContext ctx)
    {
        Interlocked.Exchange(ref _initialized, 1);
        return Return(ctx, OrbisGen2Result.ORBIS_GEN2_OK);
    }

    [SysAbiExport(
        Nid = "NSH-C-OmoNI",
        ExportName = "sceGameUpdateTerminate",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceGameUpdate")]
    public static int GameUpdateTerminate(CpuContext ctx)
    {
        Interlocked.Exchange(ref _initialized, 0);
        Requests.Clear();
        return Return(ctx, OrbisGen2Result.ORBIS_GEN2_OK);
    }

    [SysAbiExport(
        Nid = "UvcvKaFvupA",
        ExportName = "sceGameUpdateCreateRequest",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceGameUpdate")]
    public static int GameUpdateCreateRequest(CpuContext ctx)
    {
        var id = Interlocked.Increment(ref _nextRequestId);
        Requests[id] = 0;
        ctx[CpuRegister.Rax] = (ulong)id;
        return id;
    }

    [SysAbiExport(
        Nid = "bcCyjHN5sn0",
        ExportName = "sceGameUpdateDeleteRequest",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceGameUpdate")]
    public static int GameUpdateDeleteRequest(CpuContext ctx) =>
        Return(ctx, Requests.TryRemove((int)ctx[CpuRegister.Rdi], out _)
            ? OrbisGen2Result.ORBIS_GEN2_OK
            : OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND);

    [SysAbiExport(
        Nid = "d1CNGEOaK28",
        ExportName = "sceGameUpdateAbortRequest",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceGameUpdate")]
    public static int GameUpdateAbortRequest(CpuContext ctx) =>
        Return(ctx, Requests.ContainsKey((int)ctx[CpuRegister.Rdi])
            ? OrbisGen2Result.ORBIS_GEN2_OK
            : OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND);

    // Finds no update: the result after its size field reads as zero, so its update-found flag is clear.
    [SysAbiExport(
        Nid = "LYVV9z8+owM",
        ExportName = "sceGameUpdateCheck",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceGameUpdate")]
    public static int GameUpdateCheck(CpuContext ctx)
    {
        var id = (int)ctx[CpuRegister.Rdi];
        var param = ctx[CpuRegister.Rsi];
        var result = ctx[CpuRegister.Rdx];
        if (!Requests.ContainsKey(id))
        {
            return Return(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND);
        }

        Span<byte> size = stackalloc byte[ResultHeaderSize];
        if (param == 0 || result == 0 || !ctx.Memory.TryRead(result, size))
        {
            return Return(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        var resultSize = BinaryPrimitives.ReadUInt64LittleEndian(size);
        if (resultSize <= ResultHeaderSize)
        {
            return Return(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        Span<byte> body = stackalloc byte[(int)Math.Min(resultSize, MaxResultSize) - ResultHeaderSize];
        body.Clear();
        return Return(ctx, ctx.Memory.TryWrite(result + ResultHeaderSize, body)
            ? OrbisGen2Result.ORBIS_GEN2_OK
            : OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
    }

    private static int Return(CpuContext ctx, OrbisGen2Result result)
    {
        ctx[CpuRegister.Rax] = unchecked((ulong)(int)result);
        return (int)result;
    }
}
