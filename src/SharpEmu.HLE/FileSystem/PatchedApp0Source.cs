// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.FileSystem;

// A game patch laid over its base game: a path resolves in the patch first and falls back to the base,
// and a directory lists the names of both (the patch wins on a clash). A patch package holds whole
// replacement files, so a file is never merged. Each overlay node remembers the node it has on either side.
public sealed class PatchedApp0Source : IApp0Source
{
    private readonly IApp0Source _base;
    private readonly IApp0Source _patch;
    private readonly object _gate = new();
    private readonly List<(int Base, int Patch)> _nodes = [];
    private readonly Dictionary<string, int> _byPath = new(StringComparer.OrdinalIgnoreCase);

    // Takes ownership of both sources.
    public PatchedApp0Source(IApp0Source baseSource, IApp0Source patch)
    {
        _base = baseSource;
        _patch = patch;
    }

    public string Path => _base.Path;

    public IApp0Source Patch => _patch;

    public int LookUp(string path)
    {
        var key = string.Join('/', path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries));
        lock (_gate)
        {
            if (_byPath.TryGetValue(key, out var known))
            {
                return known;
            }

            var inBase = _base.LookUp(key);
            var inPatch = _patch.LookUp(key);
            if (inBase == IApp0Source.InvalidNode && inPatch == IApp0Source.InvalidNode)
            {
                return IApp0Source.InvalidNode;
            }

            _nodes.Add((inBase, inPatch));
            var node = _nodes.Count - 1;
            _byPath[key] = node;
            return node;
        }
    }

    private bool TryGet(int node, out int inBase, out int inPatch)
    {
        lock (_gate)
        {
            if ((uint)node < (uint)_nodes.Count)
            {
                (inBase, inPatch) = _nodes[node];
                return true;
            }
        }

        inBase = inPatch = IApp0Source.InvalidNode;
        return false;
    }

    public bool IsFile(int node) =>
        TryGet(node, out var inBase, out var inPatch) &&
        (inPatch != IApp0Source.InvalidNode ? _patch.IsFile(inPatch) : _base.IsFile(inBase));

    public bool IsDirectory(int node) =>
        TryGet(node, out var inBase, out var inPatch) &&
        (inPatch != IApp0Source.InvalidNode ? _patch.IsDirectory(inPatch) : _base.IsDirectory(inBase));

    public ulong GetFileSize(int node) =>
        TryGet(node, out var inBase, out var inPatch)
            ? inPatch != IApp0Source.InvalidNode ? _patch.GetFileSize(inPatch) : _base.GetFileSize(inBase)
            : 0;

    public IReadOnlyList<ZArchive.Entry> GetEntries(int directory)
    {
        if (!TryGet(directory, out var inBase, out var inPatch) || !IsDirectory(directory))
        {
            return [];
        }

        var entries = new List<ZArchive.Entry>();
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Add(IReadOnlyList<ZArchive.Entry> list)
        {
            foreach (var entry in list)
            {
                if (index.TryGetValue(entry.Name, out var at))
                {
                    entries[at] = entry;
                }
                else
                {
                    index[entry.Name] = entries.Count;
                    entries.Add(entry);
                }
            }
        }

        // A patch directory hides a base file of the same name, and the other way round.
        if (inBase != IApp0Source.InvalidNode && _base.IsDirectory(inBase))
        {
            Add(_base.GetEntries(inBase));
        }

        if (inPatch != IApp0Source.InvalidNode && _patch.IsDirectory(inPatch))
        {
            Add(_patch.GetEntries(inPatch));
        }

        return entries;
    }

    public int Read(int file, ulong offset, Span<byte> destination)
    {
        if (!TryGet(file, out var inBase, out var inPatch))
        {
            return 0;
        }

        return inPatch != IApp0Source.InvalidNode
            ? _patch.Read(inPatch, offset, destination)
            : _base.Read(inBase, offset, destination);
    }

    public void Dispose()
    {
        _patch.Dispose();
        _base.Dispose();
    }
}
