// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        private static readonly bool ReorderBlocks = !string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_STRUCTURED_REORDER"), "0", StringComparison.Ordinal);

        private IReadOnlyList<ShaderBlock>? _reorderedBlocks;
        private Dictionary<uint, int> _reorderedBlockByPc = [];

        private bool _anyForwardBranch;
        private List<int> _structuredLoopLeaves = [];

        private bool SkipLandsInside(int index, int end)
        {
            foreach (var target in _pendingSkips)
            {
                if (target > index && target < end)
                {
                    return true;
                }
            }

            return false;
        }

        private bool EntersElse(IReadOnlyList<ShaderBlock> blocks, int thenBegin, int elseBegin, int elseEnd)
        {
            if (SkipLandsInside(elseBegin, elseEnd))
            {
                return true;
            }

            for (var index = thenBegin; index < elseBegin; index++)
            {
                var terminator = TerminatorOf(blocks[index]);
                if (IsBranch(terminator.Opcode) && TryResolveBranchBlock(blocks, terminator, out var target) &&
                    target >= elseBegin && target < elseEnd)
                {
                    return true;
                }
            }

            return false;
        }

        private void LeaveLoopForPendingSkips(int skipsAtEntry, int latch, bool emit)
        {
            var leaves = false;
            for (var skip = _pendingSkips.Count - 1; skip >= skipsAtEntry; skip--)
            {
                var target = _pendingSkips[skip];
                if (target <= latch)
                {
                    continue;
                }

                leaves = true;
                _pendingSkips.RemoveAt(skip);
                if (!_structuredLoopLeaves.Contains(target))
                {
                    _structuredLoopLeaves.Add(target);
                }
            }

            if (!leaves || !emit)
            {
                return;
            }

            var past = _module.AddInstruction(SpirvOp.UGreaterThan, _boolType, Load(_uintType, SkipPending()), UInt((uint)latch + 1));
            var breakLabel = _module.AllocateId();
            var stayLabel = _module.AllocateId();
            _module.AddStatement(SpirvOp.SelectionMerge, stayLabel, 0);
            _module.AddStatement(SpirvOp.BranchConditional, past, breakLabel, stayLabel);
            _module.AddLabel(breakLabel);
            _module.AddStatement(SpirvOp.Branch, _structuredLoopMerge);
            _module.AddLabel(stayLabel);
        }

        private Gen5ShaderInstruction TerminatorOf(ShaderBlock block) =>
            block.Jump ?? _request.Program.Instructions[block.EndIndex - 1];

        private bool TryFindOrderedBlock(IReadOnlyList<ShaderBlock> blocks, uint pc, out int block) =>
            ReferenceEquals(blocks, _reorderedBlocks)
                ? _reorderedBlockByPc.TryGetValue(pc, out block)
                : TryFindBlock(blocks, pc, out block);

        private bool TryReorderBlocks(IReadOnlyList<ShaderBlock> blocks, out IReadOnlyList<ShaderBlock> reordered)
        {
            reordered = blocks;
            if (!ReorderBlocks || blocks.Count < 2 || !TryBuildBlockGraph(blocks, out var graph) || !graph.TryOrder(out var order))
            {
                return false;
            }

            var instructions = _request.Program.Instructions;
            var exitPc = instructions[^1].Pc + (uint)(instructions[^1].Words.Count * sizeof(uint));
            var view = new List<ShaderBlock>(order.Count + 16);
            var jumps = 0u;
            for (var position = 0; position < order.Count; position++)
            {
                var block = blocks[order[position]];
                var terminator = instructions[block.EndIndex - 1];
                var next = position + 1 < order.Count ? order[position + 1] : -1;
                if (terminator.Opcode == "SEndpgm")
                {
                    view.Add(next < 0 ? block : block with { Jump = BranchTo(terminator.Pc, exitPc) });
                    continue;
                }

                view.Add(block);
                if (terminator.Opcode != "SBranch" && graph.Fallthrough[order[position]] is >= 0 and var fallthrough && fallthrough != next)
                {
                    var pc = uint.MaxValue - jumps++;
                    view.Add(new ShaderBlock(pc, block.EndIndex, block.EndIndex) { Jump = BranchTo(pc, blocks[fallthrough].StartPc) });
                }
            }

            if (TerminatorOf(view[^1]).Opcode != "SEndpgm")
            {
                return false;
            }

            _reorderedBlockByPc = new Dictionary<uint, int>(view.Count);
            for (var index = 0; index < view.Count; index++)
            {
                _reorderedBlockByPc.Add(view[index].StartPc, index);
            }

            _reorderedBlocks = reordered = view;
            return true;
        }

        private static Gen5ShaderInstruction BranchTo(uint pc, uint targetPc) =>
            new(pc, Gen5ShaderEncoding.Sopp, "SBranch", [], [], [], new ShaderLinkedBranchControl(targetPc));

        private bool TryBuildBlockGraph(IReadOnlyList<ShaderBlock> blocks, out BlockGraph graph)
        {
            graph = new BlockGraph(blocks.Count);
            var instructions = _request.Program.Instructions;
            for (var index = 0; index < blocks.Count; index++)
            {
                var terminator = instructions[blocks[index].EndIndex - 1];
                if (terminator.Control is not (null or ShaderLinkedBranchControl) && IsBranch(terminator.Opcode))
                {
                    return false;
                }

                if (terminator.Opcode == "SEndpgm")
                {
                    graph.Exits[index] = true;
                    continue;
                }

                if (IsBranch(terminator.Opcode))
                {
                    if ((terminator.Opcode != "SBranch" && !IsStructuredCondition(terminator.Opcode)) ||
                        !TryResolveBranchBlock(blocks, terminator, out var target))
                    {
                        return false;
                    }

                    if (target < blocks.Count)
                    {
                        graph.Taken[index] = target;
                    }
                }

                if (terminator.Opcode != "SBranch")
                {
                    if (index + 1 >= blocks.Count)
                    {
                        return false;
                    }

                    graph.Fallthrough[index] = index + 1;
                }
            }

            return true;
        }

        private sealed class BlockGraph
        {
            private readonly int _count;
            private readonly int[] _order;
            private readonly int[] _dominators;
            private readonly int[] _loopOf;
            private readonly Dictionary<int, int> _parentLoop = [];
            private int _reachable;

            public BlockGraph(int count)
            {
                _count = count;
                Taken = Enumerable.Repeat(-1, count).ToArray();
                Fallthrough = Enumerable.Repeat(-1, count).ToArray();
                Exits = new bool[count];
                _order = Enumerable.Repeat(-1, count).ToArray();
                _dominators = Enumerable.Repeat(-1, count).ToArray();
                _loopOf = Enumerable.Repeat(-1, count).ToArray();
            }

            public int[] Taken { get; }
            public int[] Fallthrough { get; }
            public bool[] Exits { get; }

            public bool TryOrder(out List<int> order)
            {
                order = new List<int>(_count);
                var postorder = DepthFirstPostorder();
                _reachable = postorder.Count;
                for (var index = 0; index < postorder.Count; index++)
                {
                    _order[postorder[index]] = postorder.Count - 1 - index;
                }

                var predecessors = Predecessors();
                FindDominators(postorder, predecessors);
                if (!TryFindLoops(predecessors))
                {
                    return false;
                }

                OrderRegion(-1, 0, predecessors, order);
                return order.Count == _reachable;
            }

            private IEnumerable<int> Successors(int block)
            {
                if (Taken[block] >= 0)
                {
                    yield return Taken[block];
                }

                if (Fallthrough[block] >= 0 && Fallthrough[block] != Taken[block])
                {
                    yield return Fallthrough[block];
                }
            }

            private List<int> DepthFirstPostorder()
            {
                var postorder = new List<int>(_count);
                var visited = new bool[_count];
                var pending = new Stack<(int Block, IEnumerator<int> Successors)>();
                visited[0] = true;
                pending.Push((0, Successors(0).GetEnumerator()));
                while (pending.Count != 0)
                {
                    var (block, successors) = pending.Peek();
                    if (!successors.MoveNext())
                    {
                        pending.Pop();
                        postorder.Add(block);
                    }
                    else if (!visited[successors.Current])
                    {
                        visited[successors.Current] = true;
                        pending.Push((successors.Current, Successors(successors.Current).GetEnumerator()));
                    }
                }

                return postorder;
            }

            private List<int>[] Predecessors()
            {
                var predecessors = new List<int>[_count];
                for (var block = 0; block < _count; block++)
                {
                    predecessors[block] = [];
                }

                for (var block = 0; block < _count; block++)
                {
                    if (_order[block] < 0)
                    {
                        continue;
                    }

                    foreach (var successor in Successors(block))
                    {
                        predecessors[successor].Add(block);
                    }
                }

                return predecessors;
            }

            private void FindDominators(List<int> postorder, List<int>[] predecessors)
            {
                _dominators[0] = 0;
                for (var changed = true; changed;)
                {
                    changed = false;
                    for (var index = postorder.Count - 2; index >= 0; index--)
                    {
                        var block = postorder[index];
                        var dominator = -1;
                        foreach (var predecessor in predecessors[block])
                        {
                            if (_dominators[predecessor] >= 0)
                            {
                                dominator = dominator < 0 ? predecessor : CommonDominator(dominator, predecessor);
                            }
                        }

                        if (_dominators[block] != dominator)
                        {
                            _dominators[block] = dominator;
                            changed = true;
                        }
                    }
                }
            }

            private int CommonDominator(int left, int right)
            {
                while (left != right)
                {
                    while (_order[left] > _order[right])
                    {
                        left = _dominators[left];
                    }

                    while (_order[right] > _order[left])
                    {
                        right = _dominators[right];
                    }
                }

                return left;
            }

            private bool Dominates(int dominator, int block)
            {
                while (_order[block] > _order[dominator])
                {
                    block = _dominators[block];
                }

                return block == dominator;
            }

            private bool TryFindLoops(List<int>[] predecessors)
            {
                var bodies = new Dictionary<int, HashSet<int>>();
                for (var block = 0; block < _count; block++)
                {
                    if (_order[block] < 0)
                    {
                        continue;
                    }

                    foreach (var header in Successors(block))
                    {
                        if (_order[header] > _order[block])
                        {
                            continue;
                        }

                        if (!Dominates(header, block))
                        {
                            return false;
                        }

                        if (!bodies.TryGetValue(header, out var body))
                        {
                            bodies[header] = body = [header];
                        }

                        var pending = new Stack<int>();
                        pending.Push(block);
                        while (pending.Count != 0)
                        {
                            var member = pending.Pop();
                            if (!body.Add(member))
                            {
                                continue;
                            }

                            foreach (var predecessor in predecessors[member])
                            {
                                pending.Push(predecessor);
                            }
                        }
                    }
                }

                foreach (var (header, body) in bodies.OrderByDescending(static pair => pair.Value.Count))
                {
                    _parentLoop[header] = _loopOf[header];
                    foreach (var member in body)
                    {
                        _loopOf[member] = header;
                    }
                }

                return true;
            }

            private int NodeIn(int loop, int block)
            {
                var node = block;
                for (var inner = _loopOf[block]; inner != loop; inner = _parentLoop[inner])
                {
                    if (inner < 0)
                    {
                        return -1;
                    }

                    node = inner;
                }

                return node;
            }

            private bool IsLoopNode(int loop, int node) => node != loop && _parentLoop.ContainsKey(node);

            private void OrderRegion(int loop, int entry, List<int>[] predecessors, List<int> order)
            {
                var waiting = new Dictionary<int, int>();
                var ready = new Stack<int>();
                var exits = new List<int>();
                ready.Push(entry);
                while (ready.Count != 0)
                {
                    var node = ready.Pop();
                    var first = order.Count;
                    if (IsLoopNode(loop, node))
                    {
                        OrderRegion(node, node, predecessors, order);
                    }
                    else if (Exits[node])
                    {
                        exits.Add(node);
                        continue;
                    }
                    else
                    {
                        order.Add(node);
                    }

                    var reached = new List<int>();
                    for (var position = first; position < order.Count; position++)
                    {
                        foreach (var successor in Successors(order[position]))
                        {
                            var target = NodeIn(loop, successor);
                            if (target < 0 || target == node || target == entry)
                            {
                                continue;
                            }

                            if (!waiting.TryGetValue(target, out var remaining))
                            {
                                remaining = EntriesOf(loop, target, predecessors);
                            }

                            waiting[target] = --remaining;
                            if (remaining == 0)
                            {
                                reached.Add(target);
                            }
                        }
                    }

                    if (IsLoopNode(loop, node))
                    {
                        reached.Sort(static (left, right) => right.CompareTo(left));
                    }

                    foreach (var target in reached)
                    {
                        ready.Push(target);
                    }
                }

                order.AddRange(exits);
            }

            private int EntriesOf(int loop, int target, List<int>[] predecessors)
            {
                var entries = 0;
                foreach (var predecessor in predecessors[target])
                {
                    if (NodeIn(loop, predecessor) is >= 0 and var source && source != target)
                    {
                        entries++;
                    }
                }

                return entries;
            }
        }
    }
}
