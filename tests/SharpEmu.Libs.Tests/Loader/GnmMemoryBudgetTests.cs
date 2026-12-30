// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.Core.Loader;
using SharpEmu.Core.Memory;
using SharpEmu.GnmMode.Loader;
using SharpEmu.HLE;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

public sealed class GnmMemoryBudgetTests
{
    private const ulong MiB = 1UL << 20;
    private const ulong ProcParam = 0x1000_0000;
    private const ulong MemParam = ProcParam + 0x100;
    private const ulong FlexibleValue = ProcParam + 0x200;
    private const ulong ExtendedMemory2Value = ProcParam + 0x210;

    [Fact]
    public void PatchExpandsDirectMemoryFromHostReserveOnly()
    {
        var memory = new VirtualMemory();
        var baseline = GnmSelfLoader.ReadPs4MemoryBudget(memory, 0);
        var expanded = GnmSelfLoader.ReadPs4MemoryBudget(memory, 0, additionalDmemMiB: 4000);

        Assert.Equal(baseline.DirectBytes + 4000 * MiB, expanded.DirectBytes);
        Assert.Equal(baseline.HostDirectBytes - 4000 * MiB, expanded.HostDirectBytes);
        Assert.Equal(baseline.FlexibleBytes, expanded.FlexibleBytes);
        Assert.Throws<InvalidDataException>(() =>
            GnmSelfLoader.ReadPs4MemoryBudget(memory, 0, additionalDmemMiB: uint.MaxValue));
    }

    [Fact]
    public void RequestedFlexibleSizeLeavesTheRestOfTheBaseConsoleForDirectMemory()
    {
        var memory = CreateProcParam(sdkVersion: 0x07008001, flexible: 0xCE00000);

        var budget = GnmSelfLoader.ReadPs4MemoryBudget(memory, ProcParam);

        Assert.Equal(0x137200000UL, budget.DirectBytes);
        Assert.Equal(0xCE00000UL, budget.FlexibleBytes);
        Assert.Equal(GuestMemoryLayout.DirectBytes, budget.DirectBytes + budget.HostDirectBytes);
    }

    [Fact]
    public void MissingProcParamUsesTheDefaultFlexibleSize()
    {
        var budget = GnmSelfLoader.ReadPs4MemoryBudget(new VirtualMemory(), 0);

        Assert.Equal((5248 - 512) * MiB, budget.DirectBytes);
        Assert.Equal(448 * MiB, budget.FlexibleBytes);
    }

    [Theory]
    [InlineData(0x04508001UL, (byte)0, 128UL)]
    [InlineData(0x04508001UL, (byte)1, 0UL)]
    [InlineData(0x05008001UL, (byte)0, 0UL)]
    public void OlderSdksWithoutExtendedMemory2LoseItsDirectMemory(ulong sdkVersion, byte extendedMemory2, ulong lostMiB)
    {
        var memory = CreateProcParam(sdkVersion, flexible: 256 * MiB, extendedMemory2);

        var budget = GnmSelfLoader.ReadPs4MemoryBudget(memory, ProcParam);

        Assert.Equal((5248 - 64 - 256 - lostMiB) * MiB, budget.DirectBytes);
        Assert.Equal(256 * MiB, budget.FlexibleBytes);
    }

    [Theory]
    [InlineData(449UL * 1024 * 1024)]
    [InlineData(0xCE00010UL)]
    public void InvalidFlexibleSizeFallsBackToTheDefault(ulong flexible)
    {
        var memory = CreateProcParam(sdkVersion: 0x07008001, flexible);

        var budget = GnmSelfLoader.ReadPs4MemoryBudget(memory, ProcParam);

        Assert.Equal(448 * MiB, budget.FlexibleBytes);
        Assert.Equal((5248 - 512) * MiB, budget.DirectBytes);
    }

    [Fact]
    public void ExecutableImageIsWiredIntoTheFlexibleBudget()
    {
        var memory = CreateProcParam(sdkVersion: 0x07008001, flexible: 0xCE00000);

        var budget = GnmSelfLoader.ReadPs4MemoryBudget(memory, ProcParam, 0x4580000);

        Assert.Equal(0x4580000UL, budget.WiredFlexibleBytes);
        Assert.Equal(0xCE00000UL, budget.FlexibleBytes);
        Assert.Equal(0x137200000UL, budget.DirectBytes);
    }

    [Fact]
    public void ExecutableLargerThanTheFlexibleBudgetIsNotCharged()
    {
        var memory = CreateProcParam(sdkVersion: 0x07008001, flexible: 0xCE00000);

        var budget = GnmSelfLoader.ReadPs4MemoryBudget(memory, ProcParam, 0xCE04000);

        Assert.Equal(0UL, budget.WiredFlexibleBytes);
    }

    [Fact]
    public void WiredImageBytesSumPageAlignedLoadAndRelroSegments()
    {
        ProgramHeader[] headers =
        [
            Header(ProgramHeaderType.Load, 0, 0x2C653CC),
            Header(ProgramHeaderType.SceRelro, 0x2E00000, 0x1A5D48),
            Header(ProgramHeaderType.Load, 0x3000000, 0x176F5C9),
            Header(ProgramHeaderType.SceProcParam, 0x3000000, 0x58),
            Header(ProgramHeaderType.Tls, 0x3000060, 0x1B8),
            Header(ProgramHeaderType.Load, 0x5000000, 0),
            Header(ProgramHeaderType.Load, 0x6003000, 0x2000),
        ];

        Assert.Equal(0x4580000UL + 0x8000UL, GnmSelfLoader.WiredImageBytes(headers));
    }

    private static ProgramHeader Header(ProgramHeaderType type, ulong address, ulong size)
    {
        var bytes = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)type);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16), address);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(40), size);
        return MemoryMarshal.Read<ProgramHeader>(bytes);
    }

    private static VirtualMemory CreateProcParam(ulong sdkVersion, ulong flexible, byte extendedMemory2 = 0)
    {
        var bytes = new byte[0x400];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, 0x58);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x08), 0x4942524F);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x0C), 4);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x10), sdkVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x40), MemParam);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x100), 0x38);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x110), FlexibleValue);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x128), ExtendedMemory2Value);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x200), flexible);
        bytes[0x210] = extendedMemory2;
        var memory = new VirtualMemory();
        memory.Map(ProcParam, (ulong)bytes.Length, 0, bytes, ProgramHeaderFlags.Read | ProgramHeaderFlags.Write);
        return memory;
    }
}
