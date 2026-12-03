// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.IO;
using SharpEmu.HLE.FileSystem.Pkg;

namespace SharpEmu.GUI;

internal static class BundledDemo
{
    internal const string FolderName = "demo";

    internal const string PackageName = "sharpemu-demo.pkg";

    internal static string? FindPackage(string baseDirectory)
    {
        var package = Path.GetFullPath(Path.Combine(baseDirectory, FolderName, PackageName));
        return Ps5PackageSource.IsPackagePath(package) ? package : null;
    }
}
