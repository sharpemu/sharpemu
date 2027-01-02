// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE.Diagnostics;

namespace SharpEmu.Libs.Gpu.Direct;

internal static class DirectDrawTally
{
    internal static readonly ThreadCounter Draws = new();
    internal static readonly ThreadCounter Direct = new();
    internal static readonly ThreadCounter Batches = new();
    internal static readonly ThreadCounter Unlearned = new();
    internal static readonly ThreadCounter Retried = new();
    internal static readonly ThreadCounter NewShaders = new();
    internal static readonly ThreadCounter ReplacedShaders = new();
    internal static readonly ThreadCounter Refused = new();
    internal static readonly ThreadCounter Unreadable = new();
    internal static readonly ThreadCounter Unidentified = new();
    internal static readonly ThreadCounter Unmapped = new();
    internal static readonly ThreadCounter Unconverted = new();
    internal static readonly ThreadCounter Recorded = new();
    internal static readonly ThreadCounter Spliced = new();

    private static readonly ConcurrentDictionary<string, long> _refusals = new();
    private static readonly ConcurrentDictionary<string, (long Count, ulong Address)> _unread = new();

    internal static void NoteRefusal(string reason) => _refusals.AddOrUpdate(reason, 1, static (_, count) => count + 1);

    internal static void NoteUnread(string reason, ulong address) =>
        _unread.AddOrUpdate(reason, static (_, address) => (1, address), static (_, held, address) => (held.Count + 1, address), address);

    private static string TakeUnread()
    {
        var parts = _unread.Keys.Select(static reason => _unread.TryRemove(reason, out var held)
            ? FormattableString.Invariant($"{reason}:{held.Count}@0x{held.Address:X}") : null).Where(static part => part is not null);
        return string.Join(",", parts) is { Length: > 0 } report ? report : "none";
    }

    internal static string TakeReport() =>
        FormattableString.Invariant($"draws={Direct.Take()}/{Draws.Take()} batches={Batches.Take()} unlearned={Unlearned.Take()} refused={Refused.Take()} ") +
        FormattableString.Invariant($"unreadable={Unreadable.Take()} unidentified={Unidentified.Take()} unread={TakeUnread()} unmapped={Unmapped.Take()} unconverted={Unconverted.Take()} recorded={Recorded.Take()} spliced={Spliced.Take()} ") +
        FormattableString.Invariant($"shaders=new:{NewShaders.Take()},replaced:{ReplacedShaders.Take()} retried={Retried.Take()} refusals=") +
        string.Join(",", _refusals.OrderByDescending(static pair => pair.Value).Select(static pair => FormattableString.Invariant($"{pair.Key}:{pair.Value}")));
}
