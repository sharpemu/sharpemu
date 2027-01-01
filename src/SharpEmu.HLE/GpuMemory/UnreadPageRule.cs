// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE.Diagnostics;

namespace SharpEmu.HLE.GpuMemory;

public enum PageTableMark : byte { None, Watched, Missing }

public sealed class UnreadPageRule(GuestPageTracker tracker)
{
    internal const int WrittenStreak = 3;
    internal const int WatchFrames = 60;
    internal const int LeaveFrames = 240;
    internal const int RecheckFrames = 4;
    private const int RechecksPerFrame = 32;
    private const int StreakGap = 2;
    private const int ReadFrames = 3600;
    private const int EntriesPerFrame = 256;
    private const int GroupPages = 4;
    private const int BlockGroups = (int)(TrackerLayout.BlockBytes / TrackerLayout.PageBytes) / GroupPages;
    internal const ulong GroupBytes = GroupPages * TrackerLayout.PageBytes;

    private enum State : byte { Ordinary, Ready, Watched, Left }

    private sealed class Block
    {
        public readonly byte[] Streak = new byte[BlockGroups];
        public readonly int[] LastFrame = new int[BlockGroups];
        public readonly State[] States = new State[BlockGroups];
        public readonly int[] Since = new int[BlockGroups];
        public readonly int[] ReadUntil = new int[BlockGroups];
    }

    private static readonly ThreadCounter ReadWatched = new(), ReadLeft = new(), UsedLeft = new(), Rechecked = new(), Ended = new();

    private static int _reportedWatched, _reportedLeft;

    private readonly Block?[] _blocks = new Block?[TrackerLayout.BlockCount];
    private readonly ConcurrentQueue<uint> _ready = new();
    private readonly ConcurrentQueue<uint> _used = new();
    private readonly Queue<(uint Group, int Since)> _watched = new();
    private readonly Queue<(uint Group, int Since)> _rechecked = new();
    private readonly Queue<(uint Group, int Since)> _left = new();
    private int _frame = 1;
    private int _leftGroups;

    public bool HasUses => !_used.IsEmpty;

    public bool LeavesPages => _leftGroups != 0;

    internal void NoteSwept(ulong blockIndex, in PageMask taken)
    {
        var block = _blocks[blockIndex] ??= new Block();
        var last = -1;
        foreach (var (start, end) in taken)
        {
            for (var group = Math.Max(start / GroupPages, last + 1); group <= (end - 1) / GroupPages; group++)
            {
                last = group;
                if (block.LastFrame[group] == _frame) continue;
                var continues = block.LastFrame[group] != 0 && _frame - block.LastFrame[group] <= StreakGap;
                block.Streak[group] = continues ? (byte)Math.Min(block.Streak[group] + 1, byte.MaxValue) : (byte)1;
                block.LastFrame[group] = _frame;
                if (block.Streak[group] < WrittenStreak || block.States[group] != State.Ordinary || block.ReadUntil[group] > _frame) continue;
                block.States[group] = State.Ready;
                _ready.Enqueue((uint)(blockIndex * BlockGroups) + (uint)group);
            }
        }
    }

    public bool NoteRead(ulong address)
    {
        var group = (uint)(address / GroupBytes);
        if (_blocks[group / BlockGroups] is not { } block) return false;
        var state = block.States[group % BlockGroups];
        if (state is not (State.Watched or State.Left)) return block.ReadUntil[group % BlockGroups] > _frame;
        (state == State.Watched ? ReadWatched : ReadLeft).Increment();
        _used.Enqueue(group);
        return true;
    }

    internal void NoteUsed(ulong address)
    {
        UsedLeft.Increment();
        _used.Enqueue((uint)(address / GroupBytes));
    }

    public void TakeUses(List<(uint Group, PageTableMark Mark, bool Stale)> entries)
    {
        while (_used.TryDequeue(out var group))
        {
            var block = _blocks[group / BlockGroups]!;
            var index = group % BlockGroups;
            var state = block.States[index];
            if (state is not (State.Watched or State.Left)) continue;
            block.ReadUntil[index] = _frame + ReadFrames;
            Restore(block, group, state, entries);
        }
    }

    public void EndFrame(List<(uint Group, PageTableMark Mark, bool Stale)> entries)
    {
        _frame++;
        TakeUses(entries);
        for (var count = 0; count < RechecksPerFrame && _left.TryPeek(out var left) && _frame - left.Since >= LeaveFrames;)
        {
            _left.Dequeue();
            var block = _blocks[left.Group / BlockGroups]!;
            if (!Holds(block, left, State.Left)) continue;
            Rechecked.Increment();
            tracker.TakePagesBack(left.Group * GroupBytes, GroupBytes);
            _leftGroups--;
            Enter(block, left.Group, State.Watched, _rechecked);
            entries.Add((left.Group, PageTableMark.Watched, true));
            count++;
        }

        LeaveUnread(_rechecked, RecheckFrames, entries);
        LeaveUnread(_watched, WatchFrames, entries);
        for (var count = 0; count < EntriesPerFrame && _ready.TryDequeue(out var group); count++)
        {
            var block = _blocks[group / BlockGroups]!;
            if (block.States[group % BlockGroups] != State.Ready) continue;
            Enter(block, group, State.Watched, _watched);
            entries.Add((group, PageTableMark.Watched, false));
        }

        (_reportedWatched, _reportedLeft) = (_watched.Count + _rechecked.Count, _leftGroups);
    }

    private void LeaveUnread(Queue<(uint Group, int Since)> watched, int frames, List<(uint Group, PageTableMark Mark, bool Stale)> entries)
    {
        while (watched.TryPeek(out var entry) && _frame - entry.Since >= frames)
        {
            watched.Dequeue();
            var block = _blocks[entry.Group / BlockGroups]!;
            if (!Holds(block, entry, State.Watched)) continue;
            // A group that is rewritten in every second frame at least has had this many sweeps in a row. A load that fills memory in bursts may have stored
            // there just now, too, but a shader can read that next.
            var index = entry.Group % BlockGroups;
            if (_frame - block.LastFrame[index] > StreakGap || block.Streak[index] < frames / StreakGap || !tracker.LeavePages(entry.Group * GroupBytes, GroupBytes))
            {
                Ended.Increment();
                Restore(block, entry.Group, State.Watched, entries);
                continue;
            }

            Enter(block, entry.Group, State.Left, _left);
            _leftGroups++;
            entries.Add((entry.Group, PageTableMark.Missing, false));
        }
    }

    public void Forget(ulong address, ulong size)
    {
        var end = (address + size - 1) / GroupBytes;
        for (var group = address / GroupBytes; group <= end; group++)
        {
            if (_blocks[group / BlockGroups] is not { } block)
            {
                group |= BlockGroups - 1;
                continue;
            }

            var index = group % BlockGroups;
            if (block.States[index] == State.Left)
            {
                tracker.TakePagesBack(group * GroupBytes, GroupBytes);
                _leftGroups--;
            }

            block.States[index] = State.Ordinary;
            block.Streak[index] = 0;
        }
    }

    private void Enter(Block block, uint group, State state, Queue<(uint, int)> queue)
    {
        block.States[group % BlockGroups] = state;
        block.Since[group % BlockGroups] = _frame;
        queue.Enqueue((group, _frame));
    }

    private static bool Holds(Block block, (uint Group, int Since) entry, State state) =>
        block.States[entry.Group % BlockGroups] == state && block.Since[entry.Group % BlockGroups] == entry.Since;

    private void Restore(Block block, uint group, State state, List<(uint Group, PageTableMark Mark, bool Stale)> entries)
    {
        if (state == State.Left)
        {
            tracker.TakePagesBack(group * GroupBytes, GroupBytes);
            _leftGroups--;
        }

        block.States[group % BlockGroups] = State.Ordinary;
        block.Streak[group % BlockGroups] = 0;
        entries.Add((group, PageTableMark.None, state == State.Left));
    }

    public static string TakeReport() => FormattableString.Invariant(
        $"watched:{_reportedWatched},left:{_reportedLeft},read_watched:{ReadWatched.Take()},read_left:{ReadLeft.Take()},used_left:{UsedLeft.Take()},rechecked:{Rechecked.Take()},ended:{Ended.Take()}");
}
