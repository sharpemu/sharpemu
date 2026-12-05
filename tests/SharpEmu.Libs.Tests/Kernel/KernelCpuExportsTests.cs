// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

public sealed class KernelCpuExportsTests
{
    [Theory]
    [InlineData(0x7FUL, 6, 6)]
    [InlineData(0x7FUL, 7, 0)]
    [InlineData(0x7FUL, 15, 1)]
    [InlineData(0b1010_0000UL, 0, 5)]
    [InlineData(0b1010_0000UL, 1, 7)]
    [InlineData(0b1010_0000UL, 2, 5)]
    [InlineData(0UL, 3, 0)]
    public void TheCurrentCpuIsOneTheThreadMayRunOn(ulong mask, int hostProcessor, int expected) =>
        Assert.Equal(expected, KernelCpuExports.GuestCpuOf(mask, hostProcessor));
}
