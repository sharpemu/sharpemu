// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.FileSystem;

// The node table every image source shares: names, sizes and lookup, with directories that may be
// filled on first use. Subclasses add nodes (AddChild) while loading and serve file bytes
// (ReadFile). Lookup compares names without case and takes '/' or '\' separators. The table is
// guarded by one lock, held only while a directory loads or a node is read, never while file
// bytes are copied.
public abstract class TreeApp0Source : IApp0Source
{
    private readonly List<Node> _nodes = [];
    private readonly object _gate = new();
    private bool _disposed;

    protected sealed class Node
    {
        public required string Name { get; init; }

        public bool IsFile { get; set; }

        public long Size { get; set; }

        // Whatever the subclass needs to find the node's bytes.
        public object? Tag { get; set; }

        // Inline contents (metadata the source synthesises); wins over ReadFile.
        public byte[]? Data { get; set; }

        public List<int> Children { get; } = [];

        public Dictionary<string, int> ByName { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Loaded { get; set; }
    }

    protected TreeApp0Source(string path)
    {
        Path = path;
        _nodes.Add(new Node { Name = string.Empty });
    }

    public string Path { get; }

    protected const int RootNode = 0;

    protected bool IsDisposed => Volatile.Read(ref _disposed);

    // Fills a directory that is not loaded yet. Called at most once per directory, under the lock.
    protected virtual void LoadChildren(int directory)
    {
    }

    // Copies file bytes (already clipped to the file) from offset; returns the count read.
    protected abstract int ReadFile(Node file, long offset, Span<byte> destination);

    protected Node GetNodeUnlocked(int index) => _nodes[index];

    // Adds or replaces a child of `parent` (call only while loading, so the lock is held). A later
    // file replaces an earlier one at the same path; a file and a directory never share a name.
    protected int AddChild(int parent, string name, bool isFile, long size, object? tag = null, byte[]? data = null)
    {
        var directory = _nodes[parent];
        if (directory.IsFile)
        {
            throw new InvalidDataException($"'{name}' is below a file in the image.");
        }

        if (directory.ByName.TryGetValue(name, out var existing))
        {
            var node = _nodes[existing];
            if (node.IsFile != isFile)
            {
                throw new InvalidDataException($"'{name}' is both a file and a directory in the image.");
            }

            node.Size = size;
            node.Tag = tag;
            node.Data = data;
            return existing;
        }

        _nodes.Add(new Node { Name = name, IsFile = isFile, Size = size, Tag = tag, Data = data });
        var index = _nodes.Count - 1;
        directory.Children.Add(index);
        directory.ByName[name] = index;
        return index;
    }

    private void EnsureLoaded(int index)
    {
        var node = _nodes[index];
        if (node.IsFile || node.Loaded)
        {
            return;
        }

        LoadChildren(index);
        node.Loaded = true;
    }

    public int LookUp(string path)
    {
        lock (_gate)
        {
            var current = RootNode;
            foreach (var part in path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
            {
                EnsureLoaded(current);
                var directory = _nodes[current];
                if (directory.IsFile || !directory.ByName.TryGetValue(part, out current))
                {
                    return IApp0Source.InvalidNode;
                }
            }

            return current;
        }
    }

    public bool IsFile(int node)
    {
        lock (_gate)
        {
            return (uint)node < (uint)_nodes.Count && _nodes[node].IsFile;
        }
    }

    public bool IsDirectory(int node)
    {
        lock (_gate)
        {
            return (uint)node < (uint)_nodes.Count && !_nodes[node].IsFile;
        }
    }

    public ulong GetFileSize(int node)
    {
        lock (_gate)
        {
            return (uint)node < (uint)_nodes.Count && _nodes[node].IsFile ? (ulong)_nodes[node].Size : 0;
        }
    }

    public IReadOnlyList<ZArchive.Entry> GetEntries(int directory)
    {
        lock (_gate)
        {
            if ((uint)directory >= (uint)_nodes.Count || _nodes[directory].IsFile)
            {
                return [];
            }

            EnsureLoaded(directory);
            var children = _nodes[directory].Children;
            var entries = new List<ZArchive.Entry>(children.Count);
            foreach (var index in children)
            {
                var child = _nodes[index];
                entries.Add(new ZArchive.Entry(child.Name, !child.IsFile, child.IsFile ? (ulong)child.Size : 0));
            }

            return entries;
        }
    }

    public int Read(int file, ulong offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        Node node;
        lock (_gate)
        {
            if ((uint)file >= (uint)_nodes.Count || !_nodes[file].IsFile)
            {
                return 0;
            }

            node = _nodes[file];
        }

        if (offset >= (ulong)node.Size || destination.IsEmpty)
        {
            return 0;
        }

        var count = (int)Math.Min((ulong)destination.Length, (ulong)node.Size - offset);
        if (node.Data is { } data)
        {
            data.AsSpan((int)offset, count).CopyTo(destination);
            return count;
        }

        return ReadFile(node, (long)offset, destination[..count]);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, true))
        {
            return;
        }

        DisposeCore();
    }

    protected abstract void DisposeCore();
}
