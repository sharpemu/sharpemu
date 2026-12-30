// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.VideoOut;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

public sealed partial class GuestBufferCacheTests
{
    private const int ImageBytes = 64 * 1024;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryWriteBacking")]
    private static extern bool WriteBacking(GuestBufferCache cache, ulong address, ReadOnlySpan<byte> bytes);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryWriteFillToBacking")]
    private static extern bool FillBacking(GuestBufferCache cache, ulong address, ulong size, uint value);

    [Theory]
    [InlineData("submit")]
    [InlineData("deferred")]
    [InlineData("stream")]
    [InlineData("gpu")]
    [InlineData("backing")]
    [InlineData("fill")]
    [InlineData("unmap")]
    [InlineData("ring")]
    public async Task ImageCopiesFinishBeforeTheNextWriterOrSubmission(string boundary)
    {
        if (!GatePrerequisites.Ready(_vulkan) || Environment.ProcessorCount == 1) return;
        FailingBacking backing = null!;
        using var harness = new CacheHarness(_vulkan, memory => backing = new(memory));
        var cache = harness.Cache;
        cache.ObservationGated = true;
        var address = harness.MapBacked(2 * ImageBytes, ReadWrite);
        var original = Pattern(ImageBytes, 13);
        var other = Pattern(ImageBytes, 37);
        harness.Write(address, original);
        harness.Write(address + ImageBytes, other);
        // Interleave a sweep with the two images in the deferred batch.
        var sweep = 0UL;
        (GpuBuffer Buffer, ulong Offset) swept = default;
        if (boundary == "deferred")
        {
            sweep = harness.MapBacked(ImageBytes, ReadWrite);
            swept = harness.Worker.Run(() => cache.ObtainBuffer(sweep, ImageBytes, isWritten: false));
            Assert.True(harness.Store.MarkCpuWrite(sweep, ImageBytes));
            harness.Write(sweep, original);
        }

        using var taken = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var entering = new ManualResetEventSlim();
        using var passed = new ManualResetEventSlim();
        if (VideoOutExports.LogFrameRate) ParallelGuestCopy.TakeImageReport();
        backing.Read = (at, bytes) =>
        {
            if (at == address && Thread.CurrentThread.Name?.StartsWith("SharpEmu staging copy", StringComparison.Ordinal) == true)
            {
                taken.Set();
                if (!release.Wait(10000)) return false;
            }
            return harness.Memory.TryReadBacking(at, bytes);
        };

        var first = harness.Worker.Run(() => cache.ObtainBufferForImage(address, ImageBytes));
        try
        {
            Assert.True(taken.Wait(1500));
            var work = Task.Run(() => harness.Worker.Run(() =>
            {
                if (sweep != 0) cache.PrepareBda([new(sweep, ImageBytes)]);
                var second = cache.ObtainBufferForImage(address + ImageBytes, ImageBytes);
                void Submitted()
                {
                    passed.Set();
                    Assert.True(first.Buffer.Mapped.Slice((int)first.Offset, ImageBytes).SequenceEqual(original));
                    Assert.True(second.Buffer.Mapped.Slice((int)second.Offset, ImageBytes).SequenceEqual(other));
                }
                harness.Scheduler.Submitting += Submitted;
                try
                {
                    entering.Set();
                    switch (boundary)
                    {
                        case "submit": harness.Scheduler.Finish(); break;
                        case "deferred":
                            harness.Scheduler.FlushDeferred(default);
                            harness.Scheduler.SubmitDeferred();
                            break;
                        case "stream": cache.NoteObservation(); break;
                        case "gpu": cache.WriteHostMemory(address, other); break;
                        case "backing": Assert.True(WriteBacking(cache, address, other)); break;
                        case "fill": Assert.True(FillBacking(cache, address, ImageBytes, 0)); break;
                        case "unmap": harness.Store.NoteUnmapped(address, ImageBytes); break;
                        case "ring": Assert.NotSame(first.Buffer, cache.GetUtilityBuffer(GpuBufferUsage.Upload)); break;
                        default: throw new ArgumentException(boundary);
                    }
                    if (boundary is "stream" or "unmap" or "ring") harness.Write(address, other);
                    passed.Set();
                    return second;
                }
                finally { harness.Scheduler.Submitting -= Submitted; }
            }));
            var recorded = entering.Wait(3000);
            var early = passed.Wait(100);
            release.Set();
            var second = await work;
            Assert.True(recorded, "The second image waited for the first.");
            Assert.False(early, boundary);
            if (VideoOutExports.LogFrameRate)
            {
                var cause = boundary switch { "submit" or "deferred" => "submission", "fill" => "backing", _ => boundary };
                var report = ParallelGuestCopy.TakeImageReport();
                Assert.Contains("started=2 bytes=131072 ", report);
                Assert.Matches($" {cause}=[12] ", report);
            }
            Assert.Equal(original, harness.ReadBack(first.Buffer, first.Offset, ImageBytes));
            Assert.Equal(other, harness.ReadBack(second.Buffer, second.Offset, ImageBytes));
            if (sweep != 0) Assert.Equal(original, harness.ReadBack(swept.Buffer!, swept.Offset, ImageBytes));
        }
        finally { release.Set(); }
        harness.Shutdown();
    }

    [Fact]
    public void SmallAndIncompleteImageSourcesStaySynchronous()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.ObservationGated = true;
        var address = harness.MapBacked(2 * ImageBytes, ReadWrite);
        var expected = Pattern(2 * ImageBytes, 63);
        harness.Write(address, expected);
        if (VideoOutExports.LogFrameRate) ParallelGuestCopy.TakeImageReport();
        harness.Worker.Run(() =>
        {
            var (small, start) = harness.Cache.ObtainBufferForImage(address, ImageBytes - 1);
            Assert.True(small.Mapped.Slice((int)start, ImageBytes - 1).SequenceEqual(expected.AsSpan(0, ImageBytes - 1)));
            var (partial, offset) = harness.Cache.ObtainBufferForImage(address, 2 * ImageBytes, [new(ImageBytes, ImageBytes)]);
            expected.AsSpan(ImageBytes).Clear();
            Assert.True(partial.Mapped.Slice((int)offset, 2 * ImageBytes).SequenceEqual(expected));
            if (Environment.GetEnvironmentVariable("SHARPEMU_DIAG_IMAGE_COPY") == "0")
            {
                var (whole, at) = harness.Cache.ObtainBufferForImage(address, ImageBytes);
                Assert.True(whole.Mapped.Slice((int)at, ImageBytes).SequenceEqual(expected.AsSpan(0, ImageBytes)));
            }
        });
        if (VideoOutExports.LogFrameRate) Assert.Contains("started=0 bytes=0 ", ParallelGuestCopy.TakeImageReport());
        harness.Shutdown();
    }

    [Fact]
    public void GuestStoreDuringImageCopySurvivesCompletionAndRefreshesTheTexture()
    {
        if (!GatePrerequisites.Ready(_vulkan) || Environment.ProcessorCount == 1) return;
        FailingBacking backing = null!;
        using var harness = new CacheHarness(_vulkan, memory => backing = new(memory));
        harness.Cache.ObservationGated = true;
        var address = harness.MapBacked(ImageBytes, ReadWrite);
        var request = LinearRequest(address, ImageBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(128, 128, 1), 1, 4, 1);
        var before = Pattern(ImageBytes, 11);
        var after = Pattern(ImageBytes, 58);
        harness.Write(address, before);
        using var copied = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        backing.Read = (at, bytes) =>
        {
            if (!harness.Memory.TryReadBacking(at, bytes)) return false;
            if (Thread.CurrentThread.Name?.StartsWith("SharpEmu staging copy", StringComparison.Ordinal) != true) return true;
            copied.Set();
            return release.Wait(10000);
        };

        var image = harness.Image(harness.Acquire(ref request));
        try
        {
            Assert.True(copied.Wait(1500));
            Assert.True(image.IsWatched);
            Assert.False(image.IsCpuDirty);
            Assert.True(harness.WriteFault(address));
            harness.Write(address, after);
            Assert.True(image.IsCpuDirty);
        }
        finally { release.Set(); }
        Assert.Equal(before, harness.ReadImageBytes(image));
        Assert.True(image.IsCpuDirty);
        Assert.Same(image, harness.Image(harness.Acquire(ref request)));
        Assert.Equal(after, harness.ReadImageBytes(image));
        harness.Shutdown();
    }

    [Fact]
    public void FailedImagePieceIsReadAgainAtSubmission()
    {
        if (!GatePrerequisites.Ready(_vulkan) || Environment.ProcessorCount == 1) return;
        FailingBacking backing = null!;
        using var harness = new CacheHarness(_vulkan, memory => backing = new(memory));
        harness.Cache.ObservationGated = true;
        var address = harness.MapBacked(2 * ImageBytes, ReadWrite);
        var expected = Pattern(2 * ImageBytes, 44);
        harness.Write(address, expected);
        using var failed = new ManualResetEventSlim();
        var reads = 0;
        backing.Read = (at, bytes) =>
        {
            Interlocked.Increment(ref reads);
            if (at == address && Thread.CurrentThread.Name?.StartsWith("SharpEmu staging copy", StringComparison.Ordinal) == true)
            {
                failed.Set();
                return false;
            }
            return harness.Memory.TryReadBacking(at, bytes);
        };
        var source = harness.Worker.Run(() => harness.Cache.ObtainBufferForImage(address, 2 * ImageBytes));
        Assert.True(failed.Wait(1500));
        Assert.Equal(expected, harness.ReadBack(source.Buffer, source.Offset, 2 * ImageBytes));
        Assert.Equal(3, reads);
        harness.Shutdown();
    }
}
