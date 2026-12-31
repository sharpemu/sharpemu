// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

// The tiled block shapes the tiler shaders address, in the tile block kind order.
public enum TilerBlockShape
{
    Standard256B,
    Standard4KB,
    Standard4KB3D,
    Standard64KB,
    Standard64KB3D,
    Prt64KB,
    Prt64KB3D,
    RenderTarget64KB,
    Depth64KB,
    RenderTarget64KBGen5,
    Display4KBXor,
    Display64KBXor,
    Standard4KBXor,
    Standard4KB3DXor,
    GcnThin1D,
}

// What stands on the linear side of a block copy.
public enum TilerLinearSide
{
    Buffer,
    ArrayImage,
    VolumeImage,
    // The 32-bit float depth of an array, which a program samples and cannot store.
    DepthImage,
}

public enum HtileDepthEncoding
{
    Unorm16,
    Unorm24,
    Float32,
}

// Assembles the tiler compute shaders: block copies per shape and element size,
// the 16-bit depth conversions and the BGRA16 channel swap.
public static class TilerShaders
{
    public const int ArgumentCount = 16;

    // The argument that makes a detile read each 256-byte block of the tiled source as its first element.
    public const uint ExpandBlocksArgument = 14;

    public const uint OriginYArgument = 15;

    // An image has no slice stride: the argument holds its first layer or depth slice.
    public const uint ImageSliceArgument = 7;

    private enum Axis
    {
        X,
        Y,
        Z,
    }

    private readonly record struct Term(Axis Source, int Shift, uint Mask);

    private static Term X(int shift, uint mask) => new(Axis.X, shift, mask);

    private static Term Y(int shift, uint mask) => new(Axis.Y, shift, mask);

    private static Term Z(int shift, uint mask) => new(Axis.Z, shift, mask);

    // Bindings 0 and 1 are the dword arrays; binding 2 or the push block holds the arguments.
    private sealed class ShaderModuleContext
    {
        public readonly SpirvModuleBuilder Builder = new();
        public uint VoidType;
        public uint BooleanType;
        public uint UintType;
        public uint FloatType;
        public uint UnsignedVector3Type;
        public uint UintStoragePointer;
        public uint InputBufferVariable;
        public uint OutputBufferVariable;
        public uint ArgumentsVariable;
        public uint ArgumentPointerType;
        public uint InvocationVariable;
        public uint GlslInstructionSet;
        private readonly Dictionary<uint, uint> _constants = new();

        public ShaderModuleContext(bool pushConstants)
        {
            var module = Builder;
            module.AddCapability(SpirvCapability.Shader);
            GlslInstructionSet = module.ImportExtInst("GLSL.std.450");
            VoidType = module.TypeVoid();
            BooleanType = module.TypeBool();
            UintType = module.TypeInt(32, signed: false);
            FloatType = module.TypeFloat(32);
            UnsignedVector3Type = module.TypeVector(UintType, 3);

            var runtimeArray = module.TypeRuntimeArray(UintType);
            module.AddDecoration(runtimeArray, SpirvDecoration.ArrayStride, 4);
            var bufferStruct = module.TypeStruct(runtimeArray);
            module.AddDecoration(bufferStruct, SpirvDecoration.Block);
            module.AddMemberDecoration(bufferStruct, 0, SpirvDecoration.Offset, 0);
            var bufferPointer = module.TypePointer(SpirvStorageClass.StorageBuffer, bufferStruct);
            UintStoragePointer = module.TypePointer(SpirvStorageClass.StorageBuffer, UintType);
            InputBufferVariable = module.AddGlobalVariable(bufferPointer, SpirvStorageClass.StorageBuffer);
            module.AddName(InputBufferVariable, "input_buffer");
            module.AddDecoration(InputBufferVariable, SpirvDecoration.DescriptorSet, 0);
            module.AddDecoration(InputBufferVariable, SpirvDecoration.Binding, 0);
            module.AddDecoration(InputBufferVariable, SpirvDecoration.NonWritable);
            OutputBufferVariable = module.AddGlobalVariable(bufferPointer, SpirvStorageClass.StorageBuffer);
            module.AddName(OutputBufferVariable, "output_buffer");
            module.AddDecoration(OutputBufferVariable, SpirvDecoration.DescriptorSet, 0);
            module.AddDecoration(OutputBufferVariable, SpirvDecoration.Binding, 1);

            var members = new uint[ArgumentCount];
            Array.Fill(members, UintType);
            var argumentsStruct = module.TypeStruct(members);
            module.AddDecoration(argumentsStruct, SpirvDecoration.Block);
            for (uint member = 0; member < ArgumentCount; member++)
            {
                module.AddMemberDecoration(argumentsStruct, member, SpirvDecoration.Offset, member * 4);
            }

            var storageClass = pushConstants ? SpirvStorageClass.PushConstant : SpirvStorageClass.Uniform;
            var argumentsPointer = module.TypePointer(storageClass, argumentsStruct);
            ArgumentPointerType = module.TypePointer(storageClass, UintType);
            ArgumentsVariable = module.AddGlobalVariable(argumentsPointer, storageClass);
            module.AddName(ArgumentsVariable, "params");
            if (!pushConstants)
            {
                module.AddDecoration(ArgumentsVariable, SpirvDecoration.DescriptorSet, 0);
                module.AddDecoration(ArgumentsVariable, SpirvDecoration.Binding, 2);
            }
        }

        public uint GetUnsignedConstant(uint value)
        {
            if (!_constants.TryGetValue(value, out var constantIdentifier))
            {
                constantIdentifier = Builder.Constant(UintType, value);
                _constants[value] = constantIdentifier;
            }

            return constantIdentifier;
        }

        public uint LoadArgument(uint index)
        {
            var pointer = Builder.AddInstruction(SpirvOp.AccessChain, ArgumentPointerType, ArgumentsVariable, GetUnsignedConstant(index));
            return Builder.AddInstruction(SpirvOp.Load, UintType, pointer);
        }

        public uint GetWordPointer(uint bufferVariable, uint index) =>
            Builder.AddInstruction(SpirvOp.AccessChain, UintStoragePointer, bufferVariable, GetUnsignedConstant(0), index);

        public uint LoadWord(uint bufferVariable, uint index) => Builder.AddInstruction(SpirvOp.Load, UintType, GetWordPointer(bufferVariable, index));

        public uint ShiftLeft(uint value, uint bits) => bits == 0 ? value : Builder.AddInstruction(SpirvOp.ShiftLeftLogical, UintType, value, GetUnsignedConstant(bits));

        public uint ShiftRight(uint value, uint bits) => bits == 0 ? value : Builder.AddInstruction(SpirvOp.ShiftRightLogical, UintType, value, GetUnsignedConstant(bits));

        public uint And(uint left, uint right) => Builder.AddInstruction(SpirvOp.BitwiseAnd, UintType, left, right);

        public uint Or(uint left, uint right) => Builder.AddInstruction(SpirvOp.BitwiseOr, UintType, left, right);

        public uint Xor(uint left, uint right) => Builder.AddInstruction(SpirvOp.BitwiseXor, UintType, left, right);

        public uint Add(uint left, uint right) => Builder.AddInstruction(SpirvOp.IAdd, UintType, left, right);

        public uint Multiply(uint left, uint right) => Builder.AddInstruction(SpirvOp.IMul, UintType, left, right);

        public uint Divide(uint left, uint right) => Builder.AddInstruction(SpirvOp.UDiv, UintType, left, right);

        public uint StoredDepth(uint depth, float scale)
        {
            var scaled = Builder.AddInstruction(SpirvOp.FMul, FloatType, depth, Builder.ConstantFloat(FloatType, scale));
            return Builder.AddInstruction(SpirvOp.ConvertFToU, UintType, Builder.AddInstruction(SpirvOp.ExtInst, FloatType, GlslInstructionSet, 2, scaled));
        }

        public uint Fetch(uint plane, uint component, uint coord)
        {
            var texel = Builder.AddInstruction(SpirvOp.ImageFetch, Builder.TypeVector(component, 4), plane, coord, 2, GetUnsignedConstant(0));
            return Builder.AddInstruction(SpirvOp.CompositeExtract, component, texel, 0);
        }

        public uint Plane(uint component, uint binding, out uint variable, SpirvImageFormat format = SpirvImageFormat.Unknown,
            SpirvImageDim dimension = SpirvImageDim.Dim2D, bool arrayed = false)
        {
            var sampled = format == SpirvImageFormat.Unknown ? 1u : 2u;
            var type = Builder.TypeImage(component, dimension, false, arrayed, false, sampled, format);
            variable = Builder.AddGlobalVariable(Builder.TypePointer(SpirvStorageClass.UniformConstant, type), SpirvStorageClass.UniformConstant);
            Builder.AddDecoration(variable, SpirvDecoration.DescriptorSet, 0);
            Builder.AddDecoration(variable, SpirvDecoration.Binding, binding);
            return Builder.AddInstruction(SpirvOp.Load, type, variable);
        }

        public uint Invocation()
        {
            var inputPointer = Builder.TypePointer(SpirvStorageClass.Input, UnsignedVector3Type);
            InvocationVariable = Builder.AddGlobalVariable(inputPointer, SpirvStorageClass.Input);
            Builder.AddName(InvocationVariable, "gl_GlobalInvocationID");
            Builder.AddDecoration(InvocationVariable, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.GlobalInvocationId);
            return InvocationVariable;
        }

        // Ends the invocation when the condition holds; the body continues in a new block.
        public void ReturnWhen(uint condition)
        {
            var exitLabel = Builder.AllocateId();
            var bodyLabel = Builder.AllocateId();
            Builder.AddStatement(SpirvOp.SelectionMerge, bodyLabel, 0);
            Builder.AddStatement(SpirvOp.BranchConditional, condition, exitLabel, bodyLabel);
            Builder.AddLabel(exitLabel);
            Builder.AddStatement(SpirvOp.Return);
            Builder.AddLabel(bodyLabel);
        }

        public byte[] Finish(uint main, uint localX, uint localY, params ReadOnlySpan<uint> planes)
        {
            Builder.AddExecutionMode(main, SpirvExecutionMode.LocalSize, localX, localY, 1);
            Builder.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", [InvocationVariable, InputBufferVariable, OutputBufferVariable, ArgumentsVariable, .. planes]);
            return Builder.Build();
        }
    }

    private static uint Log2(uint value) => (uint)System.Numerics.BitOperations.TrailingZeroCount(value);

    private static Term[] StandardTerms(uint bytes) => bytes switch
    {
        1 => [Y(4, 0x1f0), Y(5, 0x400), X(0, 0x00f), X(5, 0x200), X(6, 0x800)],
        2 => [Y(4, 0x070), Y(5, 0x100), Y(6, 0x400), X(1, 0x00e), X(4, 0x080), X(5, 0x200), X(6, 0x800)],
        4 => [Y(4, 0x070), Y(5, 0x100), Y(6, 0x400), X(2, 0x00c), X(5, 0x080), X(6, 0x200), X(7, 0x800)],
        8 => [Y(4, 0x030), Y(6, 0x100), Y(7, 0x400), X(3, 0x008), X(5, 0x0c0), X(6, 0x200), X(7, 0x800)],
        _ => [Y(4, 0x030), Y(6, 0x100), Y(7, 0x400), X(6, 0x0c0), X(7, 0x200), X(8, 0x800)],
    };

    private static Term[] Standard3DTerms(uint bytes) => bytes switch
    {
        1 => [X(0, 3), X(4, 0x40), X(6, 0x200), Y(3, 8), Y(4, 0x20), Y(6, 0x100), Y(8, 0x800), Z(2, 4), Z(3, 0x10), Z(5, 0x80), Z(7, 0x400)],
        2 => [X(1, 2), X(5, 0x40), X(7, 0x200), Y(3, 8), Y(4, 0x20), Y(6, 0x100), Y(8, 0x800), Z(2, 4), Z(3, 0x10), Z(5, 0x80), Z(7, 0x400)],
        4 => [X(2, 4), X(5, 0x40), X(7, 0x200), Y(3, 8), Y(4, 0x20), Y(6, 0x100), Y(8, 0x800), Z(4, 0x10), Z(6, 0x80), Z(8, 0x400)],
        8 => [X(3, 8), X(5, 0x40), X(7, 0x200), Y(5, 0x20), Y(7, 0x100), Y(9, 0x800), Z(4, 0x10), Z(6, 0x80), Z(8, 0x400)],
        _ => [X(6, 0x40), X(8, 0x200), Y(5, 0x20), Y(7, 0x100), Y(9, 0x800), Z(4, 0x10), Z(6, 0x80), Z(8, 0x400)],
    };

    private static Term[] Standard64KBTerms(uint bytes) => bytes switch
    {
        1 => [X(0, 0x0f), X(5, 0x200), X(6, 0x800), X(7, 0x2000), X(8, 0x8000), Y(4, 0x1f0), Y(5, 0x400), Y(6, 0x1000), Y(7, 0x4000)],
        2 => [X(1, 0x00e), X(4, 0x080), X(5, 0x200), X(6, 0x800), X(7, 0x2000), X(8, 0x8000), Y(4, 0x070), Y(5, 0x100), Y(6, 0x400), Y(7, 0x1000), Y(8, 0x4000)],
        4 => [X(2, 0x00c), X(5, 0x080), X(6, 0x200), X(7, 0x800), X(8, 0x2000), X(9, 0x8000), Y(4, 0x070), Y(5, 0x100), Y(6, 0x400), Y(7, 0x1000), Y(8, 0x4000)],
        8 => [X(3, 0x008), X(5, 0x0c0), X(6, 0x200), X(7, 0x800), X(8, 0x2000), X(9, 0x8000), Y(4, 0x030), Y(6, 0x100), Y(7, 0x400), Y(8, 0x1000), Y(9, 0x4000)],
        _ => [X(6, 0x0c0), X(7, 0x200), X(8, 0x800), X(9, 0x2000), X(10, 0x8000), Y(4, 0x030), Y(6, 0x100), Y(7, 0x400), Y(8, 0x1000), Y(9, 0x4000)],
    };

    private readonly record struct AddressBit(Axis Source, byte Bit);

    private static AddressBit BX(byte bit) => new(Axis.X, bit);

    private static AddressBit BY(byte bit) => new(Axis.Y, bit);

    private static AddressBit[] BXY(byte x, byte y) => [BX(x), BY(y)];

    // Keep the RB+ address bits consistent with the CPU tile layout.
    private static readonly AddressBit[][][] RenderTargetAddressBits =
    [
        [
            [BX(0)], [BX(1)], [BX(2)], [BX(3)], [BY(0)], [BY(1)], [BY(2)], [BY(3)],
            BXY(7, 4).Concat([BY(7)]).ToArray(), BXY(4, 4), BXY(6, 5), BXY(5, 6), [BX(6)], [BY(6)], BXY(7, 8), BXY(8, 7),
        ],
        [
            [], [BX(0)], [BX(1)], [BX(2)], [BY(0)], [BY(1)], [BY(2)], [BX(3)],
            BXY(7, 4).Concat([BY(7)]).ToArray(), BXY(4, 4), BXY(6, 5), BXY(5, 6), [BY(3)], [BX(6)], BXY(7, 7), BXY(8, 6),
        ],
        [
            [], [], [BX(0)], [BX(1)], [BY(0)], [BY(1)], [BX(2)], [BY(2)],
            BXY(7, 4).Concat([BY(7)]).ToArray(), BXY(4, 4), BXY(6, 5), BXY(5, 6), [BX(3)], [BY(3)], BXY(6, 7), BXY(7, 6),
        ],
        [
            [], [], [], [BX(0)], [BY(0)], [BX(1)], [BX(2)], [BY(1)],
            BXY(7, 4).Concat([BY(7)]).ToArray(), BXY(4, 4), BXY(6, 5), BXY(5, 6), [BY(2)], [BX(3)], BXY(7, 3), BXY(6, 6),
        ],
        [
            [], [], [], [], [BX(0)], [BY(0)], [BX(1)], [BY(1)],
            BXY(7, 4).Concat([BY(7)]).ToArray(), BXY(4, 4), BXY(6, 5), BXY(5, 6), [BX(2)], [BY(2)], BXY(6, 3), BXY(3, 6),
        ],
    ];

    private static uint RenderTargetOffset(ShaderModuleContext shaderModule, uint x, uint y, uint bytes)
    {
        uint offset = shaderModule.GetUnsignedConstant(0);
        var table = RenderTargetAddressBits[Log2(bytes)];
        for (uint destination = 0; destination < table.Length; destination++)
        {
            foreach (var bit in table[destination])
            {
                offset = shaderModule.Xor(offset, Bit(shaderModule, bit.Source == Axis.X ? x : y, bit.Bit, destination));
            }
        }

        return offset;
    }

    private static Term[] Gen5RenderTargetTerms(uint bytes) => bytes switch
    {
        1 => [Y(2, 0x008), Y(4, 0x010), Y(3, 0x0a0), Y(5, 0xf00), Y(6, 0x1000), Y(7, 0x4000), X(0, 0x007), X(3, 0x040), X(5, 0x300), X(4, 0x400), X(6, 0x800), X(7, 0x2000), X(8, 0x8000)],
        2 => [Y(4, 0x070), Y(5, 0xf00), Y(8, 0x5000), X(1, 0x00e), X(4, 0x480), X(5, 0x300), X(6, 0x800), X(7, 0x2000), X(8, 0x8000)],
        4 => [Y(4, 0x070), Y(5, 0xf00), Y(9, 0x1000), Y(8, 0x4000), X(2, 0x00c), X(5, 0x380), X(4, 0x400), X(6, 0x800), X(9, 0xa000)],
        8 => [Y(4, 0x010), Y(6, 0x080), Y(5, 0xf00), Y(10, 0x5000), X(3, 0x008), X(4, 0x460), X(5, 0x300), X(6, 0x800), X(10, 0x2000), X(9, 0x8000)],
        _ => [X(4, 0x410), X(5, 0x340), X(6, 0x800), X(11, 0xa000), Y(5, 0xf20), Y(6, 0x080), Y(10, 0x1000), Y(11, 0x4000)],
    };

    private static Term[] Display4KBXorTerms(uint bytes) => bytes switch
    {
        1 => [X(0, 0x007), X(3, 0x040), X(1, 0x100), X(5, 0x200), X(4, 0x400), X(6, 0x800), Y(3, 0x020), Y(4, 0x190), Y(2, 0x208), Y(5, 0xc00)],
        2 => [X(1, 0x10e), X(5, 0x200), X(4, 0x480), X(6, 0x800), Y(4, 0x070), Y(5, 0x100), Y(3, 0x200), Y(6, 0xc00)],
        4 => [X(2, 0x10c), X(6, 0x200), X(5, 0x480), X(7, 0x800), Y(4, 0x070), Y(5, 0x100), Y(3, 0x200), Y(6, 0xc00)],
        8 => [X(3, 0x008), X(4, 0x060), X(2, 0x100), X(6, 0x200), X(5, 0x400), X(7, 0x800), Y(6, 0x180), Y(4, 0x210), Y(7, 0xc00)],
        _ => [X(4, 0x010), X(5, 0x040), X(3, 0x100), X(7, 0x200), X(6, 0x400), X(8, 0x800), Y(5, 0x020), Y(6, 0x180), Y(4, 0x200), Y(7, 0xc00)],
    };

    private static Term[] Standard4KBXorTerms(uint bytes) => bytes switch
    {
        1 => [X(0, 0x00f), X(1, 0x100), X(5, 0x200), X(4, 0x400), X(6, 0x800), Y(4, 0x1f0), Y(2, 0x200), Y(5, 0xc00)],
        2 => [X(1, 0x10e), X(5, 0x200), X(4, 0x480), X(6, 0x800), Y(4, 0x070), Y(5, 0x100), Y(3, 0x200), Y(6, 0xc00)],
        4 => [X(2, 0x10c), X(6, 0x200), X(5, 0x480), X(7, 0x800), Y(4, 0x070), Y(5, 0x100), Y(3, 0x200), Y(6, 0xc00)],
        8 => [X(3, 0x008), X(2, 0x100), X(6, 0x200), X(5, 0x4c0), X(7, 0x800), Y(6, 0x100), Y(4, 0x230), Y(7, 0xc00)],
        _ => [X(3, 0x100), X(7, 0x200), X(6, 0x4c0), X(8, 0x800), Y(6, 0x100), Y(4, 0x230), Y(7, 0xc00)],
    };

    private static Term[] Standard4KB3DXorTerms(uint bytes) => bytes switch
    {
        1 => [X(0, 0x003), X(2, 0x100), X(4, 0x040), X(5, 0x400), X(6, 0x200), X(7, 0x800), Y(3, 0x008), Y(4, 0x220), Y(6, 0x500), Y(8, 0x800), Z(2, 0x104), Z(3, 0x010), Z(4, 0x200), Z(5, 0x080), Z(7, 0xc00)],
        2 => [X(1, 0x002), X(3, 0x100), X(5, 0x040), X(6, 0x400), X(7, 0x200), X(8, 0x800), Y(3, 0x008), Y(4, 0x220), Y(6, 0x500), Y(8, 0x800), Z(2, 0x104), Z(3, 0x010), Z(4, 0x200), Z(5, 0x080), Z(7, 0xc00)],
        4 => [X(2, 0x004), X(3, 0x100), X(5, 0x040), X(6, 0x400), X(7, 0x200), X(8, 0x800), Y(3, 0x008), Y(4, 0x220), Y(6, 0x500), Y(8, 0x800), Z(3, 0x100), Z(4, 0x010), Z(5, 0x200), Z(6, 0x080), Z(8, 0xc00)],
        8 => [X(3, 0x108), X(5, 0x040), X(6, 0x400), X(7, 0x200), X(8, 0x800), Y(5, 0x220), Y(7, 0x500), Y(9, 0x800), Z(3, 0x100), Z(4, 0x010), Z(5, 0x200), Z(6, 0x080), Z(8, 0xc00)],
        _ => [X(4, 0x100), X(6, 0x040), X(7, 0x400), X(8, 0x200), X(9, 0x800), Y(5, 0x220), Y(7, 0x500), Y(9, 0x800), Z(3, 0x100), Z(4, 0x010), Z(5, 0x200), Z(6, 0x080), Z(8, 0xc00)],
    };

    private static Term[] Display64KBXorTerms(uint bytes) => bytes switch
    {
        1 => [X(0, 0x0007), X(3, 0x0040), X(1, 0x0100), X(5, 0x0200), X(4, 0x0400), X(6, 0x0800), X(7, 0x2000), X(8, 0x8000), Y(3, 0x0020), Y(4, 0x0190), Y(2, 0x0208), Y(5, 0x0c00), Y(6, 0x1000), Y(7, 0x4000)],
        2 => [X(1, 0x010e), X(5, 0x0200), X(4, 0x0480), X(6, 0x0800), X(7, 0x2000), X(8, 0x8000), Y(4, 0x0070), Y(5, 0x0100), Y(3, 0x0200), Y(6, 0x0c00), Y(7, 0x1000), Y(8, 0x4000)],
        4 => [X(2, 0x010c), X(6, 0x0200), X(5, 0x0480), X(7, 0x0800), X(8, 0x2000), X(9, 0x8000), Y(4, 0x0070), Y(5, 0x0100), Y(3, 0x0200), Y(6, 0x0c00), Y(7, 0x1000), Y(8, 0x4000)],
        8 => [X(3, 0x0008), X(4, 0x0060), X(2, 0x0100), X(6, 0x0200), X(5, 0x0400), X(7, 0x0800), X(8, 0x2000), X(9, 0x8000), Y(6, 0x0180), Y(4, 0x0210), Y(7, 0x0c00), Y(8, 0x1000), Y(9, 0x4000)],
        _ => [X(4, 0x0010), X(5, 0x0040), X(3, 0x0100), X(7, 0x0200), X(6, 0x0400), X(8, 0x0800), X(9, 0x2000), X(10, 0x8000), Y(5, 0x0020), Y(6, 0x0180), Y(4, 0x0200), Y(7, 0x0c00), Y(8, 0x1000), Y(9, 0x4000)],
    };

    private static Term[] DepthTerms(uint bytes) => bytes switch
    {
        1 => [X(0, 1), X(1, 0x004), X(2, 0x010), X(3, 0x040), X(5, 0x300), X(4, 0x400), X(6, 0x800), X(7, 0x2000), X(8, 0x8000), Y(1, 0x002), Y(2, 0x008), Y(3, 0x0a0), Y(5, 0xf00), Y(6, 0x1000), Y(7, 0x4000)],
        2 => [X(1, 0x002), X(2, 0x008), X(3, 0x020), X(4, 0x480), X(5, 0x300), X(6, 0x800), X(7, 0x2000), X(8, 0x8000), Y(2, 0x004), Y(3, 0x010), Y(4, 0x040), Y(5, 0xf00), Y(8, 0x5000)],
        4 => [X(2, 0x004), X(3, 0x010), X(4, 0x440), X(5, 0x300), X(6, 0x800), X(9, 0xa000), Y(3, 0x008), Y(4, 0x020), Y(5, 0xf80), Y(9, 0x1000), Y(8, 0x4000)],
        _ => [X(3, 0x008), X(4, 0x420), X(5, 0x380), X(6, 0x800), X(10, 0x2000), X(9, 0x8000), Y(4, 0x010), Y(5, 0xf40), Y(10, 0x5000)],
    };

    private static (uint Width, uint Height, uint Depth) ThinExtent(uint blockBytes, uint bytes, uint widthForOneOrTwoByteElements, uint widthForFourOrEightByteElements, uint widthForSixteenByteElements)
    {
        var width = bytes <= 2 ? widthForOneOrTwoByteElements : bytes <= 8 ? widthForFourOrEightByteElements : widthForSixteenByteElements;
        return (width, blockBytes / (width * bytes), 1);
    }

    private static (uint Width, uint Height, uint Depth) Thick4KBExtent(uint bytes) => bytes switch
    {
        1 => (16, 16, 16),
        2 => (8, 16, 16),
        4 => (8, 16, 8),
        8 => (8, 8, 8),
        _ => (4, 8, 8),
    };

    private static (uint Width, uint Height, uint Depth) Thick64KBExtent(uint bytes) => bytes switch
    {
        1 => (64, 32, 32),
        2 => (32, 32, 32),
        4 => (32, 32, 16),
        8 => (32, 16, 16),
        _ => (16, 16, 16),
    };

    private static uint XorTerms(ShaderModuleContext shaderModule, uint x, uint y, uint z, Term[] terms)
    {
        uint? result = null;
        foreach (var term in terms)
        {
            var source = term.Source switch { Axis.X => x, Axis.Y => y, _ => z };
            var value = shaderModule.And(shaderModule.ShiftLeft(source, (uint)term.Shift), shaderModule.GetUnsignedConstant(term.Mask));
            result = result is { } current ? shaderModule.Xor(current, value) : value;
        }

        return result!.Value;
    }

    private static uint Bit(ShaderModuleContext shaderModule, uint value, uint sourceBit, uint destinationBit) =>
        shaderModule.ShiftLeft(shaderModule.And(shaderModule.ShiftRight(value, sourceBit), shaderModule.GetUnsignedConstant(1)), destinationBit);

    private static uint Standard64KB3DOffset(ShaderModuleContext shaderModule, uint x, uint y, uint z, uint bytes)
    {
        uint[] s = bytes switch { 1 => [4, 4, 4, 5], 2 => [3, 4, 4, 4], 4 => [3, 3, 4, 4], 8 => [3, 3, 3, 4], _ => [2, 3, 3, 3] };
        var offset = XorTerms(shaderModule, x, y, z, Standard3DTerms(bytes));
        return shaderModule.Xor(shaderModule.Xor(shaderModule.Xor(shaderModule.Xor(offset, Bit(shaderModule, x, s[0], 12)), Bit(shaderModule, z, s[1], 13)), Bit(shaderModule, y, s[2], 14)), Bit(shaderModule, x, s[3], 15));
    }

    private static uint ZSpread(ShaderModuleContext shaderModule, uint z) =>
        shaderModule.Xor(shaderModule.Xor(shaderModule.Xor(shaderModule.ShiftLeft(shaderModule.And(z, shaderModule.GetUnsignedConstant(8)), 5), shaderModule.ShiftLeft(shaderModule.And(z, shaderModule.GetUnsignedConstant(4)), 7)), shaderModule.ShiftLeft(shaderModule.And(z, shaderModule.GetUnsignedConstant(2)), 9)), shaderModule.ShiftLeft(shaderModule.And(z, shaderModule.GetUnsignedConstant(1)), 11));

    private static ((uint Width, uint Height, uint Depth) Extent, uint BlockBytes) Shape(TilerBlockShape shape, uint bytes) => shape switch
    {
        TilerBlockShape.Standard256B => (ThinExtent(256, bytes, 16, 8, 4), 256),
        TilerBlockShape.Standard4KB or TilerBlockShape.Display4KBXor or TilerBlockShape.Standard4KBXor => (ThinExtent(4096, bytes, 64, 32, 16), 4096),
        TilerBlockShape.Standard4KB3D or TilerBlockShape.Standard4KB3DXor => (Thick4KBExtent(bytes), 4096),
        TilerBlockShape.Standard64KB or TilerBlockShape.Prt64KB or TilerBlockShape.RenderTarget64KB or TilerBlockShape.RenderTarget64KBGen5
            or TilerBlockShape.Display64KBXor => (ThinExtent(65536, bytes, 256, 128, 64), 65536),
        TilerBlockShape.Standard64KB3D or TilerBlockShape.Prt64KB3D => (Thick64KBExtent(bytes), 65536),
        TilerBlockShape.Depth64KB => (ThinExtent(65536, bytes, 256, 128, 128), 65536),
        TilerBlockShape.GcnThin1D => ((8, 8, 1), 64 * bytes),
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    private static Term[] GcnThin1DTerms(uint bytes)
    {
        var b = (int)Log2(bytes);
        return
        [
            X(b, 1u << b), Y(b + 1, 1u << (b + 1)), X(b + 1, 1u << (b + 2)),
            Y(b + 2, 1u << (b + 3)), X(b + 2, 1u << (b + 4)), Y(b + 3, 1u << (b + 5)),
        ];
    }

    private static uint BlockOffset(ShaderModuleContext shaderModule, TilerBlockShape shape, uint bytes, uint x, uint y, uint z)
    {
        switch (shape)
        {
            case TilerBlockShape.Standard256B:
                return shaderModule.And(XorTerms(shaderModule, x, y, z, StandardTerms(bytes)), shaderModule.GetUnsignedConstant(0xff));
            case TilerBlockShape.Standard4KB:
                return XorTerms(shaderModule, x, y, z, StandardTerms(bytes));
            case TilerBlockShape.Standard4KB3D:
                return XorTerms(shaderModule, x, y, z, Standard3DTerms(bytes));
            case TilerBlockShape.Standard64KB:
                return XorTerms(shaderModule, x, y, z, Standard64KBTerms(bytes));
            case TilerBlockShape.Standard64KB3D:
                return Standard64KB3DOffset(shaderModule, x, y, z, bytes);
            case TilerBlockShape.Prt64KB:
            {
                uint[] s = bytes switch { 1 => [7, 7, 6, 6], 2 => [7, 6, 6, 5], 4 => [6, 6, 5, 5], 8 => [6, 5, 5, 4], _ => [5, 5, 4, 4] };
                var delta = shaderModule.Xor(shaderModule.Xor(shaderModule.Xor(Bit(shaderModule, x, s[0], 8), Bit(shaderModule, y, s[1], 9)), Bit(shaderModule, x, s[2], 10)), Bit(shaderModule, y, s[3], 11));
                return shaderModule.Xor(XorTerms(shaderModule, x, y, z, Standard64KBTerms(bytes)), delta);
            }
            case TilerBlockShape.Prt64KB3D:
            {
                uint[] s = bytes switch { 1 => [4, 5, 4, 4], 2 => [4, 4, 3, 4], 4 => [4, 4, 3, 3], 8 => [3, 4, 3, 3], _ => [3, 3, 2, 3] };
                var delta = shaderModule.Xor(shaderModule.Xor(shaderModule.Xor(Bit(shaderModule, y, s[0], 10), Bit(shaderModule, x, s[1], 10)), Bit(shaderModule, x, s[2], 11)), Bit(shaderModule, z, s[3], 11));
                return shaderModule.Xor(Standard64KB3DOffset(shaderModule, x, y, z, bytes), delta);
            }
            case TilerBlockShape.RenderTarget64KB:
                return shaderModule.Xor(RenderTargetOffset(shaderModule, x, y, bytes), ZSpread(shaderModule, z));
            case TilerBlockShape.RenderTarget64KBGen5:
                return shaderModule.Xor(XorTerms(shaderModule, x, y, z, Gen5RenderTargetTerms(bytes)), ZSpread(shaderModule, z));
            case TilerBlockShape.Depth64KB:
                return shaderModule.Xor(ZSpread(shaderModule, z), XorTerms(shaderModule, x, y, z, DepthTerms(bytes)));
            case TilerBlockShape.Display4KBXor:
                return shaderModule.Xor(XorTerms(shaderModule, x, y, z, Display4KBXorTerms(bytes)), ZSpread(shaderModule, z));
            case TilerBlockShape.Display64KBXor:
                return shaderModule.Xor(XorTerms(shaderModule, x, y, z, Display64KBXorTerms(bytes)), ZSpread(shaderModule, z));
            case TilerBlockShape.Standard4KBXor:
                return shaderModule.Xor(XorTerms(shaderModule, x, y, z, Standard4KBXorTerms(bytes)), ZSpread(shaderModule, z));
            case TilerBlockShape.Standard4KB3DXor:
                return XorTerms(shaderModule, x, y, z, Standard4KB3DXorTerms(bytes));
            case TilerBlockShape.GcnThin1D:
                return XorTerms(shaderModule, x, y, z, GcnThin1DTerms(bytes));
            default:
                throw new ArgumentOutOfRangeException(nameof(shape));
        }
    }

    private static void CopyElement(ShaderModuleContext shaderModule, uint source, uint destination, uint bytes)
    {
        if (bytes >= 4)
        {
            for (uint wordOffset = 0; wordOffset < bytes; wordOffset += 4)
            {
                var value = shaderModule.LoadWord(shaderModule.InputBufferVariable, shaderModule.ShiftRight(shaderModule.Add(source, shaderModule.GetUnsignedConstant(wordOffset)), 2));
                shaderModule.Builder.AddStatement(SpirvOp.Store, shaderModule.GetWordPointer(shaderModule.OutputBufferVariable, shaderModule.ShiftRight(shaderModule.Add(destination, shaderModule.GetUnsignedConstant(wordOffset)), 2)), value);
            }

            return;
        }

        StoreNarrowElement(shaderModule, LoadNarrowElement(shaderModule, source, bytes), destination, bytes);
    }

    private static void StoreNarrowElement(ShaderModuleContext shaderModule, uint value, uint destination, uint bytes)
    {
        var mask = shaderModule.GetUnsignedConstant(bytes == 1 ? 0xffu : 0xffffu);
        var shift = shaderModule.Multiply(shaderModule.And(destination, shaderModule.GetUnsignedConstant(3)), shaderModule.GetUnsignedConstant(8));
        var target = shaderModule.GetWordPointer(shaderModule.OutputBufferVariable, shaderModule.ShiftRight(destination, 2));
        var clearMask = shaderModule.Builder.AddInstruction(SpirvOp.Not, shaderModule.UintType, shaderModule.Builder.AddInstruction(SpirvOp.ShiftLeftLogical, shaderModule.UintType, mask, shift));
        shaderModule.Builder.AddInstruction(SpirvOp.AtomicAnd, shaderModule.UintType, target, shaderModule.GetUnsignedConstant(1), shaderModule.GetUnsignedConstant(0), clearMask);
        shaderModule.Builder.AddInstruction(SpirvOp.AtomicOr, shaderModule.UintType, target, shaderModule.GetUnsignedConstant(1), shaderModule.GetUnsignedConstant(0), shaderModule.Builder.AddInstruction(SpirvOp.ShiftLeftLogical, shaderModule.UintType, value, shift));
    }

    // The byte or half word at the address, in the low bits.
    private static uint LoadNarrowElement(ShaderModuleContext shaderModule, uint source, uint bytes)
    {
        var loaded = shaderModule.LoadWord(shaderModule.InputBufferVariable, shaderModule.ShiftRight(source, 2));
        var shift = shaderModule.Multiply(shaderModule.And(source, shaderModule.GetUnsignedConstant(3)), shaderModule.GetUnsignedConstant(8));
        return shaderModule.And(shaderModule.Builder.AddInstruction(SpirvOp.ShiftRightLogical, shaderModule.UintType, loaded, shift),
            shaderModule.GetUnsignedConstant(bytes == 1 ? 0xffu : 0xffffu));
    }

    // Copies elements narrower than a dword to a linear row. The first element of a dword whose elements all belong to the row
    // stores the whole dword and the others do nothing: neighbors of one dword that each do two atomics on it took four times
    // as long. A dword that the row shares with other bytes keeps those with the atomics.
    private static void CopyToLinearRow(ShaderModuleContext shaderModule, Func<uint, uint> sourceOf, uint destination, uint x, uint bytes)
    {
        var builder = shaderModule.Builder;
        var count = 4 / bytes;
        var slot = shaderModule.ShiftRight(shaderModule.And(destination, shaderModule.GetUnsignedConstant(3)), Log2(bytes));
        // A dword that begins before the row wraps to a coordinate past its end.
        var first = builder.AddInstruction(SpirvOp.ISub, shaderModule.UintType, x, slot);
        var last = shaderModule.Add(first, shaderModule.GetUnsignedConstant(count - 1));
        var width = shaderModule.LoadArgument(2);
        var whole = builder.AddInstruction(SpirvOp.LogicalAnd, shaderModule.BooleanType,
            builder.AddInstruction(SpirvOp.ULessThan, shaderModule.BooleanType, first, width),
            builder.AddInstruction(SpirvOp.ULessThan, shaderModule.BooleanType, last, width));
        var wholeLabel = builder.AllocateId();
        var sharedLabel = builder.AllocateId();
        var mergeLabel = builder.AllocateId();
        builder.AddStatement(SpirvOp.SelectionMerge, mergeLabel, 0);
        builder.AddStatement(SpirvOp.BranchConditional, whole, wholeLabel, sharedLabel);

        builder.AddLabel(wholeLabel);
        shaderModule.ReturnWhen(builder.AddInstruction(SpirvOp.INotEqual, shaderModule.BooleanType, slot, shaderModule.GetUnsignedConstant(0)));
        var word = LoadNarrowElement(shaderModule, sourceOf(x), bytes);
        for (uint index = 1; index < count; index++)
        {
            var element = LoadNarrowElement(shaderModule, sourceOf(shaderModule.Add(x, shaderModule.GetUnsignedConstant(index))), bytes);
            word = shaderModule.Or(word, shaderModule.ShiftLeft(element, index * bytes * 8));
        }

        builder.AddStatement(SpirvOp.Store, shaderModule.GetWordPointer(shaderModule.OutputBufferVariable, shaderModule.ShiftRight(destination, 2)), word);
        builder.AddStatement(SpirvOp.Branch, mergeLabel);

        builder.AddLabel(sharedLabel);
        CopyElement(shaderModule, sourceOf(x), destination, bytes);
        builder.AddStatement(SpirvOp.Branch, mergeLabel);
        builder.AddLabel(mergeLabel);
    }

    // Copies a texel's bits between the image and the tiled element.
    private static uint CopyImageElement(ShaderModuleContext shaderModule, TilerLinearSide side, uint coord, uint tiled, uint bytes, bool toTiled)
    {
        var builder = shaderModule.Builder;
        if (side == TilerLinearSide.DepthImage)
        {
            var depths = shaderModule.Plane(shaderModule.FloatType, 3, out var sampled, arrayed: true);
            var bits = builder.AddInstruction(SpirvOp.Bitcast, shaderModule.UintType, shaderModule.Fetch(depths, shaderModule.FloatType, coord));
            builder.AddStatement(SpirvOp.Store, shaderModule.GetWordPointer(shaderModule.OutputBufferVariable, shaderModule.ShiftRight(tiled, 2)), bits);
            return sampled;
        }

        var format = bytes switch
        {
            1 => SpirvImageFormat.R8ui,
            2 => SpirvImageFormat.R16ui,
            4 => SpirvImageFormat.R32ui,
            8 => SpirvImageFormat.Rg32ui,
            _ => SpirvImageFormat.Rgba32ui,
        };
        if (format is not (SpirvImageFormat.R32ui or SpirvImageFormat.Rgba32ui)) builder.AddCapability(SpirvCapability.StorageImageExtendedFormats);
        var volume = side == TilerLinearSide.VolumeImage;
        var view = shaderModule.Plane(shaderModule.UintType, 5, out var plane, format, volume ? SpirvImageDim.Dim3D : SpirvImageDim.Dim2D, arrayed: !volume);
        var words = new uint[Math.Max(bytes / 4, 1)];
        uint Word(uint index) => shaderModule.ShiftRight(shaderModule.Add(tiled, shaderModule.GetUnsignedConstant(index * 4)), 2);
        if (!toTiled)
        {
            for (uint index = 0; index < words.Length; index++)
            {
                words[index] = bytes < 4 ? LoadNarrowElement(shaderModule, tiled, bytes) : shaderModule.LoadWord(shaderModule.InputBufferVariable, Word(index));
            }

            var value = words.Length == 1 ? words[0]
                : builder.AddInstruction(SpirvOp.CompositeConstruct, builder.TypeVector(shaderModule.UintType, (uint)words.Length), words);
            builder.AddStatement(SpirvOp.ImageWrite, view, coord, value);
            return plane;
        }

        builder.AddDecoration(plane, SpirvDecoration.NonWritable);
        var texel = builder.AddInstruction(SpirvOp.ImageRead, builder.TypeVector(shaderModule.UintType, 4), view, coord);
        for (uint index = 0; index < words.Length; index++)
        {
            var value = builder.AddInstruction(SpirvOp.CompositeExtract, shaderModule.UintType, texel, index);
            if (bytes < 4) StoreNarrowElement(shaderModule, value, tiled, bytes);
            else builder.AddStatement(SpirvOp.Store, shaderModule.GetWordPointer(shaderModule.OutputBufferVariable, Word(index)), value);
        }

        return plane;
    }

    // Create one module for each block shape, element size, transfer direction and linear side.
    public static byte[] CreateBlockCopy(TilerBlockShape shape, uint elementBytes, bool toTiled, TilerLinearSide side = TilerLinearSide.Buffer)
    {
        if (elementBytes is not (1 or 2 or 4 or 8 or 16) || (side == TilerLinearSide.DepthImage && elementBytes != 4))
        {
            throw new ArgumentOutOfRangeException(nameof(elementBytes));
        }

        if (side == TilerLinearSide.DepthImage && !toTiled)
        {
            throw new ArgumentOutOfRangeException(nameof(side));
        }

        var shaderModule = new ShaderModuleContext(pushConstants: false);
        var builder = shaderModule.Builder;
        var (extent, blockBytes) = Shape(shape, elementBytes);
        var invocationVar = shaderModule.Invocation();
        var functionType = builder.TypeFunction(shaderModule.VoidType);
        var main = builder.BeginFunction(shaderModule.VoidType, functionType);
        builder.AddName(main, "main");
        builder.AddLabel();

        var invocation = builder.AddInstruction(SpirvOp.Load, shaderModule.UnsignedVector3Type, invocationVar);
        var px = builder.AddInstruction(SpirvOp.CompositeExtract, shaderModule.UintType, invocation, 0);
        var py = builder.AddInstruction(SpirvOp.CompositeExtract, shaderModule.UintType, invocation, 1);
        var pz = builder.AddInstruction(SpirvOp.CompositeExtract, shaderModule.UintType, invocation, 2);
        var outsideX = builder.AddInstruction(SpirvOp.UGreaterThanEqual, shaderModule.BooleanType, px, shaderModule.LoadArgument(2));
        var outsideY = builder.AddInstruction(SpirvOp.UGreaterThanEqual, shaderModule.BooleanType, py, shaderModule.LoadArgument(3));
        var outsideZ = builder.AddInstruction(SpirvOp.UGreaterThanEqual, shaderModule.BooleanType, pz, shaderModule.LoadArgument(4));
        var outside = builder.AddInstruction(SpirvOp.LogicalOr, shaderModule.BooleanType, builder.AddInstruction(SpirvOp.LogicalOr, shaderModule.BooleanType, outsideX, outsideY), outsideZ);
        shaderModule.ReturnWhen(outside);

        var tail = builder.AddInstruction(SpirvOp.INotEqual, shaderModule.BooleanType, shaderModule.LoadArgument(12), shaderModule.GetUnsignedConstant(0));
        var surfaceY = shaderModule.Add(py, shaderModule.LoadArgument(OriginYArgument));
        var swizzleY = builder.AddInstruction(SpirvOp.Select, shaderModule.UintType, tail, shaderModule.Add(py, shaderModule.LoadArgument(11)), surfaceY);
        var blockY = builder.AddInstruction(SpirvOp.Select, shaderModule.UintType, tail, shaderModule.GetUnsignedConstant(0), shaderModule.Divide(py, shaderModule.GetUnsignedConstant(extent.Height)));
        var blockZ = builder.AddInstruction(SpirvOp.Select, shaderModule.UintType, tail, shaderModule.GetUnsignedConstant(0), shaderModule.Divide(pz, shaderModule.GetUnsignedConstant(extent.Depth)));

        uint TiledOffset(uint x)
        {
            var swizzleX = builder.AddInstruction(SpirvOp.Select, shaderModule.UintType, tail, shaderModule.Add(x, shaderModule.LoadArgument(10)), x);
            var blockX = builder.AddInstruction(SpirvOp.Select, shaderModule.UintType, tail, shaderModule.GetUnsignedConstant(0), shaderModule.Divide(x, shaderModule.GetUnsignedConstant(extent.Width)));
            var blockIndex = shaderModule.Add(shaderModule.Add(shaderModule.Multiply(blockZ, shaderModule.LoadArgument(9)), shaderModule.Multiply(blockY, shaderModule.LoadArgument(8))), blockX);
            var offset = shaderModule.Xor(
                BlockOffset(shaderModule, shape, elementBytes, swizzleX, swizzleY, shaderModule.Add(pz, shaderModule.LoadArgument(5))),
                shaderModule.LoadArgument(13));
            var tiled = shaderModule.Add(shaderModule.Multiply(blockIndex, shaderModule.GetUnsignedConstant(blockBytes)), offset);
            if (toTiled) return tiled;
            // DCC key 0x10 selects the first element of each 256-byte block relative to the surface.
            var expand = builder.AddInstruction(SpirvOp.INotEqual, shaderModule.BooleanType, shaderModule.LoadArgument(ExpandBlocksArgument), shaderModule.GetUnsignedConstant(0));
            return builder.AddInstruction(SpirvOp.Select, shaderModule.UintType, expand, shaderModule.And(tiled, shaderModule.GetUnsignedConstant(~0xffu)), tiled);
        }

        var linear = shaderModule.Add(shaderModule.Add(shaderModule.Multiply(pz, shaderModule.LoadArgument(7)), shaderModule.Multiply(py, shaderModule.LoadArgument(6))), shaderModule.Multiply(px, shaderModule.GetUnsignedConstant(elementBytes)));
        var sourceBase = shaderModule.LoadArgument(0);
        var destinationBase = shaderModule.LoadArgument(1);
        uint plane = 0;
        if (side != TilerLinearSide.Buffer)
        {
            var coord = builder.AddInstruction(SpirvOp.CompositeConstruct, shaderModule.UnsignedVector3Type, px, surfaceY,
                shaderModule.Add(pz, shaderModule.LoadArgument(ImageSliceArgument)));
            plane = CopyImageElement(shaderModule, side, coord, shaderModule.Add(toTiled ? destinationBase : sourceBase, TiledOffset(px)), elementBytes, toTiled);
        }
        else if (toTiled)
        {
            CopyElement(shaderModule, shaderModule.Add(sourceBase, linear), shaderModule.Add(destinationBase, TiledOffset(px)), elementBytes);
        }
        else
        {
            uint SourceOf(uint x) => shaderModule.Add(sourceBase, TiledOffset(x));
            var target = shaderModule.Add(destinationBase, linear);
            if (elementBytes < 4) CopyToLinearRow(shaderModule, SourceOf, target, px, elementBytes);
            else CopyElement(shaderModule, SourceOf(px), target, elementBytes);
        }

        builder.AddStatement(SpirvOp.Return);
        builder.EndFunction();
        return shaderModule.Finish(main, 8, 8, side != TilerLinearSide.Buffer ? [plane] : []);
    }

    private static (ShaderModuleContext ShaderModuleContext, uint Main, uint X, uint Y) BeginConversion()
    {
        var shaderModule = new ShaderModuleContext(pushConstants: true);
        var builder = shaderModule.Builder;
        var invocationVar = shaderModule.Invocation();
        var functionType = builder.TypeFunction(shaderModule.VoidType);
        var main = builder.BeginFunction(shaderModule.VoidType, functionType);
        builder.AddName(main, "main");
        builder.AddLabel();
        var invocation = builder.AddInstruction(SpirvOp.Load, shaderModule.UnsignedVector3Type, invocationVar);
        var x = builder.AddInstruction(SpirvOp.CompositeExtract, shaderModule.UintType, invocation, 0);
        var y = builder.AddInstruction(SpirvOp.CompositeExtract, shaderModule.UintType, invocation, 1);
        return (shaderModule, main, x, y);
    }

    private static void ReturnOutsideRectangle(ShaderModuleContext shaderModule, uint x, uint y)
    {
        var builder = shaderModule.Builder;
        var outsideX = builder.AddInstruction(SpirvOp.UGreaterThanEqual, shaderModule.BooleanType, x, shaderModule.LoadArgument(2));
        var outsideY = builder.AddInstruction(SpirvOp.UGreaterThanEqual, shaderModule.BooleanType, y, shaderModule.LoadArgument(3));
        shaderModule.ReturnWhen(builder.AddInstruction(SpirvOp.LogicalOr, shaderModule.BooleanType, outsideX, outsideY));
    }

    // Widens 16-bit depth to 24-bit fixed point or 32-bit float, one dword per element.
    public static byte[] CreateDepthWiden(bool d32)
    {
        var (shaderModule, main, x, y) = BeginConversion();
        var builder = shaderModule.Builder;
        ReturnOutsideRectangle(shaderModule, x, y);
        var source = shaderModule.Add(shaderModule.Add(shaderModule.LoadArgument(0), shaderModule.Multiply(y, shaderModule.LoadArgument(6))), shaderModule.Multiply(x, shaderModule.GetUnsignedConstant(2)));
        var packed = shaderModule.LoadWord(shaderModule.InputBufferVariable, shaderModule.ShiftRight(source, 2));
        var shift = shaderModule.Multiply(shaderModule.And(source, shaderModule.GetUnsignedConstant(2)), shaderModule.GetUnsignedConstant(8));
        var value = shaderModule.And(builder.AddInstruction(SpirvOp.ShiftRightLogical, shaderModule.UintType, packed, shift), shaderModule.GetUnsignedConstant(0xffff));
        var encoded = d32 ? SpirvNormalized.DecodeMagnitude(builder, value, 16) : SpirvNormalized.WidenDepth16(builder, value);
        var destination = shaderModule.Add(shaderModule.Add(shaderModule.LoadArgument(1), shaderModule.Multiply(y, shaderModule.LoadArgument(7))), shaderModule.Multiply(x, shaderModule.GetUnsignedConstant(4)));
        builder.AddStatement(SpirvOp.Store, shaderModule.GetWordPointer(shaderModule.OutputBufferVariable, shaderModule.ShiftRight(destination, 2)), encoded);
        builder.AddStatement(SpirvOp.Return);
        builder.EndFunction();
        return shaderModule.Finish(main, 64, 1);
    }

    // Narrows 24-bit fixed point or 32-bit float depth to 16 bits with a masked atomic write.
    public static byte[] CreateDepthNarrow(bool d32)
    {
        var (shaderModule, main, x, y) = BeginConversion();
        var builder = shaderModule.Builder;
        ReturnOutsideRectangle(shaderModule, x, y);
        var destination = shaderModule.Add(shaderModule.Add(shaderModule.LoadArgument(1), shaderModule.Multiply(y, shaderModule.LoadArgument(7))), shaderModule.Multiply(x, shaderModule.GetUnsignedConstant(2)));
        var shift = shaderModule.Multiply(shaderModule.And(destination, shaderModule.GetUnsignedConstant(2)), shaderModule.GetUnsignedConstant(8));
        var mask = builder.AddInstruction(SpirvOp.ShiftLeftLogical, shaderModule.UintType, shaderModule.GetUnsignedConstant(0xffff), shift);
        var word = shaderModule.GetWordPointer(shaderModule.OutputBufferVariable, shaderModule.ShiftRight(destination, 2));
        builder.AddInstruction(SpirvOp.AtomicAnd, shaderModule.UintType, word, shaderModule.GetUnsignedConstant(1), shaderModule.GetUnsignedConstant(0), builder.AddInstruction(SpirvOp.Not, shaderModule.UintType, mask));
        var view = shaderModule.Plane(shaderModule.FloatType, 3, out var plane);
        var coord = builder.AddInstruction(SpirvOp.CompositeConstruct, builder.TypeVector(shaderModule.UintType, 2), x, shaderModule.Add(y, shaderModule.LoadArgument(0)));
        var depth = shaderModule.Fetch(view, shaderModule.FloatType, coord);
        var raw = d32 ? builder.AddInstruction(SpirvOp.Bitcast, shaderModule.UintType, depth) : shaderModule.StoredDepth(depth, 16777215f);
        uint decoded;
        if (d32)
        {
            decoded = SpirvNormalized.Encode(builder, shaderModule.GlslInstructionSet, raw, 16, signed: false);
        }
        else
        {
            // 65535 / 16777215 reduces to 257 / 65793. Split before the multiply
            // so the rounded quotient fits in 32-bit arithmetic at both endpoints.
            var value = shaderModule.And(raw, shaderModule.GetUnsignedConstant(0xFFFFFF));
            var divisor = shaderModule.GetUnsignedConstant(65793);
            var factor = shaderModule.GetUnsignedConstant(257);
            var whole = shaderModule.Divide(value, divisor);
            var remainder = builder.AddInstruction(SpirvOp.UMod, shaderModule.UintType, value, divisor);
            var fraction = shaderModule.Add(shaderModule.Multiply(remainder, factor), shaderModule.GetUnsignedConstant(32896));
            decoded = shaderModule.Add(shaderModule.Multiply(whole, factor), shaderModule.Divide(fraction, divisor));
        }
        builder.AddInstruction(SpirvOp.AtomicOr, shaderModule.UintType, word, shaderModule.GetUnsignedConstant(1), shaderModule.GetUnsignedConstant(0), builder.AddInstruction(SpirvOp.ShiftLeftLogical, shaderModule.UintType, decoded, shift));
        builder.AddStatement(SpirvOp.Return);
        builder.EndFunction();
        return shaderModule.Finish(main, 64, 1, [plane]);
    }

    // One invocation reduces the depth and optional stencil of an 8x8 tile. HtileAddressing mirrors the output address.
    public static byte[] CreateHtileGeneration(HtileDepthEncoding encoding, bool stencil)
    {
        var (shaderModule, main, tileX, tileY) = BeginConversion();
        var builder = shaderModule.Builder;
        var glsl = shaderModule.GlslInstructionSet;
        var uintType = shaderModule.UintType;
        var floatType = shaderModule.FloatType;
        uint U(uint value) => shaderModule.GetUnsignedConstant(value);
        uint Min(uint left, uint right) => builder.AddInstruction(SpirvOp.ExtInst, uintType, glsl, 38, left, right);
        uint Max(uint left, uint right) => builder.AddInstruction(SpirvOp.ExtInst, uintType, glsl, 41, left, right);
        uint Select(uint condition, uint whenTrue, uint whenFalse) => builder.AddInstruction(SpirvOp.Select, uintType, condition, whenTrue, whenFalse);

        var width = shaderModule.LoadArgument(2);
        var height = shaderModule.LoadArgument(3);
        var slice = shaderModule.LoadArgument(4);
        var left = shaderModule.ShiftLeft(tileX, 3);
        var top = shaderModule.ShiftLeft(tileY, 3);
        var outsideX = builder.AddInstruction(SpirvOp.UGreaterThanEqual, shaderModule.BooleanType, left, width);
        var outsideY = builder.AddInstruction(SpirvOp.UGreaterThanEqual, shaderModule.BooleanType, top, height);
        shaderModule.ReturnWhen(builder.AddInstruction(SpirvOp.LogicalOr, shaderModule.BooleanType, outsideX, outsideY));

        var depthImage = shaderModule.Plane(floatType, 3, out var depthVariable);
        uint stencilVariable = 0;
        var stencilImage = stencil ? shaderModule.Plane(uintType, 4, out stencilVariable) : 0;
        var clearDepth = shaderModule.LoadArgument(6);
        var clearStencil = shaderModule.LoadArgument(7);
        var clearQuantized = shaderModule.LoadArgument(8);
        var lastX = builder.AddInstruction(SpirvOp.ISub, uintType, width, U(1));
        var lastY = builder.AddInstruction(SpirvOp.ISub, uintType, height, U(1));
        var minimum = U(0xFFFFFFFF);
        var maximum = U(0);
        var depthDifference = U(0);
        var stencilDifference = U(0);

        // A pixel past the extent reads the last one inside it, which leaves the minimum, the maximum and the comparisons as they are.
        for (uint index = 0; index < 64; index++)
        {
            var pixelX = Min(shaderModule.Add(left, U(index & 7)), lastX);
            var pixelY = Min(shaderModule.Add(top, U(index >> 3)), lastY);
            var coord = builder.AddInstruction(SpirvOp.CompositeConstruct, builder.TypeVector(uintType, 2), pixelX, pixelY);
            var depth = shaderModule.Fetch(depthImage, floatType, coord);
            uint key, stored;
            if (encoding == HtileDepthEncoding.Float32)
            {
                stored = builder.AddInstruction(SpirvOp.Bitcast, uintType, depth);
                var negative = builder.AddInstruction(SpirvOp.UGreaterThan, shaderModule.BooleanType, stored, U(0x7FFFFFFF));
                key = Select(negative, U(0), Min(stored, U(0x3F800000)));
            }
            else
            {
                // Recover the stored UNORM code before comparing the clear and quantizing the range.
                stored = key = shaderModule.StoredDepth(depth, encoding == HtileDepthEncoding.Unorm16 ? 65535f : 16777215f);
            }

            minimum = Min(minimum, key);
            maximum = Max(maximum, key);
            depthDifference = shaderModule.Or(depthDifference, shaderModule.Xor(stored, clearDepth));
            if (stencil)
            {
                var value = shaderModule.Fetch(stencilImage, uintType, coord);
                stencilDifference = shaderModule.Or(stencilDifference, shaderModule.Xor(value, clearStencil));
            }
        }

        uint Normalize(uint key) => encoding switch
        {
            HtileDepthEncoding.Unorm16 => builder.AddInstruction(SpirvOp.FDiv, floatType, builder.AddInstruction(SpirvOp.ConvertUToF, floatType, key), builder.ConstantFloat(floatType, 65535f)),
            HtileDepthEncoding.Unorm24 => builder.AddInstruction(SpirvOp.FDiv, floatType, builder.AddInstruction(SpirvOp.ConvertUToF, floatType, key), builder.ConstantFloat(floatType, 16777215f)),
            _ => builder.AddInstruction(SpirvOp.Bitcast, floatType, key),
        };

        uint Quantize(uint key, uint rounding)
        {
            var scaled = builder.AddInstruction(SpirvOp.FMul, floatType, Normalize(key), builder.ConstantFloat(floatType, 16383f));
            var rounded = builder.AddInstruction(SpirvOp.ExtInst, floatType, glsl, rounding, scaled);
            return Min(builder.AddInstruction(SpirvOp.ConvertFToU, uintType, rounded), U(16383));
        }

        var allClear = builder.AddInstruction(SpirvOp.IEqual, shaderModule.BooleanType, depthDifference, U(0));
        var zMask = Select(allClear, U(0), U(0xF));
        var minimumQuantized = Select(allClear, clearQuantized, Quantize(minimum, 8));
        var maximumQuantized = Select(allClear, clearQuantized, Quantize(maximum, 9));
        uint htile;
        if (stencil)
        {
            // SR0 and SR1 unknown, the stencil memory state by whether any stencil moved off the clear, the Z range as radv's
            // initial value (all of it) once a pixel left the clear.
            var stencilClear = builder.AddInstruction(SpirvOp.IEqual, shaderModule.BooleanType, stencilDifference, U(0));
            var stencilMemory = Select(stencilClear, U(0), U(3));
            var range = Select(allClear, shaderModule.ShiftLeft(clearQuantized, 6), U(0xFFFFF));
            htile = shaderModule.Or(shaderModule.Or(shaderModule.Or(zMask, U(0xF0)), shaderModule.ShiftLeft(stencilMemory, 8)), shaderModule.ShiftLeft(range, 12));
        }
        else
        {
            htile = shaderModule.Or(shaderModule.Or(shaderModule.ShiftLeft(maximumQuantized, 18), shaderModule.ShiftLeft(minimumQuantized, 4)), zMask);
        }

        uint SliceBit(uint bit) => shaderModule.And(shaderModule.ShiftRight(slice, bit), U(1));
        uint TileBit(uint value, uint bit) => shaderModule.And(shaderModule.ShiftRight(value, bit), U(1));
        uint Place(uint bit, uint destination) => shaderModule.ShiftLeft(bit, destination);
        var xor0 = shaderModule.Xor(TileBit(tileX, 0), TileBit(tileY, 0));
        var inBlock = Place(TileBit(tileX, 0), 2);
        inBlock = shaderModule.Or(inBlock, Place(TileBit(tileY, 1), 3));
        inBlock = shaderModule.Or(inBlock, Place(TileBit(tileX, 3), 4));
        inBlock = shaderModule.Or(inBlock, Place(TileBit(tileY, 3), 5));
        inBlock = shaderModule.Or(inBlock, Place(TileBit(tileX, 4), 6));
        inBlock = shaderModule.Or(inBlock, Place(TileBit(tileY, 4), 7));
        inBlock = shaderModule.Or(inBlock, Place(shaderModule.Xor(xor0, SliceBit(3)), 8));
        inBlock = shaderModule.Or(inBlock, Place(shaderModule.Xor(shaderModule.Xor(TileBit(tileX, 1), TileBit(tileY, 1)), SliceBit(2)), 9));
        inBlock = shaderModule.Or(inBlock, Place(shaderModule.Xor(shaderModule.Xor(TileBit(tileX, 3), TileBit(tileY, 2)), SliceBit(1)), 10));
        inBlock = shaderModule.Or(inBlock, Place(shaderModule.Xor(shaderModule.Xor(TileBit(tileX, 2), TileBit(tileY, 3)), SliceBit(0)), 11));
        inBlock = shaderModule.Or(inBlock, Place(TileBit(tileX, 5), 12));
        inBlock = shaderModule.Or(inBlock, Place(TileBit(tileY, 5), 13));
        inBlock = shaderModule.Or(inBlock, Place(TileBit(tileX, 6), 14));
        var pitchBlocks = shaderModule.ShiftRight(shaderModule.Add(width, U(1023)), 10);
        var block = shaderModule.Add(shaderModule.Multiply(shaderModule.ShiftRight(tileY, 6), pitchBlocks), shaderModule.ShiftRight(tileX, 7));
        var offset = shaderModule.Add(shaderModule.Add(shaderModule.LoadArgument(1), shaderModule.Multiply(block, U(32768))), inBlock);
        builder.AddStatement(SpirvOp.Store, shaderModule.GetWordPointer(shaderModule.OutputBufferVariable, shaderModule.ShiftRight(offset, 2)), htile);
        builder.AddStatement(SpirvOp.Return);
        builder.EndFunction();
        return shaderModule.Finish(main, 8, 8, stencil ? [depthVariable, stencilVariable] : [depthVariable]);
    }

    // Swaps the 16-bit blue and red channels of BGRA16 pixels; the width argument counts pixels.
    public static byte[] CreateBgra16Swap()
    {
        var (shaderModule, main, x, _) = BeginConversion();
        var builder = shaderModule.Builder;
        shaderModule.ReturnWhen(builder.AddInstruction(SpirvOp.UGreaterThanEqual, shaderModule.BooleanType, x, shaderModule.LoadArgument(2)));
        var source = shaderModule.Add(shaderModule.ShiftRight(shaderModule.LoadArgument(0), 2), shaderModule.Multiply(x, shaderModule.GetUnsignedConstant(2)));
        var destination = shaderModule.Add(shaderModule.ShiftRight(shaderModule.LoadArgument(1), 2), shaderModule.Multiply(x, shaderModule.GetUnsignedConstant(2)));
        var bg = shaderModule.LoadWord(shaderModule.InputBufferVariable, source);
        var ra = shaderModule.LoadWord(shaderModule.InputBufferVariable, shaderModule.Add(source, shaderModule.GetUnsignedConstant(1)));
        var low = shaderModule.Or(shaderModule.And(ra, shaderModule.GetUnsignedConstant(0x0000ffff)), shaderModule.And(bg, shaderModule.GetUnsignedConstant(0xffff0000)));
        var high = shaderModule.Or(shaderModule.And(bg, shaderModule.GetUnsignedConstant(0x0000ffff)), shaderModule.And(ra, shaderModule.GetUnsignedConstant(0xffff0000)));
        builder.AddStatement(SpirvOp.Store, shaderModule.GetWordPointer(shaderModule.OutputBufferVariable, destination), low);
        builder.AddStatement(SpirvOp.Store, shaderModule.GetWordPointer(shaderModule.OutputBufferVariable, shaderModule.Add(destination, shaderModule.GetUnsignedConstant(1))), high);
        builder.AddStatement(SpirvOp.Return);
        builder.EndFunction();
        return shaderModule.Finish(main, 64, 1);
    }
}
