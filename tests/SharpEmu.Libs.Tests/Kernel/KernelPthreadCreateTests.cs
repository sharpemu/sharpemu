// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class KernelPthreadCreateTests
{
    [Fact]
    public void PthreadCreate_WritesHandleIntoLibcHeapStruct()
    {
        // Undertale keeps its pthread_t inside a malloc'd struct; the HLE libc heap is
        // host memory the guest regions do not cover, so the write must still land.
        var memory = new FakeCpuMemory(0x1_0000_0000, 0x1000);
        var context = new CpuContext(memory, Generation.Gen4);
        context[CpuRegister.Rdi] = 0x40;
        Assert.Equal(0, KernelMemoryCompatExports.Malloc(context));
        var threadStruct = context[CpuRegister.Rax];
        Assert.NotEqual(0UL, threadStruct);
        Marshal.WriteInt64((nint)threadStruct, 0);

        try
        {
            context[CpuRegister.Rdi] = threadStruct;
            context[CpuRegister.Rsi] = 0;
            context[CpuRegister.Rdx] = 0;
            context[CpuRegister.Rcx] = threadStruct;
            context[CpuRegister.R8] = 0;

            Assert.Equal(0, KernelExports.PthreadCreate(context));
            Assert.NotEqual(0L, Marshal.ReadInt64((nint)threadStruct));
        }
        finally
        {
            context[CpuRegister.Rdi] = threadStruct;
            KernelMemoryCompatExports.Free(context);
        }
    }
}
