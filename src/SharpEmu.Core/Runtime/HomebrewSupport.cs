// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs;

namespace SharpEmu.Core.Runtime;

public static class HomebrewSupport
{
    public const string DemoFolderName = "demo";
    public const string DemoPackageName = "IV0000-SEMU00001_00-SHARPEMUDEMO0000.pkg";
    public const string LibcModuleName = "libSceLibcInternal";
    public const string LibcFileName = LibcModuleName + ".prx";
    public const int DisabledExitCode = 8;
    public const int MissingModuleExitCode = 9;

    public static string ModulesDirectory => ModulesDirectoryFor(SharpEmuPaths.DataRoot, AppContext.BaseDirectory);
    public static string LibcPath => Path.Combine(ModulesDirectory, LibcFileName);

    internal static string ModulesDirectoryFor(string dataRoot, string executableDirectory) =>
        SamePath(dataRoot, executableDirectory)
            ? Path.Combine(dataRoot, "user", "modules")
            : Path.Combine(dataRoot, "modules");

    public static string DemoPackagePath(string executableDirectory) =>
        Path.Combine(executableDirectory, DemoFolderName, DemoPackageName);

    public static bool IsBundledDemo(string path) =>
        SamePath(path, DemoPackagePath(AppContext.BaseDirectory));

    public static bool IsExecutionAllowed(bool isHomebrew, bool enabled, string path) =>
        enabled || !RequiresSharedLibc(isHomebrew, path);

    internal static bool RequiresSharedLibc(bool isHomebrew, string path) =>
        isHomebrew && !IsBundledDemo(path);

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

public sealed class HomebrewDisabledException() : InvalidOperationException("Homebrew execution is disabled.");

public sealed class HomebrewModuleMissingException(string path)
    : FileNotFoundException($"The required homebrew module was not found at '{path}'.", path);
