// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class RuntimeValueValidatorTests
{
    // The host evaluates runtime descriptor values with ScalarOperationSemantics, so the validator must
    // not reject an operation the evaluator can compute (Silent Hill's compute plans failed that way).
    [Fact]
    public void EveryEvaluableOperationIsAcceptedAsUniform()
    {
        ulong[] operands = [1, 2, 3, 4];
        foreach (var operation in Enum.GetValues<ScalarOperation>())
        {
            bool evaluable;
            try
            {
                evaluable = ScalarOperationSemantics.TryEvaluate(operation, operands, out _);
            }
            catch (Exception)
            {
                evaluable = false;
            }

            if (evaluable)
            {
                Assert.True(RuntimeValueValidator.IsUniformOperation(operation), $"{operation} is evaluable but not uniform.");
            }
        }
    }

    // v_cvt_u32_f32 and v_cvt_i32_f32 saturate and turn NaN into zero. A sampler LOD bias built as
    // cvt_u32(-256 * bias) must evaluate to zero rather than make the descriptor unevaluable.
    [Theory]
    [InlineData(ScalarOperation.ConvertU32F32, -256f, 0u)]
    [InlineData(ScalarOperation.ConvertU32F32, -0f, 0u)]
    [InlineData(ScalarOperation.ConvertU32F32, float.NaN, 0u)]
    [InlineData(ScalarOperation.ConvertU32F32, float.PositiveInfinity, uint.MaxValue)]
    [InlineData(ScalarOperation.ConvertU32F32, 5e9f, uint.MaxValue)]
    [InlineData(ScalarOperation.ConvertU32F32, 3.75f, 3u)]
    [InlineData(ScalarOperation.ConvertS32F32, -3.75f, 0xFFFFFFFDu)]
    [InlineData(ScalarOperation.ConvertS32F32, float.NaN, 0u)]
    [InlineData(ScalarOperation.ConvertS32F32, float.NegativeInfinity, 0x80000000u)]
    [InlineData(ScalarOperation.ConvertS32F32, 3e9f, 0x7FFFFFFFu)]
    public void FloatToIntegerConversionsSaturate(ScalarOperation operation, float input, uint expected)
    {
        ulong[] operands = [BitConverter.SingleToUInt32Bits(input)];

        Assert.True(ScalarOperationSemantics.TryEvaluate(operation, operands, out var result));
        Assert.Equal(expected, (uint)result);
    }
}
