// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// A scene brings hundreds of programs at once: they are prepared beside each other.
[Collection(SchedulingStateCollection.Name)]
public sealed class NewProgramsTests : IDisposable
{
    private const ulong VertexCode = PipelineTestGuest.MemoryBase + 0x1000;
    private const ulong PixelCode = PipelineTestGuest.MemoryBase + 0x2000;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly FatalScope _fatal = new();

    public void Dispose() => _fatal.Dispose();

    [Fact]
    public void OneProgramsTranslationDoesNotHoldAnother()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var held = Environment.CurrentManagedThreadId;
        var released = false;
        var guest = new PipelineTestGuest(_ =>
        {
            if (Environment.CurrentManagedThreadId != held) return [];
            started.Set();
            released = release.Wait(Patience);
            return [];
        });
        guest.RegisterProgram(VertexCode, PipelineTestGuest.MemoryBase + 0x8000, PipelineTestGuest.EndProgram);
        guest.RegisterProgram(PixelCode, PipelineTestGuest.MemoryBase + 0x8100, [0xBF800000, .. PipelineTestGuest.EndProgram]);
        void Compile(ulong code)
        {
            var cursor = 0u;
            Assert.True(guest.Programs.GetOrCompile(guest.Source(code, ShaderStage.Compute, []), PipelineTestGuest.ComputeOptions(), ref cursor, out _).IsValid);
        }

        var other = Task.Run(() =>
        {
            Assert.True(started.Wait(Patience));
            Compile(PixelCode);
            release.Set();
        });
        Compile(VertexCode);
        other.GetAwaiter().GetResult();
        Assert.True(released, "The second program waited for the first one's translation.");
        Assert.Equal(2, guest.Programs.ProgramCount);
    }
}
