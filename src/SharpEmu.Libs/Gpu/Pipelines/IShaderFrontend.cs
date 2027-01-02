// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using System.Runtime.Intrinsics;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Pipelines;

// A legacy binary frontend produces the same IR without interpreting its bytes as AGC.
public interface IShaderFrontend
{
    ulong CacheDomain { get; }
    bool SupersedesCacheDomain(ulong domain) => false;
    uint VertexUserDataBase => 8;
    bool HasVertexTables => true;
    bool RequiresExplicitBufferLengths => false;
    bool HostBoundsConstants => false;
    bool IsDummyPixelInput(uint enable, uint address) => false;
    uint CustomInterpolationControlMask => 0;
    bool RequiresOrderedImagePreparation => false;
    bool SupportsParallelResolution => true;
    bool RetainsTargetlessDraws => true;
    bool SupportsPositionClipState(ClipControlRegisters clip, uint primitiveType) => false;
    Vector4[]? PositionClipPlanes(ContextRegisters context) => null;
    bool TryWritePositionClipPlanes(ContextRegisters context, Span<Vector4> planes) => false;
    BufferDescriptorNormalizer? NormalizeBufferDescriptor => null;
    Func<uint, (uint DataFormat, uint NumberFormat)?>? DecodeAdditionalBufferFormat => null;
    bool TryNormalizeBuffer(Span<uint> words)
    {
        if (NormalizeBufferDescriptor is not { } normalize) return true;
        try
        {
            return normalize(words).AsSpan().TryCopyTo(words);
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
    ImageDescriptorNormalizer? NormalizeImageDescriptor => null;
    Vector256<uint> ImageStatisticsMask => default;
    Func<ImageDimension, uint, ImageDimension>? SpecializeSampledImageDimension => null;
    bool SamplerSelectedImageViews => false;
    Silk.NET.Vulkan.Format SelectSampledViewFormat(ReadOnlySpan<uint> image, ReadOnlySpan<uint> sampler) =>
        Silk.NET.Vulkan.Format.Undefined;
    uint NormalizeSamplerForSelectedView(uint word0) => word0;
    uint[] NormalizeImageForResolution(ReadOnlySpan<uint> words, ShaderStage stage, ulong shaderHash, string source, bool allowPreparation)
    {
        if (!allowPreparation && RequiresOrderedImagePreparation)
            throw new SerialResolveRequiredException("frontend image preparation");
        return NormalizeImageDescriptor is { } normalize ? normalize(words, stage, shaderHash, source) : words.ToArray();
    }
    Func<long>? ImageNormalizationVersion => null;
    TextureRequestResolution ResolveTexture(ReadOnlySpan<uint> words, in ShaderImageShape shape,
        ulong shaderHash, int imageIndex) => ImageRequestBuilders.Texture(words, shape, shaderHash, imageIndex);
    bool PrepareTexture(ReadOnlySpan<uint> words) => true;
    long PreparedTextureVersion => 0;
    bool IsTexturePrepared(ReadOnlySpan<uint> words, bool ordered, out ulong source, out ulong sourceBytes)
    {
        source = sourceBytes = 0;
        return true;
    }
    bool TryResolveImageCopy(CpuContext context, RegisteredShader shader, ReadOnlySpan<uint> userData,
        ComputeInputInfo input, Gen5ComputeSystemRegisters systemRegisters, uint x, uint y, uint z,
        out ImageRequest source, out ImageRequest destination)
    {
        source = destination = default;
        return false;
    }
    bool MayCopyImage(RegisteredShader shader) => false;
    BoundedCopy? DetectWordCopy(CpuContext context, RegisteredShader shader) => null;
    RegisteredShader ReadShader(CpuContext context, ulong codeAddress, string label, ReadOnlySpan<uint> userData = default);
    bool TakesContinuationFromUserData(CpuContext context, ulong codeAddress) => false;
    RegisteredShader? ReadMergedHull(CpuContext context, ulong localAddress, ulong hullAddress, ReadOnlySpan<uint> userData) => null;
    (ulong Address, ulong Bytes) TessellationLocalDataRing => default;
    bool TryDecode(CpuContext context, RegisteredShader shader, out Gen5ShaderProgram program, out string error);
    bool TryDecode(CpuContext context, RegisteredShader shader, ShaderStage stage, out Gen5ShaderProgram program, out string error) =>
        TryDecode(context, shader, out program, out error);
}
