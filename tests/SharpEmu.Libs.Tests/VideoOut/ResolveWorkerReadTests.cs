// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class ResolveWorkerReadTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public ResolveWorkerReadTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    // A compute ticket's take checks again only the reads its worker logged, so a read the worker cannot serve refuses the
    // ticket; a draw's worker still reports the failed read to the resource materializer.
    [Fact]
    public void AReadAWorkerCannotServeRefusesATicketButNotADraw()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var (first, granule, _) = presenter.Harness.MapBackedSandwich();
        var hole = first + granule;
        var host = (ICommandStreamHost)presenter.Instance;
        var reader = (IShaderPipelineHost)presenter.Instance;

        var drawReads = new ResolveReadLog();
        host.BeginWorkerResolve(5, drawReads);
        try
        {
            Assert.False(reader.TryReadGuestWord(hole, out _));
        }
        finally
        {
            host.EndWorkerResolve();
        }

        var ticketReads = new ResolveReadLog();
        host.BeginWorkerResolve(long.MaxValue, ticketReads);
        try
        {
            var refusal = Assert.Throws<SerialResolveRequiredException>(() => reader.TryReadGuestWord(hole, out _));
            Assert.Equal("ticket read unreadable", refusal.Message);
        }
        finally
        {
            host.EndWorkerResolve();
        }

        Assert.Equal(0, drawReads.Count);
        Assert.Equal(0, ticketReads.Count);
    }

    // A remembered page serves later reads without the per-run publication check, so a page with a publication pending
    // anywhere on it is not remembered: a later read of the published range still sends the draw to the stream.
    [Fact]
    public void APageWithAPendingPublicationIsNotRememberedForDirectReads()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var contents = Enumerable.Range(0, 0x1000).Select(index => (byte)(index * 7)).ToArray();
        Assert.True(harness.Memory.TryWrite(address, contents));
        var threadType = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;
        presenter.SetField("_commandThread", Activator.CreateInstance(threadType,
            presenter.Instance, presenter.GetField<CommandStreamQueue>("_commandStream"), harness.Memory, (Action<AgcExports.DeferredWork>)(_ => { }),
            (Func<SliceResult>)(() => SliceResult.NoWork))!);
        presenter.SetField("_translation", RuntimeHelpers.GetUninitializedObject(typeof(AgcExports.CommandStreamTranslation)));
        var host = (ICommandStreamHost)presenter.Instance;
        var reader = (IShaderPipelineHost)presenter.Instance;
        var bytes = new byte[4];

        host.BeginWorkerResolve(5, new ResolveReadLog());
        try
        {
            Assert.True(reader.TryReadResidentGuestBytes(address + 0x40, bytes, false));
        }
        finally
        {
            host.EndWorkerResolve();
        }

        var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
        pending.AddWrite(33, address + 0x800, 4);
        var reads = new ResolveReadLog();
        host.BeginWorkerResolve(6, reads);
        try
        {
            Assert.True(reader.TryReadResidentGuestBytes(address + 0x40, bytes, false));
            Assert.Equal(contents.AsSpan(0x40, 4).ToArray(), bytes);
            var refusal = Assert.Throws<SerialResolveRequiredException>(() => reader.TryReadResidentGuestBytes(address + 0x800, bytes, false));
            Assert.Equal("pending publication read", refusal.Message);
        }
        finally
        {
            host.EndWorkerResolve();
        }

        Assert.Equal(1, reads.Count);
        presenter.SetField("_commandThread", null!);
        harness.Shutdown();
    }

    [Fact]
    public void AHostWriteWithoutAVersionRefusesTheWorkerReadsItChanged()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var address = StartCleanReads(presenter);
        var reads = ReadOnWorker(presenter, 5, address + 0x40, out _);
        Assert.True(((ICommandStreamHost)presenter.Instance).ValidateWorkerReads(reads));

        presenter.Harness.Cache.WriteHostMemory(address + 0x40, BitConverter.GetBytes(0xA5A5A5A5u));

        Assert.False(((ICommandStreamHost)presenter.Instance).ValidateWorkerReads(reads));
        StopCleanReads(presenter);
    }

    [Fact]
    public void AHostWriteElsewhereKeepsTheWorkerReads()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var address = StartCleanReads(presenter);
        var other = presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var reads = ReadOnWorker(presenter, 5, address + 0x40, out _);

        presenter.Harness.Cache.WriteHostMemory(other + 0x40, BitConverter.GetBytes(0xA5A5A5A5u));

        Assert.True(((ICommandStreamHost)presenter.Instance).ValidateWorkerReads(reads));
        StopCleanReads(presenter);
    }

    private static ulong StartCleanReads(PresenterUnderTest presenter)
    {
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        Assert.True(harness.Memory.TryWrite(address, Enumerable.Range(0, 0x1000).Select(index => (byte)(index * 7)).ToArray()));
        var threadType = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;
        presenter.SetField("_commandThread", Activator.CreateInstance(threadType,
            presenter.Instance, presenter.GetField<CommandStreamQueue>("_commandStream"), harness.Memory, (Action<AgcExports.DeferredWork>)(_ => { }),
            (Func<SliceResult>)(() => SliceResult.NoWork))!);
        presenter.SetField("_translation", RuntimeHelpers.GetUninitializedObject(typeof(AgcExports.CommandStreamTranslation)));
        return address;
    }

    private static void StopCleanReads(PresenterUnderTest presenter)
    {
        presenter.SetField("_commandThread", null!);
        presenter.Harness.Shutdown();
    }

    private static ResolveReadLog ReadOnWorker(PresenterUnderTest presenter, long sequence, ulong address, out byte[] bytes)
    {
        var host = (ICommandStreamHost)presenter.Instance;
        var reads = new ResolveReadLog();
        bytes = new byte[4];
        host.BeginWorkerResolve(sequence, reads);
        try
        {
            Assert.True(((IShaderPipelineHost)presenter.Instance).TryReadResidentGuestBytes(address, bytes, false));
        }
        finally
        {
            host.EndWorkerResolve();
        }

        return reads;
    }
}
