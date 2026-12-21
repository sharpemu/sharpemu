// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[CollectionDefinition("HostWindowPump", DisableParallelization = true)]
public sealed class HostWindowPumpCollection;

// The window's thread records the command stream (VulkanVideoPresenter.Render), so a compute pipeline compile it waits
// for (RenderRecorder.Compute) kept its message loop still for the whole compile: 30 to 85 s in session 7359, and
// Windows marked the game "Not responding" after 5 s.
[Collection("HostWindowPump")]
public sealed class HostWindowPumpTests
{
    [Fact]
    public void TheWindowThreadKeepsPumpingWhileItWaitsForACompile()
    {
        var pumps = 0;
        var compile = new TaskCompletionSource();
        using (HostWindowPump.Register(() =>
               {
                   if (++pumps == 3) compile.SetResult();
               }, TimeSpan.FromMilliseconds(1)))
        {
            HostWindowPump.Wait(compile.Task);
        }

        Assert.True(compile.Task.IsCompleted);
        Assert.Equal(3, pumps);
    }

    [Fact]
    public void AnotherThreadWaitsWithoutPumping()
    {
        var pumps = 0;
        using (HostWindowPump.Register(() => pumps++, TimeSpan.FromMilliseconds(1)))
        {
            var compile = Task.Delay(30);
            var other = new Thread(() => HostWindowPump.Wait(compile));
            other.Start();
            other.Join();
            Assert.True(compile.IsCompleted);
        }

        Assert.Equal(0, pumps);
    }

    [Fact]
    public void AFailedCompileEndsTheWaitWithoutThrowing()
    {
        using (HostWindowPump.Register(() => { }, TimeSpan.FromMilliseconds(1)))
        {
            var failed = Task.FromException(new InvalidOperationException("compile failed"));
            HostWindowPump.Wait(failed);
            Assert.True(failed.IsFaulted);
        }
    }

    [Fact]
    public void APumpThatWaitsAgainDoesNotPumpInsideItself()
    {
        var depth = 0;
        var maxDepth = 0;
        var pumps = 0;
        var compile = new TaskCompletionSource();
        using (HostWindowPump.Register(() =>
               {
                   depth++;
                   maxDepth = Math.Max(maxDepth, depth);
                   if (++pumps == 2) compile.SetResult();
                   else HostWindowPump.Wait(Task.Delay(5));
                   depth--;
               }, TimeSpan.FromMilliseconds(1)))
        {
            HostWindowPump.Wait(compile.Task);
        }

        Assert.Equal(1, maxDepth);
    }

    [Fact]
    public void ABoundedWaitReturnsWhetherTheCompileFinished()
    {
        var pumps = 0;
        using (HostWindowPump.Register(() => pumps++, TimeSpan.FromMilliseconds(1)))
        {
            Assert.False(HostWindowPump.Wait(new TaskCompletionSource().Task, TimeSpan.FromMilliseconds(20)));
            Assert.True(HostWindowPump.Wait(Task.CompletedTask, TimeSpan.FromMilliseconds(20)));
        }

        Assert.True(pumps > 0);
    }
}
