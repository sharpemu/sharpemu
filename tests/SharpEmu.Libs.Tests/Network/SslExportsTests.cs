// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Text;
using SharpEmu.HLE;
using SharpEmu.Libs.Network;
using Xunit;

namespace SharpEmu.Libs.Tests.Network;

public sealed class SslExportsTests
{
    private const ulong MemoryBase = 0x1_0000_0000;
    private const int MemorySize = 0x2000;
    private const ulong CaListAddress = MemoryBase + 0x100;
    private const ulong CaEntryAddress = MemoryBase + 0x200;
    private const ulong CertEntryAddress = MemoryBase + 0x240;
    private const ulong KeyEntryAddress = MemoryBase + 0x280;
    private const ulong PayloadAddress = MemoryBase + 0x400;
    private const int InvalidId = unchecked((int)0x8095F006);
    private const int InvalidValue = unchecked((int)0x8095F007);

    private readonly FakeCpuMemory _memory = new(MemoryBase, MemorySize);

    [Theory]
    [InlineData(Generation.Gen4)]
    [InlineData(Generation.Gen5)]
    public void Export_IsRegisteredForBothGenerations(Generation generation)
    {
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(generation));
        Assert.True(manager.TryGetExport("Ab7+DH+gYyM", out var export));
        Assert.Equal("sceSslLoadCert", export.Name);
        Assert.Equal("libSceSsl", export.LibraryName);
    }

    [Fact]
    public void SslLoadCert_AcceptsValidCaListAndTracksLoadedCertificates()
    {
        var context = CreateContext();
        var sslCtxId = InitContext(context);
        try
        {
            var payload = Encoding.ASCII.GetBytes("-----BEGIN CERTIFICATE-----\n");
            Assert.True(_memory.TryWrite(PayloadAddress, payload));
            WriteSslData(CaEntryAddress, PayloadAddress, (ulong)payload.Length);
            WritePointer(CaListAddress, CaEntryAddress);

            context[CpuRegister.Rdi] = unchecked((ulong)sslCtxId);
            context[CpuRegister.Rsi] = 1;
            context[CpuRegister.Rdx] = CaListAddress;
            context[CpuRegister.Rcx] = 0;
            context[CpuRegister.R8] = 0;
            Assert.Equal(0, SslExports.SslLoadCert(context));
            Assert.Equal(0UL, context[CpuRegister.Rax]);
            Assert.True(SslExports.TryGetLoadedCertCountForTests(sslCtxId, out var count));
            Assert.Equal(1, count);

            WriteSslData(CertEntryAddress, PayloadAddress, (ulong)payload.Length);
            WriteSslData(KeyEntryAddress, PayloadAddress, (ulong)payload.Length);
            context[CpuRegister.Rsi] = 0;
            context[CpuRegister.Rdx] = 0;
            context[CpuRegister.Rcx] = CertEntryAddress;
            context[CpuRegister.R8] = KeyEntryAddress;
            Assert.Equal(0, SslExports.SslLoadCert(context));
            Assert.True(SslExports.TryGetLoadedCertCountForTests(sslCtxId, out count));
            Assert.Equal(2, count);
        }
        finally
        {
            TerminateContext(context, sslCtxId);
        }
    }

    [Fact]
    public void SslLoadCert_RejectsInvalidAndTerminatedContexts()
    {
        var context = CreateContext();
        context[CpuRegister.Rdi] = 999999;
        context[CpuRegister.Rsi] = 0;
        context[CpuRegister.Rdx] = 0;
        context[CpuRegister.Rcx] = 0;
        context[CpuRegister.R8] = 0;
        Assert.Equal(InvalidId, SslExports.SslLoadCert(context));

        var sslCtxId = InitContext(context);
        TerminateContext(context, sslCtxId);

        context[CpuRegister.Rdi] = unchecked((ulong)sslCtxId);
        Assert.Equal(InvalidId, SslExports.SslLoadCert(context));
    }

    [Fact]
    public void SslLoadCert_RejectsInvalidCountsAndNullPointers()
    {
        var context = CreateContext();
        var sslCtxId = InitContext(context);
        try
        {
            context[CpuRegister.Rdi] = unchecked((ulong)sslCtxId);
            context[CpuRegister.Rsi] = unchecked((ulong)-1);
            context[CpuRegister.Rdx] = CaListAddress;
            context[CpuRegister.Rcx] = 0;
            context[CpuRegister.R8] = 0;
            Assert.Equal(InvalidValue, SslExports.SslLoadCert(context));

            context[CpuRegister.Rsi] = 1;
            context[CpuRegister.Rdx] = 0;
            Assert.Equal(InvalidValue, SslExports.SslLoadCert(context));

            WritePointer(CaListAddress, 0);
            context[CpuRegister.Rdx] = CaListAddress;
            Assert.Equal(InvalidValue, SslExports.SslLoadCert(context));

            WritePointer(CaListAddress, CaEntryAddress);
            WriteSslData(CaEntryAddress, 0, 16);
            Assert.Equal(InvalidValue, SslExports.SslLoadCert(context));

            WriteSslData(CaEntryAddress, PayloadAddress, 0);
            Assert.Equal(InvalidValue, SslExports.SslLoadCert(context));
        }
        finally
        {
            TerminateContext(context, sslCtxId);
        }
    }

    [Fact]
    public void SslLoadCert_ReportsMemoryFaultForUnmappedBuffers()
    {
        var context = CreateContext();
        var sslCtxId = InitContext(context);
        try
        {
            context[CpuRegister.Rdi] = unchecked((ulong)sslCtxId);
            context[CpuRegister.Rsi] = 1;
            context[CpuRegister.Rdx] = MemoryBase + MemorySize - 4;
            context[CpuRegister.Rcx] = 0;
            context[CpuRegister.R8] = 0;
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT, SslExports.SslLoadCert(context));

            WritePointer(CaListAddress, CaEntryAddress);
            WriteSslData(CaEntryAddress, MemoryBase + MemorySize - 4, 16);
            context[CpuRegister.Rdx] = CaListAddress;
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT, SslExports.SslLoadCert(context));
        }
        finally
        {
            TerminateContext(context, sslCtxId);
        }
    }

    private CpuContext CreateContext() => new(_memory, Generation.Gen5);

    private static int InitContext(CpuContext context)
    {
        context[CpuRegister.Rdi] = 0x10000;
        Assert.Equal(0, SslExports.SslInit(context));
        return unchecked((int)context[CpuRegister.Rax]);
    }

    private static void TerminateContext(CpuContext context, int sslCtxId)
    {
        context[CpuRegister.Rdi] = unchecked((ulong)sslCtxId);
        Assert.Equal(0, SslExports.SslTerm(context));
    }

    private void WritePointer(ulong address, ulong value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        Assert.True(_memory.TryWrite(address, bytes));
    }

    private void WriteSslData(ulong address, ulong ptr, ulong size)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, ptr);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], size);
        Assert.True(_memory.TryWrite(address, bytes));
    }
}
