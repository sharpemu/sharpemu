// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;

namespace SharpEmu.Libs.VideoOut.Upscaling;

public enum SuperResolutionQuality
{
    Quality,
    Dlaa,
}

public readonly record struct SuperResolutionPlan(uint RenderWidth, uint RenderHeight, uint OutputWidth, uint OutputHeight)
{
    private const uint RenderSizeStep = 4;
    private const double QualityScale = 2 / 3.0;
    private const double NativeJitterPhases = 8;

    public uint JitterPhases =>
        (uint)Math.Ceiling(NativeJitterPhases * OutputWidth * OutputWidth / ((double)RenderWidth * RenderWidth));

    public static SuperResolutionPlan Create(SuperResolutionQuality quality, uint displayWidth, uint displayHeight,
        uint gameWidth, uint gameHeight)
    {
        ArgumentOutOfRangeException.ThrowIfZero(displayWidth);
        ArgumentOutOfRangeException.ThrowIfZero(displayHeight);
        ArgumentOutOfRangeException.ThrowIfZero(gameWidth);
        ArgumentOutOfRangeException.ThrowIfZero(gameHeight);
        var divisor = (uint)BigInteger.GreatestCommonDivisor(gameWidth, gameHeight);
        var stepWidth = gameWidth / divisor * RenderSizeStep;
        var stepHeight = gameHeight / divisor * RenderSizeStep;
        var fit = Math.Min(1, Math.Min(displayWidth / (double)gameWidth, displayHeight / (double)gameHeight));
        var outputWidth = Math.Max((uint)Math.Round(gameWidth * fit) & ~1u, stepWidth);
        var outputHeight = Math.Max((uint)Math.Round(gameHeight * fit) & ~1u, stepHeight);
        if (quality == SuperResolutionQuality.Dlaa)
        {
            var nativeSteps = Math.Min(outputWidth / stepWidth, outputHeight / stepHeight);
            return new(nativeSteps * stepWidth, nativeSteps * stepHeight, nativeSteps * stepWidth, nativeSteps * stepHeight);
        }

        var steps = Math.Max((uint)Math.Round(outputWidth * QualityScale / stepWidth), 1);
        return new(steps * stepWidth, steps * stepHeight, outputWidth, outputHeight);
    }
}
