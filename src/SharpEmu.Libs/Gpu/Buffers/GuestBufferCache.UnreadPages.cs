// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.Gpu.Buffers;

public sealed unsafe partial class GuestBufferCache
{
    internal static bool LeavesUnreadPages { get; set; } = Environment.GetEnvironmentVariable("SHARPEMU_LEAVE_UNREAD_PAGES") != "0";

    private readonly List<(uint Group, PageTableMark Mark, bool Stale)> _pageEntries = [];
    private readonly List<ulong> _pageEntryValues = [];

    internal bool NotePageRead(ulong address) => _tracker.UnreadPages?.NoteRead(address) == true;

    private void RestoreUsedPages()
    {
        if (_tracker.UnreadPages is not { HasUses: true } unread) return;
        unread.TakeUses(_pageEntries);
        WritePageEntries();
    }

    private void WritePageEntries()
    {
        if (_pageEntries.Count == 0) return;
        var entries = _pageEntries.ToArray();
        _pageEntries.Clear();
        Array.Sort(entries, static (left, right) => left.Group.CompareTo(right.Group));
        for (var start = 0; start < entries.Length;)
        {
            _pageEntryValues.Clear();
            var end = start;
            for (; end < entries.Length && entries[end].Group == entries[start].Group + (uint)(end - start); end++)
            {
                ref var entry = ref entries[end];
                // A group can be unmapped while it waits for its periodic recheck. Leave its
                // page-table entry missing until a new mapping supplies data.
                if (entry.Stale && GpuMemory?.OverlapsRegistered(entry.Group * UnreadPageRule.GroupBytes, UnreadPageRule.GroupBytes) == false)
                {
                    entry.Mark = PageTableMark.Missing;
                    entry.Stale = false;
                }
                _pageEntryValues.Add(PageEntry(entry.Group, entry.Mark));
            }
            WriteDataBuffer(_bdaPageTable, (ulong)entries[start].Group * sizeof(ulong), MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_pageEntryValues)));
            start = end;
        }

        foreach (var entry in entries)
            if (entry.Stale) SynchronizeBuffersInRange(entry.Group * UnreadPageRule.GroupBytes, UnreadPageRule.GroupBytes);
    }

    private ulong PageEntry(uint group, PageTableMark mark)
    {
        var address = group * UnreadPageRule.GroupBytes;
        var index = _registry.FindFirstOverlappingIndex(address);
        if (mark == PageTableMark.Missing || index >= _registry.RegisteredCount || _registry.GetRegisteredAddress(index) > address) return 0;
        var entry = _registry.GetBuffer(_registry.GetRegisteredIdentifier(index)).DeviceAddressOf(address);
        return mark == PageTableMark.Watched ? entry | SharpEmu.ShaderCompiler.Vulkan.Gen5SpirvTranslator.WatchedPageBit : entry;
    }
}
