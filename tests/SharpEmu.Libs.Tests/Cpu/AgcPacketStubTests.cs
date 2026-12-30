// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Iced.Intel;
using SharpEmu.Core.Cpu.Native;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Tests.Agc;
using System.Runtime.InteropServices;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Libs.Tests.Cpu;

/// <summary>
/// Runs the emitted AGC packet stubs as machine code against the exports they stand in for: the same
/// arguments, the same command buffer bytes in, and the same bytes, cursor and return value out - or
/// a decline (the fallback answers a sentinel) exactly where the export would have to run the buffer's
/// callback or refuse.
/// </summary>
[Collection(AgcCommandBufferChainCollection.Name)]
public sealed unsafe class AgcPacketStubTests
{
    private const ulong Sentinel = 0x5EEDFACE_0BADF00DUL;
    private const int BlockBytes = 0x1000;
    private const int PacketOffset = 0x100;

    public static IEnumerable<object[]> Nids() =>
        new[]
        {
            "pFLArOT53+w", "LHFXRrlTPD8", "w4-d0n60hdo", "-HOOCn0JY48", "ZvwO9euwYzc", "hvUfkUIQcOE", "tSBxhAPyytQ",
            "8N2tmT3jmC8", "GIIW2J37e70", "l4fM9K-Lyks", "Yw0jKSqop+E", "B+aG9DUnTKA", "q88lQ+GP5Yk", "k3GhuSNmBLU",
            IndexIndirectNid, DrawIndirectNid, "RmaJwLtc8rY", "j3EtxFkSIhQ", "CtB+A9-VxO0",
        }.Select(nid => new object[] { nid });

    public static IEnumerable<object[]> BuilderNids() =>
        new[]
        {
            "LtTouSCZjHM", "wr23dPKyWc0", "aJf+j5yntiU", "cFazmnXpJOE", "VmW0Tdpy420", "htn36gPnBk4",
            "57labkp+rSQ", "KT-hTp-Ch14", "i1jyy49AjXU", "eZ4+17OQz4Q", "qj7QZpgr9Uw",
        }.Select(nid => new object[] { nid });

    private const int BuilderDataOffset = 0xC00;
    private const int BuilderStackOffset = 0xE00;

    [Theory]
    [MemberData(nameof(BuilderNids))]
    public void TheBuilderStubWritesWhatTheExportWritesAndDeclinesWhereTheExportRefuses(string nid)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        Assert.True(AgcExports.TryGetBuilderStub(nid, out var kind));
        Assert.True(DirectExecutionBackend.IsAgcStubImport(nid));
        Assert.True(DirectExecutionBackend.EmitGuestAgcStub(nid, 0x10000).Count <= DirectExecutionBackend.GuestStubAllocationSize);
        using var harness = new StackArgumentHarness(fallback => DirectExecutionBackend.EmitGuestAgcBuilderStub(kind, fallback));
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        var random = new System.Random(unchecked(StableSeed(nid) ^ 0x3C71));
        ulong Garbage(int bits) => random.Next(3) == 0 ? (ulong)random.NextInt64() << bits : 0;
        ulong Small(int limit, int bits) => (uint)random.Next(limit) | Garbage(bits);
        ulong Wide() => random.Next(4) switch
        {
            0 => 0,
            1 => (ulong)random.NextInt64(0, 1L << 40) & ~0xFFUL,
            2 => (ulong)random.NextInt64(0, 1L << 40),
            _ => (ulong)random.NextInt64() | ((ulong)random.Next(2) << 63),
        };
        ulong AcquireSize() => random.Next(6) switch
        {
            0 => 0,
            1 => ulong.MaxValue,
            2 => (ulong)random.Next(1, 0x400),
            3 => 1UL << 40,
            4 => (ulong)random.NextInt64(0, 1L << 41),
            _ => (ulong)random.NextInt64(),
        };

        var stubRan = 0;
        for (var iteration = 0; iteration < 2000; iteration++)
        {
            var reserved = (uint)random.Next(3) * 3;
            var room = random.Next(6) switch
            {
                0 => 0x40,
                1 => 0x44,
                2 => 0x80,
                3 => 0x700,
                4 => 0,
                _ => -64,
            };
            var registers = new ulong[6];
            var stack = new ulong[6];
            for (var index = 0; index < 6; index++)
            {
                registers[index] = Small(8, 8);
                stack[index] = Small(8, 8);
            }

            var dataPointer = false;
            switch (kind)
            {
                case AgcBuilderStub.CbNop:
                    registers[1] = random.Next(5) switch
                    {
                        0 => (uint)random.Next(0, 4) | Garbage(32),
                        1 when room >= 0 => AgcExports.BuilderMaximumNopDwords + (ulong)random.Next(2),
                        _ => (uint)random.Next(1, 0x60) | Garbage(32),
                    };
                    break;
                case AgcBuilderStub.CbReleaseMem:
                    registers[1] = (ulong)random.NextInt64();
                    registers[2] = random.Next(2) == 0 ? Garbage(16) : (ulong)random.NextInt64();
                    registers[3] = Small(3, 8);
                    registers[4] = (ulong)random.NextInt64();
                    registers[5] = random.Next(3) == 0 ? (ulong)random.Next(0, 16) : Wide();
                    stack[0] = Small(5, 8);
                    stack[1] = (ulong)random.NextInt64();
                    stack[2] = random.Next(3) == 0 ? Small(2, 16) : Garbage(16);
                    stack[3] = Small(4, 16);
                    stack[4] = Small(8, 8);
                    stack[5] = (ulong)random.NextInt64();
                    break;
                case AgcBuilderStub.DcbEventWrite:
                case AgcBuilderStub.AcbEventWrite:
                    registers[1] = random.Next(4) == 0 ? 0x38 + (ulong)(uint)random.Next(2) | Garbage(8) : Small(0x48, 8);
                    registers[2] = Wide();
                    break;
                case AgcBuilderStub.DcbWaitRegMem:
                    registers[1] = Small(3, 8);
                    registers[2] = Small(9, 8);
                    registers[3] = (uint)(random.Next(3) == 0 ? random.Next(6) : new[] { 0, 1, 4 }[random.Next(3)]) | Garbage(8);
                    registers[4] = Small(5, 8);
                    registers[5] = Wide();
                    stack[0] = (ulong)random.NextInt64();
                    stack[1] = (ulong)random.NextInt64();
                    stack[2] = (ulong)random.NextInt64();
                    break;
                case AgcBuilderStub.AcbWaitRegMem:
                    registers[1] = Small(3, 8);
                    registers[2] = Small(9, 8);
                    registers[3] = Small(5, 8);
                    registers[4] = Wide();
                    registers[5] = (ulong)random.NextInt64();
                    stack[0] = (ulong)random.NextInt64();
                    stack[1] = (ulong)random.NextInt64();
                    break;
                case AgcBuilderStub.DcbAcquireMem:
                    registers[1] = Small(3, 8);
                    registers[2] = (ulong)random.NextInt64();
                    registers[3] = (ulong)random.NextInt64();
                    registers[4] = Wide();
                    registers[5] = AcquireSize();
                    stack[0] = (ulong)random.NextInt64();
                    break;
                case AgcBuilderStub.AcbAcquireMem:
                    registers[1] = (ulong)random.NextInt64();
                    registers[2] = Wide();
                    registers[3] = AcquireSize();
                    registers[4] = (ulong)random.NextInt64();
                    break;
                case AgcBuilderStub.WriteData:
                    registers[1] = (ulong)random.NextInt64();
                    registers[2] = (ulong)random.NextInt64();
                    registers[3] = (ulong)random.NextInt64();
                    dataPointer = random.Next(12) != 0;
                    registers[4] = random.Next(2) == 0 ? 0 : (ulong)random.Next(1, 0x10000);
                    registers[5] = random.Next(8) == 0
                        ? AgcExports.BuilderWriteDataMaximumDwords + (ulong)(uint)random.Next(1, 3) | Garbage(32)
                        : (uint)random.Next(0, 41) | Garbage(32);
                    stack[0] = (ulong)random.NextInt64();
                    stack[1] = (ulong)random.NextInt64();
                    break;
                case AgcBuilderStub.ContextState:
                    registers[1] = (uint)random.Next(6) | Garbage(32);
                    break;
            }

            var nullBuffer = random.Next(25) == 0;
            using var managedBlock = new Block();
            using var stubBlock = new Block();
            managedBlock.Reset(reserved, room, random.Next(1 << 30));
            for (var index = 0; index < stack.Length; index++)
            {
                *(ulong*)(managedBlock.Pointer + BuilderStackOffset + 8 + index * 8) = stack[index];
            }

            stubBlock.Reset(reserved, room, 0);
            stubBlock.CopyFrom(managedBlock);

            var context = new CpuContext(new RawMemory(managedBlock), Generation.Gen5);
            context[CpuRegister.Rdi] = nullBuffer ? 0UL : (ulong)managedBlock.Pointer;
            context[CpuRegister.Rsi] = registers[1];
            context[CpuRegister.Rdx] = registers[2];
            context[CpuRegister.Rcx] = registers[3];
            context[CpuRegister.R8] = dataPointer ? (ulong)(managedBlock.Pointer + BuilderDataOffset) : registers[4];
            context[CpuRegister.R9] = registers[5];
            context[CpuRegister.Rsp] = (ulong)(managedBlock.Pointer + BuilderStackOffset);
            managedBlock.Rebase();
            var previousScheduler = GuestThreadExecution.Scheduler;
            GuestThreadExecution.Scheduler = null;
            try
            {
                manager.Dispatch(nid, context);
            }
            finally
            {
                GuestThreadExecution.Scheduler = previousScheduler;
            }

            var exportBuilt = !nullBuffer && context[CpuRegister.Rax] != 0;
            stubBlock.Rebase();
            var pristine = stubBlock.Normalized();
            registers[0] = nullBuffer ? 0UL : (ulong)stubBlock.Pointer;
            if (dataPointer)
            {
                registers[4] = (ulong)(stubBlock.Pointer + BuilderDataOffset);
            }

            var stubRax = harness.Call(registers, stack);
            if (stubRax == Sentinel)
            {
                Assert.False(exportBuilt, $"{nid}: the stub declined (room={room} reserved={reserved}) where the export built the packet");
                Assert.Equal(pristine, stubBlock.Normalized());
                continue;
            }

            stubRan++;
            Assert.True(exportBuilt, $"{nid}: the stub built a packet where the export refused (room={room} reserved={reserved})");
            Assert.Equal(context[CpuRegister.Rax] - (ulong)managedBlock.Pointer, stubRax - (ulong)stubBlock.Pointer);
            Assert.Equal(managedBlock.Normalized(), stubBlock.Normalized());
        }

        Assert.True(stubRan > 100, $"{nid}: the stub took the fast path only {stubRan} times");
    }

    // sceAgcDcbDrawIndexIndirect / sceAgcDcbDrawIndirect: rdx is a draw modifier whose slots the stub decodes.
    private const string IndexIndirectNid = "t1vNu082-jM";
    private const string DrawIndirectNid = "1q1titRBL6o";

    // A draw modifier that covers every branch of the slot decode on purpose: stages 3 and 5 against
    // the others, each of bits 0, 1 and 2, bit 8 (the initiator) and bit 32 (which clears it), with
    // random fields and high bits.
    private static ulong DrawModifier(System.Random random)
    {
        var low = (uint)random.NextInt64(0, 1L << 32);
        var stage = random.Next(4) switch { 0 => 3u, 1 => 5u, _ => (uint)random.Next(8) };
        low = (low & 0x1FFF_FFF8u) | (stage << 29) | (uint)random.Next(8);
        var high = random.Next(4) switch
        {
            0 => 0u,
            1 => 1u,
            2 => (uint)random.NextInt64(0, 1L << 32) & ~1u,
            _ => (uint)random.NextInt64(0, 1L << 32),
        };
        return ((ulong)high << 32) | low;
    }

    [Theory]
    [MemberData(nameof(Nids))]
    public void TheStubWritesWhatTheExportWritesAndDeclinesWhereTheExportWouldCallBack(string nid)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        Assert.True(AgcExports.TryGetPacketStubSpec(nid, out var spec));
        using var harness = new StubHarness(spec);
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        var random = new System.Random(unchecked(StableSeed(nid) ^ 0x5A17));
        var interesting = new ulong[]
        {
            0, 1, 2, 3, 7, 0x28, 0x40, 0xA038, 0xFFFF, 0x1_0000, 0xFFFF_FFFC, 0xFFFF_FFFF, 0x1_0000_0000, 0x1_0000_0001, 0x2_6000_0A08,
            0x7FFF_FFFF_FFFF_FFFF, 0xFFFF_FFFF_FFFF_FFFF, 0x8000_0000_0000_0000, 0xDEAD_BEEF_CAFE_F00D,
        };
        ulong Pick() => random.Next(3) == 0 ? (ulong)random.NextInt64() | ((ulong)random.Next(2) << 63) : interesting[random.Next(interesting.Length)];

        var packetBytes = (int)spec.SizeDwords * 4;
        var stubRan = 0;
        for (var iteration = 0; iteration < 600; iteration++)
        {
            var reserved = (uint)random.Next(3) * 3;
            // Room: exactly the packet and the reserve, one dword short, one dword over, plenty, none, or an inverted buffer.
            var room = random.Next(6) switch
            {
                0 => packetBytes + (int)reserved * 4,
                1 => packetBytes + (int)reserved * 4 - 4,
                2 => packetBytes + (int)reserved * 4 + 4,
                3 => 0x700,
                4 => 0,
                _ => -64,
            };
            var arguments = new[] { Pick(), Pick(), Pick(), Pick() };
            if (nid is IndexIndirectNid or DrawIndirectNid && random.Next(4) != 0)
            {
                arguments[1] = DrawModifier(random);
            }
            var nullBuffer = random.Next(25) == 0;

            using var managedBlock = new Block();
            using var stubBlock = new Block();
            foreach (var block in new[] { managedBlock, stubBlock })
            {
                block.Reset(reserved, room, random.Next(1 << 30));
            }

            // Both blocks start byte for byte alike (Reset is seeded the same way).
            stubBlock.CopyFrom(managedBlock);

            var buffer = nullBuffer ? 0UL : (ulong)managedBlock.Pointer;
            var context = new CpuContext(new RawMemory(managedBlock), Generation.Gen5);
            context[CpuRegister.Rdi] = buffer;
            context[CpuRegister.Rsi] = arguments[0];
            context[CpuRegister.Rdx] = arguments[1];
            context[CpuRegister.Rcx] = arguments[2];
            context[CpuRegister.R8] = arguments[3];
            // The block's cursor words are absolute addresses: rebase them for each block.
            managedBlock.Rebase();
            var previousScheduler = GuestThreadExecution.Scheduler;
            GuestThreadExecution.Scheduler = null;
            try
            {
                manager.Dispatch(nid, context);
            }
            finally
            {
                GuestThreadExecution.Scheduler = previousScheduler;
            }

            var exportBuilt = !nullBuffer && context[CpuRegister.Rax] != 0;

            stubBlock.Rebase();
            var pristine = stubBlock.Normalized();
            var stubRax = harness.Call(nullBuffer ? 0UL : (ulong)stubBlock.Pointer, arguments[0], arguments[1], arguments[2], arguments[3]);
            if (stubRax == Sentinel)
            {
                Assert.False(
                    exportBuilt,
                    $"{nid}: the stub declined with room (room={room} reserved={reserved}) where the export built the packet");
                Assert.Equal(pristine, stubBlock.Normalized());
                harness.Capture.AssertDeclinedWith(nullBuffer ? 0UL : (ulong)stubBlock.Pointer, arguments[0], arguments[1], arguments[2], arguments[3]);
                continue;
            }

            stubRan++;
            harness.Capture.AssertAnsweredKeepingCalleeSaved();
            Assert.True(exportBuilt, $"{nid}: the stub built a packet where the export had to call back (room={room} reserved={reserved})");
            Assert.False(nullBuffer, nid + ": the stub accepted a null buffer");
            Assert.Equal(context[CpuRegister.Rax] - (ulong)managedBlock.Pointer, stubRax - (ulong)stubBlock.Pointer);
            Assert.Equal(managedBlock.Normalized(), stubBlock.Normalized());
        }

        Assert.True(stubRan > 100, $"{nid}: the stub took the fast path only {stubRan} times");
    }

    [Theory]
    [InlineData("HV4j+E0MBHE", 2000)]
    [InlineData("dbOlWdppb4o", 1500)]
    public void TheInterpolantMappingStubWritesTheTableTheExportWrites(string nid, int fastRuns)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        const int Table = 0x100;
        const int PixelHeader = 0x300;
        const int GeometryHeader = 0x380;
        const int Inputs = 0x400;
        const int Outputs = 0x500;
        Assert.True(DirectExecutionBackend.IsAgcStubImport(nid));
        Assert.True(DirectExecutionBackend.EmitGuestAgcStub(nid, 0x10000).Count <= DirectExecutionBackend.GuestStubAllocationSize);
        using var harness = new GuestStubTests.GuestStubHarness(fallback => DirectExecutionBackend.EmitGuestAgcStub(nid, fallback));
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        var random = new System.Random(0x1E7A);
        var stubRan = 0;
        for (var iteration = 0; iteration < 3000; iteration++)
        {
            var inputCount = random.Next(4) == 0 ? (uint)random.Next(0, 3) : (uint)random.Next(1, 41);
            var outputCount = (ushort)random.Next(0, 64);
            var pixel = random.Next(12) != 0;
            var geometry = random.Next(12) != 0;
            var inputsNull = random.Next(12) == 0;
            var outputsNull = random.Next(12) == 0;
            uint Word() => ((uint)random.Next() << 8 & 0xFFFF_FF00u) | (uint)random.Next(0, 24);
            using var managedBlock = new Block();
            using var stubBlock = new Block();
            managedBlock.Reset(0, 0, random.Next(1 << 30));
            stubBlock.Reset(0, 0, 0);
            stubBlock.CopyFrom(managedBlock);
            for (var index = 0; index < 48; index++)
            {
                var inputWord = Word();
                var outputWord = Word();
                foreach (var block in new[] { managedBlock, stubBlock })
                {
                    *(uint*)(block.Pointer + Inputs + index * 4) = inputWord;
                    *(uint*)(block.Pointer + Outputs + index * 4) = outputWord;
                }
            }

            foreach (var block in new[] { managedBlock, stubBlock })
            {
                *(ulong*)(block.Pointer + PixelHeader + AgcExports.InterpolantStubInputsOffset) = inputsNull ? 0 : (ulong)(block.Pointer + Inputs);
                *(uint*)(block.Pointer + PixelHeader + AgcExports.InterpolantStubInputCountOffset) = inputCount;
                *(ulong*)(block.Pointer + GeometryHeader + AgcExports.InterpolantStubOutputsOffset) = outputsNull ? 0 : (ulong)(block.Pointer + Outputs);
                *(ushort*)(block.Pointer + GeometryHeader + AgcExports.InterpolantStubOutputCountOffset) = Math.Min(outputCount, (ushort)48);
            }

            var context = new CpuContext(new RawMemory(managedBlock), Generation.Gen5);
            context[CpuRegister.Rdi] = (ulong)(managedBlock.Pointer + Table);
            context[CpuRegister.Rsi] = geometry ? (ulong)(managedBlock.Pointer + GeometryHeader) : 0;
            context[CpuRegister.Rdx] = pixel ? (ulong)(managedBlock.Pointer + PixelHeader) : 0;
            manager.Dispatch(nid, context);
            var managedResult = context[CpuRegister.Rax];
            var pristine = new ReadOnlySpan<byte>(stubBlock.Pointer, BlockBytes).ToArray();
            var stubResult = harness.Call(
                (ulong)(stubBlock.Pointer + Table),
                geometry ? (ulong)(stubBlock.Pointer + GeometryHeader) : 0,
                pixel ? (ulong)(stubBlock.Pointer + PixelHeader) : 0,
                0,
                0);
            var stubBytes = new ReadOnlySpan<byte>(stubBlock.Pointer, BlockBytes).ToArray();
            if (stubResult == Sentinel)
            {
                Assert.NotEqual(0UL, managedResult);
                Assert.Equal(pristine, stubBytes);
                continue;
            }

            stubRan++;
            Assert.Equal(0UL, managedResult);
            Assert.Equal(0UL, stubResult);
            Assert.Equal(
                new ReadOnlySpan<byte>(managedBlock.Pointer + Table, 256).ToArray(),
                new ReadOnlySpan<byte>(stubBlock.Pointer + Table, 256).ToArray());
            Assert.Equal(pristine.AsSpan(0, Table).ToArray(), stubBytes.AsSpan(0, Table).ToArray());
            Assert.Equal(pristine.AsSpan(Table + 256).ToArray(), stubBytes.AsSpan(Table + 256).ToArray());
        }

        Assert.True(stubRan > fastRuns, $"the stub took the fast path only {stubRan} times");
    }

    private const int ValuesOffset = 0xC00;

    public static IEnumerable<object[]> VariableNids() =>
        new[] { "n2fD4A+pb+g", "UZbQjYAwwXM" }.Select(nid => new object[] { nid });

    [Theory]
    [MemberData(nameof(VariableNids))]
    public void TheVariableLengthStubWritesWhatTheExportWritesAndLeavesTheBufferAloneWhenItDeclines(string nid)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        Assert.True(AgcExports.TryGetVariablePacketStub(nid, out var kind));
        var isRange = kind == AgcVariablePacketStub.ShRegisterRange;
        using var harness = new StubHarness(kind);
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        var random = new System.Random(unchecked(StableSeed(nid) ^ 0x77A1));
        // The range builder writes the low 16 bits of any register offset: past 0x3FF and with high bits set too.
        var rangeOffsets = new ulong[] { 0, 1, 0x3FF, 0x400, 0xFFFF, 0x1_0000, 0x1_0001, 0x7FFF_FFFF, 0xFFFF_FFFF, 0x1_0000_0000, 0xDEAD_BEEF_0000_0123 };
        var stubRan = 0;
        var nullSourceRan = 0;
        var highOffsetRan = 0;
        var overlapRan = 0;
        var multiRunRan = 0;
        for (var iteration = 0; iteration < 1500; iteration++)
        {
            var reserved = (uint)random.Next(3) * 3;
            // A null source (the range builder then reserves the payload for the caller) now and
            // then, with counts up to the packet's limit and past it: nothing is copied then, so the
            // buffer's room may run far past the block.
            var valuesNull = random.Next(isRange ? 4 : 40) == 0;
            var count = valuesNull && isRange && random.Next(2) == 0
                ? random.Next(6) switch
                {
                    0 => 0x3FFF,
                    1 => 0x4000,
                    2 => 0x3FFE,
                    3 => 65,
                    _ => random.Next(1, 0x4001),
                }
                : random.Next(12) switch
                {
                    0 => 0,
                    1 => 1,
                    2 => 65,
                    3 => 64,
                    4 => 33,
                    5 => 32,
                    _ => random.Next(1, 20),
                };
            var packetDwords = (isRange ? 4 : 2) + count;
            var room = random.Next(6) switch
            {
                0 => packetDwords * 4 + (int)reserved * 4,
                1 => packetDwords * 4 + (int)reserved * 4 - 4,
                2 => packetDwords * 4 + (int)reserved * 4 + 4,
                3 => 0x700,
                4 => 0,
                _ => -64,
            };
            var nullBuffer = random.Next(30) == 0;

            using var managedBlock = new Block();
            using var stubBlock = new Block();
            managedBlock.Reset(reserved, room, random.Next(1 << 30));

            // The source: the block's tail (clear of the packet area) or, now and then, inside the packet area.
            var valuesInside = random.Next(8) == 0;
            var sourceOffset = valuesInside ? PacketOffset + 4 * random.Next(0, 24) : ValuesOffset;
            var firstOffset = random.Next(6) switch
            {
                0 => 0u,
                1 => 0x3FFu,
                2 => 0x400u,
                3 => 0xFFFF_FFF0u,
                _ => (uint)random.Next(1, 0x3F0),
            };
            var consecutive = random.Next(4) != 0;
            if (!isRange)
            {
                var source = (uint*)(managedBlock.Pointer + ValuesOffset);
                for (var index = 0; index < 64; index++)
                {
                    source[index * 2] = consecutive ? unchecked(firstOffset + (uint)index) : (uint)random.Next(0, 0x400);
                    source[index * 2 + 1] = (uint)random.NextInt64();
                }

                if (consecutive && random.Next(5) == 0 && count > 1)
                {
                    source[2 * random.Next(1, count)] += 1;
                }
            }

            // What the builder writes: the marker and the range, or one packet per run of the table in its order.
            var writtenDwords = packetDwords;
            var runs = 1;
            if (!isRange && !valuesNull)
            {
                var table = (uint*)(managedBlock.Pointer + sourceOffset);
                runs = count == 0 ? 0 : 1;
                for (var index = 1; index < count; index++)
                {
                    runs += table[index * 2] == unchecked(table[(index - 1) * 2] + 1) ? 0 : 1;
                }

                writtenDwords = count + 2 * runs;
            }

            stubBlock.CopyFrom(managedBlock);
            managedBlock.Rebase();
            stubBlock.Rebase();
            var pristine = stubBlock.Normalized();

            ulong Source(Block block) => valuesNull ? 0UL : (ulong)(block.Pointer + sourceOffset);
            var offsetArgument = isRange
                ? random.Next(3) switch
                {
                    0 => rangeOffsets[random.Next(rangeOffsets.Length)],
                    1 => (ulong)random.NextInt64() | ((ulong)random.Next(2) << 63),
                    _ => (ulong)random.Next(1, 0x3FF),
                }
                : 0UL;
            var buffer = nullBuffer ? 0UL : (ulong)managedBlock.Pointer;
            var context = new CpuContext(new RawMemory(managedBlock), Generation.Gen5);
            context[CpuRegister.Rdi] = buffer;
            if (isRange)
            {
                context[CpuRegister.Rsi] = offsetArgument;
                context[CpuRegister.Rdx] = Source(managedBlock);
                context[CpuRegister.Rcx] = (ulong)count;
            }
            else
            {
                context[CpuRegister.Rsi] = Source(managedBlock);
                context[CpuRegister.Rdx] = (ulong)count;
            }

            var previousScheduler = GuestThreadExecution.Scheduler;
            GuestThreadExecution.Scheduler = null;
            try
            {
                manager.Dispatch(nid, context);
            }
            finally
            {
                GuestThreadExecution.Scheduler = previousScheduler;
            }

            var exportBuilt = !nullBuffer && context[CpuRegister.Rax] != 0;

            var stubSource = valuesNull ? 0UL : (ulong)(stubBlock.Pointer + sourceOffset);
            var stubRax = isRange
                ? harness.Call(nullBuffer ? 0UL : (ulong)stubBlock.Pointer, offsetArgument, stubSource, (ulong)count, 0)
                : harness.Call(nullBuffer ? 0UL : (ulong)stubBlock.Pointer, stubSource, (ulong)count, 0, 0);

            // The stub's cases: a buffer with room for everything the builder writes and its reserve, a count in the
            // stub's range (for the range builder, any offset and a source anywhere in the block, the packet area too).
            var available = unchecked((uint)((long)room / 4));
            var native = !nullBuffer && count >= 1 && (ulong)available >= (ulong)reserved + (ulong)writtenDwords &&
                (isRange
                    ? count <= (valuesNull ? AgcExports.RangeStubMaxReservedValues : AgcExports.RangeStubMaxValues)
                    : !valuesNull && count <= AgcExports.ShRegistersStubMaxRegisters);
            if (stubRax == Sentinel)
            {
                // A decline never touches the buffer; the export then runs.
                Assert.Equal(pristine, stubBlock.Normalized());
                Assert.False(
                    native,
                    $"{nid}: the stub declined a call it covers (count={count} runs={runs} room={room} reserved={reserved} " +
                    $"offset=0x{offsetArgument:X} null={valuesNull} inside={valuesInside})");
                var stubBuffer = nullBuffer ? 0UL : (ulong)stubBlock.Pointer;
                if (isRange)
                {
                    harness.Capture.AssertDeclinedWith(stubBuffer, offsetArgument, stubSource, (ulong)count);
                }
                else
                {
                    harness.Capture.AssertDeclinedWith(stubBuffer, stubSource, (ulong)count, 0);
                }

                continue;
            }

            stubRan++;
            harness.Capture.AssertAnsweredKeepingCalleeSaved();
            nullSourceRan += valuesNull ? 1 : 0;
            highOffsetRan += isRange && offsetArgument is 0 or > 0x3FF ? 1 : 0;
            overlapRan += valuesInside && !valuesNull ? 1 : 0;
            multiRunRan += !isRange && runs > 1 ? 1 : 0;
            Assert.True(native, $"{nid}: the stub built where it must decline (count={count} room={room} reserved={reserved})");
            Assert.True(exportBuilt, $"{nid}: the stub built a packet where the export had to call back");
            Assert.False(nullBuffer, nid + ": the stub accepted a null buffer");
            Assert.False(valuesNull && !isRange, nid + ": the stub accepted null pairs");
            Assert.Equal(context[CpuRegister.Rax] - (ulong)managedBlock.Pointer, stubRax - (ulong)stubBlock.Pointer);
            Assert.Equal(managedBlock.Normalized(), stubBlock.Normalized());
        }

        Assert.True(stubRan > 150, $"{nid}: the stub took the fast path only {stubRan} times");
        Assert.True(!isRange || nullSourceRan > 40, $"{nid}: the stub reserved a null-source payload only {nullSourceRan} times");
        Assert.True(!isRange || highOffsetRan > 100, $"{nid}: the stub wrote an offset outside 1..0x3FF only {highOffsetRan} times");
        Assert.True(overlapRan > 20, $"{nid}: the stub read a source inside the packet area only {overlapRan} times");
        Assert.True(isRange || multiRunRan > 100, $"{nid}: the stub wrote several runs only {multiRunRan} times");
    }

    // The range builder writes the low 16 bits of the register offset, whatever the offset: the stub writes the same
    // packet for every one of them, with and without a source, from apart and from inside the packet area.
    [Fact]
    public void TheRangeStubWritesEveryRegisterOffsetAsTheExportDoes()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        const string RangeNid = "n2fD4A+pb+g";
        const int Values = 5;
        Assert.True(AgcExports.TryGetVariablePacketStub(RangeNid, out var kind));
        using var harness = new StubHarness(kind);
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        foreach (var offset in new ulong[] { 0, 1, 0x3FF, 0x400, 0xFFFF, 0x1_0000, 0x1_2345, 0xFFFF_FFFF, 0xDEAD_BEEF_0000_0123 })
        {
            foreach (var sourceOffset in new int?[] { ValuesOffset, PacketOffset + 8, PacketOffset + 20, null })
            {
                using var managedBlock = new Block();
                using var stubBlock = new Block();
                managedBlock.Reset(0, 0x700, unchecked((int)offset) ^ (sourceOffset ?? 1));
                stubBlock.CopyFrom(managedBlock);
                managedBlock.Rebase();
                stubBlock.Rebase();
                ulong Source(Block block) => sourceOffset is { } at ? (ulong)(block.Pointer + at) : 0UL;
                var context = new CpuContext(new RawMemory(managedBlock), Generation.Gen5);
                context[CpuRegister.Rdi] = (ulong)managedBlock.Pointer;
                context[CpuRegister.Rsi] = offset;
                context[CpuRegister.Rdx] = Source(managedBlock);
                context[CpuRegister.Rcx] = Values;
                var previousScheduler = GuestThreadExecution.Scheduler;
                GuestThreadExecution.Scheduler = null;
                try
                {
                    manager.Dispatch(RangeNid, context);
                }
                finally
                {
                    GuestThreadExecution.Scheduler = previousScheduler;
                }

                var stubRax = harness.Call((ulong)stubBlock.Pointer, offset, Source(stubBlock), Values, 0);
                Assert.True(stubRax != Sentinel, $"declined offset 0x{offset:X} (source {sourceOffset})");
                harness.Capture.AssertAnsweredKeepingCalleeSaved();
                Assert.Equal(context[CpuRegister.Rax] - (ulong)managedBlock.Pointer, stubRax - (ulong)stubBlock.Pointer);
                Assert.Equal(managedBlock.Normalized(), stubBlock.Normalized());
                Assert.Equal((uint)offset & 0xFFFFu, *(uint*)(stubBlock.Pointer + PacketOffset + 12));
            }
        }
    }

    // A source that starts or ends outside the user range is the export's, which fails the read and answers a null
    // packet. The stub declines before it moves the cursor or writes, also where the source's end wraps past 2^64
    // back into range (2^64 - 1 with one value ends at 2).
    [Fact]
    public void TheRangeStubLeavesASourceOutsideTheUserRangeToTheExport()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        const string RangeNid = "n2fD4A+pb+g";
        const ulong Offset = 0x40;
        Assert.True(AgcExports.TryGetVariablePacketStub(RangeNid, out var kind));
        using var harness = new StubHarness(kind);
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        var sources = new (ulong Source, ulong Count)[]
        {
            (ulong.MaxValue, 1),
            (ulong.MaxValue - 2, 1),
            (0xFFFF_FFFF_FFFF_FFF4, 4),
            (0x8000_0000_0000, 1),
            (0x7FFF_FFFF_FFFC, 2),
            (0xFFFF, 1),
        };
        foreach (var (source, count) in sources)
        {
            using var managedBlock = new Block();
            using var stubBlock = new Block();
            managedBlock.Reset(0, 0x700, 11);
            stubBlock.CopyFrom(managedBlock);
            managedBlock.Rebase();
            stubBlock.Rebase();
            var pristine = stubBlock.Normalized();
            var context = new CpuContext(new RawMemory(managedBlock), Generation.Gen5);
            context[CpuRegister.Rdi] = (ulong)managedBlock.Pointer;
            context[CpuRegister.Rsi] = Offset;
            context[CpuRegister.Rdx] = source;
            context[CpuRegister.Rcx] = count;
            var previousScheduler = GuestThreadExecution.Scheduler;
            GuestThreadExecution.Scheduler = null;
            try
            {
                manager.Dispatch(RangeNid, context);
            }
            finally
            {
                GuestThreadExecution.Scheduler = previousScheduler;
            }

            Assert.Equal(0UL, context[CpuRegister.Rax]);
            var stubRax = harness.Call((ulong)stubBlock.Pointer, Offset, source, count, 0);
            Assert.True(stubRax == Sentinel, $"the stub took source 0x{source:X} with {count} values");
            Assert.Equal(pristine, stubBlock.Normalized());
            harness.Capture.AssertDeclinedWith((ulong)stubBlock.Pointer, Offset, source, count);
        }
    }

    public static IEnumerable<object[]> PatchNids() =>
        new[]
        {
            "vcmNN+AAXnY", "Qrj4c+61z4A", "6lNcCp+fxi4", "whb1RL7K4Ss", "nCUgItdN2ms", "fRG-JOH5+sI", "d-6uF9sZDIU", "z2duB-hHQSM", "vRoArM9zaIk",
        }.Select(nid => new object[] { nid });

    private const int PatchRegionBytes = 0x2000;

    [Theory]
    [MemberData(nameof(PatchNids))]
    public void ThePatchStubPatchesWhatTheExportPatchesAndDeclinesEverythingElse(string nid)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        Assert.True(AgcExports.TryGetRegIndirectPatchStub(nid, out var spec));
        using var harness = new StubHarness(spec);
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        var random = new System.Random(unchecked(StableSeed(nid) ^ 0x9A7C));
        var managedRegion = (byte*)NativeMemory.AlignedAlloc(PatchRegionBytes, 0x1000);
        var stubRegion = (byte*)NativeMemory.AlignedAlloc(PatchRegionBytes, 0x1000);
        try
        {
            var opcode = (spec.Header >> 8) & 0xFFu;
            var legacyRegister = opcode switch { 0x9Fu => 0x12u, 0x63u => 0x11u, _ => 0x13u };
            uint Header(uint dwords, uint op, uint register) => 0xC000_0000u | ((dwords - 2) << 16) | (op << 8) | (register << 2);
            var headers = new Func<uint>[]
            {
                // The space's packet, with the bits the export ignores (type, shader type, predicate, sub-register) varied.
                () => spec.Header,
                () => spec.Header,
                () => spec.Header ^ ((uint)random.Next(4) << 30) ^ (uint)random.Next(256),
                // Another space's packet, the legacy NOP layout, a wrong length, anything.
                () => Header(5, opcode == 0x9Fu ? 0x63u : 0x9Fu, 0),
                () => Header(5, 0x64u, 0) == spec.Header ? Header(5, 0x63u, 0) : Header(5, 0x64u, 0),
                () => Header(4, 0x10u, legacyRegister),
                () => Header((uint)random.Next(2, 9) | 1u, opcode, 0) is var h && h == spec.Header ? h + 0x2_0000u : h,
                () => (uint)random.NextInt64(),
            };
            var interesting = new ulong[]
            {
                0, 1, 2, 3, 4, 0x3FFF, 0x4000, 0x4001, 0x7FFF, 0xFFFF_FFFC, 0xFFFF_FFFF, 0x1_0000_0000, 0x1_0000_0003, 0x2_3456_789C,
                0x7FFF_FFFF_FFFF_FFFF, 0x8000_0000_0000_0000, 0xFFFF_FFFF_FFFF_FFFF,
            };
            var stubRan = 0;
            for (var iteration = 0; iteration < 2000; iteration++)
            {
                // Where the packet sits: inside a page, flush against its end, one to sixteen bytes over it,
                // against the region's end (header readable, the rest not), unaligned, or a pointer the stub
                // must not touch at all.
                ulong? specialPointer = null;
                var offset = random.Next(10) switch
                {
                    0 => 0x1000 - 20,
                    1 => 0x1000 - 20 + random.Next(1, 17),
                    2 => PatchRegionBytes - 4 * random.Next(1, 5),
                    3 => random.Next(0x10, 0x1F00),
                    _ => 4 * random.Next(4, 0x7C0),
                };
                if (random.Next(12) == 0)
                {
                    specialPointer = random.Next(4) switch
                    {
                        0 => 0UL,
                        1 => (ulong)random.Next(1, 0x10000),
                        2 => 0x8000_0000_0000UL + (ulong)random.Next(0, 0x1000),
                        _ => 0xFFFF_8000_0000_0000UL | (ulong)random.NextInt64(0, 0x7FFF_FFFF_FFFF),
                    };
                }

                var header = headers[random.Next(headers.Length)]();
                var argument = random.Next(3) == 0 ? (ulong)random.NextInt64() | ((ulong)random.Next(2) << 63) : interesting[random.Next(interesting.Length)];
                var seed = random.Next();
                var fill = new System.Random(seed);
                for (var index = 0; index < PatchRegionBytes; index++)
                {
                    managedRegion[index] = (byte)fill.Next(256);
                }

                if (offset + 4 <= PatchRegionBytes)
                {
                    *(uint*)(managedRegion + offset) = header;
                }

                // The count field now and then at the edges of its 14 bits.
                if (offset + 20 <= PatchRegionBytes && random.Next(3) == 0)
                {
                    *(uint*)(managedRegion + offset + 16) = random.Next(3) switch { 0 => 0x3FFFu, 1 => 0xFFFF_C000u, _ => 0xFFFF_FFFFu };
                }

                Buffer.MemoryCopy(managedRegion, stubRegion, PatchRegionBytes, PatchRegionBytes);
                var pristine = new ReadOnlySpan<byte>(stubRegion, PatchRegionBytes).ToArray();

                var context = new CpuContext(new RegionMemory(managedRegion, PatchRegionBytes), Generation.Gen5);
                context[CpuRegister.Rdi] = specialPointer ?? (ulong)(managedRegion + offset);
                context[CpuRegister.Rsi] = argument;
                Assert.True(manager.TryDispatch(nid, context, out var managedResult));

                var stubPacket = specialPointer ?? (ulong)(stubRegion + offset);
                var stubRax = harness.Call(stubPacket, argument, 0, 0, 0);
                var fastCase = specialPointer is null &&
                    (offset & 0xFFF) <= 0x1000 - 20 &&
                    (header & AgcExports.RegIndirectPatchHeaderMask) == (spec.Header & AgcExports.RegIndirectPatchHeaderMask) &&
                    !(spec.Kind == AgcRegIndirectPatchStub.SetAddress && argument == 0);
                if (stubRax == (Sentinel ^ stubPacket ^ argument))
                {
                    // Declined with RDI and RSI intact (the fallback answers from them) and nothing written.
                    Assert.False(fastCase, $"{nid}: the stub declined a patch the export makes (offset=0x{offset:X} header=0x{header:X8} arg=0x{argument:X})");
                    Assert.Equal(pristine, new ReadOnlySpan<byte>(stubRegion, PatchRegionBytes).ToArray());
                    harness.Capture.AssertDeclinedWith(stubPacket, argument, 0, 0);
                    continue;
                }

                stubRan++;
                harness.Capture.AssertAnsweredKeepingCalleeSaved();
                Assert.True(fastCase, $"{nid}: the stub patched where the export declines (offset=0x{offset:X} header=0x{header:X8} arg=0x{argument:X} result={managedResult})");
                Assert.Equal(OrbisGen2Result.ORBIS_GEN2_OK, managedResult);
                Assert.Equal(context[CpuRegister.Rax], stubRax);
                Assert.Equal(
                    new ReadOnlySpan<byte>(managedRegion, PatchRegionBytes).ToArray(),
                    new ReadOnlySpan<byte>(stubRegion, PatchRegionBytes).ToArray());
            }

            Assert.True(stubRan > 400, $"{nid}: the stub took the fast path only {stubRan} times");
        }
        finally
        {
            NativeMemory.AlignedFree(managedRegion);
            NativeMemory.AlignedFree(stubRegion);
        }
    }

    private const string PayloadAddressNid = "V++UgBtQhn0";

    // The stub's null-source count limit is the export's packet limit.
    [Fact]
    public void TheNullSourceRangeLimitIsTheExportsPacketLimit()
    {
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        foreach (var (count, valid) in new[] { (AgcExports.RangeStubMaxReservedValues, true), (AgcExports.RangeStubMaxReservedValues + 1, false) })
        {
            var context = new CpuContext(new RegionMemory(null, 0), Generation.Gen5);
            context[CpuRegister.Rdi] = (ulong)count;
            Assert.True(manager.TryDispatch("bxGoVxpdSPQ", context, out _));   // sceAgcCbSetShRegisterRangeDirectGetSize
            Assert.Equal(valid, context[CpuRegister.Rax] != 0);
        }
    }

    [Fact]
    public void ThePayloadAddressStubAnswersWhatTheExportAnswersAndDeclinesEverythingElse()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        using var harness = new StubHarness(fallback => DirectExecutionBackend.EmitGuestAgcPayloadAddressStub(fallback), echoArguments: true);
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        var random = new System.Random(unchecked(StableSeed(PayloadAddressNid) ^ 0x4A11));
        var managedRegion = (byte*)NativeMemory.AlignedAlloc(PatchRegionBytes, 0x1000);
        var stubRegion = (byte*)NativeMemory.AlignedAlloc(PatchRegionBytes, 0x1000);
        try
        {
            var stubRan = 0;
            var ranByType = new int[3];
            for (var iteration = 0; iteration < 3000; iteration++)
            {
                // Where the answer and the packet sit: inside a page, flush against its end, a few
                // bytes over it, or a pointer the stub must not touch at all.
                int Offset(int size) => random.Next(8) switch
                {
                    0 => 0x1000 - size,
                    1 => 0x1000 - size + random.Next(1, 8),
                    2 => 0x2000 - size,
                    _ => random.Next(0, 0x2000 - size),
                };

                ulong? Special() => random.Next(14) != 0 ? null : random.Next(4) switch
                {
                    0 => 0UL,
                    1 => (ulong)random.Next(1, 0x10000),
                    2 => 0x8000_0000_0000UL + (ulong)random.Next(0, 0x1000),
                    _ => 0xFFFF_8000_0000_0000UL | (ulong)random.NextInt64(0, 0x7FFF_FFFF_FFFF),
                };

                var outOffset = Offset(8);
                var packetOffset = Offset(4);
                // The answer and the header must not overlap, or the order of the read and the write shows.
                if (Math.Abs(outOffset - packetOffset) < 8)
                {
                    continue;
                }

                var outSpecial = Special();
                var packetSpecial = Special();
                // Type: 0 (also with high bits that the export's int conversion drops), 1, or anything.
                var type = random.Next(6) switch
                {
                    0 or 1 => 0UL,
                    2 => 0x1_0000_0000UL * (ulong)random.Next(1, 1 << 30),
                    3 => 1UL,
                    _ => (ulong)random.NextInt64() | ((ulong)random.Next(2) << 63),
                };
                var header = random.Next(4) switch
                {
                    0 => 0xC000_0000u | AgcExports.PayloadAddressCountMask | (uint)random.Next(0x10000),
                    1 => AgcExports.PayloadAddressCountMask,
                    2 => 0xC000_0000u | ((uint)random.Next(0x3FFF) << 16) | (uint)random.Next(0x10000),
                    _ => (uint)random.NextInt64(0, 1L << 32),
                };

                var fill = new System.Random(random.Next());
                for (var index = 0; index < PatchRegionBytes; index++)
                {
                    managedRegion[index] = (byte)fill.Next(256);
                }

                *(uint*)(managedRegion + packetOffset) = header;
                Buffer.MemoryCopy(managedRegion, stubRegion, PatchRegionBytes, PatchRegionBytes);
                var pristine = new ReadOnlySpan<byte>(stubRegion, PatchRegionBytes).ToArray();

                var context = new CpuContext(new RegionMemory(managedRegion, PatchRegionBytes), Generation.Gen5);
                context[CpuRegister.Rdi] = outSpecial ?? (ulong)(managedRegion + outOffset);
                context[CpuRegister.Rsi] = packetSpecial ?? (ulong)(managedRegion + packetOffset);
                context[CpuRegister.Rdx] = type;
                Assert.True(manager.TryDispatch(PayloadAddressNid, context, out var managedResult));

                var stubOut = outSpecial ?? (ulong)(stubRegion + outOffset);
                var stubPacket = packetSpecial ?? (ulong)(stubRegion + packetOffset);
                var stubRax = harness.Call(stubOut, stubPacket, type, 0, 0);
                var fastCase = outSpecial is null && packetSpecial is null &&
                    (outOffset & 0xFFF) <= 0x1000 - 8 &&
                    ((uint)type != 0 || (packetOffset & 0xFFF) <= 0x1000 - 4);
                if (stubRax == (Sentinel ^ stubOut ^ stubPacket))
                {
                    Assert.False(fastCase, $"declined an answer the export gives (out=0x{outOffset:X} packet=0x{packetOffset:X} type=0x{type:X})");
                    Assert.Equal(pristine, new ReadOnlySpan<byte>(stubRegion, PatchRegionBytes).ToArray());
                    harness.Capture.AssertDeclinedWith(stubOut, stubPacket, type, 0);
                    continue;
                }

                stubRan++;
                harness.Capture.AssertAnsweredKeepingCalleeSaved();
                ranByType[(uint)type != 0 ? 2 : (header & AgcExports.PayloadAddressCountMask) == AgcExports.PayloadAddressCountMask ? 1 : 0]++;
                Assert.True(fastCase, $"answered where the export cannot (out=0x{outOffset:X} packet=0x{packetOffset:X} type=0x{type:X} result={managedResult})");
                Assert.Equal(OrbisGen2Result.ORBIS_GEN2_OK, managedResult);
                Assert.Equal(context[CpuRegister.Rax], stubRax);
                // The answer is an address: compare it relative to its region.
                var managedAnswer = *(ulong*)(managedRegion + outOffset);
                var stubAnswer = *(ulong*)(stubRegion + outOffset);
                Assert.Equal(managedAnswer == 0 ? 0 : managedAnswer - (ulong)managedRegion, stubAnswer == 0 ? 0 : stubAnswer - (ulong)stubRegion);
                *(ulong*)(managedRegion + outOffset) = 0;
                *(ulong*)(stubRegion + outOffset) = 0;
                Assert.Equal(
                    new ReadOnlySpan<byte>(managedRegion, PatchRegionBytes).ToArray(),
                    new ReadOnlySpan<byte>(stubRegion, PatchRegionBytes).ToArray());
            }

            Assert.True(stubRan > 1000, $"the stub answered only {stubRan} times");
            Assert.All(ranByType, ran => Assert.True(ran > 100, $"answers by type (inline, full count, other): {string.Join(",", ranByType)}"));
        }
        finally
        {
            NativeMemory.AlignedFree(managedRegion);
            NativeMemory.AlignedFree(stubRegion);
        }
    }

    // FNV-1a over the NID: string.GetHashCode is randomized per process, so a failing case would not replay.
    private static int StableSeed(string nid)
    {
        var hash = 2166136261u;
        foreach (var c in nid)
        {
            hash = (hash ^ c) * 16777619u;
        }

        return unchecked((int)hash);
    }

    // A patcher stub only matches its import while the export behind the trampoline exists: without
    // it every declined call would answer NOT_FOUND where the stub patches. So the stub needs the
    // export, and both switches can turn it off; the builder stubs need neither the export check
    // nor the patch switch.
    [Fact]
    public void APatchStubIsInstalledOnlyWithItsExportAndBothSwitchesOn()
    {
        var all = new ModuleManager();
        all.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        var none = new ModuleManager();
        foreach (var nid in PatchNids().Select(row => (string)row[0]))
        {
            Assert.True(all.TryGetExport(nid, out _), nid);
            Assert.True(DirectExecutionBackend.IsAgcStubAllowed(nid, packetStubsEnabled: true, patchStubsEnabled: true, all), nid);
            Assert.False(DirectExecutionBackend.IsAgcStubAllowed(nid, packetStubsEnabled: true, patchStubsEnabled: false, all), nid);
            Assert.False(DirectExecutionBackend.IsAgcStubAllowed(nid, packetStubsEnabled: false, patchStubsEnabled: true, all), nid);
            Assert.False(DirectExecutionBackend.IsAgcStubAllowed(nid, packetStubsEnabled: true, patchStubsEnabled: true, none), nid);

            // The registry without just this export: the case of a tree that never had it.
            var allButOne = new ModuleManager();
            allButOne.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5).Where(export => export.Nid != nid).ToList());
            Assert.False(DirectExecutionBackend.IsAgcStubAllowed(nid, packetStubsEnabled: true, patchStubsEnabled: true, allButOne), nid);
        }

        foreach (var nid in Nids().Concat(VariableNids()).Select(row => (string)row[0]))
        {
            Assert.True(DirectExecutionBackend.IsAgcStubAllowed(nid, packetStubsEnabled: true, patchStubsEnabled: false, none), nid);
            Assert.False(DirectExecutionBackend.IsAgcStubAllowed(nid, packetStubsEnabled: false, patchStubsEnabled: true, all), nid);
        }

        // The payload-address stub needs its export too, and only the packet switch turns it off.
        Assert.True(DirectExecutionBackend.IsAgcStubAllowed(PayloadAddressNid, packetStubsEnabled: true, patchStubsEnabled: false, all));
        Assert.False(DirectExecutionBackend.IsAgcStubAllowed(PayloadAddressNid, packetStubsEnabled: false, patchStubsEnabled: true, all));
        Assert.False(DirectExecutionBackend.IsAgcStubAllowed(PayloadAddressNid, packetStubsEnabled: true, patchStubsEnabled: true, none));
        Assert.True(DirectExecutionBackend.IsAgcStubImport(PayloadAddressNid));

        Assert.False(DirectExecutionBackend.IsAgcStubAllowed("Ikfdt-rIqCE", packetStubsEnabled: true, patchStubsEnabled: true, all));
    }

    [Fact]
    public void EveryStubbedImportIsClassifiedAsAnAgcStub()
    {
        foreach (var nid in Nids().Concat(VariableNids()).Concat(PatchNids()).Select(row => (string)row[0]))
        {
            Assert.True(DirectExecutionBackend.IsAgcStubImport(nid), nid);
        }

        Assert.False(DirectExecutionBackend.IsAgcStubImport("Ikfdt-rIqCE"));
    }

    /// <summary>A guest "command buffer" in native memory: the buffer structure at +0, the packet area at +0x100.</summary>
    private sealed class Block : IDisposable
    {
        private readonly byte* _memory = (byte*)NativeMemory.AlignedAlloc(BlockBytes, 16);
        private uint _reserved;
        private int _room;

        public Block() => NativeMemory.Clear(_memory, BlockBytes);

        public byte* Pointer => _memory;

        public void Reset(uint reserved, int room, int seed)
        {
            NativeMemory.Clear(_memory, BlockBytes);
            var random = new System.Random(seed);
            // Garbage in the packet area, so a stub that writes too little or too much shows.
            for (var offset = PacketOffset; offset < BlockBytes; offset++)
            {
                _memory[offset] = (byte)random.Next(256);
            }

            _reserved = reserved;
            _room = room;
        }

        public void CopyFrom(Block other)
        {
            Buffer.MemoryCopy(other._memory, _memory, BlockBytes, BlockBytes);
            _reserved = other._reserved;
            _room = other._room;
        }

        // The cursor, the end and the reserve, relative to this block.
        public void Rebase()
        {
            *(ulong*)(_memory + 0x10) = (ulong)(_memory + PacketOffset);
            *(ulong*)(_memory + 0x18) = (ulong)((long)(_memory + PacketOffset) + _room);
            *(ulong*)(_memory + 0x20) = 0x1234;
            *(ulong*)(_memory + 0x28) = 0x5678;
            *(uint*)(_memory + 0x30) = _reserved;
        }

        // The block with the absolute addresses it holds made relative, so two blocks compare.
        public byte[] Normalized()
        {
            var bytes = new byte[BlockBytes];
            Marshal.Copy((nint)_memory, bytes, 0, BlockBytes);
            foreach (var field in new[] { 0x10, 0x18 })
            {
                var value = BitConverter.ToUInt64(bytes, field) - (ulong)_memory;
                BitConverter.TryWriteBytes(bytes.AsSpan(field), value);
            }

            return bytes;
        }

        public void Dispose() => NativeMemory.AlignedFree(_memory);
    }

    private sealed class RawMemory(Block block) : ICpuMemory
    {
        public bool TryRead(ulong virtualAddress, Span<byte> destination)
        {
            var offset = virtualAddress - (ulong)block.Pointer;
            if (offset > BlockBytes || (ulong)destination.Length > BlockBytes - offset)
            {
                return false;
            }

            new ReadOnlySpan<byte>(block.Pointer + offset, destination.Length).CopyTo(destination);
            return true;
        }

        public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source)
        {
            var offset = virtualAddress - (ulong)block.Pointer;
            if (offset > BlockBytes || (ulong)source.Length > BlockBytes - offset)
            {
                return false;
            }

            source.CopyTo(new Span<byte>(block.Pointer + offset, source.Length));
            return true;
        }
    }

    /// <summary>Guest memory that is exactly [pointer, pointer + length) of native memory.</summary>
    private sealed class RegionMemory(byte* pointer, int length) : ICpuMemory
    {
        public bool TryRead(ulong virtualAddress, Span<byte> destination)
        {
            var offset = virtualAddress - (ulong)pointer;
            if (offset > (ulong)length || (ulong)destination.Length > (ulong)length - offset)
            {
                return false;
            }

            new ReadOnlySpan<byte>(pointer + offset, destination.Length).CopyTo(destination);
            return true;
        }

        public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source)
        {
            var offset = virtualAddress - (ulong)pointer;
            if (offset > (ulong)length || (ulong)source.Length > (ulong)length - offset)
            {
                return false;
            }

            source.CopyTo(new Span<byte>(pointer + offset, source.Length));
            return true;
        }
    }

    private sealed class StubHarness : IDisposable
    {
        private const int FallbackOffset = 0x100;
        private const int StubOffset = 0x200;
        private const int AdapterOffset = 0x600;
        private readonly byte* _page;
        private readonly delegate* unmanaged<ulong, ulong, ulong, ulong, ulong, ulong> _entry;

        public StubHarness(AgcPacketStubSpec spec)
            : this(spec, null)
        {
        }

        public StubHarness(AgcVariablePacketStub kind)
            : this(null, kind)
        {
        }

        // The patch stubs' fallback answers sentinel ^ rdi ^ rsi, so a decline shows its arguments arrived intact.
        public StubHarness(AgcRegIndirectPatchStubSpec spec)
            : this(fallback => DirectExecutionBackend.EmitGuestAgcRegIndirectPatchStub(spec, fallback), echoArguments: true)
        {
        }

        private StubHarness(AgcPacketStubSpec? spec, AgcVariablePacketStub? kind)
            : this(fallback => spec is not null
                ? DirectExecutionBackend.EmitGuestAgcPacketStub(spec, fallback)
                : kind == AgcVariablePacketStub.ShRegisters
                    ? DirectExecutionBackend.EmitGuestAgcShRegistersStub(fallback)
                    : DirectExecutionBackend.EmitGuestAgcShRegisterRangeStub(fallback), echoArguments: false)
        {
        }

        public StubHarness(Func<nint, List<byte>> emit, bool echoArguments)
        {
            _page = (byte*)HostMemory.Alloc(null, 4096, HostMemory.MEM_COMMIT | HostMemory.MEM_RESERVE, HostMemory.PAGE_EXECUTE_READWRITE);
            Assert.True(_page != null);
            // The fallback records the registers it was handed, then answers the sentinel.
            Place(Capture.EmitFallback(Sentinel, echoArguments), FallbackOffset, StubOffset);
            var stub = emit((nint)(_page + FallbackOffset));
            Assert.True(stub.Count < 0x400);
            Place(stub, StubOffset, AdapterOffset);
            Place(Capture.EmitAdapter((ulong)(_page + StubOffset)), AdapterOffset, 4096);
            Assert.True(HostMemory.Protect(_page, 4096, HostMemory.PAGE_EXECUTE_READ, out _));
            HostMemory.FlushInstructionCache(_page, 4096);
            _entry = (delegate* unmanaged<ulong, ulong, ulong, ulong, ulong, ulong>)(_page + AdapterOffset);
        }

        /// <summary>The registers the stub handed its fallback, and the callee-saved ones it returned with.</summary>
        public StubRegisterCapture Capture { get; } = new();

        public ulong Call(ulong buffer, ulong rsi, ulong rdx, ulong rcx, ulong r8)
        {
            Capture.Reset();
            return _entry(buffer, rsi, rdx, rcx, r8);
        }

        public void Dispose()
        {
            HostMemory.Free(_page, 0, HostMemory.MEM_RELEASE);
            Capture.Dispose();
        }

        private void Place(List<byte> code, int offset, int end)
        {
            Assert.True(offset + code.Count <= end);
            for (var i = 0; i < code.Count; i++)
            {
                _page[offset + i] = code[i];
            }
        }
    }

    internal sealed class StackArgumentHarness : IDisposable
    {
        private const int PageBytes = 0x2000;
        private const int StubOffset = 0x200;
        private const int AdapterOffset = 0x1800;
        private readonly byte* _page;
        private readonly delegate* unmanaged<ulong*, ulong> _entry;

        public StackArgumentHarness(Func<nint, List<byte>> emit)
        {
            _page = (byte*)HostMemory.Alloc(null, PageBytes, HostMemory.MEM_COMMIT | HostMemory.MEM_RESERVE, HostMemory.PAGE_EXECUTE_READWRITE);
            Assert.True(_page != null);
            _page[0x100] = 0x48;
            _page[0x101] = 0xB8;
            *(ulong*)(_page + 0x102) = Sentinel;
            _page[0x10A] = 0xC3;
            var stub = emit((nint)(_page + 0x100));
            Assert.True(StubOffset + stub.Count <= AdapterOffset);
            for (var i = 0; i < stub.Count; i++)
            {
                _page[StubOffset + i] = stub[i];
            }

            var a = new Assembler(64);
            a.push(rdi);
            a.push(rsi);
            a.push(rbx);
            a.mov(rbx, OperatingSystem.IsWindows() ? rcx : rdi);
            a.sub(rsp, 64);
            for (var index = 0; index < 6; index++)
            {
                a.mov(rax, __qword_ptr[rbx + 48 + index * 8]);
                a.mov(__qword_ptr[rsp + index * 8], rax);
            }

            var registers = new[]
            {
                rdi, rsi, rdx,
                rcx, r8, r9,
            };
            for (var index = 0; index < registers.Length; index++)
            {
                a.mov(registers[index], __qword_ptr[rbx + index * 8]);
            }

            a.mov(rax, (ulong)(_page + StubOffset));
            a.call(rax);
            a.add(rsp, 64);
            a.pop(rbx);
            a.pop(rsi);
            a.pop(rdi);
            a.ret();
            var adapter = DirectExecutionBackend.AssembleGuestStub(a);
            Assert.True(AdapterOffset + adapter.Count <= PageBytes);
            for (var i = 0; i < adapter.Count; i++)
            {
                _page[AdapterOffset + i] = adapter[i];
            }

            Assert.True(HostMemory.Protect(_page, PageBytes, HostMemory.PAGE_EXECUTE_READ, out _));
            HostMemory.FlushInstructionCache(_page, PageBytes);
            _entry = (delegate* unmanaged<ulong*, ulong>)(_page + AdapterOffset);
        }

        public ulong Call(ulong[] registers, ulong[] stack)
        {
            var arguments = stackalloc ulong[12];
            for (var index = 0; index < 6; index++)
            {
                arguments[index] = registers[index];
                arguments[6 + index] = stack[index];
            }

            return _entry(arguments);
        }

        public void Dispose() => HostMemory.Free(_page, 0, HostMemory.MEM_RELEASE);
    }
}
