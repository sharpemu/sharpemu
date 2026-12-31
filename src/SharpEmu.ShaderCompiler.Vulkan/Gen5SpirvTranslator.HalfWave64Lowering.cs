// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        // A lane-local wave64 program runs as two independent halves, one guest lane per invocation: its module is about
        // half the size of paired lanes and compiles in about half the time, while each half repeats the scalar work.
        // SHARPEMU_WAVE64_LANE_LOCAL=0 keeps paired lanes.
        private static readonly bool LaneLocalWave64Enabled = !string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_WAVE64_LANE_LOCAL"), "0", StringComparison.Ordinal);

        private uint _halfWaveBranchPc = NoBranchPc;
        private const uint NoBranchPc = uint.MaxValue;

        private bool CanRunHalfWaves(
            ShaderCompileRequest request,
            int[] physicalAxisOfLogical,
            out Ir.Gen5CooperativeHalvesPlan? cooperation)
        {
            cooperation = null;
            if (!LaneLocalWave64Enabled ||
                physicalAxisOfLogical is not [0, 1, 2])
            {
                return false;
            }

            var sharedFlatPcs = request.Memory.Entries
                .Where(static memory => memory.AddressSpace is FlatAddressSpace.Shared or FlatAddressSpace.SharedOrPrivate)
                .Select(static memory => memory.Pc)
                .ToHashSet();
            var threads = (ulong)_localSizeX * _localSizeY * _localSizeZ;
            var partial = EmulatedWave64Lowering.GroupCanBePartial(this, threads);
            var completeWaves = !partial && _physicalGroupAxisOfLogical is [0, 1, 2] && !request.Program.TessellationRegisters.LocalDataRing
                ? (uint)(threads / 64) : 0;
            var singleWaveLds = request.EnableWave64PrivateSpills && completeWaves == 1 ? Math.Min(request.LocalDataShareDwords, LdsDwordCount) : 0;
            var laneSpills = FindLaneSpills();
            if (Ir.Gen5WaveLaneLocalAnalysis.Prove(request.Program, sharedFlatPcs, singleWaveLds, cooperative: false, launchesEveryLane: true,
                out _, out _, completeWaves, laneSpills))
            {
                return true;
            }

            if (threads == 64 && (request.SubgroupVotesAsBallots || completeWaves == 1) &&
                Ir.Gen5WaveLaneLocalAnalysis.Prove(request.Program, sharedFlatPcs, singleWaveLds, cooperative: true, !partial,
                    out var plan, out _, completeWaves, laneSpills))
            {
                cooperation = plan;
                return true;
            }

            return false;
        }

        private bool KeepsEmptyHalf => UsesHalfWaveSubgroups &&
            (_canExpandLaunchMask || _waveLowering is HalfWave64Lowering { Cooperates: true } &&
                EmulatedWave64Lowering.GroupCanBePartial(this, HalfWaveThreadCount));

        private bool UsesHalfWaveSubgroups => _waveLowering is HalfWave64Lowering && UsesSubgroupOperations();

        private uint HalfWaveThreadCount => checked(_localSizeX * _localSizeY * _localSizeZ);

        private uint HalfWaveLocalIndex() =>
            IAdd(ShiftLeftLogical(Load(_uintType, _subgroupIdInput), UInt(5)), Load(_uintType, _subgroupInvocationIdInput));

        private uint HalfWaveLocalCoordinates(uint index)
        {
            if (_localSizeY == 1 && _localSizeZ == 1)
            {
                return _module.AddInstruction(SpirvOp.CompositeConstruct, _uvec3Type, index, UInt(0), UInt(0));
            }

            var (x, row) = SplitHalfWaveIndex(index, _localSizeX);
            var (y, z) = _localSizeZ == 1 ? (row, UInt(0)) : SplitHalfWaveIndex(row, _localSizeY);
            return _module.AddInstruction(SpirvOp.CompositeConstruct, _uvec3Type, x, y, z);
        }

        private (uint Component, uint Remaining) SplitHalfWaveIndex(uint index, uint size)
        {
            if (size == 1)
            {
                return (UInt(0), index);
            }

            return BitOperations.IsPow2(size)
                ? (BitwiseAnd(index, UInt(size - 1)), ShiftRightLogical(index, UInt((uint)BitOperations.Log2(size))))
                : (_module.AddInstruction(SpirvOp.UMod, _uintType, index, UInt(size)),
                    _module.AddInstruction(SpirvOp.UDiv, _uintType, index, UInt(size)));
        }

        private bool ReadsLanesThroughBallot =>
            _waveLowering is HalfWave64Lowering && _subgroupInvocationIdInput != 0;

        // SCC of a 64-bit logical operation. Where the halves of a wave decide a branch by it, each looks at the word of its own
        // lanes only: the other word can be anything (BothHalvesOfOwnBallot).
        private uint ScalarConditionOf(Gen5ShaderInstruction instruction, uint value)
        {
            if (_waveLowering is not HalfWave64Lowering halves || !halves.MakesLaneCondition(instruction.Pc)) return IsNotZero64(value);
            var upper = IsNotZero(BitwiseAnd(Load(_uintType, _subgroupIdInput), UInt(1)));
            return IsNotZero(SelectU(upper, Narrow(ShiftRightLogical64(value, ULong(32))), Narrow(value)));
        }

        private uint BranchedScalarCondition()
        {
            var condition = Load(_boolType, _scc);
            return _waveLowering is HalfWave64Lowering halves ? halves.ConditionOfWave(condition) : condition;
        }

        private uint IsSubgroupLaneReadable(uint targetLane)
        {
            _module.AddCapability(SpirvCapability.GroupNonUniformBallot);
            var readable = _module.AddInstruction(
                SpirvOp.GroupNonUniformBallot,
                _uvec4Type,
                UInt(3),
                Load(_boolType, _exec));
            return _module.AddInstruction(
                SpirvOp.GroupNonUniformBallotBitExtract,
                _boolType,
                UInt(3),
                readable,
                BitwiseAnd(targetLane, UInt(31)));
        }

        private sealed class HalfWave64Lowering : IWaveLowering
        {
            private const uint ExchangeBankDwords = 4;
            private const uint ExchangeDwords = 2 * ExchangeBankDwords;

            private readonly CompilationContext _context;
            private readonly Ir.Gen5CooperativeHalvesPlan? _cooperation;
            private uint _exchange;
            private uint _exchangeElementPointer;
            private uint _exchangeBank;
            private uint _emittingPc = NoBranchPc;

            public HalfWave64Lowering(CompilationContext context, Ir.Gen5CooperativeHalvesPlan? cooperation)
            {
                _context = context;
                _cooperation = cooperation;
            }

            public bool Cooperates => _cooperation is not null;

            public uint SharedExchangeBytes => Cooperates ? ExchangeDwords * sizeof(uint) : 0;

            public bool RequiresCrossSubgroupSynchronization => false;

            public uint ReserveLdsDwords(uint guestDwordCount) => guestDwordCount;

            public void DeclareResources()
            {
                if (!Cooperates)
                {
                    return;
                }

                var module = _context._module;
                _exchangeElementPointer = module.TypePointer(SpirvStorageClass.Workgroup, _context._uintType);
                _exchange = module.AddGlobalVariable(
                    module.TypePointer(SpirvStorageClass.Workgroup, module.TypeArray(_context._uintType, ExchangeDwords)),
                    SpirvStorageClass.Workgroup);
                module.AddName(_exchange, "waveHalvesExchange");
                _context._interfaces.Add(_exchange);
            }

            public void DeclareFunctionResources()
            {
                if (Cooperates)
                {
                    _exchangeBank = _context.DeclareFunctionUint(_context.UInt(0));
                    _context._module.AddName(_exchangeBank, "waveHalvesExchangeBank");
                }
            }

            public void BeginBlock() { }

            public void BeforeInstruction(Gen5ShaderInstruction instruction)
            {
                _emittingPc = instruction.Pc;
                if (_cooperation is null) return;
                if (_cooperation.Meetings.Contains(_emittingPc)) MeetOtherHalf();
                if (!_cooperation.MaskReads.TryGetValue(_emittingPc, out var pairs)) return;

                // Each half owns one word of the mask, even when both words hold its ballot.
                var context = _context;
                foreach (var pair in pairs)
                {
                    var bank = TakeExchangeBank();
                    var low = context.LoadS(pair);
                    var high = context.LoadS(pair + 1);
                    PublishFromHalf(half => context.Store(ExchangePointer(bank, half),
                        context._module.AddInstruction(SpirvOp.Select, context._uintType, context.IsNotZero(half), high, low)));
                    context.StoreJoinedMaskWord(pair, LoadExchanged(bank, context.UInt(0)));
                    context.StoreJoinedMaskWord(pair + 1, LoadExchanged(bank, context.UInt(1)));
                }
            }

            public void EndBlock() { }

            private bool ReadsWave => _cooperation is { } plan && plan.WaveReads.Contains(_emittingPc);

            private bool DecidesByWave =>
                _cooperation is { } plan && _context._halfWaveBranchPc != NoBranchPc &&
                plan.WaveBranches.Contains(_context._halfWaveBranchPc);

            public bool MakesLaneCondition(uint pc) => _cooperation?.LaneConditions.Contains(pc) == true;

            public uint ConditionOfWave(uint condition) => DecidesByWave ? AnyInWave(condition) : condition;

            private uint TakeExchangeBank()
            {
                var context = _context;
                var bank = context.Load(context._uintType, _exchangeBank);
                context.Store(_exchangeBank, context.BitwiseXor(bank, context.UInt(ExchangeBankDwords)));
                return bank;
            }

            private uint ExchangePointer(uint bank, uint slot) =>
                _context._module.AddInstruction(
                    SpirvOp.AccessChain, _exchangeElementPointer, _exchange, _context.IAdd(bank, slot));

            private uint LoadExchanged(uint bank, uint slot) =>
                _context.Load(_context._uintType, ExchangePointer(bank, slot));

            private void PublishFromHalf(Action<uint> publish)
            {
                var context = _context;
                var half = context.BitwiseAnd(context.Load(context._uintType, context._subgroupIdInput), context.UInt(1));
                var leads = context._module.AddInstruction(
                    SpirvOp.IEqual,
                    context._boolType,
                    context.Load(context._uintType, context._subgroupInvocationIdInput),
                    context.UInt(0));
                context.EmitConditional(leads, () => publish(half));
                MeetOtherHalf();
            }

            private void MeetOtherHalf() => _context.EmitWave64Barrier();

            private uint ActiveLanesOfHalf()
            {
                var context = _context;
                var ballot = context._module.AddInstruction(
                    SpirvOp.GroupNonUniformBallot,
                    context._uvec4Type,
                    context.UInt(3),
                    context.Load(context._boolType, context._exec));
                return context._module.AddInstruction(SpirvOp.CompositeExtract, context._uintType, ballot, 0);
            }

            private uint AnyInWave(uint condition)
            {
                var context = _context;
                var ballot = context._module.AddInstruction(
                    SpirvOp.GroupNonUniformBallot, context._uvec4Type, context.UInt(3), condition);
                var lanes = context._module.AddInstruction(SpirvOp.CompositeExtract, context._uintType, ballot, 0);
                var bank = TakeExchangeBank();
                PublishFromHalf(half => context.Store(ExchangePointer(bank, half), lanes));
                return context.IsNotZero(context.BitwiseOr(
                    LoadExchanged(bank, context.UInt(0)), LoadExchanged(bank, context.UInt(1))));
            }

            private uint FirstActiveInWave(uint value)
            {
                var context = _context;
                var active = ActiveLanesOfHalf();
                var hasActive = context.IsNotZero(active);
                var first = context._module.AddInstruction(
                    SpirvOp.Select, context._uintType, hasActive, context.Ext(73, context._uintType, active), context.UInt(0));
                var halfValue = context._module.AddInstruction(
                    SpirvOp.GroupNonUniformBroadcast, context._uintType, context.UInt(3), value, first);
                var bank = TakeExchangeBank();
                PublishFromHalf(half =>
                {
                    context.Store(ExchangePointer(bank, half), halfValue);
                    context.Store(ExchangePointer(bank, context.IAdd(half, context.UInt(2))), active);
                });
                var lowerActive = context.IsNotZero(LoadExchanged(bank, context.UInt(2)));
                var upperActive = context.IsNotZero(LoadExchanged(bank, context.UInt(3)));
                return context._module.AddInstruction(
                    SpirvOp.Select,
                    context._uintType,
                    context.LogicalAnd(context.LogicalNot(lowerActive), upperActive),
                    LoadExchanged(bank, context.UInt(1)),
                    LoadExchanged(bank, context.UInt(0)));
            }

            public void InitializeMasks()
            {
                var context = _context;
                if (context._subgroupInvocationIdInput != 0)
                {
                    StoreWaveMask(106, context._module.ConstantBool(false));
                    StoreWaveMask(126, context._module.ConstantBool(true));
                    return;
                }

                context.StoreS64(106, context._module.Constant64(context._ulongType, 0));
                context.StoreS64(126, context._module.Constant64(context._ulongType, 1));
            }

            public uint BooleanToWaveMask(uint condition)
            {
                var context = _context;
                if (context._subgroupInvocationIdInput == 0)
                {
                    return context._module.AddInstruction(
                        SpirvOp.Select,
                        context._ulongType,
                        condition,
                        CurrentLaneBit(),
                        context._module.Constant64(context._ulongType, 0));
                }

                var ballot = context._module.AddInstruction(
                    SpirvOp.GroupNonUniformBallot,
                    context._uvec4Type,
                    context.UInt(3),
                    condition);
                var low = context._module.AddInstruction(SpirvOp.CompositeExtract, context._uintType, ballot, 0);
                var widened = context._module.AddInstruction(SpirvOp.UConvert, context._ulongType, low);
                // Both words, for the reason given at EmulatedWave64Lowering.BothHalvesOfOwnBallot.
                return context.BitwiseOr64(widened, context.ShiftLeftLogical64(widened, context._module.Constant64(context._ulongType, 32)));
            }

            public uint SubgroupAny(uint condition) =>
                _context._subgroupInvocationIdInput == 0
                    ? condition
                    : _context.SubgroupVoteAny(condition);

            public uint CurrentLaneBit()
            {
                var context = _context;
                if (context._subgroupInvocationIdInput == 0)
                {
                    return context._module.Constant64(context._ulongType, 1);
                }

                return context.ShiftLeftLogical64(
                    context._module.Constant64(context._ulongType, 1),
                    context._module.AddInstruction(SpirvOp.UConvert, context._ulongType, context.GuestWaveLane()));
            }

            public uint BroadcastFirstActive(uint value)
            {
                var context = _context;
                if (context._subgroupInvocationIdInput == 0)
                {
                    return value;
                }

                if (ReadsWave)
                {
                    return FirstActiveInWave(value);
                }

                var activeLanes = context._module.AddInstruction(
                    SpirvOp.GroupNonUniformBallot,
                    context._uvec4Type,
                    context.UInt(3),
                    context.Load(context._boolType, context._exec));
                var activeLow = context._module.AddInstruction(SpirvOp.CompositeExtract, context._uintType, activeLanes, 0);
                var firstActiveLane = context._module.AddInstruction(
                    SpirvOp.Select,
                    context._uintType,
                    context._module.AddInstruction(SpirvOp.IEqual, context._boolType, activeLow, context.UInt(0)),
                    context.UInt(0),
                    context.Ext(73, context._uintType, activeLow));
                return context._module.AddInstruction(
                    SpirvOp.GroupNonUniformBroadcast,
                    context._uintType,
                    context.UInt(3),
                    value,
                    firstActiveLane);
            }

            public uint BroadcastLane(uint value, uint lane)
            {
                if (!ReadsWave)
                {
                    throw new InvalidOperationException("a half-wave program reads no other lane");
                }

                var context = _context;
                var bank = TakeExchangeBank();
                var selected = context._module.AddInstruction(
                    SpirvOp.IEqual, context._boolType, context.GuestWaveLane(), lane);
                context.EmitConditional(selected, () => context.Store(ExchangePointer(bank, context.UInt(0)), value));
                MeetOtherHalf();
                return LoadExchanged(bank, context.UInt(0));
            }

            public uint BroadcastValue(uint writer, uint value, uint lane) =>
                throw new InvalidOperationException("a half-wave program writes no other lane");

            public uint WaveMaskAny(uint register, uint laneActive)
            {
                var active = _context.Load(_context._boolType, laneActive);
                return DecidesByWave ? AnyInWave(active) : SubgroupAny(active);
            }

            public uint CurrentExecMask() =>
                BooleanToWaveMask(_context.Load(_context._boolType, _context._exec));

            public uint NormalizeExecMask(uint mask) => mask;

            public void StoreWaveMask(uint register, uint condition) =>
                _context.StoreS64(register, BooleanToWaveMask(condition));
        }
    }
}
