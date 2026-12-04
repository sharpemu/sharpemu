// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        private void EmitByteImageAtomic(Gen5ImageControl image, SpirvImageResource resource, uint imageObject, SpirvOp op)
        {
            var count = ImageCoordinateComponentCount(resource);
            var coordinates = BuildIntegerCoordinates(image, 0, count);
            // Spatial X/Y survive layer and mip view rebasing. Ignore the view-relative slice.
            var x = count == 1 ? coordinates : _module.AddInstruction(SpirvOp.CompositeExtract, _intType, coordinates, 0);
            var hash = Bitcast(_uintType, x);
            if (ImageSpatialComponentCount(resource) > 1)
            {
                var y = _module.AddInstruction(SpirvOp.CompositeExtract, _intType, coordinates, 1);
                hash = IAdd(hash, _module.AddInstruction(SpirvOp.IMul, _uintType, Bitcast(_uintType, y), UInt(131)));
            }
            var length = _module.AddInstruction(SpirvOp.ArrayLength, _uintType, _imageAtomicLocks, 0);
            var lockWord = BitwiseAnd(hash, ISubU(length, UInt(1)));
            var pointer = BlockWordPointer(_imageAtomicLocks, lockWord);
            var value = BitwiseAnd(LoadV(image.VectorData), UInt(255));
            var compare = op == SpirvOp.AtomicCompareExchange ? BitwiseAnd(LoadV(image.VectorData + 1), UInt(255)) : 0;
            EmitExecConditional(() =>
            {
                if (_stage == Gen5SpirvStage.Pixel)
                    EmitConditional(LogicalNot(Load(_boolType, HelperInvocationInput())), Update);
                else
                    Update();
            });

            void Update()
            {
                var loop = _module.AllocateId();
                var retry = _module.AllocateId();
                var done = _module.AllocateId();
                var body = _module.AllocateId();
                _module.AddStatement(SpirvOp.Branch, loop);
                _module.AddLabel(loop);
                _module.AddStatement(SpirvOp.LoopMerge, done, retry, 0);
                _module.AddStatement(SpirvOp.Branch, body);
                _module.AddLabel(body);
                // Device scope with acquire/release semantics for both the lock and the storage image.
                var before = _module.AddInstruction(SpirvOp.AtomicCompareExchange, _uintType, pointer, UInt(1),
                    UInt(0x842), UInt(0), UInt(1), UInt(0));
                var acquired = _module.AddInstruction(SpirvOp.IEqual, _boolType, before, UInt(0));
                // Release inside the winning arm, before any sibling lane retries.
                EmitConditional(acquired, () =>
                {
                    var texel = _module.AddInstruction(SpirvOp.ImageRead, resource.VectorType, imageObject, coordinates);
                    var old = _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, texel, 0);
                    uint Select(SpirvOp cmp, uint lhs, uint rhs, uint yes, uint no) =>
                        _module.AddInstruction(SpirvOp.Select, _uintType,
                            _module.AddInstruction(cmp, _boolType, lhs, rhs), yes, no);
                    uint Signed(uint v) => _module.AddInstruction(SpirvOp.BitFieldSExtract, _intType, Bitcast(_intType, v), UInt(0), UInt(8));
                    var next = op switch
                    {
                        SpirvOp.AtomicExchange => value,
                        SpirvOp.AtomicCompareExchange => Select(SpirvOp.IEqual, old, compare, value, old),
                        SpirvOp.AtomicIAdd => IAdd(old, value),
                        SpirvOp.AtomicISub => ISubU(old, value),
                        SpirvOp.AtomicAnd => BitwiseAnd(old, value),
                        SpirvOp.AtomicOr => BitwiseOr(old, value),
                        SpirvOp.AtomicXor => BitwiseXor(old, value),
                        SpirvOp.AtomicUMin => Select(SpirvOp.ULessThan, old, value, old, value),
                        SpirvOp.AtomicUMax => Select(SpirvOp.UGreaterThan, old, value, old, value),
                        SpirvOp.AtomicSMin => Select(SpirvOp.SLessThan, Signed(old), Signed(value), old, value),
                        SpirvOp.AtomicSMax => Select(SpirvOp.SGreaterThan, Signed(old), Signed(value), old, value),
                        SpirvOp.AtomicIIncrement => Select(SpirvOp.UGreaterThanEqual, old, value, UInt(0), IAdd(old, UInt(1))),
                        SpirvOp.AtomicIDecrement => Select(SpirvOp.IEqual, old, UInt(0), value,
                            Select(SpirvOp.UGreaterThan, old, value, value, ISubU(old, UInt(1)))),
                        _ => throw new InvalidOperationException($"Unsupported byte image atomic {op}"),
                    };
                    var result = _module.AddInstruction(SpirvOp.CompositeConstruct, resource.VectorType,
                        BitwiseAnd(next, UInt(255)), UInt(0), UInt(0), UInt(0));
                    _module.AddStatement(SpirvOp.ImageWrite, imageObject, coordinates, result);
                    _module.AddInstruction(SpirvOp.AtomicExchange, _uintType, pointer, UInt(1), UInt(0x844), UInt(0));
                    if (image.Glc) StoreV(image.VectorData, old);
                });
                _module.AddStatement(SpirvOp.BranchConditional, acquired, done, retry);
                _module.AddLabel(retry);
                _module.AddStatement(SpirvOp.Branch, loop);
                _module.AddLabel(done);
            }
        }
    }
}
