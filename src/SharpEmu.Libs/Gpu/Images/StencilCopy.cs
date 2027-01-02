// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Images;

internal sealed class StencilCopy(CachedImage attachment, CachedImage storage)
{
    public const uint EveryBit = byte.MaxValue;

    private int _backingGeneration;
    private uint _writtenBits = EveryBit;

    public CachedImage Storage { get; } = storage;

    public bool Fits(uint width, uint height) =>
        Storage.Backing.Extent.Width == width && Storage.Backing.Extent.Height == height && Storage.Backing.Layers == attachment.Backing.Layers;

    public bool Holds(uint readBits) =>
        ReferenceEquals(attachment.StencilCopy, this) && attachment.BackingGeneration == _backingGeneration && (_writtenBits & readBits) == 0;

    public void NoteWrites(uint bits) => _writtenBits |= bits;

    public void NoteRefreshed(uint writtenBits) => (_backingGeneration, _writtenBits) = (attachment.BackingGeneration, writtenBits);
}
