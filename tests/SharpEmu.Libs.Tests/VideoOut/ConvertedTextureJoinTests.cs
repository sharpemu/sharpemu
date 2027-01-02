// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Scheduling.SchedulingTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class ConvertedTextureJoinTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private static readonly Type SliceType = typeof(VulkanVideoPresenter).GetNestedType("RenderSlice", BindingFlags.NonPublic)!;
    private static readonly Type SegmentType = typeof(VulkanVideoPresenter).GetNestedType("SliceSegment", BindingFlags.NonPublic)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASegmentRecordedOverAChangedTextureRunsBehindItsConversion(bool writtenBefore)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        var harness = presenter.Harness;
        var cache = harness.Cache;
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            const uint Side = 64;
            var source = harness.MapBacked(0x20000, ImageCacheTestSupport.ReadWrite);
            var shadow = harness.MapBacked(0x20000, ImageCacheTestSupport.ReadWrite);
            var frontend = new GcnShaderFrontend(harness.Memory, _ => shadow);
            uint[] descriptor = [(uint)(source >> 8), 10u << 20 | (uint)(source >> 40), (Side - 1) | ((Side - 1) << 14),
                (9u << 28) | (13u << 20) | 0xFAC, (Side - 1) << 13, 0, 0, 0];
            var words = frontend.NormalizeImageForResolution(descriptor, ShaderStage.Pixel, 0x50C, "test-join", true);
            var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
            void Set(string name, object value) => PresenterUnderTest.RecordingHostType.GetField(name, PresenterUnderTest.InstanceMembers)!.SetValue(host, value);
            Set("_scheduler", harness.Scheduler);
            Set("_spareBuffers", new System.Collections.Concurrent.ConcurrentBag<RecordingBuffer>());

            var joined = presenter.Run(() =>
            {
                Assert.False(frontend.IsTexturePrepared(words, ordered: false, out _, out _));
                Assert.True(frontend.PrepareTexture(words));
                if (writtenBefore)
                {
                    cache.FillBuffer(source, 0x100, 0x11223344, false);
                    Assert.True(frontend.PrepareTexture(words));
                    harness.Scheduler.Flush();
                }

                cache.FillBuffer(source, 0x100, 0x55667788, false);
                Assert.False(frontend.IsTexturePrepared(words, ordered: true, out _, out _));
                Assert.True(frontend.IsTexturePrepared(words, ordered: false, out var from, out var bytes));
                Assert.Equal((source, (ulong)Side * Side * 4), (from, bytes));

                var slice = Activator.CreateInstance(SliceType, nonPublic: true)!;
                var segment = Activator.CreateInstance(SegmentType, nonPublic: true)!;
                var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
                void Request(string name, object value) => requests.GetType().GetField(name)!.SetValue(requests, value);
                Request("BufferSerial", cache.RefreshSnapshot().Serial);
                Request("LookupGeneration", harness.Images.LookupGeneration);
                Request("MetadataGeneration", harness.Images.MetadataGeneration);
                ((List<(IShaderFrontend, uint[])>)requests.GetType().GetField("FrontendTextures")!.GetValue(requests)!).Add((frontend, words));
                var worker = harness.Scheduler.CreateRecordingBuffer(new RecordingRenderingState());
                harness.Scheduler.BeginRecording(worker);
                harness.Scheduler.EndRecording(worker);
                SliceType.GetField("Host")!.SetValue(slice, host);
                SliceType.GetField("MappingVersion")!.SetValue(slice, harness.Gpu.SpanVersion);
                SliceType.GetField("UnmapVersion")!.SetValue(slice, harness.Gpu.UnmapVersion);
                SegmentType.GetField("Count")!.SetValue(segment, 1);
                SegmentType.GetField("Buffer")!.SetValue(segment, worker);
                var submitted = (bool)presenter.InvokeMethod("JoinSegment", slice, segment)!;
                Assert.True(frontend.IsTexturePrepared(words, ordered: true, out _, out _));
                return submitted;
            });

            Assert.True(joined);
            var (buffer, offset) = presenter.Run(() => cache.ObtainBuffer(shadow, 0x100, isWritten: false));
            Assert.Equal(0x55667788u, BitConverter.ToUInt32(harness.ReadBack(buffer, offset, 4)));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }

        harness.Shutdown();
    }
}
