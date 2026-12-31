// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Gpu.Images;

public sealed unsafe partial class CachedImage
{
    private const ulong SeparateLayersImageSize = 16UL << 20;
    private const ulong SeparateLayerLimit = 64UL << 20;

    internal readonly LayerSet? DirtyLayers;
    internal readonly LayerSet? UnwatchedLayers;

    // The layers that the GPU drew last, and those that memory has other bytes of while no refresh is to come for them.
    private readonly LayerSet? _drawnLayers;
    private readonly LayerSet? _overwrittenLayers;

    internal bool TracksLayers =>
        DirtyLayers is not null && !DepthOwner.IsValid && Description.Metadata.Compression == DisplayCompression.Uncompressed;

    internal bool OnlyLayersDirty => _cpuDirty && DirtyLayers is { Any: true };

    internal ulong LayerBytes => Description.Data.Size / Description.Resources.Layers;

    // While guest writes have reached only the levels from this offset on: the levels before it are neither dirty nor unwatched.
    internal ulong KeptLevelBytes { get; private set; }

    internal void InvalidateLevelsFrom(ulong offset, ulong address, ulong size)
    {
        if (RenderPhaseProfile.Enabled)
        {
            LastCpuWriteAddress = address;
            LastCpuWriteSize = size;
        }

        KeptLevelBytes = _cpuDirty ? Math.Min(KeptLevelBytes, offset) : offset;
        _cpuDirty = true;
        HeapChanged?.Invoke(this);
    }

    internal static bool HoldsSeparateLayers(in ImageDescription info)
    {
        var layers = info.Resources.Layers;
        if (layers <= 1 || info.IsVolume || info.Samples > 1 || info.FirstLevel != 0 || !info.IsTiled ||
            info.Data.Size < SeparateLayersImageSize || info.Data.Size % layers != 0)
        {
            return false;
        }

        var layer = info.Data.Size / layers;
        return layer <= SeparateLayerLimit && layer % TrackerLayout.PageBytes == 0 && info.Data.Address % TrackerLayout.PageBytes == 0;
    }

    internal (uint First, uint Last) LayersIn(ulong address, ulong size)
    {
        var data = Description.Data;
        var begin = Math.Max(address, data.Address) - data.Address;
        var end = Math.Min(address + size, data.Address + data.Size) - data.Address;
        return ((uint)(begin / LayerBytes), (uint)((end - 1) / LayerBytes));
    }

    internal void NoteLayersDrawn(uint first, uint count) => _drawnLayers?.Add(first, first + count - 1);

    internal void NoteLayersOverwritten(ulong address, ulong size)
    {
        if (_overwrittenLayers is not null)
        {
            var (first, last) = LayersIn(address, size);
            _overwrittenLayers.Add(first, last);
        }
    }

    // What a refresh of the whole array leaves alone: memory lacks what the GPU drew into these layers, and has nothing newer of them.
    internal LayerSet? KeepDrawnLayers()
    {
        if (_drawnLayers is not { } drawn)
        {
            return null;
        }

        if (IsCpuDirty && !OnlyLayersDirty)
        {
            drawn.Clear();
        }

        var cursor = 0u;
        while (_overwrittenLayers!.TryNextRun(true, ref cursor, out var first, out var count))
        {
            drawn.Remove(first, first + count - 1);
        }

        _overwrittenLayers.Clear();
        return drawn.Any ? drawn : null;
    }

    internal (uint First, uint Last) InvalidateLayers(ulong address, ulong size)
    {
        if (RenderPhaseProfile.Enabled)
        {
            LastCpuWriteAddress = address;
            LastCpuWriteSize = size;
        }

        var (first, last) = LayersIn(address, size);
        _drawnLayers?.Remove(first, last);
        if (!_maybeCpuDirty && (!_cpuDirty || OnlyLayersDirty))
        {
            DirtyLayers!.Add(first, last);
        }

        _cpuDirty = true;
        _maybeCpuDirty = false;
        _maybeHashValid = false;
        HeapChanged?.Invoke(this);
        return (first, last);
    }
}
