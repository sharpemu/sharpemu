// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

// The game waits for the shader prewarm at its first GPU submission, flip or splash, but not past a budget: a new build's
// driver compiles of programs the scene never runs held the game 224 s (India 7710) while the scene needed none of them.
public sealed class ShaderPrewarmHoldTests
{
    private static readonly TimeSpan Budget = VulkanVideoPresenter.ShaderPrewarmHoldBudget;

    [Fact]
    public void HoldEndsWhenThePrewarmFinishes() =>
        Assert.True(VulkanVideoPresenter.ShaderPrewarmHoldEnds(decided: true, running: false, TimeSpan.FromSeconds(3), Budget));

    [Fact]
    public void HoldLastsWhileThePrewarmRunsWithinTheBudget() =>
        Assert.False(VulkanVideoPresenter.ShaderPrewarmHoldEnds(decided: true, running: true, Budget - TimeSpan.FromSeconds(1), Budget));

    [Fact]
    public void HoldLastsWhileThePrewarmIsUndecidedWithinTheBudget() =>
        Assert.False(VulkanVideoPresenter.ShaderPrewarmHoldEnds(decided: false, running: false, TimeSpan.FromSeconds(1), Budget));

    [Fact]
    public void HoldEndsAtTheBudgetWhileThePrewarmStillRuns() =>
        Assert.True(VulkanVideoPresenter.ShaderPrewarmHoldEnds(decided: true, running: true, Budget, Budget));

    // At the budget the hold goes on while records earlier sessions used on the way into the world are uncompiled: on a slow
    // host the first world frame compiled them inline and stood still for 156 s (laptop 2403).
    [Fact]
    public void HoldLastsAtTheBudgetWhileRecordsDueBeforeTheWorldAreLeft() =>
        Assert.False(VulkanVideoPresenter.ShaderPrewarmHoldEnds(decided: true, running: true, Budget, Budget, dueLeft: 5));

    [Fact]
    public void HoldEndsAtTheBudgetOnceTheRecordsDueBeforeTheWorldAreDone() =>
        Assert.True(VulkanVideoPresenter.ShaderPrewarmHoldEnds(decided: true, running: true, Budget, Budget, dueLeft: 0));

    [Fact]
    public void HoldEndsWhenThePrewarmFinishesWithRecordsLeft() =>
        Assert.True(VulkanVideoPresenter.ShaderPrewarmHoldEnds(decided: true, running: false, Budget, Budget, dueLeft: 5));

    // While the hold waits for due records, items due later do not start: they would outlast the hold (India 7771-7773).
    [Theory]
    [InlineData(false, 5, 121f, true)]
    [InlineData(false, 5, 120f, false)]
    [InlineData(false, 0, 121f, false)]
    [InlineData(true, 5, 121f, false)]
    public void TheHoldDefersItemsDueAfterTheWorld(bool released, int dueLeft, float start, bool defers) =>
        Assert.Equal(defers, VulkanVideoPresenter.ShaderPrewarmDefers(released, dueLeft, start));

    // Yotei's warm world entry is ~100-150 s into a session; the horizon covers the load, not the whole recorded play.
    [Fact]
    public void HoldHorizonCoversTheWayIntoTheWorld() =>
        Assert.InRange(VulkanVideoPresenter.ShaderPrewarmHoldHorizonSeconds, 90f, 180f);

    // Long enough for a new translator's whole prewarm (28.7 s on India, 7721), short of the 224 s driver-compile hold.
    [Fact]
    public void BudgetCoversANewTranslatorsPrewarm() =>
        Assert.InRange(Budget, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));

    // After the release the prewarm compiles beside the game only for a while: on a cold first boot it held ~700 records due
    // up to 30 min into earlier sessions and kept 2.5-3 GB of driver memory beside the world for 10+ min (India 7763-7765).
    private static readonly TimeSpan BackgroundBudget = VulkanVideoPresenter.ShaderPrewarmBackgroundBudget;

    [Fact]
    public void BackgroundGoesOnWithinItsBudget() =>
        Assert.False(VulkanVideoPresenter.ShaderPrewarmBackgroundEnds(background: true, BackgroundBudget - TimeSpan.FromSeconds(1),
            BackgroundBudget));

    [Fact]
    public void BackgroundEndsAtItsBudget() =>
        Assert.True(VulkanVideoPresenter.ShaderPrewarmBackgroundEnds(background: true, BackgroundBudget, BackgroundBudget));

    // A prewarm the game waited for to its end never ran in the background: nothing stops it.
    [Fact]
    public void AHeldPrewarmHasNoBackgroundBudget() =>
        Assert.False(VulkanVideoPresenter.ShaderPrewarmBackgroundEnds(background: false, TimeSpan.FromHours(1), BackgroundBudget));

    // The release comes ~45 s after the first submission and the world ~90 s later on India (136-150 s, 7763-7765): the
    // budget covers that load, where the game itself holds little memory, and ends near world entry.
    [Fact]
    public void BackgroundBudgetEndsNearWorldEntry() =>
        Assert.InRange(BackgroundBudget, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120));
}
