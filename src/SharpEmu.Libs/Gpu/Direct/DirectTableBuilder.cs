// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Direct;

internal sealed class DirectTableBuilder
{
    internal enum NodeKind : byte
    {
        Constant,
        UserData,
        ShaderBase,
        Select,
        Operation,
        AddressRead,
        BufferRead,
    }

    internal sealed class Node
    {
        public NodeKind Kind;
        public int Register;
        public int Level;
        public ulong Constant;
        public int UserData;
        public ScalarOperation Operation;
        public int[] Operands = [];
        public int Low;
        public int High;
        public int Records;
        public int Dynamic = -1;
        public uint ConstantOffset;
        public long Immediate;

        public bool IsRead => Kind is NodeKind.AddressRead or NodeKind.BufferRead;

        public long Offset => Kind == NodeKind.BufferRead
            ? (Immediate + ConstantOffset) & ~3L
            : (Immediate & ~3L) + (ConstantOffset & ~3u);
    }

    private readonly ShaderResourcePlan _plan;
    private readonly Dictionary<ScalarValue, int> _registers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ScalarValue> _visiting = new(ReferenceEqualityComparer.Instance);

    public readonly List<Node> Nodes = [];

    public string Refusal = "";

    public int[][] SourceWords = [];
    public int[] TableWords = [];
    public int[] Conditions = [];
    public int[] RangeWords = [];
    public int[] GuardedBuffers = [];
    public bool[] Predicates = [];

    private DirectTableBuilder(ShaderResourcePlan plan) => _plan = plan;

    public static DirectTableBuilder Lower(ShaderResourcePlan plan)
    {
        var builder = new DirectTableBuilder(plan);
        builder.Refusal = builder.Run();
        return builder;
    }

    private string Run()
    {
        if (!ResourceMaterializer.CanMaterializeFast(_plan)) return "materialization";
        if (_plan.WrittenRangeCount != 0 && (_plan.Stage != ShaderStage.Compute || _plan.ResourceBranches.Count != 0)) return "written_ranges";
        var count = _plan.MaterializationSources.Count;
        SourceWords = new int[count + _plan.HeapRecordSources.Count][];
        for (var index = 0; index < SourceWords.Length; index++)
        {
            var source = index < count ? _plan.MaterializationSources[index] : _plan.HeapRecordSources[index - count].Source;
            var words = _plan.DescriptorSources[(int)source].Dwords;
            if (index >= count && words.Length != 4) return "table_layout";
            SourceWords[index] = new int[words.Length];
            for (var word = 0; word < words.Length; word++)
            {
                if (!Register(words[word], out SourceWords[index][word])) return Refusal;
            }
        }

        TableWords = new int[_plan.TableReads.Count];
        Array.Fill(TableWords, -1);
        for (var index = 0; index < _plan.TableReads.Count; index++)
        {
            var read = _plan.TableReads[index];
            if (read.FlatOffset >= TableWords.Length || TableWords[read.FlatOffset] >= 0) return "table_layout";
            if (!Register(read.Value, out TableWords[read.FlatOffset])) return Refusal;
        }

        Conditions = new int[_plan.ResourceBranches.Count];
        for (var index = 0; index < Conditions.Length; index++)
        {
            Conditions[index] = -1;
            if (_plan.ResourceBranches[index].Condition is { } condition && !Register(condition, out Conditions[index])) return Refusal;
        }

        RangeWords = new int[_plan.DeviceAddressRanges.Count * 2];
        for (var index = 0; index < _plan.DeviceAddressRanges.Count; index++)
        {
            var range = _plan.DeviceAddressRanges[index];
            if ((range.Written && !range.Plannable) || range.Handle != index) return "unplanned_range";
            if (!range.Plannable)
            {
                Constant(0, out RangeWords[index * 2]);
                RangeWords[index * 2 + 1] = RangeWords[index * 2];
                continue;
            }

            if (!Register(range.BaseLow, out RangeWords[index * 2]) || !Register(range.BaseHigh, out RangeWords[index * 2 + 1])) return Refusal;
        }

        Predicates = new bool[Nodes.Count];
        return _plan.ResourceBranchesWithWrites ? Guard() : "";
    }

    private string Guard()
    {
        GuardedBuffers = [.. _plan.ResourceBranchWrites.Select(static buffer => (int)buffer)];
        foreach (var buffer in GuardedBuffers)
        {
            if (buffer >= SourceWords.Length || SourceWords[buffer].Length != 4 || _plan.MaterializationSources[buffer] != _plan.Info.Buffers[buffer].Source) return "guarded_buffer";
        }

        var pending = new Stack<int>(Conditions.Where(static condition => condition >= 0));
        while (pending.TryPop(out var register))
        {
            if (Predicates[register]) continue;
            Predicates[register] = true;
            var node = Nodes[register];
            foreach (var operand in node.Operands) pending.Push(operand);
            if (!node.IsRead) continue;
            pending.Push(node.Low);
            pending.Push(node.High);
            if (node.Kind == NodeKind.BufferRead) pending.Push(node.Records);
            if (node.Dynamic >= 0) pending.Push(node.Dynamic);
        }

        return "";
    }

    private bool Refuse(string reason)
    {
        if (Refusal.Length == 0) Refusal = reason;
        return false;
    }

    private Node Add(NodeKind kind, int level)
    {
        var node = new Node { Kind = kind, Register = Nodes.Count, Level = level };
        Nodes.Add(node);
        return node;
    }

    private bool Register(ScalarValue value, out int register)
    {
        if (_registers.TryGetValue(value, out register)) return true;
        if (!_visiting.Add(value)) return Refuse("cycle");
        var lowered = Lower(value, out register);
        _visiting.Remove(value);
        if (lowered) _registers[value] = register;
        return lowered;
    }

    private bool Lower(ScalarValue value, out int register)
    {
        register = -1;
        switch (value.Kind)
        {
            case ScalarValueKind.Constant:
                return Constant(value.Payload, out register);
            case ScalarValueKind.MemoryAperture:
                return Constant(Gen5InlineConstants.DecodeAperture64((uint)value.Payload) >> 32, out register);
            case ScalarValueKind.UserData:
            {
                if (value.UserDataRegister < _plan.UserDataBase) return Refuse("user_data_base");
                var node = Add(NodeKind.UserData, 0);
                node.UserData = (int)(value.UserDataRegister - _plan.UserDataBase);
                register = node.Register;
                return true;
            }

            case ScalarValueKind.ShaderBase:
                register = Add(NodeKind.ShaderBase, 0).Register;
                return true;
            case ScalarValueKind.Phi:
                return _plan.Graph.ResolveInvariantPhi(value) is { } invariant ? Register(invariant, out register) : Refuse("phi");
            case ScalarValueKind.ResourceTableWord:
                return value.Payload < (ulong)_plan.TableReads.Count
                    ? Register(_plan.TableReads[(int)value.Payload].Value, out register)
                    : Refuse("table_word");
            case ScalarValueKind.Select:
                return value.Operands.Length == 3 ? Operate(NodeKind.Select, default, value.Operands, out register) : Refuse("select");
            case ScalarValueKind.Operation:
                if (!RuntimeValueValidator.IsUniformOperation(value.Operation)) return Refuse("operation_" + value.Operation);
                return value.Operands.Length <= 4 ? Operate(NodeKind.Operation, value.Operation, value.Operands, out register) : Refuse("operands");
            case ScalarValueKind.ScalarAddressWord:
            case ScalarValueKind.ScalarBufferWord:
                return Read(value, out register);
            default:
                return Refuse(value.Kind.ToString());
        }
    }

    private bool Constant(ulong value, out int register)
    {
        var node = Add(NodeKind.Constant, 0);
        node.Constant = value;
        register = node.Register;
        return true;
    }

    private bool Operate(NodeKind kind, ScalarOperation operation, IReadOnlyList<ScalarValue> operands, out int register)
    {
        register = -1;
        var registers = new int[operands.Count];
        var level = 0;
        for (var index = 0; index < registers.Length; index++)
        {
            if (!Register(operands[index], out registers[index])) return false;
            level = Math.Max(level, Nodes[registers[index]].Level);
        }

        var node = Add(kind, level);
        node.Operation = operation;
        node.Operands = registers;
        register = node.Register;
        return true;
    }

    private bool Read(ScalarValue value, out int register)
    {
        register = -1;
        var buffer = value.Kind == ScalarValueKind.ScalarBufferWord;
        if ((uint)value.MemoryIndex >= (uint)_plan.Memory.Count || value.Operands.Length < 2) return Refuse("memory_index");
        var handle = value.Operands[0];
        if (handle.Operands.Length < 2 || (buffer && handle.Operands.Length != 4)) return Refuse("memory_handle");
        var records = 0;
        if (!Register(handle.Operands[0], out var low) || !Register(handle.Operands[1], out var high) ||
            (buffer && !Register(handle.Operands[2], out records))) return false;
        var offset = value.Operands[1];
        var dynamic = -1;
        if (!offset.IsConstant && !Register(offset, out dynamic)) return false;
        long immediate = (int)_plan.Memory[value.MemoryIndex].Offset;
        if (buffer && immediate < 0) return Refuse("negative_buffer_offset");
        var level = Math.Max(Nodes[low].Level, Nodes[high].Level);
        if (buffer) level = Math.Max(level, Nodes[records].Level);
        if (dynamic >= 0) level = Math.Max(level, Nodes[dynamic].Level);
        var node = Add(buffer ? NodeKind.BufferRead : NodeKind.AddressRead, level + 1);
        node.Low = low;
        node.High = high;
        node.Records = records;
        node.Dynamic = dynamic;
        node.ConstantOffset = offset.IsConstant ? (uint)offset.Payload : 0;
        node.Immediate = immediate;
        register = node.Register;
        return true;
    }
}
