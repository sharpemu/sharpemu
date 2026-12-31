// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Generic;
using System.Linq;

namespace SharpEmu.ShaderCompiler.Resources;

public enum ShaderStage : byte
{
    Unknown,
    Vertex,
    Pixel,
    Compute,
    Mesh,
    TessellationEvaluation,
}

public enum ImageNumericClass : byte
{
    Unsupported,
    Float,
    Uint,
    Sint,
    // A 64-bit unsigned view of a 64 bits per texel image; only image atomics use it.
    Uint64,
}

public enum ImageMipMode : byte
{
    None,
    DynamicStorage,
}

// The identity dword selection with every component in place.
public static class DescriptorConstants
{
    public const uint IdentityDestinationSelect = 4 | (5 << 3) | (6 << 6) | (7 << 9);
    public const uint IdentityImageSwizzle = 0xFAC;
    public const uint InvalidFormat = 0;
    public const uint IndirectMapPointer = 1u << 31;
    // A dense storage table uses IndirectMappingOffset as the first key in bytes.
    public const uint DenseImageTable = uint.MaxValue;
    public const uint NoIndex = uint.MaxValue;
}

// One buffer resource of a program and how the program uses it.
public sealed class BufferResource
{
    public uint Source { get; set; }
    public uint FirstUsePc { get; set; }
    public uint MaxByteExtent { get; set; }
    public uint DescriptorFormat { get; set; } = DescriptorConstants.InvalidFormat;
    public uint DescriptorSwizzle { get; set; } = DescriptorConstants.IdentityDestinationSelect;
    public uint ImageAlias { get; set; } = DescriptorConstants.NoIndex;
    public bool Read { get; set; }
    public bool Written { get; set; }
    public bool Atomic { get; set; }
    public bool Formatted { get; set; }
    // The shader data dword with the V#'s word 3, or with bits 2 to 33 of its base when the module reports its pages.
    public int FormatSlot { get; set; } = -1;
    public bool ReportsPages => Written && !Formatted && FormatSlot >= 0;

    // Whether a module that can report the pages of this range does: the stores to a small one are taken to reach all of it.
    // The module sees it by the dword in its FormatSlot, which is zero for a range without a report.
    public static bool ReportsRange(ulong address, ulong size) => (address & 3) == 0 && (uint)(address >> 2) != 0 && size >= 1 << 20;
    public uint FormatLoadComponents { get; set; }
    public bool Scalar { get; set; }
    // The farthest MemoryAccessInfo.RecordExtent of its accesses.
    public uint RecordExtent { get; set; }
    // The shader data dword with the V#'s record count when the module checks the index of its accesses (BoundsIndexOnly).
    public int RecordSlot { get; set; } = -1;

    public bool BoundsIndexOnly(ReadOnlySpan<uint> words) => BoundsIndexOnly(RecordExtent, words[1], words[3]);

    // The V# bounds the index alone, and an access that reaches this far passes the end of its record.
    internal static bool BoundsIndexOnly(uint extent, uint word1, uint word3) =>
        (word3 >> 28 & 3) == 1 && (word1 >> 16 & 0x3FFF) is not 0 and var stride && extent > stride;

    public BufferResource Clone() => (BufferResource)MemberwiseClone();
}

// One image resource: a descriptor source with its view class, dimension and use.
public sealed class ImageResource
{
    public uint Source { get; set; }
    public uint FirstUsePc { get; set; }
    public ImageResourceClass ResourceClass { get; set; }
    public ImageNumericClass NumericClass { get; set; } = ImageNumericClass.Unsupported;
    public ImageDimension Dimension { get; set; } = ImageDimension.Unknown;
    public ImageMipMode MipMode { get; set; }
    public uint MipCount { get; set; } = 1;
    public uint ConversionFormat { get; set; } = DescriptorConstants.InvalidFormat;
    public uint ShaderSwizzle { get; set; } = DescriptorConstants.IdentityImageSwizzle;
    public bool Read { get; set; }
    public bool Written { get; set; }
    public bool Atomic { get; set; }
    // An atomic on two data dwords (compare-swap: four), which works on 64-bit texels.
    public bool Atomic64 { get; set; }
    // A float min, max or compare-swap atomic, which compares the texel as a float.
    public bool FloatAtomic { get; set; }
    // Read by an IMAGE_GATHER4 instruction (diagnostic: the hardware gathers 2D, cube and 2D-array images only).
    public bool Gather { get; set; }
    // Read by more than plain samples (a load, a gather, a query or a texel offset): a cube then keeps its faces as layers.
    public bool ReadsLayers { get; set; }
    public bool DepthCompare { get; set; }
    // A PCK load reads the image: its descriptor's 9-bit format (RawFormat) is part of the specialization, so the
    // emitter can turn the converted texel back into the raw component bits.
    public bool RawLoad { get; set; }
    // A V_CVT_PKRTZ_F16_F32 converts a texel as an unfiltered load gave it: RawFormat then names a 16-bit float format, whose
    // texels are halves already, and is 0 for any other.
    public bool NarrowedLoad { get; set; }
    public uint RawFormat { get; set; }
    // Guest compare function (0..7) evaluated in the shader for a depth-compare
    // image whose format has no Vulkan depth equivalent; -1 when not emulated.
    public int EmulatedCompareFunction { get; set; } = -1;
    // The two sampled views of a direct compare use the same guest T#.
    public int ColorCompareView { get; set; } = -1;
    public int NativeCompareView { get; set; } = -1;
    // A direct sampled view whose format can depend on the paired sampler.
    public int ViewSampler { get; set; } = -1;
    public bool Cube { get; set; }
    public bool R128 { get; set; }
    public uint IndirectRoot { get; set; } = DescriptorConstants.NoIndex;
    public uint IndirectMappingOffset { get; set; }
    public uint IndirectSearchIterations { get; set; }
    public List<uint> IndirectResources { get; set; } = [];

    public bool MipStatistics { get; set; }

    public ImageResource Clone()
    {
        var clone = (ImageResource)MemberwiseClone();
        clone.IndirectResources = [.. IndirectResources];
        return clone;
    }
}

public sealed class SamplerResource
{
    public uint Source { get; set; }
    public uint FirstUsePc { get; set; }
    public (uint Control, uint Lod, uint Filter)? ConstantState { get; init; }
    public bool ForcePointFiltering { get; set; }
    public bool DepthCompare { get; set; }

    public SamplerResource Clone() => (SamplerResource)MemberwiseClone();
}

public sealed class SampledImagePair
{
    public uint Image { get; set; }
    public uint Sampler { get; set; }
    public uint FirstUsePc { get; set; }

    public SampledImagePair Clone() => (SampledImagePair)MemberwiseClone();
}

public enum StageInputKind : byte
{
    VertexIndex,
    InstanceIndex,
    FragCoord,
    FrontFacing,
    BaryCoordSmooth,
    BaryCoordNoPerspective,
    WorkgroupId,
    LocalInvocationId,
    LocalInvocationIndex,
    GlobalInvocationId,
    Parameter,
}

public enum StageOutputKind : byte
{
    Position,
    Parameter,
    Mrt,
    Depth,
    SampleMask,
    PointSize,
    ClipDistance,
    CullDistance,
    Layer,
}

public sealed record StageInput(StageInputKind Kind, uint Location, uint ComponentCount, string DebugName, bool PerVertex);

public sealed record StageOutput(StageOutputKind Kind, uint Index, uint Location, string DebugName);

// One bounded runtime V# table lowered to a contiguous run of native buffer candidates,
// selected through a key mapping in the flattened table.
public sealed class BufferCandidateTableInfo
{
    public uint FirstCandidate { get; set; }
    public uint CandidateCount { get; set; }
    public uint MappingOffset { get; set; }
    public uint SearchIterations { get; set; }

    public BufferCandidateTableInfo Clone() => (BufferCandidateTableInfo)MemberwiseClone();
}

// The dense resource tables of a program plus the facts the pipeline layout needs.
public sealed class ShaderResourceInfo
{
    public const int MaxBuffers = 32;
    public const int MaxIndirectImageCandidates = 64;
    public const int NoScalarRegister = -1;

    public List<BufferResource> Buffers { get; set; } = [];
    public List<ImageResource> Images { get; set; } = [];
    public List<SamplerResource> Samplers { get; set; } = [];
    public List<SampledImagePair> SampledPairs { get; set; } = [];
    public List<BufferCandidateTableInfo> BufferCandidateTables { get; set; } = [];
    public uint[] ImageBindings { get; set; } = [];
    public uint[] SamplerBindings { get; set; } = [];
    public uint GetCanonicalImageBinding(uint resource) => ImageBindings.Length == 0 ? resource : ImageBindings[resource];
    public uint SamplerBinding(uint resource) => SamplerBindings.Length == 0 ? resource : SamplerBindings[resource];
    public List<StageInput> Inputs { get; set; } = [];
    public List<StageOutput> Outputs { get; set; } = [];
    public byte[] VertexFetchComponents { get; set; } = new byte[32];
    public int VertexOffsetScalarRegister { get; set; } = NoScalarRegister;
    public int InstanceOffsetScalarRegister { get; set; } = NoScalarRegister;
    public bool HasBitwiseExclusiveOr { get; set; }
    public bool UsesDeviceAddresses { get; set; }

    // A store or an atomic goes through the device-address page table: it can land on any mapped guest page.
    public bool WritesDeviceAddresses { get; set; }

    // One of them is an atomic.
    public bool CountsThroughDeviceAddresses { get; set; }

    // The program is linked with its shader calls. It can miss a function that the guest puts into a call table later.
    public bool IsLinked { get; set; }

    // Some image access reads its image or sampler from a bindless heap through descriptor set 1.
    public bool UsesBindlessHeap { get; set; }

    // The host indexes sampled image arrays with a non-uniform index, so an access over several candidate
    // descriptors of one class can pick its element at run time instead of one case per candidate.
    public bool NonUniformImageIndexing { get; set; }

    // The heap views of those accesses (ShaderResourcePlan.HeapRecordSources); the layout carries where each one's
    // elements are as shader data (BindingLayout.HeapViewsDword).
    public uint HeapViewCount { get; set; }

    // Some image access reads its image or sampler through a linked callee's record argument (see CallRecordSelector).
    public bool UsesCallRecords { get; set; }

    // A call that reaches a callee the program does not hold marks it (CallMarks).
    public bool UsesCallMarks { get; set; }

    // The program reads device addresses through the compact lowering (it has shader calls, or CompactMemoryAccessPolicy
    // chose it): it binds DescriptorBindingKind.DeviceAddressFallback.
    public bool UsesDeviceAddressFallback { get; set; }

    // Some access indexes a buffer binding (idxen): the layout carries every buffer binding's V# stride as shader data
    // (BindingLayout.BufferStridesDword), which the access multiplies the index by.
    public bool UsesIndexedBuffers { get; set; }

    // Storage images take their destination select from shader data (RuntimeImageSwizzle); the layout carries the store
    // channel map of each written one (BindingLayout.StorageImageSwizzlesDword).
    public bool UsesRuntimeImageSwizzles { get; set; }

    public ShaderResourceInfo Clone() => new()
    {
        Buffers = Buffers.Select(buffer => buffer.Clone()).ToList(),
        Images = Images.Select(image => image.Clone()).ToList(),
        Samplers = Samplers.Select(sampler => sampler.Clone()).ToList(),
        SampledPairs = SampledPairs.Select(pair => pair.Clone()).ToList(),
        BufferCandidateTables = BufferCandidateTables.Select(table => table.Clone()).ToList(),
        ImageBindings = [.. ImageBindings],
        SamplerBindings = [.. SamplerBindings],
        Inputs = [.. Inputs],
        Outputs = [.. Outputs],
        VertexFetchComponents = (byte[])VertexFetchComponents.Clone(),
        VertexOffsetScalarRegister = VertexOffsetScalarRegister,
        InstanceOffsetScalarRegister = InstanceOffsetScalarRegister,
        HasBitwiseExclusiveOr = HasBitwiseExclusiveOr,
        UsesDeviceAddresses = UsesDeviceAddresses,
        WritesDeviceAddresses = WritesDeviceAddresses,
        CountsThroughDeviceAddresses = CountsThroughDeviceAddresses,
        IsLinked = IsLinked,
        UsesBindlessHeap = UsesBindlessHeap,
        NonUniformImageIndexing = NonUniformImageIndexing,
        HeapViewCount = HeapViewCount,
        UsesCallRecords = UsesCallRecords,
        UsesCallMarks = UsesCallMarks,
        UsesDeviceAddressFallback = UsesDeviceAddressFallback,
        UsesIndexedBuffers = UsesIndexedBuffers,
        UsesRuntimeImageSwizzles = UsesRuntimeImageSwizzles,
    };
}

// A material-table key that selects one of several heap descriptors at run time.
public sealed record IndirectImageSelector(
    uint MaterialSource,
    uint HeapSource,
    uint SelectorStride,
    uint SelectorOffset,
    uint KeyArgument)
{
    public IndirectSelectorValues? SelectorValues { get; init; }

    // An inclusive upper bound the shader's own clamps prove for the selector, when one exists.
    public uint? SelectorBound { get; init; }
    public IReadOnlyList<DirectImageCandidate>? DirectCandidates { get; init; }
    public bool Dense { get; init; }
    public uint TableOffset { get; init; }
    public uint DynamicOffsetBase { get; init; }
    public uint KeyBound { get; init; }
    public WaveIndexedImageSelector? WaveIndexed { get; init; }

    // The key is selected by a value the whole wave shares (a loop counter), not by a lane's value. Such an image
    // used to read as a null image, so a table the host cannot read stays null instead of failing the program.
    public bool SharedSelector { get; init; }

    // The key read's immediate offset. The hardware adds it after the 32-bit selector offset, without wrapping.
    public uint MaterialImmediate { get; init; }
}

public sealed record DirectImageCandidate(uint Offset, uint Source);

// A wave-uniform descriptor selector. The guest derives each descriptor key from
// a set bit in one scalar mask, through a compact global index table. Keeping this
// shape explicit lets the host materialize only those keys, rather than treating a
// lane value as an unknowable descriptor address.
public sealed record WaveIndexedImageSelector(uint MaskOffset, uint IndexTableOffset, uint IndexStride);

// The graph values one descriptor is assembled from, up to eight dwords.
public sealed class DescriptorSource
{
    public ScalarValue[] Dwords { get; init; } = [];
    public uint DwordCount => (uint)Dwords.Length;
    public IndirectImageSelector? IndirectImage { get; init; }
    public HeapRecordSelector? Heap { get; init; }
    public CallRecordSelector? CallRecord { get; init; }
}

// One immediate-offset scalar read the host evaluates into the flattened table.
public sealed record ResourceTableRead(ScalarValue Value, uint FlatOffset);

// The dwords of one materialised descriptor.
public readonly record struct DescriptorWords(uint[] Dwords)
{
    public uint DwordCount => (uint)Dwords.Length;

    public static DescriptorWords Empty(uint dwordCount) => new(new uint[dwordCount]);

    public bool SameAs(DescriptorWords other) => Dwords.AsSpan().SequenceEqual(other.Dwords);
}
