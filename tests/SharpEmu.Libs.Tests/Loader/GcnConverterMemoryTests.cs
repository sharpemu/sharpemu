// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.GnmMode.Shaders;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

[Collection(SchedulingStateCollection.Name)]
public sealed class GcnConverterMemoryTests
{
    private const ulong Shadows = 0x10_0000_0000;

    private sealed class MappedMemory : ICpuMemory
    {
        public bool TryRead(ulong address, Span<byte> destination)
        {
            destination.Clear();
            return true;
        }

        public bool TryWrite(ulong address, ReadOnlySpan<byte> data) => true;

        public bool CanRead(ulong address, ulong size) => true;
    }

    private sealed class StoredMemory(ulong source, int sourceBytes) : ICpuMemory
    {
        public byte[] Source { get; } = new byte[sourceBytes];

        public Dictionary<ulong, byte[]> Written { get; } = [];

        public bool TryRead(ulong address, Span<byte> destination)
        {
            if (address < source || address - source + (ulong)destination.Length > (ulong)Source.Length) return false;
            Source.AsSpan((int)(address - source), destination.Length).CopyTo(destination);
            return true;
        }

        public bool TryWrite(ulong address, ReadOnlySpan<byte> data)
        {
            Written[address] = data.ToArray();
            return true;
        }

        public bool CanRead(ulong address, ulong size) => address >= source && address - source + size <= (ulong)Source.Length;
    }

    private static uint[] Translate(GcnShaderFrontend frontend, params uint[] words) =>
        frontend.NormalizeImageForResolution(words, ShaderStage.Pixel, 0xB1, "test-converter-memory", allowPreparation: true);

    private static ulong AddressOf(uint[] words) => new TextureDescriptorWords(words).BaseAddress;

    [Theory]
    [InlineData(1UL, 0x4000UL)]
    [InlineData(0x4001UL, 0x8000UL)]
    [InlineData(0x10000UL, 0x10000UL)]
    [InlineData(0x10001UL, 0x20000UL)]
    public void SizesAreWholePagesOfTheirKind(ulong bytes, ulong size) => Assert.Equal(size, GcnShadowMemory.SizeOf(bytes));

    [Fact]
    public void ReturnedRangesJoinTheirNeighboursAndTheTightestOneIsTaken()
    {
        var next = Shadows;
        var memory = new GcnShadowMemory(size => (next += size) - size, 0x100000);
        ulong[] sizes = [0x40000, 0x40000, 0x40000, 0x20000, 0x20000];
        var taken = sizes.Select(size =>
        {
            Assert.True(memory.TryTake(size, out var address));
            return address;
        }).ToArray();
        Assert.False(memory.TryTake(0x4000, out _));

        memory.Return(taken[0], sizes[0]);
        memory.Return(taken[3], sizes[3]);
        Assert.True(memory.TryTake(0x20000, out var tightest));
        Assert.Equal(taken[3], tightest);
        Assert.Equal(sizes[2], memory.Return(taken[2], sizes[2]));
        Assert.Equal(0xC0000UL, memory.Return(taken[1], sizes[1]));

        Assert.True(memory.TryTake(0x4000, out var split));
        Assert.True(memory.TryTake(0xBC000, out var rest));
        Assert.Equal((taken[0], taken[0] + 0x4000), (split, rest));
        Assert.False(memory.TryTake(0x4000, out _));
    }

    [Fact]
    public void TexturesLeftUnusedGiveTheirMemoryToNewOnes()
    {
        const uint side = 4096;
        const ulong bytes = side * side * 4;
        var next = Shadows;
        var frontend = new GcnShaderFrontend(new MappedMemory(), size =>
        {
            Assert.Equal(bytes, size);
            return (next += size) - size;
        });
        uint[] Texture(uint index) => Translate(frontend, (index + 1) << 20, (4u << 20) | (7u << 26), (side - 1) | ((side - 1) << 14),
            (9u << 28) | (13u << 20) | 0xFAC, (side - 1) << 13, 0, 0, 0);
        var textures = Enumerable.Range(0, 32).Select(index => Texture((uint)index)).ToArray();
        Assert.Equal(32, textures.Select(AddressOf).Distinct().Count());
        Assert.Equal(new uint[8], Texture(32));

        for (var frame = 0; frame < 40; frame++)
        {
            GcnSampledImageDetiler.AdvanceEpoch();
            for (var index = 1; index < 32; index++)
                Assert.Equal(textures[index], Texture((uint)index));
        }

        var version = GcnImageDescriptor.NormalizationVersion;
        var replacement = Texture(32);
        Assert.Equal(AddressOf(textures[0]), AddressOf(replacement));
        Assert.True(GcnImageDescriptor.NormalizationVersion > version);
        Assert.Equal(textures[1], Texture(1));
        Assert.Equal(new uint[8], Texture(0));
    }

    [Fact]
    public void ANewViewTakesTheMemoryOfTheTexturesTheLastOneLeft()
    {
        const uint side = 4096;
        const ulong bytes = side * side * 4;
        var next = Shadows;
        var frontend = new GcnShaderFrontend(new MappedMemory(), _ => (next += bytes) - bytes);
        uint[] Texture(uint index) => Translate(frontend, (index + 1) << 20, (4u << 20) | (7u << 26), (side - 1) | ((side - 1) << 14),
            (9u << 28) | (13u << 20) | 0xFAC, (side - 1) << 13, 0, 0, 0);
        for (var index = 0u; index < 32; index++)
            Assert.NotEqual(new uint[8], Texture(index));
        Assert.Equal(new uint[8], Texture(32));

        var version = GcnImageDescriptor.NormalizationVersion;
        for (var frame = 0; frame < 7; frame++)
        {
            GcnSampledImageDetiler.AdvanceEpoch();
            for (var index = 16u; index < 32; index++)
                Assert.NotEqual(new uint[8], Texture(index));
        }

        Assert.True(GcnImageDescriptor.NormalizationVersion > version);
        var kept = Enumerable.Range(16, 16).Select(index => AddressOf(Texture((uint)index))).ToHashSet();
        var added = Enumerable.Range(32, 16).Select(index => AddressOf(Texture((uint)index))).ToHashSet();
        Assert.Equal(16, added.Count);
        Assert.DoesNotContain(0ul, added);
        Assert.Empty(added.Intersect(kept));
        Assert.Equal(new uint[8], Texture(48));
    }

    [Fact]
    public void ARefusedTextureIsTranslatedAgainLater()
    {
        var allowed = false;
        var frontend = new GcnShaderFrontend(new MappedMemory(), _ => allowed ? Shadows : null);
        uint[] Texture() => Translate(frontend, 0x100000, (4u << 20) | (7u << 26), 63 | (63 << 14), (9u << 28) | (13u << 20) | 0xFAC, 63 << 13, 0, 0, 0);
        Assert.Equal(new uint[8], Texture());
        var version = GcnImageDescriptor.NormalizationVersion;
        for (var frame = 0; frame < 40; frame++)
            GcnSampledImageDetiler.AdvanceEpoch();
        Assert.True(GcnImageDescriptor.NormalizationVersion > version);
        allowed = true;
        Assert.Equal(Shadows, AddressOf(Texture()));
    }

    [Fact]
    public void AWriteToOneLayerConvertsOnlyThePartThatHoldsIt()
    {
        const ulong source = 0x100000;
        const uint side = 512, layers = 8, layerBytes = side * side * 4;
        var memory = new StoredMemory(source, (int)(layerBytes * layers));
        new System.Random(3).NextBytes(memory.Source);
        uint[] Words(GcnShaderFrontend frontend) => Translate(frontend, (uint)(source >> 8), 10u << 20, (side - 1) | ((side - 1) << 14),
            (13u << 28) | (13u << 20) | 0xFAC, ((side - 1) << 13) | (layers - 1), (layers - 1) << 13, 0, 0);
        var frontend = new GcnShaderFrontend(memory, _ => Shadows);
        var texture = Words(frontend);
        Assert.True(frontend.PrepareTexture(texture));
        Assert.Equal((int)layers, memory.Written.Count);

        memory.Written.Clear();
        memory.Source[5 * layerBytes] ^= 0xFF;
        GcnSampledImageDetiler.AdvanceEpoch();
        Assert.True(frontend.PrepareTexture(texture));
        Assert.Equal(Shadows + 5 * layerBytes, Assert.Single(memory.Written).Key);
        Assert.Equal(memory.Source[5 * layerBytes], memory.Written[Shadows + 5 * layerBytes][0]);

        memory.Written.Clear();
        GcnSampledImageDetiler.AdvanceEpoch();
        Assert.True(frontend.PrepareTexture(texture));
        Assert.Empty(memory.Written);
    }

    [Fact]
    public void ALayeredTextureOfMoreThan64MegabytesIsConverted()
    {
        var requested = 0UL;
        var frontend = new GcnShaderFrontend(new MappedMemory(), size =>
        {
            requested = size;
            return Shadows;
        });
        var words = Translate(frontend, 0x100000, 37u << 20, 1023 | (1023 << 14),
            (13u << 28) | (1u << 25) | (13u << 20) | (10u << 16) | 0xFAC, (1023u << 13) | 63, 63u << 13, 0, 0);
        Assert.Equal(Shadows, AddressOf(words));
        Assert.Equal(10u, new TextureDescriptorWords(words).MaxMip);
        Assert.True(requested > 64UL << 20);
    }
}
