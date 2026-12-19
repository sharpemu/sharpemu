// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Collections.Concurrent;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Network;

public static class SslExports
{
    private const int SslErrorInvalidId = unchecked((int)0x8095F006);
    private const int SslErrorInvalidValue = unchecked((int)0x8095F007);
    private const int SslErrorOutOfSize = unchecked((int)0x8095F008);

    private static readonly ConcurrentDictionary<int, SslContext> _contexts = new();
    private static int _nextContextId;

    private sealed record SslContext(ulong PoolSize, int LoadedCertCount = 0);

    [SysAbiExport(
        Nid = "hdpVEUDFW3s",
        ExportName = "sceSslInit",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSsl")]
    public static int SslInit(CpuContext ctx)
    {
        var poolSize = ctx[CpuRegister.Rdi];
        if (poolSize == 0)
        {
            return ctx.SetReturn(SslErrorOutOfSize);
        }

        var id = Interlocked.Increment(ref _nextContextId);
        _contexts[id] = new SslContext(poolSize);

        TraceSsl("init", id, poolSize);
        ctx[CpuRegister.Rax] = unchecked((ulong)id);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "0K1yQ6Lv-Yc",
        ExportName = "sceSslTerm",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSsl")]
    public static int SslTerm(CpuContext ctx)
    {
        var id = unchecked((int)ctx[CpuRegister.Rdi]);
        if (!_contexts.TryRemove(id, out _))
        {
            return ctx.SetReturn(SslErrorInvalidId);
        }

        TraceSsl("term", id, 0);
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "-PoIzr3PEk0",
        ExportName = "sceSslGetMemoryPoolStats",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSsl")]
    public static int SslGetMemoryPoolStats(CpuContext ctx)
    {
        var id = unchecked((int)ctx[CpuRegister.Rdi]);
        var statsAddress = ctx[CpuRegister.Rsi];
        if (!_contexts.TryGetValue(id, out var context))
        {
            return ctx.SetReturn(SslErrorInvalidId);
        }

        if (statsAddress == 0)
        {
            return ctx.SetReturn(SslErrorInvalidValue);
        }

        return MemoryPoolStats.TryWrite(ctx, statsAddress, context.PoolSize)
            ? ctx.SetReturn(0)
            : ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
    }

    [SysAbiExport(
        Nid = "Ab7+DH+gYyM",
        ExportName = "sceSslLoadCert",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSsl")]
    public static int SslLoadCert(CpuContext ctx)
    {
        var sslCtxId = unchecked((int)ctx[CpuRegister.Rdi]);
        var caCertNum = unchecked((int)ctx[CpuRegister.Rsi]);
        var caListAddress = ctx[CpuRegister.Rdx];
        var certAddress = ctx[CpuRegister.Rcx];
        var privKeyAddress = ctx[CpuRegister.R8];
        if (!_contexts.ContainsKey(sslCtxId))
        {
            return ctx.SetReturn(SslErrorInvalidId);
        }

        if (caCertNum < 0 || (caCertNum > 0 && caListAddress == 0))
        {
            return ctx.SetReturn(SslErrorInvalidValue);
        }

        Span<byte> entryPointerBytes = stackalloc byte[sizeof(ulong)];
        for (var certIndex = 0; certIndex < caCertNum; certIndex++)
        {
            var pointerOffset = (ulong)certIndex * sizeof(ulong);
            if (caListAddress > ulong.MaxValue - pointerOffset - (sizeof(ulong) - 1) ||
                !ctx.Memory.TryRead(caListAddress + pointerOffset, entryPointerBytes))
            {
                return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }

            var entryAddress = BinaryPrimitives.ReadUInt64LittleEndian(entryPointerBytes);
            if (entryAddress == 0)
            {
                return ctx.SetReturn(SslErrorInvalidValue);
            }

            var entryValidation = ValidateSslData(ctx.Memory, entryAddress);
            if (entryValidation != 0)
            {
                return ctx.SetReturn(entryValidation);
            }
        }

        if (certAddress != 0)
        {
            var certValidation = ValidateSslData(ctx.Memory, certAddress);
            if (certValidation != 0)
            {
                return ctx.SetReturn(certValidation);
            }
        }

        if (privKeyAddress != 0)
        {
            var keyValidation = ValidateSslData(ctx.Memory, privKeyAddress);
            if (keyValidation != 0)
            {
                return ctx.SetReturn(keyValidation);
            }
        }

        var addedCerts = caCertNum + (certAddress != 0 ? 1 : 0);
        while (_contexts.TryGetValue(sslCtxId, out var existing))
        {
            if (_contexts.TryUpdate(sslCtxId, existing with { LoadedCertCount = existing.LoadedCertCount + addedCerts }, existing))
            {
                TraceSsl("load_cert", sslCtxId, unchecked((ulong)caCertNum));
                return ctx.SetReturn(0);
            }
        }

        return ctx.SetReturn(SslErrorInvalidId);
    }

    internal static bool TryGetLoadedCertCountForTests(int sslCtxId, out int count)
    {
        if (_contexts.TryGetValue(sslCtxId, out var context))
        {
            count = context.LoadedCertCount;
            return true;
        }

        count = 0;
        return false;
    }

    private static int ValidateSslData(ICpuMemory memory, ulong sslDataAddress)
    {
        if (sslDataAddress > ulong.MaxValue - 15)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        Span<byte> dataBytes = stackalloc byte[16];
        if (!memory.TryRead(sslDataAddress, dataBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var ptr = BinaryPrimitives.ReadUInt64LittleEndian(dataBytes);
        var size = BinaryPrimitives.ReadUInt64LittleEndian(dataBytes[8..]);
        if (ptr == 0 || size == 0)
        {
            return SslErrorInvalidValue;
        }

        if (ptr > ulong.MaxValue - (size - 1))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        Span<byte> probe = stackalloc byte[1];
        if (!memory.TryRead(ptr, probe) || !memory.TryRead(ptr + size - 1, probe))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        return 0;
    }

    [SysAbiExport(
        Nid = "viRXSHZYd0c",
        ExportName = "sceSslClose",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSsl")]
    public static int SslClose(CpuContext ctx)
    {
        var id = unchecked((int)ctx[CpuRegister.Rdi]);
        TraceSsl("close", id, 0);
        return ctx.SetReturn(0);
    }

    private static void TraceSsl(string operation, int id, ulong arg0)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_SSL"), "1", StringComparison.Ordinal))
        {
            return;
        }

        Console.Error.WriteLine(
            $"[LOADER][TRACE] ssl.{operation} id={id} arg0=0x{arg0:X16}");
    }
}
