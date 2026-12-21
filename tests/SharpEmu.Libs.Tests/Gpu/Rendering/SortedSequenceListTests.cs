// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

public sealed class SortedSequenceListTests
{
    [Fact]
    public void PruningAndOutOfOrderMarksMatchAListOfTheSameMarks()
    {
        var random = new System.Random(31);
        var sequences = new SortedSequenceList(1);
        var reference = new List<long> { 1 };
        long prunedThrough = 0, referencePrunedThrough = 0, released = 0, next = 1;
        for (var step = 0; step < 200_000; step++)
        {
            next += random.Next(1, 4);
            var value = next - random.Next(0, 12);
            if (random.Next(7) == 0)
            {
                released = Math.Max(released, next - random.Next(0, 300));
            }

            Note(sequences, value, released, ref prunedThrough);
            NoteReference(reference, value, released, ref referencePrunedThrough);
            Assert.Equal(referencePrunedThrough, prunedThrough);
            Assert.Equal(reference.Count, sequences.Count);
            var after = next - random.Next(0, 400);
            var before = after + random.Next(1, 60);
            Assert.Equal(HasBetweenReference(reference, referencePrunedThrough, after, before), HasBetween(sequences, prunedThrough, after, before));
        }

        for (var index = 0; index < reference.Count; index++)
        {
            Assert.Equal(reference[index], sequences[index]);
        }
    }

    private static void Note(SortedSequenceList sequences, long value, long released, ref long prunedThrough)
    {
        if (sequences.Count != 0 && sequences.First <= released)
        {
            var through = sequences.BinarySearch(released);
            var count = through >= 0 ? through + 1 : ~through;
            prunedThrough = Math.Max(prunedThrough, sequences[count - 1]);
            sequences.RemoveFirst(count);
        }

        if (sequences.Count == 0 || value > sequences.Last)
        {
            sequences.Add(value);
        }
        else
        {
            var index = sequences.BinarySearch(value);
            if (index < 0) sequences.Insert(~index, value);
        }
    }

    private static void NoteReference(List<long> sequences, long value, long released, ref long prunedThrough)
    {
        if (sequences.Count != 0 && sequences[0] <= released)
        {
            var through = sequences.BinarySearch(released);
            var count = through >= 0 ? through + 1 : ~through;
            prunedThrough = Math.Max(prunedThrough, sequences[count - 1]);
            sequences.RemoveRange(0, count);
        }

        if (sequences.Count == 0 || value > sequences[^1])
        {
            sequences.Add(value);
        }
        else
        {
            var index = sequences.BinarySearch(value);
            if (index < 0) sequences.Insert(~index, value);
        }
    }

    private static bool HasBetween(SortedSequenceList sequences, long prunedThrough, long after, long before)
    {
        if (after < prunedThrough) return true;
        var index = sequences.BinarySearch(after);
        index = index >= 0 ? index + 1 : ~index;
        return index < sequences.Count && sequences[index] < before;
    }

    private static bool HasBetweenReference(List<long> sequences, long prunedThrough, long after, long before)
    {
        if (after < prunedThrough) return true;
        var index = sequences.BinarySearch(after);
        index = index >= 0 ? index + 1 : ~index;
        return index < sequences.Count && sequences[index] < before;
    }
}
