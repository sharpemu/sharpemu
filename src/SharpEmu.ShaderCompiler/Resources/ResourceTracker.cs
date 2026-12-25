// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Generic;
using System.Linq;

namespace SharpEmu.ShaderCompiler.Resources;

// Interns descriptor sources, builds the dense buffer, image, sampler and pair tables
// and patches each access with its index. A failure names hash, stage and pc.
public sealed partial class ResourceTracker
{
    private const uint SamplerBorderClampMask = (1u << 2) | (1u << 5) | (1u << 8);
    private const uint SamplerDword3ReservedMask = 0x3FFF_F000u;

    private readonly ShaderResourcePlan _plan;
    private readonly ScalarValueGraph _graph;
    private readonly ShaderResourceInfo _info = new();
    private readonly List<DescriptorSource> _sources = [];
    private readonly List<(int Index, uint Resource, uint Sampler, bool HasSampler)> _memoryPatches = [];
    private readonly List<IndirectImagePlan> _indirectImages = [];
    private readonly List<BufferCandidateTablePlan> _bufferCandidateTables = [];
    private readonly Dictionary<ScalarValue, List<ScalarValue>> _uses;
    private readonly Dictionary<int, List<ScalarValue>> _readsByMemory = [];
    private readonly bool _bindlessNullDescriptors;
    private readonly SortedSet<uint> _nullBindlessPcs = new();
    private readonly bool _bindlessHeap;
    private readonly bool _preferHeapRecords;
    private readonly bool _callRecordsEnabled;
    private readonly List<HeapRecordPlan> _heapRecords = [];
    private readonly List<HeapRecordPlan> _callRecords = [];

    // An image or sampler read from a bindless heap: its descriptor source with the heap selector, and the scalar reads
    // of its dwords, which the shader skips when only image instructions use them.
    private sealed class HeapRecordPlan
    {
        public ScalarValue Handle = null!;
        public uint Source;
        public bool Sampler;
        public bool SuppressMemoryReads;
        public int[] Memory = [];
        public ScalarValue[] Reads = [];
    }

    private sealed class IndirectImagePlan
    {
        public ScalarValue Handle = null!;
        public uint Source;
        public ScalarValue Key = null!;
        public uint HeapSource;
        public bool KeyIsAddressOffset;
        public uint[]? AlternateDescriptorSlots;
        public bool SuppressMemoryReads = true;
        public int[] Memory = new int[8];
        public ScalarValue[] Reads = new ScalarValue[8];
    }

    public sealed record Result(
        IReadOnlyList<DescriptorSource> Sources,
        ShaderResourceInfo Info,
        IReadOnlyList<IndirectImageAccess> IndirectImages,
        IReadOnlySet<ScalarValue> IndirectReads,
        IReadOnlyList<BufferCandidateTablePlan> BufferCandidateTables,
        IReadOnlyList<uint> NullBindlessDescriptorPcs,
        IReadOnlyList<HeapRecordAccess> HeapRecords,
        IReadOnlyList<CallRecordAccess> CallRecords);

    private ResourceTracker(ShaderResourcePlan plan, bool bindlessNullDescriptors, bool bindlessHeap, bool callRecords,
        bool preferHeapRecords)
    {
        _plan = plan;
        _bindlessNullDescriptors = bindlessNullDescriptors;
        _bindlessHeap = bindlessHeap;
        _preferHeapRecords = preferHeapRecords && bindlessHeap;
        _callRecordsEnabled = callRecords;
        _graph = plan.Graph;
        _loopCarriedReads = new LoopCarriedReads(Dependencies);
        var roots = new List<ScalarValue>();
        foreach (var access in plan.Accesses)
        {
            if (access?.Handle is { } handle)
            {
                roots.Add(handle);
            }

            if (access?.SamplerHandle is { } sampler)
            {
                roots.Add(sampler);
            }

            if (access?.Read is { } read)
            {
                roots.Add(read);
            }
        }

        roots.AddRange(plan.TableReads.Select(read => read.Value));
        roots.AddRange(plan.DynamicReads);
        _uses = _graph.CollectUses(roots);
        foreach (var value in _uses.Keys.Concat(roots))
        {
            if (value.Kind is ScalarValueKind.ScalarAddressWord or ScalarValueKind.ScalarBufferWord)
            {
                if (!_readsByMemory.TryGetValue(value.MemoryIndex, out var list))
                {
                    list = [];
                    _readsByMemory[value.MemoryIndex] = list;
                }

                if (!list.Contains(value))
                {
                    list.Add(value);
                }
            }
        }
    }

    // With bindlessNullDescriptors, an image or sampler descriptor read at an index the host cannot evaluate reads as
    // null instead of rejecting the program. With bindlessHeap, such a descriptor read from one heap V# is a heap
    // record that the shader reads through descriptor set 1 (see BindlessHeap).
    // With callRecords, the images and samplers a callee linked with run-time arguments reads through its record are call
    // records (see CallRecordSelector), which descriptor set 1 holds.
    // With preferHeapRecords (and the heap), a sampled image the heap can serve is planned as a heap record before the
    // indirect-image planner may claim it as a table: a table binds every image it can select, so one that selects more than
    // a draw may bind could not be materialized, while a heap record reads its descriptor at run time.
    public static Result Track(ShaderResourcePlan plan, bool bindlessNullDescriptors = false, bool bindlessHeap = false,
        bool callRecords = false, bool preferHeapRecords = false) =>
        new ResourceTracker(plan, bindlessNullDescriptors, bindlessHeap, callRecords, preferHeapRecords).Run();

    private Result Run()
    {
        if (_preferHeapRecords)
        {
            PlanHeapRecords();
        }

        PlanIndirectImages();
        PlanHeapRecords();
        PlanCallRecords();
        foreach (var index in CollectionOrder())
        {
            Collect(index);
        }

        LinkImageAliases();
        foreach (var (index, resource, sampler, hasSampler) in _memoryPatches)
        {
            var memory = _plan.Memory[index];
            memory.Resource = resource;
            if (hasSampler)
            {
                memory.Sampler = sampler;
            }
        }

        var indirectReads = new HashSet<ScalarValue>();
        var indirectAccesses = new List<IndirectImageAccess>();
        foreach (var plan in _indirectImages)
        {
            if (plan.SuppressMemoryReads)
            {
                foreach (var index in plan.Memory)
                {
                    _plan.Memory[index].PlanningOnly = true;
                }

                foreach (var read in plan.Reads)
                {
                    indirectReads.Add(read);
                }
            }

            for (var index = 0; index < _plan.Accesses.Length; index++)
            {
                if (_plan.Accesses[index]?.Handle is { } handle && ReferenceEquals(handle, plan.Handle))
                {
                    indirectAccesses.Add(new IndirectImageAccess(index, plan.Key, plan.HeapSource)
                    {
                        KeyIsAddressOffset = plan.KeyIsAddressOffset,
                        AlternateDescriptorSlots = plan.AlternateDescriptorSlots,
                    });
                }
            }
        }

        var heapAccesses = new List<HeapRecordAccess>();
        foreach (var plan in _heapRecords)
        {
            if (plan.SuppressMemoryReads)
            {
                foreach (var index in plan.Memory)
                {
                    _plan.Memory[index].PlanningOnly = true;
                }

                foreach (var read in plan.Reads)
                {
                    indirectReads.Add(read);
                }
            }

            for (var index = 0; index < _plan.Accesses.Length; index++)
            {
                if (_plan.Memory[index].Kind == MemoryResourceKind.Image && _plan.Accesses[index] is { } access &&
                    ReferenceEquals(plan.Sampler ? access.SamplerHandle : access.Handle, plan.Handle))
                {
                    heapAccesses.Add(new HeapRecordAccess(index, plan.Source, plan.Sampler));
                }
            }
        }

        var callAccesses = new List<CallRecordAccess>();
        foreach (var plan in _callRecords)
        {
            if (plan.SuppressMemoryReads)
            {
                foreach (var index in plan.Memory)
                {
                    _plan.Memory[index].PlanningOnly = true;
                }

                foreach (var read in plan.Reads)
                {
                    indirectReads.Add(read);
                }
            }

            for (var index = 0; index < _plan.Accesses.Length; index++)
            {
                if (_plan.Memory[index].Kind == MemoryResourceKind.Image && _plan.Accesses[index] is { } access &&
                    ReferenceEquals(plan.Sampler ? access.SamplerHandle : access.Handle, plan.Handle))
                {
                    callAccesses.Add(new CallRecordAccess(index, plan.Source, plan.Sampler));
                }
            }
        }

        return new Result(_sources, _info, indirectAccesses, indirectReads, _bufferCandidateTables, [.. _nullBindlessPcs],
            heapAccesses, callAccesses);
    }

    private ResourcePlanException Failure(uint pc, string reason) =>
        new($"shader resource tracking: hash=0x{_plan.Hash:X16} stage={_plan.Stage} pc=0x{pc:X8} {reason}");

    /// <summary>
    /// Names the instructions that produced the undefined leaves <paramref name="value"/>
    /// rests on, so a rejected descriptor dword points at an opcode.
    /// </summary>
    private string DescribeUndefinedLeaves(ScalarValue value)
    {
        var origins = new List<string>();
        var seen = new HashSet<ScalarValue>();
        var pending = new Stack<ScalarValue>();
        pending.Push(value);
        while (pending.Count != 0 && origins.Count < 8)
        {
            var current = pending.Pop();
            if (!seen.Add(current))
            {
                continue;
            }

            if (current.Kind == ScalarValueKind.Undefined &&
                _graph.TryGetUndefinedOrigin(current, out var origin))
            {
                var described = $"{origin.Opcode}@0x{origin.Pc:X}";
                if (!origins.Contains(described))
                {
                    origins.Add(described);
                }

                continue;
            }

            foreach (var operand in current.Operands)
            {
                pending.Push(operand);
            }
        }

        return origins.Count == 0 ? string.Empty : $" (undefined from: {string.Join(", ", origins)})";
    }

    // A value one lane picked for the wave (v_readfirstlane of a per-lane register, as a waterfall loop over a bindless
    // descriptor index does) has no source the host can evaluate. Compute keeps rejecting it: its dense-table support
    // proves a bound for the index first.
    private static bool HasLaneChosenValue(ScalarValue value)
    {
        var seen = new HashSet<ScalarValue>();
        var pending = new Stack<ScalarValue>();
        pending.Push(value);
        while (pending.Count != 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current))
            {
                continue;
            }

            if (current.Kind == ScalarValueKind.FirstLane && current.Operands.Length == 2 &&
                current.Operands[0].Kind == ScalarValueKind.Undefined)
            {
                return true;
            }

            foreach (var operand in current.Operands)
            {
                pending.Push(operand);
            }
        }

        return false;
    }

    // A bindless descriptor: a heap entry read at an index the host cannot evaluate (a material id, a per-instance
    // value or a lane's key), or a value one lane chose. It has no value when the draw is bound.
    private bool IsReadAtRuntimeIndex(ScalarValue value)
    {
        var seen = new HashSet<ScalarValue>();
        var pending = new Stack<ScalarValue>();
        pending.Push(value);
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current))
            {
                continue;
            }

            if (current.Kind is ScalarValueKind.ScalarBufferWord or ScalarValueKind.ScalarAddressWord or ScalarValueKind.FirstLane &&
                !_plan.ValidateRuntimeValue(current))
            {
                return true;
            }

            foreach (var operand in current.Operands)
            {
                pending.Push(operand);
            }
        }

        return false;
    }

    private bool HasUndefinedOrigin(ScalarValue value, string opcodePrefix)
    {
        var seen = new HashSet<ScalarValue>();
        var pending = new Stack<ScalarValue>();
        pending.Push(value);
        while (pending.Count != 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current))
            {
                continue;
            }

            if (current.Kind == ScalarValueKind.Undefined &&
                _graph.TryGetUndefinedOrigin(current, out var origin) &&
                origin.Opcode.StartsWith(opcodePrefix, StringComparison.Ordinal))
            {
                return true;
            }

            foreach (var operand in current.Operands)
            {
                pending.Push(operand);
            }
        }

        return false;
    }

    // ---- descriptor sources ----

    // Copies a handle's dwords into a source. A sampler that no clamp axis sets to
    // border mode drops its border colour, which is unused then.
    private DescriptorSource MakeSource(ScalarValue handle, uint width, bool sampler, bool sampleAdjust, uint pc)
    {
        if (handle.Operands.Length != width)
        {
            throw Failure(pc, $"{handle.Kind} has {handle.Operands.Length} descriptor dwords, expected {width}");
        }

        var dwords = (ScalarValue[])handle.Operands.Clone();
        if (sampleAdjust)
        {
            dwords[3] = CanonicalizeSampleAdjustDword3(dwords[3]);
        }

        var dword0 = dwords[0];
        if (sampler && dword0.IsConstant && (dword0.ConstantU32 & SamplerBorderClampMask) == 0)
        {
            dwords[3] = _graph.Constant(0u);
        }

        return new DescriptorSource { Dwords = dwords };
    }

    private uint PossibleBits(ScalarValue value, int depth = 0)
    {
        // Unresolved operation cycles and deep graphs keep an unknown bound.
        if (depth >= 128)
        {
            return uint.MaxValue;
        }

        if (value.Kind == ScalarValueKind.Phi)
        {
            var invariant = _graph.ResolveInvariantPhi(value);
            return invariant is null ? uint.MaxValue : PossibleBits(invariant, depth + 1);
        }

        if (value.IsConstant)
        {
            return value.Type == ScalarValueType.U32 ? value.ConstantU32 : uint.MaxValue;
        }

        if (value.Kind == ScalarValueKind.Select)
        {
            return PossibleBits(value.Operands[1], depth + 1) | PossibleBits(value.Operands[2], depth + 1);
        }

        if (value.Kind != ScalarValueKind.Operation)
        {
            return uint.MaxValue;
        }

        return value.Operation switch
        {
            ScalarOperation.And32 => PossibleBits(value.Operands[0], depth + 1) & PossibleBits(value.Operands[1], depth + 1),
            ScalarOperation.Or32 => PossibleBits(value.Operands[0], depth + 1) | PossibleBits(value.Operands[1], depth + 1),
            ScalarOperation.ShiftLeft32 when value.Operands[1].IsConstant =>
                PossibleBits(value.Operands[0], depth + 1) << (int)(value.Operands[1].ConstantU32 & 31),
            _ => uint.MaxValue,
        };
    }

    private ScalarValue CanonicalizeSampleAdjustDword3(ScalarValue value)
    {
        var original = value;
        for (var depth = 0; depth < 128; depth++)
        {
            if (value.Kind == ScalarValueKind.Phi)
            {
                var invariant = _graph.ResolveInvariantPhi(value);
                if (invariant is null)
                    return value;
                value = invariant;
            }

            // A word with no possible bits outside the reserved field, such as the adjust mask
            // shifted into place on its own, sets no field the host reads.
            if ((PossibleBits(value) & ~SamplerDword3ReservedMask) == 0)
            {
                return _graph.Constant(0u);
            }

            if (value.Kind != ScalarValueKind.Operation || value.Operation != ScalarOperation.Or32)
            {
                return value;
            }

            var left = value.Operands[0];
            var right = value.Operands[1];
            var leftReserved = (PossibleBits(left) & ~SamplerDword3ReservedMask) == 0;
            var rightReserved = (PossibleBits(right) & ~SamplerDword3ReservedMask) == 0;
            if (leftReserved && rightReserved)
            {
                return _graph.Constant(0u);
            }

            if (leftReserved)
            {
                value = right;
            }
            else if (rightReserved)
            {
                value = left;
            }
            else
            {
                return value;
            }
        }
        // Keep unresolved operation cycles and deep graphs unchanged.
        return original;
    }

    private bool ValidateSource(DescriptorSource source, out uint badDword) => ValidateSource(source, out badDword, out _);

    private bool ValidateSource(DescriptorSource source, out uint badDword, out bool controlDependent)
    {
        controlDependent = false;
        for (badDword = 0; badDword < source.DwordCount; badDword++)
        {
            var dword = source.Dwords[badDword];
            if (dword.Type != ScalarValueType.U32)
            {
                return false;
            }

            if (!_plan.ValidateRuntimeValue(dword, out controlDependent))
            {
                return false;
            }
        }

        return true;
    }

    private readonly Dictionary<int, List<int>> _sourcesByHash = [];

    private uint InternSource(DescriptorSource source)
    {
        var hash = new HashCode();
        hash.Add(source.DwordCount);
        for (var index = 0; index < source.DwordCount; index++)
        {
            hash.Add(_graph.StructuralHash(source.Dwords[index]));
        }

        var key = hash.ToHashCode();
        if (!_sourcesByHash.TryGetValue(key, out var candidates))
        {
            candidates = [];
            _sourcesByHash.Add(key, candidates);
        }

        foreach (var candidate in candidates)
        {
            var current = _sources[candidate];
            if (current.DwordCount != source.DwordCount || !Equals(current.IndirectImage, source.IndirectImage) ||
                !Equals(current.Heap, source.Heap) || !Equals(current.CallRecord, source.CallRecord))
            {
                continue;
            }

            var same = true;
            for (var index = 0; index < source.DwordCount && same; index++)
            {
                same = _graph.Equivalent(current.Dwords[index], source.Dwords[index]);
            }

            if (same)
            {
                return (uint)candidate;
            }
        }

        candidates.Add(_sources.Count);
        _sources.Add(source);
        return (uint)(_sources.Count - 1);
    }

    // Records a proven bounded SRT candidate table, reusing an equivalent table so several
    // accesses share one native candidate layout. Returns false when the SRT root itself is
    // not a valid runtime source, in which case the access stays on its old lowering.
    private bool InternBufferCandidateTable(BufferCandidateTablePlan table, uint pc, int memoryIndex)
    {
        table.SourceSrtResource = InternRuntimeSource(table.SrtHandle, pc);
        if (table.SourceSrtResource == DescriptorConstants.NoIndex)
        {
            return false;
        }

        for (var existing = 0; existing < _bufferCandidateTables.Count; existing++)
        {
            var current = _bufferCandidateTables[existing];
            if (!_graph.Equivalent(current.SrtHandle, table.SrtHandle) ||
                !_graph.Equivalent(current.OffsetExpression, table.OffsetExpression))
            {
                continue;
            }

            _bufferCandidateTables[existing] = current.WithMemoryIndex(memoryIndex);
            return true;
        }

        _bufferCandidateTables.Add(table);
        return true;
    }

    // A fully-resolvable descriptor source for the static SRT root a candidate table reads
    // through. Its dwords stay runtime values; this only records them for the materialiser.
    private uint InternRuntimeSource(ScalarValue handle, uint pc)
    {
        var source = MakeSource(handle, 4, false, false, pc);
        return ValidateSource(source, out _) ? InternSource(source) : DescriptorConstants.NoIndex;
    }

    private bool IsHostBufferHandle(ScalarValue? handle) =>
        handle is { Kind: ScalarValueKind.BufferHandle, Operands.Length: 4 } &&
        handle.Operands.All(dword => dword.Type == ScalarValueType.U32 && _plan.ValidateRuntimeValue(dword) &&
            !DependsOnLoopCarriedRead(dword));

    private bool IsDeviceLoadedBufferHandle(ScalarValue? handle) =>
        handle is { Kind: ScalarValueKind.BufferHandle, Operands.Length: 4 } &&
        handle.Operands.All(dword =>
            dword.Type == ScalarValueType.U32 &&
            (_plan.ValidateRuntimeValue(dword) || DependsOnScalarMemoryWord(dword))) &&
        handle.Operands.Any(DependsOnScalarMemoryWord);

    // countOnly: the address and word 3 are host-known and only the record count comes from the lanes.
    private bool IsLaneDerivedBufferHandle(ScalarValue? handle, out bool countOnly)
    {
        countOnly = false;
        if (handle is not { Kind: ScalarValueKind.BufferHandle, Operands.Length: 4 })
        {
            return false;
        }

        Span<bool> fromLane = stackalloc bool[4];
        for (var index = 0; index < fromLane.Length; index++)
        {
            var word = handle.Operands[index];
            if (word.Type != ScalarValueType.U32)
            {
                return false;
            }

            fromLane[index] = !_plan.ValidateRuntimeValue(word);
            if (fromLane[index] && !IsLaneDerivedDescriptorWord(word))
            {
                return false;
            }
        }

        // Track a lane-built address as a pair; the SGPRs of a lane-selected V# hold its other
        // words too. The high word belongs to the pair when it comes from the lanes, even if the host
        // can evaluate it as well (a v_readfirstlane of uniform user data). A descriptor with a host
        // address can also take its record count from the lanes.
        if (fromLane[0])
        {
            return fromLane[1] || IsLaneDerivedDescriptorWord(handle.Operands[1]);
        }

        countOnly = !fromLane[1] && fromLane[2] && !fromLane[3];
        return countOnly;
    }

    private bool IsLaneDerivedDescriptorWord(ScalarValue value)
    {
        var pending = new Stack<ScalarValue>();
        var visited = new HashSet<ScalarValue>();
        var grounded = new HashSet<ScalarValue>();
        var derivedValues = new List<ScalarValue>();
        var hasLaneValue = false;
        pending.Push(value);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current)) continue;
            if (current.Kind == ScalarValueKind.Phi ||
                (current.Kind == ScalarValueKind.Operation && RuntimeValueValidator.IsUniformOperation(current.Operation)))
            {
                if (current.Operands.Length == 0) return false;
                derivedValues.Add(current);
                foreach (var incoming in current.Operands) pending.Push(incoming);
            }
            else if (current.Kind == ScalarValueKind.FirstLane)
            {
                hasLaneValue = true;
                grounded.Add(current);
            }
            else if (_plan.ValidateRuntimeValue(current))
            {
                grounded.Add(current);
            }
            else
            {
                return false;
            }
        }

        // A loop must have an incoming value. Scalar operations also need every input to be defined.
        bool changed;
        do
        {
            changed = false;
            foreach (var derived in derivedValues)
            {
                if (!grounded.Contains(derived) && (derived.Kind == ScalarValueKind.Phi
                    ? derived.Operands.Any(grounded.Contains)
                    : derived.Operands.All(grounded.Contains)))
                {
                    changed |= grounded.Add(derived);
                }
            }
        } while (changed);
        return hasLaneValue && derivedValues.All(grounded.Contains);
    }

    private bool DependsOnScalarMemoryWord(ScalarValue value)
    {
        var pending = new Stack<ScalarValue>();
        var visited = new HashSet<ScalarValue>();
        pending.Push(value);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
            {
                continue;
            }

            if (current.Kind == ScalarValueKind.ScalarBufferWord ||
                current.Kind == ScalarValueKind.ScalarAddressWord && !_plan.ValidateRuntimeValue(current))
            {
                return true;
            }

            foreach (var operand in current.Operands)
            {
                pending.Push(operand);
            }
        }

        return false;
    }

    private readonly LoopCarriedReads _loopCarriedReads;

    // A value that a loop recomputes from memory it read on the previous iteration (a
    // pointer walk) differs per iteration even when its phis look structurally invariant.
    private bool DependsOnLoopCarriedRead(ScalarValue value) => _loopCarriedReads.DependsOn(value);

    // A resource-table word stands for the flattened read it names.
    private IEnumerable<ScalarValue> Dependencies(ScalarValue value) =>
        value.Kind == ScalarValueKind.ResourceTableWord && value.Payload < (ulong)_plan.TableReads.Count
            ? [_plan.TableReads[(int)value.Payload].Value]
            : value.Operands;

    private uint GetHandleSource(
        ScalarValue? handle,
        ScalarValueKind expected,
        uint width,
        uint pc,
        bool sampler = false,
        bool sampleAdjust = false,
        string? memoryOpcode = null,
        MemoryAccess memoryAccess = MemoryAccess.Read)
    {
        if (handle is null || handle.Kind != expected)
        {
            throw Failure(pc, $"memory operation requires {expected}");
        }

        var source = MakeSource(handle, width, sampler, sampleAdjust, pc);
        var nonContiguousImage = expected == ScalarValueKind.ImageHandle && !IsContiguousScalarBufferRecord(source);

        // Image descriptors loaded straight from a scalar buffer at a dynamically-uniform
        // offset (e.g. a bindless material heap entry read via S_BUFFER_LOAD, without going
        // through the explicit TryMakeIndirectImage/TryMakeDirectImage heap-record shapes)
        // used to be rejected outright here. But RuntimeValueValidator/RuntimeValueEvaluator
        // already handle ScalarBufferWord dwords generically (the same mechanism buffer
        // descriptors rely on via MaterializationSources), so let ValidateSource below be the
        // single source of truth instead of a narrower, ImageHandle-specific blanket ban.
        var badDword = 0u;
        var controlDependent = false;
        if (!ValidateSource(source, out badDword, out controlDependent))
        {
            // A bindless image/sampler descriptor whose dwords resolve through a
            // control-dependent phi (e.g. a hash-table/linear-probe material lookup, as seen
            // in Ghost of Yotei) has no single compile-time source: real support needs
            // GPU-side dynamic descriptor indexing, which this resource tracker doesn't
            // implement. Rather than fail shader recompilation outright, degrade to a null
            // descriptor for that one access and let it read as a null/black texture,
            // mirroring KytyPS5's fallback for the same case (feat/shader-control-dependent-
            // descriptor). A sampler none of whose words is known reads as a null sampler too: a
            // shader that builds it in SGPRs inside a block an s_cbranch_execz can skip reaches the
            // join with the registers unwritten on the skip edge. Buffer handles or any other
            // validation failure still hard-fail, since those aren't safe to silently zero.
            var dynamicImageFallback = expected is (ScalarValueKind.ImageHandle or ScalarValueKind.SamplerHandle) &&
                (controlDependent || HasUndefinedOrigin(source.Dwords[badDword], "BufferLoadFormat") ||
                 (nonContiguousImage && source.Dwords.Any(dword => HasUndefinedOrigin(dword, "SAndB32"))) ||
                 (expected == ScalarValueKind.ImageHandle && _plan.Stage != ShaderStage.Compute &&
                  source.Dwords.Any(HasLaneChosenValue)) ||
                 (expected == ScalarValueKind.SamplerHandle && source.Dwords.All(dword => dword.IsUndefined)));
            // Opted in, any image or sampler read from a heap at an index the host cannot evaluate reads as null too,
            // in every stage, so the work that uses it still runs.
            var bindlessFallback = !dynamicImageFallback && _bindlessNullDescriptors &&
                expected is (ScalarValueKind.ImageHandle or ScalarValueKind.SamplerHandle) &&
                source.Dwords.Any(IsReadAtRuntimeIndex);
            if (bindlessFallback)
            {
                _nullBindlessPcs.Add(pc);
            }

            if (dynamicImageFallback || bindlessFallback)
            {
                source = new DescriptorSource
                {
                    Dwords = Enumerable.Repeat(_graph.Constant(0u), (int)source.DwordCount).ToArray(),
                };
            }
            else
            {
                throw Failure(
                    pc,
                    $"{memoryOpcode ?? "memory"} ({memoryAccess}) {expected} dword {badDword} is not a valid runtime value" +
                        DescribeUndefinedLeaves(source.Dwords[badDword]) +
                        $" (value: {DescribeValueShape(source.Dwords[badDword])})");
            }
        }

        return InternSource(source);
    }

    private string DescribeValueShape(ScalarValue value, int depth = 0)
    {
        if (depth >= 4)
        {
            return $"{value.Kind}#{value.Id}";
        }

        if (value.IsConstant)
        {
            return value.Type == ScalarValueType.U64
                ? $"0x{value.ConstantU64:X}"
                : value.Type == ScalarValueType.Bool ? (value.ConstantBool ? "true" : "false") : $"0x{value.ConstantU32:X}";
        }

        if (value.Kind == ScalarValueKind.Operation)
        {
            return $"{value.Operation}#{value.Id}({string.Join(',', value.Operands.Select(operand => DescribeValueShape(operand, depth + 1)))})";
        }

        if (value.Kind == ScalarValueKind.Undefined && _graph.TryGetUndefinedOrigin(value, out var origin))
        {
            return $"Undefined#{value.Id}({origin.Opcode}@0x{origin.Pc:X})";
        }

        return $"{value.Kind}#{value.Id}";
    }

    // Whether an image descriptor read from a scalar buffer is one contiguous record. Any layout is valid when each word is
    // a runtime value (the host evaluates the words one by one); a non-contiguous one with an SAndB32 hole reads as null.
    private bool IsContiguousScalarBufferRecord(DescriptorSource source)
    {
        if (!source.Dwords.Any(dword => dword.Kind == ScalarValueKind.ScalarBufferWord))
        {
            return true;
        }

        var first = ScalarReadMemory(source.Dwords[0], out _);
        for (var dword = 0; dword < source.Dwords.Length; dword++)
        {
            var read = source.Dwords[dword];
            var memory = ScalarReadMemory(read, out _);
            if (first is null || memory is null ||
                memory.Offset != first.Offset + (uint)dword * sizeof(uint) ||
                !_graph.Equivalent(read.Operands[0], source.Dwords[0].Operands[0]) ||
                !_graph.Equivalent(read.Operands[1], source.Dwords[0].Operands[1]))
            {
                return false;
            }
        }

        return true;
    }

    // A runtime V# is one whose four dwords cannot be resolved at plan time, but
    // whose non-constant leaves are all reads from guest memory. This covers a
    // descriptor read straight from a device address and one read from the SRT
    // buffer at a dynamic offset, including the phi that merges an SRT read
    // across a loop. A handle that is fully resolvable (constants and flattened
    // table words only) is not a runtime descriptor and keeps the native binding.
    private bool IsRuntimeDescriptorHandle(ScalarValue? handle, bool allowComputedWords = false)
    {
        if (handle is null || handle.Kind != ScalarValueKind.BufferHandle ||
            handle.Operands.Length != 4)
        {
            return false;
        }

        // Descriptor words loaded by the shader can point at a memory entry that
        // is intentionally omitted from the host-side table (for example a
        // vertex-fetch record created after fixed-function lowering).  The
        // device-address lowering does not need to evaluate that word on the
        // host, so keep the descriptor runtime when the word is still a real
        // scalar memory read.  Other values retain the stricter derivability
        // check, which keeps divergent first-lane handles rejected.
        if (!handle.Operands.All(IsRuntimeDescriptorDword))
        {
            // Some vertex-fetch shaders combine one scalar address load with
            // descriptor words produced in the vector path. Those words are
            // not host-evaluable, but the shader still owns the complete
            // descriptor in its registers. Once a scalar memory word is part
            // of the handle, lower the whole descriptor through device
            // addresses instead of trying to bind a partial host source.
            return allowComputedWords && handle.Operands.Any(operand => HasRuntimeReadKind(operand, ScalarValueKind.ScalarAddressWord));
        }

        return handle.Operands.Any(operand => HasRuntimeRead(operand));
    }

    private bool IsRuntimeDescriptorDword(ScalarValue value) => IsRuntimeDescriptorDword(value, []);

    private bool IsRuntimeDescriptorDword(ScalarValue value, HashSet<ScalarValue> visiting)
    {
        if (!visiting.Add(value))
        {
            return value.Kind == ScalarValueKind.Phi;
        }

        try
        {
            if (value.Kind is ScalarValueKind.ScalarAddressWord or ScalarValueKind.ScalarBufferWord)
            {
                // The backend consumes this as a device-address word.  It may
                // not have a corresponding host materialization record.
                return value.MemoryIndex >= 0;
            }

            return IsRuntimeDerivable(value, visiting);
        }
        finally
        {
            visiting.Remove(value);
        }
    }

    // True when a value is known at plan time (constant, user data, shader base,
    // a flattened resource-table word) or is ultimately a guest-memory read.
    // A phi, select or operation qualifies when every operand does, so a
    // loop-carried descriptor merge stays a runtime descriptor. A cycle through
    // a phi is accepted: its non-cyclic inputs are checked on the path that
    // reached it, the same way the read planner treats cyclic phis.
    private bool IsRuntimeDerivable(ScalarValue value) => IsRuntimeDerivable(value, []);

    private bool IsRuntimeDerivable(ScalarValue value, HashSet<ScalarValue> visiting)
    {
        if (!visiting.Add(value))
        {
            return value.Kind == ScalarValueKind.Phi;
        }

        try
        {
            switch (value.Kind)
            {
                case ScalarValueKind.Constant:
                case ScalarValueKind.ResourceTableWord:
                case ScalarValueKind.UserData:
                case ScalarValueKind.ShaderBase:
                case ScalarValueKind.MemoryAperture:
                    return true;
                case ScalarValueKind.ScalarAddressWord:
                case ScalarValueKind.ScalarBufferWord:
                    return value.MemoryIndex < _graph.Memory.Count;
                case ScalarValueKind.Phi:
                case ScalarValueKind.Select:
                case ScalarValueKind.Operation:
                case ScalarValueKind.FirstLane:
                    return value.Operands.All(operand => IsRuntimeDerivable(operand, visiting));
                default:
                    return false;
            }
        }
        finally
        {
            visiting.Remove(value);
        }
    }

    private static bool HasRuntimeRead(ScalarValue value) => HasRuntimeRead(value, []);

    private static bool HasRuntimeReadKind(ScalarValue value, ScalarValueKind kind) => HasRuntimeReadKind(value, kind, []);

    // Both searches keep every node they have seen. The search ends at the first match, so a node seen before was
    // either explored without one or lies on the current path. Walking it again for every path that reaches it took
    // exponential time on the phis of a shader with many branches.
    private static bool HasRuntimeReadKind(ScalarValue value, ScalarValueKind kind, HashSet<ScalarValue> seen) =>
        seen.Add(value) &&
        (value.Kind == kind || value.Operands.Any(operand => HasRuntimeReadKind(operand, kind, seen)));

    private static bool HasRuntimeRead(ScalarValue value, HashSet<ScalarValue> seen) =>
        seen.Add(value) &&
        (value.Kind is ScalarValueKind.ScalarAddressWord or ScalarValueKind.ScalarBufferWord ||
         value.Operands.Any(operand => HasRuntimeRead(operand, seen)));

    // ---- dense tables ----

    private static uint ByteExtent(MemoryAccessInfo memory)
    {
        var bytes = Math.Max((memory.DataBits + 7) / 8, 1u);
        var count = Math.Max(memory.DataDwords, 1u);
        var end = (ulong)memory.Offset + (ulong)bytes * count;
        return end > uint.MaxValue ? uint.MaxValue : (uint)end;
    }

    // A buffer access past the binding budget reads its V# on the device (Collect). When a program has more buffer
    // accesses than the budget has bindings, the accesses only a native binding can run are collected first, then the
    // formatted stores and typed loads that can also run on the device, then the rest; each group keeps program order.
    private IEnumerable<int> CollectionOrder()
    {
        var indices = Enumerable.Range(0, _plan.Memory.Count);
        return _plan.Memory.Entries.Count(memory => memory.Kind is MemoryResourceKind.Buffer or MemoryResourceKind.ScalarBuffer) >
            ShaderResourceInfo.MaxBuffers
                ? indices.OrderBy(index => CollectionPriority(_plan.Memory[index]))
                : indices;
    }

    private static int CollectionPriority(MemoryAccessInfo memory) =>
        !NeedsBufferBinding(memory) ? 2 : HasDeviceDescriptorLowering(memory) ? 1 : 0;

    // Of the accesses that need a binding within the budget, those the device descriptor lowering also runs past it.
    private static bool HasDeviceDescriptorLowering(MemoryAccessInfo memory) =>
        IsDeviceFormatStore(memory) || IsDeviceTypedLoad(memory);

    // A formatted store converts with the format in its V#'s word 3, which the device descriptor lowering reads when the
    // store runs. That lowering has no 16-bit form.
    private static bool IsDeviceFormatStore(MemoryAccessInfo memory) =>
        memory.Kind == MemoryResourceKind.Buffer &&
        memory.Opcode.StartsWith("BufferStoreFormat", StringComparison.Ordinal) &&
        !memory.Opcode.Contains("D16", StringComparison.Ordinal);

    // An MTBUF load carries its conversion format in the instruction, so the device descriptor lowering can run it with
    // only the V#'s address and bounds. It has no 16-bit form and no typed store.
    private static bool IsDeviceTypedLoad(MemoryAccessInfo memory) =>
        memory.Typed && memory.DataFormat != 0 &&
        memory.Opcode.StartsWith("TBufferLoadFormat", StringComparison.Ordinal) &&
        !memory.Opcode.Contains("D16", StringComparison.Ordinal);

    // A V# the plan cannot bind or enumerate is read from the access's registers when it runs. A raw access goes
    // through the page table. A formatted store and an MTBUF load, which carries its conversion format in the
    // instruction, take the device descriptor lowering, which reads the V# for the address and bounds.
    private void MarkRuntimeDescriptor(MemoryAccessInfo memory, bool deviceFormatStore)
    {
        memory.BufferDescriptor = new GuestBufferDescriptor
        {
            Provenance = BufferDescriptorProvenance.Runtime,
        };
        memory.DeviceDescriptor = deviceFormatStore || IsDeviceTypedLoad(memory);
        NoteDeviceAddresses(memory);
    }

    // Typed accesses and formatted stores. Past the budget only a formatted store without D16 (IsDeviceFormatStore) and
    // a typed load without D16 (IsDeviceTypedLoad) have a device lowering.
    private static bool NeedsBufferBinding(MemoryAccessInfo memory) =>
        memory.Kind == MemoryResourceKind.Buffer &&
        (memory.Opcode.StartsWith("TBuffer", StringComparison.Ordinal) || (memory.Formatted && memory.Access != MemoryAccess.Read));

    private uint AddBuffer(uint source, MemoryAccessInfo memory, uint pc)
    {
        for (var index = 0; index < _info.Buffers.Count; index++)
        {
            if (_info.Buffers[index].Source == source)
            {
                Merge(_info.Buffers[index], memory, pc);
                return (uint)index;
            }
        }

        if (_info.Buffers.Count >= ShaderResourceInfo.MaxBuffers)
        {
            return DescriptorConstants.NoIndex;
        }

        var resource = new BufferResource { Source = source, FirstUsePc = pc };
        Merge(resource, memory, pc);
        _info.Buffers.Add(resource);
        return (uint)(_info.Buffers.Count - 1);
    }

    private static void Merge(BufferResource resource, MemoryAccessInfo memory, uint pc)
    {
        var atomic = memory.Access == MemoryAccess.Atomic;
        var write = memory.Access == MemoryAccess.Write || atomic;
        resource.FirstUsePc = Math.Min(resource.FirstUsePc, pc);
        resource.MaxByteExtent = Math.Max(resource.MaxByteExtent, ByteExtent(memory));
        resource.Read |= !write || atomic;
        resource.Written |= write;
        resource.Atomic |= atomic;
        resource.Formatted |= memory.Formatted;
        if (memory.Formatted && !memory.Typed && memory.Access == MemoryAccess.Read)
        {
            resource.FormatLoadComponents = Math.Max(resource.FormatLoadComponents, FormatComponents(memory.Opcode));
        }

        resource.Scalar |= memory.Kind == MemoryResourceKind.ScalarBuffer;
    }

    private static uint FormatComponents(string opcode) =>
        opcode.EndsWith("Xyzw", StringComparison.Ordinal) ? 4u
        : opcode.EndsWith("Xyz", StringComparison.Ordinal) ? 3u
        : opcode.EndsWith("Xy", StringComparison.Ordinal) ? 2u
        : 1u;

    private uint AddImage(uint source, MemoryAccessInfo memory, uint pc)
    {
        var resourceClass = memory.ImageClass;
        var mip = resourceClass == ImageResourceClass.Storage && memory.ImageHasMip ? ImageMipMode.DynamicStorage : ImageMipMode.None;
        var depth = (memory.ImageSampleFlags & ImageSampleFlags.Compare) != 0;
        for (var index = 0; index < _info.Images.Count; index++)
        {
            var image = _info.Images[index];
            if (image.Source == source && image.ResourceClass == resourceClass && image.Dimension == memory.ImageDimension &&
                image.MipMode == mip && image.DepthCompare == depth && image.R128 == memory.ImageR128)
            {
                Merge(image, memory, pc);
                return (uint)index;
            }
        }

        var added = new ImageResource
        {
            Source = source,
            FirstUsePc = pc,
            ResourceClass = resourceClass,
            Dimension = memory.ImageDimension,
            MipMode = mip,
            DepthCompare = depth,
            R128 = memory.ImageR128,
        };
        Merge(added, memory, pc);
        _info.Images.Add(added);
        return (uint)(_info.Images.Count - 1);
    }

    private static void Merge(ImageResource image, MemoryAccessInfo memory, uint pc)
    {
        var atomic = memory.Access == MemoryAccess.Atomic;
        var write = memory.Access == MemoryAccess.Write || atomic;
        image.FirstUsePc = Math.Min(image.FirstUsePc, pc);
        image.Read |= !write || atomic;
        image.Written |= write;
        image.Atomic |= atomic;
        image.RawLoad |= memory.ImageRawLoad;
        image.Gather |= memory.Opcode.StartsWith("ImageGather", StringComparison.Ordinal);
        image.Atomic64 |= atomic && IsWideImageAtomic(memory);
        image.FloatAtomic |= atomic && memory.Opcode is "ImageAtomicFmin" or "ImageAtomicFmax" or "ImageAtomicFcmpswap";
    }

    // IMAGE_ATOMIC_* names a 64-bit texel by two data dwords (compare-swap: the new value and the comparison, four).
    private static bool IsWideImageAtomic(MemoryAccessInfo memory) =>
        System.Numerics.BitOperations.PopCount(memory.Dmask) == (memory.Opcode == "ImageAtomicCmpswap" ? 4 : 2);

    private uint AddSampler(uint source, uint pc)
    {
        for (var index = 0; index < _info.Samplers.Count; index++)
        {
            if (_info.Samplers[index].Source == source)
            {
                _info.Samplers[index].FirstUsePc = Math.Min(_info.Samplers[index].FirstUsePc, pc);
                return (uint)index;
            }
        }

        _info.Samplers.Add(new SamplerResource { Source = source, FirstUsePc = pc });
        return (uint)(_info.Samplers.Count - 1);
    }

    private void AddSampledPair(uint image, uint sampler, uint pc)
    {
        foreach (var pair in _info.SampledPairs)
        {
            if (pair.Image == image && pair.Sampler == sampler)
            {
                pair.FirstUsePc = Math.Min(pair.FirstUsePc, pc);
                return;
            }
        }

        _info.SampledPairs.Add(new SampledImagePair { Image = image, Sampler = sampler, FirstUsePc = pc });
    }

    private void AddMemoryPatch(int index, uint resource, uint sampler, bool hasSampler, uint pc)
    {
        for (var patch = 0; patch < _memoryPatches.Count; patch++)
        {
            var existing = _memoryPatches[patch];
            if (existing.Index != index)
            {
                continue;
            }

            if (existing.Resource != resource || (hasSampler && existing.HasSampler && existing.Sampler != sampler))
            {
                throw Failure(pc, "memory metadata is reused with incompatible resources");
            }

            if (hasSampler)
            {
                _memoryPatches[patch] = (index, resource, sampler, true);
            }

            return;
        }

        _memoryPatches.Add((index, resource, sampler, hasSampler));
    }

    // ---- collection ----

    // This access goes through the device-address page table. A store or an atomic through it can land on any
    // mapped guest page, and no host-side range says where.
    private void NoteDeviceAddresses(MemoryAccessInfo memory)
    {
        _info.UsesDeviceAddresses = true;
        if (memory.Access is MemoryAccess.Write or MemoryAccess.Atomic)
        {
            _info.WritesDeviceAddresses = true;
            _info.CountsThroughDeviceAddresses |= memory.Access == MemoryAccess.Atomic;
        }
    }

    private void Collect(int index)
    {
        var memory = _plan.Memory[index];
        var access = _plan.Accesses[index];
        var isBuffer = memory.Kind is MemoryResourceKind.Buffer or MemoryResourceKind.ScalarBuffer;
        var isAddress = memory.Kind is MemoryResourceKind.ScalarAddress or MemoryResourceKind.Flat or MemoryResourceKind.Global or MemoryResourceKind.Scratch;
        var isImage = memory.Kind == MemoryResourceKind.Image;
        if (memory.Opcode is "ImageBvhIntersectRay" or "ImageBvh64IntersectRay" or "ImageBvh8IntersectRay")
        {
            // BVH nodes are read through the device-address page table: traversal
            // reaches bottom-level trees whose bases only exist in guest memory.
            NoteDeviceAddresses(memory);
            return;
        }

        if (!isBuffer && !isAddress && !isImage)
        {
            return;
        }

        if (isBuffer && (_graph.Program.FunctionBufferAccesses.Contains(memory.Pc) || _plan.DeviceRecordCounts?.Contains(index) == true))
        {
            if (access?.Handle is not { Kind: ScalarValueKind.BufferHandle, Operands.Length: 4 })
                throw Failure(memory.Pc, "linked function buffer has no descriptor handle");
            memory.DeviceDescriptor = true;
            NoteDeviceAddresses(memory);
            return;
        }

        if (access is null)
        {
            if (HasIndirectPcTransferBefore(memory.Pc))
            {
                memory.PlanningOnly = true;
                return;
            }

            throw Failure(memory.Pc, "memory operation has no resource handle");
        }

        if (memory.PlanningOnly || IsIndirectPlanningMemory(index) || IsHeapPlanningMemory(index))
        {
            return;
        }

        if (isBuffer)
        {
            var deviceFormatStore = IsDeviceFormatStore(memory);

            // A front GS/HS shader can carry a second code object after
            // S_SETPC_B64. Until AGC supplies its continuation descriptor,
            // linear decoding sees that unreachable tail with undefined SGPRs.
            // Do not turn that dead instruction into a descriptor failure; the
            // live path has already transferred control through the PC pair.
            if (access.Handle is { Kind: ScalarValueKind.BufferHandle } unreachableHandle &&
                unreachableHandle.Operands.Any(value => value.IsUndefined) &&
                HasIndirectPcTransferBefore(memory.Pc))
            {
                memory.PlanningOnly = true;
                return;
            }

            // A buffer access can carry a descriptor assembled in vector lanes.  Its
            // record count/stride is not a host-evaluable scalar (the A6FE Little
            // Nightmares path is one example), but the Vulkan physical-storage-buffer
            // lowering can read the four descriptor words directly from shader
            // registers. Keep this narrow to vector-derived accesses; ordinary
            // malformed handles must still fail validation below.
            if (memory.Access is MemoryAccess.Read or MemoryAccess.Write &&
                access.Handle is { Kind: ScalarValueKind.BufferHandle } writeHandle)
            {
                var writeSource = MakeSource(writeHandle, 4, false, false, memory.Pc);
                if (writeSource.Dwords.Any(dword =>
                    HasUndefinedOrigin(dword, "VAdd3U32") ||
                    HasUndefinedOrigin(dword, "VCvtU32F32") ||
                    HasUndefinedOrigin(dword, "VRcpIflagF32")))
                {
                    MarkRuntimeDescriptor(memory, deviceFormatStore);
                    return;
                }
            }

            // A V# whose dwords are all read from a runtime scalar-memory address
            // (e.g. a descriptor-array entry indexed by a loop counter) cannot be
            // bound ahead of time. Record it as a runtime guest descriptor so the
            // backend can choose a lowering strategy for each access.
            // A vector access through a V# the draw can evaluate keeps the explicit binding.
            var allowComputedFormatDescriptor = memory.Formatted &&
                memory.Opcode.StartsWith("BufferLoadFormat", StringComparison.Ordinal);
            if (IsRuntimeDescriptorHandle(access.Handle, allowComputedFormatDescriptor) &&
                (memory.Kind != MemoryResourceKind.Buffer ||
                 !ValidateSource(MakeSource(access.Handle!, 4, false, false, memory.Pc), out _)))
            {
                // A formatted vector access can enumerate its bounded candidates; a scalar
                // buffer read only needs the descriptor's base, which its SGPRs already
                // hold, so it is addressed through the device-address page table.
                if (memory.Kind == MemoryResourceKind.Buffer &&
                    BufferCandidateTablePlanner.TryPlan(_plan, access.Handle!, index, out var table) &&
                    InternBufferCandidateTable(table, memory.Pc, index))
                {
                    memory.BufferDescriptor = new GuestBufferDescriptor
                    {
                        Provenance = BufferDescriptorProvenance.Runtime,
                    };
                    // Each candidate is a binding, whose stride an indexed access reads from shader data.
                    _info.UsesIndexedBuffers |= memory.IndexEnabled;
                    return;
                }

                // Without a bounded candidate table, a V# loaded from scalar-buffer
                // data is read through its descriptor registers on the device.
                if (deviceFormatStore || (memory.Kind == MemoryResourceKind.Buffer && IsDeviceLoadedBufferHandle(access.Handle)))
                {
                    memory.DeviceDescriptor = true;
                    NoteDeviceAddresses(memory);
                    return;
                }

                MarkRuntimeDescriptor(memory, deviceFormatStore);
                return;
            }

            // The GPU can read V# words from its SGPRs when memory loads or lane-derived
            // arithmetic produce the descriptor during execution. Of the typed accesses, only
            // a load the device lowering runs, and only when no more than its record count
            // comes from the lanes.
            if ((memory.Kind == MemoryResourceKind.ScalarBuffer && !IsHostBufferHandle(access.Handle)) ||
                (memory.Kind == MemoryResourceKind.Buffer &&
                    (IsDeviceLoadedBufferHandle(access.Handle) ||
                     (IsLaneDerivedBufferHandle(access.Handle, out var laneCountOnly) &&
                      (!memory.Opcode.StartsWith("TBuffer", StringComparison.Ordinal) || (laneCountOnly && IsDeviceTypedLoad(memory)))))))
            {
                memory.DeviceDescriptor = true;
                NoteDeviceAddresses(memory);
                return;
            }

            // A V# chosen by control flow (a phi over several descriptors) has no single source
            // to bind. Its SGPRs hold the selected descriptor when the access runs, so the
            // access reads it there, as the hardware does, through the device-address table.
            // A typed (tbuffer) access has no device lowering and keeps the plan error.
            if (memory.Kind == MemoryResourceKind.Buffer &&
                access.Handle is { Kind: ScalarValueKind.BufferHandle, Operands.Length: 4 } &&
                !memory.Opcode.StartsWith("TBuffer", StringComparison.Ordinal) &&
                ((!ValidateSource(MakeSource(access.Handle, 4, false, false, memory.Pc), out _, out var controlDependent) &&
                  controlDependent) ||
                 access.Handle.Operands.Any(DependsOnLoopCarriedRead)))
            {
                memory.DeviceDescriptor = true;
                NoteDeviceAddresses(memory);
                return;
            }

            var source = GetHandleSource(
                access.Handle,
                ScalarValueKind.BufferHandle,
                4,
                memory.Pc,
                memoryOpcode: memory.Opcode,
                memoryAccess: memory.Access);
            var resource = AddBuffer(source, memory, memory.Pc);
            if (resource == DescriptorConstants.NoIndex)
            {
                // Past the binding budget the access reads its V# from its SGPRs when it
                // runs, as the hardware does, and goes through the device-address table.
                // Typed stores and the D16 forms of typed loads and formatted stores still need a native binding.
                if (NeedsBufferBinding(memory) && !HasDeviceDescriptorLowering(memory))
                {
                    throw Failure(memory.Pc, $"buffer resource limit exceeded for {memory.Opcode}");
                }

                memory.DeviceDescriptor = true;
                NoteDeviceAddresses(memory);
                return;
            }

            memory.BufferDescriptor = new GuestBufferDescriptor
            {
                Provenance = BufferDescriptorProvenance.Static,
                StaticResource = resource,
            };
            // An indexed access through a binding reads the binding's stride from shader data. A V# read on the device
            // (the returns above) carries its own stride.
            _info.UsesIndexedBuffers |= memory.IndexEnabled;
            AddMemoryPatch(index, resource, 0, false, memory.Pc);
            return;
        }

        if (isAddress)
        {
            if (memory.Kind == MemoryResourceKind.Scratch)
            {
                // Scratch is invocation-private shader storage. It has no host
                // resource handle or descriptor-table binding to materialize.
                return;
            }

            if (access.Handle is null || access.Handle.Kind != ScalarValueKind.AddressHandle)
            {
                throw Failure(memory.Pc, "address operation requires an address handle");
            }

            if (access.Handle.Operands.Length != 2)
            {
                throw Failure(memory.Pc, "an address handle must have two address dwords");
            }

            NoteDeviceAddresses(memory);
            return;
        }

        // A fused shader resumes through S_SETPC_B64.  The continuation can
        // legitimately consume the image descriptor carried in the incoming
        // SGPR state, while the standalone resource graph only sees the first
        // code object and therefore has no provenance for those dwords.  Do
        // not reject the whole program for that cross-object bookkeeping gap;
        // leave the access unplanned so the continuation path can supply its
        // descriptor at runtime.
        if (isImage &&
            access.Handle is { Kind: ScalarValueKind.ImageHandle } continuationImage &&
            continuationImage.Operands.Any(value => value.IsUndefined) &&
            HasIndirectPcTransferBefore(memory.Pc))
        {
            memory.PlanningOnly = true;
            return;
        }

        if (memory.ImageClass == ImageResourceClass.None)
        {
            throw Failure(memory.Pc, "image operation has invalid resource kind");
        }

        uint imageSource;
        var indirect = _indirectImages.FirstOrDefault(plan => ReferenceEquals(plan.Handle, access.Handle));
        if (indirect is not null)
        {
            imageSource = indirect.Source;
        }
        else
        {
            imageSource = HeapRecordFor(access.Handle, sampler: false)?.Source ??
                CallRecordFor(access.Handle, sampler: false)?.Source ??
                GetHandleSource(access.Handle, ScalarValueKind.ImageHandle, 8, memory.Pc);
        }

        var image = AddImage(imageSource, memory, memory.Pc);
        if (image == DescriptorConstants.NoIndex)
        {
            throw Failure(memory.Pc, "image resource limit exceeded");
        }

        uint sampler = 0;
        if (memory.NeedsSampler)
        {
            if (access.SamplerHandle is null)
            {
                throw Failure(memory.Pc, "sampled image operation has no sampler handle");
            }

            var sampleAdjust = (memory.ImageSampleFlags & ImageSampleFlags.Adjust) != 0;
            var samplerSource = HeapRecordFor(access.SamplerHandle, sampler: true)?.Source ??
                CallRecordFor(access.SamplerHandle, sampler: true)?.Source ??
                GetHandleSource(access.SamplerHandle, ScalarValueKind.SamplerHandle, 4, memory.Pc, sampler: true, sampleAdjust);
            sampler = AddSampler(samplerSource, memory.Pc);
            if (sampler == DescriptorConstants.NoIndex)
            {
                throw Failure(memory.Pc, "sampler resource limit exceeded");
            }

            AddSampledPair(image, sampler, memory.Pc);
        }

        AddMemoryPatch(index, image, sampler, memory.NeedsSampler, memory.Pc);
    }

    private void LinkImageAliases()
    {
        foreach (var buffer in _info.Buffers)
        {
            var bufferSource = _sources[(int)buffer.Source];
            if (bufferSource.DwordCount != 4)
            {
                continue;
            }

            for (var image = 0; image < _info.Images.Count; image++)
            {
                var imageSource = _sources[(int)_info.Images[image].Source];
                if (imageSource.DwordCount != 8 || imageSource.IndirectImage is not null || imageSource.CallRecord is not null)
                {
                    continue;
                }

                var alias = true;
                for (var dword = 0; dword < 4 && alias; dword++)
                {
                    alias = _graph.Equivalent(bufferSource.Dwords[dword], imageSource.Dwords[dword]);
                }

                if (alias)
                {
                    buffer.ImageAlias = (uint)image;
                    break;
                }
            }
        }
    }

    // ---- bindless heap records ----

    private HeapRecordPlan? HeapRecordFor(ScalarValue? handle, bool sampler)
    {
        foreach (var plan in _heapRecords)
        {
            if (plan.Sampler == sampler && ReferenceEquals(plan.Handle, handle))
            {
                return plan;
            }
        }

        return null;
    }

    private bool IsHeapPlanningMemory(int index) =>
        _heapRecords.Any(plan => plan.SuppressMemoryReads && plan.Memory.Contains(index)) ||
        _callRecords.Any(plan => plan.SuppressMemoryReads && plan.Memory.Contains(index));

    // ---- call records ----

    private HeapRecordPlan? CallRecordFor(ScalarValue? handle, bool sampler)
    {
        foreach (var plan in _callRecords)
        {
            if (plan.Sampler == sampler && ReferenceEquals(plan.Handle, handle))
            {
                return plan;
            }
        }

        return null;
    }

    // With the bindless heap, a sampled image or sampler whose dwords a linked callee reads through its record's run-time
    // argument (consecutive scalar reads at immediate offsets from the pair its call entry kept) is a call record: the host
    // resolves it for every record of the dispatch's tables, and the shader picks its record's at run time.
    private void PlanCallRecords()
    {
        if (!_callRecordsEnabled || _plan.CallRecordArguments.Count == 0)
        {
            return;
        }

        for (var index = 0; index < _plan.Memory.Count; index++)
        {
            var memory = _plan.Memory[index];
            if (memory.Kind != MemoryResourceKind.Image || memory.ImageClass != ImageResourceClass.Sampled ||
                _plan.Accesses[index] is not { } access)
            {
                continue;
            }

            if (access.Handle is { } image && !_indirectImages.Any(plan => ReferenceEquals(plan.Handle, image)) &&
                HeapRecordFor(image, sampler: false) is null)
            {
                TryPlanCallRecord(image, sampler: false, memory.Pc);
            }

            if (memory.NeedsSampler && access.SamplerHandle is { } samplerHandle && HeapRecordFor(samplerHandle, sampler: true) is null)
            {
                TryPlanCallRecord(samplerHandle, sampler: true, memory.Pc);
            }
        }
    }

    private void TryPlanCallRecord(ScalarValue handle, bool sampler, uint pc)
    {
        var width = sampler ? 4 : 8;
        var expected = sampler ? ScalarValueKind.SamplerHandle : ScalarValueKind.ImageHandle;
        if (handle.Kind != expected || handle.Operands.Length != width || CallRecordFor(handle, sampler) is not null)
        {
            return;
        }

        var reads = handle.Operands.Select(Invariant).ToArray();
        if (reads[0].Kind != ScalarValueKind.ScalarAddressWord || reads[0].MemoryIndex < 0 || reads[0].MemoryIndex >= _plan.Memory.Count)
        {
            return;
        }

        var address = reads[0].Operands[0];
        var offset = reads[0].Operands[1];
        var first = _plan.Memory[reads[0].MemoryIndex];
        if (address.Kind != ScalarValueKind.AddressHandle || address.Operands.Length != 2 || !offset.IsConstant ||
            offset.ConstantU32 != 0 || first.Kind != MemoryResourceKind.ScalarAddress || unchecked((int)first.Offset) < 0 ||
            !IsCallRecordArgument(address))
        {
            return;
        }

        // A sampler's words still load: the image instructions read them as a sampler, which the consumer check does not allow.
        var memoryIndices = new int[width];
        var suppress = !sampler;
        for (var dword = 0; dword < width; dword++)
        {
            var read = reads[dword];
            if (read.Kind != ScalarValueKind.ScalarAddressWord || read.MemoryIndex < 0 || read.MemoryIndex >= _plan.Memory.Count)
            {
                return;
            }

            var memory = _plan.Memory[read.MemoryIndex];
            if (memory.Kind != MemoryResourceKind.ScalarAddress || memory.DataBits != 32 || memory.DataDwords != 1 ||
                memory.Offset != first.Offset + (uint)dword * sizeof(uint) ||
                !_graph.Equivalent(read.Operands[0], address) || !_graph.Equivalent(read.Operands[1], offset))
            {
                return;
            }

            memoryIndices[dword] = read.MemoryIndex;
            suppress = suppress && MemoryIndexBelongsTo(read.MemoryIndex, read) && UsesOnly(read, [handle]) &&
                HasOnlyImageConsumers(memory, handle);
        }

        var instruction = _graph.Program.Instructions.FirstOrDefault(candidate => candidate.Pc == pc);
        var source = InternSource(new DescriptorSource
        {
            Dwords = Enumerable.Repeat(_graph.Constant(0u), width).ToArray(),
            CallRecord = new CallRecordSelector(first.Offset, (uint)width * sizeof(uint))
            {
                Cube = !sampler && instruction?.Control is Gen5ImageControl { Dimension: 3 },
            },
        });
        _callRecords.Add(new HeapRecordPlan
        {
            Handle = handle,
            Source = source,
            Sampler = sampler,
            SuppressMemoryReads = suppress,
            Memory = memoryIndices,
            Reads = reads,
        });
        _info.UsesBindlessHeap = true;
        _info.UsesCallRecords = true;
    }

    // The pair a run-time call entry kept, when the host cannot evaluate it: a record's argument.
    private bool IsCallRecordArgument(ScalarValue address)
    {
        foreach (var (low, high) in _plan.CallRecordArguments.Values)
        {
            if (_graph.Equivalent(address.Operands[0], low) && _graph.Equivalent(address.Operands[1], high))
            {
                return !_plan.ValidateRuntimeValue(low) || !_plan.ValidateRuntimeValue(high);
            }
        }

        return false;
    }

    // Whether every access through the handle is a sampled image, which a heap record serves once the heap is set.
    private bool HeapServesImage(ScalarValue handle)
    {
        if (!_bindlessHeap)
        {
            return false;
        }

        for (var index = 0; index < _plan.Memory.Count; index++)
        {
            if (_plan.Accesses[index]?.Handle is { } other && ReferenceEquals(other, handle) &&
                (_plan.Memory[index].Kind != MemoryResourceKind.Image || _plan.Memory[index].ImageClass != ImageResourceClass.Sampled))
            {
                return false;
            }
        }

        return true;
    }

    // With the heap set, a sampled image or sampler whose dwords are read from one heap V# at an offset the host cannot
    // evaluate becomes a heap record. A descriptor another plan reads keeps that plan.
    private void PlanHeapRecords()
    {
        if (!_bindlessHeap)
        {
            return;
        }

        for (var index = 0; index < _plan.Memory.Count; index++)
        {
            var memory = _plan.Memory[index];
            if (memory.Kind != MemoryResourceKind.Image || memory.ImageClass != ImageResourceClass.Sampled ||
                _plan.Accesses[index] is not { } access)
            {
                continue;
            }

            if (access.Handle is { } image && !_indirectImages.Any(plan => ReferenceEquals(plan.Handle, image)))
            {
                TryPlanHeapRecord(image, sampler: false, memory.Pc, memory.ImageR128);
            }

            if (memory.NeedsSampler && access.SamplerHandle is { } samplerHandle)
            {
                TryPlanHeapRecord(samplerHandle, sampler: true, memory.Pc, r128: false,
                    sampleAdjust: (memory.ImageSampleFlags & ImageSampleFlags.Adjust) != 0);
            }
        }
    }

    private void TryPlanHeapRecord(ScalarValue handle, bool sampler, uint pc, bool r128, bool sampleAdjust = false)
    {
        var width = sampler ? 4 : 8;
        var expected = sampler ? ScalarValueKind.SamplerHandle : ScalarValueKind.ImageHandle;
        if (handle.Kind != expected || handle.Operands.Length != width || HeapRecordFor(handle, sampler) is not null)
        {
            return;
        }

        var reads = handle.Operands.Select(Invariant).ToArray();
        // A heap record is shared by every access through this handle. Strip adjust-only
        // bits for the host sampler only if every consumer uses the adjust instruction.
        if (sampleAdjust && reads[3].Kind != ScalarValueKind.ScalarBufferWord &&
            !Enumerable.Range(0, _plan.Accesses.Length).Any(i => ReferenceEquals(_plan.Accesses[i]?.SamplerHandle, handle) &&
                (_plan.Memory[i].ImageSampleFlags & ImageSampleFlags.Adjust) == 0))
        {
            reads[3] = Invariant(CanonicalizeSampleAdjustDword3(reads[3]));
        }

        // A descriptor read through a pointer that a heap record holds: the record's pointer field is the key, and the
        // descriptor lies at the reads' immediate offset past what it points at.
        var key = reads[0];
        uint? pointee = null;
        if (PointerFieldOf(reads[0]) is { } field)
        {
            key = field;
            pointee = _plan.Memory[reads[0].MemoryIndex].Offset;
        }

        var first = ScalarReadMemory(key, out var keyMemoryIndex);
        if (first is null)
        {
            if (!sampler)
            {
                TryPlanAddressHeapRecord(handle, reads, pc, r128);
            }

            return;
        }

        var heapHandle = key.Operands[0];
        var offset = key.Operands[1];
        if (heapHandle.Kind != ScalarValueKind.BufferHandle || _plan.ValidateRuntimeValue(offset))
        {
            return;
        }

        // An R128 descriptor is four words: the registers after it can hold anything (a shader packs samplers or another
        // descriptor there), so they need not be the next words of the record.
        var required = r128 ? 4 : width;
        // A sampler's words still load: the image instructions read them as a sampler, which the consumer check does not allow.
        var memoryIndices = new int[width];
        var suppress = !sampler;
        for (var dword = 0; dword < width; dword++)
        {
            var read = reads[dword];
            var memory = pointee is null ? ScalarReadMemory(read, out var memoryIndex) : PointeeReadMemory(read, out memoryIndex);
            if (memory is null ||
                (pointee is null
                    ? memory.Offset != first.Offset + (uint)dword * sizeof(uint) ||
                      !_graph.Equivalent(read.Operands[0], heapHandle) || !_graph.Equivalent(read.Operands[1], offset)
                    : memory.Offset != pointee.Value + (uint)dword * sizeof(uint) || !_graph.Equivalent(read.Operands[0], reads[0].Operands[0])))
            {
                if (dword < required)
                {
                    return;
                }

                memoryIndices = memoryIndices[..dword];
                break;
            }

            memoryIndices[dword] = memoryIndex;
            suppress = suppress && MemoryIndexBelongsTo(memoryIndex, read) && UsesOnly(read, [handle]) &&
                HasOnlyImageConsumers(memory, handle);
        }

        var heapSource = InternRuntimeSource(heapHandle, pc);
        if (heapSource == DescriptorConstants.NoIndex)
        {
            return;
        }

        // The immediate of the descriptor's s_load is signed: a descriptor can lie before the pointer's target.
        AddHeapRecord(handle, sampler, pc, heapSource, keyMemoryIndex, first.Offset, width, memoryIndices, reads, suppress, r128,
            unchecked((int?)pointee));
    }

    // A T# table read through a 64-bit address (s_load from user data) rather than a V#: the address and the table's
    // length make a raw V# over it, whose packed 32-byte records the shader picks by the dynamic offset of its load.
    // The table's length is unknown: the view starts at the immediate's record and grows with the records the shader reads.
    private void TryPlanAddressHeapRecord(ScalarValue handle, ScalarValue[] reads, uint pc, bool r128)
    {
        const int width = 8;
        var head = reads[0];
        if (head.Kind != ScalarValueKind.ScalarAddressWord || head.MemoryIndex < 0 || head.MemoryIndex >= _plan.Memory.Count)
        {
            return;
        }

        var first = _plan.Memory[head.MemoryIndex];
        var heapHandle = head.Operands[0];
        var offset = head.Operands[1];
        if (first.Kind != MemoryResourceKind.ScalarAddress || first.DataBits != 32 || first.DataDwords != 1 ||
            heapHandle.Kind != ScalarValueKind.AddressHandle || heapHandle.Operands.Length != 2 || _plan.ValidateRuntimeValue(offset))
        {
            return;
        }

        var address = heapHandle.Operands.Select(word => _graph.ResolveInvariantPhi(word)).ToArray();
        if (address.Any(word => word is null || word.Type != ScalarValueType.U32 || !_plan.ValidateRuntimeValue(word)))
        {
            return;
        }

        var users = DenseSiblingHandles(handle, reads);
        var memoryIndices = new int[width];
        var suppress = true;
        for (var dword = 0; dword < width; dword++)
        {
            var read = reads[dword];
            if (read.Kind != ScalarValueKind.ScalarAddressWord || read.MemoryIndex < 0 || read.MemoryIndex >= _plan.Memory.Count)
            {
                return;
            }

            var memory = _plan.Memory[read.MemoryIndex];
            if (memory.Kind != MemoryResourceKind.ScalarAddress || memory.DataBits != 32 || memory.DataDwords != 1 ||
                memory.Offset != first.Offset + (uint)dword * sizeof(uint) ||
                !SameAddressHandle(read.Operands[0], heapHandle) || !_graph.Equivalent(read.Operands[1], offset))
            {
                return;
            }

            memoryIndices[dword] = read.MemoryIndex;
            suppress = suppress && MemoryIndexBelongsTo(read.MemoryIndex, read) && UsesOnly(read, users) &&
                HasOnlyImageConsumers(memory, handle);
        }

        // The initial view holds the records up to the one the immediate names; the shader reports the records it reads past
        // that (BindlessHeap.RequestWords) and the host grows the view for the draws that follow.
        var bytes = ((ulong)first.Offset / BindlessHeap.ImageRecordBytes + 1) * BindlessHeap.ImageRecordBytes;
        var heapView = new DescriptorSource
        {
            Dwords = [address[0]!, address[1]!, _graph.Constant((uint)Math.Min(bytes, uint.MaxValue)), _graph.Constant(0u)],
        };
        if (!ValidateSource(heapView, out _))
        {
            return;
        }

        AddHeapRecord(handle, sampler: false, pc, InternSource(heapView), memoryIndices[0], first.Offset, width, memoryIndices, reads, suppress,
            r128, pointee: null);
    }

    private void AddHeapRecord(ScalarValue handle, bool sampler, uint pc, uint heapSource, int keyMemoryIndex, uint immediate, int width,
        int[] memoryIndices, ScalarValue[] reads, bool suppress, bool r128, int? pointee)
    {
        var instruction = _graph.Program.Instructions.FirstOrDefault(candidate => candidate.Pc == pc);
        var source = InternSource(new DescriptorSource
        {
            Dwords = Enumerable.Repeat(_graph.Constant(0u), width).ToArray(),
            Heap = new HeapRecordSelector(heapSource, keyMemoryIndex, immediate, (uint)width * sizeof(uint))
            {
                PointeeOffset = pointee,
                Cube = !sampler && instruction?.Control is Gen5ImageControl { Dimension: 3 },
                R128 = r128,
            },
        });
        _heapRecords.Add(new HeapRecordPlan
        {
            Handle = handle,
            Source = source,
            Sampler = sampler,
            SuppressMemoryReads = suppress,
            Memory = memoryIndices,
            Reads = reads[..memoryIndices.Length],
        });
        _info.UsesBindlessHeap = true;
    }

    // A scalar address read at an immediate offset from an address pair that is one 64-bit pointer field, both halves read
    // from one heap V# at the same offset: the low half's read, or null.
    private ScalarValue? PointerFieldOf(ScalarValue read)
    {
        if (PointeeReadMemory(read, out _) is null || read.Operands[0] is not { Kind: ScalarValueKind.AddressHandle, Operands.Length: 2 } address)
        {
            return null;
        }

        var low = Invariant(address.Operands[0]);
        var high = Invariant(address.Operands[1]);
        var lowMemory = ScalarReadMemory(low, out _);
        var highMemory = ScalarReadMemory(high, out _);
        return lowMemory is not null && highMemory is not null && highMemory.Offset == lowMemory.Offset + sizeof(uint) &&
            _graph.Equivalent(low.Operands[0], high.Operands[0]) && _graph.Equivalent(low.Operands[1], high.Operands[1])
            ? low
            : null;
    }

    // One dword a scalar load reads at an immediate offset from an address pair.
    private MemoryAccessInfo? PointeeReadMemory(ScalarValue read, out int index)
    {
        index = read.MemoryIndex;
        if (read.Kind != ScalarValueKind.ScalarAddressWord || index < 0 || index >= _plan.Memory.Count ||
            read.Operands[1] is not { IsConstant: true, ConstantU32: 0 })
        {
            return null;
        }

        var memory = _plan.Memory[index];
        return memory.Kind == MemoryResourceKind.ScalarAddress && memory.DataBits == 32 && memory.DataDwords == 1 ? memory : null;
    }

    // ---- indirect images ----

    private bool IsIndirectPlanningMemory(int index) =>
        _indirectImages.Any(plan => plan.SuppressMemoryReads && plan.Memory.Contains(index));

    private bool HasIndirectPcTransferBefore(uint pc)
    {
        var previousEnd = 0u;
        foreach (var instruction in _graph.Program.Instructions)
        {
            if (instruction.Pc >= pc)
            {
                break;
            }

            if (instruction.Opcode is "SSetpcB64" or "SRfeB64")
            {
                return true;
            }

            // Fused shaders replace the S_SETPC marker with a NOP and append
            // the continuation at its real address.  The PC discontinuity is
            // the remaining reliable boundary when the marker is gone.
            if (previousEnd != 0 && instruction.Pc > previousEnd)
            {
                return true;
            }

            previousEnd = instruction.Pc + (uint)(instruction.Words.Count * sizeof(uint));
        }

        return false;
    }

    private void PlanIndirectImages()
    {
        for (var index = 0; index < _plan.Memory.Count; index++)
        {
            var memory = _plan.Memory[index];
            if (memory.Kind != MemoryResourceKind.Image || _plan.Accesses[index]?.Handle is not { } handle ||
                _indirectImages.Any(plan => ReferenceEquals(plan.Handle, handle)) ||
                _preferHeapRecords && HeapRecordFor(handle, sampler: false) is not null)
            {
                continue;
            }

            if (TryMakeIndirectImage(handle, memory.Pc, out var plan) ||
                TryMakeDenseIndirectImage(handle, memory.Pc, out plan) ||
                TryMakeDirectImage(handle, out plan) || TryMakeFirstLaneImage(handle, out plan))
            {
                _indirectImages.Add(plan);
            }
        }
    }

    private MemoryAccessInfo? ScalarReadMemory(ScalarValue read, out int index)
    {
        index = read.MemoryIndex;
        if (read.Kind != ScalarValueKind.ScalarBufferWord || index >= _plan.Memory.Count)
        {
            return null;
        }

        var memory = _plan.Memory[index];
        return memory.Kind is MemoryResourceKind.ScalarBuffer or MemoryResourceKind.Buffer &&
            memory.DataBits == 32 && memory.DataDwords == 1 ? memory : null;
    }

    private bool MemoryIndexBelongsTo(int index, ScalarValue owner) =>
        !_readsByMemory.TryGetValue(index, out var readers) || readers.All(reader => ReferenceEquals(reader, owner));

    private bool UsesOnly(ScalarValue value, IReadOnlyList<ScalarValue> users) =>
        UsesOnlyThroughInvariantPhis(value, value, users, []);

    // A phi that only merges the value with itself forwards it, so its users are the value's users.
    private bool UsesOnlyThroughInvariantPhis(ScalarValue origin, ScalarValue value, IReadOnlyList<ScalarValue> users, HashSet<ScalarValue> visited)
    {
        if (!_uses.TryGetValue(value, out var uses) || uses.Count == 0)
        {
            return false;
        }

        foreach (var user in uses)
        {
            if (users.Any(candidate => ReferenceEquals(candidate, user)))
            {
                continue;
            }

            if (user.Kind != ScalarValueKind.Phi || !ReferenceEquals(_graph.ResolveInvariantPhi(user), origin))
            {
                return false;
            }

            if (visited.Add(user) && !UsesOnlyThroughInvariantPhis(origin, user, users, visited))
            {
                return false;
            }
        }

        return true;
    }

    private ScalarValue Invariant(ScalarValue value) => _graph.ResolveInvariantPhi(value) ?? value;

    private bool MakeRuntimeBufferSource(ScalarValue handle, uint pc, out uint sourceIndex, out DescriptorSource source)
    {
        sourceIndex = 0;
        source = null!;
        if (handle.Kind != ScalarValueKind.BufferHandle)
        {
            return false;
        }

        source = MakeSource(handle, 4, false, false, pc);
        if (!ValidateSource(source, out _))
        {
            return false;
        }

        sourceIndex = InternSource(source);
        return true;
    }

    private bool MakeRuntimeAddressSource(ScalarValue handle, uint pc, out uint sourceIndex, out DescriptorSource source)
    {
        sourceIndex = 0;
        source = null!;
        if (handle.Kind != ScalarValueKind.AddressHandle)
        {
            return false;
        }

        source = MakeSource(handle, 2, false, false, pc);
        if (!ValidateSource(source, out _))
        {
            return false;
        }

        sourceIndex = InternSource(source);
        return true;
    }

    // A shifted selector (allowShift) is matched only for an image the bindless heap cannot serve.
    private static bool MatchMaterialOffset(ScalarValue value, bool allowShift, out ScalarValue selector, out uint stride, out uint offset)
    {
        selector = null!;
        stride = 0;
        offset = 0;
        if (value.Kind == ScalarValueKind.Operation && value.Operation == ScalarOperation.IAdd32)
        {
            if (value.Operands[0].IsConstant)
            {
                offset = value.Operands[0].ConstantU32;
                value = value.Operands[1];
            }
            else if (value.Operands[1].IsConstant)
            {
                offset = value.Operands[1].ConstantU32;
                value = value.Operands[0];
            }
            else
            {
                return false;
            }
        }

        if (value.Kind != ScalarValueKind.Operation) return false;
        if (allowShift && value.Operation == ScalarOperation.ShiftLeft32 && value.Operands[1].IsConstant)
        {
            selector = value.Operands[0];
            stride = 1u << (int)(value.Operands[1].ConstantU32 & 31);
            return true;
        }
        if (value.Operation != ScalarOperation.IMul32) return false;

        if (value.Operands[0].IsConstant)
        {
            stride = value.Operands[0].ConstantU32;
            selector = value.Operands[1];
        }
        else if (value.Operands[1].IsConstant)
        {
            stride = value.Operands[1].ConstantU32;
            selector = value.Operands[0];
        }
        else
        {
            return false;
        }

        return stride != 0;
    }

    // A material-table key selects a heap record whose eight dwords are the image
    // descriptor. The key read, the heap reads and their shift must feed nothing else.
    private bool TryMakeIndirectImage(ScalarValue handle, uint pc, out IndirectImagePlan plan)
    {
        plan = null!;
        if (handle.Kind != ScalarValueKind.ImageHandle || handle.Operands.Length != 8)
        {
            return false;
        }

        var heapReads = new ScalarValue[8];
        ScalarValue? heapHandle = null;
        ScalarValue? heapOffset = null;
        var memoryIndices = new int[8];
        for (var dword = 0; dword < 8; dword++)
        {
            var read = Invariant(handle.Operands[dword]);
            heapReads[dword] = read;
            var memory = ScalarReadMemory(read, out var memoryIndex);
            if (memory is null || memory.Offset != (uint)dword * sizeof(uint) || !MemoryIndexBelongsTo(memoryIndex, read))
            {
                return false;
            }

            var currentHandle = read.Operands[0];
            if (heapHandle is not null && !ReferenceEquals(currentHandle, heapHandle))
            {
                return false;
            }

            heapHandle = currentHandle;
            if (dword == 0)
            {
                heapOffset = Invariant(read.Operands[1]);
            }
            else if (!_graph.Equivalent(heapOffset!, Invariant(read.Operands[1])))
            {
                return false;
            }

            memoryIndices[dword] = memoryIndex;
        }

        if (heapOffset!.Kind != ScalarValueKind.Operation || heapOffset.Operation != ScalarOperation.ShiftLeft32 ||
            !heapOffset.Operands[1].IsConstant || heapOffset.Operands[1].ConstantU32 != 5)
        {
            return false;
        }

        var materialRead = Invariant(heapOffset.Operands[0]);
        var materialMemory = ScalarReadMemory(materialRead, out var materialMemoryIndex);
        if (materialMemory is null || !MemoryIndexBelongsTo(materialMemoryIndex, materialRead))
        {
            return false;
        }

        var materialHandle = materialRead.Operands[0];
        if (!MatchMaterialOffset(Invariant(materialRead.Operands[1]), !HeapServesImage(handle), out var selector, out var selectorStride,
                out var selectorOffset))
        {
            return false;
        }

        // A selector every lane shares (a loop counter, a user data dword) needs the candidate table only when the host
        // cannot evaluate the descriptor as one runtime value; otherwise the direct source stays exact.
        if (selector.Kind != ScalarValueKind.FirstLane && ValidateSource(new DescriptorSource { Dwords = handle.Operands }, out _))
        {
            return false;
        }

        if (!UsesOnly(materialRead, [heapOffset]) || !UsesOnly(heapOffset, heapReads))
        {
            return false;
        }

        foreach (var read in heapReads)
        {
            if (!UsesOnly(read, [handle]))
            {
                return false;
            }
        }

        if (!MakeRuntimeBufferSource(materialHandle, pc, out var materialSourceIndex, out var materialSource) ||
            !MakeRuntimeBufferSource(heapHandle!, pc, out var heapSourceIndex, out var heapSource))
        {
            return false;
        }

        var imageDwords = new ScalarValue[8];
        Array.Copy(materialSource.Dwords, 0, imageDwords, 0, 4);
        Array.Copy(heapSource.Dwords, 0, imageDwords, 4, 4);
        var imageSource = new DescriptorSource
        {
            Dwords = imageDwords,
            IndirectImage = new IndirectImageSelector(materialSourceIndex, heapSourceIndex, selectorStride, selectorOffset, 0)
            {
                SelectorValues = IndirectSelectorValues.Create(_plan, selector),
                SelectorBound = IndirectSelectorBound.TryCreate(_plan, selector),
                MaterialImmediate = materialMemory.Offset,
                SharedSelector = selector.Kind != ScalarValueKind.FirstLane,
            },
        };

        plan = new IndirectImagePlan
        {
            Handle = handle,
            Source = InternSource(imageSource),
            Key = materialRead,
            HeapSource = heapSourceIndex,
            Memory = memoryIndices,
            Reads = heapReads,
        };
        return true;
    }
}
