// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Memory.HostViews;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// A streamed texture maps only the resident start of its tiled chain (the small levels; level 0 is
// last) and its descriptor starts at the first resident level. Its image holds only those levels.
public sealed partial class GuestImageCacheTests
{
    private const uint StreamedSize = 512;
    private const uint StreamedLevels = 10;

    private static readonly ShaderImageShape StreamedShape = new(false, false, false, false, TextureNumericClass.Float);

    [Fact]
    public void MappedBcChainAllocatesOnlyTheRequestedLevelsUntilMipZeroIsUsed()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        static ImageRequest Texture(ulong address, uint first) => ImageRequestBuilders.Texture(
            RegisterWords.Texture(address, GuestPixelFormat.Bc1UNorm, 1024, 1024, tile: GuestTileMode.Standard64KB,
                baseLevel: first, lastLevel: 10, maxMip: 10), StreamedShape).Request;
        var bytes = Texture(0x1_0000_0000, 0).Description.Data.Size;
        var address = harness.MapBacked(bytes, ReadWrite);
        var tail = Texture(address, 4);
        var tailRange = tail.Description.HeldGuestRange;
        var texels = new byte[tailRange.Size];
        Array.Fill(texels, (byte)0x3c);
        harness.Write(tailRange.Address, texels);
        var tailId = harness.Acquire(ref tail);
        var resident = harness.Image(tailId);
        var tailBytes = resident.Backing.AllocationSize;
        Assert.True(resident.Description.FirstLevel == 4, $"FirstLevel={resident.Description.FirstLevel} allocation_bytes={tailBytes}");
        Assert.Equal(texels[..8], harness.ReadImageBytes(resident)[..8]);

        var whole = Texture(address, 0);
        var wholeId = harness.Acquire(ref whole);
        Assert.NotEqual(tailId, wholeId);
        var fullBytes = harness.Image(wholeId).Backing.AllocationSize;
        Assert.True(tailBytes < fullBytes);
        var again = Texture(address, 4);
        Assert.True(harness.Images.TryFindImageForSlice(ref again, false, out var sliceId));
        Assert.Equal(wholeId, sliceId);
        Assert.Equal(4u, again.View.BaseLevel);
        again = Texture(address, 4);
        Assert.Equal(wholeId, harness.Acquire(ref again));
        Assert.Equal(4u, again.View.BaseLevel);
        Console.WriteLine($"BC1 image allocation: mip 4+ {tailBytes} bytes; mip 0+ {fullBytes} bytes.");
    }

    [Fact]
    public void AdjacentResidentMipTailsKeepTheirHeapViews()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        static ImageRequest Texture(ulong address) => ImageRequestBuilders.Texture(
            RegisterWords.Texture(address, GuestPixelFormat.Bc1UNorm, 1024, 1024, tile: GuestTileMode.Standard64KB,
                baseLevel: 4, lastLevel: 10, maxMip: 10), StreamedShape).Request;
        var stride = harness.Granularity;
        var chainBytes = Texture(0x1_0000_0000).Description.Data.Size;
        var address = harness.MapBackedPrefix(chainBytes + stride, 2 * stride);
        var first = Texture(address);
        var second = Texture(address + stride);
        Assert.True(first.Description.Data.Size > stride && first.Description.HeldGuestSize <= stride);
        var a = harness.Acquire(ref first);
        var firstImage = harness.Image(a);
        firstImage.HeapChanged = static _ => { };
        var b = harness.Acquire(ref second);
        var secondImage = harness.Image(b);
        secondImage.HeapChanged = static _ => { };
        var initial = firstImage.Backing.AllocationSize + secondImage.Backing.AllocationSize;
        var handles = new HashSet<ulong> { firstImage.Backing.Memory.Handle, secondImage.Backing.Memory.Handle };
        using var budget = DxgiLocalBudget.Open(harness.Vulkan.Vk, harness.Vulkan.Physical);
        var startingUsage = budget?.Read().Usage;
        long peakDelta = 0;
        var live = harness.Images.ImageCount;
        ulong added = 0;
        void Resolve(ulong location, ref CachedImage held)
        {
            var request = Texture(location);
            var next = harness.Image(harness.Acquire(ref request));
            handles.Add(next.Backing.Memory.Handle);
            if (startingUsage is { } start)
                peakDelta = Math.Max(peakDelta, (long)budget!.Read().Usage - (long)start);
            if (ReferenceEquals(next, held)) return;
            added += next.Backing.AllocationSize;
            held.HeapChanged = null;
            if (held.DeferredErase is { } erase)
            {
                held.DeferredErase = null;
                harness.Worker.Run(erase);
            }
            next.HeapChanged = static _ => { };
            held = next;
        }
        try
        {
            for (var i = 0; i < 29; i++)
            {
                Resolve(address, ref firstImage);
                Resolve(address + stride, ref secondImage);
            }
            var measurement = $"58 resolves, initial backing={initial}, replacement backing={added}, distinct memory handles={handles.Count}, " +
                $"DXGI starting usage={startingUsage}, peak local delta={peakDelta}.";
            Console.WriteLine(measurement);
            Assert.True(added == 0, measurement);
            Assert.Equal(2, handles.Count);
            Assert.Equal(live, harness.Images.ImageCount);
            Assert.Single(firstImage.Views);
            Assert.Single(secondImage.Views);
            Assert.Null(firstImage.DeferredErase);
            Assert.Null(secondImage.DeferredErase);
        }
        finally
        {
            firstImage.HeapChanged = secondImage.HeapChanged = null;
            harness.Worker.Run(() => { firstImage.DeferredErase?.Invoke(); secondImage.DeferredErase?.Invoke(); });
        }
    }

    private static ImageRequest StreamedTexture(ulong address, uint baseLevel) =>
        ImageRequestBuilders.Texture(
            RegisterWords.Texture(address, GuestPixelFormat.Bits8_8_8_8UNorm, StreamedSize, StreamedSize, tile: GuestTileMode.Standard64KB,
                baseLevel: baseLevel, lastLevel: StreamedLevels - 1, maxMip: StreamedLevels - 1),
            StreamedShape).Request;

    [Fact]
    public void ArrayMipTailOverlapIncludesTheLastGuestSlice()
    {
        var words = RegisterWords.Texture(0x1_0000_0000, GuestPixelFormat.Bc1UNorm, 1024, 1024, GuestImageType.Color2DArray,
            GuestTileMode.Standard64KB, baseLevel: 4, lastLevel: 10, maxMip: 10, layers: 2);
        var description = ImageRequestBuilders.Texture(words, StreamedShape with { Arrayed = true }).Request.Description;
        Assert.True(description.HeldGuestSize < description.Data.Size / 2);
        Assert.True(description.HeldGuestRange.End > description.Data.Address + description.Data.Size / 2);
    }

    // The image counts the memory of its resident levels only, not of the unmapped chain before them.
    [Fact]
    public void StreamedTexture_AccountsOnlyItsResidentLevels()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var layout = StreamedTexture(0x1_0000_0000, 1).Description;
        var resident = layout.MipLayout[0].Offset / harness.Granularity * harness.Granularity;
        var address = harness.MapBackedPrefix(layout.Data.Size, resident);

        var request = StreamedTexture(address, 1);
        var image = harness.Images.Owner(harness.Find(ref request))!;

        Assert.Equal(1u, image.Description.FirstLevel);
        // Less than the chain's level 0 alone, which is not mapped.
        Assert.True(image.AccountedSize < (ulong)StreamedSize * StreamedSize * 4 / 2);
        Assert.True(image.AccountedSize >= layout.MipLayout[1].Size);
    }

    // The levels a streamed texture does not hold lie in memory its neighbours own: writes there leave
    // it clean, while a write to its resident levels makes it dirty.
    [Fact]
    public void StreamedTexture_IgnoresWritesToTheLevelsItDoesNotHold()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var layout = StreamedTexture(0x1_0000_0000, 1).Description;
        var resident = layout.MipLayout[0].Offset / harness.Granularity * harness.Granularity;
        var address = harness.MapBackedPrefix(layout.Data.Size, resident);

        var request = StreamedTexture(address, 1);
        var image = harness.Images.Owner(harness.Find(ref request))!;
        var held = image.Description.HeldGuestRange;
        Assert.True(held.End < image.Description.Data.End);
        image.RefreshComplete();
        Assert.False(image.IsCpuDirty);

        image.InvalidateCpuWrite(image.Description.Data.End - 4, 4);
        Assert.False(image.IsCpuDirty);
        image.InvalidateCpuWrite(held.Address, 4);
        Assert.True(image.IsDefinitelyCpuDirty);
    }

    // Streamed textures packed one after another: each one's chain runs over its neighbours' resident
    // levels, but the levels they hold do not overlap, so looking up one leaves the other in place.
    [Fact]
    public void StreamedTexture_KeepsANeighbourOverTheLevelsItDoesNotHold()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var layout = StreamedTexture(0x1_0000_0000, 1).Description;
        var spacing = HostViewTestSupport.AlignUp(layout.HeldGuestRange.Size, harness.Granularity);
        Assert.True(spacing < layout.Data.Size);
        var address = harness.MapBackedPrefix(spacing + layout.Data.Size, 2 * spacing);

        var first = StreamedTexture(address, 1);
        var firstIdentifier = harness.Find(ref first);
        var second = StreamedTexture(address + spacing, 1);
        var secondIdentifier = harness.Find(ref second);

        Assert.NotEqual(firstIdentifier, secondIdentifier);
        Assert.True(harness.Images.Contains(firstIdentifier));
        var firstAgain = StreamedTexture(address, 1);
        Assert.Equal(firstIdentifier, harness.Find(ref firstAgain));
        Assert.True(harness.Images.Contains(secondIdentifier));
    }

    // When the whole chain is mapped (or another image holds it), the request for resident levels
    // is a view of the chain's image from the descriptor's base level, not a second image.
    [Fact]
    public void StreamedTexture_ViewsTheWholeChainWhenItIsMapped()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var size = StreamedTexture(0x1_0000_0000, 0).Description.Data.Size;
        var address = harness.MapBacked(size, ReadWrite);

        var whole = StreamedTexture(address, 0);
        var wholeIdentifier = harness.Find(ref whole);
        var streamed = StreamedTexture(address, 2);
        Assert.Equal(2u, streamed.Description.FirstLevel);
        var streamedIdentifier = harness.Find(ref streamed);

        Assert.Equal(wholeIdentifier, streamedIdentifier);
        Assert.Equal(0u, harness.Images.Owner(streamedIdentifier)!.Description.FirstLevel);
        Assert.Equal(2u, streamed.View.BaseLevel);
        Assert.Equal(StreamedLevels - 2, streamed.View.LevelCount);
    }

    // A texture whose resident image starts later than a new request is replaced by one holding
    // the requested levels; an earlier-starting one serves the later request through a view.
    [Fact]
    public void StreamedTexture_LoadingMoreLevelsReplacesTheImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var layout = StreamedTexture(0x1_0000_0000, 1).Description;
        var resident = layout.MipLayout[0].Offset / harness.Granularity * harness.Granularity;
        var address = harness.MapBackedPrefix(layout.Data.Size, resident);

        var coarse = StreamedTexture(address, 3);
        var coarseIdentifier = harness.Find(ref coarse);
        Assert.Equal(3u, harness.Images.Owner(coarseIdentifier)!.Description.FirstLevel);

        var finer = StreamedTexture(address, 1);
        var finerIdentifier = harness.Find(ref finer);
        Assert.NotEqual(coarseIdentifier, finerIdentifier);
        Assert.False(harness.Images.Contains(coarseIdentifier));
        Assert.Equal(1u, harness.Images.Owner(finerIdentifier)!.Description.FirstLevel);

        var coarseAgain = StreamedTexture(address, 3);
        Assert.Equal(finerIdentifier, harness.Find(ref coarseAgain));
        Assert.Equal(2u, coarseAgain.View.BaseLevel);
    }
}
