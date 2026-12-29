// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

// A deleted image keeps its memory until the GPU is done with the batch it was deleted in.
[Collection(SchedulingStateCollection.Name)]
public sealed class DestroyedImageReclaimTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public DestroyedImageReclaimTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    [Fact]
    public void ManyDeletedImagesReturnTheirMemoryBetweenTwoDrawsOfABatch()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var images = harness.Images;
        var scheduler = harness.Scheduler;
        var first = Color32(harness.MapBacked(0x10000, ReadWrite));
        var second = Color32(harness.MapBacked(0x10000, ReadWrite));
        var (firstId, secondId) = (harness.Acquire(ref first), harness.Acquire(ref second));
        // Any deleted byte is many.
        images.SetCollectionThresholds(1, 1, ulong.MaxValue, 0);

        void PrepareADrawInTheSameBatch()
        {
            presenter.SetField("_batchDrawCount", 1);
            presenter.RenderHost.BeginPreparation().Dispose();
        }

        presenter.Run(() =>
        {
            presenter.RenderHost.BeginPreparation().Dispose();
            images.DeleteImageForTest(firstId);
            Assert.NotNull(images.Owner(firstId));
            PrepareADrawInTheSameBatch();
            Assert.Null(images.Owner(firstId));

            // A slice cut ahead of the stream still names the second image: the first reclaim cannot free it, and the draws
            // until the slice joins do not wait for the GPU again.
            var cut = scheduler.BeginSliceCut();
            images.DeleteImageForTest(secondId);
            var tick = scheduler.CurrentTick;
            PrepareADrawInTheSameBatch();
            Assert.Equal(tick + 1, scheduler.CurrentTick);
            PrepareADrawInTheSameBatch();
            Assert.Equal(tick + 1, scheduler.CurrentTick);
            Assert.NotNull(images.Owner(secondId));
            scheduler.NoteSliceJoined(cut);
        });
        Assert.Empty(fatal.Messages);
        harness.Finish();
        Assert.Null(images.Owner(secondId));
        harness.Shutdown();
    }

    [Fact]
    public void NearTheBudgetFewerDeletedBytesAreMany()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var pending = typeof(GuestImageCache).GetField("_pendingDestroyBytes", BindingFlags.NonPublic | BindingFlags.Instance)!;
        pending.SetValue(harness.Images, 256L << 20);
        harness.Images.ExpireParkedImagesForTest(0, 0, nearBudget: false);
        Assert.False(harness.Images.HoldsManyDestroyedImages);
        harness.Images.ExpireParkedImagesForTest(0, 0, nearBudget: true);
        Assert.True(harness.Images.HoldsManyDestroyedImages);
        pending.SetValue(harness.Images, 0L);
    }
}
