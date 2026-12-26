// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Upscaling;
using SharpEmu.Libs.Psml;
using Xunit;

namespace SharpEmu.Libs.Tests.Psml;

public sealed class PsmlDispatchTests
{
    [Theory]
    [InlineData(900, true)]
    [InlineData(1000, false)]
    [InlineData(1100, false)]
    public void DispatchPacketPreservesTheMotionVectorConvention(int variant, bool jittered)
    {
        const ulong span = 0x1100;
        const ulong parameters = 0x1200;
        const ulong packetAddress = 0x1400;
        var cpu = new CpuContext(new FakeCpuMemory(0x1000, 0x1000), Generation.Gen5);
        cpu[CpuRegister.Rsi] = span;
        cpu[CpuRegister.Rdx] = parameters;
        Assert.True(cpu.TryWriteUInt64(span, packetAddress));
        Assert.True(cpu.TryWriteUInt32(span + 8, SuperResolutionPacket.Dwords));

        var result = variant switch
        {
            900 => PsmlExports.PsmlMfsrGetDispatchMfsrPacket900(cpu),
            1000 => PsmlExports.PsmlMfsrGetDispatchMfsrPacket1000(cpu),
            _ => PsmlExports.PsmlMfsrGetDispatchMfsrPacket1100(cpu),
        };

        Assert.Equal(0, result);
        Span<uint> packet = stackalloc uint[SuperResolutionPacket.Dwords];
        Assert.True(cpu.Memory.TryRead(packetAddress, MemoryMarshal.AsBytes(packet)));
        Assert.True(SuperResolutionPacket.TryRead(packet[1..], out var dispatch));
        Assert.Equal(jittered, dispatch.MotionVectorsJittered);
    }

    [Fact]
    public void SparseClipMotionReadsAsPixelsAndNeedsItsWholePayload()
    {
        const int dwords = SuperResolutionPacket.Dwords + SuperResolutionPacket.SparseClipMotionDwords;
        var packet = new uint[dwords];
        SuperResolutionPacket.Write(packet, 1, 3840, 2160, 0x17, false,
            new uint[SuperResolutionPacket.TextureCount * SuperResolutionPacket.TextureDwords], new byte[SuperResolutionPacket.ParameterBytes]);
        packet[3] |= 1u << 17;
        var extension = MemoryMarshal.Cast<uint, float>(packet.AsSpan(SuperResolutionPacket.Dwords));
        for (var index = 0; index < extension.Length; index++)
        {
            extension[index] = index + 1;
        }

        Assert.True(SuperResolutionPacket.TryRead(packet.AsSpan(1), out var dispatch));
        var motion = Assert.NotNull(dispatch.SparseMotion);
        Assert.Equal(2f, motion.ClipToPreviousClip.M12);
        Assert.Equal(16f, motion.ClipToPreviousClip.M44);
        Assert.Equal(new Vector2(17f, 18f), motion.DecodeScale);
        Assert.Equal(new Vector2(19f, 20f), motion.DecodeBias);
        Assert.Equal((1f, 1f), (dispatch.MotionVectorScaleX, dispatch.MotionVectorScaleY));
        Assert.False(SuperResolutionPacket.TryRead(packet.AsSpan(1, dwords - 2), out _));
    }
}
