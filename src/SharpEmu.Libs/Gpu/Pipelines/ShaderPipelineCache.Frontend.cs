// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics.CodeAnalysis;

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
