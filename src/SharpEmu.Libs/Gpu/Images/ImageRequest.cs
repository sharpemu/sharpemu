// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

public enum ImageRole : byte
{
    Texture,
    StorageImage,
    ColorTarget,
    DepthTarget,
    DisplaySurface,
}

// What a consumer asks the cache for: the guest image, the view it needs and the role it binds.
public struct ImageRequest
{
    public ImageDescription Description;
    public ImageViewDescription View;
    public ImageRole Role;
    internal ulong TraceTextureMetadataAddress;
    internal string? TraceTextureDescriptor;
    internal bool TraceMetadataCompress;
    internal bool TraceWriteCompress;

    // The metadata (DCC or HTile) a texture is read through: its descriptor's address with compression enabled, or 0.
    internal ulong MetadataAddress;

    // For a target of a draw that selects no slice: the layers up to the first slice of the view, the only one the draw reaches.
    // 0 when the draw can reach all of them.
    internal uint ReachedLayers;

    // A shader can access a color texel through an integer storage view, or decode it in a narrow sRGB one. DCC describes the
    // original texel.
    internal readonly Format ColorMetadataFormat =>
        Role == ImageRole.StorageImage || View.Format is Format.R8Srgb or Format.R8G8Srgb ? Description.PixelFormat : View.Format;

    public ImageRequest(in ImageDescription description, in ImageViewDescription view, ImageRole role)
    {
        Description = description;
        View = view;
        Role = role;
    }

    // A refresh of an existing image needs no view.
    public static ImageRequest Refresh(in ImageDescription description, ImageRole role) => new(description, ImageViewDescription.Default, role);
}
