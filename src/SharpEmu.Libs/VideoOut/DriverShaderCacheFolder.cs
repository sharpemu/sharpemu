// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

// SHARPEMU_DRIVER_CACHE_FOLDER=0 turns it off. The NVIDIA driver keeps this game's shader disk cache beside the game's
// other caches (<pipeline cache>.driver) instead of in the driver's global shader cache folder. NVIDIA compresses
// pipeline binaries with the dictionary of the executable's driver cache file and refuses them once that file is
// replaced. The global folder has one size budget for every OpenGL and Vulkan program together (about 1000 MiB), so
// another program's compiles can evict this executable's file, and with it the use of every stored binary: the next
// session then builds its stored pipelines again from scratch. A per-game folder is used by the game alone and moves
// with the game's caches. The driver reads the path when it loads, so it is set before the Vulkan loader first runs:
// before SDL creates the window, since SDL loads the loader for a Vulkan window and asks it for the instance
// extensions, which loads the driver. Set later, the session keeps the global folder. A path already set is kept. The
// switch is absent from the translation key. The first session in a
// new folder starts a new driver file: binaries stored under the global file's dictionary are refused once and stored
// again.
internal static class DriverShaderCacheFolder
{
    internal const string PathVariable = "__GL_SHADER_DISK_CACHE_PATH";
    internal const string Suffix = ".driver";

    // The driver's budget for a cache folder is about 1 GiB unless the process sets this one (in bytes) before the driver
    // loads; a large title fills that within minutes, after which the driver stores no new program. A full folder keeps
    // its contents and its dictionary. Every process that uses the game's folder sets it here with the path, so none runs
    // with a smaller limit; a size already set is kept. It is a cap, not a reservation.
    internal const string SizeVariable = "__GL_SHADER_DISK_CACHE_SIZE";
    internal const long FolderBytes = 10L << 30;
    private static int _defaultFolderReported;

    // The folder to give the driver: null when the switch is off or a path is already set.
    internal static string? Resolve(string? mode, string? configuredPath, string pipelineCachePath) =>
        mode != "0" && string.IsNullOrEmpty(configuredPath) ? pipelineCachePath + Suffix : null;

    // The size to give the driver with the folder: null when one is already set.
    internal static string? ResolveSize(string? configuredSize) =>
        string.IsNullOrEmpty(configuredSize) ? FolderBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    // A folder that earlier sessions left empty (a driver that ignores the path) returns the driver to its own default
    // folder, when the folder was chosen automatically. SHARPEMU_DRIVER_CACHE_FOLDER=1 asks for the game's folder and keeps
    // it: a folder an interrupted first session created is then filled by the next one.
    internal static bool UsesDriverDefault(string? mode, bool usedBefore, int fileCount) =>
        mode != "1" && usedBefore && fileCount == 0;

    // Apply for the running title's pipeline cache path.
    internal static string? ApplyForTitle() =>
        Apply(VulkanPipelineCacheStorage.ResolvePath(
            VideoOutExports.GetApplicationTitleId(),
            Environment.GetEnvironmentVariable("SHARPEMU_VK_PIPELINE_CACHE_PATH")));

    // Points the driver at the game's folder (creating it) unless the switch is off or a path is already set. Call it
    // before Vk.GetApi. Returns the folder, or null when nothing was set.
    internal static string? Apply(string pipelineCachePath)
    {
        var mode = Environment.GetEnvironmentVariable("SHARPEMU_DRIVER_CACHE_FOLDER");
        var folder = Resolve(mode, Environment.GetEnvironmentVariable(PathVariable), pipelineCachePath);
        if (folder is null)
        {
            return null;
        }

        try
        {
            var usedBefore = Directory.Exists(folder);
            Directory.CreateDirectory(folder);
            var files = new DirectoryInfo(folder).GetFiles("*", SearchOption.AllDirectories);
            if (UsesDriverDefault(mode, usedBefore, files.Length))
            {
                if (Interlocked.Exchange(ref _defaultFolderReported, 1) == 0)
                {
                    Console.Error.WriteLine($"[LOADER][INFO] Driver shader cache: the driver stored nothing in {folder} in earlier sessions, " +
                        "so its own default cache folder is used.");
                }

                return null;
            }

            Environment.SetEnvironmentVariable(PathVariable, folder);
            if (ResolveSize(Environment.GetEnvironmentVariable(SizeVariable)) is { } size)
            {
                Environment.SetEnvironmentVariable(SizeVariable, size);
            }

            Console.Error.WriteLine($"[LOADER][INFO] Driver shader cache: folder={folder} files={files.Length} " +
                $"bytes={files.Sum(static file => file.Length)} limit={Environment.GetEnvironmentVariable(SizeVariable)}");
            if (VulkanLoaderLoaded())
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] Driver shader cache: the Vulkan loader was already loaded; a driver it loaded keeps its folder.");
            }

            return folder;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[LOADER][WARN] Driver shader cache folder unavailable: {exception.Message}");
            return null;
        }
    }

    private static bool VulkanLoaderLoaded()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var process = System.Diagnostics.Process.GetCurrentProcess();
        foreach (System.Diagnostics.ProcessModule module in process.Modules)
        {
            if (string.Equals(module.ModuleName, "vulkan-1.dll", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
