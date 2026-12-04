// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    [Fact]
    public void GdsHostReadWaitsForTheLastTransferToItsWords()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        presenter.Run(() =>
        {
            var host = (ICommandStreamHost)presenter.Instance;
            harness.Cache.FillBuffer(16, 8, 0x11111111, isGds: true);
            harness.Scheduler.Finish();
            var oldTick = harness.Scheduler.CurrentTick - 1;
            harness.Cache.FillBuffer(16, 8, 0x22222222, isGds: true);
            harness.Scheduler.Wait(oldTick);
            Span<uint> words = stackalloc uint[2];
            host.ReadGds(words, 4, 2);
            Assert.Equal(0x22222222u, words[0]);
            Assert.Equal(0x22222222u, words[1]);
        });
        harness.Shutdown();
        _vulkan!.AssertNoValidationMessages();
    }
}
