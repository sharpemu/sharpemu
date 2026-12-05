// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Text;
using SharpEmu.HLE.FileSystem;
using SharpEmu.HLE.FileSystem.Images;
using SharpEmu.HLE.FileSystem.Pkg;
using Xunit;
using static SharpEmu.Libs.Tests.FileSystem.DiskImageBuilders;

namespace SharpEmu.Libs.Tests.FileSystem;

// exFAT and PS4 package sources, over synthetic images.
public sealed class DiskImageSourceTests
{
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

    private static ExfatImageSource OpenExfat(byte[] image) => new("test.exfat", new MemoryImageReader(image));

    // ---- exFAT ---------------------------------------------------------------------------------

    [Fact]
    public void ExfatListsLooksUpAndReadsContiguousFragmentedAndNestedFiles()
    {
        var eboot = Pattern(5000, 1);
        var scattered = Pattern(9000, 2);
        var nested = Pattern(1500, 3);
        var image = BuildExfat(
            FileItem("eboot.bin", eboot),
            FileItem("data.bin", scattered, fragmented: true),
            DirItem("sce_sys", FileItem("param.json", Utf8("{\"titleId\":\"PPSA00001\"}"))),
            DirItem("Media", DirItem("Sub", FileItem("deep.dat", nested))),
            FileItem("empty.txt", []));
        using var source = OpenExfat(image);

        Assert.Equal(["Media", "data.bin", "eboot.bin", "empty.txt", "sce_sys"], Names(source, string.Empty));
        Assert.Equal((ulong)eboot.Length, source.GetFileSize(source.LookUp("eboot.bin")));
        Assert.True(source.IsDirectory(source.LookUp("sce_sys")));
        Assert.True(source.IsDirectory(source.LookUp(string.Empty)));
        Assert.Equal(IApp0Source.InvalidNode, source.LookUp("missing.bin"));
        Assert.Equal(IApp0Source.InvalidNode, source.LookUp("eboot.bin/child"));

        Assert.Equal(eboot, ReadAll(source, "eboot.bin"));
        Assert.Equal(scattered, ReadAll(source, "DATA.BIN"));
        Assert.Equal(nested, ReadAll(source, "media\\sub/Deep.Dat"));
        Assert.Equal("{\"titleId\":\"PPSA00001\"}", Encoding.UTF8.GetString(ReadAll(source, "SCE_SYS/param.json")));
        Assert.Equal(0ul, source.GetFileSize(source.LookUp("empty.txt")));
    }

    [Fact]
    public void ExfatReadsAnyRangeOfAFragmentedFileAndClipsAtTheEnd()
    {
        var data = Pattern(9000, 4);
        using var source = OpenExfat(BuildExfat(FileItem("data.bin", data, fragmented: true)));
        var node = source.LookUp("data.bin");

        foreach (var (offset, length) in new[] { (0, 10), (1020, 10), (1024, 1024), (900, 3000), (8990, 100), (0, 9000) })
        {
            var buffer = new byte[length];
            var read = source.Read(node, (ulong)offset, buffer);
            Assert.Equal(Math.Min(length, data.Length - offset), read);
            Assert.True(data.AsSpan(offset, read).SequenceEqual(buffer.AsSpan(0, read)));
        }

        Assert.Equal(0, source.Read(node, 9000, new byte[8]));
        Assert.Equal(0, source.Read(node, 123456, new byte[8]));
    }

    [Fact]
    public void ExfatJoinsLongNamesAndSkipsDeletedAndNonFileEntries()
    {
        var longName = "a_rather_long_file_name_over_thirty_chars.bin";
        var bytes = Pattern(300, 5);
        using var source = OpenExfat(BuildExfat(
            FileItem("gone.bin", Pattern(100, 6), deleted: true),
            FileItem(longName, bytes),
            FileItem("exactly15chars.x", bytes),
            FileItem("unicode-\u00E9\u4E2D.txt", bytes)));

        Assert.Equal(
            [longName, "exactly15chars.x", "unicode-\u00E9\u4E2D.txt"],
            Names(source, string.Empty).OrderBy(name => name, StringComparer.Ordinal).ToArray()
                .Where(name => name != "gone.bin").ToArray().OrderBy(name => name.Length > 0 ? name[0] : ' ').ToArray()
                .OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.Equal(IApp0Source.InvalidNode, source.LookUp("gone.bin"));
        Assert.Equal(bytes, ReadAll(source, longName.ToUpperInvariant()));
        Assert.Equal(bytes, ReadAll(source, "UNICODE-\u00C9\u4E2D.TXT".ToLowerInvariant()));
    }

    [Fact]
    public void ExfatBytesPastValidDataLengthReadAsZero()
    {
        var data = Pattern(3000, 7);
        using var source = OpenExfat(BuildExfat(FileItem("partial.bin", data, valid: 1500)));
        var node = source.LookUp("partial.bin");

        Assert.Equal(3000ul, source.GetFileSize(node));
        var read = ReadAll(source, "partial.bin");
        Assert.True(data.AsSpan(0, 1500).SequenceEqual(read.AsSpan(0, 1500)));
        Assert.All(read.AsSpan(1500).ToArray(), b => Assert.Equal(0, b));

        // A read that straddles the boundary.
        var window = new byte[200];
        Assert.Equal(200, source.Read(node, 1400, window));
        Assert.True(data.AsSpan(1400, 100).SequenceEqual(window.AsSpan(0, 100)));
        Assert.All(window[100..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void ExfatDirectoriesSpanningSeveralClustersAreFollowedThroughTheFat()
    {
        var files = Enumerable.Range(0, 70).Select(i => FileItem($"file{i:D3}.dat", Pattern(10 + i, i))).ToArray();
        using var source = OpenExfat(BuildExfat(DirItem("many", files)));

        Assert.Equal(70, source.GetEntries(source.LookUp("many")).Count);
        Assert.Equal(Pattern(10 + 69, 69), ReadAll(source, "many/file069.dat"));
    }

    [Fact]
    public void ExfatRejectsAnythingThatIsNotAVolume()
    {
        Assert.Throws<InvalidDataException>(() => OpenExfat(new byte[4096]));
        Assert.Throws<InvalidDataException>(() => OpenExfat([1, 2, 3]));

        var good = BuildExfat(FileItem("a", [1]));
        var badGeometry = (byte[])good.Clone();
        badGeometry[108] = 40;
        Assert.Throws<InvalidDataException>(() => OpenExfat(badGeometry));
        var badRoot = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badRoot.AsSpan(96), 99999);
        Assert.Throws<InvalidDataException>(() => OpenExfat(badRoot));
        Assert.Throws<InvalidDataException>(() => OpenExfat(good.AsSpan(0, 8192).ToArray()));
    }

    [Fact]
    public void ExfatCorruptChainsFailInsteadOfLooping()
    {
        var image = BuildExfat(FileItem("data.bin", Pattern(5000, 9), fragmented: true));
        // Make every cluster of the volume point at itself.
        for (var cluster = 3; cluster < 40; cluster++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(24 * 512 + cluster * 4), (uint)cluster);
        }

        using var source = OpenExfat(image);
        Assert.Throws<InvalidDataException>(() => source.Read(source.LookUp("data.bin"), 0, new byte[5000]));
    }

    // ---- game root -----------------------------------------------------------------------------

    [Fact]
    public void AGameInsideOneTopLevelFolderIsServedFromThatFolder()
    {
        var image = BuildExfat(DirItem("PPSA12345", FileItem("eboot.bin", [1, 2, 3]), DirItem("sce_sys", FileItem("param.json", [4]))));
        using var source = GameRootSource.Normalize(OpenExfat(image));

        Assert.True(source.IsFile(source.LookUp("eboot.bin")));
        Assert.True(source.IsFile(source.LookUp("sce_sys/param.json")));
        Assert.Equal(["eboot.bin", "sce_sys"], Names(source, string.Empty));
        Assert.Equal([1, 2, 3], ReadAll(source, "ESBOOT.BIN".Replace("S", string.Empty)));
        Assert.Equal(IApp0Source.InvalidNode, source.LookUp("PPSA12345"));
    }

    [Fact]
    public void AGameAtTheRootOrWithSeveralCandidateFoldersIsLeftAlone()
    {
        using (var atRoot = GameRootSource.Normalize(OpenExfat(BuildExfat(FileItem("eboot.bin", [1]), DirItem("Other", FileItem("eboot.bin", [2]))))))
        {
            Assert.Equal([1], ReadAll(atRoot, "eboot.bin"));
        }

        using var ambiguous = GameRootSource.Normalize(OpenExfat(BuildExfat(
            DirItem("A", FileItem("eboot.bin", [1])), DirItem("B", FileItem("eboot.bin", [2])))));
        Assert.False(ambiguous.IsFile(ambiguous.LookUp("eboot.bin")));
        Assert.Equal(["A", "B"], Names(ambiguous, string.Empty));

        using var none = GameRootSource.Normalize(OpenExfat(BuildExfat(DirItem("A", FileItem("readme.txt", [1])))));
        Assert.Equal(["A"], Names(none, string.Empty));
    }

    // ---- factory -------------------------------------------------------------------------------

    [Fact]
    public void TheFactoryDispatchesByExtensionAndMagic()
    {
        var exfat = BuildExfat(FileItem("eboot.bin", Pattern(3000, 30)), DirItem("sce_sys", FileItem("param.json", Utf8("{}"))));
        WithFile(exfat, ".exfat", path =>
        {
            Assert.True(App0SourceFactory.IsMountableImage(path));
            Assert.True(ZArchiveCache.IsMountablePath(path));
            using var source = App0SourceFactory.Open(path);
            Assert.IsType<ExfatImageSource>(source);
            Assert.True(source.IsFile(source.LookUp("eboot.bin")));
        });
        WithFile(exfat, ".bin", path => Assert.False(App0SourceFactory.IsMountableImage(path)));

        var zar = ZArchiveTestWriter.Build([("eboot.bin", new byte[] { 1, 2, 3 })]);
        WithFile(zar, ".zar", path =>
        {
            Assert.True(App0SourceFactory.IsMountableImage(path));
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
            using var source = App0SourceFactory.Open(path);
            Assert.IsType<Ps4PackageSource>(source);
        });

        WithFile("not a package at all"u8.ToArray(), ".pkg", path => Assert.False(App0SourceFactory.IsMountableImage(path)));
        Assert.False(App0SourceFactory.IsMountableImage(null));
        Assert.False(App0SourceFactory.IsMountableImage(Path.Combine(Path.GetTempPath(), $"sharpemu-missing-{Guid.NewGuid():N}.exfat")));
    }

    [Fact]
    public void ADiskImageThatIsNotOneFailsWithAMessage()
    {
        WithFile(new byte[10_000], ".exfat", path =>
        {
            Assert.True(App0SourceFactory.IsMountableImage(path));
            var exception = Assert.Throws<InvalidDataException>(() => App0SourceFactory.Open(path));
            Assert.Contains("cannot be mounted", exception.Message);
        });
    }

    [Fact]
    public void ImageCacheFoldersNeverCollideAcrossFormats()
    {
        var roots = new[] { "g.zar", "g.pkg", "g.exfat" }
            .Select(name => ZArchiveCache.GetCacheRoot(Path.Combine("C:\\games", name), "C:\\cache")).ToArray();
        Assert.Equal(3, roots.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void LibraryMetadataIsExtractedFromADiskImage()
    {
        var exfat = BuildExfat(
            FileItem("eboot.bin", [1]),
            DirItem("sce_sys", FileItem("param.json", Utf8("{\"titleId\":\"PPSA00555\"}")), FileItem("icon0.png", [8, 8, 8])));
        var cacheParent = Directory.CreateTempSubdirectory("sharpemu-img-cache-").FullName;
        try
        {
            WithFile(exfat, ".exfat", path =>
            {
                var root = ZArchiveCache.ExtractMetadata(path, cacheParent);
                Assert.Equal(ZArchiveCache.GetCacheRoot(path, cacheParent), root);
                Assert.EndsWith("-exfat", root);
                Assert.Equal("{\"titleId\":\"PPSA00555\"}", System.IO.File.ReadAllText(Path.Combine(root!, "sce_sys", "param.json")));
                Assert.Equal([8, 8, 8], System.IO.File.ReadAllBytes(Path.Combine(root!, "sce_sys", "icon0.png")));
                Assert.False(System.IO.File.Exists(Path.Combine(root!, "eboot.bin")));
            });
        }
        finally
        {
            Directory.Delete(cacheParent, recursive: true);
        }
    }

    // ---- PS4 package ---------------------------------------------------------------------------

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
            Assert.Contains("is a game patch", exception.Message);
            Assert.Contains("base game", exception.Message);
            Assert.DoesNotContain("installed", exception.Message);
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
