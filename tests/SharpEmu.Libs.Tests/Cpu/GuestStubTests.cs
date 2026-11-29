// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Cpu.Native;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Tests.Agc;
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
                var mode = random.Next(10);
                var offsets = new uint[count];
                var next = random.Next(4) == 0 ? 0xFFFF_FF00u + (uint)random.Next(0x80) : (uint)random.Next(0, 0x300);
                for (var index = 0; index < count; index++)
                {
                    offsets[index] = next;
                    var step = random.Next(5) == 0 ? (uint)random.Next(2, 40) : 1u;
                    next = unchecked(next + step);
                }

                if (mode is 2 or 3 && count > 1)
                {
                    random.Shuffle(offsets);
                }
                else if (mode == 0 && count > 1)
                {
                    offsets[random.Next(1, count)] = offsets[random.Next(count)];
                }
                else if (mode == 1 && count > 1)
                {
                    var left = random.Next(count);
                    var right = random.Next(count);
                    (offsets[left], offsets[right]) = (offsets[right], offsets[left]);
                }

                var strictlyAscending = true;
                for (var index = 1; index < count; index++)
                {
                    strictlyAscending &= offsets[index] > offsets[index - 1];
                }

                var sortedOffsets = offsets.OrderBy(offset => offset).ToArray();
                var runs = count == 0 ? 0 : 1;
                for (var index = 1; index < count; index++)
                {
                    runs += sortedOffsets[index] == unchecked(sortedOffsets[index - 1] + 1) ? 0 : 1;
                }

                var reserved = (uint)random.Next(3) * 3;
                var totalDwords = count + 2 * runs;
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
                var nullPairs = random.Next(40) == 0;

                var seed = random.Next();
                FillBlock(managedBlock, RegisterBlockBytes, seed);
                var pairs = (uint*)(managedBlock + RegisterPairsOffset);
                for (var index = 0; index < count; index++)
                {
                    pairs[index * 2] = offsets[index];
                    pairs[index * 2 + 1] = (uint)random.NextInt64(0, 1L << 32);
                }

                Buffer.MemoryCopy(managedBlock, stubBlock, RegisterBlockBytes, RegisterBlockBytes);
                RebaseBuffer(managedBlock, room, reserved);
                RebaseBuffer(stubBlock, room, reserved);
                var pristine = Normalized(stubBlock);

                var context = new CpuContext(new RegionMemory(managedBlock, RegisterBlockBytes), Generation.Gen5);
                context[CpuRegister.Rdi] = nullBuffer ? 0UL : (ulong)managedBlock;
                context[CpuRegister.Rsi] = nullPairs ? 0UL : (ulong)(managedBlock + RegisterPairsOffset);
                context[CpuRegister.Rdx] = (ulong)count;
                var managedRax = DispatchWithoutScheduler(manager, ShRegistersNid, context);

                var stubRax = harness.Call(
                    nullBuffer ? 0UL : (ulong)stubBlock,
                    nullPairs ? 0UL : (ulong)(stubBlock + RegisterPairsOffset),
                    (ulong)count, 0, 0);
                var available = unchecked((uint)((long)room / 4));
                var handled = !nullBuffer && !nullPairs && count >= 1 &&
                    (count <= AgcExports.ShRegistersStubMaxSortedRegisters || (strictlyAscending && count <= AgcExports.ShRegistersStubMaxRegisters)) &&
                    (ulong)available >= (ulong)reserved + (ulong)totalDwords;
                if (stubRax == Sentinel)
                {
                    Assert.False(handled, $"declined a list the stub covers (count={count} runs={runs} room={room} reserved={reserved})");
                    Assert.Equal(pristine, Normalized(stubBlock));
                    continue;
                }

                stubRan++;
                multiRunRan += runs > 1 ? 1 : 0;
                Assert.True(handled, $"built a list the stub must decline (count={count} ascending={strictlyAscending} room={room})");
                Assert.NotEqual(0UL, managedRax);
                Assert.Equal(managedRax - (ulong)managedBlock, stubRax - (ulong)stubBlock);
                Assert.Equal(Normalized(managedBlock), Normalized(stubBlock));
            }

            Assert.True(stubRan > 300, $"the stub ran only {stubRan} times");
            Assert.True(multiRunRan > 150, $"the stub wrote several runs only {multiRunRan} times");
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
                    continue;
                }

                stubRan++;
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
        private const int StubOffset = 0x200;
        private const int AdapterOffset = 0xE00;
        private readonly byte* _page;
        private readonly delegate* unmanaged<ulong, ulong, ulong, ulong, ulong, ulong> _entry;

        public GuestStubHarness(Func<nint, List<byte>> emit)
        {
            _page = (byte*)HostMemory.Alloc(null, 4096, HostMemory.MEM_COMMIT | HostMemory.MEM_RESERVE, HostMemory.PAGE_EXECUTE_READWRITE);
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

            var entry = _page + StubOffset;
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

        public ulong Call(ulong rdi, ulong rsi, ulong rdx, ulong rcx, ulong r8) => _entry(rdi, rsi, rdx, rcx, r8);

        public void Dispose() => HostMemory.Free(_page, 0, HostMemory.MEM_RELEASE);
    }
}
