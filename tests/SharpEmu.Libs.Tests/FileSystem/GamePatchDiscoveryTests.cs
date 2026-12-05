// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text;
using SharpEmu.HLE.FileSystem;
using SharpEmu.HLE.FileSystem.Pkg;
using Xunit;

namespace SharpEmu.Libs.Tests.FileSystem;

// Synthetic PS4 packages and folders only. Every package is a few KiB.
public sealed class GamePatchDiscoveryTests : IDisposable
{
    private const string TitleId = "CUSA99999";
    private readonly string _root = Directory.CreateTempSubdirectory("sharpemu-patch-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static byte[] Sfo(string category, string version, string titleId = TitleId) =>
        PkgTests.BuildSfo(("CATEGORY", category), ("TITLE_ID", titleId), ("APP_VER", version));

    // A PS4 package whose eboot.bin holds `eboot`; the content id carries the title id.
    private static byte[] Package(string category, string version, byte[] eboot, string titleId = TitleId)
    {
        var bytes = PkgTests.BuildSyntheticPkg(PkgTests.BuildSyntheticImage(eboot), (0x1000, Sfo(category, version, titleId)));
        Encoding.ASCII.GetBytes($"UP9000-{titleId}_00-SYNTHETIC000000").CopyTo(bytes, 0x40);
        return bytes;
    }

    private string Write(string relative, byte[] bytes)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string BaseGame(string version = "01.00") => Write("base.pkg", Package("gd", version, [1, 1, 1]));

    private static byte[] ReadAll(IApp0Source source, string path)
    {
        var node = source.LookUp(path);
        Assert.True(source.IsFile(node), path);
        var bytes = new byte[source.GetFileSize(node)];
        Assert.Equal(bytes.Length, source.Read(node, 0, bytes));
        return bytes;
    }

    // ---- discovery ------------------------------------------------------------------------------

    [Fact]
    public void FindPicksTheHighestPatchOfTheTitle()
    {
        var game = BaseGame();
        Write("one/patch105.pkg", Package("gp", "01.05", [5]));
        var best = Write("two/three/patch108.pkg", Package("gp", "01.08", [8]));
        Write("other-title.pkg", Package("gp", "02.00", [9], titleId: "CUSA00002"));
        Write("dlc.pkg", Package("ac", "09.00", [9]));

        var patch = GamePatches.Find(game, null);

        Assert.NotNull(patch);
        Assert.Equal(best, patch!.Path);
        Assert.False(patch.IsFolder);
        Assert.Equal("01.08", patch.Version);
        Assert.Equal("01.00", patch.BaseVersion);
        Assert.Equal(TitleId, patch.TitleId);
    }

    [Theory]
    [InlineData("01.00")]
    [InlineData("00.50")]
    public void FindIgnoresAPatchThatIsNotHigherThanTheBase(string version)
    {
        var game = BaseGame();
        Write("patch.pkg", Package("gp", version, [8]));
        Assert.Null(GamePatches.Find(game, null));
    }

    [Fact]
    public void VersionsCompareByNumber() => Assert.True(GamePatches.Compare("01.10", "01.09") > 0);

    [Fact]
    public void FindSeesPatchFoldersAndThePatchDirectory()
    {
        var game = BaseGame();
        Write("folder-patch/sce_sys/param.sfo", Sfo("gp", "01.20"));
        Write("folder-patch/eboot.bin", [2, 2]);
        Write("not-a-patch/sce_sys/param.sfo", Sfo("gd", "05.00"));
        Write("pkg/patch.pkg", Package("gp", "01.08", [8]));

        var patch = GamePatches.Find(game, null);
        Assert.True(patch!.IsFolder);
        Assert.Equal(Path.Combine(_root, "folder-patch"), patch.Path);
        Assert.Equal("01.20", patch.Version);

        // A directory outside the game's folder, named by the patch directory (itself a patch folder here).
        var outside = Directory.CreateTempSubdirectory("sharpemu-patch-out-").FullName;
        try
        {
            File.Delete(Path.Combine(_root, "folder-patch", "sce_sys", "param.sfo"));
            Directory.CreateDirectory(Path.Combine(outside, "sce_sys"));
            File.WriteAllBytes(Path.Combine(outside, "sce_sys", "param.sfo"), Sfo("gp", "01.30"));
            var other = Path.Combine(_root, "game", "base.pkg");
            Directory.CreateDirectory(Path.GetDirectoryName(other)!);
            File.Copy(game, other);
            Assert.Null(GamePatches.Find(other, null));
            Assert.Equal("01.30", GamePatches.Find(other, outside)!.Version);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void NoPatchIsFoundForAPs5Package()
    {
        var game = Write("ps5-like.pkg", Ps5PkgTests.BuildPackage(new Ps5PkgTests.Spec()).Bytes);
        Write("patch.pkg", Package("gp", "01.08", [8]));
        Assert.Null(GamePatches.Find(game, null));
    }

    // ---- overlay --------------------------------------------------------------------------------

    [Fact]
    public void OverlayPrefersThePatchAndFallsBackToTheBase()
    {
        var baseDir = Directory.CreateDirectory(Path.Combine(_root, "b")).FullName;
        var patchDir = Directory.CreateDirectory(Path.Combine(_root, "p")).FullName;
        File.WriteAllBytes(Path.Combine(baseDir, "a.txt"), [1, 1]);
        File.WriteAllBytes(Path.Combine(baseDir, "only-base.bin"), [3]);
        Directory.CreateDirectory(Path.Combine(baseDir, "d"));
        File.WriteAllBytes(Path.Combine(baseDir, "d", "x.bin"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(baseDir, "d", "y.bin"), [4]);
        File.WriteAllBytes(Path.Combine(patchDir, "a.txt"), [9, 9, 9]);
        File.WriteAllBytes(Path.Combine(patchDir, "only-patch.bin"), [7]);
        Directory.CreateDirectory(Path.Combine(patchDir, "d"));
        File.WriteAllBytes(Path.Combine(patchDir, "d", "x.bin"), [8, 8]);
        File.WriteAllBytes(Path.Combine(patchDir, "d", "z.bin"), [6]);

        using var overlay = new PatchedApp0Source(new FolderApp0Source(baseDir), new FolderApp0Source(patchDir));

        Assert.Equal([9, 9, 9], ReadAll(overlay, "a.txt"));
        Assert.Equal([3], ReadAll(overlay, "ONLY-BASE.bin"));
        Assert.Equal([7], ReadAll(overlay, "only-patch.bin"));
        Assert.Equal([8, 8], ReadAll(overlay, "d/x.bin"));
        Assert.Equal([4], ReadAll(overlay, @"d\y.bin"));
        Assert.Equal(3UL, overlay.GetFileSize(overlay.LookUp("a.txt")));
        Assert.Equal(overlay.LookUp("a.txt"), overlay.LookUp("/a.txt"));
        Assert.Equal(IApp0Source.InvalidNode, overlay.LookUp("missing"));
        Assert.True(overlay.IsDirectory(overlay.LookUp("d")));
        Assert.False(overlay.IsFile(overlay.LookUp("d")));

        var root = overlay.GetEntries(overlay.LookUp(string.Empty));
        Assert.Equal(["a.txt", "d", "only-base.bin", "only-patch.bin"], root.Select(entry => entry.Name).Order(StringComparer.Ordinal));
        Assert.Equal(3UL, root.Single(entry => entry.Name == "a.txt").Size);
        var directory = overlay.GetEntries(overlay.LookUp("d"));
        Assert.Equal(["x.bin", "y.bin", "z.bin"], directory.Select(entry => entry.Name).Order(StringComparer.Ordinal));
        Assert.Equal(2UL, directory.Single(entry => entry.Name == "x.bin").Size);

        var tail = new byte[4];
        Assert.Equal(1, overlay.Read(overlay.LookUp("d/x.bin"), 1, tail));
        Assert.Equal(0, overlay.Read(overlay.LookUp("d/x.bin"), 2, tail));
    }

    [Fact]
    public void OpenPatchedServesThePatchedGame()
    {
        var game = BaseGame();
        var patchPath = Write("sub/patch.pkg", Package("gp", "01.08", [9, 9, 9, 9]));

        using (var plain = App0SourceFactory.Open(game))
        {
            Assert.Equal([1, 1, 1], ReadAll(plain, "eboot.bin"));
        }

        using var source = App0SourceFactory.OpenPatched(game, out var patch);
        Assert.Equal(patchPath, patch!.Path);
        Assert.Equal([9, 9, 9, 9], ReadAll(source, "eboot.bin"));
        var sfo = ReadAll(source, "sce_sys/param.sfo");
        Assert.Equal("01.08", PkgParamSfo.ReadString(sfo, "APP_VER"));
    }

    [Fact]
    public void OpenPatchedWithoutAPatchIsTheBase()
    {
        var game = BaseGame();
        using var source = App0SourceFactory.OpenPatched(game, out var patch);
        Assert.Null(patch);
        Assert.IsNotType<PatchedApp0Source>(source);
    }

    // ---- cache ----------------------------------------------------------------------------------

    [Fact]
    public void CacheFolderStartsOverWhenThePatchChanges()
    {
        var game = BaseGame();
        var cache = Path.Combine(_root, "cache");
        var withoutPatch = ZArchiveCache.Prepare(game, cache, null);
        File.WriteAllText(Path.Combine(withoutPatch, "eboot.bin"), "base");
        Assert.Equal(withoutPatch, ZArchiveCache.Prepare(game, cache, null));
        Assert.True(File.Exists(Path.Combine(withoutPatch, "eboot.bin")));

        var patched = ZArchiveCache.Prepare(game, cache, "patch-a|01.08");
        Assert.False(File.Exists(Path.Combine(patched, "eboot.bin")));
        File.WriteAllText(Path.Combine(patched, "eboot.bin"), "patched");
        Assert.True(File.Exists(Path.Combine(ZArchiveCache.Prepare(game, cache, "patch-a|01.08"), "eboot.bin")));
        Assert.False(File.Exists(Path.Combine(ZArchiveCache.Prepare(game, cache, "patch-a|01.09"), "eboot.bin")));
        Assert.False(File.Exists(Path.Combine(ZArchiveCache.Prepare(game, cache, null), "eboot.bin")));
    }

    [Fact]
    public void PatchStampChangesWithTheFile()
    {
        var game = BaseGame();
        var path = Write("patch.pkg", Package("gp", "01.08", [8]));
        var patch = GamePatches.Find(game, null)!;
        var before = patch.Stamp;
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        Assert.NotEqual(before, patch.Stamp);
    }

    // ---- launching a patch ----------------------------------------------------------------------

    [Fact]
    public void LaunchingAPatchStartsItsBaseGame()
    {
        var game = BaseGame();
        var patch = Write("patch.pkg", Package("gp", "01.08", [8]));
        Write("other.pkg", Package("gd", "01.00", [1], titleId: "CUSA00002"));

        Assert.Equal(game, GamePatches.ResolveLaunchPath(patch));
        Assert.Equal(game, GamePatches.ResolveLaunchPath(game));
        Assert.Equal(Path.Combine(_root, "none.zar"), GamePatches.ResolveLaunchPath(Path.Combine(_root, "none.zar")));
    }

    [Fact]
    public void LaunchingAPatchWithoutItsBaseSaysWhatToDo()
    {
        var patch = Write("patch.pkg", Package("gp", "01.08", [8]));
        var exception = Assert.Throws<InvalidDataException>(() => GamePatches.ResolveLaunchPath(patch));
        Assert.Contains("is a game patch: put it next to its base game and start the game.", exception.Message);

        // Opening a patch as a game reports the same thing.
        Assert.Contains("put it next to its base game", Assert.Throws<InvalidDataException>(() => App0SourceFactory.Open(patch)).Message);
        using (App0SourceFactory.OpenAddon(Write("dlc.pkg", Package("ac", "01.00", [1]))))
        {
        }
    }
}
