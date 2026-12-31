// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Diagnostics;
using SharpEmu.Logging;
using Xunit;

namespace SharpEmu.Libs.Tests;

public sealed class GcFootprintTests
{
    [Theory]
    [InlineData(16, 8, true)]
    [InlineData(32, 2, true)]
    [InlineData(32, 0, true)]
    [InlineData(32, 3, false)]
    [InlineData(-1, -1, false)]
    public void UsesPhysicalCapacityOrAvailableMemory(int totalGiB, int availableGiB, bool expected)
    {
        Assert.Equal(expected, GcFootprint.Constrained(new HostMemoryAvailability(64L << 30,
            (long)availableGiB << 30, (long)totalGiB << 30)));
    }

    [Theory]
    [InlineData(0, 512, false)]
    [InlineData(1024, 1537, true)]
    [InlineData(4096, 5120, false)]
    [InlineData(4096, 5121, true)]
    public void AsksForACollectionAfterAQuarterOfGrowth(int aliveMiB, int occupiedMiB, bool expected) =>
        Assert.Equal(expected, GcFootprint.HasGrown((long)aliveMiB << 20, (long)occupiedMiB << 20));

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "4000000")]
    public void SelectsOnlyMissingChildDefaults(bool compact, string? gen0)
    {
        var env = new Dictionary<string, string>();
        var selected = GcFootprint.MissingDefaults(compact, env.GetValueOrDefault).ToDictionary();
        Assert.Equal(gen0, selected.GetValueOrDefault("DOTNET_GCgen0size"));
        Assert.Equal(gen0, selected.GetValueOrDefault("DOTNET_GCgen0MaxBudget"));
        Assert.Equal("200000", selected["DOTNET_GCLOHThreshold"]);
        Assert.Equal(compact ? "5" : null, selected.GetValueOrDefault("DOTNET_GCConserveMemory"));
        env["DOTNET_GCgen0size"] = "2000000";
        env["COMPlus_GCConserveMemory"] = "1";
        selected = GcFootprint.MissingDefaults(compact, env.GetValueOrDefault).ToDictionary();
        Assert.DoesNotContain("DOTNET_GCgen0size", selected.Keys);
        Assert.DoesNotContain("DOTNET_GCConserveMemory", selected.Keys);
        Assert.Equal("8000000", selected["DOTNET_GCGen1MaxBudget"]);
        env["COMPlus_GCGen1MaxBudget"] = "100000";
        Assert.DoesNotContain(GcFootprint.MissingDefaults(compact, env.GetValueOrDefault),
            pair => pair.Key == "DOTNET_GCGen1MaxBudget");
    }

    [Theory]
    [InlineData(-1L, 0L)]
    [InlineData(16L << 30, (16L << 30) / 5)]
    [InlineData((16L << 30) + 1, 0L)]
    [InlineData(32L << 30, 0L)]
    public void OnlyASmallHostReservesAWorkingSet(long total, long reserved) =>
        Assert.Equal(reserved, HostWorkingSet.ReservedBytes(total));

    [Fact]
    public void AWorkingSetCanBeReservedAndGivenBack()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(HostWorkingSet.TryReserve(64L << 20, 1L << 30));
        Assert.True(HostWorkingSet.TryReserve(1L << 20, 1L << 30));
    }
}
