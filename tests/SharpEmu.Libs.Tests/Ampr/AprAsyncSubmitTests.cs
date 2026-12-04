// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Ampr;
using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Ampr;

// With asynchronous APR buffers (SHARPEMU_APR_ASYNC=1) every read buffer runs on its queue's thread, as the engine runs
// it beside the CPU: the submit returns at once, and the buffer's reads, then its address writes, counters and results
// land in queue order.
[Collection("AmprFileRegistry")]
public sealed class AprAsyncSubmitTests : IDisposable
{
    private const ulong MemoryBase = 0x4_0000_0000;
    private const ulong Label = MemoryBase + 0x3000;
    private const ulong Status = MemoryBase + 0x3008;
    private const ulong Output = MemoryBase + 0x3010;
    private const ulong ResultAddress = MemoryBase + 0x3020;
    private const ulong SubmissionIdAddress = MemoryBase + 0x3030;
    private const ulong Destination = MemoryBase + 0x3100;
    private const ulong Stack = MemoryBase + 0x3F00;
    private const int NotFound = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly bool _previous = AmprExports.AsyncAprBuffers;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SharpEmuTests", Guid.NewGuid().ToString("N"));

    public AprAsyncSubmitTests()
    {
        AmprFileRegistry.ClearForTests();
        AmprExports.ResetCounters();
        AmprExports.AsyncAprBuffers = true;
    }

    public void Dispose()
    {
        AmprExports.AsyncAprBuffers = _previous;
        AmprFileRegistry.ClearForTests();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void ConfiguredDefaultSchedulesAnIdleReadOnItsQueue()
    {
        AmprExports.AsyncAprBuffers = _previous;
        var context = CreateContext();
        var (id, _) = RegisterFile("queued.bin", [17]);
        var submission = Submit(context, Build(context, 0, [ReadFile(id, Destination, 1, 0)]),
            AmprExports.AmprEngine.Apr, 0x7306);

        Assert.True(submission.Wait(Timeout));
        Assert.Equal(Environment.GetEnvironmentVariable("SHARPEMU_APR_ASYNC") == "0", submission.CompletedInline);
    }

    [Fact]
    public void AReadBufferRunsOnItsQueueEvenWhenNothingHoldsItUp()
    {
        var context = CreateContext();
        var buffer = Build(context, 0, [Write(Status, 2)]);

        var submission = Submit(context, buffer, AmprExports.AmprEngine.Apr, 0x7301);

        Assert.True(submission.Wait(Timeout));
        Assert.False(submission.CompletedInline);
        Assert.Equal(2UL, Read(context, Status));
    }

    [Fact]
    public void ReadBuffersOfOneQueueRunInSubmitOrder()
    {
        var context = CreateContext();
        var first = Submit(context, Build(context, 0, [Wait(Label, 1), Write(Output, 1)]), AmprExports.AmprEngine.Apr, 0x7302);
        var second = Submit(context, Build(context, 1, [Write(Output, 2)]), AmprExports.AmprEngine.Apr, 0x7302);

        Assert.False(second.Wait(TimeSpan.FromMilliseconds(150)), "a later buffer ran before the one that waits");
        Assert.Equal(0UL, Read(context, Output));
        Assert.True(context.TryWriteUInt64(Label, 1));
        Assert.True(first.Wait(Timeout));
        Assert.True(second.Wait(Timeout));
        Assert.Equal(2UL, Read(context, Output));
    }

    [Fact]
    public void PageCommitBuffersStillRunBeforeTheirSubmitReturns()
    {
        var context = CreateContext();

        var submission = Submit(context, Build(context, 0, [Write(Output, 3)]), AmprExports.AmprEngine.Amm, 0x7303);

        Assert.True(submission.CompletedInline);
        Assert.Equal(3UL, Read(context, Output));
    }

    // A request's read buffer waits for the counter its page-commit buffer writes, whichever is submitted first.
    [Fact]
    public void AReadBufferWaitsForTheCounterItsPageCommitBufferWrites()
    {
        var context = CreateContext();
        var (fileId, contents) = RegisterFile("first.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        var read = Submit(context, Build(context, 0,
            [WaitCounter(41, 1), ReadFile(fileId, Destination, 8, 0), Write(Status, 2)]), AmprExports.AmprEngine.Apr, 0x7304);

        Assert.False(read.Wait(TimeSpan.FromMilliseconds(150)), "the reads ran before their pages were committed");
        Assert.Equal(0UL, Read(context, Status));
        var commit = Submit(context, Build(context, 1, [WriteCounter(41, 1)]), AmprExports.AmprEngine.Amm, 0x7304);
        Assert.True(commit.CompletedInline);
        Assert.True(read.Wait(Timeout));

        Assert.Equal(2UL, Read(context, Status));
        Assert.Equal(contents, ReadBytes(context, Destination, contents.Length));
    }

    [Fact]
    public void TheReadsOfABufferLandBeforeItsStatusWrite()
    {
        var context = CreateContext();
        var (fileId, contents) = RegisterFile("second.bin", [9, 8, 7, 6, 5, 4, 3, 2, 1]);
        var buffer = Build(context, 0, [ReadFile(fileId, Destination, 4, 0), ReadFile(fileId, Destination + 4, 5, 4), Write(Status, 2)]);

        context[CpuRegister.Rdi] = buffer;
        context[CpuRegister.Rsi] = 0x7305;
        Assert.Equal(0, KernelAprCompatExports.KernelAprSubmitCommandBuffer(context));
        Assert.True(SpinWait.SpinUntil(() => Read(context, Status) == 2, Timeout));

        Assert.Equal(contents, ReadBytes(context, Destination, contents.Length));
    }

    [Fact]
    public void TheNextFreeReaderTakesTheMostUrgentWaitingPiece()
    {
        var ctx = CreateContext();
        var (id, _) = RegisterFile("priorities.bin", new byte[16]);
        using var occupied = new CountdownEvent(8);
        using var one = new ManualResetEventSlim();
        using var rest = new ManualResetEventSlim();
        var order = new System.Collections.Concurrent.ConcurrentQueue<ulong>();
        AmprExports.BeforeAprPieceReadForTests = (file, offset) =>
        {
            if (file != id) return;
            if (offset >= 8) { order.Enqueue(offset); return; }
            occupied.Signal();
            if (!(offset == 0 ? one : rest).Wait(Timeout + Timeout)) throw new TimeoutException();
        };
        var commands = Enumerable.Range(0, 8).Select(i => ReadFile(id, Destination + (uint)i, 1, (uint)i)).ToArray();
        var held = Submit(ctx, Build(ctx, 0, commands), AmprExports.AmprEngine.Apr, 3);
        AmprExports.AmprSubmission? low = null, high = null;
        try
        {
            Assert.True(occupied.Wait(Timeout));
            Assert.Equal(8, AmprExports.ReadPieceActivity().Active);
            low = Submit(ctx, Build(ctx, 1, [ReadFile(id, Destination + 9, 1, 9)]), AmprExports.AmprEngine.Apr, 6);
            Assert.True(SpinWait.SpinUntil(() => AmprExports.ReadPieceActivity().Pending == 1, Timeout));
            high = Submit(ctx, Build(ctx, 2, [ReadFile(id, Destination + 10, 1, 10)]), AmprExports.AmprEngine.Apr, 1);
            Assert.True(SpinWait.SpinUntil(() => AmprExports.ReadPieceActivity().Pending == 2, Timeout));
            one.Set();
            Assert.True(high.Wait(Timeout));
            Assert.True(low.Wait(Timeout));
            Assert.Equal(new ulong[] { 10, 9 }, order.ToArray());
        }
        finally
        {
            one.Set();
            rest.Set();
            held.Wait(Timeout);
            low?.Wait(Timeout);
            high?.Wait(Timeout);
            AmprExports.BeforeAprPieceReadForTests = null;
        }
    }

    [Fact]
    public void AllPiecesKeepReadingTheFileOpenedForTheRecord()
    {
        const int size = 3 * 256 * 1024;
        const ulong dst = MemoryBase + 0x8000;
        var ctx = new CpuContext(new FakeCpuMemory(MemoryBase, 0x8000 + size), Generation.Gen5);
        var bytes = new byte[size];
        new System.Random(1).NextBytes(bytes);
        var (id, _) = RegisterFile("replace.bin", bytes);
        var buffer = Build(ctx, 0, [ReadFile(id, dst, size, 0)]);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        AmprExports.BeforeAprPieceReadForTests = (file, _) =>
        {
            if (file != id) return;
            entered.Set();
            if (!release.Wait(Timeout + Timeout)) throw new TimeoutException();
        };
        var submission = Submit(ctx, buffer, AmprExports.AmprEngine.Apr, 0x7309);
        try
        {
            Assert.True(entered.Wait(Timeout));
            var file = Path.Combine(_directory, "replace.bin");
            File.Move(file, file + ".original");
            File.WriteAllBytes(file, new byte[size]);
            release.Set();
            Assert.True(submission.Wait(Timeout));
            Assert.Equal(0, submission.ExecutionResult);
            Assert.Equal(bytes, ReadBytes(ctx, dst, size));
        }
        finally
        {
            release.Set();
            submission.Wait(Timeout);
            AmprExports.BeforeAprPieceReadForTests = null;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailedDestinationRetiresOnlyEarlierReads(bool queued)
    {
        AmprExports.AsyncAprBuffers = queued;
        var context = CreateContext();
        var (id, data) = RegisterFile("range.bin", [3, 5, 7, 11]);
        var buffer = Build(context, 0, [ReadFile(id, Destination, 4, 0),
            ReadFile(id, MemoryBase + 0x8000, 4, 0), ReadFile(id, Output, 4, 0), Write(Status, 2)]);
        var submission = Submit(context, buffer, AmprExports.AmprEngine.Apr, 0x7308);
        Assert.True(submission.Wait(Timeout));
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT, submission.ExecutionResult);
        Assert.Equal(0x14u, submission.ErrorOffset);
        Assert.Equal(data, ReadBytes(context, Destination, data.Length));
        Assert.Equal(0UL, Read(context, Output));
        Assert.Equal(0UL, Read(context, Status));
    }

    // A read that fails stops its buffer before the status write, and the submission's result reports it once the buffer
    // has run, as a buffer that waited on its queue reports it.
    [Fact]
    public void AFailedReadStopsTheBufferAndItsResultArrivesWhenItEnds()
    {
        var context = CreateContext();
        var buffer = Build(context, 0, [ReadFile(0x7FFF_0001, Destination, 8, 0), Write(Status, 2)]);
        Assert.True(context.TryWriteUInt64(ResultAddress, ulong.MaxValue));

        context[CpuRegister.Rdi] = buffer;
        context[CpuRegister.Rsi] = 0x7306;
        context[CpuRegister.Rdx] = ResultAddress;
        context[CpuRegister.Rcx] = SubmissionIdAddress;
        Assert.Equal(0, KernelAprCompatExports.KernelAprSubmitCommandBufferAndGetResult(context));
        Assert.True(context.TryReadUInt32(SubmissionIdAddress, out var submissionId));
        var waiter = new CpuContext(context.Memory, Generation.Gen5);
        waiter[CpuRegister.Rdi] = submissionId;
        Assert.Equal(0, KernelAprCompatExports.KernelAprWaitCommandBuffer(waiter));

        Assert.True(context.TryReadUInt32(ResultAddress, out var result));
        Assert.Equal(NotFound, unchecked((int)result));
        Assert.Equal(0UL, Read(context, Status));
    }

    // The render profile's [PERF][AMPR_IO] line: each buffer from submit to completion, with its reads.
    [Fact]
    public void TheIoReportCountsABufferFromSubmitToCompletionAndItsReads()
    {
        _ = AmprExports.TakeIoReport();
        var context = CreateContext();
        var (fileId, contents) = RegisterFile("report.bin", [4, 3, 2, 1]);
        var submission = Submit(context, Build(context, 0,
            [Wait(Label, 1), ReadFile(fileId, Destination, 4, 0), Write(Status, 2)]), AmprExports.AmprEngine.Apr, 0x730A);
        Thread.Sleep(80);
        Assert.True(context.TryWriteUInt64(Label, 1));
        Assert.True(submission.Wait(Timeout));
        Assert.Equal(contents, ReadBytes(context, Destination, contents.Length));

        var report = AmprExports.TakeIoReport();
        Assert.NotNull(report);
        Assert.StartsWith("[PERF][AMPR_IO] apr_submits=", report);
        Assert.True(Field(report, "apr_done") >= 1, report);
        Assert.True(Field(report, "apr_latency_max_ms") >= 70, report);
        Assert.True(Field(report, "reads") >= 1, report);
    }

    // A buffer counted as in flight in one report that completes before the next is reported in that next one, even when
    // nothing else happened in it.
    [Fact]
    public void TheIoReportCountsACompletionAloneInItsWindow()
    {
        _ = AmprExports.TakeIoReport();
        var context = CreateContext();
        var submission = Submit(context, Build(context, 0, [Wait(Label, 1), Write(Status, 2)]),
            AmprExports.AmprEngine.Apr, 0x730B);
        var first = AmprExports.TakeIoReport();
        Assert.NotNull(first);
        Assert.Equal(1, Field(first, "apr_in_flight"));

        Assert.True(context.TryWriteUInt64(Label, 1));
        Assert.True(submission.Wait(Timeout));
        var second = AmprExports.TakeIoReport();
        Assert.NotNull(second);
        Assert.Equal(1, Field(second, "apr_done"));
        Assert.Equal(0, Field(second, "apr_submits"));
    }

    private static double Field(string report, string name)
    {
        var match = System.Text.RegularExpressions.Regex.Match(report, $@"\b{name}=([0-9.]+)");
        Assert.True(match.Success, report);
        return double.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    // The submit returns before the buffer runs: a buffer held up by a wait has written nothing when it returns.
    [Fact]
    public void ASubmitReturnsBeforeItsBufferRuns()
    {
        var context = CreateContext();
        var buffer = Build(context, 0, [Wait(Label, 1), Write(Status, 2)]);

        context[CpuRegister.Rdi] = buffer;
        context[CpuRegister.Rsi] = 0x7307;
        Assert.Equal(0, KernelAprCompatExports.KernelAprSubmitCommandBuffer(context));

        Assert.Equal(0UL, Read(context, Status));
        Assert.True(context.TryWriteUInt64(Label, 1));
        Assert.True(SpinWait.SpinUntil(() => Read(context, Status) == 2, Timeout));
    }

    private (uint Id, byte[] Contents) RegisterFile(string name, byte[] contents)
    {
        Directory.CreateDirectory(_directory);
        var hostPath = Path.Combine(_directory, name);
        File.WriteAllBytes(hostPath, contents);
        return (AmprFileRegistry.Register("/app0/" + name, hostPath), contents);
    }

    private static CpuContext CreateContext() =>
        new(new FakeCpuMemory(MemoryBase, 0x4000), Generation.Gen5);

    private static AmprExports.AmprSubmission Submit(CpuContext context, ulong buffer, AmprExports.AmprEngine engine, uint priority)
    {
        Assert.Equal(0, AmprExports.SubmitCommandBuffer(context, buffer, engine, priority, null, out var submission));
        return submission!;
    }

    private static Action<CpuContext, ulong> Wait(ulong address, ulong reference) => (context, buffer) =>
    {
        context[CpuRegister.Rdi] = buffer;
        context[CpuRegister.Rsi] = address;
        context[CpuRegister.Rdx] = reference;
        context[CpuRegister.Rcx] = 0;
        context[CpuRegister.R8] = 0;
        Assert.Equal(0, AmprExports.CommandBufferWaitOnAddress(context));
    };

    private static Action<CpuContext, ulong> Write(ulong address, ulong value) => (context, buffer) =>
    {
        context[CpuRegister.Rdi] = buffer;
        context[CpuRegister.Rsi] = address;
        context[CpuRegister.Rdx] = value;
        Assert.Equal(0, AmprExports.CommandBufferWriteAddress0400(context));
    };

    // A full counter stores the value.
    private static Action<CpuContext, ulong> WriteCounter(byte counter, ulong value) => (context, buffer) =>
    {
        context[CpuRegister.Rdi] = buffer;
        context[CpuRegister.Rsi] = counter;
        context[CpuRegister.Rdx] = 1;
        context[CpuRegister.Rcx] = value;
        context[CpuRegister.R8] = 0;
        context[CpuRegister.R9] = 1;
        Assert.Equal(0, AmprExports.CommandBufferWriteCounter0400(context));
    };

    // Waits until a full counter equals the reference.
    private static Action<CpuContext, ulong> WaitCounter(byte counter, ulong reference) => (context, buffer) =>
    {
        context[CpuRegister.Rdi] = buffer;
        context[CpuRegister.Rsi] = counter;
        context[CpuRegister.Rdx] = 1;
        context[CpuRegister.Rcx] = reference;
        context[CpuRegister.R8] = 0;
        context[CpuRegister.R9] = 0;
        context[CpuRegister.Rsp] = Stack;
        Assert.True(context.TryWriteUInt64(Stack + 8, 0));
        Assert.True(context.TryWriteUInt64(Stack + 16, 0));
        Assert.Equal(0, AmprExports.CommandBufferWaitOnCounter0400(context));
    };

    // ReadFile(buffer, ?, ?, file id, destination, size) with the file offset above the return address.
    private static Action<CpuContext, ulong> ReadFile(uint fileId, ulong destination, ulong size, ulong offset) => (context, buffer) =>
    {
        context[CpuRegister.Rsp] = Stack;
        Assert.True(context.TryWriteUInt64(Stack + 8, offset));
        context[CpuRegister.Rdi] = buffer;
        context[CpuRegister.Rcx] = fileId;
        context[CpuRegister.R8] = destination;
        context[CpuRegister.R9] = size;
        Assert.Equal(0, AmprExports.AprCommandBufferReadFile(context));
    };

    // Command buffer objects sit at 0x100 + 0x40 * slot, their records at 0x1000 + 0x400 * slot.
    private static ulong Build(CpuContext context, uint slot, Action<CpuContext, ulong>[] commands)
    {
        var buffer = MemoryBase + 0x100 + 0x40UL * slot;
        context[CpuRegister.Rdi] = buffer;
        context[CpuRegister.Rsi] = MemoryBase + 0x1000 + 0x400UL * slot;
        context[CpuRegister.Rdx] = 0x400;
        Assert.Equal(0, AmprExports.CommandBufferConstructor(context));
        Assert.Equal(0, AmprExports.CommandBufferSetBuffer(context));
        foreach (var command in commands)
        {
            command(context, buffer);
        }

        return buffer;
    }

    private static ulong Read(CpuContext context, ulong address)
    {
        Assert.True(context.TryReadUInt64(address, out var value));
        return value;
    }

    private static byte[] ReadBytes(CpuContext context, ulong address, int count)
    {
        var bytes = new byte[count];
        Assert.True(context.Memory.TryRead(address, bytes));
        return bytes;
    }
}
