// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Cpu.Native;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Tests.Agc;
using System.Runtime.InteropServices;
using Xunit;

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
            IndexIndirectNid, DrawIndirectNid,
        }.Select(nid => new object[] { nid });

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
                continue;
            }

            stubRan++;
            Assert.True(exportBuilt, $"{nid}: the stub built a packet where the export had to call back (room={room} reserved={reserved})");
            Assert.False(nullBuffer, nid + ": the stub accepted a null buffer");
            Assert.Equal(context[CpuRegister.Rax] - (ulong)managedBlock.Pointer, stubRax - (ulong)stubBlock.Pointer);
            Assert.Equal(managedBlock.Normalized(), stubBlock.Normalized());
        }

        Assert.True(stubRan > 100, $"{nid}: the stub took the fast path only {stubRan} times");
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
        var stubRan = 0;
        var declinedWithRoom = 0;
        var nullSourceRan = 0;
        var nullSourceDeclines = 0;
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
            unsafe
            {
                var source = (uint*)(managedBlock.Pointer + ValuesOffset);
                if (!isRange)
                {
                    for (var index = 0; index < 64; index++)
                    {
                        source[index * 2] = consecutive ? firstOffset + (uint)index : (uint)random.Next(0, 0x400);
                        source[index * 2 + 1] = (uint)random.NextInt64();
                    }

                    if (consecutive && random.Next(5) == 0 && count > 1)
                    {
                        source[2 * random.Next(1, count)] += 1;
                        consecutive = false;
                    }

                    // The stub leaves a run that would wrap past 32 bits to the export.
                    consecutive &= (ulong)firstOffset + (ulong)count < 0x1_0000_0000UL;
                }
            }

            stubBlock.CopyFrom(managedBlock);
            managedBlock.Rebase();
            stubBlock.Rebase();
            var pristine = stubBlock.Normalized();

            ulong Source(Block block) => valuesNull ? 0UL : (ulong)(block.Pointer + sourceOffset);
            var offsetArgument = isRange ? (ulong)(random.Next(8) == 0 ? random.Next(0, 0x500) : random.Next(1, 0x3FF)) : 0UL;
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
            if (stubRax == Sentinel)
            {
                // A decline never touches the buffer; the export then runs.
                Assert.Equal(pristine, stubBlock.Normalized());
                if (!nullBuffer && room >= packetDwords * 4 + (int)reserved * 4 && count is >= 1 and <= 32 && !valuesNull && !valuesInside &&
                    (isRange ? offsetArgument is >= 1 and <= 0x3FF : consecutive))
                {
                    declinedWithRoom++;
                }

                // The range builder with a null source is the stub's for every count the export takes.
                Assert.False(
                    isRange && valuesNull && !nullBuffer && room >= packetDwords * 4 + (int)reserved * 4 &&
                        count is >= 1 and <= AgcExports.RangeStubMaxReservedValues && offsetArgument is >= 1 and <= 0x3FF,
                    $"{nid}: the stub declined a null-source range of {count} values the export reserves in place");
                nullSourceDeclines += isRange && valuesNull ? 1 : 0;

                continue;
            }

            stubRan++;
            nullSourceRan += valuesNull ? 1 : 0;
            Assert.True(exportBuilt, $"{nid}: the stub built a packet where the export had to call back");
            Assert.False(nullBuffer, nid + ": the stub accepted a null buffer");
            Assert.False(valuesNull && !isRange, nid + ": the stub accepted null pairs");
            Assert.Equal(context[CpuRegister.Rax] - (ulong)managedBlock.Pointer, stubRax - (ulong)stubBlock.Pointer);
            Assert.Equal(managedBlock.Normalized(), stubBlock.Normalized());
        }

        Assert.True(stubRan > 150, $"{nid}: the stub took the fast path only {stubRan} times");
        Assert.True(!isRange || nullSourceRan > 40, $"{nid}: the stub reserved a null-source payload only {nullSourceRan} times ({nullSourceDeclines} declines)");
        Assert.True(declinedWithRoom < 40, $"{nid}: the stub declined {declinedWithRoom} calls the export builds as one in-place packet");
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
                    continue;
                }

                stubRan++;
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
                    continue;
                }

                stubRan++;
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
                    : DirectExecutionBackend.EmitGuestAgcVariablePacketStub(kind!.Value, fallback), echoArguments: false)
        {
        }

        public StubHarness(Func<nint, List<byte>> emit, bool echoArguments)
        {
            _page = (byte*)HostMemory.Alloc(null, 4096, HostMemory.MEM_COMMIT | HostMemory.MEM_RESERVE, HostMemory.PAGE_EXECUTE_READWRITE);
            Assert.True(_page != null);
            // Fallback trampoline at +0x100: mov rax, sentinel / [xor rax, rdi / xor rax, rsi] / ret.
            _page[0x100] = 0x48;
            _page[0x101] = 0xB8;
            *(ulong*)(_page + 0x102) = Sentinel;
            var end = 0x10A;
            if (echoArguments)
            {
                foreach (var b in new byte[] { 0x48, 0x31, 0xF8, 0x48, 0x31, 0xF0 })
                {
                    _page[end++] = b;
                }
            }

            _page[end] = 0xC3;
            var stub = emit((nint)(_page + 0x100));
            Assert.True(stub.Count < 0x400);
            Assert.True(0x200 + stub.Count <= AdapterOffset);
            for (var i = 0; i < stub.Count; i++)
            {
                _page[0x200 + i] = stub[i];
            }

            var entry = _page + 0x200;
            if (OperatingSystem.IsWindows())
            {
                var adapter = new List<byte>
                {
                    0x57, 0x56, 0x48, 0x83, 0xEC, 0x08,
                    0x48, 0x89, 0xCF, 0x48, 0x89, 0xD6, 0x4C, 0x89, 0xC2, 0x4C, 0x89, 0xC9,
                    0x4C, 0x8B, 0x44, 0x24, 0x40,
                    0x48, 0xB8,
                };
                adapter.AddRange(BitConverter.GetBytes((ulong)entry));
                adapter.AddRange([0xFF, 0xD0, 0x48, 0x83, 0xC4, 0x08, 0x5E, 0x5F, 0xC3]);
                for (var i = 0; i < adapter.Count; i++)
                {
                    _page[AdapterOffset + i] = adapter[i];
                }

                entry = _page + AdapterOffset;
            }

            Assert.True(HostMemory.Protect(_page, 4096, HostMemory.PAGE_EXECUTE_READ, out _));
            HostMemory.FlushInstructionCache(_page, 4096);
            _entry = (delegate* unmanaged<ulong, ulong, ulong, ulong, ulong, ulong>)entry;
        }

        public ulong Call(ulong buffer, ulong rsi, ulong rdx, ulong rcx, ulong r8) => _entry(buffer, rsi, rdx, rcx, r8);

        public void Dispose() => HostMemory.Free(_page, 0, HostMemory.MEM_RELEASE);
    }
}
