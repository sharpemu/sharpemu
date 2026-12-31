// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

[Collection(SchedulingStateCollection.Name)]
public sealed class GuestContentWatchFaultTests
{
    private const string WorkerEnvironmentVariable = "SHARPEMU_CONTENT_WATCH_WORKER";
    private const GuestPageProtection ReadWrite = GuestPageProtection.Read | GuestPageProtection.Write;

    [Fact]
    public async Task GuestStoresGoThroughWhileThePageIsWatchedAgain()
    {
        if (!GuestFaultWorker.CanRun)
        {
            return;
        }

        if (GuestFaultWorker.IsWorker(WorkerEnvironmentVariable))
        {
            RunGuest();
            return;
        }

        await GuestFaultWorker.RunIsolatedAsync(WorkerEnvironmentVariable, typeof(GuestContentWatchFaultTests), nameof(GuestStoresGoThroughWhileThePageIsWatchedAgain));
    }

    private static void RunGuest()
    {
        using var vulkan = HeadlessVulkan.TryCreate();
        if (!GatePrerequisites.Ready(vulkan))
        {
            GuestFaultWorker.Report(GuestFaultWorker.Skipped, "no Vulkan device");
            return;
        }

        using var harness = new CacheHarness(vulkan);
        using var fatal = new FatalScope();
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            using var guest = new SyntheticGuest(harness, "content-watch-worker");
            var watched = harness.MapBacked(0x10000, ReadWrite);
            var watch = harness.Gpu.WatchContents(watched, 0x4000);
            Assert.NotNull(watch);
            Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(watched + 0x3000));
            guest.Write(watched + 0x3008, 0x1234);
            Assert.False(watch.Holds);
            Assert.Equal(0x1234UL, guest.Read(watched + 0x3008));
            Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(watched));

            for (var round = 0; round < 12; round++)
            {
                var stop = false;
                var arming = new Thread(() =>
                {
                    for (var turn = 0UL; !Volatile.Read(ref stop); turn++) _ = harness.Gpu.WatchContents(watched + turn % 3 * 0x1000, 0x2000);
                }) { IsBackground = true };
                arming.Start();
                var outcomes = guest.Race(4, write: true, watched + 0x1008, thread => (ulong)thread + 1);
                Volatile.Write(ref stop, true);
                arming.Join();
                Assert.All(outcomes, outcome => Assert.True(outcome.Ok, outcome.Error));
                Assert.InRange(guest.Read(watched + 0x1008), 1UL, 4UL);
            }

            harness.Shutdown();
            GuestFaultWorker.Report(GuestFaultWorker.Completed, GuestGpuMemoryHook.GetSummary());
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }
    }
}
