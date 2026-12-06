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

    // Long enough for a new translator's whole prewarm (28.7 s on India, 7721), short of the 224 s driver-compile hold.
    [Fact]
    public void BudgetCoversANewTranslatorsPrewarm() =>
        Assert.InRange(Budget, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
}
