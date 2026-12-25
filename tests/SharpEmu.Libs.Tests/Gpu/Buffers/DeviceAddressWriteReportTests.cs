// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// A store a shader makes through a run-time device address changes the cache buffer alone; the write scan reports
// the page (NoteDeviceAddressWrites) so that no later upload puts the older guest bytes back.
[Collection(SchedulingStateCollection.Name)]
public sealed class DeviceAddressWriteReportTests : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Page = GuestBufferCache.CachingPageSize;
    private const GuestPageProtection ReadWrite = GuestPageProtection.Read | GuestPageProtection.Write;

    private readonly HeadlessVulkan? _vulkan;

    public DeviceAddressWriteReportTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    // The report gives the page to the GPU: the guest CPU then reads the stored bytes.
    [Fact]
    public void AReportedPageTurnsGpuOwned_AndTheGuestCpuReadsTheStoredBytes()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address + 0x100, [1, 2, 3, 4]);
        // Two pages: a single clean page would be served from the stream buffer, without a cache buffer.
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        harness.Worker.Run(() =>
        {
            // Writes bytes into the cache buffer without telling the host, as a shader store does.
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            var source = staging.Copy([0x78, 0x56, 0x34, 0x12], 4);
            buffer.CopyFrom(harness.Scheduler.Current, staging, source, offset + 0x100, 4, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
        });
        Assert.False(harness.Cache.HasGpuDirtyPages(address, Page));
        var stamp = SharpEmu.Libs.Gpu.Direct.GuestChangeStamps.OfPage(address >> 12);

        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, Page));

        // The command thread asks for a page it read directly again.
        Assert.NotEqual(stamp, SharpEmu.Libs.Gpu.Direct.GuestChangeStamps.OfPage(address >> 12));
        Assert.True(harness.Cache.HasGpuDirtyPages(address, Page));
        Assert.False(harness.Cache.HasGpuDirtyPages(address + Page, Page));
        Assert.True(harness.Cache.TrySynchronizeCpuRead(address + 0x100, 4));
        Assert.Equal(new byte[] { 0x78, 0x56, 0x34, 0x12 }, harness.Read(address + 0x100, 4));
        harness.Shutdown();
    }

    // The guest CPU wrote a tracker page after its last upload: nothing says which bytes the shader changed, so that
    // page stays with the CPU; the other tracker pages of the reported or bound page turn GPU-owned.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AShaderWrittenPageTheCpuAlsoWroteKeepsTheCpuBytesThere(bool bound)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var (buffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: bound));
        harness.Cache.InvalidateMemory(address + TrackerLayout.PageBytes, 4);
        Assert.True(harness.Cache.HasCpuDirtyPages(address + TrackerLayout.PageBytes, 4));

        harness.Worker.Run(() =>
        {
            if (bound) harness.Cache.NoteShaderWriteAfterSubmit(buffer, address, Page);
            else harness.Cache.NoteDeviceAddressWrites(address, Page);
        });

        Assert.True(harness.Cache.HasCpuDirtyPages(address + TrackerLayout.PageBytes, TrackerLayout.PageBytes));
        Assert.False(harness.Cache.HasGpuDirtyPages(address + TrackerLayout.PageBytes, TrackerLayout.PageBytes));
        Assert.True(harness.Cache.HasGpuDirtyPages(address, TrackerLayout.PageBytes));
        Assert.True(harness.Cache.HasGpuDirtyPages(address + 2 * TrackerLayout.PageBytes, 2 * TrackerLayout.PageBytes));
        // Of a binding only the page the CPU wrote needs its uploads compared.
        Assert.Equal(bound ? 1 : Page / TrackerLayout.PageBytes, (ulong)harness.Cache.TrackedPages);
        harness.Shutdown();
    }
}
