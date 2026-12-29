// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// With DeferLinking a linked program links and translates on a worker. A draw or dispatch (TryGetProgramForOperation) waits
// for that work with the guest clock held instead of being skipped; a runtime-record caller's ready program serves without
// a wait while its newer program links; and a refused program keeps the rejection a link on the command stream reports.
[Collection(SchedulingStateCollection.Name)]
public sealed class DeferredLinkingWaitTests : IDisposable
{
    private const ulong Caller = PipelineTestGuest.MemoryBase + 0x1000;
    private const ulong Header = PipelineTestGuest.MemoryBase + 0x8000;
    private const ulong Table = PipelineTestGuest.MemoryBase + 0x10000;
    private const ulong Callee = PipelineTestGuest.MemoryBase + 0x20000;
    private static readonly uint[] CallerCode =
        [0xF4280400, 125u << 25, 0xBF8C0000, 0xBE8E0310, 0xBE8F0311, 0xBE900312, 0xBE910313, 0xBE8E210E, 0xBF810000];
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SharpEmuTests", Guid.NewGuid().ToString("N"));

    public DeferredLinkingWaitTests() => _ = UnavailableProgramTally.TakeReport();

    [Fact]
    public void AnOperationWaitsForItsProgramsLinkAndTranslationWithTheGuestClockHeld()
    {
        using var fatal = new FatalScope();
        const int translationMilliseconds = 300;
        var testThread = Environment.CurrentManagedThreadId;
        var translationThread = -1;
        var guest = CreateGuest(_ =>
        {
            Volatile.Write(ref translationThread, Environment.CurrentManagedThreadId);
            Thread.Sleep(translationMilliseconds);
            return [];
        });
        var programs = new ShaderProgramCache(guest.Context, guest.Compiler, guest.Host) { DeferLinking = true };
        var source = guest.Source(Caller, ShaderStage.Compute, PipelineTestGuest.BufferDescriptor(Table, 16, 1, 0));
        var cursor = 0u;
        var realStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var guestStart = GuestClockHold.GuestStopwatchTicks();

        Assert.True(programs.TryGetProgramForOperation(source, PipelineTestGuest.ComputeOptions(32), strictShaders: true,
            ref cursor, out _, out var stage, out var rejection), rejection);

        var real = System.Diagnostics.Stopwatch.GetTimestamp() - realStart;
        var guestElapsed = GuestClockHold.GuestStopwatchTicks() - guestStart;
        Assert.Equal([0x3000ul], stage.CallArguments!);
        var request = Assert.Single(guest.Compiler.Requests);
        Assert.DoesNotContain(request.Program.Instructions, instruction => instruction.Opcode == "SSwappcB64");
        // One wait for the link and one for the translation it resolved into, which ran on another thread.
        var report = UnavailableProgramTally.TakeReport();
        Assert.Contains(" waits=2 ", report);
        var duration = Assert.Single(report!.Split(' '), field => field.StartsWith("wait_ms=", StringComparison.Ordinal));
        Assert.True(decimal.TryParse(duration.AsSpan("wait_ms=".Length), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var milliseconds) && milliseconds > 0, duration);
        Assert.NotEqual(-1, Volatile.Read(ref translationThread));
        Assert.NotEqual(testThread, Volatile.Read(ref translationThread));
        var translationTicks = System.Diagnostics.Stopwatch.Frequency * translationMilliseconds / 1000;
        Assert.True(real >= translationTicks * 9 / 10, $"real={real} translation={translationTicks}");
        // The guest clock stood still while the operation waited for the translation.
        if (GuestClockHold.CompileHolds)
            Assert.True(guestElapsed < real - translationTicks * 2 / 3, $"guest={guestElapsed} real={real}");

        // The program is ready now: the next operation resolves it without a wait.
        cursor = 0;
        Assert.True(programs.TryGetProgramForOperation(source, PipelineTestGuest.ComputeOptions(32), strictShaders: true,
            ref cursor, out _, out _, out rejection), rejection);
        Assert.DoesNotContain(" waits=", UnavailableProgramTally.TakeReport() ?? "");
        Assert.Single(guest.Compiler.Requests);
    }

    [Fact]
    public void ARuntimeRecordCallersReadyProgramServesWithoutAWaitWhileItsNewerProgramLinks()
    {
        using var fatal = new FatalScope();
        var guest = new PipelineTestGuest(CompileSpirv);
        guest.Host.RuntimeCallRecordsSupported = true;
        guest.RegisterProgram(Caller, Header, CallerCode);
        guest.WriteWords(Callee, 0xBF800000, 0xBE80200E);
        guest.WriteWords(Table, unchecked((uint)Callee), (uint)(Callee >> 32), 0x3000, 0);
        var programs = new ShaderProgramCache(guest.Context, guest.Compiler, guest.Host) { DeferLinking = true };
        UseIsolatedCallUnion(guest, programs);
        programs.TryComputePipeline = (_, _, _) => true;
        var source = guest.Source(Caller, ShaderStage.Compute, PipelineTestGuest.BufferDescriptor(Table, 16, 1, 0));
        (ulong Served, LinkedCompileFallback? Fallback) Operation()
        {
            var cursor = 0u;
            Assert.True(programs.TryGetProgramForOperation(source, PipelineTestGuest.ComputeOptions(32), strictShaders: true,
                ref cursor, out var program, out var stage, out var rejection), rejection);
            return (program.Id, stage.CompileFallback);
        }

        // The caller's first program has nothing to fall back to: its operation waits for the link and the translation.
        var first = Operation();
        Assert.Null(first.Fallback);
        Assert.Contains(" waits=2 ", UnavailableProgramTally.TakeReport());

        // New callee code links a newer program on a worker, and the ready program serves at once.
        guest.WriteWords(Callee, 0xBF800001, 0xBE80200E);
        var linking = Operation();
        Assert.Equal(first.Served, linking.Served);
        Assert.Equal("link", linking.Fallback?.Reason);
        Assert.DoesNotContain(" waits=", UnavailableProgramTally.TakeReport() ?? "");

        // It keeps serving while the newer program links and translates, until the newer one is ready. No operation waits.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var served = linking;
        while (served.Served == first.Served && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(1);
            served = Operation();
        }

        Assert.NotEqual(first.Served, served.Served);
        Assert.Null(served.Fallback);
        Assert.DoesNotContain(" waits=", UnavailableProgramTally.TakeReport() ?? "");
    }

    // What a dispatch that ran nothing would have set up is missing for the rest of the session.
    [Fact]
    public void ACallerWhoseReadyProgramCannotServeWaitsForItsSmallModule()
    {
        using var fatal = new FatalScope();
        var guest = new PipelineTestGuest(CompileSpirv);
        guest.Host.RuntimeCallRecordsSupported = true;
        guest.RegisterProgram(Caller, Header, CallerCode);
        guest.WriteWords(Callee, 0xBF800000, 0xBE80200E);
        guest.WriteWords(Table, unchecked((uint)Callee), (uint)(Callee >> 32), 0x3000, 0);
        var programs = new ShaderProgramCache(guest.Context, guest.Compiler, guest.Host) { DeferLinking = true };
        UseIsolatedCallUnion(guest, programs);
        var ready = true;
        programs.TryComputePipeline = (_, _, _) => ready;
        programs.SmallModuleCompile = _ => Task.Delay(20).ContinueWith(_ => { ready = true; }, TaskScheduler.Default);
        var source = guest.Source(Caller, ShaderStage.Compute, PipelineTestGuest.BufferDescriptor(Table, 16, 1, 0));
        ulong Operation()
        {
            var cursor = 0u;
            Assert.True(programs.TryGetProgramForOperation(source, PipelineTestGuest.ComputeOptions(32), strictShaders: true,
                ref cursor, out var program, out _, out var rejection), rejection);
            return program.Id;
        }

        var first = Operation();
        guest.WriteWords(Callee, 0xBF800001, 0xBE80200E);
        ready = false;
        Assert.NotEqual(first, Operation());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARefusedProgramKeepsTheRejectionOfALinkOnTheCommandStream(bool strict)
    {
        using var fatal = new FatalScope();
        var guest = CreateGuest();
        // The callee writes its return register: the link refuses it.
        guest.WriteWords(Callee, 0xBE8E0380, 0xBE80200E);
        var source = guest.Source(Caller, ShaderStage.Compute, PipelineTestGuest.BufferDescriptor(Table, 16, 1, 0));
        var programs = new ShaderProgramCache(guest.Context, guest.Compiler, guest.Host) { DeferLinking = true };
        var cursor = 0u;
        if (strict)
        {
            var error = Assert.Throws<SchedulerFatalException>(() => programs.TryGetProgramForOperation(source,
                PipelineTestGuest.ComputeOptions(32), true, ref cursor, out _, out _, out _));
            Assert.Contains("changes its return address", error.Message);
        }
        else
        {
            var synchronousCursor = 0u;
            Assert.False(guest.Programs.TryGetProgram(source, PipelineTestGuest.ComputeOptions(32), false,
                ref synchronousCursor, out _, out _, out var synchronous));
            Assert.Contains("changes its return address", synchronous);
            Assert.False(programs.TryGetProgramForOperation(source, PipelineTestGuest.ComputeOptions(32), false,
                ref cursor, out _, out _, out var rejection));
            Assert.Equal(synchronous, rejection);
        }

        // The operation waited for the link that refused the program, and nothing was translated or compiled.
        Assert.Contains(" waits=1 ", UnavailableProgramTally.TakeReport());
        Assert.Empty(guest.Compiler.Requests);
        Assert.Empty(guest.Host.Modules);
        Assert.Equal(0u, cursor);
    }

    private static PipelineTestGuest CreateGuest(Func<ShaderCompileRequest, byte[]>? compile = null)
    {
        var guest = new PipelineTestGuest(compile);
        guest.RegisterProgram(Caller, Header, CallerCode);
        guest.WriteWords(Callee, 0xBF800000, 0xBE80200E);
        guest.WriteWords(Table, unchecked((uint)Callee), (uint)(Callee >> 32), 0x3000, 0);
        return guest;
    }

    // Runtime linking loads the callees kept for the caller before its first link: this test keeps them under its own
    // directory, so it never reads or writes the user's shader cache.
    private void UseIsolatedCallUnion(PipelineTestGuest guest, ShaderProgramCache programs)
    {
        var path = Path.Combine(_directory, "callees.bin");
        var decoded = ShaderFunctionReader.Read(Callee, guest.Host.TryReadGuestWord);
        Assert.True(decoded.Complete, decoded.Error);
        var source = guest.Source(Caller, ShaderStage.Compute, PipelineTestGuest.BufferDescriptor(Table, 16, 1, 0));
        var callee = new UnitedCallee(new ShaderCallTarget(Callee, 0, decoded.Program),
            System.Security.Cryptography.SHA256.HashData(decoded.Bytes), decoded.Runs);
        // The caller's s_swappc is word 7 (pc 28).
        new ShaderCallUnionStore(path).Save(ShaderStage.Compute, source.Hash, new Dictionary<uint, UnitedCallee[]> { [28] = [callee] });
        var field = typeof(ShaderProgramCache).GetField("_callUnionStore",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(programs, new ShaderCallUnionStore(path));
    }

    private static byte[] CompileSpirv(ShaderCompileRequest request)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
