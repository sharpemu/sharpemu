// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.IO.Compression;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class ChunkedReadStreamTests
{
    // An inflated entry reads back byte for byte across its chunks, with the length, position and seeks a reader of the
    // whole snapshot uses, and no chunk is large enough for the large object heap.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(ChunkedReadStream.ChunkBytes)]
    [InlineData(ChunkedReadStream.ChunkBytes * 3 + 17)]
    public void AnInflatedEntryReadsBackWholeAndSeekable(int length)
    {
        var bytes = new byte[length];
        new System.Random(length).NextBytes(bytes);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(bytes);
        }

        using var source = new ZLibStream(new MemoryStream(compressed.ToArray()), CompressionMode.Decompress);
        using var stream = ChunkedReadStream.ReadAll(source, length, "too large");
        Assert.True(ChunkedReadStream.ChunkBytes < 85_000);
        Assert.Equal(length, stream.Length);
        var read = new byte[length + 5];
        var total = 0;
        int count;
        while ((count = stream.Read(read, total, Math.Min(7_001, read.Length - total))) > 0) total += count;
        Assert.Equal(length, total);
        Assert.Equal(bytes, read.AsSpan(0, length).ToArray());
        Assert.Equal(stream.Length, stream.Position);
        if (length > 2)
        {
            stream.Seek(-2, SeekOrigin.End);
            Assert.Equal(bytes[^2], (byte)stream.ReadByte());
            stream.Position = 1;
            Assert.Equal(bytes[1], (byte)stream.ReadByte());
        }
    }

    [Fact]
    public void AnEntryPastTheLimitIsRefused()
    {
        using var source = new MemoryStream(new byte[ChunkedReadStream.ChunkBytes + 1]);
        Assert.Equal("too large", Assert.Throws<InvalidDataException>(() =>
            ChunkedReadStream.ReadAll(source, ChunkedReadStream.ChunkBytes, "too large")).Message);
    }
}
