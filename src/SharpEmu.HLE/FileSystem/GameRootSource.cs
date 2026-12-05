// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.FileSystem;

// A disk image that holds its game inside one top-level folder (PPSA12345/eboot.bin) is served with
// that folder as the root, so /app0 looks the same as for any other source. Nodes are the inner
// source's; only the empty path changes meaning.
public sealed class GameRootSource : IApp0Source
{
    // Looking at more top-level folders than this means the image is not "one game folder".
    private const int MaxFoldersProbed = 16;

    private readonly IApp0Source _inner;
    private readonly string _prefix;

    private GameRootSource(IApp0Source inner, string prefix)
    {
        _inner = inner;
        _prefix = prefix;
    }

    // `source` itself when eboot.bin is at its root (or no single folder holds one); otherwise a view
    // of the one top-level folder that has eboot.bin. Takes ownership of `source`.
    public static IApp0Source Normalize(IApp0Source source)
    {
        if (source.IsFile(source.LookUp("eboot.bin")))
        {
            return source;
        }

        var folders = source.GetEntries(source.LookUp(string.Empty)).Where(entry => entry.IsDirectory).ToList();
        if (folders.Count is 0 or > MaxFoldersProbed)
        {
            return source;
        }

        var holders = folders.Where(folder => source.IsFile(source.LookUp(folder.Name + "/eboot.bin"))).ToList();
        return holders.Count == 1 ? new GameRootSource(source, holders[0].Name) : source;
    }

    public string Path => _inner.Path;

    public int LookUp(string path)
    {
        var rest = path.Trim('/', '\\');
        return _inner.LookUp(rest.Length == 0 ? _prefix : _prefix + "/" + rest);
    }

    public bool IsFile(int node) => _inner.IsFile(node);

    public bool IsDirectory(int node) => _inner.IsDirectory(node);

    public ulong GetFileSize(int node) => _inner.GetFileSize(node);

    public IReadOnlyList<ZArchive.Entry> GetEntries(int directory) => _inner.GetEntries(directory);

    public int Read(int file, ulong offset, Span<byte> destination) => _inner.Read(file, offset, destination);

    public void Dispose() => _inner.Dispose();
}
