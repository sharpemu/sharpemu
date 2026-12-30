// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Memory.GuestMemory;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// Readback publication: scheduled readbacks, garbage collection under pressure, depth planes.
public sealed partial class GuestImageCacheTests
{
    [Fact]
    public void GarbageCollector_KeepsReusableImagesBelowDefaultPressure()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x12345678u));
        var request = Color32(address);
        var identifier = harness.Acquire(ref request);
        harness.Worker.Run(() =>
        {
            for (var pass = 0; pass < 100; pass++)
                harness.Images.RunGarbageCollector();
        });
        Assert.True(harness.Images.Contains(identifier));
        Assert.Equal(identifier, harness.Acquire(ref request));
        harness.Shutdown();
    }

    [Fact]
    public void GarbageCollector_StopsWhenUsageFallsBelowCollectionThreshold()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var first = Color32(address);
        var second = Color32(address + 0x8000);
        var firstIdentifier = harness.Acquire(ref first);
        var secondIdentifier = harness.Acquire(ref second);
        var threshold = harness.Image(firstIdentifier).AccountedSize + 1;
        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(threshold, threshold, ulong.MaxValue, 81);
            harness.Images.ResetRecency(new[] { firstIdentifier, secondIdentifier }, 81);
            harness.Images.RunGarbageCollector();
        });
        Assert.False(harness.Images.Contains(firstIdentifier));
        Assert.True(harness.Images.Contains(secondIdentifier));
        harness.Shutdown();
    }

    // The buffer's GPU bytes are older than the image's write in a later submission: collection publishes the image over them.
    [Fact]
    public void GarbageCollector_PublishesGpuContentsOverOlderBufferBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x12345678u));
        var request = AsStorage(Color32(address));
        var identifier = harness.Acquire(ref request);
        harness.Worker.Run(() =>
        {
            Assert.NotNull(harness.Cache.ObtainBuffer(address, 4, isWritten: true).Buffer);
        });
        harness.Finish();
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 4, 0x2468ace0u)));
        Assert.True(harness.Cache.HasGpuDirtyBytes(address, 4));
        Assert.True(harness.Image(identifier).SafeToDownload);
        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(0, 0, ulong.MaxValue, 81);
            harness.Images.ResetRecency(new[] { identifier }, 81);
            harness.Images.RunGarbageCollector();
        });
        harness.Finish();
        Assert.False(harness.Images.Contains(identifier));
        Assert.Equal(0x2468ace0u, BitConverter.ToUInt32(harness.ReadBacking(address, 4)));
        Assert.False(harness.Cache.HasGpuDirtyBytes(address, 4));
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x1000, isWritten: false, allowStream: false));
        Assert.Equal(Bytes(0x2468ace0u), harness.ReadBufferBytes(buffer, offset, 4));
        harness.Shutdown();
    }

    // A buffer write after the image's, in the same submission or a later one, can hold newer bytes: collection keeps
    // the image.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GarbageCollector_KeepsGpuContentsWhenALaterBufferWriteBlocksReadback(bool laterSubmission)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x12345678u));
        var request = Color32(address);
        var identifier = harness.Acquire(ref request);
        harness.MarkGpuWritten(identifier);
        if (laterSubmission) harness.Finish();
        harness.Worker.Run(() =>
        {
            Assert.NotNull(harness.Cache.ObtainBuffer(address, 4, isWritten: true).Buffer);
        });
        Assert.True(harness.Cache.HasGpuDirtyBytes(address, 4));
        Assert.True(harness.Image(identifier).SafeToDownload);
        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(0, 0, ulong.MaxValue, 81);
            harness.Images.ResetRecency(new[] { identifier }, 81);
            harness.Images.RunGarbageCollector();
        });
        Assert.True(harness.Images.Contains(identifier));
        Assert.True(harness.Image(identifier).IsGpuModified);
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GarbageCollector_ResolvesSamePageWritesBeforeDiscardingGpuContents(bool imageBytesChanged)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0x8000;
        harness.Write(imageAddress, Bytes(0x12345678u));
        var request = Color32(imageAddress);
        var identifier = harness.Acquire(ref request);
        harness.MarkGpuWritten(identifier);
        Assert.True(harness.WriteFault(address + 0x8080));
        Assert.True(harness.Image(identifier).IsMaybeCpuDirty);
        Assert.False(harness.Image(identifier).NeedsMaybeCpuHash);
        if (imageBytesChanged)
            harness.Write(imageAddress, Bytes(0x87654321u));

        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(0, ulong.MaxValue, ulong.MaxValue, 17);
            harness.Images.ResetRecency(new[] { identifier }, 17);
            harness.Images.RunGarbageCollector();
        });

        Assert.Equal(!imageBytesChanged, harness.Images.Contains(identifier));
        if (!imageBytesChanged)
        {
            Assert.True(harness.Image(identifier).IsGpuModified);
            Assert.False(harness.Image(identifier).IsCpuDirty);
            Assert.Equal(Bytes(0x12345678u), harness.ReadImageBytes(harness.Image(identifier)));
        }
        harness.Shutdown();
    }

    [Fact]
    public void TexelSynchronizationRequiresAValidRangeStartingAtTheImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x400000, ReadWrite);
        var request = Color32(address + 0x330000);
        var id = harness.Acquire(ref request);
        harness.MarkGpuWritten(id);
        var start = request.Description.Data.Address;
        harness.Worker.Run(() =>
        {
            using var buffer = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal,
                start, GpuBuffer.AllFlags, 4);
            Assert.False(harness.Images.TrySynchronizeBufferFromImage(buffer, start, 0));
            Assert.False(harness.Images.TrySynchronizeBufferFromImage(buffer, start, ulong.MaxValue));
            Assert.False(harness.Images.TrySynchronizeBufferFromImage(buffer, address, start + 4 - address));
            Assert.False(harness.Images.TrySynchronizeBufferFromImage(buffer, start - 1, 5));
            Assert.True(harness.Images.TrySynchronizeBufferFromImage(buffer, start, 4));
            harness.Scheduler.Finish();
        });
        harness.Shutdown();
    }

    [Fact]
    public void GarbageCollector_RetiresUnderPressureAndPublishesInOneTick()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x400000, ReadWrite);
        ulong[] offsets = [0x330000, 0x332000];
        uint[] values = [0x76543210u, 0x89abcdefu];
        uint[] stale = [0x10293847u, 0x56473829u];
        for (var index = 0; index < 2; index++)
        {
            harness.Write(address + offsets[index], Bytes(values[index]));
        }

        var requestA = Color32(address + offsets[0]);
        var requestB = Color32(address + offsets[1]);
        harness.Worker.Run(() =>
        {
            Assert.NotNull(harness.Cache.ObtainBuffer(requestA.Description.Data.Address, 4, isWritten: true).Buffer);
        });
        Assert.True(harness.Cache.TrySynchronizeCpuRead(requestA.Description.Data.Address, 4));
        ResourceSlotIdentifier[] images = [harness.Find(ref requestA), harness.Find(ref requestB)];

        // Only a clean GPU-current image can be published; CPU-dirty contents are not.
        harness.Worker.Run(() =>
        {
            using var download = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, requestA.Description.Data.Address, GpuBuffer.AllFlags, 4);
            Assert.False(harness.Images.TrySynchronizeBufferFromImage(download, requestA.Description.Data.Address, 4));
        });
        harness.Acquire(ref requestA);
        harness.Acquire(ref requestB);
        foreach (var image in images)
        {
            harness.MarkGpuWritten(image);
        }

        harness.Worker.Run(() =>
        {
            using var download = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, requestA.Description.Data.Address, GpuBuffer.AllFlags, 4);
            Assert.True(harness.Images.TrySynchronizeBufferFromImage(download, requestA.Description.Data.Address, 4));
            harness.Scheduler.Finish();
        });
        harness.Image(images[0]).InvalidateCpuWrite(requestA.Description.Data.Address, 4);
        Assert.False(harness.Image(images[0]).SafeToDownload);
        harness.MarkGpuWritten(images[0]);
        for (var index = 0; index < 2; index++)
        {
            harness.Write(address + offsets[index], Bytes(stale[index]));
        }

        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(0, ulong.MaxValue, ulong.MaxValue, 17);
            harness.Images.ResetRecency(images, 17);
            harness.Images.RunGarbageCollector();
        });
        Assert.All(images, image => Assert.True(harness.Images.Contains(image)));

        var batchTick = harness.Scheduler.CurrentTick;
        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(0, 0, ulong.MaxValue, 81);
            harness.Images.ResetRecency(images, 81);
            harness.Images.RunGarbageCollector();
        });
        Assert.All(images, image => Assert.False(harness.Images.Contains(image)));
        Assert.Equal(batchTick, harness.Scheduler.CurrentTick);
        Assert.Equal(stale[0], harness.ReadUInt32(address + offsets[0]));
        Assert.Equal(stale[1], harness.ReadUInt32(address + offsets[1]));
        harness.Finish();
        var (refreshed, refreshedOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(requestA.Description.Data.Address, 4, isWritten: false));
        Assert.NotNull(refreshed);
        Assert.Equal(batchTick + 1, harness.Scheduler.CurrentTick);
        Assert.Equal(values[0], harness.ReadUInt32(address + offsets[0]));
        Assert.Equal(values[1], harness.ReadUInt32(address + offsets[1]));
        Assert.Equal(Bytes(values[0]), harness.ReadBufferBytes(refreshed, refreshedOffset, 4));
        harness.Shutdown();
    }

    // A title submits many command buffers per frame; collection after each of them must not age
    // the textures it samples once a frame, or they are deleted and uploaded again every frame.
    [Fact]
    public void GarbageCollector_AgesImagesByFrameNotBySubmission()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x400000, ReadWrite);
        var request = Color32(address + 0x330000);
        ResourceSlotIdentifier[] images = [harness.Find(ref request)];
        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(0, ulong.MaxValue, ulong.MaxValue, 1);
            harness.Images.ResetRecency(images, 1);
            for (var submission = 0; submission < 64; submission++)
            {
                harness.Images.RunGarbageCollector(endsFrame: false);
            }
        });
        Assert.True(harness.Images.Contains(images[0]));

        harness.Worker.Run(() =>
        {
            for (var frame = 0; frame < 64; frame++)
            {
                harness.Images.RunGarbageCollector(endsFrame: true);
            }
        });
        Assert.False(harness.Images.Contains(images[0]));
        harness.Shutdown();
    }

    [Fact]
    public void ScheduledReadback_PublishesAfterTheTickAndKeepsTheImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = AsStorage(Color32(address + 0x6000));
        harness.Images.SetLinearReadback(true);
        var imageIdentifier = harness.Find(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address + 0x6000, 4, 0x13579bdfu)));
        harness.Worker.Run(() => harness.Images.ScheduleReadbackForTest(imageIdentifier));
        Assert.True(harness.Images.IsReadbackScheduled(imageIdentifier));
        harness.Write(address + 0x6000, Bytes(0x2468ace0u));
        var tick = harness.Scheduler.CurrentTick;
        harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
        harness.Images.SetLinearReadback(false);
        Assert.Equal(0x2468ace0u, harness.ReadUInt32(address + 0x6000));
        Assert.Equal(tick, harness.Scheduler.CurrentTick);
        var before = harness.Cache.HostWrites.Ordinal;
        harness.Finish();
        Assert.Equal(0x13579bdfu, harness.ReadUInt32(address + 0x6000));
        Assert.True(harness.Cache.HostWrites.WrittenSince(address + 0x6000, 4, before));
        Assert.True(harness.Images.Contains(imageIdentifier));
        Assert.True(harness.Image(imageIdentifier).IsGpuModified);
        Assert.False(harness.Images.IsReadbackScheduled(imageIdentifier));

        // With linear readback enabled, acquiring a storage view enrolls the image.
        harness.Images.SetLinearReadback(true);
        var again = request;
        var againId = harness.Acquire(ref again);
        Assert.Equal(imageIdentifier, againId);
        Assert.True(harness.Images.IsReadbackScheduled(imageIdentifier));
        harness.Shutdown();
    }

    // An engine draws the light of a captured sky into nine texels, waits for the GPU and reads them on the CPU.
    [Theory]
    [InlineData(9u, true)]
    [InlineData(64u, false)]
    public void ScheduledReadback_PublishesOnlySmallTiledColorTargets(uint width, bool published)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong size = 0x10000;
        const uint half = 0x38003800u;
        const uint stale = 0xdeadbeefu;
        var address = harness.MapBacked((int)size, ReadWrite);
        harness.Write(address, Bytes(Enumerable.Repeat(stale, (int)(size / 4)).ToArray()));
        var target = AsColorTarget(LinearRequest(address, size, Format.R16G16B16A16Sfloat, GuestPixelFormat.Bits16_16_16_16Float,
            GuestImageType.Color2D, new Extent3D(width, 1, 1), 1, 8, 1));
        target.Description.TileMode = GuestTileMode.RenderTarget;
        target.Description.Pitch = 128;
        target.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = size, Pitch = 128, Height = 64 };
        harness.Images.SetLinearReadback(true);
        var identifier = harness.Find(ref target);
        for (var write = 0; write < 2; write++)
        {
            harness.Worker.Run(() => harness.Images.AcquireColorTargetView(identifier, target));
            Assert.Equal(published, harness.Images.IsReadbackScheduled(identifier));
            Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, size, half + (uint)write)));
            harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
            harness.Finish();
            var words = harness.Read(address, (int)size).Chunk(4).Select(chunk => BitConverter.ToUInt32(chunk)).ToArray();
            Assert.Equal(published ? 2 * width : 0, (uint)words.Count(word => word == half + (uint)write));
            Assert.Equal(published ? half + (uint)write : stale, words[0]);
            Assert.Equal(words.Length - (published ? 2 * width : 0), words.Count(word => word == stale));
            harness.Worker.Run(() => harness.Images.RunGarbageCollector(endsFrame: true));
            harness.Worker.Run(() => harness.Images.RunGarbageCollector(endsFrame: true));
        }

        harness.Shutdown();
    }

    // A depth pyramid of one render size: a shot at another size pauses it, and the guest CPU culls against it again as
    // soon as its size is back. An image the GPU writes in every frame still stops being read back.
    [Theory]
    [InlineData(0, false)]
    [InlineData(8, true)]
    public void LinearReadback_StartsOverWhenTheGpuTakesUpAPausedImage(int pausedFrames, bool readBack)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = AsStorage(Color32(address, 128));
        harness.Images.SetLinearReadback(true);
        var identifier = WriteFrame(0x13579bdfu);
        Assert.Equal(0x13579bdfu, harness.ReadUInt32(address));
        for (var frame = 0; frame < 3; frame++) WriteFrame(0x2468ace0u);
        for (var frame = 0; frame < pausedFrames; frame++) harness.Worker.Run(() => harness.Images.RunGarbageCollector());

        Assert.Equal(identifier, WriteFrame(0x55aa55aau));
        Assert.Equal(readBack, harness.ReadUInt32(address) == 0x55aa55aau);
        harness.Images.SetLinearReadback(false);
        harness.Shutdown();

        ResourceSlotIdentifier WriteFrame(uint value)
        {
            var written = harness.Acquire(ref request);
            Assert.True(harness.Worker.Run(() =>
                harness.Images.TryClearImageFromBuffer(address, request.Description.Data.Size, value)));
            harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
            harness.Finish();
            harness.Worker.Run(() => harness.Images.RunGarbageCollector());
            return written;
        }
    }

    // The guest sees a label as soon as the GPU work in front of it is recorded. A read of an image that work wrote gets the new
    // bytes, with the readback still to be queued and also with the readback window closed.
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void LinearReadback_AGuestReadBehindAGpuWriteWaitsForItsBytes(int earlierFrames)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = AsStorage(Color32(address, 0x1000));
        harness.Images.SetLinearReadback(true);
        for (var frame = 0; frame < earlierFrames; frame++)
        {
            Write(0x2468ace0u);
            harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
            harness.Finish();
            harness.Worker.Run(() => harness.Images.RunGarbageCollector());
        }

        var image = Write(0x55aa55aau);
        Assert.Equal(earlierFrames == 0, harness.Images.IsReadbackScheduled(image));
        Assert.NotEqual(0x55aa55aau, harness.ReadUInt32(address));
        Assert.Equal(HostPageProtection.NoAccess, harness.Protection(address + 0x3000));

        Assert.True(harness.ReadFault(address + 0x3000));

        Assert.Equal(0x55aa55aau, harness.ReadUInt32(address));
        Assert.Equal(0x55aa55aau, harness.ReadUInt32(address + 0x3000));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));
        // The image is one the guest reads: its next write is read back without a wait.
        Assert.True(harness.Images.IsReadbackScheduled(Write(0x66bb66bbu)));
        harness.Shutdown();

        ResourceSlotIdentifier Write(uint value)
        {
            var written = harness.Acquire(ref request);
            Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, request.Description.Data.Size, value)));
            return written;
        }
    }

    // Guest threads that read while the GPU goes on writing: none sees bytes from before the last write it has heard of.
    [Fact]
    public void LinearReadback_GuestThreadsNeverReadBytesOlderThanTheWriteTheyWereToldOf()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = AsStorage(Color32(address, 0x1000));
        harness.Images.SetLinearReadback(true);
        var (told, older, stop) = (0u, 0, false);
        var readers = Enumerable.Range(0, 4).Select(_ => TestThread.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                var expected = Volatile.Read(ref told);
                while (harness.Protection(address) == HostPageProtection.NoAccess) harness.ReadFault(address);
                if (harness.ReadUInt32(address) < expected) Interlocked.Increment(ref older);
            }
        })).ToArray();

        for (var frame = 1u; frame <= 200; frame++)
        {
            harness.Acquire(ref request);
            Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, request.Description.Data.Size, frame)));
            Volatile.Write(ref told, frame);
            if (frame % 3 == 0) harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
            if (frame % 5 == 0) harness.Worker.Run(() => harness.Images.RunGarbageCollector());
        }

        Volatile.Write(ref stop, true);
        Assert.All(readers, reader => Assert.True(reader.Join(TimeSpan.FromSeconds(30))));
        Assert.Equal(0, older);
        harness.Shutdown();
    }

    // The readback of a write lands while the GPU thread notes the next write. That one has superseded the readback, which leaves its bytes out, so the
    // pages have to stay closed: the guest was told of the first write.
    [Fact]
    public void LinearReadback_ALandingBetweenTwoWritesDoesNotOpenPagesItLeftOut()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = AsStorage(Color32(address, 0x1000));
        var size = request.Description.Data.Size;
        harness.Images.SetLinearReadback(true);
        harness.Acquire(ref request);
        using var decided = new ManualResetEventSlim();
        using var land = new ManualResetEventSlim();
        harness.Images.LandingDecidedForTest = () =>
        {
            decided.Set();
            land.Wait(TimeSpan.FromSeconds(30));
        };
        harness.Worker.Run(() =>
        {
            Assert.True(harness.Images.TryClearImageFromBuffer(address, size, 1));
            harness.Images.FlushScheduledReadbacks();
            harness.Scheduler.Flush();
        });
        harness.Images.LandingDecidedForTest = null;
        Assert.True(decided.Wait(TimeSpan.FromSeconds(30)));

        // The GPU thread tells the pending readbacks of its write in turn. It stops at the second one, whose lock the test holds.
        var landings = (ReadbackLandings)typeof(GuestImageCache).GetField("_readbackLandings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(harness.Images)!;
        var first = Assert.Single(landings.Pending);
        var held = new ImageReadbackOwnership(request.Description.Data, 0);
        var second = landings.Queue(address, new byte[size], held);
        var cleared = false;
        bool superseded, openedOld;
        lock (held)
        {
            harness.Worker.Post(() => cleared = harness.Images.TryClearImageFromBuffer(address, size, 2));
            superseded = SpinWait.SpinUntil(() => first.Ownership!.Superseded is not null, TimeSpan.FromSeconds(10));
            land.Set();
            openedOld = SpinWait.SpinUntil(() => harness.Protection(address) != HostPageProtection.NoAccess, TimeSpan.FromMilliseconds(500)) &&
                harness.ReadUInt32(address) < 1;
        }

        landings.Remove(second);
        harness.Worker.Run(() => { });
        Assert.True(superseded);
        Assert.True(cleared);
        Assert.False(openedOld);
        Assert.True(harness.ReadFault(address));
        Assert.Equal(2u, harness.ReadUInt32(address));
        harness.Shutdown();
    }

    // A pyramid the GPU wrote as color and then samples as depth: the depth image that takes its place holds the bytes the guest waits for.
    [Fact]
    public void LinearReadback_AGuestReadWaitsForTheBytesOfAReplacedImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var color = LinearRequest(address, 0x100, Format.R32Sfloat, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(64, 1, 1), 1, 4, 1);
        var storage = AsStorage(color);
        harness.Images.SetLinearReadback(true);
        var image = harness.Acquire(ref storage);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x100, 0x3f000000u)));

        var depth = AsDepthTarget(color, Format.D32Sfloat);
        Assert.NotEqual(image, harness.Find(ref depth));
        Assert.Equal(HostPageProtection.NoAccess, harness.Protection(address));
        Assert.True(harness.ReadFault(address));

        Assert.Equal(0x3f000000u, harness.ReadUInt32(address));
        Assert.NotEqual(HostPageProtection.NoAccess, harness.Protection(address));
        harness.Shutdown();
    }

    // Other data on the first page of an image: a page the guest gets to is open for the image's bytes on it, too, so they are the new ones by then.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinearReadback_AnAccessBesideAnImageLeavesNoOlderBytesOpen(bool store)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0xc00;
        var request = AsStorage(Color32(imageAddress, 0x1000));
        harness.Images.SetLinearReadback(true);
        harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, request.Description.Data.Size, 0x55aa55aau)));

        Assert.True(store ? harness.WriteFault(address + 0x100) : harness.ReadFault(address + 0x100));

        Assert.NotEqual(HostPageProtection.NoAccess, harness.Protection(address));
        Assert.Equal(0x55aa55aau, harness.ReadUInt32(imageAddress));
        for (var page = address + 0x1000; page < request.Description.Data.End; page += 0x1000)
        {
            if (harness.Protection(page) == HostPageProtection.NoAccess) Assert.True(harness.ReadFault(page));
            Assert.Equal(0x55aa55aau, harness.ReadUInt32(page));
        }

        harness.Shutdown();
    }

    // One word stored into an image: the guest reads the bytes of the write everywhere else, on the stored page and on the others, and so does the GPU.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinearReadback_AStoreIntoAnImageKeepsTheRestOfTheWrite(bool queued)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = AsStorage(Color32(address, 0x1000));
        harness.Images.SetLinearReadback(true);
        var image = harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, request.Description.Data.Size, 0x55aa55aau)));
        if (queued) harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());

        var stored = address + 0x1010;
        Assert.True(harness.WriteFault(stored));
        harness.Write(stored, Bytes(0x01020304u));

        for (var landed = false; ; landed = true)
        {
            for (var word = address; word < request.Description.Data.End; word += 4)
            {
                if (harness.Protection(word) == HostPageProtection.NoAccess) Assert.True(harness.ReadFault(word));
                Assert.Equal(word == stored ? 0x01020304u : 0x55aa55aau, harness.ReadUInt32(word));
            }

            if (landed) break;
            harness.Finish();
        }

        Assert.Equal(image, harness.Acquire(ref request));
        var texels = harness.ReadImageBytes(harness.Image(image));
        Assert.Equal(0x01020304u, BitConverter.ToUInt32(texels, 0x1010));
        Assert.Equal(0x55aa55aau, BitConverter.ToUInt32(texels, 0x1014));
        Assert.Equal(0x55aa55aau, BitConverter.ToUInt32(texels, 0x3000));
        harness.Shutdown();
    }

    // A guest thread reads a page while the GPU thread is closing it, in a block of memory that the buffer tracker does not know: the fault is the image's.
    [Fact]
    public void LinearReadback_AReadWhileThePagesCloseWaitsForTheBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var harness = new CacheHarness(_vulkan, viewHost: host);
        var page = PageWithoutBufferRegion(harness, out var request);
        harness.Images.SetLinearReadback(true);
        var texture = request;
        var image = harness.Acquire(ref texture);
        Assert.False(harness.Store.DownloadToCpu(page, 8));
        TestThread<bool>? read = null;
        host.BeforeChangeAccess = (changed, _) =>
        {
            if (changed != page) return;
            host.BeforeChangeAccess = null;
            read = TestThread.Run(() => harness.ReadFault(page));
            read.Join(TimeSpan.FromMilliseconds(200));
        };

        var storage = AsStorage(request);
        Assert.Equal(image, harness.Acquire(ref storage));

        Assert.NotNull(read);
        Assert.True(read.Join(TimeSpan.FromSeconds(30)));
        Assert.True(read.Result);
        harness.Shutdown();
    }

    // Two guest threads fault on one page. The second gets to ask only when the page has opened again.
    [Fact]
    public void LinearReadback_AReadFaultThatComesLateIsRetried()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var page = PageWithoutBufferRegion(harness, out var request);
        harness.Images.SetLinearReadback(true);
        var storage = AsStorage(request);
        var image = harness.Acquire(ref storage);
        harness.Image(image).MarkRawWriteAfterGpuWrite();
        Assert.True(harness.ReadFault(page));
        Assert.NotEqual(HostPageProtection.NoAccess, harness.Protection(page));
        Assert.False(harness.Store.DownloadToCpu(page, 8));

        Assert.True(harness.ReadFault(page));

        Assert.False(harness.ReadFault(page + 0x100000));
        harness.Shutdown();
    }

    // The third page of an image of four. The upload of the image makes the tracker know the block of the first page alone.
    private static ulong PageWithoutBufferRegion(CacheHarness harness, out ImageRequest request)
    {
        var address = harness.MapBacked(2 * TrackerLayout.BlockBytes, ReadWrite);
        var page = (address + 0x2000 + TrackerLayout.BlockBytes - 1) & ~(TrackerLayout.BlockBytes - 1);
        request = Color32(page - 0x2000, 0x1000);
        return page;
    }

    // The image cannot be read back, so its pages open without a landing, and the GPU thread closes them for its next write before the guest thread that
    // asked has run on. That thread does not wait for a landing of the write before.
    [Fact]
    public void LinearReadback_AReadOfAWriteThatNeverLandsIsNotLeftWaiting()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = AsStorage(Color32(address, 0x1000));
        harness.Images.SetLinearReadback(true);
        var image = harness.Acquire(ref request);
        for (var round = 1u; round <= 50; round++)
        {
            harness.Worker.Run(() => Write(round));
            harness.Image(image).MarkRawWriteAfterGpuWrite();
            var (busy, go) = (new ManualResetEventSlim(), new ManualResetEventSlim());
            harness.Worker.Post(() =>
            {
                busy.Set();
                go.Wait();
            });
            busy.Wait();
            var read = TestThread.Run(() => harness.ReadFault(address));
            var asked = SpinWait.SpinUntil(() => harness.Worker.Relay.HasPendingCommands, TimeSpan.FromSeconds(10));
            harness.Worker.Post(() => Write(round + 100));
            go.Set();
            Assert.True(asked);
            Assert.True(read.Join(TimeSpan.FromSeconds(10)), $"The read of round {round} still waits.");
            Assert.True(read.Result);
        }

        harness.Shutdown();

        void Write(uint value) => harness.Images.TryClearImageFromBuffer(address, request.Description.Data.Size, value);
    }

    // The pages of an image that is gone are open again, also under a buffer that blocks the reads of the same page.
    [Fact]
    public void LinearReadback_AnUnmappedImageLeavesNoReadWatch()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = AsStorage(Color32(address, 0x1000));
        harness.Images.SetLinearReadback(true);
        harness.Acquire(ref request);
        harness.Gpu.Pages.AddWatch(address, 0x1000, blockReads: true);
        Assert.Contains("read_watch=2", harness.Gpu.Pages.DescribeWatchers(address));

        harness.Gpu.Unregister(address, 0x10000);

        Assert.Contains("read_watch=1 write_watch=0", harness.Gpu.Pages.DescribeWatchers(address));
        harness.Gpu.Pages.RemoveWatch(address, 0x1000, blockReads: true);
        Assert.Contains("read_watch=0", harness.Gpu.Pages.DescribeWatchers(address + 0x3000));
        harness.Shutdown();
    }

    // A pyramid bank the guest CPU reads: the GPU writes it through a 32-bit color view, a store of the emulator lands beside it on
    // its first page (the bank starts inside a page), and the flush must still publish it.
    [Fact]
    public void ScheduledReadback_PublishesAfterAStoreBesideTheImageOnItsEdgePage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0x6c00;
        harness.Write(imageAddress, Bytes(0x11111111u, 0x22222222u));
        harness.Images.SetLinearReadback(true);
        var request = AsStorage(Color32(imageAddress, 2));
        var imageIdentifier = harness.Acquire(ref request);
        Assert.True(harness.Images.IsReadbackScheduled(imageIdentifier));
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, 8, 0x13579bdfu)));
        using (harness.Gpu.BeginManagedWrite(address + 0x6000, 4, emulatorWrite: true)) harness.Write(address + 0x6000, Bytes(0x5a5a5a5au));
        Assert.True(harness.Image(imageIdentifier).IsMaybeCpuDirty);

        harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
        harness.Finish();
        harness.Images.SetLinearReadback(false);

        Assert.Equal(Bytes(0x13579bdfu, 0x13579bdfu), harness.Read(imageAddress, 8));
        Assert.Equal(0x5a5a5a5au, harness.ReadUInt32(address + 0x6000));
        Assert.False(harness.Images.IsReadbackScheduled(imageIdentifier));
        harness.Shutdown();
    }

    // A publication that cannot run at one flush (here a store over the image not uploaded yet) is not forgotten:
    // once the GPU writes the image again, the next flush publishes it without a new storage bind.
    [Fact]
    public void ScheduledReadback_StaysScheduledWhileItCannotBePublished()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0x6000;
        harness.Write(imageAddress, Bytes(0x11111111u, 0x22222222u));
        harness.Images.SetLinearReadback(true);
        var request = AsStorage(Color32(imageAddress, 2));
        var imageIdentifier = harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, 8, 0x13579bdfu)));
        using (harness.Gpu.BeginManagedWrite(imageAddress, 8, emulatorWrite: true)) harness.Write(imageAddress, Bytes(0x33333333u, 0x44444444u));
        Assert.False(harness.Image(imageIdentifier).SafeToDownload);

        harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
        harness.Finish();
        Assert.True(harness.Images.IsReadbackScheduled(imageIdentifier));
        Assert.Equal(0x33333333u, harness.ReadUInt32(imageAddress));

        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, 8, 0x2468ace0u)));
        Assert.True(harness.Image(imageIdentifier).SafeToDownload);
        harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
        harness.Finish();
        harness.Images.SetLinearReadback(false);

        Assert.Equal(Bytes(0x2468ace0u, 0x2468ace0u), harness.Read(imageAddress, 8));
        Assert.False(harness.Images.IsReadbackScheduled(imageIdentifier));
        harness.Shutdown();
    }

    // The next frame reads the bank as a depth texture before any flush: the color image is replaced by a depth image
    // that takes its contents, and the publication the color image owed must still reach guest memory.
    [Fact]
    public void ScheduledReadback_PublishesBeforeADepthReadOfTheMemoryReplacesTheImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0x6000;
        harness.Write(imageAddress, Bytes(0x11111111u, 0x22222222u));
        harness.Images.SetLinearReadback(true);
        var request = AsStorage(LinearRequest(imageAddress, 8, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 4, 1));
        var colorIdentifier = harness.Acquire(ref request);
        Assert.True(harness.Images.IsReadbackScheduled(colorIdentifier));
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, 8, 0x3f000000u)));

        var depth = LinearRequest(imageAddress, 8, Format.D32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 4, 1);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit };
        var depthIdentifier = harness.Find(ref depth);
        Assert.NotEqual(colorIdentifier, depthIdentifier);
        Assert.False(harness.Images.Contains(colorIdentifier));

        harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
        harness.Finish();
        harness.Images.SetLinearReadback(false);

        Assert.Equal(Bytes(0x3f000000u, 0x3f000000u), harness.Read(imageAddress, 8));
        harness.Shutdown();
    }

    // A dynamic-resolution change: the new size takes the old image's contents through the buffer, which then owns those
    // bytes. Once the GPU has written the new image the buffer's bytes are the older ones, and every later write of the
    // image must reach guest memory.
    [Fact]
    public void ScheduledReadback_PublishesAfterTheImageTookAnotherSizesContentsThroughTheBuffer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0x6000;
        harness.Write(imageAddress, Bytes(0x11111111u, 0x22222222u, 0x33333333u, 0x44444444u));
        harness.Images.SetLinearReadback(true);
        var larger = AsStorage(Color32(imageAddress, 4));
        var largerIdentifier = harness.Acquire(ref larger);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, 16, 0x0badf00du)));

        var smaller = AsStorage(Color32(imageAddress, 2));
        var smallerIdentifier = harness.Acquire(ref smaller);
        Assert.NotEqual(largerIdentifier, smallerIdentifier);
        foreach (var value in new[] { 0x13579bdfu, 0x2468ace0u })
        {
            smaller = AsStorage(Color32(imageAddress, 2));
            Assert.Equal(smallerIdentifier, harness.Acquire(ref smaller));
            Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, 8, value)));
            harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
            harness.Finish();
            Assert.Equal(Bytes(value, value), harness.Read(imageAddress, 8));
        }

        harness.Images.SetLinearReadback(false);
        harness.Shutdown();
    }

    // The buffer took a GPU write over the image and past it before the image's own writes (the bank of a Hi-Z pyramid
    // whose memory the GPU wrote as a buffer before a resize): the buffer's bytes are older than each image write, and
    // every one of those writes reaches guest memory. Bytes the image does not hold (the row's padding) keep the buffer's
    // bytes, and bytes past the image stay the buffer's.
    [Theory]
    [InlineData(2u)]
    [InlineData(4u)]
    public void ScheduledReadback_PublishesOverBufferBytesTheGpuWroteBeforeTheImage(uint pitch)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0x6000;
        harness.Write(imageAddress, Bytes(0x11111111u, 0x22222222u, 0x33333333u, 0x44444444u, 0x55555555u, 0x66666666u));
        harness.Images.SetLinearReadback(true);
        var request = PaddedStorage(imageAddress, pitch);
        var imageIdentifier = harness.Acquire(ref request);
        harness.MarkGpuWritten(imageIdentifier);
        harness.Worker.Run(() => harness.Cache.FillBuffer(imageAddress, 24, 0x0badf00du, false));
        Assert.True(harness.Cache.HasGpuDirtyBytes(imageAddress, 24));
        Assert.True(harness.Image(imageIdentifier).IsBufferModified);
        harness.Finish();

        foreach (var value in new[] { 0x13579bdfu, 0x2468ace0u })
        {
            request = PaddedStorage(imageAddress, pitch);
            Assert.Equal(imageIdentifier, harness.Acquire(ref request));
            Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, pitch * 4, value)));
            Assert.True(harness.Images.IsReadbackScheduled(imageIdentifier));
            harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
            harness.Finish();
            Assert.False(harness.Images.IsReadbackScheduled(imageIdentifier));
            Assert.Equal(Bytes(value, value), harness.ReadBacking(imageAddress, 8));
            Assert.Equal(pitch == 4 ? Bytes(0x0badf00du, 0x0badf00du) : Bytes(0x33333333u, 0x44444444u), harness.ReadBacking(imageAddress + 8, 8));
        }

        Assert.False(harness.Cache.HasGpuDirtyBytes(imageAddress, pitch * 4));
        Assert.True(harness.Cache.HasGpuDirtyBytes(imageAddress + pitch * 4, 24 - pitch * 4));
        harness.Images.SetLinearReadback(false);
        harness.Shutdown();
    }

    // A stream store beside the image lands on both copies of its page. The buffer's bytes under the image are as old as before,
    // so the image's readback still takes them under its own.
    [Fact]
    public void ScheduledReadback_IsNotHeldByAStoreBesideTheImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0x6000;
        harness.Images.SetLinearReadback(true);
        var request = AsStorage(Color32(imageAddress, 2));
        var imageIdentifier = harness.Acquire(ref request);
        harness.MarkGpuWritten(imageIdentifier);
        harness.Worker.Run(() => harness.Cache.FillBuffer(imageAddress, 24, 0x0badf00du, false));
        harness.Finish();

        request = AsStorage(Color32(imageAddress, 2));
        Assert.Equal(imageIdentifier, harness.Acquire(ref request));
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, 8, 0x13579bdfu)));
        Assert.True(harness.Worker.Run(() => harness.Cache.TryWriteOverGpuBytes(imageAddress + 0x40, Bytes(7u))));
        harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
        harness.Finish();

        Assert.False(harness.Images.IsReadbackScheduled(imageIdentifier));
        Assert.Equal(Bytes(0x13579bdfu, 0x13579bdfu), harness.ReadBacking(imageAddress, 8));
        Assert.Equal(7u, harness.ReadUInt32(imageAddress + 0x40));
        harness.Images.SetLinearReadback(false);
        harness.Shutdown();
    }

    // A raw binding's write in a submission after the image's is newer than the image: the readback waits, and the guest
    // keeps the buffer's bytes as they are published.
    [Fact]
    public void ScheduledReadback_WaitsWhileALaterRawWriteOwnsItsBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0x6000;
        harness.Write(imageAddress, Bytes(0x11111111u, 0x22222222u));
        harness.Images.SetLinearReadback(true);
        var request = AsStorage(Color32(imageAddress, 2));
        var imageIdentifier = harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, 8, 0x13579bdfu)));
        harness.Finish();
        harness.Worker.Run(() =>
        {
            Assert.NotNull(harness.Cache.ObtainBuffer(imageAddress, 8, isWritten: true).Buffer);
            harness.Images.InvalidateMemoryCopiesFromGpu(imageAddress, 8);
        });
        Assert.True(harness.Image(imageIdentifier).RawWriteAfterGpuWrite);
        Assert.True(harness.Cache.HasGpuDirtyBytes(imageAddress, 8));
        harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
        harness.Finish();
        Assert.True(harness.Images.IsReadbackScheduled(imageIdentifier));
        Assert.Equal(Bytes(0x11111111u, 0x22222222u), harness.ReadBacking(imageAddress, 8));
        Assert.True(harness.Cache.HasGpuDirtyBytes(imageAddress, 8));
        harness.Images.SetLinearReadback(false);
        harness.Shutdown();
    }

    // A depth image that replaces the color image takes its contents, no newer ones: a raw buffer write between the color
    // image's last write and the copy stays the newest, and the copy's readback must not take the range from the buffer.
    [Fact]
    public void AReplacementKeepsTheWriteTimeOfTheContentsItTook()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0x6000;
        harness.Write(imageAddress, Bytes(0x11111111u, 0x22222222u));
        var request = AsStorage(LinearRequest(imageAddress, 8, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 4, 1));
        var colorIdentifier = harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, 8, 0x3f000000u)));
        harness.Finish();
        harness.Worker.Run(() =>
        {
            Assert.NotNull(harness.Cache.ObtainBuffer(imageAddress, 8, isWritten: true).Buffer);
            harness.Images.InvalidateMemoryCopiesFromGpu(imageAddress, 8);
            harness.Cache.FillBuffer(address + 0xa000, 16, 0u, false);
        });
        harness.Finish();

        var depth = LinearRequest(imageAddress, 8, Format.D32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 4, 1);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit };
        var depthIdentifier = harness.Find(ref depth);
        Assert.NotEqual(colorIdentifier, depthIdentifier);
        Assert.True(harness.Image(depthIdentifier).IsGpuModified);
        Assert.True(harness.Cache.HasGpuDirtyBytes(imageAddress, 8));

        var written = harness.Image(depthIdentifier).GpuWriteTick;
        Assert.False(harness.Worker.Run(() => harness.Cache.GpuBytesWrittenBefore(imageAddress, 8, written)));
        Assert.False(harness.Worker.Run(() => harness.Images.TryDownloadForTest(depthIdentifier)));
        Assert.True(harness.Cache.HasGpuDirtyBytes(imageAddress, 8));
        harness.Shutdown();
    }

    // A device-address store the write scan reports after the image's write marks the buffer only (the GPU-owned image
    // gets no flag), yet it is newer: the readback waits for it, as for a raw binding's write.
    [Fact]
    public void ScheduledReadback_WaitsWhileALaterDeviceAddressWriteOwnsItsBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0x6000;
        harness.Write(imageAddress, Bytes(0x11111111u, 0x22222222u));
        harness.Images.SetLinearReadback(true);
        harness.Worker.Run(() => { _ = harness.Cache.ObtainBuffer(address, 0x8000, isWritten: false); });
        harness.Finish();
        var request = AsStorage(Color32(imageAddress, 2));
        var imageIdentifier = harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, 8, 0x13579bdfu)));
        harness.Finish();
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(imageAddress, 0x1000));
        Assert.False(harness.Image(imageIdentifier).RawWriteAfterGpuWrite);
        Assert.True(harness.Cache.HasGpuDirtyBytes(imageAddress, 8));
        harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
        harness.Finish();
        Assert.True(harness.Images.IsReadbackScheduled(imageIdentifier));
        Assert.Equal(Bytes(0x11111111u, 0x22222222u), harness.ReadBacking(imageAddress, 8));
        harness.Images.SetLinearReadback(false);
        harness.Shutdown();
    }

    // Two 32-bit texels in a row of `pitch` texels.
    private static ImageRequest PaddedStorage(ulong address, uint pitch)
    {
        var request = AsStorage(Color32(address, 2));
        request.Description.Data = new GuestSpan(address, pitch * 4);
        request.Description.Pitch = pitch;
        request.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = pitch * 4, Pitch = pitch, Height = 1 };
        return request;
    }

    // A publication refused when a depth read replaces the image (here a raw write after the GPU's, so the image's bytes
    // are not the newest) is not owed any more: the image is released with its schedule, and guest memory keeps its bytes.
    [Fact]
    public void ScheduledReadback_RefusedBeforeADepthReplacementPublishesNothingLater()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0x6000;
        harness.Write(imageAddress, Bytes(0x11111111u, 0x22222222u));
        harness.Images.SetLinearReadback(true);
        var request = AsStorage(LinearRequest(imageAddress, 8, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 4, 1));
        var colorIdentifier = harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(imageAddress, 8, 0x3f000000u)));
        harness.Worker.Run(() => harness.Image(colorIdentifier).MarkRawWriteAfterGpuWrite());
        Assert.True(harness.Images.IsReadbackScheduled(colorIdentifier));

        var depth = LinearRequest(imageAddress, 8, Format.D32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 4, 1);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit };
        var depthIdentifier = harness.Find(ref depth);
        Assert.NotEqual(colorIdentifier, depthIdentifier);
        Assert.False(harness.Images.Contains(colorIdentifier));
        Assert.False(harness.Images.IsReadbackScheduled(depthIdentifier));

        harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
        harness.Finish();
        harness.Images.SetLinearReadback(false);

        Assert.Equal(Bytes(0x11111111u, 0x22222222u), harness.Read(imageAddress, 8));
        harness.Shutdown();
    }

    [Fact]
    public void LinearDepthReadback_PreservesPaddingAndStencil()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var depthAddress = address + 0xa000;
        var stencilAddress = address + 0xb000;
        const uint width = 3, height = 2, pitch = 4, layers = 2;
        const uint words = pitch * height * layers;
        const uint clear = 0x3f400000u;
        var guest = new uint[words];
        for (uint index = 0; index < words; index++)
        {
            guest[index] = 0x51000000u + index;
        }

        byte[] stencil = [0x91, 0x82, 0x73, 0x64, 0x55, 0x46, 0x37, 0x28];
        harness.Write(depthAddress, Bytes(guest));
        harness.Write(stencilAddress, stencil);
        var request = LinearRequest(depthAddress, words * 4, Format.D32SfloatS8Uint, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(width, height, 1), layers, 4, 1);
        request = AsDepthTarget(request, Format.D32SfloatS8Uint);
        request.Description.Pitch = pitch;
        request.Description.Stencil = new GuestSpan(stencilAddress, 8);
        request.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = words * 4, Pitch = pitch, Height = height };
        request.View = request.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var imageIdentifier = harness.Find(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(depthAddress, words * 4, clear)));
        harness.Images.SetLinearReadback(true);
        harness.Worker.Run(() => harness.Images.ScheduleReadbackForTest(imageIdentifier));
        var tick = harness.Scheduler.CurrentTick;
        harness.Worker.Run(() => harness.Images.FlushScheduledReadbacks());
        harness.Images.SetLinearReadback(false);
        Assert.Equal(Bytes(guest), harness.Read(depthAddress, (int)(words * 4)));
        Assert.Equal(tick, harness.Scheduler.CurrentTick);
        harness.Finish();
        var after = harness.Read(depthAddress, (int)(words * 4));
        for (uint layer = 0; layer < layers; layer++)
        {
            for (uint y = 0; y < height; y++)
            {
                for (uint x = 0; x < pitch; x++)
                {
                    var index = layer * pitch * height + y * pitch + x;
                    var expected = x < width ? clear : guest[index];
                    Assert.Equal(expected, BitConverter.ToUInt32(after, (int)index * 4));
                }
            }
        }

        Assert.Equal(stencil, harness.Read(stencilAddress, 8));
        Assert.True(harness.Images.Contains(imageIdentifier));
        Assert.True(harness.Image(imageIdentifier).IsGpuModified);
        harness.Shutdown();
    }

    [Fact]
    public void TiledDepthReadback_PreservesInactiveBacking()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint width = 3, height = 2, pitch = 4, layers = 2;
        const ulong slice = 0x10000;
        const ulong size = slice * layers;
        const uint clear = 0x3f200000u;
        const uint stale = 0xdeadbeefu;
        var address = harness.MapBacked(0x40000, ReadWrite);
        var depthAddress = address + 0x20000;
        harness.Write(depthAddress, Bytes(Enumerable.Repeat(stale, (int)(size / 4)).ToArray()));
        var request = LinearRequest(depthAddress, size, Format.D32Sfloat, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(width, height, 1), layers, 4, 1);
        request = AsDepthTarget(request, Format.D32Sfloat);
        request.Description.Pitch = pitch;
        request.Description.TileMode = GuestTileMode.Depth;
        request.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = size, Pitch = pitch, Height = height };
        var imageIdentifier = harness.Find(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(depthAddress, size, clear)));

        // A nonzero ring offset proves the download uses its mapped offset.
        var download = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Download);
        harness.Worker.Run(() =>
        {
            Assert.True(download.TryMap(64, out var prefixOffset, 64));
            download.Commit();
            Assert.NotEqual(0UL, prefixOffset + 64);
        });
        var tick = harness.Scheduler.CurrentTick;
        Assert.True(harness.Worker.Run(() => harness.Images.TryDownloadForTest(imageIdentifier)));
        Assert.All(harness.Read(depthAddress, (int)size).Chunk(4), chunk => Assert.Equal(stale, BitConverter.ToUInt32(chunk)));
        Assert.Equal(tick, harness.Scheduler.CurrentTick);
        harness.Finish();
        var after = harness.Read(depthAddress, (int)size).Chunk(4).Select(chunk => BitConverter.ToUInt32(chunk)).ToArray();
        var active = (int)(width * height * layers);
        Assert.Equal(active, after.Count(value => value == clear));
        Assert.Equal(after.Length - active, after.Count(value => value == stale));

        Assert.True(TileGeometry.TryGetBlockLayout(TileBlockKind.Depth64KB, 4, out var block));
        var tiles = new TileTransfer[layers];
        for (uint layer = 0; layer < layers; layer++)
        {
            tiles[layer] = new TileTransfer
            {
                Kind = block.Kind,
                BytesPerElement = block.BytesPerElement,
                LinearOffset = slice * layer,
                LinearSize = slice,
                TiledOffset = slice * layer,
                TiledSize = slice,
                Width = width,
                Height = height,
                Depth = 1,
                Pitch = pitch,
                SurfaceZ = layer,
            };
        }

        var linear = harness.Worker.Run(() =>
        {
            var input = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Upload, 0, GpuBuffer.AllFlags, size);
            input.Write(0, Bytes(after));
            var detiled = harness.Images.TilerForTest.Detile(input.Handle, 0, size, size, tiles);
            var bytes = harness.CopyFromDevice(detiled.Buffer, detiled.Offset, size);
            input.Dispose();
            return bytes;
        });
        for (uint layer = 0; layer < layers; layer++)
        {
            for (uint y = 0; y < height; y++)
            {
                for (uint x = 0; x < width; x++)
                {
                    var index = layer * (slice / 4) + y * pitch + x;
                    Assert.Equal(clear, BitConverter.ToUInt32(linear, (int)index * 4));
                }
            }
        }

        Assert.True(harness.Images.Contains(imageIdentifier));
        Assert.True(harness.Image(imageIdentifier).IsGpuModified);
        harness.Shutdown();
    }

    // A sampled texture in the depth tiling that the GPU wrote reads back through the tiling it was uploaded with.
    [Fact]
    public void TiledTextureReadback_TakesTheDepthTiling()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint width = 3, height = 2, pitch = 4;
        const ulong size = 0x10000;
        const uint clear = 0x12345678u;
        const uint stale = 0xdeadbeefu;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Write(address, Bytes(Enumerable.Repeat(stale, (int)(size / 4)).ToArray()));
        var request = LinearRequest(address, size, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(width, height, 1), 1, 4, 1);
        request.Description.Pitch = pitch;
        request.Description.TileMode = GuestTileMode.Depth;
        request.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = size, Pitch = pitch, Height = height };
        var imageIdentifier = harness.Find(ref request);
        Assert.Equal(ImageRole.Texture, request.Role);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, size, clear)));
        harness.MarkGpuWritten(imageIdentifier);
        Assert.True(harness.Worker.Run(() => harness.Images.TryDownloadForTest(imageIdentifier)));
        harness.Finish();

        var after = harness.Read(address, (int)size).Chunk(4).Select(chunk => BitConverter.ToUInt32(chunk)).ToArray();
        Assert.Equal((int)(width * height), after.Count(value => value == clear));
        Assert.Equal(after.Length - (int)(width * height), after.Count(value => value == stale));
        harness.Shutdown();
    }

    [Fact]
    public void TiledD16Readback_ConvertsAndPreservesStencil()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint width = 3, height = 2, pitch = 4, layers = 2;
        const ulong slice = 0x10000;
        const ulong size = slice * layers;
        const ushort clear = 0x8000;
        const ushort stale = 0xbeef;
        var address = harness.MapBacked(0x60000, ReadWrite);
        var depthAddress = address + 0x20000;
        var stencilAddress = address + 0x40000;
        byte[] stencil = [0x10, 0x21, 0x32, 0x43, 0x54, 0x65, 0x76, 0x87, 0x98, 0xa9, 0xba, 0xcb, 0xdc, 0xed, 0xfe, 0x0f];
        harness.Write(depthAddress, Bytes(Enumerable.Repeat(stale, (int)(size / 2)).ToArray()));
        harness.Write(stencilAddress, stencil);
        var request = LinearRequest(depthAddress, size, Format.D32SfloatS8Uint, GuestPixelFormat.Bits16UNorm, GuestImageType.Color2D, new Extent3D(width, height, 1), layers, 2, 1);
        request = AsDepthTarget(request, Format.D32SfloatS8Uint);
        request.Description.Pitch = pitch;
        request.Description.TileMode = GuestTileMode.Depth;
        request.Description.Stencil = new GuestSpan(stencilAddress, 16);
        request.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = size, Pitch = pitch, Height = height };
        request.View = request.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var imageIdentifier = harness.Find(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(depthAddress, size, DepthFormatRule.EncodeD16AsD32(clear))));
        Assert.True(harness.Worker.Run(() => harness.Images.TryDownloadForTest(imageIdentifier)));
        harness.Finish();
        var after = harness.Read(depthAddress, (int)size).Chunk(2).Select(chunk => BitConverter.ToUInt16(chunk)).ToArray();
        var active = (int)(width * height * layers);
        Assert.Equal(active, after.Count(value => value == clear));
        Assert.Equal(after.Length - active, after.Count(value => value == stale));
        Assert.Equal(stencil, harness.Read(stencilAddress, 16));

        Assert.True(TileGeometry.TryGetBlockLayout(TileBlockKind.Depth64KB, 2, out var block));
        var tiles = new TileTransfer[layers];
        for (uint layer = 0; layer < layers; layer++)
        {
            tiles[layer] = new TileTransfer
            {
                Kind = block.Kind,
                BytesPerElement = block.BytesPerElement,
                LinearOffset = slice * layer,
                LinearSize = slice,
                TiledOffset = slice * layer,
                TiledSize = slice,
                Width = width,
                Height = height,
                Depth = 1,
                Pitch = pitch,
                SurfaceZ = layer,
            };
        }

        var linear = harness.Worker.Run(() =>
        {
            var input = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Upload, 0, GpuBuffer.AllFlags, size);
            input.Write(0, Bytes(after));
            var detiled = harness.Images.TilerForTest.Detile(input.Handle, 0, size, size, tiles);
            var bytes = harness.CopyFromDevice(detiled.Buffer, detiled.Offset, size);
            input.Dispose();
            return bytes;
        });
        for (uint layer = 0; layer < layers; layer++)
        {
            for (uint y = 0; y < height; y++)
            {
                for (uint x = 0; x < width; x++)
                {
                    var index = layer * (slice / 2) + y * pitch + x;
                    Assert.Equal(clear, BitConverter.ToUInt16(linear, (int)index * 2));
                }
            }
        }

        Assert.True(harness.Images.Contains(imageIdentifier));
        Assert.True(harness.Image(imageIdentifier).IsGpuModified);
        harness.Shutdown();
    }

    [Fact]
    public void DepthStencilPairs_CollectWithinTheDeletionBudget()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        const int pairs = 6;
        var depths = new ResourceSlotIdentifier[pairs];
        var stencils = new ResourceSlotIdentifier[pairs];
        var recency = new ResourceSlotIdentifier[pairs * 2];
        for (var index = 0; index < pairs; index++)
        {
            var depthAddress = address + 0x10000 + (ulong)index * 0x1000;
            var depth = LinearRequest(depthAddress, 4, Format.D32SfloatS8Uint, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
            depth = AsDepthTarget(depth, Format.D32SfloatS8Uint);
            depth.Description.Stencil = new GuestSpan(depthAddress + 0x800, 4);
            depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
            depths[index] = harness.Find(ref depth);
            var local = depth;
            var depthId = depths[index];
            harness.Worker.Run(() => harness.Images.AssociateStencilForTest(depthId, local.Description.Stencil));
            stencils[index] = harness.ProxyAt(depthAddress + 0x800, 4);
            Assert.True(depths[index].IsValid && stencils[index].IsValid);
            recency[index * 2] = depths[index];
            recency[index * 2 + 1] = stencils[index];
        }

        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(0, ulong.MaxValue, ulong.MaxValue, 81);
            harness.Images.ResetRecency(recency, 81);
            harness.Images.RunGarbageCollector();
        });
        for (var index = 0; index < pairs; index++)
        {
            var expectedLive = index == pairs - 1;
            Assert.Equal(expectedLive, harness.Images.Contains(depths[index]));
            Assert.Equal(expectedLive, harness.Images.Contains(stencils[index]));
        }

        harness.Shutdown();
    }

    [Theory]
    [InlineData(2047u)]
    [InlineData(2048u)]
    [InlineData(4096u)]
    public void Readback_HandlesNearCapacityAndOversizedImages(uint height)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        const uint width = 4096;
        var size = (ulong)width * height * 4;
        using var harness = new CacheHarness(_vulkan, backingBytes: size + 8UL * 1024 * 1024);
        var address = harness.MapBacked(size, ReadWrite);
        var request = LinearRequest(address, size, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm, GuestImageType.Color2D, new Extent3D(width, height, 1), 1, 4, 1);
        ulong[] samples = [0, size / 2, size - 4];
        var download = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Download);
        foreach (var clearValue in new[] { 0xa5a5a5a5u, 0x5a5a5a5au })
        {
            var imageIdentifier = harness.Find(ref request);
            Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, size, clearValue)));
            foreach (var offset in samples)
            {
                harness.Write(address + offset, Bytes(0u));
            }

            var tick = harness.Scheduler.CurrentTick;
            harness.Worker.Run(() =>
            {
                harness.Images.SetCollectionThresholds(0, 0, ulong.MaxValue, 81);
                harness.Images.ResetRecency(new[] { imageIdentifier }, 81);
                harness.Images.RunGarbageCollector();
            });
            Assert.False(harness.Images.Contains(imageIdentifier));
            Assert.Equal(tick, harness.Scheduler.CurrentTick);
            harness.Finish();
            foreach (var offset in samples)
            {
                Assert.Equal(clearValue, harness.ReadUInt32(address + offset));
            }

            Assert.Same(download, harness.Cache.GetUtilityBuffer(GpuBufferUsage.Download));
        }

        harness.Shutdown();
    }

    // A readback lands in guest memory when its tick completes. A guest store into those bytes after the
    // readback was queued is newer than the image's contents and keeps its page; the other pages land. The
    // store needs no notification: an evicted image no longer watches its pages.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CpuWriteDuringReadback_SurvivesTheLanding(bool evicted)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = Color32(address, 8192);
        var imageIdentifier = harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111u)));
        if (evicted)
        {
            harness.Worker.Run(() =>
            {
                harness.Images.SetCollectionThresholds(0, 0, ulong.MaxValue, 81);
                harness.Images.ResetRecency(new[] { imageIdentifier }, 81);
                harness.Images.RunGarbageCollector();
            });
            Assert.False(harness.Images.Contains(imageIdentifier));
        }
        else
        {
            Assert.True(harness.Worker.Run(() => harness.Images.TryDownloadForTest(imageIdentifier)));
        }

        var store = address + 0x5000;
        harness.Write(store, Bytes(0x44444444u, 0x45454545u));
        harness.Finish();

        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(0x44444444u, harness.ReadUInt32(store));
        Assert.Equal(0x45454545u, harness.ReadUInt32(store + 4));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address + 0x7ffc));
        harness.Shutdown();
    }

    // An older whole-image copy may be queued after a newer overlay, even in a later batch.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OverlappingReadbacksKeepTheNewestGpuWriter(bool innerFirst, bool separateBatches)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var outer = Color32(address, 8192);
        var inner = Color32(address + 0x2100, 64);
        var outerId = harness.Acquire(ref outer);
        var innerId = harness.Acquire(ref inner);
        Assert.NotEqual(outerId, innerId);
        harness.Worker.Run(() =>
        {
            Assert.True(harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111));
            harness.Scheduler.Finish();
            var older = harness.Scheduler.CurrentTick - 1;
            Assert.True(harness.Images.TryClearImageFromBuffer(address + 0x2100, 0x100, 0x22222222));
            harness.Scheduler.Wait(older);
            Assert.True(harness.Images.TryDownloadForTest(innerFirst ? innerId : outerId));
            if (separateBatches) harness.Scheduler.FinishMemoryAccess();
            Assert.True(harness.Images.TryDownloadForTest(innerFirst ? outerId : innerId));
        });
        harness.Finish();

        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address + 0x20fc));
        Assert.Equal(0x22222222u, harness.ReadUInt32(address + 0x2100));
        Assert.Equal(0x22222222u, harness.ReadUInt32(address + 0x21fc));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address + 0x2200));
        harness.Shutdown();
    }

    // A store the guest reports, through a write fault or a managed write, keeps its page over the readback even
    // when it leaves the bytes as they were, such as zeros over memory that was zero. The other pages land. The
    // first store unwatches the image, so a later one elsewhere goes unreported and the page comparison keeps it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReportedStoreDuringReadback_KeepsItsPageEvenWithUnchangedBytes(bool fault)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = Color32(address, 8192);
        var imageIdentifier = harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111u)));
        Assert.True(harness.Worker.Run(() => harness.Images.TryDownloadForTest(imageIdentifier)));

        var store = address + 0x5000;
        if (fault)
        {
            Assert.True(harness.WriteFault(store));
        }
        else
        {
            harness.Gpu.MarkCpuWrite(store, 8);
        }

        harness.Write(store, Bytes(0u, 0u));
        harness.Write(address + 0x6000, Bytes(0x66666666u));
        harness.Finish();

        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(0u, harness.ReadUInt32(store));
        Assert.Equal(0x66666666u, harness.ReadUInt32(address + 0x6000));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address + 0x7ffc));
        harness.Shutdown();
    }

    // Write faults report stores to the pending readbacks, so reporting one allocates nothing. The image was
    // evicted: it owns no pages, and the store goes no further than its readback.
    [Fact]
    public void StoreReportedToAnEvictedImagesReadback_AllocatesNothing()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = Color32(address, 8192);
        var imageIdentifier = harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111u)));
        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(0, 0, ulong.MaxValue, 81);
            harness.Images.ResetRecency(new[] { imageIdentifier }, 81);
            harness.Images.RunGarbageCollector();
        });
        Assert.False(harness.Images.Contains(imageIdentifier));

        var store = address + 0x5000;
        Assert.False(harness.ImageStore.MarkCpuWrite(store + 0x800, 8));
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        Assert.False(harness.ImageStore.MarkCpuWrite(store, 8));
        Assert.Equal(allocated, GC.GetAllocatedBytesForCurrentThread());
        harness.Write(store, Bytes(0u, 0u));
        harness.Finish();

        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(0u, harness.ReadUInt32(store));
        harness.Shutdown();
    }

    // The GPU thread writes a stream store into guest memory itself, past the write watches. It is a guest store all the
    // same: an evicted image's readback, still to land or landing now, must not replace it with the image's older bytes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreOverGpuBytes_IsKeptByAnEvictedImagesReadback(bool whileLanding)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = Color32(address, 8192);
        var imageIdentifier = harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111u)));

        var store = address + 0x5000;
        // The value the bytes already have, which a comparison of the page cannot tell from no store at all.
        var value = whileLanding ? 0x44444444u : 0u;
        bool Store() => harness.Worker.Run(() => harness.Cache.TryWriteOverGpuBytes(store, Bytes(value)));
        var storing = new TaskCompletionSource<Task<bool>>();
        var storedWhileLanding = false;
        if (whileLanding)
        {
            harness.Images.LandingDecidedForTest = () =>
            {
                var task = Task.Run(Store);
                storedWhileLanding = task.Wait(200);
                storing.SetResult(task);
            };
        }

        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(0, 0, ulong.MaxValue, 81);
            harness.Images.ResetRecency(new[] { imageIdentifier }, 81);
            harness.Images.RunGarbageCollector();
            harness.Images.LandingDecidedForTest = null;
        });
        Assert.False(harness.Images.Contains(imageIdentifier));

        if (whileLanding)
        {
            harness.Worker.Run(() => harness.Scheduler.Flush());
            Assert.True(await (await storing.Task.WaitAsync(TimeSpan.FromSeconds(20))).WaitAsync(TimeSpan.FromSeconds(20)));
        }
        else
        {
            Assert.True(Store());
        }

        harness.Finish();
        Assert.False(storedWhileLanding);
        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(value, harness.ReadUInt32(store));
        harness.Shutdown();
    }

    // A store reported while a readback is landing waits for the landing and lands after it, as it would after
    // the GPU's own write. It waits before it takes the image lock, so the cache stays usable meanwhile.
    [Fact]
    public async Task CpuWriteWhileReadbackLands_LandsAfterTheReadback()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = Color32(address, 8192);
        var imageIdentifier = harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111u)));

        var store = address + 0x5000;
        Task? storing = null;
        var storedWhileLanding = true;
        var cacheUsableWhileWaiting = false;
        harness.Images.LandingDecidedForTest = () =>
        {
            storing = Task.Run(() =>
            {
                harness.Gpu.MarkCpuWrite(store, 8);
                harness.Write(store, Bytes(0x44444444u, 0x45454545u));
            });
            storedWhileLanding = storing.Wait(200);
            cacheUsableWhileWaiting = Task.Run(() => harness.ImagesInRange(address, 0x8000)).Wait(5000);
        };
        Assert.True(harness.Worker.Run(() => harness.Images.TryDownloadForTest(imageIdentifier)));
        harness.Images.LandingDecidedForTest = null;
        harness.Finish();

        Assert.NotNull(storing);
        await storing!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(0x44444444u, harness.ReadUInt32(store));
        Assert.Equal(0x45454545u, harness.ReadUInt32(store + 4));
        Assert.False(storedWhileLanding);
        Assert.True(cacheUsableWhileWaiting);
        harness.Shutdown();
    }
}
