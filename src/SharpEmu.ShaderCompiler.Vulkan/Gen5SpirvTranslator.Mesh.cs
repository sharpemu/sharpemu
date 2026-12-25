// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    // The auxiliary position outputs (ScanAuxPositionOutputs) in upstream's form.
    public static (bool Layer, bool PointSize, uint Clip, uint Cull) DescribeMeshAuxiliaryOutputs(ShaderCompileRequest request)
    {
        var outputs = ScanAuxPositionOutputs(request.Program, request.PositionExportControl);
        return (outputs.Layer, outputs.PointSize, outputs.ClipCount, outputs.CullCount);
    }

    public static (int VertexLocations, bool HasLayer) MeshAuxiliaryOutputs(ShaderCompileRequest request)
    {
        var (locations, layer) = MeshAuxiliaryOutputs(request, out _);
        return ((int)locations, layer);
    }

    private sealed partial class CompilationContext
    {
        private Dictionary<uint, (uint Output, uint Value)> _meshParameters = [];
        private uint _meshPositionOutput;
        private uint _meshPositionValue;
        private uint _meshLayerOutput;
        private uint _meshViewportOutput;
        // Each vertex's misc export component, held in workgroup memory until SetMeshOutputsEXT: a primitive
        // takes its layer and viewport index from its provoking vertex.
        private uint _meshLayerViewportValues;
        private MeshAuxiliaryOutput _meshPointSize;
        private MeshAuxiliaryOutput _meshClipDistances;
        private MeshAuxiliaryOutput _meshCullDistances;
        private uint _meshPrimitiveIndicesOutput;
        private uint _meshCullOutput;
        private uint _meshPrimitiveValue;
        private uint _meshAllocation;
        private uint _meshBarrierWaiting;
        private uint _meshAnyActive;
        private uint _meshTaskPayload;
        private bool _directMeshBlocks;
        private int _meshReadStart;
        private bool _structuredMesh;
        private readonly List<(int Start, int End)> _meshLoopRegions = [];
        private bool _convergedMeshDispatch;
        private uint _meshBlockActive;
        private uint _meshBlockMerge;
        private (uint Header, uint Continue, uint Merge) _meshBarrierLoop;

        // A per-vertex auxiliary output (point size, clip or cull distances): the exporting invocation keeps its
        // vertex's value privately, one copy per paired logical lane, until SetMeshOutputsEXT.
        private readonly record struct MeshAuxiliaryOutput(uint Type, uint Output, uint FirstHalf, uint SecondHalf);

        private void DeclareMeshOutputs()
        {
            var mesh = _request.Mesh ?? throw new InvalidOperationException("The mesh stage has no output configuration.");
            if (mesh.OutputVertexCapacity == 0 || mesh.OutputPrimitiveCapacity == 0 || mesh.ProvokingVertex > 2)
            {
                throw new InvalidOperationException("The mesh output configuration is invalid.");
            }
            if (mesh.DeviceSubgroupLaneCount != 0 &&
                (mesh.DeviceSubgroupLaneCount is not (32 or 64) || mesh.DeviceSubgroupLaneCount > _waveLaneCount ||
                 _localSizeX % _waveLaneCount != 0 || _localSizeY != 1 || _localSizeZ != 1))
            {
                throw new InvalidOperationException("The mesh workgroup must contain complete supported waves.");
            }

            if (_localInvocationIndexInput == 0)
            {
                _localInvocationIndexInput = _module.AddGlobalVariable(
                    _module.TypePointer(SpirvStorageClass.Input, _uintType),
                    SpirvStorageClass.Input);
                _module.AddDecoration(_localInvocationIndexInput, SpirvDecoration.BuiltIn,
                    (uint)SpirvBuiltIn.LocalInvocationIndex);
                _interfaces.Add(_localInvocationIndexInput);
            }

            _meshAllocation = _module.AddGlobalVariable(
                _module.TypePointer(SpirvStorageClass.Workgroup, _module.TypeArrayDistinct(_uintType, 2)),
                SpirvStorageClass.Workgroup);
            _interfaces.Add(_meshAllocation);
            if (!_directMeshBlocks || _meshLoopRegions.Count != 0)
            {
                _meshBarrierWaiting = DeclarePrivateValue(_boolType);
                _meshAnyActive = _module.AddGlobalVariable(
                    _module.TypePointer(SpirvStorageClass.Workgroup, _uintType), SpirvStorageClass.Workgroup);
                _interfaces.Add(_meshAnyActive);
            }
            _meshPositionValue = _module.AddGlobalVariable(
                _module.TypePointer(SpirvStorageClass.Private, _vec4Type),
                SpirvStorageClass.Private, _module.ConstantNull(_vec4Type));
            _meshPrimitiveValue = _module.AddGlobalVariable(
                _privateUintPointer, SpirvStorageClass.Private, UInt(0));
            _interfaces.Add(_meshPositionValue);
            _interfaces.Add(_meshPrimitiveValue);

            _meshPositionOutput = DeclareMeshOutput(_vec4Type, mesh.OutputVertexCapacity,
                SpirvBuiltIn.Position);
            var auxiliary = ScanAuxPositionOutputs(_request.Program, _request.PositionExportControl);
            if (auxiliary.Layer || auxiliary.Viewport)
            {
                // The provoking vertex supplies both fields from the same misc export component.
                _meshLayerViewportValues = DeclareMeshWorkgroupArray(_uintType, mesh.OutputVertexCapacity);
            }
            // The ShaderLayer and ShaderViewportIndex capabilities name the device features these outputs need, so the
            // presenter rejects the module on a device without them (VulkanVideoPresenter.CreateShaderModule).
            if (auxiliary.Layer)
            {
                _module.AddCapability(SpirvCapability.ShaderLayer);
                _meshLayerOutput = DeclareMeshOutput(_uintType, mesh.OutputPrimitiveCapacity,
                    SpirvBuiltIn.Layer, perPrimitive: true);
            }
            if (auxiliary.Viewport)
            {
                _module.AddCapability(SpirvCapability.ShaderViewportIndex);
                _meshViewportOutput = DeclareMeshOutput(_uintType, mesh.OutputPrimitiveCapacity,
                    SpirvBuiltIn.ViewportIndex, perPrimitive: true);
            }
            // A vertex that skips its point size export keeps the default size, 1.0.
            if (auxiliary.PointSize)
                _meshPointSize = DeclareMeshAuxiliaryOutput(_floatType, mesh.OutputVertexCapacity, SpirvBuiltIn.PointSize,
                    Float(1f));
            if (auxiliary.ClipCount != 0)
            {
                _module.AddCapability(SpirvCapability.ClipDistance);
                _meshClipDistances = DeclareMeshAuxiliaryOutput(_module.TypeArray(_floatType, auxiliary.ClipCount),
                    mesh.OutputVertexCapacity, SpirvBuiltIn.ClipDistance);
            }
            if (auxiliary.CullCount != 0)
            {
                _module.AddCapability(SpirvCapability.CullDistance);
                _meshCullDistances = DeclareMeshAuxiliaryOutput(_module.TypeArray(_floatType, auxiliary.CullCount),
                    mesh.OutputVertexCapacity, SpirvBuiltIn.CullDistance);
            }
            _meshPrimitiveIndicesOutput = DeclareMeshOutput(_uvec3Type, mesh.OutputPrimitiveCapacity,
                SpirvBuiltIn.PrimitiveTriangleIndicesExt, perPrimitive: true);
            if (!mesh.CullsByDegenerateIndices)
                _meshCullOutput = DeclareMeshOutput(_boolType, mesh.OutputPrimitiveCapacity,
                    SpirvBuiltIn.CullPrimitiveExt, perPrimitive: true);

            var locations = MeshShaderConfiguration.ParameterLocations(_request);
            foreach (var location in locations)
            {
                var type = ParameterType(location);
                var output = _module.AddGlobalVariable(
                    _module.TypePointer(SpirvStorageClass.Output,
                        _module.TypeArrayDistinct(type, mesh.OutputVertexCapacity)),
                    SpirvStorageClass.Output);
                _module.AddDecoration(output, SpirvDecoration.Location, location);
                _interfaces.Add(output);
                var value = _module.AddGlobalVariable(
                    _module.TypePointer(SpirvStorageClass.Private, type),
                    SpirvStorageClass.Private, _module.ConstantNull(type));
                _interfaces.Add(value);
                _meshParameters.Add(location, (output, value));
            }

            if (mesh.TaskLaunched)
            {
                // The task stage's payload, which carries the draw parameters (SpirvMeshTask).
                _meshTaskPayload = _module.AddGlobalVariable(
                    _module.TypePointer(SpirvStorageClass.TaskPayloadWorkgroupExt, SpirvMeshTask.PayloadType(_module, _uintType, mesh.TaskIndexed)),
                    SpirvStorageClass.TaskPayloadWorkgroupExt);
                _interfaces.Add(_meshTaskPayload);
            }
        }

        private uint DeclareMeshWorkgroupArray(uint elementType, uint length)
        {
            var values = _module.AddGlobalVariable(
                _module.TypePointer(SpirvStorageClass.Workgroup, _module.TypeArrayDistinct(elementType, length)),
                SpirvStorageClass.Workgroup);
            _interfaces.Add(values);
            return values;
        }

        private uint DeclareMeshOutput(uint elementType, uint length, SpirvBuiltIn builtIn,
            bool perPrimitive = false)
        {
            var output = _module.AddGlobalVariable(
                _module.TypePointer(SpirvStorageClass.Output, _module.TypeArrayDistinct(elementType, length)),
                SpirvStorageClass.Output);
            _module.AddDecoration(output, SpirvDecoration.BuiltIn, (uint)builtIn);
            if (perPrimitive)
            {
                _module.AddDecoration(output, SpirvDecoration.PerPrimitiveExt);
            }
            _interfaces.Add(output);
            return output;
        }

        private void AddMeshExecutionModes(uint entryPoint)
        {
            var mesh = _request.Mesh!.Value;
            _module.AddExecutionMode(entryPoint, SpirvExecutionMode.OutputVertices, mesh.OutputVertexCapacity);
            _module.AddExecutionMode(entryPoint, SpirvExecutionMode.OutputPrimitivesExt, mesh.OutputPrimitiveCapacity);
            _module.AddExecutionMode(entryPoint, SpirvExecutionMode.OutputTrianglesExt);
        }

        // The private values start at the initializer, or zero without one.
        private MeshAuxiliaryOutput DeclareMeshAuxiliaryOutput(uint type, uint vertices, SpirvBuiltIn builtIn, uint initializer = 0)
        {
            uint Value()
            {
                var value = _module.AddGlobalVariable(_module.TypePointer(SpirvStorageClass.Private, type),
                    SpirvStorageClass.Private, initializer != 0 ? initializer : _module.ConstantNull(type));
                _interfaces.Add(value);
                return value;
            }

            return new(type, DeclareMeshOutput(type, vertices, builtIn), Value(), _pairedMeshLanes ? Value() : 0);
        }

        private uint MeshAuxiliaryValue(MeshAuxiliaryOutput output) =>
            _logicalHalf == 0 ? output.FirstHalf : output.SecondHalf;

        private void CommitMeshAuxiliaryOutput(MeshAuxiliaryOutput output, uint lane)
        {
            if (output.Output != 0)
                Store(MeshArrayElement(output.Output, output.Type, lane, SpirvStorageClass.Output),
                    Load(output.Type, MeshAuxiliaryValue(output)));
        }

        private bool CanEmitDirectMeshBlocks(IReadOnlyList<ShaderBlock> blocks)
        {
            if (_stage != Gen5SpirvStage.Mesh || _hasIndirectControlFlow ||
                (_maxDispatcherSteps > 0 && blocks.Count > _maxDispatcherSteps)) return false;

            var instructions = _request.Program.Instructions;
            for (var index = 1; index < instructions.Count; index++)
                if (instructions[index].Pc <= instructions[index - 1].Pc) return false;

            var barrierPhases = new int[blocks.Count];
            var loopRegions = new List<(int Start, int End)>();
            var phase = 0;
            for (var index = 0; index < blocks.Count; index++)
            {
                barrierPhases[index] = phase;
                if (instructions[blocks[index].EndIndex - 1].Opcode == "SBarrier")
                {
                    phase++;
                    _meshReadStart = index + 1;
                }
            }

            for (var index = 0; index < blocks.Count; index++)
            {
                var terminator = instructions[blocks[index].EndIndex - 1];
                if (index < _meshReadStart && terminator.Opcode == "SEndpgm") _meshReadStart = blocks.Count;
                if (!IsBranch(terminator.Opcode)) continue;
                if (!TryResolveBranchBlock(blocks, terminator, out var destination)) return false;
                if (index < _meshReadStart && destination >= _meshReadStart) _meshReadStart = blocks.Count;
                if (destination == blocks.Count) continue;
                if (barrierPhases[destination] != barrierPhases[index] &&
                    (destination <= index || !IsUniformMeshBarrierSkip(blocks, index, destination))) return false;
                if (destination <= index)
                {
                    for (var block = destination; block <= index; block++)
                        if (instructions[blocks[block].EndIndex - 1].Opcode == "SBarrier") return false;
                    loopRegions.Add((destination, index + 1));
                }
            }
            loopRegions.Sort(static (left, right) => left.Start.CompareTo(right.Start));
            foreach (var region in loopRegions)
            {
                if (_meshLoopRegions.Count != 0 && region.Start < _meshLoopRegions[^1].End)
                {
                    var previous = _meshLoopRegions[^1];
                    _meshLoopRegions[^1] = (previous.Start, Math.Max(previous.End, region.End));
                }
                else _meshLoopRegions.Add(region);
            }
            return true;
        }

        private bool IsUniformMeshBarrierSkip(IReadOnlyList<ShaderBlock> blocks, int branch, int target)
        {
            var instructions = _request.Program.Instructions;
            var block = blocks[branch];
            if (block.EndIndex - block.StartIndex < 4 || instructions[block.EndIndex - 1].Opcode is not ("SCbranchScc0" or "SCbranchScc1"))
                return false;

            // A flag can gate a whole barrier region from counts and user data shared by every wave.
            // Accept the scalar flag test only when all its inputs still have their workgroup values.
            var firstTest = instructions[block.EndIndex - 4];
            var select = instructions[block.EndIndex - 3];
            var secondTest = instructions[block.EndIndex - 2];
            if (firstTest is not { Opcode: "SAndB32", Sources.Count: 2 } ||
                select is not { Opcode: "SCselectB32", Sources.Count: 2, Destinations.Count: 1 } ||
                secondTest is not { Opcode: "SAndB32", Sources.Count: 2 } ||
                select.Destinations[0] is not { Kind: Gen5OperandKind.ScalarRegister, Value: < 102 } flag ||
                !secondTest.Sources.Contains(flag)) return false;

            var firstBarrier = block.EndIndex;
            while (firstBarrier < blocks[target].StartIndex && instructions[firstBarrier].Opcode != "SBarrier") firstBarrier++;

            bool IsUniformInput(Gen5Operand operand)
            {
                if (TryGetConstantOperand(operand, out _)) return true;
                if (operand.Kind != Gen5OperandKind.ScalarRegister ||
                    (operand.Value != 2 && (operand.Value is < 8 or >= 102 ||
                        !_request.Bindings.UserDataRegisters.Contains(operand.Value)))) return false;
                // A same-phase loop can revisit the test. Check writes through the first barrier, not just
                // before the first visit. Edges coming back from a later phase cannot take the direct path.
                for (var i = 0; i < firstBarrier; i++)
                    if (MayWriteScalar(instructions[i], operand.Value)) return false;
                return true;
            }

            if (!firstTest.Sources.All(IsUniformInput) || !select.Sources.All(IsUniformInput) ||
                !secondTest.Sources.All(operand => operand == flag || IsUniformInput(operand))) return false;

            // No earlier edge may enter the gated region independently of the uniform decision.
            for (var i = 0; i < branch; i++)
            {
                var terminator = instructions[blocks[i].EndIndex - 1];
                if (IsBranch(terminator.Opcode) && TryGetBranchTargetPc(terminator, out var pc) &&
                    pc >= blocks[branch + 1].StartPc && pc < blocks[target].StartPc) return false;
            }
            return true;
        }

        private bool TryEmitDirectMeshBlocks(IReadOnlyList<ShaderBlock> blocks, out string error)
        {
            error = string.Empty;
            FindLowerMeshLanes(blocks);
            var cursor = 0;
            foreach (var region in _meshLoopRegions)
            {
                if (!TryEmitDirectMeshRange(blocks, cursor, region.Start, out error)) return false;
                BeginMeshBarrierLoop();
                if (!TryEmitDirectMeshRange(blocks, region.Start, region.End, out error)) return false;
                EndMeshBarrierLoop(region.Start, region.End);
                cursor = region.End;
            }

            // With no further LDS writes, waves can branch independently after the last barrier.
            if (_pairedMeshLanes && cursor == 0 && _meshReadStart + 1 < blocks.Count && StructuredControlFlow &&
                !_request.Program.Instructions.Skip(blocks[_meshReadStart].StartIndex).Any(static instruction =>
                    instruction.Opcode.StartsWith("FlatStore", StringComparison.Ordinal) ||
                    instruction.Control is Gen5DataShareControl { Gds: false } && !IsMeshSharedMemoryRead(instruction)))
            {
                var structured = TryStructureRange(blocks, _meshReadStart, blocks.Count, blocks.Count, emit: false, out _);
                _pendingSkips.Clear();
                if (structured)
                {
                    if (!TryEmitDirectMeshRange(blocks, 0, _meshReadStart, out error)) return false;
                    _structuredMesh = true;
                    return TryStructureRange(blocks, _meshReadStart, blocks.Count, blocks.Count, emit: true, out error);
                }
            }

            if (!TryEmitDirectMeshRange(blocks, cursor, blocks.Count, out error)) return false;
            Store(_programActive, _module.ConstantBool(false));
            return true;
        }

        private HashSet<uint>? _lowerMeshLanePcs;

        // s3 holds the per-wave vertex and primitive counts. Both fit in the low half for
        // small input groups, even when the output and its compaction need the whole wave.
        // Index-group records supply their own counts, independent of the draw capacities.
        private void FindLowerMeshLanes(IReadOnlyList<ShaderBlock> blocks)
        {
            if (!_pairedMeshLanes || _sharedCalls is not null ||
                _request.Mesh is not { IndexGroups: false, InputVertexCountPerWorkgroup: <= 32, InputPrimitiveCountPerWorkgroup: <= 32 })
                return;

            var instructions = _request.Program.Instructions;
            // The subset analysis assumes CMPX narrows EXEC. DPP can merge old VCC
            // bits instead. Also exclude implicit SGPR writes it doesn't track.
            if (instructions.Any(static op =>
                op.Control is Gen5DppControl && op.Opcode.StartsWith("VCmpx", StringComparison.Ordinal) ||
                op.Opcode is "SBitreplicateB64B32" or "VAddcU32" or "VSubbU32" or "VSubbrevU32" ||
                op.Control is ShaderCallEntryControl or ShaderCallMatchControl or ShaderCallGroupControl or ShaderCallFaultControl))
                return;

            // A mask established before the first loop and outside all forward skips
            // dominates every subsequent block. Covers tracks narrowing, saves and restores
            // through branches and loops, and stops proving the bound when EXEC widens.
            var prefixEnd = _meshLoopRegions.Count == 0 ? blocks.Count : _meshLoopRegions[0].Start;
            var furthestTarget = 0u;
            uint? maskStart = null;
            uint? laneRegister = null;
            for (var b = 0; b < blocks.Count; b++)
            {
                var block = blocks[b];
                var fullExec = false;
                uint? lowCount = null;
                for (var i = block.StartIndex; i < block.EndIndex; i++)
                {
                    var op = instructions[i];
                    if (maskStart is { } start && CanOmitUpperMeshHalf(op))
                    {
                        _execSubsets ??= new Ir.Gen5ExecSubsetAnalysis(_request.Program, wave32: false);
                        if (_execSubsets.Covers(start, op.Pc)) (_lowerMeshLanePcs ??= []).Add(op.Pc);
                    }

                    // After any possible write to s3 we can still use a proven mask,
                    // but cannot derive another one from the input counts.
                    if (b >= prefixEnd) continue;
                    if (MayWriteScalar(op, 3))
                    {
                        prefixEnd = b;
                        continue;
                    }
                    if (IsBranch(op.Opcode) && TryGetBranchTargetPc(op, out var target))
                        furthestTarget = Math.Max(furthestTarget, target);

                    if (op.Pc >= furthestTarget && i + 1 < block.EndIndex &&
                        (i > block.StartIndex && IsMeshVertexMask(instructions[i - 1], op) ||
                         laneRegister is { } lane && IsMeshPrimitiveMask(op, lane)))
                        maskStart = instructions[i + 1].Pc;

                    // Both MBCNTs must run under full EXEC in a block that cannot be skipped.
                    // DS reads list all their destinations, unlike general memory operations.
                    if (laneRegister is { } id && (IsMeshSharedMemoryRead(op)
                        ? op.Destinations.Contains(Gen5Operand.Vector(id)) : MayWriteVectorRegister(op, id)))
                        laneRegister = null;
                    if (MayWriteExec(op))
                    {
                        fullExec = op.Pc >= furthestTarget && op is { Opcode: "SMovB64",
                            Destinations: [{ Kind: Gen5OperandKind.ScalarRegister, Value: 126 }],
                            Sources: [{ Kind: Gen5OperandKind.EncodedConstant, Value: 193 }] };
                        lowCount = null;
                    }
                    if (!fullExec) continue;
                    if (op is { Opcode: "VMbcntHiU32B32", Sources: [_, { Kind: Gen5OperandKind.VectorRegister } lo, ..] } &&
                        lo.Value == lowCount && IsLaneCount(op, out var hi))
                        laneRegister = hi;
                    if (lowCount is { } temp && MayWriteVectorRegister(op, temp)) lowCount = null;
                    if (op is { Opcode: "VMbcntLoU32B32", Sources: [_, var initial, ..] } &&
                        TryGetConstantOperand(initial, out var zero) && zero == 0 && IsLaneCount(op, out var dest))
                        lowCount = dest;
                }
            }
        }

        private static bool IsLaneCount(Gen5ShaderInstruction op, out uint register)
        {
            register = 0;
            if (op is not { Destinations: [{ Kind: Gen5OperandKind.VectorRegister } result],
                Control: null or Gen5Vop3Control { AbsoluteMask: 0, NegateMask: 0, OutputModifier: 0, Clamp: false, OperandSelect: 0 } } ||
                !TryGetConstantOperand(op.Sources[0], out var mask) || mask != uint.MaxValue) return false;
            register = result.Value;
            return true;
        }

        // S_BFE_U64 EXEC, source, (s3 << 16) extracts at most s3[6:0] bits.
        private static bool IsMeshVertexMask(Gen5ShaderInstruction shift, Gen5ShaderInstruction extract) =>
            shift is { Opcode: "SLshlB32", Sources: [{ Kind: Gen5OperandKind.ScalarRegister, Value: 3 }, var amount],
                Destinations: [{ Kind: Gen5OperandKind.ScalarRegister, Value: < 124 } control] } &&
            TryGetConstantOperand(amount, out var bits) && bits == 16 &&
            extract is { Opcode: "SBfeU64", Sources: [_, var width],
                Destinations: [{ Kind: Gen5OperandKind.ScalarRegister, Value: 126 }] } && width == control;

        // V_CMPX_LT_U32 lane_id, s3.byte1
        private static bool IsMeshPrimitiveMask(Gen5ShaderInstruction op, uint lane) =>
            op is { Opcode: "VCmpxLtU32", Sources: [var index, { Kind: Gen5OperandKind.ScalarRegister, Value: 3 }],
                Control: Gen5SdwaControl { Source0Select: 6, Source1Select: 1, Source1SignExtend: false,
                    AbsoluteMask: 0, NegateMask: 0 } } && index == Gen5Operand.Vector(lane);

        // Before the first loop every wave visits a block at most once. Keep forward
        // branches structured where there is a single entry and a common fallthrough.
        // LDS synchronization rejoins skipped waves at the outer selection, so it
        // cannot be nested in one of these ranges.
        private int MeshSelectionEnd(IReadOnlyList<ShaderBlock> blocks, int start, int end, int[] firstSource)
        {
            var join = start;
            var limit = start;
            for (var index = start; index < end; index++)
            {
                if (index > start && firstSource[index] < start) break;
                var block = blocks[index];
                for (var i = block.StartIndex; i < block.EndIndex; i++)
                {
                    var op = _request.Program.Instructions[i];
                    if (op.Opcode is "SBarrier" or "SEndpgm" || op.Control is Gen5DataShareControl { Gds: false })
                        return limit;
                }
                var last = TerminatorOf(block);
                if (IsBranch(last.Opcode))
                {
                    if (last.Control is not (null or ShaderLinkedBranchControl) ||
                        last.Opcode != "SBranch" && !IsStructuredCondition(last.Opcode) ||
                        !TryResolveBranchBlock(blocks, last, out var target) || target <= index || target >= blocks.Count || target > end)
                        break;
                    join = Math.Max(join, target);
                }
                if (index + 1 >= join) limit = index + 1;
            }
            return limit;
        }

        private bool CanStructureMeshSelection(IReadOnlyList<ShaderBlock> blocks, int start, int end)
        {
            if (end <= start + 1) return false;
            // A pending skip would need a landing block outside this selection.
            var closed = TryStructureRange(blocks, start, end, end, emit: false, out _) && _pendingSkips.Count == 0;
            _pendingSkips.Clear();
            return closed;
        }

        private bool TryEmitDirectMeshRange(IReadOnlyList<ShaderBlock> blocks, int start, int end, out string error)
        {
            error = string.Empty;
            int[]? firstSource = null;
            if (start == 0 && end > 1 && (_meshLoopRegions.Count == 0 || end == _meshLoopRegions[0].Start) &&
                _pairedMeshLanes && _sharedCalls is null && StructuredControlFlow)
            {
                firstSource = new int[end];
                Array.Fill(firstSource, end);
                for (var i = 0; i < end; i++)
                {
                    var last = TerminatorOf(blocks[i]);
                    if (IsBranch(last.Opcode) && TryResolveBranchBlock(blocks, last, out var target) && target < end)
                        firstSource[target] = Math.Min(firstSource[target], i);
                }
            }
            for (var index = start; index < end; index++)
            {
                var selected = _module.AddInstruction(SpirvOp.IEqual, _boolType,
                    Load(_uintType, _programCounter), UInt((uint)index));
                _meshBlockActive = LogicalAnd(Load(_boolType, _programActive), selected);
                BeginMeshBlockSelection();
                var stop = firstSource is null ? index : MeshSelectionEnd(blocks, index, end, firstSource);
                if (CanStructureMeshSelection(blocks, index, stop))
                {
                    if (!TryStructureRange(blocks, index, stop, stop, emit: true, out error)) return false;
                    Store(_programCounter, UInt((uint)stop));
                    index = stop - 1;
                }
                else
                {
                    if (!TryEmitBlock(blocks, index, out error))
                    {
                        error = $"block=0x{blocks[index].StartPc:X}: {error}";
                        return false;
                    }
                    if (_meshLoopRegions.Count != 0) AdvanceMeshBlockBudget();
                }
                _module.AddStatement(SpirvOp.Branch, _meshBlockMerge);
                _module.AddLabel(_meshBlockMerge);

                // All surviving waves reach or uniformly skip a guest barrier. Even ended or
                // skipped waves participate in the host synchronization.
                if (_request.Program.Instructions[blocks[index].EndIndex - 1].Opcode == "SBarrier")
                    EmitWave64Barrier();
            }
            return true;
        }

        private void BeginMeshBlockSelection()
        {
            var body = _module.AllocateId();
            _meshBlockMerge = _module.AllocateId();
            _module.AddStatement(SpirvOp.SelectionMerge, _meshBlockMerge, 0);
            _module.AddStatement(SpirvOp.BranchConditional, _meshBlockActive, body, _meshBlockMerge);
            _module.AddLabel(body);
        }

        private void SynchronizePairedMeshMemory()
        {
            if (_structuredMesh) return;
            // Rejoin skipped waves before the barrier. Keep their register state unchanged.
            if (_directMeshBlocks || _convergedMeshDispatch)
            {
                _module.AddStatement(SpirvOp.Branch, _meshBlockMerge);
                _module.AddLabel(_meshBlockMerge);
            }
            _module.AddStatement(SpirvOp.ControlBarrier, UInt(3), UInt(2), UInt(0x8 | LdsMemorySemantics));
            if (_directMeshBlocks || _convergedMeshDispatch) BeginMeshBlockSelection();
        }

        private bool TryEmitConvergedMeshDispatch(IReadOnlyList<ShaderBlock> blocks, out string error)
        {
            error = string.Empty;
            _convergedMeshDispatch = true;
            var loopStart = FindMeshRepeatedBlockStart(blocks);
            if (!TryEmitMeshDispatchRange(blocks, 0, loopStart, out error)) return false;
            BeginMeshBarrierLoop();
            var validCounter = _module.AddInstruction(SpirvOp.ULessThan, _boolType,
                Load(_uintType, _programCounter), UInt((uint)blocks.Count));
            Store(_programActive, LogicalAnd(Load(_boolType, _programActive), validCounter));
            if (!TryEmitMeshDispatchRange(blocks, loopStart, blocks.Count, out error)) return false;
            EndMeshBarrierLoop();
            _convergedMeshDispatch = false;
            return true;
        }

        private int FindMeshRepeatedBlockStart(IReadOnlyList<ShaderBlock> blocks)
        {
            // No backward edge may enter the prefix. A guest barrier must stay in the dispatcher.
            if (_hasIndirectControlFlow) return 0;
            var firstRepeatedBlock = blocks.Count;
            for (var index = 0; index < blocks.Count; index++)
            {
                var terminator = _request.Program.Instructions[blocks[index].EndIndex - 1];
                if (!IsBranch(terminator.Opcode)) continue;
                if (!TryGetBranchTargetPc(terminator, out var target)) return 0;
                if (IsExitBranchTarget(_request.Program.Instructions, target)) continue;
                if (!TryFindBlock(blocks, target, out var destination)) return 0;
                if (destination <= index) firstRepeatedBlock = Math.Min(firstRepeatedBlock, destination);
            }
            if (firstRepeatedBlock == blocks.Count) return 0;
            for (var index = 0; index < firstRepeatedBlock; index++)
                for (var instruction = blocks[index].StartIndex; instruction < blocks[index].EndIndex; instruction++)
                    if (_request.Program.Instructions[instruction].Opcode == "SBarrier") return 0;
            return firstRepeatedBlock;
        }

        private bool TryEmitMeshDispatchRange(IReadOnlyList<ShaderBlock> blocks, int start, int end, out string error)
        {
            error = string.Empty;
            for (var index = start; index < end; index++)
            {
                var selected = _module.AddInstruction(SpirvOp.IEqual, _boolType,
                    Load(_uintType, _programCounter), UInt((uint)index));
                _meshBlockActive = LogicalAnd(selected, DispatcherIsActive(Load(_boolType, _programActive)));
                BeginMeshBlockSelection();
                if (!TryEmitBlock(blocks, index, out error))
                {
                    error = $"block=0x{blocks[index].StartPc:X}: {error}";
                    return false;
                }
                AdvanceMeshBlockBudget();
                _module.AddStatement(SpirvOp.Branch, _meshBlockMerge);
                _module.AddLabel(_meshBlockMerge);
            }
            return true;
        }

        private void AdvanceMeshBlockBudget()
        {
            if (_maxDispatcherSteps <= 0) return;
            var steps = IAdd(Load(_uintType, IterationGuard()), UInt(1));
            Store(IterationGuard(), steps);
            var withinLimit = _module.AddInstruction(SpirvOp.ULessThan, _boolType,
                steps, UInt((uint)_maxDispatcherSteps));
            Store(_programActive, LogicalAnd(Load(_boolType, _programActive), withinLimit));
        }

        private void BeginMeshBarrierLoop()
        {
            _meshBarrierLoop = (_module.AllocateId(), _module.AllocateId(), _module.AllocateId());
            var body = _module.AllocateId();
            Store(_meshBarrierWaiting, _module.ConstantBool(false));
            _module.AddStatement(SpirvOp.Branch, _meshBarrierLoop.Header);
            _module.DeclareLoopHeader(_meshBarrierLoop.Header);
            _module.AddLabel(_meshBarrierLoop.Header);
            _module.AddStatement(SpirvOp.LoopMerge, _meshBarrierLoop.Merge, _meshBarrierLoop.Continue, 0);
            _module.AddStatement(SpirvOp.Branch, body);
            _module.AddLabel(body);
        }

        private void EndMeshBarrierLoop(int regionStart = 0, int regionEnd = int.MaxValue)
        {
            // Waiting waves resume only after all live waves reach a guest barrier.
            // Every wave participates in the host synchronization, including ended waves.
            EmitConditional(_module.AddInstruction(SpirvOp.IEqual, _boolType,
                Load(_uintType, _localInvocationIndexInput), UInt(0)), () => Store(_meshAnyActive, UInt(0)));
            EmitWave64Barrier();
            var activeCondition = Load(_boolType, _programActive);
            if (_directMeshBlocks)
            {
                // Waves that leave this region wait at its merge, not in the following phase.
                var counter = Load(_uintType, _programCounter);
                var inRegion = LogicalAnd(
                    _module.AddInstruction(SpirvOp.UGreaterThanEqual, _boolType, counter, UInt((uint)regionStart)),
                    _module.AddInstruction(SpirvOp.ULessThan, _boolType, counter, UInt((uint)regionEnd)));
                activeCondition = LogicalAnd(activeCondition, inRegion);
            }
            var runningCondition = DispatcherIsActive(activeCondition);
            var reduceStatus = UsesSubgroupOperations();
            if (reduceStatus)
            {
                activeCondition = SubgroupVoteAny(activeCondition);
                runningCondition = SubgroupVoteAny(runningCondition);
            }
            var active = _module.AddInstruction(SpirvOp.Select, _uintType, activeCondition, UInt(1), UInt(0));
            var running = _module.AddInstruction(SpirvOp.Select, _uintType, runningCondition, UInt(2), UInt(0));
            var contribution = BitwiseOr(active, running);
            void PublishStatus() => _module.AddInstruction(SpirvOp.AtomicOr, _uintType,
                _meshAnyActive, UInt(2), UInt(0), contribution);
            if (reduceStatus)
                EmitConditional(_module.AddInstruction(SpirvOp.GroupNonUniformElect, _boolType, UInt(3)), PublishStatus);
            else
                PublishStatus();
            EmitWave64Barrier();
            var status = Load(_uintType, _meshAnyActive);
            var anyActive = IsNotZero(status);
            var anyRunning = IsNotZero(BitwiseAnd(status, UInt(2)));
            EmitWave64Barrier();
            Store(_meshBarrierWaiting, LogicalAnd(Load(_boolType, _meshBarrierWaiting), anyRunning));
            _module.AddStatement(SpirvOp.Branch, _meshBarrierLoop.Continue);
            _module.AddLabel(_meshBarrierLoop.Continue);
            _module.AddStatement(SpirvOp.BranchConditional, anyActive, _meshBarrierLoop.Header, _meshBarrierLoop.Merge);
            _module.AddLabel(_meshBarrierLoop.Merge);
        }

        private uint DispatcherIsActive(uint active) => _stage == Gen5SpirvStage.Mesh
            ? LogicalAnd(active, LogicalNot(Load(_boolType, _meshBarrierWaiting))) : active;

        private void InitializeMeshOutputState()
        {
            var halves = _pairedMeshLanes ? 2 : 1;
            for (var half = 0; half < halves; half++)
            {
                if (_pairedMeshLanes) SelectMeshHalf(half);
                InitializeMeshLaneState();
            }
            if (_pairedMeshLanes) SelectMeshHalf(0);
            EmitWave64Barrier();
            if (_meshLocalDataSlot != 0) SelectMeshLocalDataSlot();
        }

        private void InitializeMeshLaneState()
        {
            InitializeMeshInputs();
            Store(_meshPositionValue, _module.ConstantNull(_vec4Type));
            Store(_meshPrimitiveValue, UInt(0));
            foreach (var (location, (_, value)) in _meshParameters)
            {
                Store(value, _module.ConstantNull(ParameterType(location)));
            }

            var lane = MeshInvocationIndex();
            EmitConditional(_module.AddInstruction(SpirvOp.IEqual, _boolType, lane, UInt(0)), () =>
            {
                Store(MeshArrayElement(_meshAllocation, _uintType, UInt(0), SpirvStorageClass.Workgroup), UInt(0));
                Store(MeshArrayElement(_meshAllocation, _uintType, UInt(1), SpirvStorageClass.Workgroup), UInt(0));
                if (_meshLocalDataSlot != 0 && _logicalHalf == 0) AcquireMeshLocalDataSlot();
            });
            if (_meshLayerViewportValues != 0)
            {
                EmitConditional(_module.AddInstruction(SpirvOp.ULessThan, _boolType,
                    lane, UInt(_request.Mesh!.Value.OutputVertexCapacity)), () =>
                    Store(MeshArrayElement(_meshLayerViewportValues, _uintType, lane, SpirvStorageClass.Workgroup), UInt(0)));
            }
        }

        private void InitializeMeshInputs()
        {
            var mesh = _request.Mesh!.Value;
            var parameterBase = _request.Bindings.MeshDrawParametersDword;
            var parameters = new uint[Resources.BindingLayout.MeshDrawParameterCount];
            for (var index = 0; index < parameters.Length; index++)
            {
                parameters[index] = DeclarePrivateValue(_uintType);
                Store(parameters[index], mesh.TaskLaunched ? TaskPayloadParameter(index)
                    : LoadShaderDataDword(UInt(parameterBase + (uint)index)));
            }
            if (!mesh.TaskLaunched)
            {
                // The reserved index-size tag selects a submission-owned parameter block.
                // Both modes keep the same six-word shader-data layout.
                var dynamicParameters = _module.AddInstruction(SpirvOp.IEqual, _boolType,
                    Load(_uintType, parameters[3]), UInt(uint.MaxValue));
                EmitConditional(dynamicParameters, () =>
                {
                    var address = Pair64(Load(_uintType, parameters[4]), Load(_uintType, parameters[5]));
                    for (var index = 0; index < parameters.Length; index++)
                        Store(parameters[index], _module.AddInstruction(SpirvOp.Load, _uintType,
                            DeviceWordPointer(IAdd64(address, ULong((ulong)index * 4))), 2u, 4u));
                });
            }
            var drawCount = Load(_uintType, parameters[0]);
            var firstVertex = Load(_uintType, parameters[1]);
            var firstInstance = Load(_uintType, parameters[2]);
            var packedInstanceCount = Load(_uintType, parameters[6]);
            var lane = MeshInvocationIndex();
            var group = Load(_uvec3Type, _workGroupIdInput);
            var groupX = _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, group, 0);
            var groupY = _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, group, 1);
            var primitiveVertexStep = mesh.InputPointList || mesh.InputTriangleStrip ? 1u : mesh.InputLineList ? 2u : 3u;
            var primitiveStart = _module.AddInstruction(SpirvOp.IMul, _uintType,
                groupX, UInt(mesh.InputPrimitiveCountPerWorkgroup));
            var vertexStart = _module.AddInstruction(SpirvOp.IMul, _uintType,
                primitiveStart, UInt(primitiveVertexStep));
            var remaining = SaturatingSubtract(drawCount, vertexStart);
            var vertices = UnsignedMinimum(remaining, UInt(mesh.InputVertexCountPerWorkgroup));
            uint PrimitivesOf(uint vertexCount) => mesh.InputPointList ? vertexCount
                : mesh.InputTriangleStrip ? SaturatingSubtract(vertexCount, UInt(2))
                : _module.AddInstruction(SpirvOp.UDiv, _uintType, vertexCount, UInt(primitiveVertexStep));
            uint Multiply(uint left, uint right) => _module.AddInstruction(SpirvOp.IMul, _uintType, left, right);
            uint Divide(uint left, uint right) => _module.AddInstruction(SpirvOp.UDiv, _uintType, left, right);
            var primitives = PrimitivesOf(vertices);

            var packsInstances = IsNotZero(packedInstanceCount);
            uint WhenPacked(uint packed, uint single) => _module.AddInstruction(SpirvOp.Select, _uintType, packsInstances, packed, single);
            var instancePrimitives = WhenPacked(PrimitivesOf(drawCount), UInt(1));
            var instanceVertices = mesh.InputTriangleStrip ? IAdd(instancePrimitives, UInt(2)) : Multiply(instancePrimitives, UInt(primitiveVertexStep));
            var instancesPerGroup = WhenPacked(UnsignedMinimum(
                Divide(UInt(mesh.InputPrimitiveCountPerWorkgroup), instancePrimitives),
                Divide(UInt(mesh.InputVertexCountPerWorkgroup), instanceVertices)), UInt(1));
            var groupFirstInstance = Multiply(groupY, instancesPerGroup);
            var groupInstances = UnsignedMinimum(SaturatingSubtract(packedInstanceCount, groupFirstInstance), instancesPerGroup);
            vertices = WhenPacked(Multiply(groupInstances, instanceVertices), vertices);
            primitives = WhenPacked(Multiply(groupInstances, instancePrimitives), primitives);
            var grouped = mesh.IndexGroups
                ? _module.AddInstruction(SpirvOp.IEqual, _boolType, Load(_uintType, parameters[3]), UInt(MeshShaderConfiguration.IndexGroupTag)) : 0;
            uint WhenGrouped(uint fromRecord, uint computed) =>
                mesh.IndexGroups ? _module.AddInstruction(SpirvOp.Select, _uintType, grouped, fromRecord, computed) : computed;
            var sharedVertexCapacity = BitwiseAnd(drawCount, UInt(0xFFFF));
            var groupRecord = 0u;
            uint RecordWord(uint word) => _module.AddInstruction(SpirvOp.Load, _uintType,
                DeviceWordPointer(IAdd64(groupRecord, Widen(Multiply(word, UInt(4))))), 2u, 4u);
            if (mesh.IndexGroups)
            {
                var recordWords = IAdd(IAdd(sharedVertexCapacity, ShiftRightLogical(drawCount, UInt(16))), UInt(1));
                groupRecord = IAdd64(Pair64(Load(_uintType, parameters[4]), Load(_uintType, parameters[5])),
                    Widen(Multiply(groupX, Multiply(recordWords, UInt(4)))));
                var counts = DeclarePrivateValue(_uintType);
                Store(counts, UInt(0));
                EmitConditional(grouped, () => Store(counts, RecordWord(UInt(0))));
                vertices = WhenGrouped(BitwiseAnd(Load(_uintType, counts), UInt(0xFFFF)), vertices);
                primitives = WhenGrouped(ShiftRightLogical(Load(_uintType, counts), UInt(16)), primitives);
            }

            var vertexInstance = WhenPacked(Divide(lane, instanceVertices), UInt(0));
            var instanceVertex = _module.AddInstruction(SpirvOp.ISub, _uintType, lane, Multiply(vertexInstance, instanceVertices));
            var wave = _module.AddInstruction(SpirvOp.UDiv, _uintType,
                lane, UInt(_waveLaneCount));
            var waveBase = _module.AddInstruction(SpirvOp.IMul, _uintType,
                wave, UInt(_waveLaneCount));
            var waveVertices = UnsignedMinimum(SaturatingSubtract(vertices, waveBase),
                UInt(_waveLaneCount));
            var wavePrimitives = UnsignedMinimum(SaturatingSubtract(primitives, waveBase),
                UInt(_waveLaneCount));
            var waveCount = (_localSizeX + _waveLaneCount - 1) / _waveLaneCount;
            var waveInfo = BitwiseOr(
                ShiftLeftLogical(wave, UInt(24)),
                ShiftLeftLogical(UInt(waveCount), UInt(28)));
            StoreS(3, BitwiseOr(waveInfo, BitwiseOr(waveVertices,
                ShiftLeftLogical(wavePrimitives, UInt(8)))));
            // The thread group's vertex and primitive counts, as the vertex route stores them in s2.
            StoreS(2, BitwiseOr(ShiftLeftLogical(vertices, UInt(12)), ShiftLeftLogical(primitives, UInt(22))));

            var first = Multiply(lane, UInt(primitiveVertexStep));
            var instancePrimitive = lane;
            if (mesh.InputTriangleStrip)
            {
                var primitiveInstance = WhenPacked(Divide(lane, instancePrimitives), UInt(0));
                instancePrimitive = _module.AddInstruction(SpirvOp.ISub, _uintType, lane, Multiply(primitiveInstance, instancePrimitives));
                first = IAdd(Multiply(primitiveInstance, instanceVertices), instancePrimitive);
            }
            var second = mesh.InputPointList ? UInt(0) : IAdd(first, UInt(1));
            var third = mesh.InputPointList || mesh.InputLineList ? UInt(0) : IAdd(first, UInt(2));
            if (mesh.InputTriangleStrip)
            {
                var odd = IsNotZero(BitwiseAnd(IAdd(primitiveStart, instancePrimitive), UInt(1)));
                var originalFirst = first;
                first = _module.AddInstruction(SpirvOp.Select, _uintType, odd, second, first);
                second = _module.AddInstruction(SpirvOp.Select, _uintType, odd, originalFirst, second);
            }
            if (mesh.IndexGroups)
            {
                var corners = DeclarePrivateValue(_uintType);
                Store(corners, UInt(0));
                EmitConditional(LogicalAnd(grouped, _module.AddInstruction(SpirvOp.ULessThan, _boolType, lane, primitives)), () =>
                    Store(corners, RecordWord(IAdd(IAdd(sharedVertexCapacity, UInt(1)), lane))));
                uint Corner(uint index) => _module.AddInstruction(SpirvOp.BitFieldUExtract, _uintType, Load(_uintType, corners), UInt(index * 8), UInt(8));
                first = WhenGrouped(Corner(0), first);
                second = WhenGrouped(Corner(1), second);
                third = WhenGrouped(Corner(2), third);
            }

            // Packed GS input offsets are in units of the programmed ESGS ring item size.
            var itemSize = UInt(mesh.ExportRingItemSize);
            uint ScaleOffset(uint index) => _module.AddInstruction(SpirvOp.IMul, _uintType, index, itemSize);
            var firstOffset = BitwiseAnd(ScaleOffset(first), UInt(0xFFFF));
            var secondOffset = ScaleOffset(second);
            var thirdOffset = BitwiseAnd(ScaleOffset(third), UInt(0xFFFF));
            StoreV(0, BitwiseOr(firstOffset, ShiftLeftLogical(secondOffset, UInt(16))), guardWithExec: false);
            StoreV(1, thirdOffset, guardWithExec: false);
            var vertexOrdinal = IAdd(vertexStart, instanceVertex);
            var vertexIndex = DeclarePrivateValue(_uintType);
            Store(vertexIndex, IAdd(firstVertex, vertexOrdinal));
            var indexed = IsNotZero(Load(_uintType, parameters[3]));
            var inputActive = _module.AddInstruction(SpirvOp.ULessThan, _boolType, lane, vertices);
            EmitConditional(LogicalAnd(indexed, inputActive), () =>
            {
                var address = Pair64(Load(_uintType, parameters[4]), Load(_uintType, parameters[5]));
                var shortIndices = _module.AddInstruction(SpirvOp.IEqual, _boolType, Load(_uintType, parameters[3]), UInt(2));
                var elementBytes = _module.AddInstruction(SpirvOp.Select, _uintType, shortIndices, UInt(2), UInt(4));
                var elementAddress = IAdd64(address, _module.AddInstruction(SpirvOp.IMul, _ulongType, Widen(vertexOrdinal), Widen(elementBytes)));
                if (mesh.IndexGroups)
                {
                    elementAddress = _module.AddInstruction(SpirvOp.Select, _ulongType, grouped,
                        IAdd64(groupRecord, Widen(Multiply(IAdd(lane, UInt(1)), UInt(4)))), elementAddress);
                }

                var word = _module.AddInstruction(SpirvOp.Load, _uintType, DeviceWordPointer(
                    _module.AddInstruction(SpirvOp.BitwiseAnd, _ulongType, elementAddress, ULong(~3ul))), 2u, 4u);
                var halfShift = Multiply(BitwiseAnd(_module.AddInstruction(SpirvOp.UConvert, _uintType, elementAddress), UInt(2)), UInt(8));
                var shortIndex = _module.AddInstruction(SpirvOp.BitFieldUExtract, _uintType, word, halfShift, UInt(16));
                Store(vertexIndex, IAdd(firstVertex, _module.AddInstruction(SpirvOp.Select, _uintType, shortIndices, shortIndex, word)));
            });
            StoreV(5, Load(_uintType, vertexIndex), guardWithExec: false);
            StoreV(8, IAdd(firstInstance, IAdd(groupFirstInstance, vertexInstance)), guardWithExec: false);
        }

        // A draw parameter of a task-launched draw. The payload holds the first three and the packed instances (SpirvMeshTask),
        // and the index buffer of an indexed draw; the others are 0.
        private uint TaskPayloadParameter(int index) => SpirvMeshTask.PayloadMember(index, _request.Mesh!.Value.TaskIndexed) is { } member
            ? Load(_uintType, _module.AddInstruction(SpirvOp.AccessChain,
                _module.TypePointer(SpirvStorageClass.TaskPayloadWorkgroupExt, _uintType), _meshTaskPayload, UInt(member)))
            : UInt(0);

        private uint SaturatingSubtract(uint value, uint decrement) =>
            _module.AddInstruction(SpirvOp.Select, _uintType,
                _module.AddInstruction(SpirvOp.ULessThan, _boolType, value, decrement),
                UInt(0), _module.AddInstruction(SpirvOp.ISub, _uintType, value, decrement));

        private uint UnsignedMinimum(uint first, uint second) =>
            _module.AddInstruction(SpirvOp.Select, _uintType,
                _module.AddInstruction(SpirvOp.ULessThan, _boolType, first, second),
                first, second);

        private bool TryEmitMeshAllocation(Gen5ShaderInstruction instruction, out string error)
        {
            error = string.Empty;
            var message = instruction.Words[0] & 0xFu;
            if (message != 9)
            {
                error = $"The mesh shader uses an unsupported send message: message={message}.";
                return false;
            }

            var allocation = LoadS(M0ScalarRegister);
            var vertices = _module.AddInstruction(SpirvOp.BitFieldUExtract, _uintType,
                allocation, UInt(0), UInt(10));
            var primitives = _module.AddInstruction(SpirvOp.BitFieldUExtract, _uintType,
                allocation, UInt(12), UInt(11));
            EmitConditional(_module.AddInstruction(SpirvOp.IEqual, _boolType,
                MeshInvocationIndex(), UInt(0)), () =>
            {
                Store(MeshArrayElement(_meshAllocation, _uintType, UInt(0), SpirvStorageClass.Workgroup), vertices);
                Store(MeshArrayElement(_meshAllocation, _uintType, UInt(1), SpirvStorageClass.Workgroup), primitives);
            });
            return true;
        }

        private bool TryEmitMeshExport(Gen5ShaderInstruction instruction, Gen5ExportControl export,
            out string error)
        {
            error = string.Empty;
            if (export.Target == 20)
            {
                StoreConditional(_meshPrimitiveValue, LoadV(instruction.Sources[0].Value), _uintType);
                return true;
            }

            if (export.Target is >= 13 and < 16)
            {
                var lane = MeshInvocationIndex();
                for (var component = 0u; component < 4; component++)
                {
                    if ((export.EnableMask & (1u << (int)component)) == 0)
                    {
                        continue;
                    }

                    var output = DecodePositionExportComponent(
                        _request.PositionExportControl, export.Target - 12, component);
                    if (!output.Layer && !output.PointSize && !output.Viewport &&
                        output.ClipDistance == uint.MaxValue && output.CullDistance == uint.MaxValue)
                    {
                        continue;
                    }

                    if (output.Layer || output.Viewport)
                    {
                        var raw = export.Compressed
                            ? Bitcast(_uintType, LoadCompressedExportComponent(instruction, (int)component))
                            : LoadV(instruction.Sources[(int)component].Value);
                        var valid = _module.AddInstruction(SpirvOp.ULessThan, _boolType,
                            lane, UInt(_request.Mesh!.Value.OutputVertexCapacity));
                        EmitConditional(LogicalAnd(valid, Load(_boolType, _exec)), () =>
                            Store(MeshArrayElement(_meshLayerViewportValues, _uintType, lane,
                                SpirvStorageClass.Workgroup), raw));
                    }
                    else
                    {
                        var componentValue = export.Compressed ? LoadCompressedExportComponent(instruction, (int)component)
                            : Bitcast(_floatType, LoadV(instruction.Sources[(int)component].Value));
                        if (output.PointSize)
                            StoreConditional(MeshAuxiliaryValue(_meshPointSize), componentValue, _floatType);
                        if (output.ClipDistance != uint.MaxValue)
                            StoreConditional(MeshArrayElement(MeshAuxiliaryValue(_meshClipDistances), _floatType,
                                UInt(output.ClipDistance), SpirvStorageClass.Private), componentValue, _floatType);
                        if (output.CullDistance != uint.MaxValue)
                            StoreConditional(MeshArrayElement(MeshAuxiliaryValue(_meshCullDistances), _floatType,
                                UInt(output.CullDistance), SpirvStorageClass.Private), componentValue, _floatType);
                    }
                }
                return true;
            }

            uint destination;
            if (export.Target == 12)
            {
                destination = _meshPositionValue;
            }
            else if (export.Target is >= 32 and < 64 &&
                     _meshParameters.TryGetValue(export.Target - 32, out var parameter))
            {
                destination = parameter.Value;
            }
            else if (export.Target is >= 32 and < 64 && _request.MeshOutputLocationMask.HasValue)
            {
                return true;
            }
            else
            {
                error = $"The mesh shader has an unsupported export: target={export.Target}.";
                return false;
            }

            if (export.Target >= 32 && IsPackedParameter(export.Target - 32))
                return TryEmitPackedParameterExport(instruction, export, destination, out error);

            var components = new uint[4];
            for (var component = 0; component < 4; component++)
            {
                components[component] = (export.EnableMask & (1u << component)) != 0
                    ? export.Compressed
                        ? LoadCompressedExportComponent(instruction, component)
                        : Bitcast(_floatType, LoadV(instruction.Sources[component].Value))
                    : Float(component == 3 ? 1f : 0f);
            }
            var value = _module.AddInstruction(SpirvOp.CompositeConstruct, _vec4Type, components);
            if (export.Target == 12 && _request.ClipSpace.Enabled)
            {
                value = ConvertPositionToClipSpace(value);
            }
            StoreConditional(destination, value, _vec4Type);
            return true;
        }

        private void CommitMeshOutputs()
        {
            EmitWave64Barrier();
            if (_meshLocalDataSlot != 0) ReleaseMeshLocalDataSlot();
            var mesh = _request.Mesh!.Value;
            var vertices = Load(_uintType, MeshArrayElement(_meshAllocation, _uintType,
                UInt(0), SpirvStorageClass.Workgroup));
            var primitives = Load(_uintType, MeshArrayElement(_meshAllocation, _uintType,
                UInt(1), SpirvStorageClass.Workgroup));
            vertices = _module.AddInstruction(SpirvOp.Select, _uintType,
                _module.AddInstruction(SpirvOp.ULessThan, _boolType,
                    vertices, UInt(mesh.OutputVertexCapacity)), vertices, UInt(mesh.OutputVertexCapacity));
            primitives = _module.AddInstruction(SpirvOp.Select, _uintType,
                _module.AddInstruction(SpirvOp.ULessThan, _boolType,
                    primitives, UInt(mesh.OutputPrimitiveCapacity)), primitives, UInt(mesh.OutputPrimitiveCapacity));
            if (mesh.CullsByDegenerateIndices)
            {
                // Every index of a primitive is invalid without vertices, so all of them are culled: none is output,
                // as a degenerate primitive needs vertex 0.
                primitives = _module.AddInstruction(SpirvOp.Select, _uintType,
                    _module.AddInstruction(SpirvOp.IEqual, _boolType, vertices, UInt(0)), UInt(0), primitives);
            }
            _module.AddStatement(SpirvOp.SetMeshOutputsExt, vertices, primitives);

            var halves = _pairedMeshLanes ? 2 : 1;
            for (var half = 0; half < halves; half++)
            {
                if (_pairedMeshLanes) SelectMeshHalf(half);
                CommitMeshLaneOutputs(vertices, primitives);
            }
            if (_pairedMeshLanes) SelectMeshHalf(0);
        }

        private void CommitMeshLaneOutputs(uint vertices, uint primitives)
        {
            var mesh = _request.Mesh!.Value;
            var lane = MeshInvocationIndex();

            EmitConditional(_module.AddInstruction(SpirvOp.ULessThan, _boolType, lane, vertices), () =>
            {
                Store(MeshArrayElement(_meshPositionOutput, _vec4Type, lane, SpirvStorageClass.Output),
                    Load(_vec4Type, _meshPositionValue));
                CommitMeshAuxiliaryOutput(_meshPointSize, lane);
                CommitMeshAuxiliaryOutput(_meshClipDistances, lane);
                CommitMeshAuxiliaryOutput(_meshCullDistances, lane);
                foreach (var (location, (output, value)) in _meshParameters)
                {
                    var type = ParameterType(location);
                    Store(MeshArrayElement(output, type, lane, SpirvStorageClass.Output), Load(type, value));
                }
            });

            EmitConditional(_module.AddInstruction(SpirvOp.ULessThan, _boolType, lane, primitives), () =>
            {
                var packed = Load(_uintType, _meshPrimitiveValue);
                // Three 9-bit vertex indices at bits 0, 10 and 20; bit 9 of each field is that vertex's edge flag.
                uint Vertex(uint bit) => _module.AddInstruction(SpirvOp.BitFieldUExtract,
                    _uintType, packed, UInt(bit), UInt(9));
                var indices = _module.AddInstruction(SpirvOp.CompositeConstruct, _uvec3Type,
                    Vertex(0), Vertex(10), Vertex(20));
                var indicesOutput = MeshArrayElement(_meshPrimitiveIndicesOutput, _uvec3Type, lane, SpirvStorageClass.Output);
                var isCulled = _module.AddInstruction(SpirvOp.INotEqual, _boolType,
                    BitwiseAnd(packed, UInt(0x80000000)), UInt(0));
                var provoking = _module.AddInstruction(SpirvOp.CompositeExtract,
                    _uintType, indices, mesh.ProvokingVertex);
                var validProvoking = _module.AddInstruction(SpirvOp.ULessThan, _boolType,
                    provoking, vertices);
                var validIndices = validProvoking;
                for (var component = 0u; component < 3; component++)
                {
                    if (component == mesh.ProvokingVertex) continue;
                    var index = _module.AddInstruction(SpirvOp.CompositeExtract,
                        _uintType, indices, component);
                    validIndices = LogicalAnd(validIndices,
                        _module.AddInstruction(SpirvOp.ULessThan, _boolType, index, vertices));
                }
                var culled = _module.AddInstruction(SpirvOp.LogicalOr, _boolType, isCulled,
                    _module.AddInstruction(SpirvOp.LogicalNot, _boolType, validIndices));
                if (mesh.CullsByDegenerateIndices)
                {
                    // A primitive whose three indices name one vertex has no area and covers no sample.
                    Store(indicesOutput, _module.AddInstruction(SpirvOp.Select, _uvec3Type, culled,
                        _module.ConstantNull(_uvec3Type), indices));
                }
                else
                {
                    Store(indicesOutput, indices);
                    Store(MeshArrayElement(_meshCullOutput, _boolType, lane, SpirvStorageClass.Output), culled);
                }
                if (_meshLayerViewportValues != 0)
                {
                    var safeIndex = _module.AddInstruction(SpirvOp.Select, _uintType, validProvoking, provoking, UInt(0));
                    var value = Load(_uintType, MeshArrayElement(_meshLayerViewportValues, _uintType, safeIndex,
                        SpirvStorageClass.Workgroup));
                    value = _module.AddInstruction(SpirvOp.Select, _uintType, validProvoking, value, UInt(0));
                    if (_meshLayerOutput != 0)
                    {
                        Store(MeshArrayElement(_meshLayerOutput, _uintType, lane, SpirvStorageClass.Output),
                            BitwiseAnd(value, UInt(0x7ff)));
                    }
                    if (_meshViewportOutput != 0)
                    {
                        Store(MeshArrayElement(_meshViewportOutput, _uintType, lane, SpirvStorageClass.Output),
                            ExtractViewportIndex(value));
                    }
                }
            });
        }

        private uint MeshArrayElement(uint array, uint elementType, uint index,
            SpirvStorageClass storage) =>
            _module.AddInstruction(SpirvOp.AccessChain,
                _module.TypePointer(storage, elementType), array, index);
    }
}
