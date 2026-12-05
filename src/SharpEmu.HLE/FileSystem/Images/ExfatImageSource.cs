// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace SharpEmu.HLE.FileSystem.Images;

// A raw exFAT volume read in place, read-only, following Microsoft's public exFAT specification:
// boot sector, FAT chains, the NoFatChain flag of contiguous files and directory entry sets
// (File 0x85, Stream Extension 0xC0, File Name 0xC1 holding UTF-16). Directories load the first
// time they are looked at; a file's cluster chain is built the first time it is read. Names compare
// without case, by ordinal comparison (the volume's up-case table is not applied).
public sealed class ExfatImageSource : TreeApp0Source
{
    private const int BootSectorBytes = 512;
    private const int EntryBytes = 32;
    private const uint FirstDataCluster = 2;
    private const uint ChainEnd = 0xFFFFFFF8;
    private const long MaxDirectoryBytes = 64L << 20;
    private const ushort AttributeDirectory = 0x10;

    private readonly IImageReader _image;
    private readonly long _clusterSize;
    private readonly long _heapOffset;
    private readonly long _fatOffset;
    private readonly long _fatBytes;
    private readonly uint _clusterCount;

    // Where a file or directory lives: its first cluster and whether the volume stores it without
    // FAT entries (contiguous). Valid is the length that holds real data; the rest reads as zero.
    private sealed class Extent(uint first, long length, long valid, bool contiguous)
    {
        public uint First { get; } = first;

        public long Length { get; } = length;

        public long Valid { get; } = valid;

        public bool Contiguous { get; } = contiguous;

        public uint[]? Chain { get; set; }
    }

    // True when the image starts with an exFAT boot sector ("EXFAT   " at offset 3).
    public static bool HasBootSector(IImageReader image)
    {
        Span<byte> head = stackalloc byte[11];
        return image.ReadAt(0, head) == head.Length && head[3..].SequenceEqual("EXFAT   "u8);
    }

    // Takes ownership of `image`, which is disposed if the volume is not valid.
    public ExfatImageSource(string path, IImageReader image)
        : base(path)
    {
        _image = image;
        try
        {
            var boot = new byte[BootSectorBytes];
            if (image.ReadAt(0, boot) != boot.Length || !boot.AsSpan(3, 8).SequenceEqual("EXFAT   "u8))
            {
                throw new InvalidDataException("This is not an exFAT volume (no EXFAT boot sector).");
            }

            var sectorShift = boot[108];
            var clusterShift = boot[109];
            var fatOffsetSectors = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(80));
            var fatLengthSectors = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(84));
            var heapOffsetSectors = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(88));
            _clusterCount = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(92));
            var rootCluster = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(96));
            if (sectorShift is < 9 or > 12 || clusterShift > 25 - sectorShift)
            {
                throw new InvalidDataException(string.Create(
                    CultureInfo.InvariantCulture, $"Unsupported exFAT geometry (sector shift {sectorShift}, cluster shift {clusterShift})."));
            }

            if (_clusterCount == 0 || rootCluster < FirstDataCluster || rootCluster >= _clusterCount + FirstDataCluster)
            {
                throw new InvalidDataException("The exFAT boot sector has an invalid cluster count or root directory cluster.");
            }

            _clusterSize = 1L << (sectorShift + clusterShift);
            _fatOffset = (long)fatOffsetSectors << sectorShift;
            _fatBytes = (long)fatLengthSectors << sectorShift;
            _heapOffset = (long)heapOffsetSectors << sectorShift;
            if (_fatOffset + _fatBytes > image.Length || _heapOffset >= image.Length)
            {
                throw new InvalidDataException("The exFAT volume is larger than the image that holds it (truncated image).");
            }

            GetNodeUnlocked(RootNode).Tag = new Extent(rootCluster, -1, -1, contiguous: false);
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    protected override void LoadChildren(int directory)
    {
        var extent = (Extent)GetNodeUnlocked(directory).Tag!;
        var data = ReadDirectory(extent);
        var position = 0;
        while (position + EntryBytes <= data.Length)
        {
            var entry = data.AsSpan(position, EntryBytes);
            var type = entry[0];
            if (type == 0)
            {
                break;
            }

            if (type != 0x85)
            {
                position += EntryBytes;
                continue;
            }

            var secondary = entry[1];
            var setBytes = (1 + secondary) * EntryBytes;
            if (secondary < 2 || position + setBytes > data.Length || data[position + EntryBytes] != 0xC0)
            {
                position += EntryBytes;
                continue;
            }

            var attributes = BinaryPrimitives.ReadUInt16LittleEndian(entry[4..]);
            var stream = data.AsSpan(position + EntryBytes, EntryBytes);
            var flags = stream[1];
            int nameLength = stream[3];
            var valid = BinaryPrimitives.ReadInt64LittleEndian(stream[8..]);
            var first = BinaryPrimitives.ReadUInt32LittleEndian(stream[20..]);
            var length = BinaryPrimitives.ReadInt64LittleEndian(stream[24..]);
            var name = ReadName(data.AsSpan(position + 2 * EntryBytes, setBytes - 2 * EntryBytes), nameLength);
            position += setBytes;
            if (name is null || length < 0)
            {
                continue;
            }

            var isDirectory = (attributes & AttributeDirectory) != 0;
            valid = Math.Clamp(valid, 0, length);
            AddChild(
                directory,
                name,
                !isDirectory,
                isDirectory ? 0 : length,
                new Extent(first, length, isDirectory ? length : valid, (flags & 2) != 0));
        }
    }

    // The name of an entry set from its File Name entries, or null for a name that cannot be a
    // single path component.
    private static string? ReadName(ReadOnlySpan<byte> nameEntries, int nameLength)
    {
        var builder = new StringBuilder(nameLength);
        for (var offset = 0; offset + EntryBytes <= nameEntries.Length && builder.Length < nameLength; offset += EntryBytes)
        {
            if (nameEntries[offset] != 0xC1)
            {
                return null;
            }

            for (var i = 0; i < 15 && builder.Length < nameLength; i++)
            {
                builder.Append((char)BinaryPrimitives.ReadUInt16LittleEndian(nameEntries[(offset + 2 + i * 2)..]));
            }
        }

        var name = builder.ToString();
        return builder.Length != nameLength || name.Length == 0 || name is "." or ".." ||
            name.AsSpan().IndexOfAny('/', '\\', '\0') >= 0
            ? null
            : name;
    }

    private byte[] ReadDirectory(Extent extent)
    {
        var clusters = GetChain(extent, isRoot: extent.Length < 0);
        var length = extent.Length < 0 ? clusters.Length * _clusterSize : extent.Length;
        if (length > MaxDirectoryBytes)
        {
            throw new InvalidDataException("An exFAT directory is implausibly large.");
        }

        var data = new byte[length];
        if (ReadClusters(extent, clusters, 0, data) != data.Length)
        {
            throw new InvalidDataException("An exFAT directory is cut short by its cluster chain.");
        }

        return data;
    }

    // The clusters of a file in order. A contiguous file needs no FAT: it is computed from its
    // first cluster. The root directory has no length; it follows the FAT to the end of its chain.
    private uint[] GetChain(Extent extent, bool isRoot)
    {
        if (extent.Chain is { } cached)
        {
            return cached;
        }

        // The root has no length: it ends where its FAT chain does, and a chain longer than the volume loops.
        var count = isRoot ? _clusterCount : (extent.Length + _clusterSize - 1) / _clusterSize;
        if (count > _clusterCount)
        {
            throw new InvalidDataException("An exFAT file claims more clusters than the volume has.");
        }

        var chain = new List<uint>((int)Math.Min(count, 1 << 20));
        if (extent.Contiguous && !isRoot)
        {
            if (count > 0 && (extent.First < FirstDataCluster || extent.First + count > _clusterCount + FirstDataCluster))
            {
                throw new InvalidDataException("A contiguous exFAT file lies outside the cluster heap.");
            }

            for (var i = 0; i < count; i++)
            {
                chain.Add(extent.First + (uint)i);
            }
        }
        else if (count > 0)
        {
            var cluster = extent.First;
            // The FAT is read in 4 KiB pieces; chains are mostly ascending, so one piece serves many entries.
            var piece = new byte[4096];
            long pieceStart = -1;
            while (chain.Count < count)
            {
                if (cluster < FirstDataCluster || cluster >= _clusterCount + FirstDataCluster)
                {
                    throw new InvalidDataException(string.Create(
                        CultureInfo.InvariantCulture, $"An exFAT cluster chain leaves the volume (cluster 0x{cluster:X})."));
                }

                chain.Add(cluster);
                var at = (long)cluster * 4;
                if (at + 4 > _fatBytes)
                {
                    throw new InvalidDataException("An exFAT cluster chain points outside the FAT.");
                }

                if (pieceStart < 0 || at < pieceStart || at + 4 > pieceStart + piece.Length)
                {
                    pieceStart = at & ~(long)(piece.Length - 1);
                    var read = _image.ReadAt(_fatOffset + pieceStart, piece);
                    piece.AsSpan(read).Clear();
                }

                var next = BinaryPrimitives.ReadUInt32LittleEndian(piece.AsSpan((int)(at - pieceStart)));
                if (next >= ChainEnd)
                {
                    break;
                }

                if (next == cluster)
                {
                    throw new InvalidDataException(string.Create(
                        CultureInfo.InvariantCulture, $"An exFAT cluster chain loops on cluster 0x{cluster:X}."));
                }

                cluster = next;
            }
        }

        var result = chain.ToArray();
        extent.Chain = result;
        return result;
    }

    // Reads `destination.Length` bytes of the extent's data at `offset`, straight from its clusters;
    // returns the count read, short only where the cluster chain ends.
    private int ReadClusters(Extent extent, uint[] clusters, long offset, Span<byte> destination)
    {
        var done = 0;
        while (done < destination.Length)
        {
            var position = offset + done;
            var index = position / _clusterSize;
            if (index >= clusters.Length)
            {
                break;
            }

            var within = position % _clusterSize;
            // Consecutive clusters are one read.
            var run = 1;
            while (index + run < clusters.Length && clusters[index + run] == clusters[index] + (uint)run)
            {
                run++;
            }

            var count = (int)Math.Min(run * _clusterSize - within, destination.Length - done);
            var at = _heapOffset + (long)(clusters[index] - FirstDataCluster) * _clusterSize + within;
            _image.ReadExactAt(at, destination.Slice(done, count));
            done += count;
        }

        return done;
    }

    protected override int ReadFile(Node file, long offset, Span<byte> destination)
    {
        var extent = (Extent)file.Tag!;
        // Bytes at or past ValidDataLength were never written; they read as zero.
        var real = (int)Math.Clamp(extent.Valid - offset, 0, destination.Length);
        if (real < destination.Length)
        {
            destination[real..].Clear();
        }

        if (real == 0)
        {
            return destination.Length;
        }

        uint[] clusters;
        lock (extent)
        {
            clusters = GetChain(extent, isRoot: false);
        }

        if (ReadClusters(extent, clusters, offset, destination[..real]) != real)
        {
            throw new InvalidDataException("An exFAT file is cut short by its cluster chain.");
        }

        return destination.Length;
    }

    protected override void DisposeCore() => _image.Dispose();
}
