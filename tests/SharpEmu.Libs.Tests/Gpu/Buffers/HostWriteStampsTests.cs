// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

public sealed class HostWriteStampsTests
{
    // A binding can be as wide as the whole heap of a title. Memory beside it stays as it was.
    [Theory]
    [InlineData(0x1000ul, 0x4000ul)]
    [InlineData(0xB20_0000ul, 0x10_0000ul)]
    public void AWriteCountsForItsOwnMemoryOnly(ulong size, ulong reach)
    {
        const ulong address = 0x10_0000_0000;
        var stamps = new HostWriteStamps();
        stamps.Note(address, size);
        Assert.True(stamps.WrittenSince(address, 4, 0));
        Assert.True(stamps.WrittenSince(address + size - 4, 4, 0));
        Assert.False(stamps.WrittenSince(address + size + reach, 4, 0));
        Assert.False(stamps.WrittenSince(address - 4, 4, 0));
        Assert.False(stamps.WrittenSince(address, 4, stamps.Ordinal));
    }

    [Theory]
    [InlineData(4ul)]
    [InlineData(0x1_0000ul)]
    [InlineData(0x40_0000ul)]
    public void AWideRangeHearsOnlyOfWritesInsideItOnceItsBlocksAreTracked(ulong size)
    {
        const ulong address = 0x10_0000_0000, wide = 0x800_0000;
        var stamps = new HostWriteStamps();
        stamps.Note(address, size);
        var untracked = stamps.Ordinal;
        stamps.TrackPartlyWrittenBlocks();
        var mark = stamps.Ordinal;
        stamps.Note(address + wide + 0x10_0000, size);
        Assert.False(stamps.WrittenSince(address, wide, mark));
        Assert.True(stamps.WrittenSince(address, wide, untracked - 1));
        stamps.Note(address + wide - 4, 4);
        Assert.True(stamps.WrittenSince(address, wide, mark));
        Assert.False(stamps.WrittenSince(address, wide, stamps.Ordinal));
        stamps.Note(address + 0x200_0000, size);
        Assert.True(stamps.WrittenSince(address, wide, mark + 2));
    }
}
