// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Ampr;
using Xunit;

namespace SharpEmu.Libs.Tests.Ampr;

// AmprFileRegistry is process-global static state, so the classes that index
// or clear it must not run concurrently with each other.
[Collection("AmprFileRegistry")]
public class AmprFileRegistryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveCollidingPaths_PreservesBothHandles(bool reverseOrder)
    {
        AmprFileRegistry.ClearForTests();
        const string firstPath = "$/assets/bce5a816.bin";
        const string secondPath = "$/assets/1b9e7058.bin";
        Assert.Equal(AmprFileRegistry.ComputeFileId(firstPath), AmprFileRegistry.ComputeFileId(secondPath));
        var firstHost = Path.Combine(Path.GetTempPath(), "apr-first.bin");
        var secondHost = Path.Combine(Path.GetTempPath(), "apr-second.bin");
        if (reverseOrder)
            AmprFileRegistry.Register(secondPath, secondHost);
        var firstId = AmprFileRegistry.Register(firstPath, firstHost);
        var secondId = AmprFileRegistry.Register(secondPath, secondHost);
        Assert.NotEqual(firstId, secondId);
        Assert.NotEqual(uint.MaxValue, firstId);
        Assert.True(AmprFileRegistry.TryGetHostPath(firstId, out var firstResult));
        Assert.True(AmprFileRegistry.TryGetHostPath(secondId, out var secondResult));
        Assert.Equal(firstHost, firstResult);
        Assert.Equal(secondHost, secondResult);
        Assert.Equal(firstId, AmprFileRegistry.Register(firstPath, firstHost));
        Assert.False(AmprFileRegistry.TryGetHostPath(AmprFileRegistry.ComputeFileId(firstPath), out _));
        AmprFileRegistry.RegisterApp0RelativeForTests("assets/1b9e7058.bin", secondHost);
        Assert.True(AmprFileRegistry.TryGetHostPath(firstId, out firstResult));
        Assert.Equal(firstHost, firstResult);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GuestPathSpellingOwnsIdOverCompatibilityAlias(bool reverseOrder)
    {
        // Demon's Souls: the cooked "/app0/" id of this animation collides with
        // the emulator-only "app0/" alias of an unrelated texture.
        AmprFileRegistry.ClearForTests();
        const string animation = "characters/c0000_main/animation/a202/_cmn/bp202_weapontakeoutrightshoulder_run.cani";
        const string texture = "parts/m_8120_ancientking/textures/_ps5/hd_m_8120_ancientking_mud_nml.chunk0.ctxc";
        var cookedId = AmprFileRegistry.ComputeFileId("/app0/" + animation);
        Assert.Equal(cookedId, AmprFileRegistry.ComputeFileId("app0/" + texture));
        var animationHost = Path.Combine(Path.GetTempPath(), "apr-animation.cani");
        var textureHost = Path.Combine(Path.GetTempPath(), "apr-texture.ctxc");

        if (reverseOrder)
        {
            AmprFileRegistry.RegisterApp0RelativeForTests(texture, textureHost);
            AmprFileRegistry.RegisterApp0RelativeForTests(animation, animationHost);
        }
        else
        {
            AmprFileRegistry.RegisterApp0RelativeForTests(animation, animationHost);
            AmprFileRegistry.RegisterApp0RelativeForTests(texture, textureHost);
        }

        Assert.True(AmprFileRegistry.TryGetHostPath(cookedId, out var resolved));
        Assert.Equal(animationHost, resolved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TitleResolvedPathKeepsIdAgainstLaterCollidingAlias(bool aliasFirst)
    {
        AmprFileRegistry.ClearForTests();
        const string firstPath = "$/assets/bce5a816.bin";
        const string secondRelative = "assets/1b9e7058.bin";
        var firstHost = Path.Combine(Path.GetTempPath(), "apr-first.bin");
        var secondHost = Path.Combine(Path.GetTempPath(), "apr-second.bin");

        if (aliasFirst)
            AmprFileRegistry.RegisterApp0RelativeForTests(secondRelative, secondHost);
        var id = AmprFileRegistry.RegisterAprResolvedPath(firstPath, firstHost);
        AmprFileRegistry.RegisterApp0RelativeForTests(secondRelative, secondHost);

        Assert.True(AmprFileRegistry.TryGetHostPath(id, out var resolved));
        Assert.Equal(firstHost, resolved);
    }

    [Fact]
    public void AprResolve_UniquePath_ReturnsLow24BitsOfGuestPathHash()
    {
        AmprFileRegistry.ClearForTests();
        const string guestPath = "/app0/levels/m08_tutorial/a.cmsh";
        var host = Path.Combine(Path.GetTempPath(), "apr-unique.bin");

        var id = AmprFileRegistry.RegisterAprResolvedPath(guestPath, host);

        Assert.Equal(AmprFileRegistry.ComputeFileId(guestPath) & 0x00FFFFFFu, id);
        Assert.Equal(id, AmprFileRegistry.RegisterAprResolvedPath(guestPath, host));
        Assert.True(AmprFileRegistry.TryGetHostPath(id, out var result));
        Assert.Equal(host, result);
        // The cooked 31-bit spelling still reaches the file through the alias index.
        Assert.True(AmprFileRegistry.TryGetHostPath(AmprFileRegistry.ComputeFileId(guestPath), out result));
        Assert.Equal(host, result);
    }

    [Fact]
    public void AprResolve_HorizonStreamPath_FitsTheGame24BitField()
    {
        // Horizon Zero Dawn Remastered reads .core.stream files with id & 0xFFFFFF;
        // this path hashes to 0x5D990A3F on 31 bits.
        AmprFileRegistry.ClearForTests();
        const string guestPath = "/app0/localcacheps5/package/package.32.00.core.stream";
        Assert.Equal(0x5D990A3Fu, AmprFileRegistry.ComputeFileId(guestPath));
        var host = Path.Combine(Path.GetTempPath(), "apr-horizon.stream");

        var id = AmprFileRegistry.RegisterAprResolvedPath(guestPath, host);

        Assert.Equal(0x00990A3Fu, id);
        Assert.True(AmprFileRegistry.TryGetHostPath(id & 0x00FFFFFFu, out var result));
        Assert.Equal(host, result);
    }

    [Fact]
    public void AprResolve_PathsSharingLow24Bits_GetDistinctIds()
    {
        AmprFileRegistry.ClearForTests();
        var (firstPath, secondPath) = FindLow24Collision();
        var firstHost = Path.Combine(Path.GetTempPath(), "apr-low24-first.bin");
        var secondHost = Path.Combine(Path.GetTempPath(), "apr-low24-second.bin");

        var firstId = AmprFileRegistry.RegisterAprResolvedPath(firstPath, firstHost);
        var secondId = AmprFileRegistry.RegisterAprResolvedPath(secondPath, secondHost);

        Assert.NotEqual(firstId, secondId);
        Assert.True(firstId <= 0x00FFFFFFu);
        Assert.True(secondId <= 0x00FFFFFFu);
        Assert.True(AmprFileRegistry.TryGetHostPath(firstId, out var firstResult));
        Assert.True(AmprFileRegistry.TryGetHostPath(secondId, out var secondResult));
        Assert.Equal(firstHost, firstResult);
        Assert.Equal(secondHost, secondResult);
        Assert.Equal(secondId, AmprFileRegistry.RegisterAprResolvedPath(secondPath, secondHost));
    }

    private static (string First, string Second) FindLow24Collision()
    {
        var seen = new Dictionary<uint, string>();
        for (var i = 0; ; i++)
        {
            var path = $"/app0/collide/{i:x8}.bin";
            var low = AmprFileRegistry.ComputeFileId(path) & 0x00FFFFFFu;
            if (seen.TryGetValue(low, out var other))
                return (other, path);
            seen.Add(low, path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AprResolve_CollidingPaths_ReadTheirOwnFiles(bool indexFirst)
    {
        AmprFileRegistry.ClearForTests();
        const string firstPath = "$/assets/bce5a816.bin";
        const string secondPath = "$/assets/1b9e7058.bin";
        var firstHost = Path.Combine(Path.GetTempPath(), "apr-first.bin");
        var secondHost = Path.Combine(Path.GetTempPath(), "apr-second.bin");
        if (indexFirst)
        {
            AmprFileRegistry.RegisterApp0RelativeForTests("assets/bce5a816.bin", firstHost);
            AmprFileRegistry.RegisterApp0RelativeForTests("assets/1b9e7058.bin", secondHost);
        }

        var firstId = AmprFileRegistry.RegisterAprResolvedPath(firstPath, firstHost);
        var secondId = AmprFileRegistry.RegisterAprResolvedPath(secondPath, secondHost);
        // A later alias publish of the partner must not re-poison either id.
        AmprFileRegistry.RegisterApp0RelativeForTests("assets/1b9e7058.bin", secondHost);

        Assert.NotEqual(firstId, secondId);
        Assert.True(AmprFileRegistry.TryGetHostPath(firstId, out var firstResult));
        Assert.True(AmprFileRegistry.TryGetHostPath(secondId, out var secondResult));
        Assert.Equal(firstHost, firstResult);
        Assert.Equal(secondHost, secondResult);
    }

    [Fact]
    public void ComputeFileId_matches_utf8_fnv1a()
    {
        const string relative = "CoreData/foo/bar.bin";
        Assert.Equal(FnvUtf8("$/" + relative), AmprFileRegistry.ComputeFileId("$/" + relative));
        Assert.Equal(FnvUtf8("/app0/" + relative), AmprFileRegistry.ComputeFileId("/app0/" + relative));
        Assert.Equal(FnvUtf8("app0/" + relative), AmprFileRegistry.ComputeFileId("app0/" + relative));
        Assert.Equal(FnvUtf8(relative), AmprFileRegistry.ComputeFileId(relative));
    }

    [Fact]
    public void RegisterApp0Relative_publishes_same_ids_as_string_hashes()
    {
        AmprFileRegistry.ClearForTests();
        const string relative = "misc/loadouts/test.txt";
        var host = Path.Combine(Path.GetTempPath(), "sharpemu-ampr-test", relative);
        AmprFileRegistry.RegisterApp0RelativeForTests(relative, host);

        Assert.True(AmprFileRegistry.TryGetHostPath(
            AmprFileRegistry.ComputeFileId("$/" + relative), out var a));
        Assert.True(AmprFileRegistry.TryGetHostPath(
            AmprFileRegistry.ComputeFileId("/app0/" + relative), out var b));
        Assert.True(AmprFileRegistry.TryGetHostPath(
            AmprFileRegistry.ComputeFileId("app0/" + relative), out var c));
        Assert.True(AmprFileRegistry.TryGetHostPath(
            AmprFileRegistry.ComputeFileId(relative), out var d));
        Assert.Equal(host, a);
        Assert.Equal(host, b);
        Assert.Equal(host, c);
        Assert.Equal(host, d);
    }

    [Fact]
    public void Register_publishes_all_app0_path_aliases()
    {
        AmprFileRegistry.ClearForTests();
        const string relative = "scripts/cp11/cp11main.script";
        var host = Path.Combine(Path.GetTempPath(), "sharpemu-ampr-test2", relative);
        AmprFileRegistry.Register("$/" + relative, host);

        Assert.True(AmprFileRegistry.TryGetHostPath(
            AmprFileRegistry.ComputeFileId("$/" + relative), out var a));
        Assert.True(AmprFileRegistry.TryGetHostPath(
            AmprFileRegistry.ComputeFileId("/app0/" + relative), out var b));
        Assert.True(AmprFileRegistry.TryGetHostPath(
            AmprFileRegistry.ComputeFileId("app0/" + relative), out var c));
        Assert.True(AmprFileRegistry.TryGetHostPath(
            AmprFileRegistry.ComputeFileId(relative), out var d));
        Assert.Equal(host, a);
        Assert.Equal(host, b);
        Assert.Equal(host, c);
        Assert.Equal(host, d);
    }

    [Fact]
    public void App0_index_cache_keeps_files_that_differ_only_by_case()
    {
        var root = Path.Combine(Path.GetTempPath(), "sharpemu-ampr-case-" + Guid.NewGuid().ToString("N"));
        var cacheDir = Path.Combine(root, "..", "sharpemu-ampr-cache-" + Guid.NewGuid().ToString("N"));
        var upper = Path.Combine(root, "data", "ASSET.bin");
        var lower = Path.Combine(root, "data", "asset.bin");
        var previousCacheDir = Environment.GetEnvironmentVariable("SHARPEMU_AMPR_INDEX_CACHE");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "sce_sys"));
            Directory.CreateDirectory(Path.Combine(root, "data"));
            File.WriteAllText(Path.Combine(root, "sce_sys", "param.json"), "{}");
            File.WriteAllBytes(upper, [1, 2, 3]);
            if (File.Exists(lower))
            {
                // Case-insensitive host: the two names are one file, so there is
                // nothing for an ignore-case index to lose.
                return;
            }

            File.WriteAllBytes(lower, [4, 5, 6]);
            Environment.SetEnvironmentVariable("SHARPEMU_AMPR_INDEX_CACHE", cacheDir);

            var normalizedRoot = Path.GetFullPath(root);
            var expectedUpper = Path.Combine(normalizedRoot, "data", "ASSET.bin");
            var expectedLower = Path.Combine(normalizedRoot, "data", "asset.bin");

            // Fresh tree walk, which also writes the on-disk index cache.
            AmprFileRegistry.ClearForTests();
            AmprFileRegistry.EnsureApp0Indexed(root);
            AssertResolves(expectedUpper, expectedLower);

            // Second boot: served from the cache the walk just wrote.
            AmprFileRegistry.ClearForTests();
            AmprFileRegistry.EnsureApp0Indexed(root);
            AssertResolves(expectedUpper, expectedLower);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHARPEMU_AMPR_INDEX_CACHE", previousCacheDir);
            AmprFileRegistry.ClearForTests();
            TryDeleteDirectory(cacheDir);
            TryDeleteDirectory(root);
        }

        static void AssertResolves(string expectedUpper, string expectedLower)
        {
            Assert.True(
                AmprFileRegistry.TryGetHostPath(
                    AmprFileRegistry.ComputeFileId("$/data/ASSET.bin"), out var actualUpper),
                "data/ASSET.bin is missing from the app0 index.");
            Assert.True(
                AmprFileRegistry.TryGetHostPath(
                    AmprFileRegistry.ComputeFileId("$/data/asset.bin"), out var actualLower),
                "data/asset.bin is missing from the app0 index.");
            Assert.Equal(expectedUpper, actualUpper);
            Assert.Equal(expectedLower, actualLower);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
            // Temp cleanup is best-effort.
        }
    }

    private static uint FnvUtf8(string text)
    {
        const uint offset = 2166136261;
        const uint prime = 16777619;
        var hash = offset;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(text))
        {
            hash ^= b;
            hash *= prime;
        }

        return hash & 0x7fffffff;
    }
}
