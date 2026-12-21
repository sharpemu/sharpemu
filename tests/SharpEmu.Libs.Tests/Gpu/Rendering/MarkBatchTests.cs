// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.Rendering;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

public sealed class MarkBatchTests
{
    private static readonly (ulong Address, ulong Size)[] Ranges =
    [
        (0x1_0000_1000, 0x100),
        (0x1_0000_1080, 0x100),
        (0x1_0040_0000, 0x80_0000),
        (0x1_0200_0000, 0x4000),
        (0x1_0200_2000, 0x40),
        (0x2_0000_0000, 0x10),
    ];

    [Fact]
    public void ARepeatedBatchStampsTheChangedPages()
    {
        const ulong address = 0x7_1234_5000;
        var pending = new PendingGpuWrites();
        PendingMark[] marks = [new(address, 4, PendingWriteKind.Buffer)];
        pending.MarkBatch(marks, 1);
        var before = GuestChangeStamps.OfPage(address >> 12);
        pending.MarkBatch(marks, 2);
        Assert.NotEqual(before, GuestChangeStamps.OfPage(address >> 12));
    }

    private static List<(long Sequence, PendingMark[] Marks, long Release)> Script(int seed, int items, int extraRanges)
    {
        var random = new System.Random(seed);
        var script = new List<(long, PendingMark[], long)>();
        var released = 0L;
        for (var item = 1; item <= items; item++)
        {
            var count = random.Next(0, 5);
            var marks = new PendingMark[count];
            for (var index = 0; index < count; index++)
            {
                var pick = random.Next(Ranges.Length + extraRanges);
                (ulong Address, ulong Size) range = pick < Ranges.Length ? Ranges[pick] : (0x3_0000_0000ul + (ulong)pick * 0x10000, 0x200ul);
                marks[index] = new PendingMark(range.Address, range.Size, (PendingWriteKind)random.Next(1, 7));
            }

            if (count > 1 && random.Next(4) == 0)
            {
                marks[^1] = marks[0];
            }

            var release = random.Next(6) == 0 ? Math.Max(released, item - random.Next(1, 8)) : 0L;
            released = Math.Max(released, release);
            script.Add(((long)item, marks, release));
        }

        return script;
    }

    private static PendingGpuWrites Apply(List<(long Sequence, PendingMark[] Marks, long Release)> script, bool batch)
    {
        var pending = new PendingGpuWrites();
        foreach (var (sequence, marks, release) in script)
        {
            if (batch)
            {
                pending.MarkBatch(marks, sequence);
            }
            else
            {
                foreach (var mark in marks)
                {
                    pending.Mark(mark.Address, mark.Size, sequence, mark.Kind);
                }
            }

            if (release != 0)
            {
                pending.Release(release);
            }
        }

        return pending;
    }

    [Theory]
    [InlineData(1, 300, 0)]
    [InlineData(2, 900, 700)]
    [InlineData(3, 2000, 1500)]
    public void BatchedMarksAnswerEveryQueryAsSingleMarksDo(int seed, int items, int extraRanges)
    {
        var script = Script(seed, items, extraRanges);
        var single = Apply(script, batch: false);
        var batched = Apply(script, batch: true);

        Assert.Equal(single.Released, batched.Released);
        var probes = new List<(ulong Address, ulong Size)>(Ranges)
        {
            (0x1_0000_1040, 8),
            (0x1_0000_0000, 0x10_0000),
            (0x1_0080_0000, 4),
            (0x1_0200_2010, 4),
            (0x0, 0x10),
        };
        for (var extra = 0; extra < extraRanges; extra += 7)
        {
            probes.Add((0x3_0000_0000ul + (ulong)(Ranges.Length + extra) * 0x10000 + 0x10, 4));
        }

        foreach (var (address, size) in probes)
        {
            Assert.Equal(single.MayHavePending(address, size), batched.MayHavePending(address, size));
            Assert.Equal(single.TryGetPending(address, size, out var leftSequence), batched.TryGetPending(address, size, out var rightSequence));
            Assert.Equal(leftSequence, rightSequence);
            for (var after = 0L; after <= items; after += 3)
            {
                foreach (var before in new[] { after + 1, after + 2, after + 5, items + 1, long.MaxValue })
                {
                    Assert.Equal(single.HasPendingBetween(address, size, after, before), batched.HasPendingBetween(address, size, after, before));
                    Assert.Equal(single.KindBetween(address, size, after, before), batched.KindBetween(address, size, after, before));
                }
            }
        }
    }
}
