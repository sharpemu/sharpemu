// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.FileSystem;
using SharpEmu.HLE.FileSystem.Pkg;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Np;
using SharpEmu.Libs.Tests.AppContent;
using Xunit;

namespace SharpEmu.Libs.Tests.FileSystem;

// Synthetic packages only. DLC lives in a temporary folder beside a game image that need not exist.
[Collection(nameof(AddcontStateCollection))]
public sealed class AddonPackageTests : IDisposable
{
    private const string TitleId = "PPSA01234";
    private const string DlcParam =
        """{"titleId":"PPSA01234","localizedParameters":{"defaultLanguage":"en-US","en-US":{"titleName":"Extra Pack"}}}""";
    private const string GameParam =
        """{"titleId":"PPSA01234","applicationCategoryType":0,"localizedParameters":{"defaultLanguage":"en-US","en-US":{"titleName":"Game"}}}""";

    private readonly string _root = Directory.CreateTempSubdirectory("sharpemu-addon-").FullName;
    private readonly List<string> _caches = [];

    public AddonPackageTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        AddcontEntitlements.DataRootOverride = Path.Combine(_root, "data");
        AddcontEntitlements.AddcontRootOverride = Path.Combine(_root, "no-addcont");
        AddcontEntitlements.ResetRuntimeState();
    }

    public void Dispose()
    {
        AddcontEntitlements.DataRootOverride = null;
        AddcontEntitlements.AddcontRootOverride = null;
        AddcontEntitlements.ResetRuntimeState();
        KernelMemoryCompatExports.ConfigureApplicationInfo(null);
        App0Archive.Unmount();
        foreach (var cache in _caches.Where(Directory.Exists))
        {
            Directory.Delete(cache, recursive: true);
        }

        Directory.Delete(_root, recursive: true);
    }

    private static Ps5PkgTests.Spec Dlc(string label, string titleId = TitleId, string? seed = null) =>
        new()
        {
            ContentId = $"EP9000-{titleId}_00-{label}",
            ParamJson = DlcParam.Replace(TitleId, titleId),
            Seed = seed ?? "PPRPLAIN-NOAUTH!",
        };

    private string Write(string relative, byte[] bytes)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string GameImage => Path.Combine(_root, "game.zar");

    // ---- package category and label ------------------------------------------------------------

    [Theory]
    [InlineData("""{"titleId":"PPSA01234","applicationCategoryType":0}""", "gd", true)]
    [InlineData("""{"titleId":"PPSA01234","applicationCategoryType":1}""", "gd", true)]
    [InlineData("""{"titleId":"PPSA01234","contentVersion":"01.000.000"}""", "ac", false)]
    [InlineData("{ not json", null, true)]
    [InlineData(null, null, true)]
    public void Ps5CategoryComesFromParamJson(string? json, string? category, bool isGame)
    {
        var bytes = Ps5PkgTests.BuildPackage(new Ps5PkgTests.Spec { ParamJson = json }).Bytes;
        var path = Write("category.pkg", bytes);
        using var package = GamePackage.OpenInfo(path);
        Assert.Equal(category, package.Category);
        Assert.Equal(isGame, package.IsGameApplication);
        Assert.Equal(!isGame, GamePackage.IsAddon(package));
    }

    [Theory]
    [InlineData("EP9000-PPSA01341_00-DEMONSSOULSGIFT1", "DEMONSSOULSGIFT1")]
    [InlineData("UP0001-CUSA00001_00-ADDCONT000000001", "ADDCONT000000001")]
    [InlineData("UP9000-PPSA01234_00-SHORT", "SHORT")]
    [InlineData("UP9000-PPSA01234_00-XXXXXXXXXXLONGLABEL0123456", "LONGLABEL0123456")]
    [InlineData("NOUNDERSCORE", null)]
    [InlineData("UP9000-PPSA01234_00-", null)]
    [InlineData("", null)]
    public void EntitlementLabelIsTheEndOfTheContentId(string contentId, string? label) =>
        Assert.Equal(label, GamePackage.EntitlementLabelOf(contentId));

    [Fact]
    public void PackageReportsItsOwnLabel()
    {
        var path = Write("dlc.pkg", Ps5PkgTests.BuildPackage(Dlc("TESTADDONLABEL01")).Bytes);
        using var package = GamePackage.OpenInfo(path);
        Assert.Equal("TESTADDONLABEL01", package.EntitlementLabel);
    }

    [Fact]
    public void UnreadableFilesPackageStillOpensForItsMetadata()
    {
        var path = Write("key.pkg", Ps5PkgTests.BuildPackage(Dlc("KEYONLYLABEL0001", seed: "SOMETHING-ELSE!!")).Bytes);
        Assert.Throws<InvalidDataException>(() => GamePackage.Open(path));
        using var package = GamePackage.OpenInfo(path);
        Assert.Equal("KEYONLYLABEL0001", package.EntitlementLabel);
        Assert.True(GamePackage.IsAddon(package));
    }

    // ---- messages -------------------------------------------------------------------------------

    [Fact]
    public void LaunchingADlcPackageSaysItIsPickedUpAutomatically()
    {
        foreach (var seed in new[] { "PPRPLAIN-NOAUTH!", "SOMETHING-ELSE!!" })
        {
            var path = Write("launch-" + seed[..4] + ".pkg", Ps5PkgTests.BuildPackage(Dlc("TESTADDONLABEL01", seed: seed)).Bytes);
            var exception = Assert.Throws<InvalidDataException>(() => App0SourceFactory.Open(path));
            Assert.Contains("is a DLC", exception.Message);
            Assert.Contains("picked up automatically", exception.Message);
            Assert.DoesNotContain("must be installed", exception.Message);
        }
    }

    [Fact]
    public void Ps4DlcAndPatchAreRefusedWithTheirOwnMessages()
    {
        var image = PkgTests.BuildSyntheticImage([1]);
        var dlc = Write("ps4-dlc.pkg", PkgTests.BuildSyntheticPkg(image, (0x1000, PkgTests.BuildSfo(("CATEGORY", "ac"), ("TITLE_ID", "CUSA00001")))));
        var patch = Write("ps4-patch.pkg", PkgTests.BuildSyntheticPkg(image, (0x1000, PkgTests.BuildSfo(("CATEGORY", "gp")))));
        Assert.Contains("is a DLC", Assert.Throws<InvalidDataException>(() => App0SourceFactory.Open(dlc)).Message);
        Assert.Contains("game patch", Assert.Throws<InvalidDataException>(() => App0SourceFactory.Open(patch)).Message);
        Assert.Contains("put it next to its base game", Assert.Throws<InvalidDataException>(() => App0SourceFactory.Open(patch)).Message);

        using (App0SourceFactory.OpenAddon(dlc))
        {
        }

        Assert.Throws<InvalidDataException>(() => App0SourceFactory.OpenAddon(patch));
    }

    [Fact]
    public void AddonOpenRefusesBaseGames()
    {
        var path = Write("game.pkg", Ps5PkgTests.BuildPackage(new Ps5PkgTests.Spec { ParamJson = GameParam }).Bytes);
        Assert.Contains("not a DLC", Assert.Throws<InvalidDataException>(() => App0SourceFactory.OpenAddon(path)).Message);
        using (App0SourceFactory.Open(path))
        {
        }
    }

    // ---- discovery ------------------------------------------------------------------------------

    [Fact]
    public void FindKeepsDlcOfTheTitleBelowTheGameFolder()
    {
        Write("dlc/one.pkg", Ps5PkgTests.BuildPackage(Dlc("TESTADDONLABEL01")).Bytes);
        Write("a/b/two.pkg", Ps5PkgTests.BuildPackage(Dlc("TESTADDONLABEL02", seed: "SOMETHING-ELSE!!")).Bytes);
        Write("other-title.pkg", Ps5PkgTests.BuildPackage(Dlc("OTHERTITLELABEL1", titleId: "PPSA09999")).Bytes);
        Write("base.pkg", Ps5PkgTests.BuildPackage(new Ps5PkgTests.Spec { ParamJson = GameParam }).Bytes);
        Write("junk.pkg", "not a package at all"u8.ToArray());
        Write("notes.txt", Ps5PkgTests.BuildPackage(Dlc("TEXTFILELABEL001")).Bytes);

        var found = AddonPackages.Find(GameImage, TitleId, null);

        Assert.Equal(["TESTADDONLABEL01", "TESTADDONLABEL02"], found.Select(addon => addon.Label).Order(StringComparer.Ordinal));
        var withData = found.Single(addon => addon.Label == "TESTADDONLABEL01");
        Assert.True(withData.HasData);
        Assert.Equal("Extra Pack", withData.Title);
        Assert.Equal(TitleId, withData.TitleId);
        Assert.False(found.Single(addon => addon.Label == "TESTADDONLABEL02").HasData);
    }

    [Fact]
    public void FindStopsAtTheDepthBound()
    {
        var bytes = Ps5PkgTests.BuildPackage(Dlc("TESTADDONLABEL01")).Bytes;
        Write("a/b/c/in.pkg", bytes);
        Assert.Single(AddonPackages.Find(GameImage, TitleId, null));

        File.Delete(Path.Combine(_root, "a", "b", "c", "in.pkg"));
        Write("a/b/c/d/out.pkg", bytes);
        Assert.Empty(AddonPackages.Find(GameImage, TitleId, null));
    }

    [Fact]
    public void FindReadsTheAddonFolderAndNeedsATitleId()
    {
        var addons = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(addons);
        File.WriteAllBytes(Path.Combine(addons, "x.pkg"), Ps5PkgTests.BuildPackage(Dlc("TESTADDONLABEL01")).Bytes);

        Assert.Single(AddonPackages.Find(Path.Combine(_root, "game", "game.zar"), TitleId, addons));
        Assert.Empty(AddonPackages.Find(Path.Combine(_root, "game", "game.zar"), TitleId, null));
        Assert.Empty(AddonPackages.Find(GameImage, null, addons));
        Assert.Empty(AddonPackages.Find(null, TitleId, null));
    }

    [Fact]
    public void FindKeepsOnePackagePerLabel()
    {
        var bytes = Ps5PkgTests.BuildPackage(Dlc("TESTADDONLABEL01")).Bytes;
        Write("one.pkg", bytes);
        Write("copy/two.pkg", bytes);
        Assert.Single(AddonPackages.Find(GameImage, TitleId, null));
    }

    // ---- entitlements and mounting --------------------------------------------------------------

    [Fact]
    public void DiscoveredLabelsAreOwned()
    {
        Write("data-dlc.pkg", Ps5PkgTests.BuildPackage(Dlc("TESTADDONLABEL01")).Bytes);
        Write("key-dlc.pkg", Ps5PkgTests.BuildPackage(Dlc("KEYONLYLABEL0001", seed: "SOMETHING-ELSE!!")).Bytes);
        KernelMemoryCompatExports.ConfigureApplicationInfo(TitleId);
        AddcontEntitlements.ConfigureGameImage(GameImage);

        Assert.True(AddcontEntitlements.Owns("TESTADDONLABEL01"));
        Assert.True(AddcontEntitlements.Owns("KEYONLYLABEL0001"));
        Assert.False(AddcontEntitlements.Owns("SOMETHINGELSE000"));
        Assert.Equal(3u, AddcontEntitlements.TryGet("KEYONLYLABEL0001", out var entitlement) ? entitlement.PackageType : 0u);
    }

    [Fact]
    public void ADlcWithDataMountsFromItsPackageAndAKeyOnlyOneDoesNot()
    {
        var built = Ps5PkgTests.BuildPackage(Dlc("TESTADDONLABEL01"));
        Write("data-dlc.pkg", built.Bytes);
        Write("key-dlc.pkg", Ps5PkgTests.BuildPackage(Dlc("KEYONLYLABEL0001", seed: "SOMETHING-ELSE!!")).Bytes);
        KernelMemoryCompatExports.ConfigureApplicationInfo(TitleId);
        AddcontEntitlements.ConfigureGameImage(GameImage);

        Assert.False(AddcontEntitlements.TryResolvePackageRoot("KEYONLYLABEL0001", out _));
        Assert.False(AddcontEntitlements.TryResolvePackageRoot("NOTOWNEDLABEL001", out _));

        Assert.True(AddcontEntitlements.TryResolvePackageRoot("TESTADDONLABEL01", out var root));
        _caches.Add(root);
        _caches.Add(Path.GetDirectoryName(root)!);
        Assert.True(App0Archive.IsAddonMounted(root));
        Assert.True(App0Archive.TryGetFile(Path.Combine(root, "assets", "data.bin"), out var size));
        Assert.Equal((ulong)built.ExpectedFiles["assets/data.bin"].Length, size);
        using var stream = App0Archive.OpenRead(Path.Combine(root, "assets", "data.bin"))!;
        var content = new byte[size];
        stream.ReadExactly(content);
        Assert.Equal(built.ExpectedFiles["assets/data.bin"], content);

        // Asking again reuses the mount.
        Assert.True(AddcontEntitlements.TryResolvePackageRoot("TESTADDONLABEL01", out var again));
        Assert.Equal(root, again);
    }

    // ---- several mounts -------------------------------------------------------------------------

    [Fact]
    public void App0ArchiveResolvesEveryMount()
    {
        var main = Path.Combine(_root, "main-root");
        var addonA = Path.Combine(_root, "addon-a");
        var addonB = Path.Combine(_root, "addon-b");
        App0Archive.Mount(ZArchive.Open(WriteArchive("main.zar", ("eboot.bin", [1]), ("data/x.bin", [1, 2, 3])))!, main);
        App0Archive.MountAddon(ZArchive.Open(WriteArchive("a.zar", ("level/a.bin", [4, 5])))!, addonA);
        App0Archive.MountAddon(ZArchive.Open(WriteArchive("b.zar", ("level/b.bin", [6])))!, addonB);

        Assert.True(App0Archive.TryGetFile(Path.Combine(main, "data", "x.bin"), out var mainSize));
        Assert.Equal(3UL, mainSize);
        Assert.True(App0Archive.TryGetFile(Path.Combine(addonA, "level", "a.bin"), out var sizeA));
        Assert.Equal(2UL, sizeA);
        Assert.True(App0Archive.TryGetFile(Path.Combine(addonB, "level", "b.bin"), out _));
        Assert.False(App0Archive.Exists(Path.Combine(addonA, "level", "b.bin")));
        Assert.False(App0Archive.Exists(Path.Combine(_root, "elsewhere", "a.bin")));
        Assert.True(App0Archive.IsDirectory(Path.Combine(addonB, "level")));
        Assert.True(App0Archive.IsUnderMount(Path.Combine(addonA, "level")));
        Assert.False(App0Archive.IsUnderMount(addonA + "-other"));

        // The main mount stays the default one.
        Assert.Equal(Path.GetFullPath(main), App0Archive.Root);
        Assert.Equal(["data/x.bin", "eboot.bin"], App0Archive.ListAllFiles().Order(StringComparer.Ordinal));

        // A second mount at the same root replaces the first.
        App0Archive.MountAddon(ZArchive.Open(WriteArchive("c.zar", ("level/c.bin", [7])))!, addonA);
        Assert.False(App0Archive.Exists(Path.Combine(addonA, "level", "a.bin")));
        Assert.True(App0Archive.Exists(Path.Combine(addonA, "level", "c.bin")));

        App0Archive.Unmount();
        Assert.False(App0Archive.IsMounted);
        Assert.False(App0Archive.Exists(Path.Combine(addonB, "level", "b.bin")));
    }

    // ---- addcont folders -----------------------------------------------------------------------

    private string MakeAddcontFolder(string addcont, string label, string? paramJson, bool withData = true)
    {
        var folder = Path.Combine(addcont, label);
        Directory.CreateDirectory(Path.Combine(folder, "sce_sys"));
        if (paramJson is not null)
        {
            File.WriteAllText(Path.Combine(folder, "sce_sys", "param.json"), paramJson);
        }

        if (withData)
        {
            File.WriteAllBytes(Path.Combine(folder, "level.bin"), [1]);
        }

        return folder;
    }

    private string MakeGameFolder()
    {
        var game = Path.Combine(_root, "games", "title");
        Directory.CreateDirectory(game);
        var eboot = Path.Combine(game, "eboot.bin");
        File.WriteAllBytes(eboot, [0]);
        return eboot;
    }

    [Fact]
    public void AddcontFolderBesideAGameFolderIsFoundWithItsParamJsonTitle()
    {
        var eboot = MakeGameFolder();
        MakeAddcontFolder(Path.Combine(_root, "games", "addcont"), "EXTRAPACK0000001", DlcParam);

        var found = Assert.Single(AddonPackages.FindFolders(eboot, TitleId, null));
        Assert.Equal("EXTRAPACK0000001", found.Label);
        Assert.Equal("Extra Pack", found.Title);
        Assert.Equal(TitleId, found.TitleId);
        Assert.True(found.HasData);
        Assert.Equal(Path.Combine(_root, "games", "addcont", "EXTRAPACK0000001"), found.Path);
    }

    [Fact]
    public void AddcontFolderOfAnotherTitleIsSkipped()
    {
        var eboot = MakeGameFolder();
        var addcont = Path.Combine(_root, "games", "addcont");
        MakeAddcontFolder(addcont, "MINE", DlcParam);
        MakeAddcontFolder(addcont, "OTHERS", DlcParam.Replace(TitleId, "PPSA09999"));

        Assert.Equal(["MINE"], AddonPackages.FindFolders(eboot, TitleId, null).Select(a => a.Label));
    }

    [Fact]
    public void AddcontFolderWithoutMetadataIsListedAndInvalidLabelsAreNot()
    {
        var eboot = MakeGameFolder();
        var addcont = Path.Combine(_root, "games", "addcont");
        MakeAddcontFolder(addcont, "NOMETA", null, withData: false);
        MakeAddcontFolder(addcont, "bad label!", null);
        MakeAddcontFolder(addcont, "WAYTOOLONGLABEL0123", null);

        var found = Assert.Single(AddonPackages.FindFolders(eboot, TitleId, null));
        Assert.Equal("NOMETA", found.Label);
        Assert.Null(found.Title);
        Assert.False(found.HasData);
    }

    [Fact]
    public void AddcontDirectoryVariableOverridesTheFolderBesideTheGame()
    {
        var eboot = MakeGameFolder();
        MakeAddcontFolder(Path.Combine(_root, "games", "addcont"), "BESIDE", DlcParam);
        var custom = Path.Combine(_root, "custom");
        MakeAddcontFolder(custom, "CUSTOM", DlcParam);

        Assert.Equal(["CUSTOM"], AddonPackages.FindFolders(eboot, TitleId, custom).Select(a => a.Label));
    }

    [Fact]
    public void ImageGameOnlyUsesTheAddcontDirectoryVariable()
    {
        MakeAddcontFolder(Path.Combine(_root, "addcont"), "BESIDE", DlcParam);
        Assert.Empty(AddonPackages.FindFolders(GameImage, TitleId, null));

        var custom = Path.Combine(_root, "custom");
        MakeAddcontFolder(custom, "CUSTOM", DlcParam);
        Assert.Equal(["CUSTOM"], AddonPackages.FindFolders(GameImage, TitleId, custom).Select(a => a.Label));
    }

    private string WriteArchive(string name, params (string Path, byte[] Data)[] files)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, ZArchiveTestWriter.Build(files));
        return path;
    }
}
