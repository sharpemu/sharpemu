// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5InlineConstantWidthTests
{
    [Theory]
    [InlineData(240u, 0x3FE0_0000_0000_0000UL)]
    [InlineData(243u, 0xBFF0_0000_0000_0000UL)]
    [InlineData(248u, 0x3FC4_5F30_6DC9_C882UL)]
    public void ScalarMove64SuppliesDoublePrecisionInlineFloat(uint selector, ulong expected)
    {
        var request = Request(Program(
            Sop1(0, "SMovB64", 20, Gen5Operand.Source(selector)),
            Vop1(4, "VCvtF32F64", 2, Gen5Operand.Scalar(20)),
            EndProgram(8)));

        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var words = MemoryMarshal.Cast<byte, uint>(shader.Spirv.AsSpan());
        var found = false;
        for (var offset = 5; offset < words.Length; offset += (int)(words[offset] >> 16))
        {
            if (words[offset] == (5u << 16 | (uint)SpirvOp.Constant) &&
                (words[offset + 3] | ((ulong)words[offset + 4] << 32)) == expected)
            {
                found = true;
                break;
            }
        }

        Assert.True(found, $"Expected FP64 bits 0x{expected:X16} for inline selector {selector}.");
    }
}
