// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;

namespace SharpEmu.ShaderCompiler.Vulkan;

// Each instruction tests one node. The guest shader controls traversal.
public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        private const uint InvalidNode = 0xFFFF_FFFF;

        // Node pointer: the byte offset divided by eight above bits 2:0, which hold the type.
        private const uint LastTriangleNodeType = 3;
        private const uint NodeTypeBoxFloat16 = 4;
        private const uint NodeTypeBoxFloat32 = 5;

        // Triangle fans contain five float3 vertices and one ID/remapping word.
        private const uint TriangleIdDword = 15;
        private const int TriangleIdISourceShift = 0;
        private const int TriangleIdJSourceShift = 2;

        // Box nodes: four child pointers, then per child a float3 min/max pair (six floats)
        // or six packed halves (three dwords).
        private const uint BoxBoundsDword = 4;

        private uint[]? _rayResult;

        private void EmitRayIntersect(Gen5RayIntersectControl ray, bool bvh64)
        {
            _rayResult ??= DeclareRayResult();
            EmitExecConditional(() => EmitRayIntersectActive(ray, bvh64));
        }

        private uint[] DeclareRayResult()
        {
            var result = new uint[Gen5RayIntersectControl.ResultDwords];
            for (var component = 0; component < result.Length; component++)
            {
                result[component] = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, UInt(InvalidNode));
                _module.AddName(result[component], $"rayIntersectResult{component}");
                _interfaces.Add(result[component]);
            }

            return result;
        }

        // Every intersection of a program tests its node in one function that is not inlined, instead of repeating the
        // triangle and both box tests at each instruction: a ray-tracing program holds up to dozens of these instructions,
        // and inline they were most of its module and of the driver's compile time.
        private uint _rayIntersectFunction;
        private uint _rayIntersectResultType;
        private const int MaxInlinedRayIntersections = 2;
        private bool? _inlineRayIntersections;

        // The instruction's inputs: node pointer, BVH T#, extent, origin, direction and inverse direction.
        private void EmitRayIntersectActive(Gen5RayIntersectControl ray, bool bvh64)
        {
            var nodeLow = LoadV(ray.GetAddressRegister(0));
            var nodePointer = bvh64 ? Pair64(nodeLow, LoadV(ray.GetAddressRegister(1))) : Widen(nodeLow);
            uint[] words = [LoadS(ray.ScalarResource), LoadS(ray.ScalarResource + 1),
                LoadS(ray.ScalarResource + 2), LoadS(ray.ScalarResource + 3)];
            var extent = Bitcast(_floatType, LoadV(ray.GetAddressRegister(bvh64 ? 2 : 1)));
            var origin = new uint[3];
            for (var axis = 0; axis < 3; axis++)
                origin[axis] = Bitcast(_floatType, LoadV(ray.GetAddressRegister((bvh64 ? 3 : 2) + axis)));
            var direction = LoadRayVector(ray, bvh64, inverse: false);
            var inverseDirection = LoadRayVector(ray, bvh64, inverse: true);

            // A program with few intersections tests its nodes inline: the call costs more than the code it saves there.
            _inlineRayIntersections ??= _request.Program.Instructions.Count(static instruction =>
                instruction.Control is Gen5RayIntersectControl { Bvh8: false }) <= MaxInlinedRayIntersections;
            if (_inlineRayIntersections.Value)
            {
                var inlined = EmitRayIntersectBody(nodeLow, nodePointer, words, extent, origin, direction, inverseDirection);
                for (var component = 0u; component < Gen5RayIntersectControl.ResultDwords; component++)
                    StoreV(ray.VectorData + component, inlined[component]);
                return;
            }

            if (_rayIntersectFunction == 0)
            {
                _rayIntersectFunction = _module.AllocateId();
                _rayIntersectResultType = _module.TypeArrayDistinct(_uintType, Gen5RayIntersectControl.ResultDwords);
            }

            var result = _module.AddInstruction(SpirvOp.FunctionCall, _rayIntersectResultType,
                [_rayIntersectFunction, nodeLow, nodePointer, .. words, extent, .. origin, .. direction, .. inverseDirection]);
            var values = new uint[Gen5RayIntersectControl.ResultDwords];
            for (var component = 0; component < values.Length; component++)
                values[component] = _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, result, (uint)component);

            for (var component = 0u; component < Gen5RayIntersectControl.ResultDwords; component++)
                StoreV(ray.VectorData + component, values[component]);
        }

        // After every function that may call it.
        private void EmitRayIntersectFunction()
        {
            if (_rayIntersectFunction == 0)
            {
                return;
            }

            const uint dontInline = 2;
            var functionType = _module.TypeFunction(_rayIntersectResultType,
            [
                _uintType, _ulongType, _uintType, _uintType, _uintType, _uintType, _floatType,
                .. Enumerable.Repeat(_floatType, 9),
            ]);
            _module.BeginFunction(_rayIntersectResultType, functionType, dontInline, _rayIntersectFunction);
            _module.AddName(_rayIntersectFunction, "rayIntersect");
            var nodeLow = _module.AddFunctionParameter(_uintType);
            var nodePointer = _module.AddFunctionParameter(_ulongType);
            var words = new uint[4];
            for (var index = 0; index < words.Length; index++)
                words[index] = _module.AddFunctionParameter(_uintType);
            var extent = _module.AddFunctionParameter(_floatType);
            var origin = new uint[3];
            var direction = new uint[3];
            var inverseDirection = new uint[3];
            for (var axis = 0; axis < 3; axis++) origin[axis] = _module.AddFunctionParameter(_floatType);
            for (var axis = 0; axis < 3; axis++) direction[axis] = _module.AddFunctionParameter(_floatType);
            for (var axis = 0; axis < 3; axis++) inverseDirection[axis] = _module.AddFunctionParameter(_floatType);
            _module.AddLabel();
            InitializeDeviceAddressFallback();
            var values = EmitRayIntersectBody(nodeLow, nodePointer, words, extent, origin, direction, inverseDirection);
            _module.AddStatement(SpirvOp.ReturnValue,
                _module.AddInstruction(SpirvOp.CompositeConstruct, _rayIntersectResultType, values));
            _module.EndFunction();
        }

        // One node test on loaded inputs; the result dwords are returned, not written to registers.
        private uint[] EmitRayIntersectBody(uint nodeLow, uint nodePointer, uint[] words, uint extent,
            uint[] origin, uint[] direction, uint[] inverseDirection)
        {
            var result = _rayResult!;
            var nodeType = BitwiseAnd(nodeLow, UInt(7));
            var nodeIndex = ShiftRightLogical64(nodePointer, ULong(3));

            // The BVH T#: base_address[39:0] in 256-byte units, box_grow_value [62:55],
            // box_sort_en [63], size [105:64] (the last valid 64-byte node index),
            // triangle_return_mode [120].
            var word0 = words[0];
            var word1 = words[1];
            var word2 = words[2];
            var word3 = words[3];
            var baseUnits = Pair64(word0, BitwiseAnd(word1, UInt(0xFF)));
            var bvhBase = ShiftLeftLogical64(baseUnits, ULong(8));
            var lastNode = Pair64(word2, BitwiseAnd(word3, UInt(0x3FF)));
            var boxGrow = BitwiseAnd(ShiftRightLogical(word1, UInt(23)), UInt(0xFF));
            var boxSort = IsNotZero(BitwiseAnd(word1, UInt(0x8000_0000)));
            var barycentrics = IsNotZero(BitwiseAnd(word3, UInt(1u << 24)));
            var nodeAddress = IAdd64(bvhBase, ShiftLeftLogical64(And64(nodePointer, ULong(~7ul)), ULong(3)));

            var descriptorTypeValid = _module.AddInstruction(SpirvOp.IEqual, _boolType,
                ShiftRightLogical(word3, UInt(28)), UInt(8));
            _module.AddName(descriptorTypeValid, "rayDescriptorTypeValid");
            // Check the last byte before any node load, including the second box unit.
            var fullBox = _module.AddInstruction(SpirvOp.IEqual, _boolType, nodeType, UInt(NodeTypeBoxFloat32));
            var lastByte = IAdd64(nodeAddress,
                _module.AddInstruction(SpirvOp.Select, _ulongType, fullBox, ULong(127), ULong(63)));
            var addressValid = _module.AddInstruction(SpirvOp.ULessThan, _boolType, lastByte, ULong(1UL << 48));
            _module.AddName(addressValid, "rayNodeAddressValid");
            // A zero base is valid when the node pointer supplies the absolute address.
            var present = LogicalAnd(descriptorTypeValid, addressValid);
            var inRange = _module.AddInstruction(SpirvOp.ULessThanEqual, _boolType, nodeIndex, lastNode);
            // A float32 box node spans two 64-byte units.
            var wideInRange = _module.AddInstruction(SpirvOp.ULessThan, _boolType, nodeIndex, lastNode);
            var valid = LogicalAnd(present, inRange);
            var isTriangle = LogicalAnd(valid, _module.AddInstruction(SpirvOp.ULessThanEqual, _boolType, nodeType, UInt(LastTriangleNodeType)));
            var isBox16 = LogicalAnd(valid, _module.AddInstruction(SpirvOp.IEqual, _boolType, nodeType, UInt(NodeTypeBoxFloat16)));
            var isBox32 = LogicalAnd(LogicalAnd(present, wideInRange),
                _module.AddInstruction(SpirvOp.IEqual, _boolType, nodeType, UInt(NodeTypeBoxFloat32)));

            // User nodes and out-of-range nodes do not load node memory.
            foreach (var variable in result)
                Store(variable, UInt(InvalidNode));
            EmitConditional(isTriangle, () =>
            {
                Store(result[0], UInt(0x7F80_0000));
                Store(result[1], UInt(0x3F80_0000));
                Store(result[2], UInt(0));
                Store(result[3], UInt(0));
                var (pointer, mapped) = ResolveDeviceAddress(nodeAddress);
                EmitConditional(mapped, () =>
                {
                    var values = EmitRayTriangle(LoadRayNode(pointer, pointer, 16), nodeType, barycentrics, origin, direction);
                    for (var component = 0; component < values.Length; component++)
                        Store(result[component], values[component]);
                });
            });
            // Each box format reads only its own node bytes.
            void EmitBoxes(bool fp16)
            {
                var (first, mapped) = ResolveDeviceAddress(nodeAddress);
                var second = first;
                if (!fp16)
                {
                    // The second unit is on the first one's page unless the first ends that page: then it has its own entry.
                    if (_raySecondUnit == 0)
                    {
                        _raySecondUnit = _module.AddGlobalVariable(_module.TypePointer(SpirvStorageClass.Private, _ulongType),
                            SpirvStorageClass.Private, ULong(0));
                        _raySecondUnitMapped = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, UInt(0));
                        _module.AddName(_raySecondUnit, "raySecondUnit");
                        _module.AddName(_raySecondUnitMapped, "raySecondUnitMapped");
                        _interfaces.Add(_raySecondUnit);
                        _interfaces.Add(_raySecondUnitMapped);
                    }

                    Store(_raySecondUnit, IAdd64(first, ULong(64)));
                    Store(_raySecondUnitMapped, SelectU(mapped, UInt(1), UInt(0)));
                    var lastUnit = (uint)DeviceAddressPageSize - 64;
                    EmitConditional(Equal(BitwiseAnd(Narrow(nodeAddress), UInt(lastUnit)), lastUnit), () =>
                    {
                        var (pointer, secondMapped) = ResolveDeviceAddress(IAdd64(nodeAddress, ULong(64)));
                        Store(_raySecondUnit, pointer);
                        Store(_raySecondUnitMapped, SelectU(secondMapped, UInt(1), UInt(0)));
                    });
                    second = Load(_ulongType, _raySecondUnit);
                    mapped = LogicalAnd(mapped, IsNotZero(Load(_uintType, _raySecondUnitMapped)));
                }
                EmitConditional(mapped, () =>
                {
                    // A float32 node reads its child pointers and 24 bounds (dwords 0-27), a float16 node 16 dwords.
                    var children = EmitRayBoxes(LoadRayNode(first, second, fp16 ? 16u : 28u), fp16, boxGrow, boxSort, extent,
                        origin, inverseDirection);
                    for (var component = 0; component < children.Length; component++)
                        Store(result[component], children[component]);
                });
            }

            EmitConditional(isBox16, () => EmitBoxes(fp16: true));
            EmitConditional(isBox32, () => EmitBoxes(fp16: false));

            var values = new uint[Gen5RayIntersectControl.ResultDwords];
            for (var component = 0; component < values.Length; component++)
                values[component] = Load(_uintType, result[component]);
            return values;
        }

        // Direction and inverse direction follow the origin; A16 packs both as six halves
        // into three dwords.
        private uint[] LoadRayVector(Gen5RayIntersectControl ray, bool bvh64, bool inverse)
        {
            var first = bvh64 ? 6 : 5;
            var values = new uint[3];
            if (!ray.A16)
            {
                for (var axis = 0; axis < 3; axis++)
                    values[axis] = Bitcast(_floatType, LoadV(ray.GetAddressRegister(first + (inverse ? 3 : 0) + axis)));
                return values;
            }

            for (var axis = 0; axis < 3; axis++)
            {
                var half = (inverse ? 3 : 0) + axis;
                var word = LoadV(ray.GetAddressRegister(first + half / 2));
                var bits = half % 2 == 0 ? BitwiseAnd(word, UInt(0xFFFF)) : ShiftRightLogical(word, UInt(16));
                values[axis] = Bitcast(_floatType, EmitHalfToFloat(bits));
            }

            return values;
        }

        // A node's 64-byte units, each resolved once through the page table. A unit is 64-byte aligned and a page is
        // larger, so one resolution covers every dword of the unit; a float32 box node has a second unit, which can be
        // on the next page. The caller loads only when both are mapped.
        // Words, when given, holds the node's first dwords already read (LoadRayNode).
        private readonly record struct RayNode(uint First, uint Second, uint[]? Words = null);

        private uint LoadNodeDword(RayNode node, uint dword) =>
            node.Words is { } words && dword < words.Length
                ? words[dword]
                : _module.AddInstruction(SpirvOp.Load, _uintType,
                    DeviceWordPointer(IAdd64(dword < 16 ? node.First : node.Second, ULong(dword % 16 * 4ul))), 2u, 4u);

        // Reads the node's first dwords (a multiple of four) with one 16-byte load per four. A unit is 64-byte aligned in
        // guest memory, and a page entry is the device address of a page-aligned guest address in a buffer whose device
        // address is aligned to at least 16 bytes, so every load is aligned. The node test reads the same bytes as with one
        // load per dword, a quarter of the load instructions. A program whose loads must be coherent keeps the dword loads.
        private RayNode LoadRayNode(uint first, uint second, uint dwords)
        {
            if ((_glcLoad || _glcStore) && AcquireWaits.Count != 0)
                return new RayNode(first, second);

            if (_physicalUvec4Pointer == 0)
                _physicalUvec4Pointer = _module.TypePointer(SpirvStorageClass.PhysicalStorageBuffer, _uvec4Type);
            var words = new uint[dwords];
            for (var quad = 0u; quad < dwords / 4; quad++)
            {
                var unit = quad < 4 ? first : second;
                var pointer = _module.AddInstruction(SpirvOp.ConvertUToPtr, _physicalUvec4Pointer, IAdd64(unit, ULong(quad % 4 * 16ul)));
                var vector = _module.AddInstruction(SpirvOp.Load, _uvec4Type, pointer, 2u, 16u);
                for (var component = 0u; component < 4; component++)
                    words[quad * 4 + component] = _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, vector, component);
            }

            return new RayNode(first, second, words);
        }

        private uint _physicalUvec4Pointer;
        private uint _raySecondUnit;
        private uint _raySecondUnitMapped;

        private uint LoadNodeFloat(RayNode node, uint dword) =>
            Bitcast(_floatType, LoadNodeDword(node, dword));

        // Project onto the dominant ray axis. Shared edges use a top-left rule.
        private uint[] EmitRayTriangle(RayNode nodeAddress, uint nodeType, uint barycentrics,
            IReadOnlyList<uint> origin, IReadOnlyList<uint> direction)
        {
            _module.AddName(nodeType, "rayTriangleType");
            _module.AddName(barycentrics, "rayTriangleBarycentrics");
            for (var axis = 0; axis < 3; axis++)
            {
                _module.AddName(origin[axis], $"rayOrigin{axis}");
                _module.AddName(direction[axis], $"rayDirection{axis}");
            }
            uint IsType(uint type) => _module.AddInstruction(SpirvOp.IEqual, _boolType, nodeType, UInt(type));
            var second = IsType(1);
            var third = IsType(2);
            var fourth = IsType(3);
            var v1 = new uint[3];
            var v2 = new uint[3];
            var v3 = new uint[3];
            for (var axis = 0u; axis < 3; axis++)
            {
                var first = LoadNodeFloat(nodeAddress, axis);
                var vertex1 = LoadNodeFloat(nodeAddress, 3 + axis);
                var vertex2 = LoadNodeFloat(nodeAddress, 6 + axis);
                var vertex3 = LoadNodeFloat(nodeAddress, 9 + axis);
                var vertex4 = LoadNodeFloat(nodeAddress, 12 + axis);
                var inputs = new[] { first, vertex1, vertex2, vertex3, vertex4 };
                for (var vertex = 0; vertex < inputs.Length; vertex++)
                    _module.AddName(inputs[vertex], $"rayTriangleVertex{vertex}Axis{axis}");
                v1[axis] = SelectF(IsType(0), first, SelectF(second, vertex1, vertex2));
                v2[axis] = SelectF(IsType(0), vertex1, SelectF(fourth, vertex4, vertex3));
                v3[axis] = SelectF(third, vertex4, SelectF(fourth, first, vertex2));
            }

            var useY = FCompare(SpirvOp.FOrdLessThan, Ext(4, _floatType, direction[0]), Ext(4, _floatType, direction[1]));
            var useZ = FCompare(SpirvOp.FOrdLessThan,
                SelectF(useY, Ext(4, _floatType, direction[1]), Ext(4, _floatType, direction[0])), Ext(4, _floatType, direction[2]));
            uint[] Rotate(IReadOnlyList<uint> values) => Enumerable.Range(0, 3)
                .Select(axis => SelectF(useZ, values[axis], SelectF(useY, values[(axis + 2) % 3], values[(axis + 1) % 3])))
                .ToArray();
            var ray = Rotate(direction);
            var rayOrigin = Rotate(origin);
            var projected = new uint[3][];
            var vertices = new[] { v1, v2, v3 };
            for (var vertex = 0; vertex < 3; vertex++)
            {
                var rotated = Rotate(vertices[vertex]);
                var relative = Enumerable.Range(0, 3).Select(axis => RayArithmetic(SpirvOp.FSub, rotated[axis], rayOrigin[axis])).ToArray();
                projected[vertex] =
                [
                    RayArithmetic(SpirvOp.FSub, RayArithmetic(SpirvOp.FMul, relative[0], ray[2]), RayArithmetic(SpirvOp.FMul, ray[0], relative[2])),
                    RayArithmetic(SpirvOp.FSub, RayArithmetic(SpirvOp.FMul, relative[1], ray[2]), RayArithmetic(SpirvOp.FMul, ray[1], relative[2])),
                    relative[2],
                ];
            }
            var edges = new uint[3];
            var weights = new uint[3];
            for (var vertex = 0; vertex < 3; vertex++)
            {
                var next = projected[(vertex + 1) % 3];
                var last = projected[(vertex + 2) % 3];
                edges[vertex] = RayArithmetic(SpirvOp.FSub,
                    RayArithmetic(SpirvOp.FMul, last[0], next[1]), RayArithmetic(SpirvOp.FMul, last[1], next[0]));
                weights[vertex] = RayArithmetic(SpirvOp.FMul, edges[vertex], ray[2]);
            }
            var tNum = RayArithmetic(SpirvOp.FAdd,
                RayArithmetic(SpirvOp.FAdd, RayArithmetic(SpirvOp.FMul, edges[0], projected[0][2]),
                    RayArithmetic(SpirvOp.FMul, edges[1], projected[1][2])),
                RayArithmetic(SpirvOp.FMul, edges[2], projected[2][2]));
            var tDenom = RayArithmetic(SpirvOp.FAdd, RayArithmetic(SpirvOp.FAdd, weights[0], weights[1]), weights[2]);
            var zero = Float(0f);
            var one = Float(1f);
            var winding = FCompare(SpirvOp.FOrdGreaterThan, tDenom, zero);
            var missed = Any(
                LogicalAnd(Any(edges.Select(edge => FCompare(SpirvOp.FOrdLessThan, edge, zero)).ToArray()),
                    Any(edges.Select(edge => FCompare(SpirvOp.FOrdGreaterThan, edge, zero)).ToArray())),
                FCompare(SpirvOp.FOrdEqual, tDenom, zero),
                _module.AddInstruction(SpirvOp.IsNan, _boolType, tNum),
                FCompare(SpirvOp.FOrdLessThan, SelectF(winding, tNum, _module.AddInstruction(SpirvOp.FNegate, _floatType, tNum)), zero));
            for (var vertex = 0; vertex < 3; vertex++)
            {
                var nextY = projected[(vertex + 1) % 3][1];
                var lastY = projected[(vertex + 2) % 3][1];
                var nextZero = FCompare(SpirvOp.FOrdEqual, nextY, zero);
                var horizontal = LogicalAnd(nextZero, FCompare(SpirvOp.FOrdEqual, lastY, zero));
                var below = Any(FCompare(SpirvOp.FOrdLessThan, nextY, zero),
                    LogicalAnd(nextZero, FCompare(SpirvOp.FOrdGreaterThan, lastY, zero)));
                var rightEdge = _module.AddInstruction(SpirvOp.LogicalNotEqual, _boolType, below, winding);
                var excluded = _module.AddInstruction(SpirvOp.Select, _boolType, horizontal,
                    FCompare(SpirvOp.FOrdGreaterThan, projected[vertex][1], zero), rightEdge);
                missed = Any(missed, LogicalAnd(FCompare(SpirvOp.FOrdEqual, edges[vertex], zero), excluded));
            }
            tNum = SelectF(missed, Float(float.PositiveInfinity), tNum);
            tDenom = SelectF(missed, one, tDenom);

            var triangleId = LoadNodeDword(nodeAddress, TriangleIdDword);
            _module.AddName(triangleId, "rayTriangleId");
            var shift = ShiftLeftLogical(nodeType, UInt(3));
            uint Barycentric(int sourceShift)
            {
                var source = BitwiseAnd(ShiftRightLogical(triangleId, IAdd(shift, UInt((uint)sourceShift))), UInt(3));
                return SelectF(_module.AddInstruction(SpirvOp.IEqual, _boolType, source, UInt(1)), weights[1],
                    SelectF(_module.AddInstruction(SpirvOp.IEqual, _boolType, source, UInt(2)), weights[2], weights[0]));
            }

            var hit = LogicalNot(missed);
            uint[] results =
            [
                Bitcast(_uintType, tNum),
                Bitcast(_uintType, tDenom),
                SelectU(barycentrics, Bitcast(_uintType, Barycentric(TriangleIdISourceShift)), IAdd(triangleId, nodeType)),
                SelectU(barycentrics, Bitcast(_uintType, Barycentric(TriangleIdJSourceShift)), SelectU(hit, UInt(1), UInt(0))),
            ];
            for (var component = 0; component < results.Length; component++)
                _module.AddName(results[component], $"rayTriangleOutput{component}");
            return results;
        }

        private uint RayArithmetic(SpirvOp opcode, uint left, uint right)
        {
            var result = _module.AddInstruction(opcode, _floatType, left, right);
            _module.AddDecoration(result, SpirvDecoration.NoContraction);
            return result;
        }

        // Grow only the exit distance. The ray extent remains an exclusive limit.
        private uint[] EmitRayBoxes(RayNode nodeAddress, bool fp16, uint boxGrow, uint boxSort, uint extent,
            IReadOnlyList<uint> origin, IReadOnlyList<uint> inverseDirection)
        {
            var label = fp16 ? "rayBox16" : "rayBox32";
            _module.AddName(boxGrow, "rayBoxGrow");
            _module.AddName(boxSort, "rayBoxSort");
            // The decisions read the extent's bits (BoxChildren).
            var extentBits = Bitcast(_uintType, extent);
            _module.AddName(extentBits, "rayExtent");
            for (var axis = 0; axis < 3; axis++)
                _module.AddName(inverseDirection[axis], $"rayInverseDirection{axis}");
            var pointers = new uint[4];
            var bounds = new uint[4, 6];
            for (var child = 0u; child < 4; child++)
            {
                pointers[child] = LoadNodeDword(nodeAddress, child);
                _module.AddName(pointers[child], $"{label}Child{child}");
                for (var bound = 0u; bound < 6; bound++)
                {
                    bounds[child, bound] = BoxBoundBits(nodeAddress, fp16, child, bound);
                    _module.AddName(bounds[child, bound], $"{label}Child{child}{(bound < 3 ? "Min" : "Max")}{bound % 3}");
                }
            }

            // The native planes need the device's infinities and NaNs (SignedZeroInfNanPreserve) and round-to-nearest-even
            // float operations, which the module then declares (RoundingModeRTE). Without them every plane calls the integer
            // sequence.
            var planes = new uint[4, 6];
            if (!_request.ShaderSignedZeroInfNanPreserveFloat32Supported || !_request.ShaderRoundingModeRteFloat32Supported)
            {
                for (var child = 0; child < 4; child++)
                    for (var bound = 0; bound < 6; bound++)
                        planes[child, bound] = BoxPlaneDistanceCall(bounds[child, bound], origin[bound % 3], inverseDirection[bound % 3]);
                return NamedBoxOutputs(label, BoxChildren(pointers, planes, boxGrow, boxSort, extentBits, inverseDirection));
            }

            _boxRoundingModeRte = true;
            var ranges = inverseDirection.Select(BoxProductRange).ToArray();
            var outOfRange = Any(origin.Select(value => BoxOperandOutOfRange(Bitcast(_uintType, value))).ToArray());
            for (var child = 0; child < 4; child++)
            {
                for (var bound = 0; bound < 6; bound++)
                {
                    var axis = bound % 3;
                    planes[child, bound] = BoxPlaneDistanceRounded(bounds[child, bound], origin[axis], inverseDirection[axis],
                        out var difference);
                    outOfRange = LogicalOr(outOfRange, BoxProductOutOfRange(difference, ranges[axis]));
                    // A half bound converts to zero, a magnitude in [2^-24, 65504], infinity or NaN.
                    if (!fp16) outOfRange = LogicalOr(outOfRange, BoxOperandOutOfRange(bounds[child, bound]));
                }
            }

            // A node with an operand out of range takes every plane from the integer sequence, then both share one decision.
            _module.AddName(planes[0, 0], $"{label}Plane");
            _module.AddName(outOfRange, $"{label}OutOfRange");
            var exactLabel = _module.AllocateId();
            var roundedLabel = _module.AllocateId();
            var mergeLabel = _module.AllocateId();
            _module.AddStatement(SpirvOp.SelectionMerge, mergeLabel, 0);
            _module.AddStatement(SpirvOp.BranchConditional, outOfRange, exactLabel, roundedLabel);
            _module.AddLabel(exactLabel);
            var exactPlanes = new uint[4, 6];
            for (var child = 0; child < 4; child++)
                for (var bound = 0; bound < 6; bound++)
                    exactPlanes[child, bound] = BoxPlaneDistanceCall(bounds[child, bound], origin[bound % 3], inverseDirection[bound % 3]);
            _module.AddName(exactPlanes[0, 0], $"{label}ExactPlane");
            _module.AddStatement(SpirvOp.Branch, mergeLabel);
            _module.AddLabel(roundedLabel);
            _module.AddStatement(SpirvOp.Branch, mergeLabel);
            _module.AddLabel(mergeLabel);
            var selected = new uint[4, 6];
            for (var child = 0; child < 4; child++)
                for (var bound = 0; bound < 6; bound++)
                    selected[child, bound] = _module.AddInstruction(SpirvOp.Phi, _floatType, exactPlanes[child, bound], exactLabel,
                        planes[child, bound], roundedLabel);
            return NamedBoxOutputs(label, BoxChildren(pointers, selected, boxGrow, boxSort, extentBits, inverseDirection));
        }

        private uint[] NamedBoxOutputs(string label, uint[] children)
        {
            for (var child = 0; child < children.Length; child++)
                _module.AddName(children[child], $"{label}Output{child}");
            return children;
        }

        // The children a node returns for its plane distances (child, then minimum 0-2 and maximum 3-5). Every decision
        // reads the planes' bits as IEEE values: a device may flush subnormal operands of float comparisons, and an exact
        // plane can be subnormal.
        private uint[] BoxChildren(uint[] pointers, uint[,] planes, uint boxGrow, uint boxSort, uint extentBits,
            IReadOnlyList<uint> inverseDirection)
        {
            var children = new uint[4];
            var keys = new uint[4];
            var positive = inverseDirection.Select(value => NotNegativeBits(Bitcast(_uintType, value))).ToArray();
            for (var child = 0u; child < 4; child++)
            {
                var pointer = pointers[child];
                uint enter = 0, leave = 0;
                for (var axis = 0u; axis < 3; axis++)
                {
                    var planeMin = Bitcast(_uintType, planes[child, axis]);
                    var planeMax = Bitcast(_uintType, planes[child, axis + 3]);
                    var near = SelectU(positive[axis], planeMin, planeMax);
                    var far = SelectU(positive[axis], planeMax, planeMin);
                    // gfx1030 reductions ignore an individual NaN plane (including 0 * infinity).
                    enter = axis == 0 ? near : BoxMaxNumber(enter, near);
                    leave = axis == 0 ? far : BoxMinNumber(leave, far);
                }

                var nan = LogicalOr(IsNanBits(enter), IsNanBits(leave));
                // Normalize negative zero before adding ULPs and saturate at infinity.
                var exitBits = SelectU(IsZeroBits(leave), UInt(0), leave);
                var grownExit = Ext(38, _uintType, IAdd(exitBits, boxGrow), UInt(0x7F80_0000));
                var hit = LogicalAnd(LogicalNot(nan), LogicalAnd(NotNegativeBits(leave), LogicalAnd(
                    OrderedLess(enter, extentBits), LogicalNot(OrderedLess(grownExit, enter)))));
                children[child] = SelectU(hit, pointer, UInt(InvalidNode));
                // An empty slot can have intersecting bounds. It must sort behind every real hit. A hit's key is its entry,
                // at least zero, so the keys order as unsigned integers.
                keys[child] = SelectU(Equal(children[child], InvalidNode), UInt(0x7F80_0000),
                    SelectU(UCmp(SpirvOp.ULessThan, enter, UInt(0x8000_0000)), enter, UInt(0)));
            }

            // Misses sort after finite hits. Equal depths do not swap.
            var sorted = (uint[])children.Clone();
            (int, int)[] network = [(0, 1), (2, 3), (0, 2), (1, 3), (1, 2)];
            foreach (var (a, b) in network)
            {
                var swap = UCmp(SpirvOp.ULessThan, keys[b], keys[a]);
                (sorted[a], sorted[b]) = (SelectU(swap, sorted[b], sorted[a]), SelectU(swap, sorted[a], sorted[b]));
                (keys[a], keys[b]) = (SelectU(swap, keys[b], keys[a]), SelectU(swap, keys[a], keys[b]));
            }

            for (var child = 0; child < 4; child++)
                children[child] = SelectU(boxSort, sorted[child], children[child]);
            return children;
        }

        // Bound 0-2 is the minimum, 3-5 the maximum of one child box.
        private uint BoxBound(RayNode nodeAddress, bool fp16, uint child, uint bound) =>
            Bitcast(_floatType, BoxBoundBits(nodeAddress, fp16, child, bound));

        private uint BoxBoundBits(RayNode nodeAddress, bool fp16, uint child, uint bound)
        {
            var index = child * 6 + bound;
            if (!fp16)
                return LoadNodeDword(nodeAddress, BoxBoundsDword + index);

            var packed = LoadNodeDword(nodeAddress, BoxBoundsDword + index / 2);
            var bits = index % 2 == 0 ? BitwiseAnd(packed, UInt(0xFFFF)) : ShiftRightLogical(packed, UInt(16));
            return EmitHalfToFloat(bits);
        }

        // The larger and smaller of two float bit patterns; a NaN right operand yields the left one.
        private uint BoxMaxNumber(uint left, uint right) => SelectU(LogicalOr(IsNanBits(right), OrderedLess(right, left)), left, right);

        private uint BoxMinNumber(uint left, uint right) => SelectU(LogicalOr(IsNanBits(right), OrderedLess(left, right)), left, right);

        private uint IsZeroBits(uint bits) => Equal(BitwiseAnd(bits, UInt(0x7fffffff)), 0);

        // An ordered comparison with zero: not NaN, and positive or a zero of either sign.
        private uint NotNegativeBits(uint bits) => LogicalAnd(LogicalNot(IsNanBits(bits)),
            LogicalOr(UCmp(SpirvOp.ULessThan, bits, UInt(0x8000_0000)), IsZeroBits(bits)));

        // Ordered less-than of two float bit patterns: false with a NaN, zeros of both signs equal.
        private uint OrderedLess(uint left, uint right) => LogicalAnd(LogicalNot(LogicalOr(IsNanBits(left), IsNanBits(right))),
            UCmp(SpirvOp.ULessThan, OrderedKey(left), OrderedKey(right)));

        // A float's bits as an unsigned integer in the float's order, negative zero mapped with positive zero.
        private uint OrderedKey(uint bits)
        {
            var value = SelectU(IsZeroBits(bits), UInt(0), bits);
            return BitwiseXor(value, BitwiseOr(ShiftRightArithmetic(value, UInt(31)), UInt(0x8000_0000)));
        }

        private uint Any(params uint[] conditions)
        {
            var result = conditions[0];
            for (var index = 1; index < conditions.Length; index++)
                result = _module.AddInstruction(SpirvOp.LogicalOr, _boolType, result, conditions[index]);
            return result;
        }

        private uint FCompare(SpirvOp op, uint left, uint right) => _module.AddInstruction(op, _boolType, left, right);
        private uint FSub(uint left, uint right) => _module.AddInstruction(SpirvOp.FSub, _floatType, left, right);
        private uint FMul(uint left, uint right) => _module.AddInstruction(SpirvOp.FMul, _floatType, left, right);
        private uint SelectF(uint condition, uint whenTrue, uint whenFalse) =>
            _module.AddInstruction(SpirvOp.Select, _floatType, condition, whenTrue, whenFalse);
    }
}
