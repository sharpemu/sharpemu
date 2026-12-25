// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Direct;

internal unsafe interface IDirectTableMemory
{
    byte* Resolve(ulong address, uint bytes);
}

internal sealed unsafe class DirectTable
{
    private struct Group
    {
        public bool Buffer;
        public bool HasDynamicOffset;
        public ushort Low;
        public ushort High;
        public ushort Records;
        public ushort Dynamic;
        public int Bias;
        public int First;
        public int Bytes;
        public int Origin;
        public ushort FirstCopy;
        public ushort CopyCount;
        public ushort FirstLoad;
        public ushort LoadCount;
    }

    private struct Copy
    {
        public int Source;
        public int Target;
        public int Words;
    }

    private struct Load
    {
        public int Source;
        public int Register;
    }

    private struct Operation
    {
        public int Code;
        public int Target;
        public int First;
        public int Second;
        public int Third;
        public int Fourth;
    }

    private struct Stage
    {
        public ushort FirstGroup;
        public ushort GroupCount;
        public ushort FirstOperation;
        public ushort OperationCount;
    }

    private struct Move
    {
        public int Register;
        public int Target;
    }

    private struct Constant
    {
        public ulong Value;
        public int Register;
    }

    private struct Range
    {
        public int First;
        public int Words;
    }

    private struct PredicateRead
    {
        public int Origin;
        public uint Source;
    }

    private const int SelectCode = -1;
    private const ulong AddressMask = 0x0000_FFFF_FFFF_FFFFul;
    private const ulong PointerMask = AddressMask & ~3ul;
    private const int MaximumGap = 512;
    internal const int MaximumGroupBytes = 4096;
    private const ulong GuardMargin = 256;

    private readonly Group[] _groups;
    private readonly Copy[] _copies;
    private readonly Load[] _loads;
    private readonly Operation[] _operations;
    private readonly Stage[] _stages;
    private readonly Move[] _userData;
    private readonly Constant[] _constants;
    private readonly Move[] _outputs;
    private readonly int _shaderBaseRegister;
    private readonly int[] _conditions;
    private readonly int[] _conditionRegisters;
    private readonly int[][] _successors;
    private readonly uint[][] _blockSources;
    private readonly bool[] _alwaysActive;
    private readonly int[] _sources;
    private readonly int[] _guardedBuffers;
    private readonly PredicateRead[] _predicateReads;
    private readonly Dictionary<ulong, Range[]> _inactive = new();
    private Range[] _lastInactive = [];
    private ulong _lastConditions;
    private bool _hasLastConditions;

    internal readonly bool Compute;
    internal readonly int RegisterCount;
    internal readonly int BufferCount;
    internal readonly int ImageCount;
    internal readonly int SamplerCount;
    internal readonly int[] SourceOffsets;
    internal readonly int DescriptorWords;
    internal readonly int TableWords;
    internal readonly int RangeCount;
    internal readonly int HeapCount;
    internal readonly int UserDataWords;

    internal int RangeOffset => DescriptorWords + TableWords;
    internal int HeapOffset => DescriptorWords - HeapCount * 4;
    internal int WordCount => DescriptorWords + TableWords + RangeCount * 2;
    internal int GroupCount => _groups.Length;
    internal int CopyCount => _copies.Length;
    internal int LoadCount => _loads.Length;
    internal int OperationCount => _operations.Length;
    internal int StageCount => _stages.Length;
    internal int MoveCount => _userData.Length + _outputs.Length + _constants.Length;
    internal bool HasConditions => _conditionRegisters.Length != 0;

    internal static DirectTable? Create(ShaderResourcePlan plan, out string refusal)
    {
        var builder = DirectTableBuilder.Lower(plan);
        refusal = builder.Refusal;
        if (refusal.Length != 0) return null;
        if (builder.Nodes.Count + builder.Predicates.Count(static predicate => predicate) > ushort.MaxValue || builder.Conditions.Where(static condition => condition >= 0).Distinct().Count() > 64)
        {
            refusal = "size";
            return null;
        }

        return new DirectTable(plan, builder);
    }

    private DirectTable(ShaderResourcePlan plan, DirectTableBuilder builder)
    {
        Compute = plan.Stage == ShaderStage.Compute;
        RegisterCount = builder.Nodes.Count;
        BufferCount = plan.Info.Buffers.Count;
        ImageCount = plan.Info.Images.Count;
        SamplerCount = plan.Info.Samplers.Count;
        SourceOffsets = new int[builder.SourceWords.Length + 1];
        for (var source = 0; source < builder.SourceWords.Length; source++)
        {
            SourceOffsets[source + 1] = SourceOffsets[source] + builder.SourceWords[source].Length;
        }

        DescriptorWords = SourceOffsets[^1];
        TableWords = builder.TableWords.Length;
        RangeCount = builder.RangeWords.Length / 2;
        HeapCount = plan.HeapRecordSources.Count;
        var targets = new List<int>?[RegisterCount];
        void AddTarget(int register, int target) => (targets[register] ??= []).Add(target);
        for (var source = 0; source < builder.SourceWords.Length; source++)
        {
            for (var word = 0; word < builder.SourceWords[source].Length; word++)
            {
                AddTarget(builder.SourceWords[source][word], SourceOffsets[source] + word);
            }
        }

        for (var word = 0; word < TableWords; word++) AddTarget(builder.TableWords[word], DescriptorWords + word);
        for (var word = 0; word < builder.RangeWords.Length; word++) AddTarget(builder.RangeWords[word], RangeOffset + word);
        var used = new bool[RegisterCount];
        foreach (var condition in builder.Conditions)
        {
            if (condition >= 0) used[condition] = true;
        }

        foreach (var node in builder.Nodes)
        {
            foreach (var operand in node.Operands) used[operand] = true;
            if (!node.IsRead) continue;
            used[node.Low] = true;
            used[node.High] = true;
            if (node.Kind == DirectTableBuilder.NodeKind.BufferRead) used[node.Records] = true;
            if (node.Dynamic >= 0) used[node.Dynamic] = true;
        }

        var groups = new List<Group>();
        var copies = new List<Copy>();
        var loads = new List<Load>();
        var operations = new List<Operation>();
        var stages = new List<Stage>();
        var userData = new List<Move>();
        var constants = new List<Constant>();
        var outputs = new List<Move>();
        var predicates = new List<PredicateRead>();
        _shaderBaseRegister = -1;
        foreach (var level in builder.Nodes.GroupBy(static node => node.Level).OrderBy(static level => level.Key))
        {
            var stage = new Stage { FirstGroup = checked((ushort)groups.Count), FirstOperation = checked((ushort)operations.Count) };
            foreach (var set in level.Where(static node => node.IsRead).GroupBy(static node => (node.Kind, node.Low, node.High, node.Records, node.Dynamic,
                         Bias: node.Kind == DirectTableBuilder.NodeKind.BufferRead && node.Dynamic >= 0 ? node.Immediate & 3 : 0)))
            {
                AddGroups([.. set.OrderBy(static node => node.Offset)], targets, used, groups, copies, loads, builder.GuardedBuffers.Length != 0 ? builder.Predicates : null, predicates);
            }

            foreach (var node in level)
            {
                switch (node.Kind)
                {
                    case DirectTableBuilder.NodeKind.UserData:
                        userData.Add(new Move { Register = node.UserData, Target = node.Register });
                        break;
                    case DirectTableBuilder.NodeKind.ShaderBase:
                        _shaderBaseRegister = node.Register;
                        break;
                    case DirectTableBuilder.NodeKind.Constant:
                        if (used[node.Register] || targets[node.Register] is not null) constants.Add(new Constant { Register = node.Register, Value = node.Constant });
                        break;
                    case DirectTableBuilder.NodeKind.Select:
                    case DirectTableBuilder.NodeKind.Operation:
                        operations.Add(new Operation
                        {
                            Code = node.Kind == DirectTableBuilder.NodeKind.Select ? SelectCode : (int)node.Operation,
                            Target = node.Register,
                            First = node.Operands.Length > 0 ? node.Operands[0] : 0,
                            Second = node.Operands.Length > 1 ? node.Operands[1] : 0,
                            Third = node.Operands.Length > 2 ? node.Operands[2] : 0,
                            Fourth = node.Operands.Length > 3 ? node.Operands[3] : 0,
                        });
                        break;
                }

                if (node.IsRead || targets[node.Register] is not { } positions) continue;
                foreach (var position in positions) outputs.Add(new Move { Register = node.Register, Target = position });
            }

            stage.GroupCount = checked((ushort)(groups.Count - stage.FirstGroup));
            stage.OperationCount = checked((ushort)(operations.Count - stage.FirstOperation));
            if (stage.GroupCount != 0 || stage.OperationCount != 0) stages.Add(stage);
        }

        _groups = Pin(groups);
        _copies = Pin(copies);
        _loads = Pin(loads);
        _operations = Pin(operations);
        _stages = [.. stages];
        _userData = [.. userData];
        _constants = [.. constants];
        _outputs = [.. outputs];
        UserDataWords = userData.Count == 0 ? 0 : userData.Max(static move => move.Register) + 1;

        _conditions = builder.Conditions;
        _conditionRegisters = [.. _conditions.Where(static condition => condition >= 0).Distinct()];
        _successors = [.. plan.ResourceBranches.Select(static block => block.Successors)];
        _blockSources = [.. plan.ResourceBranches.Select(static block => block.Sources)];
        _sources = [.. plan.MaterializationSources.Select(static source => (int)source)];
        _guardedBuffers = builder.GuardedBuffers;
        _predicateReads = [.. predicates];
        _alwaysActive = new bool[plan.DescriptorSources.Count];
        Array.Fill(_alwaysActive, true);
        foreach (var sources in _blockSources)
        {
            foreach (var source in sources) _alwaysActive[source] = false;
        }
    }

    private static T[] Pin<T>(List<T> items) where T : unmanaged
    {
        var pinned = GC.AllocateArray<T>(Math.Max(items.Count, 1), pinned: true);
        items.CopyTo(pinned);
        return items.Count == 0 ? [] : pinned;
    }

    private static T* Pointer<T>(T[] pinned) where T : unmanaged => (T*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(pinned));

    private static void AddGroups(DirectTableBuilder.Node[] reads, List<int>?[] targets, bool[] used, List<Group> groups, List<Copy> copies, List<Load> loads,
        bool[]? guarded, List<PredicateRead> predicates)
    {
        for (var at = 0; at < reads.Length;)
        {
            var first = reads[at];
            var origin = first.Offset;
            var end = at + 1;
            while (end < reads.Length && reads[end].Offset - origin < MaximumGroupBytes && reads[end].Offset - reads[end - 1].Offset <= MaximumGap) end++;
            var buffer = first.Kind == DirectTableBuilder.NodeKind.BufferRead;
            var group = new Group
            {
                Buffer = buffer,
                HasDynamicOffset = first.Dynamic >= 0,
                Low = (ushort)first.Low,
                High = (ushort)first.High,
                Records = (ushort)first.Records,
                Dynamic = (ushort)Math.Max(first.Dynamic, 0),
                Bias = buffer ? (int)(first.Immediate & 3) : 0,
                First = checked((int)origin),
                Bytes = checked((int)(reads[end - 1].Offset - origin) + sizeof(uint)),
                FirstCopy = checked((ushort)copies.Count),
                FirstLoad = checked((ushort)loads.Count),
            };
            var words = new List<(int Source, int Target)>();
            for (; at < end; at++)
            {
                var read = reads[at];
                var source = (int)(read.Offset - origin);
                if (guarded is not null && guarded[read.Register])
                {
                    if (group.Origin == 0) group.Origin = predicates.Count == 0 ? targets.Length : predicates[^1].Origin + 1;
                    predicates.Add(new PredicateRead { Origin = group.Origin, Source = (uint)source });
                }

                if (used[read.Register]) loads.Add(new Load { Source = source, Register = read.Register });
                if (targets[read.Register] is not { } positions) continue;
                foreach (var position in positions) words.Add((source, position));
            }

            words.Sort(static (left, right) => (left.Target * 4 - left.Source, left.Source).CompareTo((right.Target * 4 - right.Source, right.Source)));
            for (var index = 0; index < words.Count;)
            {
                var next = index + 1;
                while (next < words.Count && words[next].Source == words[next - 1].Source + 4 && words[next].Target == words[next - 1].Target + 1) next++;
                copies.Add(new Copy { Source = words[index].Source, Target = words[index].Target, Words = next - index });
                index = next;
            }

            group.CopyCount = checked((ushort)(copies.Count - group.FirstCopy));
            group.LoadCount = checked((ushort)(loads.Count - group.FirstLoad));
            groups.Add(group);
        }
    }

    internal bool TryEvaluate<TMemory>(ref TMemory memory, uint* userData, int userDataCount, ulong shaderBase, uint* output, ulong* registers)
        where TMemory : struct, IDirectTableMemory
    {
        if (UserDataWords > userDataCount) return false;
        foreach (ref readonly var constant in _constants.AsSpan()) registers[constant.Register] = constant.Value;
        foreach (ref readonly var move in _userData.AsSpan()) registers[move.Target] = userData[move.Register];
        if (_shaderBaseRegister >= 0) registers[_shaderBaseRegister] = shaderBase;
        var groups = Pointer(_groups);
        var copies = Pointer(_copies);
        var loads = Pointer(_loads);
        var operations = Pointer(_operations);
        foreach (ref readonly var stage in _stages.AsSpan())
        {
            var groupEnd = groups + stage.FirstGroup + stage.GroupCount;
            for (var group = groups + stage.FirstGroup; group != groupEnd; group++)
            {
                if (!Read(ref memory, group, copies + group->FirstCopy, loads + group->FirstLoad, output, registers)) return false;
            }

            var operationEnd = operations + stage.FirstOperation + stage.OperationCount;
            for (var operation = operations + stage.FirstOperation; operation != operationEnd; operation++)
            {
                if (!Execute(operation, registers)) return false;
            }
        }

        foreach (ref readonly var move in _outputs.AsSpan()) output[move.Target] = (uint)registers[move.Register];
        if (_conditionRegisters.Length != 0 && (_guardedBuffers.Length == 0 || !WritesReachPredicates(output, registers))) ClearInactive(output, registers);
        return true;
    }

    private bool WritesReachPredicates(uint* output, ulong* registers)
    {
        foreach (var buffer in _guardedBuffers)
        {
            var words = output + SourceOffsets[buffer];
            if (words[3] >> 30 != 0) continue;
            if (words[1] >> 31 != 0 || ((words[3] >> 23) & 1) != 0) return true;
            var stride = (words[1] >> 16) & 0x3FFFu;
            var size = stride == 0 ? words[2] : (ulong)stride * words[2];
            var start = words[0] | ((ulong)(words[1] & 0xFFFF) << 32);
            var low = start > GuardMargin ? start - GuardMargin : 0;
            var high = start + size + GuardMargin;
            foreach (ref readonly var read in _predicateReads.AsSpan())
            {
                var origin = registers[read.Origin];
                if (origin != 0 && origin + read.Source + sizeof(uint) > low && origin + read.Source < high) return true;
            }
        }

        return false;
    }

    private bool Read<TMemory>(ref TMemory memory, Group* group, Copy* copies, Load* loads, uint* output, ulong* registers)
        where TMemory : struct, IDirectTableMemory
    {
        var high = registers[group->High];
        var pointer = ((high << 32) | (uint)registers[group->Low]) & PointerMask;
        if (group->Origin != 0) registers[group->Origin] = 0;
        if (pointer == 0)
        {
            // A zero base with a nonzero offset can still name a mapped word.
            if (Compute && (!group->Buffer || (uint)registers[group->Records] != 0)) return false;
            Clear(group, copies, loads, output, registers);
            return true;
        }

        ulong address;
        if (group->Buffer)
        {
            var stride = ((uint)high >> 16) & 0x3FFFu;
            var records = (uint)registers[group->Records];
            var size = stride == 0 ? records : (ulong)stride * records;
            var offset = (ulong)(uint)group->First;
            if (group->HasDynamicOffset) offset = (((ulong)(uint)registers[group->Dynamic] + (uint)group->Bias) & ~3ul) + offset;
            if (offset + (uint)group->Bytes > size)
            {
                if (offset > size || size - offset < sizeof(uint))
                {
                    Clear(group, copies, loads, output, registers);
                    return true;
                }

                return ReadBounded(ref memory, group, copies, loads, output, registers, pointer + offset, size - offset);
            }

            address = pointer + offset;
        }
        else
        {
            address = unchecked(pointer + (group->HasDynamicOffset ? (uint)registers[group->Dynamic] & ~3u : 0u) + (ulong)(long)group->First);
        }

        if (address > AddressMask - (uint)group->Bytes) return false;
        var source = memory.Resolve(address, (uint)group->Bytes);
        if (source == null) return false;
        if (group->Origin != 0) registers[group->Origin] = address;
        var copyEnd = copies + group->CopyCount;
        for (; copies != copyEnd; copies++) CopyWords((uint*)(source + copies->Source), output + copies->Target, copies->Words);
        var loadEnd = loads + group->LoadCount;
        for (; loads != loadEnd; loads++) registers[loads->Register] = *(uint*)(source + loads->Source);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CopyWords(uint* source, uint* target, int words)
    {
        while (words >= 8)
        {
            Vector256.Load(source).Store(target);
            source += 8;
            target += 8;
            words -= 8;
        }

        if ((words & 4) != 0)
        {
            Vector128.Load(source).Store(target);
            source += 4;
            target += 4;
        }

        if ((words & 2) != 0)
        {
            *(ulong*)target = *(ulong*)source;
            source += 2;
            target += 2;
        }

        if ((words & 1) != 0) *target = *source;
    }

    private static void Clear(Group* group, Copy* copies, Load* loads, uint* output, ulong* registers)
    {
        for (var index = 0; index < group->CopyCount; index++) new Span<uint>(output + copies[index].Target, copies[index].Words).Clear();
        for (var index = 0; index < group->LoadCount; index++) registers[loads[index].Register] = 0;
    }

    private static bool ReadBounded<TMemory>(ref TMemory memory, Group* group, Copy* copies, Load* loads, uint* output, ulong* registers, ulong address,
        ulong available) where TMemory : struct, IDirectTableMemory
    {
        var bytes = (uint)Math.Min(available & ~3ul, (uint)group->Bytes);
        if (address > AddressMask - bytes) return false;
        var source = memory.Resolve(address, bytes);
        if (source == null) return false;
        if (group->Origin != 0) registers[group->Origin] = address;
        for (var index = 0; index < group->CopyCount; index++)
        {
            for (var word = 0; word < copies[index].Words; word++)
            {
                var offset = (uint)(copies[index].Source + word * sizeof(uint));
                output[copies[index].Target + word] = offset < bytes ? *(uint*)(source + offset) : 0;
            }
        }

        for (var index = 0; index < group->LoadCount; index++)
        {
            registers[loads[index].Register] = (uint)loads[index].Source < bytes ? *(uint*)(source + loads[index].Source) : 0;
        }

        return true;
    }

    private static bool Execute(Operation* operation, ulong* registers)
    {
        var first = registers[operation->First];
        var second = registers[operation->Second];
        ulong result;
        switch (operation->Code)
        {
            case SelectCode:
                result = first != 0 ? second : registers[operation->Third];
                break;
            case (int)ScalarOperation.Construct64:
                result = (uint)first | (second << 32);
                break;
            case (int)ScalarOperation.Extract64:
                if ((uint)second >= 2) return false;
                result = (uint)(first >> (int)((uint)second * 32));
                break;
            case (int)ScalarOperation.AddCarry32:
                result = (ulong)(uint)first + (uint)second;
                break;
            case (int)ScalarOperation.IAdd32:
                result = unchecked((uint)first + (uint)second);
                break;
            case (int)ScalarOperation.IMul32:
                result = unchecked((uint)first * (uint)second);
                break;
            case (int)ScalarOperation.And32:
                result = (uint)first & (uint)second;
                break;
            case (int)ScalarOperation.Or32:
                result = (uint)first | (uint)second;
                break;
            case (int)ScalarOperation.ShiftLeft32:
                result = (uint)first << (int)((uint)second & 31);
                break;
            case (int)ScalarOperation.ShiftRightLogical32:
                result = (uint)first >> (int)((uint)second & 31);
                break;
            case (int)ScalarOperation.IEqual32:
                result = (uint)first == (uint)second ? 1u : 0u;
                break;
            case (int)ScalarOperation.INotEqual32:
                result = (uint)first != (uint)second ? 1u : 0u;
                break;
            default:
                if (!ScalarOperationSemantics.TryEvaluateFixed((ScalarOperation)operation->Code, first, second, registers[operation->Third],
                    registers[operation->Fourth], out result)) return false;
                break;
        }

        registers[operation->Target] = result;
        return true;
    }

    private void ClearInactive(uint* output, ulong* registers)
    {
        ulong conditions = 0;
        for (var index = 0; index < _conditionRegisters.Length; index++)
        {
            if ((uint)registers[_conditionRegisters[index]] != 0) conditions |= 1ul << index;
        }

        if (!_hasLastConditions || conditions != _lastConditions) FindInactive(conditions);
        foreach (ref readonly var range in _lastInactive.AsSpan()) new Span<uint>(output + range.First, range.Words).Clear();
    }

    private void FindInactive(ulong conditions)
    {
        if (!_inactive.TryGetValue(conditions, out var ranges))
        {
            var active = (bool[])_alwaysActive.Clone();
            var visited = new bool[_conditions.Length];
            var pending = new Stack<int>();
            pending.Push(0);
            while (pending.TryPop(out var block))
            {
                if (visited[block]) continue;
                visited[block] = true;
                foreach (var source in _blockSources[block]) active[source] = true;
                var register = _conditions[block];
                if (register >= 0)
                {
                    pending.Push(_successors[block][((conditions >> Array.IndexOf(_conditionRegisters, register)) & 1) != 0 ? 0 : 1]);
                    continue;
                }

                foreach (var successor in _successors[block]) pending.Push(successor);
            }

            var found = new List<Range>();
            for (var source = 0; source < _sources.Length; source++)
            {
                if (!active[_sources[source]]) found.Add(new Range { First = SourceOffsets[source], Words = SourceOffsets[source + 1] - SourceOffsets[source] });
            }

            _inactive[conditions] = ranges = [.. found];
        }

        _lastConditions = conditions;
        _lastInactive = ranges;
        _hasLastConditions = true;
    }
}
