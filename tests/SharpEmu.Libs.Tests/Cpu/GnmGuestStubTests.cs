// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.GnmMode.Libraries.Gnm;
using SharpEmu.HLE;
using SharpEmu.Libs.Tests.Agc;
using System.Runtime.InteropServices;
using Xunit;

namespace SharpEmu.Libs.Tests.Cpu;

[Collection(AgcCommandBufferChainCollection.Name)]
public sealed unsafe class GnmGuestStubTests
{
    private const ulong Sentinel = 0x5EEDFACE_0BADF00DUL;
    private const int PaddingDwords = 8;
    private const uint VsModifierBits = 0x030003C0;

    [Theory]
    [InlineData(GnmGuestStubs.SetVsShaderNid)]
    [InlineData(GnmGuestStubs.SetPsShaderNid)]
    [InlineData(GnmGuestStubs.SetCsShaderNid)]
    public void TheShaderStubWritesWhatTheExportWritesAndDeclinesTheRest(string nid)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        var (export, length) = nid switch
        {
            GnmGuestStubs.SetVsShaderNid => ((SysAbiFunction)GnmDriverExports.SetVsShader, GnmGuestStubs.VsShaderDwords),
            GnmGuestStubs.SetPsShaderNid => (GnmDriverExports.SetPsShader, GnmGuestStubs.PsShaderDwords),
            _ => (GnmDriverExports.SetCsShader, GnmGuestStubs.CsShaderDwords),
        };
        using var harness = new GuestStubTests.GuestStubHarness(fallback => GnmGuestStubs.TryEmit(nid, fallback)!);
        var memory = new GuestMutexStubTests.DirectMemory();
        var bufferBytes = (ulong)(length + PaddingDwords) * 4;
        var managedBuffer = memory.Allocate(bufferBytes);
        var stubBuffer = memory.Allocate(bufferBytes);
        var managedRegisters = memory.Allocate(12 * 4);
        var stubRegisters = memory.Allocate(12 * 4);
        var random = new System.Random(nid.GetHashCode(StringComparison.Ordinal));
        var stubRan = 0;
        for (var iteration = 0; iteration < 3000; iteration++)
        {
            for (var index = 0; index < 12; index++)
            {
                var value = (uint)random.NextInt64();
                ((uint*)managedRegisters)[index] = value;
                ((uint*)stubRegisters)[index] = value;
            }

            var highAddress = random.Next(10) == 0;
            if (!highAddress)
            {
                ((uint*)managedRegisters)[1] = 0;
                ((uint*)stubRegisters)[1] = 0;
            }

            for (var index = 0; index < length + PaddingDwords; index++)
            {
                var fill = (uint)random.NextInt64();
                ((uint*)managedBuffer)[index] = fill;
                ((uint*)stubBuffer)[index] = fill;
            }

            var room = random.Next(6) switch
            {
                0 => (ulong)random.Next(0, length),
                1 => 0x1_0000_0000UL + (ulong)random.Next(0, length),
                _ => (ulong)random.Next(length, length + PaddingDwords),
            };
            var modifier = random.Next(5) switch
            {
                0 => (ulong)random.NextInt64() & VsModifierBits,
                1 => (ulong)random.NextInt64(),
                _ => 0UL,
            };
            var nullRegisters = random.Next(20) == 0;
            var nullBuffer = random.Next(30) == 0;
            var managedArguments = (nullBuffer ? 0 : managedBuffer, nullRegisters ? 0 : managedRegisters);
            var stubArguments = (nullBuffer ? 0 : stubBuffer, nullRegisters ? 0 : stubRegisters);
            var pristine = new ReadOnlySpan<byte>((void*)stubBuffer, (int)bufferBytes).ToArray();
            var stubRax = harness.Call(stubArguments.Item1, room, stubArguments.Item2, modifier, 0);
            if (highAddress && !nullRegisters)
            {
                Assert.Equal(Sentinel, stubRax);
                Assert.Equal(pristine, new ReadOnlySpan<byte>((void*)stubBuffer, (int)bufferBytes).ToArray());
                continue;
            }

            var context = new CpuContext(memory, Generation.Gen4);
            context[CpuRegister.Rdi] = managedArguments.Item1;
            context[CpuRegister.Rsi] = room;
            context[CpuRegister.Rdx] = managedArguments.Item2;
            context[CpuRegister.Rcx] = modifier;
            var managedResult = export(context);
            if (stubRax == Sentinel)
            {
                Assert.True(managedResult != 0 || (nullRegisters && nid == GnmGuestStubs.SetPsShaderNid),
                    $"declined a bind the export accepts (room={room} modifier=0x{modifier:X})");
                Assert.Equal(pristine, new ReadOnlySpan<byte>((void*)stubBuffer, (int)bufferBytes).ToArray());
                continue;
            }

            stubRan++;
            Assert.Equal(0UL, stubRax);
            Assert.Equal(0, managedResult);
            Assert.Equal(
                new ReadOnlySpan<byte>((void*)managedBuffer, (int)bufferBytes).ToArray(),
                new ReadOnlySpan<byte>((void*)stubBuffer, (int)bufferBytes).ToArray());
        }

        Assert.True(stubRan > 1000, $"the stub ran only {stubRan} times");
    }

    [Fact]
    public void TheUserPaQueryAnswersLikeTheExport()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        using var harness = new GuestStubTests.GuestStubHarness(fallback => GnmGuestStubs.TryEmit(GnmGuestStubs.IsUserPaEnabledNid, fallback)!);
        var context = new CpuContext(new GuestMutexStubTests.DirectMemory(), Generation.Gen4);
        context[CpuRegister.Rax] = 0x1234;
        Assert.Equal(0, GnmDriverExports.IsUserPaEnabled(context));
        Assert.Equal(context[CpuRegister.Rax], harness.Call(0, 0, 0, 0, 0));
        Assert.Null(GnmGuestStubs.TryEmit("not-a-gnm-nid", 0x1000));
    }
}
