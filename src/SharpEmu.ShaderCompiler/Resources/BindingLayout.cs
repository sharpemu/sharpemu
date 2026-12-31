// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Generic;
using System.Linq;
using SharpEmu.ShaderCompiler.Ir;

namespace SharpEmu.ShaderCompiler.Resources;

// The fixed binding numbers of one stage: buffers, image classes, samplers,
// and the shared buffers. A pixel stage adds Count to every number.
public enum DescriptorBindingKind : uint
{
    Buffers = 0,
    Samplers = BindingLayout.FirstImageBinding + BindingLayout.ImageBindingCount,
    GlobalDataShare,
    DeviceAddressPageTable,
    FaultBuffer,
    FlattenedResourceTable,
    ShaderData,
    MipStatistics,
    Count,

    // Only programs linked with run-time call records bind these; they are numbered past both stages' bindings, so theirs stay.
    CallRecords = 2 * Count,
    CallMarks,

    // Only programs with shader calls bind this: the readable address their branchless device-address loads read for an
    // access they do not make.
    DeviceAddressFallback,
    ImageAtomicLocks,

    // Only compute programs whose LDS does not fit the device's shared memory bind this: the slots that hold it
    // (LocalDataShareSpill).
    LocalDataShareSpill,

    // Only compute programs that report what they store to (BufferResource.ReportsPages) bind this: one bit per block of guest memory
    // (BindingLayout.StoredBlockBits).
    StoredPages,
}

// Thirty-two dwords of push data shared by the stages of one pipeline.
public static class PushData
{
    public const uint DwordCount = 32;
    public const uint ByteSize = DwordCount * sizeof(uint);
    public const uint NoStart = uint.MaxValue;

    public static bool CanFit(uint start, uint size) => size != 0 && start <= DwordCount && size <= DwordCount - start;

    public static uint StartFor(uint cursor, uint size) => CanFit(cursor, size) ? cursor : NoStart;

    // The start of data placed at the top of the range, when it fits above cursor: it depends on the data's size alone, so
    // the stage that takes it (a graphics pipeline's vertex or mesh stage, after its pixel stage) has one place whichever
    // stage comes before it. NoStart when it does not fit, exactly where StartFor finds no room.
    public static uint TopFor(uint cursor, uint size) => CanFit(cursor, size) ? DwordCount - size : NoStart;
}

// Uniform: the host binds the words as a uniform buffer, which a driver can read as constants of the program.
public sealed record DescriptorBinding(DescriptorBindingKind Kind, IReadOnlyList<uint> Resources, bool Uniform = false);

// Which binding an image resource occupies: its class, numeric class and dimension.
public static class ImageDescriptorBinding
{
    private const uint SampledFloatBinding = 1;
    private const uint SampledUintBinding = 8;
    private const uint SampledSintBinding = 15;
    private const uint StorageFloatBinding = 22;
    private const uint StorageUintBinding = 27;
    private const uint AtomicUintBinding = 32;
    private const uint SampledCubeFloatBinding = 37;
    private const uint SampledCubeUintBinding = 38;
    private const uint SampledCubeSintBinding = 39;
    private const uint StorageCubeFloatBinding = 40;
    private const uint StorageCubeUintBinding = 41;
    private const uint AtomicCubeUintBinding = 42;
    // Depth-reference sampling gets its own arrays: validation checks every element
    // of an array sampled with Dref, so sharing one with color images reports them.
    private const uint SampledCompare2DBinding = 43;
    private const uint SampledCompare2DArrayBinding = 44;
    private const uint SampledCompareCubeBinding = 45;
    // Atomics on 64-bit texels declare their images with another format, so they get arrays of their own.
    private const uint Atomic64UintBinding = 46;

    public static DescriptorBindingKind? ForImage(ImageResource image)
    {
        if (image.DepthCompare && image.ResourceClass == ImageResourceClass.Sampled && !image.Atomic &&
            image.NumericClass == ImageNumericClass.Float)
        {
            if (image.Dimension == ImageDimension.Cube)
            {
                return (DescriptorBindingKind)SampledCompareCubeBinding;
            }

            if (image.Dimension == ImageDimension.Dim2D)
            {
                return (DescriptorBindingKind)SampledCompare2DBinding;
            }

            if (image.Dimension == ImageDimension.Dim2DArray)
            {
                return (DescriptorBindingKind)SampledCompare2DArrayBinding;
            }
        }

        // A sampled cube without a cube view binds as the 2D array it reads.
        if (image.Dimension == ImageDimension.Cube || (image.Cube && image.ResourceClass == ImageResourceClass.Storage))
        {
            if (image.Dimension is not (ImageDimension.Dim2D or ImageDimension.Dim2DArray or ImageDimension.Cube))
            {
                return null;
            }

            if (image.ResourceClass == ImageResourceClass.Sampled)
            {
                if (image.Atomic)
                {
                    return null;
                }

                return image.NumericClass switch
                {
                    ImageNumericClass.Float => (DescriptorBindingKind)SampledCubeFloatBinding,
                    ImageNumericClass.Uint => (DescriptorBindingKind)SampledCubeUintBinding,
                    ImageNumericClass.Sint => (DescriptorBindingKind)SampledCubeSintBinding,
                    _ => null,
                };
            }

            if (image.ResourceClass == ImageResourceClass.Storage)
            {
                if (image.Atomic)
                {
                    return image.NumericClass == ImageNumericClass.Uint
                        ? (DescriptorBindingKind)AtomicCubeUintBinding
                        : null;
                }

                return image.NumericClass switch
                {
                    ImageNumericClass.Float => (DescriptorBindingKind)StorageCubeFloatBinding,
                    ImageNumericClass.Uint => (DescriptorBindingKind)StorageCubeUintBinding,
                    _ => null,
                };
            }

            return null;
        }

        uint baseBinding;
        var sampled = false;
        if (image.ResourceClass == ImageResourceClass.Sampled)
        {
            if (image.Atomic)
            {
                return null;
            }

            sampled = true;
            switch (image.NumericClass)
            {
                case ImageNumericClass.Float:
                    baseBinding = SampledFloatBinding;
                    break;
                case ImageNumericClass.Uint:
                    baseBinding = SampledUintBinding;
                    break;
                case ImageNumericClass.Sint:
                    baseBinding = SampledSintBinding;
                    break;
                default:
                    return null;
            }
        }
        else if (image.ResourceClass == ImageResourceClass.Storage)
        {
            if (image.Atomic)
            {
                if (image.NumericClass == ImageNumericClass.Uint64)
                {
                    baseBinding = Atomic64UintBinding;
                }
                else if (image.NumericClass != ImageNumericClass.Uint)
                {
                    return null;
                }
                else
                {
                    baseBinding = AtomicUintBinding;
                }
            }
            else
            {
                switch (image.NumericClass)
                {
                    case ImageNumericClass.Float:
                        baseBinding = StorageFloatBinding;
                        break;
                    case ImageNumericClass.Uint:
                        baseBinding = StorageUintBinding;
                        break;
                    default:
                        return null;
                }
            }
        }
        else
        {
            return null;
        }

        uint dimension;
        switch (image.Dimension)
        {
            case ImageDimension.Dim1D:
                dimension = 0;
                break;
            case ImageDimension.Dim1DArray:
                dimension = 1;
                break;
            case ImageDimension.Dim2D:
            case ImageDimension.Dim1DOn2D:
                dimension = 2;
                break;
            case ImageDimension.Dim2DArray:
            case ImageDimension.Dim1DArrayOn2DArray:
                dimension = 3;
                break;
            case ImageDimension.Dim2DMsaa:
                if (!sampled)
                {
                    return null;
                }

                dimension = 4;
                break;
            case ImageDimension.Dim2DMsaaArray:
                if (!sampled)
                {
                    return null;
                }

                dimension = 5;
                break;
            case ImageDimension.Dim3D:
                dimension = sampled ? 6u : 4u;
                break;
            default:
                return null;
        }

        return (DescriptorBindingKind)(baseBinding + dimension);
    }

    public static ImageResourceClass ResourceClass(DescriptorBindingKind kind)
    {
        var value = (uint)kind;
        if (value is >= SampledCubeFloatBinding and <= SampledCubeSintBinding or
            >= SampledCompare2DBinding and <= SampledCompareCubeBinding)
        {
            return ImageResourceClass.Sampled;
        }

        if (value is >= StorageCubeFloatBinding and <= AtomicCubeUintBinding)
        {
            return ImageResourceClass.Storage;
        }

        if (value >= BindingLayout.FirstImageBinding && value < BindingLayout.FirstStorageImageBinding)
        {
            return ImageResourceClass.Sampled;
        }

        if (value >= BindingLayout.FirstStorageImageBinding && value < (uint)DescriptorBindingKind.Samplers)
        {
            return ImageResourceClass.Storage;
        }

        return ImageResourceClass.None;
    }

    public static uint ArrayIndex(DescriptorBindingKind kind) => (uint)kind - BindingLayout.FirstImageBinding;

    private static readonly ImageDimension[] SampledDimensions =
    [
        ImageDimension.Dim1D, ImageDimension.Dim1DArray, ImageDimension.Dim2D, ImageDimension.Dim2DArray,
        ImageDimension.Dim2DMsaa, ImageDimension.Dim2DMsaaArray, ImageDimension.Dim3D,
    ];

    private static readonly ImageDimension[] StorageDimensions =
    [
        ImageDimension.Dim1D, ImageDimension.Dim1DArray, ImageDimension.Dim2D, ImageDimension.Dim2DArray, ImageDimension.Dim3D,
    ];

    // The class, numeric class and dimension an image binding kind declares.
    public static (ImageResourceClass ResourceClass, ImageNumericClass NumericClass, ImageDimension Dimension, bool Atomic) Describe(DescriptorBindingKind kind)
    {
        var index = (uint)kind;
        switch (index)
        {
            case SampledCompare2DBinding:
                return (ImageResourceClass.Sampled, ImageNumericClass.Float, ImageDimension.Dim2D, false);
            case SampledCompare2DArrayBinding:
                return (ImageResourceClass.Sampled, ImageNumericClass.Float, ImageDimension.Dim2DArray, false);
            case SampledCompareCubeBinding:
                return (ImageResourceClass.Sampled, ImageNumericClass.Float, ImageDimension.Cube, false);
        }

        if (index is >= SampledCubeFloatBinding and <= SampledCubeSintBinding)
        {
            var numericClass = index switch
            {
                SampledCubeFloatBinding => ImageNumericClass.Float,
                SampledCubeUintBinding => ImageNumericClass.Uint,
                _ => ImageNumericClass.Sint,
            };
            return (ImageResourceClass.Sampled, numericClass, ImageDimension.Cube, false);
        }

        if (index is >= StorageCubeFloatBinding and <= StorageCubeUintBinding)
        {
            return (ImageResourceClass.Storage,
                index == StorageCubeFloatBinding ? ImageNumericClass.Float : ImageNumericClass.Uint,
                ImageDimension.Dim2DArray, false);
        }

        if (index == AtomicCubeUintBinding)
        {
            return (ImageResourceClass.Storage, ImageNumericClass.Uint, ImageDimension.Dim2DArray, true);
        }

        if (index >= SampledFloatBinding && index < StorageFloatBinding)
        {
            var offset = index - SampledFloatBinding;
            var numericClass = (offset / 7) switch { 0 => ImageNumericClass.Float, 1 => ImageNumericClass.Uint, _ => ImageNumericClass.Sint };
            return (ImageResourceClass.Sampled, numericClass, SampledDimensions[offset % 7], false);
        }

        if (index >= StorageFloatBinding && index < AtomicUintBinding)
        {
            var offset = index - StorageFloatBinding;
            return (ImageResourceClass.Storage, offset / 5 == 0 ? ImageNumericClass.Float : ImageNumericClass.Uint, StorageDimensions[offset % 5], false);
        }

        if (index >= Atomic64UintBinding && index < (uint)DescriptorBindingKind.Samplers)
        {
            return (ImageResourceClass.Storage, ImageNumericClass.Uint64, StorageDimensions[index - Atomic64UintBinding], true);
        }

        if (index >= AtomicUintBinding && index < (uint)DescriptorBindingKind.Samplers)
        {
            return (ImageResourceClass.Storage, ImageNumericClass.Uint, StorageDimensions[index - AtomicUintBinding], true);
        }

        return (ImageResourceClass.None, ImageNumericClass.Unsupported, ImageDimension.Unknown, false);
    }
}

// The descriptor set layout of one compiled program and its push data: user-data
// registers, the shader base, packed memory offsets, and optional dispatch limits.
public sealed class BindingLayout : IEquatable<BindingLayout>
{
    public const uint FirstImageBinding = 1;
    public const uint FirstStorageImageBinding = 22;
    public const uint ImageBindingCount = 50;
    public const uint NoShaderBase = uint.MaxValue;
    public const uint ShaderBaseDwordCount = 2;
    // The size of a block of StoredPages, as a power of two.
    public const int StoredBlockBits = 8;
    private const int ScalarRegisterCount = 256;

    public uint PushDataStartDword { get; init; } = PushData.NoStart;
    public uint AllocationCursor { get; init; }

    // The shader data takes the top of the push range when it fits above the cursor (PushData.TopFor), not the cursor's
    // place; the allocation cursor is then the start it took, or the end of the range when it did not fit.
    public bool PushDataAtTop { get; init; }
    public uint ShaderBaseDword { get; init; } = NoShaderBase;
    public uint MemoryOffsetDword { get; init; }
    public uint MemoryOffsetCount { get; init; }
    public bool UsesBufferLengths { get; init; }
    public bool UsesDispatchThreadLimits { get; init; }
    public bool UsesTessellationData { get; init; }
    public bool UsesMeshDrawParameters { get; init; }
    public bool UsesObjectId { get; init; }
    public bool UsesQuadCoverage { get; init; }

    // The mesh program keeps its local data share in MeshLocalDataPool, whose address follows the draw parameters.
    public bool UsesMeshLocalDataPool { get; init; }
    public bool UsesTableBlock { get; init; }
    public bool UsesTableAddress { get; init; }
    public bool UsesFlattenedTable { get; init; }
    public uint BufferCount { get; init; }

    // The distinct nonzero arguments of the module's call records (Gen5ShaderCallLinker.CallEntryArguments), two dwords each.
    public uint CallArgumentCount { get; init; }

    // The addresses of the module's callees (Gen5ShaderCallLinker.CallTargets), two dwords each.
    public uint CallTargetCount { get; init; }

    // The V# stride of every buffer binding, two to a dword (16 bits each), when some access indexes its buffer
    // (ShaderResourceInfo.UsesIndexedBuffers); otherwise none.
    public uint BufferStrideCount { get; init; }

    // The store channel map (RuntimeImageSwizzle.StoreChannelMap) of every written image that takes its destination select
    // from shader data (ShaderResourceInfo.UsesRuntimeImageSwizzles), in image order, two to a dword (16 bits each).
    public uint StorageImageSwizzleCount { get; init; }
    public uint CompareSamplerCount { get; init; }
    public uint CompareImageCount { get; init; }
    public uint BufferFormatCount { get; init; }
    // The program reads bindless heap records through descriptor set 1 (see BindlessHeap).
    public bool UsesBindlessHeap { get; init; }

    // Where the elements of each heap view of the program are for the draw (HeapView), two dwords each.
    public uint HeapViewCount { get; init; }
    public IReadOnlyList<uint> UserDataRegisters { get; init; } = [];
    public IReadOnlyList<DescriptorBinding> Descriptors
    {
        get;
        init
        {
            field = value;
            (_lowKinds, _highKinds) = (0, 0);
            foreach (var binding in value)
            {
                ref var kinds = ref (uint)binding.Kind < 64 ? ref _lowKinds : ref _highKinds;
                kinds |= 1UL << (int)((uint)binding.Kind & 63);
            }
        }
    } = [];

    // The kinds Descriptors holds, one bit each: most of the kinds a stage is asked for are absent.
    private readonly ulong _lowKinds, _highKinds;

    // Out-of-range loads read up to five consecutive zero words from the aligned header.
    public const int TableFlattenedLengthDword = 7;
    public const uint TableBlockHeaderDwords = TableFlattenedLengthDword + 1;
    public const uint TableBufferDwords = 4;

    public static void WriteTableHeader(Span<uint> block, uint length)
    {
        block[..TableFlattenedLengthDword].Clear();
        block[TableFlattenedLengthDword] = length;
    }

    public uint TableBlockDword => UsesTableAddress ? TableAddressDword : MemoryOffsetDword;

    public uint TableFlattenedDword => UsesTableAddress ? 0 : TableBlockHeaderDwords + BufferCount * TableBufferDwords;

    public uint BufferLengthsDword => MemoryOffsetDword + (UsesTableBlock ? 2u : (MemoryOffsetCount + 3) / 4);

    public uint DispatchThreadLimitsDword => BufferLengthsDword + (UsesBufferLengths ? MemoryOffsetCount : 0);

    public uint MipStatisticsCount { get; init; }

    public uint TessellationDataDword => DispatchThreadLimitsDword + (UsesDispatchThreadLimits ? 3u : 0u);

    public uint MipStatisticsDword => TessellationDataDword + (UsesTessellationData ? Gen5TessellationData.DwordCount : 0u);

    public uint MeshDrawParametersDword => MipStatisticsDword + MipStatisticsCount;

    public const uint MeshDrawParameterCount = 7;

    public uint MeshLocalDataPoolDword => MeshDrawParametersDword + (UsesMeshDrawParameters ? MeshDrawParameterCount : 0u);

    public uint CallArgumentsDword => MeshLocalDataPoolDword + (UsesMeshLocalDataPool ? 1u : 0u);

    public uint CallTargetsDword => CallArgumentsDword + CallArgumentCount * 2;

    public uint BufferStridesDword => CallTargetsDword + CallTargetCount * 2;

    public uint StorageImageSwizzlesDword => BufferStridesDword + (BufferStrideCount + 1) / 2;

    public uint CompareSamplersDword => StorageImageSwizzlesDword + (StorageImageSwizzleCount + 1) / 2;
    public uint CompareImagesDword => CompareSamplersDword + (CompareSamplerCount + 7) / 8;
    public uint BufferFormatsDword => CompareImagesDword + (CompareImageCount + 31) / 32;
    public uint HeapViewsDword => _heapViewsDword != 0 ? _heapViewsDword - 1 : (_heapViewsDword = BufferFormatsDword + BufferFormatCount + 1) - 1;

    // One more than HeapViewsDword once it was asked for: every bound stage of every draw asks several times, and it sums the
    // whole layout.
    private uint _heapViewsDword;

    // The draw's VGT_OBJECT_ID of a pixel program that writes the ObjPrimID output.
    public uint ObjectIdDword => HeapViewsDword + HeapViewCount * HeapView.DwordCount;

    // The samples each pixel of a quad keeps, a byte per pixel.
    public uint QuadCoverageDword => ObjectIdDword + (UsesObjectId ? 1u : 0u);

    public uint TableAddressDword => QuadCoverageDword + (UsesQuadCoverage ? 1u : 0u);
    public uint PositionClipPlanesDword => TableAddressDword + (UsesTableAddress ? 3u : 0u);
    public uint PositionClipPlaneCount { get; init; }
    public uint ShaderDataDwordCount => PositionClipPlanesDword + PositionClipPlaneCount * 4;

    // Word 3 of each buffer whose format the shader reads (BufferResource.FormatSlot), as the materializer reads the V#: one
    // with its type bits set, or an absent one, reads as null (word 3 zero), as the module with the word baked in did. Behind
    // them the record counts of the buffers whose index the shader checks (BufferResource.RecordSlot).
    public void WriteBufferFormats(uint[] data, IReadOnlyList<BufferResource> buffers, IReadOnlyList<uint[]> descriptors)
    {
        if (BufferFormatCount == 0) return;
        for (var i = 0; i < buffers.Count; i++)
        {
            var (slot, records) = (buffers[i].FormatSlot, buffers[i].RecordSlot);
            var words = i < descriptors.Count && descriptors[i] is { Length: 4 } found && found[3] >> 30 == 0 ? found : null;
            if (slot >= 0)
                data[BufferFormatsDword + slot] = words is null ? 0 : buffers[i].ReportsPages ? ReportedBase(words) : words[3];
            if (records >= 0) data[BufferFormatsDword + records] = words is null ? 0 : words[2];
        }
    }

    private static uint ReportedBase(uint[] words) =>
        BufferResource.ReportsRange(words[0] | (ulong)(words[1] & 0xFFFF) << 32, (ulong)words[2] * Math.Max(1, words[1] >> 16 & 0x3FFF))
            ? words[0] >> 2 | words[1] << 30 : 0;

    public bool UsesPushData => PushDataStartDword != PushData.NoStart;

    public bool UsesShaderBase => ShaderBaseDword != NoShaderBase;

    // The push data start this layout takes after cursor: a permutation serves a stage whose cursor gives its own start.
    // Tessellation runtime data never takes push data.
    public uint PushStartFor(uint cursor) =>
        UsesTessellationData ? PushData.NoStart
        : PushDataAtTop ? PushData.TopFor(cursor, ShaderDataDwordCount)
        : PushData.StartFor(cursor, ShaderDataDwordCount);

    public void AdvancePushData(ref uint cursor)
    {
        if (UsesPushData)
        {
            cursor = PushDataStartDword + ShaderDataDwordCount;
        }
    }

    public static uint NativeBindingIndex(ShaderStage stage, DescriptorBindingKind kind) =>
        (uint)kind + (stage == ShaderStage.Pixel ? (uint)DescriptorBindingKind.Count : 0);

    // Called for every bound stage of every draw: an indexed loop allocates no closure or enumerator.
    public DescriptorBinding? Find(DescriptorBindingKind kind)
    {
        if ((((uint)kind < 64 ? _lowKinds : _highKinds) & (1UL << (int)((uint)kind & 63))) == 0)
        {
            return null;
        }

        var descriptors = Descriptors;
        for (var index = 0; index < descriptors.Count; index++)
        {
            if (descriptors[index].Kind == kind)
            {
                return descriptors[index];
            }
        }

        return null;
    }

    // The user-data registers live at program entry: those some path reads before it
    // writes them, found by liveness over the control-flow graph, in ascending order.
    public static IReadOnlyList<uint> CollectUserDataRegisters(Gen5ShaderProgram program, uint userDataBase, uint userDataCount,
        ulong excludedUserDataRegisters = 0)
    {
        var controlFlow = IrControlFlowGraph.Build(program.Instructions, Gen5IrBranchResolver.Instance);
        var blockCount = controlFlow.Blocks.Count;
        var uses = new bool[blockCount][];
        var definitions = new bool[blockCount][];
        for (var block = 0; block < blockCount; block++)
        {
            uses[block] = new bool[ScalarRegisterCount];
            definitions[block] = new bool[ScalarRegisterCount];
        }

        foreach (var instruction in program.Instructions)
        {
            var block = controlFlow.BlockOf(instruction.Pc);
            if (block >= 0)
            {
                RecordUsesAndDefinitions(instruction, uses[block], definitions[block]);
            }
        }

        // live-in = uses | (live-out & registers the block does not define), to a fixpoint on bit sets.
        const int Words = ScalarRegisterCount / 64;
        var useBits = new ulong[blockCount * Words];
        var passBits = new ulong[blockCount * Words];
        var liveIn = new ulong[blockCount * Words];
        for (var block = 0; block < blockCount; block++)
        {
            for (var register = 0; register < ScalarRegisterCount; register++)
            {
                var bit = 1UL << (register & 63);
                if (uses[block][register])
                    useBits[block * Words + (register >> 6)] |= bit;
                if (!definitions[block][register])
                    passBits[block * Words + (register >> 6)] |= bit;
            }
        }

        var changed = blockCount != 0;
        while (changed)
        {
            changed = false;
            for (var block = blockCount - 1; block >= 0; block--)
            {
                for (var word = 0; word < Words; word++)
                {
                    var liveOut = 0UL;
                    foreach (var successor in controlFlow.Successors[block])
                    {
                        liveOut |= liveIn[successor * Words + word];
                    }

                    var index = block * Words + word;
                    var live = useBits[index] | (liveOut & passBits[index]);
                    if (live != liveIn[index])
                    {
                        liveIn[index] = live;
                        changed = true;
                    }
                }
            }
        }

        var registers = new List<uint>();
        for (uint index = 0; index < userDataCount && blockCount != 0; index++)
        {
            var register = userDataBase + index;
            if (register < ScalarRegisterCount && (liveIn[register >> 6] & (1UL << (int)(register & 63))) != 0 &&
                (register >= 64 || (excludedUserDataRegisters & (1UL << (int)register)) == 0))
            {
                registers.Add(register);
            }
        }

        return registers;
    }

    // Reads count as uses only before the block defines the register: scalar sources at
    // their width plus the descriptor, address and offset registers of memory instructions.
    private static void RecordUsesAndDefinitions(Gen5ShaderInstruction instruction, bool[] uses, bool[] definitions)
    {
        void Use(uint register, uint count)
        {
            for (uint index = 0; index < count; index++)
            {
                if (register + index < ScalarRegisterCount && !definitions[register + index])
                {
                    uses[register + index] = true;
                }
            }
        }

        var width = instruction.Opcode.Contains("64", StringComparison.Ordinal) ? 2u : 1u;
        foreach (var source in instruction.Sources)
        {
            if (source.Kind == Gen5OperandKind.ScalarRegister)
            {
                Use(source.Value, width);
            }
        }

        // Include prior destination values for partial updates and conditional moves.
        // SOPK comparisons read the destination field without writing it.
        var comparesDestination = instruction.Encoding == Gen5ShaderEncoding.Sopk &&
            instruction.Opcode.StartsWith("SCmpk", StringComparison.Ordinal);
        if (comparesDestination ||
            instruction.Opcode is "SBitset0B32" or "SBitset1B32" or "SCmovB64" ||
            instruction.Encoding == Gen5ShaderEncoding.Sopk && instruction.Opcode is "SAddkI32" or "SMulkI32" or "SCmovkI32")
        {
            foreach (var destination in instruction.Destinations)
            {
                if (destination.Kind == Gen5OperandKind.ScalarRegister)
                {
                    Use(destination.Value, instruction.Opcode == "SCmovB64" ? 2u : 1u);
                }
            }
        }

        if (comparesDestination)
        {
            return;
        }

        switch (instruction.Control)
        {
            case Gen5ImageControl image:
                Use(image.ScalarResource, 8);
                if (instruction.Opcode.StartsWith("ImageSample", StringComparison.Ordinal) ||
                    instruction.Opcode.StartsWith("ImageGather", StringComparison.Ordinal))
                {
                    Use(image.ScalarSampler, 4);
                }

                break;
            case Gen5ScalarMemoryControl scalar:
                if (instruction.Sources.Count != 0 && instruction.Sources[0].Kind == Gen5OperandKind.ScalarRegister)
                {
                    Use(instruction.Sources[0].Value, instruction.Opcode.StartsWith("SBufferLoad", StringComparison.Ordinal) ? 4u : 2u);
                }

                if (scalar.DynamicOffsetRegister is { } offsetRegister)
                {
                    Use(offsetRegister, 1);
                }

                break;
            case Gen5GlobalMemoryControl global when global.ScalarAddress < 255:
                Use(global.ScalarAddress, 2);
                break;
            case Gen5BufferMemoryControl buffer:
                Use(buffer.ScalarResource, 4);
                break;
        }

        // A record that lists every written register defines each once; a single listed
        // register of a multiword instruction defines the whole width.
        var scalarDestinations = instruction.Destinations.Where(destination => destination.Kind == Gen5OperandKind.ScalarRegister).ToList();
        if (scalarDestinations.Count == 0)
        {
            return;
        }

        if (instruction.Control is Gen5ScalarMemoryControl memory)
        {
            var first = scalarDestinations.Min(destination => destination.Value);
            var count = Math.Max(memory.DestinationCount, (uint)scalarDestinations.Count);
            for (uint index = 0; index < count && first + index < ScalarRegisterCount; index++)
            {
                definitions[first + index] = true;
            }

            return;
        }

        // A vector compare or carry writes a lane mask: one SGPR in a wave32 wave.
        var perDestination = scalarDestinations.Count > 1 || instruction.Encoding is Gen5ShaderEncoding.Vopc or
            Gen5ShaderEncoding.Vop3 ? 1u : instruction.DestinationWidth;
        foreach (var destination in scalarDestinations)
        {
            for (uint index = 0; index < perDestination && destination.Value + index < ScalarRegisterCount; index++)
            {
                definitions[destination.Value + index] = true;
            }
        }
    }

    public static bool UsesGlobalDataShare(Gen5ShaderProgram program) =>
        program.Instructions.Any(instruction => instruction.Control is Gen5DataShareControl { Gds: true });

    // A linked call's return address is the shader base plus the call's offset.
    public static bool ReadsShaderBase(Gen5ShaderProgram program) =>
        program.Instructions.Any(instruction => instruction.Opcode == "SGetpcB64" || instruction.Control is ShaderCallEntryControl);

    public static uint CountCallArguments(Gen5ShaderProgram program) =>
        (uint)Gen5ShaderCallLinker.CallEntryArguments(program).Length;

    public static uint CountCallTargets(Gen5ShaderProgram program) =>
        (uint)Gen5ShaderCallLinker.CallTargets(program).Length;

    // The words every device takes in one uniform buffer (maxUniformBufferRange is at least 16 KiB).
    public const uint UniformWordLimit = (16 << 10) / sizeof(uint);

    // Allocates one program's bindings: buffers, image groups (one element per mip for a
    // dynamic-mip storage image), samplers, shared buffers, push data or its fallback.
    public static BindingLayout Allocate(
        ShaderResourceInfo info,
        IReadOnlyList<uint> userDataRegisters,
        bool usesGlobalDataShare,
        bool usesFlattenedTable,
        bool usesShaderBase,
        uint pushDataStartDword = 0,
        bool usesDispatchThreadLimits = false,
        bool usesMeshDrawParameters = false,
        uint callArgumentCount = 0,
        uint callTargetCount = 0,
        bool pushDataAtTop = false,
        bool tableBlock = false,
        bool usesBufferLengths = false,
        bool usesTessellationData = false,
        bool usesObjectId = false,
        bool usesLocalDataShareSpill = false,
        bool usesQuadCoverage = false,
        bool uniformShaderData = false,
        bool uniformFlattenedTable = false,
        bool tableAddress = false,
        bool usesMeshLocalDataPool = false,
        uint positionClipPlaneCount = 0)
    {
        var flattened = usesFlattenedTable || info.Images.Any(image => image.IndirectSearchIterations is not (0 or DescriptorConstants.DenseImageTable));
        var usesTableBlock = tableBlock && (info.Buffers.Count != 0 || flattened);
        tableAddress = tableAddress && flattened && !usesTableBlock && !uniformFlattenedTable;
        var shaderBaseDword = usesShaderBase ? (uint)userDataRegisters.Count : NoShaderBase;
        var memoryOffsetDword = (uint)userDataRegisters.Count + (usesShaderBase ? ShaderBaseDwordCount : 0);
        var memoryOffsetCount = usesTableBlock ? 0u : (uint)info.Buffers.Count;
        var mipStatisticsCount = info.Images.Any(static image => image.MipStatistics) ? (uint)info.Images.Count : 0u;
        usesBufferLengths &= memoryOffsetCount != 0 && !usesTableBlock;
        var bufferStrideCount = info.UsesIndexedBuffers ? (uint)info.Buffers.Count : 0u;
        var storageImageSwizzleCount = info.UsesRuntimeImageSwizzles ? RuntimeImageSwizzle.SlotCount(info.Images) : 0u;
        var compareSamplerCount = info.Images.Any(image => image.EmulatedCompareFunction == RuntimeDepthCompare.SamplerFunction)
            ? (uint)info.Samplers.Count : 0;
        var compareImageCount = info.Images.Any(image => image.ColorCompareView >= 0) ? (uint)info.Images.Count : 0;
        var bufferFormatCount = (uint)(info.Buffers.Count(buffer => buffer.FormatSlot >= 0) + info.Buffers.Count(buffer => buffer.RecordSlot >= 0));
        var shaderDataDwords = memoryOffsetDword + (usesTableBlock ? 2u : (memoryOffsetCount + 3) / 4) + (usesBufferLengths ? memoryOffsetCount : 0) +
            (usesDispatchThreadLimits ? 3u : 0u) + mipStatisticsCount + (usesMeshDrawParameters ? MeshDrawParameterCount : 0u) +
            (usesMeshLocalDataPool ? 1u : 0u) + (usesTessellationData ? Gen5TessellationData.DwordCount : 0u) + callArgumentCount * 2 + callTargetCount * 2 +
            (bufferStrideCount + 1) / 2 + (storageImageSwizzleCount + 1) / 2 +
            (compareSamplerCount + 7) / 8 + (compareImageCount + 31) / 32 + bufferFormatCount + info.HeapViewCount * HeapView.DwordCount +
            (usesObjectId ? 1u : 0u) + (usesQuadCoverage ? 1u : 0u) + (tableAddress ? 3u : 0u) + positionClipPlaneCount * 4;
        var pushStart = usesTessellationData ? PushData.NoStart
            : pushDataAtTop ? PushData.TopFor(pushDataStartDword, shaderDataDwords)
            : PushData.StartFor(pushDataStartDword, shaderDataDwords);
        var descriptors = new List<DescriptorBinding>();
        if (info.Buffers.Count != 0 && !usesTableBlock)
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.Buffers, Enumerable.Range(0, info.Buffers.Count).Select(index => (uint)index).ToArray()));
        }

        var imageGroups = new List<uint>[ImageBindingCount];
        for (var index = 0; index < info.Images.Count; index++)
        {
            if (info.GetCanonicalImageBinding((uint)index) != index) continue;
            var image = info.Images[index];
            var kind = ImageDescriptorBinding.ForImage(image);
            if (kind is null)
            {
                throw new ResourcePlanException(
                    $"shader binding layout failed: image {index} has an invalid binding class " +
                    $"(class={image.ResourceClass} numeric={image.NumericClass} dimension={image.Dimension} atomic={image.Atomic} " +
                    $"cube={image.Cube} depth_compare={image.DepthCompare})");
            }

            var group = ImageDescriptorBinding.ArrayIndex(kind.Value);
            if (group >= ImageBindingCount)
            {
                throw new ResourcePlanException($"shader binding layout failed: image {index} has an unmapped binding class");
            }

            var dynamic = image.MipMode == ImageMipMode.DynamicStorage;
            var count = dynamic ? image.MipCount : 1;
            if (count == 0 || (!dynamic && image.MipCount != 1))
            {
                throw new ResourcePlanException($"shader binding layout failed: image {index} has invalid specialized mip count {image.MipCount}");
            }

            imageGroups[group] ??= [];
            imageGroups[group].AddRange(Enumerable.Repeat((uint)index, (int)count));
        }

        for (var group = 0; group < imageGroups.Length; group++)
        {
            if (imageGroups[group] is { Count: > 0 } resources)
            {
                descriptors.Add(new DescriptorBinding((DescriptorBindingKind)(FirstImageBinding + group), resources));
            }
        }

        if (info.Samplers.Count != 0)
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.Samplers, Enumerable.Range(0, info.Samplers.Count)
                .Select(index => (uint)index).Where(index => info.SamplerBinding(index) == index).ToArray()));
        }

        if (usesGlobalDataShare)
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.GlobalDataShare, []));
        }

        if (info.UsesDeviceAddresses)
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.DeviceAddressPageTable, []));
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.FaultBuffer, []));
        }

        if (flattened && !usesTableBlock && !tableAddress)
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.FlattenedResourceTable, [], uniformFlattenedTable));
        }

        if (shaderDataDwords != 0 && pushStart == PushData.NoStart)
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.ShaderData, [], uniformShaderData && shaderDataDwords <= UniformWordLimit));
        }

        if (mipStatisticsCount != 0)
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.MipStatistics, []));
        }

        if (info.UsesCallRecords)
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.CallRecords, []));
        }

        if (info.Images.Any(image => image.ConversionFormat == GuestImageFormat.Format8Uint))
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.ImageAtomicLocks, []));
        }

        if (info.UsesDeviceAddressFallback)
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.DeviceAddressFallback, []));
        }

        if (info.UsesCallMarks)
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.CallMarks, []));
        }

        if (usesLocalDataShareSpill)
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.LocalDataShareSpill, []));
        }

        if (info.Buffers.Any(static buffer => buffer.ReportsPages))
        {
            descriptors.Add(new DescriptorBinding(DescriptorBindingKind.StoredPages, []));
        }

        return new BindingLayout
        {
            PushDataStartDword = pushStart,
            AllocationCursor = !pushDataAtTop ? pushDataStartDword : pushStart != PushData.NoStart ? pushStart : PushData.DwordCount,
            PushDataAtTop = pushDataAtTop,
            ShaderBaseDword = shaderBaseDword,
            MemoryOffsetDword = memoryOffsetDword,
            MemoryOffsetCount = memoryOffsetCount,
            UsesBufferLengths = usesBufferLengths,
            UsesDispatchThreadLimits = usesDispatchThreadLimits,
            UsesTessellationData = usesTessellationData,
            UsesTableBlock = usesTableBlock,
            UsesTableAddress = tableAddress,
            UsesFlattenedTable = flattened,
            BufferCount = (uint)info.Buffers.Count,
            MipStatisticsCount = mipStatisticsCount,
            UsesMeshDrawParameters = usesMeshDrawParameters,
            UsesObjectId = usesObjectId,
            UsesQuadCoverage = usesQuadCoverage,
            PositionClipPlaneCount = positionClipPlaneCount,
            UsesMeshLocalDataPool = usesMeshLocalDataPool,
            CallArgumentCount = callArgumentCount,
            CallTargetCount = callTargetCount,
            BufferStrideCount = bufferStrideCount,
            StorageImageSwizzleCount = storageImageSwizzleCount,
            CompareSamplerCount = compareSamplerCount,
            CompareImageCount = compareImageCount,
            BufferFormatCount = bufferFormatCount,
            UsesBindlessHeap = info.UsesBindlessHeap,
            HeapViewCount = info.HeapViewCount,
            UserDataRegisters = userDataRegisters,
            Descriptors = descriptors,
        };
    }

    // The allocation cursor is context, not layout: two spills from different cursors are equal.
    public bool Equals(BindingLayout? other) =>
        other is not null &&
        PushDataStartDword == other.PushDataStartDword &&
        PushDataAtTop == other.PushDataAtTop &&
        ShaderBaseDword == other.ShaderBaseDword &&
        MemoryOffsetDword == other.MemoryOffsetDword &&
        MemoryOffsetCount == other.MemoryOffsetCount &&
        UsesBufferLengths == other.UsesBufferLengths &&
        UsesDispatchThreadLimits == other.UsesDispatchThreadLimits &&
        UsesTessellationData == other.UsesTessellationData &&
        UsesTableBlock == other.UsesTableBlock &&
        UsesTableAddress == other.UsesTableAddress &&
        UsesFlattenedTable == other.UsesFlattenedTable &&
        BufferCount == other.BufferCount &&
        MipStatisticsCount == other.MipStatisticsCount &&
        UsesMeshDrawParameters == other.UsesMeshDrawParameters &&
        UsesObjectId == other.UsesObjectId &&
        UsesQuadCoverage == other.UsesQuadCoverage &&
        PositionClipPlaneCount == other.PositionClipPlaneCount &&
        UsesMeshLocalDataPool == other.UsesMeshLocalDataPool &&
        CallArgumentCount == other.CallArgumentCount &&
        CallTargetCount == other.CallTargetCount &&
        BufferStrideCount == other.BufferStrideCount &&
        StorageImageSwizzleCount == other.StorageImageSwizzleCount &&
        CompareSamplerCount == other.CompareSamplerCount && CompareImageCount == other.CompareImageCount &&
        BufferFormatCount == other.BufferFormatCount &&
        UsesBindlessHeap == other.UsesBindlessHeap &&
        HeapViewCount == other.HeapViewCount &&
        UserDataRegisters.SequenceEqual(other.UserDataRegisters) &&
        Descriptors.Count == other.Descriptors.Count &&
        Descriptors.Zip(other.Descriptors).All(pair => pair.First.Kind == pair.Second.Kind && pair.First.Uniform == pair.Second.Uniform &&
            pair.First.Resources.SequenceEqual(pair.Second.Resources));

    public override bool Equals(object? obj) => Equals(obj as BindingLayout);

    public override int GetHashCode() => HashCode.Combine(PushDataStartDword, MemoryOffsetDword, MemoryOffsetCount,
        Descriptors.Count, UsesDispatchThreadLimits, UsesMeshDrawParameters, HashCode.Combine(UsesBufferLengths, UsesTessellationData, UsesTableBlock));
}

// Recomputes the layout an emitter was given from the same inputs and the same push
// cursor and fails when they differ, so declarations and descriptor writes never drift.
public static class BindingLayoutValidator
{
    public static void Validate(
        BindingLayout layout,
        ShaderResourceInfo info,
        IReadOnlyList<uint> userDataRegisters,
        bool usesGlobalDataShare,
        bool usesFlattenedTable,
        bool usesShaderBase,
        ulong hash,
        ShaderStage stage)
    {
        if (layout.UsesDispatchThreadLimits && stage != ShaderStage.Compute)
        {
            throw new ResourcePlanException("Only a compute shader can use dispatch thread limits.");
        }

        if (layout.UsesObjectId && stage != ShaderStage.Pixel)
        {
            throw new ResourcePlanException("Only a pixel shader can use the object id.");
        }

        if (layout.UsesMeshDrawParameters && stage != ShaderStage.Mesh)
        {
            throw new ResourcePlanException("Only a mesh shader can use mesh draw parameters.");
        }

        var expected = BindingLayout.Allocate(info, userDataRegisters, usesGlobalDataShare,
            usesFlattenedTable, usesShaderBase, layout.AllocationCursor,
            layout.UsesDispatchThreadLimits, layout.UsesMeshDrawParameters, layout.CallArgumentCount, layout.CallTargetCount,
            layout.PushDataAtTop, tableBlock: layout.UsesTableBlock, tableAddress: layout.UsesTableAddress, usesBufferLengths: layout.UsesBufferLengths,
            usesTessellationData: layout.UsesTessellationData, usesObjectId: layout.UsesObjectId, usesQuadCoverage: layout.UsesQuadCoverage,
            usesLocalDataShareSpill: layout.Find(DescriptorBindingKind.LocalDataShareSpill) is not null,
            usesMeshLocalDataPool: layout.UsesMeshLocalDataPool,
            positionClipPlaneCount: layout.PositionClipPlaneCount,
            uniformShaderData: layout.Find(DescriptorBindingKind.ShaderData) is { Uniform: true },
            uniformFlattenedTable: layout.Find(DescriptorBindingKind.FlattenedResourceTable) is { Uniform: true });
        if (!expected.Equals(layout))
        {
            throw new ResourcePlanException(
                $"shader binding layout does not match its resources: hash=0x{hash:X16} stage={stage} " +
                $"expected=[{Describe(expected)}] actual=[{Describe(layout)}]");
        }
    }

    private static string Describe(BindingLayout layout) =>
        $"push={layout.PushDataStartDword}{(layout.PushDataAtTop ? "(top)" : "")} base={layout.ShaderBaseDword} offsets={layout.MemoryOffsetDword}+{layout.MemoryOffsetCount} table={layout.UsesTableBlock} " +
        $"user=[{string.Join(",", layout.UserDataRegisters)}] " +
        string.Join(" ", layout.Descriptors.Select(binding => $"{binding.Kind}{(binding.Uniform ? "(uniform)" : "")}:{string.Join(",", binding.Resources)}"));
}
