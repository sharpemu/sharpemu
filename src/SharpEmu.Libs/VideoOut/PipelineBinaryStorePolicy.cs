// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;

namespace SharpEmu.Libs.VideoOut;

// Slow builds are saved synchronously so even a forced exit leaves their binaries. By default
// faster builds are written in the background. An explicit SHARPEMU_PIPELINE_BINARY_MS keeps
// its original meaning: builds below that threshold are not stored.
internal static class PipelineBinaryStorePolicy
{
    internal const double DefaultMilliseconds = 20;

    private static readonly string? Setting = Environment.GetEnvironmentVariable("SHARPEMU_PIPELINE_BINARY_MS");
    internal static readonly double Milliseconds = Parse(Setting);
    internal static readonly bool QueueFastBuilds = string.IsNullOrEmpty(Setting);

    // The threshold a setting names: a finite number of milliseconds, zero or more. Anything else keeps the default.
    internal static double Parse(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var milliseconds) &&
        double.IsFinite(milliseconds) && milliseconds >= 0
            ? milliseconds
            : DefaultMilliseconds;
}
