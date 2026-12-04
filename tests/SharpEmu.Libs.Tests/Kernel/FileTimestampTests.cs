// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;

using SharpEmu.HLE;
using SharpEmu.HLE.FileSystem;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.FileSystem;

using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class FileTimestampTests
{
    private const ulong MemoryBase = 0x1_0000_0000;
    private const ulong PathAddress = MemoryBase + 0x100;
    private const ulong TimesAddress = MemoryBase + 0x400;
    private const ulong UnmappedAddress = MemoryBase + 0x10_0000;

    // times[0] is the access time and times[1] the modification time, each seconds and microseconds.
    [Fact]
    public void SetsAccessAndModificationTimes()
    {
        var identity = Guid.NewGuid().ToString("N");
        var mountPoint = $"/utimes-{identity}";
        var hostRoot = Path.Combine(Path.GetTempPath(), $"sharpemu-utimes-{identity}");
        var hostPath = Path.Combine(hostRoot, "SAVE.DAT");
        Directory.CreateDirectory(hostRoot);
        File.WriteAllBytes(hostPath, [1]);
        KernelMemoryCompatExports.RegisterGuestPathMount(mountPoint, hostRoot);
        var memory = new FakeCpuMemory(MemoryBase, 0x1000);
        var context = new CpuContext(memory, Generation.Gen5);
        try
        {
            memory.WriteCString(PathAddress, $"{mountPoint}/SAVE.DAT");
            WriteTimeval(memory, TimesAddress, 1_600_000_000, 250_000);
            WriteTimeval(memory, TimesAddress + 16, 1_700_000_000, 500_000);
            context[CpuRegister.Rdi] = PathAddress;
            context[CpuRegister.Rsi] = TimesAddress;

            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_OK, KernelMemoryCompatExports.KernelUtimes(context));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_600_000_000).AddMilliseconds(250).UtcDateTime,
                File.GetLastAccessTimeUtc(hostPath));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).AddMilliseconds(500).UtcDateTime,
                File.GetLastWriteTimeUtc(hostPath));

            // An unreadable array is a memory fault. A value no timeval holds is invalid and leaves the times alone.
            context[CpuRegister.Rsi] = UnmappedAddress;
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT, KernelMemoryCompatExports.KernelUtimes(context));
            context[CpuRegister.Rsi] = TimesAddress;
            WriteTimeval(memory, TimesAddress, 1_600_000_000, 1_000_000);
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT, KernelMemoryCompatExports.KernelUtimes(context));
            WriteTimeval(memory, TimesAddress, 1_600_000_000, -1);
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT, KernelMemoryCompatExports.KernelUtimes(context));
            WriteTimeval(memory, TimesAddress, long.MaxValue, 0);
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT, KernelMemoryCompatExports.KernelUtimes(context));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).AddMilliseconds(500).UtcDateTime,
                File.GetLastWriteTimeUtc(hostPath));

            // A valid access time beside a bad modification time changes neither: both are checked before either is set.
            // Before 1601 no Windows file time holds it, so there the host's range rejects it too.
            var accessed = File.GetLastAccessTimeUtc(hostPath);
            var written = File.GetLastWriteTimeUtc(hostPath);
            WriteTimeval(memory, TimesAddress, 1_650_000_000, 0);
            WriteTimeval(memory, TimesAddress + 16, 1_650_000_000, 1_000_000);
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT, KernelMemoryCompatExports.KernelUtimes(context));
            Assert.Equal(accessed, File.GetLastAccessTimeUtc(hostPath));
            Assert.Equal(written, File.GetLastWriteTimeUtc(hostPath));
            if (OperatingSystem.IsWindows())
            {
                WriteTimeval(memory, TimesAddress + 16, -12_000_000_000, 0);
                Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT, KernelMemoryCompatExports.KernelUtimes(context));
                Assert.Equal(accessed, File.GetLastAccessTimeUtc(hostPath));
                Assert.Equal(written, File.GetLastWriteTimeUtc(hostPath));
            }

            memory.WriteCString(PathAddress, $"{mountPoint}/MISSING.DAT");
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND, KernelMemoryCompatExports.KernelUtimes(context));

            context[CpuRegister.Rdi] = 0;
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT, KernelMemoryCompatExports.KernelUtimes(context));
        }
        finally
        {
            _ = KernelMemoryCompatExports.UnregisterGuestPathMount(mountPoint);
            Directory.Delete(hostRoot, recursive: true);
        }
    }

    // The read-only mounts hold the game's own files: utimes succeeds and leaves their times as shipped, for a loose
    // file and for an entry that only the mounted archive holds.
    [Fact]
    public void ReadOnlyMountPreservesFileTimes()
    {
        var identity = Guid.NewGuid().ToString("N");
        var looseMount = $"/utimes-ro-{identity}";
        var archiveMount = $"/utimes-zar-{identity}";
        var directory = Path.Combine(Path.GetTempPath(), $"sharpemu-utimes-ro-{identity}");
        var looseRoot = Path.Combine(directory, "loose");
        var archiveRoot = Path.Combine(directory, "archive");
        var loosePath = Path.Combine(looseRoot, "DATA.BIN");
        Directory.CreateDirectory(looseRoot);
        Directory.CreateDirectory(archiveRoot);
        File.WriteAllBytes(loosePath, [1]);
        var shipped = File.GetLastWriteTimeUtc(loosePath);
        var archivePath = Path.Combine(directory, "game.zar");
        File.WriteAllBytes(archivePath, ZArchiveTestWriter.Build([("data/level.bin", new byte[] { 2 })]));
        App0Archive.Mount(ZArchive.Open(archivePath)!, archiveRoot);
        KernelMemoryCompatExports.RegisterGuestPathMount(looseMount, looseRoot, readOnly: true);
        KernelMemoryCompatExports.RegisterGuestPathMount(archiveMount, archiveRoot);
        var memory = new FakeCpuMemory(MemoryBase, 0x1000);
        var context = new CpuContext(memory, Generation.Gen5);
        try
        {
            WriteTimeval(memory, TimesAddress, 1_600_000_000, 0);
            WriteTimeval(memory, TimesAddress + 16, 1_600_000_000, 0);
            context[CpuRegister.Rdi] = PathAddress;
            context[CpuRegister.Rsi] = TimesAddress;

            memory.WriteCString(PathAddress, $"{looseMount}/DATA.BIN");
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_OK, KernelMemoryCompatExports.KernelUtimes(context));
            Assert.Equal(shipped, File.GetLastWriteTimeUtc(loosePath));

            memory.WriteCString(PathAddress, $"{archiveMount}/data/level.bin");
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_OK, KernelMemoryCompatExports.KernelUtimes(context));

            memory.WriteCString(PathAddress, $"{archiveMount}/data/missing.bin");
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND, KernelMemoryCompatExports.KernelUtimes(context));
        }
        finally
        {
            _ = KernelMemoryCompatExports.UnregisterGuestPathMount(looseMount);
            _ = KernelMemoryCompatExports.UnregisterGuestPathMount(archiveMount);
            App0Archive.Unmount();
            Directory.Delete(directory, recursive: true);
        }
    }

    // A blank path names nothing, also while mods are overlaid: the overlay's lookups reject a blank path, and no host
    // exception may reach the guest.
    [Fact]
    public void BlankPathIsNotFoundWithAnOverlay()
    {
        var root = Directory.CreateTempSubdirectory("sharpemu-utimes-blank-").FullName;
        var memory = new FakeCpuMemory(MemoryBase, 0x1000);
        var context = new CpuContext(memory, Generation.Gen5);
        try
        {
            using var overlay = new GameFileOverlay(root, []);
            memory.WriteCString(PathAddress, "   ");
            WriteTimeval(memory, TimesAddress, 1_600_000_000, 0);
            WriteTimeval(memory, TimesAddress + 16, 1_600_000_000, 0);
            context[CpuRegister.Rdi] = PathAddress;
            context[CpuRegister.Rsi] = TimesAddress;
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND, KernelMemoryCompatExports.KernelUtimes(context));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // The two timevals can lie in two mappings that meet between them: each field is read on its own.
    [Fact]
    public void TimestampPairCanSpanAdjacentMappings()
    {
        var identity = Guid.NewGuid().ToString("N");
        var mountPoint = $"/utimes-split-{identity}";
        var hostRoot = Path.Combine(Path.GetTempPath(), $"sharpemu-utimes-split-{identity}");
        var hostPath = Path.Combine(hostRoot, "SAVE.DAT");
        Directory.CreateDirectory(hostRoot);
        File.WriteAllBytes(hostPath, [1]);
        KernelMemoryCompatExports.RegisterGuestPathMount(mountPoint, hostRoot);
        var low = new FakeCpuMemory(MemoryBase, 0x1000);
        var high = new FakeCpuMemory(MemoryBase + 0x1000, 0x1000);
        var context = new CpuContext(new SplitCpuMemory(low, high), Generation.Gen5);
        const ulong times = MemoryBase + 0x1000 - 16;
        try
        {
            low.WriteCString(PathAddress, $"{mountPoint}/SAVE.DAT");
            WriteTimeval(low, times, 1_600_000_000, 0);
            WriteTimeval(high, times + 16, 1_700_000_000, 0);
            context[CpuRegister.Rdi] = PathAddress;
            context[CpuRegister.Rsi] = times;

            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_OK, KernelMemoryCompatExports.KernelUtimes(context));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_600_000_000).UtcDateTime, File.GetLastAccessTimeUtc(hostPath));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).UtcDateTime, File.GetLastWriteTimeUtc(hostPath));
        }
        finally
        {
            _ = KernelMemoryCompatExports.UnregisterGuestPathMount(mountPoint);
            Directory.Delete(hostRoot, recursive: true);
        }
    }

    // A directory only a mod supplies takes its times where stat reads them, in the mod's folder; the game folder has
    // no such directory to set.
    [Fact]
    public void UpdatesDirectoryTimesInTheModFolder()
    {
        var identity = Guid.NewGuid().ToString("N");
        var mountPoint = $"/utimes-mod-{identity}";
        var directory = Path.Combine(Path.GetTempPath(), $"sharpemu-utimes-mod-{identity}");
        var gameRoot = Path.Combine(directory, "game");
        var modRoot = Path.Combine(directory, "mod");
        var modDirectory = Path.Combine(modRoot, "EXTRA");
        Directory.CreateDirectory(gameRoot);
        Directory.CreateDirectory(modDirectory);
        File.WriteAllBytes(Path.Combine(modDirectory, "file.bin"), [1]);
        KernelMemoryCompatExports.RegisterGuestPathMount(mountPoint, gameRoot);
        var memory = new FakeCpuMemory(MemoryBase, 0x1000);
        var context = new CpuContext(memory, Generation.Gen5);
        try
        {
            using var overlay = new GameFileOverlay(gameRoot, [modRoot]);
            memory.WriteCString(PathAddress, $"{mountPoint}/EXTRA");
            WriteTimeval(memory, TimesAddress, 1_600_000_000, 0);
            WriteTimeval(memory, TimesAddress + 16, 1_700_000_000, 0);
            context[CpuRegister.Rdi] = PathAddress;
            context[CpuRegister.Rsi] = TimesAddress;

            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_OK, KernelMemoryCompatExports.KernelUtimes(context));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_600_000_000).UtcDateTime, Directory.GetLastAccessTimeUtc(modDirectory));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).UtcDateTime, Directory.GetLastWriteTimeUtc(modDirectory));
            Assert.False(Directory.Exists(Path.Combine(gameRoot, "EXTRA")));
        }
        finally
        {
            _ = KernelMemoryCompatExports.UnregisterGuestPathMount(mountPoint);
            Directory.Delete(directory, recursive: true);
        }
    }

    // Every second a DateTime holds is a time, the last one of year 9999 too; microseconds stay below a second; and a time
    // before 1601 is one only where the host records it (not on Windows).
    [Fact]
    public void TimestampConversionCoversTheHostFileTimeRange()
    {
        var last = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
        Assert.True(KernelMemoryCompatExports.TryConvertUtimesTimeval(last, 999_999, out var latest));
        Assert.Equal(new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(9_999_990), latest);
        Assert.False(KernelMemoryCompatExports.TryConvertUtimesTimeval(last + 1, 0, out _));
        Assert.False(KernelMemoryCompatExports.TryConvertUtimesTimeval(0, 1_000_000, out _));
        Assert.False(KernelMemoryCompatExports.TryConvertUtimesTimeval(0, -1, out _));
        Assert.True(KernelMemoryCompatExports.TryConvertUtimesTimeval(0, 0, out var epoch));
        Assert.Equal(DateTime.UnixEpoch, epoch);
        Assert.Equal(!OperatingSystem.IsWindows(), KernelMemoryCompatExports.TryConvertUtimesTimeval(-12_000_000_000, 0, out _));
    }

    // Two separately mapped regions back to back: a read across their seam fails, as between two guest mappings.
    private sealed class SplitCpuMemory(FakeCpuMemory low, FakeCpuMemory high) : ICpuMemory
    {
        public bool TryRead(ulong virtualAddress, Span<byte> destination) =>
            low.TryRead(virtualAddress, destination) || high.TryRead(virtualAddress, destination);

        public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source) =>
            low.TryWrite(virtualAddress, source) || high.TryWrite(virtualAddress, source);
    }

    private static void WriteTimeval(FakeCpuMemory memory, ulong address, long seconds, long microseconds)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, seconds);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[8..], microseconds);
        Assert.True(memory.TryWrite(address, bytes));
    }
}
