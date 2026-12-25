// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class MaterializationBulkReadTests
{
    private const ulong PageBytes = 0x1000;
    private static readonly uint[] BufferDescriptor = [0x8000, 0, 256, 0x0002_7FAC];

    private sealed class ResidentMemory(TestWordMemory memory)
    {
        public readonly List<(ulong Address, int Length)> Calls = [];

        public bool Read(ulong address, Span<byte> destination, bool clean)
        {
            Calls.Add((address, destination.Length));
            for (var offset = 0; offset < destination.Length; offset += sizeof(uint))
            {
                if (!memory.Read(address + (ulong)offset, out var word))
                {
                    return false;
                }

                BitConverter.TryWriteBytes(destination[offset..], word);
            }

            return true;
        }
    }

    private static Gen5ShaderProgram ScatteredReadProgram(int[] byteOffsets)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        for (var index = 0; index < byteOffsets.Length; index++)
        {
            var destination = 16u + (uint)index;
            instructions.Add(ScalarLoad(pc, 0, destination, immediateOffset: byteOffsets[index]));
            pc += 8;
            instructions.Add(Vop1(pc, "VMovB32", 4, Gen5Operand.Scalar(destination)));
            pc += 4;
            instructions.Add(BufferStore(pc, 4, index * sizeof(uint)));
            pc += 8;
        }

        instructions.Add(EndProgram(pc));
        return Program([.. instructions]);
    }

    private static TestWordMemory Memory()
    {
        var memory = new TestWordMemory { Base = 0x1000, Words = new uint[0x1000] };
        for (var index = 0; index < memory.Words.Length; index++)
        {
            memory.Words[index] = 0xA000_0000u + (uint)index;
        }

        return memory;
    }

    private static ResourceRuntimeInputs InputsOf(uint pointer, TestWordMemory memory, ResidentMemory? resident) => new()
    {
        UserData = [pointer, 0, 0, 0, .. BufferDescriptor],
        ReadMemory = memory.Read,
        ReadCleanMemory = memory.Read,
        ReadResidentMemory = resident is null ? null : resident.Read,
    };

    private static (bool Run, uint[] Sources, uint[] Table) Evaluate(ShaderResourcePlan plan, uint pointer, TestWordMemory memory, ResidentMemory resident)
    {
        var output = new MaterializationProgram.Output();
        var run = plan.MaterializationProgram!.TryRunInto(plan, InputsOf(pointer, memory, resident), 0, output);
        var sources = run ? output.Words.AsSpan(0, output.Offsets[plan.MaterializationSources.Count]).ToArray() : [];
        return (run, sources, run ? output.TableWords.ToArray() : []);
    }

    private static (bool Run, uint[] Sources, uint[] Table) Reference(ShaderResourcePlan plan, uint pointer, TestWordMemory memory)
    {
        var run = RuntimeValueEvaluator.EvaluateSources(plan, plan.MaterializationSources, InputsOf(pointer, memory, null), plan.CleanFlatSlots,
            evaluateTable: true, out var sources, out var table, out _, 0);
        return (run, run ? sources.SelectMany(source => source.Dwords).ToArray() : [], run ? table : []);
    }

    private static void SameEvaluation((bool Run, uint[] Sources, uint[] Table) expected, (bool Run, uint[] Sources, uint[] Table) actual)
    {
        Assert.Equal(expected.Run, actual.Run);
        Assert.Equal(expected.Sources, actual.Sources);
        Assert.Equal(expected.Table, actual.Table);
    }

    public static TheoryData<int[], uint> Layouts => new()
    {
        { [0, 4, 8, 12], 0x1000 },
        { [0, 8, 40, 64, 72], 0x1000 },
        { [0, 200, 204, 1000], 0x1000 },
        { [0, 4, 8, 12, 16, 20, 24, 28], 0x1FF0 },
        { [12, 0, 4, 8], 0x1100 },
        { [0, 4, 0x1004, 0x1008], 0x1800 },
        { [0, 64, 132, 136], 0x2F80 },
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public void BulkReadsEvaluateTheSameWordsAsTheReferenceEvaluator(int[] byteOffsets, uint pointer)
    {
        var plan = Extract(ScatteredReadProgram(byteOffsets), userDataCount: 9);
        Assert.NotNull(plan.MaterializationProgram);
        var memory = Memory();

        var bulk = Evaluate(plan, pointer, memory, new ResidentMemory(memory));
        var reference = Reference(plan, pointer, memory);

        Assert.True(bulk.Run);
        SameEvaluation(reference, bulk);
        var expected = byteOffsets.Distinct().Order().Select(offset => memory.Words[(pointer + (uint)offset - 0x1000) / sizeof(uint)]).Order();
        Assert.Equal(expected, bulk.Table.Order());
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void BulkReadsStayWithinOnePageAndMergeSmallGaps(int[] byteOffsets, uint pointer)
    {
        var plan = Extract(ScatteredReadProgram(byteOffsets), userDataCount: 9);
        var memory = Memory();
        var resident = new ResidentMemory(memory);

        Evaluate(plan, pointer, memory, resident);

        foreach (var (address, length) in resident.Calls)
        {
            Assert.Equal(address & ~(PageBytes - 1), (address + (ulong)length - 1) & ~(PageBytes - 1));
        }

        var tableCalls = resident.Calls.Count(call => call.Address >= pointer);
        var addresses = byteOffsets.Select(offset => pointer + (ulong)offset).Distinct().Order().ToArray();
        var expectedCalls = 1;
        for (var index = 1; index < addresses.Length; index++)
        {
            if (addresses[index] - addresses[index - 1] > 68 || (addresses[index] & ~(PageBytes - 1)) != (addresses[index - 1] & ~(PageBytes - 1)))
            {
                expectedCalls++;
            }
        }

        Assert.True(tableCalls <= expectedCalls, $"calls={tableCalls} expected<={expectedCalls}");
    }

    [Theory]
    [InlineData(0x1004u)]
    [InlineData(0x1010u)]
    [InlineData(0x1028u)]
    public void AnUnreadableWordInARunReadsAsTheReferenceEvaluatorDoes(uint unreadable)
    {
        var plan = Extract(ScatteredReadProgram([0, 8, 16, 40]), userDataCount: 9);
        var memory = Memory();
        memory.FailAddress = unreadable;

        var bulk = Evaluate(plan, 0x1000, memory, new ResidentMemory(memory));
        var reference = Reference(plan, 0x1000, memory);

        SameEvaluation(reference, bulk);
        Assert.True(unreadable != 0x1004 || bulk.Run);
    }

    [Fact]
    public void ANullTablePointerReadsZerosWithoutResidentReads()
    {
        var plan = Extract(ScatteredReadProgram([0, 4, 8]), userDataCount: 9);
        var memory = Memory();
        var resident = new ResidentMemory(memory);

        var bulk = Evaluate(plan, 0, memory, resident);
        var reference = Reference(plan, 0, memory);

        SameEvaluation(reference, bulk);
        Assert.DoesNotContain(resident.Calls, call => call.Address < 0x1000);
    }

    [Fact]
    public void ImageGroupsMatchTheAliasGrouping()
    {
        var random = new Random(7);
        for (var trial = 0; trial < 200; trial++)
        {
            var count = random.Next(0, 6);
            var images = Enumerable.Range(0, count).Select(_ => Enumerable.Range(0, 8).Select(_ => (uint)random.Next(0, 2)).ToArray()).ToArray();
            var output = new MaterializationProgram.Output();
            output.Offsets = new int[count + 1];
            for (var index = 0; index < count; index++)
            {
                output.Offsets[index] = index * 8;
                images[index].CopyTo(output.Words, index * 8);
            }

            output.Offsets[count] = count * 8;
            var groups = DescriptorBindingAliases.Group(images);
            Assert.True(ResourceMaterializer.SameImageGroups(groups, output, 0, count));
            if (groups.Count != 0)
            {
                var changed = new List<uint>(groups);
                changed[^1] ^= 1;
                Assert.False(ResourceMaterializer.SameImageGroups(changed, output, 0, count));
            }
            else if (count >= 2)
            {
                Assert.False(ResourceMaterializer.SameImageGroups([.. Enumerable.Range(0, count).Select(index => (uint)index)], output, 0, count));
            }
        }
    }

    [Fact]
    public void AKeyHashIgnoresBufferBasesAndMipStatistics()
    {
        uint[] buffer = [0x1234, 0x0010_5678, 64, 0x0002_7FAC];
        uint[] image = [1, 2, 3, 4, 5, 6, 7, 8];
        uint[] sampler = [9, 10, 11, 12];
        var memo = ResourceMaterializer.MemoKeyHash([buffer[1] >> 16, buffer[3]], [sampler], [image]);

        var output = new MaterializationProgram.Output { Offsets = [0, 4, 12, 16] };
        uint[] moved = [0x9999, 0x0010_0000, 128, 0x0002_7FAC];
        uint[] statistics = [.. image];
        statistics[5] ^= ResourceSnapshot.MipStatisticsEnableWordMask;
        statistics[6] ^= 0x3;
        moved.CopyTo(output.Words, 0);
        statistics.CopyTo(output.Words, 4);
        sampler.CopyTo(output.Words, 12);
        Assert.Equal(memo, ResourceMaterializer.OutputKeyHash(output, 1, 1, 1));

        // The page reporting bit belongs to both keys.
        output.Words[0] = 0x1000;
        output.Words[2] = 1 << 16;
        Assert.NotEqual(memo, ResourceMaterializer.OutputKeyHash(output, 1, 1, 1));
        moved.CopyTo(output.Words, 0);

        output.Words[13] ^= 1;
        Assert.NotEqual(memo, ResourceMaterializer.OutputKeyHash(output, 1, 1, 1));
    }
}
