// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Tests.VideoOut;

// The production presenter's CPU ownership query over a real page tracker, published dirty-byte set and pending
// tracker.
internal static class PresenterProbeHost
{
    internal const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static void Set(object target, string name, object? value) =>
        target.GetType().GetField(name, Fields)!.SetValue(target, value);

    internal static ICommandStreamHost Create(GuestPageTracker pages, AvlSpanSet ranges, PendingGpuWrites pending)
    {
        var type = typeof(VulkanVideoPresenter).GetNestedType("Presenter", BindingFlags.NonPublic)!;
        var host = (ICommandStreamHost)RuntimeHelpers.GetUninitializedObject(type);
        var translation = RuntimeHelpers.GetUninitializedObject(typeof(AgcExports.CommandStreamTranslation));
        Set(translation, "_executor", new RenderExecutor(host.RenderHost!, null!, (IResolvedCommandSink)null!, pending));
        Set(host, "_translation", translation);
        Set(host, "_guestPublications", new PendingGuestPublications());
        Set(host, "_bufferCache", NewCache(pages, ranges));
        return host;
    }

    // Even a bare command stream ends pending copies at stream order points.
    internal static GuestBufferCache BareCache()
    {
        var cache = (GuestBufferCache)RuntimeHelpers.GetUninitializedObject(typeof(GuestBufferCache));
        Set(cache, "_sweepCopy", new ParallelGuestCopy(new Gpu.Buffers.ParallelGuestCopyTests.PatternMemory(), 0));
        return cache;
    }

    // A buffer cache without a device, over a real page tracker.
    internal static GuestBufferCache NewCache(GuestPageTracker pages, AvlSpanSet ranges)
    {
        var cache = BareCache();
        Set(cache, "_tracker", pages);
        Set(cache, "_gpuModifiedRanges", ranges);
        Set(cache, "_faults", RuntimeHelpers.GetUninitializedObject(typeof(BdaFaultProcessor)));
        Set(cache, "_readBack", new ReadBackSet());
        Set(cache, "_reportGate", new Lock());
        Set(cache, "_awaitedReports", Array.Empty<GuestSpan>());
        Set(cache, "<IndirectArgumentWrites>k__BackingField", new IndirectArgumentWrites());
        Set(cache, "<HostWrites>k__BackingField", new HostWriteStamps());
        Set(cache, "<GpuRangeChanges>k__BackingField", new HostWriteStamps());
        return cache;
    }

    internal static GuestBufferCache Cache(ICommandStreamHost host) =>
        (GuestBufferCache)host.GetType().GetField("_bufferCache", Fields)!.GetValue(host)!;

    // A command thread object that is never started. Its producer is whichever thread later calls BecomeProducer.
    internal static object AttachCommandThread(ICommandStreamHost host)
    {
        var field = host.GetType().GetField("_commandThread", Fields)!;
        var command = Activator.CreateInstance(field.FieldType, [host, null, null, null, null])!;
        field.SetValue(host, command);
        return command;
    }

    internal static void BecomeProducer(object command)
    {
        command.GetType().GetField("_thread", Fields)!.SetValue(command, Thread.CurrentThread);
        if (!(bool)command.GetType().GetProperty("IsProducerThread")!.GetValue(command)!)
            throw new InvalidOperationException("The current thread did not become the command producer.");
    }

    // A queued fill or copy elsewhere, as PostRange leaves it before the render thread runs it.
    internal static void QueueRange(object command, ulong address, ulong size)
    {
        var type = command.GetType();
        var itemType = type.GetNestedType("Item", BindingFlags.NonPublic | BindingFlags.Public)!;
        var item = Activator.CreateInstance(itemType)!;
        itemType.GetField("Address")!.SetValue(item, address);
        itemType.GetField("RangeSize")!.SetValue(item, size);
        var list = type.GetField("_pendingRanges", Fields)!.GetValue(command)!;
        list.GetType().GetMethod("Add")!.Invoke(list, [item]);
        type.GetField("_pendingRangeCount", Fields)!.SetValue(command, 1);
        var snapshot = Array.CreateInstance(itemType, 1);
        snapshot.SetValue(item, 0);
        type.GetField("_pendingRangeSnapshot", Fields)!.SetValue(command, snapshot);
    }

    internal static object WriteLock(object command) => command.GetType().GetField("_writeLock", Fields)!.GetValue(command)!;
}
