// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.Scheduling;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Direct;

public sealed class PlacedStoresTests
{
    private const ulong Block = 1UL << PlacedStores.BlockShift;

    private static void Repeat(PlacedStores stores, ulong address, ulong size)
    {
        for (var index = 0; index < PlacedStores.RepeatedStores; index++) Assert.True(stores.Note(address, size));
    }

    [Fact]
    public void ABlockIsFollowedOnceTheSameFrameStoresToItRepeatedly()
    {
        var stores = new PlacedStores();
        Assert.False(stores.Reach(0, ulong.MaxValue));
        Assert.False(stores.Note(5 * Block, 0));
        for (var index = 1; index < PlacedStores.RepeatedStores; index++)
        {
            Assert.True(stores.Note(5 * Block + 0x100, 64));
            Assert.False(stores.Reach(5 * Block, Block));
        }

        Assert.True(stores.Note(5 * Block + 0x8000, 64));
        Assert.True(stores.Reach(5 * Block, Block));
        Assert.False(stores.Note(5 * Block + 0x200, 64));
        Assert.True(stores.Note(6 * Block - 32, 64));
        Assert.Equal(PlacedStores.RepeatedStores + 2, stores.Count);
    }

    [Fact]
    public void StoresSpreadOverFramesDoNotFollowABlock()
    {
        var stores = new PlacedStores();
        for (var frame = 1; frame < 50; frame++)
        {
            stores.EnterFrame(frame);
            Assert.True(stores.Note(5 * Block, 4));
            Assert.False(stores.Reach(5 * Block, Block));
        }
    }

    [Fact]
    public void AFollowedBlockIsLeftAfterFramesWithFewStores()
    {
        var stores = new PlacedStores();
        Repeat(stores, 5 * Block, 4);
        stores.EnterFrame(3);
        for (var index = 0; index < PlacedStores.RepeatedStores; index++) Assert.False(stores.Note(5 * Block, 4));
        for (var frame = 4; frame <= 3 + PlacedStores.KeptFrames; frame++)
        {
            stores.EnterFrame(frame);
            Assert.True(stores.Reach(5 * Block, 4));
            Assert.False(stores.Note(5 * Block, 4));
        }

        stores.EnterFrame(4 + PlacedStores.KeptFrames);
        Assert.False(stores.Reach(5 * Block, 4));
        Assert.True(stores.Note(5 * Block, 4));
    }

    [Fact]
    public void ARangeIsReachedByTheBlocksItTouches()
    {
        var stores = new PlacedStores();
        Repeat(stores, 5 * Block + 0x100, 64);
        Repeat(stores, 900 * Block, 64);
        Assert.True(stores.Reach(5 * Block + 0xF000, 16));
        Assert.True(stores.Reach(4 * Block, Block + 1));
        Assert.True(stores.Reach(0, 1000 * Block));
        Assert.False(stores.Reach(4 * Block, Block));
        Assert.False(stores.Reach(6 * Block, 100 * Block));
    }

    [Fact]
    public void TooManyBlocksStartOverAndCountAsNew()
    {
        var stores = new PlacedStores();
        for (var index = 0UL; index < PlacedStores.MostBlocks; index++) Repeat(stores, index * Block, 4);
        Assert.False(stores.Note(0, 4));
        Repeat(stores, PlacedStores.MostBlocks * Block, 4);
        Assert.True(stores.Reach(PlacedStores.MostBlocks * Block, 4));
        Assert.False(stores.Reach(0, 4));
        Assert.True(stores.Note(0, 4));
        Assert.True(stores.Note(0, (ulong)(PlacedStores.MostBlocks + 1) * Block));
    }

    [Fact]
    public void AWriteWithKnownBytesDoesNotMoveTheUnplacedOrdinal()
    {
        var pending = new PendingGuestPublications();
        var label = pending.Add(0, 0x1000, 4);
        var unplaced = pending.UnplacedOrdinal;
        pending.AddWrite(0, 0x2000, 4, new byte[4], label);
        Assert.Equal(unplaced, pending.UnplacedOrdinal);
        Assert.True(pending.Ordinal > unplaced);
        pending.AddWrite(0, 0x3000, 4);
        Assert.Equal(pending.Ordinal, pending.UnplacedOrdinal);
        pending.Add(0, 0x4000, 4);
        Assert.Equal(pending.Ordinal, pending.UnplacedOrdinal);
    }
}
