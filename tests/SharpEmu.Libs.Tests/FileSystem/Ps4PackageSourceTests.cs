// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text;
using SharpEmu.HLE.FileSystem;
using SharpEmu.HLE.FileSystem.Pkg;
using Xunit;

namespace SharpEmu.Libs.Tests.FileSystem;

// PS4 package source, and the factory that routes .zar and .pkg files, over synthetic packages.
public sealed class Ps4PackageSourceTests
{
    // A deterministic, hard to compress byte pattern.
    private static byte[] Pattern(int length, int seed)
    {
        var bytes = new byte[length];
        new System.Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static byte[] ReadAll(IApp0Source source, string path)
    {
        var node = source.LookUp(path);
        Assert.True(source.IsFile(node), path);
        var bytes = new byte[source.GetFileSize(node)];
        var done = 0;
        while (done < bytes.Length)
        {
            var read = source.Read(node, (ulong)done, bytes.AsSpan(done, Math.Min(777, bytes.Length - done)));
            Assert.True(read > 0);
            done += read;
        }

        return bytes;
    }

    private static string[] Names(IApp0Source source, string directory) =>
        [.. source.GetEntries(source.LookUp(directory)).Select(entry => entry.Name).OrderBy(name => name, StringComparer.Ordinal)];

    private static void WithFile(byte[] bytes, string extension, Action<string> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sharpemu-image-{Guid.NewGuid():N}{extension}");
        try
        {
            File.WriteAllBytes(path, bytes);
            action(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheFactoryDispatchesByExtensionAndMagic()
    {
        WithFile(Pattern(3000, 30), ".bin", path => Assert.False(App0SourceFactory.IsMountableImage(path)));

        var zar = ZArchiveTestWriter.Build([("eboot.bin", new byte[] { 1, 2, 3 })]);
        WithFile(zar, ".zar", path =>
        {
            Assert.True(App0SourceFactory.IsMountableImage(path));
            Assert.True(ZArchiveCache.IsMountablePath(path));
            using var source = App0SourceFactory.Open(path);
            Assert.IsType<ZArchive>(source);
        });

        var ps5 = Ps5PkgTests.BuildSamplePackage().Bytes;
        WithFile(ps5, ".pkg", path =>
        {
            Assert.True(App0SourceFactory.IsMountableImage(path));
            using var source = App0SourceFactory.Open(path);
            Assert.IsType<Ps5PackageSource>(source);
        });

        var ps4 = PkgTests.BuildSyntheticPkg(PkgTests.BuildSyntheticImage(Encoding.ASCII.GetBytes("EBOOT")));
        WithFile(ps4, ".pkg", path =>
        {
            Assert.True(App0SourceFactory.IsMountableImage(path));
            Assert.True(ZArchiveCache.IsMountablePath(path));
            using var source = App0SourceFactory.Open(path);
            Assert.IsType<Ps4PackageSource>(source);
        });

        WithFile("not a package at all"u8.ToArray(), ".pkg", path => Assert.False(App0SourceFactory.IsMountableImage(path)));
        Assert.False(App0SourceFactory.IsMountableImage(null));
        Assert.False(App0SourceFactory.IsMountableImage(Path.Combine(Path.GetTempPath(), $"sharpemu-missing-{Guid.NewGuid():N}.pkg")));
    }

    [Fact]
    public void PackageCacheFoldersNeverCollideWithArchiveOnes()
    {
        var roots = new[] { "g.zar", "g.pkg" }
            .Select(name => ZArchiveCache.GetCacheRoot(Path.Combine("games", name), "cache")).ToArray();
        Assert.Equal(2, roots.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Ps4PackageIsServedWithTheBytesExtractWrites()
    {
        var eboot = Pattern(200_000, 40);
        var sfo = PkgTests.BuildSfo(("CATEGORY", "gd"), ("TITLE", "Synthetic"));
        var pkg = PkgTests.BuildSyntheticPkg(PkgTests.BuildSyntheticImage(eboot), (0x1000, sfo));
        var destination = Path.Combine(Path.GetTempPath(), $"sharpemu-ps4-out-{Guid.NewGuid():N}");
        try
        {
            WithFile(pkg, ".pkg", path =>
            {
                using (var package = PkgPackage.Open(path))
                {
                    package.Extract(destination);
                }

                Assert.True(Ps4PackageSource.IsPackagePath(path));
                Assert.False(Ps5PackageSource.IsPackagePath(path));
                using var source = Ps4PackageSource.Open(path, cacheBytes: 3 * PfscImage.BlockSize);
                Assert.Equal(["eboot.bin", "sce_sys"], Names(source, string.Empty));
                Assert.Equal(["param.sfo"], Names(source, "sce_sys"));
                Assert.Equal(System.IO.File.ReadAllBytes(Path.Combine(destination, "eboot.bin")), ReadAll(source, "eboot.bin"));
                Assert.Equal(eboot, ReadAll(source, "EBOOT.BIN"));
                Assert.Equal(sfo, ReadAll(source, "sce_sys/param.sfo"));

                // Ranges across block edges, from several threads, through a cache smaller than the file.
                var node = source.LookUp("eboot.bin");
                var failures = new System.Collections.Concurrent.ConcurrentBag<int>();
                Parallel.For(0, 24, i =>
                {
                    var offset = (i * 7919) % (eboot.Length - 70_000);
                    var buffer = new byte[70_000];
                    if (source.Read(node, (ulong)offset, buffer) != buffer.Length ||
                        !buffer.AsSpan().SequenceEqual(eboot.AsSpan(offset, buffer.Length)))
                    {
                        failures.Add(i);
                    }
                });
                Assert.Empty(failures);
                Assert.Equal(0, source.Read(node, (ulong)eboot.Length, new byte[4]));
            });
        }
        finally
        {
            if (Directory.Exists(destination))
            {
                Directory.Delete(destination, recursive: true);
            }
        }
    }

    [Fact]
    public void Ps4PatchesAreRefusedWithAMessage()
    {
        var sfo = PkgTests.BuildSfo(("CATEGORY", "gp"), ("TITLE", "Patch"));
        var pkg = PkgTests.BuildSyntheticPkg(PkgTests.BuildSyntheticImage([1]), (0x1000, sfo));
        WithFile(pkg, ".pkg", path =>
        {
            var exception = Assert.Throws<InvalidDataException>(() => App0SourceFactory.Open(path));
            Assert.Contains("not a base game", exception.Message);
        });
    }

    [Fact]
    public void Ps4PackageWithDirectoriesMatchesTheExtractedTree()
    {
        var destination = Path.Combine(Path.GetTempPath(), $"sharpemu-ps4-tree-{Guid.NewGuid():N}");
        try
        {
            WithFile(PkgZarConverterTests.BuildPs4(), ".pkg", path =>
            {
                using (var package = PkgPackage.Open(path))
                {
                    package.Extract(destination);
                }

                using var source = App0SourceFactory.Open(path);
                var expected = Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories)
                    .Select(file => Path.GetRelativePath(destination, file).Replace(Path.DirectorySeparatorChar, '/')).ToList();
                Assert.Contains("data/level0.bin", expected);
                foreach (var relative in expected)
                {
                    Assert.Equal(System.IO.File.ReadAllBytes(Path.Combine(destination, relative)), ReadAll(source, relative));
                }

                Assert.True(source.IsDirectory(source.LookUp("data")));
                Assert.Equal(3, source.GetEntries(source.LookUp("data")).Count);
            });
        }
        finally
        {
            if (Directory.Exists(destination))
            {
                Directory.Delete(destination, recursive: true);
            }
        }
    }
}
