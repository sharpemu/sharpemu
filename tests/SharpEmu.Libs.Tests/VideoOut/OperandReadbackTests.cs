// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class OperandReadbackTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const BindingFlags Members = PresenterUnderTest.InstanceMembers;
    private static readonly Type CommandThreadType = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;

    // The stream thread asks for bytes queued work is still to write. The render thread runs the request behind that work and
    // goes on; the task ends once the bytes are in guest memory.
    [Fact]
    public void AReadbackOfAnOperandCollectsTheWorkQueuedBeforeItWithoutHoldingTheRenderThread()
    {
        if (fixture.Vulkan is not { } vulkan || !OperatingSystem.IsWindows()) return;
        using var presenter = new PresenterUnderTest(vulkan);
        var harness = presenter.Harness;
        var host = (ICommandStreamHost)presenter.Instance;
        var thread = Activator.CreateInstance(CommandThreadType, Members, null, [presenter.Instance, null, harness.Memory, null, null], null)!;
        presenter.SetField("_commandThread", thread);
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
            Task? read = null;
            void Ask() => PresenterUnderTest.AsCommandProducer(thread, () => read = host.BeginGuestReadback(address, 4));

            Ask();
            Assert.Null(read);

            harness.Cache.AsyncReadback = new VulkanAsyncReadback(vulkan.DeviceInfo, harness.Scheduler, vulkan.ReadbackQueue, vulkan.QueueFamily);
            Ask();
            Assert.False(read!.IsCompleted);
            harness.Worker.Run(() =>
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(address, 4, isWritten: true);
                buffer.Fill(offset, 4, 5);
            });
            Assert.True(harness.Cache.HasGpuDirtyBytes(address, 4));

            Assert.True((bool)CommandThreadType.GetMethod("RefillDraining", Members)!.Invoke(thread, null)!);
            var request = Assert.Single(((IEnumerable)CommandThreadType.GetField("_draining", Members)!.GetValue(thread)!).Cast<object>());
            harness.Worker.Run(() => CommandThreadType.GetMethod("Execute", Members)!.Invoke(thread, [request]));

            Assert.True(SpinWait.SpinUntil(() => read.IsCompleted, 20_000));
            Assert.True(read.IsCompletedSuccessfully, read.Exception?.ToString());
            Assert.False(harness.Cache.HasGpuDirtyBytes(address, 4));
            Assert.Equal(5u, BitConverter.ToUInt32(harness.ReadBacking(address, 4)));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
            presenter.SetField("_commandThread", null!);
            harness.Worker.Run(() =>
            {
                harness.Cache.Shutdown();
                harness.Cache.AsyncReadback?.Dispose();
                harness.Cache.AsyncReadback = null;
            });
            harness.Shutdown();
        }
    }

    // A fill still to run counts as GPU work over its bytes, but the stream knows what they will hold and reads them without a
    // wait, so a conditional packet on them starts no readback.
    [Fact]
    public void AKnownFillStillToRunIsReadWithoutAWait()
    {
        if (fixture.Vulkan is not { } vulkan || !OperatingSystem.IsWindows()) return;
        using var presenter = new PresenterUnderTest(vulkan);
        var harness = presenter.Harness;
        var host = (ICommandStreamHost)presenter.Instance;
        var thread = Activator.CreateInstance(CommandThreadType, Members, null, [presenter.Instance, null, harness.Memory, null, null], null)!;
        presenter.SetField("_commandThread", thread);
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(harness.Memory, host));
        try
        {
            var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
            harness.Write(address, BitConverter.GetBytes(5u));
            var rangeKind = CommandThreadType.GetNestedType("RangeKind", BindingFlags.NonPublic)!;
            var shadowSource = CommandThreadType.GetNestedType("ShadowSource", BindingFlags.NonPublic)!;
            PresenterUnderTest.AsCommandProducer(thread, () =>
            {
                var sequence = CommandThreadType.GetMethod("PostRange")!.Invoke(thread, [new Action(static () => { }), address, 8UL, Enum.Parse(rangeKind, "Fill"), null])!;
                CommandThreadType.GetMethod("NoteKnownWrite", [typeof(KnownGpuWrite), typeof(long), shadowSource])!
                    .Invoke(thread, [new KnownGpuWrite(address, [0u, 0u], 2), sequence, Enum.Parse(shadowSource, "Fill")]);

                var value = BitConverter.GetBytes(9u);
                Assert.True(host.HasGpuWrittenCommandData(address, 4));
                Assert.True(host.TryPeekGuest(address, value));
                Assert.Equal(0u, BitConverter.ToUInt32(value));
                Assert.Equal(5u, BitConverter.ToUInt32(harness.ReadBacking(address, 4)));
            });
        }
        finally
        {
            presenter.SetField("_commandThread", null!);
        }

        harness.Shutdown();
    }

    private delegate bool PendingFillReader(ulong address, Span<byte> destination, out long sequence);

    [Fact]
    public void AWordOfALargeFillStillToRunIsReadWithoutAWait()
    {
        if (fixture.Vulkan is not { } vulkan || !OperatingSystem.IsWindows()) return;
        using var presenter = new PresenterUnderTest(vulkan);
        var harness = presenter.Harness;
        var host = (ICommandStreamHost)presenter.Instance;
        var thread = Activator.CreateInstance(CommandThreadType, Members, null, [presenter.Instance, null, harness.Memory, null, null], null)!;
        presenter.SetField("_commandThread", thread);
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(harness.Memory, host));
        try
        {
            const ulong size = 0x10000;
            var address = harness.MapBacked((int)size * 2, ImageCacheTestSupport.ReadWrite);
            harness.Write(address + size, BitConverter.GetBytes(5u));
            uint? Peek(ulong at)
            {
                var value = new byte[4];
                return host.TryPeekGuest(at, value) ? BitConverter.ToUInt32(value) : null;
            }

            PresenterUnderTest.AsCommandProducer(thread, () =>
            {
                host.FillBuffer(address, size, 0x11223344, isGds: false);
                Assert.Equal(0x11223344u, Peek(address + size - 4));
                Assert.Equal(0x33441122u, Peek(address + 2));
                Assert.Equal(5u, Peek(address + size));

                CommandThreadType.GetMethod("PostOwnedWrite")!.Invoke(thread, [address + 0x100, new byte[] { 1, 2, 3, 4 }, false]);
                Assert.Equal(0x04030201u, Peek(address + 0x100));
                Assert.Equal(0x11223344u, Peek(address + 0x104));

                host.FillBuffer(address + 0x8000, 0x4000, 7, isGds: false);
                Assert.Equal(7u, Peek(address + 0x8000));
                Assert.Equal(0x11223344u, Peek(address + 0x7FFC));

                var rangeKind = CommandThreadType.GetNestedType("RangeKind", BindingFlags.NonPublic)!;
                CommandThreadType.GetMethod("PostRange")!
                    .Invoke(thread, [new Action(static () => { }), address + 0xC000, 0x1000UL, Enum.Parse(rangeKind, "Copy"), null]);
                var pendingFill = CommandThreadType.GetMethod("TryReadPendingFill")!.CreateDelegate<PendingFillReader>(thread);
                Assert.False(pendingFill(address + 0xC000, new byte[4], out _));
                Assert.True(pendingFill(address + 0xD000, new byte[4], out _));
            });
        }
        finally
        {
            presenter.SetField("_commandThread", null!);
        }

        harness.Shutdown();
    }
}
