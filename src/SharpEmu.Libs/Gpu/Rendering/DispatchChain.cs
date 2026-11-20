// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Rendering;

// A chain stays open only while the access barrier after its dispatches is still deferred. A guest ordering packet
// (CS_PARTIAL_FLUSH, a cache flush or invalidate, ACQUIRE_MEM or RELEASE_MEM with a cache action) requests a global
// barrier and promotes it, and so does any command SharpEmu records outside a checked dispatch, which closes the chain.
// Without such a packet the PS5 starts a dispatch while the one before it still runs, so memory one member writes and
// another touches is the guest's own concern, and a barrier of ours only serialises the two. Image hazards (layout
// transitions) and GDS keep the barrier; runtime callees and bindless heap accesses may touch any image.
internal sealed class DispatchChain
{
    private bool _open;
    private bool _conservative;
    private bool _readImages;
    private bool _wroteImages;
    private bool _recordConservative;
    private bool _recordReadsImages;
    private bool _recordWritesImages;
    private long _promotions;

    public bool NeedsHazardBarrier(ResolvedDispatch record, in ShaderStageResources stage, long promotions)
    {
        if (_open && promotions != _promotions)
        {
            Reset();
        }

        Collect(in stage);
        if (!_open)
        {
            GpuSyncProfile.CountChain(record.HasStorageWrites ? ChainDecision.Start : ChainDecision.Open);
            return record.HasStorageWrites;
        }

        if (_conservative || _recordConservative)
        {
            GpuSyncProfile.CountChain(ChainDecision.Conservative);
            Reset();
            return true;
        }

        if ((_recordReadsImages && _wroteImages) || (_recordWritesImages && (_wroteImages || _readImages)))
        {
            GpuSyncProfile.CountChain(ChainDecision.Overlap);
            Reset();
            return true;
        }

        GpuSyncProfile.CountChain(ChainDecision.Skipped);
        return false;
    }

    public void Commit(bool deferred, long promotions)
    {
        if (!deferred)
        {
            Reset();
            return;
        }

        _readImages |= _recordReadsImages;
        _wroteImages |= _recordWritesImages;
        _conservative |= _recordConservative;
        _open = true;
        _promotions = promotions;
    }

    private void Reset()
    {
        _open = false;
        _conservative = false;
        _readImages = false;
        _wroteImages = false;
    }

    private void Collect(in ShaderStageResources stage)
    {
        _recordConservative = false;
        _recordReadsImages = false;
        _recordWritesImages = false;
        if (stage.Program is not { } program)
        {
            _recordConservative = true;
            return;
        }

        if (program.Bindings?.Find(DescriptorBindingKind.GlobalDataShare) is not null)
        {
            _recordConservative = true;
        }

        if (program.CallRecordCallees.Count != 0 || program.Bindings is { UsesBindlessHeap: true } ||
            stage.CallRecordRanges is { Length: > 0 })
        {
            _recordReadsImages = true;
            _recordWritesImages = true;
            return;
        }

        var images = stage.Resources.Images;
        for (var index = 0; index < program.Images.Length && index < images.Length; index++)
        {
            var words = images[index];
            if (program.Images[index].Class == ImageResourceClass.None || words.Length < 4 || new TextureDescriptorWords(words).BaseAddress == 0)
            {
                continue;
            }

            _recordReadsImages = true;
            if (program.Images[index].Written)
            {
                _recordWritesImages = true;
            }
        }
    }
}

internal enum ChainDecision
{
    Open,
    Start,
    Skipped,
    Overlap,
    Conservative,
    Count,
}
