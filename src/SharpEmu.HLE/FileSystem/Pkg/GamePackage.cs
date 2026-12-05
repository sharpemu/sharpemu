// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.FileSystem.Pkg;

// Picks the reader for a .pkg file from its magic: "\x7FCNT" is a PS4 package, "\x7FFIH" a PS5 one.
public static class GamePackage
{
    private static ReadOnlySpan<byte> CntMagic => [0x7F, 0x43, 0x4E, 0x54];

    private static ReadOnlySpan<byte> FihMagic => [0x7F, 0x46, 0x49, 0x48];

    public static IGamePackage Open(string path)
    {
        Span<byte> magic = stackalloc byte[4];
        using (var handle = InheritedFiles.OpenReadHandle(path))
        {
            if (RandomAccess.Read(handle, magic, 0) != 4)
            {
                throw new InvalidDataException("This file is too short to be a PKG package.");
            }
        }

        if (magic.SequenceEqual(CntMagic))
        {
            return PkgPackage.Open(path);
        }

        if (magic.SequenceEqual(FihMagic))
        {
            return Ps5Package.Open(path);
        }

        throw new InvalidDataException("Not a PS4 or PS5 package (unknown magic).");
    }

    // Opens the package through `source`, which it then owns. Every read, the magic included, goes
    // through the source, so a recorded snapshot replays this exact open.
    internal static IGamePackage Open(PackageSource source)
    {
        try
        {
            Span<byte> magic = stackalloc byte[4];
            if (source.ReadAt(magic, 0) != 4)
            {
                throw new InvalidDataException("This file is too short to be a PKG package.");
            }

            if (magic.SequenceEqual(CntMagic))
            {
                return PkgPackage.Open(source);
            }

            if (magic.SequenceEqual(FihMagic))
            {
                return Ps5Package.Open(source);
            }

            throw new InvalidDataException("Not a PS4 or PS5 package (unknown magic).");
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    // Opens a package for its metadata only: category, ids and title. Unlike Open it accepts a PS5 package
    // whose files cannot be read (retail, encrypted), so a DLC that is only a key can still be recognised.
    public static IGamePackage OpenInfo(string path)
    {
        var source = new PackageSource(path);
        try
        {
            Span<byte> magic = stackalloc byte[4];
            if (source.ReadAt(magic, 0) != 4)
            {
                throw new InvalidDataException("This file is too short to be a PKG package.");
            }

            if (magic.SequenceEqual(CntMagic))
            {
                return PkgPackage.Open(source);
            }

            if (magic.SequenceEqual(FihMagic))
            {
                return Ps5Package.OpenInfo(source);
            }

            throw new InvalidDataException("Not a PS4 or PS5 package (unknown magic).");
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    // The entitlement label in a content id (UP9000-PPSA01234_00-LABEL0123456789): what follows the
    // "_NN-" of the title id part, at most its last 16 characters. Null when the id has no such part.
    public static string? EntitlementLabelOf(string? contentId)
    {
        if (string.IsNullOrEmpty(contentId))
        {
            return null;
        }

        var underscore = contentId.IndexOf('_');
        var dash = underscore < 0 ? -1 : contentId.IndexOf('-', underscore);
        if (dash < 0)
        {
            return null;
        }

        var label = contentId[(dash + 1)..].TrimEnd('\0', ' ');
        return label.Length == 0 ? null : label.Length > 16 ? label[^16..] : label;
    }

    // True for a game patch (PS4 category gp).
    public static bool IsPatch(IGamePackage package) =>
        package.Category?.StartsWith("gp", StringComparison.OrdinalIgnoreCase) == true;

    // True for add-on content: a package that is neither a base game nor a patch.
    public static bool IsAddon(IGamePackage package) => !package.IsGameApplication && !IsPatch(package);

    // The message for a package that cannot run as the game: a patch or add-on content.
    public static string NotBaseGameMessage(string path, IGamePackage package) =>
        IsPatch(package)
            ? $"'{path}' is a game patch: put it next to its base game and start the game."
            : $"'{path}' is a DLC: keep it in the game's folder (or SHARPEMU_ADDCONT_DIR) and start the game; it is picked up automatically.";

    // True for a readable .pkg file with either known magic.
    public static bool IsPackagePath(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".pkg", StringComparison.OrdinalIgnoreCase) || !InheritedFiles.Exists(path))
        {
            return false;
        }

        try
        {
            Span<byte> magic = stackalloc byte[4];
            using var handle = InheritedFiles.OpenReadHandle(path);
            return RandomAccess.Read(handle, magic, 0) == 4 && (magic.SequenceEqual(CntMagic) || magic.SequenceEqual(FihMagic));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
