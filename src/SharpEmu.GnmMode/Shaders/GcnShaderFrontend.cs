// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Numerics;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.GnmMode.Libraries.VideoOut;
using Silk.NET.Vulkan;

namespace SharpEmu.GnmMode.Shaders;

public sealed partial class GcnShaderFrontend : IShaderFrontend
{
    private const ulong LocalDataRingBytes = 4 * 1024 * 1024;
    private readonly GcnSampledImageDetiler? _imageDetiler;
    private readonly Func<ulong, ulong?>? _allocate;
    private readonly ImageDescriptorNormalizer _normalizeImageDescriptor = GcnImageDescriptor.Normalize;
    private readonly Lock _ringGate = new();
    private ulong _localDataRing;

    public GcnShaderFrontend(ICpuMemory? memory = null, Func<ulong, ulong?>? allocate = null)
    {
        if (memory is null) return;
        _allocate = allocate ?? (size =>
            GnmVideoOutExports.TryAllocateTrackedShadow(new CpuContext(memory, Generation.Gen4), size, out var address)
                ? address : null);
        _imageDetiler = new GcnSampledImageDetiler(memory, _allocate);
        _normalizeImageDescriptor = (words, stage, hash, source) =>
            GcnImageDescriptor.Normalize(words, stage, hash, source, _imageDetiler);
    }

    public static void ResetVertexFetchTargets()
    {
        GcnImageDescriptor.ResetLayouts();
        GnmVideoOutExports.ResetDisplayTargets();
        GcnStageResources.Reset();
    }

    public (ulong Address, ulong Bytes) TessellationLocalDataRing
    {
        get
        {
            lock (_ringGate)
            {
                if (_localDataRing == 0 && _allocate?.Invoke(LocalDataRingBytes) is { } address)
                    _localDataRing = address;
                return _localDataRing == 0 ? default : (_localDataRing, LocalDataRingBytes);
            }
        }
    }

    public ulong CacheDomain => 0x47434E31_00000027;
    public bool SupersedesCacheDomain(ulong domain) => domain >> 32 == CacheDomain >> 32 && domain < CacheDomain;
    public uint VertexUserDataBase => 0;
    public bool HasVertexTables => false;
    public bool RequiresExplicitBufferLengths => true;
    public bool HostBoundsConstants => true;
    // GCN can enable perspective center to keep interpolation running even when
    // no barycentric VGPRs are allocated. Position inputs still start at v0.
    public bool IsDummyPixelInput(uint enable, uint address) =>
        (address & 0x7F) == 0 && (enable & ~address) == 0x2;
    // SPI_PS_INPUT_CNTL with OFFSET[5] and FLAT_SHADE passes P0, P1 and P2 unchanged.
    public uint CustomInterpolationControlMask => (1u << 5) | (1u << 10);
    public bool RequiresOrderedImagePreparation => _imageDetiler is not null;
    public bool SupportsParallelResolution => true;
    public bool RetainsTargetlessDraws => false;
    public bool SupportsPositionClipState(ClipControlRegisters clip, uint primitiveType) =>
        !clip.UserClipPlaneCullOnly &&
        // Point-sprite expansion modes do not change clipping for lines or triangles.
        (clip.UserClipPlanes == 0 || primitiveType != (uint)GuestPrimitiveType.PointList ||
            clip.UserClipPlaneMode == 0 && !clip.UserClipPlaneNegateY);

    private Vector4[]? _positionClipPlanes;

    public Vector4[]? PositionClipPlanes(ContextRegisters context)
    {
        var enabled = context.Clip.UserClipPlanes;
        if (enabled == 0 || context.Clip.ClipDisable) return null;

        var cached = Volatile.Read(ref _positionClipPlanes);
        if (cached is not null && cached.Length == BitOperations.PopCount(enabled) && PositionClipPlanesMatch(context, enabled, cached))
            return cached;

        // Draw records retain their planes, so publish a new immutable array only when coefficients change.
        var snapshot = new Vector4[BitOperations.PopCount(enabled)];
        WritePositionClipPlanes(context, enabled, snapshot);
        Volatile.Write(ref _positionClipPlanes, snapshot);
        return snapshot;
    }

    private static bool PositionClipPlanesMatch(ContextRegisters context, uint enabled, Vector4[] planes)
    {
        var registers = context.UnmodeledTableRegisters;
        var next = 0;
        for (var mask = enabled; mask != 0; mask &= mask - 1)
        {
            var register = ContextRegisterOffset.PaClUserClipPlane0X + (uint)BitOperations.TrailingZeroCount(mask) * 4;
            var plane = planes[next++];
            if (BitConverter.SingleToUInt32Bits(plane.X) != registers.GetValueOrDefault(register) ||
                BitConverter.SingleToUInt32Bits(plane.Y) != registers.GetValueOrDefault(register + 1) ||
                BitConverter.SingleToUInt32Bits(plane.Z) != registers.GetValueOrDefault(register + 2) ||
                BitConverter.SingleToUInt32Bits(plane.W) != registers.GetValueOrDefault(register + 3)) return false;
        }
        return true;
    }

    public bool TryWritePositionClipPlanes(ContextRegisters context, Span<Vector4> planes)
    {
        var enabled = context.Clip.UserClipPlanes;
        if (context.Clip.ClipDisable || planes.Length != BitOperations.PopCount(enabled)) return false;
        WritePositionClipPlanes(context, enabled, planes);
        return true;
    }

    private static void WritePositionClipPlanes(ContextRegisters context, uint enabled, Span<Vector4> planes)
    {
        var next = 0;
        var registers = context.UnmodeledTableRegisters;
        float Coefficient(uint offset) => BitConverter.UInt32BitsToSingle(registers.GetValueOrDefault(offset));
        for (var mask = enabled; mask != 0; mask &= mask - 1)
        {
            var register = ContextRegisterOffset.PaClUserClipPlane0X + (uint)BitOperations.TrailingZeroCount(mask) * 4;
            planes[next++] = new Vector4(Coefficient(register), Coefficient(register + 1), Coefficient(register + 2), Coefficient(register + 3));
        }

    }

    public BufferDescriptorNormalizer NormalizeBufferDescriptor => GcnBufferDescriptor.NormalizeOrUnbind;
    public Func<uint, (uint DataFormat, uint NumberFormat)?> DecodeAdditionalBufferFormat => GcnBufferDescriptor.DecodeAdditionalFormat;
    public bool TryNormalizeBuffer(Span<uint> words) => GcnBufferDescriptor.TryNormalizeOrUnbind(words);
    public Func<long> ImageNormalizationVersion => NormalizationVersion;
    public ImageDescriptorNormalizer NormalizeImageDescriptor => _normalizeImageDescriptor;
    public Vector256<uint> ImageStatisticsMask => Vector256.Create(0u, 0, 0, 0, 0, 0, GcnImageDescriptor.LodCounterBits, 0);
    public Func<ImageDimension, uint, ImageDimension> SpecializeSampledImageDimension => SampledImageDimension;
    public bool SamplerSelectedImageViews => true;

    private const uint ForceDegamma = 1u << 20;

    public uint NormalizeSamplerForSelectedView(uint word0) => word0 & ~ForceDegamma;

    public Format SelectSampledViewFormat(ReadOnlySpan<uint> image, ReadOnlySpan<uint> sampler)
    {
        if ((sampler[0] & ForceDegamma) == 0)
            return Format.Undefined;

        // Vulkan's sRGB view decodes each texel before filtering and preserves alpha.
        return GuestPixelFormats.HostFormat(new TextureDescriptorWords(image).Format) switch
        {
            Format.R8Unorm => Format.R8Srgb,
            Format.R8G8Unorm => Format.R8G8Srgb,
            Format.R8G8B8A8Unorm => Format.R8G8B8A8Srgb,
            Format.B8G8R8A8Unorm => Format.B8G8R8A8Srgb,
            Format.BC1RgbUnormBlock => Format.BC1RgbSrgbBlock,
            Format.BC1RgbaUnormBlock => Format.BC1RgbaSrgbBlock,
            Format.BC2UnormBlock => Format.BC2SrgbBlock,
            Format.BC3UnormBlock => Format.BC3SrgbBlock,
            Format.BC7UnormBlock => Format.BC7SrgbBlock,
            _ => Format.Undefined,
        };
    }

    private static ImageDimension SampledImageDimension(ImageDimension dimension, uint format)
    {
        // Keep native BC decoding and bind a single row on devices that lack compressed 1D images.
        if (GuestPixelFormats.BlockCompressedBytes((GuestPixelFormat)format) == 0)
            return dimension;

        return dimension switch
        {
            ImageDimension.Dim1D => ImageDimension.Dim1DOn2D,
            ImageDimension.Dim1DArray => ImageDimension.Dim1DArrayOn2DArray,
            _ => dimension,
        };
    }

    public uint[] NormalizeImageForResolution(ReadOnlySpan<uint> words, ShaderStage stage, ulong shaderHash, string source, bool allowPreparation) =>
        GcnImageDescriptor.Normalize(words, stage, shaderHash, source, _imageDetiler, deferPreparation: true, allowPreparation);

    public TextureRequestResolution ResolveTexture(ReadOnlySpan<uint> words, in ShaderImageShape shape,
        ulong shaderHash, int imageIndex) => GcnImageDescriptor.ResolveTexture(words, shape, shaderHash, imageIndex);

    public bool PrepareTexture(ReadOnlySpan<uint> words) => _imageDetiler?.Prepare(words) ?? true;

    public long PreparedTextureVersion => GcnSampledImageDetiler.CurrentEpoch;

    public bool IsTexturePrepared(ReadOnlySpan<uint> words, bool ordered, out ulong source, out ulong sourceBytes)
    {
        source = sourceBytes = 0;
        return _imageDetiler?.IsPrepared(words, ordered, out source, out sourceBytes) ?? true;
    }

    public bool MayCopyImage(RegisteredShader shader) => GcnImageCopy.HasCopySize(shader.CodeSizeBytes);

    public bool TryResolveImageCopy(CpuContext context, RegisteredShader shader, ReadOnlySpan<uint> userData,
        ComputeInputInfo input, Gen5ComputeSystemRegisters systemRegisters, uint x, uint y, uint z,
        out ImageRequest source, out ImageRequest destination) =>
        GcnImageCopy.TryResolve(context.Memory, shader, userData, input, systemRegisters, x, y, z, _allocate, out source, out destination);

    public RegisteredShader ReadShader(CpuContext context, ulong codeAddress, string label, ReadOnlySpan<uint> userData = default)
    {
        var binary = GcnShaderBinary.Read(context.Memory, codeAddress);
        if (label == "compute" && binary.ShaderType != 4)
            throw new InvalidDataException($"Expected a GCN compute shader, found type {binary.ShaderType}.");
        // One VS can use different vertex layouts in successive deferred draws.
        // Its fetch target belongs to this draw's SGPR snapshot, not the code address.
        var (continuation, continuationSize) = label == "vertex" ? FetchShader(context.Memory, codeAddress, userData) : default;
        return new RegisteredShader(codeAddress, binary.InfoAddress, binary.CodeSize, 0, 0, 0, 0)
        {
            Frontend = this,
            FrontendUserData = userData.ToArray(),
        } with { ContinuationAddress = continuation, ContinuationSizeBytes = continuationSize };
    }

    public RegisteredShader? ReadMergedHull(CpuContext context, ulong localAddress, ulong hullAddress, ReadOnlySpan<uint> userData)
    {
        var local = GcnShaderBinary.Read(context.Memory, localAddress);
        var hull = GcnShaderBinary.Read(context.Memory, hullAddress);
        var localUserData = userData[..Math.Min(userData.Length, GcnTessellationProgram.StageUserScalars)];
        var hullUserData = userData.Length > GcnTessellationProgram.StageUserScalars
            ? userData[GcnTessellationProgram.StageUserScalars..] : [];
        var fetch = FetchShader(context.Memory, localAddress, localUserData);
        return new RegisteredShader(localAddress, local.InfoAddress, local.CodeSize, 0, 0, hullAddress, hull.CodeSize)
        {
            Frontend = this,
            FrontendUserData = userData.ToArray(),
            AdditionalRanges = fetch.Address == 0 ? [] : [fetch],
        };
    }

    private (ulong Address, uint SizeBytes) FetchShader(ICpuMemory memory, ulong codeAddress, ReadOnlySpan<uint> userData)
    {
        var fetch = userData.Length >= 2 ? userData[0] | ((ulong)userData[1] << 32) : 0;
        if (fetch == 0 || fetch == codeAddress || (fetch & 3) != 0 || !CallsFetchShader(memory, codeAddress))
            return default;
        if (TryDecodeFetch(memory, fetch, out _, out var size, out var failure))
            return (fetch, size);
        if (GnmDiagnostics.Log)
            Console.Error.WriteLine($"[GNMMODE][TRACE] VS fetch decode failed shader=0x{codeAddress:X} target=0x{fetch:X}: {failure}");
        return default;
    }

    public bool TakesContinuationFromUserData(CpuContext context, ulong codeAddress) => CallsFetchShader(context.Memory, codeAddress);

    private static readonly Func<long> NormalizationVersion = () => GcnImageDescriptor.NormalizationVersion;

    private const uint FetchShaderCall = 0xBE802100;
    private const int FetchShaderCallWindow = 12;

    private static bool CallsFetchShader(ICpuMemory memory, ulong codeAddress)
    {
        Span<uint> words = stackalloc uint[FetchShaderCallWindow];
        return !memory.TryRead(codeAddress, MemoryMarshal.AsBytes(words)) || words.Contains(FetchShaderCall);
    }

    private const uint FetchComponents = 4;
    private const uint MubufOpcodeMask = 0x7Fu << 18;
    private const uint LoadFormatXyzw = 3u << 18;

    private static Gen5ShaderProgram WidenFetchLoads(Gen5ShaderProgram function)
    {
        static bool IsNarrowLoad(Gen5ShaderInstruction instruction) =>
            instruction.Control is Gen5BufferMemoryControl { Typed: false, DwordCount: < FetchComponents } &&
            instruction.Opcode.StartsWith("BufferLoadFormat", StringComparison.Ordinal);
        var touched = new Dictionary<uint, int>();
        for (var index = 0; index < function.Instructions.Count; index++)
            foreach (var operand in function.Instructions[index].Sources.Concat(function.Instructions[index].Destinations))
                if (operand.Kind == Gen5OperandKind.VectorRegister)
                    touched[operand.Value] = touched.ContainsKey(operand.Value) ? -1 : index;
        var instructions = function.Instructions.Select((instruction, index) =>
        {
            if (!IsNarrowLoad(instruction))
                return instruction;
            var control = (Gen5BufferMemoryControl)instruction.Control!;
            for (var register = control.VectorData + control.DwordCount; register < control.VectorData + FetchComponents; register++)
                if (register > 255 || touched.TryGetValue(register, out var owner) && owner != index)
                    return instruction;
            return instruction with
            {
                Opcode = "BufferLoadFormatXyzw",
                Words = [(instruction.Words[0] & ~MubufOpcodeMask) | LoadFormatXyzw, .. instruction.Words.Skip(1)],
                Destinations = Enumerable.Range((int)control.VectorData, (int)FetchComponents)
                    .Select(register => Gen5Operand.Vector((uint)register)).ToArray(),
                Control = control with { DwordCount = FetchComponents },
            };
        }).ToArray();
        return function with { Instructions = instructions };
    }

    public BoundedCopy? DetectWordCopy(CpuContext context, RegisteredShader shader) =>
        shader.CodeSizeBytes <= GcnWordCopy.MaximumCodeBytes &&
        GcnShaderDecoder.TryDecode(context.Memory, shader.CodeAddress, shader.CodeSizeBytes, out var program, out _)
            ? GcnWordCopy.Detect(program)
            : null;

    public bool TryDecode(CpuContext context, RegisteredShader shader, ShaderStage stage, out Gen5ShaderProgram program, out string error)
    {
        if (stage == ShaderStage.Compute && shader.IsFused)
        {
            program = default!;
            var userData = shader.FrontendUserData.Span;
            var localData = userData[..Math.Min(userData.Length, GcnTessellationProgram.StageUserScalars)];
            var hullData = userData.Length > GcnTessellationProgram.StageUserScalars
                ? userData[GcnTessellationProgram.StageUserScalars..] : [];
            if (!TryDecodeProgram(context, shader.CodeAddress, shader.CodeSizeBytes,
                    shader.AdditionalRanges is [var fetch, ..] ? fetch.Address : 0, localData, out var local, out error) ||
                !TryDecodeProgram(context, shader.ContinuationAddress, shader.ContinuationSizeBytes, 0, hullData, out var hull, out error))
                return false;
            return GcnTessellationProgram.TryJoinHull(local, hull, shader.CodeAddress, shader.ContinuationAddress, out program, out error);
        }
        if (!TryDecode(context, shader, out program, out error))
            return false;
        return stage != ShaderStage.TessellationEvaluation ||
            GcnTessellationProgram.TryPrepareDomain(program, shader.CodeAddress, out program, out error);
    }

    public bool TryDecode(CpuContext context, RegisteredShader shader, out Gen5ShaderProgram program, out string error) =>
        TryDecodeProgram(context, shader.CodeAddress, shader.CodeSizeBytes, shader.ContinuationAddress, shader.FrontendUserData.Span,
            out program, out error);

    private bool TryDecodeProgram(CpuContext context, ulong codeAddress, uint codeSize, ulong fetchAddress,
        ReadOnlySpan<uint> userData, out Gen5ShaderProgram program, out string error)
    {
        if (!GcnShaderDecoder.TryDecode(context.Memory, codeAddress, codeSize, out program, out error))
            return false;
        if (!userData.IsEmpty)
            program = GcnShaderDecoder.WithVolumeImages(program, context.Memory, userData);
        // Pixel reads must see GPU-produced attachments, not stale guest buffer bytes.
        var sampledLoads = program.Instructions.Any(instruction => instruction.Control is Gen5ExportControl { Target: <= 8 });
        var call = program.Instructions.Take(6).FirstOrDefault(instruction => instruction.Opcode == "SSwappcB64");
        if (call is not null)
        {
            if (call.Sources is not [{ Kind: Gen5OperandKind.ScalarRegister, Value: 0 }] ||
                call.Destinations is not [{ Kind: Gen5OperandKind.ScalarRegister, Value: 0 }])
            {
                error = $"unsupported-gcn-vertex-call-registers pc=0x{call.Pc:X}";
                return false;
            }
            if (fetchAddress == 0 || !TryDecodeFetch(context.Memory,
                    fetchAddress, out var function, out _, out error))
            {
                error = $"gcn-vertex-fetch-unresolved call=0x{call.Pc:X} target=0x{fetchAddress:X} {error}";
                return false;
            }
            function = WidenFetchLoads(function);
            Gen5ShaderInstruction[] registers = [.. program.Instructions, .. function.Instructions];
            var callPc = call.Pc;
            if (!GcnAluLowering.TryLower(program, registers, out program, out error) ||
                !GcnAluLowering.TryLower(function, registers, out function, out error))
                return false;
            if (!GcnStorageImageLowering.TryLower(function, out function, out error))
                return false;
            // The generic shader-call linker understands return-address handoff
            // and local branches. PS4's fetch address is already resolved from
            // the GNM user registers, rather than read from a shader-call table.
            var used = new bool[104];
            foreach (var instruction in program.Instructions.Concat(function.Instructions))
            {
                foreach (var operand in instruction.Sources.Concat(instruction.Destinations))
                    if (operand.Kind == Gen5OperandKind.ScalarRegister && operand.Value < 104)
                        for (var i = operand.Value; i < Math.Min(104, operand.Value + instruction.DestinationWidth); i++)
                            used[i] = true;
            }
            var argumentRegister = -1;
            for (var candidate = 102; candidate >= 2; candidate -= 2)
                if (!used[candidate] && !used[candidate + 1])
                {
                    argumentRegister = candidate;
                    break;
                }
            if (argumentRegister < 0)
            {
                error = "gcn-vertex-fetch-no-free-argument-register-pair";
                return false;
            }
            if (!GcnStorageImageLowering.TryLower(program, out program, out error, sampledLoads))
                return false;
            call = program.Instructions.First(instruction => instruction.Opcode == "SSwappcB64" && instruction.ProgramOffset == callPc);
            var site = new ShaderCallSite(call.Pc, 0, (uint)argumentRegister, 0,
                codeAddress + call.ProgramOffset + (uint)call.Words.Count * 4,
                [new ShaderCallTarget(fetchAddress, 0, function)]);
            try
            {
                var linked = Gen5ShaderCallLinker.Link(program, [site]);
                program = linked with
                {
                    VertexIndexRegister = 0,
                    InstanceIndexRegisters = [1, 2, 3],
                    // The draw selects one fetch target before compilation. Its descriptors
                    // can use ordinary resource tracking instead of generic call dispatch.
                    FunctionBufferAccesses = new HashSet<uint>(),
                    Instructions = linked.Instructions.Select(instruction => instruction.Control switch
                    {
                        ShaderCallMatchControl => instruction with
                        {
                            Encoding = Gen5ShaderEncoding.Sopp,
                            Opcode = "SNop",
                            Words = [0xBF800000],
                            Control = null,
                        },
                        // The single target always matches; its dispatch fault is unreachable.
                        ShaderCallFaultControl => instruction with { Control = null },
                        _ => instruction,
                    }).ToArray(),
                };
            }
            catch (InvalidOperationException exception)
            {
                error = $"gcn-vertex-fetch-link-failed {exception.Message}";
                return false;
            }
            if (GnmDiagnostics.Log)
                Console.Error.WriteLine($"[GNMMODE][GPU] Linked GCN vertex fetch shader=0x{codeAddress:X} " +
                    $"target=0x{fetchAddress:X} functionInstructions={function.Instructions.Count} " +
                    $"linkedInstructions={program.Instructions.Count} argument=s{argumentRegister}.");
            return true;
        }
        if (!GcnAluLowering.TryLower(program, program.Instructions, out program, out error) ||
            !GcnStorageImageLowering.TryLower(program, out program, out error, sampledLoads)) return false;
        program = program with { VertexIndexRegister = 0, InstanceIndexRegisters = [1, 2, 3] };
        return true;
    }
}
