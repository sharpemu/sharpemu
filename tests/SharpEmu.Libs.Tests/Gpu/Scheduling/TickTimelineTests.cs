// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Scheduling;

[Collection(SchedulingStateCollection.Name)]
public sealed class TickTimelineTests
{
    private readonly FakeTickDevice _device = new();

    [Fact]
    public void StartsAtTickOneAndHandsTicksOutInOrder()
    {
        var timeline = new TickTimeline(_device);

        Assert.Equal(1UL, timeline.CurrentTick);
        Assert.Equal(0UL, timeline.CompletedTick);
        Assert.True(timeline.IsTickComplete(0));
        Assert.False(timeline.IsTickComplete(1));
        Assert.Equal(1UL, timeline.ReserveTick());
        Assert.Equal(2UL, timeline.ReserveTick());
        Assert.Equal(3UL, timeline.CurrentTick);
        Assert.Equal(_device.TimelineHandle, timeline.Handle);
    }

    [Fact]
    public void RefreshNeverMovesTheKnownTickBackward()
    {
        var timeline = new TickTimeline(_device);
        _device.Complete(5);
        timeline.RefreshCompletedTick();
        Assert.Equal(5UL, timeline.CompletedTick);

        _device.Rewind(3);
        timeline.RefreshCompletedTick();
        Assert.Equal(5UL, timeline.CompletedTick);

        _device.Complete(6);
        var workers = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            for (var i = 0; i < 1000; i++)
            {
                timeline.RefreshCompletedTick();
            }
        })).ToArray();
        foreach (var worker in workers)
        {
            worker.Start();
        }

        foreach (var worker in workers)
        {
            worker.Join();
        }

        Assert.Equal(6UL, timeline.CompletedTick);
    }

    [Fact]
    public async Task WaitReturnsEarlyWhenKnownOrAfterRefreshAndOtherwiseWaitsOnTheDevice()
    {
        var timeline = new TickTimeline(_device);
        _device.Complete(2);
        timeline.RefreshCompletedTick();
        var reads = _device.Log.Length;

        timeline.Wait(1);
        Assert.Equal(reads, _device.Log.Length);

        _device.Complete(3);
        timeline.Wait(3);
        Assert.Equal(new[] { "read" }, _device.Log.Skip(reads));
        Assert.DoesNotContain("wait 3", _device.Log);

        var waiter = Task.Run(() => timeline.Wait(4));
        Assert.True(SchedulingTestSupport.WaitUntil(() => _device.Log.Contains("wait 4")));
        Assert.False(await SchedulingTestSupport.CompletesWithin(waiter, 50));
        _device.Complete(4);
        Assert.True(await SchedulingTestSupport.CompletesWithin(waiter, 5000));
        Assert.Equal(4UL, timeline.CompletedTick);
    }

    [Fact]
    public void WaitReportsADeviceFailureAsFatal()
    {
        using var fatal = new FatalScope();
        var timeline = new TickTimeline(_device);
        _device.FailWait = true;

        Assert.Throws<SchedulerFatalException>(() => timeline.Wait(1));
        Assert.Equal("vkWaitSemaphores failed: VK_ERROR_DEVICE_LOST, tick=1", fatal.Messages.Single());
    }

    [Fact]
    public async Task TryWaitEndsWithTheTickAndReportsADeviceFailureWithoutStopping()
    {
        using var fatal = new FatalScope();
        var timeline = new TickTimeline(_device);
        var waiter = Task.Run(() => timeline.TryWait(1));
        Assert.False(await SchedulingTestSupport.CompletesWithin(waiter, 50));
        _device.Complete(1);
        Assert.True(await waiter.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1UL, timeline.CompletedTick);

        _device.FailWait = true;
        Assert.True(timeline.TryWait(1));
        Assert.False(timeline.TryWait(2));
        Assert.Empty(fatal.Messages);
    }

    [Fact]
    public void RejectedReadbackBatchLeavesOnlyAcceptedSignalsWaitable()
    {
        using var fatal = new FatalScope();
        var signals = new VulkanAsyncReadback.SubmissionSignals();
        signals.Submitted(Result.Success, 1);
        var first = signals.Next(0);
        var last = signals.Next(1);
        Assert.Throws<SchedulerFatalException>(() => signals.Submitted(Result.ErrorOutOfDeviceMemory, last, batch: true));
        Assert.Equal(1UL, signals.Accepted);
        signals.ThrowIfRejected(1);
        Assert.Throws<SchedulerFatalException>(() => signals.ThrowIfRejected(first));
        Assert.Throws<SchedulerFatalException>(() => signals.ThrowIfRejected(last));
        Assert.Throws<SchedulerFatalException>(() => signals.Next(0));
    }

    [Fact]
    public void ReadbackPollChecksTheDriverResultEvenWhenTheCounterPassedTheTicket()
    {
        using var fatal = new FatalScope();
        Assert.True(VulkanAsyncReadback.CounterReachedTicket(Result.Success, 4, 3));
        Assert.Throws<SchedulerFatalException>(() => VulkanAsyncReadback.CounterReachedTicket(Result.ErrorDeviceLost, 4, 3));
        Assert.Contains("ErrorDeviceLost", Assert.Single(fatal.Messages));
    }

    [Fact]
    public void ReadbackPollDistinguishesAPendingTicketFromDeviceLoss()
    {
        using var fatal = new FatalScope();
        Assert.False(VulkanAsyncReadback.CounterReachedTicket(Result.Success, 2, 3));
        Assert.True(VulkanAsyncReadback.CounterReachedTicket(Result.Success, 3, 3));
        Assert.Throws<SchedulerFatalException>(() => VulkanAsyncReadback.CounterReachedTicket(Result.ErrorDeviceLost, 0, 3));
        Assert.Contains("ErrorDeviceLost", Assert.Single(fatal.Messages));
    }
}
