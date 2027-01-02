// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

public sealed partial class GuestImageCache
{
    [Flags]
    internal enum PartialPublishFeatures
    {
        None = 0,
        Rows = 1,
        RangedRefresh = 2,
        Slices = 4,
        DenseWrites = 8,
        DenseRows = 16,
        DenseFills = 32,
        RawReads = 64,
    }

    private const PartialPublishFeatures AllPartialPublishFeatures =
        PartialPublishFeatures.Rows | PartialPublishFeatures.RangedRefresh | PartialPublishFeatures.Slices | PartialPublishFeatures.DenseWrites |
        PartialPublishFeatures.DenseRows | PartialPublishFeatures.DenseFills | PartialPublishFeatures.RawReads;

    [ThreadStatic]
    private static ulong t_denseWriteBegin;

    [ThreadStatic]
    private static ulong t_denseWriteEnd;

    internal readonly ref struct DenseWriteScope
    {
        private readonly ulong _previousBegin;
        private readonly ulong _previousEnd;
        private readonly bool _active;

        public DenseWriteScope(ulong address, ulong size)
        {
            _previousBegin = t_denseWriteBegin;
            _previousEnd = t_denseWriteEnd;
            _active = true;
            t_denseWriteBegin = address;
            t_denseWriteEnd = address + size;
        }

        public void Dispose()
        {
            if (_active)
            {
                t_denseWriteBegin = _previousBegin;
                t_denseWriteEnd = _previousEnd;
            }
        }
    }

    internal static DenseWriteScope DenseWrite(ulong address, ulong size) => new(address, size);

    internal static GuestSpan DenseWriteNow => t_denseWriteEnd > t_denseWriteBegin ? new(t_denseWriteBegin, t_denseWriteEnd - t_denseWriteBegin) : default;

    private static (ulong Begin, ulong End) DenseCover(ulong address, ulong size)
    {
        if ((PartialPublishMode & PartialPublishFeatures.DenseWrites) == 0 || t_denseWriteEnd <= t_denseWriteBegin)
        {
            return default;
        }

        var begin = Math.Max(address, t_denseWriteBegin);
        var end = Math.Min(address + size, t_denseWriteEnd);
        return end > begin ? (begin, end) : default;
    }

    internal static PartialPublishFeatures PartialPublishMode { get; set; } =
        ParsePartialPublishMode(Environment.GetEnvironmentVariable("SHARPEMU_PARTIAL_PUBLISH"));

    internal static bool PartialPublish
    {
        get => (PartialPublishMode & PartialPublishFeatures.Rows) != 0;
        set => PartialPublishMode = value ? PartialPublishMode | PartialPublishFeatures.Rows : PartialPublishMode & ~PartialPublishFeatures.Rows;
    }

    private static PartialPublishFeatures ParsePartialPublishMode(string? value) =>
        uint.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bits)
            ? (PartialPublishFeatures)bits & AllPartialPublishFeatures
            : AllPartialPublishFeatures;

    private readonly record struct PendingRows(ResourceSlotIdentifier Image, ulong Begin, ulong End);

    private readonly record struct RowPieces(ColorTransferPlan Plan, ulong TiledBegin, ulong TiledEnd, ulong TiledBytes);

    private const ulong RowLinearAlignment = 256;

    private readonly List<PendingRows> _pendingRows = [];
    private static readonly ThreadCounter _rowPublishes = new();
    private static readonly ThreadCounter _rowBytes = new();
    private static readonly ThreadCounter _rowAvoidedBytes = new();
    private static readonly ThreadCounter _rangedRefreshes = new();
    private static readonly ThreadCounter _rangedRefreshBytes = new();
    private static readonly ThreadCounter _rangedRefreshAvoidedBytes = new();
    private static readonly ThreadCounter _denseSkips = new();
    private static readonly ThreadCounter _densePartials = new();
    private static readonly ThreadCounter _denseAvoidedBytes = new();
    private static readonly ThreadCounter _denseRows = new();

    public bool HasPendingRows => _pendingRows.Count != 0 || _heldRows.Count != 0;

    internal static (long Refreshes, long Bytes) TakeRangedRefreshTotals() => (_rangedRefreshes.Take(), _rangedRefreshBytes.Take());

    internal static string TakeRowReport(long frames)
    {
        frames = Math.Max(frames, 1);
        var (refreshes, refreshBytes) = TakeRangedRefreshTotals();
        return FormattableString.Invariant($"publishes:{_rowPublishes.Take() / frames},") +
            FormattableString.Invariant($"mb:{_rowBytes.Take() / (double)frames / (1 << 20):F2},") +
            FormattableString.Invariant($"avoided_mb:{_rowAvoidedBytes.Take() / (double)frames / (1 << 20):F2},") +
            FormattableString.Invariant($"refreshes:{refreshes / (double)frames:F1},") +
            FormattableString.Invariant($"refresh_mb:{refreshBytes / (double)frames / (1 << 20):F2},") +
            FormattableString.Invariant($"refresh_avoided_mb:{_rangedRefreshAvoidedBytes.Take() / (double)frames / (1 << 20):F2},") +
            FormattableString.Invariant($"dense_skips:{_denseSkips.Take() / (double)frames:F1},") +
            FormattableString.Invariant($"dense_partial:{_densePartials.Take() / (double)frames:F1},") +
            FormattableString.Invariant($"dense_rows:{_denseRows.Take() / (double)frames:F1},") +
            FormattableString.Invariant($"dense_avoided_mb:{_denseAvoidedBytes.Take() / (double)frames / (1 << 20):F2}");
    }

    private static RowPieces? PlanRows(CachedImage image, ImageRole role, TransferDirection direction, ReadOnlySpan<(ulong Begin, ulong End)> ranges)
    {
        ref readonly var info = ref image.Description;
        if (ranges.IsEmpty || info.IsDepth || image.DepthOwner.IsValid || info.Resources.Levels != 1 || info.FirstLevel != 0 ||
            info.Samples != 1 || image.Backing.Samples != 1 || info.Metadata.Compression != DisplayCompression.Uncompressed ||
            ((info.IsVolume || info.Resources.Layers != 1) && (PartialPublishMode & PartialPublishFeatures.Slices) == 0))
        {
            return null;
        }

        var plan = PlanColorTransfer(image, role, direction);
        if (!plan.Valid || !plan.Tiled || plan.SwapBgra16 || plan.Tiles.Count == 0 || plan.Tiles.Count != plan.Regions.Count ||
            plan.Layout.Element.TexelWidth != 1 || plan.Layout.Element.TexelHeight != 1)
        {
            return null;
        }

        var rows = new ColorTransferPlan { Layout = plan.Layout, Tiled = true, Valid = true };
        ulong reached = 0;
        ulong tiledBytes = 0;
        ulong wholeBytes = 0;
        for (var index = 0; index < plan.Tiles.Count; index++)
        {
            var tile = plan.Tiles[index];
            var region = plan.Regions[index];
            if (tile.Tail || tile.Depth != 1 || tile.OriginY != 0 || tile.Kind == TileBlockKind.Depth64KB || tile.LinearOffset != region.BufferOffset ||
                tile.TiledOffset < reached || region.ImageOffset.X != 0 || region.ImageOffset.Y != 0 || region.ImageExtent.Height != tile.Height ||
                region.ImageExtent.Depth != 1 || !TileGeometry.TryGetBlockLayout(tile.Kind, tile.BytesPerElement, out var block) || block.BlockDepth != 1)
            {
                return null;
            }

            var tiledWidth = tile.TiledWidth != 0 ? tile.TiledWidth : tile.Pitch;
            var rowBytes = (ulong)((tiledWidth + block.BlockWidth - 1) / block.BlockWidth) * block.BlockSize;
            var rowCount = ((ulong)tile.Height + block.BlockHeight - 1) / block.BlockHeight;
            if (rowBytes == 0 || rowCount == 0 || rowCount > tile.TiledSize / rowBytes)
            {
                return null;
            }

            var sliceEnd = tile.TiledOffset + rowCount * rowBytes;
            reached = sliceEnd;
            wholeBytes += rowCount * rowBytes;
            ulong runFirst = 0;
            ulong runLast = 0;
            foreach (var range in ranges)
            {
                var begin = Math.Max(range.Begin, tile.TiledOffset);
                var end = Math.Min(range.End, sliceEnd);
                if (end <= begin)
                {
                    continue;
                }

                var first = (begin - tile.TiledOffset) / rowBytes;
                var last = (end - tile.TiledOffset + rowBytes - 1) / rowBytes;
                if (runLast != 0 && first <= runLast)
                {
                    runFirst = Math.Min(runFirst, first);
                    runLast = Math.Max(runLast, last);
                    continue;
                }

                if (runLast != 0)
                {
                    tiledBytes += AddRowPiece(rows, tile, region, block.BlockHeight, rowBytes, runFirst, runLast);
                }

                runFirst = first;
                runLast = last;
            }

            if (runLast != 0)
            {
                tiledBytes += AddRowPiece(rows, tile, region, block.BlockHeight, rowBytes, runFirst, runLast);
            }
        }

        if (tiledBytes == 0 || tiledBytes == wholeBytes)
        {
            return null;
        }

        var firstPiece = rows.Tiles[0];
        var lastPiece = rows.Tiles[^1];
        return new RowPieces(rows, firstPiece.TiledOffset, lastPiece.TiledOffset + lastPiece.TiledSize, tiledBytes);
    }

    private static ulong AddRowPiece(ColorTransferPlan rows, TileTransfer tile, BufferImageCopy region, uint blockHeight, ulong rowBytes, ulong first, ulong last)
    {
        var top = first * blockHeight;
        var height = (uint)(Math.Min(last * blockHeight, tile.Height) - top);
        var linear = (rows.LinearSize + RowLinearAlignment - 1) & ~(RowLinearAlignment - 1);
        var piece = tile;
        piece.TiledOffset = tile.TiledOffset + first * rowBytes;
        piece.TiledSize = (last - first) * rowBytes;
        piece.LinearOffset = linear;
        piece.LinearSize = (ulong)tile.Pitch * tile.BytesPerElement * height;
        piece.LinearSliceStride = 0;
        piece.Height = height;
        piece.TiledHeight = height;
        piece.OriginY = (uint)top;
        region.BufferOffset = linear;
        region.ImageOffset.Y = (int)top;
        region.ImageExtent.Height = height;
        if (region.BufferImageHeight != 0)
        {
            region.BufferImageHeight = height;
        }

        rows.Tiles.Add(piece);
        rows.Regions.Add(region);
        rows.LinearSize = linear + piece.LinearSize;
        return piece.TiledSize;
    }

    private bool TryRefreshBufferRanges(CachedImage image, in ImageRequest request)
    {
        if ((PartialPublishMode & PartialPublishFeatures.RangedRefresh) == 0 || !image.IsBufferModified || image.IsCpuDirty || image.BufferWritesWhole ||
            request.Role is not (ImageRole.Texture or ImageRole.StorageImage or ImageRole.ColorTarget))
        {
            return false;
        }

        var written = image.BufferWriteRanges;
        if (written.IsEmpty)
        {
            return false;
        }

        var address = image.Description.Data.Address;
        Span<(ulong Begin, ulong End)> ranges = stackalloc (ulong Begin, ulong End)[written.Length];
        for (var index = 0; index < written.Length; index++)
        {
            ranges[index] = (written[index].Begin - address, written[index].End - address);
        }

        if (PlanRows(image, request.Role, TransferDirection.Upload, ranges) is not { } rows)
        {
            return false;
        }

        UploadRowRuns(image, rows);
        image.SetGuestPieceHashes(null);
        _rangedRefreshes.Increment();
        _rangedRefreshBytes.Add((long)rows.TiledBytes);
        _rangedRefreshAvoidedBytes.Add((long)(image.Description.Data.Size - rows.TiledBytes));
        return true;
    }

    private void UploadRowRuns(CachedImage image, RowPieces rows)
    {
        var tiles = rows.Plan.Tiles;
        var regions = rows.Plan.Regions;
        for (var start = 0; start < tiles.Count;)
        {
            var runBegin = tiles[start].TiledOffset;
            var runEnd = runBegin + tiles[start].TiledSize;
            var end = start + 1;
            while (end < tiles.Count && tiles[end].TiledOffset <= runEnd + PieceRunMergeGap)
            {
                runEnd = tiles[end].TiledOffset + tiles[end].TiledSize;
                end++;
            }

            var linearBegin = tiles[start].LinearOffset;
            var runTiles = new List<TileTransfer>(end - start);
            var runRegions = new List<BufferImageCopy>(end - start);
            for (var index = start; index < end; index++)
            {
                var tile = tiles[index];
                tile.TiledOffset -= runBegin;
                tile.LinearOffset -= linearBegin;
                var region = regions[index];
                region.BufferOffset -= linearBegin;
                runTiles.Add(tile);
                runRegions.Add(region);
            }

            var linearSize = tiles[end - 1].LinearOffset + tiles[end - 1].LinearSize - linearBegin;
            var (source, sourceOffset) = _bufferCache.ObtainBufferForImage(image.Description.Data.Address + runBegin, runEnd - runBegin);
            DetileIntoImage(image, runRegions, source, sourceOffset, runEnd - runBegin, linearSize, runTiles);
            start = end;
        }
    }

    private static List<TileTransfer> RebasedTiles(List<TileTransfer> tiles, ulong tiledBegin)
    {
        var rebased = new List<TileTransfer>(tiles.Count);
        foreach (var tile in tiles)
        {
            var piece = tile;
            piece.TiledOffset -= tiledBegin;
            rebased.Add(piece);
        }

        return rebased;
    }

    // The rows return to the image behind the access (CompletePendingRows), unless it only reads them.
    private bool TryPublishRows(ResourceSlotIdentifier imageIdentifier, ulong address, ulong size, (ulong Begin, ulong End) dense = default, bool isRead = false)
    {
        CachedImage image;
        GuestSpan range;
        ulong begin;
        ulong end;
        RowPieces planned;
        using (var held = _lock.Hold())
        {
            if (_slots.TryGet(imageIdentifier) is not { IsGpuModified: true, SafeToDownload: true, RawWriteAfterGpuWrite: false } found)
            {
                return false;
            }

            image = found;
            range = image.Description.Data;
            begin = Math.Max(address, range.Address) - range.Address;
            end = Math.Min(address + size, range.Address + range.Size) - range.Address;
            ReadOnlySpan<(ulong Begin, ulong End)> window = [(begin, end)];
            var role = UploadRole(image);
            if (PlanRows(image, role, TransferDirection.Upload, window) is null || PlanRows(image, role, TransferDirection.Download, window) is not { } rows)
            {
                return false;
            }

            if (!IsPendingRows(imageIdentifier) && !MayCopyRows(image, rows.TiledBytes))
            {
                return false;
            }

            planned = rows;
        }

        var rowsAddress = range.Address + planned.TiledBegin;
        var rowsSize = planned.TiledEnd - planned.TiledBegin;
        if (_bufferCache.ObtainBufferForImageWriteBack(rowsAddress, rowsSize, image.GpuWriteSequence) is not { } buffer)
        {
            return false;
        }

        using (var held = _lock.Hold())
        {
            if (!ReferenceEquals(_slots.TryGet(imageIdentifier), image) || !image.IsGpuModified || !image.SafeToDownload || image.RawWriteAfterGpuWrite ||
                !buffer.IsInBounds(rowsAddress, rowsSize) || HasNewerHandedOverImage(imageIdentifier, image))
            {
                return false;
            }

            if (RowsInsideDenseWrite(planned, range.Address, dense))
            {
                _denseRows.Increment();
                _denseAvoidedBytes.Add((long)planned.TiledBytes);
            }
            else
            {
                var tiles = RebasedTiles(planned.Plan.Tiles, planned.TiledBegin);
                _tiler.TileImage(image, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(planned.Plan.Regions), buffer.Handle, buffer.Offset(rowsAddress),
                    rowsSize, planned.Plan.LinearSize, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tiles));
            }

            NoteBytesChangedUnderOtherImages(image, rowsAddress, rowsSize);
            if (!isRead) _pendingRows.Add(new PendingRows(imageIdentifier, begin, end));
            _rowPublishes.Increment();
            _rowBytes.Add((long)planned.TiledBytes);
            _rowAvoidedBytes.Add((long)(range.Size - planned.TiledBytes));
        }

        return true;
    }

    private const int WholePublishesBeforeRowRetry = 64;
    private const int ReusedImageRangeLimit = 1024;
    private readonly Dictionary<GuestSpan, int> _reusedImageRanges = [];

    private bool MayCopyRows(CachedImage image, ulong bytes)
    {
        var range = image.Description.Data;
        if (_reusedImageRanges.TryGetValue(range, out var wholePublishes))
        {
            if (wholePublishes > 1)
            {
                _reusedImageRanges[range] = wholePublishes - 1;
            }
            else
            {
                _reusedImageRanges.Remove(range);
            }

            return false;
        }

        if (image.TrySpendRowCopy(bytes))
        {
            return true;
        }

        if (_reusedImageRanges.Count >= ReusedImageRangeLimit)
        {
            _reusedImageRanges.Clear();
        }

        _reusedImageRanges[range] = WholePublishesBeforeRowRetry;
        return false;
    }

    private static bool PrefersRowsUnderDenseWrite(GuestSpan range, (ulong Begin, ulong End) dense)
    {
        if ((PartialPublishMode & PartialPublishFeatures.DenseRows) == 0 || dense.End <= dense.Begin)
        {
            return false;
        }

        var begin = Math.Max(dense.Begin, range.Address);
        var end = Math.Min(dense.End, range.Address + range.Size);
        return end > begin && end - begin <= range.Size / 2;
    }

    private static bool RowsInsideDenseWrite(RowPieces rows, ulong imageAddress, (ulong Begin, ulong End) dense)
    {
        if ((PartialPublishMode & PartialPublishFeatures.DenseRows) == 0 || dense.End <= dense.Begin)
        {
            return false;
        }

        foreach (var tile in rows.Plan.Tiles)
        {
            var begin = imageAddress + tile.TiledOffset;
            if (begin < dense.Begin || begin + tile.TiledSize > dense.End)
            {
                return false;
            }
        }

        return true;
    }

    private bool TryPublishOutsideDenseWrite(ResourceSlotIdentifier imageIdentifier, GuestSpan range, (ulong Begin, ulong End) dense)
    {
        var coverBegin = Math.Max(dense.Begin, range.Address);
        var coverEnd = Math.Min(dense.End, range.Address + range.Size);
        if (coverEnd <= coverBegin)
        {
            return false;
        }

        CachedImage image;
        RowPieces planned;
        using (var held = _lock.Hold())
        {
            if (_slots.TryGet(imageIdentifier) is not { IsGpuModified: true, SafeToDownload: true, RawWriteAfterGpuWrite: false } found ||
                found.Description.Data != range || HasNewerHandedOverImage(imageIdentifier, found))
            {
                return false;
            }

            if (coverBegin == range.Address && coverEnd == range.Address + range.Size)
            {
                found.ClearGpuModified();
                MarkOlderOverlappingImagesOverwritten(imageIdentifier, found);
                _denseSkips.Increment();
                _denseAvoidedBytes.Add((long)range.Size);
                return true;
            }

            Span<(ulong Begin, ulong End)> outside = stackalloc (ulong Begin, ulong End)[2];
            var count = 0;
            if (coverBegin > range.Address)
            {
                outside[count++] = (0, coverBegin - range.Address);
            }

            if (coverEnd < range.Address + range.Size)
            {
                outside[count++] = (coverEnd - range.Address, range.Size);
            }

            if (PlanRows(found, UploadRole(found), TransferDirection.Download, outside[..count]) is not { } rows)
            {
                return false;
            }

            image = found;
            planned = rows;
        }

        var rowsAddress = range.Address + planned.TiledBegin;
        var rowsSize = planned.TiledEnd - planned.TiledBegin;
        if (_bufferCache.ObtainBufferForImageWriteBack(rowsAddress, rowsSize, image.GpuWriteSequence) is not { } buffer)
        {
            return false;
        }

        using (var held = _lock.Hold())
        {
            if (!ReferenceEquals(_slots.TryGet(imageIdentifier), image) || !image.IsGpuModified || !image.SafeToDownload || image.RawWriteAfterGpuWrite ||
                !buffer.IsInBounds(rowsAddress, rowsSize) || HasNewerHandedOverImage(imageIdentifier, image))
            {
                return false;
            }

            var tiles = RebasedTiles(planned.Plan.Tiles, planned.TiledBegin);
            _tiler.TileImage(image, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(planned.Plan.Regions), buffer.Handle, buffer.Offset(rowsAddress),
                rowsSize, planned.Plan.LinearSize, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tiles));
            NoteBytesChangedUnderOtherImages(image, rowsAddress, rowsSize);
            image.ClearGpuModified();
            MarkOlderOverlappingImagesOverwritten(imageIdentifier, image);
            _densePartials.Increment();
            _denseAvoidedBytes.Add((long)(range.Size - planned.TiledBytes));
        }

        return true;
    }

    private bool IsPendingRows(ResourceSlotIdentifier imageIdentifier) =>
        _pendingRows.Exists(pending => pending.Image == imageIdentifier) || _heldRows.Exists(pending => pending.Image == imageIdentifier);

    // The rows that the join of a segment published for its programs. They return behind the segment, not behind what the render thread records in front of it.
    private readonly List<PendingRows> _heldRows = [];

    internal void HoldRows()
    {
        _heldRows.AddRange(_pendingRows);
        _pendingRows.Clear();
    }

    internal void ReturnHeldRows()
    {
        if (_heldRows.Count == 0) return;
        _pendingRows.AddRange(_heldRows);
        _heldRows.Clear();
        CompletePendingRows();
    }

    // Of a segment that does not run. Its images own the rows still, and the buffer can lack them where a program was to overwrite all.
    internal void ForgetRows()
    {
        _pendingRows.Clear();
        _heldRows.Clear();
    }

    public void CompletePendingRows()
    {
        if (_pendingRows.Count == 0)
        {
            return;
        }

        PendingRows[] pendings;
        using (var held = _lock.Hold())
        {
            pendings = [.. _pendingRows];
            _pendingRows.Clear();
        }

        foreach (var pending in pendings)
        {
            CachedImage image;
            RowPieces planned;
            using (var held = _lock.Hold())
            {
                if (_slots.TryGet(pending.Image) is not { IsGpuModified: true, IsBufferModified: false } found)
                {
                    continue;
                }

                image = found;
                ReadOnlySpan<(ulong Begin, ulong End)> window = [(pending.Begin, pending.End)];
                planned = PlanRows(image, UploadRole(image), TransferDirection.Upload, window) ?? throw SubmissionScheduler.Fatal(
                    $"The rows of a partly published image cannot return: address=0x{image.Description.Data.Address:X16} rows=0x{pending.Begin:X}..0x{pending.End:X}.");
            }

            var address = image.Description.Data.Address + planned.TiledBegin;
            var size = planned.TiledEnd - planned.TiledBegin;
            var (source, sourceOffset) = _bufferCache.ObtainBufferForImage(address, size);
            using (var held = _lock.Hold())
            {
                if (!ReferenceEquals(_slots.TryGet(pending.Image), image) || !image.IsGpuModified || image.IsBufferModified)
                {
                    continue;
                }

                DetileIntoImage(image, planned.Plan.Regions, source, sourceOffset, size, planned.Plan.LinearSize, RebasedTiles(planned.Plan.Tiles, planned.TiledBegin));
            }
        }
    }
}
