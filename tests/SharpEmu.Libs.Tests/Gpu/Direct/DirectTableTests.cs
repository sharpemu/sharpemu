// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using Xunit;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Direct;

public sealed unsafe class DirectTableTests
{
    private const ulong MemoryBase = 0x1000;

    // The program skips a sample while the count in memory is zero, and then stores to a buffer. A table leaves the texture out in the
    // cases in which the materializer does: only while the store cannot reach the count.
    [Theory]
    [InlineData(0u, 0x1800u, 0u, false)]
    [InlineData(1u, 0x1800u, 0u, true)]
    [InlineData(0u, 0x1000u, 0u, true)]
    [InlineData(0u, 0x0F00u, 0u, true)]
    [InlineData(0u, 0x1800u, 0x8000_0000u, true)]
    public void AProgramThatWritesGetsTheDescriptorsOfTheMaterializer(uint count, uint writtenBase, uint writtenWord1, bool sampled)
    {
        var plan = ResourceBranchTests.ExtractWithWrites(Program(ScalarBufferLoad(0, 0, 24), Sopc(8, "SCmpEqU32", Gen5Operand.Scalar(24), Operand(0)),
            Branch(12, "SCbranchScc1", 2), Image(16, "ImageSample", 8, 16, dimension: 1), BufferStore(24, 4), EndProgram(32)), true);
        Assert.Single(plan.ResourceBranchWrites);
        var memory = ResourceTrackerTests.LinearMemory();
        memory.At(MemoryBase) = count;
        uint[] userData = [(uint)MemoryBase, 0, 16, 0, writtenBase, writtenWord1, 64, 0, .. ResourceTrackerTests.ImageDescriptor(), 0, 0, 0, 0];
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(userData, memory.Read, memory.Read), ref snapshot, ref specialization));

        var table = DirectTable.Create(plan, out var refusal);
        Assert.Equal("", refusal);
        var output = new uint[table!.WordCount];
        var registers = new ulong[ushort.MaxValue + 1];
        fixed (uint* data = userData, target = output, start = memory.Words)
        fixed (ulong* values = registers)
        {
            var pinned = new PinnedMemory((byte*)start, (uint)memory.Words.Length * sizeof(uint));
            Assert.True(table.TryEvaluate(ref pinned, data, userData.Length, 0, target, values));
        }

        uint[] Source(int index) => output[table.SourceOffsets[index]..table.SourceOffsets[index + 1]];
        for (var index = 0; index < snapshot.Buffers.Length; index++) Assert.Equal(snapshot.Buffers[index], Source(index));
        Assert.Equal(Assert.Single(snapshot.Images), Source(snapshot.Buffers.Length));
        Assert.Equal(sampled, Source(snapshot.Buffers.Length).AsSpan().ContainsAnyExcept(0u));
    }

    // Nothing is mapped at the first page: a null table reads as zero there. Behind it, a zero base can name a mapped word.
    [Theory]
    [InlineData(ShaderStage.Compute, 0x3FF0, true)]
    [InlineData(ShaderStage.Pixel, 0x4000, false)]
    public void ATableAtZeroIsEmptyOnlyInTheFirstPage(ShaderStage stage, int offset, bool known)
    {
        var plan = Extract(Program(ScalarLoad(0, 0, 4, 4, offset), BufferLoad(8, 4), EndProgram(16)), stage: stage);
        var table = DirectTable.Create(plan, out _)!;
        var memory = new PinnedMemory(null, 0);
        fixed (uint* data = new uint[2], words = Enumerable.Repeat(1u, table.WordCount).ToArray())
        fixed (ulong* registers = new ulong[ushort.MaxValue + 1])
        {
            Assert.Equal(known, table.TryEvaluate(ref memory, data, 2, 0, words, registers));
            if (known) Assert.Equal(0u, words[0]);
        }
    }

    private readonly struct PinnedMemory(byte* start, uint size) : IDirectTableMemory
    {
        public byte* Resolve(ulong address, uint bytes) => address >= MemoryBase && address - MemoryBase + bytes <= size ? start + (address - MemoryBase) : null;
    }
}
