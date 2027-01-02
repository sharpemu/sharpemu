// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Ampr;
using Xunit;

namespace SharpEmu.Libs.Tests.Ampr;

public sealed class HostFileOpenAheadTests
{
    [Fact]
    public void EveryPathIsOpenedOnceEvenBehindOneThatFails()
    {
        var opened = new List<string>();
        using var done = new CountdownEvent(200);
        var ahead = new HostFileOpenAhead(4, path =>
        {
            lock (opened) opened.Add(path);
            done.Signal();
            if (path.EndsWith('7')) throw new FileNotFoundException(path);
        });
        for (var index = 0; index < 200; index++) ahead.Add("file" + index);
        Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(200, opened.Distinct().Count());
    }

    [Fact]
    public void AFileThatIsSlowToOpenHoldsNeitherTheCallerNorTheOthers()
    {
        using var slow = new ManualResetEventSlim();
        using var reached = new CountdownEvent(2);
        using var others = new CountdownEvent(2);
        var order = new List<string>();
        var ahead = new HostFileOpenAhead(2, path =>
        {
            if (path == "slow")
            {
                reached.Signal();
                slow.Wait(TimeSpan.FromSeconds(10));
                return;
            }

            lock (order) order.Add(path);
            others.Signal();
        });
        ahead.Add("slow");
        ahead.Add("slow");
        Assert.True(reached.Wait(TimeSpan.FromSeconds(10)));
        ahead.Add("older");
        ahead.Add("newer");
        Assert.Empty(order);
        slow.Set();
        Assert.True(others.Wait(TimeSpan.FromSeconds(10)));
        Assert.Contains("newer", order);
    }
}
