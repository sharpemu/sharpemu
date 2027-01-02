// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

// Callers serialize the changes. Each one replaces the tree at once, so a read beside it sees the ranges of before or after. Of several changes
// before a publication, the later ones work on the nodes of the first: a read beside those takes the published ranges.
public sealed class AvlSpanSet
{
    private sealed class Node
    {
        public readonly ulong Start;
        public readonly ulong End;
        public readonly long Epoch;
        public Node? Left;
        public Node? Right;
        public int Height;
        public int Count;

        public Node(ulong start, ulong end, Node? left, Node? right, long epoch)
        {
            Start = start;
            End = end;
            Epoch = epoch;
            SetChildren(left, right);
        }

        public void SetChildren(Node? left, Node? right)
        {
            Left = left;
            Right = right;
            Height = Math.Max(left?.Height ?? 0, right?.Height ?? 0) + 1;
            Count = (left?.Count ?? 0) + (right?.Count ?? 0) + 1;
        }
    }

    private long _epoch = 1;

    private Node WithChildren(Node node, Node? left, Node? right)
    {
        if (node.Epoch == _epoch)
        {
            node.SetChildren(left, right);
            return node;
        }

        return new Node(node.Start, node.End, left, right, _epoch);
    }

    private Node WithLeft(Node node, Node? child) => WithChildren(node, child, node.Right);

    private Node WithRight(Node node, Node? child) => WithChildren(node, node.Left, child);

    // A new snapshot copies the last one's spans outside the extent of every span removed or inserted since, and walks the
    // tree only inside it. SHARPEMU_SPAN_SNAPSHOT_SPLICE=0 walks the whole tree.
    private static readonly bool SpliceSnapshots = Environment.GetEnvironmentVariable("SHARPEMU_SPAN_SNAPSHOT_SPLICE") != "0";

    private Node? _root;
    private Node? _published;

    // A GPU write may edit several ranges before other threads are allowed to observe them.
    public void PublishChanges()
    {
        Volatile.Write(ref _published, _root);
        _epoch++;
    }

    public bool PublishedOverlaps(ulong address, ulong size) => Overlaps(Volatile.Read(ref _published), address, size);

    public bool PublishedContains(ulong address, ulong size)
    {
        ValidateRange(address, size);
        var node = Volatile.Read(ref _published);
        while (node is not null && (address < node.Start || address >= node.End)) node = address < node.Start ? node.Left : node.Right;
        return node is not null && node.End >= address + size;
    }

    public bool PublishedTryGetContaining(ulong address, out ulong start, out ulong end)
    {
        var node = Volatile.Read(ref _published);
        while (node is not null && (address < node.Start || address >= node.End)) node = address < node.Start ? node.Left : node.Right;
        (start, end) = node is null ? (0, 0) : (node.Start, node.End);
        return node is not null;
    }

    public List<GuestSpan> GetPublishedOverlappingRanges(ulong address, ulong size)
    {
        ValidateRange(address, size);
        var result = new List<GuestSpan>();
        VisitOverlaps(Volatile.Read(ref _published), address, address + size, result);
        return result;
    }

    private SpanSnapshot? _snapshot = SpanSnapshot.Empty;
    private SpanSnapshot _built = SpanSnapshot.Empty;
    private ulong _changedStart = ulong.MaxValue;
    private ulong _changedEnd;
    internal int SplicedSnapshots { get; private set; }
    public bool IsEmpty => _root is null;
    public void Clear()
    {
        _root = null;
        Built(SpanSnapshot.Empty);
    }

    private void NoteChange(ulong start, ulong end)
    {
        _snapshot = null;
        _changedStart = Math.Min(_changedStart, start);
        _changedEnd = Math.Max(_changedEnd, end);
    }

    public void Add(ulong address, ulong size)
    {
        ValidateRange(address, size);
        var start = address;
        var end = address + size;
        var root = _root;
        var previous = FindAtOrBelow(root, start);
        if (previous is not null && previous.End >= start)
        {
            if (previous.End >= end) return;
            // Insert replaces the interval at its old start. Only its successors need removing.
            start = previous.Start;
            address = previous.End;
        }
        for (var next = FindAtOrAbove(root, address); next is not null && next.Start <= end; next = FindAtOrAbove(root, address))
        {
            end = Math.Max(end, next.End);
            root = Delete(root, next.Start);
        }
        _root = Insert(root, start, end);
        NoteChange(start, end);
    }

    public void Remove(ulong address, ulong size)
    {
        ValidateRange(address, size);
        var end = address + size;
        var root = _root;
        var current = FindAtOrBelow(root, address);
        if (current is null || current.End <= address) current = FindAtOrAbove(root, address);
        if (current is null || current.Start >= end) return;
        while (current is not null && current.Start < end)
        {
            var spanStart = current.Start;
            var spanEnd = current.End;
            NoteChange(spanStart, spanEnd);
            root = spanStart < address ? Insert(root, spanStart, address) : Delete(root, spanStart);
            if (spanEnd > end)
            {
                root = Insert(root, end, spanEnd);
                break;
            }
            current = FindAtOrAbove(root, address);
        }
        _root = root;
    }

    public bool Contains(ulong address, ulong size)
    {
        ValidateRange(address, size);
        var node = FindAtOrBelow(_root, address);
        return node is not null && node.End >= address + size;
    }

    public bool Overlaps(ulong address, ulong size) => Overlaps(_root, address, size);

    private static bool Overlaps(Node? node, ulong address, ulong size)
    {
        ValidateRange(address, size);
        var end = address + size;
        while (node is not null)
        {
            if (node.Start >= end) node = node.Left;
            else if (node.End <= address) node = node.Right;
            else return true;
        }
        return false;
    }

    public void ForEach(Action<ulong, ulong> visit) => Visit(_root, visit);

    private static void Visit(Node? node, Action<ulong, ulong> visit)
    {
        for (; node is not null; node = node.Right)
        {
            Visit(node.Left, visit);
            visit(node.Start, node.End - node.Start);
        }
    }

    public SpanSnapshot Snapshot()
    {
        if (_snapshot is { } snapshot) return snapshot;
        if (_root is null) return Built(SpanSnapshot.Empty);
        var starts = new ulong[_root.Count];
        var ends = new ulong[starts.Length];
        if (SpliceSnapshots && TrySplice(starts, ends))
        {
            SplicedSnapshots++;
        }
        else
        {
            var index = 0;
            Collect(_root, starts, ends, ref index);
        }

        return Built(new SpanSnapshot(starts, ends));
    }

    private SpanSnapshot Built(SpanSnapshot snapshot)
    {
        _changedStart = ulong.MaxValue;
        _changedEnd = 0;
        return _snapshot = _built = snapshot;
    }

    // The spans that end before the changed extent or start after it are the last snapshot's; the tree gives the ones
    // between. False when the counts disagree, and the caller walks the whole tree.
    private bool TrySplice(ulong[] starts, ulong[] ends)
    {
        var builtStarts = _built.Starts;
        var builtEnds = _built.Ends;
        var before = FirstAtOrAbove(builtEnds, _changedStart);
        var after = FirstAbove(builtStarts, _changedEnd);
        var tail = builtStarts.Length - after;
        var middle = starts.Length - before - tail;
        if (middle < 0) return false;
        builtStarts[..before].CopyTo(starts);
        builtEnds[..before].CopyTo(ends);
        var index = before;
        if (!CollectWithin(_root, _changedStart, _changedEnd, starts, ends, ref index, before + middle) ||
            index != before + middle)
        {
            return false;
        }

        builtStarts[after..].CopyTo(starts.AsSpan(index));
        builtEnds[after..].CopyTo(ends.AsSpan(index));
        return true;
    }

    private static int FirstAtOrAbove(ReadOnlySpan<ulong> values, ulong bound)
    {
        int low = 0, high = values.Length;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (values[middle] < bound) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static int FirstAbove(ReadOnlySpan<ulong> values, ulong bound)
    {
        int low = 0, high = values.Length;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (values[middle] <= bound) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    // In order, the spans that touch [low, high]; false when they would pass the limit.
    private static bool CollectWithin(Node? node, ulong low, ulong high, ulong[] starts, ulong[] ends, ref int index, int limit)
    {
        if (node is null) return true;
        if (node.Start >= low && !CollectWithin(node.Left, low, high, starts, ends, ref index, limit)) return false;
        if (node.End >= low && node.Start <= high)
        {
            if (index == limit) return false;
            starts[index] = node.Start;
            ends[index++] = node.End;
        }
        return node.End > high || CollectWithin(node.Right, low, high, starts, ends, ref index, limit);
    }

    public List<GuestSpan> GetOverlappingRanges(ulong address, ulong size)
    {
        ValidateRange(address, size);
        var result = new List<GuestSpan>();
        VisitOverlaps(_root, address, address + size, result);
        return result;
    }

    private static void VisitOverlaps(Node? node, ulong start, ulong end, List<GuestSpan> result)
    {
        if (node is null) return;
        if (node.End <= start)
        {
            VisitOverlaps(node.Right, start, end, result);
            return;
        }
        if (node.Start >= end)
        {
            VisitOverlaps(node.Left, start, end, result);
            return;
        }
        VisitOverlaps(node.Left, start, end, result);
        var overlapStart = Math.Max(start, node.Start);
        var size = Math.Min(end, node.End) - overlapStart;
        result.Add(new GuestSpan(overlapStart, size));
        VisitOverlaps(node.Right, start, end, result);
    }

    private static void Collect(Node? node, ulong[] starts, ulong[] ends, ref int index)
    {
        if (node is null) return;
        Collect(node.Left, starts, ends, ref index);
        starts[index] = node.Start;
        ends[index++] = node.End;
        Collect(node.Right, starts, ends, ref index);
    }

    private static Node? FindAtOrBelow(Node? node, ulong address)
    {
        Node? result = null;
        while (node is not null)
        {
            if (node.Start <= address) { result = node; node = node.Right; }
            else node = node.Left;
        }
        return result;
    }

    private static Node? FindAtOrAbove(Node? node, ulong address)
    {
        Node? result = null;
        while (node is not null)
        {
            if (node.Start >= address) { result = node; node = node.Left; }
            else node = node.Right;
        }
        return result;
    }

    private static int Height(Node? node) => node?.Height ?? 0;
    private Node RotateRight(Node node)
    {
        var left = node.Left!;
        var moved = WithLeft(node, left.Right);
        return WithRight(left, moved);
    }

    private Node RotateLeft(Node node)
    {
        var right = node.Right!;
        var moved = WithRight(node, right.Left);
        return WithLeft(right, moved);
    }

    private Node Balance(Node node)
    {
        var difference = Height(node.Left) - Height(node.Right);
        if (difference > 1)
        {
            if (Height(node.Left!.Left) < Height(node.Left.Right)) node = WithLeft(node, RotateLeft(node.Left));
            return RotateRight(node);
        }
        if (difference < -1)
        {
            if (Height(node.Right!.Right) < Height(node.Right.Left)) node = WithRight(node, RotateRight(node.Right));
            return RotateLeft(node);
        }
        return node;
    }

    private Node Insert(Node? node, ulong start, ulong end)
    {
        if (node is null) return new Node(start, end, null, null, _epoch);
        if (start < node.Start) return Balance(WithLeft(node, Insert(node.Left, start, end)));
        if (start > node.Start) return Balance(WithRight(node, Insert(node.Right, start, end)));
        return new Node(start, end, node.Left, node.Right, _epoch);
    }

    private Node? Delete(Node? node, ulong start)
    {
        if (node is null) return null;
        if (start < node.Start) return Balance(WithLeft(node, Delete(node.Left, start)));
        if (start > node.Start) return Balance(WithRight(node, Delete(node.Right, start)));
        if (node.Left is null) return node.Right;
        if (node.Right is null) return node.Left;
        var successor = node.Right;
        while (successor.Left is not null) successor = successor.Left;
        var right = Delete(node.Right, successor.Start);
        return Balance(new Node(successor.Start, successor.End, node.Left, right, _epoch));
    }

    private static void ValidateRange(ulong address, ulong size)
    {
        if (size == 0 || address + size < address)
            Environment.FailFast($"The address range is invalid: 0x{address:X16}, 0x{size:X16}.");
    }
}
