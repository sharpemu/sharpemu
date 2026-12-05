// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Text;

namespace SharpEmu.Libs.Tests.FileSystem;

// Tiny synthetic disk images, built in memory: nothing here comes from a real game.
internal static class DiskImageBuilders
{
    // A deterministic, hard to compress byte pattern.
    internal static byte[] Pattern(int length, int seed)
    {
        var bytes = new byte[length];
        new System.Random(seed).NextBytes(bytes);
        return bytes;
    }

    // ---- exFAT ---------------------------------------------------------------------------------

    internal sealed class ExfatItem
    {
        public required string Name { get; init; }

        public byte[]? Data { get; init; }

        public List<ExfatItem>? Children { get; init; }

        // Clusters of the file are scattered and chained through the FAT instead of NoFatChain.
        public bool Fragmented { get; init; }

        // ValidDataLength when smaller than the data.
        public long? Valid { get; init; }

        // A deleted entry set (in-use bit cleared) that readers must skip.
        public bool Deleted { get; init; }
    }

    internal static ExfatItem FileItem(string name, byte[] data, bool fragmented = false, long? valid = null, bool deleted = false) =>
        new() { Name = name, Data = data, Fragmented = fragmented, Valid = valid, Deleted = deleted };

    internal static ExfatItem DirItem(string name, params ExfatItem[] children) => new() { Name = name, Children = [.. children] };

    internal const int ExfatClusterSize = 1024;
    private const int SectorSize = 512;
    private const int FatSector = 24;
    private const int HeapSector = 32;
    private const int ClusterCount = 600;

    internal static byte[] BuildExfat(params ExfatItem[] root)
    {
        var builder = new ExfatWriter();
        return builder.Build([.. root]);
    }

    private sealed class ExfatWriter
    {
        private readonly byte[] _image = new byte[(HeapSector + ClusterCount * 2) * SectorSize];
        private uint _next = 2;

        public byte[] Build(List<ExfatItem> root)
        {
            var (first, _) = WriteDirectory(root, isRoot: true);
            var boot = _image.AsSpan(0, SectorSize);
            boot[0] = 0xEB;
            boot[1] = 0x76;
            boot[2] = 0x90;
            "EXFAT   "u8.CopyTo(boot[3..]);
            BinaryPrimitives.WriteUInt64LittleEndian(boot[72..], (ulong)(_image.Length / SectorSize));
            BinaryPrimitives.WriteUInt32LittleEndian(boot[80..], FatSector);
            BinaryPrimitives.WriteUInt32LittleEndian(boot[84..], 8);
            BinaryPrimitives.WriteUInt32LittleEndian(boot[88..], HeapSector);
            BinaryPrimitives.WriteUInt32LittleEndian(boot[92..], ClusterCount);
            BinaryPrimitives.WriteUInt32LittleEndian(boot[96..], first);
            BinaryPrimitives.WriteUInt16LittleEndian(boot[104..], 0x0100);
            boot[108] = 9;
            boot[109] = 1;
            boot[110] = 1;
            boot[510] = 0x55;
            boot[511] = 0xAA;
            return _image;
        }

        private long HeapOffset(uint cluster) => (HeapSector * (long)SectorSize) + (long)(cluster - 2) * ExfatClusterSize;

        private void SetFat(uint cluster, uint value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(_image.AsSpan(FatSector * SectorSize + (int)cluster * 4), value);

        // Reserves `count` clusters; scattered ones leave a gap before each.
        private List<uint> Allocate(int count, bool scattered)
        {
            var clusters = new List<uint>();
            for (var i = 0; i < count; i++)
            {
                if (scattered)
                {
                    _next++;
                }

                clusters.Add(_next++);
            }

            if (_next > ClusterCount + 2)
            {
                throw new InvalidOperationException("The synthetic exFAT volume is full.");
            }

            return clusters;
        }

        private void Chain(List<uint> clusters)
        {
            for (var i = 0; i < clusters.Count; i++)
            {
                SetFat(clusters[i], i + 1 < clusters.Count ? clusters[i + 1] : 0xFFFFFFFF);
            }
        }

        private (uint First, long Length) WriteDirectory(List<ExfatItem> items, bool isRoot)
        {
            using var entries = new MemoryStream();
            if (isRoot)
            {
                // Volume label, allocation bitmap and up-case table entries: not files, must be skipped.
                var label = new byte[32];
                label[0] = 0x83;
                label[1] = 2;
                entries.Write(label);
                var bitmap = new byte[32];
                bitmap[0] = 0x81;
                entries.Write(bitmap);
                var upcase = new byte[32];
                upcase[0] = 0x82;
                entries.Write(upcase);
            }

            foreach (var item in items)
            {
                uint first;
                long length;
                long valid;
                bool noFatChain;
                var attributes = (ushort)0x20;
                if (item.Children is not null)
                {
                    (first, length) = WriteDirectory(item.Children, isRoot: false);
                    valid = length;
                    noFatChain = false;
                    attributes = 0x10;
                }
                else
                {
                    var data = item.Data!;
                    length = data.Length;
                    valid = Math.Min(item.Valid ?? length, length);
                    var clusters = Allocate((data.Length + ExfatClusterSize - 1) / ExfatClusterSize, item.Fragmented);
                    first = clusters.Count == 0 ? 0 : clusters[0];
                    noFatChain = !item.Fragmented;
                    for (var i = 0; i < clusters.Count; i++)
                    {
                        var chunk = data.AsSpan(i * ExfatClusterSize, Math.Min(ExfatClusterSize, data.Length - i * ExfatClusterSize));
                        chunk.CopyTo(_image.AsSpan((int)HeapOffset(clusters[i])));
                    }

                    if (item.Fragmented)
                    {
                        Chain(clusters);
                    }
                }

                var nameEntries = (item.Name.Length + 14) / 15;
                var set = new byte[32 * (2 + nameEntries)];
                set[0] = 0x85;
                set[1] = (byte)(1 + nameEntries);
                BinaryPrimitives.WriteUInt16LittleEndian(set.AsSpan(4), attributes);
                set[32] = 0xC0;
                set[33] = (byte)(first == 0 ? 0 : noFatChain ? 3 : 1);
                set[35] = (byte)item.Name.Length;
                BinaryPrimitives.WriteInt64LittleEndian(set.AsSpan(40), valid);
                BinaryPrimitives.WriteUInt32LittleEndian(set.AsSpan(52), first);
                BinaryPrimitives.WriteInt64LittleEndian(set.AsSpan(56), length);
                for (var n = 0; n < nameEntries; n++)
                {
                    var at = 64 + n * 32;
                    set[at] = 0xC1;
                    for (var c = 0; c < 15 && n * 15 + c < item.Name.Length; c++)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(set.AsSpan(at + 2 + c * 2), item.Name[n * 15 + c]);
                    }
                }

                if (item.Deleted)
                {
                    set[0] = 0x05;
                    set[32] = 0x40;
                    for (var n = 0; n < nameEntries; n++)
                    {
                        set[64 + n * 32] = 0x41;
                    }
                }

                entries.Write(set);
            }

            // The end-of-directory marker is the zero padding after the last entry.
            var bytes = entries.ToArray();
            var directoryClusters = Math.Max(1, (bytes.Length + 32 + ExfatClusterSize - 1) / ExfatClusterSize);
            var dirClusters = Allocate(directoryClusters, scattered: false);
            Chain(dirClusters);
            bytes.CopyTo(_image.AsSpan((int)HeapOffset(dirClusters[0])));
            return (dirClusters[0], (long)directoryClusters * ExfatClusterSize);
        }
    }

    internal static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
}
