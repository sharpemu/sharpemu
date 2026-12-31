// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

public sealed class BufferRetirementPolicyTests
{
    [Theory]
    [InlineData(1073741823UL, false, false, 0)]
    [InlineData(1073741824UL, true, false, 32)]
    [InlineData(2147483647UL, true, false, 32)]
    [InlineData(2147483648UL, true, true, 64)]
    public void DefaultThresholdBoundariesPreserveCollectionMode(
        ulong usedMemory, bool expectedCollection, bool expectedDownloads, int expectedLimit)
    {
        var policy = new BufferRetirementPolicy();
        Assert.Equal(expectedCollection, policy.TryBeginCollection(usedMemory, out var plan));
        Assert.Equal(expectedDownloads, plan.DownloadDirtyBuffers);
        Assert.Equal(expectedLimit, plan.MaximumBufferCount);
        Assert.Equal(0UL, plan.LatestEligibleTick);
        Assert.Equal(1UL, policy.CurrentTick);
    }

    [Theory]
    [InlineData(false, 0UL, 0UL)]
    [InlineData(false, 159UL, 0UL)]
    [InlineData(false, 160UL, 0UL)]
    [InlineData(false, 161UL, 1UL)]
    [InlineData(true, 79UL, 0UL)]
    [InlineData(true, 80UL, 0UL)]
    [InlineData(true, 81UL, 1UL)]
    public void IdleCollectionCallsAdvanceAgeWithoutUnderflow(
        bool critical, ulong idleCalls, ulong expectedCutoff)
    {
        var policy = new BufferRetirementPolicy();
        policy.SetThresholds(1, 2);
        for (ulong index = 0; index < idleCalls; index++)
        {
            Assert.False(policy.TryBeginCollection(0, out _));
        }

        Assert.True(policy.TryBeginCollection(critical ? 2UL : 1UL, out var plan));
        Assert.Equal(expectedCutoff, plan.LatestEligibleTick);
        Assert.Equal(idleCalls + 1, policy.CurrentTick);
    }

    [Fact]
    public void PressureChangesDoNotResetCollectionAge()
    {
        var policy = new BufferRetirementPolicy();
        policy.SetThresholds(1, 2);
        for (var index = 0; index < 200; index++) policy.TryBeginCollection(0, out _);

        Assert.True(policy.TryBeginCollection(1, out var normal));
        Assert.Equal(new BufferRetirementPlan(40, 32, false), normal);
        Assert.True(policy.TryBeginCollection(2, out var critical));
        Assert.Equal(new BufferRetirementPlan(121, 64, true), critical);
        policy.SetThresholds(3, 4);
        Assert.False(policy.TryBeginCollection(2, out _));
        Assert.True(policy.TryBeginCollection(3, out var normalAgain));
        Assert.Equal(new BufferRetirementPlan(43, 32, false), normalAgain);
    }

    [Fact]
    public void SubmissionsBetweenFramesDoNotAgeBuffers()
    {
        var policy = new BufferRetirementPolicy();
        policy.SetThresholds(1, 3);
        for (var frame = 0; frame < 170; frame++) policy.TryBeginCollection(0, out _);
        for (var submission = 0; submission < 5000; submission++)
        {
            Assert.False(policy.TryBeginCollection(1, out _, endsFrame: false));
            Assert.True(policy.TryBeginCollection(3, out var critical, endsFrame: false));
            Assert.Equal(new BufferRetirementPlan(90, 64, true), critical);
        }

        Assert.Equal(170UL, policy.CurrentTick);
        Assert.True(policy.TryBeginCollection(1, out var normal));
        Assert.Equal(new BufferRetirementPlan(10, 32, false), normal);
    }

    [Theory]
    [InlineData(0UL, 1024UL, 2048UL)]
    [InlineData(2048UL, 1024UL, 2048UL)]
    [InlineData(5120UL, 2048UL, 4096UL)]
    [InlineData(10240UL, 5325UL, 8602UL)]
    [InlineData(24576UL, 19661UL, 22938UL)]
    public void ThresholdsFollowTheMemoryBudget(ulong budgetMiB, ulong collectionMiB, ulong criticalMiB)
    {
        var (collection, critical) = BufferRetirementPolicy.ThresholdsFor(budgetMiB << 20);
        Assert.Equal(collectionMiB, (collection + (1UL << 19)) >> 20);
        Assert.Equal(criticalMiB, (critical + (1UL << 19)) >> 20);
    }

    [Theory]
    [InlineData(20, 1000, 30_000 / 20)]
    [InlineData(50, 700, 30_000 / 50)]
    [InlineData(1000, 200, 120)]
    [InlineData(4, 4000, 1800)]
    public void WithFreeMemoryOnlyLongIdleBuffersRetire(int frameMilliseconds, int frames, int expectedAge)
    {
        var policy = new BufferRetirementPolicy();
        policy.SetThresholds(1, 2);
        long now = 1_000_000;
        var collected = false;
        BufferRetirementPlan plan = default;
        for (var frame = 0; frame < frames; frame++, now += frameMilliseconds)
        {
            var tick = policy.CurrentTick;
            if (!policy.TryBeginCollection(0, out var found, endsFrame: true, now)) continue;
            Assert.True(tick - found.LatestEligibleTick >= BufferRetirementPolicy.MinimumIdleFrames);
            Assert.True(tick - found.LatestEligibleTick == BufferRetirementPolicy.MaximumIdleFrames ||
                (long)(tick - found.LatestEligibleTick) * frameMilliseconds >= BufferRetirementPolicy.IdleMilliseconds);
            Assert.Equal((ulong)expectedAge, tick - found.LatestEligibleTick);
            (collected, plan) = (true, found);
        }

        Assert.Equal(frames > expectedAge, collected);
        if (collected) Assert.Equal((64, false), (plan.MaximumBufferCount, plan.DownloadDirtyBuffers));
    }

    [Fact]
    public void ALongFrameIsNoIdleTime()
    {
        var policy = new BufferRetirementPolicy();
        policy.SetThresholds(1, 2);
        long now = 0;
        for (var frame = 0; frame < 200; frame++) Assert.False(policy.TryBeginCollection(0, out _, endsFrame: true, now += 16));

        Assert.True(policy.TryBeginCollection(0, out var plan, endsFrame: true, now += 60_000));
        Assert.Equal(new BufferRetirementPlan(80, 64, false), plan);
        Assert.False(policy.TryBeginCollection(0, out _, endsFrame: true, now += 16));
        Assert.False(policy.TryBeginCollection(0, out _, endsFrame: false, now += 1000));
    }
}
