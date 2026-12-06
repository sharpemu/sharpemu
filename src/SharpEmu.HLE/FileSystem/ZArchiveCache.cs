// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.FileSystem;

// Each .zar gets one host folder under user/zar-cache, named after the archive. /app0 is mounted
// there while the game runs and the library reads the game's metadata from it. A stamp of the
// archive's path, size and write time tells whether the files in it came from this archive; when
// it differs, the folder starts over.
public static class ZArchiveCache
{
    private const string StampName = ".sharpemu-archive";
    private const string MetadataMarkerName = ".sharpemu-metadata";
    private const int CacheFormat = 2;

    // The files the library shows for a game: its parameters, icon and key art.
    private static readonly string[] MetadataFiles =
    [
        "sce_sys/param.json",
        "sce_sys/param.sfo",
        "sce_sys/icon0.png",
        "sce_sys/pic0.png",
        "sce_sys/pic1.png",
        "sce_sys/snd0.at9",
        "sce_sys/trophy2/trophy00.ucp",
        "sce_sys/trophy/trophy00.trp",
        "sce_sys/npbind.dat",
    ];

    // Fallback for portable layouts; system installs pass the user data root
    // explicitly (SharpEmu.HLE cannot see SharpEmu.Libs).
    private static string DefaultCacheParent => Path.Combine(AppContext.BaseDirectory, "user", "zar-cache");

    // The cache folder an archive, package or disk image uses, without creating or checking it. All but
    // an archive get a suffix so they never share a folder with an archive of the same name.
    public static string GetCacheRoot(string archivePath, string? cacheParent = null) =>
        Path.Combine(cacheParent ?? DefaultCacheParent, CacheName(archivePath) + CacheSuffix(archivePath));

    // An image is named after its file; a folder game, given as its eboot.bin, after its folder.
    private static string CacheName(string path) =>
        !App0SourceFactory.HasImageExtension(path) &&
        Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(path))) is { Length: > 0 } folder
            ? folder
            : Path.GetFileNameWithoutExtension(path);

    private static string CacheSuffix(string path) =>
        path.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) ? "-pkg" :
        path.EndsWith(".exfat", StringComparison.OrdinalIgnoreCase) ? "-exfat" :
        string.Empty;

    // A .zar archive, a .pkg (PS4 or PS5) or an .exfat image: all run mounted, without being
    // extracted.
    public static bool IsMountablePath(string? path) => App0SourceFactory.IsMountableImage(path);

    public static string Prepare(string archivePath) => Prepare(archivePath, DefaultCacheParent);

    // The cache folder of a game run with a patch laid over it: a different patch (or none) starts it over.
    public static string Prepare(string archivePath, AppliedPatch? patch) =>
        Prepare(archivePath, DefaultCacheParent, patch?.Stamp);

    // The cache folder of a DLC package mounted as add-on content; it never shares a folder with a game.
    public static string PrepareAddon(string packagePath) =>
        Prepare(packagePath, Path.Combine(DefaultCacheParent, "addons"));

    public static string Prepare(string archivePath, string cacheParent) => Prepare(archivePath, cacheParent, null);

    internal static string Prepare(string archivePath, string cacheParent, string? patchStamp)
    {
        archivePath = Path.GetFullPath(archivePath);
        var (length, lastWriteTimeUtc) = InheritedFiles.GetStamp(archivePath);
        var cacheRoot = GetCacheRoot(archivePath, cacheParent);
        var stampPath = Path.Combine(cacheRoot, StampName);
        var stamp = $"{archivePath}|{length}|{lastWriteTimeUtc.Ticks}|format|{CacheFormat}" + (patchStamp is null ? string.Empty : "|patch|" + patchStamp);
        if (!File.Exists(stampPath) || File.ReadAllText(stampPath) != stamp)
        {
            if (Directory.Exists(cacheRoot))
            {
                Directory.Delete(cacheRoot, recursive: true);
            }

            Directory.CreateDirectory(cacheRoot);
            File.WriteAllText(stampPath, stamp);
        }

        return cacheRoot;
    }

    // Extracts an archive's sce_sys metadata into its cache folder and returns the folder, or null
    // when the file is not a readable archive. The folder stands in for the game folder.
    public static string? ExtractMetadata(string archivePath, string? cacheParent = null)
    {
        if (!ZArchive.IsArchivePath(archivePath))
        {
            return ExtractImageMetadata(archivePath, cacheParent);
        }

        using var archive = ZArchive.Open(archivePath);
        if (archive is null)
        {
            return null;
        }

        var cacheRoot = cacheParent is null ? Prepare(archivePath) : Prepare(archivePath, cacheParent);
        foreach (var relative in MetadataFiles)
        {
            var node = archive.LookUp(relative);
            if (!archive.IsFile(node))
            {
                continue;
            }

            var hostPath = Path.Combine(cacheRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            using var source = new ZArchiveFileStream(archive, node, hostPath);
            App0Archive.WriteFile(source, hostPath);
        }

        return cacheRoot;
    }

    // The same files for a package or disk image. Opening one decodes its metadata, so a marker in the
    // folder (cleared with it when the file changes) skips the open on later library scans.
    private static string? ExtractImageMetadata(string packagePath, string? cacheParent)
    {
        if (!App0SourceFactory.IsMountableImage(packagePath))
        {
            return null;
        }

        var cacheRoot = cacheParent is null ? Prepare(packagePath) : Prepare(packagePath, cacheParent);
        var marker = Path.Combine(cacheRoot, MetadataMarkerName);
        if (File.Exists(marker))
        {
            return cacheRoot;
        }

        using var source = App0SourceFactory.Open(packagePath);
        foreach (var relative in MetadataFiles)
        {
            var node = source.LookUp(relative);
            if (!source.IsFile(node))
            {
                continue;
            }

            var hostPath = Path.Combine(cacheRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            using var stream = new ZArchiveFileStream(source, node, hostPath);
            App0Archive.WriteFile(stream, hostPath);
        }

        File.WriteAllText(marker, string.Empty);
        return cacheRoot;
    }
}
