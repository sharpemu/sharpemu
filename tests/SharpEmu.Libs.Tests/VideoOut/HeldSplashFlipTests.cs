// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.Core.Loader;
using SharpEmu.Core.Memory;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Loader;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SharpEmu.Libs.Tests.Gpu.Scheduling.SchedulingStateCollection.Name)]
public sealed class HeldSplashFlipTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;

    // A title flips its first picture, takes the start-up picture away and loads for a while without another flip.
    [Fact]
    public void ThePictureFlippedBehindTheStartUpPictureShowsWhenTheTitleHidesIt()
    {
        const ulong picture = 0x1_0000_0000;
        var output = typeof(VulkanVideoPresenter);
        var (queueField, latest) = (output.GetField("_pendingGuestImagePresentations", Static)!, output.GetField("_latestPresentation", Static)!);
        var (hidden, splash) = (output.GetField("_splashHidden", Static)!, output.GetField("_splashFrame", Static)!);
        var queue = queueField.GetValue(null)!;
        var type = queue.GetType().GenericTypeArguments[0];
        var context = new CpuContext(new FakeCpuMemory(0x10000, 0x1000), Generation.Gen5);
        var handle = VideoOutExports.VideoOutOpen(context);
        Assert.True(handle > 0);
        Assert.Empty((IEnumerable)queue);
        var before = (latest.GetValue(null), hidden.GetValue(null), splash.GetValue(null), VideoOutExports.SplashHoldsGuestFrames);
        try
        {
            VideoOutExports.SplashHoldsGuestFrames = false;
            object Elf(string name, params object?[] arguments) => typeof(SelfLoaderTests).GetMethod(name, Static)!.Invoke(null, arguments)!;
            const string import = "Vo5V8KAwCmk#A#B";
            _ = new SelfLoader().Load((byte[])Elf("CreateElfWithDynamicTable", Elf("ValidDynamicEntries", import), import), new VirtualMemory());
            hidden.SetValue(null, false);
            splash.SetValue(null, (new byte[4], 1u, 1u));

            var presenter = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.PresenterType);
            MethodInfo Method(string name) => PresenterUnderTest.PresenterType.GetMethod(name, PresenterUnderTest.InstanceMembers)!;
            PresenterUnderTest.PresenterType.GetField("_commandStream", PresenterUnderTest.InstanceMembers)!
                .SetValue(presenter, new CommandStreamQueue((ICommandStreamHost)presenter));
            var ports = (IDictionary)typeof(VideoOutExports).GetField("_ports", Static)!.GetValue(null)!;
            var slot = ((Array)ports[handle]!.GetType().GetProperty("BufferSlots")!.GetValue(ports[handle])!).GetValue(0)!;
            slot.GetType().GetProperty("GroupIndex")!.SetValue(slot, 0);
            Assert.Equal(0, VideoOutExports.TryReserveFlipRequest(handle, 0, 0, 0, false, out var request));

            var flip = Activator.CreateInstance(type)!;
            foreach (var (name, value) in new (string, object)[] { ("Sequence", 1L), ("FlipRequestId", request), ("GuestImageAddress", picture), ("GuestImageVersion", 5L) })
                type.GetProperty(name)!.SetValue(flip, value);
            queue.GetType().GetMethod("Enqueue")!.Invoke(queue, [flip]);
            latest.SetValue(null, flip);

            object? shown = null;
            void Present()
            {
                for (var tick = 0; tick < 3; tick++)
                {
                    object?[] taken = [null];
                    if (!(bool)Method("TryTakePresentation").Invoke(presenter, taken)!) continue;
                    shown = taken[0];
                    Method("CompletePresentation").Invoke(presenter, [shown, true]);
                }
            }

            Present();
            Assert.NotNull(shown);
            VulkanVideoPresenter.HideSplashScreen();
            Present();
            Assert.Equal(picture, type.GetProperty("GuestImageAddress")!.GetValue(shown));
            Assert.Equal(5L, type.GetProperty("GuestImageVersion")!.GetValue(shown));
        }
        finally
        {
            queue.GetType().GetMethod("Clear")!.Invoke(queue, null);
            latest.SetValue(null, before.Item1);
            hidden.SetValue(null, before.Item2);
            splash.SetValue(null, before.Item3);
            VideoOutExports.SplashHoldsGuestFrames = before.Item4;
            context[CpuRegister.Rdi] = (ulong)handle;
            VideoOutExports.VideoOutClose(context);
        }
    }
}
