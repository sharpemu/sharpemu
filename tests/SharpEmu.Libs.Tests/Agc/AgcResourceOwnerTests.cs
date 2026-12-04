// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using Xunit;

namespace SharpEmu.Libs.Tests.Agc;

public sealed class AgcResourceOwnerTests
{
    private const ulong BaseAddress = 0x1_0000_0000;
    private const ulong OwnerAddress = BaseAddress + 0x100;
    private const ulong NameAddress = BaseAddress + 0x200;
    private const ulong RegistrationMemoryAddress = BaseAddress + 0x400;

    [Fact]
    public void RegisterOwner_DoesNotRequireOptionalResourceRegistryMemory()
    {
        var memory = new FakeCpuMemory(BaseAddress, 0x2000);
        var ctx = new CpuContext(memory, Generation.Gen5);
        memory.WriteCString(NameAddress, "GIRender");
        ctx[CpuRegister.Rdi] = OwnerAddress;
        ctx[CpuRegister.Rsi] = NameAddress;

        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_OK, AgcExports.DriverRegisterOwner(ctx));
        Assert.NotEqual(0u, ReadUInt32(memory, OwnerAddress));
    }

    [Fact]
    public void RegisterOwner_RespectsExplicitRegistryCapacity()
    {
        var memory = new FakeCpuMemory(BaseAddress, 0x2000);
        var ctx = new CpuContext(memory, Generation.Gen5);
        ctx[CpuRegister.Rdi] = RegistrationMemoryAddress;
        ctx[CpuRegister.Rsi] = 0x1000;
        ctx[CpuRegister.Rdx] = 1;
        Assert.Equal(
            (int)OrbisGen2Result.ORBIS_GEN2_OK,
            AgcExports.DriverInitResourceRegistration(ctx));

        memory.WriteCString(NameAddress, "First");
        ctx[CpuRegister.Rdi] = OwnerAddress;
        ctx[CpuRegister.Rsi] = NameAddress;
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_OK, AgcExports.DriverRegisterOwner(ctx));

        memory.WriteCString(NameAddress, "Second");
        ctx[CpuRegister.Rdi] = OwnerAddress + 4;
        Assert.Equal(
            (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT,
            AgcExports.DriverRegisterOwner(ctx));
    }

    private static uint ReadUInt32(FakeCpuMemory memory, ulong address)
    {
        Span<byte> buffer = stackalloc byte[4];
        Assert.True(memory.TryRead(address, buffer));
        return BinaryPrimitives.ReadUInt32LittleEndian(buffer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnregisterOwnerUsesTheSharedRegistryAcrossMemoryWrappers(bool nested)
    {
        var memory = new FakeCpuMemory(BaseAddress, 0x2000);
        memory.WriteCString(NameAddress, "Owner");
        var registration = new CpuContext(new MemoryWrapper(memory), Generation.Gen5);
        registration[CpuRegister.Rdi] = OwnerAddress;
        registration[CpuRegister.Rsi] = NameAddress;
        Assert.Equal(0, AgcExports.DriverRegisterOwner(registration));
        var owner = ReadUInt32(memory, OwnerAddress);
        ICpuMemory removalMemory = new MemoryWrapper(memory);
        if (nested)
            removalMemory = new MemoryWrapper(removalMemory);
        var removal = new CpuContext(removalMemory, Generation.Gen5);
        removal[CpuRegister.Rdi] = owner;
        Assert.Equal(0, AgcExports.DriverUnregisterOwnerAndResources(removal));
        registration[CpuRegister.Rdi] = owner;
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT,
            AgcExports.DriverUnregisterOwnerAndResources(registration));
    }

    [Fact]
    public void RegisterResource_WritesAHandleThatUnregisterReleasesOnce()
    {
        const ulong HandleAddress = BaseAddress + 0x300;
        const ulong CodeAddress = BaseAddress + 0x800;
        var memory = new FakeCpuMemory(BaseAddress, 0x2000);
        memory.WriteCString(NameAddress, "Owner");
        var ctx = new CpuContext(memory, Generation.Gen5);
        ctx[CpuRegister.Rdi] = OwnerAddress;
        ctx[CpuRegister.Rsi] = NameAddress;
        Assert.Equal(0, AgcExports.DriverRegisterOwner(ctx));
        var owner = ReadUInt32(memory, OwnerAddress);

        // (uint32_t* handle, uint32_t owner, const void* memory, uint64_t size, const char* name, uint32_t type, ...)
        memory.WriteCString(NameAddress, "compute_kernel");
        ctx[CpuRegister.Rdi] = HandleAddress;
        ctx[CpuRegister.Rsi] = owner;
        ctx[CpuRegister.Rdx] = CodeAddress;
        ctx[CpuRegister.Rcx] = 0x100;
        ctx[CpuRegister.R8] = NameAddress;
        ctx[CpuRegister.R9] = 1;
        Assert.Equal(0, AgcExports.DriverRegisterResource(ctx));

        var handle = ReadUInt32(memory, HandleAddress);
        Assert.NotEqual(0u, handle);
        ctx[CpuRegister.Rdi] = handle;
        Assert.Equal(0, AgcExports.DriverUnregisterResource(ctx));
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT, AgcExports.DriverUnregisterResource(ctx));
    }

    // A handle the guest cannot receive leaves no resource behind: the handle the call drew is not registered.
    [Fact]
    public void RegisterResource_WithAnUnwritableHandleLeavesNoResource()
    {
        var memory = new FakeCpuMemory(BaseAddress, 0x2000);
        memory.WriteCString(NameAddress, "compute_kernel");
        var ctx = new CpuContext(memory, Generation.Gen5);
        ctx[CpuRegister.Rdi] = BaseAddress + 0x10000;
        ctx[CpuRegister.Rsi] = 1;
        ctx[CpuRegister.Rdx] = BaseAddress + 0x800;
        ctx[CpuRegister.Rcx] = 0x100;
        ctx[CpuRegister.R8] = NameAddress;
        ctx[CpuRegister.R9] = 1;
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT, AgcExports.DriverRegisterResource(ctx));

        // The registry of this memory hands out 1 first.
        ctx[CpuRegister.Rdi] = 1;
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT, AgcExports.DriverUnregisterResource(ctx));
    }

    // Another guest thread can reset the registry and register a resource between a registration and the failed write of
    // its handle. The reset registry hands out handle 1 again, and the rollback leaves that registration in place.
    [Fact]
    public void RegisterResource_RollbackAfterARegistryResetKeepsTheNewRegistration()
    {
        var memory = new FakeCpuMemory(BaseAddress, 0x2000);
        memory.WriteCString(NameAddress, "compute_kernel");
        var other = new CpuContext(memory, Generation.Gen5);
        const ulong blockedHandle = BaseAddress + 0x20;
        const ulong otherHandle = BaseAddress + 0x30;
        var interleaved = false;
        void ResetAndRegister()
        {
            interleaved = true;
            other[CpuRegister.Rdi] = RegistrationMemoryAddress;
            other[CpuRegister.Rsi] = 0x1000;
            other[CpuRegister.Rdx] = 1;
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_OK, AgcExports.DriverInitResourceRegistration(other));
            PrepareRegisterResource(other, otherHandle);
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_OK, AgcExports.DriverRegisterResource(other));
            Assert.Equal(1u, ReadUInt32(memory, otherHandle));
        }

        var ctx = new CpuContext(new FailingWriteMemory(memory, blockedHandle, ResetAndRegister), Generation.Gen5);
        PrepareRegisterResource(ctx, blockedHandle);
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT, AgcExports.DriverRegisterResource(ctx));
        Assert.True(interleaved);

        other[CpuRegister.Rdi] = 1;
        Assert.Equal(0, AgcExports.DriverUnregisterResource(other));
    }

    private static void PrepareRegisterResource(CpuContext ctx, ulong handleAddress)
    {
        ctx[CpuRegister.Rdi] = handleAddress;
        ctx[CpuRegister.Rsi] = 1;
        ctx[CpuRegister.Rdx] = BaseAddress + 0x800;
        ctx[CpuRegister.Rcx] = 0x100;
        ctx[CpuRegister.R8] = NameAddress;
        ctx[CpuRegister.R9] = 1;
    }

    // A write to one address runs the interleaved work, then faults.
    private sealed class FailingWriteMemory(ICpuMemory inner, ulong failing, Action interleave) : ICpuMemory, ICpuMemoryWrapper
    {
        public ICpuMemory Inner => inner;
        public bool TryRead(ulong address, Span<byte> destination) => inner.TryRead(address, destination);

        public bool TryWrite(ulong address, ReadOnlySpan<byte> source)
        {
            if (address != failing) return inner.TryWrite(address, source);
            interleave();
            return false;
        }
    }

    private sealed class MemoryWrapper(ICpuMemory inner) : ICpuMemory, ICpuMemoryWrapper
    {
        public ICpuMemory Inner => inner;
        public bool TryRead(ulong address, Span<byte> destination) => inner.TryRead(address, destination);
        public bool TryWrite(ulong address, ReadOnlySpan<byte> source) => inner.TryWrite(address, source);
    }
}
