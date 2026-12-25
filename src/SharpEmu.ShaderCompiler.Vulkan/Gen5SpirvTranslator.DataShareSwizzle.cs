// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private static int _levelZeroReported;

    private sealed partial class CompilationContext
    {
        private uint _quadInvocationInput;

        // A quad is the same four pixels in every subgroup size, so it needs no subgroup that stands for a guest wave.
        private bool UseFragmentQuad => _stage == Gen5SpirvStage.Pixel && _request.FragmentSubgroupQuad;

        private bool UseComputeQuad => _stage == Gen5SpirvStage.Compute && _request.ComputeSubgroupQuad &&
            _waveLowering is NativeWave32Lowering or NativeWave64Lowering or HalfWave64Lowering;

        // Compute quads take implicit gradients from the first row and column of four consecutive lanes.
        private (uint X, uint Y) ComputeQuadGradients(uint coordinates, uint components, uint bias)
        {
            _module.AddCapability(SpirvCapability.GroupNonUniformQuad);
            var type = components == 1 ? _floatType : _module.TypeVector(_floatType, components);
            uint At(uint lane) => _module.AddInstruction(SpirvOp.GroupNonUniformQuadBroadcast, type, UInt(3), coordinates, UInt(lane));
            var origin = At(0);
            var scale = bias == 0 ? 0 : Ext(29, _floatType, bias); // Exp2
            if (scale != 0 && components != 1)
            {
                scale = _module.AddInstruction(SpirvOp.CompositeConstruct, type, [.. Enumerable.Repeat(scale, (int)components)]);
            }

            uint Toward(uint lane)
            {
                var difference = _module.AddInstruction(SpirvOp.FSub, type, At(lane), origin);
                return scale == 0 ? difference : _module.AddInstruction(SpirvOp.FMul, type, difference, scale);
            }

            return (Toward(1), Toward(2));
        }

        private uint FragmentQuadLane()
        {
            if (_quadInvocationInput == 0)
            {
                _quadInvocationInput = _subgroupInvocationIdInput != 0 ? _subgroupInvocationIdInput : DeclareSubgroupInvocationInput();
            }

            return BitwiseAnd(Load(_uintType, _quadInvocationInput), UInt(3));
        }

        // Fragment quad operations include helpers even on devices that exclude them from subgroup shuffles.
        private uint ReadFragmentQuad(uint value, uint permutation)
        {
            if (permutation == 0xE4) return value; // [0,1,2,3]
            _module.AddCapability(SpirvCapability.GroupNonUniformQuad);
            if (permutation is 0xB1 or 0x4E or 0x1B)
            {
                var direction = permutation == 0xB1 ? 0u : permutation == 0x4E ? 1u : 2u;
                return _module.AddInstruction(SpirvOp.GroupNonUniformQuadSwap, _uintType, UInt(3), value, UInt(direction));
            }

            uint Broadcast(uint source) =>
                _module.AddInstruction(SpirvOp.GroupNonUniformQuadBroadcast, _uintType, UInt(3), value, UInt(source));

            var first = permutation & 3;
            var result = Broadcast(first);
            if (permutation == first * 0x55) return result;
            var lane = FragmentQuadLane();
            for (var destination = 1; destination < 4; destination++)
            {
                var source = (permutation >> (2 * destination)) & 3;
                if (source != first)
                {
                    result = SelectU(UCmp(SpirvOp.IEqual, lane, UInt((uint)destination)), Broadcast(source), result);
                }
            }
            return result;
        }

        private static bool TryGetDsQuadPermutation(uint selection, out uint permutation)
        {
            permutation = selection & 0xFF;
            if (selection >= 0x8000) return selection < 0xC000;
            var andMask = selection & 31;
            var orMask = (selection >> 5) & 31;
            var xorMask = (selection >> 10) & 31;
            // Bits 2 through 4 choose the quad within a 32-lane half. They must pass through unchanged.
            if ((andMask & 28) != 28 || ((orMask | xorMask) & 28) != 0) return false;
            permutation = 0;
            for (var lane = 0; lane < 4; lane++)
            {
                var source = (((uint)lane & andMask) | orMask) ^ xorMask;
                permutation |= source << (2 * lane);
            }
            return true;
        }

        private bool TryEmitDataShareSwizzle(Gen5ShaderInstruction instruction,
            Gen5DataShareControl control, out string error)
        {
            error = string.Empty;
            var selection = control.SingleOffsetBytes;
            if (selection >= 0xE000 || instruction.Sources.Count != 1 || instruction.Destinations.Count != 1)
            {
                error = selection >= 0xE000 ? "unsupported FFT data-share swizzle" : "invalid data-share swizzle operands";
                return false;
            }
            if (UseFragmentQuad && TryGetDsQuadPermutation(selection, out var permutation))
            {
                var source = SelectU(Load(_boolType, _exec), GetRawSource(instruction, 0), UInt(0));
                StoreV(instruction.Destinations[0].Value, ReadFragmentQuad(source, permutation));
                return true;
            }

            if (_subgroupInvocationIdInput == 0)
            {
                error = "data-share swizzle requires subgroup lane access";
                return false;
            }

            var lane = Load(_uintType, _subgroupInvocationIdInput);
            uint sourceLane;
            if (selection >= 0xC000)
            {
                var rotation = (selection >> 5) & 31;
                var displacement = (selection & 0x400) != 0 ? unchecked(0u - rotation) : rotation;
                var mask = selection & 31;
                sourceLane = BitwiseOr(BitwiseAnd(lane, UInt(mask)),
                    BitwiseAnd(IAdd(lane, UInt(displacement)), UInt(~mask & 31)));
                sourceLane = BitwiseOr(BitwiseAnd(lane, UInt(~31u)), sourceLane);
            }
            else if ((selection & 0x8000) != 0)
            {
                var selector = BitwiseAnd(ShiftRightLogical(UInt(selection),
                    ShiftLeftLogical(BitwiseAnd(lane, UInt(3)), UInt(1))), UInt(3));
                sourceLane = BitwiseOr(BitwiseAnd(lane, UInt(~3u)), selector);
            }
            else
            {
                var selector = BitwiseXor(BitwiseOr(BitwiseAnd(lane, UInt(selection & 31)),
                    UInt((selection >> 5) & 31)), UInt((selection >> 10) & 31));
                sourceLane = BitwiseOr(BitwiseAnd(lane, UInt(~31u)), selector);
            }

            // A ballot excludes inactive host lanes as well as lanes outside EXEC.
            var ballot = _module.AddInstruction(SpirvOp.GroupNonUniformBallot, _uvec4Type,
                UInt(3), Load(_boolType, _exec));
            var sourceWord = _module.AddInstruction(SpirvOp.VectorExtractDynamic, _uintType,
                ballot, ShiftRightLogical(sourceLane, UInt(5)));
            var sourceActive = IsNotZero(BitwiseAnd(ShiftRightLogical(sourceWord,
                BitwiseAnd(sourceLane, UInt(31))), UInt(1)));
            var safeSourceLane = _module.AddInstruction(SpirvOp.Select, _uintType, sourceActive, sourceLane, lane);
            var value = _module.AddInstruction(SpirvOp.GroupNonUniformShuffle, _uintType,
                UInt(3), GetRawSource(instruction, 0), safeSourceLane);
            StoreV(instruction.Destinations[0].Value,
                _module.AddInstruction(SpirvOp.Select, _uintType, sourceActive, value, UInt(0)));
            return true;
        }

        private bool TryEmitDataShareBpermute(Gen5ShaderInstruction instruction,
            Gen5DataShareControl control, out string error)
        {
            error = string.Empty;
            if (instruction.Sources.Count != 2 || instruction.Destinations.Count != 1)
            {
                error = "invalid data-share bpermute operands";
                return false;
            }
            if (_subgroupInvocationIdInput == 0)
            {
                error = "data-share bpermute requires subgroup lane access";
                return false;
            }

            var lane = Load(_uintType, _subgroupInvocationIdInput);
            var address = IAdd(GetRawSource(instruction, 0), UInt(control.SingleOffsetBytes));
            var index = BitwiseAnd(ShiftRightLogical(address, UInt(2)), UInt(31));
            var sourceLane = BitwiseOr(BitwiseAnd(lane, UInt(~31u)), index);

            // DS_BPERMUTE reads only from active lanes in the current 32-lane half-wave.
            var ballot = _module.AddInstruction(SpirvOp.GroupNonUniformBallot, _uvec4Type,
                UInt(3), Load(_boolType, _exec));
            var sourceWord = _module.AddInstruction(SpirvOp.VectorExtractDynamic, _uintType,
                ballot, ShiftRightLogical(sourceLane, UInt(5)));
            var sourceActive = IsNotZero(BitwiseAnd(ShiftRightLogical(sourceWord,
                BitwiseAnd(sourceLane, UInt(31))), UInt(1)));
            var safeSourceLane = _module.AddInstruction(SpirvOp.Select, _uintType,
                sourceActive, sourceLane, lane);
            var value = _module.AddInstruction(SpirvOp.GroupNonUniformShuffle, _uintType,
                UInt(3), GetRawSource(instruction, 1), safeSourceLane);
            StoreV(instruction.Destinations[0].Value,
                _module.AddInstruction(SpirvOp.Select, _uintType, sourceActive, value, UInt(0)));
            return true;
        }
    }
}
