// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Memory.GpuMemory;
using Xunit;
using Xunit.Abstractions;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(GpuMemoryStateCollection.Name)]
public sealed class PresenterWindowOrderingTests(ITestOutputHelper output)
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirtyAndPendingFetchOrdersTheNextOperand(bool coarse)
    {
        const ulong dirty = 0x1200_0080, boundary = 0x4000_0000;
        const int operandSize = 20;
        ulong lastOperand = coarse ? boundary + (1UL << 20) : boundary;
        ulong start = coarse ? boundary : boundary - 4;
        ulong size = lastOperand - start + operandSize;
        using var guard = new PageGuard(new RecordingAddressSpace());
        var pages = new GuestPageTracker(guard);
        var ranges = new AvlSpanSet();
        var pending = new PendingGpuWrites();
        var host = PresenterProbeHost.Create(pages, ranges, pending);
        var window = new IndirectArgumentWindow(host);
        using var paused = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        int shift = coarse ? 20 : 14;
        var level = typeof(PendingGpuWrites).GetField(coarse ? "_coarse" : "_fine", Fields)!.GetValue(pending)!;
        var buckets = level.GetType().GetField("ByBucket")!;
        var gate = (ReaderWriterLockSlim)typeof(PendingGpuWrites).GetField("_gate", Fields)!.GetValue(pending)!;
        int tailBucket = (int)typeof(PendingGpuWrites).GetMethod("Bucket", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [lastOperand >> shift])!;
        int armed = 0;
        var comparer = EqualityComparer<int>.Create(static (a, b) => a == b, key =>
        {
            if (key == tailBucket && Interlocked.Exchange(ref armed, 0) == 1)
            {
                paused.Set();
                if (!resume.Wait(Timeout)) throw new TimeoutException("The second bucket was not resumed.");
            }
            return key;
        });
        buckets.SetValue(level, Activator.CreateInstance(buckets.FieldType, [comparer]));
        Task? writer = null;
        Task<(bool TailOwned, bool Registered, int Snapshot)>? reader = null;
        try
        {
            pages.ForEachUploadRange(dirty, operandSize, true, (_, _) => { }, () => { });
            pages.MarkGpuDirtyPages(dirty, operandSize);
            ranges.Add(dirty, operandSize);
            ranges.PublishChanges();
            Assert.True(host.HasGpuWrittenCommandData(dirty, operandSize)); // Previously queried as dirty before the insertion.
            pending.Mark(dirty, operandSize, 1);
            Assert.True(pending.TryGetPending(dirty, operandSize, out long sequence));
            Assert.Equal(1L, sequence);
            Assert.False(pending.MayHavePending(start, 1));
            Assert.False(pending.MayHavePending(lastOperand, operandSize));
            Volatile.Write(ref armed, 1);
            writer = Task.Factory.StartNew(() => pending.Mark(start, size, 2), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(paused.Wait(Timeout));
            Assert.True(pending.MayHavePending(start, 1));
            Assert.False(pending.MayHavePending(lastOperand, operandSize));
            reader = Task.Factory.StartNew(() =>
            {
                PresenterProbeHost.BecomeProducer(PresenterProbeHost.AttachCommandThread(host));
                window.Fetch(dirty, operandSize);
                window.Fetch(lastOperand, operandSize);
                return (host.HasGpuWrittenCommandData(lastOperand, operandSize),
                    window.Overlaps(lastOperand, operandSize), window.WorkerReads.Length);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(SpinWait.SpinUntil(() => reader.IsCompleted || gate.WaitingReadCount > 0, Timeout));
            bool early = reader.IsCompleted;
            resume.Set();
            await writer.WaitAsync(Timeout);
            var result = await reader.WaitAsync(Timeout);
            Assert.True(host.HasGpuWrittenCommandData(lastOperand, operandSize));
            output.WriteLine($"coarse={coarse} completed during insertion={early}, tail owned={result.TailOwned}, window registered={result.Registered}, snapshot count={result.Snapshot}");
            Assert.False(early);
            Assert.Equal((true, false, 0), result);
        }
        finally
        {
            resume.Set();
            if (writer != null) await writer.WaitAsync(Timeout);
            if (reader != null) await reader.WaitAsync(Timeout);
            pages.ClearGpuDirtyPages(dirty, operandSize);
            pages.UntrackMemory(dirty, operandSize);
        }
    }

    [Fact]
    public async Task OrdinaryInsertionsCannotLeaveTheLastOperandRegistered()
    {
        const ulong dirty = 0x1200_0080, size = 1UL << 30;
        const int rounds = 64, operandSize = 20;
        using var guard = new PageGuard(new RecordingAddressSpace());
        var pages = new GuestPageTracker(guard);
        var ranges = new AvlSpanSet();
        var pending = new PendingGpuWrites();
        var host = PresenterProbeHost.Create(pages, ranges, pending);
        int registered = 0;
        try
        {
            pages.ForEachUploadRange(dirty, 84, true, (_, _) => { }, () => { });
            pages.MarkGpuDirtyPages(dirty, 84);
            ranges.Add(dirty, 84);
            ranges.PublishChanges();
            pending.Mark(dirty, operandSize, 1);
            for (uint round = 1; round <= rounds; round++)
            {
                var window = new IndirectArgumentWindow(host);
                ulong start = round * size, tail = start + size - operandSize;
                Assert.True(host.HasGpuWrittenCommandData(dirty + 64, operandSize));
                Assert.False(pending.MayHavePending(start, 1));
                var writer = Task.Factory.StartNew(() => pending.Mark(start, size, 2), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                try
                {
                    long deadline = Environment.TickCount64 + 10_000;
                    while (!pending.MayHavePending(start, 1))
                    {
                        if (Environment.TickCount64 >= deadline) throw new TimeoutException("First bucket did not publish.");
                        Thread.SpinWait(1);
                    }
                    window.Fetch(dirty, operandSize);
                    window.Fetch(tail, operandSize);
                    if (window.Overlaps(tail, operandSize)) registered++;
                }
                finally { await writer.WaitAsync(Timeout); }
                Assert.True(host.HasGpuWrittenCommandData(tail, operandSize));
            }
        }
        finally
        {
            pages.ClearGpuDirtyPages(dirty, 84);
            pages.UntrackMemory(dirty, 84);
        }
        output.WriteLine($"{registered}/{rounds} last operands registered after an observed insertion and an unrelated dirty-and-pending fetch.");
        Assert.Equal(0, registered);
    }
}
