// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

// Wave-wide tests compile as ballot compares on NVIDIA's own driver only.
public sealed class SubgroupVoteSelectionTests
{
    [Theory]
    [InlineData(DriverId.NvidiaProprietary, true)]
    [InlineData(DriverId.MesaRadv, false)]
    [InlineData(DriverId.AmdProprietary, false)]
    [InlineData(DriverId.IntelProprietaryWindows, false)]
    public void BallotsFollowTheDriver(DriverId driver, bool expected)
    {
        Assert.Equal(expected, VulkanVideoPresenter.SubgroupVotesAsBallotsFor(driver));
    }
}
