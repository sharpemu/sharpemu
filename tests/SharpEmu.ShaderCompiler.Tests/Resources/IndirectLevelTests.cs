// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class IndirectLevelTests
{
    private sealed class Reader : MaterializationProgram.ILevelReader
    {
        internal bool Decline;
        public bool CanSkipFullGuard { get; set; }
        internal int GuardReads;
        internal int Prepared, ReadCalls;
        internal uint Base = 0x4000;

        internal ResourceRuntimeInputs Inputs(uint[] user) => new()
        {
            UserData = user, ReadMemory = Word, ReadCleanMemory = Word, ReadResidentMemory = Resident,
            PrepareWordReads = Prepare,
        };

        private uint At(ulong a) => a switch
        {
            0x1000 => Base, 0x2000 => 0x5000, 0x1008 or 0x2008 => 256,
            _ => 0,
        };

        private bool Word(ulong address, out uint word)
        {
            ReadCalls++;
            word = At(address);
            return true;
        }

        private bool Resident(ulong address, Span<byte> bytes, bool clean)
        {
            ReadCalls++;
            var words = MemoryMarshal.Cast<byte, uint>(bytes);
            for (var i = 0; i < words.Length; i++) words[i] = At(address + (uint)i * 4);
            return true;
        }

        private void Prepare(ReadOnlySpan<ulong> addresses) => Prepared++;

        public bool TryLevel(MaterializationProgram.WordRun[] runs, ulong[] addresses, int[] targets, int[] offsets,
            ulong[] values, bool[] valid)
        {
            if (Decline) return false;
            foreach (var run in runs)
                for (var i = run.Start; i < run.End; i++)
                {
                    values[targets[i]] = At(addresses[run.Start] + (uint)offsets[i]);
                    valid[targets[i]] = true;
                }
            return true;
        }

        public bool TryGuard(ulong address, Span<uint> words)
        {
            if (Decline) return false;
            GuardReads++;
            Assert.Equal(0x1000ul, address);
            for (var i = 0; i < words.Length; i++) words[i] = At(address + 4u * (uint)i);
            return true;
        }
    }

    private static ResourceSnapshot Read(ShaderResourcePlan plan, ResourceRuntimeInputs inputs)
    {
        var previous = MaterializationProgram.IndirectRebind;
        MaterializationProgram.IndirectRebind = true;
        try
        {
            var snapshot = new ResourceSnapshot();
            var specialization = new ResourceSpecialization();
            Assert.True(ResourceMaterializer.MaterializeFast(plan, inputs, ref snapshot, ref specialization, out _));
            return snapshot;
        }
        finally { MaterializationProgram.IndirectRebind = previous; }
    }

    [Fact]
    public void LevelUsesLivePointersAndFallsBackWhenDeclined()
    {
        var plan = Extract(Program(ScalarLoad(0, 0, 8, 4), ScalarLoad(8, 2, 12, 4), BufferLoad(16, 8),
            BufferLoad(24, 12), EndProgram(32)), userDataCount: 4);
        var reader = new Reader();
        var inputs = reader.Inputs([0x1000, 0, 0x2000, 0]);
        var first = Read(plan, inputs);
        reader.Base = 0x7000;
        var next = Read(plan, inputs);
        Assert.Equal(0x4000u, first.Buffers[0][0]);
        Assert.Equal(0x7000u, next.Buffers[0][0]);
        Assert.Equal(0, reader.ReadCalls);
        reader.Decline = true;
        Assert.Equal(0x7000u, Read(plan, inputs).Buffers[0][0]);
        Assert.True(reader.ReadCalls > 0);
        Assert.True(reader.Prepared > 0);
    }

    [Fact]
    public void OnlyCompleteMasksCanSkipSideEffectFreeWriteGuards()
    {
        ShaderResourcePlan plan;
        var previous = ResourceBranchBlock.WritesOverride;
        ResourceBranchBlock.WritesOverride = true;
        try
        {
            plan = Extract(Program(ScalarLoad(0, 0, 16, 4),
                ScalarBufferLoad(8, 4, 24), Sopc(16, "SCmpEqU32", Gen5Operand.Scalar(24), Operand(0)),
                Branch(20, "SCbranchScc1", 2), BufferLoad(24, 8), BufferStore(32, 16), EndProgram(40)), userDataCount: 12);
        }
        finally { ResourceBranchBlock.WritesOverride = previous; }
        Assert.Single(plan.ResourceBranchWrites);
        var reader = new Reader { Base = 0x3000 };
        var all = reader.Inputs([0x1000, 0, 0, 0, 0x2000, 0, 256, 0, 0x9000, 0, 256, 0]);
        Assert.Contains(Read(plan, all).Buffers, b => b[0] == 0x9000);
        Assert.Equal(1, reader.GuardReads);
        reader.CanSkipFullGuard = true;
        Assert.Contains(Read(plan, all).Buffers, b => b[0] == 0x9000);
        Assert.Equal(1, reader.GuardReads);
        var overlap = reader.Inputs([0x1000, 0, 0, 0, 0x3000, 0, 256, 0, 0x9000, 0, 256, 0]);
        Assert.Contains(Read(plan, overlap).Buffers, b => b[0] == 0x9000);
        Assert.Equal(2, reader.GuardReads);
    }
}
