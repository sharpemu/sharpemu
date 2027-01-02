// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Cpu.Native;
using SharpEmu.HLE;
using Xunit;

namespace SharpEmu.Libs.Tests.Cpu;

public sealed class RoutineImportResultsTests
{
    private static readonly ModuleManager Modules = CreateModules();

    [Theory]
    [InlineData("gEpBkcwxUjw", 0xFFFFFFFFu)]
    [InlineData("wuCroIGjt2g", 0xFFFFFFFFu)]
    [InlineData("6c3rCVE-fTU", 0xFFFFFFFFu)]
    [InlineData("E6ao34wPw+U", 0xFFFFFFFFu)]
    [InlineData("1-LFLmRFxxM", 0x80020011u)]
    [InlineData("1-LFLmRFxxM", 0x8002001Eu)]
    [InlineData("naInUjYt3so", 0x8002001Eu)]
    [InlineData("AUXVxWeJU-A", 0x80020002u)]
    [InlineData("c812oYs7Vsc", 0x80020002u)]
    [InlineData("UNMEa+5lrUA", 0x80020002u)]
    [InlineData("J+LF6LwObXU", 0x80020002u)]
    [InlineData("4czppHBiriw", 0x80020016u)]
    [InlineData("rVjRvHJ0X6c", 0x8002000Du)]
    [InlineData("BHouLQzh0X0", 0x8002000Du)]
    [InlineData("304ooNZxWDY", 0x80410123u)]
    [InlineData("9wO9XrMsNhc", 0x80410123u)]
    [InlineData("OXXX4mUk3uk", 0x8041013Du)]
    [InlineData("OXXX4mUk3uk", 0x80410124u)]
    [InlineData("Nd91WaWmG2w", 0x804101E1u)]
    [InlineData("A+NVAFu4eCg", 0x817B5224u)]
    [InlineData("+4DegjBqV1g", 0x80550006u)]
    [InlineData("3Tcz5bNCfZQ", 0x80550006u)]
    [InlineData("r8mVMwlafF8", 0x80550006u)]
    [InlineData("xddD23+8TfQ", 0x817D0007u)]
    [InlineData("5LiMEPuW0DQ", 0x817D0007u)]
    [InlineData("-qLsfDAywIY", 0x8093000Fu)]
    [InlineData("ZP4e7rlzOUk", 0x809F0008u)]
    [InlineData("j8xKtiFj0SY", 0x809F0008u)]
    [InlineData("RQOqDbk3bSU", 0x809F0008u)]
    [InlineData("YuH2FA7azqQ", 0x80B80003u)]
    [InlineData("DscD1i9HX1w", 0x80920007u)]
    [InlineData("2JgFB2n9oUM", 0x80920007u)]
    [InlineData("gjP9-KQzoUk", 0x80920003u)]
    [InlineData("Nv8c-Kb+DUM", 0x80290016u)]
    public void OnlyTheRoutineResultOfAnExportIsLeftOut(string nid, uint result)
    {
        Assert.True(Modules.TryGetExport(nid, out var export));
        Assert.True(RoutineImportResults.Contains(export.Name, unchecked((int)result)));
        Assert.False(RoutineImportResults.Contains(export.Name, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT));
        Assert.False(RoutineImportResults.Contains(export.Name, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT));
    }

    [Fact]
    public void AFailedAllocationStaysAWarning()
    {
        Assert.True(Modules.TryGetExport("B+vc2AO2Zrc", out var export));
        Assert.False(RoutineImportResults.Contains(export.Name, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TRY_AGAIN));
    }

    private static ModuleManager CreateModules()
    {
        var modules = new ModuleManager();
        modules.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        return modules;
    }
}
