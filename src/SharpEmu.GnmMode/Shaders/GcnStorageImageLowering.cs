// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Numerics;
using SharpEmu.ShaderCompiler;

namespace SharpEmu.GnmMode.Shaders;

public sealed record GcnStorageImageControl(uint Address, uint Data, uint Resource, bool Array, uint Dmask) : Gen5InstructionControl;

// Unfiltered accesses use the shared typed-buffer backend and GCN physical addressing.
public static class GcnStorageImageLowering
{
    internal const uint ProjectionMarker = 0xF000A000;
    internal const uint ProjectionMask = 0xF000E000;
    private const uint MaxThinLevels = 15;
    private const uint NativeTile = 14;
    private const uint NativeDisplayTile = 10;
    private const uint DepthTile = 0;
    private const uint LastDepthMacroTile = 4;
    private const uint StoreFlag = 1u << 26;
    private const uint UnsupportedLayout = 1u << 27;
    private const int DescriptorScalars = 8;
    private const int ExpandedScalars = 28;
    private static readonly uint[] PairScalars = [20, 22, 26];
    private static readonly uint[] SingleScalars = [9, 10, 11, 12, 16, 24];
    private static readonly ConcurrentDictionary<uint, byte> UnsupportedImageLoads = new();

    public static uint[] NormalizeProjection(ReadOnlySpan<uint> words)
    {
        var layout = words[3];
        var type = (layout >> 16) & 15;
        var tile = (layout >> 20) & 31;
        var format = layout & 63;
        var number = (layout >> 6) & 15;
        var unbound = type == 0 && words[0] == 0 && (words[1] & 0xFF) == 0;
        if (unbound || tile is NativeTile or NativeDisplayTile || IsDepthTiledStore(layout, type, tile))
            return EmptyProjection();
        if (tile <= LastDepthMacroTile && (layout & StoreFlag) == 0)
        {
            if (type is 9 or 13 && tile != DepthTile)
                return EmptyProjection();
            var address = words[0] | ((ulong)(words[1] & 0xFF) << 32);
            if (format == 4 && number == 7 && GcnImageDescriptor.IsGpuDepthAddress(address) ||
                format == 1 && number == 4 && GcnImageDescriptor.IsGpuStencilAddress(address))
                return EmptyProjection();
        }
        if (type is not (8 or 9 or 10 or 11 or 12 or 13) || tile is not (8 or 13 or 19 or 31) ||
            format is < 1 or > 14 or 13 || (tile == 19 && type != 10) || (layout & UnsupportedLayout) != 0)
            return UnsupportedProjection(layout, type, tile, format, number);
        // sRGB decoding belongs to reads. Storage writes use the normalized backing format.
        if (number == 9 && (layout & StoreFlag) != 0 && format is 1 or 10)
            number = 0;
        if (number > 7)
            return UnsupportedProjection(layout, type, tile, format, number);
        var typed = GcnBufferDescriptor.Normalize([0, 0, 0, (format << 15) | (number << 12) | 0xFAC]);
        return [words[0], words[1], words[2], typed[3]];
    }

    private static bool IsDepthTiledStore(uint layout, uint type, uint tile) =>
        tile <= LastDepthMacroTile && (layout & (StoreFlag | UnsupportedLayout)) == StoreFlag && type is 9 or 13;

    private static uint[] UnsupportedProjection(uint layout, uint type, uint tile, uint format, uint number)
    {
        if ((layout & StoreFlag) != 0)
            throw new InvalidDataException($"Unsupported GCN storage-image store: type={type} tile={tile} format={format} number={number} flags=0x{layout:X8}.");

        if (UnsupportedImageLoads.TryAdd(layout, 0))
            Console.Error.WriteLine($"[GNMMODE][WARN] Unsupported GCN image load: type={type} tile={tile} format={format} number={number} flags=0x{layout:X8} " +
                $"mip={(layout >> 10) & 1} atc={(layout >> 11) & 1} compressed={(layout >> 12) & 1}; returning zero texels.");

        // shortcut: unsupported tile/mip image loads return zeros until their physical address layouts are implemented.
        return EmptyProjection();
    }

    private static uint[] EmptyProjection()
    {
        var empty = GcnBufferDescriptor.Normalize([0, 0, 0, (10u << 15) | 0xFAC]);
        return [0, 0, 0, empty[3]];
    }

    public static bool TryLower(Gen5ShaderProgram original, out Gen5ShaderProgram program, out string error,
        bool sampledLoads = false)
    {
        // Explicit LOD is per lane. A single buffer projection cannot represent the whole mip chain.
        if (sampledLoads || original.Instructions.Any(static instruction => instruction.Opcode == "ImageLoadMip"))
        {
            original = original with
            {
                Instructions = original.Instructions.Select(instruction =>
                    instruction.Control is GcnStorageImageControl image &&
                    (instruction.Opcode == "ImageLoadMip" || sampledLoads && instruction.Opcode == "ImageLoad")
                        ? instruction with
                        {
                            Control = new Gen5ImageControl(image.Dmask, image.Address, [], image.Data,
                                image.Resource, 0, image.Array ? 3u : 1u, image.Array,
                                (instruction.Words[0] & (1u << 13)) != 0,
                                (instruction.Words[0] & (1u << 25)) != 0, false, false),
                        }
                        : instruction).ToArray(),
            };
        }
        program = original;
        error = "";
        var hasImages = original.Instructions.Any(instruction => instruction.Control is GcnStorageImageControl);
        var hasAddress64 = original.Instructions.Any(IsAddress64);
        static bool IsBuffer(Gen5ShaderInstruction instruction) => instruction.Control is Gen5BufferMemoryControl ||
            instruction.Opcode.StartsWith("SBufferLoad", StringComparison.Ordinal);
        static bool QueriesSize(Gen5ShaderInstruction instruction) => instruction.Opcode == "ImageGetResinfo";
        var hasSizeQueries = !sampledLoads && original.Instructions.Any(QueriesSize);
        if (!hasImages && !hasSizeQueries && !original.Instructions.Any(IsBuffer)) return true;
        var (scalarUsed, vectorUsed) = GcnProgramRewriter.UsedRegisters(original.Instructions, spareHighScalars: true);
        var scalarFree = scalarUsed.Count(used => !used);
        var scalars = AllocateScalars(scalarUsed, hasImages);
        var vector = GcnProgramRewriter.FindFree(vectorUsed, hasImages ? 16 : hasAddress64 || hasSizeQueries ? 2 : 0);
        if (scalars is null || vector < 0)
        {
            error = $"gcn-storage-image-lowering-has-no-free-registers scalarFree={scalarFree} vector={vector}";
            return false;
        }
        var scalar = (int)scalars[0];
        return GcnProgramRewriter.TryRewrite(original,
            (Gen5ShaderInstruction instruction, Action<Gen5ShaderInstruction> Add, out string failure) =>
            {
                failure = "";
                if (instruction.Control is GcnStorageImageControl image)
                {
                    var components = (uint)BitOperations.PopCount(image.Dmask);
                    if (image.Resource > 120 || image.Address > 253u ||
                        components == 0 || image.Data + components > 256 ||
                        instruction.Opcode == "ImageStore" && image.Dmask is not (1 or 3 or 7 or 15))
                    {
                        failure = $"unsupported-gcn-storage-image-operands pc=0x{instruction.Pc:X} op={instruction.Opcode} " +
                            $"dmask=0x{image.Dmask:X} resource=s{image.Resource} address=v{image.Address} data=v{image.Data}";
                        return true;
                    }
                    Expand(instruction, image, scalars, (uint)vector, Add);
                    return true;
                }
                if (hasSizeQueries && QueriesSize(instruction))
                {
                    var query = (Gen5ImageControl)instruction.Control!;
                    if (query.ScalarResource > 120 || query.VectorData + (uint)BitOperations.PopCount(query.Dmask) > 256)
                        failure = $"unsupported-gcn-size-query-operands pc=0x{instruction.Pc:X} dmask=0x{query.Dmask:X} " +
                            $"resource=s{query.ScalarResource} data=v{query.VectorData}";
                    else
                        ExpandSizeQuery(instruction, query, (uint)scalar, (uint)vector, Add);
                    return true;
                }
                if (IsAddress64(instruction))
                {
                    ExpandAddress64(instruction, (uint)scalar, (uint)vector, Add);
                    return true;
                }
                if (!IsBuffer(instruction)) return false;
                var source = instruction.Control is Gen5BufferMemoryControl buffer ? buffer.ScalarResource : instruction.Sources[0].Value;
                var temporary = (uint)scalar;
                Gen5Operand S(uint register) => Gen5Operand.Scalar(register);
                Gen5Operand C(uint value) => new(Gen5OperandKind.LiteralConstant, value);
                void Emit(Gen5ShaderEncoding encoding, string name, Gen5Operand[] inputs, uint destination) =>
                    Add(new Gen5ShaderInstruction(0, encoding, name, [0], inputs, [S(destination)], null) { AddressOffset = instruction.ProgramOffset });
                Emit(Gen5ShaderEncoding.Sop2, "SCselectB32", [C(1), C(0)], temporary + 4);
                for (var index = 0u; index < 4; index++)
                    if (index == 1) Emit(Gen5ShaderEncoding.Sop2, "SAndB32", [S(source + index), C(0xFFFF00FF)], temporary + index);
                    else Emit(Gen5ShaderEncoding.Sop1, "SMovB32", [S(source + index)], temporary + index);
                var sources = instruction.Sources.ToArray();
                sources[instruction.Control is Gen5BufferMemoryControl ? 1 : 0] = S(temporary);
                var normalizedControl = instruction.Control;
                if (instruction.Control is Gen5BufferMemoryControl bufferControl)
                {
                    normalizedControl = bufferControl with { ScalarResource = temporary, SplitDescriptorFormat = true };
                    if (bufferControl.Typed)
                    {
                        if (!GcnBufferDescriptor.TryNormalizeFormat(bufferControl.TypedFormat, out var unified))
                        {
                            failure = $"unsupported-gcn-typed-buffer-format:{bufferControl.TypedFormat}";
                            return true;
                        }
                        normalizedControl = bufferControl with { ScalarResource = temporary, TypedFormat = unified, SplitDescriptorFormat = true };
                    }
                }
                Add(instruction with
                {
                    Sources = sources,
                    Control = normalizedControl,
                    AddressOffset = instruction.ProgramOffset,
                });
                Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Sopc, "SCmpEqU32", [0], [S(temporary + 4), C(1)], [], null)
                    { AddressOffset = instruction.ProgramOffset });
                return true;
            }, "gcn-storage-image-lowering-branch-overflow", out program, out error);
    }

    private static bool IsAddress64(Gen5ShaderInstruction instruction) =>
        instruction.Control is Gen5BufferMemoryControl && instruction.Encoding == Gen5ShaderEncoding.Mubuf &&
        (instruction.Words[0] & (1u << 15)) != 0;

    private static void ExpandAddress64(Gen5ShaderInstruction original, uint scalar, uint vector,
        Action<Gen5ShaderInstruction> add)
    {
        var buffer = (Gen5BufferMemoryControl)original.Control!;
        Gen5Operand S(uint index) => Gen5Operand.Scalar(scalar + index);
        Gen5Operand V(uint index) => Gen5Operand.Vector(vector + index);
        static Gen5Operand C(uint value) => new(Gen5OperandKind.LiteralConstant, value);
        void Emit(Gen5ShaderEncoding encoding, string opcode, Gen5Operand[] sources, Gen5Operand[] destinations,
            Gen5InstructionControl? control = null) =>
            add(new Gen5ShaderInstruction(0, encoding, opcode, [0], sources, destinations, control)
                { AddressOffset = original.ProgramOffset });
        Emit(Gen5ShaderEncoding.Sop2, "SCselectB32", [C(1), C(0)], [S(4)]);
        Emit(Gen5ShaderEncoding.Sop2, "SAndB32", [Gen5Operand.Scalar(buffer.ScalarResource + 1), C(255)], [S(1)]);
        Emit(Gen5ShaderEncoding.Sop2, "SAddU32", [Gen5Operand.Scalar(buffer.ScalarResource), original.Sources[2]], [S(0)]);
        Emit(Gen5ShaderEncoding.Sop2, "SAddcU32", [S(1), C(0)], [S(1)]);
        var carry = new Gen5Vop3Control(0, 0, 0, false, 0, scalar + 6);
        Emit(Gen5ShaderEncoding.Vop3, "VAddCoU32", [S(0), Gen5Operand.Vector(buffer.VectorAddress)], [V(0)], carry);
        Emit(Gen5ShaderEncoding.Vop3, "VAddCoCiU32", [S(1), Gen5Operand.Vector(buffer.VectorAddress + 1), S(6)], [V(1)], carry);
        var load = original.Opcode.StartsWith("BufferLoad", StringComparison.Ordinal);
        Gen5Operand[] sources = [V(0), V(1)];
        if (!load)
            sources = [.. sources, .. Enumerable.Range((int)buffer.VectorData, (int)buffer.DwordCount)
                .Select(index => Gen5Operand.Vector((uint)index))];
        add(original with
        {
            Encoding = Gen5ShaderEncoding.Flat,
            Opcode = "Global" + original.Opcode["Buffer".Length..],
            Sources = sources,
            Destinations = load ? original.Destinations : [],
            Control = new Gen5GlobalMemoryControl(buffer.DwordCount, vector, buffer.VectorData, buffer.VectorData,
                125, buffer.OffsetBytes, buffer.Glc, buffer.Slc),
            AddressOffset = original.ProgramOffset,
        });
        Emit(Gen5ShaderEncoding.Sopc, "SCmpEqU32", [S(4), C(1)], []);
    }

    private static void ExpandSizeQuery(Gen5ShaderInstruction original, Gen5ImageControl image, uint scalar, uint vector,
        Action<Gen5ShaderInstruction> add)
    {
        Gen5Operand S(uint index) => Gen5Operand.Scalar(scalar + index);
        Gen5Operand T(uint index) => Gen5Operand.Scalar(image.ScalarResource + index);
        static Gen5Operand C(uint value) => new(Gen5OperandKind.LiteralConstant, value);
        static Gen5Operand Field(uint shift, uint bits) => C(shift | (bits << 16));
        void Emit(Gen5ShaderEncoding encoding, string opcode, Gen5Operand[] sources, params Gen5Operand[] destinations) =>
            add(new Gen5ShaderInstruction(0, encoding, opcode, [0], sources, destinations, null) { AddressOffset = original.ProgramOffset });
        void S2(string opcode, uint destination, Gen5Operand left, Gen5Operand right) =>
            Emit(Gen5ShaderEncoding.Sop2, opcode, [left, right], S(destination));
        void Compare(string opcode, Gen5Operand left, Gen5Operand right) => Emit(Gen5ShaderEncoding.Sopc, opcode, [left, right]);

        const uint Type = 0, BoundMask = 1, Value = 2, First = 3, SavedCondition = 4, VolumeMask = 5;
        S2("SCselectB32", SavedCondition, C(1), C(0));
        S2("SLshrB32", Type, T(3), C(28));
        Compare("SCmpGeU32", S(Type), C(8));
        S2("SCselectB32", BoundMask, C(uint.MaxValue), C(0));
        Compare("SCmpEqU32", S(Type), C(GcnImageDescriptor.VolumeImageType));
        S2("SCselectB32", VolumeMask, C(uint.MaxValue), C(0));
        S2("SBfeU32", Value, T(3), Field(12, 4));
        var level = Gen5Operand.Vector(vector);
        var volumeLevel = Gen5Operand.Vector(vector + 1);
        Emit(Gen5ShaderEncoding.Vop2, "VAddU32", [S(Value), Gen5Operand.Vector(image.GetAddressRegister(0))], level);
        Emit(Gen5ShaderEncoding.Vop2, "VAndB32", [S(VolumeMask), level], volumeLevel);

        void Write(Gen5Operand output, Gen5Operand? shift)
        {
            S2("SAddU32", Value, S(Value), C(1));
            Emit(Gen5ShaderEncoding.Vop1, "VMovB32", [S(Value)], output);
            if (shift is { } amount)
            {
                Emit(Gen5ShaderEncoding.Vop2, "VLshrrevB32", [amount, output], output);
                Emit(Gen5ShaderEncoding.Vop2, "VMaxU32", [C(1), output], output);
            }
            Emit(Gen5ShaderEncoding.Vop2, "VAndB32", [S(BoundMask), output], output);
        }

        var register = image.VectorData;
        if ((image.Dmask & 1) != 0)
        {
            S2("SBfeU32", Value, T(2), Field(0, 14));
            Write(Gen5Operand.Vector(register++), level);
        }
        if ((image.Dmask & 2) != 0)
        {
            S2("SBfeU32", Value, T(2), Field(14, 14));
            Write(Gen5Operand.Vector(register++), level);
        }
        if ((image.Dmask & 4) != 0)
        {
            S2("SBfeU32", Value, T(5), Field(13, 13));
            S2("SAndB32", First, T(5), C(8191));
            S2("SSubU32", First, S(Value), S(First));
            S2("SAndB32", Value, T(4), C(8191));
            Compare("SCmpEqU32", S(Type), C(GcnImageDescriptor.VolumeImageType));
            S2("SCselectB32", Value, S(Value), S(First));
            Write(Gen5Operand.Vector(register++), volumeLevel);
        }
        if ((image.Dmask & 8) != 0)
        {
            S2("SBfeU32", Value, T(3), Field(16, 4));
            S2("SBfeU32", First, T(3), Field(12, 4));
            S2("SSubU32", Value, S(Value), S(First));
            Compare("SCmpGeU32", S(Type), C(14));
            S2("SCselectB32", Value, C(0), S(Value));
            Write(Gen5Operand.Vector(register), null);
        }
        Compare("SCmpEqU32", S(SavedCondition), C(1));
    }

    private static uint[]? AllocateScalars(bool[] used, bool hasImages)
    {
        var scalars = new uint[hasImages ? ExpandedScalars : DescriptorScalars];
        var descriptor = -1;
        for (var start = 0; start + DescriptorScalars <= used.Length && descriptor < 0; start += 4)
            if (!used.AsSpan(start, DescriptorScalars).Contains(true))
                descriptor = start;
        if (descriptor < 0)
            return null;
        for (var index = 0; index < DescriptorScalars; index++)
        {
            scalars[index] = (uint)(descriptor + index);
            used[descriptor + index] = true;
        }
        if (!hasImages)
            return scalars;
        foreach (var pair in PairScalars)
        {
            if (Take(used, 2) is not { } register)
                return null;
            scalars[pair] = register;
            scalars[pair + 1] = register + 1;
        }
        foreach (var single in SingleScalars)
        {
            if (Take(used, 1) is not { } register)
                return null;
            scalars[single] = register;
        }
        return scalars;
    }

    private static uint? Take(bool[] used, int width)
    {
        for (var register = 0; register + width <= used.Length; register += width)
        {
            if (used.AsSpan(register, width).Contains(true))
                continue;
            used.AsSpan(register, width).Fill(true);
            return (uint)register;
        }
        return null;
    }

    private static void Expand(Gen5ShaderInstruction original, GcnStorageImageControl image, uint[] scalars, uint vector,
        Action<Gen5ShaderInstruction> add)
    {
        Gen5Operand S(uint index) => Gen5Operand.Scalar(scalars[index]);
        Gen5Operand V(uint index) => Gen5Operand.Vector(vector + index);
        static Gen5Operand C(uint value) => new(Gen5OperandKind.LiteralConstant, value);
        Gen5Operand T(uint index) => Gen5Operand.Scalar(image.Resource + index);
        Gen5ShaderInstruction Op(Gen5ShaderEncoding encoding, string name, Gen5Operand[] src, Gen5Operand[] dst) =>
            new(0, encoding, name, [0], src, dst, null) { AddressOffset = original.ProgramOffset };
        void S2(string name, uint dst, Gen5Operand a, Gen5Operand b) => add(Op(Gen5ShaderEncoding.Sop2, name, [a, b], [S(dst)]));
        void V2(string name, uint dst, Gen5Operand a, Gen5Operand b) => add(Op(Gen5ShaderEncoding.Vop2, name, [a, b], [V(dst)]));
        void Mov(uint dst, Gen5Operand value) => add(Op(Gen5ShaderEncoding.Vop1, "VMovB32", [value], [V(dst)]));
        void Compare(string name, Gen5Operand a, Gen5Operand b) => add(Op(Gen5ShaderEncoding.Vopc, name, [a, b], []));
        void ScalarEq(Gen5Operand a, Gen5Operand b) => add(Op(Gen5ShaderEncoding.Sopc, "SCmpEqU32", [a, b], []));
        void Select(uint dst, Gen5Operand yes, Gen5Operand no) => S2("SCselectB32", dst, yes, no);
        void Mul(uint dst, Gen5Operand a, Gen5Operand b) => add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop3,
            "VMulLoU32", [0, 0], [a, b], [V(dst)], new Gen5Vop3Control(0, 0, 0, false, 0, null)) { AddressOffset = original.ProgramOffset });
        void SavePair(uint dst, uint src) => add(Op(Gen5ShaderEncoding.Sop1, "SMovB64", [Gen5Operand.Scalar(src)], [S(dst)]));
        void Move(uint dst, Gen5Operand value) => add(Op(Gen5ShaderEncoding.Sop1, "SMovB32", [value], [S(dst)]));
        void RoundPow2(uint register)
        {
            S2("SAddU32", 1, S(register), S(register));
            S2("SSubU32", 1, S(1), C(1));
            add(Op(Gen5ShaderEncoding.Sop1, "SFlbitI32B32", [S(1)], [S(1)]));
            S2("SLshrB32", 1, C(1u << 31), S(1));
            S2("SAndB32", 0, T(3), C(1u << 25));
            ScalarEq(S(0), C(0));
            Select(register, S(register), S(1));
        }
        // The address expansion must leave the guest's SCC, VCC and EXEC exactly as it found them.
        Select(24, C(1), C(0));
        SavePair(20, 126);
        SavePair(22, 106);
        S2("SBfeU32", 4, T(4), C(13 | (14u << 16))); // explicit texel pitch
        S2("SAddU32", 4, S(4), C(1));
        S2("SBfeU32", 5, T(2), C(14 | (14u << 16)));
        S2("SAddU32", 5, S(5), C(1));
        S2("SBfeU32", 9, T(3), C(20 | (5u << 16)));
        // POW2_PAD changes the physical slice height, not the logical y bounds.
        S2("SSubU32", 10, S(5), C(1));
        for (var shift = 1u; shift < 16; shift <<= 1)
        {
            S2("SLshrB32", 11, S(10), C(shift));
            S2("SOrB32", 10, S(10), S(11));
        }
        S2("SAddU32", 10, S(10), C(1));
        S2("SAndB32", 11, T(3), C(1u << 25));
        ScalarEq(S(11), C(0));
        Select(10, S(5), S(10));
        S2("SAddU32", 10, S(10), C(7));
        S2("SAndB32", 10, S(10), C(0xFFFFFFF8));
        ScalarEq(S(9), C(13));
        Select(11, S(10), S(5));
        ScalarEq(S(9), C(19));
        Select(10, S(10), S(11));
        S2("SMulI32", 10, S(10), S(4)); // slice size in texels
        S2("SBfeU32", 1, T(1), C(20 | (6u << 16)));
        add(Op(Gen5ShaderEncoding.Sopc, "SCmpGeU32", [S(1), C(2)], []));
        Select(16, C(2), C(1));
        add(Op(Gen5ShaderEncoding.Sopc, "SCmpGeU32", [S(1), C(4)], []));
        Select(16, C(4), S(16));
        add(Op(Gen5ShaderEncoding.Sopc, "SCmpGeU32", [S(1), C(11)], []));
        Select(16, C(8), S(16));
        ScalarEq(S(1), C(14));
        Select(16, C(16), S(16)); // bytes per texel, not bytes per channel
        S2("SBfeU32", 6, T(3), C(12 | (4u << 16)));
        S2("SLshrB32", 0, T(3), C(28));
        ScalarEq(S(9), C(8));
        Select(7, C(1), C(0));
        ScalarEq(S(0), C(9));
        Select(7, S(7), C(0));
        ScalarEq(S(6), C(0));
        Select(7, C(0), S(7));
        S2("SBfeU32", 0, T(3), C(16 | (4u << 16)));
        add(Op(Gen5ShaderEncoding.Sopc, "SCmpLeU32", [S(6), S(0)], []));
        Select(7, S(7), C(0));
        ScalarEq(S(9), C(13));
        Select(1, C(1), S(7));
        ScalarEq(S(9), C(19));
        Select(1, C(1), S(1));
        ScalarEq(S(1), C(1));
        Select(6, S(6), C(0));
        add(Op(Gen5ShaderEncoding.Sop1, "SFF1I32B32", [S(16)], [S(1)]));
        S2("SLshrB32", 3, C(64), S(1));
        S2("SMaxU32", 3, S(3), C(8)); // linear row alignment, in texels
        S2("SLshlB32", 0, S(16), C(2));
        ScalarEq(S(9), C(19));
        Select(0, S(0), S(16));
        ScalarEq(S(7), C(1));
        Select(3, S(3), S(0));
        Move(2, C(0));
        Move(26, S(10));
        Move(27, S(4));
        for (var level = 0u; level < MaxThinLevels; level++)
        {
            S2("SLshrB32", 11, S(4), C(level));
            S2("SMaxU32", 11, S(11), C(1));
            S2("SLshrB32", 12, S(5), C(level));
            S2("SMaxU32", 12, S(12), C(1));
            RoundPow2(11);
            RoundPow2(12);
            // The linear pitch also aligns the entire slice. Each factor of two in its height
            // supplies one of the alignment bits, down to the minimum row alignment.
            add(Op(Gen5ShaderEncoding.Sop1, "SFF1I32B32", [S(16)], [S(0)]));
            S2("SLshrB32", 0, C(256), S(0));
            S2("SMaxU32", 0, S(0), C(64));
            add(Op(Gen5ShaderEncoding.Sop1, "SFF1I32B32", [S(12)], [S(1)]));
            S2("SLshrB32", 0, S(0), S(1));
            S2("SMaxU32", 0, S(0), S(3));
            ScalarEq(S(7), C(1));
            Select(0, S(0), C(8));
            S2("SSubU32", 0, S(0), C(1));
            S2("SAddU32", 11, S(11), S(0));
            add(Op(Gen5ShaderEncoding.Sop1, "SNotB32", [S(0)], [S(0)]));
            S2("SAndB32", 11, S(11), S(0));
            if (level == 0)
            {
                ScalarEq(S(7), C(1));
                Select(11, S(4), S(11));
            }
            ScalarEq(S(7), C(1));
            Select(0, C(0), C(7));
            S2("SAddU32", 12, S(12), S(0));
            add(Op(Gen5ShaderEncoding.Sop1, "SNotB32", [S(0)], [S(0)]));
            S2("SAndB32", 12, S(12), S(0));
            for (var step = 0; step < 3; step++)
            {
                ScalarEq(S(7), C(1));
                Select(1, C(0), C(8));
                S2("SAddU32", 1, S(11), S(1));
                S2("SMulI32", 0, S(11), S(12));
                S2("SMulI32", 0, S(0), S(3));
                S2("SAndB32", 0, S(0), C(255));
                ScalarEq(S(0), C(0));
                Select(11, S(11), S(1));
            }
            S2("SMulI32", 0, S(11), S(12));
            ScalarEq(S(6), C(level));
            Select(26, S(0), S(26));
            Select(27, S(11), S(27));
            add(Op(Gen5ShaderEncoding.Sopc, "SCmpGtU32", [S(6), C(level)], []));
            Select(11, S(0), C(0));
            S2("SAndB32", 12, T(4), C(8191));
            S2("SAddU32", 12, S(12), C(1));
            S2("SLshrB32", 12, S(12), C(level));
            S2("SMaxU32", 12, S(12), C(1));
            RoundPow2(12);
            S2("SAddU32", 0, S(12), C(3));
            S2("SAndB32", 0, S(0), C(0xFFFFFFFC));
            ScalarEq(S(9), C(19));
            Select(12, S(0), S(12));
            S2("SLshrB32", 0, T(3), C(28));
            ScalarEq(S(0), C(10));
            Select(12, S(12), C(1));
            S2("SMulI32", 11, S(11), S(12));
            S2("SAddU32", 2, S(2), S(11));
        }
        ScalarEq(S(9), C(13));
        Select(0, C(1), S(7));
        ScalarEq(S(9), C(19));
        Select(0, C(1), S(0));
        ScalarEq(S(0), C(1));
        Select(4, S(27), S(4));
        Select(10, S(26), S(10));
        S2("SLshrB32", 5, S(5), S(6));
        S2("SMaxU32", 5, S(5), C(1));
        S2("SAndB32", 3, T(3), C(0x01F00000));
        S2("SLshrB32", 11, T(3), C(28));
        S2("SLshlB32", 11, S(11), C(16));
        S2("SOrB32", 3, S(3), S(11));
        S2("SOrB32", 3, S(3), C(ProjectionMarker));
        S2("SLshrB32", 11, T(1), C(20));
        S2("SAndB32", 11, S(11), C(1023));
        S2("SOrB32", 3, S(3), S(11));
        if (original.Opcode == "ImageStore")
            S2("SOrB32", 3, S(3), C(StoreFlag));
        S2("SAndB32", 11, T(3), C(0x000FF000));
        // A base-level access uses the descriptor's linear pitch even when its view includes more levels.
        S2("SAndB32", 0, T(3), C(0x0000F000));
        ScalarEq(S(9), C(8));
        Select(11, S(0), S(11));
        ScalarEq(S(9), C(31));
        Select(11, S(0), S(11));
        ScalarEq(S(7), C(1));
        Select(11, C(0), S(11));
        ScalarEq(S(9), C(13));
        Select(11, C(0), S(11));
        ScalarEq(S(9), C(19));
        Select(11, C(0), S(11));
        S2("SAndB32", 12, T(3), C(1u << 27));
        S2("SOrB32", 11, S(11), S(12));
        S2("SAndB32", 12, T(6), C(1u << 21)); // compressed Neo images
        S2("SOrB32", 11, S(11), S(12));
        ScalarEq(S(11), C(0));
        Select(11, C(0), C(UnsupportedLayout));
        S2("SOrB32", 3, S(3), S(11));
        (Gen5Operand Word, uint Mask, uint Reason)[] reasons = [(T(3), 0x000FF000, 1u << 10), (T(3), 1u << 27, 1u << 11), (T(6), 1u << 21, 1u << 12)];
        foreach (var (word, mask, reason) in reasons)
        {
            S2("SAndB32", 12, word, C(mask));
            ScalarEq(S(12), C(0));
            Select(12, C(0), C(reason));
            S2("SOrB32", 3, S(3), S(12));
        }
        S2("SAndB32", 7, T(2), C(16383));
        S2("SAddU32", 7, S(7), C(1));
        S2("SLshrB32", 7, S(7), S(6));
        S2("SMaxU32", 7, S(7), C(1));
        S2("SLshrB32", 26, T(3), C(28));
        S2("SAndB32", 27, T(4), C(8191));
        S2("SAddU32", 27, S(27), C(1));
        S2("SLshrB32", 1, S(27), S(6));
        S2("SMaxU32", 1, S(1), C(1));
        S2("SMulI32", 11, S(27), C(6));
        ScalarEq(S(26), C(11));
        Select(27, S(11), S(27)); // cube DEPTH counts cubes; array coordinates address faces
        ScalarEq(S(26), C(10));
        Select(6, S(1), S(27));
        Select(0, C(1), S(27));
        S2("SMulI32", 11, S(2), S(16));
        S2("SMulI32", 11, S(11), S(0));
        S2("SLshlB32", 0, T(0), C(8));
        S2("SLshrB32", 1, T(0), C(24));
        S2("SAndB32", 2, T(1), C(63));
        S2("SLshlB32", 2, S(2), C(8));
        S2("SOrB32", 1, S(1), S(2));
        S2("SAddU32", 0, S(0), S(11));
        S2("SAddcU32", 1, S(1), C(0));
        S2("SAddU32", 11, S(6), C(3));
        S2("SAndB32", 11, S(11), C(0xFFFFFFFC));
        ScalarEq(S(9), C(19));
        Select(11, S(11), S(6));
        S2("SMulI32", 2, S(10), S(11));
        S2("SMulI32", 2, S(2), S(16));
        S2("SAndB32", 12, T(5), C(8191)); // base array
        S2("SBfeU32", 27, T(5), C(13 | (13u << 16)));
        S2("SAddU32", 27, S(27), C(1));
        S2("SSubU32", 27, S(27), S(12)); // view layer count
        ScalarEq(S(26), C(10));
        Select(6, S(6), S(27));
        Mov(0, Gen5Operand.Vector(image.Address));
        Mov(1, Gen5Operand.Vector(image.Address + 1));
        // Loads may overwrite their own address tuple before the native-image fallback.
        if (image.Array || original.Opcode == "ImageLoad")
            Mov(14, Gen5Operand.Vector(image.Address + 2));
        ScalarEq(S(26), C(8));
        Select(11, C(0), C(uint.MaxValue));
        ScalarEq(S(26), C(12));
        Select(11, C(0), S(11)); // only 1D and 1D-array omit y
        V2("VAndB32", 1, S(11), V(1));
        if (image.Array)
        {
            Mov(2, Gen5Operand.Vector(image.Address + 2));
            Mov(3, S(26));
            Compare("VCmpEqU32", C(12), V(3));
            V2("VCndmaskB32", 2, V(2), Gen5Operand.Vector(image.Address + 1));
        }
        else Mov(2, C(0));
        Mov(3, S(26));
        Compare("VCmpEqU32", C(10), V(3));
        V2("VCndmaskB32", 2, V(2), Gen5Operand.Vector(image.Address + 2));
        Compare("VCmpEqU32", C(11), V(3));
        V2("VCndmaskB32", 2, V(2), Gen5Operand.Vector(image.Address + 2));
        var load = original.Opcode == "ImageLoad";
        var packed = image.Dmask is 1 or 3 or 7 or 15;
        if (load)
        {
            var components = (uint)BitOperations.PopCount(image.Dmask);
            for (var component = 0u; component < components; component++)
                add(Op(Gen5ShaderEncoding.Vop1, "VMovB32", [C(0)], [Gen5Operand.Vector(image.Data + component)]));
        }
        Compare("VCmpxGtU32", S(7), V(0));
        Compare("VCmpxGtU32", S(5), V(1));
        Compare("VCmpxGtU32", S(6), V(2));
        V2("VAddU32", 2, S(12), V(2));
        Mul(3, S(4), V(1));
        V2("VAddU32", 3, V(3), V(0)); // linear texel offset
        V2("VLshrrevB32", 4, C(3), V(1));
        Mul(4, S(4), V(4));
        V2("VLshrrevB32", 5, C(3), V(0));
        V2("VLshlrevB32", 5, C(3), V(5));
        V2("VAddU32", 4, V(4), V(5));
        V2("VLshlrevB32", 4, C(3), V(4)); // microtile base in texels
        V2("VLshlrevB32", 6, C(2), V(4)); // 8x8x4 thick microtile base
        for (var bit = 0u; bit < 3; bit++)
        {
            V2("VAndB32", 5, C(1u << (int)bit), V(0));
            V2("VLshlrevB32", 5, C(bit), V(5));
            V2("VOrB32", 4, V(4), V(5));
            V2("VAndB32", 5, C(1u << (int)bit), V(1));
            V2("VLshlrevB32", 5, C(bit + 1), V(5));
            V2("VOrB32", 4, V(4), V(5));
        }
        // Thick 8/16-bit tiles interleave x0,y0,x1,y1,z0,z1,x2,y2.
        // At 32 bits per texel, y1 and z0 exchange positions.
        void Bit(uint destination, uint coordinate, uint sourceBit, uint targetBit)
        {
            V2("VAndB32", 5, C(1u << (int)sourceBit), V(coordinate));
            V2("VLshlrevB32", 5, C(targetBit - sourceBit), V(5));
            V2("VOrB32", destination, V(destination), V(5));
        }
        Mov(7, C(0));
        Bit(7, 0, 0, 0); Bit(7, 1, 0, 1);
        Bit(7, 2, 1, 5); Bit(7, 0, 2, 6); Bit(7, 1, 2, 7);
        Mov(8, V(7));
        Mov(9, V(7));
        Bit(7, 0, 1, 2); Bit(7, 1, 1, 3); Bit(7, 2, 0, 4);
        Bit(8, 0, 1, 2); Bit(8, 1, 1, 4); Bit(8, 2, 0, 3);
        Bit(9, 2, 0, 2); Bit(9, 0, 1, 3); Bit(9, 1, 1, 4);
        Mov(5, S(16));
        Compare("VCmpEqU32", C(4), V(5));
        V2("VCndmaskB32", 7, V(7), V(8));
        Compare("VCmpLeU32", C(8), V(5));
        V2("VCndmaskB32", 7, V(7), V(9));
        V2("VOrB32", 6, V(6), V(7));
        V2("VLshrrevB32", 8, C(2), V(2));
        Mul(8, S(10), V(8));
        V2("VLshlrevB32", 8, C(2), V(8));
        V2("VAddU32", 6, V(6), V(8));
        Mul(5, S(10), V(2));
        V2("VAddU32", 3, V(3), V(5));
        V2("VAddU32", 4, V(4), V(5));
        Mov(5, S(9));
        Compare("VCmpEqU32", C(13), V(5));
        V2("VCndmaskB32", 3, V(3), V(4));
        Compare("VCmpEqU32", C(19), V(5));
        V2("VCndmaskB32", 3, V(3), V(6));
        Mul(3, S(16), V(3));
        var count = image.Dmask switch { 3 => 2u, 7 => 3u, 15 => 4u, _ => 1u };
        var dataRegister = load && packed ? image.Data : vector + 10;
        if (!load)
            for (var component = 0u; component < 4; component++)
                Mov(10 + component, component < count ? Gen5Operand.Vector(image.Data + component) : C(0));
        var data = Gen5Operand.Vector(dataRegister);
        if (!load || !packed) count = 4;
        SavePair(26, 126);
        void CompareNativeTile()
        {
            ScalarEq(S(9), C(NativeTile));
            Select(11, C(1), C(0));
            ScalarEq(S(9), C(NativeDisplayTile));
            Select(11, C(1), S(11));
            add(Op(Gen5ShaderEncoding.Sopc, "SCmpLeU32", [S(9), C(LastDepthMacroTile)], []));
            Select(11, C(1), S(11));
            ScalarEq(S(11), C(1));
        }
        CompareNativeTile();
        add(Op(Gen5ShaderEncoding.Sop2, "SCselectB64", [C(0), S(26)], [Gen5Operand.Scalar(106)]));
        add(Op(Gen5ShaderEncoding.Sop1, "SMovB64", [Gen5Operand.Scalar(106)], [Gen5Operand.Scalar(126)]));
        var suffix = count switch { 2 => "Xy", 3 => "Xyz", 4 => "Xyzw", _ => "X" };
        add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Mubuf, (load ? "BufferLoadFormat" : "BufferStoreFormat") + suffix, [0, 0],
            load ? [V(3), S(0), C(0)] : [V(3), S(0), C(0), data], load ? [data] : [],
            new Gen5BufferMemoryControl(count, vector + 3, dataRegister, scalars[0], 0, false, true, false, false)) { AddressOffset = original.ProgramOffset });
        if (load && !packed)
            for (uint channel = 0, component = 0; channel < 4; channel++)
                if ((image.Dmask & (1u << (int)channel)) != 0)
                    add(Op(Gen5ShaderEncoding.Vop1, "VMovB32", [V(10 + channel)], [Gen5Operand.Vector(image.Data + component++)]));
        for (var word = 0u; word < DescriptorScalars; word++)
            Move(word, T(word));
        var marker = GcnImageDescriptor.NativeStorageMarker | (load ? 0 : GcnImageDescriptor.NativeStoreMarker);
        S2("SOrB32", 5, S(5), C(marker));
        CompareNativeTile();
        add(Op(Gen5ShaderEncoding.Sop2, "SCselectB64", [S(26), C(0)], [Gen5Operand.Scalar(106)]));
        add(Op(Gen5ShaderEncoding.Sop1, "SMovB64", [Gen5Operand.Scalar(106)], [Gen5Operand.Scalar(126)]));
        var coordinates = Enumerable.Range(0, image.Array || load ? 3 : 2)
            .Select(index => vector + (uint)(index < 2 ? index : index + 12)).ToArray();
        add(original with
        {
            Sources = [V(0), S(0)],
            Control = new Gen5ImageControl(image.Dmask, vector, coordinates, image.Data, scalars[0], 0,
                image.Array ? 3u : 1u, image.Array, (original.Words[0] & (1u << 13)) != 0,
                (original.Words[0] & (1u << 25)) != 0, false, false),
            AddressOffset = original.ProgramOffset,
        });
        add(Op(Gen5ShaderEncoding.Sop1, "SMovB64", [S(20)], [Gen5Operand.Scalar(126)]));
        add(Op(Gen5ShaderEncoding.Sop1, "SMovB64", [S(22)], [Gen5Operand.Scalar(106)]));
        ScalarEq(S(24), C(1));
    }
}
