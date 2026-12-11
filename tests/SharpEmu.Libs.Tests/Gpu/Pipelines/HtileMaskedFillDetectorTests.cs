// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Tests.Agc;
using SharpEmu.ShaderCompiler;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// AGC's masked fill, as Ghost of Yotei clears the HTile of its shadow maps (cs 0xB25B01FF1361E795, its code as dumped).
public sealed class HtileMaskedFillDetectorTests
{
    private const ulong ShaderAddress = 0x1_0000;

    // v_lshl_add_u32 v4, s12, 6, v0; buffer_load_format_xyzw v[0:3], v4, s[0:3], 0 idxen; s_waitcnt;
    // v_and_or_b32 v<i>, s<8+i>, v<i>, s<4+i> (i = 0..3); buffer_store_format_xyzw v[0:3], v4, s[0:3], 0 idxen; s_endpgm.
    internal static readonly uint[] YoteiHtileFill =
    [
        0xD7460004, 0x04010C0C, 0xE00C2000, 0x80000004, 0xBF8C3F70,
        0xD7710000, 0x00120008, 0xD7710001, 0x00160209, 0xD7710002, 0x001A040A, 0xD7710003, 0x001E060B,
        0xE01C2000, 0x80000004, 0xBF810000,
    ];

    [Fact]
    public void TheShadowMapHtileFillIsRecognized() =>
        Assert.Equal(new HtileMaskedFill(12, 0, 8, 4), HtileMaskedFillDetector.Detect(Decode(YoteiHtileFill)));

    // The store goes to another buffer (s[4:7]), or the third lane keeps another lane's bytes (v_and_or_b32 v2, s10, v1, s6):
    // not a fill in place.
    [Theory]
    [InlineData(14, 0x80010004u)]
    [InlineData(10, 0x0019020Au)]
    public void AnotherShapeIsNot(int word, uint value)
    {
        var words = (uint[])YoteiHtileFill.Clone();
        words[word] = value;
        Assert.Null(HtileMaskedFillDetector.Detect(Decode(words)));
    }

    // The index in v2, inside the load's v[0:3] (review5 #2): the load overwrites the index, so the store writes the record
    // its loaded value names, not the one it read. Not a fill in place.
    [Fact]
    public void AnIndexTheLoadOverwritesIsNot()
    {
        var words = (uint[])YoteiHtileFill.Clone();
        words[0] = 0xD7460002; // v_lshl_add_u32 v2, s12, 6, v0
        words[3] = 0x80000002; // buffer_load_format_xyzw v[0:3], v2, ...
        words[14] = 0x80000002; // buffer_store_format_xyzw v[0:3], v2, ...
        Assert.Null(HtileMaskedFillDetector.Detect(Decode(words)));
    }

    private static Gen5ShaderProgram Decode(uint[] words)
    {
        var memory = new FakeCpuMemory(ShaderAddress, 0x2000);
        Gen5ShaderAtomicDecodeTests.WriteProgram(memory, ShaderAddress, words);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(new CpuContext(memory, Generation.Gen5), ShaderAddress, out var program, out var error), error);
        return program;
    }
}
