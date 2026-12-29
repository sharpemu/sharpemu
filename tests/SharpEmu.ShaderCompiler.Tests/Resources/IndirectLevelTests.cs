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
        internal uint Pointer = 0x4000;
        internal int Guards, Prepared, Reads;
        internal bool Decline, SkipPreparation;
        public bool NeedsPreparation(MaterializationProgram.WordRun[] runs, ulong[] addresses) => !SkipPreparation;
        public bool CanSkipFullGuard { get; set; }
        private uint At(ulong a) => a switch { 0x1000 => Pointer, 0x2000 => 0x5000, 0x1008 or 0x2008 => 256, _ => 0 };

        public bool TryLevel(MaterializationProgram.WordRun[] runs, ulong[] addresses, int[] targets, int[] offsets,
            ulong[] values, bool[] valid)
        {
            if (Decline) return false;
            foreach (var run in runs)
                for (var i = run.Start; i < run.End; i++)
                    (values[targets[i]], valid[targets[i]]) = (At(addresses[run.Start] + (uint)offsets[i]), true);
            return true;
        }

        public bool TryGuard(ulong address, Span<uint> words)
        {
            Guards++;
            return Resident(address, MemoryMarshal.AsBytes(words), true);
        }

        private void Prepare(ReadOnlySpan<ulong> addresses) => Prepared++;
        private bool Word(ulong a, out uint word) { Reads++; word = At(a); return true; }
        private bool Resident(ulong a, Span<byte> bytes, bool clean)
        {
            Reads++;
            var words = MemoryMarshal.Cast<byte, uint>(bytes);
            for (var i = 0; i < words.Length; i++) words[i] = At(a + (uint)i * 4);
            ResourceReadRecorder.NoteBytes(a, bytes, clean);
            return true;
        }

        internal ResourceSnapshot Read(ShaderResourcePlan plan, uint[] user)
        {
            var inputs = new ResourceRuntimeInputs { UserData = user, ReadMemory = Word, ReadCleanMemory = Word,
                ReadResidentMemory = Resident, PrepareWordReads = Prepare, ProveReads = Resident };
            var snapshot = new ResourceSnapshot();
            var specialization = new ResourceSpecialization();
            Assert.True(ResourceMaterializer.MaterializeFast(plan, inputs, ref snapshot, ref specialization, out _));
            return snapshot;
        }
    }

    [Fact]
    public void LevelUsesLivePointersAndFallsBackWhenDeclined()
    {
        var plan = Extract(Program(ScalarLoad(0, 0, 8, 4), ScalarLoad(8, 2, 12, 4), BufferLoad(16, 8),
            BufferLoad(24, 12), EndProgram(32)), userDataCount: 4);
        var reader = new Reader();
        uint Read() => reader.Read(plan, [0x1000, 0, 0x2000, 0]).Buffers[0][0];
        Assert.Equal(0x4000u, Read());
        reader.Pointer = 0x7000;
        Assert.Equal(reader.Pointer, Read());
        Assert.Equal((0, 0), (reader.Reads, reader.Prepared));
        reader.Decline = reader.SkipPreparation = true;
        Assert.Equal(reader.Pointer, Read());
        Assert.Equal(0, reader.Prepared);
        reader.SkipPreparation = false;
        var calls = reader.Reads;
        Assert.True(calls > 0);
        reader.Pointer = 0x80007000;
        Assert.Equal(reader.Pointer, Read());
        Assert.True(reader.Prepared > 0);
        Assert.Equal(2 * calls, reader.Reads);
    }

    [Fact]
    public void AProofOfTwoDescriptorsObservesBothPointers()
    {
        var plan = Extract(Program(ScalarLoad(0, 0, 8, 4), ScalarLoad(8, 2, 12, 4), BufferLoad(16, 8),
            BufferLoad(24, 12), EndProgram(32)), userDataCount: 4);
        var reader = new Reader();
        var snapshot = reader.Read(plan, [0x1000, 0, 0x2000, 0]);
        Assert.True(ResourceMaterializer.RevalidateFast(snapshot));
        Assert.True(ResourceMaterializer.TryProveUnchanged(snapshot));
        reader.Pointer += 4;
        Assert.False(ResourceMaterializer.TryProveUnchanged(snapshot));
    }

    [Fact]
    public void FixedRunChecksBothEndsOfTheGuestAddressRange()
    {
        var run = new MaterializationProgram.WordRun(0, 4, 16, 0, -4);
        Assert.False(run.TryFixedAddress(3, out _));
        Assert.True(run.TryFixedAddress(7, out var start));
        Assert.Equal(0ul, start);
        Assert.True(run.TryFixedAddress(0xFFFF_FFFF_FFF4, out _));
        Assert.False(run.TryFixedAddress(0xFFFF_FFFF_FFF8, out _));
    }

    [Fact]
    public void ImageKeyShortcutStillChecksTheStatisticsMaskAndDescriptorLength()
    {
        uint[] key = [1, 2, 3, 4, 5, 6, 7, 8];
        uint[] current = [.. key];
        Assert.True(ResourceMaterializer.MatchImageWords(key, current, 1u, out var changed));
        Assert.False(changed);
        current[5] ^= 1;
        Assert.True(ResourceMaterializer.MatchImageWords(key, current, 1u, out changed));
        Assert.True(changed);
        Assert.False(ResourceMaterializer.MatchImageWords(key, current, 0, out _));
        current[7]++;
        Assert.False(ResourceMaterializer.MatchImageWords(key, current, 1u, out _));
        Assert.False(ResourceMaterializer.MatchImageWords(key, current.AsSpan(0, 7), 1u, out _));
    }

    [Fact]
    public void OnlyCompleteMasksCanSkipSideEffectFreeWriteGuards()
    {
        var plan = ResourceBranchTests.ExtractWithWrites(Program(ScalarLoad(0, 0, 16, 4),
            ScalarBufferLoad(8, 4, 24), Sopc(16, "SCmpEqU32", Gen5Operand.Scalar(24), Operand(0)),
            Branch(20, "SCbranchScc1", 2), BufferLoad(24, 8), BufferStore(32, 16), EndProgram(40)), true, 12);
        Assert.Single(plan.ResourceBranchWrites);
        var reader = new Reader { Pointer = 0x3000 };
        void Check(uint target, int reads)
        {
            var snapshot = reader.Read(plan, [0x1000, 0, 0, 0, target, 0, 256, 0, 0x9000, 0, 256, 0]);
            Assert.Contains(snapshot.Buffers, b => b[0] == 0x9000);
            Assert.Equal(reads, reader.Guards);
        }
        Check(0x2000, 1);
        reader.CanSkipFullGuard = true;
        Check(0x2000, 1);
        Check(0x3000, 2);
    }
}
