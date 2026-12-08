// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.FileSystem.Pkg;

namespace SharpEmu.HLE.FileSystem;

// A game patch found for a base game: a PS4 patch package (.pkg, category gp), a PS5 package of the same
// title with a higher content version, or a patch folder holding either kind of sce_sys.
// Stamp changes whenever the patch's files change, for caches that hold files taken from the patched game.
public sealed record AppliedPatch(string Path, bool IsFolder, string TitleId, string Version, string BaseVersion)
{
    public string Stamp
    {
        get
        {
            if (IsFolder)
            {
                var param = System.IO.Path.Combine(Path, "sce_sys", "param.json");
                if (!File.Exists(param))
                {
                    param = System.IO.Path.Combine(Path, "sce_sys", "param.sfo");
                }

                return $"{Path}|{Version}|{File.GetLastWriteTimeUtc(param).Ticks}";
            }

            var (length, written) = InheritedFiles.GetStamp(Path);
            return $"{Path}|{Version}|{length}|{written.Ticks}";
        }
    }
}

// Finds the patch of a game without installing it and opens it for overlaying on the base game. A PS4 patch
// is told by its category; a PS5 patch is an ordinary game package (or folder) of the same title with a higher
// content version, and is applied as a whole-file overlay. The base game is a package, an image or a folder
// (given as its eboot.bin or as the folder).
public static class GamePatches
{
    public const string PatchDirectoryVariable = "SHARPEMU_PATCH_DIR";
    private const int MaxSfoBytes = 1 << 20;
    private const string NoVersion = "00.00";

    // The title id and version of a base game (a PS4 or PS5 package, an image, or a game folder), or null
    // for anything else (a PS4 patch, DLC, or a game without a param.sfo or param.json).
    internal static (string TitleId, string Version)? ReadBaseInfo(string imagePath)
    {
        try
        {
            if (imagePath.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
            {
                if (!GamePackage.IsPackagePath(imagePath))
                {
                    return null;
                }

                using var package = GamePackage.OpenInfo(imagePath);
                return package switch
                {
                    PkgPackage { IsGameApplication: true } ps4 when ps4.ReadParamSfo() is { } sfo =>
                        (ps4.TitleId, PkgParamSfo.ReadString(sfo, "APP_VER") ?? NoVersion),
                    Ps5Package { IsGameApplication: true } ps5 when !string.IsNullOrWhiteSpace(ps5.TitleId) =>
                        (ps5.TitleId, ps5.ContentVersion ?? NoVersion),
                    _ => null,
                };
            }

            if (App0SourceFactory.IsMountableImage(imagePath))
            {
                using var source = App0SourceFactory.Open(imagePath);
                return ReadInfo(name => ReadSmall(source, "sce_sys/" + name));
            }

            if (GameFolder(imagePath) is { } folder)
            {
                return ReadInfo(name => ReadSmall(Path.Combine(folder, "sce_sys", name)));
            }

            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    // The title id and version from the sce_sys files a game holds: param.json (PS5) first, else param.sfo.
    private static (string TitleId, string Version)? ReadInfo(Func<string, byte[]?> readSceSys)
    {
        if (readSceSys("param.json") is { } json)
        {
            var (titleId, version, isGame) = Ps5Package.ReadParamIdentity(json);
            return isGame && !string.IsNullOrWhiteSpace(titleId) ? (titleId, version ?? NoVersion) : null;
        }

        if (readSceSys("param.sfo") is { } sfo && PkgParamSfo.ReadString(sfo, "TITLE_ID") is { Length: > 0 } sfoTitleId)
        {
            return (sfoTitleId, PkgParamSfo.ReadString(sfo, "APP_VER") ?? NoVersion);
        }

        return null;
    }

    private static byte[]? ReadSmall(IApp0Source source, string path)
    {
        var node = source.LookUp(path);
        if (!source.IsFile(node) || source.GetFileSize(node) is 0 or > MaxSfoBytes)
        {
            return null;
        }

        var data = new byte[source.GetFileSize(node)];
        return source.Read(node, 0, data) == data.Length ? data : null;
    }

    private static byte[]? ReadSmall(string path) =>
        File.Exists(path) && new FileInfo(path).Length is > 0 and <= MaxSfoBytes ? File.ReadAllBytes(path) : null;

    // The game folder of a launch path that is not an image: the folder itself, or the one holding its
    // eboot.bin. Null when the path does not exist.
    internal static string? GameFolder(string path)
    {
        if (Directory.Exists(path))
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }

        return File.Exists(path) && Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } folder ? folder : null;
    }

    // The patch with the highest version that is higher than the base's, from the folder of the game
    // (and the folder around a game folder) and from `patchDirectory`; null when there is none.
    public static AppliedPatch? Find(string? gameImagePath, string? patchDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameImagePath) || ReadBaseInfo(Path.GetFullPath(gameImagePath)) is not var (titleId, baseVersion))
        {
            return null;
        }

        return Find(gameImagePath, titleId, baseVersion, patchDirectory);
    }

    public static AppliedPatch? Find(string gameImagePath, string titleId, string baseVersion, string? patchDirectory)
    {
        var image = Path.GetFullPath(gameImagePath);
        var baseFolder = App0SourceFactory.HasImageExtension(image) ? null : GameFolder(image);
        AppliedPatch? best = null;
        foreach (var candidate in Candidates(image, patchDirectory))
        {
            // The base game is never its own patch.
            if (string.Equals(Path.TrimEndingDirectorySeparator(candidate), baseFolder, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ReadPatch(candidate, titleId, baseVersion) is { } patch &&
                (best is null || Compare(patch.Version, best.Version) > 0))
            {
                best = patch;
            }
        }

        return best;
    }

    // Opens the patch's files as an overlay source.
    public static IApp0Source OpenSource(AppliedPatch patch)
    {
        if (patch.IsFolder)
        {
            return new FolderApp0Source(patch.Path);
        }

        if (Ps4PackageSource.IsPackagePath(patch.Path))
        {
            return Ps4PackageSource.OpenPatch(patch.Path);
        }

        return Ps5PackageSource.IsPackagePath(patch.Path)
            ? Ps5PackageSource.Open(patch.Path)
            : throw new InvalidDataException($"'{patch.Path}' is not a game patch package.");
    }

    // The game to start when `path` is a patch package: the same title id's base game package in the folders
    // searched for patches. A PS4 patch without one throws InvalidDataException with a message; a PS5 package
    // may be a complete game, so it starts itself when no package of the title has a lower version. `path`
    // itself when it is not a patch.
    public static string ResolveLaunchPath(string path)
    {
        if (!path.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) || !GamePackage.IsPackagePath(path))
        {
            return path;
        }

        string titleId;
        string? ps5Version = null;
        try
        {
            using var package = GamePackage.OpenInfo(path);
            if (package is Ps5Package { IsGameApplication: true } ps5)
            {
                titleId = ps5.TitleId;
                ps5Version = ps5.ContentVersion ?? NoVersion;
            }
            else if (package is PkgPackage ps4 && GamePackage.IsPatch(ps4))
            {
                titleId = ps4.TitleId;
            }
            else
            {
                return path;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return path;
        }

        var full = Path.GetFullPath(path);
        string? lowest = null;
        string? lowestVersion = null;
        foreach (var candidate in Candidates(full, Environment.GetEnvironmentVariable(PatchDirectoryVariable)))
        {
            if (!candidate.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate, full, StringComparison.OrdinalIgnoreCase) ||
                ReadBaseInfo(candidate) is not var (baseTitleId, baseVersion) ||
                !string.Equals(baseTitleId, titleId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ps5Version is null)
            {
                return candidate;
            }

            // The base of a PS5 package is the same title's PS5 package with the lowest version below its own.
            if (Ps5PackageSource.IsPackagePath(candidate) && Compare(baseVersion, ps5Version) < 0 &&
                (lowestVersion is null || Compare(baseVersion, lowestVersion) < 0))
            {
                lowest = candidate;
                lowestVersion = baseVersion;
            }
        }

        return ps5Version is not null
            ? lowest ?? path
            : throw new InvalidDataException($"'{path}' is a game patch: put it next to its base game and start the game.");
    }

    // Packages (including inherited files) and folders that may be a patch.
    internal static IEnumerable<string> Candidates(string imagePath, string? patchDirectory)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in AddonPackages.SearchRoots(imagePath, patchDirectory))
        {
            // A search root may itself be a patch folder.
            if (seen.Add(root) && !string.Equals(root, imagePath, StringComparison.OrdinalIgnoreCase))
            {
                yield return root;
            }

            foreach (var path in AddonPackages.EnumeratePackages(root))
            {
                if (seen.Add(path))
                {
                    yield return path;
                }
            }

            foreach (var folder in AddonPackages.EnumerateFolders(root))
            {
                if (seen.Add(folder))
                {
                    yield return folder;
                }
            }
        }

        foreach (var path in InheritedFiles.Paths)
        {
            if (path.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) && seen.Add(path))
            {
                yield return path;
            }
        }
    }

    // The patch at a package path or folder when it is a patch of `titleId` with a version above the base's:
    // a PS4 patch (category gp) or a PS5 game package or folder.
    internal static AppliedPatch? ReadPatch(string candidate, string titleId, string baseVersion)
    {
        try
        {
            string? patchTitle;
            string? version;
            var isFolder = Directory.Exists(candidate);
            if (isFolder)
            {
                if (ReadSmall(Path.Combine(candidate, "sce_sys", "param.json")) is { } json)
                {
                    var (jsonTitle, jsonVersion, isGame) = Ps5Package.ReadParamIdentity(json);
                    if (!isGame)
                    {
                        return null;
                    }

                    patchTitle = jsonTitle;
                    version = jsonVersion;
                }
                else
                {
                    var sfoPath = Path.Combine(candidate, "sce_sys", "param.sfo");
                    if (!File.Exists(sfoPath) || new FileInfo(sfoPath).Length > MaxSfoBytes)
                    {
                        return null;
                    }

                    var sfo = File.ReadAllBytes(sfoPath);
                    if (!string.Equals(PkgParamSfo.ReadString(sfo, "CATEGORY"), "gp", StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }

                    patchTitle = PkgParamSfo.ReadString(sfo, "TITLE_ID");
                    version = PkgParamSfo.ReadString(sfo, "APP_VER");
                }
            }
            else
            {
                if (!GamePackage.IsPackagePath(candidate))
                {
                    return null;
                }

                using var package = GamePackage.OpenInfo(candidate);
                if (package is PkgPackage ps4 && GamePackage.IsPatch(ps4))
                {
                    patchTitle = ps4.TitleId;
                    version = ps4.ReadParamSfo() is { } sfo ? PkgParamSfo.ReadString(sfo, "APP_VER") : null;
                }
                else if (package is Ps5Package { IsGameApplication: true } ps5)
                {
                    patchTitle = ps5.TitleId;
                    version = ps5.ContentVersion;
                }
                else
                {
                    return null;
                }
            }

            if (version is null || !string.Equals(patchTitle, titleId, StringComparison.OrdinalIgnoreCase) ||
                Compare(version, baseVersion) <= 0)
            {
                return null;
            }

            return new AppliedPatch(Path.GetFullPath(candidate), isFolder, titleId, version, baseVersion);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    // Compares versions such as "01.08" or "01.008.000": numerically when both parse (a missing part counts
    // as zero), else as text.
    internal static int Compare(string left, string right) =>
        Version.TryParse(left, out var a) && Version.TryParse(right, out var b)
            ? Normalize(a).CompareTo(Normalize(b))
            : string.CompareOrdinal(left, right);

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));
}
