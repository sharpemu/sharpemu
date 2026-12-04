// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Ampr;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Kernel;
using System.Buffers.Binary;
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

    [Fact]
    public void AllocatePaForPrtBacksTheRangeSoItCanBeWrittenAndRead()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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
    [Fact]
    public void AllocatePaForPrtBacksARangeWithoutAPrecedingMapAsPrt()
    {
        using var amm = new AmmHarness(backingBytes: 0x1000_0000);
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void AllocatePaForPrtFailsAsAWholeWhenThePoolIsTooSmall()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void UnmapToPrtReturnsBackedPagesToThePoolAndKeepsTheRangePrt()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void UnmapToPrtOnARangeThatIsNotPrtFails()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

        amm.Give(0x20_0000, auto: true);
        var range = AreaStart + 0x700_0000;
        amm.Record(c => c.Map(range, 4 * Page, 0, CpuReadWrite));
        amm.Submit();

        amm.Record(c => c.UnmapToPrt(range, 4 * Page));

        Assert.Equal(Einval, amm.Submit(expect: Einval));
    }

    [Fact]
    public void AnAllocateOverBackedPagesChangesTheirProtectionAndBacksTheRest()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void RemapIntoPrtMovesTheSourcePagesIntoAPrtRange()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void RemapIntoPrtNeedsAPrtDestination()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

        amm.Give(0x20_0000, auto: true);
        var dest = AreaStart + 0xA00_0000;
        var source = AreaStart + 0xA10_0000;
        amm.Record(c => c.Map(source, Page, 0, CpuReadWrite));
        amm.Submit();

        amm.Record(c => c.RemapIntoPrt(dest, source, Page, CpuReadWrite));

        Assert.Equal(Einval, amm.Submit(expect: Einval));
        amm.Write(source, 5);
    }

    [Fact]
    public void RemapMovesPagesAndKeepsTheirContent()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void RemapOntoItselfChangesTheProtectionOnly()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void MultiMapMapsTheSamePagesAtASecondAddress()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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
    [Fact]
    public void AMultiMappedPageStaysOutOfThePoolUntilEveryViewIsUnmapped()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void MultiMapOverItsOwnSourceIsRejected()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

        amm.Give(0x20_0000, auto: true);
        var source = AreaStart + 0xE00_0000;
        amm.Record(c => c.Map(source, 2 * Page, 0, CpuReadWrite));
        amm.Submit();

        amm.Record(c => c.MultiMap(source + Page, source, 2 * Page, CpuReadWrite));

        Assert.Equal(Einval, amm.Submit(expect: Einval));
    }

    [Fact]
    public void ModifyProtectReplacesOnlyTheMaskedBits()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void ModifyMtypeProtectChangesTheProtectionOfAMappedRange()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void ModifyProtectOnAnUnmappedRangeFails()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

        amm.Give(0x20_0000, auto: true);
        var range = AreaStart + 0xFC0_0000;
        amm.Record(c => c.Map(range, Page, 0, CpuReadWrite));
        amm.Submit();

        amm.Record(c => c.ModifyProtect(range, 2 * Page, CpuRead, 0x03));

        Assert.Equal(Einval, amm.Submit(expect: Einval));
    }

    [Fact]
    public void MapDirectMapsTheNamedDirectMemoryAndUnmapReleasesIt()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void AMapOverMappedPagesReplacesThemAndReturnsTheirPages()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

        amm.Give(0x20_0000, auto: true);
        var range = AreaStart + 0x1100_0000;
        amm.Record(c => c.Map(range, 0x80 * Page, 0, CpuReadWrite));
        amm.Submit();

        // The second map needs the same pages, so the first has to return them.
        amm.Record(c => c.Map(range, 0x80 * Page, 0, CpuReadWrite));
        amm.Submit();

        amm.Write(range + 0x7F * Page, 6);
    }

    [Fact]
    public void AnUnmapInTheMiddleOfAMapKeepsTheRest()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void EveryRecordedCommandTakesOneRecordAndTheMeasureCallsAgree()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

        amm.Give(0x20_0000, auto: true);
        var a = AreaStart + 0x1300_0000;
        var b = AreaStart + 0x1310_0000;
        var recorders = new (Action<AmmHarness.Commands> Record, ulong Size)[]
        {
            (c => c.Map(a, Page, 0, CpuReadWrite), AmmRecordSize),
            (c => c.MapWithGpuMaskId(a, Page, 0, CpuReadWrite, 1), AmmRecordSize),
            (c => c.MapDirect(a, 0, Page, 0, CpuReadWrite), AmmRecordSize),
            (c => c.MapDirectWithGpuMaskId(a, 0, Page, 0, CpuReadWrite), AmmRecordSize),
            (c => c.Unmap(a, Page), AmmRecordSize),
            (c => c.Remap(b, a, Page, CpuReadWrite), AmmRecordSize),
            (c => c.RemapWithGpuMaskId(b, a, Page, CpuReadWrite, 1), AmmRecordSize),
            (c => c.MultiMap(b, a, Page, CpuReadWrite), AmmRecordSize),
            (c => c.MultiMapWithGpuMaskId(b, a, Page, CpuReadWrite, 1), AmmRecordSize),
            (c => c.ModifyProtect(a, Page, CpuRead, 3), AmmRecordSize),
            (c => c.ModifyProtectWithGpuMaskId(a, Page, CpuRead, 3, 1), AmmRecordSize),
            (c => c.ModifyMtypeProtect(a, Page, 1, CpuRead, 3), AmmRecordSize),
            (c => c.ModifyMtypeProtectWithGpuMaskId(a, Page, 1, CpuRead, 3, 1), AmmRecordSize),
            (c => c.MapAsPrt(a, Page), AmmPrtRecordSize),
            (c => c.AllocatePaForPrt(a, Page, 0, CpuReadWrite), AmmPrtRecordSize),
            (c => c.RemapIntoPrt(b, a, Page, CpuReadWrite), AmmRecordSize),
            (c => c.UnmapToPrt(a, Page), AmmPrtRecordSize),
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
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeMapDirect, a, 0, Page, 0, CpuReadWrite));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeMapDirectWithGpuMaskId, a, 0, Page, 0, CpuReadWrite, 1));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeUnmap, a, Page));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeRemap, b, a, Page, CpuReadWrite));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeRemapWithGpuMaskId, b, a, Page, CpuReadWrite, 1));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeMultiMap, b, a, Page, CpuReadWrite));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeMultiMapWithGpuMaskId, b, a, Page, CpuReadWrite, 1));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeModifyProtect, a, Page, CpuRead, 3));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeModifyProtectWithGpuMaskId, a, Page, CpuRead, 3, 1));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeModifyMtypeProtect, a, Page, 1, CpuRead, 3));
        Assert.Equal((int)AmmRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeModifyMtypeProtectWithGpuMaskId, a, Page, 1, CpuRead, 3, 1));
        Assert.Equal((int)AmmPrtRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeMapAsPrt, a, Page));
        Assert.Equal((int)AmmPrtRecordSize, amm.Measure(AmprExports.AmmMeasureCommandSizeAllocatePaForPrt, a, Page, 0, CpuReadWrite));
    }

    [Fact]
    public void MeasureCallsRejectWhatTheCommandsWouldReject()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void InvalidArgumentsAreRejectedWithoutRecording()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void AnUnboundBufferIsPermissionDenied()
    {
        using var amm = new AmmHarness(bindBuffer: false);
        if (!amm.AreaAvailable)
        {
            return;
        }

        var a = AreaStart + 0x1600_0000;
        Assert.Equal(Eperm, amm.Record(c => c.MapAsPrt(a, Page), allowFailure: true));
        Assert.Equal(Eperm, amm.Record(c => c.AllocatePaForPrt(a, Page, 0, CpuReadWrite), allowFailure: true));
        Assert.Equal(Eperm, amm.Record(c => c.UnmapToPrt(a, Page), allowFailure: true));
        Assert.Equal(Eperm, amm.Record(c => c.RemapIntoPrt(a, a + Page, Page, CpuReadWrite), allowFailure: true));
    }

    [Fact]
    public void AmmUsageStatsReportTheEmptyPagePool()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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

    [Fact]
    public void SubmitVariantsReportAnIdThatWaitAccepts()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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
    }

    [Fact]
    public void AFailedCommandIsReportedBySubmitVariant2()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

        amm.Give(0x20_0000, auto: true);
        amm.Record(c => c.UnmapToPrt(AreaStart + 0x1800_0000, Page));

        amm.SubmitWithId(variant: 2);

        Assert.Equal(Einval, amm.PreviousSubmitResult);
    }

    [Fact]
    public void SetPageTablePoolThresholdSucceeds()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

        amm.Context[CpuRegister.Rdi] = 50;
        Assert.Equal(0, AmprExports.AmmSetPageTablePoolOccupancyNotificationThreshold(amm.Context));
    }

    // The aliasing refcount must not lose pages when a title maps, aliases and unmaps in different orders.
    [Fact]
    public void RemapKeepsPoolReferencesWhenSourceAndAliasMove()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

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
    public void DeviceAmmBuffersDrainOnceAndKeepGpuWorkInOrder()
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
            // The first drain has to finish this copy before the first unmap removes its source.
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
            Assert.Equal((1, 1UL), mixed);
            Assert.Equal((1, 1UL), unmaps);

            // A second map of the same initially fresh address replaces the first map.
            amm.Record(c => c.Map(fresh, size, 0, CpuGpuReadWrite));
            amm.Record(c => c.Map(fresh, size, 0, CpuGpuReadWrite));
            amm.Submit();
            Assert.Equal((1, 1UL), relay.TakeCounts());

            amm.Record(c => c.Unmap(fresh, size));
            amm.Record(c => c.Counter(117, 88));
            var failingOffset = (uint)amm.Offset;
            amm.Record(c => c.UnmapToPrt(fresh, size));
            amm.Record(c => c.Counter(117, 89));
            Assert.Equal(0, AmprExports.SubmitCommandBuffer(amm.Context, amm.CommandBuffer, AmprExports.AmprEngine.Amm, 0, null, out var failed));
            Assert.True(failed!.CompletedInline);
            Assert.Equal(Einval, failed.ExecutionResult);
            Assert.Equal(failingOffset, failed.ErrorOffset);
            Assert.Equal(88UL, AmprExports.ReadCounter(117, 1));
        }
        finally { GuestGpuMemoryHook.Attach(previous); }
    }

    [AmmTheory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task OnlyAnUncachedUnmapCanPassAPresentationCompletion(bool buffer, bool image, bool presentation)
    {
        using var amm = new AmmHarness();
        amm.RequireArea();

        const ulong address = AreaStart + 0x800000;
        amm.Give(0x200000, auto: true);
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
            amm.Record(c => c.Map(address, Page, 0, CpuGpuReadWrite));
            amm.Submit();
            if (image)
            {
                var request = ImageCacheTestSupport.Color32(address);
                gpu.Acquire(ref request);
            }
            gpu.Worker.Run(() =>
            {
                if (buffer) _ = gpu.Cache.FindBuffer(address, Page);
                Assert.Equal(!buffer && !image, gpu.Gpu.IsRangeUncached(address, Page));
                gpu.Scheduler.QueuePriorityCompletionAction(() =>
                {
                    entered.Set();
                    release.Wait();
                }, presentation);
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
            Assert.Equal(presentation && !buffer && !image, passed);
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
        using var device = new HeadlessVulkanFixture();
        if (!GatePrerequisites.Ready(device.Vulkan)) return;
        using var gpu = new CacheHarness(device.Vulkan!, memory: (PhysicalVirtualMemory)amm.Context.Memory);
        using var atRelay = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(gpu.Gpu);
        try
        {
            const ulong active = AreaStart + 0x300000, destination = active + 4 * Page;
            amm.Give(0x200000, auto: true);
            amm.Record(c => c.Map(active, Page, 0, CpuGpuReadWrite));
            amm.Record(c => c.Map(destination, Page, 0, CpuReadWrite));
            amm.Submit();
            var file = reads.File("queued.bin", [1, 2, 3, 4]);
            var head = reads.Build(0, (ctx, buffer) => new AmmHarness.Commands(ctx, buffer).Unmap(active, Page));
            amm.Record(c => c.Unmap(destination, Page));

            gpu.Gpu.AttachGpuQueue(new MappingTestRelay(gpu) { Requested = () =>
            {
                atRelay.Set();
                Assert.True(resume.Wait(ReadBuffers.Timeout));
            } }, gpu.Scheduler);
            var headContext = new CpuContext(amm.Context.Memory, Generation.Gen5);
            var first = Task.Run(() =>
            {
                Assert.Equal(0, AmprExports.SubmitCommandBuffer(headContext, head, AmprExports.AmprEngine.Amm, 0, null, out var run));
                Assert.True(run!.CompletedInline);
                Assert.Equal(0, run.ExecutionResult);
            });
            Task<AmprExports.AmprSubmission>? unmap = null;
            AmprExports.AmprSubmission? read = null;
            bool ranWhileQueueBusy;
            try
            {
                Assert.True(atRelay.Wait(ReadBuffers.Timeout));
                var issuer = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
                unmap = Task.Factory.StartNew(() =>
                {
                    issuer.SetResult(Thread.CurrentThread);
                    return amm.SubmitRaw(new CpuContext(amm.Context.Memory, Generation.Gen5));
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var thread = await issuer.Task.WaitAsync(ReadBuffers.Timeout);
                // The unmap has reached the contended queue lock. Its pages are still available to the APR queue.
                Assert.True(SpinWait.SpinUntil(() => (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, ReadBuffers.Timeout));
                read = reads.Submit(1, 1, reads.Read(file, destination, 4), reads.Write(reads.Status, 2));
                ranWhileQueueBusy = read.Wait(TimeSpan.FromSeconds(2));
            }
            finally
            {
                resume.Set();
                await first.WaitAsync(ReadBuffers.Timeout);
                if (unmap is not null)
                {
                    var run = await unmap.WaitAsync(ReadBuffers.Timeout);
                    Assert.True(run.Wait(ReadBuffers.Timeout));
                    Assert.Equal(0, run.ExecutionResult);
                }
            }
            Assert.True(read!.Wait(ReadBuffers.Timeout));
            Assert.Equal(0, read.ExecutionResult);
            Assert.True(ranWhileQueueBusy, "APR waited for an unmap outside the AMM queue.");
            Assert.Equal(2UL, amm.Read(reads.Status));
        }
        finally { GuestGpuMemoryHook.Attach(previous); }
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
    [Fact]
    public void TheAmmReservationEndsBelowTheTopOfTheUserRange()
    {
        using var amm = new AmmHarness();
        if (!amm.AreaAvailable)
        {
            return;
        }

        Assert.True(AmprExports.ContainsAmmRange(0xC0_0000_0000UL - Page, Page));
        Assert.False(AmprExports.ContainsAmmRange(0xC0_0000_0000UL, Page));
        Assert.False(AmprExports.ContainsAmmRange(0xF0_0000_0000UL, 0xD0_0000UL));
        Assert.False(AmprExports.ContainsAmmRange(0xFB_1C3A_0000UL, 0xE3C6_0000UL));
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
            return AmprExports.ContainsAmmRange(AreaStart, Page);
        }


        // The AMM area is a fixed 256 GiB range with a 32 GiB multimap range after it. A process whose other tests or runtime already hold memory
        // inside it cannot reserve it, and the cases then have nothing to run against.
        public bool AreaAvailable => _areaAvailable ??= TryReserveArea();

        private bool? _areaAvailable;

        public CpuContext Context { get; }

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

        // Submits the recorded commands and returns the first failure the buffer reported, or the submit result.
        public int Submit(int expect = 0)
        {
            Context[CpuRegister.Rdi] = CommandBuffer;
            Context[CpuRegister.Rsi] = Offset;
            Context[CpuRegister.Rdx] = 0;
            Context[CpuRegister.Rcx] = Scratch + 0x100;
            Context[CpuRegister.R8] = Scratch + 0x108;
            Assert.Equal(0, AmprExports.AmmSubmitCommandBuffer2(Context));
            Assert.True(Context.TryReadUInt32(Scratch + 0x100, out var result));
            Assert.Equal(expect, unchecked((int)result));
            ClearRecorded();
            return unchecked((int)result);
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
