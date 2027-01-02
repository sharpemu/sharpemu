// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.ShaderCompiler;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

public sealed class GcnWordCopyTests
{
    private const ulong Address = 0x100000000;

    private static readonly uint[] RepeatingCopy =
    [
        0xBEEB03FF, 0x00000020, 0xBEFC03FF, 0x50784801, 0xBF960000, 0x936AC00C, 0xC2060900, 0x4A04006A, 0xBF8C007F, 0x7DA8040C,
        0xBF88002D, 0xC2050901, 0xBF8C007F, 0x7E000C0A, 0x7E005700, 0x100000FF, 0x4F800000, 0x7E060F00, 0xD2EC6A00, 0x0202060A,
        0xD10A0008, 0x00020280, 0x4C020080, 0xD2000000, 0x00220101, 0xD2D40001, 0x00020700, 0x4C000303, 0x4A020303, 0xD2000000,
        0x00220101, 0xD2D40000, 0x00020500, 0xD2D20001, 0x0002000A, 0x4C060302, 0x7D86060A, 0xD18C0008, 0x00020302, 0x87EA6A08,
        0x50000080, 0xD2506A00, 0x002200C1, 0xBF010A80, 0x85EA807E, 0x000000C1, 0xD2D60000, 0x0002000A, 0x4C000102, 0xE0002000,
        0x80000000, 0xD1A80000, 0x00020406, 0xBF8C0F70, 0xE0102000, 0x80010002, 0xBF810000,
    ];

    [Fact]
    public void ARepeatingWordCopyIsRecognized()
    {
        var copy = GcnWordCopy.Detect(Decode(RepeatingCopy));

        Assert.NotNull(copy);
        static FillWord User(uint register) => new(FillWordSource.UserData, register, 0, 0);
        Assert.Equal(12u, copy.GroupScalarRegister);
        Assert.Equal(new FillWord(FillWordSource.BufferResource, 8, 0, 0), copy.Count);
        Assert.Equal(new FillWord(FillWordSource.BufferResource, 8, 0, 4), copy.Modulus);
        Assert.Equal([User(0), User(1), User(2), User(3)], copy.Source);
        Assert.Equal([User(4), User(5), User(6), User(7)], copy.Destination);
    }

    [Theory]
    [InlineData(0x80010002u, 0x80010000u)]
    [InlineData(0x80000000u, 0x80000002u)]
    [InlineData(0x00020406u, 0x00020402u)]
    [InlineData(0x936AC00Cu, 0x936AA00Cu)]
    [InlineData(0xBF88002Du, 0xBF88002Bu)]
    [InlineData(0xC2050901u, 0xC2050501u)]
    [InlineData(0x4C000102u, 0x4C000103u)]
    [InlineData(0xE0102000u, 0xE0102004u)]
    [InlineData(0xBF010A80u, 0xBF010B80u)]
    public void AnotherIndexBoundOrSourceIsNotACopy(uint original, uint replacement)
    {
        var words = RepeatingCopy.ToArray();
        words[Array.IndexOf(words, original)] = replacement;
        Assert.Null(GcnWordCopy.Detect(Decode(words)));
    }

    [Fact]
    public void AStoreMoreIsNotACopy()
    {
        uint[] words = [.. RepeatingCopy[..^1], 0xE0102000, 0x80010000, 0xBF810000];
        Assert.Null(GcnWordCopy.Detect(Decode(words)));
    }

    private static readonly uint[] MaskedCopy =
    [
        0xBEEB03FF, 0x0000000E, 0xBEFC03FF, 0xBF4600A0, 0xBF960000, 0x936AC00C, 0xC2060900, 0x4A00006A, 0xBF8C007F, 0x7DA8000C,
        0xBF88000A, 0xC2040901, 0xBF8C007F, 0x36020008, 0xE0002000, 0x80000101, 0xD1A80000, 0x00020006, 0xBF8C0F70, 0xE0102000,
        0x80010100, 0xBF810000,
    ];

    [Fact]
    public void ACopyThatMasksItsIndexIsRecognized()
    {
        var copy = GcnWordCopy.Detect(Decode(MaskedCopy));

        Assert.NotNull(copy);
        static FillWord User(uint register) => new(FillWordSource.UserData, register, 0, 0);
        Assert.True(copy.ModulusIsMask);
        Assert.Equal(12u, copy.GroupScalarRegister);
        Assert.Equal(new FillWord(FillWordSource.BufferResource, 8, 0, 0), copy.Count);
        Assert.Equal(new FillWord(FillWordSource.BufferResource, 8, 0, 4), copy.Modulus);
        Assert.Equal([User(0), User(1), User(2), User(3)], copy.Source);
        Assert.Equal([User(4), User(5), User(6), User(7)], copy.Destination);
        Assert.False(GcnWordCopy.Detect(Decode(RepeatingCopy))!.ModulusIsMask);
    }

    [Theory]
    [InlineData(0x80000101u, 0x80000100u)]
    [InlineData(0x80010100u, 0x80010101u)]
    [InlineData(0x36020008u, 0x3602000Cu)]
    [InlineData(0x36020008u, 0x38020008u)]
    [InlineData(0x00020006u, 0x00020002u)]
    [InlineData(0x936AC00Cu, 0x936AA00Cu)]
    [InlineData(0xBF88000Au, 0xBF880008u)]
    [InlineData(0xC2040901u, 0xC2040501u)]
    [InlineData(0xE0102000u, 0xE0102004u)]
    public void AnotherMaskBoundOrSourceIsNotACopy(uint original, uint replacement)
    {
        var words = MaskedCopy.ToArray();
        words[Array.IndexOf(words, original)] = replacement;
        Assert.Null(GcnWordCopy.Detect(Decode(words)));
    }

    private static Gen5ShaderProgram Decode(uint[] words)
    {
        var memory = new FakeCpuMemory(Address, 0x1000);
        Assert.True(memory.TryWrite(Address, MemoryMarshal.AsBytes(words.AsSpan())));
        Assert.True(GcnShaderDecoder.TryDecode(memory, Address, (uint)words.Length * sizeof(uint), out var program, out var error), error);
        return program;
    }
}
