// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed class GuestUploadLogLimiterTests
{
    [Fact]
    public void ARepeatedKeyIsAdmittedOnlyAFewTimes()
    {
        var limiter = new GuestUploadLogLimiter(100, 3);
        var key = GuestUploadLogLimiter.Key(0x1000, 0x2000, 7, 960, 1080, 1);

        Assert.True(limiter.TryAdmit(key));
        Assert.True(limiter.TryAdmit(key));
        Assert.True(limiter.TryAdmit(key));
        Assert.False(limiter.TryAdmit(key));
        Assert.True(limiter.TryAdmit(GuestUploadLogLimiter.Key(0x1000, 0x2000, 7, 960, 1080, 2)));
    }

    [Fact]
    public void TheTotalLimitStopsEveryKey()
    {
        var limiter = new GuestUploadLogLimiter(2, 5);

        Assert.True(limiter.TryAdmit(1));
        Assert.False(limiter.Exhausted);
        Assert.True(limiter.TryAdmit(2));
        Assert.True(limiter.Exhausted);
        Assert.False(limiter.TryAdmit(3));
        Assert.Equal(2, limiter.Admitted);
    }

    [Fact]
    public void KeysDifferByEveryField()
    {
        var baseKey = GuestUploadLogLimiter.Key(1, 2, 3, 4, 5, 6);
        Assert.NotEqual(baseKey, GuestUploadLogLimiter.Key(2, 2, 3, 4, 5, 6));
        Assert.NotEqual(baseKey, GuestUploadLogLimiter.Key(1, 3, 3, 4, 5, 6));
        Assert.NotEqual(baseKey, GuestUploadLogLimiter.Key(1, 2, 4, 4, 5, 6));
        Assert.NotEqual(baseKey, GuestUploadLogLimiter.Key(1, 2, 3, 5, 5, 6));
        Assert.NotEqual(baseKey, GuestUploadLogLimiter.Key(1, 2, 3, 4, 6, 6));
        Assert.NotEqual(baseKey, GuestUploadLogLimiter.Key(1, 2, 3, 4, 5, 7));
    }
}
