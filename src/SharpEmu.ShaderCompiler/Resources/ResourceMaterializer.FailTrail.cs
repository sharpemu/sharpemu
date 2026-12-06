// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;

namespace SharpEmu.ShaderCompiler.Resources;

public static partial class ResourceMaterializer
{
    // The last source lines of this file that returned false on this thread, newest last: a failed materialization
    // reports where it gave up, since most paths leave the failure as Other.
    private static int _directCandidateSyncReads;
    [ThreadStatic] private static int[]? _failTrail;
    [ThreadStatic] private static int _failTrailNext;

    private static bool Fail([CallerLineNumber] int line = 0)
    {
        var trail = _failTrail ??= new int[8];
        trail[_failTrailNext++ & 7] = line;
        return false;
    }

    public static string FailureTrail()
    {
        var trail = _failTrail;
        if (trail is null) return "none";
        var lines = new System.Collections.Generic.List<string>(8);
        for (var i = 0; i < 8; i++)
        {
            var line = trail[(_failTrailNext + i) & 7];
            if (line != 0) lines.Add(line.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return string.Join(",", lines);
    }
}
