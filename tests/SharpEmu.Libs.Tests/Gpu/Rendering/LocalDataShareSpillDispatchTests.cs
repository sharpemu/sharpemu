// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text.RegularExpressions;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Rendering.RenderExecutorFixtures;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

// A compute program whose LDS does not fit the device's shared memory keeps it in device memory: each workgroup uses the
// slot at its linear workgroup ID modulo the bound slots (LocalDataShareSpill). The host binds slots for the dispatch's
// groups before its bindings, up to what one binding holds, runs a dispatch of more groups in chunks that wait for one
// another, and orders consecutive dispatches that use the slots with a barrier instead of letting workgroups wait.
[Collection(SchedulingStateCollection.Name)]
public sealed class LocalDataShareSpillDispatchTests : IDisposable
{
    private readonly FatalScope _fatal = new();

    public void Dispose() => _fatal.Dispose();

    private static ShaderProgramInfo Program(bool spill)
    {
        var info = new ShaderResourceInfo();
        return new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute,
            Hash = 0x292D_503E,
            Resources = new SpecializedResourceInfo { Info = info },
            Bindings = BindingLayout.Allocate(info, [], usesGlobalDataShare: false, usesFlattenedTable: true, usesShaderBase: false,
                usesLocalDataShareSpill: spill),
        };
    }

    private static ComputeProgram Compute(ShaderProgramInfo program) =>
        ComputeProgram(new ShaderStageResources(program, new ResourceSnapshot { FlattenedResourceTable = [1, 2, 3] }));

    private static ResolvedDispatch Dispatch(ShaderProgramInfo program, uint x, uint y, uint z) => new()
    {
        Program = Compute(program),
        GroupsX = x,
        GroupsY = y,
        GroupsZ = z,
    };

    private static List<string> Record(RecordingRenderHost host, params ResolvedDispatch[] dispatches)
    {
        var recorder = new RenderRecorder(host, new FakePipelineProvider(), strictDrawResources: true, returnsRecords: false);
        for (var index = 0; index < dispatches.Length; index++)
        {
            host.ItemSequence = index + 1;
            recorder.Record(dispatches[index]);
        }

        return host.Calls;
    }

    private static List<string> RecordTwo(ResolvedDispatch first, ResolvedDispatch second) =>
        Record(new RecordingRenderHost { DeferBarriers = true }, first, second);

    private static int Count(List<string> calls, string prefix) => calls.Count(call => call.StartsWith(prefix, StringComparison.Ordinal));

    // Every group of the grid, once, from the chunks recorded (dispatch_base) or the whole dispatch.
    private static void AssertEveryGroupRunsOnce(List<string> calls, uint x, uint y, uint z, uint slots)
    {
        var runs = new int[x * y * z];
        var chunks = 0;
        foreach (var call in calls)
        {
            var match = Regex.Match(call, @"^dispatch_base (\d+) (\d+) (\d+) (\d+) (\d+) (\d+)( after)?$");
            if (!match.Success)
            {
                continue;
            }

            var values = Enumerable.Range(1, 6).Select(group => uint.Parse(match.Groups[group].Value)).ToArray();
            Assert.Equal(chunks != 0, match.Groups[7].Success);
            Assert.InRange((ulong)values[3] * values[4] * values[5], 1UL, slots);
            for (var gz = values[2]; gz < values[2] + values[5]; gz++)
                for (var gy = values[1]; gy < values[1] + values[4]; gy++)
                    for (var gx = values[0]; gx < values[0] + values[3]; gx++)
                        runs[gx + x * (gy + y * gz)]++;
            chunks++;
        }

        Assert.True(chunks > 1, "the dispatch ran in chunks");
        Assert.All(runs, count => Assert.Equal(1, count));
        Assert.DoesNotContain(calls, call => call.StartsWith("dispatch ", StringComparison.Ordinal));
    }

    [Fact]
    public void EachGroupOfTheDispatchHasASlotBeforeItsBindings()
    {
        var calls = RecordTwo(Dispatch(Program(spill: true), 3, 2, 5), Dispatch(Program(spill: true), 1, 1, 1));

        var reserve = calls.IndexOf("lds spill 30 slots 32");
        Assert.InRange(reserve, 0, calls.FindIndex(call => call.StartsWith("bind_resources", StringComparison.Ordinal)));
        Assert.Contains("dispatch 3 2 5", calls);
        Assert.Contains("lds spill 1 slots 1", calls);
    }

    // More groups than one binding holds: every group still runs, in chunks of at most the bound slots, each after the one
    // before (review: 4097 groups lost groups past 4096; a 2049-group dispatch bound 256 MB).
    [Theory]
    [InlineData(3u, 2u, 5u, 4u)] // rows of a plane
    [InlineData(2u, 2u, 7u, 8u)] // planes
    [InlineData(9u, 2u, 2u, 4u)] // runs of a row
    [InlineData(4097u, 1u, 1u, 512u)]
    public void ADispatchOfMoreGroupsThanOneBindingHoldsRunsEveryGroupInChunks(uint x, uint y, uint z, uint capacity)
    {
        var host = new RecordingRenderHost { LocalDataShareSpillCapacity = capacity };
        var calls = Record(host, Dispatch(Program(spill: true), x, y, z));

        Assert.Contains($"lds spill {x * y * z} slots {capacity}", calls);
        AssertEveryGroupRunsOnce(calls, x, y, z, capacity);
    }

    // A dispatch whose group counts the GPU wrote: the executor reads them (as SHARPEMU_CPU_INDIRECT_DISPATCH does) and
    // records a direct dispatch of every group (review: groups past a 256-slot guess ran nothing).
    [Fact]
    public void AnIndirectDispatchRunsTheGroupsTheGpuCounted()
    {
        var host = new RecordingRenderHost { LocalDataShareSpillCapacity = 4 };
        var pipelines = new FakePipelineProvider { Compute = Compute(Program(spill: true)) };
        const ulong arguments = RecordingRenderHost.MemoryBase + 0x1000;
        Assert.True(host.GuestMemory.TryWrite(arguments, [3, 0, 0, 0, 2, 0, 0, 0, 5, 0, 0, 0]));

        new RenderExecutor(host, pipelines).Dispatch(1, Banks(), 0, 0, 0, 0x41, arguments);

        Assert.Contains("lds spill 30 slots 4", host.Calls);
        AssertEveryGroupRunsOnce(host.Calls, 3, 2, 5, 4);
        Assert.Equal(1, host.GuestReads);
    }

    // With the indirect argument guard on (#1203), a spilled program's GPU-written counts are still read on the CPU and
    // run as chunked direct dispatches: never GuardIndirectDispatch -> DispatchIndirect, so never the recorder's fatal on
    // GPU-counted groups. Counts past the device's maxComputeWorkGroupCount on any axis run nothing, as the guard runs
    // nothing for them, and an indirect dispatch of a program that keeps LDS in shared memory still takes the guard.
    [Fact]
    public void WithTheIndirectGuardASpilledIndirectDispatchRunsItsCpuReadGroupsInChunks()
    {
        var host = new RecordingRenderHost { LocalDataShareSpillCapacity = 4, GuardsIndirectArguments = true };
        var pipelines = new FakePipelineProvider { Compute = Compute(Program(spill: true)) };
        const ulong arguments = RecordingRenderHost.MemoryBase + 0x1000;
        Assert.True(host.GuestMemory.TryWrite(arguments, [3, 0, 0, 0, 2, 0, 0, 0, 5, 0, 0, 0]));

        new RenderExecutor(host, pipelines).Dispatch(1, Banks(), 0, 0, 0, 0x41, arguments);

        Assert.Contains("lds spill 30 slots 4", host.Calls);
        AssertEveryGroupRunsOnce(host.Calls, 3, 2, 5, 4);
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("guard_dispatch", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("dispatch_indirect", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(17u, 1u, 1u)]
    [InlineData(1u, 17u, 1u)]
    [InlineData(1u, 1u, 17u)]
    public void WithTheIndirectGuardASpilledIndirectDispatchPastTheDeviceGroupLimitRunsNothing(uint x, uint y, uint z)
    {
        var host = new RecordingRenderHost
        {
            LocalDataShareSpillCapacity = 4, GuardsIndirectArguments = true, MaxComputeWorkGroupCount = (16, 16, 16),
        };
        var pipelines = new FakePipelineProvider { Compute = Compute(Program(spill: true)) };
        const ulong arguments = RecordingRenderHost.MemoryBase + 0x1000;
        Assert.True(host.GuestMemory.TryWrite(arguments, [.. BitConverter.GetBytes(x), .. BitConverter.GetBytes(y), .. BitConverter.GetBytes(z)]));

        new RenderExecutor(host, pipelines).Dispatch(1, Banks(), 0, 0, 0, 0x41, arguments);

        Assert.Equal(1, host.GuestReads);
        AssertRunsNothing(host.Calls);
    }

    // A packet's group counts past the device's group count are not a grid the host can run whole either: nothing of the
    // dispatch runs, and nothing of it is consumed or recorded first.
    [Fact]
    public void ASpilledDirectDispatchPastTheDeviceGroupLimitRunsNothing()
    {
        var host = new RecordingRenderHost { LocalDataShareSpillCapacity = 4, MaxComputeWorkGroupCount = (16, 16, 16) };
        var pipelines = new FakePipelineProvider { Compute = Compute(Program(spill: true)) };

        new RenderExecutor(host, pipelines).Dispatch(1, Banks(), 3, 17, 1, 0x41);

        AssertRunsNothing(host.Calls);
    }

    // The same through a deferred direct dispatch (AGC's dispatch runs): the record runs nothing.
    [Fact]
    public void ASpilledDeferredDispatchPastTheDeviceGroupLimitRunsNothing()
    {
        var host = new RecordingRenderHost { LocalDataShareSpillCapacity = 4, MaxComputeWorkGroupCount = (16, 16, 16) };
        var compute = Compute(Program(spill: true));
        var executor = new RenderExecutor(host, new FakePipelineProvider { Compute = compute });

        var record = executor.ResolveDeferredDispatch(1, Banks().Shader.Compute, 3, 17, 1, 0x41, compute, serialOnly: true);

        Assert.NotNull(record);
        Assert.True(record.Skipped);
        Record(host, record);
        AssertRunsNothing(host.Calls);
    }

    // Review5 #1: group counts the CPU knows past the device's group count are rejected before anything of the dispatch
    // happens, for every program (not only one whose LDS is in device memory): the program is not even resolved (so no
    // CPU evaluation can consume it), and nothing is decoded, reserved, bound or recorded.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADirectDispatchPastTheDeviceGroupLimitIsRejectedBeforeItsProgramIsResolved(bool spill)
    {
        var host = new RecordingRenderHost { LocalDataShareSpillCapacity = 4, MaxComputeWorkGroupCount = (16, 16, 16) };
        var pipelines = new FakePipelineProvider { Compute = Compute(Program(spill)) };

        new RenderExecutor(host, pipelines).Dispatch(1, Banks(), 3, 17, 1, 0x41);

        Assert.DoesNotContain(pipelines.Calls, call => call.StartsWith("get_compute_program", StringComparison.Ordinal));
        AssertRunsNothing(host.Calls);
    }

    // An indirect dispatch whose record the command stream fetched (the bytes the GPU will read) has counts the CPU knows:
    // past the limit, it runs nothing either, without the guard pass.
    [Fact]
    public void AnIndirectDispatchWhoseFetchedRecordIsPastTheDeviceGroupLimitRunsNothing()
    {
        var host = new RecordingRenderHost { GuardsIndirectArguments = true, MaxComputeWorkGroupCount = (16, 16, 16) };
        var pipelines = new FakePipelineProvider { Compute = Compute(Program(spill: false)) };
        var executor = new RenderExecutor(host, pipelines)
        {
            IndirectArguments = new SharpEmu.Libs.Gpu.GpuCommands.IndirectArgumentWindow(new SharpEmu.Libs.Tests.Gpu.GpuCommands.RecordingCommandStreamHost())
            {
                DispatchOperand = [3, 0, 0, 0, 17, 0, 0, 0, 1, 0, 0, 0],
            },
        };

        executor.Dispatch(1, Banks(), 0, 0, 0, 0x41, RecordingRenderHost.MemoryBase + 0x1000);

        Assert.DoesNotContain(pipelines.Calls, call => call.StartsWith("get_compute_program", StringComparison.Ordinal));
        AssertRunsNothing(host.Calls);
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("dispatch_indirect", StringComparison.Ordinal));
    }

    // A deferred direct dispatch of any program runs nothing for such counts, decided before it is decoded; the dispatch runs
    // do not even defer it (ExceedsDeviceGroups), so Dispatch rejects it before its program is rebound.
    [Fact]
    public void ADeferredDispatchPastTheDeviceGroupLimitRunsNothingForAnyProgram()
    {
        var host = new RecordingRenderHost { MaxComputeWorkGroupCount = (16, 16, 16) };
        var compute = Compute(Program(spill: false));
        var executor = new RenderExecutor(host, new FakePipelineProvider { Compute = compute });
        var registers = Banks().Shader.Compute;

        var record = executor.ResolveDeferredDispatch(1, registers, 3, 17, 1, 0x41, compute, serialOnly: true);

        Assert.True(record!.Skipped);
        Assert.True(RenderExecutor.ExceedsDeviceGroups(registers, 0x41, 3, 17, 1, (16, 16, 16)));
        Assert.False(RenderExecutor.ExceedsDeviceGroups(registers, 0x41, 3, 16, 1, (16, 16, 16)));
        Assert.False(RenderExecutor.ExceedsDeviceGroups(registers, 0x61, 3, 17, 1, (16, 16, 16)));
        Record(host, record);
        AssertRunsNothing(host.Calls);
    }

    // Thread counts are not group counts: the groups a direct dispatch of thread counts converts to are clamped to the
    // device's group count, as the GPU conversion clamps them, instead of reaching vkCmdDispatch past the limit.
    [Fact]
    public void ADirectThreadCountDispatchIsClampedToTheDeviceGroupCount()
    {
        var host = new RecordingRenderHost { MaxComputeWorkGroupCount = (16, 16, 16) };
        var pipelines = new FakePipelineProvider { Compute = Compute(Program(spill: false)) };
        var banks = Banks();
        banks.Shader.Compute.ThreadsX = 64;
        banks.Shader.Compute.ThreadsY = 1;
        banks.Shader.Compute.ThreadsZ = 1;

        new RenderExecutor(host, pipelines).Dispatch(1, banks, 64 * 20, 1, 1, 0x61);

        Assert.Contains("dispatch 16 1 1", host.Calls);
        Assert.DoesNotContain("dispatch 20 1 1", host.Calls);
    }

    // The executor decides the chunk cap from the slots a dispatch would reserve, before it decodes, posts or records it:
    // nothing of the dispatch is reserved either, and the recorder gets a skipped record (its own check, which resets the
    // bindings, never sees the dispatch).
    [Fact]
    public void AnExecutorDispatchOfMoreChunksThanOneRecordsIsRejectedBeforeItIsDecoded()
    {
        var host = new RecordingRenderHost { LocalDataShareSpillCapacity = 512, MaxComputeWorkGroupCount = (uint.MaxValue, uint.MaxValue, uint.MaxValue) };
        var pipelines = new FakePipelineProvider { Compute = Compute(Program(spill: true)) };

        new RenderExecutor(host, pipelines).Dispatch(1, Banks(), 65536, 65536, 65536, 0x41);

        AssertRunsNothing(host.Calls);
        Assert.DoesNotContain("reset_bindings", host.Calls);
    }

    private static void AssertRunsNothing(List<string> calls)
    {
        foreach (var prefix in new[] { "lds spill", "bind_resources", "commit", "dispatch", "guard_dispatch" })
        {
            Assert.DoesNotContain(calls, call => call.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void WithTheIndirectGuardAnIndirectDispatchOfAProgramWithoutSpillTakesTheGuard()
    {
        var host = new RecordingRenderHost { GuardsIndirectArguments = true };
        var pipelines = new FakePipelineProvider { Compute = Compute(Program(spill: false)) };
        const ulong arguments = RecordingRenderHost.MemoryBase + 0x1000;
        Assert.True(host.GuestMemory.TryWrite(arguments, [3, 0, 0, 0, 2, 0, 0, 0, 5, 0, 0, 0]));

        new RenderExecutor(host, pipelines).Dispatch(1, Banks(), 0, 0, 0, 0x41, arguments);

        var guard = host.Calls.FindIndex(call => call.StartsWith("guard_dispatch", StringComparison.Ordinal));
        Assert.InRange(guard, 0, host.Calls.FindIndex(call => call.StartsWith("dispatch_indirect", StringComparison.Ordinal)) - 1);
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("lds spill", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("dispatch_base", StringComparison.Ordinal));
    }

    // The chunks recorded (dispatch_base), as base and group counts.
    private static List<uint[]> Chunks(List<string> calls) => calls
        .Select(call => Regex.Match(call, @"^dispatch_base (\d+) (\d+) (\d+) (\d+) (\d+) (\d+)( after)?$"))
        .Where(match => match.Success)
        .Select(match => Enumerable.Range(1, 6).Select(group => uint.Parse(match.Groups[group].Value)).ToArray())
        .ToList();

    // Threads to groups rounds up without overflow, as the GPU conversion does (review3 #3: 0xFFFFFFFF threads of 64 made
    // 0 groups, and the dispatch was dropped as empty).
    [Theory]
    [InlineData(0u, 64u, 0u)]
    [InlineData(1u, 64u, 1u)]
    [InlineData(64u, 64u, 1u)]
    [InlineData(65u, 64u, 2u)]
    [InlineData(4_194_304u, 64u, 65_536u)]
    [InlineData(uint.MaxValue, 64u, 67_108_864u)]
    [InlineData(uint.MaxValue, 0u, uint.MaxValue)]
    public void ThreadsBecomeGroupsWithoutOverflow(uint threads, uint groupSize, uint groups) =>
        Assert.Equal(groups, RenderExecutor.GroupsFromThreads(threads, groupSize));

    // 4,194,304 threads of 64 are 65,536 groups in X, one past a device that dispatches 65,535: the chunks stay within the
    // device's group count on every axis (vkCmdDispatchBase: base + count <= maxComputeWorkGroupCount), as the GPU thread
    // count conversion clamps (review3 #3).
    [Fact]
    public void ChunksStayWithinTheDevicesGroupCount()
    {
        var host = new RecordingRenderHost { LocalDataShareSpillCapacity = 512, MaxComputeWorkGroupCount = (65535, 7, 3) };
        var calls = Record(host, Dispatch(Program(spill: true), RenderExecutor.GroupsFromThreads(4_194_304, 64), 9, 1));

        var chunks = Chunks(calls);
        Assert.NotEmpty(chunks);
        Assert.All(chunks, chunk =>
        {
            Assert.InRange((ulong)chunk[0] + chunk[3], 1UL, 65535UL);
            Assert.InRange((ulong)chunk[1] + chunk[4], 1UL, 7UL);
            Assert.InRange((ulong)chunk[2] + chunk[5], 1UL, 3UL);
        });
        Assert.Equal(65535UL * 7, chunks.Aggregate(0UL, (sum, chunk) => sum + (ulong)chunk[3] * chunk[4] * chunk[5]));
        Assert.Contains($"lds spill {65535UL * 7} slots 512", calls);
    }

    // A valid grid of 513 x 4096 groups needs 8192 chunks of 512 slots: every group runs (review4 #2: the recorder stopped
    // after 4096 chunks, leaving half the rows unwritten).
    [Fact]
    public void AGridOfManyChunksRunsEveryGroup()
    {
        var host = new RecordingRenderHost { LocalDataShareSpillCapacity = 512 };
        var calls = Record(host, Dispatch(Program(spill: true), 513, 4096, 1));

        Assert.Equal(8192, Chunks(calls).Count);
        AssertEveryGroupRunsOnce(calls, 513, 4096, 1, 512);
    }

    // The largest grid a device dispatches would be billions of chunks: a dispatch that needs more than one records runs
    // nothing, decided before it reserves slots, before its first chunk and before its bindings.
    [Fact]
    public void ADispatchOfMoreChunksThanOneRecordsRunsNothing()
    {
        var host = new RecordingRenderHost { LocalDataShareSpillCapacity = 512, MaxComputeWorkGroupCount = (uint.MaxValue, uint.MaxValue, uint.MaxValue) };
        var calls = Record(host, Dispatch(Program(spill: true), uint.MaxValue, uint.MaxValue, uint.MaxValue));

        foreach (var prefix in new[] { "lds spill", "bind_resources", "commit", "dispatch" })
        {
            Assert.DoesNotContain(calls, call => call.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    // Two dispatches use the same slots: the second waits for the first with a barrier (and is never a replay of it, whose
    // descriptor could hold a smaller buffer).
    [Fact]
    public void ConsecutiveDispatchesThatUseTheSlotsAreOrderedByABarrier()
    {
        var program = Program(spill: true);
        var calls = RecordTwo(Dispatch(program, 1, 1, 1), Dispatch(program, 1, 1, 1));

        var second = calls.LastIndexOf("dispatch 1 1 1");
        Assert.InRange(calls.IndexOf("write_hazard_barrier"), calls.IndexOf("dispatch 1 1 1") + 1, second - 1);
        Assert.Equal(2, Count(calls, "commit Compute"));
        Assert.DoesNotContain(calls, call => call.StartsWith("replay_dispatch", StringComparison.Ordinal));
    }

    [Fact]
    public void AProgramWhoseLdsFitsReservesNothing()
    {
        var program = Program(spill: false);
        var calls = RecordTwo(Dispatch(program, 1, 1, 1), Dispatch(program, 1, 1, 1));

        Assert.DoesNotContain(calls, call => call.StartsWith("lds spill", StringComparison.Ordinal));
        Assert.DoesNotContain("write_hazard_barrier", calls);
    }
}
