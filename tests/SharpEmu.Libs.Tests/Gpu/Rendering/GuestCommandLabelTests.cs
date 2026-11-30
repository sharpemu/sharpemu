// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

public sealed class GuestCommandLabelTests
{
    private static string Text(in CommandLabel label)
    {
        Span<byte> buffer = stackalloc byte[CommandLabel.MaximumBytes];
        var bytes = label.Format(buffer);
        Assert.Equal(0, bytes[^1]);
        return Encoding.UTF8.GetString(bytes[..^1]);
    }

    private static uint[] Words(string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        var words = new uint[(bytes.Length + 4) / 4];
        Buffer.BlockCopy(bytes, 0, words, 0, bytes.Length);
        return words;
    }

    [Fact]
    public void ALabelNamesTheGuestShadersItsCommandRuns()
    {
        Assert.Equal("draw vs=0x1111222233334444 ps=0x5555666677778888 #12884 sub 812",
            Text(new CommandLabel(CommandLabelKind.Draw, 0x1111222233334444, 0x5555666677778888, 12884, 812)));
        Assert.Equal("draw vs=0x0000000000000001 #2 sub 3", Text(new CommandLabel(CommandLabelKind.Draw, 1, 0, 2, 3)));
        Assert.Equal("dispatch cs=0x9999AAAABBBBCCCC #7 sub 9", Text(new CommandLabel(CommandLabelKind.Dispatch, 0x9999AAAABBBBCCCC, 0, 7, 9)));
        Assert.Equal("clear #5 sub 6", Text(new CommandLabel(CommandLabelKind.Clear, 0, 0, 5, 6)));
        Assert.Equal("depth copy #5 sub 6", Text(new CommandLabel(CommandLabelKind.DepthCopy, 0, 0, 5, 6)));
    }

    [Fact]
    public void TheLongestLabelFits()
    {
        var text = Text(new CommandLabel(CommandLabelKind.Draw, ulong.MaxValue, ulong.MaxValue, long.MinValue, ulong.MaxValue));

        Assert.Equal($"draw vs=0xFFFFFFFFFFFFFFFF ps=0xFFFFFFFFFFFFFFFF #{long.MinValue} sub {ulong.MaxValue}", text);
    }

    [Fact]
    public void TheCommonAncestorIsTheInnermostSharedScope()
    {
        var frame = GuestMarkerScope.Create(null, Words("Frame"));
        var shadows = GuestMarkerScope.Create(frame, Words("Shadows"));
        var cascade = GuestMarkerScope.Create(shadows, Words("Cascade"));
        var lighting = GuestMarkerScope.Create(frame, Words("Lighting"));

        Assert.Same(frame, GuestMarkerScope.CommonAncestor(cascade, lighting));
        Assert.Same(shadows, GuestMarkerScope.CommonAncestor(shadows, cascade));
        Assert.Same(cascade, GuestMarkerScope.CommonAncestor(cascade, cascade));
        Assert.Null(GuestMarkerScope.CommonAncestor(cascade, null));
        Assert.Null(GuestMarkerScope.CommonAncestor(cascade, GuestMarkerScope.Create(null, Words("Frame"))));
        Assert.Equal("Frame/Shadows/Cascade", cascade.ToString());
        Assert.Equal(3, cascade.Depth);
    }

    // Vulkan takes a label as terminated UTF-8; the guest's marker bytes are neither checked nor bounded.
    [Theory]
    [InlineData(new byte[] { (byte)'A', 0xFF, 0xC3, (byte)'B' }, "A\uFFFD\uFFFDB")]
    [InlineData(new byte[] { 0xC3, 0xBC, 0xE2, 0x82 }, "\u00FC\uFFFD")]
    public void ALabelIsValidUtf8WhenTheGuestBytesAreNot(byte[] bytes, string name)
    {
        var words = new uint[bytes.Length / 4 + 1];
        Buffer.BlockCopy(bytes, 0, words, 0, bytes.Length);

        var scope = GuestMarkerScope.Create(null, words);

        Assert.Equal(name, scope.Name);
        Assert.Equal([.. Encoding.UTF8.GetBytes(name), (byte)0], scope.Label);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("\u20AC")]
    public void ALongNameIsCutToAValidLabel(string unit)
    {
        var scope = GuestMarkerScope.Create(null, Words(string.Concat(Enumerable.Repeat(unit, 5000))));

        Assert.True(Encoding.UTF8.GetByteCount(scope.Name) <= GuestMarkerScope.MaximumNameBytes + 2);
        Assert.Equal(0, scope.Label[^1]);
        Assert.Equal(scope.Name, new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(scope.Label.AsSpan(0, scope.Label.Length - 1)));
    }

    [Fact]
    public void PushesPastTheDepthLimitArePoppedWithoutLosingTheKeptScopes()
    {
        var stack = new GuestMarkerStack();
        for (var index = 0; index < GuestMarkerStack.MaximumDepth + 5; index++)
        {
            stack.Push(Words($"level {index}"));
        }

        Assert.Equal(GuestMarkerStack.MaximumDepth, stack.Current!.Depth);
        for (var index = 0; index < 5; index++)
        {
            Assert.True(stack.Pop());
        }

        Assert.Equal($"level {GuestMarkerStack.MaximumDepth - 1}", stack.Current!.Name);
        for (var index = 0; index < GuestMarkerStack.MaximumDepth; index++)
        {
            Assert.True(stack.Pop());
        }

        Assert.Null(stack.Current);
        Assert.False(stack.Pop());
    }

    // The census names a push past the limit by its own text, not by the deepest kept scope.
    [Fact]
    public void APushPastTheDepthLimitSaysItWasNotKept()
    {
        var stack = new GuestMarkerStack();
        for (var index = 0; index < GuestMarkerStack.MaximumDepth; index++)
        {
            Assert.True(stack.Push(Words($"level {index}")));
        }

        Assert.False(stack.Push(Words("too deep")));
        Assert.Equal($"level {GuestMarkerStack.MaximumDepth - 1}", stack.Current!.Name);
        Assert.Equal("too deep", GuestMarkerScope.NameOf(Words("too deep")));
    }

    [Fact]
    public void TheMarkerCensusKeepsABoundedNumberOfNames()
    {
        for (var index = 0; index < GuestMarkerCensus.MaximumNames + 100; index++)
        {
            GuestMarkerCensus.Note(GuestMarkerCensus.Event.Set, 0, $"census bound test {index}");
        }

        Assert.Equal(GuestMarkerCensus.MaximumNames, GuestMarkerCensus.DistinctNames);
        Assert.True(GuestMarkerCensus.UntrackedNames >= 100);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("0", false)]
    [InlineData("true", false)]
    [InlineData("1", true)]
    public void GuestCommandLabelsRequireExplicitDebugLabelsSwitch(string? value, bool expected)
    {
        Assert.Equal(expected, GuestCommandLabels.IsEnabled(value));
    }
}
