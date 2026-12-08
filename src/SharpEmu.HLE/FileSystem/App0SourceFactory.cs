// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.FileSystem.Images;
using SharpEmu.HLE.FileSystem.Pkg;

namespace SharpEmu.HLE.FileSystem;

// The one place that knows which single-file game images run in place, and how to open each:
//   .zar     a ZArchive
//   .pkg     a fake package: "\x7FFIH" is PS5 (Ps5PackageSource), "\x7FCNT" is PS4 (Ps4PackageSource)
//   .exfat   a raw exFAT volume holding the game folder (at its root, or in its one top-level folder)
// Everything that decides "can this be mounted" (runtime, library, launcher) asks here.
public static class App0SourceFactory
{
    public static readonly IReadOnlyList<string> Extensions = [".zar", ".pkg", ".exfat"];

    // Extensions of images that are not archives or packages: disk images of a game folder.
    public static readonly IReadOnlyList<string> DiskImageExtensions = [".exfat"];

    // True when the file name says it is a mountable image. Looks at the name only.
    public static bool HasImageExtension(string? path) =>
        path is not null && Extensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    public static bool IsDiskImage(string? path) =>
        path is not null && DiskImageExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    // An existing file that can be mounted: a .zar, a .pkg with a PS4 or PS5 magic (patches and DLC
    // are rejected when it is opened as a game), or an .exfat. The launcher's inherited files count
    // as existing.
    public static bool IsMountableImage(string? path)
    {
        if (!HasImageExtension(path) || !InheritedFiles.Exists(path))
        {
            return false;
        }

        return path!.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) ? GamePackage.IsPackagePath(path) : true;
    }

    // Opens the game image with its patch laid over it, when a PS4 patch of a higher version is found in the
    // image's folder or SHARPEMU_PATCH_DIR. `patch` is the one applied, else null. A patch that cannot be
    // opened is skipped with a warning.
    public static IApp0Source OpenPatched(string path, out AppliedPatch? patch)
    {
        var baseSource = Open(path);
        patch = null;
        try
        {
            if (GamePatches.Find(path, Environment.GetEnvironmentVariable(GamePatches.PatchDirectoryVariable)) is { } found)
            {
                var overlay = new PatchedApp0Source(baseSource, GamePatches.OpenSource(found));
                patch = found;
                return overlay;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine($"[PATCH][WARN] Patch ignored: {exception.Message}");
        }

        return baseSource;
    }

    // Opens a game folder (given as its eboot.bin or the folder) with its patch laid over it, when a patch of a
    // higher version is found beside the game or in SHARPEMU_PATCH_DIR. Null, with `patch` null, when there is
    // none or it cannot be opened (a warning is logged): the folder then runs as it is.
    public static IApp0Source? OpenPatchedFolder(string path, out AppliedPatch? patch)
    {
        patch = null;
        try
        {
            if (GamePatches.GameFolder(path) is not { } folder ||
                GamePatches.Find(path, Environment.GetEnvironmentVariable(GamePatches.PatchDirectoryVariable)) is not { } found)
            {
                return null;
            }

            var overlay = new PatchedApp0Source(new FolderApp0Source(folder), GamePatches.OpenSource(found));
            patch = found;
            return overlay;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine($"[PATCH][WARN] Patch ignored: {exception.Message}");
            return null;
        }
    }

    // Opens a DLC package (.pkg, PS4 or PS5) as add-on content. Throws InvalidDataException when the file
    // is not a DLC package. The caller disposes the source.
    public static IApp0Source OpenAddon(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!fullPath.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"'{fullPath}' is not a .pkg package.");
        }

        return Ps4PackageSource.IsPackagePath(fullPath) ? Ps4PackageSource.OpenAddon(fullPath) : Ps5PackageSource.OpenAddon(fullPath);
    }

    // Opens the game folder held by the image. Throws InvalidDataException with a message that says
    // what is wrong when the file is not a usable image. The caller disposes the source.
    public static IApp0Source Open(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (fullPath.EndsWith(".zar", StringComparison.OrdinalIgnoreCase))
        {
            return ZArchive.Open(fullPath) ?? throw new InvalidDataException($"'{fullPath}' is not a valid .zar archive.");
        }

        if (fullPath.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
        {
            if (Ps4PackageSource.IsPackagePath(fullPath))
            {
                return Ps4PackageSource.Open(fullPath);
            }

            return Ps5PackageSource.Open(fullPath);
        }

        if (IsDiskImage(fullPath))
        {
            // The reader (and so the file handle) is released by the source, or at once when the volume is not valid.
            try
            {
                return GameRootSource.Normalize(new ExfatImageSource(fullPath, new FileImageReader(fullPath)));
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException($"'{fullPath}' cannot be mounted: {exception.Message}", exception);
            }
        }

        throw new InvalidDataException($"'{fullPath}' is not a mountable game image (.zar, .pkg or .exfat).");
    }
}
