// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Tests.Gpu.Pipelines;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.GpuCommands;

// The interpreter's side of a deferred dispatch run, with an engine that issues every dispatch and can roll the run back
// once at its barrier.
public sealed class DeferredDispatchRunTests
{
    private const uint ComputeUserData0 = 0x240;
    private const uint PixelProgramLow = 0x008;
    private const uint CacheFlushEvent = 0x07;

    private sealed class FakeRuns(GpuCommandInterpreter interpreter) : IDeferredDispatchRuns
    {
        private bool _open;
        private bool _suppressed;

        public List<(DeferredIssueSite Site, ComputeStageRegisters Compute)> Issued { get; } = new();

        public List<ulong> IndirectArguments { get; } = new();

        public int RewindTo { get; set; } = -1;

        public int RefusedMember { get; set; } = -1;

        public int Barriers { get; private set; }

        public int Tables { get; private set; }

        public bool IsOpen => _open;

        public bool Active => _open || _suppressed;

        public bool StopsTicketScan { get; init; }

        public int OpensAt { get; init; }

        public DeferredChain Chain { get; private set; }

        public DeferredChain Extend(DeferredChain chain, object? program, ComputeStageRegisters compute, uint groupsX, uint groupsY, uint groupsZ, uint initiator) =>
            ExtendIndirect(chain, program);

        public DeferredChain ExtendIndirect(DeferredChain chain, object? program) => new(this, chain.Length + 1, chain.Length + 1 >= OpensAt);

        public DeferredIssue TryIssue(in DeferredIssueSite site, uint groupsX, uint groupsY, uint groupsZ, uint initiator, ulong indirectArgumentsAddress = 0)
        {
            Chain = Extend(Chain, null, interpreter.TypedRegisters.Shader.Compute, groupsX, groupsY, groupsZ, initiator);
            if (_suppressed || (Chain.Length < OpensAt && !_open))
            {
                return DeferredIssue.NotEligible;
            }

            Issued.Add((site, interpreter.TypedRegisters.Shader.Compute.Copy()));
            IndirectArguments.Add(indirectArgumentsAddress);
            _open = true;
            return DeferredIssue.Issued;
        }

        public DeferredRewind? Barrier()
        {
            Barriers++;
            if (!_open)
            {
                _suppressed = false;
                return null;
            }

            _open = false;
            if (RefusedMember >= 0)
            {
                var (refusedSite, refusedCompute) = Issued[RefusedMember];
                RefusedMember = -1;
                _suppressed = true;
                return new DeferredRewind
                {
                    Depth = refusedSite.Depth,
                    CursorAddress = refusedSite.CursorAddress,
                    Offset = refusedSite.PacketOffset,
                    Compute = refusedCompute,
                    RawUndoMark = refusedSite.RawUndoMark,
                    UserDataMarker = refusedSite.UserDataMarker,
                    DrawIndirectArgumentsBase = refusedSite.DrawIndirectArgumentsBase,
                    DispatchIndirectArgumentsBase = refusedSite.DispatchIndirectArgumentsBase,
                };
            }

            if (RewindTo < 1)
            {
                return null;
            }

            // A poisoned table of member RewindTo: the state at the issue of the member before it.
            var (site, compute) = Issued[RewindTo - 1];
            RewindTo = -1;
            _suppressed = true;
            return new DeferredRewind
            {
                Depth = site.Depth,
                CursorAddress = site.CursorAddress,
                Offset = site.PacketOffset + site.PacketDwords,
                Compute = compute,
                RawUndoMark = site.RawUndoMark,
                UserDataMarker = site.UserDataMarker,
                DrawIndirectArgumentsBase = site.DrawIndirectArgumentsBase,
                DispatchIndirectArgumentsBase = site.DispatchIndirectArgumentsBase,
            };
        }

        public bool NoteTable(ulong address, ulong size)
        {
            Tables++;
            return true;
        }

        public void BreakChain() => Chain = default;
    }

    private static uint[] UserData(uint value) => StreamRunner.Packet(PacketOpcode.SetShaderRegister, ComputeUserData0, value);

    private static uint[] DispatchBase(ulong address)
    {
        var packet = StreamRunner.Packet(PacketOpcode.SetBase, 1, StreamRunner.Low(address), StreamRunner.High(address));
        packet[0] |= 2;
        return packet;
    }

    private static uint[] Dispatch(uint groups) => StreamRunner.Packet(PacketOpcode.DispatchDirect, groups, 1, 1, 0x41);

    [Fact]
    public void RollbackRunsThePacketsAgainFromThePoisonedMemberWithItsRegisters()
    {
        var runner = new StreamRunner();
        var runs = new FakeRuns(runner.Interpreter) { RewindTo = 1 };
        runner.Host.DispatchRuns = runs;

        runner.Run(
            UserData(0xA), Dispatch(1),
            UserData(0xB), Dispatch(2),
            UserData(0xC), Dispatch(3),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, PixelProgramLow, 0x1234));

        // The three members went to the engine; the barrier at the pixel register rolled the run back to member 1, whose
        // packets ran again on the stream with the registers member 0 was issued under.
        Assert.Equal(3, runs.Issued.Count);
        Assert.Equal(new[] { 0xAu, 0xBu, 0xCu }, runs.Issued.Select(static entry => entry.Compute.UserScalars.ValueSpan(1)[0]));
        Assert.Equal(new[] { "dispatch 0 2 1 1 41", "dispatch 0 3 1 1 41" }, runner.Host.Calls);
        Assert.Equal(0xCu, runner.Interpreter.Registers.Shader[ComputeUserData0]);
        Assert.Equal(0xCu, runner.Interpreter.TypedRegisters.Shader.Compute.UserScalars.ValueSpan(1)[0]);
        Assert.Equal(0x1234u, runner.Interpreter.Registers.Shader[PixelProgramLow]);
        Assert.False(runs.Active);
    }

    [Fact]
    public void AnIndirectDispatchJoinsTheRunAndARollbackRestoresItsArgumentsBase()
    {
        const ulong firstBase = StreamRunner.DataAddress;
        const ulong secondBase = StreamRunner.DataAddress + 0x100;
        var runner = new StreamRunner();
        runner.Host.ResolvesIndirectDispatchOnGpu = true;
        var runs = new FakeRuns(runner.Interpreter) { RefusedMember = 1 };
        runner.Host.DispatchRuns = runs;

        runner.Run(
            DispatchBase(firstBase),
            UserData(0xA), Dispatch(1),
            StreamRunner.Packet(PacketOpcode.DispatchIndirect, 0x10, 0x41),
            DispatchBase(secondBase),
            UserData(0xB), Dispatch(2),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, PixelProgramLow, 0x1234));

        Assert.Equal(new ulong[] { 0, firstBase + 0x10, 0 }, runs.IndirectArguments);
        Assert.Equal(firstBase, runs.Issued[1].Site.DispatchIndirectArgumentsBase);
        Assert.Equal(new[] { $"dispatch 0 0 0 0 41 @{firstBase + 0x10:X}", "dispatch 0 2 1 1 41" }, runner.Host.Calls);
        Assert.Equal(secondBase, runner.Interpreter.DispatchIndirectArgumentsBase);
        Assert.False(runs.Active);
    }

    [Fact]
    public void RunCloseAtTheBufferEndKeepsEveryMember()
    {
        var runner = new StreamRunner();
        var runs = new FakeRuns(runner.Interpreter);
        runner.Host.DispatchRuns = runs;

        runner.Run(UserData(0xA), Dispatch(1), UserData(0xB), Dispatch(2));

        Assert.Equal(2, runs.Issued.Count);
        Assert.Empty(runner.Host.Calls);
        Assert.Equal(1, runs.Barriers);
        Assert.False(runs.Active);
        Assert.Equal(0xBu, runner.Interpreter.Registers.Shader[ComputeUserData0]);
    }

    [Fact]
    public void ACacheFlushEventStaysInsideTheRun()
    {
        var runner = new StreamRunner();
        var runs = new FakeRuns(runner.Interpreter);
        runner.Host.DispatchRuns = runs;

        runner.Run(UserData(0xA), Dispatch(1), StreamRunner.Packet(PacketOpcode.EventWrite, CacheFlushEvent), UserData(0xB), Dispatch(2));

        // The event queued its barrier in stream order without closing the run; only the buffer end did.
        Assert.Equal(2, runs.Issued.Count);
        Assert.Equal(new[] { "barrier" }, runner.Host.Calls);
        Assert.Equal(1, runs.Barriers);
    }

    [Fact]
    public void AGraphicsShaderRegisterClosesTheRunBeforeItApplies()
    {
        var runner = new StreamRunner();
        var runs = new FakeRuns(runner.Interpreter);
        runner.Host.DispatchRuns = runs;

        runner.Run(UserData(0xA), Dispatch(1), StreamRunner.Packet(PacketOpcode.SetShaderRegister, PixelProgramLow, 0x1234), UserData(0xB), Dispatch(2));

        // The pixel register is no run packet: the first run closed before it, and the second dispatch opened another run.
        Assert.Equal(2, runs.Issued.Count);
        Assert.Equal(2, runs.Barriers);
        Assert.Equal(0x1234u, runner.Interpreter.Registers.Shader[PixelProgramLow]);
    }

    private static readonly uint[] Acquire = StreamRunner.Packet(PacketOpcode.AcquireMemory, 0, 0, 0, 0, 0, 0);

    private static (List<uint> Requested, FakeRuns Runs) RunWithTickets(params uint[][] packets)
    {
        var guest = new PipelineTestGuest();
        var cache = new ShaderPipelineCache(guest.Context, guest.Host, guest.Compiler, guest.Registry);
        using var tickets = new ComputeTickets(cache, static _ => { }, static () => { }, static _ => true, workers: 0);
        var requested = new List<uint>();
        tickets.RequestObserver = (_, _, x, _, _, _) => requested.Add(x);
        var runner = new StreamRunner();
        var runs = new FakeRuns(runner.Interpreter) { StopsTicketScan = true, OpensAt = 3 };
        runner.Host.ResolvesIndirectDispatchOnGpu = true;
        runner.Host.DispatchRuns = runs;
        runner.Host.ComputeTickets = tickets;
        runner.Run(packets);
        return (requested, runs);
    }

    [Fact]
    public void TheTicketScanStopsOnlyWhereARunOpens()
    {
        var (requested, runs) = RunWithTickets(Dispatch(1), Acquire, Dispatch(2), Acquire, Dispatch(3), Acquire, Dispatch(4), UserData(0xA), Dispatch(5),
            StreamRunner.Packet(PacketOpcode.EventWrite, CacheFlushEvent), Dispatch(6), Dispatch(7));

        Assert.Equal(new uint[] { 2, 3, 4, 5 }, requested);
        Assert.Equal(2, runs.Issued.Count);
    }

    [Fact]
    public void AnIndirectDispatchCountsTowardTheRunThatStopsTheTicketScan()
    {
        var (requested, runs) = RunWithTickets(Dispatch(1), Acquire, Dispatch(2), DispatchBase(StreamRunner.DataAddress),
            StreamRunner.Packet(PacketOpcode.DispatchIndirect, 0x10, 0x41), Dispatch(3), Dispatch(4));

        Assert.Equal(new uint[] { 2, 0 }, requested);
        Assert.Equal(2, runs.Issued.Count);
    }

    [Fact]
    public void MirrorRestorePutsBackAnUnwrittenRegister()
    {
        var mirror = new ShaderRegisterMirror();
        mirror[0x241] = 5;
        var before = mirror.Peek(0x242);
        mirror[0x242] = 7;
        mirror.Restore(0x242, before.Value, before.Written);

        Assert.False(mirror.ContainsKey(0x242));
        Assert.Single(mirror);
        Assert.Equal(5u, mirror[0x241]);
    }
}
