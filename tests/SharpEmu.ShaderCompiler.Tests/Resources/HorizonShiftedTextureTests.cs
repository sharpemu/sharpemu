// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

// Horizon Zero Dawn mesh shader 1A6BA386452A2E45: the texture descriptor is
// s6..s11,s18,s19 of an x8 load at +0 and an x2 load at +32 through a pointer, while s4/s5
// of the same x8 load are floats. The materialized T# must start at pointer + 8.
public sealed class HorizonShiftedTextureTests
{
    private const ulong UserDataPointer = 0x1000;
    private const ulong ListPointer = 0x2000;
    private const ulong BlockPointer = 0x3000;

    private static readonly uint[] Texture =
        [0x024AA4BB, 0xC3800000, 0x0003C003, 0xD0000FAC, 0x0000000E, 0x00700000, 0x11111111, 0x22222222];

    private static Gen5ShaderProgram CreateProgram(bool prologue)
    {
        var list = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        void Add(Gen5ShaderInstruction instruction) { list.Add(instruction with { Pc = pc }); pc += 8; }
        if (prologue)
        {
            // Earlier definitions of s22/s23 in a block skipped by the exec branch.
            Add(Sop1(0, "SMovB64", 126, Gen5Operand.Source(193)));
            Add(Branch(0, "SCbranchExecz", 6));
            Add(ScalarLoad(0, 12, 16, 4));
            Add(ScalarLoad(0, 18, 8, 8));
            Add(MoveScalarRegister(0, 22, 15));
            Add(ScalarLoad(0, 18, 23, 1, immediateOffset: 32));
        }
        Add(ScalarLoad(0, 0, 10, 2, immediateOffset: 8));
        Add(ScalarLoad(0, 10, 20, 4));
        Add(ScalarLoad(0, 22, 4, 8));
        Add(ScalarLoad(0, 22, 18, 2, immediateOffset: 32));
        Add(Sop1(0, "SMovB64", 12, Gen5Operand.Scalar(6)));
        Add(Sop1(0, "SMovB64", 14, Gen5Operand.Scalar(8)));
        Add(Sop1(0, "SMovB64", 16, Gen5Operand.Scalar(10)));
        Add(Vop2(0, "VSubrevF32", 31, Gen5Operand.Scalar(4), Gen5Operand.Vector(8)));
        Add(Vop2(0, "VSubrevF32", 38, Gen5Operand.Scalar(5), Gen5Operand.Vector(9)));
        Add(Image(0, "ImageLoad", 12, dmask: 15, vectorAddress: 31));
        Add(EndProgram(0));
        return Program([.. list]);
    }

    private static bool Read(ulong address, out uint word)
    {
        word = 0;
        switch (address)
        {
            case UserDataPointer + 8: word = (uint)ListPointer; return true;
            case UserDataPointer + 12: word = 0; return true;
            case ListPointer + 8: word = (uint)BlockPointer; return true;
            case ListPointer + 12: word = 0; return true;
            case ListPointer: case ListPointer + 4: word = 0x1234; return true;
            case BlockPointer: word = 0x41369BA6; return true;
            case BlockPointer + 4: word = 0x4140B24A; return true;
        }
        if (address >= BlockPointer + 8 && address < BlockPointer + 40 && (address & 3) == 0)
        {
            word = Texture[(int)((address - BlockPointer - 8) / 4)];
            return true;
        }
        return false;
    }

    private static bool ReadResident(ulong address, Span<byte> destination, bool clean)
    {
        for (var offset = 0; offset < destination.Length; offset += 4)
        {
            if (!Read(address + (ulong)offset, out var word)) return false;
            BitConverter.TryWriteBytes(destination[offset..], word);
        }

        return true;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TextureStartsAfterTheLeadingFloatsOfItsBlock(bool prologue, bool fast)
    {
        var plan = ShaderResourcePlan.Extract(CreateProgram(prologue), ShaderStage.Compute, Hash, 0, 2);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        var inputs = new ResourceRuntimeInputs
        {
            UserData = [(uint)UserDataPointer, 0], ReadMemory = Read, ReadCleanMemory = Read, ReadResidentMemory = ReadResident,
        };
        if (fast)
        {
            Assert.True(ResourceMaterializer.CanMaterializeFast(plan));
            Assert.True(ResourceMaterializer.MaterializeFast(plan, inputs, ref snapshot, ref specialization, out _));
        }
        else
        {
            Assert.True(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization));
        }

        Assert.Equal(Texture, Assert.Single(snapshot.Images));
    }
}
