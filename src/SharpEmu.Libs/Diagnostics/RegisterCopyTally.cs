// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Diagnostics;

internal static class RegisterCopyTally
{
    public static readonly bool Enabled = VideoOut.RenderPhaseProfile.Enabled;

    private static long _snapshots;
    private static long _contexts;
    private static long _contextParts;
    private static long _unmodeledTables;
    private static long _stages;
    private static long _scalars;
    private static long _userConfigs;
    private static long _contextEntries;
    private static long _repeatedContextEntries;
    private static long _repeatedUserConfigs;
    private static long _shaderEntries;
    private static long _repeatedShaderEntries;

    public static void NoteShaderEntry(bool repeated)
    {
        if (Enabled)
        {
            Interlocked.Increment(ref repeated ? ref _repeatedShaderEntries : ref _shaderEntries);
        }
    }

    public static void NoteContextEntry(bool repeated)
    {
        if (Enabled)
        {
            Interlocked.Increment(ref repeated ? ref _repeatedContextEntries : ref _contextEntries);
        }
    }

    public static void NoteRepeatedUserConfig()
    {
        if (Enabled)
        {
            Interlocked.Increment(ref _repeatedUserConfigs);
        }
    }

    public static void NoteSnapshot()
    {
        if (Enabled)
        {
            Interlocked.Increment(ref _snapshots);
        }
    }

    public static void NoteContext()
    {
        if (Enabled)
        {
            Interlocked.Increment(ref _contexts);
        }
    }

    public static void NoteContextPart()
    {
        if (Enabled)
        {
            Interlocked.Increment(ref _contextParts);
        }
    }

    public static void NoteUnmodeledTable()
    {
        if (Enabled)
        {
            Interlocked.Increment(ref _unmodeledTables);
        }
    }

    public static void NoteStage()
    {
        if (Enabled)
        {
            Interlocked.Increment(ref _stages);
        }
    }

    public static void NoteScalars()
    {
        if (Enabled)
        {
            Interlocked.Increment(ref _scalars);
        }
    }

    public static void NoteUserConfig()
    {
        if (Enabled)
        {
            Interlocked.Increment(ref _userConfigs);
        }
    }

    public static string TakeReport() =>
        FormattableString.Invariant($"snapshots={Interlocked.Exchange(ref _snapshots, 0)} context_copies={Interlocked.Exchange(ref _contexts, 0)} context_parts={Interlocked.Exchange(ref _contextParts, 0)} ") +
        FormattableString.Invariant($"unmodeled_copies={Interlocked.Exchange(ref _unmodeledTables, 0)} stage_copies={Interlocked.Exchange(ref _stages, 0)} scalar_copies={Interlocked.Exchange(ref _scalars, 0)} uconfig_copies={Interlocked.Exchange(ref _userConfigs, 0)} ") +
        FormattableString.Invariant($"context_entries={Interlocked.Exchange(ref _contextEntries, 0)} context_repeats={Interlocked.Exchange(ref _repeatedContextEntries, 0)} uconfig_repeats={Interlocked.Exchange(ref _repeatedUserConfigs, 0)} ") +
        FormattableString.Invariant($"shader_entries={Interlocked.Exchange(ref _shaderEntries, 0)} shader_repeats={Interlocked.Exchange(ref _repeatedShaderEntries, 0)}");
}
