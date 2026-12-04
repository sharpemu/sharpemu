// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

// Channel widths in increasing guest bit order. The shared-exponent encoding has three mantissas.
public readonly record struct PackedColorLayout(uint Red, uint Green, uint Blue, uint Alpha, bool SharedExponent = false)
{
    public uint Bits => SharedExponent ? 32 : Red + Green + Blue + Alpha;
}

public static class PackedColorShaders
{
    public static byte[] Create(PackedColorLayout layout, SpirvImageDim dimension, uint samples, bool pack)
    {
        var m = new SpirvModuleBuilder();
        m.AddCapability(SpirvCapability.Shader);
        if (dimension == SpirvImageDim.Dim1D) m.AddCapability(SpirvCapability.Image1D);
        if (layout.Bits < 32) m.AddCapability(SpirvCapability.StorageImageExtendedFormats);
        if (samples > 1)
        {
            m.AddCapability(SpirvCapability.StorageImageMultisample);
            m.AddCapability(SpirvCapability.ImageMSArray);
        }
        var glsl = m.ImportExtInst("GLSL.std.450");
        var u = m.TypeInt(32, false);
        var f = m.TypeFloat(32);
        var b = m.TypeBool();
        var u3 = m.TypeVector(u, 3);
        var u4 = m.TypeVector(u, 4);
        var f4 = m.TypeVector(f, 4);
        uint U(uint n) => m.Constant(u, n);
        uint F(float n) => m.Constant(f, BitConverter.SingleToUInt32Bits(n));
        uint Op(SpirvOp op, uint type, params uint[] args) => m.AddInstruction(op, type, args);
        uint Bits(SpirvOp op, uint x, uint y) => Op(op, u, x, y);
        uint Mul(uint x, uint y) => Op(SpirvOp.FMul, f, x, y);
        uint Ext(uint instruction, params uint[] args) => Op(SpirvOp.ExtInst, f, [glsl, instruction, ..args]);
        uint Word(uint vec, uint i) => Op(SpirvOp.CompositeExtract, u, vec, i);
        uint Float(uint vec, uint i) => Op(SpirvOp.CompositeExtract, f, vec, i);
        uint AsFloat(uint bits) => Op(SpirvOp.Bitcast, f, bits);
        uint Power(uint biased) => AsFloat(Bits(SpirvOp.ShiftLeftLogical, biased, U(23)));
        uint RoundPositive(uint x) => Op(SpirvOp.ConvertFToU, u, Op(SpirvOp.FAdd, f, x, F(0.5f)));
        uint Image(uint type, SpirvImageFormat format, uint slot, out uint imageType)
        {
            imageType = m.TypeImage(type, dimension, false, dimension != SpirvImageDim.Dim3D, samples > 1, 2, format);
            var id = m.AddGlobalVariable(m.TypePointer(SpirvStorageClass.UniformConstant, imageType), SpirvStorageClass.UniformConstant);
            m.AddDecoration(id, SpirvDecoration.DescriptorSet, 0);
            m.AddDecoration(id, SpirvDecoration.Binding, slot);
            return id;
        }

        var title = Image(u, layout.Bits switch { 8 => SpirvImageFormat.R8ui, 16 => SpirvImageFormat.R16ui,
            32 => SpirvImageFormat.R32ui, _ => throw new ArgumentOutOfRangeException(nameof(layout)) }, 0, out var titleType);
        var proxy = Image(f, layout.SharedExponent ? SpirvImageFormat.Rgba16f : SpirvImageFormat.Rgba8, 1, out var proxyType);
        var gid = m.AddGlobalVariable(m.TypePointer(SpirvStorageClass.Input, u3), SpirvStorageClass.Input);
        m.AddDecoration(gid, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.GlobalInvocationId);
        var block = m.TypeStruct(u, u, u, u);
        m.AddDecoration(block, SpirvDecoration.Block);
        for (uint i = 0; i < 4; i++) m.AddMemberDecoration(block, i, SpirvDecoration.Offset, 4 * i);
        var push = m.AddGlobalVariable(m.TypePointer(SpirvStorageClass.PushConstant, block), SpirvStorageClass.PushConstant);
        uint Push(uint i) => Op(SpirvOp.Load, u, Op(SpirvOp.AccessChain, m.TypePointer(SpirvStorageClass.PushConstant, u), push, U(i)));

        var main = m.BeginFunction(m.TypeVoid(), m.TypeFunction(m.TypeVoid()));
        m.AddLabel();
        var pos = Op(SpirvOp.Load, u3, gid);
        var x = Word(pos, 0);
        var y = Word(pos, 1);
        var z = Bits(SpirvOp.IAdd, Word(pos, 2), Push(2));
        var active = Op(SpirvOp.LogicalAnd, b, Op(SpirvOp.ULessThan, b, x, Push(0)), Op(SpirvOp.ULessThan, b, y, Push(1)));
        var body = m.AllocateId();
        var end = m.AllocateId();
        m.AddStatement(SpirvOp.SelectionMerge, end, 0);
        m.AddStatement(SpirvOp.BranchConditional, active, body, end);
        m.AddLabel(body);
        var coord = dimension == SpirvImageDim.Dim1D
            ? Op(SpirvOp.CompositeConstruct, m.TypeVector(u, 2), x, z)
            : Op(SpirvOp.CompositeConstruct, u3, x, y, z);
        var src = Op(SpirvOp.Load, titleType, title);
        var rgba = Op(SpirvOp.Load, proxyType, proxy);
        uint[] widths = [layout.Red, layout.Green, layout.Blue, layout.Alpha];

        uint[] Unpack(uint word)
        {
            var scale = layout.SharedExponent ? Power(Bits(SpirvOp.IAdd, Bits(SpirvOp.ShiftRightLogical, word, U(27)), U(103))) : 0;
            uint[] result = [F(0), F(0), F(0), F(1)];
            uint offset = 0;
            for (var i = 0; i < widths.Length; i++)
            {
                if (widths[i] == 0) continue;
                var mask = (1u << (int)widths[i]) - 1;
                var value = Op(SpirvOp.ConvertUToF, f, Bits(SpirvOp.BitwiseAnd, Bits(SpirvOp.ShiftRightLogical, word, U(offset)), U(mask)));
                result[i] = layout.SharedExponent ? Mul(value, scale) : Op(SpirvOp.FDiv, f, value, F(mask));
                offset += widths[i];
            }
            return result;
        }

        uint Pack(uint color, uint old)
        {
            var scale = F(1);
            var word = U(0);
            uint[] channels = [Float(color, 0), Float(color, 1), Float(color, 2), Float(color, 3)];
            if (layout.SharedExponent)
            {
                for (var i = 0; i < 3; i++)
                {
                    // Negative and NaN map to zero. Clamp infinity to the maximum shared-exponent value.
                    channels[i] = Op(SpirvOp.Select, f, Op(SpirvOp.FOrdGreaterThan, b, channels[i], F(0)),
                        Ext(37, channels[i], F(65408)), F(0));
                }
                var largest = Ext(40, channels[0], Ext(40, channels[1], channels[2]));
                var biased = Bits(SpirvOp.ShiftRightLogical, Op(SpirvOp.Bitcast, u, largest), U(23));
                var exponent = Op(SpirvOp.Select, u, Op(SpirvOp.UGreaterThan, b, biased, U(111)), Bits(SpirvOp.ISub, biased, U(111)), U(0));
                scale = Power(Bits(SpirvOp.ISub, U(151), exponent));
                var carry = Op(SpirvOp.IEqual, b, RoundPositive(Mul(largest, scale)), U(512));
                exponent = Op(SpirvOp.Select, u, carry, Bits(SpirvOp.IAdd, exponent, U(1)), exponent);
                scale = Power(Bits(SpirvOp.ISub, U(151), exponent));
                word = Bits(SpirvOp.ShiftLeftLogical, exponent, U(27));
            }
            uint offset = 0;
            for (var i = 0; i < widths.Length; i++)
            {
                if (widths[i] == 0) continue;
                var factor = layout.SharedExponent ? scale : F((1u << (int)widths[i]) - 1);
                word = Bits(SpirvOp.BitwiseOr, word, Bits(SpirvOp.ShiftLeftLogical, RoundPositive(Mul(channels[i], factor)), U(offset)));
                offset += widths[i];
            }
            if (layout.SharedExponent)
            {
                // Several exponents can encode the same RGB. A preserved texel retains its original bits.
                var original = Unpack(old);
                var equal = Op(SpirvOp.FOrdEqual, b, channels[0], original[0]);
                for (var i = 1; i < 3; i++) equal = Op(SpirvOp.LogicalAnd, b, equal, Op(SpirvOp.FOrdEqual, b, channels[i], original[i]));
                equal = Op(SpirvOp.LogicalAnd, b, equal, Op(SpirvOp.INotEqual, b, Push(3), U(0)));
                word = Op(SpirvOp.Select, u, equal, old, word);
            }
            return word;
        }

        for (uint sample = 0; sample < samples; sample++)
        {
            uint[] operand = samples == 1 ? [] : [64, U(sample)]; // ImageOperands.Sample
            var old = !pack || layout.SharedExponent ? Word(Op(SpirvOp.ImageRead, u4, [src, coord, ..operand]), 0) : 0;
            var word = old;
            if (pack)
            {
                word = Pack(Op(SpirvOp.ImageRead, f4, [rgba, coord, ..operand]), old);
                var raw = Op(SpirvOp.CompositeConstruct, u4, word, U(0), U(0), U(0));
                m.AddStatement(SpirvOp.ImageWrite, [src, coord, raw, ..operand]);
            }
            // The next blend starts at the guest precision, even when it can reuse this proxy.
            var normalized = Op(SpirvOp.CompositeConstruct, f4, Unpack(word));
            m.AddStatement(SpirvOp.ImageWrite, [rgba, coord, normalized, ..operand]);
        }
        m.AddStatement(SpirvOp.Branch, end);
        m.AddLabel(end);
        m.AddStatement(SpirvOp.Return);
        m.EndFunction();
        m.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", [title, proxy, gid, push]);
        m.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 8, 8, 1);
        return m.Build();
    }
}
