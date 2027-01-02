// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Text;
using SharpEmu.HLE;
using SharpEmu.Libs.SaveData;
using Xunit;

namespace SharpEmu.Libs.Tests.SaveData;

// Exercises the mount / event / param / delete exports end to end against a
// temp save root. Shares the environment-pinning collection so it never runs
// alongside other tests that mutate SHARPEMU_SAVEDATA_DIR.
[Collection("SaveDataMemoryState")]
public sealed class SaveDataExportsTests : IDisposable
{
    private const ulong Base = 0x2_0000_0000;
    private const int UserId = 0x1001;
    private const string TitleId = "SDEXPORTTEST";
    private const string MountPoint = "/savedata0";
    private const string DirName = "SAVE0000";

    private const ulong MountParam = Base + 0x100;
    private const ulong MountResult = Base + 0x200;
    private const ulong DirNamePtr = Base + 0x300;
    private const ulong MountPointStr = Base + 0x340;
    private const ulong EventOut = Base + 0x400;
    private const ulong ParamStruct = Base + 0x500;
    private const ulong DeleteParam = Base + 0xC00;
    private const ulong SyncParam = Base + 0xC80;
    private const ulong SetupParam = Base + 0xD00;
    private const ulong SetupResult = Base + 0xD80;
    private const ulong TransactionOut = Base + 0xE00;
    private const ulong StaleR8 = Base + 0xE08;
    private const ulong StaleR9 = Base + 0xE10;
    private const ulong PrepareParam = Base + 0xE20;
    private const ulong CommitParam = Base + 0xE60;
    private const ulong SecondMountParam = Base + 0xF00;
    private const ulong SecondMountResult = Base + 0xF80;
    private const ulong SecondDirNamePtr = Base + 0x1000;
    private const ulong MountInfo = Base + 0x1080;
    private const ulong SearchCond = Base + 0x1100;
    private const ulong SearchResult = Base + 0x1140;
    private const ulong SearchDirNames = Base + 0x1180;
    private const ulong SearchInfos = Base + 0x1200;
    private const ulong BackupParam = Base + 0x1300;
    private const ulong BackupTitleId = Base + 0x1380;
    private const ulong BackupDirName = Base + 0x13C0;
    private const ulong Unmapped = Base + 0x2_0000;

    private const int NotFound = unchecked((int)0x809F0008);
    private const int NoEvent = unchecked((int)0x809F0008);
    private const int ParameterError = unchecked((int)0x809F0000);
    private const int MemoryFault = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    private const int MountBusy = unchecked((int)0x809F0003);
    private const int ResourceBusy = unchecked((int)0x809F001B);
    private const uint MountModeCreate = 1u << 2;
    private const string BackupTitle = "PPSA10067";
    private const string BackupDirectory = "SLOT_WITH_32_CHARACTERS_12345678";

    private readonly FakeCpuMemory _memory = new(Base, 0x10000);
    private readonly CpuContext _ctx;
    private readonly string _root;
    private readonly string? _previousRoot;

    public SaveDataExportsTests()
    {
        _ctx = new CpuContext(_memory, Generation.Gen5);
        _root = Path.Combine(Path.GetTempPath(), $"sharpemu-sdexport-{Guid.NewGuid():N}");
        _previousRoot = Environment.GetEnvironmentVariable("SHARPEMU_SAVEDATA_DIR");
        Environment.SetEnvironmentVariable("SHARPEMU_SAVEDATA_DIR", _root);
        SaveDataExports.ConfigureApplicationInfo(TitleId);
    }

    public void Dispose()
    {
        SaveDataExports.ConfigureApplicationInfo(null);
        Environment.SetEnvironmentVariable("SHARPEMU_SAVEDATA_DIR", _previousRoot);
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string SlotDir => Path.Combine(_root, TitleId, DirName);

    private void WriteAscii(ulong address, string value)
    {
        var bytes = new byte[value.Length + 1];
        Encoding.ASCII.GetBytes(value).CopyTo(bytes, 0);
        Assert.True(_memory.TryWrite(address, bytes));
    }

    private CpuContext Reg(ulong rdi = 0, ulong rsi = 0, ulong rdx = 0, ulong rcx = 0)
    {
        _ctx[CpuRegister.Rdi] = rdi;
        _ctx[CpuRegister.Rsi] = rsi;
        _ctx[CpuRegister.Rdx] = rdx;
        _ctx[CpuRegister.Rcx] = rcx;
        return _ctx;
    }

    private int Mount(
        uint mountMode = MountModeCreate,
        string dirName = DirName,
        ulong mountParam = MountParam,
        ulong mountResult = MountResult,
        ulong dirNamePointer = DirNamePtr)
    {
        WriteAscii(dirNamePointer, dirName);
        Span<byte> param = stackalloc byte[0x30];
        param.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(param, UserId);
        BinaryPrimitives.WriteUInt64LittleEndian(param[0x08..], dirNamePointer);
        BinaryPrimitives.WriteUInt32LittleEndian(param[0x20..], mountMode);
        Assert.True(_memory.TryWrite(mountParam, param));
        return SaveDataExports.SaveDataMount3(Reg(rdi: mountParam, rsi: mountResult));
    }

    [Fact]
    public void GetEventResult_WhenNoEvents_ReportsNoEvent()
    {
        Assert.Equal(NoEvent, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
    }

    [Fact]
    public void GetEventResult_NullOut_ReturnsParameterError()
    {
        Assert.Equal(ParameterError, SaveDataExports.SaveDataGetEventResult(Reg(rsi: 0)));
    }

    [Fact]
    public void Backup_QueuesCompleteBackupEndEvent_ThenDrains()
    {
        WriteAscii(BackupTitleId, BackupTitle);
        WriteAscii(BackupDirName, BackupDirectory);
        WriteBackupParam(BackupTitleId, BackupDirName);

        Assert.Equal(0, SaveDataExports.SaveDataBackup(Reg(rdi: BackupParam)));

        var initialized = new byte[0x70];
        Array.Fill(initialized, (byte)0xCC);
        Assert.True(_memory.TryWrite(EventOut, initialized));
        Assert.Equal(0, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));

        var ev = new byte[0x70];
        Assert.True(_memory.TryRead(EventOut, ev));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(ev));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(ev.AsSpan(0x04)));
        Assert.Equal(UserId, BinaryPrimitives.ReadInt32LittleEndian(ev.AsSpan(0x08)));
        Assert.Equal(BackupTitle, Encoding.ASCII.GetString(ev, 0x10, 0x10).TrimEnd('\0'));
        Assert.Equal(BackupDirectory, Encoding.ASCII.GetString(ev, 0x20, 0x20).TrimEnd('\0'));
        Assert.All(ev[0x1A..0x20], value => Assert.Equal((byte)0, value));
        Assert.All(ev[0x40..0x68], value => Assert.Equal((byte)0, value));
        Assert.All(ev[0x68..0x70], value => Assert.Equal((byte)0xCC, value));
        Assert.Equal(NoEvent, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
    }

    [Fact]
    public void Backup_NullParameterOrDirectory_ReturnsParameterWithoutEvent()
    {
        Assert.Equal(ParameterError, SaveDataExports.SaveDataBackup(Reg(rdi: 0)));

        WriteBackupParam(titleIdAddress: 0, dirNameAddress: 0);
        Assert.Equal(ParameterError, SaveDataExports.SaveDataBackup(Reg(rdi: BackupParam)));
        Assert.Equal(NoEvent, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Backup_InvalidNestedPointer_ReturnsMemoryFaultWithoutEvent(bool invalidTitle)
    {
        WriteAscii(BackupTitleId, BackupTitle);
        WriteAscii(BackupDirName, BackupDirectory);
        WriteBackupParam(
            invalidTitle ? Unmapped : BackupTitleId,
            invalidTitle ? BackupDirName : Unmapped);

        Assert.Equal(MemoryFault, SaveDataExports.SaveDataBackup(Reg(rdi: BackupParam)));
        Assert.Equal(NoEvent, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
    }

    [Fact]
    public void Backup_InvalidStructurePointer_ReturnsMemoryFaultWithoutEvent()
    {
        Assert.Equal(MemoryFault, SaveDataExports.SaveDataBackup(Reg(rdi: Unmapped)));
        Assert.Equal(NoEvent, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
    }

    [Fact]
    public void SyncSaveDataMemory_PostsSyncEndEvent_DrainedOnce()
    {
        // Setup the memory blob so sync succeeds.
        Span<byte> setup = stackalloc byte[0x10];
        setup.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(setup[0x04..], UserId);
        BinaryPrimitives.WriteUInt64LittleEndian(setup[0x08..], 0x1000);
        Assert.True(_memory.TryWrite(SetupParam, setup));
        Assert.Equal(0, SaveDataExports.SaveDataSetupSaveDataMemory2(Reg(rdi: SetupParam, rdx: SetupResult)));

        Span<byte> sync = stackalloc byte[0x10];
        sync.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(sync, UserId);
        Assert.True(_memory.TryWrite(SyncParam, sync));
        Assert.Equal(0, SaveDataExports.SaveDataSyncSaveDataMemory(Reg(rdi: SyncParam)));

        // The queued SAVE_DATA_MEMORY_SYNC_END (type 3) event is delivered once.
        Assert.Equal(0, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
        Assert.True(_ctx.TryReadUInt32(EventOut + 0x00, out var type));
        Assert.Equal(3u, type);
        Assert.True(_ctx.TryReadInt32(EventOut + 0x04, out var errorCode));
        Assert.Equal(0, errorCode);

        var ev = new byte[0x68];
        Assert.True(_memory.TryRead(EventOut, ev));
        Assert.Equal(TitleId[..10], Encoding.ASCII.GetString(ev, 0x10, 0x10).TrimEnd('\0'));
        Assert.Equal("sce_sdmemory", Encoding.ASCII.GetString(ev, 0x20, 0x20).TrimEnd('\0'));

        Assert.Equal(NoEvent, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
    }

    private int ConvertSlot(string source, string? destination, ulong blocks = 128)
    {
        WriteAscii(DirNamePtr, source);
        if (destination != null) WriteAscii(SecondDirNamePtr, destination);
        var ctx = Reg(rdi: DeleteParam);
        Assert.True(ctx.TryWriteUInt32(DeleteParam, UserId));
        Assert.True(ctx.TryWriteUInt64(DeleteParam + 0x08, DirNamePtr));
        Assert.True(ctx.TryWriteUInt64(DeleteParam + 0x10, destination == null ? 0 : SecondDirNamePtr));
        Assert.True(ctx.TryWriteUInt64(DeleteParam + 0x18, blocks));
        return SaveDataExports.SaveDataConvert(ctx);
    }

    [Theory]
    [InlineData("sce_sdmemory1", DirName)]
    [InlineData("sce_sdmemory2", DirName)]
    [InlineData("sce_sdmemory3", DirName)]
    [InlineData(DirName, "sce_sdmemory1")]
    [InlineData(DirName, "sce_sdmemory2")]
    [InlineData(DirName, "sce_sdmemory3")]
    public void Convert_RejectsNumberedMemorySlots(string source, string destination)
    {
        var titleRoot = Path.GetDirectoryName(SlotDir)!;
        var sourcePath = Path.Combine(titleRoot, source);
        SaveDataStorage.WriteMetadata(sourcePath, new SaveDataMetadata { Blocks = 48 });

        Assert.Equal(ParameterError, ConvertSlot(source, destination));
        Assert.Equal(48ul, SaveDataStorage.ReadMetadata(sourcePath).Blocks);
        Assert.False(Directory.Exists(Path.Combine(titleRoot, destination)));
        Assert.Equal(NoEvent, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
    }

    [Theory]
    [InlineData("sce_sdmemory.", NoEvent)]
    [InlineData("ScE_SdMeMoRy1...", NoEvent)]
    [InlineData("sce_sdmemory2.", NoEvent)]
    [InlineData("sce_sdmemory3..", NoEvent)]
    [InlineData("sce_sdmemory1 ", ParameterError)]
    [InlineData("sce_sdmemory2. . ", ParameterError)]
    public void Convert_ChecksReservedSlotAliasesBeforeSourceLookup(string name, int expectedOnUnix)
    {
        var expected = OperatingSystem.IsWindows() ? ParameterError : expectedOnUnix;
        var results = (ConvertSlot(name, DirName), ConvertSlot(DirName, name));
        Assert.Equal((expected, expected), results);
    }

    [Fact]
    public void Convert_WithoutDestinationOrSize_ChecksSlotWithoutResizingOrPostingAnEvent()
    {
        const int NoNeedConvert = unchecked((int)0x809F001E);
        Assert.Equal(NotFound, ConvertSlot(DirName, null, 0));
        Assert.False(Directory.Exists(SlotDir));

        var metadata = new SaveDataMetadata { Blocks = 128, Title = "Existing save" };
        SaveDataStorage.WriteMetadata(SlotDir, metadata);
        Assert.Equal(0, Mount(mountMode: 1));
        Assert.Equal(MountBusy, ConvertSlot(DirName, null, 0));
        WriteAscii(MountPointStr, MountPoint);
        Assert.Equal(0, SaveDataExports.SaveDataUmount2(Reg(rsi: MountPointStr)));

        Assert.Equal(NoNeedConvert, ConvertSlot(DirName, null, 0));
        Assert.Equal(unchecked((ulong)NoNeedConvert), _ctx[CpuRegister.Rax]);
        // With a new name zero blocks mean the same size too, and answer as that size does.
        Assert.Equal(ConvertSlot(DirName, "SAVE0001", 128), ConvertSlot(DirName, "SAVE0001", 0));
        Assert.Equal(metadata, SaveDataStorage.ReadMetadata(SlotDir));
        Assert.Equal(NoEvent, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(47, false)]
    [InlineData(16385, false)]
    public void Convert_RejectsInvalidResizeRequests(int blocks, bool rename)
    {
        Assert.Equal(ParameterError, ConvertSlot(DirName, rename ? "SAVE0001" : null, (ulong)blocks));
        Assert.Equal(NoEvent, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
    }

    [Fact]
    public void Convert_WithoutSize_StillReportsInvalidStoredCapacityInCompletion()
    {
        SaveDataStorage.WriteMetadata(SlotDir, new SaveDataMetadata { Blocks = 1 });

        Assert.Equal(0, ConvertSlot(DirName, null, 0));
        Assert.Equal(0, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
        Assert.True(_ctx.TryReadUInt32(EventOut, out var type));
        Assert.Equal(5u, type);
        Assert.True(_ctx.TryReadInt32(EventOut + 4, out var error));
        Assert.Equal(unchecked((int)0x809F000F), error);
        Assert.Equal(NoEvent, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
    }

    // Titles mount as usual after "not found" or "no need to convert"; any other result is their save error path.
    [Theory]
    [InlineData("sce_sdmemory4")]
    [InlineData("ordinary.slot")]
    public void Convert_ReportsNotFoundThenNoNeedToConvert(string renamed)
    {
        const int NoNeedConvert = unchecked((int)0x809F001E);
        WriteAscii(SecondDirNamePtr, DirName);
        Span<byte> convert = stackalloc byte[0x38];
        convert.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(convert, UserId);
        BinaryPrimitives.WriteUInt64LittleEndian(convert[0x08..], SecondDirNamePtr);
        Assert.True(_memory.TryWrite(DeleteParam, convert));

        Assert.True(Reg().TryWriteUInt64(DeleteParam + 0x18, 48));
        Assert.Equal(NoEvent, SaveDataExports.SaveDataConvert(Reg(rdi: DeleteParam)));
        Assert.Equal(0, Mount());
        Assert.Equal(unchecked((int)0x809F0003), SaveDataExports.SaveDataConvert(Reg(rdi: DeleteParam)));
        WriteAscii(MountPointStr, MountPoint);
        Assert.Equal(0, SaveDataExports.SaveDataUmount2(Reg(rsi: MountPointStr)));
        Assert.Equal(NoNeedConvert, SaveDataExports.SaveDataConvert(Reg(rdi: DeleteParam)));
        WriteAscii(DirNamePtr, renamed);
        Assert.True(Reg().TryWriteUInt64(DeleteParam + 0x10, DirNamePtr));
        Assert.True(Reg().TryWriteUInt64(DeleteParam + 0x18, 128));
        var collision = Path.Combine(Path.GetDirectoryName(SlotDir)!, renamed);
        File.WriteAllText(collision, "occupied");
        Assert.Equal(0, SaveDataExports.SaveDataConvert(Reg(rdi: DeleteParam)));
        Assert.Equal(0, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
        Assert.Equal(48ul, SaveDataStorage.ReadMetadata(SlotDir).Blocks);
        Assert.Equal("occupied", File.ReadAllText(collision));
        File.Delete(collision);
        Assert.Equal(0, SaveDataExports.SaveDataConvert(Reg(rdi: DeleteParam)));
        Assert.Equal(0, SaveDataExports.SaveDataGetEventResult(Reg(rsi: EventOut)));
        Assert.True(Reg().TryReadUInt32(EventOut, out var type));
        Assert.Equal(5u, type);
        var name = new byte[32];
        Assert.True(_memory.TryRead(EventOut + 0x20, name));
        Assert.Equal(renamed, Encoding.ASCII.GetString(name).TrimEnd('\0'));
        Assert.True(Reg().TryWriteUInt64(DeleteParam + 0x08, DirNamePtr));
        Assert.True(Reg().TryWriteUInt64(DeleteParam + 0x10, 0));
        Assert.Equal(NoNeedConvert, SaveDataExports.SaveDataConvert(Reg(rdi: DeleteParam)));
        Assert.True(Reg().TryWriteUInt64(DeleteParam + 0x18, 64));
        Assert.Equal(unchecked((int)0x809F0020), SaveDataExports.SaveDataConvert(Reg(rdi: DeleteParam)));
        Assert.Equal(ParameterError, SaveDataExports.SaveDataConvert(Reg(rdi: 0)));
    }

    [Fact]
    public void Cancel_ReleasesAPreparedResourceAndRejectsAnUnknownOne()
    {
        const int ResourceInvalid = unchecked((int)0x809F001C);
        var resource = SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x1000));
        Assert.True(resource > 0);

        Assert.Equal(0, SaveDataExports.SaveDataCancel(Reg(rdi: (ulong)resource)));
        Assert.Equal(0, SaveDataExports.SaveDataDeleteTransactionResource(Reg(rdi: (ulong)resource)));
        Assert.Equal(ResourceInvalid, SaveDataExports.SaveDataCancel(Reg(rdi: (ulong)resource)));
    }

    [Fact]
    public void Mount_CreatesSlotDirectory_AndReportsMounted()
    {
        Assert.Equal(0, Mount());
        Assert.True(Directory.Exists(SlotDir));

        Assert.Equal(0, SaveDataExports.SaveDataIsMounted(Reg(rsi: EventOut)));
        Assert.True(_ctx.TryReadUInt32(EventOut, out var mounted));
        Assert.Equal(1u, mounted);
    }

    [Fact]
    public void GetMountInfo_ReportsBlockCapacityAndRemainingBlocks()
    {
        Assert.Equal(0, Mount());
        WriteAscii(MountPointStr, MountPoint);
        File.WriteAllBytes(Path.Combine(SlotDir, "payload.bin"), new byte[65537]);

        Assert.Equal(
            0,
            SaveDataExports.SaveDataGetMountInfo(
                Reg(rdi: MountPointStr, rsi: MountInfo)));
        Assert.True(_ctx.TryReadUInt64(MountInfo, out var blocks));
        Assert.True(_ctx.TryReadUInt64(MountInfo + 0x08, out var freeBlocks));
        Assert.Equal(48UL, blocks);
        Assert.Equal(46UL, freeBlocks);
    }

    [Fact]
    public void GetMountInfo_WritesOnlyTheGuestStructure()
    {
        Assert.Equal(0, Mount());
        WriteAscii(MountPointStr, MountPoint);
        Span<byte> sentinel = stackalloc byte[0x10];
        sentinel.Fill(0xCD);
        Assert.True(_memory.TryWrite(MountInfo + 0x30, sentinel));

        Assert.Equal(
            0,
            SaveDataExports.SaveDataGetMountInfo(
                Reg(rdi: MountPointStr, rsi: MountInfo)));

        Span<byte> after = stackalloc byte[0x10];
        Assert.True(_memory.TryRead(MountInfo + 0x30, after));
        Assert.True(after.SequenceEqual(sentinel));
    }

    [Fact]
    public void DirNameSearch_ReportsBlockCapacityAndRemainingBlocks()
    {
        Directory.CreateDirectory(SlotDir);
        File.WriteAllBytes(Path.Combine(SlotDir, "payload.bin"), new byte[65537]);

        Span<byte> cond = stackalloc byte[0x40];
        cond.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(cond, UserId);
        Assert.True(_memory.TryWrite(SearchCond, cond));

        Span<byte> result = stackalloc byte[0x40];
        result.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(result[0x08..], SearchDirNames);
        BinaryPrimitives.WriteUInt32LittleEndian(result[0x10..], 1);
        BinaryPrimitives.WriteUInt64LittleEndian(result[0x20..], SearchInfos);
        Assert.True(_memory.TryWrite(SearchResult, result));

        Assert.Equal(
            0,
            SaveDataExports.SaveDataDirNameSearch(
                Reg(rdi: SearchCond, rsi: SearchResult)));
        Assert.True(_ctx.TryReadUInt64(SearchInfos, out var blocks));
        Assert.True(_ctx.TryReadUInt64(SearchInfos + 0x08, out var freeBlocks));
        Assert.Equal(48UL, blocks);
        Assert.Equal(46UL, freeBlocks);
    }

    [Fact]
    public void Umount_RemovesMountTracking()
    {
        Assert.Equal(0, Mount());
        WriteAscii(MountPointStr, MountPoint);
        Assert.Equal(0, SaveDataExports.SaveDataUmount2(Reg(rsi: MountPointStr)));

        Assert.Equal(0, SaveDataExports.SaveDataIsMounted(Reg(rsi: EventOut)));
        Assert.True(_ctx.TryReadUInt32(EventOut, out var mounted));
        Assert.Equal(0u, mounted);
    }

    [Fact]
    public void Mount_UsesDistinctSlotsForConcurrentDirectories()
    {
        Assert.Equal(0, Mount());
        Assert.Equal(
            0,
            Mount(
                dirName: "SAVE0001",
                mountParam: SecondMountParam,
                mountResult: SecondMountResult,
                dirNamePointer: SecondDirNamePtr));

        var first = new byte[16];
        var second = new byte[16];
        Assert.True(_memory.TryRead(MountResult, first));
        Assert.True(_memory.TryRead(SecondMountResult, second));
        Assert.Equal(MountPoint, Encoding.ASCII.GetString(first).TrimEnd('\0'));
        Assert.Equal("/savedata1", Encoding.ASCII.GetString(second).TrimEnd('\0'));
    }

    [Fact]
    public void Mount_CreateOfExistingSlotReturnsExistsEvenWhileMounted()
    {
        const int Exists = unchecked((int)0x809F0007);
        Assert.Equal(0, Mount(mountMode: MountModeCreate));
        try
        {
            Assert.Equal(Exists, Mount(mountMode: MountModeCreate, mountResult: SecondMountResult));
        }
        finally
        {
            Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(MountResult)));
        }
        Assert.Equal(Exists, Mount(mountMode: MountModeCreate));
    }

    [Fact]
    public void Mount_CaseVariantIsBusyAndOriginalMountRemainsWritable()
    {
        Assert.Equal(0, Mount());
        var second = Mount(mountMode: 1, dirName: DirName.ToLowerInvariant(), mountResult: SecondMountResult);
        try
        {
            Assert.Equal(MountBusy, second);
            WriteAscii(ParamStruct, "Original mount");
            Assert.Equal(0, SaveDataExports.SaveDataSetParam(Reg(rdi: MountResult, rdx: ParamStruct)));
            Assert.Equal("Original mount", SaveDataStorage.ReadMetadata(SlotDir).Title);
        }
        finally
        {
            if (second == 0) Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(SecondMountResult)));
            Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(MountResult)));
        }
    }

    private int TransferMount(string title, string dirName, ulong request = SecondMountParam,
        ulong result = SecondMountResult, ICpuMemory? memory = null)
    {
        var ctx = new CpuContext(memory ?? _memory, Generation.Gen5);
        WriteAscii(request + 0x20, title);
        WriteAscii(request + 0x40, dirName);
        Assert.True(ctx.TryWriteUInt32(request, UserId));
        Assert.True(ctx.TryWriteUInt64(request + 0x08, request + 0x20));
        Assert.True(ctx.TryWriteUInt64(request + 0x10, request + 0x40));
        ctx[CpuRegister.Rdi] = request;
        ctx[CpuRegister.Rsi] = result;
        return SaveDataExports.SaveDataTransferringMount(ctx);
    }

    private void CheckTransferMountAdmission()
    {
        Directory.CreateDirectory(Path.Combine(_root, BackupTitle, DirName));
        var distinctName = DirName.ToLowerInvariant();
        Directory.CreateDirectory(Path.Combine(_root, BackupTitle, distinctName));

        Assert.Equal(0, TransferMount(BackupTitle, distinctName));
        Assert.Equal(0, SaveDataExports.SaveDataGetMountInfo(Reg(SecondMountResult, MountInfo)));
        Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(SecondMountResult)));

        var duplicate = TransferMount(BackupTitle, DirName);
        if (duplicate == 0) Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(SecondMountResult)));
        Assert.Equal(MountBusy, duplicate);
    }

    [Fact]
    public void TransferringMount_ChecksLiveGuestNameAcrossTitles()
    {
        Assert.Equal(0, Mount());
        try
        {
            CheckTransferMountAdmission();
        }
        finally
        {
            Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(MountResult)));
        }

        Assert.Equal(0, TransferMount(BackupTitle, DirName));
        Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(SecondMountResult)));
    }

    [Fact]
    public async Task TransferringMount_ChecksReservedGuestNameAcrossTitles()
    {
        const string sourceTitle = "SOURCE";
        Directory.CreateDirectory(Path.Combine(_root, sourceTitle, DirName));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var memory = new PausedMemoryAccess(_memory, MountResult, entered, release);
        var first = Task.Factory.StartNew(() => TransferMount(sourceTitle, DirName, MountParam, MountResult, memory),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            // The mount point is reserved when the export writes its result, before publication.
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            CheckTransferMountAdmission();
        }
        finally
        {
            release.Set();
            Assert.Equal(0, await first);
            Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(MountResult)));
        }
    }

    [Fact]
    public void SetParam_ThenGetParam_RoundTripsThroughMetadata()
    {
        Assert.Equal(0, Mount());
        WriteAscii(MountPointStr, MountPoint);

        Span<byte> param = stackalloc byte[0x530];
        param.Clear();
        Encoding.ASCII.GetBytes("My Save").CopyTo(param);                 // +0x00 title
        Encoding.ASCII.GetBytes("Biome 2").CopyTo(param[0x80..]);         // +0x80 subtitle
        Encoding.ASCII.GetBytes("2h 30m").CopyTo(param[0x100..]);         // +0x100 detail
        BinaryPrimitives.WriteUInt32LittleEndian(param[0x500..], 7);      // +0x500 userParam
        Assert.True(_memory.TryWrite(ParamStruct, param));
        Assert.Equal(0, SaveDataExports.SaveDataSetParam(Reg(rdi: MountPointStr, rdx: ParamStruct)));

        Assert.True(File.Exists(SaveDataStorage.ParamPath(SlotDir)));
        var meta = SaveDataStorage.ReadMetadata(SlotDir);
        Assert.Equal("My Save", meta.Title);
        Assert.Equal("Biome 2", meta.SubTitle);
        Assert.Equal("2h 30m", meta.Detail);
        Assert.Equal(7u, meta.UserParam);

        // Read it back through the export into a fresh buffer.
        Span<byte> zero = stackalloc byte[0x530];
        zero.Clear();
        Assert.True(_memory.TryWrite(ParamStruct, zero));
        Assert.Equal(0, SaveDataExports.SaveDataGetParam(Reg(rdi: MountPointStr, rdx: ParamStruct)));
        var title = new byte[7];
        Assert.True(_memory.TryRead(ParamStruct, title));
        Assert.Equal("My Save", Encoding.ASCII.GetString(title));
    }

    [Fact]
    public void SetParam_WithoutMount_ReturnsBadMounted()
    {
        WriteAscii(MountPointStr, "/notmounted");
        Assert.True(_memory.TryWrite(ParamStruct, new byte[0x530]));
        Assert.Equal(
            unchecked((int)0x809F0013),
            SaveDataExports.SaveDataSetParam(Reg(rdi: MountPointStr, rdx: ParamStruct)));
    }

    // The delete parameter: user id, then the title id (null: this title) and the directory name.
    private int Delete(string dirName, string? titleId = null, bool delete5 = false, Generation generation = Generation.Gen5)
    {
        WriteAscii(DirNamePtr, dirName);
        if (titleId is not null)
        {
            WriteAscii(BackupTitleId, titleId);
        }

        Span<byte> del = stackalloc byte[0x18];
        del.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(del, UserId);
        BinaryPrimitives.WriteUInt64LittleEndian(del[0x08..], titleId is null ? 0 : BackupTitleId);
        BinaryPrimitives.WriteUInt64LittleEndian(del[0x10..], DirNamePtr);
        Assert.True(_memory.TryWrite(DeleteParam, del));
        var ctx = new CpuContext(_memory, generation);
        ctx[CpuRegister.Rdi] = DeleteParam;
        return delete5 ? SaveDataExports.SaveDataDelete5(ctx) : SaveDataExports.SaveDataDelete(ctx);
    }

    [Theory]
    [InlineData(false, DirName)]
    [InlineData(true, DirName)]
    [InlineData(false, "save0000")]
    [InlineData(true, "save0000")]
    public void Delete_PreservesMountedSlotUntilUnmount(bool delete5, string requestedName)
    {
        Assert.Equal(0, Mount());
        var payload = Path.Combine(SlotDir, "progress");
        File.WriteAllText(payload, "checkpoint");

        var result = Delete(requestedName, delete5: delete5);
        WriteAscii(MountPointStr, MountPoint);
        Assert.Equal(0, SaveDataExports.SaveDataGetMountInfo(Reg(rdi: MountPointStr, rsi: MountInfo)));
        Assert.Equal((MountBusy, true), (result, File.Exists(payload)));
        Assert.Equal("checkpoint", File.ReadAllText(payload));

        Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(rdi: MountPointStr)));
        Assert.Equal(0, Delete(DirName, delete5: delete5));
        Assert.False(Directory.Exists(SlotDir));
    }

    [Theory]
    [InlineData(Generation.Gen4, false)]
    [InlineData(Generation.Gen5, false)]
    [InlineData(Generation.Gen5, true)]
    public void Delete_ImportedFileAtSlotNameReturnsMissingSlotResult(Generation generation, bool delete5)
    {
        var legacyRoot = Path.Combine(_root, "old-profile");
        var legacyTitle = Directory.CreateDirectory(Path.Combine(legacyRoot, TitleId));
        File.WriteAllText(Path.Combine(legacyTitle.FullName, DirName), "ordinary host file");
        SaveDataStorage.MigrateLegacyLayout(_root, legacyRoot);
        Assert.True(File.Exists(SlotDir));
        Assert.Null(SaveDataExports.DescribeDialogSlot(UserId, TitleId, DirName));

        var result = Delete(DirName, delete5: delete5, generation: generation);

        Assert.Equal("ordinary host file", File.ReadAllText(SlotDir));
        Assert.Equal(NotFound, result);
    }

    [Fact]
    public void Delete_MissingSlot_ReturnsNotFound()
    {
        Assert.Equal(NotFound, Delete("NOSUCHSLOT"));
    }

    [Fact]
    public void Delete_RemovesTheSlotDirectory()
    {
        Assert.Equal(0, Mount());
        WriteAscii(MountPointStr, MountPoint);
        Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(rdi: MountPointStr)));
        Assert.True(Directory.Exists(SlotDir));

        Assert.Equal(0, Delete(DirName));
        Assert.False(Directory.Exists(SlotDir));
        Assert.Equal(NotFound, Delete(DirName, delete5: true));
        Assert.Equal(NotFound, Delete(DirName, generation: Generation.Gen4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Delete_MemorySlotIsBusyUntilItsOwnerCloses(bool resetApplication)
    {
        const string slot = "sce_sdmemory";
        var path = Path.Combine(_root, TitleId, slot, "memory.dat");
        Assert.True(_ctx.TryWriteUInt32(SetupParam + 4, UserId));
        Assert.True(_ctx.TryWriteUInt64(SetupParam + 8, 4096));
        Assert.Equal(0, SaveDataExports.SaveDataSetupSaveDataMemory2(Reg(rdi: SetupParam)));

        var result = Delete(slot);
        Assert.Equal((MountBusy, true), (result, File.Exists(path)));
        Assert.Equal(4096, new FileInfo(path).Length);

        if (resetApplication) SaveDataExports.ConfigureApplicationInfo(TitleId);
        Assert.Equal(0, Mount());
        try
        {
            if (!resetApplication) Assert.Equal(0, SaveDataExports.SaveDataTerminate(Reg()));
            Assert.Equal(MountBusy, Delete(DirName));
            Assert.Equal(0, Delete(slot));
            Assert.False(File.Exists(path));
        }
        finally
        {
            Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(MountResult)));
        }
    }

    [Fact]
    public void Delete_HostSpellingOfMountedSlotPreservesPayload()
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.Equal(0, Mount(dirName: "SLOT."));
        try
        {
            var path = Directory.GetDirectories(Path.Combine(_root, TitleId)).Single();
            var name = Path.GetFileName(path);
            Assert.Equal("SLOT", name);
            var payload = Path.Combine(path, "progress");
            File.WriteAllText(payload, "checkpoint");

            var slot = Assert.IsType<SaveDataDialogSlot>(SaveDataExports.DescribeDialogSlot(UserId, TitleId, name));
            Assert.True(SaveDataExports.IsDialogSlotMounted(slot));
            Assert.Equal(MountBusy, Delete(name));
            Assert.Equal(MountBusy, Delete(name.ToLowerInvariant(), delete5: true));
            Assert.False(SaveDataExports.TryDeleteDialogSlot(slot));
            Assert.Equal("checkpoint", File.ReadAllText(payload));
            Assert.Equal(0, SaveDataExports.SaveDataGetMountInfo(Reg(MountResult, MountInfo)));
        }
        finally
        {
            Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(MountResult)));
        }
        Assert.Equal(0, Delete("SLOT"));
    }

    [Fact]
    public async Task GetMountInfo_CompletesDuringUnrelatedMemoryWrite()
    {
        const ulong request = Base + 0x1500;
        const ulong descriptor = Base + 0x1600;
        const ulong payload = Base + 0x1700;
        Assert.Equal(0, Mount());
        Assert.True(_ctx.TryWriteUInt32(SetupParam + 4, UserId));
        Assert.True(_ctx.TryWriteUInt64(SetupParam + 8, 4096));
        Assert.Equal(0, SaveDataExports.SaveDataSetupSaveDataMemory2(Reg(SetupParam)));
        Assert.True(_ctx.TryWriteUInt32(request, UserId));
        Assert.True(_ctx.TryWriteUInt64(request + 8, descriptor));
        Assert.True(_ctx.TryWriteUInt64(descriptor, payload));
        Assert.True(_ctx.TryWriteUInt64(descriptor + 8, 8));

        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transfer = new CpuContext(new PausedMemoryAccess(_memory, payload, entered, release), Generation.Gen5);
        transfer[CpuRegister.Rdi] = request;
        var writer = Task.Factory.StartNew(() => SaveDataExports.SaveDataSetSaveDataMemory2(transfer),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<int>? query = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            query = Task.Factory.StartNew(() => SaveDataExports.SaveDataGetMountInfo(Reg(MountResult, MountInfo)),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.Equal(0, await query.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            release.Set();
            if (query != null) await query;
            Assert.Equal(0, await writer);
            Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(MountResult)));
        }
    }

    private sealed class PausedMemoryAccess(ICpuMemory memory, ulong pausedAddress, TaskCompletionSource entered,
        ManualResetEventSlim release) : ICpuMemory
    {
        private bool WaitForRelease(ulong address)
        {
            if (address != pausedAddress) return true;
            entered.TrySetResult();
            return release.Wait(TimeSpan.FromSeconds(30));
        }

        public bool TryRead(ulong address, Span<byte> data) => WaitForRelease(address) && memory.TryRead(address, data);

        public bool TryWrite(ulong address, ReadOnlySpan<byte> data) => WaitForRelease(address) && memory.TryWrite(address, data);
    }

    [Fact]
    public void Delete_OfANamedTitleRemovesThatTitlesSave()
    {
        var other = Path.Combine(_root, BackupTitle, DirName);
        Directory.CreateDirectory(other);
        Assert.Equal(0, Mount());

        Assert.Equal(0, Delete(DirName, BackupTitle));
        Assert.False(Directory.Exists(other));
        Assert.True(Directory.Exists(SlotDir));
    }

    // A name that is not one folder never reaches outside the title's save root.
    [Theory]
    [InlineData("..", null)]
    [InlineData(".", null)]
    [InlineData("A/B", null)]
    [InlineData(DirName, "..")]
    public void Delete_RefusesANameThatIsNotOneFolder(string dirName, string? titleId)
    {
        Assert.Equal(0, Mount());

        Assert.Equal(ParameterError, Delete(dirName, titleId));
        Assert.True(Directory.Exists(SlotDir));
    }

    [Fact]
    public void CreateTransactionResource_ReturnsResourceAndDoesNotWriteStaleRegisters()
    {
        const uint sentinel = 0xA5A5A5A5;
        Assert.True(_ctx.TryWriteUInt32(TransactionOut, sentinel));
        Assert.True(_ctx.TryWriteUInt32(StaleR8, sentinel));
        Assert.True(_ctx.TryWriteUInt32(StaleR9, sentinel));

        var ctx = Reg(rdi: 0x02000000, rdx: TransactionOut, rcx: StaleR8);
        ctx[CpuRegister.R8] = StaleR8;
        ctx[CpuRegister.R9] = StaleR9;

        var resource = SaveDataExports.SaveDataCreateTransactionResource(ctx);
        Assert.True(resource > 0);
        Assert.True(_ctx.TryReadUInt32(TransactionOut, out var rcxValue));
        Assert.True(_ctx.TryReadUInt32(StaleR8, out var r8Value));
        Assert.True(_ctx.TryReadUInt32(StaleR9, out var r9Value));
        Assert.Equal(sentinel, rcxValue);
        Assert.Equal(sentinel, r8Value);
        Assert.Equal(sentinel, r9Value);
    }

    [Fact]
    public void CreateTransactionResource_ReturnsDistinctResources()
    {
        var first = SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x1000));
        var second = SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x2000));

        Assert.True(first > 0);
        Assert.True(second > 0);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Prepare_ReadsResourceFromParameterStructure()
    {
        Assert.Equal(0, Mount());
        WriteAscii(MountPointStr, MountPoint);
        var resource = SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x2000));
        Assert.True(resource > 0);

        Span<byte> param = stackalloc byte[0x28];
        param.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(param, resource);
        BinaryPrimitives.WriteUInt32LittleEndian(param[0x04..], 2);
        Assert.True(_memory.TryWrite(PrepareParam, param));
        int TryPrepare() => SaveDataExports.SaveDataPrepare(Reg(rdi: MountPointStr, rsi: PrepareParam, rdx: 4));
        if (OperatingSystem.IsWindows())
        {
            using (File.Create(Path.Combine(SlotDir, "busy"))) Assert.NotEqual(0, TryPrepare());
            Assert.Equal([SlotDir], Directory.GetDirectories(Path.Combine(_root, TitleId)));
        }
        var other = Directory.CreateDirectory(Path.Combine(_root, TitleId, $"sce_update_{resource}"));
        File.WriteAllText(Path.Combine(other.FullName, "data"), "other");

        Assert.Equal(0, TryPrepare());
        Assert.Equal("other", File.ReadAllText(Path.Combine(other.FullName, "data")));
    }

    [Fact]
    public void Commit_ReleasesOnlyTheNamedPreparedResource()
    {
        Assert.Equal(0, Mount());
        WriteAscii(MountPointStr, MountPoint);
        var first = SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x1000));
        var second = SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x1000));

        Prepare(first);
        Prepare(second);

        Span<byte> commit = stackalloc byte[0x28];
        commit.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(commit, first);
        BinaryPrimitives.WriteUInt32LittleEndian(commit[0x04..], 0);
        Assert.True(_memory.TryWrite(CommitParam, commit));

        Assert.Equal(0, SaveDataExports.SaveDataCommit(Reg(rdi: CommitParam)));
        Assert.Equal(0, SaveDataExports.SaveDataDeleteTransactionResource(Reg(rdi: unchecked((uint)first))));
        Assert.Equal(
            ResourceBusy,
            SaveDataExports.SaveDataDeleteTransactionResource(Reg(rdi: unchecked((uint)second))));
    }

    [Fact]
    public void CancelLeavesAnEarlierMountAtTheSamePointAlone()
    {
        Assert.Equal(0, Mount());
        WriteAscii(MountPointStr, MountPoint);
        var resource = SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x1000));
        Prepare(resource, 2);
        var file = Path.Combine(SlotDir, "a");
        File.WriteAllText(file, "new");
        Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(MountPointStr)));
        Assert.Equal(0, Mount(dirName: "SAVE0001"));
        Assert.Equal(0, SaveDataExports.SaveDataUmount2(Reg(rdi: 2, rsi: MountPointStr)));
        Assert.Equal(0, Mount(mountMode: 1));
        Assert.Equal(MountBusy, SaveDataExports.SaveDataCancel(Reg((ulong)resource)));
        Assert.True(File.Exists(file));
        Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(MountPointStr)));
        Assert.Equal(0, SaveDataExports.SaveDataCancel(Reg((ulong)resource)));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void FailedCancelKeepsThePreparedUpdateForRetry()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(0, Mount());
        WriteAscii(MountPointStr, MountPoint);
        var resource = SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x1000));
        Prepare(resource, 2);
        var path = Path.Combine(SlotDir, "new");
        using (File.Create(path))
            Assert.NotEqual(0, SaveDataExports.SaveDataUmount2(Reg(rdi: 2, rsi: MountPointStr)));
        Assert.Equal(0, SaveDataExports.SaveDataUmount2(Reg(rdi: 2, rsi: MountPointStr)));
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(0u, 2u, false, "")]
    [InlineData(0u, 1u, false, "new,more")]
    [InlineData(2u, null, true, "old")]
    [InlineData(2u, 1u, true, "new,more")]
    public void AnUpdateStaysOnlyWhenItIsCommitted(uint prepareMode, uint? umountMode, bool hadFiles, string expected)
    {
        Assert.Equal(0, Mount());
        WriteAscii(MountPointStr, MountPoint);
        if (hadFiles) File.WriteAllText(Path.Combine(SlotDir, "a"), "old");
        Directory.SetLastWriteTimeUtc(SlotDir, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var time = Directory.GetLastWriteTimeUtc(SlotDir);
        var resource = SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x1000));
        Prepare(resource, prepareMode);
        File.WriteAllText(Path.Combine(SlotDir, "a"), "new");
        File.WriteAllText(Path.Combine(SlotDir, "b"), "more");

        Assert.Equal(0, umountMode is { } mode
            ? SaveDataExports.SaveDataUmount2(Reg(rdi: mode, rsi: MountPointStr))
            : SaveDataExports.SaveDataCancel(Reg(rdi: (ulong)resource)));

        Assert.Equal(expected, string.Join(',', Directory.GetFiles(SlotDir).Order().Select(File.ReadAllText)));
        Assert.Equal(umountMode != 1, time == Directory.GetLastWriteTimeUtc(SlotDir));
        Assert.Equal([SlotDir], Directory.GetDirectories(Path.Combine(_root, TitleId)));
        Assert.Equal(0, SaveDataExports.SaveDataDeleteTransactionResource(Reg(rdi: unchecked((uint)resource))));
    }

    // What the guest wrote, in the live save and in the copies beside it, as path and text.
    private string[] SaveFiles() => Directory.EnumerateFiles(Path.Combine(_root, TitleId), "*", SearchOption.AllDirectories)
        .Where(static file => Path.GetFileName(file) != "param.json")
        .Select(file => $"{(file.StartsWith(SlotDir) ? "slot" : "copy")}/{Path.GetFileName(file)}={File.ReadAllText(file)}").Order().ToArray();

    private int PrepareUpdate()
    {
        Assert.Equal(0, Mount());
        WriteAscii(MountPointStr, MountPoint);
        foreach (var name in new[] { "a", "b", "c" }) File.WriteAllText(Path.Combine(SlotDir, name), "old");
        var resource = SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x1000));
        Prepare(resource, 2);
        File.WriteAllText(Path.Combine(SlotDir, "a"), "new");
        return resource;
    }

    private string Copy => Directory.GetDirectories(Path.Combine(_root, TitleId), "sce_update_*").Single();

    [Theory]
    [InlineData("the copy is gone")]
    [InlineData("a file of the save is open")]
    [InlineData("a file of the copy is open")]
    public void ACancelThatFailsLeavesTheSaveAsItIs(string why)
    {
        var gone = why == "the copy is gone";
        if (!gone && !OperatingSystem.IsWindows()) return;
        var resource = PrepareUpdate();
        if (gone) Directory.Delete(Copy, recursive: true);
        var files = SaveFiles();
        using (gone ? null : File.Open(Path.Combine(why.Contains("copy") ? Copy : SlotDir, "b"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.NotEqual(0, SaveDataExports.SaveDataCancel(Reg((ulong)resource)));

        Assert.Equal(files, SaveFiles());
        if (gone) return;
        Assert.Equal(0, SaveDataExports.SaveDataCancel(Reg((ulong)resource)));
        Assert.Equal(["slot/a=old", "slot/b=old", "slot/c=old"], SaveFiles());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void WhatIsReadOnlyHoldsNoUpdateUp(bool commit, bool folder)
    {
        PrepareUpdate();
        // The host moves a read-only folder with the one around it, but does not delete it.
        File.SetAttributes(Path.Combine(commit ? Copy : SlotDir, folder ? "sce_sys" : "b"), FileAttributes.ReadOnly);
        var result = SaveDataExports.SaveDataUmount2(Reg(rdi: commit ? 1u : 2u, rsi: MountPointStr));
        foreach (var kept in Directory.GetDirectories(_root, "sce_sys", SearchOption.AllDirectories)) File.SetAttributes(kept, FileAttributes.Normal);

        Assert.Equal(0, result);
        Assert.Equal([$"slot/a={(commit ? "new" : "old")}", "slot/b=old", "slot/c=old"], SaveFiles());
        if (!folder) Assert.Equal([SlotDir], Directory.GetDirectories(Path.Combine(_root, TitleId)));
    }

    [Fact]
    public void AResetInsideAnUpdateDeletesNothing()
    {
        PrepareUpdate();
        var files = SaveFiles();
        SaveDataExports.ConfigureApplicationInfo(TitleId);
        Assert.Equal(files, SaveFiles());
    }

    [Theory]
    [InlineData("one resource, cancelled", "old")]
    [InlineData("both cancelled by the unmount", "old")]
    [InlineData("the first cancelled, then the second", "old")]
    [InlineData("the second committed, then the first cancelled", "newer")]
    public void OfTwoPreparesOnOneMountNoneBringsBackOrTakesAwayTooMuch(string how, string expected)
    {
        var first = PrepareUpdate();
        var second = how.StartsWith("one") ? first : SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x1000));
        Prepare(second, 2);
        File.WriteAllText(Path.Combine(SlotDir, "a"), "newer");

        if (how.StartsWith("the second"))
        {
            Assert.True(_memory.TryWrite(CommitParam, BitConverter.GetBytes((ulong)second)));
            Assert.Equal(0, SaveDataExports.SaveDataCommit(Reg(rdi: CommitParam)));
        }
        if (how.StartsWith("the")) Assert.Equal(0, SaveDataExports.SaveDataCancel(Reg((ulong)first)));
        if (how.StartsWith("the first")) Assert.Equal(0, SaveDataExports.SaveDataCancel(Reg((ulong)second)));
        else if (!how.StartsWith("the")) Assert.Equal(0, SaveDataExports.SaveDataUmount2(Reg(rdi: 2, rsi: MountPointStr)));

        Assert.Equal([$"slot/a={expected}", "slot/b=old", "slot/c=old"], SaveFiles());
        Assert.Equal(0, SaveDataExports.SaveDataDeleteTransactionResource(Reg(rdi: unchecked((uint)second))));
    }

    // The title is told of the space and the number of its saves, not of the copy that a cancel would bring back, also when that stays behind.
    [Fact]
    public void TheCopyOfAnUpdateCountsForNothing()
    {
        (ulong Size, ulong Count) Told()
        {
            ulong Read(Func<CpuContext, int> export)
            {
                Assert.True(_memory.TryWrite(EventOut, new byte[8]));
                Assert.Equal(0, export(Reg(rsi: EventOut)));
                var value = new byte[8];
                Assert.True(_memory.TryRead(EventOut, value));
                return BinaryPrimitives.ReadUInt64LittleEndian(value);
            }

            return (Read(SaveDataExports.SaveDataGetAllSize), Read(SaveDataExports.SaveDataGetSaveDataCount));
        }

        Assert.Equal(0, Mount());
        WriteAscii(MountPointStr, MountPoint);
        File.WriteAllBytes(Path.Combine(SlotDir, "a"), new byte[1 << 20]);
        var told = Told();
        Assert.InRange(told.Size, 1024UL, 1100UL);
        Assert.Equal(1UL, told.Count);
        Prepare(SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x1000)), 2);
        Assert.True(File.Exists(Path.Combine(Copy, "a")));
        Assert.Equal(told, Told());
        SaveDataExports.ConfigureApplicationInfo(TitleId);
        Assert.Equal(told, Told());
        File.WriteAllBytes(Path.Combine(_root, TitleId, "loose"), new byte[2048]);
        Directory.CreateDirectory(Path.Combine(_root, TitleId, "SCE_SLOT"));
        Assert.Equal((told.Size + 2, told.Count + 1), Told());
    }

    // An update that was left open brings nothing back over a save that came after it.
    [Theory]
    [InlineData("deleted", "")]
    [InlineData("deleted and made again", "slot/a=later")]
    [InlineData("moved by a conversion", "copy/a=new,copy/b=old,copy/c=old")]
    [InlineData("saved again", "slot/a=later,slot/b=old,slot/c=old")]
    [InlineData("saved again and committed", "slot/a=later,slot/b=old,slot/c=old")]
    [InlineData("saved in another update, which is cancelled too", "slot/a=old,slot/b=old,slot/c=old")]
    [InlineData("prepared at the mount point that is gone", "slot/a=old,slot/b=old,slot/c=old")]
    public void AnUpdateLeftOpenTakesNoLaterSaveAway(string then, string expected)
    {
        var resource = PrepareUpdate();
        Assert.Equal(0, SaveDataExports.SaveDataUmount(Reg(MountPointStr)));
        if (then.StartsWith("prepared")) Prepare(resource, 2);
        if (then.StartsWith("deleted")) Assert.Equal(0, Delete(DirName));
        if (then.StartsWith("moved")) Assert.Equal(0, ConvertSlot(DirName, "SAVE0001"));
        if (then.Contains("again") || then.Contains("another"))
        {
            Assert.Equal(0, Mount(then.StartsWith("deleted") ? MountModeCreate : 0));
            var other = SaveDataExports.SaveDataCreateTransactionResource(Reg(rdi: 0x1000));
            if (then.Contains("another")) Prepare(other, 2);
            File.WriteAllText(Path.Combine(SlotDir, "a"), "later");
            Assert.Equal(0, SaveDataExports.SaveDataUmount2(Reg(rdi: then.Contains("committed") ? 1u : 0u, rsi: MountPointStr)));
            Assert.Equal(0, SaveDataExports.SaveDataCancel(Reg((ulong)other)));
        }

        Assert.Equal(0, SaveDataExports.SaveDataCancel(Reg((ulong)resource)));

        Assert.Equal(expected, string.Join(',', SaveFiles()));
        Assert.Equal(0, SaveDataExports.SaveDataDeleteTransactionResource(Reg(rdi: unchecked((uint)resource))));
    }

    private void Prepare(int resource, uint mode = 0)
    {
        Span<byte> param = stackalloc byte[0x28];
        param.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(param, resource);
        BinaryPrimitives.WriteUInt32LittleEndian(param[0x04..], mode);
        Assert.True(_memory.TryWrite(PrepareParam, param));
        Assert.Equal(
            0,
            SaveDataExports.SaveDataPrepare(Reg(rdi: MountPointStr, rsi: PrepareParam)));
    }

    private void WriteBackupParam(ulong titleIdAddress, ulong dirNameAddress)
    {
        Span<byte> backup = stackalloc byte[0x40];
        backup.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(backup, UserId);
        BinaryPrimitives.WriteUInt64LittleEndian(backup[0x08..], titleIdAddress);
        BinaryPrimitives.WriteUInt64LittleEndian(backup[0x10..], dirNameAddress);
        Assert.True(_memory.TryWrite(BackupParam, backup));
    }
}
