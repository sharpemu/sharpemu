// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class CommandStreamStoreProtectionTests : IClassFixture<HeadlessVulkanFixture>
{
    private static readonly Type CommandThreadType = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;
    private readonly HeadlessVulkan? _vulkan;

    public CommandStreamStoreProtectionTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    // An end-of-pipe label tells the guest that a GPU copy in front of it is done. Its pages must block CPU reads by the
    // time the label lands, or the guest reads the bytes from before the copy.
    [Fact]
    public void ACommandStreamStoreLandsAfterEarlierGpuCopiesBlockCpuReads()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        harness.Cache.DefersGpuWriteProtection = true;
        var address = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        harness.Worker.Run(() =>
        {
            harness.Cache.ObtainBuffer(address + 0x4000, 0x1000, isWritten: true);
            harness.Cache.CopyBuffer(address, address + 0x4000, 0x1000, dstGds: false, srcGds: false);
        });
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));

        var label = address + 0x8000;
        LandStore(presenter, label);

        Assert.Equal(HostPageProtection.NoAccess, harness.Protection(address));
        Assert.Equal(1, harness.Read(label, 1)[0]);
    }

    // The same holds for a shader write: a guest that sees the label reads the shader's output next, and must not get the
    // bytes from before the write.
    [Fact]
    public void ACommandStreamStoreLandsAfterEarlierShaderWritesBlockCpuReads()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        harness.Cache.DefersGpuWriteProtection = true;
        var address = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x1000, isWritten: true));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));

        var label = address + 0x8000;
        LandStore(presenter, label);

        Assert.Equal(HostPageProtection.NoAccess, harness.Protection(address));
        Assert.Equal(1, harness.Read(label, 1)[0]);
    }

    [Fact]
    public async Task ACommandReadOfGpuWrittenMemoryDownloadsPastTheQueuedItems()
    {
        if (_vulkan is null) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x100, isWritten: true);
            buffer.Fill(offset, 0x100, 0x5A5A1234);
        });
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        translation.PendingWrites!.Mark(0, 1, 1, PendingWriteKind.Unplaced);
        Assert.True(presenter.RenderHost.MayHoldGpuWrites(address + 0x4000, 12));
        Assert.False((bool)presenter.InvokeMethod("TryDownloadOnCommandThread", address, 4UL, VulkanVideoPresenter.RenderReadSource.Memory)!);
        translation.PendingWrites.Release(1);
        Assert.False(presenter.RenderHost.MayHoldGpuWrites(address + 0x4000, 12));
        translation.PendingWrites.Mark(0, 1, 2, PendingWriteKind.Unreported);
        Assert.False((bool)presenter.InvokeMethod("TryDownloadOnCommandThread", address, 4UL, VulkanVideoPresenter.RenderReadSource.Memory)!);
        // The items of the thread count from one again.
        translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var thread = NewCommandThread(presenter);
        presenter.SetField("_commandThread", thread);

        await Task.Run(() => PresenterUnderTest.AsCommandProducer(thread, () =>
        {
            var word = address + 0x40;
            var bytes = new byte[4];
            Assert.True(host.TryReadGuestWaitOperand(word, bytes));
            Assert.Equal(0x5A5A1234u, BitConverter.ToUInt32(bytes));

            harness.Write(address + 0x4040, [1, 2, 3, 4]);
            host.CopyBuffer(address + 0x8000, address + 0x4000, 0x1000, destinationIsGds: false, sourceIsGds: false);
            Assert.True(host.TryReadGuestWaitOperand(address + 0x8040, bytes));
            Assert.Equal([1, 2, 3, 4], bytes);

            var shader = (IShaderPipelineHost)host;
            host.FillBuffer(word, 128, 0, false);
            translation.PendingWrites!.Mark(word, 128, 2);
            Assert.True(host.Memory.TryWrite(word, [5, 6, 7, 8]));
            Assert.True(host.Memory.TryWrite(word + 1, [9]));
            var filled = new byte[8];
            Assert.True(shader.TryPeekResidentGuestBytes(word, filled));
            Assert.Equal([5, 9, 7, 8, 0, 0, 0, 0], filled);
            Assert.True(shader.TryPeekResidentGuestBytes(word, bytes));
            Assert.Equal([5, 9, 7, 8], bytes);
            Assert.True(shader.TryReadGuestWord(word, out var value));
            Assert.Equal(0x08070905u, value);
            translation.PendingWrites.Mark(word + 2, 1, 5);
            Assert.False(shader.TryPeekResidentGuestBytes(word, bytes));

            var partial = word + 0x200;
            host.FillBuffer(partial, 126, 0, false);
            Assert.True(host.Memory.TryWrite(partial, [5, 6, 7, 8]));
            Assert.False(shader.TryPeekResidentGuestBytes(partial, new byte[8]));
            Assert.True(shader.TryPeekResidentGuestBytes(partial, bytes));
            Assert.Equal([5, 6, 7, 8], bytes);

            Assert.True(shader.TryPeekResidentGuestBytes(word + 0x40, filled));
            translation.PendingWrites.Mark(0, 1, 100, PendingWriteKind.Unplaced);
            Assert.False(shader.TryPeekResidentGuestBytes(word + 0x40, filled));
        })).WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static object NewCommandThread(PresenterUnderTest presenter) =>
        Activator.CreateInstance(CommandThreadType, [presenter.Instance, null, presenter.Harness.Memory, null, null])!;

    // A label often shares its page with buffers shaders write. The store lands on the GPU copy and in guest memory without
    // waiting for that work, and the bytes around it stay with the GPU.
    [Fact]
    public void ACommandStreamStoreBesideGpuWrittenBytesLandsWithoutTheirDownload()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var owner = harness.Worker.Run(() =>
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(address + 0x100, 0x100, isWritten: true);
                buffer.Fill(offset, 0x100, 0x77777777);
                return buffer;
            });

            LandStore(presenter, address + 0x80);

            Assert.True(harness.Cache.HasGpuDirtyBytes(address + 0x100, 0x100), "the bytes beside the store were downloaded");
            Assert.Equal(new byte[] { 1, 0, 0, 0 }, harness.ReadBacking(address + 0x80, 4));
            Assert.Equal(new byte[] { 1, 0, 0, 0 }, harness.ReadBack(owner, owner.Offset(address + 0x80), 4));

            // Over the GPU's own bytes: the store is newer than the shader's write.
            LandStore(presenter, address + 0x100);
            Assert.False(harness.Cache.HasGpuDirtyBytes(address + 0x100, 4));
            Assert.True(harness.Cache.HasGpuDirtyBytes(address + 0x104, 0xFC));
            Assert.Equal(new byte[] { 1, 0, 0, 0 }, harness.ReadBacking(address + 0x100, 4));
            Assert.Equal(new byte[] { 1, 0, 0, 0, 0x77 }, harness.ReadBack(owner, owner.Offset(address + 0x100), 5));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
    }

    // The clear keys a host fill wrote become the CPU's with a store on their page, which only the ordinary write reports.
    [Fact]
    public void ACommandStreamStoreOnAPageOfClearKeysIsReportedToTheImages()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            harness.Worker.Run(() =>
            {
                harness.Cache.ObtainBuffer(address + 0x100, 0x100, isWritten: true);
                harness.Images.NoteMetadataBytesWritten(address + 0x200, 0x100);
            });
            Assert.True(harness.Images.HoldsClearKeys(address + 0x80, 4));

            LandStore(presenter, address + 0x80);

            Assert.False(harness.Images.HoldsClearKeys(address + 0x80, 4));
            Assert.Equal(new byte[] { 1, 0, 0, 0 }, harness.Read(address + 0x80, 4));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
    }

    // The stream resets a counter that a program has counted up through an address. Guest memory still holds the value of the reset, so only the buffer can tell that
    // the store changes anything. What is bound next has to read it. told: a scan has told of the program's store, and the page stayed the CPU's, which had written
    // the word beside.
    [Theory]
    [InlineData("a store", false)]
    [InlineData("a store", true)]
    [InlineData("a store of a kernel", false)]
    [InlineData("a store of a kernel", true)]
    [InlineData("a store behind another queue's label", false)]
    [InlineData("a store behind another queue's label", true)]
    public void AStoreOfTheOldValueReachesTheBufferWhereAProgramHasStored(string kind, bool told)
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var counter = address + 0x100;
        harness.Write(counter, [1, 0, 0, 0]);
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var owner = harness.Worker.Run(() =>
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false, allowStream: false);
                // Programs store there.
                harness.Cache.NoteDeviceAddressWrites(address + 0x8000, 0x1000);
                harness.StoreUnnoticed(buffer, offset + 0x100, 7);
                return buffer;
            });
            if (told)
            {
                Assert.True(harness.Store.MarkCpuStore(counter + 4, 4));
                harness.Write(counter + 4, [5, 0, 0, 0]);
                harness.Worker.Run(() =>
                {
                    harness.Cache.ProcessPendingFaultBuffer();
                    harness.Scheduler.Finish();
                    harness.Scheduler.RunCompletedOperations();
                    harness.Cache.NoteDeviceAddressWrites(address, 0x1000);
                });
                Assert.False(harness.Cache.HasUnreportedStores);
                Assert.False(harness.Cache.HasGpuDirtyPages(address, 0x1000));
            }

            if (kind != "a store behind another queue's label") LandStore(presenter, counter, kernel: kind == "a store of a kernel");
            else
            {
                harness.Worker.Run(() =>
                {
                    var host = (ICommandStreamHost)presenter.Instance;
                    var label = address + 0xC000;
                    Assert.True(host.TryDeferEndOfPipe(33, new(EndOfPipeWriteKind.Write32, 1, label, 9, WaitForGpu: true)));
                    Assert.True(host.TryReadDeferredLabel(0, label, 4, out _, out _));
                    Assert.True(host.TryDeferOrderedWrite(0, counter, [1, 0, 0, 0]));
                    harness.Scheduler.FinishMemoryAccess();
                });
            }

            _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false, allowStream: false));
            Assert.Equal(new byte[] { 1, 0, 0, 0 }, harness.ReadBack(owner, owner.Offset(counter), 4));
            Assert.Equal(new byte[] { 1, 0, 0, 0 }, harness.ReadBacking(counter, 4));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
    }

    private static void LandStore(PresenterUnderTest presenter, ulong label, bool kernel = false)
    {
        var harness = presenter.Harness;
        var thread = NewCommandThread(presenter);
        PresenterUnderTest.AsCommandProducer(thread, () =>
            CommandThreadType.GetMethod("PostOwnedWrite")!.Invoke(thread, [label, new byte[] { 1, 0, 0, 0 }, kernel]));
        var stores = (IEnumerable)CommandThreadType.GetField("_pendingWrites", PresenterUnderTest.InstanceMembers)!.GetValue(thread)!;
        var store = Assert.Single(stores.Cast<object>());
        harness.Worker.Run(() => CommandThreadType.GetMethod("Execute", PresenterUnderTest.InstanceMembers)!.Invoke(thread, [store]));
    }
}
