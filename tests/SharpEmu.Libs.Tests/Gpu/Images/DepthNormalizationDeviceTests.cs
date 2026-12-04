// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed class DepthNormalizationDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DepthTransfersRoundTheExactNormalizedValue(bool d32)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        const uint count = 65536;
        using var h = new ImageTestHarness(fixture.Vulkan);
        using var runner = new TilerComputeRunner(h);
        var narrow = new ushort[count];
        var wide = new uint[count];
        var exactNarrow = new ushort[count];
        var exactWide = new uint[count];
        for (int i = 0; i < count; i++)
        {
            narrow[i] = (ushort)i;
            exactWide[i] = d32 ? BitConverter.SingleToUInt32Bits((float)(i / 65535d)) : (uint)Math.Round(i * 16777215d / 65535d);
            if (d32)
            {
                float x = (float)((i + 0.5) / 65535d);
                wide[i] = BitConverter.SingleToUInt32Bits(x);
                exactNarrow[i] = (ushort)Math.Clamp(Math.Round((double)x * 65535), 0, 65535);
            }
            else
            {
                wide[i] = (uint)Math.Min(16777215, Math.Round((i + 0.5) * 16777215d / 65535d));
                exactNarrow[i] = (ushort)Math.Round(wide[i] * 65535d / 16777215d);
            }
        }
        var wn = runner.CreatePipeline(TilerShaders.CreateDepthWiden(d32), []);
        var nr = runner.CreatePipeline(TilerShaders.CreateDepthNarrow(d32), []);
        var i16 = h.Upload(MemoryMarshal.AsBytes(narrow.AsSpan()).ToArray());
        var i32 = h.Upload(MemoryMarshal.AsBytes(wide.AsSpan()).ToArray());
        var o16 = h.CreateDeviceLocalBuffer(2 * count);
        var o32 = h.CreateDeviceLocalBuffer(4 * count);
        var unused = h.Upload(new byte[64]);
        h.Run(() =>
        {
            o16.Fill(0, o16.Size, 0);
            runner.Dispatch(wn, i16, o32, unused, 0, new TileTransferArguments { Width = count, Height = 1, PitchBytes = count * 2, SliceBytes = count * 4 }, count / 64, 1, 1);
            runner.Dispatch(nr, i32, o16, unused, 0, new TileTransferArguments { Width = count, Height = 1, PitchBytes = count * 4, SliceBytes = count * 2 }, count / 64, 1, 1);
        });
        var actualNarrow = MemoryMarshal.Cast<byte, ushort>(h.ReadBack(o16.Handle, 0, o16.Size)).ToArray();
        var actualWide = MemoryMarshal.Cast<byte, uint>(h.ReadBack(o32.Handle, 0, o32.Size)).ToArray();
        Assert.Equal(exactWide, actualWide);
        Assert.Equal(exactNarrow, actualNarrow);
        h.AssertNoValidationMessages();
    }
}
