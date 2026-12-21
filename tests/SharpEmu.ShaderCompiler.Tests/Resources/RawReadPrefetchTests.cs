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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProgramRereadsThePointerAndEveryWordAfterPreparation(bool clean)
    {
        var (plan, _, _) = Prepare(FlattenedReadReuseTests.RepeatedReadProgram(4), userDataCount: 9);
        var program = Assert.IsType<MaterializationProgram>(plan.MaterializationProgram);
        var memory = new TestWordMemory { Words = [11, 22, 33, 44, 55, 66, 77, 88] };
        var resident = new ResidentMemory(memory);
        var user = TableUserData.ToArray();
        var events = new List<string>();
        var inputs = new ResourceRuntimeInputs
        {
            UserData = user,
            ReadsClean = clean,
            ReadMemory = (ulong address, out uint word) =>
            {
                events.Add($"word {address:X}");
                return memory.Read(address, out word);
            },
            ReadResidentMemory = (address, bytes, cleanRead) =>
            {
                Assert.Equal(clean, cleanRead);
                events.Add($"span {address:X} {bytes.Length}");
                return resident.Read(address, bytes, cleanRead);
            },
            PrepareWordReads = addresses =>
            {
                events.Add("prepare");
                Assert.Equal(Enumerable.Range(0, 4).Select(i => (ulong)user[0] + (uint)i * 4), addresses.ToArray());
            },
        };

        void Check(uint[] expected)
        {
            events.Clear();
            Assert.True(program.TryRun(plan, inputs, 0, out _, out var table, out _, out _));
            Assert.Equal(expected, table);
            var calls = new List<string>();
            if (!clean) calls.Add("prepare");
            calls.Add($"span {user[0]:X} 16");
            if (resident.Refuse)
                calls.AddRange(Enumerable.Range(0, 4).Select(i => $"word {user[0] + i * 4:X}"));
            Assert.Equal(calls, events);
        }

        Check([11, 22, 33, 44]);
        memory.Words[2] = 99;
        Check([11, 22, 99, 44]);
        user[0] += 16;
        Check([55, 66, 77, 88]);
        resident.Refuse = true;
        Check([55, 66, 77, 88]);
        memory.FailAddress = user[0] + 8;
        Assert.False(program.TryRun(plan, inputs, 0, out _, out _, out _, out _));
    }

    [Fact]
    public void ARunAcrossTheGuestAddressLimitOnlyReadsItsAddressablePrefix()
    {
        var (plan, _, _) = Prepare(FlattenedReadReuseTests.RepeatedReadProgram(4), userDataCount: 9);
        var program = Assert.IsType<MaterializationProgram>(plan.MaterializationProgram);
        var addresses = new List<ulong>();
        var spans = new List<(ulong Address, int Bytes)>();
        var inputs = new ResourceRuntimeInputs
        {
            UserData = [0xFFFF_FFFCu, 0xFFFF, 0, 0, 0, 0, 0, 0, 0],
            ReadMemory = (ulong address, out uint word) => { addresses.Add(address); word = 1; return true; },
            ReadResidentMemory = (address, bytes, _) => { spans.Add((address, bytes.Length)); bytes.Fill(1); return true; },
            PrepareWordReads = _ => throw new InvalidOperationException("Only one word is addressable."),
        };
        Assert.False(program.TryRun(plan, inputs, 0, out _, out _, out _, out _));
        Assert.Equal([0xFFFF_FFFF_FFFCuL], addresses.Concat(spans.Select(span => span.Address)));
        Assert.All(spans, span => Assert.Equal(sizeof(uint), span.Bytes));
    }

    [Fact]
    public void TwoDescriptorPointersCanBecomeOneResidentRead()
    {
        var (plan, _, _) = Prepare(Program(ScalarLoad(0, 0, 16, 8), ScalarLoad(8, 2, 24, 4),
            Image(16, "ImageSampleLz", 16, 24), EndProgram(24)), userDataCount: 4);
        var program = Assert.IsType<MaterializationProgram>(plan.MaterializationProgram);
        uint[] user = [0x1000, 0, 0x2000, 0];
        var spans = new List<(ulong Address, int Bytes)>();
        var preparations = 0;
        var inputs = new ResourceRuntimeInputs
        {
            UserData = user,
            ReadMemory = (ulong _, out uint word) => { word = 0; throw new InvalidOperationException("Resident read expected."); },
            PrepareWordReads = addresses =>
            {
                Assert.Equal(12, addresses.Length);
                Assert.Empty(spans);
                preparations++;
            },
            ReadResidentMemory = (address, bytes, _) =>
            {
                spans.Add((address, bytes.Length));
                for (var i = 0; i < bytes.Length; i += 4)
                    BitConverter.TryWriteBytes(bytes[i..], (uint)(address + (ulong)i));
                return true;
            },
        };
        void Check(params (ulong, int)[] expected)
        {
            spans.Clear();
            preparations = 0;
            Assert.True(program.TryRun(plan, inputs, 0, out var sources, out _, out _, out _));
            Assert.Equal(1, preparations);
            Assert.Equal(expected, spans);
            Assert.Contains(sources, s => s.Dwords[0] == user[2] && s.Dwords.Length == 4);
        }
        Check((0x1000, 32), (0x2000, 16));
        user[2] = 0x1020;
        Check((0x1000, 48));
    }

    [Fact]
    public void ScalarBufferRunReadsOnlyCompleteWordsWithinTheLiveRecordCount()
    {
        var (plan, _, _) = Prepare(Program(ScalarBufferLoad(0, 0, 16, 8, dynamicOffsetRegister: 4),
            Image(8, "ImageLoad", 16), EndProgram(16)), userDataCount: 5);
        var program = Assert.IsType<MaterializationProgram>(plan.MaterializationProgram);
        uint[] user = [0x1000, 0, 32, 0, 0];
        var memory = new TestWordMemory { Words = [1, 2, 3, 4, 5, 6, 7, 8] };
        var resident = new ResidentMemory(memory);
        var inputs = new ResourceRuntimeInputs { UserData = user, ReadMemory = memory.Read, ReadResidentMemory = resident.Read };
        void Check(uint[] expected, int residentWords)
        {
            resident.Words = 0;
            Assert.True(program.TryRun(plan, inputs, 0, out var sources, out _, out _, out _));
            Assert.Equal(expected, Assert.Single(sources, source => source.DwordCount == 8).Dwords);
            Assert.Equal(residentWords, resident.Words);
        }
        Check([1, 2, 3, 4, 5, 6, 7, 8], 8);
        user[4] = 7;
        Check([2, 3, 4, 5, 6, 7, 8, 0], 7);
        user[2] = 15;
        Check([2, 3, 0, 0, 0, 0, 0, 0], 2);
    }

    [Fact]
    public void StatisticsCannotAliasDistinctBasesButCanMergeAndSplitEqualBases()
    {
        var plan = Extract(Program(
            ScalarLoad(0, 0, 16, 8, 0), ScalarLoad(8, 0, 24, 4, 32), Image(16, "ImageSampleLz", 16, 24),
            ScalarLoad(24, 0, 16, 8, 48), ScalarLoad(32, 0, 24, 4, 80), Image(40, "ImageSampleLz", 16, 24),
            EndProgram(48)), userDataCount: 2);
        var memory = new TestWordMemory { Words = new uint[24] };
        for (int i = 0; i < 2; i++)
        {
            memory.Words[i * 12] = 0x20u + (uint)i;
            memory.Words[i * 12 + 1] = 71u << 20;
            memory.Words[i * 12 + 2] = 3u | (3u << 14);
            memory.Words[i * 12 + 3] = 0x90000FACu;
        }
        var inputs = Inputs([0x1000, 0], memory.Read, memory.Read);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        void Check(params uint[] groups)
        {
            Assert.True(ResourceMaterializer.MaterializeFast(plan, inputs, ref snapshot, ref specialization, out _));
            Assert.Equal(groups, specialization.ImageDescriptorGroups);
        }
        Check();
        memory.Words[6] = 1;
        Check();
        memory.Words[12] = memory.Words[0];
        Check();
        memory.Words[18] = 1;
        Check(0, 0);
        memory.Words[6] = 2;
        Check();
    }

    [Fact]
    public void RevalidationUsesThePlanThatActuallyMaterializedTheSnapshot()
    {
        var (plan, _, _) = Prepare(FlattenedReadReuseTests.RepeatedReadProgram(4), userDataCount: 9);
        var (other, _, _) = Prepare(FlattenedReadReuseTests.RepeatedReadProgram(2), userDataCount: 9);
        var memory = new TestWordMemory { Words = [11, 22, 33, 44] };
        var inputs = new ResourceRuntimeInputs
        {
            OriginPlan = other, UserData = TableUserData, ReadMemory = memory.Read, ReadCleanMemory = memory.Read,
        };
        foreach (var actual in new[] { other, plan })
        {
            var snapshot = new ResourceSnapshot();
            var specialization = new ResourceSpecialization();
            Assert.True(ResourceMaterializer.MaterializeFast(actual, inputs, ref snapshot, ref specialization, out _));
            Assert.True(ResourceMaterializer.RevalidateFast(snapshot));
            memory.Words[0]++;
            Assert.False(ResourceMaterializer.RevalidateFast(snapshot));
        }
    }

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
