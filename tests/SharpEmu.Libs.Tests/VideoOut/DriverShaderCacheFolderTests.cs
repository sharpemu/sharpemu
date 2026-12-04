// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed class DriverShaderCacheFolderTests
{
    [Fact]
    public void TheGameFolderIsGivenByDefaultUnlessSwitchedOffOrAPathIsSet()
    {
        Assert.Equal("cache/seed.bin.driver", DriverShaderCacheFolder.Resolve(null, null, "cache/seed.bin"));
        Assert.Equal("cache/seed.bin.driver", DriverShaderCacheFolder.Resolve("1", "", "cache/seed.bin"));
        Assert.Null(DriverShaderCacheFolder.Resolve("0", null, "cache/seed.bin"));
        // A path the user or a runner set is kept.
        Assert.Null(DriverShaderCacheFolder.Resolve(null, "elsewhere", "cache/seed.bin"));
    }

    // The folder's budget is raised from the driver's default (about 1 GiB) to 10 GiB in every process that uses it, unless
    // the user or a runner set one.
    [Fact]
    public void TheFolderGetsATenGibibyteLimitUnlessOneIsSet()
    {
        Assert.Equal("10737418240", DriverShaderCacheFolder.ResolveSize(null));
        Assert.Equal("10737418240", DriverShaderCacheFolder.ResolveSize(""));
        Assert.Null(DriverShaderCacheFolder.ResolveSize("1048576"));
    }

    // A folder earlier sessions left empty gives the driver back its default folder only when the folder was chosen
    // automatically: the explicit switch keeps the game's folder, so an interrupted first session does not lose it.
    [Fact]
    public void AnEmptyFolderFallsBackToTheDriverDefaultOnlyWhenChosenAutomatically()
    {
        Assert.True(DriverShaderCacheFolder.UsesDriverDefault(null, usedBefore: true, fileCount: 0));
        Assert.True(DriverShaderCacheFolder.UsesDriverDefault("", usedBefore: true, fileCount: 0));
        Assert.False(DriverShaderCacheFolder.UsesDriverDefault("1", usedBefore: true, fileCount: 0));
        Assert.False(DriverShaderCacheFolder.UsesDriverDefault(null, usedBefore: false, fileCount: 0));
        Assert.False(DriverShaderCacheFolder.UsesDriverDefault(null, usedBefore: true, fileCount: 3));
    }

    [Fact]
    public void TheSwitchDoesNotChangeTranslationKeys() =>
        Assert.DoesNotContain("SHARPEMU_DRIVER_CACHE_FOLDER", TranslationDiskCache.KeyedVariables);
}
