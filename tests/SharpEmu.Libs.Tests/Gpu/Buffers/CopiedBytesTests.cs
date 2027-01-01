// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

public sealed class CopiedBytesTests
{
    // Checked against a plain picture of the memory: a read gives the bytes of one copy, and only while nothing else has written there.
    [Fact]
    public void AReadGivesWhatTheLastCopyBrought()
    {
        const int space = 0x80000;
        var random = new System.Random(28);
        var copies = new CopiedBytes();
        var (bytes, writers) = (new byte[space], new int[space]);
        var (read, served) = (new byte[CopiedBytes.MaxSize], 0);
        for (var turn = 1; turn <= 20000; turn++)
        {
            // The large ones take the bytes around the ring while old small ones still hold.
            var size = 4 << random.Next(random.Next(2) == 0 ? 15 : 7);
            var address = random.Next(space - size);
            if (random.Next(2) == 0)
            {
                size = Math.Min(size, 32);
                if (!copies.TryRead((ulong)address, read.AsSpan(0, size))) continue;
                served++;
                Assert.NotEqual(0, writers[address]);
                Assert.Equal(-1, writers.AsSpan(address, size).IndexOfAnyExcept(writers[address]));
                Assert.Equal(bytes.AsSpan(address, size), read.AsSpan(0, size));
                continue;
            }

            copies.Remove((ulong)address, (ulong)size);
            writers.AsSpan(address, size).Clear();
            if (random.Next(4) == 0) continue;
            var brought = copies.Reserve(size);
            random.NextBytes(brought);
            brought.CopyTo(bytes.AsSpan(address));
            copies.Add((ulong)address, size);
            writers.AsSpan(address, size).Fill(turn);
            Assert.True(copies.TryRead((ulong)address, read.AsSpan(0, size)));
            Assert.Equal(bytes.AsSpan(address, size), read.AsSpan(0, size));
        }

        Assert.InRange(served, 500, 20000);
    }

    [Theory]
    [InlineData(4, CopiedBytes.MaxCopies)]
    [InlineData(CopiedBytes.MaxSize, 16)]
    public void TheOldestCopiesMakeRoom(int size, int kept)
    {
        var copies = new CopiedBytes();
        var last = 3 * kept;
        for (var index = 0; index <= last; index++)
        {
            copies.Reserve(size).Fill((byte)index);
            copies.Add((ulong)(index * size), size);
        }

        var read = new byte[4];
        for (var index = 0; index <= last; index++)
        {
            Assert.Equal(index > last - kept, copies.TryRead((ulong)(index * size), read));
            if (index > last - kept) Assert.Equal((byte)index, read[3]);
        }
    }
}
