// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Direct;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Direct;

public sealed class AgingMapTests
{
    [Fact]
    public void EntriesInUseSurviveWhenTheMapFills()
    {
        var map = new AgingMap<int, string>(4);
        map.Add(0, "used");
        for (var key = 1; key < 100; key++)
        {
            map.Add(key, "other");
            Assert.True(map.TryGet(0, out var value));
            Assert.Equal("used", value);
        }

        Assert.False(map.TryGet(1, out _));
    }

    [Fact]
    public void AFullWorkingSetStaysComplete()
    {
        var map = new AgingMap<int, string>(8);
        for (var round = 0; round < 5; round++)
        {
            for (var key = 0; key < 8; key++)
            {
                if (round == 0) map.Add(key, "kept");
                Assert.True(map.TryGet(key, out _));
            }
        }

        map.Clear();
        Assert.False(map.TryGet(0, out _));
    }

    [Fact]
    public void AReplacedEntryIsNeverFoundAgain()
    {
        var map = new AgingMap<int, string>(2);
        map.Add(0, "old");
        map.Add(1, "other");
        map.Add(2, "other");
        map.Replace(0, "new");
        Assert.True(map.TryGet(0, out var value));
        Assert.Equal("new", value);
        map.Replace(0, "newest");
        Assert.True(map.TryGet(0, out value));
        Assert.Equal("newest", value);
    }

    [Fact]
    public void UnusedEntriesLeaveBeforeTheMapIsFull()
    {
        var map = new AgingMap<int, string>(1000, 2);
        map.Add(0, "used");
        for (var key = 1; key < 10; key++)
        {
            map.Add(key, "other");
            Assert.True(map.TryGet(0, out _));
        }

        Assert.False(map.TryGet(1, out _));
    }

    [Fact]
    public void ARenewedVariantKeepsItsDrawAndIsCapturedAgain()
    {
        var state = new DirectState(new DirectKey(1, 2), false);
        var variant = new DirectVariant(state, new DirectKey(3, 4)) { Recipe = new object(), Refused = true, Unstrandable = true, FailedCaptures = 256, VertexStreams = 3 };
        for (var draw = 1; draw < 256; draw++) Assert.False(variant.RetriesRefusal());
        Assert.True(variant.RetriesRefusal());
        var renewed = variant.Renewed();
        Assert.Same(variant.Template, renewed.Template);
        Assert.Equal(variant.Key, renewed.Key);
        Assert.Equal(3, renewed.VertexStreams);
        Assert.Null(renewed.Recipe);
        Assert.False(renewed.Refused);
        Assert.False(renewed.Unstrandable);
        Assert.Equal(0, renewed.FailedCaptures);
        Assert.True(variant.Refused);
        for (var draw = 1; draw < 1024; draw++) Assert.False(renewed.RetriesRefusal());
        Assert.True(renewed.RetriesRefusal());
    }

    [Fact]
    public void ARefusedStateIsTriedAgainLessOftenEachTime()
    {
        var state = new DirectState(new DirectKey(1, 2), true);
        for (var expected = 256; expected <= 65536; expected *= 4)
        {
            state.Refuse("test");
            var draws = 1;
            while (!state.RetriesRefusal()) draws++;
            Assert.Equal(expected, draws);
            var renewed = state.Renewed();
            Assert.NotEqual(state.Key, renewed.Key);
            Assert.Equal(DirectState.Unknown, renewed.Phase);
            Assert.True(renewed.Indirect);
            state = renewed;
        }
    }
}
