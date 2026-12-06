// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.FileSystem.Pkg;

// A fake (fpkg) PS4 package served as /app0 without installing it. The tree is what Extract would
// write: the package's sce_sys entries first, then the files of the inner PFS (below uroot), which
// win on a name clash. File bytes are decrypted and decompressed on demand, one 64 KiB PFSC block at
// a time, into a bounded LRU cache. Each thread decodes through its own view of the package file.
public sealed class Ps4PackageSource : TreeApp0Source
{
    private const long DefaultCacheBytes = 256L << 20;
    private const int MaxDepth = 64;

    private readonly PkgPackage _package;
    private readonly PkgPfsStream _indexImage;
    private readonly PfscImage _indexPfsc;
    private readonly ThreadLocal<BlockReader> _readers;
    private readonly int _cacheBlocks;

    private readonly object _cacheGate = new();
    private readonly Dictionary<long, LinkedListNode<(long Index, byte[] Data)>> _cache = [];
    private readonly LinkedList<(long Index, byte[] Data)> _lru = new();

    private sealed class BlockReader(PkgPfsStream image, PfscImage pfsc) : IDisposable
    {
        public PfscImage Pfsc { get; } = pfsc;

        public void Dispose() => image.Dispose();
    }

    // Where a file's bytes are in the PFSC: block `Location` onward, `Blocks` of them.
    private sealed record FileTag(long Location, uint Blocks);

    private Ps4PackageSource(string path, PkgPackage package, long cacheBytes)
        : base(path)
    {
        _package = package;
        _cacheBlocks = (int)Math.Max(cacheBytes / PfscImage.BlockSize, 2);
        _indexImage = package.OpenSharedPfsImageStream();
        _indexPfsc = new PfscImage(_indexImage, PfscImage.FindOffset(_indexImage));
        _readers = new ThreadLocal<BlockReader>(() =>
        {
            var image = package.OpenIndependentPfsImageStream();
            return new BlockReader(image, new PfscImage(_indexPfsc, image));
        }, trackAllValues: true);

        foreach (var entry in package.Entries)
        {
            if (entry.Name is { } name)
            {
                var components = name.Split('/');
                PkgPackage.ResolveSafe(string.Empty, components);
                var bytes = package.ReadDecryptedEntry(entry);
                AddPath(["sce_sys", .. components], bytes.Length, null, bytes);
            }
        }

        var pfs = new PfsImage(_indexPfsc);
        Walk(pfs, pfs.GetUserRoot(), [], new HashSet<int>(), 0);
    }

    // True for a readable .pkg file with the PS4 ("\x7FCNT") magic.
    public static bool IsPackagePath(string? path)
    {
        if (path is null || !string.Equals(System.IO.Path.GetExtension(path), ".pkg", StringComparison.OrdinalIgnoreCase) || !InheritedFiles.Exists(path))
        {
            return false;
        }

        try
        {
            Span<byte> magic = stackalloc byte[4];
            using var handle = InheritedFiles.OpenReadHandle(path);
            return RandomAccess.Read(handle, magic, 0) == 4 && magic.SequenceEqual<byte>([0x7F, 0x43, 0x4E, 0x54]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Opens a PS4 base game package for mounting. PS5 packages, patches and DLC are refused.
    public static Ps4PackageSource Open(string path) => Open(path, DefaultCacheBytes);

    // Opens a PS4 DLC package for mounting as add-on content. Base games and patches are refused.
    public static Ps4PackageSource OpenAddon(string path) => Open(path, DefaultCacheBytes, addon: true);

    // Opens a PS4 patch package (category gp) to lay over its base game. Games and DLC are refused.
    public static Ps4PackageSource OpenPatch(string path) => Open(path, DefaultCacheBytes, patch: true);

    internal static Ps4PackageSource Open(string path, long cacheBytes, bool addon = false, bool patch = false)
    {
        var package = GamePackage.Open(path);
        if (package is not PkgPackage ps4)
        {
            package.Dispose();
            throw new InvalidDataException($"'{path}' is not a PS4 package.");
        }

        try
        {
            if (patch ? !GamePackage.IsPatch(ps4) : addon ? !GamePackage.IsAddon(ps4) : !ps4.IsGameApplication)
            {
                throw new InvalidDataException(patch
                    ? $"'{path}' is not a game patch."
                    : addon
                    ? $"'{path}' is not a DLC package."
                    : GamePackage.NotBaseGameMessage(path, ps4));
            }

            return new Ps4PackageSource(path, ps4, cacheBytes);
        }
        catch
        {
            ps4.Dispose();
            throw;
        }
    }

    // Adds a file below the root, creating its directories.
    private void AddPath(string[] components, long size, FileTag? tag, byte[]? data, bool isDirectory = false)
    {
        var current = RootNode;
        for (var i = 0; i < components.Length; i++)
        {
            var last = i == components.Length - 1;
            current = AddChild(current, components[i], last && !isDirectory, last ? size : 0, last ? tag : null, last ? data : null);
        }
    }

    private void Walk(PfsImage pfs, PfsInode directory, string[] path, HashSet<int> visiting, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new InvalidDataException("PFS directory tree is too deep.");
        }

        foreach (var entry in pfs.ReadDirectory(directory))
        {
            if (entry.Type is (int)PfsDirentType.CurrentDirectory or (int)PfsDirentType.ParentDirectory)
            {
                continue;
            }

            string[] child = [.. path, entry.Name];
            PkgPackage.ResolveSafe(string.Empty, [entry.Name]);
            var inode = pfs.GetInode(entry.Inode);
            if (entry.Type == (int)PfsDirentType.Directory)
            {
                if (!visiting.Add(entry.Inode))
                {
                    throw new InvalidDataException("PFS directory tree has a cycle.");
                }

                // An empty directory still exists.
                AddPath(child, 0, null, null, isDirectory: true);
                Walk(pfs, inode, child, visiting, depth + 1);
                visiting.Remove(entry.Inode);
            }
            else if (entry.Type == (int)PfsDirentType.File)
            {
                if (inode.Size < 0 || inode.Blocks * (long)PfscImage.BlockSize < inode.Size)
                {
                    throw new InvalidDataException("PFS file claims more data than its blocks hold.");
                }

                AddPath(child, inode.Size, new FileTag(inode.Location, inode.Blocks), null);
            }
        }
    }

    protected override int ReadFile(Node file, long offset, Span<byte> destination)
    {
        var tag = (FileTag)file.Tag!;
        var done = 0;
        while (done < destination.Length)
        {
            var position = offset + done;
            var block = GetBlock(tag.Location + position / PfscImage.BlockSize);
            var within = (int)(position % PfscImage.BlockSize);
            var count = Math.Min(destination.Length - done, PfscImage.BlockSize - within);
            block.AsSpan(within, count).CopyTo(destination[done..]);
            done += count;
        }

        return done;
    }

    // A decoded block from the cache or decoded here. Nothing is locked while decoding, so two threads
    // that want the same block may both decode it; the second result is dropped.
    private byte[] GetBlock(long index)
    {
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(index, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Data;
            }
        }

        var data = new byte[PfscImage.BlockSize];
        _readers.Value!.Pfsc.ReadBlock(index, data);
        lock (_cacheGate)
        {
            if (!_cache.ContainsKey(index))
            {
                _cache[index] = _lru.AddFirst((index, data));
                while (_cache.Count > _cacheBlocks && _lru.Last is { } oldest)
                {
                    _lru.RemoveLast();
                    _cache.Remove(oldest.Value.Index);
                }
            }
        }

        return data;
    }

    protected override void DisposeCore()
    {
        foreach (var reader in _readers.Values)
        {
            reader.Dispose();
        }

        _readers.Dispose();
        _indexImage.Dispose();
        _package.Dispose();
    }
}
