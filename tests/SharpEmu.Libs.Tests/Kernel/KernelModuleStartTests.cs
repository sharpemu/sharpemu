// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class KernelModuleStartTests : IDisposable
{
    private static readonly TimeSpan StillWaiting = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    public KernelModuleStartTests() => KernelModuleRegistry.Reset();

    public void Dispose() => KernelModuleRegistry.Reset();

    [Fact]
    public void SecondThread_WaitsForTheInitializerToFinish()
    {
        var handle = RegisterModule();
        Assert.True(KernelModuleRegistry.TryBeginModuleStart(handle, out _));

        var second = BeginOnAnotherThread(handle);
        Assert.False(second.Thread.Join(StillWaiting), "returned while the initializer was still running");

        KernelModuleRegistry.CompleteModuleStart(handle, succeeded: true);
        Assert.True(second.Thread.Join(Deadline));
        Assert.False(second.Claimed());
    }

    [Fact]
    public void SecondThread_ClaimsAStartThatFailed()
    {
        var handle = RegisterModule();
        Assert.True(KernelModuleRegistry.TryBeginModuleStart(handle, out _));

        var second = BeginOnAnotherThread(handle);
        KernelModuleRegistry.CompleteModuleStart(handle, succeeded: false);

        Assert.True(second.Thread.Join(Deadline));
        Assert.True(second.Claimed());
    }

    [Fact]
    public void StartingThread_DoesNotWaitOnItself()
    {
        var handle = RegisterModule();
        Assert.True(KernelModuleRegistry.TryBeginModuleStart(handle, out _));

        Assert.False(KernelModuleRegistry.TryBeginModuleStart(handle, out var module));
        Assert.Equal(KernelModuleRegistry.ModuleStartState.Starting, module.StartState);
    }

    private static int RegisterModule() => KernelModuleRegistry.RegisterModule(
        "C:/games/app0/prx/sdk.prx",
        0x8100_0000,
        0x10_0000,
        0x8100_0000,
        0x8100_0010,
        0,
        0,
        0,
        isMain: false);

    private static (Thread Thread, Func<bool> Claimed) BeginOnAnotherThread(int handle)
    {
        var claimed = false;
        var thread = new Thread(() => claimed = KernelModuleRegistry.TryBeginModuleStart(handle, out _))
        {
            IsBackground = true,
        };
        thread.Start();
        return (thread, () => claimed);
    }
}
