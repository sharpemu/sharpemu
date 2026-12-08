// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Codec;
using Xunit;

namespace SharpEmu.Libs.Tests.Codec;

public sealed class Videodec2CodecDetectionTests
{
    [Theory]
    // Persona 5 Royal's first access unit: a shown profile-0 key frame.
    [InlineData("824983426077F043", true)]
    // Profile 1 key frame.
    [InlineData("A2498342", true)]
    // Inter frames of the same stream.
    [InlineData("840080494E802140", false)]
    [InlineData("860040969C084761", false)]
    // Profile 2 key frame: a reserved bit shifts the sync code.
    [InlineData("9249834200", false)]
    // H.264 Annex-B access units.
    [InlineData("0000000109F00000", false)]
    [InlineData("000001674D401F", false)]
    [InlineData("8249", false)]
    public void DetectsVp9KeyFrames(string hex, bool expected)
    {
        Assert.Equal(expected, Videodec2Decoder.IsVp9KeyFrame(Convert.FromHexString(hex)));
    }
}
