// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.FileSystem.Pkg;

namespace SharpEmu.HLE.FileSystem;

// One DLC package found next to a game: where it is, the entitlement label it grants, and whether it
// carries files (a key-only package grants the entitlement and holds nothing to mount).
public sealed record AddonPackage(string Path, string Label, string TitleId, string? Title, bool HasData);

// Finds the DLC .pkg files (PS4 and PS5) of a game without installing them. Only package headers are read.
public static class AddonPackages
{
    // Subfolder levels searched below the game image's folder.
    public const int MaxDepth = 3;

    public const string AddcontDirectoryVariable = "SHARPEMU_ADDCONT_DIR";

    // The DLC packages of `titleId` in the folder of the game image (a .pkg, .zar or .exfat file, or a
    // game folder) and in SHARPEMU_ADDCONT_DIR, one per label, ordered by path. Files the launcher
    // inherited count as found even when their folder cannot be listed.
    public static IReadOnlyList<AddonPackage> Find(string? gameImagePath, string? titleId) =>
        Find(gameImagePath, titleId, Environment.GetEnvironmentVariable(AddcontDirectoryVariable));

    public static IReadOnlyList<AddonPackage> Find(string? gameImagePath, string? titleId, string? addcontDirectory)
    {
        if (string.IsNullOrWhiteSpace(titleId))
        {
            return [];
        }

        var candidates = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in SearchRoots(gameImagePath, addcontDirectory))
        {
            foreach (var path in EnumeratePackages(root))
            {
                candidates.Add(path);
            }
        }

        foreach (var path in InheritedFiles.Paths)
        {
            if (path.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(path);
            }
        }

        var found = new List<AddonPackage>();
        var labels = new HashSet<string>(StringComparer.Ordinal);
        var image = SafeFullPath(gameImagePath);
        foreach (var path in candidates)
        {
            if (string.Equals(path, image, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Read(path, titleId) is { } addon && labels.Add(addon.Label))
            {
                found.Add(addon);
            }
        }

        return found;
    }

    private const int EntitlementLabelLength = 16;

    // Entitlement labels are at most 16 characters of letters, digits, '-' and '_'. The guest chooses the
    // label passed to the mount call, so nothing else may reach a path.
    public static bool IsValidLabel(string? label)
    {
        if (string.IsNullOrEmpty(label) || label.Length > EntitlementLabelLength)
        {
            return false;
        }

        foreach (var character in label)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    // The addcont root the runtime reads: SHARPEMU_ADDCONT_DIR when set, else the addcont folder beside the
    // game folder. A game image runs from a cache folder, so only the variable applies to it.
    public static string? AddcontRoot(string? gamePath, string? addcontDirectory)
    {
        if (!string.IsNullOrWhiteSpace(addcontDirectory))
        {
            return SafeFullPath(addcontDirectory);
        }

        var game = SafeFullPath(gamePath);
        if (game is null || App0SourceFactory.HasImageExtension(game))
        {
            return null;
        }

        var gameFolder = Directory.Exists(game) ? game : System.IO.Path.GetDirectoryName(game);
        return string.IsNullOrEmpty(gameFolder) || System.IO.Path.GetDirectoryName(gameFolder) is not { Length: > 0 } parent
            ? null
            : System.IO.Path.Combine(parent, "addcont");
    }

    // The label folders of an addcont root: every subfolder whose name is a valid entitlement label.
    public static string[] EnumerateAddcontFolders(string root)
    {
        if (!Directory.Exists(root))
        {
            return [];
        }

        try
        {
            return Directory.GetDirectories(root)
                .Where(folder => IsValidLabel(System.IO.Path.GetFileName(folder)))
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static IReadOnlyList<AddonPackage> FindFolders(string? gamePath, string? titleId) =>
        FindFolders(gamePath, titleId, Environment.GetEnvironmentVariable(AddcontDirectoryVariable));

    // The DLC already extracted as folders under the addcont root, one per label, ordered by label. A folder
    // that declares another title id is skipped (the folder may be shared); one without metadata is listed.
    public static IReadOnlyList<AddonPackage> FindFolders(string? gamePath, string? titleId, string? addcontDirectory)
    {
        if (AddcontRoot(gamePath, addcontDirectory) is not { } root)
        {
            return [];
        }

        var found = new List<AddonPackage>();
        foreach (var folder in EnumerateAddcontFolders(root).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var (declaredId, title) = ReadFolderMetadata(folder);
            if (declaredId is not null && !string.IsNullOrWhiteSpace(titleId) &&
                !string.Equals(declaredId, titleId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            found.Add(new AddonPackage(folder, System.IO.Path.GetFileName(folder), declaredId ?? titleId ?? string.Empty, title, FolderHasData(folder)));
        }

        return found;
    }

    private static (string? TitleId, string? Title) ReadFolderMetadata(string folder)
    {
        try
        {
            var json = System.IO.Path.Combine(folder, "sce_sys", "param.json");
            if (File.Exists(json))
            {
                var (id, title, _, _) = Ps5Package.ReadParamJson(File.ReadAllBytes(json));
                return (id, title);
            }

            var sfo = System.IO.Path.Combine(folder, "sce_sys", "param.sfo");
            if (File.Exists(sfo))
            {
                var bytes = File.ReadAllBytes(sfo);
                return (PkgParamSfo.ReadString(bytes, "TITLE_ID"), PkgParamSfo.ReadString(bytes, "TITLE"));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return (null, null);
    }

    private static bool FolderHasData(string folder)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folder)
                .Any(entry => !string.Equals(System.IO.Path.GetFileName(entry), "sce_sys", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The folders searched: the game image's folder (the game folder itself for a directory), the folder
    // around a game folder (an update or DLC put next to it), and the add-on folder, when set.
    internal static IEnumerable<string> SearchRoots(string? gameImagePath, string? addcontDirectory)
    {
        var image = SafeFullPath(gameImagePath);
        if (image is not null)
        {
            var root = Directory.Exists(image) ? image : System.IO.Path.GetDirectoryName(image);
            if (!string.IsNullOrEmpty(root))
            {
                yield return root;
                // A game folder (not an image file) also looks beside itself, but never across a whole drive.
                if (!App0SourceFactory.HasImageExtension(image) &&
                    System.IO.Path.GetDirectoryName(root) is { Length: > 0 } parent &&
                    System.IO.Path.GetPathRoot(parent) != parent)
                {
                    yield return parent;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(addcontDirectory) && SafeFullPath(addcontDirectory) is { } addcont)
        {
            yield return addcont;
        }
    }

    // The .pkg files in a folder and up to MaxDepth subfolder levels below it. Unreadable folders and
    // links are skipped; the listing reads names only.
    internal static IEnumerable<string> EnumeratePackages(string root)
    {
        if (!Directory.Exists(root))
        {
            return [];
        }

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = MaxDepth,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
            };
            return Directory.EnumerateFiles(root, "*.pkg", options)
                .Where(path => path.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // The folders in a folder and up to MaxDepth subfolder levels below it, for patches that are folders.
    internal static IEnumerable<string> EnumerateFolders(string root)
    {
        if (!Directory.Exists(root))
        {
            return [];
        }

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = MaxDepth - 1,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
            };
            return Directory.EnumerateDirectories(root, "*", options).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // The add-on package at `path` when it is DLC of `titleId`; null for anything else or an unreadable file.
    internal static AddonPackage? Read(string path, string titleId)
    {
        try
        {
            if (!GamePackage.IsPackagePath(path))
            {
                return null;
            }

            using var package = GamePackage.OpenInfo(path);
            if (!GamePackage.IsAddon(package) ||
                !string.Equals(package.TitleId, titleId, StringComparison.OrdinalIgnoreCase) ||
                package.EntitlementLabel is not { } label)
            {
                return null;
            }

            return new AddonPackage(path, label, package.TitleId, package.Title, HasData(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    // True when the package holds anything outside sce_sys.
    internal static bool HasData(string path)
    {
        try
        {
            using var source = App0SourceFactory.OpenAddon(path);
            foreach (var entry in source.GetEntries(source.LookUp(string.Empty)))
            {
                if (!entry.IsDirectory || !string.Equals(entry.Name, "sce_sys", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? SafeFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
