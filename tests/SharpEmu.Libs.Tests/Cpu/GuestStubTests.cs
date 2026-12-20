// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Cpu.Native;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Tests.Agc;
using SharpEmu.Libs.Tests.Memory.HostViews;
using System.Runtime.InteropServices;
using Xunit;

namespace SharpEmu.Libs.Tests.Cpu;

[Collection(AgcCommandBufferChainCollection.Name)]
public sealed unsafe class GuestStubTests
{
    private const ulong Sentinel = 0x5EEDFACE_0BADF00DUL;
    private const string ShRegistersNid = "UZbQjYAwwXM";
    private const string PrimStateNid = "D9sr1xGUriE";
    private const int RegisterBlockBytes = 0x4000;
    private const int RegisterPacketOffset = 0x100;
    private const int RegisterPairsOffset = 0x3000;

    private static ModuleManager CreateManager()
    {
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        return manager;
    }

    private static ulong DispatchWithoutScheduler(ModuleManager manager, string nid, CpuContext context)
    {
        var previous = GuestThreadExecution.Scheduler;
        GuestThreadExecution.Scheduler = null;
        try
        {
            manager.Dispatch(nid, context);
        }
        finally
        {
            GuestThreadExecution.Scheduler = previous;
        }

        return context[CpuRegister.Rax];
    }

    [Fact]
    public void TheShRegistersStubWritesEveryRunTheExportWritesAndDeclinesTheRest()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        using var harness = new GuestStubHarness(DirectExecutionBackend.EmitGuestAgcShRegistersStub);
        var manager = CreateManager();
        var random = new System.Random(0x5A5A);
        var managedBlock = (byte*)NativeMemory.AlignedAlloc(RegisterBlockBytes, 0x1000);
        var stubBlock = (byte*)NativeMemory.AlignedAlloc(RegisterBlockBytes, 0x1000);
        var stubRan = 0;
        var multiRunRan = 0;
        var unsortedRan = 0;
        var sortWouldDifferRan = 0;
        var overlapRan = 0;
        try
        {
            for (var iteration = 0; iteration < 3000; iteration++)
            {
                var count = random.Next(8) switch
                {
                    0 => 0,
                    1 => 1,
                    2 => random.Next(200, 301),
                    3 => AgcExports.ShRegistersStubMaxRegisters,
                    4 => AgcExports.ShRegistersStubMaxRegisters + 1,
                    5 => random.Next(2, 17),
                    _ => random.Next(2, 40),
                };
                var offsets = new uint[count];
                var next = random.Next(4) == 0 ? 0xFFFF_FF00u + (uint)random.Next(0x80) : (uint)random.Next(0, 0x300);
                for (var index = 0; index < count; index++)
                {
                    offsets[index] = next;
                    var step = random.Next(5) == 0 ? (uint)random.Next(2, 40) : 1u;
                    next = unchecked(next + step);
                }

                // A repeated offset, two entries swapped, the table shuffled or reversed, or ascending with gaps as built.
                switch (random.Next(10))
                {
                    case 0 when count > 1:
                        offsets[random.Next(1, count)] = offsets[random.Next(count)];
                        break;
                    case 1 when count > 1:
                        var left = random.Next(count);
                        var right = random.Next(count);
                        (offsets[left], offsets[right]) = (offsets[right], offsets[left]);
                        break;
                    case 2 or 3:
                        random.Shuffle(offsets);
                        break;
                    case 4:
                        Array.Reverse(offsets);
                        break;
                }

                var values = new uint[count];
                for (var index = 0; index < count; index++)
                {
                    values[index] = (uint)random.NextInt64(0, 1L << 32);
                }

                var strictlyAscending = true;
                for (var index = 1; index < count; index++)
                {
                    strictlyAscending &= offsets[index] > offsets[index - 1];
                }

                var expected = ShRegisterPackets(offsets, values);
                var order = Enumerable.Range(0, count).OrderBy(index => offsets[index]).ToArray();
                var sortWouldDiffer = !expected.AsSpan().SequenceEqual(
                    ShRegisterPackets(order.Select(index => offsets[index]).ToArray(), order.Select(index => values[index]).ToArray()));
                var totalDwords = expected.Length;
                var runs = (totalDwords - count) / 2;
                var reserved = (uint)random.Next(3) * 3;
                var room = random.Next(6) switch
                {
                    0 => totalDwords * 4 + (int)reserved * 4,
                    1 => totalDwords * 4 + (int)reserved * 4 - 4,
                    2 => totalDwords * 4 + (int)reserved * 4 + 4,
                    3 => RegisterPairsOffset - RegisterPacketOffset,
                    4 => 0,
                    _ => -64,
                };
                var nullBuffer = random.Next(40) == 0;
                // A table pointer that is null, below the user range or past it, now and then; the count is 32 bits.
                var badPairs = random.Next(40) switch
                {
                    0 => 0UL,
                    1 => 0x8000UL,
                    2 => 0x8000_0000_0000UL,
                    _ => (ulong?)null,
                };
                var countArgument = (uint)count | (random.Next(4) == 0 ? (ulong)(uint)random.Next(1, int.MaxValue) << 32 : 0UL);
                // Now and then the table sits in the packet area, where the export reads it before it writes.
                var pairsOffset = random.Next(8) == 0 ? RegisterPacketOffset + 4 * random.Next(0, 64) : RegisterPairsOffset;

                var seed = random.Next();
                FillBlock(managedBlock, RegisterBlockBytes, seed);
                var pairs = (uint*)(managedBlock + pairsOffset);
                for (var index = 0; index < count; index++)
                {
                    pairs[index * 2] = offsets[index];
                    pairs[index * 2 + 1] = values[index];
                }

                Buffer.MemoryCopy(managedBlock, stubBlock, RegisterBlockBytes, RegisterBlockBytes);
                RebaseBuffer(managedBlock, room, reserved);
                RebaseBuffer(stubBlock, room, reserved);
                var pristine = Normalized(stubBlock);

                var context = new CpuContext(new RegionMemory(managedBlock, RegisterBlockBytes), Generation.Gen5);
                context[CpuRegister.Rdi] = nullBuffer ? 0UL : (ulong)managedBlock;
                context[CpuRegister.Rsi] = badPairs ?? (ulong)(managedBlock + pairsOffset);
                context[CpuRegister.Rdx] = countArgument;
                var managedRax = DispatchWithoutScheduler(manager, ShRegistersNid, context);

                var stubRax = harness.Call(
                    nullBuffer ? 0UL : (ulong)stubBlock,
                    badPairs ?? (ulong)(stubBlock + pairsOffset),
                    countArgument, 0, 0);
                var available = unchecked((uint)((long)room / 4));
                var handled = !nullBuffer && badPairs is null && count is >= 1 and <= AgcExports.ShRegistersStubMaxRegisters &&
                    (ulong)available >= (ulong)reserved + (ulong)totalDwords;
                if (stubRax == Sentinel)
                {
                    Assert.False(handled, $"declined a table the stub covers (count={count} runs={runs} room={room} reserved={reserved} pairs=0x{pairsOffset:X})");
                    Assert.Equal(pristine, Normalized(stubBlock));
                    harness.Capture.AssertDeclinedWith(
                        nullBuffer ? 0UL : (ulong)stubBlock, badPairs ?? (ulong)(stubBlock + pairsOffset), countArgument, 0);
                    continue;
                }

                stubRan++;
                harness.Capture.AssertAnsweredKeepingCalleeSaved();
                multiRunRan += runs > 1 ? 1 : 0;
                unsortedRan += strictlyAscending ? 0 : 1;
                sortWouldDifferRan += sortWouldDiffer ? 1 : 0;
                overlapRan += pairsOffset != RegisterPairsOffset ? 1 : 0;
                Assert.True(handled, $"built a table the stub must decline (count={count} room={room})");
                Assert.NotEqual(0UL, managedRax);
                Assert.Equal(managedRax - (ulong)managedBlock, stubRax - (ulong)stubBlock);
                Assert.Equal(Normalized(managedBlock), Normalized(stubBlock));
                Assert.Equal(expected, new ReadOnlySpan<uint>(stubBlock + RegisterPacketOffset, totalDwords).ToArray());
            }

            Assert.True(stubRan > 300, $"the stub ran only {stubRan} times");
            Assert.True(multiRunRan > 150, $"the stub wrote several runs only {multiRunRan} times");
            Assert.True(unsortedRan > 150, $"the stub took only {unsortedRan} tables that are not strictly ascending");
            Assert.True(sortWouldDifferRan > 100, $"only {sortWouldDifferRan} tables would have shown a sort");
            Assert.True(overlapRan > 20, $"the stub took only {overlapRan} tables inside the packet area");
        }
        finally
        {
            NativeMemory.AlignedFree(managedBlock);
            NativeMemory.AlignedFree(stubBlock);
        }
    }

    // A run, a repeated offset, a step down, a step up past a gap, a run past 0xFFFFFFFF that goes on at 0 and an
    // offset whose low 16 bits repeat an earlier one: each packet is the table's, in its order, from a table apart
    // from the packets and from one they overwrite. A stub that sorted the table would write other packets.
    [Fact]
    public void TheShRegistersStubWritesTheTableInItsOrder()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        using var harness = new GuestStubHarness(DirectExecutionBackend.EmitGuestAgcShRegistersStub);
        var manager = CreateManager();
        uint[] offsets = [0x10, 0x11, 0x08, 0x08, 0x07, 0x3FF, 0x400, 0xFFFF_FFFF, 0x0, 0x1, 0x2_0005];
        uint[] values = [0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7, 0xA8, 0xA9, 0xAA];
        var header = AgcExports.SetShRegHeaderWithoutCount;
        uint[] expected =
        [
            header | (2u << 16), 0x10, 0xA0, 0xA1,
            header | (1u << 16), 0x08, 0xA2,
            header | (1u << 16), 0x08, 0xA3,
            header | (1u << 16), 0x07, 0xA4,
            header | (2u << 16), 0x3FF, 0xA5, 0xA6,
            header | (3u << 16), 0xFFFF, 0xA7, 0xA8, 0xA9,
            header | (1u << 16), 0x0005, 0xAA,
        ];
        Assert.Equal(expected, ShRegisterPackets(offsets, values));
        foreach (var pairsOffset in new[] { RegisterPairsOffset, RegisterPacketOffset + 8 })
        {
            var (native, packets) = RunShRegistersBoth(harness, manager, offsets, values, pairsOffset);
            Assert.True(native, $"declined the table at 0x{pairsOffset:X}");
            Assert.Equal(expected, packets);
        }

        // Adjacent low 16 bits, offsets 0x10000 apart: two runs, as the export compares whole offsets.
        uint[] split = [header | (1u << 16), 0x10, 0xB0, header | (1u << 16), 0x11, 0xB1];
        var (splitNative, splitPackets) = RunShRegistersBoth(harness, manager, [0x10, 0x1_0011], [0xB0, 0xB1], RegisterPairsOffset);
        Assert.True(splitNative, "declined the split table");
        Assert.Equal(split, splitPackets);
    }

    // The largest table the stub takes as one run, as one run per entry (descending) and as one repeated offset, from
    // apart and from inside the packet area; one entry more is the export's.
    [Fact]
    public void TheShRegistersStubTakesTheLargestTableInEveryShape()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        using var harness = new GuestStubHarness(DirectExecutionBackend.EmitGuestAgcShRegistersStub);
        var manager = CreateManager();
        const int Largest = AgcExports.ShRegistersStubMaxRegisters;
        var shapes = new (string Name, Func<int, uint> Offset)[]
        {
            ("one run", index => 0x200u + (uint)index),
            ("descending", index => 0x3FFu - (uint)index),
            ("repeated", _ => 0x2C0u),
        };
        foreach (var (name, offset) in shapes)
        {
            foreach (var count in new[] { Largest, Largest + 1 })
            {
                var offsets = Enumerable.Range(0, count).Select(offset).ToArray();
                var values = Enumerable.Range(0, count).Select(index => 0xC0DE_0000u + (uint)index).ToArray();
                foreach (var pairsOffset in new[] { RegisterPairsOffset, RegisterPacketOffset + 0x40 })
                {
                    var (native, packets) = RunShRegistersBoth(harness, manager, offsets, values, pairsOffset);
                    Assert.True(native == (count <= Largest), $"{name}: count={count} pairs=0x{pairsOffset:X} native={native}");
                    if (native)
                    {
                        Assert.Equal(ShRegisterPackets(offsets, values), packets);
                    }
                }
            }
        }
    }

    // The table and the packets in two mappings of the same bytes, which no address comparison can see. The stub reads
    // the whole table before it writes, as the export does: it writes the table's packets once, where the cursor was,
    // and nothing past the room it counted, however its stores rewrite the table under it.
    [Fact]
    public void TheShRegistersStubWritesTheTableItReadWhenThePacketsMapTheSameBytes()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !HostViewTestSupport.Supported)
        {
            return;
        }

        const int TableAt = 0x800;
        var segment = HostViewTestSupport.Segment;
        using var harness = new GuestStubHarness(DirectExecutionBackend.EmitGuestAgcShRegistersStub);
        var views = HostViewMemory.Create();
        using var backing = HostViewTestSupport.CreateBacking(views);
        var hole = HostViewTestSupport.HoleSize(views);
        var baseAddress = HostViewTestSupport.ReserveFreeHole(views, hole);
        var viewAddress = baseAddress + segment;
        Assert.True(views.SplitHole(baseAddress, segment));
        Assert.True(views.SplitHole(viewAddress, segment));
        Assert.True(views.TryMapView(backing, viewAddress, segment, segment, HostPageProtection.ReadWrite, out _));
        // The backing's own view of the same bytes: the packets go there, the table is read through viewAddress.
        var alias = backing.AliasBase + segment;
        var descriptor = (byte*)NativeMemory.AlignedAlloc(0x100, 0x40);
        try
        {
            uint[][] tables = [[0x20, 0x21], [0x20, 0x21, 0x22, 0x40], [0x30, 0x10, 0x11, 0x11], [0x7, 0x6, 0x5]];
            foreach (var offsets in tables)
            {
                var values = offsets.Select((_, index) => 0xD0D0_0000u + (uint)index).ToArray();
                var expected = ShRegisterPackets(offsets, values);
                foreach (var shift in new[] { -8, 0, 4, 8, 16 })
                {
                    var bytes = new Span<byte>((void*)viewAddress, (int)segment);
                    bytes.Fill(0xA5);
                    var table = (uint*)(viewAddress + TableAt);
                    for (var index = 0; index < offsets.Length; index++)
                    {
                        table[index * 2] = offsets[index];
                        table[index * 2 + 1] = values[index];
                    }

                    var expectedBytes = bytes.ToArray();
                    MemoryMarshal.AsBytes(expected.AsSpan()).CopyTo(expectedBytes.AsSpan(TableAt + shift));
                    var cursor = alias + (ulong)(TableAt + shift);
                    NativeMemory.Clear(descriptor, 0x100);
                    *(ulong*)(descriptor + 0x10) = cursor;
                    *(ulong*)(descriptor + 0x18) = cursor + 0x400;

                    var rax = harness.Call((ulong)descriptor, viewAddress + TableAt, (ulong)offsets.Length, 0, 0);
                    harness.Capture.AssertAnsweredKeepingCalleeSaved();
                    Assert.Equal(cursor, rax);
                    Assert.Equal(cursor + (ulong)expected.Length * sizeof(uint), *(ulong*)(descriptor + 0x10));
                    Assert.Equal(expectedBytes, bytes.ToArray());
                }
            }
        }
        finally
        {
            NativeMemory.AlignedFree(descriptor);
            Assert.True(views.UnmapView(viewAddress, segment));
            Assert.True(views.JoinHoles(baseAddress, hole));
            Assert.True(views.FreeHole(baseAddress, hole));
        }
    }

    // Model the expected register writes in table order. A SET_SH_REG packet covers each run where successive
    // offsets differ by one in 32-bit arithmetic.
    private static uint[] ShRegisterPackets(uint[] offsets, uint[] values)
    {
        var packets = new List<uint>();
        for (var start = 0; start < offsets.Length;)
        {
            var end = start + 1;
            while (end < offsets.Length && offsets[end] == unchecked(offsets[end - 1] + 1))
            {
                end++;
            }

            packets.Add(AgcExports.SetShRegHeaderWithoutCount | ((uint)(end - start) << 16));
            packets.Add(offsets[start] & 0xFFFFu);
            packets.AddRange(values[start..end]);
            start = end;
        }

        return [.. packets];
    }

    // Runs the export and the stub on one table in two copies of a block with room for every packet, and checks that
    // a stub that ran left the bytes and the answer the export did and that one that declined wrote nothing. Returns
    // whether the stub ran and the dwords it wrote.
    private static (bool Native, uint[] Packets) RunShRegistersBoth(
        GuestStubHarness harness, ModuleManager manager, uint[] offsets, uint[] values, int pairsOffset)
    {
        var managedBlock = (byte*)NativeMemory.AlignedAlloc(RegisterBlockBytes, 0x1000);
        var stubBlock = (byte*)NativeMemory.AlignedAlloc(RegisterBlockBytes, 0x1000);
        try
        {
            FillBlock(managedBlock, RegisterBlockBytes, offsets.Length);
            var pairs = (uint*)(managedBlock + pairsOffset);
            for (var index = 0; index < offsets.Length; index++)
            {
                pairs[index * 2] = offsets[index];
                pairs[index * 2 + 1] = values[index];
            }

            Buffer.MemoryCopy(managedBlock, stubBlock, RegisterBlockBytes, RegisterBlockBytes);
            RebaseBuffer(managedBlock, RegisterPairsOffset - RegisterPacketOffset, 0);
            RebaseBuffer(stubBlock, RegisterPairsOffset - RegisterPacketOffset, 0);
            var pristine = Normalized(stubBlock);
            var context = new CpuContext(new RegionMemory(managedBlock, RegisterBlockBytes), Generation.Gen5);
            context[CpuRegister.Rdi] = (ulong)managedBlock;
            context[CpuRegister.Rsi] = (ulong)(managedBlock + pairsOffset);
            context[CpuRegister.Rdx] = (ulong)offsets.Length;
            var managedRax = DispatchWithoutScheduler(manager, ShRegistersNid, context);
            var stubRax = harness.Call((ulong)stubBlock, (ulong)(stubBlock + pairsOffset), (ulong)offsets.Length, 0, 0);
            if (stubRax == Sentinel)
            {
                Assert.Equal(pristine, Normalized(stubBlock));
                harness.Capture.AssertDeclinedWith((ulong)stubBlock, (ulong)(stubBlock + pairsOffset), (ulong)offsets.Length, 0);
                return (false, []);
            }

            harness.Capture.AssertAnsweredKeepingCalleeSaved();
            Assert.Equal(managedRax - (ulong)managedBlock, stubRax - (ulong)stubBlock);
            Assert.Equal(Normalized(managedBlock), Normalized(stubBlock));
            var written = (int)((*(ulong*)(stubBlock + 0x10) - (ulong)(stubBlock + RegisterPacketOffset)) / sizeof(uint));
            return (true, new ReadOnlySpan<uint>(stubBlock + RegisterPacketOffset, written).ToArray());
        }
        finally
        {
            NativeMemory.AlignedFree(managedBlock);
            NativeMemory.AlignedFree(stubBlock);
        }
    }

    private const int PrimRegionBytes = 0x3000;

    [Fact]
    public void ThePrimStateStubWritesWhatTheExportWritesAndDeclinesTheRest()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        using var harness = new GuestStubHarness(DirectExecutionBackend.EmitGuestAgcPrimStateStub);
        var manager = CreateManager();
        var random = new System.Random(0x9E1D);
        var managedRegion = (byte*)NativeMemory.AlignedAlloc(PrimRegionBytes, 0x1000);
        var stubRegion = (byte*)NativeMemory.AlignedAlloc(PrimRegionBytes, 0x1000);
        var stubRan = 0;
        var ranByShape = new int[4];
        try
        {
            for (var iteration = 0; iteration < 4000; iteration++)
            {
                FillBlock(managedRegion, PrimRegionBytes, random.Next());
                const int Geometry = 0x100;
                const int Hull = 0x300;
                const int GeometrySpecials = 0x600;
                const int HullSpecials = 0x800;
                const int Cx = 0xA00;
                const int Uc = 0xB00;
                var geometryType = random.Next(10) switch
                {
                    0 => (byte)random.Next(256),
                    1 => (byte)AgcExports.PrimStateGsBackShaderType,
                    _ => (byte)AgcExports.PrimStateGsShaderType,
                };
                var hullType = random.Next(10) == 0 ? (byte)random.Next(256) : (byte)AgcExports.PrimStateHsShaderType;
                managedRegion[Geometry + AgcExports.PrimStateShaderTypeOffset] = geometryType;
                managedRegion[Hull + AgcExports.PrimStateShaderTypeOffset] = hullType;
                *(ulong*)(managedRegion + Geometry + AgcExports.PrimStateSpecialsOffset) =
                    random.Next(20) == 0 ? 0UL : (ulong)(managedRegion + GeometrySpecials);
                *(ulong*)(managedRegion + Hull + AgcExports.PrimStateSpecialsOffset) =
                    random.Next(20) == 0 ? 0UL : (ulong)(managedRegion + HullSpecials);
                var stages = (uint*)(managedRegion + GeometrySpecials + AgcExports.PrimStateStagesOffset + 4);
                *stages = random.Next(2) == 0 ? *stages | AgcExports.PrimStateGsEnableBit : *stages & ~AgcExports.PrimStateGsEnableBit;
                var hullStages = (uint*)(managedRegion + HullSpecials + AgcExports.PrimStateStagesOffset + 4);
                *hullStages = random.Next(2) == 0 ? *hullStages | AgcExports.PrimStateGsEnableBit : *hullStages & ~AgcExports.PrimStateGsEnableBit;

                var useCx = random.Next(5) != 0;
                var useUc = random.Next(5) != 0;
                var useHull = random.Next(2) == 0;
                var nullGeometry = random.Next(30) == 0;
                var primitive = random.Next(4) == 0 ? (uint)random.NextInt64(0, 1L << 32) : (uint)random.Next(0, 24);

                Buffer.MemoryCopy(managedRegion, stubRegion, PrimRegionBytes, PrimRegionBytes);
                var stubGeometrySpecials = (ulong*)(stubRegion + Geometry + AgcExports.PrimStateSpecialsOffset);
                if (*stubGeometrySpecials != 0)
                {
                    *stubGeometrySpecials = (ulong)(stubRegion + GeometrySpecials);
                }

                var stubHullSpecials = (ulong*)(stubRegion + Hull + AgcExports.PrimStateSpecialsOffset);
                if (*stubHullSpecials != 0)
                {
                    *stubHullSpecials = (ulong)(stubRegion + HullSpecials);
                }

                var pristine = new ReadOnlySpan<byte>(stubRegion, PrimRegionBytes).ToArray();
                ulong Pointer(byte* region, int offset, bool use) => use ? (ulong)(region + offset) : 0UL;

                var context = new CpuContext(new RegionMemory(managedRegion, PrimRegionBytes), Generation.Gen5);
                context[CpuRegister.Rdi] = Pointer(managedRegion, Cx, useCx);
                context[CpuRegister.Rsi] = Pointer(managedRegion, Uc, useUc);
                context[CpuRegister.Rdx] = Pointer(managedRegion, Hull, useHull);
                context[CpuRegister.Rcx] = Pointer(managedRegion, Geometry, !nullGeometry);
                context[CpuRegister.R8] = primitive;
                var managedResult = manager.Dispatch(PrimStateNid, context);

                var stubRax = harness.Call(
                    Pointer(stubRegion, Cx, useCx),
                    Pointer(stubRegion, Uc, useUc),
                    Pointer(stubRegion, Hull, useHull),
                    Pointer(stubRegion, Geometry, !nullGeometry),
                    primitive);
                var valid = (useCx || useUc) && !nullGeometry &&
                    (geometryType == AgcExports.PrimStateGsShaderType || geometryType == AgcExports.PrimStateGsBackShaderType) &&
                    *(ulong*)(managedRegion + Geometry + AgcExports.PrimStateSpecialsOffset) != 0 &&
                    (!useHull || (hullType == AgcExports.PrimStateHsShaderType && *(ulong*)(managedRegion + Hull + AgcExports.PrimStateSpecialsOffset) != 0));
                if (stubRax == Sentinel)
                {
                    Assert.False(valid, $"declined a prim state the export builds (cx={useCx} uc={useUc} hull={useHull} prim={primitive})");
                    Assert.Equal(pristine, new ReadOnlySpan<byte>(stubRegion, PrimRegionBytes).ToArray());
                    harness.Capture.AssertDeclinedWith(
                        Pointer(stubRegion, Cx, useCx), Pointer(stubRegion, Uc, useUc), Pointer(stubRegion, Hull, useHull),
                        Pointer(stubRegion, Geometry, !nullGeometry), primitive);
                    continue;
                }

                stubRan++;
                harness.Capture.AssertAnsweredKeepingCalleeSaved();
                ranByShape[(useCx ? 1 : 0) + (useHull ? 2 : 0)]++;
                Assert.True(valid, $"built a prim state the export refuses (result={managedResult})");
                Assert.Equal(OrbisGen2Result.ORBIS_GEN2_OK, managedResult);
                Assert.Equal(context[CpuRegister.Rax], stubRax);
                Assert.Equal(
                    new ReadOnlySpan<byte>(managedRegion + 0x900, PrimRegionBytes - 0x900).ToArray(),
                    new ReadOnlySpan<byte>(stubRegion + 0x900, PrimRegionBytes - 0x900).ToArray());
            }

            Assert.True(stubRan > 1500, $"the stub ran only {stubRan} times");
            Assert.All(ranByShape, ran => Assert.True(ran > 100, string.Join(",", ranByShape)));
        }
        finally
        {
            NativeMemory.AlignedFree(managedRegion);
            NativeMemory.AlignedFree(stubRegion);
        }
    }

    private const int CopyRegionBytes = 0x3000;

    [Theory]
    [InlineData(DirectExecutionBackend.MemcpyStubNid)]
    [InlineData(DirectExecutionBackend.MemmoveStubNid)]
    public void TheCopyStubCopiesWhatTheExportCopiesAndLeavesBackwardOverlapsToIt(string nid)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        using var harness = new GuestStubHarness(fallback => DirectExecutionBackend.EmitGuestMemoryStub(nid, fallback));
        var manager = CreateManager();
        var random = new System.Random(0xC0B1);
        var managedRegion = (byte*)NativeMemory.AlignedAlloc(CopyRegionBytes, 0x1000);
        var stubRegion = (byte*)NativeMemory.AlignedAlloc(CopyRegionBytes, 0x1000);
        var stubRan = 0;
        try
        {
            for (var iteration = 0; iteration < 3000; iteration++)
            {
                FillBlock(managedRegion, CopyRegionBytes, random.Next());
                Buffer.MemoryCopy(managedRegion, stubRegion, CopyRegionBytes, CopyRegionBytes);
                var pristine = new ReadOnlySpan<byte>(stubRegion, CopyRegionBytes).ToArray();
                var length = random.Next(6) switch
                {
                    0 => 0,
                    1 => random.Next(1, 16),
                    2 => random.Next(16, 64),
                    3 => random.Next(64, 0x1000),
                    _ => random.Next(1, 300),
                };
                var source = random.Next(0, CopyRegionBytes - length + 1);
                var destination = random.Next(3) == 0
                    ? Math.Clamp(source + random.Next(-length - 8, length + 8), 0, CopyRegionBytes - length)
                    : random.Next(0, CopyRegionBytes - length + 1);

                var context = new CpuContext(new RegionMemory(managedRegion, CopyRegionBytes), Generation.Gen5);
                context[CpuRegister.Rdi] = (ulong)(managedRegion + destination);
                context[CpuRegister.Rsi] = (ulong)(managedRegion + source);
                context[CpuRegister.Rdx] = (ulong)length;
                manager.Dispatch(nid, context);

                var stubRax = harness.Call((ulong)(stubRegion + destination), (ulong)(stubRegion + source), (ulong)length, 0, 0);
                var backward = length != 0 && destination >= source && destination < source + length;
                if (stubRax == Sentinel)
                {
                    Assert.True(backward, $"declined a forward copy (dst={destination} src={source} n={length})");
                    Assert.Equal(pristine, new ReadOnlySpan<byte>(stubRegion, CopyRegionBytes).ToArray());
                    continue;
                }

                stubRan++;
                Assert.False(backward, $"copied a backward overlap (dst={destination} src={source} n={length})");
                Assert.Equal(context[CpuRegister.Rax] - (ulong)managedRegion, stubRax - (ulong)stubRegion);
                Assert.Equal(
                    new ReadOnlySpan<byte>(managedRegion, CopyRegionBytes).ToArray(),
                    new ReadOnlySpan<byte>(stubRegion, CopyRegionBytes).ToArray());
            }

            Assert.True(stubRan > 1500, $"the stub ran only {stubRan} times");
        }
        finally
        {
            NativeMemory.AlignedFree(managedRegion);
            NativeMemory.AlignedFree(stubRegion);
        }
    }

    [Fact]
    public void TheSetStubFillsWhatTheExportFillsAndLeavesLargeClearsToIt()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        using var harness = new GuestStubHarness(fallback => DirectExecutionBackend.EmitGuestMemoryStub(DirectExecutionBackend.MemsetStubNid, fallback));
        var manager = CreateManager();
        var random = new System.Random(0x5E7);
        var managedRegion = (byte*)NativeMemory.AlignedAlloc(CopyRegionBytes, 0x1000);
        var stubRegion = (byte*)NativeMemory.AlignedAlloc(CopyRegionBytes, 0x1000);
        var stubRan = 0;
        try
        {
            for (var iteration = 0; iteration < 2000; iteration++)
            {
                FillBlock(managedRegion, CopyRegionBytes, random.Next());
                Buffer.MemoryCopy(managedRegion, stubRegion, CopyRegionBytes, CopyRegionBytes);
                var length = random.Next(5) switch
                {
                    0 => 0,
                    1 => random.Next(1, 16),
                    2 => random.Next(16, 80),
                    _ => random.Next(1, 0x2000),
                };
                var destination = random.Next(0, CopyRegionBytes - length + 1);
                var value = (ulong)random.NextInt64();

                var context = new CpuContext(new RegionMemory(managedRegion, CopyRegionBytes), Generation.Gen5);
                context[CpuRegister.Rdi] = (ulong)(managedRegion + destination);
                context[CpuRegister.Rsi] = value;
                context[CpuRegister.Rdx] = (ulong)length;
                manager.Dispatch(DirectExecutionBackend.MemsetStubNid, context);

                var stubRax = harness.Call((ulong)(stubRegion + destination), value, (ulong)length, 0, 0);
                Assert.NotEqual(Sentinel, stubRax);
                stubRan++;
                Assert.Equal(context[CpuRegister.Rax] - (ulong)managedRegion, stubRax - (ulong)stubRegion);
                Assert.Equal(
                    new ReadOnlySpan<byte>(managedRegion, CopyRegionBytes).ToArray(),
                    new ReadOnlySpan<byte>(stubRegion, CopyRegionBytes).ToArray());
            }

            Assert.Equal(Sentinel, harness.Call((ulong)stubRegion, 0, DirectExecutionBackend.MemorySetStubMaxBytes + 1, 0, 0));
            Assert.Equal(Sentinel, harness.Call(0x1000, 0, 16, 0, 0));
            Assert.Equal(Sentinel, harness.Call(0x8000_0000_0000UL, 0, 16, 0, 0));
            Assert.True(stubRan > 1500);
        }
        finally
        {
            NativeMemory.AlignedFree(managedRegion);
            NativeMemory.AlignedFree(stubRegion);
        }
    }

    // A watched destination below the tracked space goes to the release trampoline with the stub's arguments, RCX = the
    // request and R8 = the fill flag. "Done" returns RDI uncopied; another answer or an unwatched page runs the stub.
    [Theory]
    [InlineData(DirectExecutionBackend.MemcpyStubNid)]
    [InlineData(DirectExecutionBackend.MemsetStubNid)]
    public void TheCopyReleasePrefixAsksAboutWatchedDestinationsAndKeepsTheArguments(string nid)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        byte* region = null;
        for (var hint = 0x10_0000_0000UL; region == null && hint < TrackerLayout.SpaceBytes; hint += 0x10_0000_0000UL)
            region = (byte*)HostMemory.Alloc((void*)hint, 0x3000, HostMemory.MEM_COMMIT | HostMemory.MEM_RESERVE, HostMemory.PAGE_EXECUTE_READWRITE);
        Assert.True(region != null, "no free pages below the tracked space");
        // Destination page, source page, trampoline page with its register slots.
        var fill = nid == DirectExecutionBackend.MemsetStubNid;
        var destination = (ulong)region + 0x100;
        var argument = fill ? 0x5AUL : (ulong)region + 0x1000;
        var slots = (ulong*)(region + 0x2800);
        var trampoline = (nint)(region + 0x2000);
        // mov rax, slots; mov [rax], rdi; mov [rax+8], rsi; mov [rax+16], rdx; mov [rax+24], rcx; mov [rax+32], r8; mov rax, [rax+40]; ret
        byte[] code = [0x48, 0xB8, .. BitConverter.GetBytes((ulong)slots), 0x48, 0x89, 0x38, 0x48, 0x89, 0x70, 0x08,
            0x48, 0x89, 0x50, 0x10, 0x48, 0x89, 0x48, 0x18, 0x4C, 0x89, 0x40, 0x20, 0x48, 0x8B, 0x40, 0x28, 0xC3];
        code.CopyTo(new Span<byte>((void*)trampoline, code.Length));
        new Span<byte>(region + 0x1000, 0x80).Fill(0x5A);
        var map = ReadOnlyPageMap.Address;
        try
        {
            using var harness = new GuestStubHarness(fallback => DirectExecutionBackend.EmitCopyReleasePrefix(
                DirectExecutionBackend.EmitGuestMemoryStub(nid, fallback), fill, trampoline, map, out _));
            foreach (var (watched, answer) in new[] { (false, 0UL), (true, DirectExecutionBackend.CopyRequestDone), (true, DirectExecutionBackend.CopyRequestRunStub) })
            {
                ReadOnlyPageMap.Note(destination, 0x80, watched);
                new Span<byte>(region, 0x1000).Clear();
                new Span<ulong>(slots, 5).Clear();
                slots[5] = answer;
                Assert.Equal(destination, harness.Call(destination, argument, 0x80, 0, 0));
                harness.Capture.AssertAnsweredKeepingCalleeSaved();
                Assert.Equal(watched ? new[] { destination, argument, 0x80UL, DirectExecutionBackend.CopyReleaseRequest, fill ? 1UL : 0UL } : new ulong[5],
                    new ReadOnlySpan<ulong>(slots, 5).ToArray());
                var expected = answer == DirectExecutionBackend.CopyRequestDone ? (byte)0 : (byte)0x5A;
                Assert.Equal(-1, new ReadOnlySpan<byte>(region + 0x100, 0x80).IndexOfAnyExcept(expected));
            }
        }
        finally
        {
            ReadOnlyPageMap.Note(destination, 0x80, readOnly: false);
            HostMemory.Free(region, 0, HostMemory.MEM_RELEASE);
        }
    }

    [Fact]
    public void TheMemoryAndStateStubsAreClassified()
    {
        Assert.True(DirectExecutionBackend.IsMemoryStubImport(DirectExecutionBackend.MemcpyStubNid));
        Assert.True(DirectExecutionBackend.IsMemoryStubImport(DirectExecutionBackend.MemmoveStubNid));
        Assert.True(DirectExecutionBackend.IsMemoryStubImport(DirectExecutionBackend.MemsetStubNid));
        Assert.True(DirectExecutionBackend.IsAgcStubImport(PrimStateNid));
        Assert.True(DirectExecutionBackend.IsAgcStubAllowed(PrimStateNid, true, false, CreateManager()));
        Assert.False(DirectExecutionBackend.IsAgcStubAllowed(PrimStateNid, true, false, new ModuleManager()));
    }

    private static void FillBlock(byte* block, int length, int seed)
    {
        var random = new System.Random(seed);
        for (var offset = 0; offset < length; offset++)
        {
            block[offset] = (byte)random.Next(256);
        }
    }

    private static void RebaseBuffer(byte* block, int room, uint reserved)
    {
        *(ulong*)(block + 0x10) = (ulong)(block + RegisterPacketOffset);
        *(ulong*)(block + 0x18) = (ulong)((long)(block + RegisterPacketOffset) + room);
        *(ulong*)(block + 0x20) = 0x1234;
        *(ulong*)(block + 0x28) = 0x5678;
        *(uint*)(block + 0x30) = reserved;
    }

    private static byte[] Normalized(byte* block)
    {
        var bytes = new ReadOnlySpan<byte>(block, RegisterBlockBytes).ToArray();
        foreach (var field in new[] { 0x10, 0x18 })
        {
            BitConverter.TryWriteBytes(bytes.AsSpan(field), BitConverter.ToUInt64(bytes, field) - (ulong)block);
        }

        return bytes;
    }

    internal sealed class RegionMemory(byte* pointer, int length) : ICpuMemory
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

    internal sealed class GuestStubHarness : IDisposable
    {
        private const int FallbackOffset = 0x100;
        private const int StubOffset = 0x200;
        private const int AdapterOffset = 0xE00;
        private readonly byte* _page;
        private readonly delegate* unmanaged<ulong, ulong, ulong, ulong, ulong, ulong> _entry;

        public GuestStubHarness(Func<nint, List<byte>> emit)
        {
            _page = (byte*)HostMemory.Alloc(null, 4096, HostMemory.MEM_COMMIT | HostMemory.MEM_RESERVE, HostMemory.PAGE_EXECUTE_READWRITE);
            Assert.True(_page != null);
            // The fallback answers the sentinel after it records the registers it was handed.
            Place(Capture.EmitFallback(Sentinel, echoArguments: false), FallbackOffset, StubOffset);
            Place(emit((nint)(_page + FallbackOffset)), StubOffset, AdapterOffset);
            Place(Capture.EmitAdapter((ulong)(_page + StubOffset)), AdapterOffset, 4096);
            Assert.True(HostMemory.Protect(_page, 4096, HostMemory.PAGE_EXECUTE_READ, out _));
            HostMemory.FlushInstructionCache(_page, 4096);
            _entry = (delegate* unmanaged<ulong, ulong, ulong, ulong, ulong, ulong>)(_page + AdapterOffset);
        }

        /// <summary>The registers the stub handed its fallback, and the callee-saved ones it returned with.</summary>
        public StubRegisterCapture Capture { get; } = new();

        public ulong Call(ulong rdi, ulong rsi, ulong rdx, ulong rcx, ulong r8)
        {
            Capture.Reset();
            return _entry(rdi, rsi, rdx, rcx, r8);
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
}
