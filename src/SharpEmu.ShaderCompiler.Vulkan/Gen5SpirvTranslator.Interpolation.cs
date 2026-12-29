// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Ir;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        private readonly HashSet<uint> _perVertexAttributes = [];
        private readonly HashSet<uint> _flatParameterAttributes = [];
        private readonly HashSet<uint> _perVertexFlatAttributes = [];
        private uint _packedPixelLocations;
        private readonly Dictionary<int, uint> _barycentricInputs = [];
        private uint _interpolationSampleId;
        private uint _frontFacingInput;
        private uint _ancillaryLayerInput;
        private uint _sampleMaskInput;
        private const uint InterpolateAtCentroid = 76;
        private const uint InterpolateAtSample = 77;
        private const uint InterpolateAtOffset = 78;

        private static bool IsHalfInterpolation(string opcode) => Gen5PixelInputMapping.IsHalfInterpolation(opcode);

        private bool IsFlatPixelInput(uint attribute) => (PixelInterpolatorControl(attribute) & 0x400u) != 0;

        private bool FirstPhaseNeedsVertices(int index, Gen5InterpolationControl control)
        {
            var instructions = _request.Program.Instructions;
            if (!TryGetVectorDestination(instructions[index], out var register)) return true;
            for (var next = index + 1; next < instructions.Count; next++)
            {
                var instruction = instructions[next];
                if (instruction.Opcode == "SEndpgm") return false;
                if (instruction.Opcode == "VInterpP2F32" && instruction.Control == control &&
                    TryGetVectorDestination(instruction, out var destination) && destination == register &&
                    instruction.Sources[0] != Gen5Operand.Vector(register))
                    return false;
                if (!Gen5VectorObservationAnalysis.PreservesUnreadVector(instruction, register))
                    return true;
            }
            return false;
        }

        private void DeclareInterpolationParameters()
        {
            _packedPixelLocations = Gen5PixelInputMapping.PackedLocations(_request.Program, _pixelInputCntl);
            // V_INTERP_MOV reads one vertex. The f16 forms read one half of each vertex's packed
            // parameter dword, which an interpolated f32 input cannot give, so they read per vertex too.
            // Smooth slots are interpolated in the shader (P0 + I*(P1-P0) + J*(P2-P0)) so equal vertex values
            // stay exact, as on the guest. Pull-model I/J are not supported, and last provoking vertex mode may reorder the
            // per-vertex inputs of strips and fans, so those shaders keep host interpolation.
            var softwareSmooth = _request.SupportsPerVertexPixelInputs && !_request.PixelProvokingVertexLast &&
                (_pixelInputAddress & _pixelInputEnable & (1u << 3)) == 0;
            for (var index = 0; index < _request.Program.Instructions.Count; index++)
            {
                var instruction = _request.Program.Instructions[index];
                if (instruction.Control is not Gen5InterpolationControl interpolation)
                    continue;
                var half = IsHalfInterpolation(instruction.Opcode);
                if (half && !_request.SupportsPerVertexPixelInputs && !IsFlatPixelInput(interpolation.Attribute))
                    throw new NotSupportedException($"{instruction.Opcode} requires per-vertex inputs for attribute {interpolation.Attribute}.");
                // The host interpolant represents the completed P1/P2 pair. An independently
                // observed P1 still needs the first two vertices and the guest barycentric.
                var custom = interpolation.Attribute < 32 && (_request.PixelCustomInterpolationMask & (1u << (int)interpolation.Attribute)) != 0;
                var flat = IsFlatPixelInput(interpolation.Attribute);
                var packed = IsPackedPixelAttribute(interpolation.Attribute);
                // With last-vertex flat shading the guest's P10 holds the flat value.
                // A native Flat input reads it directly without reconstructing a vertex delta.
                if (_request.PixelProvokingVertexLast && flat && !custom && !packed &&
                    instruction.Opcode == "VInterpMovF32" && (instruction.Words[0] & 0xFFu) == 0)
                    continue;

                var liveFirst = instruction.Opcode == "VInterpP1F32" && (custom || !flat) &&
                    FirstPhaseNeedsVertices(index, interpolation);
                if (liveFirst && !_request.SupportsPerVertexPixelInputs)
                    throw new NotSupportedException($"A live interpolation first phase requires per-vertex inputs for attribute {interpolation.Attribute}.");
                if (instruction.Opcode == "VInterpMovF32" || liveFirst || packed ||
                    (half && _request.SupportsPerVertexPixelInputs) ||
                    (softwareSmooth && !IsFlatPixelInput(interpolation.Attribute)))
                {
                    if (_request.PixelProvokingVertexLast && flat)
                        throw new NotSupportedException($"{instruction.Opcode} requires unsupported explicit per-vertex reads of flat attribute {interpolation.Attribute} in last provoking vertex mode.");

                    _perVertexAttributes.Add(interpolation.Attribute);
                }
            }

            if (!_request.SupportsPerVertexPixelInputs)
            {
                // A flat packed slot has one value per primitive, which its flat input holds.
                if (_perVertexAttributes.Any(attribute => IsPackedPixelAttribute(attribute) && !IsFlatPixelInput(attribute)))
                    throw new NotSupportedException("Packed FP16 interpolators require per-vertex fragment inputs.");

                // Reading P0 alone is the provoking vertex value, which a flat input gives.
                // Preserve that exact case. For selectors that need P1/P2, fall back to the
                // ordinary interpolated input. This is not an exact reconstruction of the
                // three vertex values, but it keeps shaders usable on devices without
                // fragmentShaderBarycentric (notably pre-Turing NVIDIA hardware) and avoids
                // emitting SPV_KHR_fragment_shader_barycentric on an unsupported device.
                foreach (var attribute in _perVertexAttributes.ToArray())
                {
                    if (_request.Program.Instructions.All(instruction =>
                            instruction.Control is not Gen5InterpolationControl control ||
                            control.Attribute != attribute ||
                            (instruction.Opcode == "VInterpMovF32" && (instruction.Words[0] & 0xFFu) == 2)))
                    {
                        _perVertexAttributes.Remove(attribute);
                        _flatParameterAttributes.Add(attribute);
                    }
                }

                _perVertexAttributes.Clear();
                return;
            }

            if (_perVertexAttributes.Count == 0)
            {
                return;
            }

            _module.AddCapability(SpirvCapability.FragmentBarycentricKhr);
            _module.AddExtension("SPV_KHR_fragment_shader_barycentric");
            _module.AddCapability(SpirvCapability.InterpolationFunction);
            var enabledInputs = _pixelInputAddress & _pixelInputEnable;
            if ((enabledInputs & (1u << 3)) != 0)
            {
                throw new NotSupportedException("Pull-model interpolation parameters are not supported.");
            }

            var variables = new Dictionary<bool, uint>();
            foreach (var bit in new[] { 0, 1, 2, 4, 5, 6 })
            {
                if ((enabledInputs & (1u << bit)) == 0)
                {
                    continue;
                }

                if (!variables.TryGetValue(bit < 4, out var variable))
                {
                    variable = _module.AddGlobalVariable(
                        _module.TypePointer(SpirvStorageClass.Input, _vec3Type), SpirvStorageClass.Input);
                    _module.AddDecoration(variable, SpirvDecoration.BuiltIn,
                        (uint)(bit < 4 ? SpirvBuiltIn.BaryCoordKhr : SpirvBuiltIn.BaryCoordNoPerspKhr));
                    variables.Add(bit < 4, variable);
                    _interfaces.Add(variable);
                }
                _barycentricInputs.Add(bit, variable);
            }

            // Reading SampleId makes the draw shade per sample, which hangs the device when the color attachments hold fewer
            // samples than the draw rasterizes; such a draw shades once per pixel and never reads it. The sample-rate inputs then
            // read at sample 0's programmed location when the guest declares more coverage samples than the host rasterizes
            // (PixelSampleZero), else at the pixel center.
            if ((enabledInputs & 0x11u) != 0 && !_pixelPerPixelSampleInputs && !PixelSampleZero.InterpolatesBarycentrics(_pixelSampleZero))
            {
                _module.AddCapability(SpirvCapability.SampleRateShading);
                _interpolationSampleId = _module.AddGlobalVariable(
                    _module.TypePointer(SpirvStorageClass.Input, _intType), SpirvStorageClass.Input);
                _module.AddDecoration(_interpolationSampleId, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.SampleId);
                _module.AddDecoration(_interpolationSampleId, SpirvDecoration.Flat);
                _interfaces.Add(_interpolationSampleId);
            }
        }

        private uint PixelInterpolatorControl(uint attribute) =>
            attribute < (uint)_pixelInputCntl.Length ? _pixelInputCntl[attribute] : attribute;

        private bool IsPackedPixelAttribute(uint attribute) =>
            (_packedPixelLocations & (1u << (int)(PixelInterpolatorControl(attribute) & 0x1Fu))) != 0;

        private bool IsPackedParameter(uint location) =>
            location < 32 && (_request.PackedParameterMask & (1u << (int)location)) != 0;

        private uint ParameterType(uint location) => IsPackedParameter(location) ? _uvec4Type : _vec4Type;

        // An enabled component writes its dword; a disabled one keeps the value already exported. A compressed export
        // writes each enabled component as the f32 of its half, as the vec4 parameter path does (LoadCompressedExportComponent).
        private bool TryEmitPackedParameterExport(Gen5ShaderInstruction instruction, Gen5ExportControl export,
            uint destination, out string error)
        {
            error = string.Empty;
            Span<uint> components = stackalloc uint[4];
            var previous = Load(_uvec4Type, destination);
            for (var component = 0; component < components.Length; component++)
            {
                components[component] = (export.EnableMask & (1u << component)) == 0
                    ? _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, previous, (uint)component)
                    : export.Compressed
                        ? Bitcast(_uintType, LoadCompressedExportComponent(instruction, component))
                        : LoadV(instruction.Sources[component].Value);
            }
            var value = _module.AddInstruction(SpirvOp.CompositeConstruct, _uvec4Type,
                components[0], components[1], components[2], components[3]);
            StoreConditional(destination, value, _uvec4Type);
            return true;
        }

        // FRONT_FACE and ANCILLARY are VGPRs the hardware fills for pixel shaders that enable them.
        // UE writes volume textures one slice per instance and has the pixel shader read the slice
        // back out of ANCILLARY[28:16] (the render target array index); leaving that register zero
        // bakes every slice of a color grading LUT from the blue=0 slice.
        private void DeclarePixelSystemInputs()
        {
            var enabledInputs = _pixelInputAddress & _pixelInputEnable;
            if ((enabledInputs & (1u << 12)) != 0)
            {
                _frontFacingInput = _module.AddGlobalVariable(
                    _module.TypePointer(SpirvStorageClass.Input, _boolType), SpirvStorageClass.Input);
                _module.AddDecoration(_frontFacingInput, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.FrontFacing);
                _interfaces.Add(_frontFacingInput);
            }

            if ((enabledInputs & (1u << 13)) != 0)
            {
                _module.AddCapability(SpirvCapability.ShaderLayer);
                _ancillaryLayerInput = _module.AddGlobalVariable(
                    _module.TypePointer(SpirvStorageClass.Input, _uintType), SpirvStorageClass.Input);
                _module.AddDecoration(_ancillaryLayerInput, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.Layer);
                _module.AddDecoration(_ancillaryLayerInput, SpirvDecoration.Flat);
                _interfaces.Add(_ancillaryLayerInput);
            }

            if ((enabledInputs & (1u << 14)) != 0)
            {
                var maskArray = _module.TypeArray(_intType, 1);
                _sampleMaskInput = _module.AddGlobalVariable(
                    _module.TypePointer(SpirvStorageClass.Input, maskArray), SpirvStorageClass.Input);
                _module.AddDecoration(_sampleMaskInput, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.SampleMask);
                _module.AddDecoration(_sampleMaskInput, SpirvDecoration.Flat);
                _interfaces.Add(_sampleMaskInput);
            }
        }

        // FRONT_FACE holds +1.0 for a front face and -1.0 for a back face, or with SPI_BARYC_CNTL.FRONT_FACE_ALL_BITS all bits
        // and zero. Two-sided materials test its sign or multiply a normal by it, so a back face must not read as zero.
        private uint LoadFrontFaceInput() => _module.AddInstruction(
            SpirvOp.Select, _uintType, Load(_boolType, _frontFacingInput),
            UInt(_pixelFrontFaceAllBits ? 0xFFFFFFFFu : 0x3F800000u), UInt(_pixelFrontFaceAllBits ? 0u : 0xBF800000u));

        // ANCILLARY stores the render-target layer in bits 16 through 26.
        private uint LoadAncillaryInput() =>
            ShiftLeftLogical(BitwiseAnd(Load(_uintType, _ancillaryLayerInput), UInt(0x7ff)), UInt(16));

        private uint LoadSampleCoverageInput()
        {
            var element = _module.AddInstruction(SpirvOp.AccessChain,
                _module.TypePointer(SpirvStorageClass.Input, _intType), _sampleMaskInput, UInt(0));
            return Bitcast(_uintType, Load(_intType, element));
        }

        // POS_FIXED_PT holds the integer pixel position: x in bits [15:0] and y in bits [31:16].
        private uint LoadFixedPointPositionInput(uint fragCoord)
        {
            var x = _module.AddInstruction(SpirvOp.ConvertFToU, _uintType,
                _module.AddInstruction(SpirvOp.CompositeExtract, _floatType, fragCoord, 0));
            var y = _module.AddInstruction(SpirvOp.ConvertFToU, _uintType,
                _module.AddInstruction(SpirvOp.CompositeExtract, _floatType, fragCoord, 1));
            return _module.AddInstruction(SpirvOp.BitwiseOr, _uintType,
                _module.AddInstruction(SpirvOp.BitwiseAnd, _uintType, x, UInt(0xFFFF)),
                ShiftLeftLogical(y, UInt(16)));
        }

        private void EmitPixelSystemInput(int bit, uint value, ref uint vgpr)
        {
            var mask = 1u << bit;
            if ((_pixelInputAddress & mask) == 0)
            {
                return;
            }

            if ((_pixelInputEnable & mask) != 0 && value != 0)
            {
                StoreV(vgpr, value, guardWithExec: false);
            }

            vgpr++;
        }

        // The fragment's place in its 2x2 quad, x + 2 * y. Whole window coordinates start at the target's origin, which is the
        // guest's too when its window offset is even.
        private uint QuadPixel(uint fragCoord)
        {
            uint Parity(uint component) => BitwiseAnd(
                _module.AddInstruction(SpirvOp.ConvertFToU, _uintType,
                    _module.AddInstruction(SpirvOp.CompositeExtract, _floatType, fragCoord, component)),
                UInt(1));
            return IAdd(Parity(0), _module.AddInstruction(SpirvOp.IMul, _uintType, Parity(1), UInt(2)));
        }

        // A pixel the draw's quad coverage leaves no sample is a helper of its quad from the start: it writes no color, depth
        // or memory, and its neighbours keep their derivatives.
        private void EmitQuadCoverage()
        {
            var shift = ShiftLeftLogical(QuadPixel(Load(_vec4Type, _fragCoordInput)), UInt(3));
            var samples = BitwiseAnd(ShiftRightLogical(LoadShaderDataDword(UInt(_request.Bindings.QuadCoverageDword)), shift), UInt(0xFF));
            var dropped = _module.AddInstruction(SpirvOp.IEqual, _boolType, samples, UInt(0));
            var helper = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, UInt(0));
            _flagVariables.Add(helper);
            _interfaces.Add(helper);
            Store(helper, _module.AddInstruction(SpirvOp.LogicalOr, _boolType, Load(_boolType, HelperInvocationInput()), dropped));
            _helperInvocationInput = helper;
            _module.AddExtension("SPV_EXT_demote_to_helper_invocation");
            _module.AddCapability(SpirvCapability.DemoteToHelperInvocation);
            EmitConditional(dropped, () => _module.AddStatement(SpirvOp.DemoteToHelperInvocation));
            if (!_request.PixelQuadSamples) return;
            var maskArray = _module.TypeArray(_intType, 1);
            var output = _module.AddGlobalVariable(_module.TypePointer(SpirvStorageClass.Output, maskArray), SpirvStorageClass.Output);
            _module.AddDecoration(output, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.SampleMask);
            _interfaces.Add(output);
            Store(output, _module.AddInstruction(SpirvOp.CompositeConstruct, maskArray, Bitcast(_intType, samples)));
        }

        // The offset of sample 0 from the pixel center, in pixels, at the 2x2 quad position of the fragment: the four programmed
        // locations are constants of the program (PixelSampleZero) and the fragment's window coordinates pick one.
        private uint EmitSampleZeroOffset(uint fragCoord)
        {
            var quad = QuadPixel(fragCoord);
            uint Pick(bool vertical)
            {
                var (x, y) = PixelSampleZero.Offset(_pixelSampleZero, 0, 0);
                var value = Float(vertical ? y : x);
                for (var candidate = 1; candidate < 4; candidate++)
                {
                    (x, y) = PixelSampleZero.Offset(_pixelSampleZero, candidate & 1, candidate >> 1);
                    value = _module.AddInstruction(SpirvOp.Select, _floatType,
                        _module.AddInstruction(SpirvOp.IEqual, _boolType, quad, UInt((uint)candidate)),
                        Float(vertical ? y : x), value);
                }

                return value;
            }

            return _module.AddInstruction(SpirvOp.CompositeConstruct, _vec2Type, Pick(false), Pick(true));
        }

        private uint LoadBarycentricCoordinates(int bit, uint variable) => bit switch
        {
            0 or 4 when PixelSampleZero.InterpolatesBarycentrics(_pixelSampleZero) => _module.AddInstruction(SpirvOp.ExtInst, _vec3Type, _glsl,
                InterpolateAtOffset, variable, EmitSampleZeroOffset(Load(_vec4Type, _fragCoordInput))),
            0 or 4 when _pixelPerPixelSampleInputs => _module.AddInstruction(SpirvOp.ExtInst, _vec3Type, _glsl, InterpolateAtOffset,
                variable, _module.ConstantNull(_vec2Type)),
            0 or 4 =>_module.AddInstruction(SpirvOp.ExtInst, _vec3Type, _glsl, InterpolateAtSample,
                variable, Load(_intType, _interpolationSampleId)),
            2 or 6 => _module.AddInstruction(SpirvOp.ExtInst, _vec3Type, _glsl, InterpolateAtCentroid, variable),
            _ => _module.AddInstruction(SpirvOp.ExtInst, _vec3Type, _glsl, InterpolateAtOffset,
                variable, _module.ConstantNull(_vec2Type)),
        };

        private bool TryEmitPerVertexSourcedInterpolation(
            Gen5ShaderInstruction instruction,
            Gen5InterpolationControl interpolation,
            uint input,
            uint destination,
            out string error)
        {
            error = string.Empty;
            // Whether the location is packed decides the input's type, which every slot at the location shares.
            var packed = IsPackedPixelAttribute(interpolation.Attribute);
            // The f16 forms read one half of each vertex's dword, also from a slot without FP16_INTERP_MODE.
            var half = IsHalfInterpolation(instruction.Opcode);
            // This slot's own FP16_INTERP_MODE (SPI_PS_INPUT_CNTL bit 19) decides its delta arithmetic: an unflagged slot
            // keeps f32 deltas also at a location another, flagged slot packs.
            var fp16Deltas = half && (PixelInterpolatorControl(interpolation.Attribute) & (1u << 19)) != 0;
            var flatSlot = IsFlatPixelInput(interpolation.Attribute);
            // A packed or f16 flat slot has zero vertex deltas.
            var flat = (packed || half) && flatSlot;
            // Without per-vertex inputs only a flat f16 slot gets here; its flat input holds the dword, a uvec4 at a
            // packed location as the vertex program exports it.
            var flatInput = flat && !_request.SupportsPerVertexPixelInputs;
            var move = instruction.Opcode == "VInterpMovF32";
            var custom = (flatSlot || move) && interpolation.Attribute < 32 &&
                (_request.PixelCustomInterpolationMask & (1u << (int)interpolation.Attribute)) != 0;
            var precise = !flatSlot && !move;

            uint EmitArithmetic(SpirvOp op, uint left, uint right)
            {
                var value = _module.AddInstruction(op, _floatType, left, right);
                if (precise)
                {
                    _module.AddDecoration(value, SpirvDecoration.NoContraction);
                }
                return value;
            }

            uint LoadVertex(uint vertex)
            {
                var type = packed ? _uintType : _floatType;
                var pointerType = _module.TypePointer(SpirvStorageClass.Input, type);
                var pointer = flatInput
                    ? _module.AddInstruction(SpirvOp.AccessChain, pointerType, input, UInt(interpolation.Channel))
                    : _module.AddInstruction(SpirvOp.AccessChain, pointerType, input, UInt(vertex), UInt(interpolation.Channel));
                var value = Load(type, pointer);
                if (!half) return type == _uintType ? Bitcast(_floatType, value) : value;
                // The f16 forms take the half of the vertex's dword that attr_word selects.
                var bits = type == _uintType ? value : Bitcast(_uintType, value);
                return Bitcast(_floatType, EmitHalfToFloat(bits, interpolation.HighAttribute));
            }

            uint LoadParameter(uint mode)
            {
                if (flat && mode < 2) return Float(0f);
                var value = LoadVertex((mode + 1) % 3);
                if (custom || mode >= 2) return value;
                var delta = EmitArithmetic(SpirvOp.FSub, value, LoadVertex(0));
                // FP16_INTERP_MODE parameters are f16 deltas. The halves of an unflagged dword keep their f32 delta.
                return fp16Deltas
                    ? Bitcast(_floatType, EmitHalfToFloat(EmitFloatToHalf(Bitcast(_uintType, delta))))
                    : delta;
            }

            uint result;
            if (_perVertexFlatAttributes.Contains(interpolation.Attribute))
            {
                result = LoadVertex(0);
            }
            else if (move)
            {
                var mode = instruction.Words[0] & 0xFFu;
                if (mode >= 3)
                {
                    error = "reserved interpolation parameter selector";
                    return false;
                }
                result = LoadParameter(mode);
            }
            else if (instruction.Opcode is "VInterpP1F32" or "VInterpP2F32")
            {
                // P1 = P0 + I*(P1-P0), P2 = the P1 result + J*(P2-P0).
                // Equal finite vertices give zero deltas even if the host weights do not sum exactly to 1.
                // Read each guest operand to preserve its choice of perspective/linear and evaluation point.
                var firstPhase = instruction.Opcode == "VInterpP1F32";
                var source = Bitcast(_floatType, GetRawSource(instruction, 0));
                var product = EmitArithmetic(SpirvOp.FMul, LoadParameter(firstPhase ? 0u : 1u), source);
                var addend = firstPhase ? LoadParameter(2) : Bitcast(_floatType, LoadV(destination));
                result = EmitArithmetic(SpirvOp.FAdd, addend, product);
            }
            else if (instruction.Opcode is "VInterpP1llF16" or "VInterpP1lvF16" or "VInterpP2F16")
            {
                // Same weights as the f32 pair. P1LV takes P0 from the selected half of SRC2 and P2 adds
                // the P1 result held in SRC2 (an f32); P2's value is narrowed by the caller.
                uint addend;
                if (instruction.Opcode == "VInterpP1llF16")
                {
                    addend = LoadParameter(2);
                }
                else if (instruction.Opcode == "VInterpP1lvF16")
                {
                    addend = Bitcast(_floatType, EmitHalfToFloat(GetRawSource(instruction, 1), interpolation.HighAttribute));
                }
                else
                {
                    addend = Bitcast(_floatType, GetRawSource(instruction, 1));
                }

                // A flat slot has zero vertex deltas: the result is the addend itself, whatever the weight (an
                // infinite or NaN weight times zero would make it NaN) and with its sign of zero.
                if (flat)
                {
                    result = addend;
                }
                else
                {
                    var source = Bitcast(_floatType, GetRawSource(instruction, 0));
                    var product = EmitArithmetic(SpirvOp.FMul,
                        LoadParameter(instruction.Opcode == "VInterpP2F16" ? 1u : 0u), source);
                    result = EmitArithmetic(SpirvOp.FAdd, product, addend);
                }
            }
            else
            {
                error = $"unsupported interpolation opcode {instruction.Opcode}";
                return false;
            }

            StoreV(destination, Bitcast(_uintType, result));
            return true;
        }
    }
}
