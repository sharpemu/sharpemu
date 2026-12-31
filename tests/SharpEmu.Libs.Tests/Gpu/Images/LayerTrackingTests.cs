// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Kernel;
using SharpEmu.Libs.Tests.Memory.HostViews;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class LayerTrackingTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    public enum ArrayKind
    {
        Color,
        BlockChain,
        DepthTexture,
        DepthTarget,
    }

    private const uint Quarter = 0x3E800000;
    private const uint Half = 0x3F000000;
    private const uint ThreeQuarters = 0x3F400000;
    private const uint Eighth = 0x3E000000;
    private const uint Rendered = 0x3F600000;
    private const ulong LayerBytes = 4UL << 20;

    private readonly HeadlessVulkan? _vulkan = fixture.Vulkan;

    private static ImageRequest Request(ArrayKind kind, ulong address)
    {
        if (kind == ArrayKind.BlockChain)
        {
            return ImageRequestBuilders.Texture(
                RegisterWords.Texture(address, GuestPixelFormat.Bc3UNorm, 1024, 1024, GuestImageType.Color2DArray, GuestTileMode.Standard64KB,
                    lastLevel: 10, maxMip: 10, layers: 12),
                new ShaderImageShape(false, true, false, false, TextureNumericClass.Float)).Request;
        }

        var depth = kind != ArrayKind.Color;
        var request = LinearRequest(address, 4 * LayerBytes, depth ? Format.D32Sfloat : Format.R32Uint,
            depth ? GuestPixelFormat.Bits32Float : GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(1024, 1024, 1), 4, 4, 1);
        request.Description.TileMode = depth ? GuestTileMode.Depth : GuestTileMode.RenderTarget;
        if (depth)
        {
            request.View = request.View with { Aspect = ImageAspectFlags.DepthBit };
        }

        return kind == ArrayKind.DepthTarget ? AsDepthTarget(request, Format.D32Sfloat) : request;
    }

    private static byte[] Filled(uint value, ulong size)
    {
        var bytes = new byte[size];
        MemoryMarshal.Cast<byte, uint>(bytes.AsSpan()).Fill(value);
        return bytes;
    }

    private static byte[] RandomUnitFloats(System.Random random, ulong size)
    {
        var bytes = new byte[size];
        foreach (ref var value in MemoryMarshal.Cast<byte, float>(bytes.AsSpan()))
        {
            value = random.NextSingle();
        }

        return bytes;
    }

    private static byte[] ReadLevels(CacheHarness harness, CachedImage image) => harness.Worker.Run(() =>
    {
        var block = image.Description.IsBlock ? 4u : 1u;
        var copies = new List<BufferImageCopy>();
        ulong size = 0;
        for (var level = 0u; level < image.Backing.MipLevels; level++)
        {
            var width = Math.Max(1u, image.Backing.Extent.Width >> (int)level);
            var height = Math.Max(1u, image.Backing.Extent.Height >> (int)level);
            for (var layer = 0u; layer < image.Backing.Layers; layer++)
            {
                copies.Add(new BufferImageCopy
                {
                    BufferOffset = size,
                    ImageSubresource = new ImageSubresourceLayers(image.Description.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit, level, layer, 1),
                    ImageExtent = new Extent3D(width, height, 1),
                });
                size += (ulong)((width + block - 1) / block) * ((height + block - 1) / block) * image.Description.BytesPerBlock;
            }
        }

        using var download = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, size);
        image.DownloadToBuffer(CollectionsMarshal.AsSpan(copies), download.Handle, 0, size);
        harness.Scheduler.Finish();
        download.Invalidate(0, size);
        return download.Mapped[..(int)size].ToArray();
    });

    private static void AssertLayers(CacheHarness harness, CachedImage image, params uint[] expected)
    {
        var bytes = ReadLevels(harness, image);
        for (var layer = 0; layer < expected.Length; layer++)
        {
            var texels = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(layer * (int)LayerBytes, (int)LayerBytes));
            var other = texels.IndexOfAnyExcept(expected[layer]);
            Assert.True(other < 0, $"layer={layer} texel={other} expected=0x{expected[layer]:X8} actual=0x{(other < 0 ? 0 : texels[other]):X8}");
        }
    }

    private static unsafe void RenderLayers(CacheHarness harness, ResourceSlotIdentifier identifier, params uint[] layers)
    {
        var image = harness.Image(identifier);
        harness.Worker.Run(() =>
        {
            harness.Scheduler.EndRendering();
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            foreach (var layer in layers)
            {
                if (image.Description.IsDepth)
                {
                    var depth = new ClearDepthStencilValue(BitConverter.UInt32BitsToSingle(Rendered), 0);
                    var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, layer, 1);
                    harness.Vulkan.Vk.CmdClearDepthStencilImage(command, image.Backing.Handle, ImageLayout.General, &depth, 1, &range);
                }
                else
                {
                    var color = new ClearColorValue { Uint32_0 = Rendered };
                    var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, layer, 1);
                    harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &color, 1, &range);
                }
            }
        });
        harness.MarkGpuWritten(identifier);
    }

    [Theory]
    [InlineData(ArrayKind.Color)]
    [InlineData(ArrayKind.DepthTexture)]
    [InlineData(ArrayKind.DepthTarget)]
    public void GuestWrite_RefreshesOnlyItsLayer(ArrayKind kind)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * LayerBytes, ReadWrite);
        uint[] stored = [Quarter, Half, ThreeQuarters, Eighth];
        for (var layer = 0; layer < stored.Length; layer++)
        {
            harness.Write(address + (ulong)layer * LayerBytes, Filled(stored[layer], LayerBytes));
        }

        var request = Request(kind, address);
        var identifier = harness.Acquire(ref request);
        var image = harness.Image(identifier);
        AssertLayers(harness, image, stored);
        RenderLayers(harness, identifier, 0, 1, 2, 3);
        AssertLayers(harness, image, Rendered, Rendered, Rendered, Rendered);

        var written = address + 2 * LayerBytes;
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(written + 0x5000));
        Assert.True(harness.WriteFault(written + 0x5000));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(written));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(written + LayerBytes - 0x1000));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(written - 0x1000));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(written + LayerBytes));
        Assert.True(image.IsCpuDirty);
        harness.Write(written, Filled(Half, LayerBytes));

        request = Request(kind, address);
        Assert.Equal(identifier, harness.Acquire(ref request));
        Assert.False(image.IsCpuDirty);
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(written + 0x5000));
        AssertLayers(harness, image, Rendered, Rendered, Half, Rendered);
        harness.Shutdown();
    }

    [Fact]
    public void AnArrayOf4KTargetsIsTrackedByLayer()
    {
        const ulong layer = 0x1FE0000;
        var request = LinearRequest(0x1_0000_0000, 10 * layer, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(3840, 2160, 1), 10, 4, 1);
        request.Description.TileMode = GuestTileMode.RenderTarget;
        Assert.True(CachedImage.HoldsSeparateLayers(request.Description));
    }

    [Fact]
    public void GuestWriteBeforeTheFirstUpload_StillUploadsEveryLayer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * LayerBytes, ReadWrite);
        harness.Write(address, Filled(Quarter, 4 * LayerBytes));
        var request = Request(ArrayKind.Color, address);
        var identifier = harness.Find(ref request);
        harness.Worker.Run(() => harness.Images.InvalidateMemory(address + LayerBytes, 0x1000));
        harness.Acquire(ref request);
        AssertLayers(harness, harness.Image(identifier), Quarter, Quarter, Quarter, Quarter);
        harness.Shutdown();
    }

    [Fact]
    public void PartialUnmapOutsideASparseAperture_DropsTheArray()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * LayerBytes, ReadWrite);
        var request = Request(ArrayKind.Color, address);
        var image = harness.Image(harness.Acquire(ref request));
        harness.Gpu.Unregister(address + LayerBytes, LayerBytes);
        harness.Worker.Run(static () => { });
        Assert.False(image.Registered);
        harness.Shutdown();
    }

    [Theory]
    [InlineData(ArrayKind.Color)]
    [InlineData(ArrayKind.DepthTexture)]
    [InlineData(ArrayKind.DepthTarget)]
    public void SparseArray_KeepsTheOtherLayersWhenOneIsReplaced(ArrayKind kind)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var sparse = new SparseRange(_vulkan, 4 * LayerBytes);
        var harness = sparse.Harness;
        sparse.Map(0, Filled(Quarter, LayerBytes));
        sparse.Map(LayerBytes, Filled(Half, LayerBytes));
        sparse.Map(3 * LayerBytes, Filled(ThreeQuarters, LayerBytes));
        var request = Request(kind, sparse.Address);
        var identifier = harness.Acquire(ref request);
        var image = harness.Image(identifier);
        AssertLayers(harness, image, Quarter, Half, 0, ThreeQuarters);
        RenderLayers(harness, identifier, 0, 3);

        sparse.Unmap(LayerBytes, LayerBytes);
        Assert.True(image.Registered);
        request = Request(kind, sparse.Address);
        Assert.Equal(identifier, harness.Acquire(ref request));
        AssertLayers(harness, image, Rendered, 0, 0, Rendered);

        sparse.Map(LayerBytes, Filled(Eighth, LayerBytes));
        request = Request(kind, sparse.Address);
        Assert.Equal(identifier, harness.Acquire(ref request));
        AssertLayers(harness, image, Rendered, Eighth, 0, Rendered);

        sparse.Unmap(0, 2 * LayerBytes);
        Assert.True(image.Registered);
        sparse.Unmap(3 * LayerBytes, LayerBytes);
        Assert.False(image.Registered);
        harness.Shutdown();
    }

    [Theory]
    [InlineData(ArrayKind.Color)]
    [InlineData(ArrayKind.BlockChain)]
    [InlineData(ArrayKind.DepthTexture)]
    [InlineData(ArrayKind.DepthTarget)]
    public void SparseArray_MatchesAFullUploadAfterEveryChange(ArrayKind kind)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var description = Request(kind, 0x1_0000_0000).Description;
        var layerBytes = description.Data.Size / description.Resources.Layers;
        var last = (description.Resources.Layers - 1) * layerBytes;
        var random = new System.Random(7);
        using var sparse = new SparseRange(_vulkan, description.Data.Size);
        var harness = sparse.Harness;
        sparse.Map(0, RandomUnitFloats(random, layerBytes));
        sparse.Map(last, RandomUnitFloats(random, layerBytes));
        var request = Request(kind, sparse.Address);
        var identifier = harness.Acquire(ref request);
        var image = harness.Image(identifier);
        Assert.True(image.TracksLayers);
        AssertMatchesFullUpload();

        var split = layerBytes / 2 & ~0xFFFFUL;
        sparse.Map(layerBytes + split, RandomUnitFloats(random, layerBytes));
        AssertMatchesFullUpload();

        Assert.True(harness.WriteFault(sparse.Address + split));
        harness.Write(sparse.Address + split + 0x800, RandomUnitFloats(random, 0x400));
        AssertMatchesFullUpload();

        sparse.Unmap(last, layerBytes);
        sparse.Unmap(split, layerBytes);
        AssertMatchesFullUpload();

        sparse.Map(split, RandomUnitFloats(random, layerBytes));
        AssertMatchesFullUpload();
        harness.Shutdown();

        void AssertMatchesFullUpload()
        {
            request = Request(kind, sparse.Address);
            Assert.Equal(identifier, harness.Acquire(ref request));
            var dense = Request(kind, sparse.MapDenseCopy());
            var expected = ReadLevels(harness, harness.Image(harness.Acquire(ref dense)));
            Assert.Contains(expected, static value => value != 0);
            Assert.Equal(-1, FirstDifference(expected, ReadLevels(harness, image)));
        }
    }

    // A sparse read holds the kernel's mapping lock and splits a large range itself: cut into pieces for the copying threads, every
    // piece would wait for that lock and none would be split.
    [Fact]
    public void ALargeSparseImageSourceIsReadWhole()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var sparse = new SparseRange(_vulkan, 4 * LayerBytes);
        var harness = sparse.Harness;
        var expected = new byte[4 * LayerBytes];
        Filled(Quarter, LayerBytes).CopyTo(expected, 0);
        Filled(Half, LayerBytes).CopyTo(expected, (int)(2 * LayerBytes));
        sparse.Map(0, Filled(Quarter, LayerBytes));
        sparse.Map(2 * LayerBytes, Filled(Half, LayerBytes));
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var copy = typeof(GuestBufferCache).GetField("_sweepCopy", hidden)!.GetValue(harness.Cache)!;
        var jobs = copy.GetType().GetField("_jobs", hidden)!;
        var before = jobs.GetValue(copy);

        var source = harness.Worker.Run(() => harness.Cache.ObtainBufferForImage(sparse.Address, 4 * LayerBytes));

        Assert.Equal(before, jobs.GetValue(copy));
        Assert.Equal(-1, FirstDifference(expected, harness.ReadBack(source.Buffer, source.Offset, 4 * LayerBytes)));
        harness.Shutdown();
    }

    private static int FirstDifference(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        var common = expected.CommonPrefixLength(actual);
        return common == expected.Length && common == actual.Length ? -1 : common;
    }

    private sealed class SparseRange : IDisposable
    {
        private const ulong PoolBytes = 112UL << 20;

        private readonly BackedKernelMemory _kernel = new();
        private readonly ulong _size;
        private ulong _pool;
        private ulong _dense;

        public SparseRange(HeadlessVulkan vulkan, ulong size)
        {
            _size = size;
            Harness = new CacheHarness(vulkan, memory: _kernel.Memory);
            _kernel.Allocate(0, PoolBytes);
            Address = HostViewTestSupport.ProbeGuestAddress(_kernel.Host, size);
            _kernel.Reserve(size, Address);
            SetAperture(size);
            GuestGpuMemoryHook.Attach(Harness.Gpu);
        }

        public CacheHarness Harness { get; }

        public ulong Address { get; }

        public void Map(ulong offset, byte[] contents)
        {
            Assert.Equal(Address + offset, _kernel.Map(TakePool((ulong)contents.Length), (ulong)contents.Length, Address + offset));
            Harness.Worker.Run(static () => { });
            Harness.Write(Address + offset, contents);
        }

        public void Unmap(ulong offset, ulong size)
        {
            Assert.Equal(Address + offset, _kernel.Reserve(size, Address + offset));
            Harness.Worker.Run(static () => { });
        }

        public ulong MapDenseCopy()
        {
            var bytes = new byte[_size];
            Assert.True(KernelMemoryCompatExports.TryReadPrtBacking(_kernel.Memory, Address, bytes));
            if (_dense == 0)
            {
                _dense = _kernel.Map(TakePool(_size), _size);
                Harness.Worker.Run(static () => { });
            }
            else
            {
                Harness.Worker.Run(() => ((IGuestImageStore)Harness.Images).Unregister(_dense, _size));
            }

            Harness.Write(_dense, bytes);
            return _dense;
        }

        public void Dispose()
        {
            GuestGpuMemoryHook.Attach(null);
            SetAperture(0);
            Harness.Dispose();
            _kernel.Dispose();
        }

        private ulong TakePool(ulong size)
        {
            var offset = _pool;
            _pool += (size + 0xFFFF) & ~0xFFFFUL;
            Assert.True(_pool <= PoolBytes);
            return offset;
        }

        private void SetAperture(ulong size)
        {
            _kernel.Context[CpuRegister.Rdi] = 0;
            _kernel.Context[CpuRegister.Rsi] = Address;
            _kernel.Context[CpuRegister.Rdx] = size;
            Assert.Equal(0, KernelRuntimeCompatExports.KernelSetPrtAperture(_kernel.Context));
        }
    }
}
