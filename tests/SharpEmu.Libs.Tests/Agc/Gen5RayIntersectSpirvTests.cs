// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Numerics;
using SharpEmu.HLE;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Agc;

public sealed class Gen5RayIntersectSpirvTests
{
    // The native box planes need SignedZeroInfNanPreserve and round-to-nearest-even 32-bit float operations; without them
    // only the integer loop decides the node.
    private static readonly Lazy<byte[]> NumericalModule = new(() => Compile(true, false, preserveFloat: true, roundingModeRte: true));
    private static readonly Lazy<byte[]> IntegerModule = new(() => Compile(true, false));

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NodeBranchesRequireDescriptorAndAddressChecks(bool widePointer, bool halfDirections)
    {
        var spirv = Compile(widePointer, halfDirections);
        var inspector = new SpirvModuleInspector(spirv);
        var descriptorCheck = Assert.Single(inspector.Names, pair => pair.Value == "rayDescriptorTypeValid").Key;
        var addressCheck = Assert.Single(inspector.Names, pair => pair.Value == "rayNodeAddressValid").Key;
        var words = new uint[spirv.Length / sizeof(uint)];
        Buffer.BlockCopy(spirv, 0, words, 0, spirv.Length);
        var conjunctions = new Dictionary<uint, (uint Left, uint Right)>();
        var disjunctions = new Dictionary<uint, (uint Left, uint Right)>();
        var conditions = new List<uint>();
        for (var offset = 5; offset < words.Length;)
        {
            var count = checked((int)(words[offset] >> 16));
            Assert.True(count > 0);
            var opcode = (SpirvOp)(words[offset] & 0xFFFF);
            if (opcode == SpirvOp.LogicalAnd)
                conjunctions.Add(words[offset + 2], (words[offset + 3], words[offset + 4]));
            if (opcode == SpirvOp.LogicalOr)
                disjunctions.Add(words[offset + 2], (words[offset + 3], words[offset + 4]));
            if (opcode == SpirvOp.BranchConditional)
                conditions.Add(words[offset + 1]);
            offset += count;
        }

        bool Requires(uint condition, uint check) => condition == check ||
            conjunctions.TryGetValue(condition, out var inputs) &&
            (Requires(inputs.Left, check) || Requires(inputs.Right, check));

        // The triangle and both box formats must reject invalid addresses before loading.
        bool Checked(uint condition) => Requires(condition, descriptorCheck) && Requires(condition, addressCheck);
        Assert.Single(conditions, Checked);
        var boxes = Assert.Single(conditions, condition => disjunctions.TryGetValue(condition, out var formats) &&
            Checked(formats.Left) && Checked(formats.Right));
        Assert.NotEqual(disjunctions[boxes].Left, disjunctions[boxes].Right);
        ValidateWithInstalledSdk(spirv);
    }

    // Four 16-byte loads for triangles, four shared between box formats and three extra for float32 boxes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NodeTestsReadTheirNodeSixteenBytesAtATime(bool widePointer)
    {
        var spirv = Compile(widePointer, false, preserveFloat: true, roundingModeRte: true);
        var words = new uint[spirv.Length / sizeof(uint)];
        Buffer.BlockCopy(spirv, 0, words, 0, spirv.Length);
        var alignedLoads = new Dictionary<uint, int>();
        for (var offset = 5; offset < words.Length; offset += checked((int)(words[offset] >> 16)))
        {
            // OpLoad result type, result, pointer, Aligned (2), alignment.
            if ((SpirvOp)(words[offset] & 0xFFFF) == SpirvOp.Load && words[offset] >> 16 == 6 && words[offset + 4] == 2)
                alignedLoads[words[offset + 5]] = alignedLoads.GetValueOrDefault(words[offset + 5]) + 1;
        }

        Assert.Equal(11, alignedLoads.GetValueOrDefault(16u));
        Assert.Equal(0, alignedLoads.GetValueOrDefault(4u));
        ValidateWithInstalledSdk(spirv);
    }

    [Fact]
    public void RepeatedIntersectionsKeepOneSharedBody() =>
        Assert.Contains(2u, RuntimeBufferFormatTests.FunctionControls(Compile(true, false, repeated: true)));

    private static byte[] Compile(bool widePointer, bool halfDirections, bool preserveFloat = false, bool roundingModeRte = false,
        bool repeated = false)
    {
        const ulong address = 0x1_0000_0000;
        var memory = new FakeCpuMemory(address, 0x2000);
        var context = new CpuContext(memory, Generation.Gen5);
        uint[] ray = [widePointer ? 0xF19C9F01u : 0xF1989F01u, halfDirections ? 0x40010C00u : 0x00010C00u];
        Gen5ShaderAtomicDecodeTests.WriteProgram(memory, address, repeated ? [.. ray, .. ray, .. ray] : ray);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(context, address, out var program, out var error), error);
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, userDataCount: 16);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            ShaderSignedZeroInfNanPreserveFloat32Supported = preserveFloat,
            ShaderRoundingModeRteFloat32Supported = roundingModeRte,
        };
        Assert.True(request.Resources.Info.UsesDeviceAddresses);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request,
            out var shader, out error), error);

        return shader.Spirv;
    }

    // The native planes take both float controls, and their module then declares round-to-nearest-even 32-bit float
    // operations; with either one missing the module declares no rounding mode and uses only the integer loop.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void NativeBoxPlanesNeedAndDeclareRoundToNearestEven(bool preserveFloat, bool roundingModeRte)
    {
        var spirv = Compile(true, false, preserveFloat, roundingModeRte);
        var native = preserveFloat && roundingModeRte;
        var inspector = new SpirvModuleInspector(spirv);
        Assert.Equal(native, inspector.Names.ContainsValue("rayBoxOpen"));
        Assert.Equal(native, inspector.Capabilities.Contains((uint)SpirvCapability.RoundingModeRte));
        var words = new uint[spirv.Length / sizeof(uint)];
        Buffer.BlockCopy(spirv, 0, words, 0, spirv.Length);
        var roundingModes = new List<uint>();
        for (var offset = 5; offset < words.Length; offset += checked((int)(words[offset] >> 16)))
        {
            if ((SpirvOp)(words[offset] & 0xFFFF) == SpirvOp.ExecutionMode &&
                words[offset + 2] == (uint)SpirvExecutionMode.RoundingModeRte)
                roundingModes.Add(words[offset + 3]);
        }
        Assert.Equal(native ? [32u] : [], roundingModes);
        ValidateWithInstalledSdk(spirv);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 0)]
    public void FanTypesReturnHitDistanceAndAdjustedId(uint type, int dominantAxis)
    {
        var evaluator = Triangle(type, dominantAxis, 2f);
        Assert.Equal(1u, evaluator.Read("rayTriangleOutput3"));
        Assert.Equal(100u + type, evaluator.Read("rayTriangleOutput2"));
        Assert.Equal(2f, evaluator.ReadFloat("rayTriangleOutput0") / evaluator.ReadFloat("rayTriangleOutput1"));
    }

    [Theory]
    [InlineData(-2f)]
    [InlineData(float.NaN)]
    public void TriangleRejectsBehindRayAndNan(float depth)
    {
        var evaluator = Triangle(0, 2, depth);
        Assert.Equal(0u, evaluator.Read("rayTriangleOutput3"));
        Assert.Equal(float.PositiveInfinity, evaluator.ReadFloat("rayTriangleOutput0"));
        Assert.Equal(1f, evaluator.ReadFloat("rayTriangleOutput1"));
    }

    [Fact]
    public void TriangleRejectsZeroDirection()
    {
        var evaluator = Triangle(0, 2, 2f);
        evaluator.SetFloat("rayDirection2", 0f);
        Assert.Equal(0u, evaluator.Read("rayTriangleOutput3"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TriangleAcceptsEitherWinding(bool reversed)
    {
        var evaluator = Triangle(0, 2, 2f);
        if (reversed)
        {
            evaluator.SetFloat("rayTriangleVertex0Axis0", 1f);
            evaluator.SetFloat("rayTriangleVertex1Axis0", -1f);
        }
        Assert.Equal(1u, evaluator.Read("rayTriangleOutput3"));
        Assert.Equal(2f, evaluator.ReadFloat("rayTriangleOutput0") / evaluator.ReadFloat("rayTriangleOutput1"));
    }

    [Fact]
    public void SharedFanEdgeBelongsToExactlyOneTriangle()
    {
        var evaluator = Triangle(0, 2, 2f);
        float[][] vertices = [[-1f, -1f, 2f], [1f, -1f, 2f], [-1f, 1f, 2f], [1f, 1f, 2f]];
        for (var vertex = 0; vertex < 4; vertex++)
            for (var axis = 0; axis < 3; axis++)
                evaluator.SetFloat($"rayTriangleVertex{vertex}Axis{axis}", vertices[vertex][axis]);
        var firstHit = evaluator.Read("rayTriangleOutput3");
        evaluator.Set("rayTriangleType", 1);
        Assert.Equal(1u, firstHit + evaluator.Read("rayTriangleOutput3"));
    }

    [Fact]
    public void CollapsedTriangleMisses()
    {
        var evaluator = Triangle(0, 2, 2f);
        evaluator.SetFloat("rayTriangleVertex2Axis0", 1f);
        evaluator.SetFloat("rayTriangleVertex2Axis1", -1f);
        Assert.Equal(0u, evaluator.Read("rayTriangleOutput3"));
    }

    [Fact]
    public void BarycentricModeReturnsUnnormalizedWeights()
    {
        var evaluator = Triangle(0, 2, 2f);
        evaluator.Set("rayTriangleBarycentrics", 1);
        evaluator.Set("rayTriangleId", 1 | (2 << 2));
        var denominator = evaluator.ReadFloat("rayTriangleOutput1");
        Assert.Equal(0.25f, evaluator.ReadFloat("rayTriangleOutput2") / denominator);
        Assert.Equal(0.5f, evaluator.ReadFloat("rayTriangleOutput3") / denominator);
    }

    private static RayExpressionEvaluator Triangle(uint type, int axis, float depth)
    {
        var evaluator = new RayExpressionEvaluator(NumericalModule.Value);
        evaluator.Set("rayTriangleType", type);
        evaluator.Set("rayTriangleBarycentrics", 0);
        evaluator.Set("rayTriangleId", 100);
        int[][] triangles = [[0, 1, 2], [1, 3, 2], [2, 3, 4], [2, 4, 0]];
        float[][] positions = [[-1f, -1f, depth], [1f, -1f, depth], [0f, 1f, depth]];
        for (var component = 0; component < 3; component++)
        {
            evaluator.SetFloat($"rayOrigin{component}", 0f);
            evaluator.SetFloat($"rayDirection{component}", component == axis ? 1f : 0f);
            for (var vertex = 0; vertex < 5; vertex++)
                evaluator.SetFloat($"rayTriangleVertex{vertex}Axis{component}", 100f);
        }
        for (var component = 0; component < 3; component++)
        {
            for (var vertex = 0; vertex < 3; vertex++)
                evaluator.SetFloat($"rayTriangleVertex{triangles[type][vertex]}Axis{(component + axis + 1) % 3}", positions[vertex][component]);
        }
        return evaluator;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BoxExtentIsExclusiveAndSortingKeepsEqualDepths(bool half)
    {
        var evaluator = Boxes(half);
        evaluator.SetFloat("rayExtent", 1f);
        Assert.Equal(uint.MaxValue, evaluator.Read("rayBoxOutput0"));
        evaluator.SetFloat("rayExtent", 2f);
        for (var child = 0; child < 4; child++)
            Assert.Equal((uint)child + 8, evaluator.Read($"rayBoxOutput{child}"));
    }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, true)]
    public void BoxGrowthAddsOneUlpWithoutGrowingExtent(uint growth, bool hit)
    {
        var evaluator = Boxes(false);
        evaluator.Set("rayBoxGrow", growth);
        evaluator.SetFloat("rayExtent", 4f);
        evaluator.SetFloat("rayBox32Child0Min0", MathF.BitIncrement(1.5f));
        evaluator.SetFloat("rayBox32Child0Max1", 1.5f);
        evaluator.Set("rayBoxSort", 0);
        Assert.Equal(hit ? 8u : uint.MaxValue, evaluator.Read("rayBoxOutput0"));
        evaluator.SetFloat("rayExtent", MathF.BitIncrement(1.5f));
        Assert.Equal(uint.MaxValue, evaluator.Read("rayBoxOutput0"));
    }

    [Fact]
    public void BoxSortingUsesEntryDistanceAndCanBeDisabled()
    {
        var evaluator = Boxes(false);
        evaluator.SetFloat("rayExtent", 10f);
        float[] entries = [4f, 2f, 3f, 1f];
        for (var child = 0; child < 4; child++)
            for (var axis = 0; axis < 3; axis++)
            {
                evaluator.SetFloat($"rayBox32Child{child}Min{axis}", entries[child]);
                evaluator.SetFloat($"rayBox32Child{child}Max{axis}", entries[child] + 1f);
            }
        Assert.Equal(new uint[] { 11, 9, 10, 8 }, Enumerable.Range(0, 4).Select(child => evaluator.Read($"rayBoxOutput{child}")));
        evaluator.Set("rayBoxSort", 0);
        Assert.Equal(new uint[] { 8, 9, 10, 11 }, Enumerable.Range(0, 4).Select(child => evaluator.Read($"rayBoxOutput{child}")));
    }

    [Fact]
    public void RoundedEntriesRecoverTiesAndTheExclusiveExtentAtAPowerOfTwo()
    {
        var evaluator = Boxes(false);
        // Both 1 - 2^-25 and (1 + 2^-23) * (1 - 2^-23) round to 1, but truncate to its predecessor.
        evaluator.SetFloat("rayOrigin0", MathF.ScaleB(1f, -25));
        evaluator.SetFloat("rayOrigin1", 1f);
        evaluator.SetFloat("rayInverseDirection2", 1f - MathF.ScaleB(1f, -23));
        for (var child = 0; child < 4; child++)
            for (var axis = 0; axis < 3; axis++)
            {
                evaluator.SetFloat($"rayBox32Child{child}Min{axis}", -3f);
                evaluator.SetFloat($"rayBox32Child{child}Max{axis}", 4f);
            }

        evaluator.SetFloat("rayBox32Child0Min1", 2f);
        evaluator.SetFloat("rayBox32Child1Min0", 1f);
        evaluator.SetFloat("rayBox32Child2Min2", MathF.BitIncrement(1f));
        evaluator.SetFloat("rayBox32Child3Min1", 2f);
        uint[] Children() => [.. Enumerable.Range(0, 4).Select(child => evaluator.Read($"rayBoxOutput{child}"))];
        evaluator.SetFloat("rayExtent", 2f);
        Assert.Equal(0u, evaluator.Read("rayBoxOpen"));
        Assert.Equal(new uint[] { 9, 10, 8, 11 }, Children());
        evaluator.SetFloat("rayExtent", 1f);
        Assert.Equal(0u, evaluator.Read("rayBoxOpen"));
        Assert.Equal(new uint[] { 9, 10, uint.MaxValue, uint.MaxValue }, Children());
    }

    [Fact]
    public void OverflowingFiniteEntryStillHitsAtInfiniteExtent()
    {
        var evaluator = Boxes(false);
        evaluator.SetFloat("rayExtent", float.PositiveInfinity);
        evaluator.SetFloat("rayInverseDirection0", 2f);
        evaluator.SetFloat("rayBox32Child0Min0", float.MaxValue);
        evaluator.SetFloat("rayBox32Child0Max0", float.MaxValue);
        evaluator.SetFloat("rayBox32Child0Max1", float.PositiveInfinity);
        evaluator.SetFloat("rayBox32Child0Max2", float.PositiveInfinity);
        Assert.Equal(1u, evaluator.Read("rayBoxOpen"));
        Assert.Equal(0x7F7F_FFFFu, evaluator.Read("rayBoxKey0"));
    }

    [Theory]
    [InlineData(-2f, -1f, false)]
    [InlineData(float.NaN, 2f, true)]
    [InlineData(1f, float.NaN, true)]
    public void BoxSlabsSkipIndividualNanPlanes(float minimum, float maximum, bool hit)
    {
        var evaluator = Boxes(false);
        evaluator.SetFloat("rayExtent", 10f);
        evaluator.Set("rayBoxSort", 0);
        evaluator.SetFloat("rayBox32Child0Min0", minimum);
        evaluator.SetFloat("rayBox32Child0Max0", maximum);
        Assert.Equal(hit ? 8u : uint.MaxValue, evaluator.Read("rayBoxOutput0"));
    }

    // Inverted infinite bounds miss with or without an invalid pointer. A subnormal inverse needs exact planes.
    [Theory]
    [InlineData(false, 1f, false)]
    [InlineData(false, -0.37f, false)]
    [InlineData(false, 3.5e-12f, false)]
    [InlineData(true, 1f, false)]
    [InlineData(true, -0.37f, false)]
    [InlineData(false, float.PositiveInfinity, false)]
    [InlineData(false, float.Epsilon, true)]
    public void InvertedInfiniteChildKeepsNativePlanesAndMisses(bool half, float inverse, bool exact)
    {
        var evaluator = Boxes(half);
        var label = half ? "rayBox16" : "rayBox32";
        evaluator.SetFloat("rayExtent", 100f);
        evaluator.Set("rayBoxSort", 0);
        for (var axis = 0; axis < 3; axis++)
        {
            evaluator.SetFloat($"rayOrigin{axis}", inverse < 0 ? 3f : 0.25f);
            evaluator.SetFloat($"rayInverseDirection{axis}", axis == 1 || float.IsFinite(inverse) ? inverse : 1f);
            // Give the real hits one winning axis. Ties between axes require the integer loop.
            if (axis != 0)
                for (var child = 0; child < 3; child++)
                {
                    evaluator.SetFloat($"{label}Child{child}Min{axis}", -1f);
                    evaluator.SetFloat($"{label}Child{child}Max{axis}", 5f);
                }
            evaluator.SetFloat($"{label}Child3Min{axis}", float.PositiveInfinity);
            evaluator.SetFloat($"{label}Child3Max{axis}", float.NegativeInfinity);
        }
        Assert.Equal(uint.MaxValue, evaluator.Read("rayBoxOutput3"));
        evaluator.Set("rayBoxChild3", uint.MaxValue);
        Assert.Equal(exact ? 1u : 0u, evaluator.Read("rayBoxOpen"));
        Assert.Equal(uint.MaxValue, evaluator.Read("rayBoxOutput3"));
        if (inverse != float.Epsilon)
            for (var child = 0; child < 3; child++)
                Assert.Equal((uint)child + 8, evaluator.Read($"rayBoxOutput{child}"));
    }

    // A child decides by its planes' IEEE values, also on a device that flushes subnormal operands of float comparisons:
    // an entry of 2^-148 after an exit of 2^-149 misses, and an exit of 2^-148 after an entry of 2^-149 hits.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SubnormalPlanesDecideTheChildByTheirValues(bool integerPlanes, bool flushSubnormals)
    {
        var evaluator = Boxes(false, flushSubnormals, integerPlanes);
        evaluator.Set("rayBoxSort", 0);
        evaluator.SetFloat("rayExtent", 2f);
        evaluator.SetFloat("rayBox32Child0Min0", 2 * float.Epsilon);
        evaluator.SetFloat("rayBox32Child0Max0", 1f);
        evaluator.SetFloat("rayBox32Child0Min1", 0f);
        evaluator.SetFloat("rayBox32Child0Max1", float.Epsilon);
        evaluator.SetFloat("rayBox32Child0Min2", 0f);
        evaluator.SetFloat("rayBox32Child0Max2", 1f);
        Assert.Equal(uint.MaxValue, evaluator.Read("rayBoxOutput0"));
        evaluator.SetFloat("rayBox32Child0Min0", float.Epsilon);
        evaluator.SetFloat("rayBox32Child0Max1", 2 * float.Epsilon);
        Assert.Equal(8u, evaluator.Read("rayBoxOutput0"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BoxPlaneDistancesMatchTruncationAcrossFiniteBinary32Inputs(bool integerPlanes)
    {
        // Integer units of 2^-149 give an independent exact arithmetic reference.
        static BigInteger Units(float x)
        {
            uint word = BitConverter.SingleToUInt32Bits(MathF.Abs(x));
            int exponent = (int)(word >> 23);
            var significand = (word & 0x7fffff) | (exponent == 0 ? 0u : 0x800000u);
            var units = new BigInteger(significand) << Math.Max(0, exponent - 1);
            return x < 0 ? -units : units;
        }
        static float TruncateMagnitude(BigInteger magnitude)
        {
            int shift = Math.Max(0, (int)magnitude.GetBitLength() - 24);
            return (float)Math.Min(float.MaxValue, Math.ScaleB((double)(magnitude >> shift), shift - 149));
        }

        var evaluator = Boxes(false, integerPlanes: integerPlanes);
        evaluator.Set("rayBoxSort", 0);
        evaluator.SetFloat("rayExtent", float.PositiveInfinity);
        void Check(float bound, float origin, float reciprocalMagnitude)
        {
            var distance = TruncateMagnitude(BigInteger.Abs(Units(bound) - Units(origin)));
            var expected = TruncateMagnitude((Units(distance) * Units(reciprocalMagnitude)) >> 149);
            evaluator.SetFloat("rayOrigin0", origin);
            evaluator.SetFloat("rayInverseDirection0", bound < origin ? -reciprocalMagnitude : reciprocalMagnitude);
            evaluator.SetFloat("rayBox32Child0Min0", bound);
            evaluator.SetFloat("rayBox32Child0Max0", bound);
            foreach (int axis in new[] { 1, 2 })
            {
                evaluator.SetFloat($"rayBox32Child0Min{axis}", expected);
                evaluator.SetFloat($"rayBox32Child0Max{axis}", expected);
            }
            Assert.Equal(8u, evaluator.Read("rayBoxOutput0"));
            // The next plane is one representable step away. It must now miss.
            evaluator.SetFloat("rayBox32Child0Min1", MathF.BitIncrement(expected));
            evaluator.SetFloat("rayBox32Child0Max1", MathF.BitIncrement(expected));
            Assert.Equal(uint.MaxValue, evaluator.Read("rayBoxOutput0"));
        }
        Check(float.Epsilon, 0, 1);
        Check(float.MaxValue, -float.MaxValue, 0.5f);
        Check(MathF.BitIncrement(1), 1, float.Epsilon);
        Check(0, -0f, float.MaxValue);
        var random = new System.Random(650);
        float Magnitude() => BitConverter.UInt32BitsToSingle((uint)random.Next(0x7f800000));
        for (var i = 0; i < 256; i++)
            Check(i % 2 == 0 ? -Magnitude() : Magnitude(), Magnitude(), Magnitude());
    }

    // Isolate one plane as the only possible positive entry. Check the actual sort key, including exact
    // fallback, for every class of operand, cancellation, overflow, half-way products and exponent boundaries.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundedBoxKeysMatchExactTruncation(bool flushSubnormals)
    {
        var rounded = Boxes(false, flushSubnormals);
        var exact = Boxes(false, integerPlanes: true);
        var random = new System.Random(1030);
        var native = 0;
        foreach (var evaluator in new[] { rounded, exact })
        {
            evaluator.SetFloat("rayExtent", float.PositiveInfinity);
            for (var child = 1; child < 4; child++)
                evaluator.Set($"rayBoxChild{child}", uint.MaxValue);
            for (var axis = 1; axis < 3; axis++)
            {
                evaluator.SetFloat($"rayOrigin{axis}", 1f);
                evaluator.SetFloat($"rayBox32Child0Min{axis}", float.NegativeInfinity);
                evaluator.SetFloat($"rayBox32Child0Max{axis}", float.PositiveInfinity);
            }
        }

        void Check(float bound, float origin, float inverse)
        {
            foreach (var evaluator in new[] { rounded, exact })
            {
                evaluator.SetFloat("rayBox32Child0Min0", bound);
                evaluator.SetFloat("rayBox32Child0Max0", bound);
                evaluator.SetFloat("rayOrigin0", origin);
                evaluator.SetFloat("rayInverseDirection0", inverse);
            }

            var actual = rounded.Read("rayBoxKey0");
            var expected = exact.Read("rayBoxKey0");
            Assert.True(actual == expected,
                $"bound=0x{Word(bound):X8} origin=0x{Word(origin):X8} inverse=0x{Word(inverse):X8}: 0x{actual:X8}, exact 0x{expected:X8}");
            if (rounded.Read("rayBoxOpen") == 0 && actual is > 0 and < 0x7F80_0000)
                native++;
        }

        static uint Word(float value) => BitConverter.SingleToUInt32Bits(value);
        static float Float(uint word) => BitConverter.UInt32BitsToSingle(word);
        float Any() => Float((uint)random.NextInt64(1L << 32));
        float Exponent(int exponent) => Float(((uint)random.Next(2) << 31) | ((uint)exponent << 23) | (uint)random.Next(0x800000));
        float Near(float value, int units) => Float((uint)((int)Word(value) + units));
        float Largest(int exponent) => Float(((uint)random.Next(2) << 31) | ((uint)exponent << 23) | (0x7fffffu - (uint)random.Next(4)));

        for (var i = 0; i < 2000; i++)
            Check(Any(), Any(), Any());
        int[] limits = [0, 1, 2, 23, 24, 25, 26, 102, 126, 127, 128, 152, 251, 252, 253, 254, 255];
        foreach (var bound in limits)
            foreach (var origin in limits)
                for (var i = 0; i < 4; i++)
                    Check(Exponent(bound), Exponent(origin), Exponent(random.Next(0, 256)));
        float[] specials = [0f, -0f, float.Epsilon, -float.Epsilon, float.MaxValue, -float.MaxValue, float.PositiveInfinity,
            float.NegativeInfinity, float.NaN, 1f, -1f, MathF.ScaleB(1f, -102), MathF.ScaleB(1f, 126), MathF.ScaleB(1f, -126)];
        foreach (var bound in specials)
            foreach (var origin in specials)
                foreach (var inverse in specials)
                    Check(bound, origin, inverse);
        for (var i = 0; i < 500; i++)
        {
            var bound = Exponent(random.Next(25, 253));
            // Cancellation, then a difference near half a unit of the bound.
            Check(bound, Near(bound, random.Next(-3, 4)), Exponent(random.Next(1, 255)));
            var half = MathF.CopySign(MathF.ScaleB(1f, MathF.ILogB(bound) - 24), random.Next(2) == 0 ? bound : -bound);
            Check(bound, Near(half, random.Next(-2, 3)), Exponent(random.Next(1, 255)));
            // Cancellation of a small bound, where the product falls below the range.
            var small = Exponent(random.Next(47, 88));
            Check(small, Near(small, random.Next(-3, 4)), Exponent(random.Next(60, 108)));
            // A difference and an inverse direction whose biased exponents sum near 174, where the product leaves the range.
            var exponent = random.Next(25, 200);
            Check(Exponent(exponent), 0f, Exponent(Math.Clamp(174 - exponent + random.Next(-3, 4), 1, 254)));
            // Ties: 1.5, 1.25 and 0.75 leave one or two bits below the unit; a reciprocal just below one leaves about half.
            float[] factors = [1.5f, 1.25f, 0.75f, 3f, 1f - MathF.ScaleB(1f, -24), 1f + MathF.ScaleB(1f, -23)];
            Check(bound, 0f, MathF.ScaleB(factors[random.Next(factors.Length)] * (random.Next(2) == 0 ? 1 : -1), random.Next(-60, 61)));
            // A difference or an inverse direction near the split's limit, and biased exponents that sum near 380.
            var large = random.Next(236, 253);
            Check(Largest(large), 0f, Largest(random.Next(100, 150)));
            Check(Exponent(random.Next(100, 150)), 0f, Largest(random.Next(236, 255)));
            Check(Largest(large), 0f, Largest(Math.Clamp(380 - large + random.Next(-3, 3), 1, 254)));
        }
        // Positive, normal products in the supported range must exercise the reconstruction itself.
        for (var i = 0; i < 1000; i++)
            Check(MathF.Abs(Exponent(random.Next(102, 153))), -MathF.Abs(Exponent(random.Next(102, 153))),
                MathF.Abs(Exponent(random.Next(102, 153))));
        Assert.True(native >= 1000);
    }

    private static RayExpressionEvaluator Boxes(bool half, bool flushSubnormals = false, bool integerPlanes = false)
    {
        var evaluator = new RayExpressionEvaluator((integerPlanes ? IntegerModule : NumericalModule).Value, flushSubnormals);
        var label = half ? "rayBox16" : "rayBox32";
        evaluator.Set("rayBoxWide", half ? 0u : 1u);
        evaluator.Set("rayBoxGrow", 0);
        evaluator.Set("rayBoxSort", 1);
        for (var axis = 0; axis < 3; axis++)
        {
            evaluator.SetFloat($"rayOrigin{axis}", 0f);
            evaluator.SetFloat($"rayInverseDirection{axis}", 1f);
            for (var child = 0; child < 4; child++)
            {
                evaluator.Set($"rayBoxChild{child}", (uint)child + 8);
                evaluator.SetFloat($"{label}Child{child}Min{axis}", 1f);
                evaluator.SetFloat($"{label}Child{child}Max{axis}", 2f);
            }
        }
        return evaluator;
    }

    private static void ValidateWithInstalledSdk(byte[] spirv)
    {
        var sdk = Environment.GetEnvironmentVariable("VULKAN_SDK");
        if (sdk is null) return;
        var validator = Path.Combine(sdk, OperatingSystem.IsWindows() ? "Bin/spirv-val.exe" : "bin/spirv-val");
        if (!File.Exists(validator)) return;
        var path = Path.Combine(Path.GetTempPath(), $"sharpemu-ray-{Guid.NewGuid():N}.spv");
        try
        {
            File.WriteAllBytes(path, spirv);
            using var process = Process.Start(new ProcessStartInfo(validator)
            {
                ArgumentList = { "--target-env", "vulkan1.2", path },
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            })!;
            var output = process.StandardError.ReadToEnd() + process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, output);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
