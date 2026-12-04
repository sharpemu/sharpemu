// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

// The render thread prepared the device addresses of a dispatch, the APR then landed an asset and its label, and the
// stream passed a wait the label meets or a rewind the CPU made valid. No item of the stream observed guest memory in
// between, yet the dispatch behind that point reads the asset's new bytes through a device address.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestOrderPointTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const BindingFlags Members = PresenterUnderTest.InstanceMembers;
    private static readonly Type CommandThreadType = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADispatchBehindAnOrderPointReadsTheStreamedBytesThroughADeviceAddress(bool rewind)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var p = new PresenterUnderTest(fixture.Vulkan!);
        var h = p.Harness;
        GuestGpuMemoryHook.Attach(h.Gpu);
        try
        {
            const int size = 0x8000;
            var data = h.MapBacked(0x10000, ReadWrite);
            var before = ImageTestHarness.Pattern(size, 1);
            var streamed = ImageTestHarness.Pattern(size, 2);
            Assert.True(h.Memory.TryWrite(data, before));

            // The render thread's part of a dispatch whose device addresses reach the asset.
            GpuBuffer? device = null;
            Action<AgcExports.DeferredWork> prepare = _ =>
            {
                device = h.Cache.GetBuffer(h.Cache.FindBuffer(data, size));
                h.Cache.PrepareBda([new GuestSpan(data, size)]);
            };
            var thread = Activator.CreateInstance(CommandThreadType, Members, null, [p.Instance, null, h.Memory, prepare, null], null)!;
            p.SetField("_commandThread", thread);
            h.Cache.ObservationGated = true;
            var newDeferred = CommandThreadType.GetMethod("NewDeferred", Members)!;
            var execute = CommandThreadType.GetMethod("Execute", Members)!;
            byte[] Dispatch()
            {
                var item = newDeferred.Invoke(thread, [AgcExports.GlobalBarrierWork.Instance, false])!;
                p.Run(() => execute.Invoke(thread, [item]));
                return h.ReadBack(device!, device!.Offset(data), size);
            }

            Assert.Equal(before, Dispatch());

            // The APR lands the asset and then its label.
            Assert.True(h.Memory.TryWrite(data, streamed));
            var runner = new StreamRunner();
            runner.Host.WriteDword(StreamRunner.LabelAddress, 1);
            runner.Host.OrderPointRuns = ((ICommandStreamHost)p.Instance).NoteGuestOrderPoint;
            var orderPoint = rewind
                ? StreamRunner.Packet(PacketOpcode.Rewind, 0x8000_0000u)
                : StreamRunner.Packet(PacketOpcode.WaitRegisterMemory, 3u | 0x10u, StreamRunner.Low(StreamRunner.LabelAddress),
                    StreamRunner.High(StreamRunner.LabelAddress), 1, 0xFFFF_FFFF, 0);
            Assert.Equal(SubmissionProgress.Complete, runner.Run(orderPoint));
            Assert.Equal(1, runner.Host.OrderPoints);

            Assert.Equal(streamed, Dispatch());
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
            h.Shutdown();
        }
    }
}
