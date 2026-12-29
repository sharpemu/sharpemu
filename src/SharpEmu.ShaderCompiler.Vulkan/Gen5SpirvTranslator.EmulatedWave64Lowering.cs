// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        private sealed class EmulatedWave64Lowering : IWaveLowering
        {
            private const uint ExchangeSlotCount = 4;
            private const uint ExchangeDwordCount = ExchangeSlotCount * 2;
            private const uint GuestWaveLaneCount = 64;
            // SHARPEMU_WAVE64_HALF_MASKS=1 lets a half keep only its own bits of a mask its lanes alone read
            // (Gen5Wave64HalfMaskAnalysis), leaving out that exchange. With it, a tiled light loop (one-wave compute,
            // a wave-uniform light mask visited bit by bit) ran into the dispatcher step guard instead of ending:
            // 0.4 ms paired, 21-36 ms per dispatch emulated, and 0.35 ms emulated with every mask exchanged.
            private static readonly bool HalfWaveMasks = string.Equals(
                Environment.GetEnvironmentVariable("SHARPEMU_WAVE64_HALF_MASKS"),
                "1",
                StringComparison.Ordinal);

            private readonly CompilationContext _context;
            private uint _exchange;
            private uint _exchangeElementPointer;
            private uint _exchangeOffset;
            private uint _exchangeParity;
            // Several guest waves share one workgroup. Each gets its own exchange area plus an
            // arrival counter, and its two halves meet at that counter instead of at a workgroup
            // barrier, which other waves (possibly in other blocks) would never reach.
            private readonly uint _waveCount;
            private readonly bool _multiWave;
            private readonly bool _cooperative;
            private readonly uint _waveStride;
            private uint _rendezvousEpoch;
            private uint _rendezvousArrivals;
            private uint _runningLanes;
            private uint _runningUpperLanes;
            private Ir.Gen5Wave64HalfMaskPlan? _halfMaskPlan;
            private bool _halfMaskPlanBuilt;
            private bool _synchronizeSharedMemory;
            private SharedMemoryPhase _sharedMemoryPhase;
            private uint? _emittingPc;
            private readonly bool _canBePartial;
            // Only compute and mesh invocations share a workgroup. A vertex or pixel wave64 is one host subgroup of up
            // to 32 lanes (GuestWaveLane, GraphicsHostLane) with no workgroup memory or barrier to exchange through, so
            // its masks and broadcasts come from that subgroup alone.
            private readonly bool _halfAlone;

            private enum SharedMemoryPhase { None, Read, Write }

            public EmulatedWave64Lowering(CompilationContext context)
            {
                _context = context;
                var threads = (ulong)context._localSizeX * context._localSizeY * context._localSizeZ;
                _waveCount = (uint)Math.Max((threads + GuestWaveLaneCount - 1) / GuestWaveLaneCount, 1);
                _cooperative = context._request.CooperativeWave64Workgroup;
                _multiWave = _waveCount > 1 && !_cooperative;
                _waveStride = _multiWave ? ExchangeDwordCount + 1 : ExchangeDwordCount;
                _canBePartial = context._stage == Gen5SpirvStage.Compute && GroupCanBePartial(context, threads);
                NeedsBarrierParticipants = _canBePartial && _waveCount == 1 && !_cooperative &&
                    (context.UsesLds() || context._request.Program.Instructions.Any(static i => i.Opcode == "SBarrier"));
                _halfAlone = context._stage is not (Gen5SpirvStage.Compute or Gen5SpirvStage.Mesh);
            }

            // A partial group can still have guest or LDS barriers without any explicit wave operations.
            public bool NeedsBarrierParticipants { get; }

            // A compute group runs only some of its lanes where a thread count can end inside it (a count the
            // dispatch supplies, or a fixed one that is not a multiple of the group's size on its axis), and where
            // its threads are not a whole number of waves.
            public static bool GroupCanBePartial(CompilationContext context, ulong threads, uint waveLanes = GuestWaveLaneCount)
            {
                static bool EndsInside(uint count, uint size) =>
                    count != ShaderCompileRequest.UnboundedThreadCount && count % size != 0;

                var request = context._request;
                return request.Bindings is { UsesDispatchThreadLimits: true } ||
                    threads % waveLanes != 0 ||
                    EndsInside(request.ThreadCountX, context._localSizeX) ||
                    EndsInside(request.ThreadCountY, context._localSizeY) ||
                    EndsInside(request.ThreadCountZ, context._localSizeZ);
            }

            private uint ExchangeTotalDwords => _waveCount * _waveStride;

            // ExchangeTotalDwords of a workgroup that is not cooperative, for the host's shared-memory decision.
            public static uint ExchangeDwordsFor(ulong threads)
            {
                var waves = (uint)Math.Max((threads + GuestWaveLaneCount - 1) / GuestWaveLaneCount, 1);
                return waves * (waves > 1 ? ExchangeDwordCount + 1 : ExchangeDwordCount);
            }

            public bool RequiresCrossSubgroupSynchronization => true;

            private bool UsesExchange => !_halfAlone && _context.UsesSubgroupOperations();

            public uint ReserveLdsDwords(uint guestDwordCount) =>
                UsesExchange && !_cooperative
                    ? guestDwordCount + ExchangeTotalDwords
                    : guestDwordCount;

            public uint ComputeExchangeDwords => UsesExchange
                ? ExchangeTotalDwords + (_cooperative ? _context.CooperativeWaveCount : 0)
                : 0;

            public void DeclareResources()
            {
                var context = _context;
                if (!UsesExchange)
                {
                    return;
                }

                if (context._lds != 0 && context._stage != Gen5SpirvStage.Mesh && !_cooperative)
                {
                    // Guest DS instructions can address every allocated word, including the last one.
                    _exchange = context._lds;
                    _exchangeElementPointer = context._ldsElementPointer;
                    _exchangeOffset = context._ldsDwordCount;
                    return;
                }

                // Tessellation shader data can have the same length but needs ArrayStride; workgroup arrays must not inherit it.
                var exchangeArrayType = _cooperative
                    ? context._module.TypeArrayDistinct(context._uintType, ExchangeTotalDwords)
                    : context._module.TypeArray(context._uintType, ExchangeTotalDwords);
                _exchangeElementPointer = context._module.TypePointer(SpirvStorageClass.Workgroup, context._uintType);
                _exchange = context._module.AddGlobalVariable(
                    context._module.TypePointer(SpirvStorageClass.Workgroup, exchangeArrayType),
                    SpirvStorageClass.Workgroup);
                _exchangeOffset = 0;
                context._module.AddName(_exchange, "wave64Exchange");
                context._interfaces.Add(_exchange);
                if (_cooperative)
                {
                    context.DeclareCooperativeWaveScratch();
                }
            }

            public void DeclareFunctionResources()
            {
                if (!UsesExchange)
                {
                    return;
                }

                // StartWithRunningLanes publishes the entry mask in the first bank. A faster
                // half can start the next exchange before its peer has finished reading it.
                _exchangeParity = _context.DeclareFunctionUint(_context.UInt(_canBePartial ? 1u : 0u));
                _context._module.AddName(_exchangeParity, "wave64ExchangeParity");
                if (_canBePartial && !_context._canExpandLaunchMask)
                {
                    _runningLanes = _context.DeclareFunctionUint(_context.UInt(0));
                    _runningUpperLanes = _context.DeclareFunctionUint(_context.UInt(0));
                    _context._module.AddName(_runningLanes, "wave64RunningLanes");
                }
                if (_multiWave)
                {
                    _rendezvousEpoch = _context.DeclareFunctionUint(
                        _context._module.Constant(_context._uintType, 0));
                    _context._module.AddName(_rendezvousEpoch, "wave64RendezvousEpoch");
                    if (_canBePartial && !_context._canExpandLaunchMask)
                    {
                        _rendezvousArrivals = _context.DeclareFunctionUint(_context.UInt(2));
                        _context._module.AddName(_rendezvousArrivals, "wave64RendezvousArrivals");
                    }
                }
            }

            public void InitializeMasks()
            {
                var context = _context;
                if (context._subgroupInvocationIdInput != 0)
                {
                    context.StoreS64(106, BothHalvesOfOwnBallot(context._module.ConstantBool(false)));
                    context.StoreS64(126, BothHalvesOfOwnBallot(context._module.ConstantBool(true)));
                    InitializeRendezvous();
                    return;
                }

                context.StoreS64(106, context._module.Constant64(context._ulongType, 0));
                context.StoreS64(126, context._module.Constant64(context._ulongType, 1));
            }

            // At entry every physical invocation is still present. EXEC starts as the in-bounds lanes, as a
            // partial wave does on hardware. Each half leader publishes the running lanes of its half and clears the
            // slots the half fills in later exchanges, and the lower leader of a wave without an upper half clears
            // that half's slots: a half without running lanes reads as none in every exchange, not as what an earlier
            // dispatch left there. A wave then meets at its rendezvous only with the halves that run.
            public void StartWithRunningLanes(uint running)
            {
                var context = _context;
                if (!_canBePartial || !UsesExchange || context._subgroupInvocationIdInput == 0)
                {
                    return;
                }

                var lane = context.GuestWaveLane();
                var upperHalf = context.ShiftRightLogical(lane, context.UInt(5));
                var owned = OwnHalfBallot(running);
                var area = WaveExchangeBase();
                context.EmitConditional(IsHalfWaveLeader(lane), () =>
                {
                    context.Store(ExchangePointer(area, upperHalf), owned);
                    for (var slot = 2u; slot < ExchangeDwordCount; slot += 2)
                    {
                        context.Store(ExchangePointer(area, context.IAdd(context.UInt(slot), upperHalf)), context.UInt(0));
                    }
                });
                var threads = (uint)((ulong)context._localSizeX * context._localSizeY * context._localSizeZ);
                if (!context.PadPartialWave && threads % GuestWaveLaneCount is > 0 and <= GuestWaveLaneCount / 2)
                {
                    var lastWaveLeader = context._module.AddInstruction(
                        SpirvOp.IEqual,
                        context._boolType,
                        context.Load(context._uintType, context._localInvocationIndexInput),
                        context.UInt(threads & ~(GuestWaveLaneCount - 1)));
                    context.EmitConditional(lastWaveLeader, () =>
                    {
                        for (var slot = 1u; slot < ExchangeDwordCount; slot += 2)
                        {
                            context.Store(ExchangePointer(area, context.UInt(slot)), context.UInt(0));
                        }
                    });
                }

                WorkgroupBarrier();
                var lower = context.Load(context._uintType, ExchangePointer(area, context.UInt(0)));
                var upper = context.Load(context._uintType, ExchangePointer(area, context.UInt(1)));
                if (context._canExpandLaunchMask || (!_multiWave && !_cooperative))
                {
                    // SPI supplies the initial EXEC. A live wave can enable other lanes afterwards.
                    context._partialExecAtEntry = true;
                    context.Store(context._programActive, context.IsNotZero(context.BitwiseOr(lower, upper)));
                }

                context.StoreS64(126, context.Pair64(lower, upper));
                if (_runningLanes != 0)
                {
                    context.Store(_runningLanes, lower);
                    context.Store(_runningUpperLanes, upper);
                }
                if (_rendezvousArrivals != 0)
                {
                    uint Runs(uint mask) => context._module.AddInstruction(
                        SpirvOp.Select, context._uintType, context.IsNotZero(mask), context.UInt(1), context.UInt(0));
                    context.Store(_rendezvousArrivals, context.IAdd(Runs(lower), Runs(upper)));
                }
            }

            // Whether a lane of the wave runs at all: a lane past the thread count leaves at entry.
            public uint LaneRuns(uint lane)
            {
                var context = _context;
                if (_runningLanes == 0)
                {
                    return context._module.ConstantBool(true);
                }

                var word = context._module.AddInstruction(
                    SpirvOp.Select,
                    context._uintType,
                    context._module.AddInstruction(SpirvOp.ULessThan, context._boolType, context.BitwiseAnd(lane, context.UInt(63)), context.UInt(32)),
                    context.Load(context._uintType, _runningLanes),
                    context.Load(context._uintType, _runningUpperLanes));
                return context.IsNotZero(context.BitwiseAnd(
                    context.ShiftRightLogical(word, context.BitwiseAnd(lane, context.UInt(31))),
                    context.UInt(1)));
            }

            public void BeginBlock()
            {
                _synchronizeSharedMemory = HalfMaskPlan() is null;
                _sharedMemoryPhase = SharedMemoryPhase.None;
            }

            public void BeforeInstruction(Gen5ShaderInstruction instruction)
            {
                var context = _context;
                _emittingPc = instruction.Pc;
                if (HalfMaskPlan() is { } plan)
                {
                    if (plan.ExactPairsBefore.TryGetValue(instruction.Pc, out var exactPairs))
                    {
                        EmitExactWaveMasks(exactPairs);
                    }

                    if (plan.SharedMemoryBarriersBefore.Contains(instruction.Pc))
                    {
                        Barrier();
                    }
                }

                if (!_synchronizeSharedMemory)
                {
                    return;
                }

                var nextPhase = instruction.Control is Gen5DataShareControl { Gds: false }
                    ? instruction.Opcode.StartsWith("DsRead", StringComparison.Ordinal) ? SharedMemoryPhase.Read
                    : instruction.Opcode.StartsWith("DsWrite", StringComparison.Ordinal) ? SharedMemoryPhase.Write
                    : SharedMemoryPhase.None
                    : SharedMemoryPhase.None;
                if (instruction.Opcode == "SBarrier")
                {
                    _sharedMemoryPhase = SharedMemoryPhase.None;
                }
                if (nextPhase != SharedMemoryPhase.None)
                {
                    if (_sharedMemoryPhase != SharedMemoryPhase.None && _sharedMemoryPhase != nextPhase)
                    {
                        Barrier();
                    }
                    _sharedMemoryPhase = nextPhase;
                }
            }

            public void EndBlock()
            {
                if (_synchronizeSharedMemory && _sharedMemoryPhase != SharedMemoryPhase.None)
                {
                    Barrier();
                }
            }

            public uint SubgroupAny(uint condition) =>
                _context._subgroupInvocationIdInput == 0
                    ? condition
                    : _context.IsNotZero64(BooleanToWaveMask(condition));

            public uint CurrentLaneBit()
            {
                var context = _context;
                if (context._subgroupInvocationIdInput == 0)
                {
                    return context._module.Constant64(context._ulongType, 1);
                }

                return context.ShiftLeftLogical64(
                    context._module.Constant64(context._ulongType, 1),
                    context._module.AddInstruction(
                        SpirvOp.UConvert,
                        context._ulongType,
                        context.GuestWaveLane()));
            }

            public uint BooleanToWaveMask(uint condition)
            {
                var context = _context;
                if (context._subgroupInvocationIdInput == 0)
                {
                    return context.BooleanToLaneMask(condition);
                }

                if (_halfAlone)
                {
                    return BooleanToHalfWaveMask(condition);
                }

                var lane = context.GuestWaveLane();
                var owned = OwnHalfBallot(condition);
                var exchange = BeginExchange();
                context.EmitConditional(IsHalfWaveLeader(lane), () =>
                    context.Store(ExchangePointer(exchange, context.ShiftRightLogical(lane, context.UInt(5))), owned));
                Barrier();
                return context.Pair64(
                    context.Load(context._uintType, ExchangePointer(exchange, context.UInt(0))),
                    context.Load(context._uintType, ExchangePointer(exchange, context.UInt(1))));
            }

            public uint BroadcastFirstActive(uint value)
            {
                var context = _context;
                if (context._subgroupInvocationIdInput == 0)
                {
                    return value;
                }

                var lane = context.GuestWaveLane();
                var upperHalf = context.ShiftRightLogical(lane, context.UInt(5));
                var activeInHalf = OwnHalfBallot(context.Load(context._boolType, context._exec));
                var halfHasActive = context.IsNotZero(activeInHalf);
                var firstInHalf = context._module.AddInstruction(
                    SpirvOp.Select,
                    context._uintType,
                    halfHasActive,
                    context.Ext(73, context._uintType, activeInHalf),
                    context.UInt(0));
                var halfBase = context.BitwiseAnd(
                    context.Load(context._uintType, context._subgroupInvocationIdInput),
                    context.UInt(~31u));
                var halfValue = context._module.AddInstruction(
                    SpirvOp.GroupNonUniformBroadcast,
                    context._uintType,
                    context.UInt(3),
                    value,
                    context.IAdd(halfBase, firstInHalf));
                if (_halfAlone)
                {
                    return halfValue;
                }

                var exchange = BeginExchange();
                context.EmitConditional(IsHalfWaveLeader(lane), () =>
                {
                    context.Store(ExchangePointer(exchange, upperHalf), halfValue);
                    context.Store(
                        ExchangePointer(exchange, context.IAdd(context.UInt(2), upperHalf)),
                        context._module.AddInstruction(
                            SpirvOp.Select,
                            context._uintType,
                            halfHasActive,
                            context.UInt(1),
                            context.UInt(0)));
                });
                Barrier();
                var lowerValue = context.Load(context._uintType, ExchangePointer(exchange, context.UInt(0)));
                var upperValue = context.Load(context._uintType, ExchangePointer(exchange, context.UInt(1)));
                var lowerActive = context.IsNotZero(context.Load(context._uintType, ExchangePointer(exchange, context.UInt(2))));
                var upperActive = context.IsNotZero(context.Load(context._uintType, ExchangePointer(exchange, context.UInt(3))));
                return context._module.AddInstruction(
                    SpirvOp.Select,
                    context._uintType,
                    context._module.AddInstruction(
                        SpirvOp.LogicalAnd,
                        context._boolType,
                        context.LogicalNot(lowerActive),
                        upperActive),
                    upperValue,
                    lowerValue);
            }

            // The element pointer type of the workgroup array holding the exchange areas.
            internal uint ExchangeElementPointer => _exchangeElementPointer;

            public uint BroadcastLane(uint value, uint lane) =>
                ExchangeValue(
                    _context._module.AddInstruction(
                        SpirvOp.IEqual,
                        _context._boolType,
                        _context.GuestWaveLane(),
                        lane),
                    value);

            public uint BroadcastValue(uint writer, uint value, uint lane) => ExchangeValue(writer, value);

            public uint WaveMaskAny(uint register, uint laneActive) =>
                _context._subgroupInvocationIdInput != 0
                    ? _context.IsNotZero64(_context.LoadS64(register))
                    : SubgroupAny(_context.Load(_context._boolType, laneActive));

            public uint CurrentExecMask() =>
                _context._subgroupInvocationIdInput != 0
                    ? _context.LoadS64(126)
                    : BooleanToWaveMask(_context.Load(_context._boolType, _context._exec));

            public uint NormalizeExecMask(uint mask) => mask;

            public void StoreWaveMask(uint register, uint condition)
            {
                var context = _context;
                if (context._waveLaneCount == 32)
                {
                    context.StoreS(register, context.Narrow(BooleanToWaveMask(condition)));
                    return;
                }

                if (context._subgroupInvocationIdInput != 0 &&
                    _emittingPc is { } pc &&
                    HalfMaskPlan() is { } plan &&
                    plan.HalfMaskWrites.TryGetValue(pc, out var halfRegister) &&
                    halfRegister == register)
                {
                    context.StoreS64(register, BooleanToHalfWaveMask(condition));
                    if (register is 106 or 126 && context._executingWave == 0)
                    {
                        // The scalar pair is half-local until a whole-wave consumer requests it.
                        // The ballot input is already this invocation's exact VCC or EXEC bit.
                        context.Store(register == 126 ? context._exec : context._vcc, condition);
                    }

                    return;
                }

                context.StoreS64(register, BooleanToWaveMask(condition));
            }

            private uint OwnHalfBallot(uint condition)
            {
                var context = _context;
                var ballot = context._module.AddInstruction(
                    SpirvOp.GroupNonUniformBallot,
                    context._uvec4Type,
                    context.UInt(3),
                    condition);
                return context._module.AddInstruction(
                    SpirvOp.VectorExtractDynamic,
                    context._uintType,
                    ballot,
                    context.ShiftRightLogical(
                        context.Load(context._uintType, context._subgroupInvocationIdInput),
                        context.UInt(5)));
            }

            private uint BooleanToHalfWaveMask(uint condition)
            {
                var context = _context;
                var owned = context._module.AddInstruction(SpirvOp.UConvert, context._ulongType, OwnHalfBallot(condition));
                return context._module.AddInstruction(
                    SpirvOp.Select,
                    context._ulongType,
                    context._module.AddInstruction(
                        SpirvOp.UGreaterThanEqual,
                        context._boolType,
                        context.GuestWaveLane(),
                        context.UInt(32)),
                    context.ShiftLeftLogical64(owned, context._module.Constant64(context._ulongType, 32)),
                    owned);
            }

            private uint BothHalvesOfOwnBallot(uint condition)
            {
                var context = _context;
                var owned = context._module.AddInstruction(SpirvOp.UConvert, context._ulongType, OwnHalfBallot(condition));
                return context.BitwiseOr64(
                    owned,
                    context.ShiftLeftLogical64(owned, context._module.Constant64(context._ulongType, 32)));
            }

            // The first lane of a half leads it. In a group that can be partial that lane may not run, so the first
            // running lane of the half leads instead.
            private uint IsHalfWaveLeader(uint lane)
            {
                var context = _context;
                var leader = _canBePartial
                    ? context.Ext(73, context._uintType, OwnHalfBallot(context._module.ConstantBool(true)))
                    : context.UInt(0);
                return context._module.AddInstruction(
                    SpirvOp.IEqual,
                    context._boolType,
                    context.BitwiseAnd(lane, context.UInt(31)),
                    leader);
            }

            private uint BeginExchange()
            {
                var context = _context;
                var parity = context.Load(context._uintType, _exchangeParity);
                context.Store(_exchangeParity, context.BitwiseXor(parity, context.UInt(1)));
                return context.IAdd(
                    WaveExchangeBase(),
                    context._module.AddInstruction(
                        SpirvOp.IMul,
                        context._uintType,
                        parity,
                        context.UInt(ExchangeSlotCount)));
            }

            private uint WaveExchangeBase()
            {
                var context = _context;
                if (!_multiWave && !_cooperative)
                {
                    return context.UInt(_exchangeOffset);
                }

                var wave = context.ShiftRightLogical(
                    context.Load(context._uintType, context._localInvocationIndexInput),
                    context.UInt(6));
                return context.IAdd(
                    context.UInt(_exchangeOffset),
                    context._module.AddInstruction(SpirvOp.IMul, context._uintType, wave, context.UInt(_waveStride)));
            }

            // Zeroes each wave's arrival counter. Runs once at entry, where the whole workgroup is
            // converged, so the workgroup barrier is safe here.
            private void InitializeRendezvous()
            {
                if (!_multiWave || !UsesExchange)
                {
                    return;
                }

                var context = _context;
                context.EmitConditional(
                    context._module.AddInstruction(
                        SpirvOp.IEqual,
                        context._boolType,
                        context.GuestWaveLane(),
                        context.UInt(0)),
                    () => context.Store(
                        ExchangePointer(WaveExchangeBase(), context.UInt(ExchangeDwordCount)),
                        context.UInt(0)));
                WorkgroupBarrier();
            }

            // The halves of the wave that run arrive, then wait until the counter shows that many
            // arrivals per rendezvous so far: two, or one where only one half runs. The halves of
            // one wave are co-resident in the workgroup, so the wait always ends.
            private void WaveRendezvous()
            {
                var context = _context;
                var counter = ExchangePointer(WaveExchangeBase(), context.UInt(ExchangeDwordCount));
                context.EmitConditional(
                    IsHalfWaveLeader(context.GuestWaveLane()),
                    () => context._module.AddInstruction(
                        SpirvOp.AtomicIAdd,
                        context._uintType,
                        counter,
                        context.UInt(2),
                        context.UInt(0x8 | context.LdsMemorySemantics),
                        context.UInt(1)));
                var epoch = context.IAdd(context.Load(context._uintType, _rendezvousEpoch), context.UInt(1));
                context.Store(_rendezvousEpoch, epoch);
                var arrivals = _rendezvousArrivals != 0
                    ? context.Load(context._uintType, _rendezvousArrivals)
                    : context.UInt(2);
                var target = context._module.AddInstruction(SpirvOp.IMul, context._uintType, epoch, arrivals);

                var header = context._module.AllocateId();
                var continueLabel = context._module.AllocateId();
                var mergeLabel = context._module.AllocateId();
                context._module.AddStatement(SpirvOp.Branch, header);
                context._module.DeclareLoopHeader(header);
                context._module.AddLabel(header);
                var arrived = context._module.AddInstruction(
                    SpirvOp.AtomicLoad,
                    context._uintType,
                    counter,
                    context.UInt(2),
                    context.UInt(0x2 | context.LdsMemorySemantics));
                var done = context._module.AddInstruction(
                    SpirvOp.UGreaterThanEqual,
                    context._boolType,
                    arrived,
                    target);
                context._module.AddStatement(SpirvOp.LoopMerge, mergeLabel, continueLabel, 0);
                context._module.AddStatement(SpirvOp.BranchConditional, done, mergeLabel, continueLabel);
                context._module.AddLabel(continueLabel);
                context._module.AddStatement(SpirvOp.Branch, header);
                context._module.AddLabel(mergeLabel);
            }

            private uint ExchangePointer(uint exchange, uint slot) =>
                _context._module.AddInstruction(
                    SpirvOp.AccessChain,
                    _exchangeElementPointer,
                    _exchange,
                    _context.IAdd(exchange, slot));

            private uint ExchangeValue(uint writer, uint value)
            {
                var context = _context;
                if (_halfAlone)
                {
                    // The first writer of the subgroup; without one there is no lane to read, and the reader keeps its
                    // own value.
                    var writers = OwnHalfBallot(writer);
                    var source = context.IAdd(
                        context.BitwiseAnd(context.Load(context._uintType, context._subgroupInvocationIdInput), context.UInt(~31u)),
                        context.Ext(73, context._uintType, writers));
                    return context._module.AddInstruction(
                        SpirvOp.Select,
                        context._uintType,
                        context.IsNotZero(writers),
                        context._module.AddInstruction(
                            SpirvOp.GroupNonUniformBroadcast, context._uintType, context.UInt(3), value, source),
                        value);
                }

                var exchange = BeginExchange();
                context.EmitConditional(writer, () => context.Store(ExchangePointer(exchange, context.UInt(0)), value));
                Barrier();
                return context.Load(context._uintType, ExchangePointer(exchange, context.UInt(0)));
            }

            private void EmitExactWaveMasks(IReadOnlyList<uint> pairs)
            {
                var context = _context;
                var lane = context.GuestWaveLane();
                var upperHalf = context.ShiftRightLogical(lane, context.UInt(5));
                var lowerHalf = context._module.AddInstruction(SpirvOp.IEqual, context._boolType, upperHalf, context.UInt(0));
                const int pairsPerExchange = (int)ExchangeSlotCount / 2;
                for (var start = 0; start < pairs.Count; start += pairsPerExchange)
                {
                    var count = Math.Min(pairsPerExchange, pairs.Count - start);
                    var owned = new uint[count];
                    for (var index = 0; index < count; index++)
                    {
                        var pair = pairs[start + index];
                        owned[index] = context._module.AddInstruction(
                            SpirvOp.Select,
                            context._uintType,
                            lowerHalf,
                            context.LoadS(pair),
                            context.LoadS(pair + 1));
                    }

                    var exchange = BeginExchange();
                    context.EmitConditional(IsHalfWaveLeader(lane), () =>
                    {
                        for (var index = 0; index < count; index++)
                        {
                            context.Store(
                                ExchangePointer(exchange, context.IAdd(context.UInt((uint)index * 2), upperHalf)),
                                owned[index]);
                        }
                    });
                    Barrier();
                    for (var index = 0; index < count; index++)
                    {
                        var pair = pairs[start + index];
                        context.StoreJoinedMaskWord(pair, context.Load(context._uintType, ExchangePointer(exchange, context.UInt((uint)index * 2))));
                        context.StoreJoinedMaskWord(pair + 1, context.Load(context._uintType, ExchangePointer(exchange, context.UInt((uint)index * 2 + 1))));
                    }
                }
            }

            private Ir.Gen5Wave64HalfMaskPlan? HalfMaskPlan()
            {
                if (_halfMaskPlanBuilt)
                {
                    return _halfMaskPlan;
                }

                _halfMaskPlanBuilt = true;
                var context = _context;
                if (HalfWaveMasks && UsesExchange && context._subgroupInvocationIdInput != 0)
                {
                    var sharedFlatPcs = context._request.Memory.Entries
                        .Where(static memory => memory.AddressSpace is FlatAddressSpace.Shared or FlatAddressSpace.SharedOrPrivate)
                        .Select(static memory => memory.Pc)
                        .ToHashSet();
                    _halfMaskPlan = Ir.Gen5Wave64HalfMaskAnalysis.Analyze(context._request.Program, sharedFlatPcs);
                }

                return _halfMaskPlan;
            }

            private void Barrier()
            {
                if (_halfAlone)
                {
                    return;
                }

                if (_multiWave)
                {
                    // The rendezvous needs the exchange area, declared only with subgroup operations.
                    if (UsesExchange)
                    {
                        WaveRendezvous();
                    }

                    return;
                }

                WorkgroupBarrier();
            }

            private void WorkgroupBarrier()
            {
                var workgroup = _context.UInt(2);
                _context._module.AddStatement(
                    SpirvOp.ControlBarrier,
                    workgroup,
                    workgroup,
                    _context.UInt(0x8 | _context.LdsMemorySemantics));
            }
        }
    }
}





