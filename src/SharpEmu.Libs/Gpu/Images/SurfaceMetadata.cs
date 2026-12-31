// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;

namespace SharpEmu.Libs.Gpu.Images;

// PendingDcc holds a metadata fill seen before its color target was bound; it stays invisible
// to the metadata queries until the target classifies the address.
public enum SurfaceMetadataKind : byte
{
    PendingDcc,
    CMask,
    FMask,
    HTile,
    Dcc,
}

public sealed class SurfaceMetadata
{
    public SurfaceMetadataKind Kind;
    private uint _clearMask;
    private bool _upperSlicesClear;
    // HTile: the slices (below 32) the host rendered to since the guest last wrote the words; the depth image holds what the DB
    // would have put in them (GuestImageCache.PublishStaleHtiles). Any guest rewrite of the words ends the staleness.
    private uint _staleMask;
    private readonly HashSet<uint> _upperSliceExceptions = new();
    internal uint SliceCount = 32;
    internal int ImageCount;

    public uint ClearMask
    {
        get => _clearMask;
        set
        {
            _clearMask = value;
            _staleMask = 0;
            _fixedDepthMask = 0;
            StencilClearMask = 0;
            _upperSlicesClear = value == uint.MaxValue;
            _upperSliceExceptions.Clear();
        }
    }

    internal bool IsSliceClear(uint slice) => slice < 32
        ? (_clearMask & (1u << (int)slice)) != 0
        : _upperSlicesClear != _upperSliceExceptions.Contains(slice);

    internal void SetSliceClear(uint slice, bool clear)
    {
        if (slice < 32)
        {
            _fixedDepthMask &= ~(1u << (int)slice);
            if (clear) _staleMask &= ~(1u << (int)slice);
            if (clear) _clearMask |= 1u << (int)slice;
            else _clearMask &= ~(1u << (int)slice);
        }
        else if (clear == _upperSlicesClear)
        {
            _upperSliceExceptions.Remove(slice);
        }
        else
        {
            _upperSliceExceptions.Add(slice);
        }
    }

    // HTile: the cleared slices below 32 whose words name the depth themselves, whatever DB_DEPTH_CLEAR holds, and those of them at 1.
    private uint _fixedDepthMask;
    private uint _fixedDepthOnes;

    internal void SetFixedDepth(uint slices, float? depth)
    {
        _fixedDepthMask = depth is null ? _fixedDepthMask & ~slices : _fixedDepthMask | slices;
        _fixedDepthOnes = depth == 1f ? _fixedDepthOnes | slices : _fixedDepthOnes & ~slices;
    }

    internal float? FixedDepth(uint slice) =>
        slice >= 32 || (_fixedDepthMask & (1u << (int)slice)) == 0 ? null : (_fixedDepthOnes & (1u << (int)slice)) != 0 ? 1f : 0f;

    // HTile: the slices below 32 whose words the last fill left with a stencil field (bits 9:8) of 0. Where the HTile holds
    // stencil, the plane reads as the stencil clear value; the first bind that uses stencil loads it.
    internal uint StencilClearMask;

    internal uint StaleMask => _staleMask;

    internal void MarkSliceStale(uint slice)
    {
        if (slice < 32) _staleMask |= 1u << (int)slice;
    }

    internal void ClearStale(uint mask) => _staleMask &= ~mask;

    public uint FillValue = 0xffffffff;
    public ulong FillSize;
    public ulong Size;
    public ulong RangeSize;
    public bool NativeColorClear;
    public bool Invalidated;
    // HTile: the depth clear value (DB_DEPTH_CLEAR) of the surface's last depth-target bind.
    public float DepthClearValue;
    public bool HasDepthClearValue;
    // HTile: the surface of the last depth-target bind has a stencil plane.
    public bool HasStencil;
    // HTile: its first slice is the first layer of the image of the last depth-target bind.
    public bool StartsImage;

    internal bool MaskedDepthClear;

    // HTile: what generating the words of the stale slices needs, as of the last bind that rendered to them. The image and the size of
    // a slice are those of the last bind while no slice is stale.
    public ResourceSlotIdentifier StaleImage;
    public ulong StaleSliceSize;
    public ulong StaleRangeSize;
    public float StaleDepthClear;
    public byte StaleStencilClear;
    // HTile: how the depth image described it, while a color image of the same memory holds the depth (GuestImageCache.MoveHtileRegistration).
    internal MetadataDescription DepthDescription;
}
