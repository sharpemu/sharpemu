// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.Intrinsics;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;

namespace SharpEmu.Libs.Gpu.Direct;

internal sealed unsafe class DirectDescriptors
{
    private const int ImageWords = 8;
    private const int ImageBits = 12;

    private struct Image
    {
        public Vector256<uint> Raw;
        public Vector256<uint> Normalized;
        public IShaderFrontend? Frontend;
        public long Version;
    }

    private Image[]? _images;

    internal bool TryNormalize(DirectStage stage, uint* words, ref DirectDigest digest)
    {
        if (stage.Frontend is not { } frontend) return true;
        var table = stage.Table;
        words += stage.WordOffset;
        for (var index = 0; index < table.BufferCount; index++)
        {
            if (!frontend.TryNormalizeBuffer(new Span<uint>(words + index * 4, 4))) return false;
        }

        var offsets = table.SourceOffsets;
        var statistics = frontend.ImageStatisticsMask;
        for (var index = table.BufferCount; index < table.BufferCount + table.ImageCount; index++)
        {
            if (offsets[index + 1] - offsets[index] != ImageWords) return false;
            var descriptor = words + offsets[index];
            var raw = Vector256.Load(descriptor);
            var state = Vector256.AndNot(raw, statistics).AsUInt64();
            digest.Add(state[0], state[1]);
            digest.Add(state[2], state[3]);
            if (raw != Vector256<uint>.Zero && !TryNormalizeImage(stage, frontend, raw, descriptor)) return false;
        }

        return true;
    }

    private bool TryNormalizeImage(DirectStage stage, IShaderFrontend frontend, Vector256<uint> raw, uint* descriptor)
    {
        var versioned = frontend.ImageNormalizationVersion;
        var version = versioned?.Invoke() ?? 0;
        var halves = raw.AsUInt64();
        var hash = (halves[0] * 0x9E37_79B9_7F4A_7C15ul) ^ (halves[1] * 0xC2B2_AE3D_27D4_EB4Ful) ^ (halves[2] * 0x1656_67B1_9E37_79F9ul) ^ halves[3];
        ref var kept = ref (_images ??= new Image[1 << ImageBits])[(int)(hash >> (64 - ImageBits))];
        if (kept.Raw == raw && kept.Version == version && ReferenceEquals(kept.Frontend, frontend))
        {
            kept.Normalized.Store(descriptor);
            return true;
        }

        uint[] normalized;
        try
        {
            normalized = frontend.NormalizeImageForResolution(new ReadOnlySpan<uint>(descriptor, ImageWords), stage.Stage, stage.Hash, "direct", allowPreparation: false);
        }
        catch (Exception exception) when (exception is SerialResolveRequiredException or InvalidDataException)
        {
            return false;
        }

        if (normalized.Length != ImageWords) return false;
        var converted = Vector256.Create<uint>(normalized);
        converted.Store(descriptor);
        if (versioned is not null && converted != Vector256<uint>.Zero) kept = new Image { Raw = raw, Normalized = converted, Frontend = frontend, Version = version };
        return true;
    }
}
