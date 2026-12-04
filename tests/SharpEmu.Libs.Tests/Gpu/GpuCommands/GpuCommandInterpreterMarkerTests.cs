// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.GpuCommands;

// The guest's debug markers reach the host as scopes, in stream order, only while it labels guest commands.
public sealed class GpuCommandInterpreterMarkerTests
{
    // The packet sceAgcDcbPushMarker writes: the name, its terminator and zero padding to a whole dword.
    private static uint[] Marker(uint code, string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        var words = new uint[Math.Max((bytes.Length + 4) / 4, 1)];
        Buffer.BlockCopy(bytes, 0, words, 0, bytes.Length);
        return StreamRunner.CustomPacket(PacketOpcode.Nop, code, words);
    }

    private static uint[] Pop() => StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.PopMarker, 0);

    private static StreamRunner Labelling() => new(host: new RecordingCommandStreamHost { TracksGuestMarkers = true });

    private static string?[] Paths(RecordingCommandStreamHost host) => host.MarkerScopes.Select(static scope => scope?.ToString()).ToArray();

    [Fact]
    public void PushesAndPopsSetTheScopeOfTheFollowingCommands()
    {
        var runner = Labelling();

        runner.Run(
            Marker(PacketCustomCode.PushMarker, "Shadows"),
            Marker(PacketCustomCode.PushMarker, "Cascade 0"),
            Pop(),
            Marker(PacketCustomCode.PushMarker, "Cascade 1"),
            Pop(),
            Pop());

        // The first scope is the queue's own at the start of the slice.
        Assert.Equal(new string?[] { null, "Shadows", "Shadows/Cascade 0", "Shadows", "Shadows/Cascade 1", "Shadows", null },
            Paths(runner.Host));
    }

    [Fact]
    public void ANextSliceOfTheQueueResumesUnderItsOpenMarkers()
    {
        var runner = Labelling();
        runner.Run(Marker(PacketCustomCode.PushMarker, "Frame"));
        runner.Host.MarkerScopes.Clear();

        runner.Run(Pop());

        Assert.Equal(new string?[] { "Frame", null }, Paths(runner.Host));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("abcd")]
    [InlineData("Translucent Particles")]
    [InlineData("Wasser über Gras")]
    public void TheNameIsTheStringUpToItsTerminator(string name)
    {
        var runner = Labelling();

        runner.Run(Marker(PacketCustomCode.PushMarker, name));

        var scope = Assert.IsType<GuestMarkerScope>(runner.Host.MarkerScopes[^1]);
        Assert.Equal(name, scope.Name);
        Assert.Equal([.. Encoding.UTF8.GetBytes(name), (byte)0], scope.Label);
    }

    [Fact]
    public void APopWithNothingPushedKeepsTheRootScope()
    {
        var runner = Labelling();

        runner.Run(Pop(), Marker(PacketCustomCode.PushMarker, "Late"), Pop());

        Assert.Equal(new string?[] { null, null, "Late", null }, Paths(runner.Host));
    }

    [Fact]
    public void ASetMarkerLabelsOnePointUnderTheCurrentScope()
    {
        var runner = Labelling();

        runner.Run(Marker(PacketCustomCode.PushMarker, "Lighting"), Marker(PacketCustomCode.SetMarker, "Sun"), Pop());

        var point = Assert.IsType<GuestMarkerScope>(runner.Host.MarkerScopes[2]);
        Assert.True(point.Instant);
        Assert.Equal("Sun", point.Name);
        Assert.Same(runner.Host.MarkerScopes[1], point.Parent);
        Assert.Null(runner.Host.MarkerScopes[3]);
    }

    [Fact]
    public void AQueueResetDropsTheOpenMarkers()
    {
        var runner = Labelling();
        runner.Run(Marker(PacketCustomCode.PushMarker, "Frame"));

        runner.Interpreter.ResetForQueueReset();
        runner.Run(StreamRunner.Packet(PacketOpcode.Nop, 0));

        Assert.Null(runner.Host.MarkerScopes[^1]);
    }

    [Fact]
    public void WithoutLabelsMarkersAreNotDecoded()
    {
        var runner = new StreamRunner();

        // Each marker is a NOP the interpreter steps over; an unknown custom code would be fatal.
        Assert.Equal(SubmissionProgress.Complete,
            runner.Run(Marker(PacketCustomCode.PushMarker, "Shadows"), Marker(PacketCustomCode.SetMarker, "Point"), Pop()));

        Assert.Empty(runner.Host.MarkerScopes);
        Assert.Empty(runner.Host.Calls);
    }
}
