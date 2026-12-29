// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// SHARPEMU_COMPUTE_TICKETS: worker rebinds a direct dispatch takes in place of its own.
[Collection(SchedulingStateCollection.Name)]
public sealed class ComputeTicketTests
{
    private const ulong CodeAddress = PipelineTestGuest.MemoryBase + 0x1000;
    private const ulong HeaderAddress = PipelineTestGuest.MemoryBase + 0x8000;
    private const ulong PacketAddress = 0x100;
    private const uint Initiator = 0x8001;
    private static readonly object Owner = new();

    [Fact]
    public void ATicketServesTheRebindTheCommandThreadWouldMake()
    {
        using var fatal = new FatalScope();
        var (cache, tickets) = CreateCache(workers: 0);
        var banks = KeptBanks(cache, out var first);
        banks.Shader.Compute.UserScalars.Set(0, 0x1234, UserScalarKind.Unknown);
        tickets.Request(Owner, PacketAddress, banks.Shader.Compute, 1, 1, 1, Initiator);

        var taken = Dispatch(cache, tickets, banks, PacketAddress);

        Assert.Equal(1, tickets.Served);
        Assert.Equal(first.Program, taken.Program);
        Assert.Equal(0x1234u, taken.Input.Stage.Resources.UserData[0]);
        var (serialCache, _) = CreateCache(workers: 0);
        serialCache.Tickets = null;
        var serialBanks = KeptBanks(serialCache, out _);
        serialBanks.Shader.Compute.UserScalars.Set(0, 0x1234, UserScalarKind.Unknown);
        var serial = serialCache.GetComputeProgram(serialBanks, Initiator, 1, 1, 1);
        Assert.Equal(serial.Input.Stage.Resources.UserData, taken.Input.Stage.Resources.UserData);
    }

    [Fact]
    public void ARecycledTicketOverwritesItsWholePrivateSnapshotBeforePublication()
    {
        using var fatal = new FatalScope();
        var (cache, tickets) = CreateCache(workers: -1);
        using var pool = tickets;
        var compute = KeptBanks(cache, out _).Shader.Compute;
        var kept = Assert.IsType<KeptComputeProgram>(cache.FindWorkerRebind(compute, Initiator));
        var clean = compute.Copy();
        compute.UserScalars.Set(31, 0xfeed, UserScalarKind.Region);
        for (var pass = 0; pass < 2; pass++)
        {
            compute.UserScalars.Set(0, (uint)pass + 1, UserScalarKind.BufferResource);
            var expected = compute.Copy();
            tickets.Request(Owner, PacketAddress, compute, 2, 1, 1, Initiator);
            clean.CopyTo(compute);
            compute.ThreadsX++;
            tickets.RunManual();
            tickets.BeginDispatch(Owner, PacketAddress);
            var ticket = Assert.IsType<ComputeTickets.Ticket>(tickets.TryTake(kept, expected, Initiator, 2, 1, 1));
            Assert.Equal(expected.UserScalars.Count, ticket.Compute.UserScalars.Count);
            Assert.True(expected.UserScalars.ValueSpan(32).SequenceEqual(ticket.Compute.UserScalars.ValueSpan(32)));
            Assert.True(expected.UserScalars.KindSpan(32).SequenceEqual(ticket.Compute.UserScalars.KindSpan(32)));
            Assert.Equal((uint)pass + 1, ticket.Program!.Input.Stage.Resources.UserData[0]);
            Assert.Equal(expected.ThreadsX, ticket.Program.Input.ThreadsX);
            tickets.Recycle(ticket);
            tickets.EndDispatch();
            clean.CopyTo(compute);
        }
    }

    [Fact]
    public void SerialDispatchRefreshesDimensionsAndUserDataAfterDeferral()
    {
        using var fatal = new FatalScope();
        var (cache, tickets) = CreateCache(workers: 0);
        using var pool = tickets;
        const uint threadDimensions = Initiator | (1u << 5);
        var banks = Banks();
        var first = cache.GetComputeProgram(banks, threadDimensions, 1, 1, 1);
        var compute = banks.Shader.Compute;
        var kept = Assert.IsType<KeptComputeProgram>(cache.FindWorkerRebind(compute, threadDimensions));
        var inputs = new DeferredDispatchInputs();
        compute.UserScalars.Set(0, 1, UserScalarKind.Unknown);
        Assert.True(cache.ClaimDeferral(kept, compute, 2, 1, 1, threadDimensions, inputs));
        compute.UserScalars.Set(0, 2, UserScalarKind.Unknown);
        Assert.True(cache.RunDeferredRebind(inputs, out var deferred));
        var serial = cache.GetComputeProgram(banks, threadDimensions, 3, 1, 1);
        Assert.Equal(0u, first.Input.Stage.Resources.UserData[0]);
        Assert.Equal(1u, deferred.Input.Stage.Resources.UserData[0]);
        Assert.Equal(2u, serial.Input.Stage.Resources.UserData[0]);
        Assert.Equal(2u, deferred.Input.DispatchThreadsX);
        Assert.Equal(3u, serial.Input.DispatchThreadsX);
        Assert.Equal(3u, kept.DimensionX);
        Assert.Equal(2u, kept.Registers!.UserScalars.Values[0]);
    }

    [Fact]
    public void ProgramsWithDeviceStoresOrWorkerRefusalsAreNotDeferred()
    {
        using var fatal = new FatalScope();
        var (cache, tickets) = CreateCache(workers: 0);
        using var pool = tickets;
        var banks = Banks();
        cache.GetComputeProgram(banks, Initiator, 1, 1, 1);
        var compute = banks.Shader.Compute;
        var kept = Assert.IsType<KeptComputeProgram>(cache.FindWorkerRebind(compute, Initiator));
        var info = kept.Entry!.Plan.Info;
        info.WritesDeviceAddresses = true;
        Assert.False(ShaderPipelineCache.CanDefer(kept));
        Assert.Same(kept, cache.FindWorkerRebind(compute, Initiator));
        info.WritesDeviceAddresses = false;
        kept.WorkerRefused = true;
        Assert.False(ShaderPipelineCache.CanDefer(kept));
        Assert.Same(kept, cache.FindWorkerRebind(compute, Initiator));
    }

    [Fact]
    public void TicketSourceEqualityIgnoresOnlyTheReboundUserData()
    {
        using var fatal = new FatalScope();
        var (cache, tickets) = CreateCache(workers: 0);
        using var pool = tickets;
        var compute = KeptBanks(cache, out _).Shader.Compute;
        var kept = Assert.IsType<KeptComputeProgram>(cache.FindWorkerRebind(compute, Initiator));
        tickets.Request(Owner, PacketAddress, compute, 2, 1, 1, Initiator);
        tickets.BeginDispatch(Owner, PacketAddress);
        var ticket = Assert.IsType<ComputeTickets.Ticket>(tickets.TryTake(kept, compute, Initiator, 2, 1, 1));
        var source = ticket.BaseSource!;
        bool Matches(ShaderSource changed)
        {
            kept.Source = changed;
            return ShaderPipelineCache.TicketMatches(ticket, kept, compute, Initiator, 2, 1, 1);
        }
        Assert.True(Matches(source with { Registered = source.Registered with { }, UserData = [42] }));
        Assert.False(Matches(source with { Registered = source.Registered with { ScratchDwords = source.Registered.ScratchDwords + 1 } }));
        Assert.False(Matches(source with { Hash = source.Hash ^ 1 }));
        Assert.False(Matches(source with { UserDataBase = source.UserDataBase + 1 }));
        Assert.False(Matches(source with { Stage = SharpEmu.ShaderCompiler.Resources.ShaderStage.Pixel }));
        tickets.Recycle(ticket);
    }

    [Fact]
    public void ChangedRegistersRefuseTheTicket()
    {
        using var fatal = new FatalScope();
        var (cache, tickets) = CreateCache(workers: 0);
        var banks = KeptBanks(cache, out _);
        banks.Shader.Compute.UserScalars.Set(0, 0x1234, UserScalarKind.Unknown);
        tickets.Request(Owner, PacketAddress, banks.Shader.Compute, 1, 1, 1, Initiator);
        banks.Shader.Compute.UserScalars.Set(0, 0x5678, UserScalarKind.Unknown);

        var program = Dispatch(cache, tickets, banks, PacketAddress);

        Assert.Equal(0, tickets.Served);
        Assert.Equal(0x5678u, program.Input.Stage.Resources.UserData[0]);
    }

    [Fact]
    public void ChangedReadsRefuseTheTicket()
    {
        using var fatal = new FatalScope();
        var (cache, tickets) = CreateCache(workers: 0, validate: static _ => false);
        var banks = KeptBanks(cache, out _);
        banks.Shader.Compute.UserScalars.Set(0, 0x1234, UserScalarKind.Unknown);
        tickets.Request(Owner, PacketAddress, banks.Shader.Compute, 1, 1, 1, Initiator);

        var program = Dispatch(cache, tickets, banks, PacketAddress);

        Assert.Equal(0, tickets.Served);
        Assert.Equal(0x1234u, program.Input.Stage.Resources.UserData[0]);
    }

    [Fact]
    public void AnUnfinishedTicketIsNotTaken()
    {
        using var fatal = new FatalScope();
        var (cache, tickets) = CreateCache(workers: -1);
        var banks = KeptBanks(cache, out _);
        banks.Shader.Compute.UserScalars.Set(0, 0x1234, UserScalarKind.Unknown);
        tickets.Request(Owner, PacketAddress, banks.Shader.Compute, 1, 1, 1, Initiator);

        var program = Dispatch(cache, tickets, banks, PacketAddress);
        tickets.RunManual();

        Assert.Equal(0, tickets.Served);
        Assert.Equal(1, tickets.NotReady);
        Assert.Equal(0x1234u, program.Input.Stage.Resources.UserData[0]);
    }

    [Fact]
    public void ATicketForAnEarlierPacketIsDropped()
    {
        using var fatal = new FatalScope();
        var (cache, tickets) = CreateCache(workers: 0);
        var banks = KeptBanks(cache, out _);
        banks.Shader.Compute.UserScalars.Set(0, 0x1234, UserScalarKind.Unknown);
        tickets.Request(Owner, PacketAddress, banks.Shader.Compute, 1, 1, 1, Initiator);

        Dispatch(cache, tickets, banks, PacketAddress + 0x20);

        Assert.Equal(0, tickets.Served);
        Assert.Equal(1, tickets.Unused);
        Assert.Equal(0, tickets.LeadCount);
    }

    [Fact]
    public void ADispatchWithoutAKeptProgramRequestsNoTicket()
    {
        using var fatal = new FatalScope();
        var (_, tickets) = CreateCache(workers: 0);
        var banks = Banks();

        tickets.Request(Owner, PacketAddress, banks.Shader.Compute, 1, 1, 1, Initiator);

        Assert.Equal(0, tickets.Requested);
        Assert.Equal(0, tickets.LeadCount);
    }

    [Fact]
    public void VerifyComparesEveryTakenTicketWithTheSerialRebind()
    {
        using var fatal = new FatalScope();
        var (cache, tickets) = CreateCache(workers: 0, verify: true);
        var banks = KeptBanks(cache, out _);
        banks.Shader.Compute.UserScalars.Set(0, 0x1234, UserScalarKind.Unknown);
        tickets.Request(Owner, PacketAddress, banks.Shader.Compute, 1, 1, 1, Initiator);

        var program = Dispatch(cache, tickets, banks, PacketAddress);

        Assert.Equal(1, tickets.Served);
        Assert.Equal(1, tickets.Verified);
        Assert.Equal(0, tickets.Mismatches);
        Assert.Equal(0x1234u, program.Input.Stage.Resources.UserData[0]);
    }

    [Fact]
    public void AnIndirectTicketLeavesThreadCountsOnTheGpu()
    {
        const uint initiator = Initiator | 0x20;
        var (cache, tickets) = CreateCache(workers: 0);
        var runner = new StreamRunner();
        runner.Host.ComputeTickets = tickets;
        runner.Host.ResolvesIndirectDispatchOnGpu = runner.Host.ResolvesIndirectThreadDispatchOnGpu = true;
        var banks = runner.Interpreter.TypedRegisters;
        Banks().Shader.Compute.CopyTo(banks.Shader.Compute);
        ComputeProgram Resolve() => cache.GetComputeProgram(banks, initiator, 0, 0, 0, indirect: true, gpuThreadCounts: true);
        Assert.True(Resolve().Available);
        runner.Host.OnDispatch = () => Assert.True(Resolve().Input.IndirectThreadCounts);
        var dispatch = StreamRunner.Packet(PacketOpcode.DispatchIndirect, 0x4000, 0, initiator);
        runner.Run(dispatch, StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, 1), dispatch);
        Assert.Equal(1, tickets.ServedIndirect);
        Assert.DoesNotContain(0x4000UL, runner.Host.GuestReads);
    }

    [Fact]
    public void ADispatchScansTheDispatchesThatFollowItUntilAnotherPacket()
    {
        var (_, tickets) = CreateCache(workers: 0);
        var requested = new List<string>();
        tickets.RequestObserver = (_, compute, x, y, z, initiator) =>
            requested.Add($"{compute.UserScalars.ValueSpan(1)[0]:X} {x} {y} {z} {initiator:X}");
        var runner = new StreamRunner();
        runner.Host.ComputeTickets = tickets;

        runner.Run(
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, 0x11),
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 1, 1, 0x41),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, 0x22),
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 2, 1, 1, 0x41),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, 0x33),
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 3, 1, 1, 0x41),
            StreamRunner.Packet(PacketOpcode.SetContextRegister, RegisterBankLayout.ContextNop, 0),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, 0x44),
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 4, 1, 1, 0x41));

        Assert.Equal(new[] { "22 2 1 1 41", "33 3 1 1 41" }, requested);
        Assert.Equal(4, runner.Host.Calls.Count(call => call.StartsWith("dispatch", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATicketRequestedBeforeAStreamWaitIsComparedAfterIt(bool waits)
    {
        using var fatal = new FatalScope();
        var tracked = new List<bool>();
        var (cache, tickets) = CreateCache(workers: 0, validate: reads =>
        {
            tracked.Add(reads.TracksPages);
            return true;
        });
        using var pool = tickets;
        var runner = new StreamRunner();
        var banks = runner.Interpreter.TypedRegisters;
        KeptBanks(cache, out _).Shader.Compute.CopyTo(banks.Shader.Compute);
        runner.Host.ComputeTickets = tickets;
        runner.Host.OnDispatch = () => cache.GetComputeProgram(banks, Initiator, 1, 1, 1);
        const ulong label = StreamRunner.TableAddress;
        runner.Host.WriteWords(label, new uint[] { 7 });
        var separator = waits
            ? StreamRunner.Packet(PacketOpcode.WaitRegisterMemory, 0x13u, StreamRunner.Low(label), StreamRunner.High(label), 7, 0xFFFF_FFFFu, 0)
            : StreamRunner.Packet(PacketOpcode.EventWrite, 0x0E);

        runner.Run(
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 1, 1, Initiator),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, 0x22),
            separator,
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 1, 1, Initiator));

        Assert.Equal(1, tickets.Served);
        Assert.Equal(new[] { !waits }, tracked);
    }

    [Fact]
    public void TheScanPassesIndirectArgumentBases()
    {
        var (_, tickets) = CreateCache(workers: 0);
        var requested = new List<string>();
        tickets.RequestObserver = (_, compute, x, _, _, _) => requested.Add($"{compute.UserScalars.ValueSpan(1)[0]:X} {x}");
        var runner = new StreamRunner();
        runner.Host.ComputeTickets = tickets;

        runner.Run(
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 1, 1, 0x41),
            StreamRunner.Packet(PacketOpcode.SetBase, 1, StreamRunner.Low(StreamRunner.TableAddress), StreamRunner.High(StreamRunner.TableAddress)),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, 0x22),
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 2, 1, 1, 0x41));

        Assert.Equal(new[] { "22 2" }, requested);
    }

    [Fact]
    public void LaterScansCannotChangeAnObserversRetainedRegisters()
    {
        var (_, tickets) = CreateCache(workers: 0);
        using var pool = tickets;
        var runner = new StreamRunner();
        runner.Host.ComputeTickets = tickets;
        var observed = new List<ComputeStageRegisters>();
        tickets.RequestObserver = (_, compute, _, _, _, _) => observed.Add(compute);
        uint[] Dispatch() => StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 1, 1, 0x41);
        uint[] Set(uint value) => StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, value);
        uint[] Sync() => StreamRunner.Packet(PacketOpcode.PfpSyncMe, 0);
        runner.Run(Dispatch(), Set(7), Dispatch(), Set(11), Dispatch(), Sync(), Dispatch(), Set(22), Dispatch());
        Assert.Equal(3, observed.Count);
        Assert.Same(observed[0], observed[1]);
        Assert.Equal(11u, observed[0].UserScalars.Values[0]);
        Assert.Equal(22u, observed[2].UserScalars.Values[0]);
    }

    [Fact]
    public void AnObserverInstalledDuringTheFirstScanReadCanKeepItsRegisters()
    {
        var (_, tickets) = CreateCache(workers: 0);
        using var pool = tickets;
        var runner = new StreamRunner();
        runner.Host.ComputeTickets = tickets;
        ComputeStageRegisters? retained = null;
        uint[] Dispatch() => StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 1, 1, 0x41);
        uint[] Set(uint word) => StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, word);
        var firstDispatch = Dispatch();
        var scanAddress = StreamRunner.CommandAddress + (uint)firstDispatch.Length * sizeof(uint);
        runner.Host.BeforeGuestRead = address =>
        {
            if (address == scanAddress)
            {
                runner.Host.BeforeGuestRead = null;
                tickets.RequestObserver = (_, compute, _, _, _, _) =>
                {
                    retained = compute;
                    tickets.RequestObserver = null;
                };
            }
        };

        runner.Run(firstDispatch, Set(11), Dispatch(), StreamRunner.Packet(PacketOpcode.PfpSyncMe, 0),
            Dispatch(), Set(22), Dispatch());
        Assert.Equal(22u, runner.Interpreter.TypedRegisters.Shader.Compute.UserScalars.Values[0]);
        Assert.NotNull(retained);
        Assert.Equal(11u, retained.UserScalars.Values[0]);
    }

    [Fact]
    public void DrainingAbandonedTicketsBoundsTheIdlePoolWithoutLimitingAdmissions()
    {
        const int pairs = 1536;
        using var fatal = new FatalScope();
        using var release = new ManualResetEventSlim();
        var started = 0;
        var (cache, tickets) = CreateCache(ComputeTickets.WorkerCount, beginWorker: _ =>
        {
            Interlocked.Increment(ref started);
            release.Wait();
        });
        try
        {
            var runner = new StreamRunner();
            var banks = runner.Interpreter.TypedRegisters;
            KeptBanks(cache, out _).Shader.Compute.CopyTo(banks.Shader.Compute);
            runner.Host.ComputeTickets = tickets;
            uint dispatched = 0;
            var peakLead = 0;
            runner.Host.OnDispatch = () =>
            {
                peakLead = Math.Max(peakLead, tickets.LeadCount);
                var program = cache.GetComputeProgram(banks, Initiator, 1, 1, 1);
                Assert.Equal(++dispatched, program.Input.Stage.Resources.UserData[0]);
            };
            var packets = new List<uint[]>();
            for (uint index = 1; index <= pairs * 2; index++)
            {
                packets.Add(StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, index));
                packets.Add(StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 1, 1, Initiator));
                if (index % 2 == 0)
                {
                    packets.Add(StreamRunner.Packet(PacketOpcode.PfpSyncMe, 0));
                }
            }

            runner.Run(packets.ToArray());
            tickets.NeedsScan(new object(), 0, out _);
            Assert.Equal((uint)pairs * 2, dispatched);
            Assert.Equal(1, peakLead);
            Assert.Equal(pairs, tickets.Requested);
            Assert.Equal(0, tickets.Served);
            Assert.Equal(0, tickets.SpareCount);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref started) == ComputeTickets.WorkerCount, TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(SpinWait.SpinUntil(() => tickets.SpareCount == ComputeTickets.MaxLead + ComputeTickets.WorkerCount, TimeSpan.FromSeconds(30)));
        }
        finally
        {
            release.Set();
            tickets.Dispose();
        }

        Assert.Equal(ComputeTickets.WorkerCount, started);
        Assert.Equal(ComputeTickets.MaxLead + ComputeTickets.WorkerCount, tickets.SpareCount);
    }

    [Fact]
    public void ASecondScanStartsWithTheLiveRegistersAfterTheSync()
    {
        using var fatal = new FatalScope();
        var (cache, tickets) = CreateCache(workers: 0);
        using var pool = tickets;
        var runner = new StreamRunner();
        var banks = runner.Interpreter.TypedRegisters;
        KeptBanks(cache, out _).Shader.Compute.CopyTo(banks.Shader.Compute);
        runner.Host.ComputeTickets = tickets;
        var values = new List<uint>();
        runner.Host.OnDispatch = () => values.Add(cache.GetComputeProgram(banks, Initiator, 1, 1, 1).Input.Stage.Resources.UserData[0]);
        uint[] Dispatch() => StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 1, 1, Initiator);
        uint[] Set(uint value) => StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, value);
        runner.Run(Dispatch(), Set(11), Dispatch(), StreamRunner.Packet(PacketOpcode.PfpSyncMe, 0),
            Set(22), Dispatch(), Set(33), Dispatch());
        Assert.Equal(new uint[] { 0, 11, 22, 33 }, values);
        Assert.Equal(2, tickets.Served);
    }

    // Guests set a dispatch's user data through register tables as often as through register writes; events and annotation
    // markers change no register.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TheScanFollowsShaderRegisterTablesAndPassesEventsAndMarkers(bool pendingCommands, bool pendingTable)
    {
        var (_, tickets) = CreateCache(workers: 0);
        var requested = new List<string>();
        tickets.RequestObserver = (_, compute, x, _, _, _) => requested.Add($"{compute.UserScalars.ValueSpan(1)[0]:X} {x}");
        var runner = new StreamRunner();
        runner.Host.ComputeTickets = tickets;
        const ulong nopTable = StreamRunner.TableAddress;
        const ulong indirectTable = StreamRunner.TableAddress + 0x100;
        runner.Host.GpuWrittenCommandData = (address, _) => address == indirectTable ? pendingTable : pendingCommands;
        runner.Host.WriteWords(nopTable, new uint[] { ShaderRegisterOffset.ComputeUserData0, 0x22 });
        runner.Host.WriteWords(indirectTable, new uint[] { ShaderRegisterOffset.ComputeUserData0, 0x33 });

        runner.Run(
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 1, 1, 0x41),
            StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.ShaderRegisterTable, 1, StreamRunner.Low(nopTable), StreamRunner.High(nopTable)),
            StreamRunner.Packet(PacketOpcode.EventWrite, 0x0E),
            StreamRunner.Packet(PacketOpcode.SetBase, 1, 0x1000, 0),
            StreamRunner.Packet(PacketOpcode.Nop, 0x6875_06ECu),
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 2, 1, 1, 0x41),
            StreamRunner.Packet(PacketOpcode.SetShaderRegisterIndirect, StreamRunner.Low(indirectTable), StreamRunner.High(indirectTable), 0, 1),
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 3, 1, 1, 0x41));

        Assert.Equal(pendingCommands ? [] : pendingTable ? ["22 2"] : new[] { "22 2", "33 3" }, requested);
        Assert.Equal(0x33u, runner.Interpreter.TypedRegisters.Shader.Compute.UserScalars.ValueSpan(1)[0]);
    }

    // A PS4 title writes the compute CU masks and its own stage registers between dispatches (Bloodborne). The scan predicts
    // through them: the masks are host-scheduled, and a graphics stage register cannot change a compute prediction.
    [Fact]
    public void TheScanPassesCuMasksAndStageRegistersOfAPs4Stream()
    {
        var (_, tickets) = CreateCache(workers: 0);
        var requested = new List<string>();
        tickets.RequestObserver = (_, compute, x, _, _, _) => requested.Add($"{compute.UserScalars.ValueSpan(1)[0]:X} {x}");
        var runner = new StreamRunner();
        runner.Host.ComputeTickets = tickets;
        var packets = typeof(SharpEmu.GnmMode.GnmRuntime).Assembly.GetType("SharpEmu.GnmMode.Gpu.GnmCommandPackets")!;
        runner.Interpreter.SetPacketHandlers((PacketHandler?[])packets.GetField("Handlers",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!);

        runner.Run(
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 1, 1, 0x41),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeStaticThreadMgmtSe0, 0xFFFF_FFFFu, 0xFFFF_FFFFu),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, 0x4C, 0x55),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeUserData0, 0x22),
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 2, 1, 1, 0x41));

        Assert.Equal(new[] { "22 2" }, requested);
        Assert.Equal(2, runner.Host.Calls.Count(call => call.StartsWith("dispatch", StringComparison.Ordinal)));
    }

    // The PS5 bank takes the CU masks too, in a run with the registers around them.
    [Fact]
    public void TheCuMasksAreHostScheduledComputeRegisters()
    {
        var runner = new StreamRunner();

        runner.Run(StreamRunner.Packet(PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeResourceLimits, 1, 2, 3, 4, 5, 6));

        Assert.Equal(0, runner.Host.Calls.Count(call => call.StartsWith("dispatch", StringComparison.Ordinal)));
    }

    // A compute register the shadow cannot apply ends the prediction; the packet that writes it reports it when it runs,
    // after the dispatch that scanned it.
    [Fact]
    public void AnUnsupportedRegisterEndsTheScanWithoutAFatalError()
    {
        var (_, tickets) = CreateCache(workers: 0);
        var requested = 0;
        tickets.RequestObserver = (_, _, _, _, _, _) => requested++;
        var runner = new StreamRunner();
        runner.Host.ComputeTickets = tickets;

        var fatal = runner.RunExpectingFatal(
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 1, 1, 1, 0x41),
            StreamRunner.Packet(PacketOpcode.SetShaderRegister, UnsupportedComputeRegister, 1),
            StreamRunner.Packet(PacketOpcode.DispatchDirect, 2, 1, 1, 0x41));

        Assert.Contains($"unsupported=0x{UnsupportedComputeRegister:X4}", fatal.Message);
        Assert.Equal(0, requested);
        Assert.Equal(1, runner.Host.Calls.Count(call => call.StartsWith("dispatch", StringComparison.Ordinal)));
    }

    private const uint UnsupportedComputeRegister = 0x21C;

    // A ticket worker never compiles: a missing permutation asks for the serial resolve.
    [Fact]
    public void ASpeculativeResolveNeverCompilesAPermutation()
    {
        using var fatal = new FatalScope();
        var guest = new PipelineTestGuest();
        guest.RegisterProgram(CodeAddress, HeaderAddress, PipelineTestGuest.EndProgram);
        var source = guest.Source(CodeAddress, SharpEmu.ShaderCompiler.Resources.ShaderStage.Compute, []);
        var cursor = 0u;
        ShaderProgramCache.SpeculativeResolve = true;
        try
        {
            Assert.Throws<SerialResolveRequiredException>(() => guest.Programs.TryGetProgram(
                source, PipelineTestGuest.ComputeOptions(32), false, ref cursor, out _, out _, out _));
            var entry = Assert.IsType<ProgramSourceEntry>(ShaderProgramCache.LastEntry);
            var options = PipelineTestGuest.ComputeOptions(32);
            bool TryRebind() => guest.Programs.TryGetProgramForEntry(entry, source, options, false, ref cursor, out _, out _, out _);
            Assert.False(TryRebind());
        }
        finally
        {
            ShaderProgramCache.SpeculativeResolve = false;
        }

        Assert.Empty(guest.Compiler.Requests);
        Assert.Empty(guest.Host.Modules);
    }

    // A ticket worker never raises a fatal: a strict rejection asks for the serial resolve, which rejects it for real.
    [Fact]
    public void ASpeculativeResolveTurnsAStrictRejectionIntoASerialResolve()
    {
        using var fatal = new FatalScope();
        var guest = new PipelineTestGuest();
        guest.Compiler.LinkedShaderCallsSupported = false;
        guest.RegisterProgram(CodeAddress, HeaderAddress, [0xBE8E2100, 0xBF810000]);
        var source = guest.Source(CodeAddress, SharpEmu.ShaderCompiler.Resources.ShaderStage.Compute, []);
        var cursor = 0u;
        ShaderProgramCache.SpeculativeResolve = true;
        try
        {
            Assert.Throws<SerialResolveRequiredException>(() => guest.Programs.TryGetProgram(
                source, PipelineTestGuest.ComputeOptions(32), true, ref cursor, out _, out _, out _));
        }
        finally
        {
            ShaderProgramCache.SpeculativeResolve = false;
        }

        Assert.Empty(guest.Compiler.Requests);
    }

    private static (ShaderPipelineCache Cache, ComputeTickets Tickets) CreateCache(int workers, Func<ResolveReadLog, bool>? validate = null,
        bool verify = false, Action<ResolveReadLog>? beginWorker = null)
    {
        var guest = new PipelineTestGuest();
        guest.RegisterProgram(CodeAddress, HeaderAddress, PipelineTestGuest.EndProgram);
        var cache = new ShaderPipelineCache(guest.Context, guest.Host, guest.Compiler, guest.Registry);
        var tickets = new ComputeTickets(cache, beginWorker ?? (static _ => { }), static () => { }, validate ?? (static _ => true), workers, verify);
        cache.Tickets = tickets;
        return (cache, tickets);
    }

    private static RegisterBanks Banks()
    {
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        var compute = banks.Shader.Compute;
        compute.Address = CodeAddress;
        compute.ThreadsX = 1;
        compute.ThreadsY = 1;
        compute.ThreadsZ = 1;
        compute.UserScalarCount = 8;
        return banks;
    }

    // The banks of a dispatch whose program the cache keeps (resolved once, outside any ticket).
    private static RegisterBanks KeptBanks(ShaderPipelineCache cache, out ComputeProgram first)
    {
        var banks = Banks();
        first = cache.GetComputeProgram(banks, Initiator, 1, 1, 1);
        Assert.True(first.Available);
        return banks;
    }

    private static ComputeProgram Dispatch(ShaderPipelineCache cache, ComputeTickets tickets, RegisterBanks banks, ulong packetAddress)
    {
        tickets.BeginDispatch(Owner, packetAddress);
        try
        {
            return cache.GetComputeProgram(banks, Initiator, 1, 1, 1);
        }
        finally
        {
            tickets.EndDispatch();
        }
    }
}
