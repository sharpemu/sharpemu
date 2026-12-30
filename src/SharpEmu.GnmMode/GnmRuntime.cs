// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Loader;
using SharpEmu.GnmMode.Loader;
using SharpEmu.HLE.FileSystem;
using SharpEmu.HLE.FileSystem.Pkg;

namespace SharpEmu.GnmMode;

public static partial class GnmRuntime
{
    public static ISelfLoader? CreateLoader(string path)
    {
        if (!UsesCompatibilityMode(path))
            return null;
        return new GnmSelfLoader();
    }

    public static (string? Title, string? TitleId, string? Version) ReadApplicationInfo(string ebootPath)
    {
        try
        {
            if (UsesImage(ebootPath))
            {
                // A .zar, .pkg or .exfat: the game's files are read from inside the image.
                using var archive = App0SourceFactory.OpenPatched(ebootPath, out _);
                if (!UsesGnmMode(archive, out _))
                    return default;
                var node = archive.LookUp("sce_sys/param.sfo");
                if (!archive.IsFile(node) || archive.GetFileSize(node) > int.MaxValue)
                    return default;
                using var stream = new ZArchiveFileStream(archive, node, "sce_sys/param.sfo");
                var data = new byte[(int)stream.Length];
                stream.ReadExactly(data);
                return GnmParamSfo.Read(data);
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(ebootPath));
            if (directory is null)
                return default;

            var paramPath = Path.Combine(directory, "sce_sys", "param.sfo");
            if (!File.Exists(paramPath) || !UsesCompatibilityMode(ebootPath))
                return default;

            return GnmParamSfo.Read(File.ReadAllBytes(paramPath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            // Missing or invalid game metadata must not prevent launching.
            return default;
        }
    }

    public static bool UsesCompatibilityMode(string path) => UsesCompatibilityMode(path, out _);

    // An image the factory can mount whose game is not a PS5 one by its container alone: a PS5 package
    // always holds a PS5 game, so it never needs opening to find out.
    private static bool UsesImage(string path) =>
        App0SourceFactory.IsMountableImage(path) && !Ps5PackageSource.IsPackagePath(path);

    public static bool UsesCompatibilityMode(string path, out bool fixedAddress)
    {
        fixedAddress = false;
        if (!InheritedFiles.Exists(path))
            return false;
        if (UsesImage(path))
        {
            try
            {
                using var archive = App0SourceFactory.OpenPatched(path, out _);
                return UsesGnmMode(archive, out fixedAddress);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // An image that cannot be opened here fails with its own message when it is mounted for the run.
                return false;
            }
        }
        if (App0SourceFactory.HasImageExtension(path))
            return false;
        using var stream = File.OpenRead(path);
        return GnmLoader.IsGnmExecutable(stream, out fixedAddress);
    }

    private static bool UsesGnmMode(IApp0Source archive, out bool fixedAddress)
    {
        fixedAddress = false;
        var node = archive.LookUp("eboot.bin");
        if (!archive.IsFile(node))
            return false;
        using var stream = new ZArchiveFileStream(archive, node, "eboot.bin");
        return GnmLoader.IsGnmExecutable(stream, out fixedAddress);
    }
}
