// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

// The game waits for the shader prewarm at its first GPU submission, flip or splash until every program is built, the player
// starts it, or the limit of an unattended run is reached.
public sealed class ShaderPrewarmHoldTests
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static bool Ends(bool released = false, bool decided = true, bool running = true, bool startNow = false, string? limit = null) =>
        VulkanVideoPresenter.ShaderPrewarmHoldEnds(released, decided, running, startNow, Hour, VulkanVideoPresenter.ShaderPrewarmWaitLimit(limit));

    [Fact]
    public void HoldLastsUntilThePrewarmFinishes()
    {
        Assert.False(Ends());
        Assert.False(Ends(decided: false, running: false));
        Assert.True(Ends(running: false));
    }

    [Fact]
    public void ThePlayerOrAnEarlierReleaseEndsTheHold()
    {
        Assert.True(Ends(startNow: true));
        Assert.True(Ends(released: true));
    }

    [Fact]
    public void OnlyAKeyPressedAndHeldDuringTheWaitStartsTheGame()
    {
        var key = default(VulkanVideoPresenter.ShaderPrewarmStartKey);
        static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);
        Assert.False(key.Update(true, At(0)));
        Assert.False(key.Update(true, At(5)));
        Assert.False(key.Update(false, At(6)));
        Assert.False(key.Update(true, At(7)));
        Assert.False(key.Update(false, At(7.5)));
        Assert.False(key.Update(true, At(8)));
        Assert.False(key.Update(true, At(8.9)));
        Assert.True(key.Update(true, At(9)));
    }

    [Theory]
    [InlineData("45", true)]
    [InlineData("0", true)]
    [InlineData("1", false)]
    [InlineData("7200", false)]
    [InlineData("", false)]
    public void AnUnattendedRunCanLimitTheHold(string limit, bool ends) => Assert.Equal(ends, Ends(limit: limit));

    // After the release the prewarm compiles beside the game only for a while: on a cold first boot it held ~700 records due
    // up to 30 min into earlier sessions and kept 2.5-3 GB of driver memory beside the world for 10+ min.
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

    // A game released early reaches its world ~90 s later (136-150 s after the start measured): the budget covers that load, where the game itself holds little memory, and ends near world entry.
    [Fact]
    public void BackgroundBudgetEndsNearWorldEntry() =>
        Assert.InRange(BackgroundBudget, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120));
}
