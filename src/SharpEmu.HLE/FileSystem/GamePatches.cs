// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.FileSystem.Pkg;

namespace SharpEmu.HLE.FileSystem;

// A game patch found for a base game: a PS4 patch package (.pkg, category gp) or a patch folder.
// Stamp changes whenever the patch's files change, for caches that hold files taken from the patched game.
public sealed record AppliedPatch(string Path, bool IsFolder, string TitleId, string Version, string BaseVersion)
{
    public string Stamp
    {
        get
        {
            if (IsFolder)
            {
                var sfo = System.IO.Path.Combine(Path, "sce_sys", "param.sfo");
                return $"{Path}|{Version}|{File.GetLastWriteTimeUtc(sfo).Ticks}";
            }

            var (length, written) = InheritedFiles.GetStamp(Path);
            return $"{Path}|{Version}|{length}|{written.Ticks}";
        }
    }
}

// Finds the patch of a game without installing it and opens it for overlaying on the base game.
// Only PS4 patches are supported: a PS5 package carries no marker that tells a patch from a game.
public static class GamePatches
{
    public const string PatchDirectoryVariable = "SHARPEMU_PATCH_DIR";
    private const int MaxSfoBytes = 1 << 20;

    // The title id and version of a PS4 base game image, or null for anything else (a PS5 package, a
    // patch, DLC, or an image without a param.sfo).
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
                return package is PkgPackage { IsGameApplication: true } ps4 && ps4.ReadParamSfo() is { } sfo
                    ? (ps4.TitleId, PkgParamSfo.ReadString(sfo, "APP_VER") ?? "00.00")
                    : null;
            }

            if (!App0SourceFactory.IsMountableImage(imagePath))
            {
                return null;
            }

            using var source = App0SourceFactory.Open(imagePath);
            var node = source.LookUp("sce_sys/param.sfo");
            if (!source.IsFile(node) || source.GetFileSize(node) is 0 or > MaxSfoBytes)
            {
                return null;
            }

            var data = new byte[source.GetFileSize(node)];
            if (source.Read(node, 0, data) != data.Length ||
                PkgParamSfo.ReadString(data, "TITLE_ID") is not { Length: > 0 } titleId)
            {
                return null;
            }

            return (titleId, PkgParamSfo.ReadString(data, "APP_VER") ?? "00.00");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    // The patch with the highest version that is higher than the base's, from the folder of the game image
    // and from `patchDirectory`; null when there is none.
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
        AppliedPatch? best = null;
        foreach (var candidate in Candidates(image, patchDirectory))
        {
            if (ReadPatch(candidate, titleId, baseVersion) is { } patch &&
                (best is null || Compare(patch.Version, best.Version) > 0))
            {
                best = patch;
            }
        }

        return best;
    }

    // Opens the patch's files as an overlay source.
    public static IApp0Source OpenSource(AppliedPatch patch) =>
        patch.IsFolder ? new FolderApp0Source(patch.Path) : Ps4PackageSource.OpenPatch(patch.Path);

    // The base game to start when `path` is a PS4 patch package: the same title id's game package in the
    // folders searched for patches. `path` itself when it is not a patch. Throws InvalidDataException with
    // a message when the patch has no base game beside it.
    public static string ResolveLaunchPath(string path)
    {
        if (!path.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) || !GamePackage.IsPackagePath(path))
        {
            return path;
        }

        string titleId;
        try
        {
            using var package = GamePackage.OpenInfo(path);
            if (package is not PkgPackage ps4 || !GamePackage.IsPatch(ps4))
            {
                return path;
            }

            titleId = ps4.TitleId;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return path;
        }

        var full = Path.GetFullPath(path);
        foreach (var candidate in Candidates(full, Environment.GetEnvironmentVariable(PatchDirectoryVariable)))
        {
            if (!candidate.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate, full, StringComparison.OrdinalIgnoreCase) ||
                ReadBaseInfo(candidate) is not var (baseTitleId, _) ||
                !string.Equals(baseTitleId, titleId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return candidate;
        }

        throw new InvalidDataException($"'{path}' is a game patch: put it next to its base game and start the game.");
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

    // The patch at a package path or folder when it is a PS4 patch of `titleId` with a version above the base's.
    internal static AppliedPatch? ReadPatch(string candidate, string titleId, string baseVersion)
    {
        try
        {
            string? patchTitle;
            string? version;
            var isFolder = Directory.Exists(candidate);
            if (isFolder)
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
            else
            {
                if (!GamePackage.IsPackagePath(candidate))
                {
                    return null;
                }

                using var package = GamePackage.OpenInfo(candidate);
                if (package is not PkgPackage ps4 || !GamePackage.IsPatch(ps4))
                {
                    return null;
                }

                patchTitle = ps4.TitleId;
                version = ps4.ReadParamSfo() is { } sfo ? PkgParamSfo.ReadString(sfo, "APP_VER") : null;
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

    // Compares versions such as "01.08": numerically when both parse, else as text.
    internal static int Compare(string left, string right) =>
        Version.TryParse(left, out var a) && Version.TryParse(right, out var b)
            ? a.CompareTo(b)
            : string.CompareOrdinal(left, right);
}
