// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.GpuCommands;

// The compute lists that run while an older graphics submission pauses at a release (HeldByReleaseLocked).
//
// The guest makes a list wait for a label only when the submission that writes it may still be running. A list with a wait that a label of
// the paused submission met is therefore free against everything that submission does after the label, also with the work in front of the
// wait: on the GPU that work could run before the label, let alone after it. The paused release waits for such a list, because the CPU may
// give its memory away once it sees the release. A list without such a wait says nothing about the paused submission. It stays held, as does
// any list the guest handed in after it, and the release does not wait for them.
//
// Only the command stream thread runs this. It holds no lock while it reads the host: a read may wait for the render thread, which takes it.
public sealed partial class CommandStreamQueue
{
    private readonly List<CommandSubmission> _youngerLists = [];
    // The submission of the running slice.
    private CommandSubmission? _running;

    // The running submission releases this label. The value there before is null when a look could not tell.
    internal void NoteRelease(ulong address, ulong? before, bool is64Bit)
    {
        var followed = _running is { Kind: CommandSubmissionKind.Graphics } graphics ? graphics.AdmissionOrdinal : _running?.FollowedOrdinal ?? 0;
        if (followed == 0) return;
        Note(address, (uint?)before);
        if (is64Bit) Note(address + sizeof(uint), (uint?)(before >> 32));

        void Note(ulong dword, uint? old)
        {
            if (_streamStores.TryGetValue(dword, out var store)) _streamStores[dword] = (store.Value, store.Time, old, followed);
        }
    }

    // A wait of the running submission passed.
    internal void NoteMetWait(in LabelWait wait)
    {
        if (_running is { Kind: CommandSubmissionKind.Compute } list) list.FollowedOrdinal = Math.Max(list.FollowedOrdinal, FollowedBy(in wait));
    }

    // The graphics submission whose release, or the release of a list that follows it, met this wait; 0 when none is known to. A label that
    // met the wait before counts for nobody. Where the value before is not known, the release counts.
    private ulong FollowedBy(in LabelWait wait)
    {
        if (!_streamStores.TryGetValue(wait.Address, out var low) || low.Followed == 0) return 0;
        ulong? before = low.Before;
        ulong after = low.Value;
        if (wait.Is64Bit)
        {
            var upper = wait.Address + sizeof(uint);
            if (_streamStores.TryGetValue(upper, out var high) && high.Followed == low.Followed)
            {
                before |= (ulong?)high.Before << 32;
                after |= (ulong)high.Value << 32;
            }
            else
            {
                // A release of 32 bits left the upper half as it is.
                if (LabelWait.Peek(_host, _running!.QueueId, upper, is64Bit: false) is not { } kept) return 0;
                before |= kept << 32;
                after |= kept << 32;
            }
        }

        return wait.Accepts(after) && !(before is { } old && wait.Accepts(old)) ? low.Followed : 0;
    }

    // Which of the lists admitted after a graphics submission may pass its next release: those that follow it by a wait they have passed, stand
    // at or come to first, up to the oldest one that does not.
    private void FindFollowers(ulong ordinal)
    {
        _youngerLists.Clear();
        lock (_gate)
        {
            for (var queueId = 1; queueId < QueueCount; queueId++)
            {
                for (var list = _queues[queueId].Last; list is not null && list.Value.AdmissionOrdinal > ordinal; list = list.Previous)
                {
                    _youngerLists.Add(list.Value);
                }
            }
        }

        _youngerLists.Sort(static (left, right) => left.AdmissionOrdinal.CompareTo(right.AdmissionOrdinal));
        var passes = true;
        foreach (var list in _youngerLists)
        {
            if (!list.Started && !list.FirstWaitRead)
            {
                list.FirstWait = LabelWait.ReadFirst(_host, list);
                list.FirstWaitRead = true;
            }

            if ((list.Started ? _interpreters[list.QueueId]!.UnmetWait : list.FirstWait) is { } wait)
            {
                list.FollowedOrdinal = Math.Max(list.FollowedOrdinal, FollowedBy(in wait));
            }

            passes &= list.FollowedOrdinal == ordinal;
            list.PassedOrdinal = passes ? ordinal : 0;
        }
    }

    // Before the first slice of a list that passes a release: the guest may have changed the list or reset the label since. Then the list is
    // held until its new first wait is met or the release lands, and so are the lists behind it, which passed the release because it did.
    private bool StillFollows(CommandSubmission list)
    {
        var wait = LabelWait.ReadFirst(_host, list);
        if (wait is { } label)
        {
            if (wait == list.FirstWait && label.IsMet(_host, list.QueueId) != false) return true;
            ForgetStreamStores(label.Address, label.Is64Bit ? 8UL : 4UL);
        }

        list.FirstWait = wait;
        list.FollowedOrdinal = 0;
        list.PassedOrdinal = 0;
        foreach (var younger in _youngerLists)
        {
            if (younger.AdmissionOrdinal > list.AdmissionOrdinal) younger.PassedOrdinal = 0;
        }

        return false;
    }
}
