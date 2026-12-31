// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Scheduling.SchedulingTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class RefusedSegmentFillTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private static readonly Type SliceType = typeof(VulkanVideoPresenter).GetNestedType("RenderSlice", BindingFlags.NonPublic)!;
    private static readonly Type SegmentType = typeof(VulkanVideoPresenter).GetNestedType("SliceSegment", BindingFlags.NonPublic)!;

    // A segment clears metadata behind draws that still use what is there. Its buffer is merged during the join, so the join throws the recording away
    // and its items run again from the first one: the clear has not run, and those draws must not find it.
    [Fact]
    public void TheFillOfARefusedSegmentIsNotInMemory()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        var vulkan = fixture.Vulkan!;
        using var presenter = new PresenterUnderTest(vulkan);
        var harness = presenter.Harness;
        var cache = harness.Cache;
        cache.GpuMemory = harness.Gpu;
        const ulong window = GuestBufferCache.DeviceAddressFaultWindow, page = GuestBufferCache.CachingPageSize;
        var mapped = harness.MapBacked(2 * window, ImageCacheTestSupport.ReadWrite);
        var address = (mapped + window - 1) & ~(window - 1);
        var keys = Enumerable.Repeat((byte)0xFF, (int)(2 * page)).ToArray();
        harness.Write(address, keys);
        var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        void Set(string name, object value) => PresenterUnderTest.RecordingHostType.GetField(name, PresenterUnderTest.InstanceMembers)!.SetValue(host, value);
        Set("_scheduler", harness.Scheduler);
        Set("_spareBuffers", new System.Collections.Concurrent.ConcurrentBag<RecordingBuffer>());
        var joined = presenter.Run(() =>
        {
            var old = cache.ObtainBuffer(address, 2 * page, isWritten: false, allowStream: false).Buffer;
            var fault = (address + 8 * page) / page;
            cache.FaultBuffer.Fill(fault / 32 * 4, 4, 1u << (int)(fault % 32));
            cache.ProcessFaultBuffer();
            var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
            var label = pending.AddAfterPending(0, address + 0x100, 4, 7, requireCompletion: true)!;
            pending.Register(label, harness.Scheduler.QueueMemoryPublication(() => pending.Publish(label, static () => { }), harness.Scheduler.CurrentTick));
            harness.Scheduler.Flush();

            var slice = Activator.CreateInstance(SliceType, nonPublic: true)!;
            var segment = Activator.CreateInstance(SegmentType, nonPublic: true)!;
            var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            void Request(string name, object value) => requests.GetType().GetField(name)!.SetValue(requests, value);
            Request("BufferSerial", cache.RefreshSnapshot().Serial);
            Request("LookupGeneration", harness.Images.LookupGeneration);
            Request("MetadataGeneration", harness.Images.MetadataGeneration);
            ((List<BufferSliceUse>)requests.GetType().GetField("Buffers")!.GetValue(requests)!)
                .Add(new BufferSliceUse(address, 2 * page, Written: true, Texel: false, InvalidateImages: false, old));
            // What the dispatch of the worker notes behind itself.
            if (requests.GetType().GetField("Fills")?.GetValue(requests) is { } fills)
                fills.GetType().GetMethod("Add", PresenterUnderTest.InstanceMembers)!.Invoke(fills, [address, 2 * page, 0x80808080u, 0UL]);

            var worker = harness.Scheduler.CreateRecordingBuffer(new RecordingRenderingState());
            harness.Scheduler.BeginRecording(worker);
            vulkan.Vk.CmdFillBuffer(new CommandBuffer(worker.Handle), old.Handle, old.Offset(address), 2 * page, 0x80808080);
            harness.Scheduler.EndRecording(worker);
            SliceType.GetField("Host")!.SetValue(slice, host);
            SegmentType.GetField("Count")!.SetValue(segment, 1);
            SegmentType.GetField("Buffer")!.SetValue(segment, worker);
            var submitted = (bool)presenter.InvokeMethod("JoinSegment", slice, segment)!;

            // The first item again: a draw to the surface looks at its metadata.
            if (cache.HasGpuDirtyBytes(address, page)) cache.ReadMemory(address, page);
            return submitted;
        });

        Assert.False(joined);
        Assert.Equal(keys[..(int)page], harness.ReadBacking(address, (int)page).ToArray());
        harness.Shutdown();
    }
}
