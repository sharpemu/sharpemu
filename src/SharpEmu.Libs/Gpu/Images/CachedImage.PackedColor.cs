// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later


using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

internal sealed record PackedColorBinding(CachedImage Title, CachedImage Proxy, PackedColorTarget Encoding,
    ImageView Attachment, ImageView PackedStorage, ImageView ProxyStorage, SubresourceRange Range, uint FirstSlice)
{
    internal SpirvImageDim Dimension => Title.Backing.ImageType switch
    {
        ImageType.Type1D => SpirvImageDim.Dim1D,
        ImageType.Type3D => SpirvImageDim.Dim3D,
        _ => SpirvImageDim.Dim2D,
    };
}

public sealed unsafe partial class CachedImage
{
    internal ulong ColorProxyBytes { get; private set; }
    internal PackedColorBinding? SyncedColor;
    internal Extent3D SyncedColorExtent;
    private Dictionary<Format, CachedImage>? _colorProxies;
    private Dictionary<ImageViewDescription, PackedColorBinding>? _packedBindings;

    internal PackedColorBinding PackedAttachment(ImageViewDescription view, PackedColorTarget encoding)
    {
        view = ClampToHostLevels(view, Backing.MipLevels, Description.Resources.Levels) with { LevelCount = 1 };
        _packedBindings ??= new();
        if (_packedBindings.TryGetValue(view, out var cached)) return cached;

        _colorProxies ??= new();
        if (!_colorProxies.TryGetValue(encoding.AttachmentFormat, out var proxy))
        {
            var desc = ImageDescription.Create();
            desc.Type = Description.Type;
            desc.Extent = Backing.Extent;
            desc.Resources = new(Backing.MipLevels, Backing.Layers);
            desc.Samples = Backing.Samples;
            desc.Pitch = Backing.Extent.Width;
            desc.PixelFormat = encoding.AttachmentFormat;
            desc.GuestFormat = encoding.Layout.SharedExponent ? GuestPixelFormat.Bits16_16_16_16Float :
                encoding.Srgb ? GuestPixelFormat.Bits8_8_8_8Srgb : GuestPixelFormat.Bits8_8_8_8UNorm;
            desc.BytesPerBlock = ViewFormatRules.BlockBytes(desc.PixelFormat);
            proxy = new CachedImage(_device, _scheduler, _guestBacking, desc, multisampleStorage: true);
            proxy.Uses.RenderTarget = true;
            proxy.TouchResidency();
            _colorProxies.Add(desc.PixelFormat, proxy);
            ColorProxyBytes += proxy.Backing.AllocationSize;
        }

        var volume = Description.IsVolume;
        var storage = view with
        {
            Type = Backing.ImageType switch
            {
                ImageType.Type1D => ImageViewType.Type1DArray,
                ImageType.Type3D => ImageViewType.Type3D,
                _ => ImageViewType.Type2DArray,
            },
            Format = ViewFormatRules.PackedStorageFormat(view.Format),
            BaseLayer = volume ? 0 : view.BaseLayer,
            LayerCount = volume ? 1 : view.LayerCount,
            Usage = ImageUsageFlags.StorageBit, Mapping = default, MinLod = 0,
        };
        var attachment = proxy.GetOrCreateView(view with { Format = encoding.AttachmentFormat, Mapping = default, Usage = ImageUsageFlags.ColorAttachmentBit });
        var binding = new PackedColorBinding(this, proxy, encoding, attachment, GetOrCreateView(storage),
            proxy.GetOrCreateView(storage with { Format = encoding.StorageFormat }),
            new(storage.BaseLevel, 1, storage.BaseLayer, storage.LayerCount), volume ? view.BaseLayer : 0);
        _packedBindings.Add(view, binding);
        return binding;
    }
}
