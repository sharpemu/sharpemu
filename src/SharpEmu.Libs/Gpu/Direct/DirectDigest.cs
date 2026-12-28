// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Direct;

internal readonly record struct DirectKey(ulong Low, ulong High);

internal unsafe ref struct DirectDigest
{
    private const ulong First = 0x9E37_79B9_7F4A_7C15ul;
    private const ulong Second = 0xC2B2_AE3D_27D4_EB4Ful;
    private const ulong Third = 0x1656_67B1_9E37_79F9ul;
    private const ulong Fourth = 0x27D4_EB2F_1656_67C5ul;
    private const int RegisterBytes = 4096;

    private ulong _low;
    private ulong _high;

    internal DirectDigest(DirectKey seed)
    {
        _low = seed.Low ^ Third;
        _high = seed.High ^ Fourth;
    }

    internal readonly DirectKey Key => new(Mix(_low ^ Second, _high ^ First), Mix(_high ^ Third, _low ^ Fourth) ^ _low);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix(ulong left, ulong right)
    {
        var high = Math.BigMul(left, right, out var low);
        return high ^ low;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Add(ulong first, ulong second)
    {
        _low = Mix(first ^ First, _low ^ second);
        _high = Mix(second ^ Second, _high ^ first);
    }

    internal void Add(byte* data, int bytes)
    {
        var low = _low;
        var high = _high;
        for (; bytes >= 32; bytes -= 32, data += 32)
        {
            low = Mix(*(ulong*)data ^ First, *(ulong*)(data + 8) ^ low);
            high = Mix(*(ulong*)(data + 16) ^ Second, *(ulong*)(data + 24) ^ high);
        }

        _low = low;
        _high = high ^ (uint)bytes;
        if (bytes == 0) return;
        var tail = stackalloc ulong[4];
        tail[0] = tail[1] = tail[2] = tail[3] = 0;
        Buffer.MemoryCopy(data, tail, 32, bytes);
        Add(tail[0], tail[1]);
        Add(tail[2], tail[3]);
    }

    internal static DirectKey OfContext(ContextRegisters context, uint? compositeDepthSize)
    {
        var bytes = stackalloc byte[RegisterBytes];
        var at = bytes;
        Put(ref at, context.LineWidth);
        Put(ref at, context.PrimitiveResetIndex);
        Put(ref at, context.DepthCountControl);
        Put(ref at, context.RenderTargetMask);
        Put(ref at, context.ScanModeControl1);
        Put(ref at, context.QuadDrop);
        Put(ref at, context.ShaderStages);
        Put(ref at, context.ReservedDepthRegister);
        Put(ref at, context.ReservedDepthRegister1);
        Put(ref at, context.ReservedDepthRegister3);
        Put(ref at, context.DepthClearValue);
        // The bounds only matter while the test is on, and the draws behind a pass that set them find them new each frame.
        var bounds = context.DepthTarget.DepthBoundsEnabled;
        Put(ref at, bounds ? context.DepthBoundsMin : 0f);
        Put(ref at, bounds ? context.DepthBoundsMax : 0f);
        Put(ref at, (uint)context.StencilClearValue);
        Put(ref at, compositeDepthSize is null ? 0u : 1u);
        Put(ref at, compositeDepthSize ?? 0);
        Put(ref at, context.BlendControls);
        Put(ref at, context.BlendColor);
        Put(ref at, context.ColorTargets);
        Put(ref at, context.Clip);
        Put(ref at, context.ColorControl);
        Put(ref at, context.DepthRenderOverride);
        Put(ref at, context.ScanMode);
        Put(ref at, context.SampleLocations.CentroidPriority);
        Put(ref at, context.SampleLocations.Locations);
        Put(ref at, context.AntialiasingConfig);
        Put(ref at, context.DepthTarget);
        Put(ref at, context.StencilControl);
        Put(ref at, context.StencilMask);
        Put(ref at, context.RasterMode);
        Put(ref at, context.PolygonOffset);
        Put(ref at, context.EnhancedQualityAntialiasing);
        Put(ref at, context.ScreenViewport);
        Put(ref at, context.ShaderInterface);
        return Finish(bytes, at);
    }

    private static void Put(ref byte* at, ScreenViewportRegisters viewport)
    {
        Put(ref at, viewport.Primary);
        Put(ref at, viewport.Secondary);
        Put(ref at, viewport.TransformControl);
        Put(ref at, viewport.ScreenScissorLeft);
        Put(ref at, viewport.ScreenScissorTop);
        Put(ref at, viewport.ScreenScissorRight);
        Put(ref at, viewport.ScreenScissorBottom);
        Put(ref at, viewport.WindowScissorLeft);
        Put(ref at, viewport.WindowScissorTop);
        Put(ref at, viewport.WindowScissorRight);
        Put(ref at, viewport.WindowScissorBottom);
        Put(ref at, viewport.WindowScissorWindowOffsetEnable);
        Put(ref at, viewport.GenericScissorLeft);
        Put(ref at, viewport.GenericScissorTop);
        Put(ref at, viewport.GenericScissorRight);
        Put(ref at, viewport.GenericScissorBottom);
        Put(ref at, viewport.GenericScissorWindowOffsetEnable);
        Put(ref at, viewport.WindowOffsetX);
        Put(ref at, viewport.WindowOffsetY);
        Put(ref at, viewport.HardwareOffsetX);
        Put(ref at, viewport.HardwareOffsetY);
        Put(ref at, viewport.GuardBandHorizontalClip);
        Put(ref at, viewport.GuardBandVerticalClip);
        Put(ref at, viewport.GuardBandHorizontalDiscard);
        Put(ref at, viewport.GuardBandVerticalDiscard);
        Put(ref at, viewport.ClipRectangleRule);
        Put(ref at, viewport.ClipRectangleLeft);
        Put(ref at, viewport.ClipRectangleTop);
        Put(ref at, viewport.ClipRectangleRight);
        Put(ref at, viewport.ClipRectangleBottom);
        Put(ref at, viewport.ClipRectangleWindowOffsetEnable);
    }

    private static void Put(ref byte* at, ShaderInterfaceRegisters shader)
    {
        Put(ref at, shader.VertexOutputConfiguration);
        Put(ref at, shader.PositionExportFormat);
        Put(ref at, shader.VertexOutputControl);
        Put(ref at, shader.PixelInterpolatorSettings);
        Put(ref at, shader.PixelInterpolatorWritten);
        Put(ref at, shader.IndexExportFormat);
        Put(ref at, shader.PrimitiveShaderSubgroupControl);
        Put(ref at, shader.GeometryInstanceCount);
        Put(ref at, shader.GeometryOnChipControl);
        Put(ref at, shader.MaxTessellationLevel);
        Put(ref at, shader.MinTessellationLevel);
        Put(ref at, shader.MaxOutputPerSubgroup);
        Put(ref at, shader.ExportRingItemSize);
        Put(ref at, shader.GeometryMaxVerticesOut);
        Put(ref at, shader.GeometryOutputPrimitiveType);
        Put(ref at, shader.PrimitiveIdEnable);
        Put(ref at, shader.DrawPayloadControl);
        Put(ref at, shader.ObjectPrimitiveIdControl);
        Put(ref at, shader.VertexReuseOff);
        Put(ref at, shader.TessellationDistribution);
        Put(ref at, shader.LocalHullConfiguration);
        Put(ref at, shader.TessellationFactorParameter);
        Put(ref at, shader.DepthExportFormat);
        Put(ref at, shader.TargetOutputModes);
        Put(ref at, shader.PixelInputEnable);
        Put(ref at, shader.PixelInputAddress);
        Put(ref at, shader.PixelInputControl);
        Put(ref at, shader.BarycentricControl);
        Put(ref at, shader.ColorShaderMask);
        Put(ref at, shader.ScanShaderControl);
        Put(ref at, shader.ScratchRingSize);
        Put(ref at, shader.DepthShaderControl);
        Put(ref at, shader.AlphaToMaskEnable);
    }

    internal static DirectKey OfPrograms(ShaderProgramRegisters shader, long registrations)
    {
        var bytes = stackalloc byte[512];
        var at = bytes;
        var vertex = shader.Vertex;
        Put(ref at, registrations);
        Put(ref at, vertex.ExportAddress);
        Put(ref at, vertex.LocalAddress);
        Put(ref at, vertex.HullAddress);
        Put(ref at, vertex.HullResource1);
        Put(ref at, vertex.HullResource2);
        Put(ref at, vertex.GeometryAddress);
        // A previous mesh or tessellated draw can leave a different GeometryUserDataAddress or HullUserDataAddress
        // each frame. ShaderPipelineCache uses them only for fused mesh and hull programs, which
        // DirectDraws.Refuses excludes from this cache. Nothing reads those of the pixel stage.
        Put(ref at, vertex.GeometryResource1);
        Put(ref at, vertex.GeometryResource2);
        Put(ref at, vertex.ExportResource1);
        Put(ref at, vertex.ExportResource2);
        Put(ref at, vertex.LegacyVertexAddress);
        Put(ref at, vertex.LegacyVertexResource1);
        Put(ref at, vertex.LegacyVertexResource2);
        var pixel = shader.Pixel;
        Put(ref at, pixel.Address);
        Put(ref at, pixel.Resource1);
        Put(ref at, pixel.Resource2);
        return Finish(bytes, at);
    }

    internal static ulong UndeclaredUserData(ShaderProgramRegisters shader)
    {
        var vertex = shader.Vertex.GeometryResource2.UserScalarCount == 0 ? shader.Vertex.GeometryUserScalars.Count : 0;
        var pixel = shader.Pixel.Resource2.UserScalarCount == 0 ? shader.Pixel.UserScalars.Count : 0;
        return (ulong)vertex << 32 | pixel;
    }

    internal static DirectKey OfUserConfig(UserConfigRegisters user)
    {
        var bytes = stackalloc byte[64];
        var at = bytes;
        Put(ref at, user.PrimitiveType);
        // TryDraw resolves IndexOffset into each draw's vertex offset before looking up the variant.
        Put(ref at, user.PrimitiveResetControl);
        Put(ref at, user.GeometryEngineControl);
        Put(ref at, user.GeometryEngineUserVectorEnable);
        return Finish(bytes, at);
    }

    private static DirectKey Finish(byte* bytes, byte* end)
    {
        var digest = new DirectDigest(new DirectKey((ulong)(end - bytes), 0));
        digest.Add(bytes, (int)(end - bytes));
        return digest.Key;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put<T>(ref byte* at, in T value) where T : unmanaged
    {
        Unsafe.WriteUnaligned(at, value);
        at += sizeof(T);
    }

    private static void Put<T>(ref byte* at, T[] values) where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(values.AsSpan());
        bytes.CopyTo(new Span<byte>(at, bytes.Length));
        at += bytes.Length;
    }

    internal void AddDescriptors(DirectTable table, uint* words)
    {
        for (var index = 0; index < table.BufferCount; index++)
        {
            var descriptor = words + index * 4;
            var absent = descriptor[2] == 0 || (descriptor[0] == 0 && (descriptor[1] & 0xFFFF) == 0);
            Add(descriptor[3], (descriptor[1] >> 16) | (absent ? 1u << 16 : 0u));
        }

        var offsets = table.SourceOffsets;
        var end = table.BufferCount + table.ImageCount;
        for (var index = table.BufferCount; index < end; index++)
        {
            var descriptor = words + offsets[index];
            Add(*(ulong*)descriptor, *(ulong*)(descriptor + 2));
            if (offsets[index + 1] - offsets[index] == 8)
            {
                Add(*(ulong*)(descriptor + 4) & ~((ulong)ResourceSnapshot.MipStatisticsEnableWordMask << 32),
                    *(ulong*)(descriptor + 6) & ~(ulong)ResourceSnapshot.MipStatisticsSlotWordMask);
            }
        }

        end += table.SamplerCount;
        for (var index = table.BufferCount + table.ImageCount; index < end; index++)
        {
            var descriptor = words + offsets[index];
            Add(*(ulong*)descriptor, *(ulong*)(descriptor + 2));
        }
    }
}
