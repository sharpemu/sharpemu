// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;

namespace SharpEmu.Libs.VideoOut;

// By default, queue fast builds and save slower builds immediately. A valid explicit
// SHARPEMU_PIPELINE_BINARY_MS sets a minimum build time for saving binaries.
internal static class PipelineBinaryStorePolicy
{
    internal const double DefaultMilliseconds = 20;

    internal static readonly (double Milliseconds, bool QueueFastBuilds) Current =
        Parse(Environment.GetEnvironmentVariable("SHARPEMU_PIPELINE_BINARY_MS"));

    internal static (double Milliseconds, bool QueueFastBuilds) Parse(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var milliseconds) &&
        double.IsFinite(milliseconds) && milliseconds >= 0
            ? (milliseconds, false)
            : (DefaultMilliseconds, true);
}
