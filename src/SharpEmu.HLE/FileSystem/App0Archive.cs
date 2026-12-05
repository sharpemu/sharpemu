// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.IO.Enumeration;

namespace SharpEmu.HLE.FileSystem;

// A game run from a .zar mounts /app0 at a small host directory that holds the files host code reads
// by path (the executable, its modules, sce_sys); every other /app0 path is served from the archive.
// A host path under that directory that is not on disk resolves here: stat, listing and read-only
// streams come from the archive, and a host consumer that needs a real file can extract just it.
public static class App0Archive
{
    private static readonly object Gate = new();
    private static IApp0Source? _archive;
    private static string? _root;
    // Add-on (DLC) packages mounted beside the main one, each at its own host root.
    private static IReadOnlyList<(string Root, IApp0Source Archive)> _addons = [];

    public static bool IsMounted => Volatile.Read(ref _archive) is not null;

    public static string? Root => Volatile.Read(ref _root);

    public static void Mount(IApp0Source archive, string root)
    {
        lock (Gate)
        {
            _archive?.Dispose();
            _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            Volatile.Write(ref _archive, archive);
        }
    }

    public static void Unmount()
    {
        lock (Gate)
        {
            _archive?.Dispose();
            Volatile.Write(ref _archive, null);
            _root = null;
            foreach (var (_, addon) in _addons)
            {
                addon.Dispose();
            }

            Volatile.Write(ref _addons, []);
        }
    }

    // Mounts one more archive at its own host root, for an add-on package. A mount already at that root is
    // replaced. The main mount stays the default for everything that does not name a host path.
    public static void MountAddon(IApp0Source archive, string root)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        lock (Gate)
        {
            var kept = new List<(string Root, IApp0Source Archive)>();
            foreach (var addon in _addons)
            {
                if (string.Equals(addon.Root, fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    addon.Archive.Dispose();
                }
                else
                {
                    kept.Add(addon);
                }
            }

            kept.Add((fullRoot, archive));
            Volatile.Write(ref _addons, kept);
        }
    }

    // True when a host path is a mount root or lies below one (the main mount or an add-on mount).
    public static bool IsUnderMount(string hostPath)
    {
        if (string.IsNullOrEmpty(hostPath))
        {
            return false;
        }

        if (Volatile.Read(ref _root) is { } root && IsUnder(root, hostPath))
        {
            return true;
        }

        foreach (var (addonRoot, _) in Volatile.Read(ref _addons))
        {
            if (IsUnder(addonRoot, hostPath))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnder(string root, string path) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == root.Length || Path.EndsInDirectorySeparator(root) || path[root.Length] is '\\' or '/');

    public static bool IsAddonMounted(string root)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return Volatile.Read(ref _addons).Any(addon => string.Equals(addon.Root, fullRoot, StringComparison.OrdinalIgnoreCase));
    }

    // The archive and the node a host path names, when it lies under the mount and the archive has it.
    public static bool TryResolve(string hostPath, out IApp0Source archive, out int node)
    {
        node = ZArchive.InvalidNode;
        archive = null!;
        if (Volatile.Read(ref _archive) is { } main && Volatile.Read(ref _root) is { } mainRoot &&
            TryResolveIn(main, mainRoot, hostPath, out node))
        {
            archive = main;
            return true;
        }

        foreach (var (root, addon) in Volatile.Read(ref _addons))
        {
            if (TryResolveIn(addon, root, hostPath, out node))
            {
                archive = addon;
                return true;
            }
        }

        archive = Volatile.Read(ref _archive)!;
        return false;
    }

    private static bool TryResolveIn(IApp0Source archive, string root, string hostPath, out int node)
    {
        node = ZArchive.InvalidNode;
        if (string.IsNullOrEmpty(hostPath))
        {
            return false;
        }

        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostPath));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        string relative;
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            relative = string.Empty;
        }
        else if (full.Length > root.Length && full.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            full[root.Length] is '\\' or '/')
        {
            relative = full[(root.Length + 1)..];
        }
        else
        {
            return false;
        }

        node = archive.LookUp(relative);
        return node != ZArchive.InvalidNode;
    }

    public static bool TryGetFile(string hostPath, out ulong size)
    {
        size = 0;
        if (!TryResolve(hostPath, out var archive, out var node) || !archive.IsFile(node))
        {
            return false;
        }

        size = archive.GetFileSize(node);
        return true;
    }

    public static bool IsDirectory(string hostPath) =>
        TryResolve(hostPath, out var archive, out var node) && archive.IsDirectory(node);

    public static bool Exists(string hostPath) => TryResolve(hostPath, out _, out _);

    // The names in the archive directory a host path names; empty when there is none.
    public static IReadOnlyList<ZArchive.Entry> List(string hostPath) =>
        TryResolve(hostPath, out var archive, out var node) ? archive.GetEntries(node) : [];

    // A read-only, seekable stream over the archive file a host path names.
    public static ZArchiveFileStream? OpenRead(string hostPath) =>
        TryResolve(hostPath, out var archive, out var node) && archive.IsFile(node)
            ? new ZArchiveFileStream(archive, node, hostPath)
            : null;

    // Opens a host path for reading: from the archive when it is under the mount and not on disk,
    // otherwise as a host file.
    public static Stream OpenReadOrFile(string hostPath, FileShare share = FileShare.Read)
    {
        hostPath = GameFileOverlay.ResolveFile(hostPath);
        return !File.Exists(hostPath) && OpenRead(hostPath) is { } archived
            ? archived
            : new FileStream(hostPath, FileMode.Open, FileAccess.Read, share);
    }

    // Writes the archive file a host path names to that path, for host code that opens files itself.
    // True when the file is on disk afterwards.
    public static bool Extract(string hostPath)
    {
        if (File.Exists(hostPath))
        {
            return true;
        }

        if (OpenRead(hostPath) is not { } source)
        {
            return false;
        }

        using (source)
        {
            lock (Gate)
            {
                WriteFile(source, hostPath);
            }
        }

        return true;
    }

    // Copies an archive file to a host path through a temporary name, so a partial copy is never seen.
    internal static void WriteFile(Stream source, string hostPath)
    {
        if (File.Exists(hostPath))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(hostPath))!);
        var temporary = hostPath + ".partial";
        using (var target = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            source.CopyTo(target, ZArchive.BlockSize);
        }

        File.Move(temporary, hostPath, overwrite: true);
    }

    // Every file in the mounted archive, as paths relative to the mount with '/' separators.
    public static List<string> ListAllFiles()
    {
        var files = new List<string>();
        if (Volatile.Read(ref _archive) is { } archive)
        {
            AddFiles(archive, archive.LookUp(string.Empty), string.Empty, files);
        }

        return files;
    }

    private static void AddFiles(IApp0Source archive, int directory, string prefix, List<string> files)
    {
        foreach (var entry in archive.GetEntries(directory))
        {
            var path = prefix + entry.Name;
            if (entry.IsDirectory)
            {
                AddFiles(archive, archive.LookUp(path), path + "/", files);
            }
            else
            {
                files.Add(path);
            }
        }
    }

    // Files under a host directory and all its subdirectories whose names match a pattern: those on
    // disk and, when the directory is under the mount, those in the archive.
    public static IEnumerable<string> EnumerateFilesRecursive(string hostDirectory, string pattern)
    {
        var found = Directory.Exists(hostDirectory)
            ? Directory.EnumerateFiles(hostDirectory, pattern, SearchOption.AllDirectories).ToList()
            : [];
        found.AddRange(GameFileOverlay.EnumerateFiles(hostDirectory, pattern, SearchOption.AllDirectories));
        found = found.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
        var root = Root;
        if (root is null || !TryResolve(hostDirectory, out var archive, out var node) || !archive.IsDirectory(node))
        {
            return found;
        }

        var seen = new HashSet<string>(found, StringComparer.OrdinalIgnoreCase);
        var start = Path.GetRelativePath(root, Path.GetFullPath(hostDirectory));
        var prefix = start == "." ? string.Empty : start.Replace('\\', '/') + "/";
        var archived = new List<string>();
        AddFiles(archive, node, prefix, archived);
        foreach (var relative in archived)
        {
            var hostPath = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(hostPath)) && seen.Add(hostPath))
            {
                found.Add(hostPath);
            }
        }

        return found;
    }

    // Extracts every file under the archive directory into the mount, for the files host code reads by path.
    public static void ExtractDirectory(string relative)
    {
        var root = Root ?? throw new InvalidOperationException("No archive is mounted.");
        var directory = Path.Combine(root, relative);
        foreach (var entry in List(directory))
        {
            var path = Path.Combine(relative, entry.Name);
            if (entry.IsDirectory)
            {
                ExtractDirectory(path);
            }
            else
            {
                Extract(Path.Combine(root, path));
            }
        }
    }
}

// One archive file as a read-only, seekable stream; reads at any position go through the archive's
// block cache. Name is the host path it was opened as.
public sealed class ZArchiveFileStream : Stream
{
    private readonly IApp0Source _archive;
    private readonly int _node;
    private readonly long _length;
    private long _position;

    public ZArchiveFileStream(IApp0Source archive, int node, string name)
    {
        _archive = archive;
        _node = node;
        _length = (long)archive.GetFileSize(node);
        Name = name;
    }

    public string Name { get; }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    // Reads at an offset without moving the position, like a positional read on a file handle.
    public int ReadAt(Span<byte> buffer, long offset) =>
        offset < 0 ? throw new ArgumentOutOfRangeException(nameof(offset)) : _archive.Read(_node, (ulong)offset, buffer);

    public override int Read(Span<byte> buffer)
    {
        var read = ReadAt(buffer, _position);
        _position += read;
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        Position = target;
        return target;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException("An archive file is read-only.");

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("An archive file is read-only.");
}
