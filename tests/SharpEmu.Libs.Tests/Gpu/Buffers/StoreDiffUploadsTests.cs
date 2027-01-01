// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using BufferCopy = Silk.NET.Vulkan.BufferCopy;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

[Collection(SchedulingStateCollection.Name)]
public sealed class StoreDiffUploadsTests : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Page = GuestBufferCache.CachingPageSize;
    private readonly HeadlessVulkan? _vulkan;

    public StoreDiffUploadsTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    // The same bytes as one piece at a time. A piece with a page that has no shadow stays for the read of the guest.
    [Fact]
    public unsafe void SweepStagesThePiecesOfAllShadowsAsOneByOneAndLeavesTheOthers()
    {
        const int page = StoreDiffUploads.PageBytes;
        const int pages = 24;
        var random = new System.Random(903);
        for (var round = 0; round < 50; round++)
        {
            var uploads = new StoreDiffUploads(new FakeCpuMemory(0, pages * page));
            uploads.Track(0, pages * page);
            var snapshot = new byte[pages * page];
            random.NextBytes(snapshot);
            uploads.NoteDownloaded(0, snapshot);
            var bare = Enumerable.Range(0, pages).Where(_ => random.Next(6) == 0).ToArray();
            foreach (var index in bare) uploads.DropShadows((ulong)index * page, page);
            var expected = new byte[64 * page];
            var staged = new byte[64 * page];
            fixed (byte* to = staged)
            {
                var pieces = new List<ParallelGuestCopy.Piece>();
                var left = new List<ParallelGuestCopy.Piece>();
                for (int count = random.Next(0, 60), offset = 0; count > 0; count--)
                {
                    var length = random.Next(1, page);
                    var address = random.Next(pages * page - length);
                    var piece = new ParallelGuestCopy.Piece((ulong)address, (nint)(to + offset), length);
                    pieces.Add(piece);
                    if (bare.Contains(address / page) || bare.Contains((address + length - 1) / page)) left.Add(piece);
                    else Assert.True(uploads.StageSweepPiece((ulong)address, expected.AsSpan(offset, length), static (_, _) => false));
                    offset += length;
                }

                var all = pieces.ToArray();
                Assert.Equal(left, all[..uploads.StageShadows(all)]);
                foreach (var piece in left) new Span<byte>((void*)piece.Destination, piece.Length).Clear();
            }

            Assert.Equal(expected, staged);
        }
    }

    [Fact]
    public void ReadBackRemovesATrackedPageOnceButKeepsSeparateRunsOnAnUntrackedPage()
    {
        const int page = StoreDiffUploads.PageBytes;
        var uploads = new StoreDiffUploads(new FakeCpuMemory(0, 3 * page));
        uploads.Track(page, page);
        var set = new ReadBackSet();
        set.Add(page, page);
        BufferCopy[] copies = [new(0, 10, 1), new(1, 7, 2), new(3, page - 1, 2), new(5, page + 4, 1), new(6, page + 9, 3)];
        uploads.AddReadBack(set, page, copies);
        Assert.False(set.Overlaps(page, page));
        Assert.True(set.Contains(2 * page, 1));
        Assert.False(set.Overlaps(2 * page + 1, 3));
        Assert.True(set.Contains(2 * page + 4, 1));
        Assert.False(set.Overlaps(2 * page + 5, 4));
        Assert.True(set.Contains(2 * page + 9, 3));
    }

    [Fact]
    public void SweepReadsOnlyTheGapsAroundASnapshotEvenIfGuestBytesChange()
    {
        const int page = StoreDiffUploads.PageBytes;
        var guest = new FakeCpuMemory(0, 3 * page);
        var uploads = new StoreDiffUploads(guest);
        uploads.Track(page, page);
        var expected = new byte[3 * page];
        new System.Random(772).NextBytes(expected);
        Assert.True(guest.TryWrite(0, expected));
        uploads.NoteDownloaded(page, expected.AsSpan(page, page));
        Assert.True(guest.TryWrite(page, new byte[page]));

        var reads = new List<(ulong Address, int Size)>();
        var staged = new byte[page + 24];
        Assert.True(uploads.StageSweepPiece(page - 8, staged, (address, bytes) =>
        {
            reads.Add((address, bytes.Length));
            return guest.TryRead(address, bytes);
        }));

        Assert.Equal([((ulong)page - 8, 8), (2UL * page, 16)], reads);
        Assert.Equal(expected.AsSpan(page - 8, staged.Length).ToArray(), staged);
        Assert.True(uploads.StageSweepPiece(page + 5, staged.AsSpan(0, 9), static (_, _) => false));
        Assert.Equal(expected.AsSpan(page + 5, 9).ToArray(), staged[..9]);
        Assert.False(uploads.StageSweepPiece(page - 8, staged, static (_, _) => false));
    }

    // Pages prepared by the landing thread give the same shadows as copies made at the publication, also where a readback starts and ends inside a
    // page, where a page is tracked only afterwards and where one no longer is.
    [Theory]
    [InlineData(0, 6)]
    [InlineData(100, 5)]
    [InlineData(4096, 3)]
    public void PreparedPagesMakeTheSameShadows(int from, int pages)
    {
        const int page = StoreDiffUploads.PageBytes;
        var size = pages * page - from % page;
        var bytes = new byte[size];
        new System.Random(from + pages).NextBytes(bytes);
        byte[] Staged(bool prepare)
        {
            var uploads = new StoreDiffUploads(new FakeCpuMemory(0, 8 * page));
            uploads.Track(page, 2 * page);
            uploads.NoteDownloaded(0, new byte[8 * page]);
            List<(ulong Page, byte[] Bytes)>? prepared = prepare ? [] : null;
            if (prepare) uploads.PrepareDownloaded((ulong)from, bytes, prepared!);
            uploads.Track(4 * page, page);
            uploads.DropShadows(2 * page, page);
            uploads.NoteDownloaded((ulong)from, bytes, prepared);
            uploads.ReturnPrepared(prepared);
            // A page without a shadow comes from the guest.
            var staged = new byte[8 * page];
            Assert.True(uploads.StageSweepPiece(0, staged, static (_, destination) =>
            {
                destination.Fill(0x5A);
                return true;
            }));
            return staged;
        }

        Assert.Equal(Staged(false), Staged(true));
    }

    [Fact]
    public void SweepRechecksAShadowCreatedDuringTheGuestRead()
    {
        const int page = StoreDiffUploads.PageBytes;
        var uploads = new StoreDiffUploads(new FakeCpuMemory(0, page));
        uploads.Track(0, page);
        var staged = new byte[page];
        Assert.True(uploads.StageSweepPiece(0, staged, (_, bytes) =>
        {
            uploads.NoteDownloaded(0, new byte[page]);
            bytes.Fill(0x81);
            return true;
        }));
        Assert.Equal(new byte[page], staged);
    }

    [Fact]
    public void ReadBackRangesMatchAddingEachCopyThenRemovingWholeTrackedPages()
    {
        const int page = StoreDiffUploads.PageBytes;
        const int space = 32 * page;
        var random = new System.Random(791);
        var memory = new FakeCpuMemory(0, space);
        for (var round = 0; round < 100; round++)
        {
            var uploads = new StoreDiffUploads(memory);
            var tracked = new List<ulong>();
            for (ulong start = 0; start < space; start += page)
            {
                if (random.Next(5) >= round % 5) continue;
                uploads.Track(start, page);
                tracked.Add(start);
            }

            var expected = new SpanSet();
            var actual = new ReadBackSet();
            var together = new ReadBackSet();
            for (var batch = 0; batch < 40; batch++)
            {
                // Old coverage can extend outside both ends of a partial upload.
                var old = (ulong)random.Next(space);
                var length = (ulong)random.Next(1, space - (int)old + 1);
                expected.Add(old, length);
                actual.Add(old, length);
                together.Add(old, length);
                var copies = new List<BufferCopy>();
                var address = 0UL;
                for (var copy = random.Next(1, 12); copy > 0; copy--)
                {
                    // Half of them are short runs, often on the page of the one before.
                    var isRun = random.Next(2) == 0;
                    address = isRun && random.Next(4) != 0 ? (address & ~(ulong)(page - 1)) + (ulong)random.Next(page) : (ulong)random.Next(space);
                    var size = (ulong)random.Next(1, Math.Min(isRun ? 200 : 8 * page, space - (int)address) + 1);
                    copies.Add(new BufferCopy(0, address, size));
                    expected.Add(address, size);
                    foreach (var start in tracked)
                        if (start < address + size && address < start + page) expected.Remove(start, page);
                    uploads.AddReadBack(actual, address, size);
                }

                uploads.AddReadBack(together, 0, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(copies));
                var snapshot = expected.Snapshot();
                foreach (var set in new[] { actual, together })
                {
                    var cursor = 0UL;
                    for (var i = 0; i < snapshot.Starts.Length; i++)
                    {
                        var start = snapshot.Starts[i];
                        if (cursor < start) Assert.False(set.Overlaps(cursor, start - cursor));
                        cursor = snapshot.Ends[i];
                        Assert.True(set.Contains(start, cursor - start));
                    }

                    if (cursor < space) Assert.False(set.Overlaps(cursor, space - cursor));
                }
            }
        }
    }

    private static List<(int Offset, int Length)> Runs(byte[] shadow, byte[] current)
    {
        var runs = new List<(int Offset, int Length)>();
        StoreDiffUploads.ComputeRuns(shadow, current, runs);
        return runs;
    }

    // Over random stores of the guest, of the emulator and of the queue: a shadow holds the guest's bytes of its last upload, and the copies hold every
    // byte that differs from the upload before and every one the emulator replaced.
    [Fact]
    public void AShadowHoldsThePageOfItsLastUpload()
    {
        const int page = StoreDiffUploads.PageBytes;
        const int space = 8 * page;
        var random = new System.Random(1230);
        var guest = new FakeCpuMemory(0, space);
        var uploads = new StoreDiffUploads(guest);
        uploads.Track(0, space);
        var held = new byte[space];
        uploads.NoteDownloaded(0, held);
        for (var round = 0; round < 400; round++)
        {
            var bytes = (byte[])held.Clone();
            var replaced = new bool[space];
            for (var store = random.Next(8); store > 0; store--)
            {
                var length = random.Next(1, random.Next(3) == 0 ? 3000 : 40);
                var at = random.Next(space - length);
                // Often some of the bytes stay as they were.
                for (var index = at; index < at + length; index++)
                    if (random.Next(3) != 0) bytes[index] = (byte)random.Next(4);
                if (random.Next(4) != 0) continue;
                uploads.NoteReplaced((ulong)at, (ulong)length);
                Array.Fill(replaced, true, at, length);
            }

            Assert.True(guest.TryWrite(0, bytes));
            var copies = new List<BufferCopy> { new(0, 0, space) };
            ulong total = space;
            uploads.Apply(0, copies, ref total);
            var sent = new bool[space];
            foreach (var copy in copies) Array.Fill(sent, true, (int)copy.DstOffset, (int)copy.Size);
            for (var index = 0; index < space; index++) Assert.True(sent[index] || (bytes[index] == held[index] && !replaced[index]));
            var shadows = new byte[space];
            Assert.True(uploads.StageSweepPiece(0, shadows, static (_, _) => false));
            Assert.Equal(bytes, shadows);
            held = bytes;
        }
    }

    [Fact]
    public void AnIdenticalPageHasNoRuns() =>
        Assert.Empty(Runs(new byte[4096], new byte[4096]));

    [Fact]
    public void ARunEndsAtTheBytesThatDiffer()
    {
        var current = new byte[4096];
        foreach (var at in new[] { 0, 0x105, 0x106, 0x10A, 0x112, 4095 }) current[at] = 7;
        Assert.Equal(new (int Offset, int Length)[] { (0, 1), (0x105, 6), (0x112, 1), (4095, 1) }, Runs(new byte[4096], current));
    }

    // However many there are, a dword that did not change is in none of them.
    [Theory]
    [InlineData(8)]
    [InlineData(32)]
    [InlineData(80)]
    public void APageWithManyRunsKeepsThemApart(int stride)
    {
        var current = new byte[4096];
        for (var at = 0; at < 4096; at += stride) current[at] = 1;
        Assert.Equal(Enumerable.Range(0, (4095 + stride) / stride).Select(at => (at * stride, 1)), Runs(new byte[4096], current));
    }

    // The CPU changes one field of many records, and a shader has stored a flag into one of them that nobody has reported.
    [Fact]
    public void AnUploadOfManyChangesLeavesAnUnreportedStoreBetweenThem()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong page = TrackerLayout.PageBytes;
        const ulong record = 80;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var records = address + 9 * page;
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false, allowStream: false));
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, page));
        harness.Worker.Run(() => harness.StoreUnnoticed(buffer, offset + records - address + 40, 0x12345678));
        Assert.True(harness.Gpu.TryResolveFault(FaultKind.Write, records));
        for (var index = 0UL; index < 17; index++) harness.Write(records + index * record, [(byte)(index + 1)]);
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false, allowStream: false));
        var expected = new byte[17 * record];
        for (var index = 0; index < 17; index++) expected[index * (int)record] = (byte)(index + 1);
        BitConverter.TryWriteBytes(expected.AsSpan(40), 0x12345678);
        Assert.Equal(expected, harness.ReadBack(buffer, offset + records - address, 17 * record));
        harness.Shutdown();
    }

    // What the CPU changes may end right beside a flag that a shader stored, or lie on both sides of it.
    [Theory]
    [InlineData(4, 4)]
    [InlineData(1, 1)]
    [InlineData(20, 40)]
    public void AnUploadLeavesAnUnreportedStoreBetweenTheChangesOfTheCpu(int before, int behind)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong page = TrackerLayout.PageBytes;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var flags = address + 9 * page + 0x100;
        harness.Write(address + 9 * page, [.. Enumerable.Repeat((byte)0x80, (int)page)]);
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false, allowStream: false));
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, page));
        harness.Worker.Run(() => harness.StoreUnnoticed(buffer, offset + flags - address, 0));
        Assert.True(harness.Gpu.TryResolveFault(FaultKind.Write, flags));
        harness.Write(flags - (ulong)before, [1]);
        harness.Write(flags + 3 + (ulong)behind, [2]);
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false, allowStream: false));
        Assert.Equal(new byte[4], harness.ReadBack(buffer, offset + flags - address, 4));
        Assert.Equal([1], harness.ReadBack(buffer, offset + flags - (ulong)before - address, 1));
        Assert.Equal([2], harness.ReadBack(buffer, offset + flags + 3 + (ulong)behind - address, 1));
        harness.Shutdown();
    }

    // A page reported as stored keeps the shader's bytes through a later upload: only the dword the CPU changed
    // reaches the buffer, whether the page was uploaded or read back before.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUploadOfAReportedPageSendsOnlyTheCpuChange(bool readBack)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));

        // The CPU wrote the page, then the report arrives: the page stays with the CPU and is tracked.
        harness.Write(address + 0x100, [1, 1, 1, 1]);
        if (!readBack) harness.Cache.InvalidateMemory(address + 0x100, 4);
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, Page));
        Assert.True(harness.Cache.TrackedPages >= 1);

        // The first upload of the tracked page is whole and makes the shadow. A page the CPU had not written is the shader's:
        // the CPU reads it back, with the others of the report.
        if (readBack) Assert.True(harness.Cache.TrySynchronizeCpuRead(address, 4));
        harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        Assert.Equal(readBack ? 4 : 1, harness.Cache.ShadowPages);

        // A shader stores into the buffer; the CPU changes another dword of the same page. The diff sends only that one: the
        // shader's dwords at 0xFC and 0x108 on either side must survive.
        harness.Worker.Run(() =>
        {
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            foreach (var at in new ulong[] { 0xFC, 0x108, 0x200 })
            {
                var source = staging.Copy([0x78, 0x56, 0x34, 0x12], 4);
                buffer.CopyFrom(harness.Scheduler.Current, staging, source, offset + at, 4, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
            }
        });
        harness.Write(address + 0x100, [2, 2, 2, 2]);
        harness.Cache.InvalidateMemory(address + 0x100, 4);
        harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));

        Assert.Equal(new byte[] { 2, 2, 2, 2 }, harness.ReadBack(buffer, offset + 0x100, 4));
        Assert.Equal(new byte[] { 0x78, 0x56, 0x34, 0x12 }, harness.ReadBack(buffer, offset + 0xFC, 4));
        Assert.Equal(new byte[] { 0x78, 0x56, 0x34, 0x12 }, harness.ReadBack(buffer, offset + 0x108, 4));
        Assert.Equal(new byte[] { 0x78, 0x56, 0x34, 0x12 }, harness.ReadBack(buffer, offset + 0x200, 4));
        harness.Shutdown();
    }

    // A cull stores a flag per instance into memory the CPU fills behind it, and no report has named that page yet, only another one of its block. The CPU
    // stores beside the flags and the page goes up again, in front of the report or behind it: the flags stay.
    [Theory]
    [InlineData("store", false)]
    [InlineData("store", true)]
    [InlineData("store behind a read-back", false)]
    [InlineData("store over GPU bytes", true)]
    [InlineData("write of the emulator", false)]
    [InlineData("copy of the emulator", true)]
    public void TheFirstUploadBehindAStoreNobodyReportedSendsOnlyWhatTheCpuChanged(string how, bool reported)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong page = TrackerLayout.PageBytes;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var (flags, beside) = (address + 9 * page, address + 9 * page + 0x2C0);
        harness.Write(flags, [.. Enumerable.Repeat((byte)0x80, 0x2C0)]);
        (GpuBuffer Buffer, ulong Offset) Obtain() => harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false, allowStream: false);
        var (buffer, offset) = harness.Worker.Run(Obtain);
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, page));
        if (how.EndsWith("read-back") || how.EndsWith("GPU bytes"))
            harness.Worker.Run(() => harness.Cache.ObtainBuffer(beside + 0x100, 0x10, isWritten: true).Buffer.Fill(offset + beside + 0x100 - address, 0x10, 0x07070707));
        if (how.EndsWith("read-back")) Assert.True(harness.Cache.TrySynchronizeCpuRead(beside + 0x100, 4));

        harness.Worker.Run(() => harness.StoreUnnoticed(buffer, offset + flags - address, 0));
        if (how.EndsWith("emulator"))
        {
            using (harness.Gpu.BeginManagedWrite(beside, 4, emulatorWrite: how.StartsWith("copy"))) harness.Write(beside, [1, 2, 3, 4]);
        }
        else
        {
            Assert.True(harness.Gpu.TryResolveFault(FaultKind.Write, beside));
            harness.Write(beside, [1, 2, 3, 4]);
        }

        if (reported) harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(flags, page));
        _ = harness.Worker.Run(Obtain);
        Assert.Equal([0, 0, 0, 0, 0x80, 0x80, 0x80, 0x80], harness.ReadBack(buffer, offset + flags - address, 8));
        Assert.Equal([1, 2, 3, 4], harness.ReadBack(buffer, offset + beside - address, 4));

        // The page after that: another store beside the flags, and again no report of the shader's next one.
        harness.Worker.Run(() => harness.StoreUnnoticed(buffer, offset + flags + 4 - address, 0));
        Assert.True(harness.Gpu.TryResolveFault(FaultKind.Write, beside));
        harness.Write(beside, [5, 6, 7, 8]);
        _ = harness.Worker.Run(Obtain);
        Assert.Equal(new byte[8], harness.ReadBack(buffer, offset + flags - address, 8));
        Assert.Equal([5, 6, 7, 8], harness.ReadBack(buffer, offset + beside - address, 4));
        harness.Shutdown();
    }

    // The CPU writes the bytes that are there already: the upload sends nothing, and what was kept of the page goes with it.
    [Fact]
    public void AnUploadThatSendsNothingGivesBackWhatWasKept()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong page = TrackerLayout.PageBytes;
        var address = harness.MapBacked(0x10000, ReadWrite);
        void Obtain() => harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false, allowStream: false));
        Obtain();
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, page));
        var before = harness.Cache.ShadowPages;
        Assert.True(harness.Gpu.TryResolveFault(FaultKind.Write, address + 9 * page));
        Assert.Equal(before + 1, harness.Cache.ShadowPages);
        Obtain();
        Assert.Equal(before, harness.Cache.ShadowPages);
        harness.Shutdown();
    }

    private static bool OnGuestThread(Func<bool> run)
    {
        var result = false;
        var thread = new Thread(() => result = run());
        thread.Start();
        thread.Join();
        return result;
    }

    // The CPU stores to the page again while its upload is under way, and goes on behind it: the page is open, and no fault tells of that.
    [Fact]
    public void AStoreDuringAnUploadKeepsThePageForTheNextOne()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong page = TrackerLayout.PageBytes;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var (flags, beside) = (address + 9 * page, address + 9 * page + 0x2C0);
        harness.Write(flags, [.. Enumerable.Repeat((byte)0x80, 0x2C0)]);
        (GpuBuffer Buffer, ulong Offset) Obtain() => harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false, allowStream: false));
        var (buffer, offset) = Obtain();
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, page));
        Assert.True(harness.Gpu.TryResolveFault(FaultKind.Write, beside));
        harness.Write(beside, [1]);
        harness.Cache.StoreDiffAppliedForTest = () =>
        {
            harness.Cache.StoreDiffAppliedForTest = null;
            Assert.True(OnGuestThread(() => harness.Gpu.TryResolveFault(FaultKind.Write, beside + 0x40)));
            harness.Write(beside + 0x40, [2]);
        };
        _ = Obtain();
        Assert.Null(harness.Cache.StoreDiffAppliedForTest);

        harness.Worker.Run(() => harness.StoreUnnoticed(buffer, offset + flags - address, 0));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(flags));
        harness.Write(beside + 0x80, [3]);
        _ = Obtain();
        Assert.Equal([0, 0, 0, 0, 0x80, 0x80, 0x80, 0x80], harness.ReadBack(buffer, offset + flags - address, 8));
        for (byte store = 0; store < 3; store++)
            Assert.Equal([(byte)(store + 1)], harness.ReadBack(buffer, offset + beside + store * 0x40UL - address, 1));
        harness.Shutdown();
    }

    // The CPU's first store to a page comes while the sweep that takes it uploads another one.
    [Fact]
    public void AStoreDuringASweepNarrowsTheUploadOfThatSweep()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong page = TrackerLayout.PageBytes, block = TrackerLayout.BlockBytes;
        var mapped = harness.MapBacked(3 * block, ReadWrite);
        var first = (mapped + block - 1) & ~(block - 1);
        var (flags, beside) = (first + block + 9 * page, first + block + 9 * page + 0x2C0);
        harness.Write(flags, [.. Enumerable.Repeat((byte)0x80, 0x2C0)]);
        GuestSpan[] spans = [new GuestSpan(first, 0x10000), new GuestSpan(first + block, 0x10000)];
        var (buffer, offset) = harness.Worker.Run(() =>
        {
            _ = harness.Cache.ObtainBuffer(first, 0x10000, isWritten: false, allowStream: false);
            var bound = harness.Cache.ObtainBuffer(first + block, 0x10000, isWritten: false, allowStream: false);
            harness.Cache.PrepareBda(spans);
            harness.Cache.NoteDeviceAddressWrites(first, page);
            harness.Cache.NoteDeviceAddressWrites(first + block, page);
            return bound;
        });
        harness.Worker.Run(() => harness.StoreUnnoticed(buffer, offset + 9 * page, 0));
        Assert.True(harness.Gpu.TryResolveFault(FaultKind.Write, first + 9 * page));
        harness.Write(first + 9 * page, [1]);
        var swept = false;
        harness.Cache.StoreDiffAppliedForTest = () =>
        {
            harness.Cache.StoreDiffAppliedForTest = null;
            swept = harness.Protection(flags) == HostPageProtection.ReadOnly && OnGuestThread(() => harness.Gpu.TryResolveFault(FaultKind.Write, beside));
            harness.Write(beside, [2]);
        };
        harness.Worker.Run(() => harness.Cache.PrepareBda(spans));
        Assert.True(swept);
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(first + block, 0x10000, isWritten: false, allowStream: false));
        Assert.Equal([0, 0, 0, 0, 0x80, 0x80, 0x80, 0x80], harness.ReadBack(buffer, offset + 9 * page, 8));
        Assert.Equal([2], harness.ReadBack(buffer, offset + 9 * page + 0x2C0, 1));
        harness.Shutdown();
    }

    // The same page read through a small binding while the CPU has it: guest memory does not have the flags.
    [Fact]
    public void ASmallReadBehindAStoreNobodyReportedBindsTheStoredBytes()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong page = TrackerLayout.PageBytes;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var flags = address + 9 * page;
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false, allowStream: false));
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, page));
        harness.Worker.Run(() => harness.StoreUnnoticed(buffer, offset + flags - address, 0x12345678));
        Assert.True(harness.Gpu.TryResolveFault(FaultKind.Write, flags + 0x2C0));
        harness.Write(flags + 0x2C0, [1, 2, 3, 4]);
        var (bound, at) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(flags, 0x40, isWritten: false));
        Assert.Equal([0x78, 0x56, 0x34, 0x12], harness.ReadBack(bound, at, 4));
        harness.Shutdown();
    }

    // Kept bytes stand for what the buffer holds only when the page was clean in front of the upload that uses them, and only when nothing else gave
    // the buffer other bytes. Otherwise the page goes whole.
    [Fact]
    public void BytesKeptDuringAnUploadOrOfABufferThatDiffersDoNotNarrowIt()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const int size = StoreDiffUploads.PageBytes;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var page = address + size;
        var uploads = new StoreDiffUploads(harness.Memory);
        List<Silk.NET.Vulkan.BufferCopy> Send()
        {
            var total = (ulong)size;
            List<Silk.NET.Vulkan.BufferCopy> copies = [new(0, 0, size)];
            uploads.Apply(page, copies, ref total);
            return copies;
        }

        uploads.KeepBeforeStore(page, harness.Memory);
        Assert.False(uploads.ExpectsStores(page));
        uploads.DropShadows(page, size);
        uploads.Track(address, size);
        Assert.True(uploads.ExpectsStores(page));

        // Kept, stored to, uploaded: the store alone.
        uploads.KeepBeforeStore(page, harness.Memory);
        harness.Write(page + 8, [1]);
        uploads.NoteTaken(page, size);
        Assert.Equal([new Silk.NET.Vulkan.BufferCopy(0, 8, 1)], Send());
        uploads.DropShadows(page, size);
        Assert.Equal([new Silk.NET.Vulkan.BufferCopy(0, 0, size)], Send());

        // The CPU stores again behind the moment the upload took the page.
        uploads.NoteTaken(page, size);
        uploads.KeepBeforeStore(page, harness.Memory);
        harness.Write(page + 16, [1]);
        Assert.Equal([new Silk.NET.Vulkan.BufferCopy(0, 0, size)], Send());
        harness.Write(page + 17, [1]);
        uploads.NoteTaken(page, size);
        Assert.Equal([new Silk.NET.Vulkan.BufferCopy(0, 17, 1)], Send());

        // The buffer took bytes guest memory never had: nothing is kept until a whole upload.
        uploads.DropShadows(page, size);
        uploads.KeepBeforeStore(page, harness.Memory);
        Assert.False(uploads.AnyKept(page, size));
        harness.Write(page + 24, [1]);
        Assert.Equal([new Silk.NET.Vulkan.BufferCopy(0, 0, size)], Send());
        uploads.KeepBeforeStore(page, harness.Memory);
        Assert.True(uploads.AnyKept(page, size));

        // Taken for an upload before any report named its block, and stored to behind that: what the upload brings is not in what was kept.
        var other = page + size;
        var fresh = new StoreDiffUploads(harness.Memory);
        fresh.NoteTaken(other, size);
        fresh.Track(address, size);
        fresh.KeepBeforeStore(other, harness.Memory);
        harness.Write(other + 8, [2]);
        var bytes = (ulong)size;
        List<Silk.NET.Vulkan.BufferCopy> whole = [new(0, 0, size)];
        fresh.Apply(other, whole, ref bytes);
        Assert.Equal([new Silk.NET.Vulkan.BufferCopy(0, 0, size)], whole);
        harness.Shutdown();
    }

    // Rewriting the same text over a shader store must reach the buffer even when guest bytes equal the shadow.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TextTheCpuWritesAgainOverAShaderStoreReachesTheBuffer(bool cpuWroteThePageFirst, bool cpuChangesTextBeforeTheMerge)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily, harness.Scheduler.QueueGate);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var text = address + 0x300;
        byte[] glyphs = [.. Enumerable.Range(0, 64).Select(index => (byte)(index * 3 + 1))];
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));

        harness.Write(text, glyphs);
        harness.Cache.InvalidateMemory(text, (ulong)glyphs.Length);
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, Page));
        harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        Assert.Equal(1, harness.Cache.ShadowPages);
        Assert.Equal(glyphs, harness.ReadBack(buffer, offset + 0x300, (ulong)glyphs.Length));

        // The shader's store over the text, reported as such; the CPU may already be writing elsewhere in the page.
        if (cpuWroteThePageFirst)
        {
            harness.Cache.InvalidateMemory(address + 0x800, 4);
            harness.Write(address + 0x800, [9, 9, 9, 9]);
        }

        harness.Worker.Run(() =>
        {
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            var source = staging.Copy([.. Enumerable.Repeat((byte)0xEE, 16)], 16);
            buffer.CopyFrom(harness.Scheduler.Current, staging, source, offset + 0x310, 16, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
        });

        // The fault scan reports the store once its submission has completed.
        harness.Worker.Run(() =>
        {
            harness.Scheduler.Finish();
            harness.Cache.NoteDeviceAddressWrites(address + 0x310, 16);
        });

        // A CPU write that lands before the merge may be newer than the shader's bytes: the merge leaves it.
        byte[] other = [.. glyphs.Select(value => (byte)(value ^ 0x5A))];
        if (cpuChangesTextBeforeTheMerge)
        {
            harness.Cache.InvalidateMemory(text, (ulong)other.Length);
            harness.Write(text, other);
        }

        harness.Worker.Run(() => harness.Scheduler.Finish());
        LandMerges(harness);

        Assert.Equal(0, harness.Cache.PendingShaderMerges);

        if (cpuChangesTextBeforeTheMerge)
        {
            // The merge left the CPU's newer bytes alone, in guest memory and on their way to the buffer.
            Assert.Equal(other, harness.Read(text, other.Length));
            harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
            Assert.Equal(other, harness.ReadBack(buffer, offset + 0x300, (ulong)other.Length));
        }
        else
        {
            // The CPU writes the same text again.
            harness.Cache.InvalidateMemory(text, (ulong)glyphs.Length);
            harness.Write(text, glyphs);
            harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
            Assert.Equal(glyphs, harness.ReadBack(buffer, offset + 0x300, (ulong)glyphs.Length));
        }

        StopReadbacks(harness);
    }

    // Guest memory has a merged store, so the command stream copies it there, and the CPU can read the copy without waiting for the GPU.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACopyFromAMergedPageLeavesItsTargetToTheCpu(bool stored)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily, harness.Scheduler.QueueGate);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var target = harness.MapBacked(0x10000, ReadWrite);
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        harness.Cache.InvalidateMemory(address + 0x300, 4);
        harness.Write(address + 0x300, [1, 2, 3, 4]);
        if (stored)
        {
            harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, Page));
            harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
            harness.Cache.InvalidateMemory(address + 0x800, 4);
            harness.Write(address + 0x800, [9, 9, 9, 9]);
            harness.Worker.Run(() =>
            {
                harness.StoreUnnoticed(buffer, offset + 0x310, 0xEEEEEEEE);
                harness.Cache.ProcessPendingFaultBuffer();
                harness.Scheduler.Finish();
                harness.Scheduler.RunCompletedOperations();
                harness.Cache.NoteDeviceAddressWrites(address + 0x310, 4);
            });
            harness.Worker.Run(() => harness.Scheduler.Finish());
            LandMerges(harness);
            Assert.Equal(0, harness.Cache.PendingShaderMerges);
            Assert.Equal(0xEEEEEEEE, harness.ReadUInt32(address + 0x310));
            Assert.False(harness.Cache.HasUnreportedStores);
        }

        harness.Worker.Run(() => harness.Cache.CopyBuffer(target, address + 0x310, 4, false, false));
        var onGpu = harness.Cache.HasGpuDirtyPages(target, 4);
        StopReadbacks(harness);
        Assert.False(onGpu);
    }

    // Only some pages are read back at once. The others follow while nothing else is submitted.
    [Fact]
    public void EveryStoreOfManyPagesReachesGuestMemory()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily, harness.Scheduler.QueueGate);
        const int pages = 7;
        var address = harness.MapBacked(0x40000, ReadWrite);
        ulong[] stores = [.. Enumerable.Range(0, pages).Select(index => address + 2 * (ulong)index * Page + 0x310)];
        ulong size = 2 * pages * Page;
        void WriteOnCpu(byte value)
        {
            foreach (var store in stores)
            {
                harness.Cache.InvalidateMemory(store + 0x400, 4);
                harness.Write(store + 0x400, [value, value, value, value]);
            }
        }

        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, isWritten: false));
        WriteOnCpu(1);
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, size));
        harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, isWritten: false));
        WriteOnCpu(2);
        harness.Worker.Run(() =>
        {
            foreach (var store in stores) buffer.Fill(offset + (store - address), 4, 0xEEEEEEEE);
            harness.Scheduler.Finish();
            foreach (var store in stores) harness.Cache.NoteDeviceAddressWrites(store, 4);
        });
        LandMerges(harness);

        Assert.Equal(0, harness.Cache.PendingShaderMerges);
        Assert.All(stores, store => Assert.Equal(0xEEEEEEEE, harness.ReadUInt32(store)));
        StopReadbacks(harness);
    }

    // The shadow must describe the buffer. The guest CPU writes an indirect draw record's template, and the diff
    // snapshots it; before the upload stages the page, the guest fills the record (a new allocation) and then writes
    // the same template again. The buffer must end with the template: the second write equals the shadow, so the
    // diff sends nothing for it, and the buffer keeps whatever the first upload staged.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABufferHoldsTheShadowedBytesWhenGuestMemoryChangesBeforeStaging(bool sweep)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        void Upload() => harness.Worker.Run(() =>
        {
            if (sweep) harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
            else harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false);
        });
        var record = address + 0x100;
        byte[] previous = [.. Enumerable.Repeat((byte)5, 20)];
        byte[] template = [0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] fill = [.. Enumerable.Repeat((byte)0x81, 20)];
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));

        // A shader stored to the page; its first tracked upload makes the shadow with the previous record.
        harness.Write(record, previous);
        harness.Cache.InvalidateMemory(record, 20);
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, Page));
        // The next page has no shadow and goes in the same copy.
        harness.Write(address + Page, previous);
        harness.Cache.InvalidateMemory(address + Page, 20);
        Upload();
        Assert.Equal(1, harness.Cache.ShadowPages);

        // The template is diffed; the fill lands between the diff and the staging.
        harness.Write(record, template);
        harness.Cache.InvalidateMemory(record, 20);
        harness.Cache.StoreDiffAppliedForTest = () =>
        {
            harness.Cache.StoreDiffAppliedForTest = null;
            harness.Write(record, fill);
        };
        Upload();
        Assert.Null(harness.Cache.StoreDiffAppliedForTest);

        // The fill's write fault, then the template again.
        harness.Cache.InvalidateMemory(record, 20);
        harness.Write(record, template);
        Upload();

        Assert.Equal(template, harness.ReadBack(buffer, offset + 0x100, 20));
        Assert.Equal(previous, harness.ReadBack(buffer, offset + Page, 20));
        harness.Shutdown();
    }

    // A shadow describes one owner's buffer. The collector retires an owner and gives its pages back to the CPU;
    // the next owner of the page starts with memory that holds none of the shadow's bytes, so its first upload must be
    // whole. Diffed against the old shadow, the record's template (unchanged since) would never reach it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewOwnerOfARetiredPageReceivesTheWholePage(bool reportedPagesDownload)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var record = address + 0x100;
        byte[] template = [0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var (old, oldOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));

        harness.Write(record, template);
        harness.Cache.InvalidateMemory(record, 20);
        // Reported beyond the record's page, the owner holds GPU-written pages and retires through a download.
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, reportedPagesDownload ? Page : StoreDiffUploads.PageBytes));
        harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        Assert.Equal(1, harness.Cache.ShadowPages);

        // Memory a later buffer may reuse holds the allocator's fill; then the owner retires and the range goes back to
        // the CPU.
        harness.Worker.Run(() => old.Fill(oldOffset + 0x100, 0x100, 0x81818181));
        harness.Cache.SetCollectionThresholds(1, reportedPagesDownload ? 1UL : ulong.MaxValue);
        harness.Worker.Run(() =>
        {
            for (var tick = 0; tick < 161 && harness.Cache.BufferCount != 0; tick++)
            {
                harness.Cache.RunGarbageCollector();
                harness.Scheduler.Finish();
            }
        });
        Assert.Equal(0, harness.Cache.BufferCount);
        Assert.True(template.AsSpan().SequenceEqual(harness.Read(record, 20)), "guest memory lost the template");
        harness.Cache.SetCollectionThresholds(ulong.MaxValue, ulong.MaxValue);

        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        Assert.Equal(template, harness.ReadBack(buffer, offset + 0x100, 20));
        harness.Shutdown();
    }

    // The buffer's copy of a reported page changed without a download, or other memory is mapped there: the next upload is whole, also
    // where the CPU stores what the last one sent, and nothing that was read back before gets into guest memory.
    [Theory]
    [InlineData("mapped anew")]
    [InlineData("mapped anew behind a read-back")]
    [InlineData("remapped")]
    [InlineData("taken by an image readback")]
    [InlineData("filled from an image")]
    public void AnUploadOverBytesTheShadowNeverSawIsWhole(string how)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily, harness.Scheduler.QueueGate);
        var address = harness.MapBacked(0x10000, ReadWrite);
        const int size = StoreDiffUploads.PageBytes;
        byte[] sent = [.. Enumerable.Repeat((byte)1, size)];
        void Write()
        {
            harness.Cache.InvalidateMemory(address, size);
            harness.Images.InvalidateMemory(address, size);
            harness.Write(address, sent);
        }

        void Report() => harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, size));
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        Write();
        Report();
        harness.Worker.Run(() =>
        {
            _ = harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: how is "remapped" or "taken by an image readback");
            buffer.Fill(offset, size, 0x09090909);
            harness.Scheduler.Finish();
        });
        Assert.Equal(1, harness.Cache.ShadowPages);

        switch (how)
        {
            case "remapped":
                Assert.True(harness.Worker.Run(() => harness.Cache.MarkRemappedWithoutDownload(address, size)));
                break;
            case "taken by an image readback":
                using (var staging = new GpuBuffer(_vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, size))
                    harness.Worker.Run(() =>
                    {
                        Assert.True(harness.Cache.TakeGpuBytesIntoReadback(address, size, staging, 0));
                        harness.Scheduler.Finish();
                    });
                break;
            case "filled from an image":
                var request = Color32(address, size / 4);
                var image = harness.Acquire(ref request);
                Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, size, 0x09090909)));
                harness.MarkGpuWritten(image);
                Assert.True(harness.Worker.Run(() => harness.Images.TrySynchronizeBufferFromImage(buffer, address, size)));
                break;
            default:
                if (how == "mapped anew behind a read-back")
                {
                    Write();
                    Report();
                    Assert.Equal(1, harness.Cache.PendingShaderMerges);
                }

                harness.Gpu.Unregister(address, Page);
                harness.Gpu.Register(address, Page, ReadWrite);
                break;
        }

        Write();
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        LandMerges(harness);

        Assert.Equal(sent, harness.Read(address, size));
        Assert.Equal(sent, harness.ReadBack(buffer, offset, size));
        StopReadbacks(harness);
    }

    // The queue writes a value into both copies of a reported page, and the CPU puts the old one back: a label or counter it resets.
    [Theory]
    [InlineData("store")]
    [InlineData("store over GPU bytes")]
    [InlineData("fill")]
    [InlineData("fill of metadata")]
    public void TheOldValueReachesTheBufferAgainAfterAWriteOfTheQueue(string how)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var label = address + 0x40;
        byte[] old = [1, 1, 1, 1, 1, 1, 1, 1], written = [9, 9, 9, 9, 9, 9, 9, 9];
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        harness.Cache.InvalidateMemory(label, 8);
        harness.Write(label, old);
        harness.Worker.Run(() =>
        {
            harness.Cache.NoteDeviceAddressWrites(address, StoreDiffUploads.PageBytes);
            _ = harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false);
            switch (how)
            {
                case "store": harness.Cache.WriteHostMemory(label, written); break;
                case "store over GPU bytes": Assert.True(harness.Cache.TryWriteOverGpuBytes(label, written)); break;
                case "fill": harness.Cache.FillBuffer(label, 8, 0x09090909, isGds: false); break;
                default: harness.Cache.FillDccMetadata(label, 8, 0x09090909); break;
            }
        });
        Assert.Equal(1, harness.Cache.ShadowPages);
        Assert.Equal(written, harness.Read(label, 8));
        Assert.Equal(written, harness.ReadBack(buffer, offset + 0x40, 8));

        harness.Cache.InvalidateMemory(label, 8);
        harness.Write(label, old);
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        Assert.Equal(old, harness.ReadBack(buffer, offset + 0x40, 8));
        harness.Shutdown();
    }

    // The upload of the CPU's new bytes is still open when a store beside them is reported, and the CPU changes a field of the page for every
    // submission from then on: the shader's bytes arrive all the same, and the old ones in front of that upload never pass for them.
    [Fact]
    public void AMergeArrivesBehindTheUploadsOfItsPageWhileTheyGoOn()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily, harness.Scheduler.QueueGate);
        var address = harness.MapBacked(0x10000, ReadWrite);
        const int size = StoreDiffUploads.PageBytes;
        void Write(byte value, int from = 0, int length = size)
        {
            harness.Cache.InvalidateMemory(address + (ulong)from, (ulong)length);
            harness.Write(address + (ulong)from, [.. Enumerable.Repeat(value, length)]);
        }

        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        Write(1);
        harness.Worker.Run(() =>
        {
            harness.Cache.NoteDeviceAddressWrites(address, size);
            _ = harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false);
            harness.Scheduler.Finish();
        });
        Write(2);
        harness.Worker.Run(() =>
        {
            _ = harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false);
            buffer.Fill(offset + 0x100, 0x100, 0x81818181);
        });
        byte[] expected = [.. Enumerable.Repeat((byte)2, size)];
        expected.AsSpan(0x100, 0x100).Fill(0x81);
        void WriteField(byte value)
        {
            expected.AsSpan(0x800, 8).Fill(value);
            Write(value, 0x800, 8);
        }

        WriteField(3);
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, size));
        for (var round = 0; round < 300 && harness.Read(address + 0x100, 1)[0] != 0x81; round++)
        {
            WriteField((byte)(round % 7 + 4));
            harness.Worker.Run(() =>
            {
                _ = harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false);
                harness.Scheduler.Flush();
                harness.Cache.OnBatchSubmitted();
            });
            Thread.Sleep(1);
        }

        Assert.Equal(expected, harness.Read(address, size));
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        Assert.Equal(expected, harness.ReadBack(buffer, offset, size));
        StopReadbacks(harness);
    }

    // Reported pages whose merge finds every readback slot taken: the submissions until one is free do no work for them, and then all of them land.
    [Fact]
    public void PagesWaitingForAMergeCostNothingWithoutASlotAndThenLand()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var readback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily);
        harness.Cache.AsyncReadback = readback;
        const int pages = 64;
        const ulong page = TrackerLayout.PageBytes, bytes = pages * page;
        var address = harness.MapBacked(bytes, ReadWrite);
        harness.Worker.Run(() =>
        {
            (GpuBuffer Buffer, ulong Offset) Obtain() => harness.Cache.ObtainBuffer(address, bytes, isWritten: false, allowStream: false);
            var (buffer, offset) = Obtain();
            harness.Cache.NoteDeviceAddressWrites(address, page);
            for (var index = 1UL; index < pages; index++)
            {
                Assert.True(harness.Gpu.TryResolveFault(FaultKind.Write, address + index * page + 0x800));
                harness.Write(address + index * page + 0x800, [9]);
                harness.StoreUnnoticed(buffer, offset + index * page + 0x100, 0xEEEEEEEE);
            }

            harness.Scheduler.Finish();
            var taken = new List<VulkanAsyncReadback.Ticket>();
            while (readback.TryBegin([new ReadbackPiece(buffer, offset, 4)], harness.Scheduler.Timeline.LastSubmittedTick, out var ticket)) taken.Add(ticket!);
            harness.Cache.NoteDeviceAddressWrites(address + page, bytes - page);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var submission = 0; submission < 50; submission++) harness.Cache.OnBatchSubmitted();
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1 << 20);
            foreach (var ticket in taken)
            {
                readback.Wait(ticket);
                readback.Complete(ticket, null);
            }

            harness.Cache.OnBatchSubmitted();
        });
        LandMerges(harness);
        for (var index = 1UL; index < pages; index++)
            Assert.Equal(0xEEEEEEEE, BitConverter.ToUInt32(harness.ReadBacking(address + index * page + 0x100, 4)));
        StopReadbacks(harness);
        harness.Shutdown();
    }

    private static void LandMerges(CacheHarness harness)
    {
        for (var attempt = 0; attempt < 500 && harness.Cache.PendingShaderMerges != 0; attempt++)
        {
            harness.Worker.Run(() => harness.Cache.PumpEagerReadbacks());
            Thread.Sleep(2);
        }
    }

    private static void StopReadbacks(CacheHarness harness)
    {
        harness.Worker.Run(() =>
        {
            harness.Cache.Shutdown();
            harness.Cache.AsyncReadback?.Dispose();
            harness.Cache.AsyncReadback = null;
        });
        harness.Shutdown();
    }

    // What the CPU sent and took back while a page was read is none of a shader's, though the read saw it. And bytes that land while the
    // merge looks at the page stay, whichever comes first.
    [Fact]
    public void AMergeLeavesWhatWasSentSinceItsReadBeganAndWhatLandsMeanwhile()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        const int size = StoreDiffUploads.PageBytes;
        static byte[] Filled(byte value, int length = size) => [.. Enumerable.Repeat(value, length)];
        StoreDiffUploads Tracked()
        {
            var uploads = new StoreDiffUploads(harness.Memory);
            uploads.Track(address, size);
            return uploads;
        }

        void Send(StoreDiffUploads uploads, byte[] bytes)
        {
            harness.Write(address, bytes);
            var total = (ulong)size;
            uploads.Apply(address, [new Silk.NET.Vulkan.BufferCopy(0, 0, size)], ref total);
        }

        var sent = Tracked();
        Send(sent, Filled(2, size / 2));
        var begin = sent.BeginMerge(address, out var shadow)!;
        Send(sent, Filled(3, size / 2));
        Send(sent, Filled(2, size / 2));
        Assert.True(sent.TryMergeShaderBytes(address, shadow!, begin, Filled(3), harness.Memory));
        Assert.Equal([.. Filled(2, size / 2), .. Filled(3, size / 2)], harness.Read(address, size));

        // The queue writes four bytes, the CPU puts the old ones back, and a shader stored the four beside them: the buffer still holds the
        // queue's, so the next upload has them to send.
        var queued = Tracked();
        Send(queued, new byte[size]);
        begin = queued.BeginMerge(address, out shadow)!;
        queued.NoteDownloaded(address + 4, Filled(4, 4));
        Assert.True(queued.TryMergeShaderBytes(address, shadow!, begin, [.. Filled(3, 4), .. new byte[size - 4]], harness.Memory));
        Assert.Equal([.. Filled(3, 4), .. new byte[size - 4]], harness.Read(address, size));
        var total = (ulong)size;
        List<Silk.NET.Vulkan.BufferCopy> copies = [new(0, 0, size)];
        queued.Apply(address, copies, ref total);
        Assert.Equal([new Silk.NET.Vulkan.BufferCopy(0, 4, 4)], copies);

        // The CPU changed the four bytes beside those that a shader stored: each stays.
        var beside = Tracked();
        Send(beside, new byte[size]);
        begin = beside.BeginMerge(address, out shadow)!;
        harness.Write(address + 4, Filled(4, 4));
        Assert.True(beside.TryMergeShaderBytes(address, shadow!, begin, [.. Filled(3, 4), .. new byte[size - 4]], harness.Memory));
        Assert.Equal([.. Filled(3, 4), .. Filled(4, 4), .. new byte[size - 8]], harness.Read(address, size));

        using var start = new Barrier(2);
        for (var round = 0; round < 500; round++)
        {
            var uploads = Tracked();
            Send(uploads, new byte[size]);
            var before = uploads.BeginMerge(address, out var current)!;
            var landing = new Thread(() =>
            {
                start.SignalAndWait();
                harness.Write(address, Filled(2));
            });
            landing.Start();
            start.SignalAndWait();
            Assert.True(uploads.TryMergeShaderBytes(address, current!, before, Filled(3), harness.Memory));
            landing.Join();
            Assert.Equal(Filled(2), harness.Read(address, size));
        }

        harness.Shutdown();
    }

    // A shader stores a pointer as two words. A guest thread that reads it while they come into guest memory finds the old one or the new one.
    [Fact]
    public unsafe void AMergeBringsTwoWordsInOneStep()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        const int size = StoreDiffUploads.PageBytes;
        const long old = 0x1111111122222222, stored = 0x3333333344444444;
        var backing = (IGuestBackedSpace)harness.Memory;
        Assert.True(backing.TryEnterBackingAliasAccess(out var lease));
        Assert.True(backing.TryResolveBackingAlias(address, size, out var alias));
        var (done, halves) = (false, 0L);
        var guest = new Thread(() =>
        {
            for (var line = (long*)alias + 64; !Volatile.Read(ref done);)
                for (var index = 0; index < 8; index++)
                    if (Volatile.Read(ref line[index]) is var value && value is not (old or stored)) halves = value;
        });
        new Span<long>((void*)alias, size / sizeof(long)).Fill(old);
        guest.Start();
        var read = new byte[size];
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(read.AsSpan()).Fill(stored);
        try
        {
            for (var round = 0; round < 4000; round++)
            {
                for (var index = 0; index < size / sizeof(long); index++) Volatile.Write(ref ((long*)alias)[index], old);
                var uploads = new StoreDiffUploads(harness.Memory);
                uploads.Track(address, size);
                var total = (ulong)size;
                uploads.Apply(address, [new Silk.NET.Vulkan.BufferCopy(0, 0, size)], ref total);
                var begin = uploads.BeginMerge(address, out var shadow)!;
                Assert.True(uploads.TryMergeShaderBytes(address, shadow!, begin, read, harness.Memory));
                Assert.Equal(stored, ((long*)alias)[64]);
            }
        }
        finally
        {
            Volatile.Write(ref done, true);
            guest.Join();
            backing.ExitBackingAliasAccess(lease);
        }

        Assert.Equal(0, halves);
        harness.Shutdown();
    }

    // A file is read again over a structure that shaders changed in place: its bytes equal the ones uploaded first, and the buffer must hold
    // them all the same, whatever happens around the moment they land. What the read did not touch stays the shader's, byte by byte, also
    // between it and another small write.
    [Theory]
    [InlineData(0, StoreDiffUploads.PageBytes, "")]
    [InlineData(0, StoreDiffUploads.PageBytes, "a merge right behind")]
    [InlineData(0x84, 0x30b, "")]
    [InlineData(0x84, 0x30b, "a merge right behind")]
    [InlineData(0x84, 0x30b, "an upload and a store right before")]
    [InlineData(0x84, 0x30b, "a fill of the emulator")]
    public void AFileReadAgainOverAShaderStoreReachesTheBufferWhole(int start, int length, string meanwhile)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily, harness.Scheduler.QueueGate);
        var address = harness.MapBacked(0x10000, ReadWrite);
        byte[] file = [.. Enumerable.Repeat((byte)1, StoreDiffUploads.PageBytes)];
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        void Read(int from, int count, Action? before = null, Action? behind = null)
        {
            var range = address + (ulong)from;
            using var write = harness.Gpu.BeginManagedWrite(range, (ulong)count, emulatorWrite: true);
            before?.Invoke();
            harness.Write(range, file.AsSpan(from, count).ToArray());
            behind?.Invoke();
        }

        void Report() => harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, StoreDiffUploads.PageBytes));
        void UploadAndStore() => harness.Worker.Run(() =>
        {
            _ = harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false);
            buffer.Fill(offset + 0x80, 0x380, 0x81818181);
            buffer.Fill(offset + 0x800, 0x100, 0x82828282);
            harness.Scheduler.Finish();
        });

        Read(0, file.Length);
        Report();
        UploadAndStore();
        Assert.Equal(1, harness.Cache.ShadowPages);
        if (meanwhile == "a merge right behind")
        {
            Read(0x600, 8);
            Report();
            Assert.Equal(1, harness.Cache.PendingShaderMerges);
        }

        if (meanwhile == "a fill of the emulator") Assert.True(harness.Gpu.TryWriteProtected(address + (ulong)start, 1, (ulong)length, fill: true));
        else Read(start, length, meanwhile == "an upload and a store right before" ? UploadAndStore : null, () => LandMerges(harness));

        Read(0x3b2, 3);
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        var expected = file.ToArray();
        expected.AsSpan(0x80, 0x380).Fill(0x81);
        expected.AsSpan(0x800, 0x100).Fill(0x82);
        foreach (var (from, count) in new[] { (start, length), (0x3b2, 3) }) file.AsSpan(from, count).CopyTo(expected.AsSpan(from));
        Assert.Equal(expected, harness.ReadBack(buffer, offset, StoreDiffUploads.PageBytes));
        // A merge brings the CPU the same stores.
        Assert.Equal(length != file.Length && meanwhile == "a merge right behind" ? expected : file, harness.Read(address, StoreDiffUploads.PageBytes));
        StopReadbacks(harness);
    }

    // A shader stored to a reported page; the CPU then changes another dword of it. The page is the CPU's (CPU-dirty, never
    // GPU-dirty), so a small read of the shader's bytes passes the stream-copy gate, and guest memory does not hold them yet.
    // Through the resident buffer the diff upload keeps them; a guest copy must not bind older bytes than that. Reported
    // alone, the read's page is the highest tracked one.
    [Theory]
    [InlineData(StoreDiffUploads.PageBytes)]
    [InlineData((int)Page)]
    public void ASmallReadOfAShaderStoreOnAReportedPageBindsTheStoredBytes(int reportedBytes)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        harness.Write(address + 0x100, [1, 1, 1, 1]);
        harness.Cache.InvalidateMemory(address + 0x100, 4);
        harness.Worker.Run(() => harness.Cache.NoteDeviceAddressWrites(address, (ulong)reportedBytes));
        harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));

        byte[] sentinel = [0x78, 0x56, 0x34, 0x12];
        harness.Worker.Run(() =>
        {
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            var source = staging.Copy(sentinel, 4);
            buffer.CopyFrom(harness.Scheduler.Current, staging, source, offset + 0x200, 4, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
        });
        harness.Write(address + 0x100, [2, 2, 2, 2]);
        harness.Cache.InvalidateMemory(address + 0x100, 4);
        Assert.True(harness.Cache.HasCpuDirtyPages(address, Page));

        var (bound, at) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x200, 16, isWritten: false));
        Assert.Equal(sentinel, harness.ReadBack(bound, at, 4));
        harness.Shutdown();
    }
}
