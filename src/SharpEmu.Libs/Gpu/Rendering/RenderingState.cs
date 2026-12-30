// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using SharpEmu.Libs.Gpu.Images;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Rendering;

// One attachment of a dynamic rendering scope, with the format the pipeline must match.
public readonly record struct RenderingAttachment(
    ImageView View,
    Format Format,
    uint ClearWord0,
    uint ClearWord1,
    uint ClearWord2,
    uint ClearWord3,
    bool IsClear,
    bool HasDepth,
    bool DepthClear,
    bool HasStencil,
    bool StencilClear)
{
    internal PackedColorBinding? Packed { get; init; }

    // The real image behind this attachment while a mixed-sample scope renders through a temporary (SubstitutedColorSamples).
    internal CachedImage? Backing { get; init; }

    // The mip level and layers of the real image the attachment views.
    internal SubresourceRange BackingRange { get; init; }

    // Compared by handle value: the generated comparison goes through the object comparer of ImageView
    // and boxes both views, which a draw pays for every attachment it re-checks.
    public bool Equals(RenderingAttachment other) => Matches(in other);

    internal bool Matches(in RenderingAttachment other) =>
        View.Handle == other.View.Handle && ReferenceEquals(Packed, other.Packed) &&
        Format == other.Format &&
        ClearWord0 == other.ClearWord0 &&
        ClearWord1 == other.ClearWord1 &&
        ClearWord2 == other.ClearWord2 &&
        ClearWord3 == other.ClearWord3 &&
        IsClear == other.IsClear &&
        HasDepth == other.HasDepth &&
        DepthClear == other.DepthClear &&
        HasStencil == other.HasStencil &&
        StencilClear == other.StencilClear;

    public override int GetHashCode() => HashCode.Combine(
        View.Handle,
        HashCode.Combine(Format, ClearWord0, ClearWord1, ClearWord2, ClearWord3),
        HashCode.Combine(IsClear, HasDepth, DepthClear, HasStencil, StencilClear));
}

[InlineArray(RenderingState.ColorAttachmentCapacity)]
public struct RenderingColorAttachments
{
    private RenderingAttachment _element0;
}

// The dynamic rendering scope of a draw: its attachments, area, layers and sample count.
public struct RenderingState : IEquatable<RenderingState>
{
    public const int ColorAttachmentCapacity = 8;

    public RenderingColorAttachments ColorAttachments;
    public RenderingAttachment DepthStencilAttachment;
    public uint Width;
    public uint Height;
    public uint Layers;
    public uint ColorAttachmentCount;
    public uint Samples;
    // Sample count of the color attachments when it is below the depth attachment's; 0 when they match.
    public uint ColorSamples;
    // Sample count of the color attachments when the device cannot mix it with the depth attachment's: the host draws the scope
    // through temporaries of the depth sample count and resolves them back (MixedSampleColorResolver); 0 otherwise.
    public uint SubstitutedColorSamples;

    public readonly Format DepthFormat => DepthStencilAttachment.HasDepth ? DepthStencilAttachment.Format : Format.Undefined;

    public readonly Format StencilFormat => DepthStencilAttachment.HasStencil ? DepthStencilAttachment.Format : Format.Undefined;

    public readonly bool Equals(RenderingState other) => Matches(in other);

    // By reference: the state is over 600 bytes and a draw compares it more than once.
    internal readonly bool Matches(in RenderingState other)
    {
        if (Width != other.Width || Height != other.Height || Layers != other.Layers ||
            ColorAttachmentCount != other.ColorAttachmentCount || Samples != other.Samples || ColorSamples != other.ColorSamples || SubstitutedColorSamples != other.SubstitutedColorSamples ||
            !DepthStencilAttachment.Matches(in other.DepthStencilAttachment))
        {
            return false;
        }

        for (var i = 0; i < ColorAttachmentCount; i++)
        {
            if (!ColorAttachments[i].Matches(in other.ColorAttachments[i]))
            {
                return false;
            }
        }

        return true;
    }

    public override readonly bool Equals(object? obj) => obj is RenderingState other && Equals(other);

    public override readonly int GetHashCode()
    {
        var hash = HashCode.Combine(Width, Height, Layers, ColorAttachmentCount, Samples, DepthStencilAttachment, HashCode.Combine(ColorSamples, SubstitutedColorSamples));
        for (var i = 0; i < ColorAttachmentCount; i++)
        {
            hash = HashCode.Combine(hash, ColorAttachments[i]);
        }

        return hash;
    }

    public static bool operator ==(RenderingState left, RenderingState right) => left.Equals(right);

    public static bool operator !=(RenderingState left, RenderingState right) => !left.Equals(right);
}
