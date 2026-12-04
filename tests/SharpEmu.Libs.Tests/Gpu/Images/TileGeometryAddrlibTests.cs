// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// Texture layouts against AMD's address library (addrlib, Navi 21 settings, no pipe-bank XOR): its surface size, its
// first mip in the tail (the mip count when there is none) and an FNV-1a hash of the byte address of every element, mips
// in order, then slices, rows and columns, 8 little-endian bytes each. The expected values are addrlib's outputs. The
// addresses come from the upload path: the transfer layout's copies and tile transfers, and the block offsets the GPU
// tiler applies to them (GpuTilerTests checks the tiler against the same rule).
public sealed class TileGeometryAddrlibTests
{
    public static TheoryData<GuestTileMode, bool, uint, uint, uint, uint, uint, ulong, uint, ulong> Layouts => new()
    {
        // mode, volume, element bytes, width, height, depth or layers, mips, size, first tail mip, hash
        { GuestTileMode.Standard256B, false, 1, 83, 31, 1, 6, 5120, 6, 0x435E9CAD96FFDD81 },
        { GuestTileMode.Standard4KB, false, 8, 250, 175, 1, 8, 495616, 4, 0x1E8772404DCDC56E },
        { GuestTileMode.Standard4KB, false, 16, 70, 70, 3, 4, 479232, 4, 0xF9486D1D511CD75C },
        { GuestTileMode.Standard64KB, false, 2, 40, 9, 1, 3, 65536, 0, 0xF7A37FE641C2D565 },
        { GuestTileMode.Standard64KB, false, 4, 100, 60, 6, 7, 786432, 1, 0xE6B750A0B65E09A3 },
        { GuestTileMode.Standard64KB, false, 8, 65, 33, 1, 7, 131072, 1, 0xDF0A7DDB9B9341EE },
        { GuestTileMode.Linear, false, 4, 30, 20, 1, 5, 10240, 5, 0x819A9C1281E640F2 },
        { GuestTileMode.Linear, false, 2, 17, 9, 3, 5, 15360, 5, 0xBF1A74F17803DF62 },
        { GuestTileMode.Linear, false, 4, 1000, 1, 1, 10, 9216, 10, 0xD37EF9ACA5DECAB4 },
        { GuestTileMode.Standard4KB, true, 4, 64, 32, 16, 7, 188416, 3, 0xF06BD42A718390E6 },
        { GuestTileMode.Standard4KB, true, 4, 4, 4, 16, 5, 8192, 0, 0xBF87001BAD72D375 },
        { GuestTileMode.Standard4KB, true, 1, 1, 1, 17, 2, 8192, 0, 0xCDF44EE333E5E03D },
        { GuestTileMode.Standard64KB, true, 4, 16, 16, 64, 4, 262144, 0, 0x5D1AA7AFC371E8E5 },
        { GuestTileMode.Standard64KB, true, 1, 8, 8, 128, 4, 262144, 0, 0x8FECF01065426225 },
        { GuestTileMode.Standard64KB, true, 16, 33, 17, 40, 6, 1966080, 3, 0xEC9CFD44B89C2FD5 },
        { GuestTileMode.Linear, true, 4, 9, 7, 5, 3, 16640, 3, 0x6D5B351D4A3D7B5A },
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public void LayoutsMatchAddrlib(GuestTileMode tile, bool volume, uint elementBytes, uint width, uint height, uint depth,
        uint levels, ulong size, uint firstTailLevel, ulong hash)
    {
        var surface = Surface.Create(tile, volume, elementBytes, width, height, depth, levels);
        ulong value = 0xCBF29CE484222325;
        for (uint level = 0; level < levels; level++)
        {
            var (mipWidth, mipHeight) = surface.Extent(level);
            var slices = volume ? Math.Max(depth >> (int)level, 1) : depth;
            for (uint z = 0; z < slices; z++)
            {
                for (uint y = 0; y < mipHeight; y++)
                {
                    for (uint x = 0; x < mipWidth; x++)
                    {
                        var address = surface.Address(level, x, y, z);
                        for (var shift = 0; shift < 64; shift += 8)
                        {
                            value = (value ^ ((address >> shift) & 0xFF)) * 0x100000001B3;
                        }
                    }
                }
            }
        }

        Assert.Equal((size, firstTailLevel, hash), (surface.Size, surface.FirstTailLevel, value));
    }

    // A 16x16x64 volume of 4-byte elements in 64 KiB blocks of 32x32x16 keeps its whole chain in the tail, and each
    // 16-slice slab has its own tail block holding that slab's slices of every mip: mip 1's 32 slices span two slabs.
    // Addresses from addrlib.
    [Theory]
    [InlineData(0u, 0u, 0u, 0u, 32768UL)]
    [InlineData(0u, 0u, 0u, 15u, 42128UL)]
    [InlineData(0u, 0u, 0u, 16u, 65536UL + 32768)]
    [InlineData(0u, 15u, 15u, 63u, 3 * 65536UL + 49148)]
    [InlineData(1u, 0u, 0u, 0u, 16384UL)]
    [InlineData(1u, 0u, 0u, 16u, 65536UL + 16384)]
    [InlineData(1u, 0u, 0u, 31u, 65536UL + 25744)]
    [InlineData(2u, 0u, 0u, 0u, 4096UL)]
    [InlineData(3u, 1u, 1u, 7u, 3740UL)]
    public void DeepVolumesKeepTheirChainInEachSlabsTail(uint level, uint x, uint y, uint z, ulong address)
    {
        var surface = Surface.Create(GuestTileMode.Standard64KB, true, 4, 16, 16, 64, 4);
        Assert.Equal((0u, 4 * 65536UL), (surface.FirstTailLevel, surface.Size));
        Assert.Equal(address, surface.Address(level, x, y, z));
    }

    private sealed class Surface
    {
        private TextureTransferLayout _layout = null!;
        private List<Silk.NET.Vulkan.BufferImageCopy> _regions = null!;
        private readonly Dictionary<(uint Level, uint Slice), TileTransfer> _transfers = [];
        private readonly Dictionary<(uint Level, uint Slice), int> _regionIndex = [];
        private bool _volume;
        private uint _width;
        private uint _height;

        public ulong Size { get; private set; }

        public uint FirstTailLevel { get; private set; }

        public static Surface Create(GuestTileMode tile, bool volume, uint elementBytes, uint width, uint height, uint depth, uint levels)
        {
            var format = elementBytes switch
            {
                1 => GuestPixelFormat.Bits8UNorm,
                2 => GuestPixelFormat.Bits16UNorm,
                4 => GuestPixelFormat.Bits8_8_8_8UNorm,
                8 => GuestPixelFormat.Bits32_32UInt,
                16 => GuestPixelFormat.Bits32_32_32_32UInt,
                _ => throw new ArgumentOutOfRangeException(nameof(elementBytes)),
            };
            var surface = new Surface { _volume = volume, _width = width, _height = height };
            surface.Size = TileGeometry.TextureTotalSize(format, width, height, depth, levels, tile, volume).Size;
            surface._layout = TextureTransferLayout.Compute(format, width, height, levels, depth, tile, surface.Size,
                allowDepthTile: false, volume, "addrlib test");
            surface._regions = surface._layout.BuildCopies();
            var linear = tile == GuestTileMode.Linear;
            surface.FirstTailLevel = linear ? levels : surface._layout.Surface.FirstTailLevel;
            var index = 0;
            for (uint level = 0; level < levels; level++)
            {
                var slices = volume ? Math.Max(depth >> (int)level, 1) : depth;
                for (uint slice = 0; slice < slices; slice++)
                {
                    surface._regionIndex[(level, slice)] = index++;
                }
            }

            if (!linear)
            {
                Assert.True(surface._layout.TryBuildTileTransfers(surface.Size, surface._regions, levels, out var transfers));
                var block = surface._layout.Surface.Texture.Block;
                var next = 0;
                for (uint level = 0; level < levels; level++)
                {
                    var slices = volume ? Math.Max(depth >> (int)level, 1) : depth;
                    var step = volume ? block.BlockDepth : 1;
                    for (uint slice = 0; slice < slices; slice += step)
                    {
                        surface._transfers[(level, slice / step)] = transfers[next++];
                    }
                }

                Assert.Equal(transfers.Count, next);
            }

            return surface;
        }

        public (uint Width, uint Height) Extent(uint level) =>
            (Math.Max(_width >> (int)level, 1), Math.Max(_height >> (int)level, 1));

        public ulong Address(uint level, uint x, uint y, uint z)
        {
            var element = _layout.Element;
            if (_layout.Surface.Description.TileMode == GuestTileMode.Linear)
            {
                var region = _regions[_regionIndex[(level, z)]];
                var rowLength = region.BufferRowLength / element.TexelWidth;
                return region.BufferOffset + ((ulong)y * rowLength + x) * element.Bytes;
            }

            var block = _layout.Surface.Texture.Block;
            var slab = _volume ? z / block.BlockDepth : z;
            var inner = _volume ? z % block.BlockDepth : 0;
            var transfer = _transfers[(level, slab)];
            if (transfer.Tail)
            {
                Assert.True(TileGeometry.TryGetBlockOffset(block, x + transfer.TailX, y + transfer.TailY, inner, out var tailOffset));
                Assert.True(TileGeometry.TryGetBlockXor(block, 0, 0, out var tailXor));
                return transfer.TiledOffset + (tailOffset ^ tailXor);
            }

            var blockX = x / block.BlockWidth;
            var blockY = y / block.BlockHeight;
            var columns = transfer.TiledWidth / block.BlockWidth;
            Assert.True(TileGeometry.TryGetBlockOffset(block, x % block.BlockWidth, y % block.BlockHeight, inner, out var offset));
            Assert.True(TileGeometry.TryGetBlockXor(block, blockX, blockY, out var xor));
            return transfer.TiledOffset + ((ulong)blockY * columns + blockX) * block.BlockSize + (offset ^ xor);
        }
    }
}
