// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Memory.GpuMemory;
using Xunit;
using Xunit.Abstractions;

namespace SharpEmu.Libs.Tests.VideoOut;

// Interleave marks, holds, releases and dirty-page and byte transitions with nearby operand reads.
[Collection(GpuMemoryStateCollection.Name)]
public sealed class PresenterSequentialParityTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    public void EveryAnswerMatchesThePr24DisjunctionWithoutConcurrency(int seed)
    {
        const ulong start = 0x1240_0000, span = 64 * 1024, page = 4096;
        using var guard = new PageGuard(new RecordingAddressSpace());
        var pages = new GuestPageTracker(guard);
        var ranges = new AvlSpanSet();
        var pending = new PendingGpuWrites();
        var host = PresenterProbeHost.Create(pages, ranges, pending);
        var cache = PresenterProbeHost.Cache(host);
        var random = new System.Random(seed);
        long sequence = 0;
        int queries = 0, positives = 0, pendingPositives = 0;
        try
        {
            pages.ForEachUploadRange(start, span, true, (_, _) => { }, () => { });
            pages.ClearGpuDirtyPages(start, span);
            for (int step = 0; step < 40_000; step++)
            {
                ulong address = start + (ulong)random.Next((int)span - 128);
                ulong size = 1 + (ulong)random.Next(96);
                ulong firstPage = address & ~(page - 1);
                ulong pageBytes = page * Math.Min(1 + (ulong)random.Next(3), (start + span - firstPage) / page);
                switch (random.Next(16))
                {
                    case 0:
                    case 1:
                        pending.Mark(address, size, ++sequence, (PendingWriteKind)random.Next((int)PendingWriteKind.Count));
                        break;
                    case 2:
                        pending.Release(sequence - random.Next(3));
                        break;
                    case 3:
                        if (random.Next(8) == 0) pending.HoldFrom(sequence + 1);
                        else if (random.Next(4) == 0) pending.EndHold();
                        break;
                    case 4:
                        pages.MarkGpuDirtyPages(firstPage, pageBytes);
                        break;
                    case 5:
                        pages.ClearGpuDirtyPages(firstPage, pageBytes);
                        break;
                    case 6:
                        ranges.Add(address, size);
                        ranges.PublishChanges();
                        break;
                    case 7:
                        ranges.Remove(address, size);
                        ranges.PublishChanges();
                        break;
                    default:
                    {
                        // Revisit a nearby operand half the time, as adjacent indirect records do.
                        if (random.Next(2) == 0) address = Math.Min(start + span - 128, address + (ulong)random.Next(64));
                        bool actual = host.HasGpuWrittenCommandData(address, size);
                        bool pendingNow = pending.TryGetPending(address, size, out _);
                        bool expected = pendingNow || (cache.MayHaveGpuDirtyPages(address, size) && cache.HasGpuDirtyBytes(address, size));
                        Assert.True(expected == actual,
                            $"seed {seed} step {step}: 0x{address:X}+{size} expected {expected} got {actual} (pending {pendingNow})");
                        queries++;
                        if (actual) positives++;
                        if (pendingNow) pendingPositives++;
                        break;
                    }
                }
            }
            output.WriteLine($"Seed {seed}: {queries} queries, {positives} owned, {pendingPositives} pending.");
            Assert.True(positives > queries / 20 && positives < queries - queries / 20);
        }
        finally
        {
            pending.EndHold();
            pages.ClearGpuDirtyPages(start, span);
            pages.UntrackMemory(start, span);
        }
    }
}
