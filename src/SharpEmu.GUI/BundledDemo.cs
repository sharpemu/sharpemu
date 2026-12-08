// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.IO;
using SharpEmu.HLE.FileSystem.Pkg;

namespace SharpEmu.GUI;

internal static class BundledDemo
{
    internal const string FolderName = "demo";

    internal const string PackageName = "IV0000-SEMU00001_00-SHARPEMUDEMO0000.pkg";

    internal const string LegacyPackageName = "sharpemu-demo.pkg";

    internal static string? FindPackage(string baseDirectory)
    {
        var package = Path.GetFullPath(Path.Combine(baseDirectory, FolderName, PackageName));
        return Ps5PackageSource.IsPackagePath(package) ? package : null;
    }

    internal static void RemoveLegacyPackage(string baseDirectory)
    {
        var package = Path.Combine(baseDirectory, FolderName, LegacyPackageName);
        if (!File.Exists(package))
        {
            return;
        }

        try
        {
            File.Delete(package);
            Console.Error.WriteLine($"[GUI][INFO] Removed the old bundled demo package '{package}'.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[GUI][WARN] Could not remove the old bundled demo package '{package}': {exception.Message}");
        }
    }
}
