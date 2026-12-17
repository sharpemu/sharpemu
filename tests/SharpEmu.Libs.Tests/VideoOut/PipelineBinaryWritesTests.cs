// SPDX-FileCopyrightText: 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed class PipelineBinaryWritesTests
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

    [Fact]
    public void ImmediateWritesAreCompleteOnReturn()
    {
        byte[] data = [4];
        byte[]? saved = null;
        var writes = new PipelineBinaryWrites((_, bytes) => saved = bytes);
        writes.Store("a", data, defer: false);
        Assert.Same(data, saved);
        Assert.Null(writes.Find("a"));
    }
}
