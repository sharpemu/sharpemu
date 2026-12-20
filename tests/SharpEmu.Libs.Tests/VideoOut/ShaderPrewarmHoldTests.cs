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
        Assert.True(VulkanVideoPresenter.ShaderPrewarmHoldEnds(released: false, decided: true, running: false, TimeSpan.FromSeconds(3), Budget));

    [Fact]
    public void HoldLastsWhileThePrewarmRunsWithinTheBudget() =>
        Assert.False(VulkanVideoPresenter.ShaderPrewarmHoldEnds(released: false, decided: true, running: true, Budget - TimeSpan.FromSeconds(1), Budget));

    [Fact]
    public void HoldLastsWhileThePrewarmIsUndecidedWithinTheBudget() =>
        Assert.False(VulkanVideoPresenter.ShaderPrewarmHoldEnds(released: false, decided: false, running: false, TimeSpan.FromSeconds(1), Budget));

    [Fact]
    public void HoldEndsAtTheBudgetWhileThePrewarmStillRuns() =>
        Assert.True(VulkanVideoPresenter.ShaderPrewarmHoldEnds(released: false, decided: true, running: true, Budget, Budget));

    [Fact]
    public void AReleasedHoldEndsForEveryHolder() =>
        Assert.True(VulkanVideoPresenter.ShaderPrewarmHoldEnds(released: true, decided: true, running: true, TimeSpan.FromSeconds(1), Budget));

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
