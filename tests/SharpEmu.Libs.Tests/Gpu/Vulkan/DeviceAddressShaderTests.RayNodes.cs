// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed partial class DeviceAddressShaderTests
{
    private uint[] IntersectNode(uint[] words, uint kind, bool wide, float[] origin, float[] direction,
        float extent = 100f, bool sort = true, int leafPairs = 0)
    {
        var ops = new List<Gen5ShaderInstruction>();
        uint Pc() => (uint)ops.Count * 8;
        ops.Add(MoveVector(Pc(), OffsetRegister, 0));
        ops.Add(GlobalMemory(Pc(), "GlobalLoadDword", AddressLow, OffsetRegister, 24, 24));
        ops.Add(MoveVector(Pc(), 0, (uint)(GuestBase >> 3) | kind));
        if (wide) ops.Add(MoveVector(Pc(), 1, 0));
        uint vgpr = wide ? 2u : 1u;
        float[] ray = [extent, .. origin, .. direction, .. direction.Select(d => 1f / d)];
        foreach (var value in ray)
            ops.Add(MoveVector(Pc(), vgpr++, BitConverter.SingleToUInt32Bits(value)));
        ops.Add(MoveScalar(Pc(), 8, 0));
        ops.Add(MoveScalar(Pc(), 9, sort ? 1u << 31 : 0));
        ops.Add(MoveScalar(Pc(), 10, uint.MaxValue));
        ops.Add(MoveScalar(Pc(), 11, 0x810003ff));
        ops.Add(RayIntersect(Pc(), wide));
        if (leafPairs > 0)
            AppendLeafWalk(ops, leafPairs);
        ops.Add(MoveVector(Pc(), 20, 0));
        ops.Add(BufferAccess(Pc(), "BufferStoreDwordx4", ResultRegister, 0, 4, vectorData: 12, offsetEnabled: true, vectorAddress: 20));
        ops.Add(EndProgram(Pc()));

        var run = new Run(fixture.Vulkan!, Program([.. ops]), preserveFloat: true);
        run.MapPage(GuestBase, MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
        run.Dispatch(GuestBase);
        var result = run.ResultWords()[..4];
        run.Finish(output, nameof(IntersectNode));
        return result;
    }

    // Follow the first returned child. Each leaf pair ends with a signed-last flag.
    // Stop at the fixture descriptor end as well, so a regression reports its visits safely.
    private static void AppendLeafWalk(List<Gen5ShaderInstruction> ops, int pairs)
    {
        uint Pc() => (uint)ops.Count * 8;
        short Offset(uint branch, uint target) => checked((short)(((int)target - (int)branch - 4) / 4));
        ops.Add(MoveScalar(Pc(), 18, 0));
        ops.Add(ReadFirstLane(Pc(), 16, 12));
        ops.Add(Sopc(Pc(), "SCmpEqU32", Gen5Operand.Scalar(16), Operand(uint.MaxValue)));
        var miss = Pc();
        ops.Add(Branch(Pc(), "SCbranchScc1", 0));
        ops.Add(Sop2(Pc(), "SAndB32", 16, Gen5Operand.Scalar(16), Operand(~7u)));
        var loop = Pc();
        ops.Add(MoveVectorFromScalar(Pc(), 20, 16));
        ops.Add(GlobalMemory(Pc(), "GlobalLoadDword", AddressLow, 20, 21, 21, offset: 4));
        ops.Add(ReadFirstLane(Pc(), 17, 21));
        ops.Add(Sop2(Pc(), "SAddU32", 18, Gen5Operand.Scalar(18), Operand(1)));
        ops.Add(Sopc(Pc(), "SCmpLtI32", Gen5Operand.Scalar(17), Operand(0)));
        var last = Pc();
        ops.Add(Branch(Pc(), "SCbranchScc1", 0));
        ops.Add(Sop2(Pc(), "SAddU32", 16, Gen5Operand.Scalar(16), Operand(8)));
        ops.Add(Sopc(Pc(), "SCmpLtU32", Gen5Operand.Scalar(18), Operand((uint)pairs)));
        ops.Add(Branch(Pc(), "SCbranchScc1", Offset(Pc(), loop)));
        foreach (var branch in new[] { miss, last })
            ops[(int)(branch / 8)] = Branch(branch, "SCbranchScc1", Offset(branch, Pc()));
        ops.Add(MoveVectorFromScalar(Pc(), 13, 18));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PointSlabRoundingControlsEntryToAnUnterminatedLeaf(bool wide)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        const uint none = uint.MaxValue;
        float[] point = [-1f / (1 << 26), 0, 0, -1f / (1 << 26), 0, 0];
        var words = BoxWords([128, none, none, none], [point, point, point, point], false);
        Array.Resize(ref words, 36); // Two unsigned leaf pairs directly after the box.
        uint[] Walk() => IntersectNode(words, 5, wide, [-1,-1,-1], [1,1,1], extent: 2, leafPairs: 2);
        var miss = Walk();
        Assert.Equal(none, miss[0]);
        Assert.Equal(0u, miss[1]);

        words[4] = words[7] = 0; // Exactly on the ray. Both records must now be visited.
        var hit = Walk();
        Assert.Equal(128u, hit[0]);
        Assert.Equal(2u, hit[1]);
        words[33] = 0x80000000;
        Assert.Equal(1u, Walk()[1]);
    }

    [Fact]
    public void RoundedProductAndInvertedSlabsUseTheirPlaneDistances()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        const uint none = uint.MaxValue;
        float x = MathF.BitIncrement(1f);
        float[] point = [x,1,1,x,1,1];
        var words = BoxWords([8, none, none, none], [point,point,point,point], false);
        // The supplied reciprocal of x is 1 - 2^-23. The exact product is 1 - 2^-46.
        Assert.Equal(none, IntersectNode(words, 5, true, [0,0,0], [x,1,1])[0]);
        float[] inverted = [1,-1,-1,0,1,1];
        words = BoxWords([8, none, none, none], [inverted,inverted,inverted,inverted], false);
        Assert.Equal(8u, IntersectNode(words, 5, true, [-(1 << 25),0,0], [1,0,0], extent: 1e8f)[0]);
        Assert.Equal(none, IntersectNode(words, 5, true, [-2,0,0], [1,0,0])[0]);
    }

    [Theory]
    [InlineData(-1f, 0u, true)]
    [InlineData(1f, 0u, true)]
    [InlineData(1.5f, 0u, false)]
    [InlineData(1f, 0x80000000u, true)]
    public void ParallelRayTestsTheNearAndFarBoxFaces(float originY, uint directionBits, bool hit)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        const uint none = uint.MaxValue;
        float[] unit = [-1, -1, -1, 1, 1, 1];
        var words = BoxWords([8, none, none, none], [unit, unit, unit, unit], false);
        var directionY = BitConverter.UInt32BitsToSingle(directionBits);
        var result = IntersectNode(words, 5, true, [-5, originY, 0], [1, directionY, 0]);
        Assert.Equal(new uint[] { hit ? 8u : none, none, none, none }, result);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void BoxAtRayOriginSkipsNanPlanesButRequiresOneNumberOnEachSide(bool half, bool wide)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        const uint none = uint.MaxValue;
        float n = float.NaN;
        float[][] bounds = [[0,0,0,0,0,0], [n,0,0,0,0,0], [n,n,n,1,1,1], [-1,-1,-1,n,n,n]];
        var words = BoxWords([8, 16, 24, 32], bounds, half);
        Assert.Equal(new uint[] { 8, 16, none, none },
            IntersectNode(words, half ? 4u : 5u, wide, [0,0,0], [1,1,1], sort: false));
        // A zero direction on every axis makes both sides of the point all NaN.
        Assert.Equal(none, IntersectNode(words, half ? 4u : 5u, wide, [0,0,0], [0,0,0], sort: false)[0]);
    }

    // A builder's unused children carry inverted infinite bounds (minimum +inf, maximum -inf). They miss whatever their
    // pointer, beside a child the ray enters, on the native planes the node now keeps.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvertedInfiniteChildrenMiss(bool half)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        const uint none = uint.MaxValue;
        float inf = float.PositiveInfinity;
        float[] unit = [-1, -1, -1, 1, 1, 1];
        float[] empty = [inf, inf, inf, -inf, -inf, -inf];
        var words = BoxWords([8, 16, none, none], [unit, empty, empty, empty], half);
        Assert.Equal(new uint[] { 8, none, none, none },
            IntersectNode(words, half ? 4u : 5u, true, [-5, 0.25f, -0.5f], [1, 0.05f, -0.02f], sort: false));
        Assert.Equal(new uint[] { 8, none, none, none },
            IntersectNode(words, half ? 4u : 5u, true, [5, 0.25f, -0.5f], [-1, 0.05f, -0.02f], sort: true));
    }

    private static uint[] BoxWords(uint[] children, float[][] bounds, bool half)
    {
        var words = new uint[32];
        children.CopyTo(words, 0);
        for (var i = 0; i < 24; i++)
        {
            var value = bounds[i / 6][i % 6];
            if (half) words[4 + i / 2] |= (uint)BitConverter.HalfToUInt16Bits((Half)value) << (16 * (i % 2));
            else words[4 + i] = BitConverter.SingleToUInt32Bits(value);
        }
        return words;
    }

    // A triangle node with up to five vertices and the ID dword at byte 60.
    private static uint[] TriangleWords(float[][] vertices, uint id)
    {
        var words = new uint[16];
        for (var vertex = 0; vertex < vertices.Length; vertex++)
            for (var axis = 0; axis < 3; axis++)
                words[3 * vertex + axis] = BitConverter.SingleToUInt32Bits(vertices[vertex][axis]);
        words[15] = id;
        return words;
    }

    // The ID byte's I and J name where a builder stored the input triangle's second and third vertices (its first is at
    // the remaining one), and the unit returns those vertices' weights. It tests the stored vertices in their stored
    // order, so a rotation (the placements a builder makes) keeps the facing and every result, and a reflection reverses
    // the winding: the same distance and normalized weights, with the sign of every result flipped.
    [Theory]
    [InlineData(1u, 2u, false)]
    [InlineData(2u, 0u, false)]
    [InlineData(0u, 1u, false)]
    [InlineData(2u, 1u, true)]
    [InlineData(0u, 2u, true)]
    [InlineData(1u, 0u, true)]
    public void TriangleIdPlacementKeepsDistanceAndWeights(uint i, uint j, bool reflected)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        float[] a = [0, 2, 5], b = [2, -2, 5], c = [-2, -2, 5];
        float[] origin = [0.5f, -0.25f, 0];
        float[] direction = [0, 0, 1];
        var plain = IntersectNode(TriangleWords([a, b, c], 1 | 2 << 2), 0, true, origin, direction);
        Assert.Equal(5f, BitConverter.UInt32BitsToSingle(plain[0]) / BitConverter.UInt32BitsToSingle(plain[1]));

        var stored = new float[3][];
        stored[3 - i - j] = a;
        stored[i] = b;
        stored[j] = c;
        Assert.Equal(reflected ? plain.Select(word => word ^ 0x8000_0000u).ToArray() : plain,
            IntersectNode(TriangleWords(stored, i | j << 2), 0, true, origin, direction));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AbsentBoxChildSortsAfterPresentHits(bool half, bool wide)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        const uint none = uint.MaxValue;
        var words = BoxWords([none, 0x28, 0x18, 0x38],
            [[1,-1,-1,2,1,1], [7,-1,-1,8,1,1], [3,-1,-1,4,1,1], [5,3,-1,6,4,1]], half);
        Assert.Equal(new uint[] { 0x18, 0x28, none, none },
            IntersectNode(words, half ? 4u : 5u, wide, [0,0,0], [1,0,0]));
    }
}
