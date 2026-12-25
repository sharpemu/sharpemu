// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

public sealed class SharedObjectPoolTests
{
    [Fact]
    public async Task ObjectsReturnedOnOneThreadAreRentedOnAnotherInBatches()
    {
        var pool = new SharedObjectPool<object>(capacity: 4, batch: 3);
        var returned = Enumerable.Range(0, 6).Select(_ => new object()).ToArray();
        var kept = returned.Count(pool.Return);
        var local = new Stack<object>();

        await Task.Run(() => pool.TakeBatch(local));

        Assert.Equal(4, kept);
        Assert.Equal(3, local.Count);
        Assert.Equal(1, pool.Count);
        Assert.All(local, item => Assert.Contains(item, returned.Take(4)));
    }
}
