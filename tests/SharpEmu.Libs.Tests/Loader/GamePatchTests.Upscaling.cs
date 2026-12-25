// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Loader;
using SharpEmu.Libs.VideoOut.Upscaling;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

public sealed partial class GamePatchTests
{
    private const string PresetLines = "<Line Type=\"bytes32\" Address=\"0x10000010\" Value=\"1600\"/><Line Type=\"byte\" Address=\"0x10000030\" Value=\"7\"/>";

    private void WriteUpscalingPatch(string attributes = "OutputWidth=\"3840\" OutputHeight=\"2160\"") =>
        File.WriteAllText(XmlPath, Xml(PresetLines).Replace("</Patch>", $$"""
              <Upscaling AppVer="01.004.000" ImageBase="0x10000000" AppElf="eboot.bin" {{attributes}}>
                <PatchList>
                  <Line Type="bytes32" Address="0x10000010" Value="RenderWidth"/>
                  <Line Type="bytes32" Address="0x10000014" Value="RenderHeight"/>
                  <Line Type="bytes32" Address="0x10000018" Value="JitterPhases"/>
                  <Line Type="bytes" Address="0x1000001c" Value="6690"/>
                </PatchList>
              </Upscaling>
            </Patch>
            """));

    private static SuperResolutionPlan Plan(uint width, uint height) =>
        SuperResolutionPlan.Create(SuperResolutionQuality.Quality, 2560, 1440, width, height);

    [Fact]
    public void UpscalingEntryIsNotAPatchTheUserSelects()
    {
        WriteUpscalingPatch();

        Assert.Equal("Test patch", Assert.Single(Repository.Load("PPSA00001")).Name);
        Assert.Empty(Repository.LoadActive("PPSA00001", "01.004.000", Assert.Fail));
    }

    [Fact]
    public void UpscalingEntryOverridesThePresetResolution()
    {
        WriteUpscalingPatch();
        Repository.SetEnabled("PPSA00001", Assert.Single(Repository.Load("PPSA00001")), true);

        var active = Repository.LoadActive("PPSA00001", "01.004.000", Assert.Fail, Plan);

        Assert.Equal(["Test patch", "Upscaling 1728x972"], active.Select(patch => patch.Name));
        var memory = Memory();
        foreach (var patch in active)
        {
            Assert.True(patch.TryApply(memory, [Segment()], 0x8_0000_0000, out var error), error);
        }

        var bytes = new byte[0x40];
        Assert.True(memory.TryRead(0x8_0000_0000, bytes));
        Assert.Equal([1728, 972, 18], new[] { 0x10, 0x14, 0x18 }.Select(offset => BitConverter.ToInt32(bytes, offset)));
        Assert.Equal([0x66, 0x90], bytes[0x1c..0x1e]);
        Assert.Equal(7, bytes[0x30]);
    }

    [Fact]
    public void UpscalingEntryIdentifiesItsResolution()
    {
        WriteUpscalingPatch();

        var quality = Assert.Single(Repository.LoadActive("PPSA00001", "01.004.000", Assert.Fail, Plan));
        var dlaa = Assert.Single(Repository.LoadActive("PPSA00001", "01.004.000", Assert.Fail,
            (width, height) => SuperResolutionPlan.Create(SuperResolutionQuality.Dlaa, 2560, 1440, width, height)));

        Assert.NotEqual(quality.Id, dlaa.Id);
    }

    [Theory]
    [InlineData("PPSA00001", "01.004.000", true)]
    [InlineData("PPSA00001", "01.007.000", false)]
    [InlineData("PPSA99999", "01.004.000", false)]
    public void UpscalingIsSupportedOnlyWithAnEntryForTheGameAndVersion(string titleId, string version, bool expected)
    {
        WriteUpscalingPatch();

        Assert.Equal(expected, Repository.HasUpscaling(titleId, version, Assert.Fail));
    }

    [Theory]
    [InlineData("01.007.000", "OutputWidth=\"3840\" OutputHeight=\"2160\"")]
    [InlineData("01.004.000", "OutputWidth=\"3840\"")]
    public void UpscalingWithoutAUsableEntryIsReported(string version, string attributes)
    {
        WriteUpscalingPatch(attributes);
        var warnings = new List<string>();

        Assert.Empty(Repository.LoadActive("PPSA00001", version, warnings.Add, Plan));

        Assert.Contains(warnings, warning => warning.Contains(SuperResolutionSettings.QualityVariable, StringComparison.Ordinal));
    }
}
