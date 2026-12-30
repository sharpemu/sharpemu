// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

public sealed class ReadBackSetTests
{
    [Fact]
    public void ByteQueriesAndWholePagesMatchTheRangeTree()
    {
        const ulong page = TrackerLayout.PageBytes;
        const ulong window = 512 * 1024;
        const ulong start = TrackerLayout.SpaceBytes - TrackerLayout.BlockBytes - window;
        var tree = new AvlSpanSet();
        var pages = new ReadBackSet();
        var random = new System.Random(275);
        (ulong, ulong) Range()
        {
            var unit = random.Next(3) switch { 0 => page, 1 => 64UL, _ => 1UL };
            var address = start + (ulong)random.Next((int)(2 * window)) / unit * unit;
            var size = (ulong)random.Next(1, 17) * unit;
            return (address, size);
        }

        for (var i = 0; i < 20000; i++)
        {
            var (address, size) = Range();
            if (random.Next(2) == 0)
            {
                tree.Add(address, size);
                pages.Add(address, size);
            }
            else
            {
                tree.Remove(address, size);
                pages.Remove(address, size);
            }

            Check(address, size);
            Check(address, 1);
            Check(address + size - 1, 2);
            (address, size) = Range();
            Check(address, size);
            if (i % 100 != 0) continue;
            var at = address & ~(window - 1);
            var mask = pages.FullPages(at, window);
            for (var p = at; p < at + window; p += page)
                Assert.Equal(tree.Contains(p, page), mask.Get((int)(p % TrackerLayout.BlockBytes / page)));
        }

        void Check(ulong address, ulong size)
        {
            Assert.Equal(tree.Contains(address, size), pages.Contains(address, size));
            Assert.Equal(tree.Overlaps(address, size), pages.Overlaps(address, size));
        }
    }
}
