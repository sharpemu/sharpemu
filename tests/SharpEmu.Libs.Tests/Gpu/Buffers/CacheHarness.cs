// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Memory;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Memory.HostViews;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// Models the render loop: relay commands first, then one unit of guest work.
// Scheduler callbacks a test supplies when a presenter under test must see the ticks.
internal sealed record SchedulerHooks(IRenderingState Rendering, Action<SubmitBundle>? PrepareSubmit, Action<ulong>? Submitted);

internal sealed class CacheWorker : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<Action> _guestWork = new();
    private readonly Thread _thread;
    private bool _stop;

    public CacheWorker(HeadlessVulkan vulkan, SchedulerHooks? hooks = null)
    {
        Relay = new GpuWorkerRelay(Wake);
        Device = new LoggingTickDevice(vulkan.NewTickDevice());
        Scheduler = new SubmissionScheduler(Device, hooks?.Rendering ?? new RecordingRenderingState(), hooks?.PrepareSubmit ?? (_ => PrepareSubmit?.Invoke()), hooks?.Submitted);
        _thread = new Thread(Run) { IsBackground = true };
        _thread.Start();
    }

    public Action? PrepareSubmit { get; set; }

    public GpuWorkerRelay Relay { get; }

    public LoggingTickDevice Device { get; }

    public SubmissionScheduler Scheduler { get; }

    public void Post(Action work)
    {
        lock (_gate)
        {
            _guestWork.Enqueue(work);
            Monitor.PulseAll(_gate);
        }
    }

    public void Run(Action work)
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim();
        Post(() =>
        {
            try
            {
                work();
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            done.Set();
        });
        done.Wait();
        if (failure != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    public T Run<T>(Func<T> work)
    {
        T result = default!;
        Run(new Action(() => result = work()));
        return result;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stop = true;
            Monitor.PulseAll(_gate);
        }

        _thread.Join();
        Scheduler.Dispose();
    }

    private void Wake()
    {
        lock (_gate)
        {
            Monitor.PulseAll(_gate);
        }
    }

    private void Run()
    {
        Relay.BindCurrentThread();
        for (;;)
        {
            Action? guest;
            lock (_gate)
            {
                while (!_stop && !Relay.HasPendingCommands && _guestWork.Count == 0)
                {
                    Monitor.Wait(_gate);
                }

                if (_stop)
                {
                    return;
                }

                Relay.RunPendingCommands();
                _guestWork.TryDequeue(out guest);
            }

            guest?.Invoke();
        }
    }
}

// Backed guest memory, the manager with its ledger, the worker and the cache under test.
internal sealed class CacheHarness : IDisposable
{
    private const ulong GuestBase = 0x2_0000_0000;
    private const ulong BackingBytes = 32UL * 1024 * 1024;

    private readonly IHostMemory _host = HostViewTestSupport.PlatformMemory;
    private readonly IHostViewMemory _views;
    private readonly HeadlessVulkan _vulkan;
    private readonly bool _ownsMemory;
    private readonly Action<string> _previousPageFatal = PageGuard.OnFatal;
    private ulong _nextBackingOffset;
    private bool _shutDown;
    private bool _shutdownFailed;

    public CacheHarness(
        HeadlessVulkan vulkan,
        Func<PhysicalVirtualMemory, IGuestBackedSpace>? backing = null,
        bool readbackLinearImages = false,
        ulong backingBytes = BackingBytes,
        SchedulerHooks? hooks = null,
        bool startScheduler = true,
        IHostViewMemory? viewHost = null,
        PhysicalVirtualMemory? memory = null,
        ICpuMemory? guest = null)
    {
        _vulkan = vulkan;
        _views = viewHost ?? HostViewMemory.Create();
        PageGuard.OnFatal = message => throw new SchedulerFatalException(message);
        _ownsMemory = memory is null;
        Memory = memory ?? new PhysicalVirtualMemory(viewHost: _views, backingBytes: backingBytes);
        Gpu = new GuestGpuMemory(Memory);
        Worker = new CacheWorker(vulkan, hooks);
        if (startScheduler)
        {
            Worker.Run(() => Worker.Scheduler.Begin(new SubmissionContext { QueueName = "cache.test", SubmissionId = 1 }));
        }

        var space = backing?.Invoke(Memory) ?? Memory;
        Cache = new GuestBufferCache(vulkan.DeviceInfo, Worker.Scheduler, Worker.Relay, Gpu.Pages, guest ?? Memory, space);
        Worker.PrepareSubmit = Cache.CopyStoredPages;
        Images = new GuestImageCache(vulkan.DeviceInfo, Worker.Scheduler, Gpu.Pages, Cache, space, readbackLinearImages);
        Cache.ImageCache = Images;
        Cache.AllocatesMappedBuffers = false;
        Gpu.AttachStores(Cache, Images);
        Gpu.AttachGpuQueue(Worker.Relay, Worker.Scheduler);
    }

    public PhysicalVirtualMemory Memory { get; }

    public GuestGpuMemory Gpu { get; }

    public CacheWorker Worker { get; }

    public GuestBufferCache Cache { get; }

    public GuestImageCache Images { get; }

    public IGuestBufferStore Store => Cache;

    public IGuestImageStore ImageStore => Images;

    public HeadlessVulkan Vulkan => _vulkan;

    public SubmissionScheduler Scheduler => Worker.Scheduler;

    // A backed view inside the guest window, registered with the manager under the given protection.
    public ulong MapBacked(ulong size, GuestPageProtection protection, ulong from = GuestBase)
    {
        var hole = HostViewTestSupport.AlignUp(size, _views.Granularity);
        Assert.True(Memory.TryHoldRangeAtOrAbove(from, hole, _views.Granularity, out var address));
        Assert.True(Memory.TryMapBacked(address, size, _nextBackingOffset, protection, out _));
        _nextBackingOffset += hole;
        Gpu.Register(address, size, protection);
        Worker.Run(static () => { });
        return address;
    }

    // Backed mappings that touch each other, each its own guest mapping. gap: between their parts of the backing.
    public ulong MapBackedNeighbours(ulong size, int count, ulong gap = 0)
    {
        size = HostViewTestSupport.AlignUp(size, _views.Granularity);
        Assert.True(Memory.TryHoldRangeAtOrAbove(GuestBase, size * (ulong)count, _views.Granularity, out var first));
        for (var index = 0UL; index < (ulong)count; index++)
        {
            Assert.True(Memory.TryMapBacked(first + index * size, size, _nextBackingOffset, GuestPageProtection.Read | GuestPageProtection.Write, out _));
            _nextBackingOffset += size + gap;
            Gpu.Register(first + index * size, size, GuestPageProtection.Read | GuestPageProtection.Write);
        }

        Worker.Run(static () => { });
        return first;
    }

    // A held range whose first `backed` bytes are mapped and registered; the rest stays a bare hole,
    // as a streamed texture maps only the resident start of its chain.
    public ulong MapBackedPrefix(ulong size, ulong backed)
    {
        var hole = HostViewTestSupport.AlignUp(size, _views.Granularity);
        backed = HostViewTestSupport.AlignUp(backed, _views.Granularity);
        Assert.True(backed < hole);
        Assert.True(Memory.TryHoldRangeAtOrAbove(GuestBase, hole, _views.Granularity, out var address));
        Assert.True(Memory.TryMapBacked(address, backed, _nextBackingOffset, GuestPageProtection.Read | GuestPageProtection.Write, out _));
        _nextBackingOffset += hole;
        Gpu.Register(address, backed, GuestPageProtection.Read | GuestPageProtection.Write);
        return address;
    }

    public ulong Granularity => _views.Granularity;

    // Two backed granules around one that stays a bare hole: registered, but without backing.
    public (ulong First, ulong Granule, ulong Last) MapBackedSandwich()
    {
        var granule = _views.Granularity;
        Assert.True(Memory.TryHoldRangeAtOrAbove(GuestBase, 3 * granule, granule, out var first));
        Assert.True(Memory.TryMapBacked(first, granule, _nextBackingOffset, GuestPageProtection.Read | GuestPageProtection.Write, out _));
        Assert.True(Memory.TryMapBacked(first + 2 * granule, granule, _nextBackingOffset + granule, GuestPageProtection.Read | GuestPageProtection.Write, out _));
        _nextBackingOffset += 2 * granule;
        Gpu.Register(first, granule, GuestPageProtection.Read | GuestPageProtection.Write);
        Gpu.Register(first + 2 * granule, granule, GuestPageProtection.Read | GuestPageProtection.Write);
        Worker.Run(static () => { });
        return (first, granule, first + 2 * granule);
    }

    public ulong MapPrivate(ulong size)
    {
        Assert.True(Memory.TryAllocateAtOrAbove(GuestBase, size, executable: false, 0x4000, out var address));
        Gpu.Register(address, size, GuestPageProtection.Read | GuestPageProtection.Write);
        Worker.Run(static () => { });
        return address;
    }

    public HostPageProtection Protection(ulong address)
    {
        Assert.True(_host.Query(address, out var info));
        return info.Protection;
    }

    public byte[] Read(ulong address, int size)
    {
        var bytes = new byte[size];
        Assert.True(Memory.TryRead(address, bytes));
        return bytes;
    }

    public byte[] ReadBacking(ulong address, int size)
    {
        var bytes = new byte[size];
        Assert.True(Memory.TryReadBacking(address, bytes));
        return bytes;
    }

    public void Write(ulong address, byte[] bytes) => Assert.True(Memory.TryWriteBacking(address, bytes));

    // For the worker: a store that the cache does not know of, as a shader makes it through a device address. GpuBuffer.Fill tells the cache of its write.
    public unsafe void StoreUnnoticed(GpuBuffer buffer, ulong offset, uint value)
    {
        var (vk, command) = (_vulkan.DeviceInfo.Vk, new CommandBuffer(Scheduler.Current.Handle));
        var barrier = new MemoryBarrier
        {
            SType = StructureType.MemoryBarrier, SrcAccessMask = AccessFlags.MemoryWriteBit, DstAccessMask = AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit,
        };
        vk.CmdPipelineBarrier(command, PipelineStageFlags.AllCommandsBit, PipelineStageFlags.AllCommandsBit, 0, 1, &barrier, 0, null, 0, null);
        vk.CmdFillBuffer(command, buffer.Handle, offset, sizeof(uint), value);
        vk.CmdPipelineBarrier(command, PipelineStageFlags.AllCommandsBit, PipelineStageFlags.AllCommandsBit, 0, 1, &barrier, 0, null, 0, null);
        Cache.NoteDeviceAddressWriter();
    }

    // Copies a device range into a fresh download buffer and waits for it.
    public byte[] ReadBack(GpuBuffer buffer, ulong offset, ulong size) => Worker.Run(() => ReadBackOnWorker(buffer, offset, size));

    public byte[] ReadBackOnWorker(GpuBuffer buffer, ulong offset, ulong size)
    {
        using var download = new GpuBuffer(_vulkan.DeviceInfo, Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, size);
        download.CopyFrom(Scheduler.Current, buffer, offset, 0, size, AccessFlags.MemoryWriteBit, AccessFlags.None, AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit, AccessFlags.HostReadBit);
        Scheduler.Finish();
        download.Invalidate(0, size);
        return download.Mapped[..(int)size].ToArray();
    }

    // A test that shut the stores down through another path marks the harness as done.
    public void MarkShutDown() => _shutDown = true;

    public void Shutdown()
    {
        Worker.Run(ShutdownOnWorker);
        _vulkan.AssertNoValidationMessages();
    }

    private void ShutdownOnWorker()
    {
        _shutDown = true;
        Worker.Relay.StopAcceptingWork();
        Worker.Relay.RunPendingCommands();
        try
        {
            Images.Shutdown();
            Cache.Shutdown();
            Cache.AsyncReadback?.Dispose();
            Cache.AsyncReadback = null;
        }
        catch (Exception)
        {
            _shutdownFailed = true;
            throw;
        }
        finally
        {
            Gpu.AttachStores(null, null);
            if (Scheduler.Active)
            {
                Scheduler.Finish();
                Scheduler.WaitForAllPriorityOperations();
            }

            Scheduler.Shutdown();
            Gpu.AttachGpuQueue(null, null);
        }
    }

    // A failed test still tears down in order so the guard fatal does not hide the assertion.
    public void Dispose()
    {
        if (!_shutDown)
        {
            try
            {
                Shutdown();
            }
            catch (Exception)
            {
            }
        }

        Images.Dispose();
        Cache.Dispose();
        Worker.Dispose();
        if (_shutdownFailed)
        {
            PageGuard.OnFatal = _ => { };
        }

        Gpu.Dispose();
        if (_ownsMemory) Memory.Dispose();
        PageGuard.OnFatal = _previousPageFatal;
    }
}
