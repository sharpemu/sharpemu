// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.FileSystem.Pkg;

namespace SharpEmu.HLE.FileSystem;

// The one place that knows which single-file game images run in place, and how to open each:
//   .zar     a ZArchive
//   .pkg     a fake package: "\x7FFIH" is PS5 (Ps5PackageSource), "\x7FCNT" is PS4 (Ps4PackageSource)
// Everything that decides "can this be mounted" (runtime, library, launcher) asks here.
public static class App0SourceFactory
{
    public static readonly IReadOnlyList<string> Extensions = [".zar", ".pkg"];

    // True when the file name says it is a mountable image. Looks at the name only.
    public static bool HasImageExtension(string? path) =>
        path is not null && Extensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    // An existing file that can be mounted: a .zar, or a .pkg with a PS4 or PS5 magic (patches and DLC
    // are rejected when it is opened). The launcher's inherited files count as existing.
    public static bool IsMountableImage(string? path)
    {
        if (!HasImageExtension(path) || !InheritedFiles.Exists(path))
        {
            return false;
        }

        return path!.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) ? GamePackage.IsPackagePath(path) : true;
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

        throw new InvalidDataException($"'{fullPath}' is not a mountable game image (.zar or .pkg).");
    }
}
