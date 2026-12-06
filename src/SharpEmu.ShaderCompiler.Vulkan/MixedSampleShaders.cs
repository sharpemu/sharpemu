// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

// Compute shaders for drawing a one-sample color target through a multisample host temporary when the device cannot
// bind color attachments with fewer samples than the depth attachment. They move raw texel bits through integer
// storage views, so one module serves every UNORM, SNORM, SRGB, FLOAT, UINT and SINT format of the same texel size.
//
//   Broadcast: every sample of the temporary takes the texel of the real image.
//   Resolve:   a real texel takes the value of a sample that differs from it (the lowest such sample), and stays
//              untouched when every sample still equals it: the pixel was not covered by any draw.
//
// Binding 0 is the real image (2D array, one sample), binding 1 the temporary (2D array, N samples). The push
// constants are the width and height of the area; the dispatch depth is the layer count.
public static class MixedSampleShaders
{
    // The integer storage format of a texel of this many bytes; Unknown for a size no color target has.
    public static SpirvImageFormat StorageFormat(uint texelBytes) => texelBytes switch
    {
        1 => SpirvImageFormat.R8ui,
        2 => SpirvImageFormat.R16ui,
        4 => SpirvImageFormat.R32ui,
        8 => SpirvImageFormat.Rg32ui,
        16 => SpirvImageFormat.Rgba32ui,
        _ => SpirvImageFormat.Unknown,
    };

    public static byte[] CreateBroadcast(uint texelBytes, uint samples) => Create(texelBytes, samples, resolve: false);

    public static byte[] CreateResolve(uint texelBytes, uint samples) => Create(texelBytes, samples, resolve: true);

    private static byte[] Create(uint texelBytes, uint samples, bool resolve)
    {
        var format = StorageFormat(texelBytes);
        if (format == SpirvImageFormat.Unknown || samples < 2 || samples > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(samples), $"texelBytes={texelBytes} samples={samples}");
        }

        var m = new SpirvModuleBuilder();
        m.AddCapability(SpirvCapability.Shader);
        m.AddCapability(SpirvCapability.StorageImageMultisample);
        m.AddCapability(SpirvCapability.ImageMSArray);
        if (format is not (SpirvImageFormat.R32ui or SpirvImageFormat.Rgba32ui))
        {
            m.AddCapability(SpirvCapability.StorageImageExtendedFormats);
        }

        var u = m.TypeInt(32, false);
        var b = m.TypeBool();
        var u3 = m.TypeVector(u, 3);
        var u4 = m.TypeVector(u, 4);
        var b4 = m.TypeVector(b, 4);
        uint U(uint n) => m.Constant(u, n);
        uint Op(SpirvOp op, uint type, params uint[] args) => m.AddInstruction(op, type, args);
        uint Image(bool multisampled, uint slot, out uint imageType)
        {
            imageType = m.TypeImage(u, SpirvImageDim.Dim2D, false, true, multisampled, 2, format);
            var id = m.AddGlobalVariable(m.TypePointer(SpirvStorageClass.UniformConstant, imageType), SpirvStorageClass.UniformConstant);
            m.AddDecoration(id, SpirvDecoration.DescriptorSet, 0);
            m.AddDecoration(id, SpirvDecoration.Binding, slot);
            return id;
        }

        var real = Image(false, 0, out var realType);
        var temporary = Image(true, 1, out var temporaryType);
        var gid = m.AddGlobalVariable(m.TypePointer(SpirvStorageClass.Input, u3), SpirvStorageClass.Input);
        m.AddDecoration(gid, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.GlobalInvocationId);
        var block = m.TypeStruct(u, u);
        m.AddDecoration(block, SpirvDecoration.Block);
        for (uint i = 0; i < 2; i++) m.AddMemberDecoration(block, i, SpirvDecoration.Offset, 4 * i);
        var push = m.AddGlobalVariable(m.TypePointer(SpirvStorageClass.PushConstant, block), SpirvStorageClass.PushConstant);
        uint Push(uint i) => Op(SpirvOp.Load, u, Op(SpirvOp.AccessChain, m.TypePointer(SpirvStorageClass.PushConstant, u), push, U(i)));

        var main = m.BeginFunction(m.TypeVoid(), m.TypeFunction(m.TypeVoid()));
        m.AddLabel();
        var position = Op(SpirvOp.Load, u3, gid);
        var x = Op(SpirvOp.CompositeExtract, u, position, 0);
        var y = Op(SpirvOp.CompositeExtract, u, position, 1);
        var active = Op(SpirvOp.LogicalAnd, b, Op(SpirvOp.ULessThan, b, x, Push(0)), Op(SpirvOp.ULessThan, b, y, Push(1)));
        var body = m.AllocateId();
        var end = m.AllocateId();
        m.AddStatement(SpirvOp.SelectionMerge, end, 0);
        m.AddStatement(SpirvOp.BranchConditional, active, body, end);
        m.AddLabel(body);
        var realImage = Op(SpirvOp.Load, realType, real);
        var temporaryImage = Op(SpirvOp.Load, temporaryType, temporary);
        const uint SampleOperand = 64; // ImageOperands.Sample
        if (!resolve)
        {
            var texel = Op(SpirvOp.ImageRead, u4, realImage, position);
            for (uint sample = 0; sample < samples; sample++)
            {
                m.AddStatement(SpirvOp.ImageWrite, temporaryImage, position, texel, SampleOperand, U(sample));
            }
        }
        else
        {
            var original = Op(SpirvOp.ImageRead, u4, realImage, position);
            var result = original;
            var changed = m.ConstantBool(false);
            // Descending: the lowest differing sample is assigned last and wins.
            for (var sample = (int)samples - 1; sample >= 0; sample--)
            {
                var value = Op(SpirvOp.ImageRead, u4, temporaryImage, position, SampleOperand, U((uint)sample));
                var differs = Op(SpirvOp.Any, b, Op(SpirvOp.INotEqual, b4, value, original));
                var mask = Op(SpirvOp.CompositeConstruct, b4, differs, differs, differs, differs);
                result = Op(SpirvOp.Select, u4, mask, value, result);
                changed = Op(SpirvOp.LogicalOr, b, changed, differs);
            }

            var write = m.AllocateId();
            var done = m.AllocateId();
            m.AddStatement(SpirvOp.SelectionMerge, done, 0);
            m.AddStatement(SpirvOp.BranchConditional, changed, write, done);
            m.AddLabel(write);
            m.AddStatement(SpirvOp.ImageWrite, realImage, position, result);
            m.AddStatement(SpirvOp.Branch, done);
            m.AddLabel(done);
        }

        m.AddStatement(SpirvOp.Branch, end);
        m.AddLabel(end);
        m.AddStatement(SpirvOp.Return);
        m.EndFunction();
        m.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", [real, temporary, gid, push]);
        m.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 8, 8, 1);
        return m.Build();
    }
}
