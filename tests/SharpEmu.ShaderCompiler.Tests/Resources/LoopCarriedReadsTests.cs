// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

// A value depends on a loop-carried read when a loop recomputes it from memory it read on an earlier iteration (a pointer
// walk), and on no such read when its loops only count or read memory that does not feed them back.
public sealed class LoopCarriedReadsTests
{
    private static LoopCarriedReads Reads() => new(static value => value.Operands);

    // pointer = phi(load(user data), load(pointer)): each iteration loads the next pointer through the current one.
    private static ScalarValue PointerWalk()
    {
        var pointer = ScalarValue.Phi(1, ScalarValueType.U32);
        var first = ScalarValue.MemoryRead(ScalarValueKind.ScalarAddressWord, ScalarValue.UserData(2), ScalarValue.ConstantOf(0u), 0);
        var next = ScalarValue.MemoryRead(ScalarValueKind.ScalarAddressWord, pointer, ScalarValue.ConstantOf(0u), 1);
        pointer.SetPhiOperands([0, 1], [first, next]);
        return pointer;
    }

    // counter = phi(0, counter + 1): the loop recomputes it without reading memory.
    private static ScalarValue Counter()
    {
        var counter = ScalarValue.Phi(1, ScalarValueType.U32);
        var increment = ScalarValue.MakeOperation(ScalarOperation.IAdd32, ScalarValueType.U32, counter, ScalarValue.ConstantOf(1u));
        counter.SetPhiOperands([0, 1], [ScalarValue.ConstantOf(0u), increment]);
        return counter;
    }

    private static ScalarValue Add(ScalarValue left, ScalarValue right) =>
        ScalarValue.MakeOperation(ScalarOperation.IAdd32, ScalarValueType.U32, left, right);

    [Fact]
    public void PhisSharingTheirInputsDoNotAllocatePerPath()
    {
        const int count = 128;
        var indices = Enumerable.Range(0, count).ToArray();
        var inputs = indices.Select(i => ScalarValue.UserData((uint)i)).ToArray();
        var phis = indices.Select(i => ScalarValue.Phi(i, ScalarValueType.U32)).ToArray();
        foreach (var phi in phis) phi.SetPhiOperands(indices, inputs);
        var sum = phis.Aggregate(Add);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.False(Reads().DependsOn(sum));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < count * count * IntPtr.Size);
    }

    [Fact]
    public void APointerWalkIsLoopCarried()
    {
        var pointer = PointerWalk();
        Assert.True(Reads().DependsOn(Add(pointer, ScalarValue.ConstantOf(16u))));
    }

    [Fact]
    public void ACounterIsNotLoopCarried()
    {
        Assert.False(Reads().DependsOn(Add(Counter(), ScalarValue.ConstantOf(16u))));
    }

    // A loop that reads memory through its counter does not feed the read back into the counter.
    [Fact]
    public void AReadIndexedByACounterIsNotLoopCarried()
    {
        var counter = Counter();
        var read = ScalarValue.MemoryRead(ScalarValueKind.ScalarAddressWord, ScalarValue.UserData(2), counter, 0);
        Assert.False(Reads().DependsOn(read));
    }

    // The answers kept for values asked before stand for what those values depend on, and change no later answer.
    [Fact]
    public void EarlierAnswersDoNotChangeLaterOnes()
    {
        var reads = Reads();
        var counter = Counter();
        var pointer = PointerWalk();
        var counted = Add(counter, ScalarValue.ConstantOf(4u));
        var walked = Add(pointer, ScalarValue.ConstantOf(4u));

        Assert.False(reads.DependsOn(counted));
        Assert.True(reads.DependsOn(walked));
        Assert.True(reads.DependsOn(Add(counted, walked)));
        Assert.False(reads.DependsOn(Add(counted, ScalarValue.ConstantOf(8u))));
        Assert.True(reads.DependsOn(pointer));
        Assert.False(reads.DependsOn(counter));
    }
}
