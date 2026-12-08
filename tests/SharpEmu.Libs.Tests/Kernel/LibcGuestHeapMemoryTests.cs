// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text;
using SharpEmu.Core.Memory;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class LibcGuestHeapMemoryTests
{
    [Theory]
    [InlineData(0x40UL)]
    [InlineData(0x20000UL)]
    public void MallocReturnsMemoryTheGuestMemoryCanReadAndWrite(ulong size)
    {
        using var memory = new PhysicalVirtualMemory();
        var context = new CpuContext(memory, Generation.Gen4);
        try
        {
            var block = Malloc(context, size);
            Assert.True(context.TryWriteUInt64(block, 0x1122334455667788UL));
            Assert.True(context.TryWriteUInt64(block + size - 8, 0x99UL));
            Assert.True(context.TryReadUInt64(block, out var first));
            Assert.True(context.TryReadUInt64(block + size - 8, out var last));
            Assert.Equal(0x1122334455667788UL, first);
            Assert.Equal(0x99UL, last);
            Free(context, block);
        }
        finally
        {
            KernelMemoryCompatExports.ResetBackingMappings(memory);
        }
    }

    [Fact]
    public void FreedBlockIsReusedAndStillMapped()
    {
        using var memory = new PhysicalVirtualMemory();
        var context = new CpuContext(memory, Generation.Gen4);
        try
        {
            var first = Malloc(context, 0x30);
            Free(context, first);
            var second = Malloc(context, 0x30);
            Assert.Equal(first, second);
            Assert.True(context.TryWriteUInt64(second, 7));
            Free(context, second);
        }
        finally
        {
            KernelMemoryCompatExports.ResetBackingMappings(memory);
        }
    }

    [Fact]
    public void PthreadCreateAndSnprintfWorkOnMallocMemory()
    {
        using var memory = new PhysicalVirtualMemory();
        var context = new CpuContext(memory, Generation.Gen4);
        try
        {
            var threadStruct = Malloc(context, 0x40);
            var format = Malloc(context, 0x10);
            var text = Malloc(context, 0x20);
            Assert.True(memory.TryWrite(format, Encoding.ASCII.GetBytes("ogg %d\0")));

            context[CpuRegister.Rdi] = threadStruct;
            context[CpuRegister.Rsi] = 0;
            context[CpuRegister.Rdx] = 0;
            context[CpuRegister.Rcx] = threadStruct;
            context[CpuRegister.R8] = 0;
            Assert.Equal(0, KernelExports.PthreadCreate(context));
            Assert.True(context.TryReadUInt64(threadStruct, out var handle));
            Assert.NotEqual(0UL, handle);

            context[CpuRegister.Rdi] = text;
            context[CpuRegister.Rsi] = 0x20;
            context[CpuRegister.Rdx] = format;
            context[CpuRegister.Rcx] = 42;
            Assert.Equal(0, KernelMemoryCompatExports.Snprintf(context));
            var written = new byte[7];
            Assert.True(memory.TryRead(text, written));
            Assert.Equal("ogg 42\0", Encoding.ASCII.GetString(written));

            Free(context, text);
            Free(context, format);
            Free(context, threadStruct);
        }
        finally
        {
            KernelMemoryCompatExports.ResetBackingMappings(memory);
        }
    }

    private static ulong Malloc(CpuContext context, ulong size)
    {
        context[CpuRegister.Rdi] = size;
        Assert.Equal(0, KernelMemoryCompatExports.Malloc(context));
        var address = context[CpuRegister.Rax];
        Assert.NotEqual(0UL, address);
        return address;
    }

    private static void Free(CpuContext context, ulong address)
    {
        context[CpuRegister.Rdi] = address;
        Assert.Equal(0, KernelMemoryCompatExports.Free(context));
    }
}
