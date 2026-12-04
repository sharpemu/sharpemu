// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Ampr;
using Xunit;

namespace SharpEmu.Libs.Tests.Ampr;

[Collection("AmprFileRegistry")]
public sealed class AmprNativeRecordTests
{
    private const ulong Header = 0x3300000100;
    private const ulong Data = Header + 0x100;
    private const ulong Address = 0x8100400000;
    private const int Busy = unchecked((int)0x80020010);

    private static CpuContext Create(int size)
    {
        var ctx = new CpuContext(new FakeCpuMemory(Header - 0x100, 0x1000), Generation.Gen5);
        ctx[CpuRegister.Rdi] = Header;
        Assert.Equal(0, AmprExports.CommandBufferConstructor(ctx));
        ctx[CpuRegister.Rsi] = Data;
        ctx[CpuRegister.Rdx] = (uint)size;
        Assert.Equal(0, AmprExports.CommandBufferSetBuffer(ctx));
        Assert.True(ctx.Memory.TryWrite(Data, Enumerable.Repeat((byte)0xac, size + 8).ToArray()));
        return ctx;
    }

    private static void CheckRecord(uint[] expected, Func<CpuContext, int> append)
    {
        var size = expected.Length * sizeof(uint);
        var ctx = Create(size);
        for (int pass = 0; pass < 2; pass++)
        {
            Assert.Equal(0, append(ctx));
            Assert.Equal(Busy, append(ctx));
            Assert.Equal(unchecked((ulong)(long)Busy), ctx[CpuRegister.Rax]);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.True(ctx.TryReadUInt32(Data + (uint)(i * sizeof(uint)), out var word));
                Assert.Equal(expected[i], word);
            }
            Assert.True(ctx.TryReadUInt32(Data + (uint)size, out var sentinel));
            Assert.Equal(0xacacacacu, sentinel);
            Assert.True(ctx.TryReadUInt32(Header + 4, out var offset));
            Assert.Equal((uint)size, offset);
            Assert.True(ctx.TryReadUInt32(Header + 8, out var count));
            Assert.Equal(1u, count);
            ctx[CpuRegister.Rdi] = Header;
            Assert.Equal(0, AmprExports.CommandBufferReset(ctx));
        }
    }

    [Theory]
    [InlineData(false, 0u, 0x408u)]
    [InlineData(false, 1u, 0x478u)]
    [InlineData(true, 1u, 0x408u)]
    public void KernelEventFitsFiveWords(bool completion, uint mode, uint opcode)
    {
        CheckRecord([0x12340000u | opcode, 0x87654321, 0xffff8001, 0xabcd4567, 0x7ff88221], ctx =>
        {
            ctx[CpuRegister.Rsi] = 0x123487654321;
            ctx[CpuRegister.Rdx] = 0xffff8001;
            ctx[CpuRegister.Rcx] = 0x7ff88221abcd4567;
            ctx[CpuRegister.R8] = mode;
            return completion ? AmprExports.CommandBufferWriteKernelEventQueueOnCompletion(ctx) : AmprExports.CommandBufferWriteKernelEventQueue0400(ctx);
        });
        var context = Create(20);
        Assert.Equal(0, completion ? AmprExports.MeasureCommandSizeWriteKernelEventQueueOnCompletion(context) : AmprExports.MeasureCommandSizeWriteKernelEventQueue0400(context));
        Assert.Equal(20UL, context[CpuRegister.Rax]);
    }

    // The record's size follows the narrowed operand and the operation; it holds the counter, access, operation and value
    // (type 3, counter, then the value in the short form, or access, operation and the value).
    [Theory]
    [InlineData(1, 0xfffUL, 0, new uint[] { 0x0fff1103 })]
    [InlineData(1, 0x1000UL, 0, new uint[] { 0x00011103, 0x1000 })]
    [InlineData(1, 0x100000001UL, 0, new uint[] { 0x00011103 })]
    [InlineData(1, 0xfffUL, 4, new uint[] { 0x04011103, 0xfff })]
    [InlineData(0, 0xffffffffUL, 0, new uint[] { 0x00001103, 0xffffffff })]
    [InlineData(0, 0x100000000UL, 0, new uint[] { 0x00001103, 0, 1 })]
    [InlineData(2, 0x100000000UL, 0, new uint[] { 0x00021103, 0 })]
    public void CounterWidthMatchesNarrowedOperandAndOperation(int access, ulong value, int op, uint[] expected)
    {
        var size = expected.Length * sizeof(uint);
        CheckRecord(expected, ctx =>
        {
            ctx[CpuRegister.Rsi] = 17;
            ctx[CpuRegister.Rdx] = (uint)access;
            ctx[CpuRegister.Rcx] = value;
            ctx[CpuRegister.R8] = (uint)op;
            return AmprExports.CommandBufferWriteCounter0400(ctx);
        });
        var context = Create(size);
        context[CpuRegister.Rdi] = 17;
        context[CpuRegister.Rsi] = (uint)access;
        context[CpuRegister.Rdx] = value;
        context[CpuRegister.Rcx] = (uint)op;
        Assert.Equal(0, AmprExports.MeasureCommandSizeWriteCounter0400(context));
        Assert.Equal((ulong)size, context[CpuRegister.Rax]);
    }

    [Fact]
    public void CopiedHeaderAppendsAtItsSavedByteOffset()
    {
        const ulong clone = Header + 0x400;
        const ulong cloneData = clone + 0x100;
        var ctx = Create(24);
        ctx[CpuRegister.Rsi] = 27;
        ctx[CpuRegister.Rdx] = 0xfff;
        Assert.Equal(0, AmprExports.CommandBufferWriteCounterOnCompletion(ctx));

        ctx[CpuRegister.Rdi] = clone;
        Assert.Equal(0, AmprExports.CommandBufferConstructor(ctx));
        Span<byte> header = stackalloc byte[24];
        Span<byte> storage = stackalloc byte[24];
        Assert.True(ctx.Memory.TryRead(Header, header) && ctx.Memory.TryWrite(clone, header));
        Assert.True(ctx.Memory.TryRead(Data, storage) && ctx.Memory.TryWrite(cloneData, storage));
        Assert.True(ctx.TryWriteUInt64(clone + 16, cloneData));
        ctx[CpuRegister.Rsi] = 0x123487654321;
        Assert.Equal(0, AmprExports.CommandBufferWriteKernelEventQueueOnCompletion(ctx));
        Assert.True(ctx.TryReadUInt32(clone + 4, out var offset));
        Assert.Equal(24u, offset);
        Assert.True(ctx.TryReadUInt32(clone + 8, out var count));
        Assert.Equal(2u, count);
        Assert.True(ctx.TryReadUInt32(cloneData + 4, out var opcode));
        Assert.Equal(0x12340408u, opcode);
        Assert.Equal(Busy, AmprExports.CommandBufferWriteKernelEventQueueOnCompletion(ctx));
        Assert.Equal(0, AmprExports.CommandBufferReset(ctx));
        Assert.True(ctx.TryReadUInt32(clone + 4, out offset));
        Assert.Equal(0u, offset);
        Assert.True(ctx.TryReadUInt32(Header + 4, out offset));
        Assert.Equal(4u, offset);
        Assert.True(ctx.TryReadUInt32(Data + 4, out var untouched));
        Assert.Equal(0xacacacacu, untouched);
    }

    // A header copied with records written through another header is refused when submitted: its records alone do not
    // tell its commands, and running it without them would drop them silently. Resetting the copy makes it usable.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACopiedHeaderIsRefusedInsteadOfRunWithoutItsCommands(bool sourceReset)
    {
        const ulong clone = Header + 0x400;
        AmprExports.ResetCounters();
        var ctx = Create(24);
        ctx[CpuRegister.Rsi] = 27;
        ctx[CpuRegister.Rdx] = 0xfff;
        Assert.Equal(0, AmprExports.CommandBufferWriteCounterOnCompletion(ctx));
        Clone(ctx, clone);
        if (sourceReset)
        {
            ctx[CpuRegister.Rdi] = Header;
            Assert.Equal(0, AmprExports.CommandBufferReset(ctx));
        }

        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_IMPLEMENTED, AmprExports.CompleteCommandBuffer(ctx, clone));
        Assert.Equal(0UL, AmprExports.ReadCounter(27, 1));

        ctx[CpuRegister.Rdi] = clone;
        Assert.Equal(0, AmprExports.CommandBufferReset(ctx));
        Assert.Equal(0, AmprExports.CompleteCommandBuffer(ctx, clone));
        ctx[CpuRegister.Rdi] = Header;
        Assert.Equal(0, AmprExports.CommandBufferReset(ctx));
    }

    // Two copies submitted at once are both refused, and neither waits on the other.
    [Fact]
    public async Task TwoCopiesSubmittedAtOnceAreBothRefused()
    {
        const ulong first = Header + 0x400, second = Header + 0x800;
        var ctx = Create(24);
        ctx[CpuRegister.Rsi] = 28;
        ctx[CpuRegister.Rdx] = 0xffe;
        Assert.Equal(0, AmprExports.CommandBufferWriteCounterOnCompletion(ctx));
        Clone(ctx, first);
        Clone(ctx, second);

        using var start = new Barrier(2);
        int Submit(ulong copy)
        {
            var context = new CpuContext(ctx.Memory, Generation.Gen5);
            start.SignalAndWait();
            return AmprExports.CompleteCommandBuffer(context, copy);
        }

        var one = Task.Run(() => Submit(first));
        var other = Task.Run(() => Submit(second));
        var results = await Task.WhenAll(one, other).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(results, result => Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_IMPLEMENTED, result));
        foreach (var copy in new[] { first, second, Header })
        {
            ctx[CpuRegister.Rdi] = copy;
            Assert.Equal(0, AmprExports.CommandBufferReset(ctx));
        }
    }

    // A populated header copied over a destination that was built or set up already names other records than those
    // recorded through the destination: it is refused as a copy, not run with the destination's old commands or none.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APopulatedHeaderCopiedOverAnotherIsRefused(bool destinationBuilt)
    {
        const ulong destination = Header + 0x400;
        AmprExports.ResetCounters();
        var ctx = Create(24);
        ctx[CpuRegister.Rsi] = 27;
        ctx[CpuRegister.Rdx] = 0xfff;
        Assert.Equal(0, AmprExports.CommandBufferWriteCounterOnCompletion(ctx));
        ctx[CpuRegister.Rdi] = destination;
        Assert.Equal(0, AmprExports.CommandBufferConstructor(ctx));
        ctx[CpuRegister.Rsi] = destination + 0x100;
        ctx[CpuRegister.Rdx] = 24;
        Assert.Equal(0, AmprExports.CommandBufferSetBuffer(ctx));
        if (destinationBuilt)
        {
            ctx[CpuRegister.Rsi] = 28;
            ctx[CpuRegister.Rdx] = 0xffe;
            Assert.Equal(0, AmprExports.CommandBufferWriteCounterOnCompletion(ctx));
        }

        Span<byte> header = stackalloc byte[24];
        Assert.True(ctx.Memory.TryRead(Header, header) && ctx.Memory.TryWrite(destination, header));

        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_IMPLEMENTED, AmprExports.CompleteCommandBuffer(ctx, destination));
        Assert.Equal(0UL, AmprExports.ReadCounter(27, 1));
        Assert.Equal(0UL, AmprExports.ReadCounter(28, 1));
        foreach (var buffer in new[] { destination, Header })
        {
            ctx[CpuRegister.Rdi] = buffer;
            Assert.Equal(0, AmprExports.CommandBufferReset(ctx));
        }
    }

    // Copies the header and its records to copy (records at copy + 0x100), as a title that copies a built buffer does.
    private static void Clone(CpuContext ctx, ulong copy)
    {
        ctx[CpuRegister.Rdi] = copy;
        Assert.Equal(0, AmprExports.CommandBufferConstructor(ctx));
        Span<byte> header = stackalloc byte[24];
        Span<byte> storage = stackalloc byte[24];
        Assert.True(ctx.Memory.TryRead(Header, header) && ctx.Memory.TryWrite(copy, header));
        Assert.True(ctx.Memory.TryRead(Data, storage) && ctx.Memory.TryWrite(copy + 0x100, storage));
        Assert.True(ctx.TryWriteUInt64(copy + 16, copy + 0x100));
    }

    [Fact]
    public void ResetKeepsTheQueuedSnapshotAndItsOriginalFailureOffset()
    {
        var ctx = Create(36);
        var label = Data + 0x100;
        ctx[CpuRegister.Rsi] = label;
        ctx[CpuRegister.Rdx] = 1;
        ctx[CpuRegister.Rcx] = 0;
        ctx[CpuRegister.R8] = 0;
        Assert.Equal(0, AmprExports.CommandBufferWaitOnAddress(ctx)); // 12 bytes
        ctx[CpuRegister.Rsi] = 12;
        ctx[CpuRegister.Rdx] = 72;
        Assert.Equal(0, AmprExports.CommandBufferWriteCounterOnCompletion(ctx)); // 4 bytes
        ctx[CpuRegister.Rsi] = ulong.MaxValue;
        ctx[CpuRegister.Rdx] = 7;
        Assert.Equal(0, AmprExports.CommandBufferWriteKernelEventQueueOnCompletion(ctx)); // 20 bytes
        Assert.Equal(0, AmprExports.SubmitCommandBuffer(ctx, Header, AmprExports.AmprEngine.Apr, 0x7519, null, out var pending));
        try
        {
            Assert.False(pending!.IsCompleted);
            Assert.Equal(0, AmprExports.CommandBufferReset(ctx));
            ctx[CpuRegister.Rsi] = 12;
            ctx[CpuRegister.Rdx] = 99;
            Assert.Equal(0, AmprExports.CommandBufferWriteCounterOnCompletion(ctx));
        }
        finally
        {
            Assert.True(ctx.TryWriteUInt64(label, 1));
            Assert.True(pending!.Wait(TimeSpan.FromSeconds(5)));
        }
        Assert.Equal(16u, pending.ErrorOffset);
        Assert.NotEqual(0, pending.ExecutionResult);
        Assert.Equal(72UL, AmprExports.ReadCounter(12, 1));
        Assert.Equal(0, AmprExports.CompleteCommandBuffer(ctx, Header, out var result, out _));
        Assert.Equal(0, result);
        Assert.Equal(99UL, AmprExports.ReadCounter(12, 1));
    }

    [Theory]
    [InlineData(4095u, new uint[] { 0x0fff0c03 })]
    [InlineData(4096u, new uint[] { 0x00010c03, 0x1000 })]
    public void CompletionCounterFitsAndPublishesItsValue(uint value, uint[] expected)
    {
        var size = expected.Length * 4;
        CheckRecord(expected, ctx =>
        {
            ctx[CpuRegister.Rsi] = 12;
            ctx[CpuRegister.Rdx] = value;
            return AmprExports.CommandBufferWriteCounterOnCompletion(ctx);
        });
        var context = Create(size);
        context[CpuRegister.Rdi] = 12;
        context[CpuRegister.Rsi] = value;
        Assert.Equal(0, AmprExports.MeasureCommandSizeWriteCounterOnCompletion(context));
        Assert.Equal((ulong)size, context[CpuRegister.Rax]);
        context[CpuRegister.Rdi] = Header;
        context[CpuRegister.Rsi] = 12;
        context[CpuRegister.Rdx] = value;
        Assert.Equal(0, AmprExports.CommandBufferWriteCounterOnCompletion(context));
        Assert.Equal(0, AmprExports.CompleteCommandBuffer(context, Header, out var result, out _));
        Assert.Equal(0, result);
        Assert.Equal((ulong)value, AmprExports.ReadCounter(12, 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void PrtRecordsFitExactly(int kind)
    {
        uint[] expected = kind switch
        {
            0 => [0x8221, 0x2040100, 0x0c],
            1 => [0x18043326, 0x2040100, 0x4000000c, 0x3fb],
            _ => [0x228, 0x2040100, 0x60],
        };
        CheckRecord(expected, ctx =>
        {
            ctx[CpuRegister.Rsi] = Address;
            ctx[CpuRegister.Rdx] = 0xc000;
            ctx[CpuRegister.Rcx] = 3;
            ctx[CpuRegister.R8] = 0x42;
            return kind switch
            {
                0 => AmprExports.AmmCommandBufferMapAsPrt(ctx),
                1 => AmprExports.AmmCommandBufferAllocatePaForPrt(ctx),
                _ => AmprExports.AmmCommandBufferUnmapToPrt(ctx),
            };
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectMapReservesTwelveZeroWords(bool masked)
    {
        CheckRecord(new uint[12], ctx =>
        {
            ctx[CpuRegister.Rsi] = Address;
            ctx[CpuRegister.Rdx] = 0x4000;
            ctx[CpuRegister.Rcx] = 0x8000;
            ctx[CpuRegister.R8] = 3;
            ctx[CpuRegister.R9] = 3;
            return masked ? AmprExports.AmmCommandBufferMapDirectWithGpuMaskId(ctx) : AmprExports.AmmCommandBufferMapDirect(ctx);
        });
    }
}
