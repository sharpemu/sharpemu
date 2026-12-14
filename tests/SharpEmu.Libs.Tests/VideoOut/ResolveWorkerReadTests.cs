// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class ResolveWorkerReadTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public ResolveWorkerReadTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreparingWordReadsMakesARoundTripOnlyForTheCommandThreadsOwnReads(bool workerResolve)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var host = (ICommandStreamHost)presenter.Instance;
        var region = presenter.Harness.MapBacked(0x200000, GuestPageProtection.Read | GuestPageProtection.Write);
        ulong[] words = [region, region + 0x100000];
        presenter.SetField("_preparedWords", new ulong[64]);
        var publications = presenter.GetField<PendingGuestPublications>("_guestPublications");
        foreach (var word in words)
        {
            publications.Add(0, word, sizeof(uint));
        }

        presenter.Run(() =>
        {
            using var cutter = new ShortSliceTests.Cutter(presenter);
            cutter.BindToPresenter();
            var thread = presenter.GetField<object>("_commandThread");
            bool Queued() => (bool)thread.GetType().GetProperty("HasWork")!.GetValue(thread)!;
            var prepare = Task.Run(() => cutter.AsProducer(() =>
            {
                if (workerResolve) host.BeginStrictWorkerResolve(1, new ResolveReadLog());
                try
                {
                    ((IShaderPipelineHost)presenter.Instance).PrepareGuestWordReads(words);
                }
                finally
                {
                    if (workerResolve) host.EndWorkerResolve();
                }
            }));

            Assert.True(SpinWait.SpinUntil(() => prepare.IsCompleted || Queued(), TimeSpan.FromSeconds(10)));
            var roundTrip = Queued();
            if (roundTrip)
            {
                cutter.Run();
            }

            Assert.True(prepare.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal(!workerResolve, roundTrip);
        });
    }

    // A compute ticket's take checks again only the reads its worker logged, so a read the worker cannot serve refuses the
    // ticket; a draw's worker still reports the failed read to the resource materializer.
    [Fact]
    public void AReadAWorkerCannotServeRefusesATicketButNotADraw()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var (first, granule, _) = presenter.Harness.MapBackedSandwich();
        var hole = first + granule;
        var host = (ICommandStreamHost)presenter.Instance;
        var reader = (IShaderPipelineHost)presenter.Instance;

        var drawReads = new ResolveReadLog();
        host.BeginWorkerResolve(5, drawReads);
        try
        {
            Assert.False(reader.TryReadGuestWord(hole, out _));
        }
        finally
        {
            host.EndWorkerResolve();
        }

        var ticketReads = new ResolveReadLog();
        host.BeginWorkerResolve(long.MaxValue, ticketReads);
        try
        {
            var refusal = Assert.Throws<SerialResolveRequiredException>(() => reader.TryReadGuestWord(hole, out _));
            Assert.Equal("ticket read unreadable", refusal.Message);
        }
        finally
        {
            host.EndWorkerResolve();
        }

        Assert.Equal(0, drawReads.Count);
        Assert.Equal(0, ticketReads.Count);
    }
}
