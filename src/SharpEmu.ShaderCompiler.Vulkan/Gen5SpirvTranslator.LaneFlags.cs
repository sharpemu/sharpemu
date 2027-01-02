// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Ir;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        // Only maximal reconvergence keeps lanes together when a flag replaces a ballot.
        private bool UsesLaneFlags => _laneFlagWrites is not null;

        // In a partial group a mask word can include lanes that never launched.
        private bool ReadsMaskWords => UsesLaneFlags && _waveLaneCount == 32 &&
            !EmulatedWave64Lowering.GroupCanBePartial(this, (ulong)_localSizeX * _localSizeY * _localSizeZ, waveLanes: 32);

        private IReadOnlyDictionary<uint, UInt128>? _laneFlagWrites;
        private IReadOnlyDictionary<uint, IReadOnlyList<uint>>? _laneSkips;
        private HashSet<uint>? _runByEveryLane;
        private UInt128 _entryLaneFlags;
        private readonly Dictionary<uint, uint> _laneFlags = [];
        private readonly Dictionary<uint, uint> _madeLaneFlags = [];
        private UInt128 _keptLaneFlags;

        private static bool HasFlag(UInt128 flags, uint register) => ((flags >> (int)register) & UInt128.One) != 0;

        private void DeclareLaneFlags(Func<bool, uint> declareFlag)
        {
            if (!_request.MaximalReconvergence || _stage != Gen5SpirvStage.Compute ||
                (_waveLaneCount != 32 && !UsesHalfWaveSubgroups) ||
                _pairedLanes || _linked || _hasIndirectControlFlow || _subgroupInvocationIdInput == 0 ||
                Gen5LaneFlagAnalysis.Analyze(_request.Program, out _entryLaneFlags, _waveLaneCount == 64) is not { } writes)
            {
                return;
            }

            _laneFlagWrites = writes;
            // A vote would miss lanes that skipped the region. Only full waves read the mask word directly.
            if (ReadsMaskWords && _sharedCalls is null && ObservationPlan() is { } guards)
            {
                var slots = _laneSpillSlots.Keys.Take(Gen5LaneSkipAnalysis.SpillCount).Select(static (slot, index) => (slot, index))
                    .ToDictionary(static entry => entry.slot, static entry => entry.index);
                var spills = FindLaneSpills().Where(spill => slots.ContainsKey(spill.Value))
                    .ToDictionary(static spill => spill.Key, spill => slots[spill.Value]);
                _laneSkips = Gen5LaneSkipAnalysis.Analyze(_request.Program, guards, spills, AcquireWaits);
            }

            _laneFlags[106] = _vcc;
            _laneFlags[126] = _exec;
            var flags = writes.Values.Aggregate(_entryLaneFlags, static (all, kept) => all | kept);
            for (var register = 0u; register < 128; register++)
            {
                if (HasFlag(flags, register) && !_laneFlags.ContainsKey(register))
                {
                    var flag = declareFlag(false);
                    _interfaces.Add(flag);
                    _laneFlags[register] = flag;
                }
            }
        }

        private void InitializeLaneFlags()
        {
            foreach (var (register, flag) in _laneFlags)
            {
                if (HasFlag(_entryLaneFlags, register)) Store(flag, _waveLaneCount == 32 ? IsCurrentLaneSet(Widen(LoadS(register))) : IsLaneSetInMaskRegisters(register));
            }
        }

        // Capture the source flags before any overlapping destination is written.
        private void MakeLaneFlags(Gen5ShaderInstruction instruction)
        {
            _madeLaneFlags.Clear();
            _keptLaneFlags = _laneFlagWrites?.GetValueOrDefault(instruction.Pc) ?? 0;
            if (_keptLaneFlags == 0 || Gen5LaneFlagAnalysis.MaskOperation(instruction.Opcode, _waveLaneCount == 64) is not { } operation)
            {
                return;
            }

            var saves = operation.EndsWith("Saveexec", StringComparison.Ordinal);
            var writesExec = saves || operation.EndsWith("Wrexec", StringComparison.Ordinal);
            var exec = writesExec ? Load(_boolType, _exec) : 0;
            var left = LaneFlag(instruction, 0);
            var right = writesExec ? exec : instruction.Sources.Count > 1 ? LaneFlag(instruction, 1) : 0;
            var made = operation.Replace("Saveexec", "", StringComparison.Ordinal).Replace("Wrexec", "", StringComparison.Ordinal) switch
            {
                "Mov" => left,
                "Not" => LogicalNot(left),
                "And" => LogicalAnd(left, right),
                "Andn1" => LogicalAnd(LogicalNot(left), right),
                "Andn2" => LogicalAnd(left, LogicalNot(right)),
                "Or" => LogicalOr(left, right),
                "Orn1" => LogicalOr(LogicalNot(left), right),
                "Orn2" => LogicalOr(left, LogicalNot(right)),
                "Xor" => _module.AddInstruction(SpirvOp.LogicalNotEqual, _boolType, left, right),
                "Nand" => LogicalNot(LogicalAnd(left, right)),
                "Nor" => LogicalNot(LogicalOr(left, right)),
                "Xnor" => LogicalNot(_module.AddInstruction(SpirvOp.LogicalNotEqual, _boolType, left, right)),
                _ => _module.AddInstruction(SpirvOp.Select, _boolType, Load(_boolType, _scc), left, right),
            };
            _madeLaneFlags[instruction.Destinations[0].Value] = saves ? exec : made;
            if (writesExec) _madeLaneFlags[126] = made;
        }

        private uint LaneFlag(Gen5ShaderInstruction instruction, int source)
        {
            var operand = instruction.Sources[source];
            return UsesLaneFlags && operand is { Kind: Gen5OperandKind.EncodedConstant, Value: 128 or 193 } ? _module.ConstantBool(operand.Value == 193)
                : UsesLaneFlags && operand.Kind == Gen5OperandKind.ScalarRegister && _laneFlags.TryGetValue(operand.Value, out var flag) ? Load(_boolType, flag)
                : _pairedLanes && operand is { Kind: Gen5OperandKind.ScalarRegister, Value: <= 106 or 126 } ? IsPairedLaneSet(LoadS(operand.Value + (uint)_laneHalf))
                : IsCurrentLaneSet(_waveLaneCount == 32 ? Widen(GetRawSource(instruction, source)) : GetRawSource64(instruction, source));
        }

        // A joined word adds the other half's bits. Each lane already has its own flag.
        private void StoreJoinedMaskWord(uint register, uint value)
        {
            if (UsesLaneFlags) Store(ScalarPointer(register), value);
            else StoreS(register, value);
        }
    }
}
