// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Memory.HostViews;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class KernelGpuMappingRegistryTests
{
    [Fact]
    public void DirectMapWithGpuBitsLandsInTheRegistryAndFollowsProtectionAndUnmap()
    {
        var registry = GuestGpuMappingRegistry.Shared;
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x10000);
        var address = HostViewTestSupport.ProbeGuestAddress(test.Host, 0x10000);

        // 0x33: CPU read/write plus GPU read/write.
        Assert.Equal(address, test.Map(0x4000, 0x8000, address));
        for (ulong page = 0; page < 2; page++)
        {
            Assert.True(registry.TryGetBackingOffset(address + page * 0x4000, out var offset));
            Assert.Equal(0x4000 + page * 0x4000, offset);
        }
        Assert.False(registry.TryGetBackingOffset(address + 0x8000, out _));

        // Dropping the GPU bits from the first page takes only that page out.
        test.Context[CpuRegister.Rdi] = address;
        test.Context[CpuRegister.Rsi] = 0x4000;
        test.Context[CpuRegister.Rdx] = 0x3;
        Assert.Equal(0, KernelMemoryCompatExports.KernelMprotect(test.Context));
        Assert.False(registry.TryGetBackingOffset(address, out _));
        Assert.True(registry.TryGetBackingOffset(address + 0x4000, out _));

        // Giving them back re-adds it with the right offset.
        test.Context[CpuRegister.Rdx] = 0x13;
        Assert.Equal(0, KernelMemoryCompatExports.KernelMprotect(test.Context));
        Assert.True(registry.TryGetBackingOffset(address, out var restored));
        Assert.Equal(0x4000UL, restored);

        Assert.Equal(0, test.Unmap(address, 0x8000));
        Assert.False(registry.TryGetBackingOffset(address, out _));
        Assert.False(registry.TryGetBackingOffset(address + 0x4000, out _));
    }

    [Fact]
    public void MappingsWithoutGpuBitsAreNotRegistered()
    {
        var registry = GuestGpuMappingRegistry.Shared;
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x4000);
        var address = HostViewTestSupport.ProbeGuestAddress(test.Host, 0x4000);
        Assert.True(test.Context.TryWriteUInt64(test.Output, address));
        test.Context[CpuRegister.Rdi] = test.Output;
        test.Context[CpuRegister.Rsi] = 0x4000;
        test.Context[CpuRegister.Rdx] = 0x3;
        test.Context[CpuRegister.Rcx] = 0x10;
        test.Context[CpuRegister.R8] = 0;
        test.Context[CpuRegister.R9] = 0;
        Assert.Equal(0, KernelMemoryCompatExports.KernelMapDirectMemory(test.Context));
        Assert.False(registry.TryGetBackingOffset(address, out _));
    }
}
