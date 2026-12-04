// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;

namespace SharpEmu.Libs.Tests.Agc;

// Evaluate the emitted scalar math, not device memory access. Of the control flow, a phi takes the value of the side its
// two-way branch takes, and a call evaluates the returned value of a function without branches. With flushSubnormals,
// float arithmetic and comparisons read and give subnormals as zero, as a device may.
internal sealed class RayExpressionEvaluator
{
    private readonly Dictionary<string, uint> _names;
    private readonly Dictionary<uint, (SpirvOp Opcode, uint[] Operands)> _expressions = [];
    private readonly Dictionary<uint, uint> _inputs = [];
    private readonly Dictionary<uint, List<uint>> _parameters = [];
    private readonly Dictionary<uint, uint> _returns = [];
    private readonly List<(uint Condition, uint WhenTrue, uint WhenFalse)> _branches = [];
    private readonly bool _flushSubnormals;

    public RayExpressionEvaluator(byte[] spirv, bool flushSubnormals = false)
    {
        _flushSubnormals = flushSubnormals;
        _names = new SpirvModuleInspector(spirv).Names.ToDictionary(pair => pair.Value, pair => pair.Key);
        var words = new uint[spirv.Length / 4];
        Buffer.BlockCopy(spirv, 0, words, 0, spirv.Length);
        var function = 0u;
        for (var offset = 5; offset < words.Length;)
        {
            var count = checked((int)(words[offset] >> 16));
            var opcode = (SpirvOp)(words[offset] & 0xFFFF);
            if (IsExpression(opcode))
                _expressions.Add(words[offset + 2], (opcode, words[(offset + 3)..(offset + count)]));
            else if (opcode == SpirvOp.Function)
                _parameters[function = words[offset + 2]] = [];
            else if (opcode == SpirvOp.FunctionParameter)
                _parameters[function].Add(words[offset + 2]);
            else if (opcode == SpirvOp.ReturnValue)
                _returns[function] = words[offset + 1];
            else if (opcode == SpirvOp.BranchConditional)
                _branches.Add((words[offset + 1], words[offset + 2], words[offset + 3]));
            offset += count;
        }
    }

    public void Set(string name, uint value)
    {
        var id = _names[name];
        _inputs[id] = value;
        // A guest VGPR is used as float or as raw bits. A folded round-trip bitcast
        // reads the original operand directly.
        if (_expressions.TryGetValue(id, out var expression) && expression.Opcode == SpirvOp.Bitcast)
            _inputs[expression.Operands[0]] = value;
    }
    public void SetFloat(string name, float value) => Set(name, Bits(value));
    public uint Read(string name) => Evaluate(_names[name], []);
    public float ReadFloat(string name) => Float(Read(name));

    private uint Evaluate(uint id, Dictionary<uint, uint> cache)
    {
        if (_inputs.TryGetValue(id, out var input)) return input;
        if (cache.TryGetValue(id, out var cached)) return cached;
        if (!_expressions.TryGetValue(id, out var expression))
            throw new InvalidOperationException($"No scalar expression or input for SPIR-V ID {id}.");
        var (opcode, args) = expression;
        uint U(int index) => Evaluate(args[index], cache);
        float F(int index) => Flush(Float(U(index)));
        uint Arithmetic(float value) => Bits(Flush(value));
        uint Phi()
        {
            var (condition, whenTrue, whenFalse) = _branches.Single(branch => args.Length == 4 &&
                new[] { branch.WhenTrue, branch.WhenFalse }.Order().SequenceEqual(new[] { args[1], args[3] }.Order()));
            var taken = Evaluate(condition, cache) != 0 ? whenTrue : whenFalse;
            return Evaluate(taken == args[1] ? args[0] : args[2], cache);
        }
        uint Call()
        {
            var parameters = _parameters[args[0]];
            var bound = new Dictionary<uint, uint>();
            for (var index = 0; index < parameters.Count; index++)
                bound[parameters[index]] = U(index + 1);
            return Evaluate(_returns[args[0]], bound);
        }
        uint ProductWord()
        {
            var (operation, factors) = _expressions[args[0]];
            if (operation != SpirvOp.UMulExtended)
                throw new InvalidOperationException($"Unsupported composite {operation}.");
            ulong product = (ulong)Evaluate(factors[0], cache) * Evaluate(factors[1], cache);
            return (uint)(product >> (32 * (int)args[1]));
        }
        uint result = opcode switch
        {
            SpirvOp.Constant => args[0],
            SpirvOp.ConstantTrue => 1,
            SpirvOp.ConstantFalse => 0,
            SpirvOp.Bitcast => U(0),
            SpirvOp.Select => U(0) != 0 ? U(1) : U(2),
            SpirvOp.IAdd => unchecked(U(0) + U(1)),
            SpirvOp.BitwiseAnd => U(0) & U(1),
            SpirvOp.ShiftLeftLogical => U(0) << checked((int)U(1)),
            SpirvOp.ShiftRightLogical => U(0) >> checked((int)U(1)),
            SpirvOp.ShiftRightArithmetic => (uint)((int)U(0) >> checked((int)U(1))),
            SpirvOp.ISub => unchecked(U(0) - U(1)),
            SpirvOp.BitwiseXor => U(0) ^ U(1),
            SpirvOp.BitwiseOr => U(0) | U(1),
            SpirvOp.ULessThan => Boolean(U(0) < U(1)),
            SpirvOp.UGreaterThan => Boolean(U(0) > U(1)),
            SpirvOp.UGreaterThanEqual => Boolean(U(0) >= U(1)),
            SpirvOp.ULessThanEqual => Boolean(U(0) <= U(1)),
            SpirvOp.SGreaterThan => Boolean((int)U(0) > (int)U(1)),
            SpirvOp.CompositeExtract => ProductWord(),
            SpirvOp.FAdd => Arithmetic(F(0) + F(1)),
            SpirvOp.FSub => Arithmetic(F(0) - F(1)),
            SpirvOp.FMul => Arithmetic(F(0) * F(1)),
            SpirvOp.Phi => Phi(),
            SpirvOp.FunctionCall => Call(),
            SpirvOp.FNegate => U(0) ^ 0x8000_0000,
            SpirvOp.IsNan => Boolean(float.IsNaN(F(0))),
            SpirvOp.IEqual => Boolean(U(0) == U(1)),
            SpirvOp.INotEqual => Boolean(U(0) != U(1)),
            SpirvOp.FOrdEqual => Boolean(F(0) == F(1)),
            SpirvOp.FOrdNotEqual => Boolean(!float.IsNaN(F(0)) && !float.IsNaN(F(1)) && F(0) != F(1)),
            SpirvOp.FOrdLessThan => Boolean(F(0) < F(1)),
            SpirvOp.FOrdGreaterThan => Boolean(F(0) > F(1)),
            SpirvOp.FOrdLessThanEqual => Boolean(F(0) <= F(1)),
            SpirvOp.FOrdGreaterThanEqual => Boolean(F(0) >= F(1)),
            SpirvOp.LogicalAnd => Boolean(U(0) != 0 && U(1) != 0),
            SpirvOp.LogicalOr => Boolean(U(0) != 0 || U(1) != 0),
            SpirvOp.LogicalNot => Boolean(U(0) == 0),
            SpirvOp.LogicalNotEqual => Boolean((U(0) != 0) != (U(1) != 0)),
            SpirvOp.ExtInst => args[1] switch
            {
                4 => Bits(MathF.Abs(F(2))),
                38 => Math.Min(U(2), U(3)),
                40 => Bits(MathF.Max(F(2), F(3))),
                41 => Math.Max(U(2), U(3)),
                42 => (uint)Math.Max((int)U(2), (int)U(3)),
                50 => Arithmetic(MathF.FusedMultiplyAdd(F(2), F(3), F(4))),
                45 => (uint)Math.Clamp((int)U(2), (int)U(3), (int)U(4)),
                75 => (uint)(31 - System.Numerics.BitOperations.LeadingZeroCount(U(2))),
                _ => throw new InvalidOperationException($"Unsupported GLSL instruction {args[1]}."),
            },
            _ => throw new InvalidOperationException($"Unsupported scalar instruction {opcode}."),
        };
        cache.Add(id, result);
        return result;
    }

    private static bool IsExpression(SpirvOp opcode) => opcode is
        SpirvOp.Constant or SpirvOp.ConstantTrue or SpirvOp.ConstantFalse or SpirvOp.Bitcast or
        SpirvOp.Select or SpirvOp.IAdd or SpirvOp.BitwiseAnd or SpirvOp.ShiftLeftLogical or
        SpirvOp.ISub or SpirvOp.BitwiseXor or SpirvOp.BitwiseOr or SpirvOp.ULessThan or SpirvOp.UGreaterThan or
        SpirvOp.UGreaterThanEqual or SpirvOp.SGreaterThan or SpirvOp.UMulExtended or SpirvOp.CompositeExtract or
        SpirvOp.ShiftRightLogical or SpirvOp.ShiftRightArithmetic or SpirvOp.ULessThanEqual or
        SpirvOp.FAdd or SpirvOp.FSub or SpirvOp.FMul or SpirvOp.FNegate or
        SpirvOp.IsNan or SpirvOp.IEqual or SpirvOp.INotEqual or SpirvOp.FOrdEqual or SpirvOp.FOrdNotEqual or
        SpirvOp.Phi or SpirvOp.FunctionCall or
        SpirvOp.FOrdLessThan or SpirvOp.FOrdGreaterThan or SpirvOp.FOrdLessThanEqual or
        SpirvOp.FOrdGreaterThanEqual or SpirvOp.LogicalAnd or SpirvOp.LogicalOr or
        SpirvOp.LogicalNot or SpirvOp.LogicalNotEqual or SpirvOp.ExtInst;

    private float Flush(float value) => _flushSubnormals && float.IsSubnormal(value) ? (value < 0 ? -0f : 0f) : value;
    private static uint Bits(float value) => BitConverter.SingleToUInt32Bits(value);
    private static float Float(uint value) => BitConverter.UInt32BitsToSingle(value);
    private static uint Boolean(bool value) => value ? 1u : 0u;
}
