// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Globalization;

namespace SharpEmu.HLE.GuestMemory;

public enum AliasTrimScope
{
    Off,
    Cold,
    All,
}

public sealed unsafe partial class SharedBackingViews
{
    private const int TrimChunkPages = 4096;
    private const int DefaultTrimSeconds = 30;

    private ulong[] _guestResidentPages = [];

    internal static AliasTrimScope ConfiguredTrimScope(string? value) => value switch
    {
        "0" or "off" => AliasTrimScope.Off,
        "all" => AliasTrimScope.All,
        _ => AliasTrimScope.Cold,
    };

    internal static int ConfiguredTrimSeconds(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0 ? seconds : DefaultTrimSeconds;

    public void StartAliasTrim()
    {
        var scope = ConfiguredTrimScope(Environment.GetEnvironmentVariable("SHARPEMU_ALIAS_TRIM"));
        Span<bool> probe = stackalloc bool[1];
        if (scope == AliasTrimScope.Off || !IsAvailable || !_host.TryQueryResident(AliasBase, probe))
        {
            return;
        }

        var seconds = ConfiguredTrimSeconds(Environment.GetEnvironmentVariable("SHARPEMU_ALIAS_TRIM_SECONDS"));
        new Thread(() => RunAliasTrim(scope, seconds)) { IsBackground = true, Name = "Guest alias trim", Priority = ThreadPriority.BelowNormal }.Start();
    }

    private void RunAliasTrim(AliasTrimScope scope, int seconds)
    {
        while (true)
        {
            for (var second = 0; second < seconds; second++)
            {
                Thread.Sleep(1000);
                if (_disposed) return;
            }

            var started = Stopwatch.GetTimestamp();
        }
    }

    // Takes alias pages out of the working set; their contents stay in the backing. Cold leaves the pages a guest view holds resident.
    internal long TrimAlias(AliasTrimScope scope)
    {
        var pageBytes = _host.PageSize;
        var pageCount = Size / pageBytes;
        var words = (int)((pageCount + 63) / 64);
        if (_guestResidentPages.Length < words) _guestResidentPages = new ulong[words];
        var guestResident = _guestResidentPages.AsSpan(0, words);
        guestResident.Clear();
        Span<bool> resident = stackalloc bool[TrimChunkPages];
        if (scope == AliasTrimScope.Cold)
        {
            MarkGuestResidentPages(guestResident, resident, pageBytes, pageCount);
        }

        var trimmed = 0L;
        for (var first = 0UL; first < pageCount && !_disposed; first += TrimChunkPages)
        {
            var chunk = resident[..(int)Math.Min(TrimChunkPages, pageCount - first)];
            if (!TryEnterAliasAccess(out var lease)) continue;
            try
            {
                if (!_host.TryQueryResident(AliasBase + first * pageBytes, chunk)) continue;
                var runStart = -1;
                for (var index = 0; index <= chunk.Length; index++)
                {
                    var page = first + (ulong)index;
                    var release = index < chunk.Length && chunk[index] && (guestResident[(int)(page >> 6)] & (1UL << (int)(page & 63))) == 0;
                    if (release)
                    {
                        if (runStart < 0) runStart = index;
                        continue;
                    }

                    if (runStart < 0) continue;
                    if (_host.ReleaseFromWorkingSet(AliasBase + (first + (ulong)runStart) * pageBytes, (ulong)(index - runStart) * pageBytes))
                    {
                        trimmed += index - runStart;
                    }

                    runStart = -1;
                }
            }
            finally
            {
                ExitAliasAccess(lease);
            }
        }

        return trimmed;
    }

    private void MarkGuestResidentPages(Span<ulong> guestResident, Span<bool> resident, ulong pageBytes, ulong pageCount)
    {
        var pending = new Stack<ViewRecordTree.Node>();
        if (Volatile.Read(ref _snapshot) is { } root) pending.Push(root);
        while (pending.TryPop(out var node))
        {
            if (node.Left is not null) pending.Push(node.Left);
            if (node.Right is not null) pending.Push(node.Right);
            var view = node.Range;
            var viewPages = view.Size / pageBytes;
            var firstPage = view.Offset / pageBytes;
            for (var done = 0UL; done < viewPages && !_disposed; done += TrimChunkPages)
            {
                var chunk = resident[..(int)Math.Min(TrimChunkPages, viewPages - done)];
                if (!_host.TryQueryResident(view.Address + done * pageBytes, chunk)) continue;
                for (var index = 0; index < chunk.Length; index++)
                {
                    var page = firstPage + done + (ulong)index;
                    if (chunk[index] && page < pageCount) guestResident[(int)(page >> 6)] |= 1UL << (int)(page & 63);
                }
            }
        }
    }
}
