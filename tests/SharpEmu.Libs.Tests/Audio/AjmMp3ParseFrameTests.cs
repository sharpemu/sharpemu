// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Audio;
using Xunit;

namespace SharpEmu.Libs.Tests.Audio;

public class AjmMp3ParseFrameTests
{
    [Fact]
    public void Mpeg1Layer3_128k_44100_Stereo()
    {
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x64;

        Assert.True(AjmExports.TryParseMp3Frame(frame, parseOfl: false, out var info));

        Assert.Equal(417u, info.FrameSize);
        Assert.Equal(2u, info.Channels);
        Assert.Equal(1152u, info.SamplesPerChannel);
        Assert.Equal(128000u, info.Bitrate);
        Assert.Equal(44100u, info.SampleRate);
        Assert.Equal(0u, info.OflType);
    }

    [Fact]
    public void XingHeaderWithLameTag_ReportsFramesAndDelay()
    {
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x64;
        var xing = 4 + 32;
        "Info"u8.CopyTo(frame.AsSpan(xing));
        frame[xing + 7] = 0x01; // frames field present
        frame[xing + 8] = 0x00; frame[xing + 9] = 0x00; frame[xing + 10] = 0x01; frame[xing + 11] = 0x2C; // 300 frames
        var lame = xing + 12;
        "LAME"u8.CopyTo(frame.AsSpan(lame));
        frame[lame + 21] = 0x24; frame[lame + 22] = 0x00; // delay 576 (0x240)

        Assert.True(AjmExports.TryParseMp3Frame(frame, parseOfl: true, out var info));

        Assert.Equal(1u, info.OflType);
        Assert.Equal(300u, info.FrameCount);
        Assert.Equal(576u, info.EncoderDelay);
        Assert.Equal(300u * 1152u - 576u, info.TotalSamples);
    }

    [Fact]
    public void BadSync_IsRejected()
    {
        Assert.False(AjmExports.TryParseMp3Frame(new byte[] { 0x12, 0x34, 0x56, 0x78 }, false, out _));
    }
}
