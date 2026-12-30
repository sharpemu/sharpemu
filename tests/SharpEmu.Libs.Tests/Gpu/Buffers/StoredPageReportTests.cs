// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.GuestMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// A compute program binds a very large range as writable and stores to a few pages of it.
[Collection(SchedulingStateCollection.Name)]
public sealed class StoredPageReportTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Page = TrackerLayout.PageBytes;
    private const uint Bytes = 16 << 20;
    private const int Lanes = 32;

    // Guest memory, the cache, and the compiled program: each lane stores the value to a page of its own, and all of them one pair.
    private sealed class Heap : IDisposable
    {
        public readonly CacheHarness Harness;
        public readonly ulong Address;
        private readonly bool _ownsHarness;
        private readonly ulong _backing;
        public readonly byte[] Expected = new byte[Bytes];
        private readonly HeadlessVulkan _vulkan;
        private readonly ImageTestHarness _images;
        private readonly LayoutComputeRunner _runner;

        // below: another heap of the same harness, whose pages have the same marks as those of this one.
        public Heap(HeadlessVulkan vulkan, Heap? below = null)
        {
            _vulkan = vulkan;
            _ownsHarness = below is null;
            _backing = below is null ? 0 : Bytes;
            Harness = below?.Harness ?? new CacheHarness(vulkan);
            if (_ownsHarness)
            {
                Harness.Cache.AsyncReadback = new VulkanAsyncReadback(vulkan.DeviceInfo, Harness.Scheduler, vulkan.ReadbackQueue, vulkan.QueueFamily, Harness.Scheduler.QueueGate);
                Harness.Cache.EagerReadbacksEnabled = true;
            }

            Address = below is null ? Harness.MapBacked(Bytes, ReadWrite) : Harness.MapBacked(Bytes, ReadWrite, below.Address + (16ul << 30));
            new System.Random(1).NextBytes(Expected);
            Harness.Write(Address, Expected);
            var program = Program(
                Vop2(0, "VLshlrevB32", 2, Operand(14), Gen5Operand.Vector(0)),
                Vop2(8, "VAddU32", 2, Gen5Operand.Scalar(8), Gen5Operand.Vector(2)),
                MoveVectorFromScalar(16, 1, 9),
                MoveVectorFromScalar(24, 4, 10),
                MoveVectorFromScalar(32, 5, 10),
                BufferAccess(40, "BufferStoreDword", 4, vectorData: 4, offsetEnabled: true, vectorAddress: 2),
                BufferAccess(48, "BufferStoreDwordx2", 4, dwords: 2, vectorData: 4, offsetEnabled: true, vectorAddress: 1),
                EndProgram(56));
            var plan = Extract(program);
            var snapshot = new ResourceSnapshot();
            var specialization = new ResourceSpecialization();
            Assert.True(ResourceMaterializer.Materialize(plan, Inputs(Registers(0, 0, 0)), ref snapshot, ref specialization));
            var resources = ResourceMaterializer.ApplyTo(plan, specialization);
            Assert.True(resources.Info.Buffers[0].ReportsPages);
            var layout = BindingLayout.Allocate(resources.Info,
                BindingLayout.CollectUserDataRegisters(program, plan.UserDataBase, plan.UserDataCount, plan.Graph.ExcludedUserDataRegisters),
                usesGlobalDataShare: false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), usesShaderBase: false);
            var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = Lanes, ThreadCountX = Lanes, WaveSize = 32 };
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
            _images = new ImageTestHarness(vulkan, Harness.Worker);
            _runner = new LayoutComputeRunner(_images, request, shader.Spirv);
        }

        private uint[] Registers(uint first, uint pair, uint value)
        {
            var registers = new uint[64];
            uint[] words = [0, 0, 0, 0, (uint)Address, (uint)(Address >> 32), Bytes, 0, first, pair, value];
            words.CopyTo(registers, 0);
            return registers;
        }

        // Records the program without submitting it. between: what happens after its binding, which a submission then separates from it.
        public void Dispatch(uint first, uint pair, uint value, Action? between = null)
        {
            GpuBuffer buffer = null!;
            if (between is null) Harness.Worker.Run(() => { Bind(); Record(); });
            else
            {
                Harness.Worker.Run(() => { Bind(); Harness.Scheduler.Flush(); });
                between();
                Harness.Worker.Run(() => { Record(); Harness.Cache.NoteShaderWriteAfterSubmit(buffer, Address, Bytes, reportsPages: true); });
            }

            void Bind()
            {
                (buffer, var offset) = Harness.Cache.ObtainBuffer(Address, Bytes, isWritten: true, reportsPages: true);
                Assert.Equal(0ul, offset);
            }

            void Record()
            {
                var registers = Registers(first, pair, value);
                _runner.Dispatch(registers, new Dictionary<DescriptorBindingKind, GpuBuffer[]>
                {
                    [DescriptorBindingKind.Buffers] = [buffer], [DescriptorBindingKind.StoredPages] = [Harness.Cache.StoredPages],
                }, 1, bufferRanges: [Bytes], bufferDescriptors: [registers[4..8]]);
            }

            for (var lane = 0u; lane < Lanes; lane++) Expect(first + (lane << 14), value);
            Expect(pair, value);
            Expect(pair + 4, value);
        }

        // A store of the CPU, with what its page fault does first.
        public void StoreOnCpu(uint offset, uint value)
        {
            Assert.True(Harness.Store.MarkCpuWrite(Address + offset, 4));
            Expect(offset, value);
            Harness.Write(Address + offset, BitConverter.GetBytes(value));
        }

        // A store of the command stream, which both copies take.
        public void StoreOverGpuBytes(uint offset, uint value)
        {
            Assert.True(Harness.Worker.Run(() => Harness.Cache.TryWriteOverGpuBytes(Address + offset, BitConverter.GetBytes(value))));
            Expect(offset, value);
        }

        // The guest maps other memory over a part that it has read, with bytes of its own. True when the change waited for nothing: reports
        // and scans of the programs in front of it are still to come.
        public bool MapAnew(uint offset, int seed)
        {
            var size = Math.Max(Harness.Granularity, GuestSpaceOwner.GuestPage);
            var address = Address + offset / size * size;
            var waits = false;
            Assert.True(Harness.Cache.DownloadToCpu(address, size));
            Harness.Gpu.RunMappingChange(() =>
            {
                Harness.Gpu.Unregister(address, size);
                Assert.True(Harness.Memory.TryUnmapBacked(address, size));
                Assert.True(Harness.Memory.TryMapBacked(address, size, _backing + (address - Address), ReadWrite, out _));
                Harness.Gpu.Register(address, size, ReadWrite);
            }, (memory, _) => !(waits = memory.AwaitsGuestWrites(address, size)));
            var bytes = Expected.AsSpan((int)(address - Address), (int)size);
            new System.Random(seed).NextBytes(bytes);
            Harness.Write(address, bytes.ToArray());
            return !waits;
        }

        public void Expect(uint offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Expected.AsSpan((int)offset), value);

        // As a module does that the cache knows nothing of until the scan of its marks (BdaFaultProcessor).
        public void StoreThroughDeviceAddress(uint offset, uint value) => Harness.Worker.Run(() => StoreThroughDeviceAddressOnQueue(offset, value));

        public void StoreThroughDeviceAddressOnQueue(uint offset, uint value)
        {
            var marks = Harness.Cache.FaultBuffer;
            var page = Address + offset >> GuestBufferCache.CachingPageBits;
            Harness.StoreUnnoticed(Harness.Cache.ObtainBuffer(Address, Bytes, isWritten: false).Buffer, offset, value);
            marks.Fill(GuestBufferCache.CachingPageCount / 8 + page / 32 * 4, 4, 1u << (int)(page % 32));
            Expect(offset, value);
        }

        public void Pump(bool finish, bool scan = true) => Harness.Worker.Run(() =>
        {
            if (scan) Harness.Cache.ProcessPendingFaultBuffer();
            if (finish) Harness.Scheduler.Finish();
            _ = Harness.Scheduler.RefreshCompletedTick();
            Harness.Cache.PumpEagerReadbacks();
        });

        public bool IsCards(uint offset) => Harness.Cache.HasGpuDirtyPages(Address + offset, 4);

        // Whatever is not the card's, a guest thread may read without asking, and the stream everything that holds no newer bytes there.
        public int CheckFreePages()
        {
            // Publication can run during a 16 MiB snapshot. Sample each page after observing
            // that it is readable, in the same order as a guest read.
            Span<byte> memory = stackalloc byte[(int)Page];
            var free = 0;
            for (var offset = 0; offset < (int)Bytes; offset += (int)Page)
            {
                if (Harness.Cache.HasNewerBytes(Address + (uint)offset, Page)) continue;
                if (!IsCards((uint)offset)) free++;
                Assert.True(Harness.Memory.TryReadBacking(Address + (uint)offset, memory));
                Assert.True(memory.SequenceEqual(Expected.AsSpan(offset, (int)Page)), $"page 0x{offset:X} holds old bytes");
            }

            return free;
        }

        public void Dispose()
        {
            _runner.Dispose();
            _images.Dispose();
            if (!_ownsHarness) return;
            Harness.Worker.Run(() =>
            {
                Harness.Cache.Shutdown();
                Harness.Cache.AsyncReadback?.Dispose();
                Harness.Cache.AsyncReadback = null;
            });
            Harness.Dispose();
            _vulkan.AssertNoValidationMessages();
        }
    }

    [Fact]
    public void OnlyTheStoredPagesOfWhatWasReadBackStayWithTheCard()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        var cache = heap.Harness.Cache;
        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        heap.Pump(finish: true);
        // The stream may read what the binding uploaded and the program left alone, though the pages are the card's.
        Assert.Equal((true, false, true), (heap.IsCards(0x1000), cache.HasNewerBytes(heap.Address + 0x1000, Page), cache.HasNewerBytes(heap.Address + 0x80_0000, Page)));
        // One window of 512 KiB: nobody has read the rest.
        Assert.True(cache.DownloadToCpu(heap.Address, 4));
        // The pair lies across the border of two pages.
        heap.Dispatch(0x4_0000, 0x5FFC, 2);
        heap.StoreOverGpuBytes(0x1008, 3);
        Assert.True(heap.IsCards(0x1000));
        var downloads = cache.PendingReadbacksApplied;

        heap.Pump(finish: true);
        // A store of the CPU takes everything out of the window that no program stored to.
        Assert.True(heap.Harness.Gpu.TryResolveFault(FaultKind.Write, heap.Address + 0x7000));

        Assert.False(heap.IsCards(0x1000));
        Assert.True(heap.IsCards(0x5000) && heap.IsCards(0x6000) && heap.IsCards(0x4_0000) && heap.IsCards(0x7_C000));
        Assert.True(heap.IsCards(0x10_0000));
        // 512 KiB without the pair's two pages and the 16 lanes that store inside of them.
        Assert.Equal(128 - 2 - 16, heap.CheckFreePages());
        // The store opened its own page only. The first read opens the window without the GPU.
        Assert.Equal((HostPageProtection.ReadWrite, HostPageProtection.NoAccess), (heap.Harness.Protection(heap.Address + 0x7000), heap.Harness.Protection(heap.Address + 0x3000)));
        Assert.True(heap.Harness.Gpu.TryResolveFault(FaultKind.Read, heap.Address + 0x3000));
        Assert.Equal((HostPageProtection.ReadOnly, HostPageProtection.ReadOnly, HostPageProtection.NoAccess),
            (heap.Harness.Protection(heap.Address + 0x3000), heap.Harness.Protection(heap.Address + 0x7_F000), heap.Harness.Protection(heap.Address + 0x5000)));
        Assert.Equal(downloads, cache.PendingReadbacksApplied);

        // The bytes of an image the card wrote reach the buffer, not guest memory.
        var request = AsStorage(Color32(heap.Address + 0x2_0000, 1024));
        heap.Harness.MarkGpuWritten(heap.Harness.Acquire(ref request));
        heap.Harness.Worker.Run(() => Assert.True(heap.Harness.Images.TrySynchronizeBufferFromImage(
            cache.ObtainBuffer(heap.Address, Bytes, isWritten: false).Buffer, heap.Address + 0x2_0000, 0x1000)));
        // The CPU writes a page behind a store through a device address. The second time the page's uploads are compared
        // (StoreDiffUploads), so the buffer keeps bytes that guest memory lacks.
        for (var value = 4u; value < 6; value++)
        {
            heap.StoreThroughDeviceAddress(0x1_2800, value);
            heap.StoreOnCpu(0x1_2000, value);
            heap.Harness.Worker.Run(cache.ProcessPendingFaultBuffer);
            heap.Harness.Worker.Run(heap.Harness.Scheduler.Finish);
        }

        for (var value = 6u; value < 8; value++)
        {
            heap.Dispatch(0x80_0000, 0x80_0000, value);
            Assert.True(cache.DownloadToCpu(heap.Address + 0x1000, 4));
            Assert.True(heap.IsCards(0x1_2000));
            Assert.Equal(value == 6, heap.IsCards(0x2_0000));
            Assert.False(heap.IsCards(0x1000));
            heap.CheckFreePages();
            // Such a store can come again, and only the scan behind it tells.
            Assert.True(cache.DownloadToCpu(heap.Address + 0x1_2000, 4));
        }

        // Of a window that is read behind a running program only the stored pages are copied: what lies in another one stays.
        heap.Dispatch(0x4_0000, 0x5FFC, 8);
        heap.Harness.Write(heap.Address + 0x3000, BitConverter.GetBytes(9));
        heap.Expect(0x3000, 9);
        Assert.True(cache.DownloadToCpu(heap.Address + 0x5000, 4));
        Assert.False(heap.IsCards(0x3000) || heap.IsCards(0x5000));
        heap.CheckFreePages();
        // They are the same in both copies again, so behind the next program they return without one.
        heap.Dispatch(0x80_0000, 0x80_0000, 10);
        downloads = cache.PendingReadbacksApplied;
        Assert.True(cache.DownloadToCpu(heap.Address + 0x5000, 4));
        Assert.Equal((downloads, false), (cache.PendingReadbacksApplied, heap.IsCards(0x5000)));
    }

    // The GPU queue waits for no report of a program that still runs, and a store through a device address is unknown until a scan tells of it.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void AReadGetsTheNewestBytes(bool throughAddress, bool onGpuQueue)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        var cache = heap.Harness.Cache;
        cache.EagerReadbacksEnabled = false;
        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        var offset = throughAddress ? 0x3000 : 0x5000;
        if (throughAddress)
        {
            heap.Pump(finish: true);
            Assert.False(cache.HasNewerBytes(heap.Address + (uint)offset, 4));
            heap.StoreThroughDeviceAddress((uint)offset, 3);
            heap.Harness.Worker.Run(heap.Harness.Scheduler.Finish);
        }
        else
        {
            Assert.True(cache.DownloadToCpu(heap.Address, 4));
            heap.Dispatch(0x4_0000, 0x5000, 2);
        }

        Assert.True(heap.IsCards((uint)offset));
        bool Read() => cache.DownloadToCpu(heap.Address + (uint)offset, 4);
        Assert.True(onGpuQueue ? heap.Harness.Worker.Run(Read) : Read());
        Assert.Equal(heap.Expected[offset..(offset + 4)], heap.Harness.ReadBacking(heap.Address + (uint)offset, 4));
    }

    // Such a store holds the stream only where a copy made now would have it. It is not lost when the pages around it go back before it has run.
    [Fact]
    public void AStoreThroughAnAddressThatHasNotRunHoldsNoReadOfAnotherPage()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        var (cache, scheduler) = (heap.Harness.Cache, heap.Harness.Scheduler);
        cache.EagerReadbacksEnabled = false;
        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        heap.Pump(finish: true);
        Assert.False(cache.HasUnreportedStores);
        heap.StoreThroughDeviceAddress(0x3000, 3);
        Assert.True(cache.HasUnreportedStores);
        var recording = scheduler.CurrentTick;

        Assert.True(heap.IsCards(0x5000));
        Assert.False(cache.HasNewerBytes(heap.Address + 0x5000, 4));
        Assert.True(cache.TrySynchronizeCpuRead(heap.Address + 0x5000, 4, GuestMemoryProfile.ReadbackSource.CommandMemoryRead));
        Assert.Equal(recording, scheduler.CurrentTick);
        Assert.False(heap.IsCards(0x5000));

        heap.Pump(finish: true);
        heap.Pump(finish: true);
        Assert.False(cache.HasUnreportedStores);
        Assert.True(cache.DownloadToCpu(heap.Address + 0x3000, 4));
        Assert.Equal(3u, BitConverter.ToUInt32(heap.Harness.ReadBacking(heap.Address + 0x3000, 4)));
    }

    // Without a queue of their own the copies run behind it, so a read of the stream gets it.
    [Fact]
    public void AReadOnTheOnlyQueueGetsAStoreThroughAnAddressThatHasNotRun()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        var cache = heap.Harness.Cache;
        heap.Harness.Worker.Run(() =>
        {
            cache.AsyncReadback!.Dispose();
            cache.AsyncReadback = null;
        });
        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        heap.Pump(finish: true);
        Assert.False(cache.HasNewerBytes(heap.Address + 0x3000, 4));
        heap.StoreThroughDeviceAddress(0x3000, 3);

        Assert.True(cache.HasNewerBytes(heap.Address + 0x3000, 4));
        Assert.True(cache.TrySynchronizeCpuRead(heap.Address + 0x3000, 4, GuestMemoryProfile.ReadbackSource.CommandMemoryRead));
        Assert.Equal(3u, BitConverter.ToUInt32(heap.Harness.ReadBacking(heap.Address + 0x3000, 4)));
    }

    // A scan that finds more pages than its list holds leaves the rest to a later one. Readers wait for that one, whatever younger programs are scanned before.
    [Fact]
    public void StoresThatDidNotFitTheListOfAScanStayUnknown()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        var (cache, scheduler) = (heap.Harness.Cache, heap.Harness.Scheduler);
        cache.EagerReadbacksEnabled = false;
        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        heap.Pump(finish: true);
        Assert.False(cache.HasNewerBytes(heap.Address + 0x3000, 4));
        heap.Harness.Worker.Run(() =>
        {
            var marks = cache.FaultBuffer;
            var elsewhere = heap.Address + (4ul << 30) >> GuestBufferCache.CachingPageBits;
            marks.Fill(GuestBufferCache.CachingPageCount / 8 + elsewhere / 32 * 4, 0x900, uint.MaxValue);
            cache.NoteDeviceAddressWriter();
            cache.ProcessPendingFaultBuffer();
            var full = scheduler.CurrentTick;
            scheduler.Flush();
            cache.NoteDeviceAddressWriter();
            cache.ProcessPendingFaultBuffer();
            scheduler.Wait(full);
            scheduler.RunCompletedOperations();
            cache.ProcessPendingFaultBuffer();
            cache.NoteDeviceAddressWriter();
        });
        Assert.True(cache.HasNewerBytes(heap.Address + 0x3000, 4));
    }

    // A program stores to one page through an address again and again. Its next store is recorded, and no scan has told of it: neither a read around the
    // page nor a copy from before gives the page back.
    [Theory]
    [InlineData("the rest is the same in both copies")]
    [InlineData("a program has stored to another page")]
    [InlineData("a copy from before lands")]
    [InlineData("a copy from before is under way")]
    [InlineData("a guest thread joins a copy from before")]
    public void APageThatIsStoredToThroughAnAddressAgainIsNotGivenBack(string when)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        var cache = heap.Harness.Cache;
        cache.EagerReadbacksEnabled = when.Contains("from before");
        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        heap.Pump(finish: true);
        if (when.StartsWith("a program")) heap.Dispatch(0x4_0000, 0x4_0000, 2);
        if (cache.EagerReadbacksEnabled)
        {
            // A window that has been read back is copied ahead when the GPU stores to it again.
            heap.StoreThroughDeviceAddress(0x3000, 2);
            heap.Pump(finish: true);
            Assert.True(cache.TrySynchronizeCpuRead(heap.Address + 0x3000, 4, GuestMemoryProfile.ReadbackSource.CommandMemoryRead));
        }

        heap.StoreThroughDeviceAddress(0x3000, 3);
        heap.Pump(finish: true);
        heap.Pump(finish: true);
        Assert.True(heap.IsCards(0x3000));
        Assert.Equal(cache.EagerReadbacksEnabled, cache.EagerReadbacksStarted != 0);

        heap.StoreThroughDeviceAddress(0x3000, 4);
        var source = GuestMemoryProfile.ReadbackSource.CommandMemoryRead;
        if (when.StartsWith("a guest thread"))
        {
            heap.Harness.Worker.Run(heap.Harness.Scheduler.Finish);
            source = GuestMemoryProfile.ReadbackSource.StoreDownload;
        }
        else if (!when.EndsWith("under way"))
        {
            Thread.Sleep(cache.EagerReadbacksEnabled ? 50 : 0);
            heap.Harness.Worker.Run(cache.PumpEagerReadbacks);
            Assert.True(cache.TrySynchronizeCpuRead(heap.Address + 0x5000, 4, GuestMemoryProfile.ReadbackSource.ShaderResourceRead));
        }

        Assert.True(cache.TrySynchronizeCpuRead(heap.Address + 0x3000, 4, source));
        Assert.Equal(4u, BitConverter.ToUInt32(heap.Harness.ReadBacking(heap.Address + 0x3000, 4)));
    }

    // Threads of the guest that fault on one window share a copy, which is as old as the first fault. One that faults behind a store that has run since
    // can know of it, though no scan has told of it: it gets a copy of its own.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public unsafe void AFaultTakesNoSharedCopyFromBeforeAStoreThatHasRun(bool isWrite)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        var vulkan = fixture.Vulkan;
        using var heap = new Heap(vulkan);
        var cache = heap.Harness.Cache;
        cache.EagerReadbacksEnabled = false;
        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        heap.Pump(finish: true);
        foreach (var offset in new[] { 0x3000u, 0x5000u })
        {
            // They have one word of marks.
            heap.StoreThroughDeviceAddress(offset, 3);
            heap.Pump(finish: true);
            heap.Pump(finish: true);
        }

        Assert.True(heap.IsCards(0x3000) && heap.IsCards(0x5000));

        // The first copy is through only once the queue is at the store, so that it cannot land in front of it.
        var gate = vulkan.CreateTimelineSemaphore();
        var hold = new Silk.NET.Vulkan.SemaphoreSubmitInfo { SType = Silk.NET.Vulkan.StructureType.SemaphoreSubmitInfo, Semaphore = new(gate), Value = 1, StageMask = Silk.NET.Vulkan.PipelineStageFlags2.AllCommandsBit };
        var submit = new Silk.NET.Vulkan.SubmitInfo2 { SType = Silk.NET.Vulkan.StructureType.SubmitInfo2, WaitSemaphoreInfoCount = 1, PWaitSemaphoreInfos = &hold };
        Assert.Equal(Silk.NET.Vulkan.Result.Success, vulkan.Vk.QueueSubmit2(vulkan.ReadbackQueue, 1, &submit, default));
        using ManualResetEventSlim begin = new(), stored = new(), land = new();
        var begun = Interlocked.Read(ref GuestBufferCache.ReadbacksStarted);
        bool first = false, second = false;
        // The queue takes the first fault, then the store, and lands the copy of the first fault only behind the second one.
        var front = TestThread.Run(() => heap.Harness.Worker.Run(() => begin.Wait()));
        Thread.Sleep(100);
        var reader = new Thread(() => first = cache.DownloadToCpu(heap.Address + 0x5000, 4));
        reader.Start();
        Thread.Sleep(100);
        var behind = TestThread.Run(() => heap.Harness.Worker.Run(() =>
        {
            var signal = new Silk.NET.Vulkan.SemaphoreSignalInfo { SType = Silk.NET.Vulkan.StructureType.SemaphoreSignalInfo, Semaphore = new(gate), Value = 1 };
            Assert.Equal(Silk.NET.Vulkan.Result.Success, vulkan.Vk.SignalSemaphore(vulkan.Device, &signal));
            Thread.Sleep(100);
            heap.StoreThroughDeviceAddressOnQueue(0x3000, 4);
            heap.Harness.Scheduler.Finish();
            stored.Set();
            land.Wait();
        }));
        Thread.Sleep(100);
        begin.Set();
        stored.Wait();
        Assert.Equal(begun + 1, Interlocked.Read(ref GuestBufferCache.ReadbacksStarted));
        var other = new Thread(() => second = isWrite ? heap.Harness.Store.MarkCpuStore(heap.Address + 0x3000, 4) : cache.DownloadToCpu(heap.Address + 0x3000, 4));
        other.Start();
        Thread.Sleep(100);
        land.Set();
        front.Join();
        behind.Join();
        reader.Join();
        other.Join();
        vulkan.DestroySemaphore(gate);

        Assert.True(first && second);
        Assert.Equal(4u, BitConverter.ToUInt32(heap.Harness.ReadBacking(heap.Address + 0x3000, 4)));
    }

    // A compute program takes device words once its host keeps waiting. The words beside a program's stores cost the host a wait only until the program has run.
    [Fact]
    public void OnlyAReadThatWaitsForTheGpuCountsAsAWait()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        var cache = heap.Harness.Cache;
        cache.EagerReadbacksEnabled = false;
        bool Waits(uint offset)
        {
            var before = ShaderProgramCache.GpuWaits;
            Assert.True(cache.TrySynchronizeCpuRead(heap.Address + offset, 4, GuestMemoryProfile.ReadbackSource.ShaderResourceRead));
            return ShaderProgramCache.GpuWaits != before;
        }

        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        heap.Pump(finish: true);
        Assert.True(heap.IsCards(0x5000));
        Assert.False(Waits(0x5000));
        Assert.True(Waits(0x80_0000));

        heap.Dispatch(0x80_0000, 0x80_0000, 2);
        Assert.True(heap.IsCards(0x5000));
        Assert.True(Waits(0x5000));
    }

    // Programs overlap in time over one range. The report of each names the pages it stored to, not those of a program in front of it.
    [Fact]
    public void AReportNamesOnlyWhatItsOwnProgramStored()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        bool Newer(uint offset) => heap.Harness.Cache.HasNewerBytes(heap.Address + offset, Page);
        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        heap.Harness.Worker.Run(heap.Harness.Scheduler.Finish);
        heap.Dispatch(0x40_0000, 0x40_0000, 2);
        // The next binding uploads the page.
        heap.StoreOnCpu(0x80_0008, 3);
        heap.Dispatch(0, 0, 4);
        heap.Pump(finish: true);
        Assert.Equal((false, true, true), (Newer(0x80_0000), Newer(0x40_0000), Newer(0)));
        heap.CheckFreePages();
    }

    // Three ranges over a multiple of 16 GiB, whose marks take the whole bitmap each, more than there is room for.
    [Fact]
    public void ReportsLandWhenTheirMarksTogetherAreMoreThanTheBitmap()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        var (memory, cache) = (heap.Harness, heap.Harness.Cache);
        var wide = Enumerable.Range(6, 3).Select(index => memory.MapBacked(0x20_0000, ReadWrite, ((ulong)index << 34) - 0x10_0000)).ToArray();
        Assert.All(wide, address => Assert.Equal((1ul << 34) - 0x10_0000, address % (1ul << 34)));
        memory.Worker.Run(() => Array.ForEach(wide, address => cache.ObtainBuffer(address, 0x20_0000, isWritten: true, reportsPages: true)));
        heap.Dispatch(0x80_0000, 0x5000, 1);
        heap.Pump(finish: true);
        Assert.Equal((true, false, false), (cache.HasNewerBytes(heap.Address + 0x5000, 8), cache.HasNewerBytes(heap.Address + 0x7000, Page), cache.HasNewerBytes(wide[0], 0x20_0000)));
        heap.CheckFreePages();
    }

    // An upload makes bytes the same in both copies. What gets into the buffer behind it does not, and guest memory never hears of it: a program that
    // reports its pages is bound next, and the CPU still gets these bytes.
    [Theory]
    [InlineData("an ordinary program")]
    [InlineData("an image")]
    [InlineData("an image in the same binding")]
    [InlineData("an image readback on its way")]
    public void BytesThatOnlyTheBufferHasReachTheCpuBehindAReport(string from)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        var (memory, cache) = (heap.Harness, heap.Harness.Cache);
        const int at = 0x2_0000;
        var address = heap.Address + at;
        var (buffer, _) = memory.Worker.Run(() => cache.ObtainBuffer(heap.Address, Bytes, isWritten: false));
        var filled = (int)Page;
        if (from == "an image in the same binding") filled /= 2;
        if (from.StartsWith("an image", StringComparison.Ordinal) && !from.EndsWith("way", StringComparison.Ordinal))
        {
            var request = Color32(address, (uint)filled / 4);
            var image = memory.Acquire(ref request);
            Assert.True(memory.Worker.Run(() => memory.Images.TryClearImageFromBuffer(address, (ulong)filled, 0x09090909)));
            memory.MarkGpuWritten(image);
            if (filled == (int)Page) Assert.True(memory.Worker.Run(() => memory.Images.TrySynchronizeBufferFromImage(buffer, address, Page)));
            else
            {
                heap.StoreOnCpu(at + 0xC00, 5);
                memory.Worker.Run(() => cache.ObtainBuffer(address, Page, isWritten: false, isTexelBuffer: true, allowStream: false));
            }
        }
        else
        {
            heap.StoreOnCpu(at, 5);
            using var staging = new GpuBuffer(fixture.Vulkan.DeviceInfo, memory.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, Page);
            memory.Worker.Run(() =>
            {
                cache.ObtainBuffer(address, Page, isWritten: true).Buffer.Fill(at, Page, 0x09090909);
                if (from != "an ordinary program") Assert.True(cache.TakeGpuBytesIntoReadback(address, Page, staging, 0));
                memory.Scheduler.Finish();
            });
        }

        heap.Expected.AsSpan(at, filled).Fill(9);
        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        Assert.True(heap.IsCards(at));
        Assert.True(cache.DownloadToCpu(address, 4));
        Assert.Equal(heap.Expected[at..(at + (int)Page)], memory.ReadBacking(address, (int)Page));
    }

    [Fact]
    public void AThreadOfTheCpuWaitsForAReportWithoutTheGpuQueue()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        var cache = heap.Harness.Cache;
        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        Assert.True(cache.DownloadToCpu(heap.Address, 4));
        heap.Dispatch(0x4_0000, 0x5FFC, 2);
        heap.Harness.Worker.Run(() => heap.Harness.Scheduler.Flush());
        using var idle = new ManualResetEventSlim();
        var busy = new Thread(() => heap.Harness.Worker.Run(() => idle.Wait()));
        busy.Start();
        var taken = false;
        var guest = new Thread(() => taken = cache.DownloadToCpu(heap.Address + 0x1000, 4) && heap.Harness.Store.MarkCpuWrite(heap.Address + 0x2000, 4));
        guest.Start();
        var alone = guest.Join(TimeSpan.FromSeconds(10));
        idle.Set();
        busy.Join();
        guest.Join();
        Assert.True(alone && taken);
        Assert.False(heap.IsCards(0x1000) || heap.IsCards(0x2000));
        Assert.True(heap.IsCards(0x5000) && heap.IsCards(0x4_0000) && heap.IsCards(0x10_0000));
        heap.CheckFreePages();
        // A program that is not submitted yet needs the GPU queue for that alone: nothing is copied.
        var downloads = cache.PendingReadbacksApplied;
        heap.Dispatch(0x4_0000, 0x5FFC, 3);
        Assert.True(cache.DownloadToCpu(heap.Address + 0x1000, 4));
        Assert.Equal(downloads, cache.PendingReadbacksApplied);
    }

    // An upload in the middle of a binding can submit the work so far (StageCollectedUpload). The pages stay with the program that is being bound.
    [Fact]
    public void AnUploadThatSubmitsKeepsThePagesOfItsBinding()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        var (memory, cache) = (heap.Harness, heap.Harness.Cache);
        var (buffer, offset) = memory.Worker.Run(() => cache.ObtainBuffer(heap.Address, Bytes, isWritten: false));
        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        Assert.True(cache.DownloadToCpu(heap.Address, 4));
        heap.Dispatch(0x80_0000, 0x80_0000, 2);
        heap.StoreOnCpu(0xC0_0000, 3);
        var guest = new Thread(() => heap.StoreOnCpu(0x1000, 4));
        cache.StoreDiffAppliedForTest = () =>
        {
            cache.StoreDiffAppliedForTest = null;
            memory.Scheduler.Flush();
            guest.Start();
            guest.Join(500);
        };
        heap.Dispatch(0x80_0000, 0x80_0000, 5, guest.Join);
        heap.Dispatch(0x80_0000, 0x80_0000, 6);
        Assert.Equal(4u, BitConverter.ToUInt32(memory.ReadBack(buffer, offset + 0x1000, 4)));
        heap.CheckFreePages();
    }

    // Such an upload holds the locks of its tracked regions, and a thread that gives pages of one of them back waits for it. The submission waits for no
    // thread, so the marks of a program can stay behind. Nothing else is submitted then: whoever asks for the pages of the program has them copied.
    [Fact]
    public void AnUploadThatSubmitsWaitsForNoThreadThatGivesPagesBack()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        using var stored = new Heap(fixture.Vulkan, heap);
        var (memory, cache) = (heap.Harness, heap.Harness.Cache);
        heap.Dispatch(0x80_0000, 0x80_0000, 1);
        heap.Pump(finish: true);
        heap.StoreOnCpu(0x20_0000, 2);
        stored.Dispatch(0x4_0000, 0x5FFC, 3);
        var (givesBack, submits, read) = (false, false, false);
        var guest = new Thread(() => cache.TryTakeUnstored(heap.Address, 4));
        var submission = new Thread(cache.CopyStoredPages);
        cache.StoreDiffAppliedForTest = () =>
        {
            cache.StoreDiffAppliedForTest = null;
            guest.Start();
            givesBack = SpinWait.SpinUntil(() => !cache.HasGpuDirtyBytes(heap.Address, 4), 5000);
            submission.Start();
            submits = submission.Join(5000);
            if (submits) memory.Scheduler.Flush();
        };
        memory.Worker.Run(() => cache.ObtainBuffer(heap.Address + 0x20_0000, Page, isWritten: true));
        guest.Join();
        submission.Join();
        Assert.Equal((true, true, false), (givesBack, submits, heap.IsCards(0)));

        var reader = new Thread(() => read = cache.DownloadToCpu(stored.Address + 0x5000, 4)) { IsBackground = true };
        reader.Start();
        Assert.True(reader.Join(10_000) && read);
        Assert.Equal((false, false), (stored.IsCards(0x5000), stored.IsCards(0x3000)));
        stored.CheckFreePages();
        heap.CheckFreePages();
    }

    // Each lane's page, and the page beside it that no program stores to, holds a word of every thread of the CPU. A thread finds its last value there
    // again, whatever lands around it, and never an older value of the program than before.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void ThreadsOfTheCpuShareThePagesOfRunningPrograms(int seed)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var heap = new Heap(fixture.Vulkan);
        var (memory, cache) = (heap.Harness, heap.Harness.Cache);
        var stored = new uint[Lanes];
        var done = false;
        string? failure = null;
        void Fail(string text) => Interlocked.CompareExchange(ref failure, text, null);
        uint Word(uint offset) => BitConverter.ToUInt32(memory.ReadBacking(heap.Address + offset, 4));
        heap.Dispatch(0, 0x80_0000, 1);
        Array.Fill(stored, 1u);
        var threads = Enumerable.Range(1, 3).Select(id => new Thread(() =>
        {
            try
            {
                var random = new System.Random(seed * 100 + id);
                var own = new uint[2 * Lanes];
                for (var step = 1u; !Volatile.Read(ref done) && failure is null; step++)
                {
                    var lane = random.Next(Lanes);
                    var page = (uint)lane << 14;
                    var beside = random.Next(2);
                    var word = page + (uint)(beside * (int)Page + id * 0x40);
                    var before = Volatile.Read(ref stored[lane]);
                    if (!cache.DownloadToCpu(heap.Address + page, 4)) Fail("a read was declined");
                    if (Word(page) is var seen && seen < before) Fail($"lane {lane} holds {seen} behind {before}");
                    ref var last = ref own[2 * lane + beside];
                    if (last != 0 && (!cache.DownloadToCpu(heap.Address + word, 4) || Word(word) != last)) Fail($"thread {id} lost {last} in lane {lane}, beside={beside}");
                    using (memory.Gpu.BeginManagedWrite(heap.Address + word, 4)) memory.Write(heap.Address + word, BitConverter.GetBytes(step));
                    last = step;
                }
            }
            catch (Exception exception)
            {
                Fail(exception.ToString());
            }
        })).ToList();
        threads.ForEach(static thread => thread.Start());
        var steps = new System.Random(seed);
        // The runner holds 64 descriptor sets.
        for (var value = 2u; value < 60 && failure is null; value++)
        {
            heap.Dispatch(0, 0x80_0000, value);
            for (var lane = 0; lane < Lanes; lane++) Volatile.Write(ref stored[lane], value);
            if (steps.Next(3) == 0) memory.Worker.Run(() => memory.Scheduler.Flush());
            if (steps.Next(4) == 0) heap.Pump(finish: steps.Next(4) == 0);
        }

        Volatile.Write(ref done, true);
        threads.ForEach(static thread => thread.Join());
        Assert.Null(failure);
    }

    // The CPU may see a label behind a program as soon as the program is recorded, so this holds between any two steps.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void APageTheCpuMayReadHoldsWhatWasStoredLast(int seed)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var below = new Heap(fixture.Vulkan);
        using var above = new Heap(fixture.Vulkan, below);
        Assert.Equal(below.Address + (16ul << 30), above.Address);
        Heap[] heaps = [below, above];
        var random = new System.Random(seed);
        var cache = below.Harness.Cache;
        var (freed, anew) = (0, 0);
        foreach (var heap in heaps) heap.Dispatch(0, 0, 0);
        for (uint step = 1, dispatches = 1; dispatches < 80; step++)
        {
            var heap = heaps[random.Next(2)];
            // Half of the stores land in the first windows, which the CPU keeps reading.
            var offset = (uint)random.Next(random.Next(2) == 0 ? 0x10_0000 : (int)Bytes - 0x8_0000) & ~3u;
            var pair = (uint)random.Next(0x10_0000) & ~3u;
            switch (random.Next(12))
            {
                case 0 or 1:
                    dispatches++;
                    heap.Dispatch(offset, pair, step);
                    break;
                case 9:
                    if (heap.MapAnew(offset, (int)step)) anew++;
                    break;
                case 2:
                    // A scan, the program, and a store through a device address behind them, which the next scan reports.
                    dispatches++;
                    heap.Harness.Worker.Run(() =>
                    {
                        heap.Harness.Scheduler.Flush();
                        cache.NoteDeviceAddressWriter();
                        cache.ProcessPendingFaultBuffer();
                    });
                    heap.Dispatch(offset, pair, step);
                    heap.StoreThroughDeviceAddress((uint)random.Next(0x10_0000) & ~3u, step);
                    break;
                case 3:
                    heap.StoreOnCpu(offset, step);
                    break;
                case 4 or 5:
                    // The stream reads as well, on the GPU queue.
                    bool Read() => cache.DownloadToCpu(heap.Address + offset, 4);
                    Assert.True(random.Next(2) == 0 ? heap.Harness.Worker.Run(Read) : Read());
                    break;
                case 6:
                    heap.Harness.Worker.Run(() =>
                    {
                        var (buffer, at) = cache.ObtainBuffer(heap.Address + offset, 4, isWritten: true);
                        buffer.Fill(at, 4, step);
                    });
                    heap.Expect(offset, step);
                    break;
                case 7:
                    // The CPU stores to a page beside those of a program that is bound but not recorded yet.
                    dispatches++;
                    heap.Dispatch(offset, offset, step, () => heap.StoreOnCpu(offset + 0x2000, ~step));
                    break;
                case 8:
                    if (heap.IsCards(offset)) heap.StoreOverGpuBytes(offset, step);
                    break;
                default:
                    heap.Pump(finish: random.Next(2) == 0, scan: random.Next(2) == 0);
                    break;
            }

            foreach (var each in heaps) freed = Math.Max(freed, each.CheckFreePages());
        }

        Assert.True(freed > 256, "nothing went back");
        Assert.True(anew > 2, "every mapping waited");
        foreach (var heap in heaps)
        {
            for (var offset = 0u; offset < Bytes; offset += (uint)Page) Assert.True(cache.DownloadToCpu(heap.Address + offset, 4));
            Assert.Equal((int)(Bytes / Page), heap.CheckFreePages());
        }
    }
}
