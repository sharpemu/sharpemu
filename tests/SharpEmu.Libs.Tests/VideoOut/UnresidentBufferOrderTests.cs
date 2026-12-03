// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

// A buffer that starts in an unresident PRT page binds as a null buffer. The render thread applies the mapping changes
// handed to the GPU queue before each item it records; a recording worker runs ahead of it, so only the render thread
// decides that a page is unresident.
public sealed class UnresidentBufferOrderTests
{
    private const ulong Page = 0x4000;
    private const ulong Address = 0xF0_0000_0000;

    // The guest maps the page before the item: the change waits on the GPU queue while a worker records the item.
    [Fact]
    public void ABufferInAPageMappedBeforeTheItemIsNotBoundAsNull()
    {
        var memory = new PageMemory();
        using var aperture = new PrtAperture(Address, 0x10 * Page);
        var relay = new GpuWorkerRelay(static () => { });
        relay.Post(() => memory.Map(Address));

        var serial = Assert.Throws<SerialRequiredException>(() => IsUnresident(memory, worker: true));
        Assert.True(serial.Resumable);
        Assert.False(OnRenderThread(relay, () => IsUnresident(memory, worker: false)));
    }

    // The guest unmaps the page before the item: a worker still reads the page and binds it, the join finds the buffer it
    // obtained changed, and the render thread decides after the unmap.
    [Fact]
    public void ABufferInAPageUnmappedBeforeTheItemIsBoundAsNull()
    {
        var memory = new PageMemory();
        memory.Map(Address);
        using var aperture = new PrtAperture(Address, 0x10 * Page);
        var relay = new GpuWorkerRelay(static () => { });
        relay.Post(() => memory.Unmap(Address));

        Assert.False(IsUnresident(memory, worker: true));
        Assert.True(OnRenderThread(relay, () => IsUnresident(memory, worker: false)));
    }

    // With no mapping change pending the render thread decides as before, and a worker binds a page it can read.
    [Fact]
    public void WithoutAPendingChangeTheDecisionIsUnchanged()
    {
        var memory = new PageMemory();
        using var aperture = new PrtAperture(Address, 0x10 * Page);

        Assert.True(IsUnresident(memory, worker: false));
        memory.Map(Address);
        Assert.False(IsUnresident(memory, worker: false));
        Assert.False(IsUnresident(memory, worker: true));
        // Unreadable memory outside every PRT range is not an unresident page.
        Assert.False(IsUnresident(memory, worker: true, Address + 0x20 * Page));
    }

    // The callers read a buffer's start once and ask about an unreadable start only.
    private static bool IsUnresident(ICpuMemory memory, bool worker, ulong address = Address)
    {
        if (memory.CanRead(address, 1))
        {
            return false;
        }

        var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        PresenterUnderTest.RecordingHostType.GetField("_guestMemory", PresenterUnderTest.InstanceMembers)!.SetValue(host, memory);
        PresenterUnderTest.RecordingHostType.GetField("_worker", PresenterUnderTest.InstanceMembers)!.SetValue(host, worker);
        try
        {
            return (bool)PresenterUnderTest.RecordingHostType
                .GetMethod("IsUnresidentPrtPage", PresenterUnderTest.InstanceMembers)!
                .Invoke(host, [address])!;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }
    }

    // The render thread runs the relay's pending commands before it records an item.
    private static bool OnRenderThread(GpuWorkerRelay relay, Func<bool> item)
    {
        var result = false;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                relay.BindCurrentThread();
                relay.RunPendingCommands();
                result = item();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        });
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }

    // Guest memory mapped a page at a time.
    private sealed class PageMemory : ICpuMemory
    {
        private readonly HashSet<ulong> _pages = [];

        public void Map(ulong address)
        {
            lock (_pages) _pages.Add(address / Page);
        }

        public void Unmap(ulong address)
        {
            lock (_pages) _pages.Remove(address / Page);
        }

        public bool CanRead(ulong address, ulong size)
        {
            lock (_pages)
            {
                for (var page = address / Page; page <= (address + size - 1) / Page; page++)
                {
                    if (!_pages.Contains(page)) return false;
                }

                return size != 0;
            }
        }

        public bool TryRead(ulong virtualAddress, Span<byte> destination)
        {
            if (!CanRead(virtualAddress, (ulong)destination.Length)) return false;
            destination.Clear();
            return true;
        }

        public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source) => CanRead(virtualAddress, (ulong)source.Length);
    }

    // A PRT aperture in the last slot, restored on dispose.
    private sealed class PrtAperture : IDisposable
    {
        private const int Slot = 2;
        private static readonly FieldInfo Apertures =
            typeof(KernelRuntimeCompatExports).GetField("_prtApertures", BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly object Gate =
            typeof(KernelRuntimeCompatExports).GetField("_prtApertureGate", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        private readonly (ulong Base, ulong Size) _previous;

        public PrtAperture(ulong address, ulong size)
        {
            lock (Gate)
            {
                var apertures = ((ulong Base, ulong Size)[])Apertures.GetValue(null)!;
                _previous = apertures[Slot];
                apertures[Slot] = (address, size);
            }
        }

        public void Dispose()
        {
            lock (Gate)
            {
                var apertures = ((ulong Base, ulong Size)[])Apertures.GetValue(null)!;
                apertures[Slot] = _previous;
            }
        }
    }
}
