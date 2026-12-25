// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class ResourceReadProofTests
{
    private const ulong Table = 0x1_0000;

    private readonly Dictionary<ulong, uint> _memory = new();
    private bool _refuse;
    private ulong _failAddress = ulong.MaxValue;
    private int _reads;

    public ResourceReadProofTests()
    {
        WriteDescriptor(Table, 0x4000);
    }

    private void WriteDescriptor(ulong address, uint baseAddress)
    {
        _memory[address] = baseAddress;
        _memory[address + 4] = 0;
        _memory[address + 8] = 256;
        _memory[address + 12] = 0x0002_7FAC;
    }

    private bool ReadWord(ulong address, out uint word)
    {
        _reads++;
        word = 0;
        var read = address != _failAddress && _memory.TryGetValue(address, out word);
        ResourceReadRecorder.NoteWord(address, word, read, clean: false);
        return read;
    }

    private bool Prove(ulong address, Span<byte> destination, bool clean)
    {
        if (_refuse) return false;
        for (var offset = 0; offset < destination.Length; offset += sizeof(uint))
        {
            if (!_memory.TryGetValue(address + (ulong)offset, out var word)) return false;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(destination[offset..], word);
        }

        return true;
    }

    private static ShaderResourcePlan Plan(uint userDataCount = 2)
    {
        var plan = Extract(Program(ScalarLoad(0, 0, 4, 4), BufferLoad(8, 4), EndProgram(16)), userDataCount: userDataCount);
        Assert.True(ResourceMaterializer.CanMaterializeFast(plan));
        return plan;
    }

    private ResourceRuntimeInputs Inputs(params uint[] userData) =>
        new() { UserData = userData, ReadMemory = ReadWord, ProveReads = Prove };

    private static ResourceSnapshot Materialize(ShaderResourcePlan plan, ResourceRuntimeInputs inputs)
    {
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.MaterializeFast(plan, inputs, ref snapshot, ref specialization, out _));
        return snapshot;
    }

    private static ResourceSnapshot Kept(ShaderResourcePlan plan, ResourceRuntimeInputs inputs)
    {
        var snapshot = Materialize(plan, inputs);
        Assert.False(ResourceMaterializer.TryProveUnchanged(snapshot));
        Assert.True(ResourceMaterializer.RevalidateFast(snapshot));
        return snapshot;
    }

    [Fact]
    public void UnchangedReadsAreProvenWithoutEvaluating()
    {
        var kept = Kept(Plan(), Inputs((uint)Table, 0));
        var reads = _reads;

        Assert.True(ResourceMaterializer.TryProveUnchanged(kept));
        Assert.True(ResourceMaterializer.TryProveUnchanged(kept));
        Assert.Equal(reads, _reads);
    }

    [Fact]
    public void MaterializationRecordsNoProof()
    {
        var plan = Plan();
        var first = Materialize(plan, Inputs((uint)Table, 0));
        Materialize(plan, Inputs((uint)Table, 0));

        Assert.False(ResourceMaterializer.TryProveUnchanged(first));
    }

    [Fact]
    public void CpuWriteInTheReadRangeIsRefused()
    {
        var kept = Kept(Plan(), Inputs((uint)Table, 0));

        _memory[Table] = 0x8000;

        Assert.False(ResourceMaterializer.TryProveUnchanged(kept));
        Assert.False(ResourceMaterializer.RevalidateFast(kept));
        Assert.False(ResourceMaterializer.TryProveUnchanged(kept));
    }

    [Fact]
    public void RangeTheHostCannotServeTheSameWayIsRefused()
    {
        var kept = Kept(Plan(), Inputs((uint)Table, 0));

        _refuse = true;

        Assert.False(ResourceMaterializer.TryProveUnchanged(kept));
        _refuse = false;
        Assert.False(ResourceMaterializer.TryProveUnchanged(kept));
        Assert.True(ResourceMaterializer.RevalidateFast(kept));
        Assert.True(ResourceMaterializer.TryProveUnchanged(kept));
    }

    [Fact]
    public void FailedReadLeavesNothingToProve()
    {
        var snapshot = Materialize(Plan(), Inputs(0, 0));
        _failAddress = 0;

        ResourceMaterializer.RevalidateFast(snapshot);

        Assert.False(ResourceMaterializer.TryProveUnchanged(snapshot));
    }

    [Fact]
    public void WithoutAProofReaderNothingIsProven()
    {
        var snapshot = Materialize(Plan(), new ResourceRuntimeInputs { UserData = [(uint)Table, 0], ReadMemory = ReadWord });

        Assert.True(ResourceMaterializer.RevalidateFast(snapshot));
        Assert.False(ResourceMaterializer.TryProveUnchanged(snapshot));
    }

    [Fact]
    public void RecordedRunsMergeWithinAPageAndSplitAtItsEnd()
    {
        var previous = ResourceReadRecorder.Begin();
        ResourceReadRecorder.NoteWord(0x1FF8, 1, read: true, clean: false);
        ResourceReadRecorder.NoteWord(0x1FFC, 2, read: true, clean: false);
        ResourceReadRecorder.NoteBytes(0x2000, [3, 0, 0, 0], clean: false);
        ResourceReadRecorder.NoteWord(0x2004, 4, read: true, clean: true);
        var set = ResourceReadRecorder.End(previous);

        Assert.NotNull(set);
        Assert.Equal(3, set.RunCount);
        Assert.False(ResourceReadRecorder.Active);
        var seen = new List<(ulong Address, int Length, bool Clean)>();
        Assert.True(set.Holds((address, destination, clean) =>
        {
            seen.Add((address, destination.Length, clean));
            destination.Clear();
            destination[0] = (byte)(address switch { 0x1FF8 => 1, 0x2000 => 3, _ => 4 });
            if (address == 0x1FF8) destination[4] = 2;
            return true;
        }));
        Assert.Equal([(0x1FF8ul, 8, false), (0x2000ul, 4, false), (0x2004ul, 4, true)], seen);
    }
}
