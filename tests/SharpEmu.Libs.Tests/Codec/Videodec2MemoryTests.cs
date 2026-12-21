// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Codec;
using Xunit;

namespace SharpEmu.Libs.Tests;

public sealed class Videodec2MemoryTests
{
    private const ulong Base = 0x1_0000_0000;

    [Theory]
    [InlineData(1920u, 1088u, 2048UL * 1088 * 3 / 2)]
    [InlineData(544u, 304u, 768UL * 304 * 3 / 2)]
    [InlineData(0u, 0u, 16UL * 1024 * 1024)]
    [InlineData(uint.MaxValue, uint.MaxValue, 16UL * 1024 * 1024)]
    public void FrameBufferSizeFollowsTheConfiguredPicture(uint width, uint height, ulong expected)
    {
        var context = new CpuContext(new FakeCpuMemory(Base, 0x1000), Generation.Gen5);
        Assert.True(context.TryWriteUInt32(Base + 0x18, width));
        Assert.True(context.TryWriteUInt32(Base + 0x1C, height));
        context[CpuRegister.Rdi] = Base;
        context[CpuRegister.Rsi] = Base + 0x100;
        Assert.Equal(0, Videodec2Exports.Videodec2QueryDecoderMemoryInfo(context));
        Assert.True(context.TryReadUInt64(Base + 0x138, out var frameBytes));
        Assert.Equal(expected, frameBytes);
    }

    // Ghost of Yotei's player: a fixed pool holds the compute queue, the decoder memory and at least four frames.
    [Theory]
    [InlineData(1920u, 1088u, 72UL << 20)]
    [InlineData(544u, 304u, 13UL << 20)]
    public void FourFramesFitTheGamesPool(uint width, uint height, ulong pool)
    {
        var context = new CpuContext(new FakeCpuMemory(Base, 0x1000), Generation.Gen5);
        Assert.True(context.TryWriteUInt32(Base + 0x18, width));
        Assert.True(context.TryWriteUInt32(Base + 0x1C, height));
        context[CpuRegister.Rdi] = Base + 0x200;
        Assert.Equal(0, Videodec2Exports.Videodec2QueryComputeMemoryInfo(context));
        context[CpuRegister.Rdi] = Base;
        context[CpuRegister.Rsi] = Base + 0x100;
        Assert.Equal(0, Videodec2Exports.Videodec2QueryDecoderMemoryInfo(context));
        Assert.True(context.TryReadUInt64(Base + 0x208, out var compute));
        Assert.True(context.TryReadUInt64(Base + 0x128, out var gpu));
        Assert.True(context.TryReadUInt64(Base + 0x138, out var frame));
        Assert.True(compute + gpu + 4 * frame <= pool);
    }
}
