// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.GuestMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// The ordering rules of GuestBufferCache.Landing.cs: who writes a readback's bytes, and what may happen between the copy
// and its publish.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferReadbackLandingTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Size = 0x10000;
    private readonly HeadlessVulkan? _vulkan = fixture.Vulkan;

    private sealed class WatchedBacking(IGuestBackedSpace inner) : IGuestBackedSpace
    {
        public Action<ulong, int>? BeforeWrite;
        public Action? BeforeLease;
        public Action? AfterLease;

        public bool TryWriteBacking(ulong address, ReadOnlySpan<byte> data)
        {
            BeforeWrite?.Invoke(address, data.Length);
            return inner.TryWriteBacking(address, data);
        }

        public bool TryEnterBackingAliasAccess(out int lease)
        {
            BeforeLease?.Invoke();
            return inner.TryEnterBackingAliasAccess(out lease);
        }

        public void ExitBackingAliasAccess(int lease)
        {
            inner.ExitBackingAliasAccess(lease);
            AfterLease?.Invoke();
        }

        public bool TryResolveBackingAlias(ulong address, ulong size, out ulong alias)
        {
            BeforeWrite?.Invoke(address, (int)size);
            return inner.TryResolveBackingAlias(address, size, out alias);
        }

        public bool TryReadBacking(ulong address, Span<byte> data) => inner.TryReadBacking(address, data);
        public bool TryHoldRange(ulong address, ulong size) => inner.TryHoldRange(address, size);
        public bool TryHoldRangeAtOrAbove(ulong searchStart, ulong size, ulong alignment, out ulong address) =>
            inner.TryHoldRangeAtOrAbove(searchStart, size, alignment, out address);
        public bool TryMapBacked(ulong address, ulong size, ulong backingOffset, GuestPageProtection protection, out SharpEmu.HLE.Host.HostViewFailure failure) =>
            inner.TryMapBacked(address, size, backingOffset, protection, out failure);
        public bool TryUnmapBacked(ulong address, ulong size) => inner.TryUnmapBacked(address, size);
        public bool TryClearBacking(ulong offset, ulong size) => inner.TryClearBacking(offset, size);
        public bool IsBackedView(ulong address) => inner.IsBackedView(address);
        public bool IsBackedRange(ulong address, ulong size) => inner.IsBackedRange(address, size);
        public bool TryGetMappingBounds(ulong address, out ulong begin, out ulong end) => inner.TryGetMappingBounds(address, out begin, out end);
    }

    // A readback whose reader stands still in the middle of its first write to guest memory.
    private sealed class StoppedReader : IDisposable
    {
        private readonly WatchedBacking _backing;
        private readonly ManualResetEventSlim _writing = new();
        private readonly ManualResetEventSlim _go = new();
        private readonly Task<bool> _read;

        public StoppedReader(CacheHarness harness, WatchedBacking backing, ulong address)
        {
            _backing = backing;
            var stopped = 0;
            backing.BeforeWrite = (_, _) =>
            {
                if (Interlocked.Exchange(ref stopped, 1) != 0) return;
                _writing.Set();
                Assert.True(_go.Wait(15_000));
            };
            _read = OnThread(() => harness.Cache.DownloadToCpu(address, 4));
            if (_writing.Wait(10_000)) return;
            Dispose();
            Assert.Fail("The reader never wrote to guest memory.");
        }

        public bool Finish()
        {
            _go.Set();
            return Ends(_read) && _read.Result;
        }

        public void Dispose()
        {
            _backing.BeforeWrite = null;
            _go.Set();
            // A failed test must not free the guest memory under the reader.
            _ = Ends(_read);
        }
    }

    private static Task<T> OnThread<T>(Func<T> work) => Task.Factory.StartNew(work, TaskCreationOptions.LongRunning);

    private static bool Ends(Task task) => Task.WhenAny(task, Task.Delay(20_000)).GetAwaiter().GetResult() == task;

    private static void Run(HeadlessVulkan? vulkan, bool eager, Action<CacheHarness, WatchedBacking, ulong> test)
    {
        if (vulkan is null || !GatePrerequisites.Ready(vulkan)) return;
        WatchedBacking? backing = null;
        using var harness = new CacheHarness(vulkan, memory => backing = new WatchedBacking(memory));
        using var fatal = new FatalScope();
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(vulkan.DeviceInfo, harness.Scheduler, vulkan.ReadbackQueue, vulkan.QueueFamily, harness.Scheduler.QueueGate);
        harness.Cache.EagerReadbacksEnabled = eager;
        try
        {
            var address = harness.MapBacked(Size, ReadWrite);
            harness.Worker.Run(() => _ = harness.Cache.ObtainBuffer(address, Size, isWritten: false));
            test(harness, backing!, address);
        }
        finally
        {
            backing!.BeforeWrite = null;
            if (harness.Cache.AsyncReadback is not null) harness.Shutdown();
        }
    }

    private static void GpuWrite(CacheHarness harness, ulong address, ulong size, uint value) =>
        harness.Worker.Run(() => RecordGpuWrite(harness, address, size, value));

    private static void RecordGpuWrite(CacheHarness harness, ulong address, ulong size, uint value)
    {
        var (buffer, offset) = harness.Cache.ObtainBuffer(address, size, isWritten: true);
        buffer.Fill(offset, size, value);
    }

    private static uint Word(CacheHarness harness, ulong address) => BitConverter.ToUInt32(harness.ReadBacking(address, 4));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheRenderThreadWritesNoBytesOfAReadback(bool readAhead) => Run(_vulkan, readAhead, (harness, backing, address) =>
    {
        GpuWrite(harness, address, 0x100, 1);
        Assert.True(harness.Cache.DownloadToCpu(address, 4));

        var writers = new ConcurrentBag<int>();
        backing.BeforeWrite = (_, _) => writers.Add(Environment.CurrentManagedThreadId);
        GpuWrite(harness, address, 0x100, 2);
        if (readAhead)
        {
            harness.Worker.Run(() =>
            {
                harness.Scheduler.Finish();
                harness.Cache.OnBatchSubmitted();
            });
            Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
        }

        Assert.True(harness.Cache.DownloadToCpu(address, 4));
        Assert.Contains(Environment.CurrentManagedThreadId, writers);
        Assert.Equal(2u, Word(harness, address));
        Assert.False(harness.Cache.HasGpuDirtyBytes(address, 0x100));
        Assert.NotEmpty(writers);
        Assert.DoesNotContain(harness.Worker.Run(() => Environment.CurrentManagedThreadId), writers);
    });

    // On return from the last alias lease the bytes are present but still protected.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGuestPublishesWithoutACompletionCommand(bool write) => Run(_vulkan, false, (harness, backing, address) =>
    {
        GpuWrite(harness, address, Size, 3);
        using ManualResetEventSlim copied = new(), publish = new();
        backing.AfterLease = () =>
        {
            copied.Set();
            Assert.True(publish.Wait(10_000));
        };
        var read = OnThread(() => write ? harness.Store.MarkCpuStore(address, 4) : harness.Cache.DownloadToCpu(address, 4));
        try
        {
            Assert.True(copied.Wait(10_000));
            Assert.Equal(3u, Word(harness, address));
            Assert.True(harness.Cache.HasGpuDirtyPages(address, Size));
            harness.Worker.Run(() =>
            {
                publish.Set();
                Assert.True(read.Wait(2000), "The reader posted a completion to the blocked render thread.");
            });
        }
        finally
        {
            publish.Set();
            Assert.True(Ends(read) && read.Result);
        }
        Assert.False(harness.Cache.HasGpuDirtyPages(address, Size));
        Assert.Equal(write, harness.Cache.HasCpuDirtyPages(address, 4));
    });

    [Fact]
    public void AGuestTakesAReadAheadWithoutABeginCommand() => Run(_vulkan, true, (harness, _, address) =>
    {
        GpuWrite(harness, address, Size, 1);
        Assert.True(harness.Cache.DownloadToCpu(address, 4));
        GpuWrite(harness, address, Size, 2);
        Task<bool> read = null!;
        var independent = harness.Worker.Run(() =>
        {
            harness.Scheduler.Finish();
            harness.Cache.OnBatchSubmitted();
            Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
            read = OnThread(() => harness.Cache.DownloadToCpu(address, 4));
            return read.Wait(2000);
        });
        Assert.True(Ends(read) && read.Result);
        Assert.True(independent);
        Assert.Equal(2u, Word(harness, address));
        Assert.Equal(1, harness.Cache.EagerReadbacksUsed);
    });

    [Fact]
    public void AWriterBetweenSamplingAndRegisteringTheCopyRefusesTheTicket() => Run(_vulkan, false, (harness, _, address) =>
    {
        GpuWrite(harness, address, Size, 1);
        var buffer = harness.Worker.Run(() => harness.Cache.MarkContents(address, 4).Buffer!);
        harness.Worker.Run(harness.Scheduler.Finish);
        var writes = buffer.GpuWrites;
        var tick = buffer.LastGpuWriteTick;
        GpuWrite(harness, address, Size, 2);
        Assert.False(harness.Cache.AsyncReadback!.TryBeginSubmitted(
            [new ReadbackPiece(buffer, buffer.Offset(address), 4)], tick, writes, out var refused));
        Assert.Null(refused);
        Assert.True(harness.Cache.DownloadToCpu(address, 4));
        Assert.Equal(2u, Word(harness, address));
    });

    [Fact]
    public void ASubmittedWriterNeedsNoBeginCommand() => Run(_vulkan, false, (harness, _, address) =>
    {
        GpuWrite(harness, address, Size, 9);
        Task<bool> read = null!;
        var independent = harness.Worker.Run(() =>
        {
            harness.Scheduler.Finish();
            read = OnThread(() => harness.Cache.DownloadToCpu(address, 4));
            return read.Wait(2000);
        });
        Assert.True(Ends(read) && read.Result);
        Assert.True(independent);
        Assert.Equal(9u, Word(harness, address));
    });

    [Theory]
    [InlineData("writer")]
    [InlineData("merge")]
    [InlineData("unmap")]
    [InlineData("store")]
    [InlineData("shutdown")]
    public void OwnershipChangesAfterTheLastCopyWin(string change) => Run(_vulkan, false, (harness, backing, mapped) =>
    {
        var address = change == "merge" ? harness.MapBacked(Size, ReadWrite) : mapped;
        GpuWrite(harness, address, 0x100, 1);
        using ManualResetEventSlim ready = new(), resume = new();
        backing.AfterLease = () =>
        {
            backing.AfterLease = null;
            ready.Set();
            Assert.True(resume.Wait(15_000));
        };
        var read = OnThread(() => harness.Cache.DownloadToCpu(address, 4));
        try
        {
            Assert.True(ready.Wait(10_000));
            Assert.Equal(1u, Word(harness, address));
            Assert.True(harness.Cache.HasGpuDirtyPages(address, 4));
            switch (change)
            {
                case "merge":
                    harness.Worker.Run(() =>
                    {
                        var owner = harness.Cache.MarkContents(address, 4).Buffer;
                        Assert.NotSame(owner, harness.Cache.ObtainBuffer(address, 0xC000, false, allowStream: false).Buffer);
                    });
                    break;
                case "writer":
                    GpuWrite(harness, address, 0x100, 7);
                    break;
                case "shutdown":
                    harness.Shutdown();
                    break;
                case "unmap":
                    harness.Gpu.Unregister(address, Size);
                    Assert.True(harness.Memory.TryUnmapBacked(address, Size));
                    Assert.True(harness.Memory.TryMapBacked(address, Size, Size, ReadWrite, out _));
                    harness.Gpu.Register(address, Size, ReadWrite);
                    harness.Write(address, BitConverter.GetBytes(7u));
                    break;
                case "store":
                    Assert.True(harness.Worker.Run(() => harness.Store.MarkCpuStore(address, 4)));
                    harness.Write(address, BitConverter.GetBytes(7u));
                    break;
            }
        }
        finally
        {
            resume.Set();
            Assert.True(Ends(read) && read.Result);
        }
        Assert.Equal(change is "shutdown" or "merge" ? 1u : 7u, Word(harness, address));
        Assert.True(harness.Cache.StalePiecesKept > 0, "A withdrawn copy was published.");
        if (change is "merge" or "writer") Assert.Equal(1, harness.Cache.PendingReadbacksRetried);
        if (change == "store") Assert.True(harness.Cache.HasCpuDirtyPages(address, 4));
    });

    [Fact]
    public void TheWorkerPublishesWithoutAnotherPump() => Run(_vulkan, true, (harness, backing, address) =>
    {
        using var go = HandOver(harness, backing, address, [], 2);
        go.Set();
        Assert.True(SpinWait.SpinUntil(() => !harness.Cache.HasGpuDirtyPages(address, Size), 2000));
        Assert.Equal(2u, Word(harness, address + Size - 4));
    });

    // Stop after the device wait, before the first claim. No queue lock or alias lease is held.
    private static void BeforeCopy(CacheHarness harness, WatchedBacking backing, ulong address, Action between)
    {
        using ManualResetEventSlim ready = new(), resume = new();
        var read = OnThread(() =>
        {
            var reader = Environment.CurrentManagedThreadId;
            backing.BeforeLease = () =>
            {
                if (Environment.CurrentManagedThreadId != reader) return;
                backing.BeforeLease = null;
                ready.Set();
                Assert.True(resume.Wait(15_000));
            };
            return harness.Cache.DownloadToCpu(address, 4);
        });
        try
        {
            Assert.True(ready.Wait(10_000));
            between();
        }
        finally
        {
            resume.Set();
            Assert.True(Ends(read) && read.Result);
        }
    }

    [Fact]
    public void AReportGivesTheUnstoredPageToACpuStoreBeforeTheCopy() => Run(_vulkan, false, (harness, backing, address) =>
    {
        var other = address + 0x4000;
        GpuWrite(harness, address, Size, 1);
        Assert.True(harness.Cache.DownloadToCpu(address, 4));
        harness.Worker.Run(() =>
        {
            // The binding submits with the demand. Its empty report gives the second page back.
            _ = harness.Cache.ObtainBuffer(address, Size, isWritten: true, reportsPages: true);
            RecordGpuWrite(harness, address, 4, 2);
        });
        BeforeCopy(harness, backing, address, () =>
        {
            Assert.True(harness.Cache.HasGpuDirtyPages(other, 4));
            harness.Worker.Run(() =>
            {
                harness.Scheduler.Finish();
                harness.Cache.PumpEagerReadbacks();
            });
            Assert.True(harness.Store.MarkCpuStore(other, 4));
            Assert.False(harness.Cache.HasGpuDirtyPages(other, 4));
            harness.Write(other, BitConverter.GetBytes(7u));
        });
        Assert.Equal(7u, Word(harness, other));
        Assert.Equal(2u, Word(harness, address));
        Assert.True(harness.Cache.HasCpuDirtyPages(other, 4));
    });

    [Theory]
    [InlineData("CPU store")]
    [InlineData("new GPU writer")]
    [InlineData("unmap")]
    public void APageGivenBackBeforeTheCopyKeepsItsNewBytes(string change) => Run(_vulkan, false, (harness, backing, address) =>
    {
        GpuWrite(harness, address, Size, 1);
        BeforeCopy(harness, backing, address, () =>
        {
            if (change == "unmap")
            {
                harness.Gpu.Unregister(address, Size);
                Assert.True(harness.Memory.TryUnmapBacked(address, Size));
                Assert.True(harness.Memory.TryMapBacked(address, Size, Size, ReadWrite, out _));
                harness.Gpu.Register(address, Size, ReadWrite);
            }
            else if (change == "new GPU writer")
            {
                GpuWrite(harness, address, Size, 7);
                Assert.True(harness.Worker.Run(() => harness.Cache.DownloadToCpu(address, 4)));
                Assert.Equal(7u, Word(harness, address));
                return;
            }
            else
            {
                Assert.True(harness.Worker.Run(() => harness.Store.MarkCpuStore(address, 4)));
            }
            harness.Write(address, BitConverter.GetBytes(7u));
        });
        Assert.Equal(7u, Word(harness, address));
        Assert.False(harness.Cache.HasGpuDirtyPages(address, 4));
    });

    [Fact]
    public void ShutdownCanDrainAndReleaseStagingBeforeTheGuestClaimsIt() => Run(_vulkan, false, (harness, backing, address) =>
    {
        GpuWrite(harness, address, Size, 3);
        BeforeCopy(harness, backing, address, harness.Shutdown);
        Assert.Equal(3u, Word(harness, address));
        Assert.Null(harness.Cache.AsyncReadback);
    });

    // Writing on the GPU can proceed even while the guest is copying.
    [Fact]
    public void AGpuWriteRecordedDuringTheCopyKeepsThePagesDirty() => Run(_vulkan, eager: false, (harness, backing, address) =>
    {
        GpuWrite(harness, address, 0x100, 1);
        using var reader = new StoppedReader(harness, backing, address);
        GpuWrite(harness, address, 0x100, 2);
        Assert.True(reader.Finish());

        Assert.Equal(1, harness.Cache.PendingReadbacksRetried);
        Assert.Equal(2u, Word(harness, address));
        Assert.Equal(2u, Word(harness, address + 0xFC));
        Assert.False(harness.Cache.HasGpuDirtyBytes(address, 0x100));
    });

    // The store waits for the copy in progress, and its bytes stay.
    [Fact]
    public void AStoreOverBytesBeingCopiedLandsAfterThem() => Run(_vulkan, eager: false, (harness, backing, address) =>
    {
        GpuWrite(harness, address, 0x100, 1);
        using var reader = new StoppedReader(harness, backing, address);
        var store = OnThread(() => harness.Worker.Run(() => harness.Cache.TryWriteOverGpuBytes(address + 0x10, BitConverter.GetBytes(7u))));
        Assert.False(store.Wait(100));
        Assert.True(reader.Finish());
        Assert.True(Ends(store) && store.Result);

        Assert.Equal(7u, Word(harness, address + 0x10));
        Assert.Equal(1u, Word(harness, address));
        Assert.Equal(1u, Word(harness, address + 0x14));
    });

    private static unsafe ulong HoldReadbackQueue(HeadlessVulkan vulkan)
    {
        var gate = vulkan.CreateTimelineSemaphore();
        var hold = new Silk.NET.Vulkan.SemaphoreSubmitInfo
        {
            SType = Silk.NET.Vulkan.StructureType.SemaphoreSubmitInfo, Semaphore = new(gate), Value = 1,
            StageMask = Silk.NET.Vulkan.PipelineStageFlags2.AllCommandsBit,
        };
        var submit = new Silk.NET.Vulkan.SubmitInfo2
        {
            SType = Silk.NET.Vulkan.StructureType.SubmitInfo2, WaitSemaphoreInfoCount = 1, PWaitSemaphoreInfos = &hold,
        };
        Assert.Equal(Silk.NET.Vulkan.Result.Success, vulkan.Vk.QueueSubmit2(vulkan.ReadbackQueue, 1, &submit, default));
        return gate;
    }

    private static unsafe void ReleaseReadbackQueue(HeadlessVulkan vulkan, ulong gate)
    {
        var signal = new Silk.NET.Vulkan.SemaphoreSignalInfo { SType = Silk.NET.Vulkan.StructureType.SemaphoreSignalInfo, Semaphore = new(gate), Value = 1 };
        Assert.Equal(Silk.NET.Vulkan.Result.Success, vulkan.Vk.SignalSemaphore(vulkan.Device, &signal));
    }

    [Fact]
    public void AReaderCannotPublishATakenTicketBeforeItsSignal() => Run(_vulkan, true, (harness, backing, address) =>
    {
        GpuWrite(harness, address, Size, 1);
        Assert.True(harness.Cache.DownloadToCpu(address, 4));
        GpuWrite(harness, address, Size, 2);
        harness.Worker.Run(harness.Scheduler.Finish);
        var gate = HoldReadbackQueue(harness.Vulkan);
        var copied = false;
        backing.BeforeLease = () => Volatile.Write(ref copied, true);
        Task<bool>? read = null;
        try
        {
            harness.Worker.Run(harness.Cache.OnBatchSubmitted);
            Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
            read = OnThread(() => harness.Cache.DownloadToCpu(address, 4));
            Assert.True(SpinWait.SpinUntil(() => harness.Cache.AsyncReadback!.HasWaiters, 5000));
            harness.Worker.Run(harness.Cache.PumpEagerReadbacks);
            Assert.False(Volatile.Read(ref copied));
            Assert.True(harness.Cache.HasGpuDirtyPages(address, Size));
            Assert.Equal(1u, Word(harness, address));
        }
        finally
        {
            ReleaseReadbackQueue(harness.Vulkan, gate);
            if (read is not null) Assert.True(Ends(read) && read.Result);
            harness.Worker.Run(harness.Scheduler.Finish);
            harness.Vulkan.DestroySemaphore(gate);
        }
        Assert.Equal(2u, Word(harness, address));
        Assert.Equal(1, harness.Cache.EagerReadbacksUsed);
    });

    // A store before the copy starts takes the piece away from the readback.
    [Fact]
    public void AStoreOverBytesStillOnTheGpuIsNotOverwritten() => Run(_vulkan, eager: false, (harness, backing, address) =>
    {
        var vulkan = harness.Vulkan;
        GpuWrite(harness, address, 0x100, 1);
        var gate = HoldReadbackQueue(vulkan);
        var started = Interlocked.Read(ref GuestBufferCache.ReadbacksStarted);
        var read = OnThread(() => harness.Cache.DownloadToCpu(address, 4));
        try
        {
            Assert.True(SpinWait.SpinUntil(() => Interlocked.Read(ref GuestBufferCache.ReadbacksStarted) != started, 10_000));
            var values = new uint[0x40];
            values.AsSpan().Fill(7);
            Assert.True(harness.Worker.Run(() => harness.Cache.TryWriteOverGpuBytes(address, MemoryMarshal.AsBytes<uint>(values))));
            Assert.Equal(7u, Word(harness, address));
        }
        finally
        {
            ReleaseReadbackQueue(vulkan, gate);
        }

        Assert.True(Ends(read) && read.Result);
        Assert.Equal(7u, Word(harness, address));
        Assert.Equal(7u, Word(harness, address + 0xFC));
        harness.Worker.Run(() => harness.Scheduler.Finish());
        vulkan.DestroySemaphore(gate);
    });

    // The second readback, of newer bytes, may not finish before the first one's copy.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OlderBytesNeverLandOverNewerOnes(bool onRenderThread) => Run(_vulkan, eager: false, (harness, backing, address) =>
    {
        GpuWrite(harness, address, 0x100, 1);
        using var reader = new StoppedReader(harness, backing, address);
        GpuWrite(harness, address, 0x100, 2);
        bool Read() => harness.Cache.TrySynchronizeCpuRead(address, 4, GuestMemoryProfile.ReadbackSource.ShaderResourceRead);
        var newer = OnThread(() => onRenderThread ? harness.Worker.Run(Read) : Read());
        Assert.False(newer.Wait(100));
        Assert.True(reader.Finish());
        Assert.True(Ends(newer) && newer.Result);

        Assert.Equal(2u, Word(harness, address));
        Assert.Equal(2u, Word(harness, address + 0xFC));
        Assert.False(harness.Cache.HasGpuDirtyBytes(address, 0x100));
    });

    // Collection and merges replace the owner while the copy is in flight or being written.
    [Fact]
    public void AMergedBufferLeavesItsReadbackUnpublished() => Run(_vulkan, eager: false, (harness, backing, _) =>
    {
        var address = harness.MapBacked(Size, ReadWrite);
        GpuWrite(harness, address, 0x100, 3);
        var owner = harness.Worker.Run(() => harness.Cache.MarkContents(address, 4).Buffer!);
        using var reader = new StoppedReader(harness, backing, address);
        harness.Worker.Run(() =>
        {
            Assert.NotSame(owner, harness.Cache.ObtainBuffer(address, 0xC000, isWritten: false, allowStream: false).Buffer);
            harness.Scheduler.Finish();
        });
        Assert.NotEqual(0UL, owner.Handle.Handle);
        Assert.True(reader.Finish());

        Assert.Equal(3u, Word(harness, address));
        Assert.False(harness.Cache.HasGpuDirtyBytes(address, 0x100));
        harness.Worker.Run(() => harness.Scheduler.Finish());
        Assert.Equal(0UL, owner.Handle.Handle);
    });

    // Copies reach the queue in the order they began, whoever waits first.
    [Fact]
    public void CopiesBegunTogetherAreSubmittedByTheFirstWaiter() => Run(_vulkan, eager: false, (harness, _, address) =>
    {
        var readback = harness.Cache.AsyncReadback!;
        var tickets = harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, Size, isWritten: false);
            for (uint index = 0; index < 4; index++) buffer.Fill(offset + index * 0x100, 0x100, index + 1);
            var writer = harness.Scheduler.Flush();
            var begun = new VulkanAsyncReadback.Ticket[4];
            for (uint index = 0; index < 4; index++)
            {
                Assert.True(readback.TryBegin([new ReadbackPiece(buffer, offset + index * 0x100, 0x100)], writer, out var ticket, submitOnWait: true));
                begun[index] = ticket!;
            }

            return begun;
        });
        Assert.False(readback.IsComplete(tickets[0]));

        var seen = new uint[4];
        var waits = Enumerable.Range(0, 4).Reverse().Select(index => OnThread(() =>
        {
            readback.Wait(tickets[index]);
            Assert.True(readback.IsComplete(tickets[index]));
            readback.Complete(tickets[index], (_, bytes) => seen[index] = BitConverter.ToUInt32(bytes));
            return true;
        })).ToArray();
        Assert.All(waits, wait => Assert.True(Ends(wait) && wait.Result));
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, seen);
    });

    // A read-ahead whose transfer is through and whose copy the landing worker has begun. The worker stands still until go is set.
    private static ManualResetEventSlim HandOver(CacheHarness harness, WatchedBacking backing, ulong address, ConcurrentBag<int> writers, uint value)
    {
        GpuWrite(harness, address, Size, value - 1);
        Assert.True(harness.Cache.DownloadToCpu(address, 4));
        var (go, copying) = (new ManualResetEventSlim(), new ManualResetEventSlim());
        backing.BeforeWrite = (_, _) =>
        {
            writers.Add(Environment.CurrentManagedThreadId);
            copying.Set();
            Assert.True(go.Wait(15_000));
        };
        GpuWrite(harness, address, Size, value);
        harness.Worker.Run(() =>
        {
            harness.Scheduler.Finish();
            harness.Cache.OnBatchSubmitted();
        });
        Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            harness.Worker.Run(harness.Cache.PumpEagerReadbacks);
            return copying.IsSet;
        }, 10_000));
        return go;
    }

    private static bool PumpUntil(CacheHarness harness, Func<bool> done) => SpinWait.SpinUntil(() =>
    {
        harness.Worker.Run(harness.Cache.PumpEagerReadbacks);
        return done();
    }, 10_000);

    [Fact]
    public void AReadAheadIsCopiedByAThreadOfItsOwn() => Run(_vulkan, eager: true, (harness, backing, address) =>
    {
        var writers = new ConcurrentBag<int>();
        using var go = HandOver(harness, backing, address, writers, 2);
        // The render thread goes on, and the pages stay closed.
        harness.Worker.Run(harness.Cache.PumpEagerReadbacks);
        Assert.True(harness.Cache.HasGpuDirtyPages(address, Size));
        go.Set();
        Assert.True(PumpUntil(harness, () => !harness.Cache.HasGpuDirtyPages(address, Size)));
        for (var word = address; word < address + Size; word += 0x1000) Assert.Equal(2u, Word(harness, word));
        Assert.DoesNotContain(harness.Worker.Run(() => Environment.CurrentManagedThreadId), writers);
        Assert.DoesNotContain(Environment.CurrentManagedThreadId, writers);
    });

    [Fact]
    public void AFaultWaitsForTheReadAheadBeingCopied() => Run(_vulkan, eager: true, (harness, backing, address) =>
    {
        using var go = HandOver(harness, backing, address, [], 2);
        var store = OnThread(() =>
        {
            Assert.True(harness.Store.MarkCpuStore(address + 0x2000, 4));
            harness.Write(address + 0x2000, BitConverter.GetBytes(7u));
            return true;
        });
        Assert.False(store.Wait(50));
        backing.BeforeWrite = null;
        go.Set();
        Assert.True(Ends(store) && store.Result);
        harness.Worker.Run(harness.Cache.PumpEagerReadbacks);
        Assert.Equal(7u, Word(harness, address + 0x2000));
        Assert.Equal(2u, Word(harness, address + 0x2004));
    });

    // A read-ahead can be older than what has run when a reader comes, so nobody joins it.
    [Fact]
    public void AFaultGetsAStoreThatRanBehindTheReadAhead() => Run(_vulkan, eager: true, (harness, backing, address) =>
    {
        var page = address + 0x2000;
        GpuWrite(harness, address, Size, 1);
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(page, 0x1000));
        using var go = HandOver(harness, backing, address, [], 2);
        // A program stores to the page through an address, runs, and no scan has told of it yet.
        harness.Worker.Run(() =>
        {
            var (owner, offset) = harness.Cache.ObtainBuffer(address, Size, false);
            harness.StoreUnnoticed(owner, offset + 0x2008, 9);
            harness.Scheduler.Finish();
        });
        var store = OnThread(() =>
        {
            Assert.True(harness.Store.MarkCpuStore(page, 4));
            var beside = Word(harness, page + 8);
            harness.Write(page, BitConverter.GetBytes(7u));
            return beside;
        });
        Assert.False(store.Wait(50));
        backing.BeforeWrite = null;
        go.Set();
        Assert.True(Ends(store));
        Assert.Equal(9u, store.Result);
        Assert.Equal(7u, Word(harness, page));
    });

    [Fact]
    public void AGpuWriteDuringTheCopyOfAReadAheadIsTheNewerOne() => Run(_vulkan, eager: true, (harness, backing, address) =>
    {
        using var go = HandOver(harness, backing, address, [], 2);
        // Does not wait for the worker.
        GpuWrite(harness, address, Size, 3);
        backing.BeforeWrite = null;
        go.Set();
        Assert.True(harness.Cache.DownloadToCpu(address + 0x3000, 4));
        Assert.Equal(3u, Word(harness, address + 0x3000));
    });

    [Fact]
    public void AReadOnTheGpuQueueEndsTheReadAheadOverItsRange() => Run(_vulkan, eager: true, (harness, backing, address) =>
    {
        using var go = HandOver(harness, backing, address, [], 2);
        backing.BeforeWrite = null;
        go.Set();
        Assert.True(harness.Worker.Run(() => harness.Cache.TrySynchronizeCpuRead(address + 0x4000, 4)));
        Assert.Equal(2u, Word(harness, address + 0x4000));
        Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
    });

    // The reader who took it waits for its transfer. The queue has no part in that: it would land what the staging holds before.
    [Fact]
    public void AReadOnTheGpuQueueLeavesATakenReadAheadToItsReader() => Run(_vulkan, eager: true, (harness, backing, address) =>
    {
        GpuWrite(harness, address, Size, 1);
        Assert.True(harness.Cache.DownloadToCpu(address, 4));
        GpuWrite(harness, address, Size, 2);
        harness.Worker.Run(() =>
        {
            harness.Scheduler.Finish();
            harness.Cache.OnBatchSubmitted();
        });
        Assert.Equal(1, harness.Cache.EagerReadbacksStarted);
        var reader = 0;
        using var copying = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        backing.BeforeLease = () =>
        {
            if (Environment.CurrentManagedThreadId != Volatile.Read(ref reader)) return;
            copying.Set();
            Assert.True(go.Wait(15_000));
        };
        var read = OnThread(() =>
        {
            Volatile.Write(ref reader, Environment.CurrentManagedThreadId);
            return harness.Cache.DownloadToCpu(address, 4);
        });
        Assert.True(copying.Wait(10_000));
        var queue = OnThread(() => harness.Worker.Run(() => harness.Cache.TrySynchronizeCpuRead(address + 0x4000, 4)));
        var independent = queue.Wait(5_000);
        go.Set();
        Assert.True(Ends(read) && read.Result && Ends(queue) && queue.Result);
        Assert.True(independent, "The queue waited for the copy of another reader.");
        Assert.Equal(2u, Word(harness, address));
        Assert.Equal(2u, Word(harness, address + 0x4000));
    });

    [Fact]
    public void ShutdownEndsBehindTheCopyOfAReadAhead() => Run(_vulkan, eager: true, (harness, backing, address) =>
    {
        using var go = HandOver(harness, backing, address, [], 2);
        var shutdown = OnThread(() =>
        {
            harness.Shutdown();
            return true;
        });
        Assert.False(shutdown.Wait(50));
        go.Set();
        Assert.True(Ends(shutdown));
        harness.Cache.AsyncReadback = null;
    });

    // Threads read and write one window while the render thread writes it on the GPU, pumps read-aheads and stores into it.
    [Fact]
    public void ReadersWritersAndGpuWritesOfOneWindowKeepEveryByte() => Run(_vulkan, eager: true, (harness, _, address) =>
    {
        const int writers = 4;
        const int rounds = 150;
        const ulong page = 0x4000 / 4;
        var gpuPage = address + writers * page;
        var published = 0u;
        for (uint round = 1; round <= rounds; round++)
        {
            var value = round;
            GpuWrite(harness, address, Size, value);
            Volatile.Write(ref published, value);
            var stop = false;
            var tasks = Enumerable.Range(0, writers).Select(index => OnThread(() =>
            {
                var target = address + (ulong)index * page;
                var own = 0x1000_0000u * ((uint)index + 1) + value;
                Assert.True(harness.Store.MarkCpuStore(target, 4));
                Assert.Equal(value, Word(harness, target));
                harness.Write(target, BitConverter.GetBytes(own));
                for (var check = 0; check < 200; check++)
                {
                    Assert.Equal(own, Word(harness, target));
                    Assert.Equal(value, Word(harness, target + 4));
                }

                return true;
            })).ToList();
            tasks.Add(OnThread(() =>
            {
                while (!Volatile.Read(ref stop))
                {
                    var least = Volatile.Read(ref published);
                    Assert.True(harness.Cache.DownloadToCpu(gpuPage, 4));
                    Assert.True(Word(harness, gpuPage) >= least);
                }

                return true;
            }));
            for (var write = 0; write < 4; write++)
            {
                harness.Worker.Run(() =>
                {
                    RecordGpuWrite(harness, gpuPage, page, value);
                    harness.Scheduler.Flush();
                    harness.Cache.OnBatchSubmitted();
                    harness.Cache.PumpEagerReadbacks();
                });
            }

            try
            {
                Assert.All(tasks.Take(writers), task => Assert.True(Ends(task) && task.Result));
            }
            finally
            {
                Volatile.Write(ref stop, true);
                Assert.True(Ends(tasks[^1]) && tasks[^1].Result);
            }
        }
    });
}
