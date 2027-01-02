// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics.CodeAnalysis;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;

namespace SharpEmu.Libs.Gpu.Pipelines;

internal sealed partial class ShaderPipelineCache
{
    internal IShaderFrontend? Frontend => _registry.Frontend;

    internal bool TakesContinuationFromUserData(ulong codeAddress) => _registry.Frontend?.TakesContinuationFromUserData(_context, codeAddress) == true;

    internal bool TryHashFrontendCode(ReadOnlySpan<(ulong Address, uint SizeBytes)> ranges, out ulong hash)
    {
        if (!ShaderIdentity.TryComputeContent(_context.Memory, ranges, out hash, out _)) return false;
        hash ^= _registry.Frontend!.CacheDomain;
        return true;
    }

    internal KeptComputeProgram? FindFrontendRebind(ComputeStageRegisters compute, uint dispatchInitiator, bool gpuThreadCounts, long order)
    {
        if (_registry.Frontend is not { } frontend || FindKeptCompute(compute, dispatchInitiator, gpuThreadCounts) is not { Source: { } source } kept ||
            !ReferenceEquals(source.Registered.Frontend, frontend) || frontend.MayCopyImage(source.Registered)) return null;

        if (!ReferenceEquals(kept.CodeShader, source.Registered))
        {
            kept.CodeShader = source.Registered;
            kept.CodeRanges = source.Registered.CodeRanges;
            kept.CodeOrder = long.MinValue;
        }

        var stamp = Direct.DirectPrograms.StampOf(kept.CodeRanges);
        if (kept.CodeOrder == order && kept.CodeStamp == stamp) return kept;
        if (!TryHashFrontendCode(kept.CodeRanges, out var hash) || hash != source.Hash) return null;
        kept.CodeOrder = order;
        kept.CodeStamp = stamp;
        return kept;
    }

    internal bool TryIdentifyFrontendShader(ulong codeAddress, string label, ReadOnlySpan<uint> userData,
        [NotNullWhen(true)] out (ulong Address, uint SizeBytes)[]? ranges, out ulong hash)
    {
        ranges = null;
        hash = 0;
        if (!_registry.TryReadFrontendShader(codeAddress, label, userData, out var shader)) return false;
        ranges = shader.CodeRanges;
        return TryHashFrontendCode(ranges, out hash);
    }
}
