// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.GnmMode.Gpu;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

public sealed class GnmLodStatisticsTests
{
    private const ulong Report = StreamRunner.LabelAddress;
    private const uint HalfBytes = 256 * 8;
    private const uint PacketHeaderWord = 0xC0028E00;

    [Fact]
    public void ThePacketFillsBothCounterHalves()
    {
        var runner = new StreamRunner();
        runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        const uint size = MipStatistics.FirstCounterOffset + 2 * HalfBytes;

        Assert.Equal(SubmissionProgress.Complete,
            runner.Run([PacketHeaderWord, size - 32, unchecked((uint)(Report >> 6)), (uint)(Report >> 38)]));

        Assert.Equal(MipStatistics.FirstCounterOffset, runner.Host.ReadDword(Report));
        const ulong first = Report + MipStatistics.FirstCounterOffset;
        for (var offset = 0u; offset < HalfBytes; offset += sizeof(uint))
            Assert.Equal(runner.Host.ReadDword(first + offset), runner.Host.ReadDword(first + HalfBytes + offset));
        Assert.Equal(255u, runner.Host.ReadDword(first + HalfBytes + 255 * 8) >> 24);
    }

    [Theory]
    [InlineData(0u, false, 0u)]
    [InlineData((1u << 20) | (0x5Au << 12), true, 0x5Au)]
    [InlineData(0x5Au << 12, false, 0u)]
    public void TheCounterBankOfATextureIsItsStatisticsSlot(uint counterWord, bool counted, uint slot)
    {
        uint[] image = [0x00123456, 10u << 20, 1023u | (511u << 14), (9u << 28) | (8u << 20) | 0xFAC, 1023u << 13, 0, counterWord | 0xFFF, 0];

        var texture = new TextureDescriptorWords(GcnImageDescriptor.Normalize(image, ShaderStage.Pixel, 1, "test"));

        Assert.Equal(counted, texture.MipStatsEnabled);
        Assert.Equal(slot, texture.MipStatsSlot);
    }
}
