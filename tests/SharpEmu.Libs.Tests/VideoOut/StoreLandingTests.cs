// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class StoreLandingTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public StoreLandingTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    private static bool LandStore(PresenterUnderTest presenter, ulong address, byte[] data)
    {
        var method = presenter.Instance.GetType().GetMethod("LandStoreForTest", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (bool)method.Invoke(presenter.Instance, [address, data])!;
    }

    [Fact]
    public void AStoreOfTheBytesAlreadyInMemoryWritesNothingAndAPartlyChangedStoreWritesItsChangedPages()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var contents = Enumerable.Range(0, 0x3000).Select(static index => (byte)(index * 13)).ToArray();
        Assert.True(harness.Memory.TryWrite(address + 0x800, contents));
        harness.Worker.Run(() => _ = harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false));
        Assert.False(harness.Cache.HasCpuDirtyPages(address, 0x4000), "after the upload");
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            Assert.True(LandStore(presenter, address + 0x800, contents));
            Assert.Equal(contents, harness.Read(address + 0x800, contents.Length));
            Assert.False(harness.Cache.HasCpuDirtyPages(address, 0x4000), "after the unchanged store");

            var changed = (byte[])contents.Clone();
            changed[0x1900] ^= 0xFF;
            changed[0x2FFF] ^= 0x55;
            Assert.True(LandStore(presenter, address + 0x800, changed));
            Assert.Equal(changed, harness.Read(address + 0x800, changed.Length));
            Assert.False(harness.Cache.HasCpuDirtyPages(address, 0x2000), "pages the store left unchanged");
            Assert.True(harness.Cache.HasCpuDirtyPages(address + 0x2000, 0x1000), "the page the store changed");
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
    }
}
