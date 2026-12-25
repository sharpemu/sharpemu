// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Ir;

namespace SharpEmu.ShaderCompiler.Resources;

public sealed partial class ScalarValueGraph
{
    // Snapshots are taken immediately after Builder.Run, before planning mutates
    // memory entries or substitutes nodes. References use snapshot-local indices,
    // never process-local IDs. Two-pass restoration preserves loop phi cycles.
    internal void WriteSnapshot(BinaryWriter writer)
    {
        var indices = new Dictionary<ScalarValue, int>(_values.Count);
        for (var i = 0; i < _values.Count; i++) indices.Add(_values[i], i);
        void Reference(ScalarValue? value) => writer.Write(value is null ? -1 : indices[value]);
        writer.Write(_values.Count);
        foreach (var value in _values)
        {
            writer.Write((byte)value.Kind);
            writer.Write((byte)value.Type);
            writer.Write((byte)value.Operation);
            writer.Write(value.Payload);
            writer.Write(value.Operands.Length);
            foreach (var operand in value.Operands) Reference(operand);
            writer.Write(value.PhiPredecessors.Length);
            foreach (var predecessor in value.PhiPredecessors) writer.Write(predecessor);
        }
        writer.Write(_internedValues.Count);
        foreach (var entry in _internedValues)
        {
            Reference(entry.Value);
            writer.Write(entry.Payload);
            writer.Write(entry.Identity);
        }
        writer.Write(Accesses.Length);
        foreach (var access in Accesses)
        {
            writer.Write(access is not null);
            if (access is null) continue;
            Reference(access.Handle);
            Reference(access.SamplerHandle);
            Reference(access.Read);
            Reference(access.Offset);
            Reference(access.Active);
        }
        writer.Write(BranchConditions.Count);
        foreach (var (pc, value) in BranchConditions) { writer.Write(pc); Reference(value); }
        writer.Write(ConditionalMaskResults.Count);
        foreach (var (pc, value) in ConditionalMaskResults) { writer.Write(pc); Reference(value); }
        writer.Write(UnsignedMedianSources.Count);
        foreach (var (pc, sources) in UnsignedMedianSources)
        {
            writer.Write(pc);
            writer.Write(sources.Length);
            foreach (var source in sources) Reference(source);
        }
        writer.Write(CallRecordArguments.Count);
        foreach (var (pc, (low, high)) in CallRecordArguments) { writer.Write(pc); Reference(low); Reference(high); }
        writer.Write(_undefinedOrigins.Count);
        foreach (var (value, origin) in _undefinedOrigins)
        {
            Reference(value); writer.Write(origin.Pc); writer.Write(origin.Opcode);
        }
        writer.Write(_bitScanInstructions.Count);
        foreach (var (value, pc) in _bitScanInstructions) { Reference(value); writer.Write(pc); }
        writer.Write(BuilderInstruction.Pc);
        writer.Write(BuilderInstruction.Opcode ?? "");
    }

    internal static ScalarValueGraph ReadSnapshot(BinaryReader reader, Gen5ShaderProgram program,
        uint userDataBase, uint userDataCount, IReadOnlySet<uint>? fixedFunctionVertexLoads, uint waveSize, ulong excludedUserDataRegisters = 0, int dynamicUserData = -1)
    {
        var graph = new ScalarValueGraph(program,
            IrControlFlowGraph.Build(program.Instructions, Gen5IrBranchResolver.Instance),
            MemoryAccessTable.Build(program, fixedFunctionVertexLoads), userDataBase, userDataCount, waveSize, excludedUserDataRegisters, dynamicUserData);
        int Count(int maximum = 1_000_000)
        {
            var count = reader.ReadInt32();
            if (count < 0 || count > maximum || count > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException("Invalid graph snapshot count.");
            return count;
        }
        var count = Count();
        graph._values.EnsureCapacity(count);
        var forward = new List<(ScalarValue[] Operands, int Slot, int Index)>();
        for (var i = 0; i < count; i++)
        {
            var kind = (ScalarValueKind)reader.ReadByte();
            var type = (ScalarValueType)reader.ReadByte();
            var operation = (ScalarOperation)reader.ReadByte();
            if (!Enum.IsDefined(kind) || !Enum.IsDefined(type) || !Enum.IsDefined(operation))
                throw new InvalidDataException("Invalid graph snapshot node.");
            var payload = reader.ReadUInt64();
            var length = Count(65536);
            ScalarValue[] operands = length == 0 ? [] : new ScalarValue[length];
            for (var j = 0; j < length; j++)
            {
                var index = reader.ReadInt32();
                if (index < i) operands[j] = Node(index);
                else forward.Add((operands, j, index));
            }
            var predecessorCount = Count(65536);
            if (predecessorCount != (kind == ScalarValueKind.Phi ? length : 0))
                throw new InvalidDataException("Invalid graph snapshot phi.");
            int[] predecessors = predecessorCount == 0 ? [] : new int[predecessorCount];
            for (var j = 0; j < predecessors.Length; j++) predecessors[j] = reader.ReadInt32();
            var value = ScalarValue.CreateInterned(kind, type, operation, payload, operands);
            if (kind == ScalarValueKind.Phi) value.SetPhiOperands(predecessors, value.Operands);
            graph._values.Add(value);
        }
        ScalarValue Node(int index) => (uint)index < (uint)count ? graph._values[index]
            : throw new InvalidDataException("Invalid graph snapshot reference.");
        ScalarValue? Reference()
        {
            var index = reader.ReadInt32();
            return index == -1 ? null : Node(index);
        }
        ScalarValue Required() => Reference() ?? throw new InvalidDataException("Missing graph snapshot node.");
        foreach (var (operands, slot, index) in forward)
            operands[slot] = Node(index);
        var internedCount = Count(count);
        graph._interned.EnsureCapacity(internedCount);
        graph._internedValues.EnsureCapacity(internedCount);
        for (var i = 0; i < internedCount; i++)
        {
            var value = Required();
            var payload = reader.ReadUInt64();
            var identity = reader.ReadUInt64();
            var hash = InternHash(value.Kind, value.Type, payload, value.Operation, value.Operands, identity);
            var head = graph._interned.TryGetValue(hash, out var first) ? first : -1;
            graph._interned[hash] = graph._internedValues.Count;
            graph._internedValues.Add(new(value, payload, identity, head));
        }
        var accessCount = Count();
        if (accessCount != graph.Memory.Count) throw new InvalidDataException("Graph memory table changed.");
        graph.Accesses = new MemoryAccessBinding?[accessCount];
        for (var i = 0; i < accessCount; i++)
            if (reader.ReadBoolean()) graph.Accesses[i] = new(Reference(), Reference(), Reference(), Reference(), Reference());
        var branches = Count();
        for (var i = 0; i < branches; i++) graph.BranchConditions.Add(reader.ReadUInt32(), Required());
        var conditionalMasks = Count();
        for (var index = 0; index < conditionalMasks; index++)
            graph.ConditionalMaskResults.Add(reader.ReadUInt32(), Required());
        var unsignedMedians = Count();
        for (var index = 0; index < unsignedMedians; index++)
        {
            var instructionPc = reader.ReadUInt32();
            var sources = new ScalarValue[Count(3)];
            for (var source = 0; source < sources.Length; source++) sources[source] = Required();
            graph.UnsignedMedianSources.Add(instructionPc, sources);
        }
        var callRecordArguments = Count();
        for (var index = 0; index < callRecordArguments; index++)
            graph.CallRecordArguments.Add(reader.ReadUInt32(), (Required(), Required()));
        var origins = Count(count);
        for (var i = 0; i < origins; i++) graph._undefinedOrigins.Add(Required(), (reader.ReadUInt32(), reader.ReadString()));
        var bitScans = Count(count);
        for (var i = 0; i < bitScans; i++) graph._bitScanInstructions.Add(Required(), reader.ReadUInt32());
        var pc = reader.ReadUInt32();
        var opcode = reader.ReadString();
        graph.BuilderInstruction = (pc, opcode.Length == 0 ? null! : opcode);
        if (reader.BaseStream.Position != reader.BaseStream.Length)
            throw new InvalidDataException("Trailing graph snapshot data.");
        return graph;
    }
}
