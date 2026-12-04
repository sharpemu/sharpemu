// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class RawReadPrefetchTests
{
    private static readonly uint[] TableUserData = [0x1000, 0, 0, 0, 0, 0, 0, 0, 0];

    private sealed class ResidentMemory(TestWordMemory memory)
    {
        public int Calls;
        public int Words;
        public bool Refuse;

        public bool Read(ulong address, Span<byte> destination, bool clean)
        {
            Calls++;
            if (Refuse)
            {
                return false;
            }

            for (var offset = 0; offset < destination.Length; offset += 4)
            {
                if (!memory.Read(address + (ulong)offset, out var word))
                {
                    return false;
                }

                BitConverter.TryWriteBytes(destination[offset..], word);
            }

            memory.Reads -= (uint)(destination.Length / 4);
            Words += destination.Length / 4;
            return true;
        }
    }

    private static ResourceRuntimeInputs PrefetchInputs(TestWordMemory memory, ResidentMemory resident) => new()
    {
        UserData = TableUserData,
        ReadMemory = memory.Read,
        ReadCleanMemory = memory.Read,
        ReadResidentMemory = resident.Read,
    };

    [Fact]
    public void ContiguousTableWordsAreReadInOneResidentCall()
    {
        var (plan, _, _) = Prepare(FlattenedReadReuseTests.RepeatedReadProgram(4), userDataCount: 9);
        var memory = new TestWordMemory { Words = [11, 22, 33, 44] };
        var resident = new ResidentMemory(memory);

        Assert.True(RuntimeValueEvaluator.EvaluateSources(plan, [], PrefetchInputs(memory, resident), plan.CleanFlatSlots,
            evaluateTable: true, out _, out var table));

        Assert.Equal([11u, 22, 33, 44], table);
        Assert.Equal(1, resident.Calls);
        Assert.Equal(4, resident.Words);
        Assert.Equal(0u, memory.Reads);
    }

    // A level of a materialization program names every word it reads before its first read, so a host that waits for
    // GPU-written words can bring them in together. Inputs that read clean memory drop the preparer.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProgramLevelNamesItsWordsBeforeReadingThem(bool clean)
    {
        var (plan, _, _) = Prepare(FlattenedReadReuseTests.RepeatedReadProgram(4), userDataCount: 9);
        var program = plan.MaterializationProgram ?? throw new InvalidOperationException("The plan has no materialization program.");
        var memory = new TestWordMemory { Words = [11, 22, 33, 44] };
        var named = new List<(ulong[] Addresses, uint ReadsBefore)>();
        var inputs = new ResourceRuntimeInputs
        {
            UserData = TableUserData,
            ReadMemory = memory.Read,
            ReadCleanMemory = memory.Read,
            PrepareWordReads = addresses => named.Add((addresses.ToArray(), memory.Reads)),
        };
        if (clean)
        {
            inputs = inputs.WithReader(inputs.ReadCleanMemory);
        }

        Assert.True(program.TryRun(plan, inputs, 0, out _, out _, out _, out _));

        Assert.NotEqual(0u, memory.Reads);
        if (clean)
        {
            Assert.Empty(named);
            return;
        }

        var level = Assert.Single(named);
        Assert.Equal(0u, level.ReadsBefore);
        Assert.Equal(new ulong[] { 0x1000, 0x1004, 0x1008, 0x100C }, level.Addresses.Distinct().Order().ToArray());
    }

    [Fact]
    public void APrefetchSeedsTheCompiledEvaluatorByIndex()
    {
        var (plan, _, _) = Prepare(FlattenedReadReuseTests.RepeatedReadProgram(4), userDataCount: 9);
        Assert.NotNull(plan.CompileEvaluatorNow());
        var memory = new TestWordMemory { Words = [11, 22, 33, 44] };
        var resident = new ResidentMemory(memory);

        for (var walk = 0; walk < 2; walk++)
        {
            Assert.True(RuntimeValueEvaluator.EvaluateSources(plan, [], PrefetchInputs(memory, resident), plan.CleanFlatSlots,
                evaluateTable: true, out _, out var table));
            Assert.Equal([11u, 22, 33, 44], table);
        }

        Assert.Equal(2, resident.Calls);
        Assert.Equal(8, resident.Words);
        Assert.Equal(0u, memory.Reads);
    }

    private static Gen5ShaderProgram ChainedReadProgram()
    {
        var instructions = new List<Gen5ShaderInstruction> { ScalarLoad(0, 0, 10, 2), ScalarLoad(8, 10, 16, 4) };
        uint pc = 16;
        for (uint component = 0; component < 4; component++)
        {
            instructions.Add(Vop1(pc, "VMovB32", 4, Gen5Operand.Scalar(16 + component)));
            pc += 4;
            instructions.Add(BufferStore(pc, 4, (int)(component * 4)));
            pc += 8;
        }

        instructions.Add(EndProgram(pc));
        return Program([.. instructions]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APointerOnTheWayIsReadInARunBeforeTheWordsBehindIt(bool compiled)
    {
        var (plan, _, _) = Prepare(ChainedReadProgram(), userDataCount: 9);
        if (compiled)
        {
            Assert.NotNull(plan.CompileEvaluatorNow());
        }

        var memory = new TestWordMemory { Words = [0x1010, 0, 0, 0, 11, 22, 33, 44] };
        var resident = new ResidentMemory(memory);

        Assert.True(RuntimeValueEvaluator.EvaluateSources(plan, [], PrefetchInputs(memory, resident), plan.CleanFlatSlots,
            evaluateTable: true, out _, out var table));

        Assert.Equal([11u, 22, 33, 44], table.TakeLast(4));
        Assert.Equal(2, resident.Calls);
        Assert.Equal(6, resident.Words);
        Assert.Equal(0u, memory.Reads);
    }

    [Fact]
    public void ARefusedRunFallsBackToWordReads()
    {
        var (plan, _, _) = Prepare(FlattenedReadReuseTests.RepeatedReadProgram(4), userDataCount: 9);
        var memory = new TestWordMemory { Words = [11, 22, 33, 44] };
        var resident = new ResidentMemory(memory) { Refuse = true };

        Assert.True(RuntimeValueEvaluator.EvaluateSources(plan, [], PrefetchInputs(memory, resident), plan.CleanFlatSlots,
            evaluateTable: true, out _, out var table));

        Assert.Equal([11u, 22, 33, 44], table);
        Assert.Equal(4u, memory.Reads);
    }

    [Fact]
    public void APrefetchedMaterializationMatchesTheWordWalk()
    {
        var (plan, _, _) = Prepare(FlattenedReadReuseTests.RepeatedReadProgram(4), userDataCount: 9);
        var memory = new TestWordMemory { Words = [11, 22, 33, 44] };
        var resident = new ResidentMemory(memory);
        var prefetched = new ResourceSnapshot();
        var prefetchedSpecialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, PrefetchInputs(memory, resident), ref prefetched, ref prefetchedSpecialization));

        var reference = new ResourceSnapshot();
        var referenceSpecialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(TableUserData, memory.Read, memory.Read), ref reference,
            ref referenceSpecialization));

        Assert.Equal(reference.FlattenedResourceTable, prefetched.FlattenedResourceTable);
        Assert.Equal(reference.Buffers.Select(buffer => buffer.ToArray()), prefetched.Buffers.Select(buffer => buffer.ToArray()));
        Assert.Equal(referenceSpecialization, prefetchedSpecialization);
    }

    [Fact]
    public void ACachedEntryValidatesThePrefetchedWords()
    {
        var (plan, _, _) = Prepare(FlattenedReadReuseTests.RepeatedReadProgram(4), userDataCount: 9);
        var memory = new TestWordMemory { Words = [11, 22, 33, 44] };
        var resident = new ResidentMemory(memory);
        var cache = new ResourceMaterializationCache();

        bool Run(out ResourceSnapshot snapshot)
        {
            snapshot = new ResourceSnapshot();
            var specialization = new ResourceSpecialization();
            return cache.Materialize(plan, PrefetchInputs(memory, resident), resident.Read, ref snapshot, ref specialization, out _);
        }

        Assert.True(Run(out var first));
        Assert.Equal([11u, 22, 33, 44], first.FlattenedResourceTable);

        memory.Words[3] = 77;
        Assert.True(Run(out var second));
        Assert.Equal([11u, 22, 33, 77], second.FlattenedResourceTable);
        Assert.Equal((0, 1, 1), (cache.Hits, cache.Misses, cache.TableRefreshes));

        Assert.True(Run(out var third));
        Assert.Same(second, third);
        Assert.Equal(1, cache.Hits);
    }

    [Fact]
    public void TheCleanFlagFollowsTheCleanReader()
    {
        GuestWordReader unclean = (ulong _, out uint word) => { word = 0; return false; };
        GuestWordReader clean = (ulong _, out uint word) => { word = 0; return false; };
        var inputs = new ResourceRuntimeInputs { ReadMemory = unclean, ReadCleanMemory = clean };

        Assert.False(inputs.ReadsClean);
        Assert.True(inputs.WithReader(clean).ReadsClean);
        Assert.False(inputs.WithReader(unclean).ReadsClean);
        Assert.True(inputs.WithReader(clean).WithReader(unclean).ReadsClean);
    }
}
