// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed class PipelineBinaryStorePolicyTests
{
    [Fact]
    public void PendingBytesRemainReadableAndAReplacementPublishesLast()
    {
        using var writing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var saved = new List<(string Path, byte[] Data)>();
        var writes = new PipelineBinaryWrites((path, data) =>
        {
            writing.Set();
            release.Wait();
            saved.Add((path, data));
        });
        byte[] first = [1], replacement = [2], other = [3];
        try
        {
            writes.Store("a", first, defer: true);
            Assert.True(writing.Wait(TimeSpan.FromSeconds(10)));
            Assert.Same(first, writes.Find("a"));
            writes.Store("b", other, defer: true);
            writes.Store("a", replacement, defer: false);
            Assert.Same(replacement, writes.Find("a"));
            Assert.Same(other, writes.Find("b"));
            Assert.Empty(saved);
        }
        finally
        {
            release.Set();
            writes.Finish();
        }

        Assert.Equal(new[] { ("a", first), ("a", replacement), ("b", other) }, saved);
        Assert.Null(writes.Find("a"));
        Assert.Null(writes.Find("b"));
    }

    [Theory]
    [InlineData("20", 20)]
    [InlineData("0", 0)]
    [InlineData("12.5", 12.5)]
    public void AnExplicitThresholdDisablesFastBuildStorage(string value, double expected) =>
        Assert.Equal((expected, false), PipelineBinaryStorePolicy.Parse(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-5")]
    [InlineData("abc")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1,5")]
    [InlineData(" ")]
    public void MissingOrInvalidThresholdQueuesFastBuilds(string? value) =>
        Assert.Equal((20d, true), PipelineBinaryStorePolicy.Parse(value));
}
