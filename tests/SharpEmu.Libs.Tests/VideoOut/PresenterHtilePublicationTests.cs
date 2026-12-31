// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

// The host keeps depth uncompressed and writes no HTile: a bind that writes depth marks its HTile stale, and a read of the words
// has them generated from the depth image (GuestImageCache.PublishStaleHtiles), as the DB leaves them.
[Collection(SchedulingStateCollection.Name)]
public sealed class PresenterHtilePublicationTests : IClassFixture<HeadlessVulkanFixture>
{
    private const uint Width = 64;
    private const uint Height = 16;
    private const ulong HtileBytes = 0x8000;
    private const uint Stale = 0xC0C0C0C0;

    private readonly HeadlessVulkan? _vulkan;

    public PresenterHtilePublicationTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    private static uint ExpectedWord(float minimum, float maximum, bool clear, float clearValue)
    {
        if (clear)
        {
            var clearQuantized = (uint)Math.Round(clearValue * 16383.0);
            return (clearQuantized << 18) | (clearQuantized << 4);
        }

        return ((uint)Math.Ceiling(maximum * 16383.0) << 18) | ((uint)Math.Floor(minimum * 16383.0) << 4) | 0xF;
    }

    // The depth surface at the start of the mapping holds the clear value everywhere but in two tiles: the tile at (3, 0) holds
    // 0.25 and 0.5, the tile at (1, 1) holds 0.75 only. The HTile sits 0x10000 into the mapping.
    private (ulong Depth, ulong Htile) Prepare(PresenterUnderTest presenter, out ImageRequest request, uint layers = 1)
    {
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var htile = address + 0x10000;
        var stale = new byte[HtileBytes];
        for (var offset = 0; offset < stale.Length; offset += 4)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(stale.AsSpan(offset), Stale);
        }

        Assert.True(harness.Memory.TryWrite(htile, stale));
        var depthBytes = new byte[Width * Height * 4];
        for (uint y = 0; y < Height; y++)
        {
            for (uint x = 0; x < Width; x++)
            {
                var value = 1f;
                if (x / 8 == 3 && y / 8 == 0)
                {
                    value = x == 24 && y == 0 ? 0.5f : 0.25f;
                }
                else if (x / 8 == 1 && y / 8 == 1)
                {
                    value = 0.75f;
                }

                BinaryPrimitives.WriteSingleLittleEndian(depthBytes.AsSpan((int)(y * Width + x) * 4), value);
            }
        }

        Assert.True(harness.Memory.TryWrite(address, depthBytes));
        request = AsDepthTarget(LinearRequest(address, (ulong)depthBytes.Length * layers, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(Width, Height, 1), layers, 4, 1), Format.D32Sfloat);
        request.Description.Metadata.Kind = MetadataKind.Htile;
        request.Description.Metadata.Range = new GuestSpan(htile, HtileBytes);
        request.Description.HtileClearMask = 0;
        return (address, htile);
    }

    private static DepthAttachmentState Bind(PresenterUnderTest presenter, ImageRequest depth, ulong address, ulong htile, bool writes)
    {
        var request = depth;
        var identifier = presenter.Harness.Images.FindImage(ref request);
        var resolution = new DepthTargetResolution(request, Format.D32Sfloat, Width, Height, 1, HasStencil: false, HasHtile: true,
            address, Width * Height * 4, 0, 0, htile, HtileBytes, DepthClearEnabled: false, StencilClearEnabled: false,
            DepthWriteDisabled: !writes, StencilWriteDisabled: true);
        var state = new DepthStencilState(false, 1f, true, writes, CompareOp.LessOrEqual, false, 0f, 1f, false, 0, false,
            StencilOperations.Default, default, StencilOperations.Default, default);
        return new DepthAttachmentState(new DepthTargetState(resolution, state), identifier);
    }

    private static uint Word(byte[] words, uint tileX, uint tileY) =>
        BinaryPrimitives.ReadUInt32LittleEndian(words.AsSpan((int)HtileAddressing.TileOffset(tileX, tileY, 0, Width, Height)));

    private byte[] ReadHtile(PresenterUnderTest presenter, ulong htile)
    {
        presenter.Harness.Finish();
        Assert.True(presenter.Harness.Cache.TrySynchronizeCpuRead(htile, HtileBytes));
        var words = new byte[HtileBytes];
        Assert.True(presenter.Harness.Memory.TryReadBacking(htile, words));
        return words;
    }

    // A read of the words publishes them: tiles still at the clear value say so (ZMask 0, the clear range), the tiles the draw
    // changed are expanded with the range of their depth. Tiles outside the extent keep the guest's bytes.
    [Fact]
    public void ARead_OfTheHtileOfAWrittenDepthTarget_PublishesWordsFromTheDepth()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        presenter.Run(() =>
        {
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            Assert.False(presenter.RenderHost.AcquireDepthAttachment(in attachment).MetadataClear);
            presenter.Harness.Images.PublishImagesUnderRawRead(htile, HtileBytes);
        });

        var words = ReadHtile(presenter, htile);
        Assert.Equal(ExpectedWord(0, 0, clear: true, 1f), Word(words, 0, 0));
        Assert.Equal(0xFFFFFFF0u, Word(words, 0, 0));
        Assert.Equal(ExpectedWord(0, 0, clear: true, 1f), Word(words, 7, 1));
        Assert.Equal(ExpectedWord(0.25f, 0.5f, clear: false, 1f), Word(words, 3, 0));
        Assert.Equal(ExpectedWord(0.75f, 0.75f, clear: false, 1f), Word(words, 1, 1));
        Assert.Equal(Stale, Word(words, 8, 0));
        presenter.Harness.Shutdown();
    }

    // A copy out of the words is a read of them, also one that lands behind another queue's label.
    [Theory]
    [InlineData(4u, false)]
    [InlineData((uint)HtileBytes, false)]
    [InlineData(4u, true)]
    [InlineData((uint)HtileBytes, true)]
    public void ACopy_OutOfTheHtileOfAWrittenDepthTarget_TakesWordsFromTheDepth(uint size, bool held)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var (address, htile) = Prepare(presenter, out var depth);
        var tile = HtileAddressing.TileOffset(3, 0, 0, Width, Height);
        var label = harness.MapBacked(0x20000, ReadWrite);
        var (source, target) = (htile + (size == 4 ? tile : 0), label + 0x10000);
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var graphics = presenter.GetField<CommandStreamQueue>("_commandStream").GetInterpreter(0);
        presenter.Run(() =>
        {
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            using var cutter = new ShortSliceTests.Cutter(presenter);
            cutter.BindToPresenter();
            try
            {
                cutter.AsProducer(() =>
                {
                    if (held)
                    {
                        Assert.True(host.TryDeferEndOfPipe(33, new(EndOfPipeWriteKind.Write32, 1, label, 7, WaitForGpu: true)));
                        Assert.True(host.TryReadDeferredLabel(0, label, 4, out _, out _));
                    }

                    graphics.TransferData(0, 3, 0, target, 3, 0, source, size, 0, 0, 0);
                });
                cutter.Run();
            }
            finally
            {
                presenter.SetField("_commandThread", null!);
                harness.Scheduler.Finish();
            }
        });

        Assert.True(harness.Cache.TrySynchronizeCpuRead(target, size));
        Assert.Equal(ExpectedWord(0.25f, 0.5f, clear: false, 1f), BitConverter.ToUInt32(harness.ReadBacking(target + (size == 4 ? 0 : tile), 4)));
        harness.Shutdown();
    }

    // Every buffer bind asks for stale words. While some are stale, a bind elsewhere must not wait for the cache's lock, and a
    // bind that touches the last word of the HTile still publishes. A registered HTile whose words are current asks for no lock
    // either, until the next writing bind makes them stale again.
    [Fact]
    public void AReadOfNoStaleWords_TakesNoLock_AndOneAtTheHtilesEndPublishes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        var (otherAddress, otherHtile) = Prepare(presenter, out var other);
        presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            var gate = (SpinReadWriteLock)typeof(GuestImageCache).GetField("_lock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(images)!;
            void ReadsWithoutTheLock(Action read)
            {
                var reader = new Thread(() => read());
                gate.EnterRead();
                reader.Start();
                var returned = reader.Join(TimeSpan.FromSeconds(5));
                gate.ExitRead();
                reader.Join();
                Assert.True(returned);
            }

            ReadsWithoutTheLock(() =>
            {
                images.PublishStaleHtiles(htile - 0x1000, 0x1000);
                images.PublishStaleHtiles(htile + HtileBytes, 0x1000);
            });

            Assert.True(images.HasStaleHtile(htile, HtileBytes));
            images.PublishStaleHtiles(htile + HtileBytes - 4, 4);
            Assert.False(images.HasStaleHtile(htile, HtileBytes));

            // The words of another HTile are stale meanwhile.
            var otherAttachment = Bind(presenter, other, otherAddress, otherHtile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in otherAttachment);
            Assert.True(images.HasStaleHtile(otherHtile, HtileBytes));
            Assert.True(images.OverlapsRegisteredHtile(htile, HtileBytes));
            ReadsWithoutTheLock(() => images.PublishStaleHtiles(htile, HtileBytes));

            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            Assert.True(images.HasStaleHtile(htile, HtileBytes));
            images.PublishStaleHtiles(htile, HtileBytes);
            Assert.False(images.HasStaleHtile(htile, HtileBytes));
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // The surface is found with its stencil plane before anything reads the words of the depth-only bind: they come from the
    // image that took over.
    [Fact]
    public void ARead_AfterItsDepthImageWasReplaced_PublishesWordsFromTheReplacement()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            var combined = depth;
            combined.Description.Stencil = new GuestSpan(address + 0x4000, Width * Height);
            combined.Description.PixelFormat = Format.D32SfloatS8Uint;
            combined.View = combined.View with { Format = Format.D32SfloatS8Uint, Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
            Assert.NotEqual(attachment.Image, images.FindImage(ref combined));
            images.PublishImagesUnderRawRead(htile, HtileBytes);
        });

        var words = ReadHtile(presenter, htile);
        Assert.Equal(ExpectedWord(0, 0, clear: true, 1f), Word(words, 0, 0));
        Assert.Equal(ExpectedWord(0.25f, 0.5f, clear: false, 1f), Word(words, 3, 0));
        presenter.Harness.Shutdown();
    }

    // Another host image takes over the memory and the contents of a depth, as when a title samples it as R32 or stores to it.
    private static ResourceSlotIdentifier MoveToColor(PresenterUnderTest presenter, ulong address, ResourceSlotIdentifier depth, Format format = Format.R32Sfloat)
    {
        var color = LinearRequest(address, Width * Height * 4, format, format == Format.R32Uint ? GuestPixelFormat.Bits32UInt : GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(Width, Height, 1), 1, 4, 1);
        color.Role = ImageRole.StorageImage;
        var moved = presenter.Harness.Images.FindImage(ref color, exactFormat: true);
        Assert.NotEqual(depth, moved);
        return moved;
    }

    // The words still lag behind the depth, whichever image holds it when they are read, also after it was bound as a depth target
    // again without a write: Ghost of Yotei's depth fix-up reads and rewrites the HTile while the depth is an R32 image, its sun
    // shadow passes build their tile lists from the result.
    [Theory]
    [InlineData(false, Format.R32Sfloat)]
    [InlineData(false, Format.R32Uint)]
    [InlineData(true, Format.R32Sfloat)]
    public void ARead_AfterTheWrittenDepthMovedToAColorImage_PublishesWordsFromTheDepth(bool boundAgain, Format format)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            var moved = MoveToColor(presenter, address, attachment.Image, format);
            Assert.True(images.OverlapsRegisteredHtile(htile, HtileBytes));
            if (boundAgain)
            {
                attachment = Bind(presenter, depth, address, htile, writes: false);
                Assert.NotEqual(moved, attachment.Image);
                Assert.False(presenter.RenderHost.AcquireDepthAttachment(in attachment).MetadataClear);
            }

            Assert.True(images.HasStaleHtile(htile, HtileBytes));
            images.PublishImagesUnderRawRead(htile, HtileBytes);
            Assert.False(images.HasStaleHtile(htile, HtileBytes));
        });

        var words = ReadHtile(presenter, htile);
        Assert.Equal(ExpectedWord(0, 0, clear: true, 1f), Word(words, 0, 0));
        Assert.Equal(ExpectedWord(0.25f, 0.5f, clear: false, 1f), Word(words, 3, 0));
        Assert.Equal(ExpectedWord(0.75f, 0.75f, clear: false, 1f), Word(words, 1, 1));
        Assert.Equal(Stale, Word(words, 8, 0));
        presenter.Harness.Shutdown();
    }

    // Words that hold stencil results cannot come from a color image of the depth: they wait for a depth image.
    [Fact]
    public void ARead_WhileAColorImageHoldsTheDepth_LeavesStencilWordsStale()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        depth.Description.PixelFormat = Format.D32SfloatS8Uint;
        depth.Description.Stencil = new GuestSpan(address + 0x8000, Width * Height);
        depth.View = depth.View with { Format = Format.D32SfloatS8Uint, Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        depth.Description.Metadata.StencilCompressed = true;
        presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            _ = MoveToColor(presenter, address, attachment.Image);
            images.PublishImagesUnderRawRead(htile, HtileBytes);
            Assert.True(images.HasStaleHtile(htile, HtileBytes));
            attachment = Bind(presenter, depth, address, htile, writes: false);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            images.PublishImagesUnderRawRead(htile, HtileBytes);
            Assert.False(images.HasStaleHtile(htile, HtileBytes));
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // The guest clears the HTile while a color image holds the depth: the next depth bind loads the clear.
    [Fact]
    public void AClear_OfTheHtileWhileAColorImageHoldsTheDepth_ReachesTheNextDepthBind()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            _ = MoveToColor(presenter, address, attachment.Image);
            Assert.True(images.ClearMetadata(htile));
            Assert.False(images.HasStaleHtile(htile, HtileBytes));
            attachment = Bind(presenter, depth, address, htile, writes: false);
            Assert.True(presenter.RenderHost.AcquireDepthAttachment(in attachment).MetadataClear);
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // A bind that loads the clear of its HTile gives the whole image the pass's clear value: the bytes written over the depth
    // since are not what the DB reads. A worker's join takes the value of the draw that it recorded.
    [Fact]
    public void ABindThatLoadsAnHtileClear_LeavesTheMemoryBehindItUnread()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        var image = presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            images.InvalidateMemoryFromGpu(address, Width * Height * 4);
            Assert.True(images.ClearMetadata(htile));

            var worker = WorkerHost(presenter, out var requests);
            _ = ((IRenderHost)worker).AcquireDepthAttachment(in attachment);
            var use = Assert.Single((List<ImageSliceUse>)requests.GetType().GetField("Images")!.GetValue(requests)!);
            Assert.Equal(1f, (float?)requests.GetType().GetMethod("DepthClearOf", PresenterUnderTest.InstanceMembers)!.Invoke(requests, [use]));

            Assert.True(presenter.RenderHost.AcquireDepthAttachment(in attachment).MetadataClear);
            return images.GetImage(attachment.Image);
        });
        Assert.All(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(presenter.Harness.ReadImageBytes(image, ImageAspectFlags.DepthBit)).ToArray(),
            texel => Assert.Equal(1f, texel));
        presenter.Harness.Shutdown();
    }

    // The record ends with the last image that held the depth: nothing at the address is HTile any more.
    [Fact]
    public void TheHtileOfAMovedDepth_IsForgottenWithTheImageThatHoldsIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            var moved = MoveToColor(presenter, address, attachment.Image);
            Assert.True(images.IsMetadata(htile));
            images.GetImage(moved).ClearGpuModified();
            images.DeleteImageForTest(moved);
            Assert.False(images.IsMetadata(htile));
            Assert.False(images.OverlapsRegisteredHtile(htile, HtileBytes));
            Assert.False(images.HasStaleHtile(htile, HtileBytes));
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // A depth made beside that color image shares the record. The color image goes first, and a clear of the words that no bind has
    // loaded yet still reaches the depth.
    [Fact]
    public void TheHtileOfAMovedDepth_StaysWithTheDepthMadeBesideTheColorImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            var moved = MoveToColor(presenter, address, attachment.Image);
            images.GetImage(moved).ClearGpuModified();
            attachment.Image = images.InsertImageForTest(depth.Description);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            Assert.True(images.ClearMetadata(htile));
            images.DeleteImageForTest(moved);
            Assert.True(images.IsMetadata(htile));
            Assert.True(presenter.RenderHost.AcquireDepthAttachment(in attachment).MetadataClear);
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // A bind that writes nothing leaves the words to the guest: no read generates any.
    [Fact]
    public void ARead_OfTheHtileOfADepthTargetBoundWithoutWrites_LeavesTheGuestsWords()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        presenter.Run(() =>
        {
            var attachment = Bind(presenter, depth, address, htile, writes: false);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            presenter.Harness.Images.PublishImagesUnderRawRead(htile, HtileBytes);
            Assert.False(presenter.Harness.Images.HasStaleHtile(htile, HtileBytes));
        });

        var words = ReadHtile(presenter, htile);
        Assert.Equal(Stale, Word(words, 3, 0));
        presenter.Harness.Shutdown();
    }

    // The staleness is the host's alone: a guest fill of the HTile after the writing bind (a metadata clear, or expanded words) is
    // what a read finds, and nothing is generated over it.
    [Theory]
    [InlineData(0xFFFFFFF0u)]
    [InlineData(0xFFFFFFFFu)]
    public void AGuestFill_OfTheHtileAfterAWritingBind_EndsItsStaleness(uint word)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        presenter.Run(() =>
        {
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            Assert.True(presenter.Harness.Images.HasStaleHtile(htile, HtileBytes));
            presenter.Harness.Cache.FillBuffer(htile, HtileBytes, word, isGds: false);
            Assert.False(presenter.Harness.Images.HasStaleHtile(htile, HtileBytes));
            presenter.Harness.Images.PublishImagesUnderRawRead(htile, HtileBytes);
        });

        var words = ReadHtile(presenter, htile);
        Assert.Equal(word, Word(words, 3, 0));
        Assert.Equal(word, Word(words, 1, 1));
        presenter.Harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AShorterBindKeepsUnreadHtileOfTheUpperLayer(bool cpuWrite)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var (address, htile) = Prepare(presenter, out var depth, layers: 2);
        depth.Description.Metadata.Range = new GuestSpan(htile, HtileBytes * 2);
        var id = harness.Acquire(ref depth);
        var upper = htile + HtileBytes;
        presenter.Run(() => harness.Images.MarkHtileStale(htile, 1, 1, id, HtileBytes, 2 * HtileBytes, 1f, 0));
        var smaller = AsDepthTarget(LinearRequest(address + 0x8000, 64, Format.D32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(4, 4, 1), 1, 4, 1), Format.D32Sfloat);
        smaller.Description.Metadata.Kind = MetadataKind.Htile;
        smaller.Description.Metadata.Range = new GuestSpan(htile, HtileBytes);
        harness.AcquireDepth(ref smaller, new DepthTargetUse(ImageAspectFlags.None, false));
        Assert.True(harness.Images.HasStaleHtile(upper, 4));
        if (cpuWrite)
        {
            presenter.Run(() => harness.Images.InvalidateMemory(upper, 4));
            Assert.False(harness.Images.HasStaleHtile(upper, 4));
            harness.Shutdown();
            return;
        }

        // A worker leaves the read to the render thread.
        Assert.True(harness.Images.OverlapsRegisteredHtile(upper, 4));
        presenter.Run(() => harness.Images.PublishImagesUnderRawRead(upper, 4));
        var word = Word(ReadHtile(presenter, upper), 0, 0);
        harness.Shutdown();
        Assert.Equal(ExpectedWord(0f, 0f, false, 1f), word);
    }

    // A title that changes its render size lays new images over the HTile of the surface before it, which the cache can still hold.
    // What the GPU writes there is newer than the words the host still owes the old surface: a read of other bytes of that HTile
    // must not put them over the image.
    [Theory]
    [InlineData(ImageRole.StorageImage, false)]
    [InlineData(ImageRole.StorageImage, true)]
    [InlineData(ImageRole.ColorTarget, false)]
    public void AnImageWritten_OverTheHtileOfAnOlderDepthTarget_KeepsItsContents(ImageRole role, bool parked)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var (address, htile) = Prepare(presenter, out var depth);
        // The words of the tiles from (4, 0) on start here.
        var over = new GuestSpan(htile + HtileAddressing.TileOffset(4, 0, 0, Width, Height), 0x400);
        var texture = LinearRequest(over.Address, over.Size, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(16, 16, 1), 1, 4, 1);
        var older = presenter.Run(() =>
        {
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            return attachment.Image;
        });
        if (parked)
        {
            // The first surface of the new size over the depth's own memory parks its image and leaves the HTile registered.
            GuestImageCacheTests.AgeBeyondTheRemovalWindow(harness, older);
            var newer = LinearRequest(address + 0x400, 0x400, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
                new Extent3D(16, 16, 1), 1, 4, 1);
            harness.Acquire(ref newer);
        }

        Assert.Equal(parked, harness.Image(older).Parked);
        Assert.True(harness.Images.HasStaleHtile(over.Address, over.Size));

        var written = role == ImageRole.StorageImage ? AsStorage(texture) : AsColorTarget(texture);
        var image = harness.Acquire(ref written);
        Assert.True(presenter.Run(() => harness.Images.TryClearImageFromBuffer(over.Address, over.Size, 0x12345678)));
        presenter.Run(() => harness.Images.PublishImagesUnderRawRead(htile + 0x4000, 0x100));

        Assert.Equal(image, harness.Acquire(ref texture));
        Assert.Equal(Bytes([.. Enumerable.Repeat(0x12345678u, 256)]), harness.ReadImageBytes(harness.Image(image)));
        Assert.False(harness.Images.HasStaleHtile(htile, HtileBytes));
        harness.Shutdown();
    }

    // A title that changes its render size lays a table over the HTile of the surface before it and clears the table: with a command, or
    // with a kernel whose fill the host does in its place. The clear is newer than the words the host still owes the old surface, so the
    // next kernel that binds the table finds the zeros.
    [Theory]
    [InlineData("command fill")]
    [InlineData("kernel fill")]
    [InlineData("kernel fill over GPU bytes")]
    [InlineData("command copy")]
    public void ATableClearedOverAStaleHtile_KeepsItsZeros(string clear)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var (address, htile) = Prepare(presenter, out var depth);
        var table = htile - 0x1000;
        const ulong size = HtileBytes + 0x2000;
        var zeros = harness.MapBacked(0x10000, ReadWrite);
        presenter.Run(() =>
        {
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            Assert.True(harness.Images.HasStaleHtile(table, size));
            if (clear == "command fill") harness.Cache.FillBuffer(table, size, 0, isGds: false);
            else if (clear == "command copy") harness.Cache.CopyBuffer(table, zeros, size, dstGds: false, srcGds: false);
            else
            {
                if (clear == "kernel fill over GPU bytes")
                {
                    // The table of the picture before, a little further on.
                    var (bound, offset) = harness.Cache.ObtainBuffer(table, 0x100, isWritten: true);
                    bound.Fill(offset, 0x100, 7);
                }

                // The host takes the fill, so the kernel does not run.
                Assert.True(presenter.RenderHost.TryFillDccMetadata(table, size, 0));
            }

            harness.Images.PublishImagesUnderRawWrite(table, size);
        });

        var words = ReadHtile(presenter, htile);
        Assert.Equal(0u, Word(words, 3, 0));
        Assert.Equal(0u, Word(words, 1, 1));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APartialImageWriteLeavesOtherHtileWordsReadable(bool cached)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var (address, htile) = Prepare(presenter, out var depth);
        var over = htile + HtileAddressing.TileOffset(4, 0, 0, Width, Height);
        var written = AsStorage(LinearRequest(over, 0x400, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(16, 16, 1), 1, 4, 1));
        if (cached) harness.Acquire(ref written);
        presenter.Run(() =>
        {
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
        });

        if (!cached) harness.Acquire(ref written);
        Assert.True(presenter.Run(() => harness.Images.TryClearImageFromBuffer(over, 0x400, 0x12345678)));
        var tile = HtileAddressing.TileOffset(3, 0, 0, Width, Height);
        Assert.True(htile + tile + 4 <= over);
        presenter.Run(() => harness.Images.PublishImagesUnderRawRead(htile + tile, 4));
        var word = Word(ReadHtile(presenter, htile), 3, 0);
        harness.Shutdown();
        Assert.Equal(ExpectedWord(0.25f, 0.5f, false, 1f), word);
    }

    // A worker never decides on the live stale state, which a read the render thread has yet to record may still clear: a read of
    // a registered HTile goes serial whether its words are stale or not.
    [Fact]
    public void AWorker_ReadingARegisteredHtile_GoesSerialStaleOrNot()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            Assert.False(images.WouldPublishImagesUnderWrite(htile, HtileBytes, wholeImages: false, exactImages: true));
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            Assert.True(images.HasStaleHtile(htile, HtileBytes));
            Assert.True(images.WouldPublishImagesUnderWrite(htile, HtileBytes, wholeImages: false, exactImages: true));
            images.PublishImagesUnderRawRead(htile, HtileBytes);
            Assert.False(images.HasStaleHtile(htile, HtileBytes));
            Assert.True(images.OverlapsRegisteredHtile(htile + HtileBytes - 4, 4));
            Assert.True(images.WouldPublishImagesUnderWrite(htile, HtileBytes, wholeImages: false, exactImages: true));
            Assert.False(images.OverlapsRegisteredHtile(address, 0x1000));
            Assert.False(images.OverlapsRegisteredHtile(htile + HtileBytes, 0x100));

            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            Assert.True(images.HasStaleHtile(htile, HtileBytes));
            presenter.Harness.Image(attachment.Image).ClearGpuModified();
            images.DeleteImageForTest(attachment.Image);
            Assert.False(images.HasStaleHtile(htile, HtileBytes));
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // A read on a worker thread that no guard covers goes serial on a registered HTile as well, instead of passing when nothing
    // looks stale.
    [Fact]
    public void AnUnguardedWorkerRead_OfARegisteredHtile_GoesSerial()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        presenter.Run(() =>
        {
            var attachment = Bind(presenter, depth, address, htile, writes: false);
            _ = presenter.RenderHost.AcquireDepthAttachment(in attachment);
            Assert.False(presenter.Harness.Images.HasStaleHtile(htile, HtileBytes));
            Exception? thrown = null;
            var thread = new Thread(() =>
            {
                SubmissionScheduler.MarkReadOnlyThread(operation => new SerialRequiredException(operation));
                thrown = Record.Exception(() => presenter.Harness.Images.PublishImagesUnderRawRead(htile, HtileBytes));
            });
            thread.Start();
            thread.Join();
            Assert.Equal("htile read", Assert.IsType<SerialRequiredException>(thrown).Message);
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    private static object WorkerHost(PresenterUnderTest presenter, out object requests)
    {
        var hostType = PresenterUnderTest.RecordingHostType;
        var host = RuntimeHelpers.GetUninitializedObject(hostType);
        var segmentType = typeof(VulkanVideoPresenter).GetNestedType("SliceSegment", BindingFlags.NonPublic)!;
        var segment = Activator.CreateInstance(segmentType)!;
        void Set(string name, object value) => hostType.GetField(name, PresenterUnderTest.InstanceMembers)!.SetValue(host, value);
        Set("_worker", true);
        Set("_imageCache", presenter.Harness.Images);
        Set("_bufferCache", presenter.Harness.Cache);
        Set("_segment", segment);
        var attachments = hostType.GetField("_attachments", PresenterUnderTest.InstanceMembers)!;
        Set("_attachments", Activator.CreateInstance(attachments.FieldType)!);
        requests = segmentType.GetField("Requests")!.GetValue(segment)!;
        return host;
    }

    private static List<VulkanVideoPresenter.SliceHtileMark> MarksOf(object requests) =>
        (List<VulkanVideoPresenter.SliceHtileMark>)requests.GetType().GetField("HtileMarks")!.GetValue(requests)!;

    private static void WorkerBind(object host, in DepthAttachmentState attachment)
    {
        // The acquisition may still send a view the worker cannot prepare to the render thread; the mark is made before that.
        try { _ = ((IRenderHost)host).AcquireDepthAttachment(in attachment); }
        catch (SerialRequiredException serial) { Assert.Equal("depth target acquire", serial.Message); }
    }

    // A worker's writing bind marks nothing at once, even when the slices already look stale: it records the mark, and the join
    // applies it in stream order. The slice is stale after the join and not before.
    [Fact]
    public void AWorkersWritingBind_RecordsAMark_TheJoinApplies()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            var registration = Bind(presenter, depth, address, htile, writes: false);
            _ = presenter.RenderHost.AcquireDepthAttachment(in registration);
            Assert.False(images.HasStaleHtile(htile, HtileBytes));

            var host = WorkerHost(presenter, out var requests);
            var attachment = Bind(presenter, depth, address, htile, writes: true);
            WorkerBind(host, in attachment);
            var marks = MarksOf(requests);
            var mark = Assert.Single(marks);
            Assert.Equal(htile, mark.Htile);
            Assert.Equal(0u, mark.FirstLayer);
            Assert.Equal(1u, mark.LayerCount);
            Assert.Equal(HtileBytes, mark.RangeSize);
            Assert.False(images.HasStaleHtile(htile, HtileBytes));

            presenter.Recording.GetType().GetMethod("ApplySliceHtileMarks", PresenterUnderTest.InstanceMembers)!.Invoke(presenter.Recording, [marks]);
            Assert.True(images.HasStaleHtile(htile, HtileBytes));
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // The render thread loads the stencil half of an HTile clear. A worker hands back a draw that uses stencil while one is pending,
    // and the join refuses its segment when one arrived after the worker recorded it.
    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public void AWorkersStencilBind_LeavesAPendingHtileStencilClearToTheRenderThread(uint layers)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth, layers);
        depth.Description.Stencil = new GuestSpan(address + 0x4000, Width * Height * layers);
        depth.Description.PixelFormat = Format.D32SfloatS8Uint;
        depth.Description.Metadata.StencilCompressed = true;
        depth.View = depth.View with { Format = Format.D32SfloatS8Uint, Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            DepthAttachmentState StencilBind(bool tested)
            {
                var attachment = Bind(presenter, depth, address, htile, writes: false);
                attachment.Target = attachment.Target with { State = attachment.Target.State with { StencilTestEnabled = tested } };
                return attachment;
            }

            void ClearStencil()
            {
                Assert.True(images.ClearMetadata(htile, 0x000000F0));
                for (uint i = 0; i < layers; i++) Assert.True(images.SetMetadataSlice(htile, i, false));
                if (layers > 1) Assert.True(images.ConsumeStencilClear(htile, 0, 1));
            }

            var bind = StencilBind(tested: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in bind);
            var untested = StencilBind(tested: false);
            foreach (var worker in new[] { untested, bind })
            {
                var host = WorkerHost(presenter, out var requests);
                _ = ((IRenderHost)host).AcquireDepthAttachment(in worker);
                _ = ((IRenderHost)host).AcquireDepthAttachment(in untested);
                Assert.True((bool)presenter.InvokeMethod("DepthClearsAppliable", requests)!);
                ClearStencil();
                Assert.Equal(!worker.Target.State.StencilTestEnabled, (bool)presenter.InvokeMethod("DepthClearsAppliable", requests)!);
                Assert.True(images.ConsumeStencilClear(htile, layers - 1, 1));
            }

            ClearStencil();
            var late = WorkerHost(presenter, out _);
            _ = ((IRenderHost)late).AcquireDepthAttachment(in untested);
            Assert.Equal("stencil clear", Assert.Throws<SerialRequiredException>(() => ((IRenderHost)late).AcquireDepthAttachment(in bind)).Message);
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // The join acquires a depth target for the first draw of a segment on it, and claims its stencil plane only when that draw uses
    // stencil. The first one that does behind draws that do not begins the next segment.
    [Fact]
    public void AWorkersFirstDrawWithStencil_BeginsASegmentThatClaimsThePlane()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        depth.Description.Stencil = new GuestSpan(address + 0x4000, Width * Height);
        depth.Description.PixelFormat = Format.D32SfloatS8Uint;
        depth.View = depth.View with { Format = Format.D32SfloatS8Uint, Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        presenter.Run(() =>
        {
            var plain = Bind(presenter, depth, address, htile, writes: false);
            var tested = plain;
            tested.Target = tested.Target with { State = tested.Target.State with { StencilTestEnabled = true } };
            _ = presenter.RenderHost.AcquireDepthAttachment(in tested);

            var host = WorkerHost(presenter, out _);
            _ = ((IRenderHost)host).AcquireDepthAttachment(in plain);
            var segment = host.GetType().GetField("_segment", PresenterUnderTest.InstanceMembers)!.GetValue(host)!;
            segment.GetType().GetField("Count")!.SetValue(segment, 1);
            var refused = Assert.Throws<SerialRequiredException>(() => ((IRenderHost)host).AcquireDepthAttachment(in tested));
            Assert.Equal(("stencil claim", true), (refused.Message, refused.BeginsSegment));

            var next = WorkerHost(presenter, out var requests);
            foreach (var draw in new[] { tested, plain, tested }) _ = ((IRenderHost)next).AcquireDepthAttachment(in draw);
            var use = Assert.Single((List<ImageSliceUse>)requests.GetType().GetField("Images")!.GetValue(requests)!);
            Assert.True(use.Depth is { UsesStencil: true });
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // A bind that only tests stencil leaves the write order of the plane alone, unless it loads a pending clear of the HTile, which writes the plane.
    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public void AStencilTest_WritesThePlaneOnlyWhenItLoadsAnHtileClear(uint layers)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth, layers);
        depth.Description.Stencil = new GuestSpan(address + 0x4000, Width * Height * layers);
        depth.Description.PixelFormat = Format.D32SfloatS8Uint;
        depth.Description.Metadata.StencilCompressed = true;
        depth.View = depth.View with { Format = Format.D32SfloatS8Uint, Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            long Order() => images.GetImage(presenter.Harness.ProxyAt(address + 0x4000, 1)).GpuWriteSequence;
            foreach (var writes in new[] { false, true })
            {
                var bind = Bind(presenter, depth, address, htile, writes);
                bind.Target = bind.Target with { State = bind.Target.State with { StencilTestEnabled = true } };
                _ = presenter.RenderHost.AcquireDepthAttachment(in bind);
                var before = Order();
                _ = presenter.RenderHost.AcquireDepthAttachment(in bind);
                Assert.Equal(before, Order());

                // Of two layers the second alone is cleared: the layers differ, so each is cleared in a pass of its own.
                Assert.True(images.ClearMetadata(htile, 0x000000F0));
                for (uint i = 0; i < layers; i++) Assert.True(images.SetMetadataSlice(htile, i, false));
                if (layers > 1) Assert.True(images.ConsumeStencilClear(htile, 0, 1));
                _ = presenter.RenderHost.AcquireDepthAttachment(in bind);
                Assert.True(Order() > before);
            }
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // A worker's draws share the first acquisition of a target. One that writes stencil behind one that only tests it adds a use that says so.
    [Fact]
    public void AWorkersStencilWrite_BehindATestIsAUseOfItsOwn()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        depth.Description.Stencil = new GuestSpan(address + 0x4000, Width * Height);
        depth.Description.PixelFormat = Format.D32SfloatS8Uint;
        depth.View = depth.View with { Format = Format.D32SfloatS8Uint, Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        presenter.Run(() =>
        {
            var tested = Bind(presenter, depth, address, htile, writes: false);
            tested.Target = tested.Target with
            {
                Target = tested.Target.Target with { Format = Format.D32SfloatS8Uint, HasStencil = true },
                State = tested.Target.State with { StencilTestEnabled = true },
            };
            var written = tested;
            written.Target = written.Target with { State = written.Target.State with { StencilClearEnabled = true } };
            _ = presenter.RenderHost.AcquireDepthAttachment(in tested);

            var host = WorkerHost(presenter, out var requests);
            foreach (var draw in new[] { tested, tested, written, tested, written }) _ = ((IRenderHost)host).AcquireDepthAttachment(in draw);
            var uses = (List<ImageSliceUse>)requests.GetType().GetField("Images")!.GetValue(requests)!;
            Assert.Equal([false, true], uses.Select(use => use.Depth!.Value.WritesStencil));
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // The bug: the slice looked stale to the worker because a read before it in the stream had not been recorded yet, so the
    // worker marked nothing, the read cleared the slice, and the joined geometry left it clear. The worker records its mark
    // whatever the live state says, and a bind that writes nothing records none.
    [Fact]
    public void AWorkersWritingBind_OfASliceThatLooksStale_StillRecordsItsMark()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var (address, htile) = Prepare(presenter, out var depth);
        presenter.Run(() =>
        {
            var images = presenter.Harness.Images;
            var first = Bind(presenter, depth, address, htile, writes: true);
            _ = presenter.RenderHost.AcquireDepthAttachment(in first);
            Assert.True(images.HasStaleHtile(htile, HtileBytes));

            var host = WorkerHost(presenter, out var requests);
            WorkerBind(host, Bind(presenter, depth, address, htile, writes: false));
            Assert.Empty(MarksOf(requests));
            WorkerBind(host, Bind(presenter, depth, address, htile, writes: true));
            Assert.Single(MarksOf(requests));

            // The read before it in the stream clears the slice; the join's mark makes it stale again.
            images.PublishImagesUnderRawRead(htile, HtileBytes);
            Assert.False(images.HasStaleHtile(htile, HtileBytes));
            presenter.Recording.GetType().GetMethod("ApplySliceHtileMarks", PresenterUnderTest.InstanceMembers)!
                .Invoke(presenter.Recording, [MarksOf(requests)]);
            Assert.True(images.HasStaleHtile(htile, HtileBytes));
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }
}
