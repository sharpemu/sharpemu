// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.Libs.Gpu.Pipelines;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

public sealed class BackgroundPipelineBuildsTests
{
    [Fact]
    public void BuildsStartOnceNoDrawWaitsForACompile()
    {
        var drawWaits = true;
        using var built = new BlockingCollection<int>();
        using var builds = new BackgroundPipelineBuilds<int>(1, () => Volatile.Read(ref drawWaits), built.Add);

        builds.Add(7);
        Assert.False(built.TryTake(out _, TimeSpan.FromMilliseconds(200)));

        Volatile.Write(ref drawWaits, false);
        Assert.True(built.TryTake(out var item, TimeSpan.FromSeconds(10)));
        Assert.Equal(7, item);
    }
}
