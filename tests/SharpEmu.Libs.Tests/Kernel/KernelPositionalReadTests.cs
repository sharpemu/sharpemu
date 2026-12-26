// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class KernelPositionalReadTests
{
    private const ulong MemoryBase = 0x1_0000_0000;
    private const ulong PathAddress = MemoryBase + 0x100;
    private const ulong BufferAddress = MemoryBase + 0x500;
    private const ulong VectorAddress = MemoryBase + 0x700;
    private const int WriteOnly = 0x1;
    private const int ReadWrite = 0x2;
    private const int BadDescriptor = unchecked((int)0x80020009);

    [Theory]
    [InlineData(WriteOnly, BadDescriptor)]
    [InlineData(ReadWrite, 0)]
    public void ADescriptorOpenedForWritingOnlyCannotBeRead(int flags, int expected)
    {
        var identity = Guid.NewGuid().ToString("N");
        var mountPoint = $"/pread-{identity}";
        var hostRoot = Path.Combine(Path.GetTempPath(), $"sharpemu-pread-{identity}");
        Directory.CreateDirectory(hostRoot);
        File.WriteAllBytes(Path.Combine(hostRoot, "CACHE.DAT"), [0x10, 0x20, 0x30, 0x40]);
        KernelMemoryCompatExports.RegisterGuestPathMount(mountPoint, hostRoot);
        var memory = new FakeCpuMemory(MemoryBase, 0x1000);
        var context = new CpuContext(memory, Generation.Gen5);
        memory.WriteCString(PathAddress, $"{mountPoint}/CACHE.DAT");
        Assert.True(context.TryWriteUInt64(VectorAddress, BufferAddress));
        Assert.True(context.TryWriteUInt64(VectorAddress + 8, 4));
        try
        {
            context[CpuRegister.Rdi] = PathAddress;
            context[CpuRegister.Rsi] = (ulong)flags;
            Assert.Equal(0, KernelExports.KernelOpen(context));
            var descriptor = context[CpuRegister.Rax];

            context[CpuRegister.Rdi] = descriptor;
            context[CpuRegister.Rsi] = BufferAddress;
            context[CpuRegister.Rdx] = 4;
            context[CpuRegister.Rcx] = 0;
            Assert.Equal(expected, KernelMemoryCompatExports.KernelPread(context));

            context[CpuRegister.Rdi] = descriptor;
            context[CpuRegister.Rsi] = VectorAddress;
            context[CpuRegister.Rdx] = 1;
            Assert.Equal(expected, KernelMemoryCompatExports.KernelPreadv(context));

            context[CpuRegister.Rdi] = descriptor;
            Assert.Equal(0, KernelMemoryCompatExports.KernelClose(context));
        }
        finally
        {
            _ = KernelMemoryCompatExports.UnregisterGuestPathMount(mountPoint);
            Directory.Delete(hostRoot, recursive: true);
        }
    }
}
