// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Logging;
using Xunit;

namespace SharpEmu.Libs.Tests.Logging;

public sealed class BuildInfoChannelTests
{
    [Theory]
    [InlineData("Release", "sharpemu/sharpemu", "push", "refs/tags/v0.0.9-violet", "d191aad", BuildChannel.Release)]
    [InlineData("Release", "SharpEmu/SharpEmu", "push", "refs/heads/main", "d191aad", BuildChannel.Nightly)]
    [InlineData("Release", "someone/sharpemu", "push", "refs/heads/main", "d191aad", BuildChannel.Unofficial)]
    [InlineData("Release", "sharpemu/sharpemu", "pull_request", "refs/pull/1/merge", "d191aad", BuildChannel.Unofficial)]
    [InlineData("Release", "sharpemu/sharpemu", "push", "refs/heads/feature", "d191aad", BuildChannel.Unofficial)]
    [InlineData("Release", "sharpemu/sharpemu", "workflow_dispatch", "refs/heads/main", "d191aad", BuildChannel.Unofficial)]
    [InlineData("Debug", "sharpemu/sharpemu", "push", "refs/heads/main", "d191aad", BuildChannel.Unofficial)]
    [InlineData("Release", "sharpemu/sharpemu", "push", "refs/heads/main", null, BuildChannel.Unofficial)]
    [InlineData(null, null, null, null, null, BuildChannel.Unofficial)]
    public void ResolveChannel_AcceptsOnlyCanonicalTagAndMainPushes(
        string? configuration,
        string? repository,
        string? eventName,
        string? gitRef,
        string? sha,
        BuildChannel expected)
    {
        Assert.Equal(expected, BuildInfo.ResolveChannel(configuration, repository, eventName, gitRef, sha));
    }

    [Theory]
    [InlineData("push", "refs/tags/v0.0.9-violet", true)]
    [InlineData("push", "refs/heads/main", true)]
    [InlineData("workflow_dispatch", "refs/heads/feature", true)]
    [InlineData("push", "refs/heads/feature", false)]
    [InlineData("pull_request", "refs/pull/1/merge", false)]
    public void IsOfficial_TreatsReleaseTagPushesAsOfficial(string eventName, string gitRef, bool expected)
    {
        Assert.Equal(expected, BuildInfo.IsOfficial("Release", "sharpemu/sharpemu", eventName, gitRef, "d191aad"));
    }
}
