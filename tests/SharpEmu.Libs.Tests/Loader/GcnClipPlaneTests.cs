// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

public sealed class GcnClipPlaneTests
{
    [Fact]
    public void UnchangedPlanesReuseTheSnapshotAndChangedPlanesKeepEarlierDrawsIntact()
    {
        var frontend = new GcnShaderFrontend();
        var context = Context(1f);
        var first = frontend.PositionClipPlanes(context)!;
        Assert.Same(first, frontend.PositionClipPlanes(context));
        SetX(context, 2f);
        var second = frontend.PositionClipPlanes(context)!;
        Assert.NotSame(first, second);
        Assert.Equal(new Vector4(1f, 0f, 0f, 0f), first[0]);
        Assert.Equal(new Vector4(2f, 0f, 0f, 0f), second[0]);
        Assert.Same(second, frontend.PositionClipPlanes(context));
        context.Clip = new ClipControlRegisters();
        Assert.Null(frontend.PositionClipPlanes(context));
        context.Clip = new ClipControlRegisters { UserClipPlanes = 1 };
        Assert.Same(second, frontend.PositionClipPlanes(context));
    }

    [Fact]
    public void ReusePreservesTheExactCoefficientBits()
    {
        var frontend = new GcnShaderFrontend();
        var context = Context(0f);
        var first = frontend.PositionClipPlanes(context)!;
        SetX(context, BitConverter.UInt32BitsToSingle(0x80000000));
        var second = frontend.PositionClipPlanes(context)!;
        Assert.NotSame(first, second);
        Assert.Equal(0x80000000u, BitConverter.SingleToUInt32Bits(second[0].X));
        SetX(context, BitConverter.UInt32BitsToSingle(0x7FC00001));
        var nan = frontend.PositionClipPlanes(context)!;
        Assert.Same(nan, frontend.PositionClipPlanes(context));
        Assert.Equal(0x7FC00001u, BitConverter.SingleToUInt32Bits(nan[0].X));
    }

    [Fact]
    public void ConcurrentResolversKeepTheirOwnPlaneValues()
    {
        var frontend = new GcnShaderFrontend();
        Parallel.For(0, 1000, index =>
        {
            var context = Context(index);
            var snapshot = frontend.PositionClipPlanes(context)!;
            Thread.Yield();
            Assert.Equal((float)index, snapshot[0].X);
        });
    }

    private static ContextRegisters Context(float x)
    {
        var context = new ContextRegisters { Clip = new ClipControlRegisters { UserClipPlanes = 1 } };
        SetX(context, x);
        return context;
    }

    private static void SetX(ContextRegisters context, float x) =>
        context.UnmodeledTableRegisters[ContextRegisterOffset.PaClUserClipPlane0X] = BitConverter.SingleToUInt32Bits(x);
}
