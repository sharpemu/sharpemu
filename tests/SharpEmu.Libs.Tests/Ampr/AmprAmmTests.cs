// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Core.Memory;
using SharpEmu.Core.Cpu;
using SharpEmu.Libs.Ampr;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Kernel;
using System.Buffers.Binary;
using System.Diagnostics;
using Xunit;

namespace SharpEmu.Libs.Tests.Ampr;

// The AMM commands run against a real guest address space, the way the title's submit does. The cases follow the
// AMM behaviour AnyPS5 tests: auto and direct maps, remaps and multimaps, protection changes, and PRT ranges.
[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class AmprAmmTests
{
    private const ulong Page = 0x4000;
    private const ulong AreaStart = 0x80_0000_0000UL;
    private const int CpuReadWrite = 0x03;
    private const int CpuGpuReadWrite = 0x33;
    private const int CpuRead = 0x01;
    private const int GpuRead = 0x10;
    private const int Einval = unchecked((int)0x80020016);
    private const int Eagain = unchecked((int)0x80020023);
    private const int Eperm = unchecked((int)0x80020001);
    private const int Efault = unchecked((int)0x8002000E);
    private const int Esrch = unchecked((int)0x80020003);
    private const ulong AmmRecordSize = 0x20;
    private const ulong AmmPrtRecordSize = 0x10;

    [AmmFact]
    public void AllocatePaForPrtBacksTheRangeSoItCanBeWrittenAndRead()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x400_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x20 * Page));
        amm.Submit();

        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();

        amm.Write(prt, 0x1122);
        amm.Write(prt + 0x10 * Page - 8, 0x3344);
        Assert.Equal(0x1122UL, amm.Read(prt));
        Assert.Equal(0x3344UL, amm.Read(prt + 0x10 * Page - 8));
    }

    // The failing title call: a 400 MiB range at 0x8400000000 followed by a copy into it.
    [AmmFact]
    public void AllocatePaForPrtBacksARangeWithoutAPrecedingMapAsPrt()
    {
        using var amm = new AmmHarness(backingBytes: 0x1000_0000);
        amm.RequireArea();

        amm.Give(0x800_0000, auto: true);
        var range = 0x84_0000_0000UL;
        var size = 0x400_0000UL;

        amm.Record(c => c.AllocatePaForPrt(range, size, 0, CpuReadWrite));
        amm.Submit();

        amm.Write(range, 0xAB);
        amm.Write(range + size - 8, 0xCD);
        Assert.Equal(0xABUL, amm.Read(range));
        Assert.Equal(0xCDUL, amm.Read(range + size - 8));
    }

    [AmmFact]
    public void AllocatePaForPrtFailsAsAWholeWhenThePoolIsTooSmall()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var prt = AreaStart + 0x500_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x400 * Page));
        amm.Submit();

        amm.Record(c => c.AllocatePaForPrt(prt, 0x200 * Page, 0, CpuReadWrite));
        Assert.Equal(Eagain, amm.Submit(expect: Eagain));

        Assert.False(amm.TryRead(prt, out _));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x80 * Page, 0, CpuReadWrite));
        amm.Submit();
        amm.Write(prt, 7);
        Assert.Equal(7UL, amm.Read(prt));
    }

    [AmmFact]
    public void UnmapToPrtReturnsBackedPagesToThePoolAndKeepsTheRangePrt()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x600_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x100 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x100 * Page, 0, CpuReadWrite));
        amm.Submit();
        amm.Write(prt, 1);

        amm.Record(c => c.UnmapToPrt(prt, 0x100 * Page));
        amm.Submit();
        Assert.False(amm.TryRead(prt, out _));

        // The pool has its pages back, and the range is still PRT so it can be backed again.
        amm.Record(c => c.AllocatePaForPrt(prt + 0x100 * Page, 0x100 * Page, 0, CpuReadWrite));
        amm.Submit();
        amm.Write(prt + 0x100 * Page, 2);
        Assert.Equal(2UL, amm.Read(prt + 0x100 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x100 * Page, 0, CpuReadWrite));
        Assert.Equal(Eagain, amm.Submit(expect: Eagain));
    }

    [AmmFact]
    public void UnmapToPrtOnARangeThatIsNotPrtFails()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var range = AreaStart + 0x700_0000;
        amm.Record(c => c.Map(range, 4 * Page, 0, CpuReadWrite));
        amm.Submit();

        amm.Record(c => c.UnmapToPrt(range, 4 * Page));

        Assert.Equal(Einval, amm.Submit(expect: Einval));
    }

    [AmmFact]
    public void AnAllocateOverBackedPagesChangesTheirProtectionAndBacksTheRest()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var prt = AreaStart + 0x800_0000;
        amm.Record(c => c.MapAsPrt(prt, 8 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt + 2 * Page, 2 * Page, 0, CpuRead));
        amm.Submit();
        amm.Record(c => c.AllocatePaForPrt(prt, 6 * Page, 0, CpuReadWrite));
        amm.Submit();

        for (ulong i = 0; i < 6; i++)
        {
            amm.Write(prt + i * Page, 0x10 + i);
        }

        for (ulong i = 0; i < 6; i++)
        {
            Assert.Equal(0x10 + i, amm.Read(prt + i * Page));
        }

        Assert.False(amm.TryRead(prt + 6 * Page, out _));
    }

    [AmmFact]
    public void RemapIntoPrtMovesTheSourcePagesIntoAPrtRange()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var prt = AreaStart + 0x900_0000;
        var source = AreaStart + 0x910_0000;
        amm.Record(c => c.MapAsPrt(prt, 4 * Page));
        amm.Record(c => c.Map(source, Page, 0, CpuReadWrite));
        amm.Submit();
        amm.Write(source, 0x88);

        amm.Record(c => c.RemapIntoPrt(prt + 3 * Page, source, Page, CpuReadWrite));
        amm.Submit();

        Assert.Equal(0x88UL, amm.Read(prt + 3 * Page));
        Assert.False(amm.TryRead(source, out _));
        // The destination is still PRT, so UnmapToPrt accepts it.
        amm.Record(c => c.UnmapToPrt(prt + 3 * Page, Page));
        amm.Submit();
    }

    [AmmFact]
    public void RemapIntoPrtNeedsAPrtDestination()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var dest = AreaStart + 0xA00_0000;
        var source = AreaStart + 0xA10_0000;
        amm.Record(c => c.Map(source, Page, 0, CpuReadWrite));
        amm.Submit();

        amm.Record(c => c.RemapIntoPrt(dest, source, Page, CpuReadWrite));

        Assert.Equal(Einval, amm.Submit(expect: Einval));
        amm.Write(source, 5);
    }

    [AmmFact]
    public void RemapMovesPagesAndKeepsTheirContent()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var source = AreaStart + 0xB00_0000;
        var dest = AreaStart + 0xB10_0000;
        amm.Record(c => c.Map(source, 2 * Page, 0, CpuReadWrite));
        amm.Submit();
        amm.Write(source, 0xA1);
        amm.Write(source + Page, 0xA2);

        amm.Record(c => c.Remap(dest, source, 2 * Page, CpuReadWrite));
        amm.Submit();

        Assert.Equal(0xA1UL, amm.Read(dest));
        Assert.Equal(0xA2UL, amm.Read(dest + Page));
        Assert.False(amm.TryRead(source, out _));
        // Moving keeps the pool as it was: nothing was freed or taken.
        amm.Record(c => c.Map(AreaStart + 0xB40_0000, 0x7E * Page, 0, CpuReadWrite));
        amm.Submit();
        amm.Write(AreaStart + 0xB40_0000 + 0x7D * Page, 3);
    }

    [AmmFact]
    public void RemapOntoItselfChangesTheProtectionOnly()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var range = AreaStart + 0xB80_0000;
        amm.Record(c => c.Map(range, Page, 0, CpuReadWrite));
        amm.Submit();
        amm.Write(range, 0x42);

        amm.Record(c => c.Remap(range, range, Page, CpuRead));
        amm.Submit();

        Assert.Equal(0x42UL, amm.Read(range));
        Assert.Equal(CpuRead, amm.Protection(range));
    }

    [AmmFact]
    public void MultiMapMapsTheSamePagesAtASecondAddress()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var source = AreaStart + 0xC00_0000;
        var alias = AreaStart + 0xC10_0000;
        amm.Record(c => c.Map(source, Page, 0, CpuReadWrite));
        amm.Record(c => c.MultiMap(alias, source, Page, CpuReadWrite));
        amm.Submit();

        amm.Write(source, 0xA1);

        Assert.Equal(0xA1UL, amm.Read(alias));
        amm.Write(alias, 0xB1);
        Assert.Equal(0xB1UL, amm.Read(source));
    }

    // The pages go back to the pool only when the last view of them is unmapped.
    [AmmFact]
    public void AMultiMappedPageStaysOutOfThePoolUntilEveryViewIsUnmapped()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var source = AreaStart + 0xD00_0000;
        var alias = AreaStart + 0xD10_0000;
        var fill = AreaStart + 0xD20_0000;
        // All but one page of the pool is taken by the map below.
        amm.Record(c => c.Map(fill, 0x7F * Page, 0, CpuReadWrite));
        amm.Record(c => c.Map(source, Page, 0, CpuReadWrite));
        amm.Record(c => c.MultiMap(alias, source, Page, CpuReadWrite));
        amm.Submit();
        amm.Write(source, 0xC1);

        amm.Record(c => c.Unmap(source, Page));
        amm.Submit();
        amm.Record(c => c.Map(AreaStart + 0xD80_0000, Page, 0, CpuReadWrite));
        Assert.Equal(Eagain, amm.Submit(expect: Eagain));
        Assert.Equal(0xC1UL, amm.Read(alias));

        amm.Record(c => c.Unmap(alias, Page));
        amm.Record(c => c.Map(AreaStart + 0xD80_0000, Page, 0, CpuReadWrite));
        amm.Submit();
    }

    [AmmFact]
    public void MultiMapOverItsOwnSourceIsRejected()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var source = AreaStart + 0xE00_0000;
        amm.Record(c => c.Map(source, 2 * Page, 0, CpuReadWrite));
        amm.Submit();

        amm.Record(c => c.MultiMap(source + Page, source, 2 * Page, CpuReadWrite));

        Assert.Equal(Einval, amm.Submit(expect: Einval));
    }

    [AmmFact]
    public void ModifyProtectReplacesOnlyTheMaskedBits()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var range = AreaStart + 0xF00_0000;
        amm.Record(c => c.Map(range, 4 * Page, 0, CpuGpuReadWrite));
        amm.Submit();
        amm.Write(range, 9);

        // Clearing the CPU write bit leaves the GPU bits and the CPU read access.
        amm.Record(c => c.ModifyProtect(range + Page, 2 * Page, 0x00, 0x02));
        amm.Submit();

        Assert.Equal(CpuGpuReadWrite, amm.Protection(range));
        Assert.Equal(0x31, amm.Protection(range + Page));
        Assert.Equal(0x31, amm.Protection(range + 2 * Page));
        Assert.True(amm.TryRead(range + Page, out _));
        Assert.Equal(CpuGpuReadWrite, amm.Protection(range + 3 * Page));
    }

    [AmmFact]
    public void ModifyMtypeProtectChangesTheProtectionOfAMappedRange()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var range = AreaStart + 0xF80_0000;
        amm.Record(c => c.Map(range, 2 * Page, 0, CpuReadWrite));
        amm.Submit();

        amm.Record(c => c.ModifyMtypeProtect(range, 2 * Page, 3, CpuRead, 0x03));
        amm.Submit();

        Assert.True(amm.TryRead(range, out _));
        Assert.Equal(CpuRead, amm.Protection(range));
        Assert.Equal(CpuRead, amm.Protection(range + Page));
    }

    [AmmFact]
    public void ModifyProtectOnAnUnmappedRangeFails()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var range = AreaStart + 0xFC0_0000;
        amm.Record(c => c.Map(range, Page, 0, CpuReadWrite));
        amm.Submit();

        amm.Record(c => c.ModifyProtect(range, 2 * Page, CpuRead, 0x03));

        Assert.Equal(Einval, amm.Submit(expect: Einval));
    }

    [AmmFact]
    public void MapDirectMapsTheNamedDirectMemoryAndUnmapReleasesIt()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        var direct = amm.Give(0x20_0000, auto: false);
        var range = AreaStart + 0x1000_0000;
        amm.Record(c => c.MapDirect(range, direct, 2 * Page, 0, CpuReadWrite));
        amm.Submit();
        amm.Write(range, 0x77);
        Assert.Equal(0x77UL, amm.Read(range));

        amm.Record(c => c.Unmap(range, 2 * Page));
        amm.Submit();

        Assert.False(amm.TryRead(range, out _));
    }

    [AmmFact]
    public void AMapOverMappedPagesReplacesThemAndReturnsTheirPages()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var range = AreaStart + 0x1100_0000;
        amm.Record(c => c.Map(range, 0x80 * Page, 0, CpuReadWrite));
        amm.Submit();

        // The second map needs the same pages, so the first has to return them.
        amm.Record(c => c.Map(range, 0x80 * Page, 0, CpuReadWrite));
        amm.Submit();

        amm.Write(range + 0x7F * Page, 6);
    }

    [AmmFact]
    public void AnUnmapInTheMiddleOfAMapKeepsTheRest()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var range = AreaStart + 0x1200_0000;
        amm.Record(c => c.Map(range, 6 * Page, 0, CpuReadWrite));
        amm.Submit();
        amm.Write(range, 1);
        amm.Write(range + 5 * Page, 5);

        amm.Record(c => c.Unmap(range + 2 * Page, 2 * Page));
        amm.Submit();

        Assert.Equal(1UL, amm.Read(range));
        Assert.Equal(5UL, amm.Read(range + 5 * Page));
        Assert.False(amm.TryRead(range + 2 * Page, out _));
        Assert.False(amm.TryRead(range + 3 * Page, out _));
    }

    [AmmFact]
    public void EveryRecordedCommandTakesOneRecordAndTheMeasureCallsAgree()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var a = AreaStart + 0x1300_0000;
        var b = AreaStart + 0x1310_0000;
        var recorders = new (Action<AmmHarness.Commands> Record, ulong Size)[]
        {
            (c => c.Map(a, Page, 0, CpuReadWrite), AmmRecordSize),
            (c => c.MapWithGpuMaskId(a, Page, 0, CpuReadWrite, 1), AmmRecordSize),
            (c => c.MapDirect(a, 0, Page, 0, CpuReadWrite), 48),
            (c => c.MapDirectWithGpuMaskId(a, 0, Page, 0, CpuReadWrite), 48),
            (c => c.Unmap(a, Page), AmmRecordSize),
            (c => c.Remap(b, a, Page, CpuReadWrite), AmmRecordSize),
            (c => c.RemapWithGpuMaskId(b, a, Page, CpuReadWrite, 1), AmmRecordSize),
            (c => c.MultiMap(b, a, Page, CpuReadWrite), AmmRecordSize),
            (c => c.MultiMapWithGpuMaskId(b, a, Page, CpuReadWrite, 1), AmmRecordSize),
            (c => c.ModifyProtect(a, Page, CpuRead, 3), AmmRecordSize),
            (c => c.ModifyProtectWithGpuMaskId(a, Page, CpuRead, 3, 1), AmmRecordSize),
            (c => c.ModifyMtypeProtect(a, Page, 1, CpuRead, 3), AmmRecordSize),
            (c => c.ModifyMtypeProtectWithGpuMaskId(a, Page, 1, CpuRead, 3, 1), AmmRecordSize),
            (c => c.MapAsPrt(a, Page), 12),
            (c => c.AllocatePaForPrt(a, Page, 0, CpuReadWrite), AmmPrtRecordSize),
            (c => c.RemapIntoPrt(b, a, Page, CpuReadWrite), AmmRecordSize),
            (c => c.UnmapToPrt(a, Page), 12),
        };
        foreach (var (record, size) in recorders)
        {
            var before = amm.Offset;
            var commands = amm.Count;
            amm.Record(record);
            Assert.Equal(size, amm.Offset - before);
            Assert.Equal(commands + 1, amm.Count);
        }

        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeMap, a, Page, 0, CpuReadWrite));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeMapWithGpuMaskId, a, Page, 0, CpuReadWrite, 1));
        Assert.Equal(48, amm.Measure(AmprExports.AmmMeasureCommandSizeMapDirect, a, 0, Page, 0, CpuReadWrite));
        Assert.Equal(48, amm.Measure(AmprExports.AmmMeasureCommandSizeMapDirectWithGpuMaskId, a, 0, Page, 0, CpuReadWrite, 1));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeUnmap, a, Page));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeRemap, b, a, Page, CpuReadWrite));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeRemapWithGpuMaskId, b, a, Page, CpuReadWrite, 1));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeMultiMap, b, a, Page, CpuReadWrite));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeMultiMapWithGpuMaskId, b, a, Page, CpuReadWrite, 1));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeModifyProtect, a, Page, CpuRead, 3));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeModifyProtectWithGpuMaskId, a, Page, CpuRead, 3, 1));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeModifyMtypeProtect, a, Page, 1, CpuRead, 3));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeModifyMtypeProtectWithGpuMaskId, a, Page, 1, CpuRead, 3, 1));
        Assert.Equal(12, amm.Measure(AmprExports.AmmMeasureCommandSizeMapAsPrt, a, Page));
        Assert.Equal((int)AmmPrtRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeAllocatePaForPrt, a, Page, 0, CpuReadWrite));
    }

    [AmmFact]
    public void MeasureCallsRejectWhatTheCommandsWouldReject()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        var a = AreaStart + 0x1400_0000;
        Assert.Equal(Einval, amm.Measure(AmprExports.AmmMeasureCommandSizeMap, a, Page, 0, 0x04));
        Assert.Equal(Einval, amm.Measure(AmprExports.AmmMeasureCommandSizeMap, a, Page, 0, 0x400));
        Assert.Equal(Einval, amm.Measure(AmprExports.AmmMeasureCommandSizeMapWithGpuMaskId, a + 8, Page, 0, CpuReadWrite, 0));
        Assert.Equal(Einval, amm.Measure(AmprExports.AmmMeasureCommandSizeMapDirect, a, 8, Page, 0, CpuReadWrite));
        Assert.Equal(Einval, amm.Measure(AmprExports.AmmMeasureCommandSizeUnmap, a, 0));
        Assert.Equal(Einval, amm.Measure(AmprExports.AmmMeasureCommandSizeUnmap, 0, Page));
        Assert.Equal(Einval, amm.Measure(AmprExports.AmmMeasureCommandSizeMapAsPrt, a, Page + 8));
        Assert.Equal(Einval, amm.Measure(AmprExports.AmmMeasureCommandSizeAllocatePaForPrt, a, Page, 0, 0x08));
        Assert.Equal(Einval, amm.Measure(AmprExports.AmmMeasureCommandSizeRemap, a, a + 8, Page, CpuReadWrite));
        Assert.Equal(Einval, amm.Measure(AmprExports.AmmMeasureCommandSizeMultiMap, a, a + Page, Page, 0x04));
        Assert.Equal(Einval, amm.Measure(AmprExports.AmmMeasureCommandSizeModifyProtect, a, Page, CpuRead, 0x04));
        Assert.Equal(Einval, amm.Measure(AmprExports.AmmMeasureCommandSizeModifyMtypeProtect, a, Page, 1, 0x04, 3));
    }

    [AmmFact]
    public void InvalidArgumentsAreRejectedWithoutRecording()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        var a = AreaStart + 0x1500_0000;
        var offset = amm.Offset;
        Assert.Equal(Einval, amm.Record(c => c.MapAsPrt(a + 8, Page), allowFailure: true));
        Assert.Equal(Einval, amm.Record(c => c.MapAsPrt(a, 0), allowFailure: true));
        Assert.Equal(Einval, amm.Record(c => c.MapAsPrt(0x1000_0000, Page), allowFailure: true));
        Assert.Equal(Einval, amm.Record(c => c.AllocatePaForPrt(a, Page, 0, 0x04), allowFailure: true));
        Assert.Equal(Einval, amm.Record(c => c.AllocatePaForPrt(a, Page, 0, 0x404), allowFailure: true));
        Assert.Equal(Einval, amm.Record(c => c.AllocatePaForPrt(a, 0, 0, CpuReadWrite), allowFailure: true));
        Assert.Equal(Einval, amm.Record(c => c.RemapIntoPrt(a, a + Page + 8, Page, CpuReadWrite), allowFailure: true));
        Assert.Equal(Einval, amm.Record(c => c.RemapIntoPrt(a, a + Page, Page, 0x04), allowFailure: true));
        Assert.Equal(Einval, amm.Record(c => c.UnmapToPrt(a, Page + 8), allowFailure: true));
        Assert.Equal(Einval, amm.Record(c => c.Remap(a, a + Page, 0, CpuReadWrite), allowFailure: true));
        Assert.Equal(Einval, amm.Record(c => c.ModifyProtect(a, Page, 0x04, 3), allowFailure: true));
        Assert.Equal(Einval, amm.Record(c => c.ModifyProtect(a, Page, CpuRead, 0x08), allowFailure: true));
        Assert.Equal(offset, amm.Offset);
        Assert.Equal(0UL, amm.Count);
    }

    [AmmFact]
    public void AnUnboundBufferIsPermissionDenied()
    {
        using var amm = new AmmHarness(bindBuffer: false);
        amm.RequireArea();

        var a = AreaStart + 0x1600_0000;
        Assert.Equal(Eperm, amm.Record(c => c.MapAsPrt(a, Page), allowFailure: true));
        Assert.Equal(Eperm, amm.Record(c => c.AllocatePaForPrt(a, Page, 0, CpuReadWrite), allowFailure: true));
        Assert.Equal(Eperm, amm.Record(c => c.UnmapToPrt(a, Page), allowFailure: true));
        Assert.Equal(Eperm, amm.Record(c => c.RemapIntoPrt(a, a + Page, Page, CpuReadWrite), allowFailure: true));
    }

    [AmmFact]
    public void AmmUsageStatsReportTheEmptyPagePool()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        Assert.Equal(Einval, amm.UsageStats(0));
        Assert.Equal(Efault, amm.UsageStats(0x10));
        var stats = amm.Scratch;
        amm.Context.TryWriteUInt64(stats, 0x19);
        Assert.Equal(Einval, amm.UsageStats(stats));

        amm.Context.TryWriteUInt64(stats, 0x18);
        amm.Context.TryWriteUInt64(stats + 8, 0xDEADBEEF);
        amm.Context.TryWriteUInt64(stats + 16, 0xDEADBEEF);
        Assert.Equal(0, amm.UsageStats(stats));
        Assert.Equal(0x18UL, amm.Read(stats));
        Assert.Equal(512UL, amm.Read(stats + 8) & 0xFFFF);
        Assert.Equal(0UL, amm.Read(stats + 8) >> 16);
        Assert.Equal(7UL, amm.Read(stats + 16) & 0xFFFFFFFF);

        // A smaller structure is written only as far as it reaches.
        amm.Context.TryWriteUInt64(stats, 0x8);
        amm.Context.TryWriteUInt64(stats + 8, 0xDEADBEEF);
        Assert.Equal(0, amm.UsageStats(stats));
        Assert.Equal(0x8UL, amm.Read(stats));
        Assert.Equal(0xDEADBEEFUL, amm.Read(stats + 8));
    }

    [AmmFact]
    public void SubmitVariantsReportAnIdThatWaitAccepts()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var range = AreaStart + 0x1700_0000;
        amm.Record(c => c.Map(range, Page, 0, CpuReadWrite));

        var id = amm.SubmitWithId(variant: 3);
        Assert.NotEqual(0u, id);
        Assert.Equal(0, amm.Wait(id));
        Assert.Equal(Esrch, amm.Wait(id + 1000));
        Assert.Equal(Esrch, amm.Wait(0));

        amm.Write(range, 4);
        var second = amm.SubmitWithId(variant: 2);
        Assert.True(second > id);
        Assert.Equal(0, amm.Wait(second));
        Assert.Equal(0, amm.PreviousSubmitResult);

        Assert.Equal(Efault, amm.SubmitWithBadId(variant: 3));
        Assert.Equal(Efault, amm.SubmitWithBadId(variant: 2));

        // A refused submission has no result.
        amm.Context.TryWriteUInt64(amm.Scratch + 0x100, 7);
        amm.Context[CpuRegister.Rdx] = 3;
        Assert.Equal(Einval, AmprExports.AmmSubmitCommandBuffer2(amm.Context));
        Assert.Equal(7UL, amm.Read(amm.Scratch + 0x100));
    }

    [AmmFact]
    public void AFailedCommandIsReportedBySubmitVariant2()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        amm.Record(c => c.UnmapToPrt(AreaStart + 0x1800_0000, Page));

        amm.SubmitWithId(variant: 2);

        Assert.Equal(Einval, amm.PreviousSubmitResult);
    }

    [AmmFact]
    public void SetPageTablePoolThresholdSucceeds()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Context[CpuRegister.Rdi] = 50;
        Assert.Equal(0, AmprExports.AmmSetPageTablePoolOccupancyNotificationThreshold(amm.Context));
    }

    // The aliasing refcount must not lose pages when a title maps, aliases and unmaps in different orders.
    [AmmFact]
    public void RemapKeepsPoolReferencesWhenSourceAndAliasMove()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x20_0000, auto: true);
        var source = AreaStart + 0x1900_0000;
        var alias = AreaStart + 0x1910_0000;
        var fill = AreaStart + 0x1920_0000;
        amm.Record(c => c.Map(fill, 0x7F * Page, 0, CpuReadWrite));
        amm.Record(c => c.Map(source, Page, 0, CpuReadWrite));
        amm.Record(c => c.MultiMap(alias, source, Page, CpuReadWrite));
        amm.Submit();
        amm.Write(source, 0xA1);

        // Moving the source onto the alias leaves one view of the page.
        amm.Record(c => c.Remap(alias, source, Page, CpuReadWrite));
        amm.Submit();
        Assert.Equal(0xA1UL, amm.Read(alias));
        Assert.False(amm.TryRead(source, out _));
        amm.Record(c => c.Map(source, Page, 0, CpuReadWrite));
        Assert.Equal(Eagain, amm.Submit(expect: Eagain));

        amm.Record(c => c.Unmap(alias, Page));
        amm.Record(c => c.Map(source, Page, 0, CpuReadWrite));
        amm.Submit();
        amm.Write(source, 0xC1);
        Assert.Equal(0xC1UL, amm.Read(source));
    }

    [AmmFact]
    public void DeviceReadsRemainingAliasUntilLastPhysicalPageHolderIsUnmapped()
    {
        // Reserve the fixed guest aperture before the Vulkan driver or validation layer allocates host VA.
        using var amm = new AmmHarness();
        amm.RequireArea();
        using var device = new HeadlessVulkanFixture();
        if (!GatePrerequisites.Ready(device.Vulkan)) return;

        using var gpu = new CacheHarness(device.Vulkan!, backing: _ => (IGuestBackedSpace)amm.Context.Memory);
        ulong ReadOnDevice(ulong address)
        {
            var source = gpu.Worker.Run(() => gpu.Cache.ObtainBufferForImage(address, sizeof(ulong)));
            return BinaryPrimitives.ReadUInt64LittleEndian(gpu.ReadBack(source.Buffer, source.Offset, sizeof(ulong)));
        }

        const ulong original = AreaStart + 0x1900_0000, alias = original + 0x100000, next = alias + 0x100000;
        amm.Give(0x20_0000, auto: true);
        amm.Record(c => c.Map(next + 0x100000, 0x7F * Page, 0, CpuGpuReadWrite));
        amm.Record(c => c.Map(original, Page, 0, CpuGpuReadWrite));
        amm.Record(c => c.MultiMap(alias, original, Page, CpuGpuReadWrite));
        amm.Submit();
        amm.Write(original, 0xAABBCCDDEEFF0011UL);
        amm.Record(c => c.Unmap(original, Page));
        amm.Submit();
        amm.Record(c => c.Map(next, Page, 0, CpuGpuReadWrite));
        Assert.Equal(Eagain, amm.Submit(expect: Eagain));
        Assert.Equal(0xAABBCCDDEEFF0011UL, ReadOnDevice(alias));
        amm.Record(c => c.Unmap(alias, Page));
        amm.Record(c => c.Map(next, Page, 0, CpuGpuReadWrite));
        amm.Submit();
        amm.Write(next, 0x5544332211007766UL);
        Assert.Equal(0x5544332211007766UL, ReadOnDevice(next));
        gpu.Shutdown();
    }

    [AmmFact]
    public void DeviceAmmBuffersKeepGpuWorkInOrderWithoutADrain()
    {
        const int count = 23;
        const ulong size = 65536, start = AreaStart + 0x4000000, fresh = start + 0x400000;
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x200000, auto: true);
        amm.Record(c => c.MapAsPrt(start, count * size));
        amm.Submit();
        using var device = new HeadlessVulkanFixture();
        if (!GatePrerequisites.Ready(device.Vulkan)) return;
        using var gpu = new CacheHarness(device.Vulkan!, memory: (PhysicalVirtualMemory)amm.Context.Memory);
        // What a buffer maps gets its owners, as in a session: making them adds no drain.
        gpu.Cache.GpuMemory = gpu.Gpu;
        var relay = new MappingTestRelay(gpu);
        gpu.Gpu.AttachGpuQueue(relay, gpu.Scheduler);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(gpu.Gpu);
        try
        {
            for (ulong i = 0; i < count; i++) amm.Record(c => c.AllocatePaForPrt(start + i * size, size, 0, CpuGpuReadWrite));
            amm.Submit();
            var direct = relay.TakeCounts();
            const uint sentinel = 0xABCD7654;
            amm.Write(start, sentinel);
            // The GPU has not run this copy when its source is unmapped.
            gpu.Worker.Run(() => gpu.Cache.CopyBuffer(64, start, 4, dstGds: true, srcGds: false));
            for (ulong i = 0; i < count; i++)
            {
                if (i % 2 == 0) amm.Record(c => c.UnmapToPrt(start + i * size, size));
                else amm.Record(c => c.AllocatePaForPrt(fresh + i * size, size, 0, CpuGpuReadWrite));
                if (i == 10) amm.Record(c => c.Counter(117, 87));
            }
            amm.Submit();
            var mixed = relay.TakeCounts();
            Assert.Equal(sentinel, BinaryPrimitives.ReadUInt32LittleEndian(gpu.ReadBack(gpu.Cache.GdsBuffer, 64, 4)));
            Assert.Equal(87UL, AmprExports.ReadCounter(117, 1));
            for (ulong i = 0; i < count; i++)
            {
                Assert.Equal(i % 2 != 0, gpu.Gpu.Covers(start + i * size, 4));
                Assert.Equal(i % 2 != 0, gpu.Gpu.Covers(fresh + i * size, 4));
            }

            amm.Write(fresh + size, 0x12345678);
            var bound = gpu.Worker.Run(() => gpu.Cache.ObtainBufferForImage(fresh + size, 4));
            Assert.Equal(0x12345678u, BinaryPrimitives.ReadUInt32LittleEndian(gpu.ReadBack(bound.Buffer, bound.Offset, 4)));
            for (ulong i = 1; i < count; i += 2)
            {
                amm.Record(c => c.Unmap(start + i * size, size));
                amm.Record(c => c.Unmap(fresh + i * size, size));
            }
            amm.Submit();
            var unmaps = relay.TakeCounts();
            Assert.Equal((0, 0UL), direct);
            Assert.Equal((1, 0UL), mixed);
            Assert.Equal((1, 0UL), unmaps);

            // A second map of the same initially fresh address replaces the first map.
            amm.Record(c => c.Map(fresh, size, 0, CpuGpuReadWrite));
            amm.Record(c => c.Map(fresh, size, 0, CpuGpuReadWrite));
            amm.Submit();
            Assert.Equal((1, 0UL), relay.TakeCounts());

            amm.Record(c => c.Unmap(fresh, size));
            amm.Record(c => c.Counter(117, 88));
            var failingOffset = (uint)amm.Offset;
            amm.Record(c => c.UnmapToPrt(fresh, size));
            amm.Record(c => c.Counter(117, 89));
            Assert.Equal(0, AmprExports.SubmitCommandBuffer(amm.Context, amm.CommandBuffer, AmprExports.AmprEngine.Amm, 0, null, out var failed));
            Assert.True(failed!.Wait(ReadBuffers.Timeout));
            Assert.Equal(Einval, failed.ExecutionResult);
            Assert.Equal(failingOffset, failed.ErrorOffset);
            Assert.Equal(88UL, AmprExports.ReadCounter(117, 1));
        }
        finally { GuestGpuMemoryHook.Attach(previous); }
    }

    // An unmap passes a completion that is held back where nothing has to land in guest memory that somebody can read afterwards: an auto
    // page only waits for the bytes that are known to come. Of direct memory only an uncached range passes, and only a presentation.
    [AmmTheory]
    [InlineData(true, false, false, "presentation")]
    [InlineData(true, true, false, "presentation")]
    [InlineData(true, false, true, "presentation")]
    [InlineData(true, false, false, "")]
    [InlineData(false, false, false, "")]
    [InlineData(false, true, false, "")]
    [InlineData(false, false, true, "")]
    [InlineData(false, true, false, "written")]
    [InlineData(false, true, false, "label")]
    [InlineData(false, false, true, "readback")]
    [InlineData(false, true, false, "alias")]
    public async Task AnUnmapWaitsOnlyForWhatHasToLandInItsPages(bool direct, bool buffer, bool image, string pending)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        const ulong address = AreaStart + 0x800000;
        var offset = amm.Give(0x200000, auto: !direct);
        using var device = new HeadlessVulkanFixture();
        if (!GatePrerequisites.Ready(device.Vulkan)) return;
        using var gpu = new CacheHarness(device.Vulkan!, memory: (PhysicalVirtualMemory)amm.Context.Memory);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var atRelay = new ManualResetEventSlim();
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(gpu.Gpu);
        try
        {
            if (direct) amm.Record(c => c.MapDirect(address, offset, Page, 0, CpuGpuReadWrite));
            else amm.Record(c => c.Map(address, Page, 0, CpuGpuReadWrite));
            if (pending == "alias") amm.Record(c => c.MultiMap(address + Page, address, Page, CpuReadWrite));
            amm.Submit();
            var request = ImageCacheTestSupport.Color32(address);
            var acquired = image ? gpu.Acquire(ref request) : default;
            if (pending == "label") gpu.Cache.HasGuestPublication = (from, size) => from <= address && address < from + size;
            gpu.Worker.Run(() =>
            {
                if (buffer) _ = gpu.Cache.FindBuffer(address, Page);
                Assert.Equal(!buffer && !image, gpu.Gpu.IsRangeUncached(address, Page));
                gpu.Scheduler.QueuePriorityCompletionAction(() =>
                {
                    entered.Set();
                    release.Wait();
                }, presentation: pending == "presentation");
                if (pending == "written") gpu.Cache.CopyBuffer(address, 64, 4, dstGds: false, srcGds: true);
                if (pending == "readback")
                {
                    Assert.True(gpu.Images.TryClearImageFromBuffer(address, request.Description.Data.Size, 0x11111111u));
                    Assert.True(gpu.Images.TryDownloadForTest(acquired));
                }

                gpu.Scheduler.Flush();
            });
            Assert.True(entered.Wait(ReadBuffers.Timeout));
            var relay = new MappingTestRelay(gpu) { Requested = atRelay.Set };
            gpu.Gpu.AttachGpuQueue(relay, gpu.Scheduler);
            amm.Record(c => c.Unmap(address, Page));
            var unmap = Task.Run(() => amm.Submit());
            bool passed;
            try
            {
                Assert.True(atRelay.Wait(ReadBuffers.Timeout));
                passed = await Task.WhenAny(unmap, Task.Delay(300)) == unmap;
            }
            finally
            {
                release.Set();
                await unmap.WaitAsync(ReadBuffers.Timeout);
            }
            var (relays, drainedTicks) = relay.TakeCounts();
            Assert.Equal(1, relays);
            Assert.Equal(direct ? pending == "presentation" && !buffer && !image : pending == "", passed);
            Assert.Equal(!passed, drainedTicks > 0);
            Assert.False(amm.TryRead(address, out _));
        }
        finally
        {
            release.Set();
            GuestGpuMemoryHook.Attach(previous);
        }
    }

    [AmmFact]
    public async Task PendingAmmRelayLetsAConcurrentGpuSubmissionFinish()
    {
        const ulong address = AreaStart + 0x900000;
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x200000, auto: true);
        using var device = new HeadlessVulkanFixture();
        if (!GatePrerequisites.Ready(device.Vulkan)) return;
        using var gpu = new CacheHarness(device.Vulkan!, memory: (PhysicalVirtualMemory)amm.Context.Memory);
        using var started = new ManualResetEventSlim();
        using var requested = new ManualResetEventSlim();
        var relay = new MappingTestRelay(gpu) { Requested = requested.Set };
        gpu.Gpu.AttachGpuQueue(relay, gpu.Scheduler);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(gpu.Gpu);
        try
        {
            amm.Record(c => c.Map(address, Page, 0, CpuGpuReadWrite));
            amm.Submit();
            amm.Write(address, 0x8912ABCD);
            amm.Record(c => c.Unmap(address, Page));
            var giveContext = new CpuContext(amm.Context.Memory, Generation.Gen5);
            giveContext[CpuRegister.Rsi] = 0x8000000;
            giveContext[CpuRegister.Rdx] = giveContext[CpuRegister.Rcx] = 0x200000;
            giveContext[CpuRegister.R8] = 1;
            giveContext[CpuRegister.R9] = amm.Scratch + 0x200;
            var submission = Task.Run(() => gpu.Worker.Run(() =>
            {
                started.Set();
                Assert.True(requested.Wait(ReadBuffers.Timeout));
                // The concurrent submission depends on replenishing the AMM allocator.
                // Bound the wait so a lock inversion fails and the relay can unwind.
                var give = Task.Run(() => AmprExports.AmmGiveDirectMemory(giveContext));
                Assert.True(give.Wait(TimeSpan.FromSeconds(5)), "The AMM submit held an allocator lock across its relay.");
                Assert.Equal(0, give.Result);
                gpu.Cache.CopyBuffer(64, address, 4, dstGds: true, srcGds: false);
                gpu.Scheduler.Flush();
            }));
            Assert.True(started.Wait(ReadBuffers.Timeout));
            await Task.WhenAll(submission, Task.Run(() => amm.Submit())).WaitAsync(ReadBuffers.Timeout + ReadBuffers.Timeout);
            Assert.False(gpu.Gpu.Covers(address, 4));
            Assert.Equal(0x8912ABCDu, BinaryPrimitives.ReadUInt32LittleEndian(gpu.ReadBack(gpu.Cache.GdsBuffer, 64, 4)));
        }
        finally { GuestGpuMemoryHook.Attach(previous); }
    }

    [AmmFact]
    public void QueuedReadsWaitForSharedMappingsAcrossGuestThreadTrackers()
    {
        const int block = 65536;
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x1000000, auto: true);
        var physical = (PhysicalVirtualMemory)amm.Context.Memory;
        var mapper = new CpuContext(new TrackedCpuMemory(physical), Generation.Gen5);
        var reader = new CpuContext(new TrackedCpuMemory(physical), Generation.Gen5);
        using var reads = new ReadBuffers(amm, true, reader);
        using var device = new HeadlessVulkanFixture();
        if (!GatePrerequisites.Ready(device.Vulkan)) return;
        using var gpu = new CacheHarness(device.Vulkan!, memory: physical);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(gpu.Gpu);
        try
        {
            // First group replaces split backing. The second group commits three fresh ranges.
            int[] blocks = [11, 4, 3, 10, 30, 37];
            ulong Address(int i) => AreaStart + 0x2000000UL + (ulong)i * 0x400000;
            var payload = new byte[blocks.Max() * block];
            new System.Random(63).NextBytes(payload);
            uint file = reads.File("pages.bin", payload);
            amm.Record(c => c.MapAsPrt(Address(0), 0x1800000));
            void Commit(int range, int offset, int length) => amm.Record(c =>
                c.AllocatePaForPrt(Address(range) + (ulong)(offset * block), (ulong)(length * block), 0, CpuGpuReadWrite));
            void Unmap(int range, int offset, int length) => amm.Record(c =>
                c.UnmapToPrt(Address(range) + (ulong)(offset * block), (ulong)(length * block)));
            Commit(0, 0, 16);
            Unmap(0, 0, 16);
            Commit(0, 0, 8);
            Commit(0, 8, 2);
            Commit(0, 10, 2);
            Commit(1, 0, 3);
            for (int i = 0; i < 3; i++) Commit(2, i, 1);
            amm.Submit();

            var results = new List<int>();
            for (int first = 0; first < blocks.Length; first += 3)
            {
                if (first == 0)
                {
                    Unmap(0, 0, 8);
                    Unmap(0, 10, 2);
                    Unmap(0, 8, 2);
                    Unmap(1, 0, 3);
                    Unmap(2, 1, 1);
                    Unmap(2, 0, 1);
                    Unmap(2, 2, 1);
                }
                // Hold the mapper in the recorded interval after submission and before backing becomes visible.
                amm.Write(reads.Label, 0);
                reads.Wait(reads.Label, 1)(amm.Context, amm.CommandBuffer);
                for (int i = first; i < first + 3; i++) Commit(i, 0, blocks[i]);
                var mapping = amm.SubmitRaw(mapper);
                var pending = new List<AmprExports.AmprSubmission>();
                try
                {
                    Assert.False(mapping.IsCompleted);
                    for (int i = first; i < first + 3; i++)
                    {
                        var status = reads.Status + (ulong)i * 8;
                        pending.Add(reads.Submit((uint)i, 1, reads.Write(status, 1),
                            reads.Read(file, Address(i), (ulong)(blocks[i] * block)), reads.Write(status, 2)));
                    }
                    Assert.True(SpinWait.SpinUntil(() => amm.Read(reads.Status + (ulong)first * 8) != 0, ReadBuffers.Timeout));
                    // Let an incorrectly admitted worker reach the write while the destination is absent.
                    pending[^1].Wait(TimeSpan.FromMilliseconds(150));
                }
                finally { amm.Write(reads.Label, 1); }
                Assert.True(mapping.Wait(ReadBuffers.Timeout));
                Assert.Equal(0, mapping.ExecutionResult);
                foreach (var request in pending)
                {
                    Assert.True(request.Wait(ReadBuffers.Timeout));
                    results.Add(request.ExecutionResult);
                }
            }
            Assert.Equal(new int[blocks.Length], results);
            for (int i = 0; i < blocks.Length; i++)
            {
                Assert.Equal(2UL, amm.Read(reads.Status + (ulong)i * 8));
                var length = (ulong)(blocks[i] * block);
                var view = gpu.Worker.Run(() => gpu.Cache.ObtainBufferForImage(Address(i), length));
                Assert.True(gpu.ReadBack(view.Buffer, view.Offset, length).AsSpan().SequenceEqual(payload.AsSpan(0, (int)length)));
            }
        }
        finally { GuestGpuMemoryHook.Attach(previous); }
    }

    [AmmFact]
    public async Task ASubmitOutsideTheMappingQueueCannotHoldAnAprRead()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, true);
        using var locked = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        const ulong active = AreaStart + 0x300000, destination = active + 4 * Page;
        amm.Give(0x200000, auto: true);
        amm.Record(c => c.Map(destination, Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("queued.bin", [1, 2, 3, 4]);
        var head = reads.Build(0, (ctx, buffer) => new AmmHarness.Commands(ctx, buffer).Map(active, Page, 0, CpuGpuReadWrite));
        amm.Record(c => c.Unmap(destination, Page));

        // Returns once the thread waits: the first inside the queue for the mapping lock, the second for the queue.
        static Task<AmprExports.AmprSubmission> SubmitAndWait(Func<AmprExports.AmprSubmission> submit)
        {
            var submitted = new TaskCompletionSource<AmprExports.AmprSubmission>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() => submitted.SetResult(submit())) { IsBackground = true };
            thread.Start();
            Assert.True(SpinWait.SpinUntil(() => (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, ReadBuffers.Timeout));
            return submitted.Task;
        }

        var holder = Task.Run(() => KernelMemoryCompatExports.TryRunNewMappings(() =>
        {
            locked.Set();
            return resume.Wait(ReadBuffers.Timeout);
        }, static () => 0, out _));
        List<Task<AmprExports.AmprSubmission>> mappings = [];
        AmprExports.AmprSubmission read;
        bool ranWhileQueueBusy;
        try
        {
            Assert.True(locked.Wait(ReadBuffers.Timeout));
            mappings.Add(SubmitAndWait(() =>
            {
                Assert.Equal(0, AmprExports.SubmitCommandBuffer(new CpuContext(amm.Context.Memory, Generation.Gen5), head,
                    AmprExports.AmprEngine.Amm, 0, null, out var run));
                Assert.True(run!.CompletedInline);
                return run;
            }));
            // The unmap has reached the contended queue lock. Its pages are still available to the APR queue.
            mappings.Add(SubmitAndWait(() => amm.SubmitRaw(new CpuContext(amm.Context.Memory, Generation.Gen5))));
            read = reads.Submit(1, 1, reads.Read(file, destination, 4), reads.Write(reads.Status, 2));
            ranWhileQueueBusy = read.Wait(TimeSpan.FromSeconds(2));
        }
        finally
        {
            resume.Set();
            Assert.True(await holder.WaitAsync(ReadBuffers.Timeout));
            foreach (var mapping in mappings)
            {
                var run = await mapping.WaitAsync(ReadBuffers.Timeout);
                Assert.True(run.Wait(ReadBuffers.Timeout));
                Assert.Equal(0, run.ExecutionResult);
            }
        }

        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.True(ranWhileQueueBusy, "APR waited for an unmap outside the AMM queue.");
        Assert.Equal(2UL, amm.Read(reads.Status));
    }

    // The title goes on while the GPU queue makes the change or a long buffer runs. The result comes when the buffer ends.
    [AmmTheory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task ASubmitDoesNotWaitForItsMappings(int commands)
    {
        const ulong start = AreaStart + 0x300000;
        using var amm = new AmmHarness();
        amm.RequireArea();
        using var device = new HeadlessVulkanFixture();
        if (!GatePrerequisites.Ready(device.Vulkan)) return;
        using var gpu = new CacheHarness(device.Vulkan!, memory: (PhysicalVirtualMemory)amm.Context.Memory);
        using var resume = new ManualResetEventSlim();
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(gpu.Gpu);
        try
        {
            amm.Give(0x200000, auto: true);
            for (var i = 0; i < commands; i++) amm.Record(c => c.Map(start + (ulong)i * Page, Page, 0, CpuGpuReadWrite));
            var maps = amm.SubmitRaw(amm.Context);
            Assert.True(maps.Wait(ReadBuffers.Timeout));
            Assert.Equal(commands == 1, maps.CompletedInline);

            gpu.Gpu.AttachGpuQueue(new MappingTestRelay(gpu) { Requested = () => Assert.True(resume.Wait(ReadBuffers.Timeout)) }, gpu.Scheduler);
            for (var i = 0; i < commands; i++) amm.Record(c => c.Unmap(start + (ulong)i * Page, Page));
            var failingOffset = (uint)amm.Offset;
            amm.Record(c => c.UnmapToPrt(start, Page));
            var id = amm.SubmitWithId(2);
            Assert.Equal(0, amm.PreviousSubmitResult);
            Assert.True(amm.TryRead(start, out _));
            resume.Set();
            Assert.Equal(0, await Task.Run(() => amm.Wait(id)).WaitAsync(ReadBuffers.Timeout));
            Assert.False(amm.TryRead(start, out _));
            Assert.Equal(unchecked((uint)Einval) | (ulong)failingOffset << 32, amm.Read(amm.Scratch + 0x100));
        }
        finally
        {
            resume.Set();
            GuestGpuMemoryHook.Attach(previous);
        }
    }

    // AMM memory gets its buffer owners when it is mapped: shaders reach it through device addresses before any binding
    // names it. A kernel direct map the GPU may write gets none then; its owners come from its bindings and the
    // device-address fault pass.
    [AmmFact]
    public void AnAmmMapGetsBufferOwnersWhenMappedAndAKernelGpuWriteMapDoesNot()
    {
        const ulong size = 0x200000, start = AreaStart + 0x800_0000, directOffset = 0x600_0000;
        using var amm = new AmmHarness();
        amm.RequireArea();
        amm.Give(size, auto: true);
        using var device = new HeadlessVulkanFixture();
        if (!GatePrerequisites.Ready(device.Vulkan)) return;
        using var gpu = new CacheHarness(device.Vulkan!, memory: (PhysicalVirtualMemory)amm.Context.Memory);
        gpu.Cache.GpuMemory = gpu.Gpu;
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(gpu.Gpu);
        try
        {
            amm.Record(c => c.Map(start, size, 0, CpuGpuReadWrite));
            amm.Submit();
            amm.Kernel.Allocate(directOffset, size);
            var direct = amm.Kernel.Map(directOffset, size);
            Assert.True(gpu.Gpu.Covers(start, size));
            Assert.True(gpu.Gpu.Covers(direct, size));
            gpu.Worker.Run(() =>
            {
                Assert.True(gpu.Cache.IsRegionRegistered(start, size));
                Assert.False(gpu.Cache.IsRegionRegistered(direct, size));
            });
        }
        finally { GuestGpuMemoryHook.Attach(previous); }
    }

    // Put real transfer work ahead of each relayed callback, like a concurrently recording render worker.
    private sealed class MappingTestRelay(CacheHarness gpu) : IGpuQueueRelay
    {
        private int _relays;
        private ulong _drained;
        public Action? Requested { get; init; }
        public bool IsGpuQueueThread => gpu.Worker.Relay.IsGpuQueueThread;
        public void Post(Action work) => gpu.Worker.Relay.Post(work);
        public void RunOnGpuQueue(Action work) => gpu.Worker.Relay.RunOnGpuQueue(work);
        public bool TryRunOnGpuQueue(Action work) => gpu.Worker.Relay.TryRunOnGpuQueue(work);
        public bool TryRunAfterPendingWork(Action work)
        {
            Requested?.Invoke();
            return gpu.Worker.Relay.TryRunAfterPendingWork(() => Run(work));
        }

        private void Run(Action work)
        {
            _relays++;
            gpu.Cache.GdsBuffer.Fill(0, 4, (uint)_relays);
            var tick = gpu.Scheduler.CurrentTick;
            work();
            _drained += gpu.Scheduler.CurrentTick - tick;
        }

        public (int, ulong) TakeCounts()
        {
            var counts = (_relays, _drained);
            _relays = 0;
            _drained = 0;
            return counts;
        }
    }

    // The AMM range is 256 GiB at 0x80_0000_0000 and the multimap range 32 GiB after it, as on AnyPS5. The
    // query takes four pointers: AMM start and end, multimap start and end.
    [Fact]
    public void GetVirtualAddressRangesWritesFourSeparatePointers()
    {
        using var amm = new AmmHarness();
        var ctx = amm.Context;
        var start = amm.Scratch + 0x100;
        var end = amm.Scratch + 0x200;
        var multimapStart = amm.Scratch + 0x300;
        var multimapEnd = amm.Scratch + 0x400;
        foreach (var slot in new[] { start, end, multimapStart, multimapEnd })
        {
            amm.Write(slot, 0xDEAD_BEEF_DEAD_BEEFUL);
            amm.Write(slot + 8, 0xDEAD_BEEF_DEAD_BEEFUL);
        }

        ctx[CpuRegister.Rdi] = start;
        ctx[CpuRegister.Rsi] = end;
        ctx[CpuRegister.Rdx] = multimapStart;
        ctx[CpuRegister.Rcx] = multimapEnd;
        Assert.Equal(0, AmprExports.AmmGetVirtualAddressRanges(ctx));

        Assert.Equal(0x80_0000_0000UL, amm.Read(start));
        Assert.Equal(0xC0_0000_0000UL, amm.Read(end));
        Assert.Equal(0xC0_0000_0000UL, amm.Read(multimapStart));
        Assert.Equal(0xC8_0000_0000UL, amm.Read(multimapEnd));
        // Nothing beyond each output qword is written.
        foreach (var slot in new[] { start, end, multimapStart, multimapEnd })
        {
            Assert.Equal(0xDEAD_BEEF_DEAD_BEEFUL, amm.Read(slot + 8));
        }
    }

    [Fact]
    public void GetVirtualAddressRangesRejectsANullOutputPointer()
    {
        using var amm = new AmmHarness();
        var ctx = amm.Context;
        var slots = new[] { amm.Scratch + 0x100, amm.Scratch + 0x200, amm.Scratch + 0x300, amm.Scratch + 0x400 };
        for (var nullIndex = 0; nullIndex < 4; nullIndex++)
        {
            var pointers = (ulong[])slots.Clone();
            pointers[nullIndex] = 0;
            ctx[CpuRegister.Rdi] = pointers[0];
            ctx[CpuRegister.Rsi] = pointers[1];
            ctx[CpuRegister.Rdx] = pointers[2];
            ctx[CpuRegister.Rcx] = pointers[3];
            Assert.Equal(Einval, AmprExports.AmmGetVirtualAddressRanges(ctx));
        }
    }

    // The failing title reserves 0xF0_0000_0000 and 0xFB_1C3A_0000 with MAP_FIXED | NO_OVERWRITE after AMM set up
    // its range; both used to fail because the AMM reservation reached 0xFC_0000_0000. Whether the host has those
    // addresses free depends on what else runs in the process (a GPU driver may hold them), so this checks that the
    // AMM reservation ends below them rather than reserving them for real.
    [AmmFact]
    public void TheAmmReservationEndsBelowTheTopOfTheUserRange()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        Assert.True(AmprExports.ContainsAmmRange(0xC0_0000_0000UL - Page, Page));
        Assert.False(AmprExports.ContainsAmmRange(0xC0_0000_0000UL, Page));
        Assert.False(AmprExports.ContainsAmmRange(0xF0_0000_0000UL, 0xD0_0000UL));
        Assert.False(AmprExports.ContainsAmmRange(0xFB_1C3A_0000UL, 0xE3C6_0000UL));
    }

    [AmmTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeviceAprPiecesPublishInOrderBeforeCompletionAndUnmap(bool asyncReads)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();
        using var device = new HeadlessVulkanFixture();
        if (!GatePrerequisites.Ready(device.Vulkan)) return;

        using var gpu = new CacheHarness(device.Vulkan!, backing: _ => (IGuestBackedSpace)amm.Context.Memory);
        using var reads = new ReadBuffers(amm, asyncReads);
        const int piece = 256 * 1024, size = 2 * piece;
        const ulong destination = AreaStart + 0x13000000, alias = destination + 0x200000;
        amm.Give(0x400000, auto: true);
        amm.Record(c => c.Map(destination, size, 0, CpuGpuReadWrite));
        amm.Record(c => c.MultiMap(alias, destination, size, CpuGpuReadWrite));
        amm.Submit();
        var bytes = new byte[size + 1];
        new System.Random(17).NextBytes(bytes);
        var file = reads.File("pieces.bin", bytes);
        byte[] tail = [1, 2, 3, 4, 5, 6, 7];
        var overlay = reads.File("overlay.bin", tail);

        var observer = new CpuContext(amm.Context.Memory, Generation.Gen5);
        var scratch = amm.Allocate(4096);
        observer[CpuRegister.Rdi] = scratch;
        Assert.Equal(0, KernelEventQueueCompatExports.KernelCreateEqueue(observer));
        ulong queue = amm.Read(scratch);
        observer[CpuRegister.Rdi] = queue;
        observer[CpuRegister.Rsi] = 17;
        Assert.Equal(0, KernelEventQueueCompatExports.KernelAddAmprEvent(observer));
        int PollEvent()
        {
            observer[CpuRegister.Rdi] = queue;
            observer[CpuRegister.Rsi] = scratch + 64;
            observer[CpuRegister.Rdx] = 1;
            observer[CpuRegister.Rcx] = scratch + 128;
            observer[CpuRegister.R8] = scratch + 192; // zero timeout
            return KernelEventQueueCompatExports.KernelWaitEqueue(observer);
        }

        using var release = new ManualResetEventSlim();
        using var firstPiece = new ManualResetEventSlim();
        using var otherPiece = new ManualResetEventSlim();
        using var otherRecord = new ManualResetEventSlim();
        var timeout = ReadBuffers.Timeout;
        AmprExports.ResetCounters();
        AmprExports.BeforeAprPieceReadForTests = (id, offset) =>
        {
            if (id == overlay) otherRecord.Set();
            if (id != file) return;
            if (offset == piece) otherPiece.Set();
            if (offset != 1) return;
            firstPiece.Set();
            if (!release.Wait(timeout + timeout)) throw new TimeoutException();
        };
        var first = Task.Run(() => reads.Submit(0, 0x7517,
            reads.Read(file, destination, size, 1), reads.Read(overlay, destination + piece - 1, 12),
            reads.Write(reads.Status, 1), (c, b) =>
            {
                c[CpuRegister.Rdi] = b;
                c[CpuRegister.Rsi] = 115;
                c[CpuRegister.Rdx] = 1;
                c[CpuRegister.Rcx] = 17;
                c[CpuRegister.R8] = 0;
                c[CpuRegister.R9] = 1;
                Assert.Equal(0, AmprExports.CommandBufferWriteCounter0400(c));
            }, (c, b) =>
            {
                c[CpuRegister.Rdi] = b;
                c[CpuRegister.Rsi] = queue;
                c[CpuRegister.Rdx] = 17;
                c[CpuRegister.Rcx] = 23;
                Assert.Equal(0, AmprExports.CommandBufferWriteKernelEventQueueOnCompletion(c));
            }));
        Task<AmprExports.AmprSubmission>? second = null;
        try
        {
            Assert.True(firstPiece.Wait(timeout), "first host read never began");
            Assert.True(otherPiece.Wait(timeout), "a second piece of the same record could not run");
            Assert.True(otherRecord.Wait(timeout), "the adjacent record could not run");
            second = Task.Run(() => reads.Submit(1, 0x7517, reads.Read(overlay, alias + 32, 7), reads.Write(reads.Label, 2)));
            if (asyncReads) Assert.False((await second.WaitAsync(timeout)).CompletedInline);
            amm.Record(c => c.Unmap(destination, size));
            var unmap = amm.SubmitWithId(2);
            Assert.True(amm.TryRead(destination, out _), "destination unmapped while read held");
            Assert.Equal(0UL, amm.Read(reads.Status));
            Assert.Equal(0UL, amm.Read(reads.Label));
            Assert.Equal(0UL, AmprExports.ReadCounter(115, 1));
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT, PollEvent());

            release.Set();
            var submitted = await first.WaitAsync(timeout);
            Assert.Equal(!asyncReads, submitted.CompletedInline);
            Assert.True(submitted.Wait(timeout), "first completion timed out");
            Assert.Equal(0, submitted.ExecutionResult);
            Assert.True((await second.WaitAsync(timeout)).Wait(timeout));
            Assert.Equal(0, amm.Wait(unmap));
            Assert.False(amm.TryRead(destination, out _));
            Assert.Equal(1UL, amm.Read(reads.Status));
            Assert.Equal(2UL, amm.Read(reads.Label));
            Assert.Equal(17UL, AmprExports.ReadCounter(115, 1));
            Assert.Equal(0, PollEvent());
            Assert.Equal(23UL, amm.Read(scratch + 80));

            var expected = bytes[1..];
            tail.CopyTo(expected, piece - 1);
            tail.CopyTo(expected, 32);
            var source = gpu.Worker.Run(() => gpu.Cache.ObtainBufferForImage(alias, size));
            Assert.Equal(expected, gpu.ReadBack(source.Buffer, source.Offset, size));
        }
        finally
        {
            release.Set();
            (await first.WaitAsync(timeout)).Wait(timeout);
            if (second != null) (await second.WaitAsync(timeout)).Wait(timeout);
            AmprExports.BeforeAprPieceReadForTests = null;
            observer[CpuRegister.Rdi] = queue;
            KernelEventQueueCompatExports.KernelDeleteEqueue(observer);
            gpu.Shutdown();
        }
    }

    [AmmTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompletedRecordReleasesItsRangeWhileTheSubmissionWaits(bool mapperFirst)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: true);
        using var device = new HeadlessVulkanFixture();
        if (!GatePrerequisites.Ready(device.Vulkan)) return;
        using var gpu = new CacheHarness(device.Vulkan!, memory: (PhysicalVirtualMemory)amm.Context.Memory);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(gpu.Gpu);
        try
        {
            const ulong address = AreaStart + 0x110000;
            amm.Give(0x200000, auto: true);
            var file = reads.File("record.bin", [1, 2, 3, 4]);
            amm.Record(c => c.Map(address, Page, 0, CpuGpuReadWrite));
            AmprExports.AmprSubmission producer;
            if (mapperFirst)
            {
                reads.Write(reads.Status, 1)(amm.Context, amm.CommandBuffer);
                reads.Wait(reads.Label, 1)(amm.Context, amm.CommandBuffer);
                producer = amm.SubmitRaw(amm.Context);
            }
            else
            {
                amm.Submit();
                producer = reads.Submit(0, 1, reads.Read(file, address, 4),
                    reads.Write(reads.Status, 1), reads.Wait(reads.Label, 1));
            }

            AmprExports.AmprSubmission? consumer = null;
            bool finished;
            try
            {
                Assert.True(SpinWait.SpinUntil(() => amm.Read(reads.Status) == 1, ReadBuffers.Timeout));
                if (mapperFirst)
                    consumer = reads.Submit(1, 2, reads.Read(file, address, 4));
                else
                {
                    amm.Record(c => c.Unmap(address, Page));
                    consumer = amm.SubmitRaw(amm.Context);
                }
                finished = consumer.Wait(TimeSpan.FromMilliseconds(300));
                Assert.False(producer.IsCompleted);
            }
            finally
            {
                amm.Write(reads.Label, 1);
                Assert.True(producer.Wait(ReadBuffers.Timeout));
                if (consumer != null) Assert.True(consumer.Wait(ReadBuffers.Timeout));
            }

            Assert.True(finished, "A completed range depended on the unrelated trailing wait.");
            Assert.Equal(0, producer.ExecutionResult);
            Assert.Equal(0, consumer!.ExecutionResult);
            if (mapperFirst)
            {
                var view = gpu.Worker.Run(() => gpu.Cache.ObtainBufferForImage(address, 4));
                Assert.Equal(new byte[] { 1, 2, 3, 4 }, gpu.ReadBack(view.Buffer, view.Offset, 4));
            }
            else Assert.False(amm.TryRead(address, out _));
        }
        finally { GuestGpuMemoryHook.Attach(previous); }
    }

    // A request's read waited on its queue while a later request's buffer unmapped the read's pages, so the read failed
    // and the guest waited for its status forever. The unmap waits for the read submitted before it.
    [AmmTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnUnmapWaitsForAQueuedReadSubmittedBeforeIt(bool asyncReads)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x700_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("first.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        reads.Submit(0, 0x7401, reads.Wait(reads.Label, 1));
        var read = reads.Submit(1, 0x7401, reads.Read(file, prt, 8), reads.Write(reads.Status, 2));

        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        amm.Submit(wait: false);

        Assert.True(amm.TryRead(prt, out _), "the unmap ran before the read submitted ahead of it");
        amm.Write(reads.Label, 1);
        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(2UL, amm.Read(reads.Status));
        Assert.True(SpinWait.SpinUntil(() => !amm.TryRead(prt, out _), ReadBuffers.Timeout), "the unmap never ran");
    }

    // A mapping change that waits for an earlier read holds later reads of its pages too, whichever queue they use.
    [AmmFact]
    public void AReadWaitsForAMappingChangeSubmittedBeforeIt()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: true);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x740_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var first = reads.File("first.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        var second = reads.File("second.bin", [9, 9, 9, 9, 9, 9, 9, 9]);
        reads.Submit(0, 0x7402, reads.Wait(reads.Label, 1));
        var firstRead = reads.Submit(1, 0x7402, reads.Read(first, prt, 8), reads.Write(reads.Status, 2));
        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit(wait: false);

        var secondRead = reads.Submit(2, 0x7403, reads.Read(second, prt, 8), reads.Write(reads.Status + 8, 2));

        Assert.False(secondRead.Wait(TimeSpan.FromMilliseconds(150)), "a read ran before the mapping change submitted ahead of it");
        amm.Write(reads.Label, 1);
        Assert.True(firstRead.Wait(ReadBuffers.Timeout));
        Assert.True(secondRead.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, firstRead.ExecutionResult);
        Assert.Equal(0, secondRead.ExecutionResult);
        Assert.Equal(0x0909090909090909UL, amm.Read(prt));
    }

    // Only work on the same memory waits: a page commit elsewhere still runs before its submit returns.
    [AmmFact]
    public void APageCommitOfOtherMemoryRunsWhileAnEarlierReadWaits()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: true);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x780_0000;
        var other = prt + 0x20 * Page;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("first.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        reads.Submit(0, 0x7404, reads.Wait(reads.Label, 1));
        var read = reads.Submit(1, 0x7404, reads.Read(file, prt, 8), reads.Write(reads.Status, 2));

        amm.Record(c => c.MapAsPrt(other, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(other, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit(wait: false);

        amm.Write(other, 5);
        Assert.Equal(5UL, amm.Read(other));
        amm.Write(reads.Label, 1);
        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.Equal(0x0807060504030201UL, amm.Read(prt));
    }

    // Titles stream with a read that waits on a label or counter which the map of its pages writes, and submit the read
    // first: the map does not wait for that read, so neither waits forever.
    [AmmTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AMapRunsBeforeAnEarlierReadThatWaitsForIt(bool byCounter, bool asyncReads)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads);
        amm.Give(0x40_0000, auto: true);
        var pages = AreaStart + 0x7C0_0000;
        var file = reads.File("streamed.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        const byte counter = 118;
        var mark = (uint)AmprExports.ReadCounter(counter, 1) + 1;
        var signal = reads.Label + 8;
        reads.ReleaseOnDispose(() =>
        {
            if (byCounter)
                reads.Submit(1, 0x7415, reads.WriteCounter(counter, mark));
            else
                _ = amm.TryWrite(signal, 1);
        });
        var read = reads.Submit(0, 0x7405, byCounter ? reads.WaitCounter(counter, mark) : reads.Wait(signal, 1),
            reads.Read(file, pages, 8), reads.Write(reads.Status, 2));

        amm.Record(c => c.Map(pages, 0x10 * Page, 0, CpuReadWrite));
        if (byCounter)
            amm.Record(c => c.Counter(counter, mark));
        else
            reads.Write(signal, 1)(amm.Context, amm.CommandBuffer);
        var map = reads.Track(amm.SubmitRaw(amm.Context));

        Assert.True(map.Wait(ReadBuffers.Timeout), "the map waited for the read that waits for it");
        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, map.ExecutionResult);
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(2UL, amm.Read(reads.Status));
        Assert.Equal(0x0807060504030201UL, amm.Read(pages));
    }

    // A read that waits on a counter which the buffer unmapping its pages writes: the unmap cannot wait for that read, so
    // it runs first and the read faults, as the engines' own order has it, instead of both waiting forever.
    [AmmTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnmapDoesNotWaitForAnEarlierReadThatWaitsForIt(bool asyncReads)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x800_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("evicted.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        const byte counter = 119;
        var mark = (uint)AmprExports.ReadCounter(counter, 1) + 1;
        reads.ReleaseOnDispose(() => reads.Submit(1, 0x7416, reads.WriteCounter(counter, mark)));
        var read = reads.Submit(0, 0x7406, reads.WaitCounter(counter, mark), reads.Read(file, prt, 8), reads.Write(reads.Status, 2));

        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        amm.Record(c => c.Counter(counter, mark));
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));

        Assert.True(unmap.Wait(ReadBuffers.Timeout), "the unmap waited for the read that waits for it");
        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, unmap.ExecutionResult);
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT, read.ExecutionResult);
        Assert.Equal(0UL, amm.Read(reads.Status));
        Assert.False(amm.TryRead(prt, out _));
    }

    // An unmap that waits on a counter which the read of its pages writes, submitted before the read: the read does not
    // wait for that unmap, so it lands and lets the unmap go on.
    [AmmTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReadRunsBeforeAnEarlierUnmapThatWaitsForIt(bool asyncReads)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x840_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("released.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        const byte counter = 120;
        var mark = (uint)AmprExports.ReadCounter(counter, 1) + 1;
        reads.ReleaseOnDispose(() => reads.Submit(1, 0x7417, reads.WriteCounter(counter, mark)));
        amm.Context[CpuRegister.Rsp] = amm.Scratch + 0x800;
        reads.WaitCounter(counter, mark)(amm.Context, amm.CommandBuffer);
        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));

        var read = reads.Submit(0, 0x7407, reads.Read(file, prt, 8), reads.WriteCounter(counter, mark), reads.Write(reads.Status, 2));

        Assert.True(read.Wait(ReadBuffers.Timeout), "the read waited for the unmap that waits for it");
        Assert.True(unmap.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(0, unmap.ExecutionResult);
        Assert.Equal(2UL, amm.Read(reads.Status));
        Assert.False(amm.TryRead(prt, out _));
    }

    // An unmap that waits for a read's submission result, submitted before that read of its pages: the result is written
    // when the read's buffer ends, so the read does not wait for the unmap, and neither waits forever.
    [AmmTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnmapWaitingForAReadsResultLetsTheReadRun(bool asyncReads)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x880_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("result.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        var result = reads.Status + 0x40;
        amm.Write(result, 1);
        reads.ReleaseOnDispose(() => amm.TryWrite(result, 0));
        reads.Wait(result, 0)(amm.Context, amm.CommandBuffer);
        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));

        reads.SubmitWithResult(0, 0x7408, result, reads.Read(file, prt, 8), reads.Write(reads.Status, 2));

        Assert.True(unmap.Wait(ReadBuffers.Timeout), "the read waited for the unmap that waits for its result");
        Assert.Equal(0, unmap.ExecutionResult);
        Assert.Equal(0UL, amm.Read(result));
        Assert.Equal(2UL, amm.Read(reads.Status));
        Assert.False(amm.TryRead(prt, out _));
    }

    // The same through a third queue: it waits for the read's result and then writes the counter the unmap waits for.
    [AmmFact]
    public void AnUnmapWaitingThroughAThirdQueueForAReadsResultLetsTheReadRun()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: false);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x8C0_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("relayed.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        var result = reads.Status + 0x40;
        amm.Write(result, 1);
        const byte counter = 121;
        var mark = (uint)AmprExports.ReadCounter(counter, 1) + 1;
        reads.ReleaseOnDispose(() => amm.TryWrite(result, 0));
        amm.Context[CpuRegister.Rsp] = amm.Scratch + 0x800;
        reads.WaitCounter(counter, mark)(amm.Context, amm.CommandBuffer);
        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));
        var relay = reads.Submit(1, 0x7409, reads.Wait(result, 0), reads.WriteCounter(counter, mark));

        reads.SubmitWithResult(0, 0x740a, result, reads.Read(file, prt, 8), reads.Write(reads.Status, 2));

        Assert.True(unmap.Wait(ReadBuffers.Timeout), "the read waited for the unmap that waits for its result");
        Assert.True(relay.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, unmap.ExecutionResult);
        Assert.Equal(2UL, amm.Read(reads.Status));
        Assert.False(amm.TryRead(prt, out _));
    }

    // The label an unmap waits for is written through an alias of its page: the write is the same word.
    [AmmFact]
    public void AnUnmapWaitingForALabelWrittenThroughAnAliasLetsTheReadRun()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: false);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x900_0000;
        var label = prt + 0x20 * Page;
        var alias = label + 0x10 * Page;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Record(c => c.Map(label, Page, 0, CpuReadWrite));
        amm.Record(c => c.MultiMap(alias, label, Page, CpuReadWrite));
        amm.Submit();
        amm.Write(label, 0);
        reads.ReleaseOnDispose(() => amm.TryWrite(label, 1));
        var file = reads.File("aliased.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        reads.Wait(label, 1)(amm.Context, amm.CommandBuffer);
        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));

        var read = reads.Submit(0, 0x740b, reads.Read(file, prt, 8), reads.Write(alias, 1), reads.Write(reads.Status, 2));

        Assert.True(read.Wait(ReadBuffers.Timeout), "the read waited for the unmap that waits for its aliased label");
        Assert.True(unmap.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(0, unmap.ExecutionResult);
        Assert.Equal(1UL, amm.Read(label));
        Assert.False(amm.TryRead(prt, out _));
    }

    // A counter write that comes before an unmap in its buffer runs first: it releases the earlier read, and the unmap
    // then waits for that read instead of passing it.
    [AmmTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWriteBeforeAnUnmapReleasesTheEarlierReadFirst(bool asyncReads)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x940_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("released-first.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        const byte counter = 122;
        var mark = (uint)AmprExports.ReadCounter(counter, 1) + 1;
        var read = reads.Submit(0, 0x740c, reads.WaitCounter(counter, mark), reads.Read(file, prt, 8), reads.Write(reads.Status, 2));

        amm.Record(c => c.Counter(counter, mark));
        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));

        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.True(unmap.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(0, unmap.ExecutionResult);
        Assert.Equal(2UL, amm.Read(reads.Status));
        Assert.False(amm.TryRead(prt, out _));
    }

    // The other order: a counter write that comes before a read in its buffer releases the earlier unmap, and the read
    // then waits for that unmap instead of passing it, so it faults as the engines' own order has it.
    [AmmTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWriteBeforeAReadReleasesTheEarlierUnmapFirst(bool asyncReads)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x980_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("unmapped-first.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        const byte counter = 123;
        var mark = (uint)AmprExports.ReadCounter(counter, 1) + 1;
        amm.Context[CpuRegister.Rsp] = amm.Scratch + 0x800;
        reads.WaitCounter(counter, mark)(amm.Context, amm.CommandBuffer);
        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));

        var read = reads.Submit(0, 0x740d, reads.WriteCounter(counter, mark), reads.Read(file, prt, 8), reads.Write(reads.Status, 2));

        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.True(unmap.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, unmap.ExecutionResult);
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT, read.ExecutionResult);
        Assert.Equal(0UL, amm.Read(reads.Status));
    }

    // A later write that does not meet the read's wait (another value, or another byte of the counter) is no reason for
    // the unmap to pass the read: it waits until the read's own counter comes.
    [AmmTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnmapWaitsForAReadThatALaterWriteDoesNotRelease(bool otherByte)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: true);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0x9C0_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("ticket.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        const byte counter = 124;
        Assert.True(reads.Submit(2, 0x740f, reads.WriteCounter(counter, 0)).Wait(ReadBuffers.Timeout));
        reads.ReleaseOnDispose(() => reads.Submit(3, 0x7410, reads.WriteCounter(counter, 1, access: 4)));
        var read = reads.Submit(0, 0x740e, reads.WaitCounter(counter, 1, access: 4), reads.Read(file, prt, 8),
            reads.Write(reads.Status, 2));

        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        reads.WriteCounter(counter, otherByte ? 1u : 2u, access: otherByte ? 5u : 4u)(amm.Context, amm.CommandBuffer);
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));

        Assert.False(unmap.Wait(TimeSpan.FromMilliseconds(150)), "the unmap passed a read that nothing behind it releases");
        Assert.True(amm.TryRead(prt, out _));
        reads.Submit(1, 0x7411, reads.WriteCounter(counter, 1, access: 4));
        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.True(unmap.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(2UL, amm.Read(reads.Status));
        Assert.False(amm.TryRead(prt, out _));
    }

    // A wait met at its first reading goes on, even if its label changes before another reading: the run neither spins
    // on the submitting thread, which holds the queue, nor waits unseen on the queue's thread.
    [AmmTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWaitMetAtItsFirstReadingGoesOn(bool asyncReads)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        var label = amm.Allocate(0x1000);
        var view = new LabelView(amm.Context.Memory, label, metOnce: true);
        using var reads = new ReadBuffers(amm, asyncReads, new CpuContext(view, Generation.Gen5));
        reads.ReleaseOnDispose(() =>
        {
            view.Release();
            _ = amm.TryWrite(label, 1);
        });
        var submit = Task.Run(() => reads.Submit(0, 0x7412, reads.Wait(label, 1), reads.Write(reads.Status, 2)));

        Assert.True(submit.Wait(ReadBuffers.Timeout), "the submitting thread spun on a wait it had seen met");
        Assert.True(submit.Result.Wait(ReadBuffers.Timeout), "the queue waited on a wait it had seen met");
        Assert.Equal(0, submit.Result.ExecutionResult);
        Assert.Equal(2UL, amm.Read(reads.Status));
    }

    // A PRT map over backed pages takes their backing, as an unmap does: it waits for an earlier pending read of them.
    [AmmFact]
    public void APrtMapOverBackedPagesWaitsForAnEarlierRead()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: true);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0xA00_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("remapped-prt.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        reads.Submit(0, 0x7413, reads.Wait(reads.Label, 1));
        var read = reads.Submit(1, 0x7413, reads.Read(file, prt, 8), reads.Write(reads.Status, 2));

        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        var map = reads.Track(amm.SubmitRaw(amm.Context));

        Assert.False(map.Wait(TimeSpan.FromMilliseconds(150)), "the PRT map took pages an earlier read fills");
        Assert.True(amm.TryRead(prt, out _));
        amm.Write(reads.Label, 1);
        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.True(map.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(0, map.ExecutionResult);
        Assert.False(amm.TryRead(prt, out _));
    }

    // A remap onto mapped pages replaces their backing: it waits for an earlier pending read of them.
    [AmmFact]
    public void ARemapOntoMappedPagesWaitsForAnEarlierRead()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: true);
        amm.Give(0x40_0000, auto: true);
        var destination = AreaStart + 0xA40_0000;
        var source = destination + 0x20 * Page;
        amm.Record(c => c.Map(destination, Page, 0, CpuReadWrite));
        amm.Record(c => c.Map(source, Page, 0, CpuReadWrite));
        amm.Submit();
        amm.Write(destination, 0x1111);
        amm.Write(source, 0x2222);
        var file = reads.File("replaced.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        reads.Submit(0, 0x7414, reads.Wait(reads.Label, 1));
        var read = reads.Submit(1, 0x7414, reads.Read(file, destination + 8, 8), reads.Write(reads.Status, 2));

        amm.Record(c => c.Remap(destination, source, Page, CpuReadWrite));
        var remap = reads.Track(amm.SubmitRaw(amm.Context));

        Assert.False(remap.Wait(TimeSpan.FromMilliseconds(150)), "the remap replaced pages an earlier read fills");
        Assert.Equal(0x1111UL, amm.Read(destination));
        amm.Write(reads.Label, 1);
        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.True(remap.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(0, remap.ExecutionResult);
        Assert.Equal(0x2222UL, amm.Read(destination));
    }

    // A later read is not let past an earlier mapping by an unmap that waits only for an earlier read of the same buffer
    // still landing: that read lands without the later one, the unmap then writes the label the mapping waits for, and
    // the later read runs once the mapping is made.
    [AmmFact]
    public void AReadIsNotLetPastAMappingByAnUnmapThatWaitsOnlyForAnEarlierRead()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: true);
        amm.Give(0x40_0000, auto: true);
        var landing = AreaStart + 0xA80_0000;
        var fresh = landing + 0x20 * Page;
        amm.Record(c => c.Map(landing, Page, 0, CpuReadWrite));
        amm.Submit();
        var first = reads.File("landing.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        var second = reads.File("fresh.bin", [9, 10, 11, 12, 13, 14, 15, 16]);
        var label = reads.Status + 0x40;
        var gate = reads.Status + 0x80;
        reads.ReleaseOnDispose(() => amm.TryWrite(gate, 1));
        reads.ReleaseOnDispose(() => amm.TryWrite(label, 1));
        var landed = new ManualResetEventSlim();
        var firstReading = new ManualResetEventSlim();
        var secondReading = new ManualResetEventSlim();
        AmprExports.BeforeAprPieceReadForTests = (id, _) =>
        {
            if (id == second) secondReading.Set();
            if (id != first) return;
            firstReading.Set();
            landed.Wait(ReadBuffers.Timeout);
        };
        try
        {
            // The mapping waits on a queue of its own for the label the unmap writes.
            reads.Wait(label, 1)(amm.Context, amm.CommandBuffer);
            amm.Record(c => c.Map(fresh, Page, 0, CpuReadWrite));
            var map = reads.Track(amm.SubmitRaw(amm.Context, priority: 1));
            // The reads queue behind a wait, so the unmap after them is held for the first before they run.
            reads.Submit(0, 0x7418, reads.Wait(gate, 1));
            var both = reads.Submit(1, 0x7418, reads.Read(first, landing, 8), reads.Read(second, fresh, 8),
                reads.Write(reads.Status, 2));
            amm.Record(c => c.Unmap(landing, Page));
            reads.Write(label, 1)(amm.Context, amm.CommandBuffer);
            var unmap = reads.Track(amm.SubmitRaw(amm.Context));
            Thread.Sleep(200);
            amm.Write(gate, 1);

            Assert.True(firstReading.Wait(ReadBuffers.Timeout), "the first read never began");
            Assert.False(secondReading.Wait(300), "the later read passed the mapping while the earlier read landed");
            landed.Set();
            Assert.True(both.Wait(ReadBuffers.Timeout));
            Assert.True(unmap.Wait(ReadBuffers.Timeout));
            Assert.True(map.Wait(ReadBuffers.Timeout));
            Assert.Equal(0, both.ExecutionResult);
            Assert.Equal(0, unmap.ExecutionResult);
            Assert.Equal(0, map.ExecutionResult);
            Assert.Equal(0x100F0E0D0C0B0A09UL, amm.Read(fresh));
            Assert.Equal(2UL, amm.Read(reads.Status));
            Assert.False(amm.TryRead(landing, out _));
        }
        finally
        {
            landed.Set();
            AmprExports.BeforeAprPieceReadForTests = null;
        }
    }

    // A label another queue can write without the read is no reason to let the read pass the mapping that waits for it,
    // though the read's own buffer writes it too: the read waits until the other queue writes the label.
    [AmmFact]
    public void AReadWaitsForAMappingWhoseLabelAnotherQueueCanWrite()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: false);
        amm.Give(0x40_0000, auto: true);
        var fresh = AreaStart + 0xAC0_0000;
        var file = reads.File("either.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        var label = reads.Status + 0x40;
        var gate = reads.Status + 0x80;
        reads.ReleaseOnDispose(() => amm.TryWrite(gate, 1));
        reads.ReleaseOnDispose(() => amm.TryWrite(label, 1));
        reads.Wait(label, 1)(amm.Context, amm.CommandBuffer);
        amm.Record(c => c.Map(fresh, Page, 0, CpuReadWrite));
        var map = reads.Track(amm.SubmitRaw(amm.Context));
        reads.Submit(1, 0x7419, reads.Wait(gate, 1), reads.Write(label, 1));

        var read = reads.Submit(0, 0x741a, reads.Read(file, fresh, 8), reads.Write(label, 1), reads.Write(reads.Status, 2));

        Assert.False(read.Wait(TimeSpan.FromMilliseconds(300)), "the read passed the mapping whose label another queue writes");
        amm.Write(gate, 1);
        Assert.True(map.Wait(ReadBuffers.Timeout));
        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, map.ExecutionResult);
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(0x0807060504030201UL, amm.Read(fresh));
        Assert.Equal(2UL, amm.Read(reads.Status));
    }

    // A buffer that maps fresh pages and then unmaps them: the unmap takes the pages its own map made, so it waits for an
    // earlier read of them as any unmap does, though they were not mapped when the buffer was submitted.
    [AmmFact]
    public void AnUnmapAfterAMapInOneBufferWaitsForAnEarlierReadOfThosePages()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: true);
        amm.Give(0x40_0000, auto: true);
        var fresh = AreaStart + 0xB00_0000;
        var file = reads.File("mapped-then-unmapped.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        var read = reads.Submit(0, 0x7420, reads.Wait(reads.Label, 1), reads.Read(file, fresh, 8), reads.Write(reads.Status, 2));

        amm.Record(c => c.Map(fresh, Page, 0, CpuReadWrite));
        amm.Record(c => c.Unmap(fresh, Page));
        var change = reads.Track(amm.SubmitRaw(amm.Context));

        Assert.False(change.Wait(TimeSpan.FromMilliseconds(150)), "the unmap took the pages its own map made before the earlier read");
        Assert.True(amm.TryRead(fresh, out _));
        amm.Write(reads.Label, 1);
        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.True(change.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(0, change.ExecutionResult);
        Assert.Equal(2UL, amm.Read(reads.Status));
        Assert.False(amm.TryRead(fresh, out _));
    }

    // A label the CPU stored meets the earlier read's wait though its queue has not read it again: the read goes on
    // without the later buffer, so an unmap that writes the same label waits for the read.
    [AmmFact]
    public void AnUnmapWaitsForAReadWhoseLabelIsMetBeforeItsQueueLooksAgain()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0xB40_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var label = amm.Allocate(0x1000);
        var view = new LabelView(amm.Context.Memory, label);
        using var reads = new ReadBuffers(amm, asyncReads: true, new CpuContext(view, Generation.Gen5));
        reads.ReleaseOnDispose(view.Release);
        var file = reads.File("met-label.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        var read = reads.Submit(0, 0x7421, reads.Wait(label, 1), reads.Read(file, prt, 8), reads.Write(reads.Status, 2));
        amm.Write(label, 1);

        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        reads.Write(label, 1)(amm.Context, amm.CommandBuffer);
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));

        Assert.False(unmap.Wait(TimeSpan.FromMilliseconds(150)), "the unmap passed a read whose wait the CPU had met");
        Assert.True(amm.TryRead(prt, out _));
        view.Release();
        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.True(unmap.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(2UL, amm.Read(reads.Status));
        Assert.False(amm.TryRead(prt, out _));
    }

    // Three queues: an unmap waits on a counter that the read of its pages writes, and that a third queue writes once the
    // unmap's own later write releases it. Only the read can start, so it does not wait for the unmap.
    [AmmFact]
    public void AReadRunsBeforeAnEarlierUnmapThatWaitsThroughAThirdQueueForItsOwnWrite()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: false);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0xB80_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("three-queues.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        const byte x = 104, y = 105;
        var markX = (uint)AmprExports.ReadCounter(x, 1) + 1;
        var markY = (uint)AmprExports.ReadCounter(y, 1) + 1;
        reads.ReleaseOnDispose(() => reads.Submit(3, 0x7424, reads.WriteCounter(x, markX), reads.WriteCounter(y, markY)));
        amm.Context[CpuRegister.Rsp] = amm.Scratch + 0x800;
        reads.WaitCounter(x, markX)(amm.Context, amm.CommandBuffer);
        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        amm.Record(c => c.Counter(y, markY));
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));
        var relay = reads.Submit(1, 0x7422, reads.WaitCounter(y, markY), reads.WriteCounter(x, markX));

        var read = reads.Submit(0, 0x7423, reads.Read(file, prt, 8), reads.WriteCounter(x, markX), reads.Write(reads.Status, 2));

        Assert.True(read.Wait(ReadBuffers.Timeout), "the read waited for the unmap that waits for it through a third queue");
        Assert.True(unmap.Wait(ReadBuffers.Timeout));
        Assert.True(relay.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(2UL, amm.Read(reads.Status));
        Assert.DoesNotContain("ampr.order_floor", amm.Errors);
        Assert.False(amm.TryRead(prt, out _));
    }

    // Two increments in the read's buffer together bring the counter the unmap waits for: only the read's queue can release
    // the unmap, after the read, so the read does not wait for it.
    [AmmFact]
    public void AReadRunsBeforeAnEarlierUnmapThatWaitsForTwoOfItsIncrements()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: false);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0xBC0_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("increments.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        const byte counter = 106;
        var start = (uint)AmprExports.ReadCounter(counter, 1);
        reads.ReleaseOnDispose(() => reads.Submit(1, 0x7426, reads.WriteCounter(counter, start + 2)));
        amm.Context[CpuRegister.Rsp] = amm.Scratch + 0x800;
        reads.WaitCounter(counter, start + 2)(amm.Context, amm.CommandBuffer);
        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));

        var read = reads.Submit(0, 0x7425, reads.Read(file, prt, 8), reads.WriteCounter(counter, 1, operation: 4),
            reads.WriteCounter(counter, 1, operation: 4), reads.Write(reads.Status, 2));

        Assert.True(read.Wait(ReadBuffers.Timeout), "the read waited for the unmap that its two increments release");
        Assert.True(unmap.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(2UL, amm.Read(reads.Status));
        Assert.Equal(start + 2, (uint)AmprExports.ReadCounter(counter, 1));
        Assert.DoesNotContain("ampr.order_floor", amm.Errors);
        Assert.False(amm.TryRead(prt, out _));
    }

    // An alias mapped after the read's buffer was submitted: the read's write through it is the word the unmap waits on,
    // as the pages are mapped when the unmap waits, so the read does not wait for the unmap.
    [AmmFact]
    public void AnUnmapWaitingForALabelWrittenThroughALaterAliasLetsTheReadRun()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: false);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0xC00_0000;
        var label = prt + 0x20 * Page;
        var alias = label + 0x10 * Page;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Record(c => c.Map(label, Page, 0, CpuReadWrite));
        amm.Submit();
        amm.Write(label, 0);
        var gate = reads.Status + 0x40;
        reads.ReleaseOnDispose(() => amm.TryWrite(gate, 1));
        reads.ReleaseOnDispose(() => amm.TryWrite(label, 1));
        var file = reads.File("late-alias.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        reads.Wait(gate, 1)(amm.Context, amm.CommandBuffer);
        amm.Record(c => c.MultiMap(alias, label, Page, CpuReadWrite));
        reads.Wait(label, 1)(amm.Context, amm.CommandBuffer);
        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));

        var read = reads.Submit(0, 0x7427, reads.Read(file, prt, 8), reads.Write(alias, 1), reads.Write(reads.Status, 2));
        amm.Write(gate, 1);

        Assert.True(read.Wait(ReadBuffers.Timeout), "the read waited for the unmap that waits for its write through the alias");
        Assert.True(unmap.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(0, unmap.ExecutionResult);
        Assert.Equal(1UL, amm.Read(label));
        Assert.DoesNotContain("ampr.order_floor", amm.Errors);
        Assert.False(amm.TryRead(prt, out _));
    }

    // An unmap that waits for a read buffer's failure result: the buffer writes it when it stops at its failed command,
    // after the read, so the read does not wait for the unmap.
    [AmmFact]
    public void AnUnmapWaitingForAReadBuffersFailureLetsTheReadRun()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: false);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0xC40_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("failing.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        var result = reads.Status + 0x40;
        amm.Write(result, 0);
        reads.ReleaseOnDispose(() => amm.TryWrite(result, 1));
        reads.Wait(result, 0, compare: 3)(amm.Context, amm.CommandBuffer);
        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));

        reads.SubmitWithResult(0, 0x7428, result, reads.Read(file, prt, 8), reads.Write(reads.Status, 2),
            reads.Read(0xDEAD_BEEF, reads.Status + 8, 8));

        Assert.True(unmap.Wait(ReadBuffers.Timeout), "the read waited for the unmap that waits for its buffer's failure");
        Assert.Equal(0, unmap.ExecutionResult);
        Assert.NotEqual(0UL, amm.Read(result));
        Assert.Equal(2UL, amm.Read(reads.Status));
        Assert.DoesNotContain("ampr.order_floor", amm.Errors);
        Assert.False(amm.TryRead(prt, out _));
    }

    // An earlier read waits on a label only the CPU stores, which no pending work writes: an unmap of its pages waits for it
    // about a second, then goes on as without the order, and the read faults once it is released.
    [AmmFact]
    public void AnUnmapGoesOnAfterAboutASecondBehindAReadNothingPendingReleases()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: true);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0xC80_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("floor.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        var read = reads.Submit(0, 0x7429, reads.Wait(reads.Label, 1), reads.Read(file, prt, 8), reads.Write(reads.Status, 2));
        var started = Stopwatch.GetTimestamp();
        amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
        var unmap = reads.Track(amm.SubmitRaw(amm.Context));

        Assert.False(unmap.Wait(TimeSpan.FromMilliseconds(700)), "the unmap passed the read before the floor");
        Assert.True(unmap.Wait(ReadBuffers.Timeout), "the unmap waited past the floor for a read nothing pending releases");
        Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(900));
        Assert.Equal(0, unmap.ExecutionResult);
        amm.Write(reads.Label, 1);
        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT, read.ExecutionResult);
    }

    // A read in flight longer than the floor is work that goes on: an unmap of its pages waits for it however long it takes.
    [AmmFact]
    public void AnUnmapWaitsForAReadInFlightLongerThanTheFloor()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: true);
        amm.Give(0x40_0000, auto: true);
        var prt = AreaStart + 0xCC0_0000;
        amm.Record(c => c.MapAsPrt(prt, 0x10 * Page));
        amm.Record(c => c.AllocatePaForPrt(prt, 0x10 * Page, 0, CpuReadWrite));
        amm.Submit();
        var file = reads.File("slow.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        var landed = new ManualResetEventSlim();
        AmprExports.BeforeAprPieceReadForTests = (id, _) =>
        {
            if (id == file) landed.Wait(ReadBuffers.Timeout);
        };
        try
        {
            var read = reads.Submit(0, 0x742a, reads.Read(file, prt, 8), reads.Write(reads.Status, 2));
            amm.Record(c => c.UnmapToPrt(prt, 0x10 * Page));
            var unmap = reads.Track(amm.SubmitRaw(amm.Context));

            Assert.False(unmap.Wait(TimeSpan.FromMilliseconds(1500)), "the unmap passed a read still in flight");
            landed.Set();
            Assert.True(read.Wait(ReadBuffers.Timeout));
            Assert.True(unmap.Wait(ReadBuffers.Timeout));
            Assert.Equal(0, read.ExecutionResult);
            Assert.Equal(2UL, amm.Read(reads.Status));
            Assert.False(amm.TryRead(prt, out _));
        }
        finally
        {
            landed.Set();
            AmprExports.BeforeAprPieceReadForTests = null;
        }
    }

    // Reads a label as zero until released, as a queue that has not seen a store yet does; with metOnce, as met at its
    // first reading, as one that saw the label met once before it changed does.
    private sealed class LabelView(ICpuMemory inner, ulong label, bool metOnce = false) : ICpuMemory, ICpuMemoryWrapper
    {
        private int _reads;
        private volatile bool _released;

        public ICpuMemory Inner => inner;

        // Reads go to memory from now on, so a thread still waiting on the label can end.
        public void Release() => _released = true;

        public bool TryRead(ulong virtualAddress, Span<byte> destination)
        {
            if (_released || virtualAddress != label || destination.Length != sizeof(ulong))
            {
                return inner.TryRead(virtualAddress, destination);
            }

            BinaryPrimitives.WriteUInt64LittleEndian(destination, metOnce && Interlocked.Increment(ref _reads) == 1 ? 1UL : 0UL);
            return true;
        }

        public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source) => inner.TryWrite(virtualAddress, source);
    }

    [AmmFact]
    public void ReadyAmmPrefixSignalsBeforeAnOverlappingReadCompletes()
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        using var reads = new ReadBuffers(amm, asyncReads: true);
        const ulong first = AreaStart + 0x2040000, second = first + Page;
        amm.Give(0x200000, auto: true);
        amm.Record(c => c.Map(second, Page, 0, CpuReadWrite));
        amm.Record(c => c.Counter(116, 0));
        amm.Submit();
        var file = reads.File("prefix.bin", [1, 2, 3, 4]);
        var read = reads.Submit(0, 0x7501, reads.Wait(reads.Label, 1), reads.Read(file, second, 4));
        amm.Record(c => c.Counter(116, 3));
        amm.Record(c => c.Map(first, Page, 0, CpuReadWrite));
        amm.Record(c => c.Counter(116, 1));
        amm.Record(c => c.Unmap(second, Page));
        amm.Record(c => c.Counter(116, 2));
        var id = amm.SubmitWithId(2);
        try
        {
            Assert.False(read.IsCompleted);
            Assert.Equal(1UL, AmprExports.ReadCounter(116, 1));
            Assert.True(amm.TryWrite(first, 123));
        }
        finally { amm.Write(reads.Label, 1); }
        Assert.True(read.Wait(ReadBuffers.Timeout));
        Assert.Equal(0, read.ExecutionResult);
        Assert.Equal(0, amm.Wait(id));
        Assert.Equal(2UL, AmprExports.ReadCounter(116, 1));
    }

    // APR read buffers in the harness's memory, reading files from a temporary folder: buffer objects at 0x100 per slot,
    // their records at 0x4000 + 0x400 per slot, a label and status words at 0xE000, a stack at 0xF000.
    private sealed class ReadBuffers : IDisposable
    {
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
        private readonly AmmHarness _amm;
        private readonly ulong _base;
        private readonly bool _previousAsync = AmprExports.AsyncAprBuffers;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "SharpEmuTests", Guid.NewGuid().ToString("N"));
        private readonly List<AmprExports.AmprSubmission> _submissions = [];
        private readonly List<uint> _resultSubmissions = [];
        private readonly List<Action> _releases = [];

        // Null: each slot builds and submits on its own context, so concurrent submits never share registers.
        private readonly CpuContext? _issuer;

        public ReadBuffers(AmmHarness amm, bool asyncReads, CpuContext? issuer = null)
        {
            _amm = amm;
            _issuer = issuer;
            _base = amm.Allocate(0x10000);
            AmprFileRegistry.ClearForTests();
            AmprExports.AsyncAprBuffers = asyncReads;
        }

        public ulong Label => _base + 0xE000;

        public ulong Status => _base + 0xE100;

        private ulong Stack => _base + 0xF000;

        public uint File(string name, byte[] contents)
        {
            Directory.CreateDirectory(_directory);
            var hostPath = Path.Combine(_directory, name);
            System.IO.File.WriteAllBytes(hostPath, contents);
            return AmprFileRegistry.Register("/app0/" + name, hostPath);
        }

        public ulong Build(uint slot, params Action<CpuContext, ulong>[] commands) => Build(ContextFor(slot), slot, commands);

        public AmprExports.AmprSubmission Submit(uint slot, uint priority, params Action<CpuContext, ulong>[] commands)
        {
            var context = ContextFor(slot);
            var buffer = Build(context, slot, commands);
            Assert.Equal(0, AmprExports.SubmitCommandBuffer(context, buffer, AmprExports.AmprEngine.Apr, priority, null, out var submission));
            lock (_submissions) _submissions.Add(submission!);
            return submission!;
        }

        // A failed case releases what its buffers wait on (Dispose).
        public void ReleaseOnDispose(Action release) => _releases.Add(release);

        public AmprExports.AmprSubmission Track(AmprExports.AmprSubmission submission)
        {
            lock (_submissions) _submissions.Add(submission);
            return submission;
        }

        // Through the kernel entry that writes the buffer's result to result when it ends; Dispose waits for its id.
        public void SubmitWithResult(uint slot, uint priority, ulong result, params Action<CpuContext, ulong>[] commands)
        {
            var context = ContextFor(slot);
            var buffer = Build(context, slot, commands);
            var id = _base + 0xE800 + 4UL * slot;
            context[CpuRegister.Rdi] = buffer;
            context[CpuRegister.Rsi] = priority;
            context[CpuRegister.Rdx] = result;
            context[CpuRegister.Rcx] = id;
            Assert.Equal(0, KernelAprCompatExports.KernelAprSubmitCommandBufferAndGetResult(context));
            Assert.True(context.TryReadUInt32(id, out var submission));
            lock (_submissions) _resultSubmissions.Add(submission);
        }

        private CpuContext ContextFor(uint slot)
        {
            var context = _issuer ?? new CpuContext(_amm.Context.Memory, Generation.Gen5);
            context[CpuRegister.Rsp] = Stack + 0x20UL * slot;
            return context;
        }

        private ulong Build(CpuContext context, uint slot, Action<CpuContext, ulong>[] commands)
        {
            var buffer = _base + 0x100UL * slot;
            context[CpuRegister.Rdi] = buffer;
            context[CpuRegister.Rsi] = _base + 0x4000 + 0x400UL * slot;
            context[CpuRegister.Rdx] = 0x400;
            Assert.Equal(0, AmprExports.CommandBufferConstructor(context));
            Assert.Equal(0, AmprExports.CommandBufferSetBuffer(context));
            foreach (var command in commands)
            {
                command(context, buffer);
            }

            return buffer;
        }

        public Action<CpuContext, ulong> Wait(ulong address, ulong reference, uint compare = 0) => (context, buffer) =>
        {
            context[CpuRegister.Rdi] = buffer;
            context[CpuRegister.Rsi] = address;
            context[CpuRegister.Rdx] = reference;
            context[CpuRegister.Rcx] = compare;
            context[CpuRegister.R8] = 0;
            Assert.Equal(0, AmprExports.CommandBufferWaitOnAddress(context));
        };

        public Action<CpuContext, ulong> Write(ulong address, ulong value) => (context, buffer) =>
        {
            context[CpuRegister.Rdi] = buffer;
            context[CpuRegister.Rsi] = address;
            context[CpuRegister.Rdx] = value;
            Assert.Equal(0, AmprExports.CommandBufferWriteAddress0400(context));
        };

        // Waits until a counter field (a full counter by default) equals the reference; the last two arguments are above
        // the return address.
        public Action<CpuContext, ulong> WaitCounter(byte counter, uint reference, uint access = 1) => (context, buffer) =>
        {
            Assert.True(context.TryWriteUInt64(context[CpuRegister.Rsp] + 8, 0));
            Assert.True(context.TryWriteUInt64(context[CpuRegister.Rsp] + 16, 0));
            context[CpuRegister.Rdi] = buffer;
            context[CpuRegister.Rsi] = counter;
            context[CpuRegister.Rdx] = access;
            context[CpuRegister.Rcx] = reference;
            context[CpuRegister.R8] = 0;
            context[CpuRegister.R9] = 0;
            Assert.Equal(0, AmprExports.CommandBufferWaitOnCounter0400(context));
        };

        public Action<CpuContext, ulong> WriteCounter(byte counter, uint value, uint access = 1, uint operation = 0) => (context, buffer) =>
        {
            context[CpuRegister.Rdi] = buffer;
            context[CpuRegister.Rsi] = counter;
            context[CpuRegister.Rdx] = access;
            context[CpuRegister.Rcx] = value;
            context[CpuRegister.R8] = operation;
            context[CpuRegister.R9] = 1;
            Assert.Equal(0, AmprExports.CommandBufferWriteCounter0400(context));
        };

        // ReadFile(buffer, ?, ?, file id, destination, size) with the file offset above the return address.
        public Action<CpuContext, ulong> Read(uint fileId, ulong destination, ulong size, ulong offset = 0) => (context, buffer) =>
        {
            Assert.True(context.TryWriteUInt64(context[CpuRegister.Rsp] + 8, offset));
            context[CpuRegister.Rdi] = buffer;
            context[CpuRegister.Rcx] = fileId;
            context[CpuRegister.R8] = destination;
            context[CpuRegister.R9] = size;
            Assert.Equal(0, AmprExports.AprCommandBufferReadFile(context));
        };

        // A failed case still lets its buffers end before the harness's memory goes away. A buffer that does not end fails
        // the case, and its files and the harness's memory stay, so its queue never reads freed memory.
        public void Dispose()
        {
            _ = _amm.TryWrite(Label, 1);
            foreach (var release in _releases)
            {
                release();
            }

            AmprExports.AmprSubmission[] submissions;
            uint[] results;
            lock (_submissions) (submissions, results) = ([.. _submissions], [.. _resultSubmissions]);
            var unfinished = submissions.Count(submission => !submission.Wait(Timeout)) + results.Count(id => !Reap(id));
            AmprExports.AsyncAprBuffers = _previousAsync;
            if (unfinished != 0)
            {
                _amm.Abandon();
                throw new InvalidOperationException($"{unfinished} submitted buffers did not end; their memory stays mapped");
            }

            AmprFileRegistry.ClearForTests();
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }

        // Waits for a submission of the kernel entry by its id, which also takes it off the entry's table.
        private bool Reap(uint id)
        {
            var waiter = new CpuContext(_amm.Context.Memory, Generation.Gen5);
            waiter[CpuRegister.Rdi] = id;
            return Task.Run(() => KernelAprCompatExports.KernelAprWaitCommandBuffer(waiter)).Wait(Timeout);
        }
    }

    private sealed class AmmHarness : IDisposable
    {
        private const ulong CommandBufferObject = 0x100;
        private readonly BackedKernelMemory _kernel;
        private readonly ulong _scratch;
        private readonly ulong _backingBytes;
        private readonly StringWriter _err = new();
        private readonly TextWriter _oldErr;

        public AmmHarness(ulong backingBytes = 0x800_0000, bool bindBuffer = true)
        {
            AmprExports.ResetAmmStateForTests();
            _backingBytes = backingBytes;
            _oldErr = Console.Error;
            Console.SetError(_err);
            _kernel = new BackedKernelMemory(backingBytes);
            Context = _kernel.Context;
            _scratch = _kernel.Memory.AllocateAt(0, 0x10000, false);
            Assert.True(_scratch != 0);
            CommandBuffer = _scratch + CommandBufferObject;
            var records = _scratch + 0x1000;
            Context[CpuRegister.Rdi] = CommandBuffer;
            Assert.Equal(0, AmprExports.AmmCommandBufferConstructor(Context));
            if (bindBuffer)
            {
                Context[CpuRegister.Rdi] = CommandBuffer;
                Context[CpuRegister.Rsi] = records;
                Context[CpuRegister.Rdx] = 0x8000;
                Assert.Equal(0, AmprExports.CommandBufferSetBuffer(Context));
            }
        }
        private bool TryReserveArea()
        {
            Context[CpuRegister.Rdi] = Scratch + 0x400;
            Context[CpuRegister.Rsi] = Scratch + 0x408;
            Context[CpuRegister.Rdx] = Scratch + 0x410;
            Context[CpuRegister.Rcx] = Scratch + 0x418;
            Assert.Equal(0, AmprExports.AmmGetVirtualAddressRanges(Context));
            if (AmprExports.ContainsAmmRange(AreaStart, Page))
            {
                return true;
            }

            // Only memory already held in the range skips the cases: the HLE data the reservation writes the range's
            // address to must work, or the failure is the case's own.
            Assert.True(KernelMemoryCompatExports.TryAllocateHleData(Context, sizeof(ulong), sizeof(ulong), out var slot) &&
                Context.TryWriteUInt64(slot, AreaStart), "the AMM area reservation failed before it reserved the range");
            return false;
        }


        // The AMM area is a fixed 256 GiB range with a 32 GiB multimap range after it. A process whose other tests or runtime already hold memory
        // inside it cannot reserve it, and the cases then have nothing to run against.
        public bool AreaAvailable => _areaAvailable ??= TryReserveArea();

        // A case that cannot reserve the area reports as skipped (AmmFact, AmmTheory), not passed.
        public void RequireArea()
        {
            if (!AreaAvailable)
            {
                throw new AmmAreaUnavailableException();
            }
        }

        private bool? _areaAvailable;
        private bool _abandoned;

        public CpuContext Context { get; }

        // What the AMPR code reported on the error stream since the harness was made.
        public string Errors => _err.ToString();

        // A buffer that did not end still reads this memory: Dispose leaves it mapped.
        public void Abandon() => _abandoned = true;

        public BackedKernelMemory Kernel => _kernel;

        public ulong CommandBuffer { get; }

        public ulong Scratch => _scratch + 0x9000;

        public int PreviousSubmitResult { get; private set; }

        public ulong Offset
        {
            get
            {
                Assert.True(Context.TryReadUInt32(CommandBuffer + 4, out var offset));
                return offset;
            }
        }

        public ulong Count
        {
            get
            {
                Assert.True(Context.TryReadUInt32(CommandBuffer + 8, out var count));
                return count;
            }
        }

        // Gives direct memory to the mapper and returns its offset.
        public ulong Give(ulong size, bool auto)
        {
            Context[CpuRegister.Rdi] = 0;
            Context[CpuRegister.Rsi] = _backingBytes;
            Context[CpuRegister.Rdx] = size;
            Context[CpuRegister.Rcx] = 0x20_0000;
            Context[CpuRegister.R8] = auto ? 1UL : 0UL;
            Context[CpuRegister.R9] = Scratch;
            var giveResult = AmprExports.AmmGiveDirectMemory(Context);
            Assert.True(giveResult == 0, "give=" + giveResult.ToString("X") + " err=" + _err);
            Assert.True(Context.TryReadUInt64(Scratch, out var offset));
            return offset;
        }

        public int Record(Action<Commands> record, bool allowFailure = false)
        {
            var commands = new Commands(Context, CommandBuffer);
            record(commands);
            if (!allowFailure)
            {
                Assert.Equal(0, commands.Result);
            }

            return commands.Result;
        }

        // Submits the recorded commands and returns the first failure the buffer reported, or the submit result. Without the wait it is the
        // one so far: success while something holds the buffer.
        public int Submit(int expect = 0, bool wait = true)
        {
            Context[CpuRegister.Rdi] = CommandBuffer;
            Context[CpuRegister.Rsi] = Offset;
            Context[CpuRegister.Rdx] = 0;
            Context[CpuRegister.Rcx] = Scratch + 0x100;
            Context[CpuRegister.R8] = Scratch + 0x108;
            Assert.Equal(0, AmprExports.AmmSubmitCommandBuffer2(Context));
            Assert.True(Context.TryReadUInt32(Scratch + 0x108, out var id));
            if (wait) Assert.Equal(0, Wait(id));
            Assert.True(Context.TryReadUInt32(Scratch + 0x100, out var result));
            Assert.Equal(expect, unchecked((int)result));
            ClearRecorded();
            return unchecked((int)result);
        }

        public AmprExports.AmprSubmission SubmitRaw(CpuContext caller, uint priority = 0)
        {
            Assert.Equal(0, AmprExports.SubmitCommandBuffer(caller, _scratch + 0x1000, AmprExports.AmprEngine.Amm, priority, null, out var submission));
            ClearRecorded();
            return submission!;
        }

        public uint SubmitWithId(int variant)
        {
            Context[CpuRegister.Rdi] = CommandBuffer;
            Context[CpuRegister.Rsi] = Offset;
            Context[CpuRegister.Rdx] = 0;
            Context.TryWriteUInt64(Scratch + 0x100, ulong.MaxValue);
            Context[CpuRegister.Rcx] = variant == 3 ? Scratch + 0x108 : Scratch + 0x100;
            Context[CpuRegister.R8] = Scratch + 0x108;
            Assert.Equal(0, variant == 3 ? AmprExports.AmmSubmitCommandBuffer3(Context) : AmprExports.AmmSubmitCommandBuffer2(Context));
            Assert.True(Context.TryReadUInt32(Scratch + 0x108, out var id));
            Assert.True(Context.TryReadUInt32(Scratch + 0x100, out var result));
            PreviousSubmitResult = variant == 3 ? 0 : unchecked((int)result);
            ClearRecorded();
            return id;
        }

        public int SubmitWithBadId(int variant)
        {
            Context[CpuRegister.Rdi] = CommandBuffer;
            Context[CpuRegister.Rsi] = 0;
            Context[CpuRegister.Rdx] = 0;
            Context[CpuRegister.Rcx] = variant == 3 ? 0x10UL : Scratch + 0x100;
            Context[CpuRegister.R8] = 0x10;
            return variant == 3 ? AmprExports.AmmSubmitCommandBuffer3(Context) : AmprExports.AmmSubmitCommandBuffer2(Context);
        }

        public int Wait(uint id)
        {
            Context[CpuRegister.Rdi] = id;
            return AmprExports.AmmWaitCommandBufferCompletion(Context);
        }

        public int UsageStats(ulong stats)
        {
            Context[CpuRegister.Rdi] = stats;
            return AmprExports.AmmGetUsageStatsData(Context);
        }

        public int Measure(Func<CpuContext, int> measure, params ulong[] arguments)
        {
            var registers = new[]
            {
                CpuRegister.Rdi, CpuRegister.Rsi, CpuRegister.Rdx, CpuRegister.Rcx, CpuRegister.R8, CpuRegister.R9,
            };
            for (var i = 0; i < arguments.Length; i++)
            {
                Context[registers[i]] = arguments[i];
            }

            return measure(Context);
        }

        // The protection the kernel records for the page at the address.
        public int Protection(ulong address)
        {
            Context[CpuRegister.Rdi] = address;
            Context[CpuRegister.Rsi] = 0;
            Context[CpuRegister.Rdx] = Scratch + 0x200;
            Context[CpuRegister.Rcx] = 0x48;
            Assert.Equal(0, KernelMemoryCompatExports.KernelVirtualQuery(Context));
            Assert.True(Context.TryReadUInt32(Scratch + 0x218, out var protection));
            return unchecked((int)protection);
        }

        public void Write(ulong address, ulong value) => Assert.True(Context.TryWriteUInt64(address, value));

        public ulong Read(ulong address)
        {
            Assert.True(Context.TryReadUInt64(address, out var value));
            return value;
        }

        public bool TryRead(ulong address, out ulong value) => Context.TryReadUInt64(address, out value);

        public bool TryWrite(ulong address, ulong value) => Context.TryWriteUInt64(address, value);

        public ulong Allocate(ulong size)
        {
            var address = _kernel.Memory.AllocateAt(0, size, false);
            Assert.True(address != 0);
            return address;
        }

        // A submitted buffer is reused from its start, as a title resets it.
        private void ClearRecorded()
        {
            Context[CpuRegister.Rdi] = CommandBuffer;
            Assert.Equal(0, AmprExports.CommandBufferClearBuffer(Context));
            Context[CpuRegister.Rdi] = CommandBuffer;
            Context[CpuRegister.Rsi] = _scratch + 0x1000;
            Context[CpuRegister.Rdx] = 0x8000;
            Assert.Equal(0, AmprExports.CommandBufferSetBuffer(Context));
        }

        public void Dispose()
        {
            Console.SetError(_oldErr);
            if (_abandoned)
            {
                return;
            }

            _kernel.Dispose();
            AmprExports.ResetAmmStateForTests();
        }

        public sealed class Commands(CpuContext context, ulong commandBuffer)
        {
            public int Result { get; private set; }

            private static readonly CpuRegister[] Registers =
            [
                CpuRegister.Rdi, CpuRegister.Rsi, CpuRegister.Rdx, CpuRegister.Rcx, CpuRegister.R8, CpuRegister.R9,
            ];

            private int Call(Func<CpuContext, int> export, params ulong[] arguments)
            {
                context[CpuRegister.Rdi] = commandBuffer;
                for (var i = 0; i < arguments.Length; i++)
                {
                    context[Registers[i + 1]] = arguments[i];
                }

                return Result = export(context);
            }

            public void Counter(uint slot, uint value) => Call(AmprExports.CommandBufferWriteCounter0400, slot, 1, value, 0);

            public void Map(ulong address, ulong size, int type, int protection) =>
                Call(AmprExports.AmmCommandBufferMap, address, size, unchecked((ulong)type), unchecked((ulong)protection));

            public void MapWithGpuMaskId(ulong address, ulong size, int type, int protection, int mask) =>
                Call(AmprExports.AmmCommandBufferMapWithGpuMaskId, address, size, unchecked((ulong)type), unchecked((ulong)protection), unchecked((ulong)mask));

            public void MapDirect(ulong address, ulong directOffset, ulong size, int type, int protection) =>
                Call(AmprExports.AmmCommandBufferMapDirect, address, directOffset, size, unchecked((ulong)type), unchecked((ulong)protection));

            public void MapDirectWithGpuMaskId(ulong address, ulong directOffset, ulong size, int type, int protection) =>
                Call(AmprExports.AmmCommandBufferMapDirectWithGpuMaskId, address, directOffset, size, unchecked((ulong)type), unchecked((ulong)protection));

            public void Unmap(ulong address, ulong size) =>
                Call(AmprExports.AmmCommandBufferUnmap, address, size);

            public void Remap(ulong address, ulong source, ulong size, int protection) =>
                Call(AmprExports.AmmCommandBufferRemap, address, source, size, unchecked((ulong)protection));

            public void RemapWithGpuMaskId(ulong address, ulong source, ulong size, int protection, int mask) =>
                Call(AmprExports.AmmCommandBufferRemapWithGpuMaskId, address, source, size, unchecked((ulong)protection), unchecked((ulong)mask));

            public void MultiMap(ulong address, ulong source, ulong size, int protection) =>
                Call(AmprExports.AmmCommandBufferMultiMap, address, source, size, unchecked((ulong)protection));

            public void MultiMapWithGpuMaskId(ulong address, ulong source, ulong size, int protection, int mask) =>
                Call(AmprExports.AmmCommandBufferMultiMapWithGpuMaskId, address, source, size, unchecked((ulong)protection), unchecked((ulong)mask));

            public void ModifyProtect(ulong address, ulong size, int protection, int mask) =>
                Call(AmprExports.AmmCommandBufferModifyProtect, address, size, unchecked((ulong)protection), unchecked((ulong)mask));

            public void ModifyProtectWithGpuMaskId(ulong address, ulong size, int protection, int mask, int gpuMask) =>
                Call(AmprExports.AmmCommandBufferModifyProtectWithGpuMaskId, address, size, unchecked((ulong)protection), unchecked((ulong)mask), unchecked((ulong)gpuMask));

            public void ModifyMtypeProtect(ulong address, ulong size, int type, int protection, int mask) =>
                Call(AmprExports.AmmCommandBufferModifyMtypeProtect, address, size, unchecked((ulong)type), unchecked((ulong)protection), unchecked((ulong)mask));

            public void ModifyMtypeProtectWithGpuMaskId(ulong address, ulong size, int type, int protection, int mask, int gpuMask) =>
                Call(AmprExports.AmmCommandBufferModifyMtypeProtectWithGpuMaskId, address, size, unchecked((ulong)type), unchecked((ulong)protection), unchecked((ulong)mask));

            public void MapAsPrt(ulong address, ulong size) =>
                Call(AmprExports.AmmCommandBufferMapAsPrt, address, size);

            public void AllocatePaForPrt(ulong address, ulong size, int type, int protection) =>
                Call(AmprExports.AmmCommandBufferAllocatePaForPrt, address, size, unchecked((ulong)type), unchecked((ulong)protection));

            public void RemapIntoPrt(ulong address, ulong source, ulong size, int protection) =>
                Call(AmprExports.AmmCommandBufferRemapIntoPrt, address, source, size, unchecked((ulong)protection), 0);

            public void UnmapToPrt(ulong address, ulong size) =>
                Call(AmprExports.AmmCommandBufferUnmapToPrt, address, size);
        }
    }
}
