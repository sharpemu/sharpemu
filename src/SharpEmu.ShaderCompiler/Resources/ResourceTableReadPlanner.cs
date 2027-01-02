// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Generic;
using System.Linq;

namespace SharpEmu.ShaderCompiler.Resources;

// Collects the scalar reads reachable from descriptor handles. Reads with an immediate
// offset receive compact flattened-table slots; dynamic offsets stay explicit.
public sealed class ResourceTableReadPlanner
{
    private readonly ScalarValueGraph _graph;
    private readonly RuntimeValueValidator _validator;
    private readonly ShaderStage _stage;
    private readonly ulong _hash;
    private readonly bool _scalarDataOnDevice;
    private readonly DeviceRecordCountPlan? _deviceRecordCounts;
    // Leave every scalar word on the device that the host does not bind with, not only those at an immutable address.
    private readonly bool _allDeviceWords;
    private readonly bool _bindlessHeap;
    // While an image's words are collected for a host with a bindless heap: an index only the shader knows is a heap
    // record's, which the host resolves from the heap's V# alone.
    private bool _skipDeviceIndices;
    private readonly List<ResourceTableRead> _reads = [];
    private readonly List<ScalarValue> _dynamicReads = [];
    private readonly HashSet<ScalarValue> _dynamicReadSet = [];
    private readonly Dictionary<int, List<int>> _slotsByHash = [];
    private readonly List<(ScalarValue Read, uint Slot)> _patches = [];
    private readonly Dictionary<int, uint> _flattenedSlotByMemoryIndex = [];
    private readonly List<ScalarValue> _visiting = [];
    private readonly HashSet<ScalarValue> _visited = [];
    private readonly Dictionary<ScalarValue, ScalarValue> _replacements = [];

    private ResourceTableReadPlanner(ScalarValueGraph graph, ShaderStage stage, ulong hash, bool scalarDataOnDevice,
        DeviceRecordCountPlan? deviceRecordCounts, bool allDeviceWords, bool bindlessHeap)
    {
        _graph = graph;
        _validator = new RuntimeValueValidator(graph, graph.UserDataBase, graph.UserDataCount, 0);
        _stage = stage;
        _hash = hash;
        _deviceRecordCounts = deviceRecordCounts;
        _scalarDataOnDevice = scalarDataOnDevice && stage == ShaderStage.Compute && graph.CallArgumentRegisters == 0 &&
            !Gen5ShaderCallLinker.IsLinked(graph.Program) &&
            !graph.Program.Instructions.Any(instruction => instruction.Opcode is "SSetpcB64" or "SSwappcB64" or "SRfeB64");
        _allDeviceWords = _scalarDataOnDevice && allDeviceWords;
        _bindlessHeap = bindlessHeap;
    }

    public sealed record Result(
        IReadOnlyList<ResourceTableRead> Reads,
        IReadOnlyList<ScalarValue> DynamicReads,
        IReadOnlyDictionary<ScalarValue, ScalarValue> Replacements,
        IReadOnlyDictionary<int, uint> FlattenedSlotByMemoryIndex,
        bool ScalarDataOnDevice);

    public static Result Plan(ScalarValueGraph graph, ShaderStage stage, ulong hash, bool scalarDataOnDevice = false,
        DeviceRecordCountPlan? deviceRecordCounts = null, bool allDeviceWords = false, bool bindlessHeap = false) =>
        new ResourceTableReadPlanner(graph, stage, hash, scalarDataOnDevice, deviceRecordCounts, allDeviceWords, bindlessHeap).Run();

    // A descriptor assembled from a record the shader writes must see those stores, even in a one-thread dispatch.
    private void MarkStoredWords()
    {
        // The stride occupies the upper half of a buffer descriptor's second word.
        ScalarValue AddressHigh(ScalarValue high)
        {
            if (high.IsConstant) return _graph.Constant(high.ConstantU32 & 0xFFFF);
            if (high is not { Operation: ScalarOperation.Or32, Operands: [var left, var right] }) return high;
            return right.IsConstant && (right.ConstantU32 & 0xFFFF) == 0 ? left
                : left.IsConstant && (left.ConstantU32 & 0xFFFF) == 0 ? right : high;
        }

        // An offset that only the dispatch knows is left out, and the immediates are compared.
        static uint Known(ScalarValue? offset) => offset is { IsConstant: true } ? offset.ConstantU32 : 0;

        HashSet<(ScalarValue Low, ScalarValue High, uint Offset)>? stores = null;
        for (var index = 0; index < _graph.Memory.Count; index++)
        {
            var memory = _graph.Memory[index];
            if (_graph.Accesses[index] is not { Handle: { } handle } access) continue;
            if (memory.Kind == MemoryResourceKind.Buffer && memory.Access == MemoryAccess.Write &&
                !memory.IndexEnabled && !memory.OffsetEnabled && !memory.Formatted && !memory.Typed && memory.DataBits == 32)
            {
                var high = AddressHigh(handle.Operands[1]);
                stores ??= [];
                for (uint word = 0; word < memory.DataDwords; word++)
                    stores.Add((handle.Operands[0], high, memory.Offset + Known(access.Offset) + word * sizeof(uint)));
            }
            else if (stores is not null && memory.Kind is MemoryResourceKind.ScalarAddress or MemoryResourceKind.ScalarBuffer)
            {
                // The two low bits are left out as in ResolveRawAddress.
                var offset = Known(access.Read?.Operands[1]);
                var (high, word) = memory.Kind == MemoryResourceKind.ScalarBuffer
                    ? (AddressHigh(handle.Operands[1]), (memory.Offset + offset) & ~3u)
                    : (handle.Operands[1], (memory.Offset & ~3u) + (offset & ~3u));
                memory.ReadAfterWrite = stores.Contains((handle.Operands[0], high, word));
            }
        }
    }

    private Result Run()
    {
        if (_stage == ShaderStage.Compute) MarkStoredWords();

        foreach (var value in _graph.Values)
        {
            if (value.Kind is ScalarValueKind.ScalarAddressWord or ScalarValueKind.ScalarBufferWord &&
                value.MemoryIndex < _graph.Memory.Count)
            {
                var kind = _graph.Memory[value.MemoryIndex].Kind;
                var crosswired = (value.Kind == ScalarValueKind.ScalarAddressWord && kind == MemoryResourceKind.ScalarBuffer) ||
                    (value.Kind == ScalarValueKind.ScalarBufferWord && kind == MemoryResourceKind.ScalarAddress);
                if (crosswired)
                {
                    Fail(_graph.Memory[value.MemoryIndex].Pc, $"{value.Kind} has incompatible scalar memory metadata");
                }
            }
        }

        for (var index = 0; index < _graph.Accesses.Length; index++)
        {
            // Images last: what they leave out, another access may need.
            if (!_allDeviceWords || _graph.Memory[index].Kind != MemoryResourceKind.Image) CollectHandles(index);
        }

        if (_allDeviceWords)
        {
            _skipDeviceIndices = _bindlessHeap;
            for (var index = 0; index < _graph.Accesses.Length; index++)
            {
                if (_graph.Memory[index].Kind == MemoryResourceKind.Image) CollectHandles(index);
            }

            _skipDeviceIndices = false;
        }

        var validator = new RuntimeValueValidator(_graph, _graph.UserDataBase, _graph.UserDataCount, _reads.Count);
        var hostValues = _scalarDataOnDevice ? HostConsumerValues() : null;
        foreach (var access in _graph.Accesses)
        {
            if (access?.Read is { Kind: ScalarValueKind.ScalarAddressWord } read &&
                validator.IsRawRead(read) && read.Operands[1].IsConstant && validator.Validate(read))
            {
                // Leave data-only reads in the shader. The existing scalar-address lowering and bounded
                // DeviceAddressRangePlanner path own residency and producer visibility for these exact bytes.
                if (hostValues is not null && CanReadOnDevice(read, hostValues))
                {
                    _graph.Memory[read.MemoryIndex].DeviceOnly = _allDeviceWords;
                    continue;
                }

                Collect(read, _graph.Memory[read.MemoryIndex].Pc);
            }
        }

        PatchReads();
        return new Result(_reads, _dynamicReads, _replacements, _flattenedSlotByMemoryIndex, _scalarDataOnDevice);
    }

    private void CollectHandles(int index)
    {
        var access = _graph.Accesses[index];
        // A raw descriptor selected by lanes is read from registers on the GPU.
        var memory = _graph.Memory[index];
        if (_allDeviceWords && memory is { Kind: MemoryResourceKind.Buffer, Typed: false, Formatted: false } &&
            access?.Handle is { } buffer && ResourceTracker.IsLaneDerivedBufferHandle(buffer, _validator.Validate, out var countOnly))
        {
            // If only the count comes from lanes, the host still needs both address expressions
            // to cover the target pages before dispatch (ShaderResourcePlan.UncountedBuffers).
            if (countOnly)
            {
                Collect(buffer.Operands[0], memory.Pc);
                Collect(buffer.Operands[1], memory.Pc);
            }
            memory.DeviceDescriptor = true;
            return;
        }

        // The host reads an address access's base for its range only when it can evaluate both words; any other address is
        // the shader's own.
        if (access?.Handle is { } handle && !(_allDeviceWords && handle.Kind == ScalarValueKind.AddressHandle && !handle.Operands.All(_validator.Validate)))
        {
            for (var component = 0; component < handle.Operands.Length; component++)
            {
                if (component != 2 || _deviceRecordCounts?.SkipCount(handle) != true)
                    Collect(handle.Operands[component], 0);
            }
        }

        if (access?.SamplerHandle is { } sampler)
        {
            foreach (var dword in sampler.Operands)
            {
                Collect(dword, 0);
            }
        }
    }

    private HashSet<ScalarValue> HostConsumerValues()
    {
        var values = new HashSet<ScalarValue>(_visited); // All descriptor/address/sampler ancestors already collected.
        void Visit(ScalarValue? value)
        {
            if (value is null || !values.Add(value)) return;
            foreach (var operand in value.Operands) Visit(operand);
        }
        // With all words on the device an address access's offset is bounded without its value, and a branch on a device word
        // counts as undecided.
        if (!_allDeviceWords)
        {
            foreach (var access in _graph.Accesses)
            {
                // Range bounds and resource activation can be evaluated by the host too.
                if (access?.Handle?.Kind == ScalarValueKind.AddressHandle) Visit(access.Offset);
                Visit(access?.Active);
            }
            foreach (var condition in _graph.BranchConditions.Values) Visit(condition);
        }
        foreach (var argument in _graph.CallRecordArguments.Values)
        {
            Visit(argument.Low);
            Visit(argument.High);
        }
        return values;
    }

    private bool CanReadOnDevice(ScalarValue read, HashSet<ScalarValue> hostValues)
    {
        if (hostValues.Contains(read)) return false;
        var memory = _graph.Memory[read.MemoryIndex];
        if (memory.Kind != MemoryResourceKind.ScalarAddress || memory.Access != MemoryAccess.Read ||
            memory.DataBits != 32 || memory.DataDwords != 1 ||
            read.Operands[1].ConstantU32 != 0 ||
            memory.Offset > DeviceAddressRangePlanner.MaxRangeBytes - sizeof(uint) ||
            read.Operands[0] is not { Kind: ScalarValueKind.AddressHandle, Operands.Length: 2 } handle)
            return false;
        // The words of this address itself stay with the host for its range.
        if (_allDeviceWords) return true;
        // A pointer loaded from memory would reintroduce host reads to plan residency. Admit only an address
        // computed entirely from immutable dispatch inputs; no first-lane, loop, memory, or descriptor chain.
        bool MemoryFree(ScalarValue value, HashSet<ScalarValue> visiting)
        {
            if (value.IsConstant || value.Kind is ScalarValueKind.UserData or ScalarValueKind.ShaderBase) return true;
            if (value.Kind != ScalarValueKind.Operation || !RuntimeValueValidator.IsUniformOperation(value.Operation) ||
                !visiting.Add(value)) return false;
            var valid = value.Operands.All(operand => MemoryFree(operand, visiting));
            visiting.Remove(value);
            return valid;
        }
        return handle.Operands.All(value => MemoryFree(value, []));
    }

    private void Fail(uint pc, string message) =>
        throw new ResourcePlanException(
            $"shader resource-table planning failed: hash=0x{_hash:X16} stage={_stage} pc=0x{pc:X8} {message}");

    private void Collect(ScalarValue value, uint usePc)
    {
        if (value.IsConstant)
        {
            return;
        }

        var cycle = _visiting.IndexOf(value);
        if (cycle >= 0)
        {
            if (_visiting.Skip(cycle).Any(pending => pending.Kind == ScalarValueKind.Phi))
            {
                return;
            }

            Fail(usePc, $"cyclic planning value {value.Kind} without a phi");
        }

        if (!_visited.Add(value))
        {
            return;
        }

        _visiting.Add(value);
        var skipIndex = _skipDeviceIndices && _validator.IsRawRead(value) && !_validator.Validate(value.Operands[1]);
        for (var index = 0; index < value.Operands.Length; index++)
        {
            if (index != 1 || !skipIndex) Collect(value.Operands[index], usePc);
        }

        _visiting.RemoveAt(_visiting.Count - 1);
        if (!_validator.IsRawRead(value))
        {
            return;
        }

        var offset = value.Operands[1];
        if (!offset.IsConstant)
        {
            if (_dynamicReadSet.Add(value))
            {
                _dynamicReads.Add(value);
            }

            return;
        }

        // A read whose address depends on values the host cannot know (a loop over data the
        // shader loaded itself) cannot be flattened; the shader performs it on the device.
        if (!_validator.Validate(value))
        {
            return;
        }

        var hash = _graph.StructuralHash(value);
        if (!_slotsByHash.TryGetValue(hash, out var slots))
        {
            slots = [];
            _slotsByHash.Add(hash, slots);
        }

        foreach (var slot in slots)
        {
            if (_graph.Equivalent(value, _reads[slot].Value))
            {
                _patches.Add((value, (uint)slot));
                return;
            }
        }

        var newSlot = (uint)_reads.Count;
        slots.Add((int)newSlot);
        _reads.Add(new ResourceTableRead(value, newSlot));
        _patches.Add((value, newSlot));
    }

    // Equivalent reads share one host read, but each instruction must load its destination
    // from that slot instead of reading guest memory again on the device.
    private void PatchReads()
    {
        foreach (var (read, slot) in _patches)
        {
            _replacements[read] = _graph.ResourceTableWord(slot);
            if (read.MemoryIndex < _graph.Memory.Count)
            {
                _graph.Memory[read.MemoryIndex].PlanningOnly = true;
                _flattenedSlotByMemoryIndex.Add(read.MemoryIndex, slot);
            }
        }
    }
}
