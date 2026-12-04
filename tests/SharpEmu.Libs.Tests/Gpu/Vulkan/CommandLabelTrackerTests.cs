// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// Every command buffer's labels stay balanced, whichever buffers a guest marker scope spans.
public sealed class CommandLabelTrackerTests
{
    private sealed class Commands : IDebugLabelCommands
    {
        public List<string> Calls { get; } = new();

        public void Begin(nint commandBuffer, ReadOnlySpan<byte> label, LabelColor color) => Calls.Add($"{commandBuffer} begin {Text(label)}");

        public void Insert(nint commandBuffer, ReadOnlySpan<byte> label, LabelColor color) => Calls.Add($"{commandBuffer} insert {Text(label)}");

        public void End(nint commandBuffer) => Calls.Add($"{commandBuffer} end");

        private static string Text(ReadOnlySpan<byte> label)
        {
            Assert.Equal(0, label[^1]);
            return Encoding.UTF8.GetString(label[..^1]);
        }
    }

    private static GuestMarkerScope Scope(GuestMarkerScope? parent, string name, bool instant = false)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        var words = new uint[(bytes.Length + 4) / 4];
        Buffer.BlockCopy(bytes, 0, words, 0, bytes.Length);
        return GuestMarkerScope.Create(parent, words, instant);
    }

    private static void Command(CommandLabelTracker tracker, nint buffer, GuestMarkerScope? scope, string name)
    {
        tracker.Begin(buffer, scope, Encoding.UTF8.GetBytes(name + "\0"));
        tracker.End(buffer);
    }

    // Each buffer must end every label it began, in stack order.
    private static void AssertBalanced(IEnumerable<string> calls)
    {
        var depths = new Dictionary<string, int>();
        foreach (var call in calls)
        {
            var parts = call.Split(' ', 3);
            depths.TryGetValue(parts[0], out var depth);
            depth += parts[1] switch { "begin" => 1, "end" => -1, _ => 0 };
            Assert.True(depth >= 0, $"An end without a begin: {call}");
            depths[parts[0]] = depth;
        }

        Assert.All(depths.Values, static depth => Assert.Equal(0, depth));
    }

    [Fact]
    public void CommandsOpenTheirScopesOnceAndCloseWhatTheyLeave()
    {
        var commands = new Commands();
        var tracker = new CommandLabelTracker(commands);
        var shadows = Scope(null, "Shadows");
        var cascade = Scope(shadows, "Cascade 0");

        Command(tracker, 1, cascade, "draw a");
        Command(tracker, 1, cascade, "draw b");
        Command(tracker, 1, shadows, "draw c");
        Command(tracker, 1, null, "draw d");
        tracker.Close(1);

        Assert.Equal(
            [
                "1 begin Shadows", "1 begin Cascade 0", "1 begin draw a", "1 end", "1 begin draw b", "1 end",
                "1 end", "1 begin draw c", "1 end",
                "1 end", "1 begin draw d", "1 end",
            ],
            commands.Calls);
    }

    [Fact]
    public void AScopeSpanningBuffersOpensInEachAndClosesWhenEachEnds()
    {
        var commands = new Commands();
        var tracker = new CommandLabelTracker(commands);
        var pass = Scope(null, "GBuffer");

        Command(tracker, 1, pass, "draw a");
        Command(tracker, 2, pass, "draw b");
        tracker.Close(1);
        tracker.Close(2);

        Assert.Equal(
            ["1 begin GBuffer", "1 begin draw a", "1 end", "2 begin GBuffer", "2 begin draw b", "2 end", "1 end", "2 end"],
            commands.Calls);
        AssertBalanced(commands.Calls);
    }

    [Fact]
    public void ARecordedBufferStartsAgainWithNothingOpen()
    {
        var commands = new Commands();
        var tracker = new CommandLabelTracker(commands);
        var pass = Scope(null, "Post");

        Command(tracker, 1, pass, "draw a");
        tracker.Close(1);
        commands.Calls.Clear();
        Command(tracker, 1, pass, "draw b");
        tracker.Close(1);

        Assert.Equal(["1 begin Post", "1 begin draw b", "1 end", "1 end"], commands.Calls);
    }

    [Fact]
    public void ACommandLabelLeftOpenWhenItsBufferEndsIsClosedThere()
    {
        var commands = new Commands();
        var tracker = new CommandLabelTracker(commands);

        tracker.Begin(1, Scope(null, "Pass"), "draw a\0"u8);
        tracker.Close(1);
        // The command finishes in another buffer, which never opened its label.
        tracker.End(2);

        Assert.Equal(["1 begin Pass", "1 begin draw a", "1 end", "1 end"], commands.Calls);
    }

    [Fact]
    public void SiblingScopesWithTheSameNameAreSeparateRegions()
    {
        var commands = new Commands();
        var tracker = new CommandLabelTracker(commands);
        var frame = Scope(null, "Frame");

        Command(tracker, 1, Scope(frame, "Cascade"), "draw a");
        Command(tracker, 1, Scope(frame, "Cascade"), "draw b");
        tracker.Close(1);

        Assert.Equal(
            [
                "1 begin Frame", "1 begin Cascade", "1 begin draw a", "1 end",
                "1 end", "1 begin Cascade", "1 begin draw b", "1 end", "1 end", "1 end",
            ],
            commands.Calls);
    }

    [Fact]
    public void AnInstantScopeInsertsAPointUnderItsParent()
    {
        var commands = new Commands();
        var tracker = new CommandLabelTracker(commands);
        var lighting = Scope(null, "Lighting");

        Command(tracker, 1, Scope(lighting, "Sun", instant: true), "draw a");
        Command(tracker, 1, lighting, "draw b");
        tracker.Close(1);

        Assert.Equal(
            ["1 begin Lighting", "1 insert Sun", "1 begin draw a", "1 end", "1 begin draw b", "1 end", "1 end"],
            commands.Calls);
        AssertBalanced(commands.Calls);
    }

    [Fact]
    public void ManyBuffersOnManyThreadsStayBalanced()
    {
        var commands = new Commands[8];
        var tracker = new CommandLabelTracker(new Forwarding(commands));
        var root = Scope(null, "Frame");
        Parallel.For(0, commands.Length, buffer =>
        {
            commands[buffer] = new Commands();
            var scope = root;
            for (var index = 0; index < 200; index++)
            {
                scope = index % 3 == 0 ? Scope(root, $"Pass {index}") : index % 7 == 0 ? null : scope;
                Command(tracker, buffer + 1, scope, $"draw {index}");
            }

            tracker.Close(buffer + 1);
        });

        foreach (var buffer in commands)
        {
            AssertBalanced(buffer.Calls);
        }
    }

    // Sends each buffer's calls to its own list, so threads never share one.
    private sealed class Forwarding(Commands[] perBuffer) : IDebugLabelCommands
    {
        public void Begin(nint commandBuffer, ReadOnlySpan<byte> label, LabelColor color) => perBuffer[(int)commandBuffer - 1].Begin(commandBuffer, label, color);

        public void Insert(nint commandBuffer, ReadOnlySpan<byte> label, LabelColor color) => perBuffer[(int)commandBuffer - 1].Insert(commandBuffer, label, color);

        public void End(nint commandBuffer) => perBuffer[(int)commandBuffer - 1].End(commandBuffer);
    }
}
