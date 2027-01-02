// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace SharpEmu.Libs.SaveData;

public static partial class SaveDataExports
{
    private const int OrbisSaveDataErrorParameter = unchecked((int)0x809F0000);
    private const int OrbisSaveDataErrorExists = unchecked((int)0x809F0007);
    private const int OrbisSaveDataErrorNotFound = unchecked((int)0x809F0008);
    private const int OrbisSaveDataErrorInternal = unchecked((int)0x809F000B);
    private const int OrbisSaveDataErrorMountBusy = unchecked((int)0x809F0003);
    private const int OrbisSaveDataErrorMountFull = unchecked((int)0x809F000C);
    private const int OrbisSaveDataErrorMemoryNotReady = unchecked((int)0x809F0012);
    private const int OrbisSaveDataErrorResourceFull = unchecked((int)0x809F001A);
    private const int OrbisSaveDataErrorResourceBusy = unchecked((int)0x809F001B);
    private const int OrbisSaveDataErrorResourceInvalid = unchecked((int)0x809F001C);
    private const int OrbisSaveDataErrorNoNeedConvert = unchecked((int)0x809F001E);
    private const int SaveDataTitleIdSize = 10;
    private const int SaveDataDirNameSize = 32;
    private const int SaveDataParamSize = 0x530;
    private const int SaveDataSearchInfoSize = 0x30;
    private const ulong ResultHitNumOffset = 0x00;
    private const ulong ResultDirNamesOffset = 0x08;
    private const ulong ResultDirNamesNumOffset = 0x10;
    private const ulong ResultSetNumOffset = 0x14;
    private const ulong ResultParamsOffset = 0x18;
    private const ulong ResultInfosOffset = 0x20;
    private const uint SortKeyFreeBlocks = 5;
    private const uint SortOrderDescent = 1;
    private const uint MountModeReadOnly = 1u << 0;
    private const uint MountModeCreate = 1u << 2;
    private const uint MountModeCreate2 = 1u << 5;
    private const int MountResultSize = 0x40;
    private const int SaveDataMountMaxCount = 16;
    private const int TransactionResourceMaxCount = 16;
    // Emulator guard against corrupt or misread sizes, not a platform limit.
    private const ulong SaveDataMemoryMaxSize = 64UL * 1024 * 1024;
    private static readonly object _stateGate = new();
    // In the order of their prepares.
    private static readonly OrderedDictionary<int, PreparedUpdate> _preparedTransactionResources = [];
    private const uint PrepareModeEnableCancel = 1u << 1;
    private const uint UmountModeCommit = 1u << 0;
    private const uint UmountModeCancel = 1u << 1;
    private static readonly HashSet<int> _transactionResources = [];
    private static int _nextTransactionResource = 1;
    private static string? _titleId;
    private static int _legacySaveMigrationChecked;

    public static void ConfigureApplicationInfo(string? titleId)
    {
        lock (_stateGate)
        {
            _titleId = string.IsNullOrWhiteSpace(titleId) ? null : SanitizePathSegment(titleId.Trim());
            _preparedTransactionResources.Clear();
            _transactionResources.Clear();
            _nextTransactionResource = 1;
        }

        lock (_mountGate)
        {
            WaitForSlotOperationsLocked();
            _mounts.Clear();
            _memorySlots.Clear();
        }

        lock (_eventGate)
        {
            _events.Clear();
        }
    }

    // Additional error codes and the async-event model (see sceSaveDataGetEventResult).
    private const int OrbisSaveDataErrorNoEvent = unchecked((int)0x809F0008); // NOT_FOUND: no pending event
    private const int OrbisSaveDataErrorBadMounted = unchecked((int)0x809F0013);
    // SceSaveDataEventType
    private const uint EventTypeUmountBackupEnd = 1;
    private const uint EventTypeBackupEnd = 2;
    private const uint EventTypeSaveDataMemorySyncEnd = 3;
    private const int SaveDataTitleIdStructSize = 0x10;
    private const int SaveDataEventSize = 0x68;
    private const int MountInfoSize = 0x30;
    private const uint SaveDataBlockSize = 65536;
    private const ulong SaveDataBlocksMax = 16384;
    private const ulong SaveDataBlocksMin = 48;

    private static readonly object _eventGate = new();
    private static readonly Queue<SaveDataEvent> _events = new();
    private static readonly object _mountGate = new();
    // Save roots can be case-insensitive on any host. On a case-sensitive root this can return
    // BUSY for distinct slots whose full paths differ only by case.
    private static readonly StringComparer SlotPathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> _memorySlots = new(SlotPathComparer);
    // A slot undergoing host I/O may also have a reserved, unpublished mount point.
    private static readonly Dictionary<string, (string? MountPoint, string? DirName)> _slotOperations = new(SlotPathComparer);
    // mountPoint -> live mount, for umount/IsMounted/GetMountInfo.
    private static readonly Dictionary<string, MountEntry> _mounts = new(StringComparer.Ordinal);

    private readonly record struct SaveDataEvent(
        uint Type,
        int ErrorCode,
        int UserId,
        string TitleId,
        string DirName);
    private sealed record MountEntry(string SlotDir, string DirName, int UserId, ulong Blocks, bool ReadOnly);
    private sealed class PreparedUpdate(MountEntry? mount, string? before)
    {
        public readonly MountEntry? Mount = mount;
        // A copy of the slot from before the update, null when there is none.
        public string? Before = before;
    }

    private static void EnqueueEvent(
        uint type,
        int userId,
        string titleId,
        string dirName,
        int errorCode = 0)
    {
        lock (_eventGate)
        {
            _events.Enqueue(new SaveDataEvent(type, errorCode, userId, titleId, dirName));
        }
        TraceSaveData($"event.enqueue type={type} user={userId} title='{titleId}' dir='{dirName}' err=0x{errorCode:X}");
    }

    [SysAbiExport(
        Nid = "z1JA8-iJt3k",
        ExportName = "sceSaveDataBackup",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataBackup(CpuContext ctx)
    {
        var backupAddress = ctx[CpuRegister.Rdi];
        if (backupAddress == 0)
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        if (!TryReadInt32(ctx, backupAddress, out var userId) ||
            !ctx.TryReadUInt64(backupAddress + 0x08, out var titleIdAddress) ||
            !ctx.TryReadUInt64(backupAddress + 0x10, out var dirNameAddress))
        {
            return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        if (userId < 0 || dirNameAddress == 0)
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        if (!TryReadFixedAscii(ctx, dirNameAddress, SaveDataDirNameSize, out var dirName))
        {
            return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        if (!IsPathComponent(dirName))
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        string titleId;
        if (titleIdAddress == 0)
        {
            titleId = ResolveConfiguredTitleId();
        }
        else if (!TryReadFixedAscii(ctx, titleIdAddress, SaveDataTitleIdSize, out titleId))
        {
            return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }
        else if (!IsPathComponent(titleId))
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        return SetReturn(ctx, BackUpSlot(userId, titleId, dirName));
    }

    [SysAbiExport(
        Nid = "j8xKtiFj0SY",
        ExportName = "sceSaveDataGetEventResult",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataGetEventResult(CpuContext ctx)
    {
        // rdi: SceSaveDataEventParam* (filter, ignored). rsi: SceSaveDataEvent* out.
        var eventAddress = ctx[CpuRegister.Rsi];
        if (eventAddress == 0)
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        SaveDataEvent pending;
        lock (_eventGate)
        {
            if (_events.Count == 0)
            {
                // No queued completion. Games poll this from a worker; report the
                // defined "no event" status so the loop keeps polling instead of
                // acting on an uninitialized event struct.
                return SetReturn(ctx, OrbisSaveDataErrorNoEvent);
            }

            pending = _events.Dequeue();
        }

        Span<byte> ev = stackalloc byte[SaveDataEventSize];
        ev.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(ev[0x00..], pending.Type);
        BinaryPrimitives.WriteInt32LittleEndian(ev[0x04..], pending.ErrorCode);
        BinaryPrimitives.WriteInt32LittleEndian(ev[0x08..], pending.UserId);
        WriteFixedAscii(
            ev.Slice(0x10, SaveDataTitleIdStructSize),
            pending.TitleId,
            SaveDataTitleIdSize);
        WriteFixedAscii(
            ev.Slice(0x20, SaveDataDirNameSize),
            pending.DirName,
            SaveDataDirNameSize);
        if (!ctx.Memory.TryWrite(eventAddress, ev))
        {
            return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "hsKd5c21sQc",
        ExportName = "sceSaveDataRegisterEventCallback",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataRegisterEventCallback(CpuContext ctx) => SetReturn(ctx, 0);

    [SysAbiExport(
        Nid = "v-AK1AxQhS0",
        ExportName = "sceSaveDataUnregisterEventCallback",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataUnregisterEventCallback(CpuContext ctx) => SetReturn(ctx, 0);

    // ---- lifecycle ----
    [SysAbiExport(Nid = "ZkZhskCPXFw", ExportName = "sceSaveDataInitialize", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataInitialize(CpuContext ctx) => SaveDataInitializeCommon(ctx);

    [SysAbiExport(Nid = "l1NmDeDpNGU", ExportName = "sceSaveDataInitialize2", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataInitialize2(CpuContext ctx) => SaveDataInitializeCommon(ctx);

    private static int SaveDataInitializeCommon(CpuContext ctx)
    {
        try
        {
            Directory.CreateDirectory(ResolveSaveDataRoot());
            return SetReturn(ctx, 0);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (exception is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)exception);
            }

            return SetReturn(ctx, OrbisSaveDataErrorInternal);
        }
    }

    [SysAbiExport(Nid = "yKDy8S5yLA0", ExportName = "sceSaveDataTerminate", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataTerminate(CpuContext ctx)
    {
        lock (_mountGate)
        {
            WaitForSlotOperationsLocked();
            _memorySlots.Clear();
            return SetReturn(ctx, 0);
        }
    }

    // ---- mount variants (all share the SceSaveDataMount layout) ----
    [SysAbiExport(Nid = "32HQAQdwM2o", ExportName = "sceSaveDataMount", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataMount(CpuContext ctx) => SaveDataMount3(ctx);

    [SysAbiExport(Nid = "0z45PIH+SNI", ExportName = "sceSaveDataMount2", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataMount2(CpuContext ctx) => SaveDataMount3(ctx);

    [SysAbiExport(Nid = "xz0YMi6BfNk", ExportName = "sceSaveDataMount5", Target = Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataMount5(CpuContext ctx) => SaveDataMount3(ctx);

    [SysAbiExport(Nid = "BMR4F-Uek3E", ExportName = "sceSaveDataUmount", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataUmount(CpuContext ctx) =>
        UmountSaveData(ctx, ctx[CpuRegister.Rdi], 0);

    [SysAbiExport(Nid = "ieP6jP138Qo", ExportName = "sceSaveDataIsMounted", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataIsMounted(CpuContext ctx)
    {
        var outAddress = ctx[CpuRegister.Rsi];
        int mountCount;
        lock (_mountGate)
        {
            mountCount = _mounts.Count;
        }

        if (outAddress != 0)
        {
            TryWriteUInt32(ctx, outAddress, mountCount > 0 ? 1u : 0u);
        }

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(Nid = "65VH0Qaaz6s", ExportName = "sceSaveDataGetMountInfo", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataGetMountInfo(CpuContext ctx)
    {
        var mountPointAddress = ctx[CpuRegister.Rdi];
        var infoAddress = ctx[CpuRegister.Rsi];
        if (mountPointAddress == 0 || infoAddress == 0 ||
            !TryReadFixedAscii(ctx, mountPointAddress, 16, out var mountPoint))
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        MountEntry? entry;
        lock (_mountGate)
        {
            _mounts.TryGetValue(mountPoint, out entry);
        }

        if (entry is null)
        {
            return SetReturn(ctx, OrbisSaveDataErrorBadMounted);
        }

        var usedBlocks = GetUsedBlocks(SafeDirectorySize(entry.SlotDir));
        var freeBlocks = GetFreeBlocks(entry.Blocks, usedBlocks);
        Span<byte> info = stackalloc byte[MountInfoSize];
        info.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(info[0x00..], entry.Blocks);
        BinaryPrimitives.WriteUInt64LittleEndian(info[0x08..], freeBlocks);
        TraceSaveData(
            $"get_mount_info mount='{mountPoint}' blocks={entry.Blocks} " +
            $"used_blocks={usedBlocks} free_blocks={freeBlocks}");
        return ctx.Memory.TryWrite(infoAddress, info)
            ? SetReturn(ctx, 0)
            : SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
    }

    // ---- delete ----
    [SysAbiExport(Nid = "S1GkePI17zQ", ExportName = "sceSaveDataDelete", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataDelete(CpuContext ctx) => SaveDataDeleteCommon(ctx);

    [SysAbiExport(Nid = "SQWusLoK8Pw", ExportName = "sceSaveDataDelete5", Target = Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataDelete5(CpuContext ctx) => SaveDataDeleteCommon(ctx);

    // The delete and backup requests share the same layout. The user ID is at +0x00, the title ID pointer at +0x08
    // (null selects the current title), and the directory name pointer at +0x10. Each name must be a single path
    // segment so deletion stays inside the title's save root.
    private static bool TryReadSlotRequest(CpuContext ctx, ulong address, out int userId, out string titleId, out string dirName)
    {
        userId = 0;
        dirName = string.Empty;
        titleId = ResolveConfiguredTitleId();
        return address != 0 &&
            TryReadInt32(ctx, address, out userId) &&
            ctx.TryReadUInt64(address + 0x08, out var titleIdAddress) &&
            ctx.TryReadUInt64(address + 0x10, out var dirNameAddress) &&
            dirNameAddress != 0 &&
            TryReadFixedAscii(ctx, dirNameAddress, SaveDataDirNameSize, out dirName) &&
            IsPathComponent(dirName) &&
            (titleIdAddress == 0 ||
             TryReadFixedAscii(ctx, titleIdAddress, SaveDataTitleIdSize, out titleId) && IsPathComponent(titleId));
    }

    private static int SaveDataDeleteCommon(CpuContext ctx)
    {
        if (!TryReadSlotRequest(ctx, ctx[CpuRegister.Rdi], out var userId, out var titleId, out var dirName))
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        try
        {
            var slotDir = SaveDataStorage.SlotDir(ResolveTitleSaveRoot(userId, titleId), dirName);
            var result = DeleteSlot(slotDir, OrbisSaveDataErrorNotFound);
            if (result == 0) TraceSaveData($"delete user={userId} dir='{dirName}' path='{slotDir}'");
            return SetReturn(ctx, result);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (exception is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)exception);
            }

            return SetReturn(ctx, OrbisSaveDataErrorInternal);
        }
    }

    // ---- params (metadata shown in the save UI) ----
    [SysAbiExport(Nid = "XgvSuIdnMlw", ExportName = "sceSaveDataGetParam", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataGetParam(CpuContext ctx) => TransferParam(ctx, write: false);

    [SysAbiExport(Nid = "85zul--eGXs", ExportName = "sceSaveDataSetParam", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataSetParam(CpuContext ctx) => TransferParam(ctx, write: true);

    private static int TransferParam(CpuContext ctx, bool write)
    {
        // rdi: mount-point string (16 bytes). rsi: paramType. rdx: SceSaveDataParam*. rcx: size.
        var mountPointAddress = ctx[CpuRegister.Rdi];
        var paramAddress = ctx[CpuRegister.Rdx];
        if (mountPointAddress == 0 || paramAddress == 0 ||
            !TryReadFixedAscii(ctx, mountPointAddress, 16, out var mountPoint))
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        MountEntry? entry;
        lock (_mountGate)
        {
            _mounts.TryGetValue(mountPoint, out entry);
        }

        if (entry is null)
        {
            return SetReturn(ctx, OrbisSaveDataErrorBadMounted);
        }

        try
        {
            if (write)
            {
                Span<byte> raw = stackalloc byte[SaveDataParamSize];
                if (!ctx.Memory.TryRead(paramAddress, raw))
                {
                    return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
                }

                var metadata = WriteParamMetadata(entry.SlotDir, raw);
                TraceSaveData($"set_param mount='{mountPoint}' title='{metadata.Title}'");
                return SetReturn(ctx, 0);
            }

            var loaded = SaveDataStorage.ReadMetadata(entry.SlotDir);
            var param = new byte[SaveDataParamSize];
            WriteAscii(param.AsSpan(0x00, 128), loaded.Title);
            WriteAscii(param.AsSpan(0x80, 128), loaded.SubTitle);
            WriteAscii(param.AsSpan(0x100, 1024), loaded.Detail);
            BinaryPrimitives.WriteUInt32LittleEndian(param.AsSpan(0x500), loaded.UserParam);
            BinaryPrimitives.WriteInt64LittleEndian(
                param.AsSpan(0x508),
                new DateTimeOffset(SafeLastWriteUtc(entry.SlotDir)).ToUnixTimeSeconds());
            return ctx.Memory.TryWrite(paramAddress, param)
                ? SetReturn(ctx, 0)
                : SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (exception is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)exception);
            }

            return SetReturn(ctx, OrbisSaveDataErrorInternal);
        }
    }

    // ---- icons ----
    [SysAbiExport(Nid = "c88Yy54Mx0w", ExportName = "sceSaveDataSaveIcon", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataSaveIcon(CpuContext ctx) => TransferIconForMount(ctx, write: true);

    [SysAbiExport(Nid = "cGjO3wM3V28", ExportName = "sceSaveDataLoadIcon", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataLoadIcon(CpuContext ctx) => TransferIconForMount(ctx, write: false);

    private static int LoadIcon(CpuContext ctx, string iconPath, ulong iconAddress, ulong bufferAddress, ulong bufferSize)
    {
        if (!File.Exists(iconPath))
        {
            return OrbisSaveDataErrorNotFound;
        }

        var data = File.ReadAllBytes(iconPath);
        var copy = (int)Math.Min((ulong)data.Length, bufferSize);
        if (bufferAddress != 0 && copy > 0 && !ctx.Memory.TryWrite(bufferAddress, data.AsSpan(0, copy)))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        TryWriteUInt32(ctx, iconAddress + 0x10, (uint)data.Length); // dataSize
        return 0;
    }

    private static int TransferIconForMount(CpuContext ctx, bool write)
    {
        // rdi: mount-point string. rsi: SceSaveDataIcon* {buf@+0x00, bufSize@+0x08, dataSize@+0x10}.
        var mountPointAddress = ctx[CpuRegister.Rdi];
        var iconAddress = ctx[CpuRegister.Rsi];
        if (mountPointAddress == 0 || iconAddress == 0 ||
            !TryReadFixedAscii(ctx, mountPointAddress, 16, out var mountPoint) ||
            !ctx.TryReadUInt64(iconAddress + 0x00, out var bufferAddress) ||
            !ctx.TryReadUInt64(iconAddress + 0x08, out var bufferSize))
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        MountEntry? entry;
        lock (_mountGate)
        {
            _mounts.TryGetValue(mountPoint, out entry);
        }

        if (entry is null)
        {
            return SetReturn(ctx, OrbisSaveDataErrorBadMounted);
        }

        var iconPath = SaveDataStorage.IconPath(entry.SlotDir);
        try
        {
            if (write)
            {
                var length = checked((int)Math.Min(bufferSize, (ulong)16 * 1024 * 1024));
                var bytes = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    if (!ctx.Memory.TryRead(bufferAddress, bytes.AsSpan(0, length)))
                    {
                        return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(iconPath)!);
                    File.WriteAllBytes(iconPath, bytes.AsSpan(0, length).ToArray());
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(bytes);
                }

                return SetReturn(ctx, 0);
            }

            return SetReturn(ctx, LoadIcon(ctx, iconPath, iconAddress, bufferAddress, bufferSize));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (exception is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)exception);
            }

            return SetReturn(ctx, OrbisSaveDataErrorInternal);
        }
    }

    // ---- size / progress / abort ----
    [SysAbiExport(Nid = "A1ThglSGUwA", ExportName = "sceSaveDataGetAllSize", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataGetAllSize(CpuContext ctx)
    {
        var outAddress = ctx[CpuRegister.Rsi];
        long total = 0;
        try
        {
            var titleRoot = ResolveTitleSaveRoot(0, ResolveConfiguredTitleId());
            if (Directory.Exists(titleRoot))
            {
                total = new DirectoryInfo(titleRoot).EnumerateFiles().Sum(static file => file.Length) +
                    Directory.EnumerateDirectories(titleRoot).Where(static dir => !IsCopy(dir)).Sum(SafeDirectorySize);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (exception is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)exception);
            }

            // Report zero on an unreadable tree rather than fail the query.
        }

        if (outAddress != 0)
        {
            var kib = (ulong)((total + 1023) / 1024);
            ctx.TryWriteUInt64(outAddress, kib);
        }

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(Nid = "ANmSWUiyyGQ", ExportName = "sceSaveDataGetProgress", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataGetProgress(CpuContext ctx)
    {
        // Our operations complete synchronously, so any in-flight progress is 100%.
        var outAddress = ctx[CpuRegister.Rdi];
        if (outAddress != 0)
        {
            Span<byte> progress = stackalloc byte[8];
            progress.Clear();
            BinaryPrimitives.WriteSingleLittleEndian(progress, 1.0f);
            ctx.Memory.TryWrite(outAddress, progress);
        }

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(Nid = "Wz-4JZfeO9g", ExportName = "sceSaveDataClearProgress", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataClearProgress(CpuContext ctx) => SetReturn(ctx, 0);

    [SysAbiExport(Nid = "dQ2GohUHXzk", ExportName = "sceSaveDataAbort", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataAbort(CpuContext ctx) => SetReturn(ctx, 0);

    [SysAbiExport(Nid = "2mfSRGdshtk", ExportName = "sceSaveDataConvert", Target = Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataConvert(CpuContext ctx)
    {
        var address = ctx[CpuRegister.Rdi];
        if (address == 0 || !TryReadInt32(ctx, address, out var user) ||
            !ctx.TryReadUInt64(address + 8, out var sourcePtr) ||
            !ctx.TryReadUInt64(address + 16, out var destPtr) ||
            !ctx.TryReadUInt64(address + 24, out var blocks) ||
            blocks is < SaveDataBlocksMin or > SaveDataBlocksMax ||
            !TryReadConvertName(ctx, sourcePtr, out var source))
            return SetReturn(ctx, OrbisSaveDataErrorParameter);

        var dest = source;
        if (destPtr != 0 && !TryReadConvertName(ctx, destPtr, out dest))
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        if (user < 0) return SetReturn(ctx, unchecked((int)0x809F0011));

        var title = ResolveConfiguredTitleId();
        var root = ResolveTitleSaveRoot(user, title);
        var sourcePath = SaveDataStorage.SlotDir(root, source);
        var destPath = SaveDataStorage.SlotDir(root, dest);
        using (var operation = BeginSlotOperation(sourcePath, destPtr == 0 ? null : destPath))
        {
            if (!Directory.Exists(sourcePath)) return SetReturn(ctx, OrbisSaveDataErrorNotFound);
            lock (_mountGate)
            {
                if (IsSlotOwnedLocked(operation.SlotDir)) return SetReturn(ctx, OrbisSaveDataErrorMountBusy);
            }
            if (destPtr != 0 && Directory.Exists(destPath)) return SetReturn(ctx, OrbisSaveDataErrorExists);

            var result = 0;
            var eventName = source;
            try
            {
                var metadata = SaveDataStorage.ReadMetadata(sourcePath);
                if (metadata.Blocks is < SaveDataBlocksMin or > SaveDataBlocksMax)
                    result = unchecked((int)0x809F000F);
                else
                {
                    if (blocks == metadata.Blocks) return SetReturn(ctx, OrbisSaveDataErrorNoNeedConvert);
                    if (blocks < metadata.Blocks) return SetReturn(ctx, unchecked((int)0x809F0020));
                    if (destPtr != 0) Directory.Move(sourcePath, destPath);
                    try
                    {
                        SaveDataStorage.WriteMetadata(destPath, metadata with { Blocks = blocks });
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        if (destPtr != 0) Directory.Move(destPath, sourcePath);
                        throw;
                    }
                    if (destPtr != 0) ForgetCopies(operation.SlotDir);
                    eventName = dest;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                result = OrbisSaveDataErrorInternal;
            }

            EnqueueEvent(5, user, title, eventName, result);
            return SetReturn(ctx, 0);
        }
    }

    private static bool TryReadConvertName(CpuContext ctx, ulong address, out string name)
    {
        name = string.Empty;
        if (address == 0 || !TryReadFixedAscii(ctx, address, SaveDataDirNameSize, out name) ||
            name.Length is 0 or >= SaveDataDirNameSize || name is "." or ".." ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or '@')))
            return false;

        const string memorySlot = "sce_sdmemory";
        var identity = name.AsSpan();
        if (OperatingSystem.IsWindows())
            identity = identity.TrimEnd(". ");

        return !identity.StartsWith(memorySlot, StringComparison.OrdinalIgnoreCase) ||
            identity[memorySlot.Length..] is not ("" or "1" or "2" or "3");
    }

    [SysAbiExport(Nid = "8EA5OMIL1lQ", ExportName = "sceSaveDataGetConvertProgress", Target = Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataGetConvertProgress(CpuContext ctx) => SaveDataGetProgress(ctx);

    // Cancels a prepared update: the slot holds again what it held when the update began.
    [SysAbiExport(Nid = "e6y3WMBYbiM", ExportName = "sceSaveDataCancel", Target = Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataCancel(CpuContext ctx)
    {
        var resource = unchecked((int)ctx[CpuRegister.Rdi]);
        lock (_stateGate)
        {
            if (!_transactionResources.Contains(resource))
            {
                return SetReturn(ctx, OrbisSaveDataErrorResourceInvalid);
            }
        }

        TraceSaveData($"cancel resource={resource}");
        return SetReturn(ctx, EndUpdates(update => update.Key == resource, cancel: true));
    }

    [SysAbiExport(Nid = "eBSSNIG6hMk", ExportName = "sceSaveDataGetEventInfo", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataGetEventInfo(CpuContext ctx) => SetReturn(ctx, 0);

    [SysAbiExport(Nid = "52pL2GKkdjA", ExportName = "sceSaveDataSetEventInfo", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataSetEventInfo(CpuContext ctx) => SetReturn(ctx, 0);

    [SysAbiExport(Nid = "Z7z6HXWORJY", ExportName = "sceSaveDataSaveIconByPath", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataSaveIconByPath(CpuContext ctx) => SetReturn(ctx, 0);

    [SysAbiExport(Nid = "SN7rTPHS+Cg", ExportName = "sceSaveDataGetSaveDataCount", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataGetSaveDataCount(CpuContext ctx)
    {
        var outAddress = ctx[CpuRegister.Rsi];
        var count = 0;
        try
        {
            var titleRoot = ResolveTitleSaveRoot(0, ResolveConfiguredTitleId());
            if (Directory.Exists(titleRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(titleRoot))
                {
                    if (!string.Equals(Path.GetFileName(dir), "sce_sdmemory", StringComparison.Ordinal) && !IsCopy(dir))
                    {
                        count++;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (exception is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)exception);
            }

            // Report zero on an unreadable tree.
        }

        if (outAddress != 0)
        {
            TryWriteUInt32(ctx, outAddress, (uint)count);
        }

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(Nid = "pc4guaUPVqA", ExportName = "sceSaveDataGetMountedSaveDataCount", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataGetMountedSaveDataCount(CpuContext ctx)
    {
        var outAddress = ctx[CpuRegister.Rsi];
        int mounted;
        lock (_mountGate)
        {
            mounted = _mounts.Count;
        }

        if (outAddress != 0)
        {
            TryWriteUInt32(ctx, outAddress, (uint)mounted);
        }

        return SetReturn(ctx, 0);
    }

    // ---- SaveDataMemory v1 (direct register arguments) ----
    // int sceSaveDataSetupSaveDataMemory(SceUserServiceUserId userId, size_t memorySize, const SceSaveDataParam *param);
    // param is optional and becomes the memory save's metadata. The Get/Set exports take
    // (userId, buf, size, offset).
    [SysAbiExport(Nid = "v7AAAMo0Lz4", ExportName = "sceSaveDataSetupSaveDataMemory", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataSetupSaveDataMemory(CpuContext ctx)
    {
        var userId = unchecked((int)ctx[CpuRegister.Rdi]);
        var memorySize = ctx[CpuRegister.Rsi];
        var paramAddress = ctx[CpuRegister.Rdx];
        return SetupSaveDataMemoryCore(ctx, userId, memorySize, resultAddress: 0, "memory-setup", paramAddress);
    }

    [SysAbiExport(Nid = "7Bt5pBC-Aco", ExportName = "sceSaveDataGetSaveDataMemory", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataGetSaveDataMemory(CpuContext ctx) =>
        TransferSaveDataMemoryDirect(ctx, write: false);

    [SysAbiExport(Nid = "h3YURzXGSVQ", ExportName = "sceSaveDataSetSaveDataMemory", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSaveData")]
    public static int SaveDataSetSaveDataMemory(CpuContext ctx) =>
        TransferSaveDataMemoryDirect(ctx, write: true);

    private static SaveDataMetadata WriteParamMetadata(string slotDir, ReadOnlySpan<byte> raw)
    {
        var metadata = SaveDataStorage.ReadMetadata(slotDir) with
        {
            Title = ReadAsciiField(raw.Slice(0x00, 128)),
            SubTitle = ReadAsciiField(raw.Slice(0x80, 128)),
            Detail = ReadAsciiField(raw.Slice(0x100, 1024)),
            UserParam = BinaryPrimitives.ReadUInt32LittleEndian(raw[0x500..]),
        };
        SaveDataStorage.WriteMetadata(slotDir, metadata);
        return metadata;
    }

    private static string ReadAsciiField(ReadOnlySpan<byte> field)
    {
        var length = field.IndexOf((byte)0);
        if (length < 0)
        {
            length = field.Length;
        }

        return Encoding.ASCII.GetString(field[..length]);
    }

    private static long SafeDirectorySize(string root)
    {
        try
        {
            return Directory.Exists(root) ? GetDirectorySize(root) : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (exception is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)exception);
            }

            return 0;
        }
    }

    private static DateTime SafeLastWriteUtc(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetLastWriteTimeUtc(path) : DateTime.UtcNow;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (exception is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)exception);
            }

            return DateTime.UtcNow;
        }
    }

    [SysAbiExport(
        Nid = "TywrFKCoLGY",
        ExportName = "sceSaveDataInitialize3",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataInitialize3(CpuContext ctx)
    {
        try
        {
            Directory.CreateDirectory(ResolveSaveDataRoot());
            return SetReturn(ctx, 0);
        }
        catch (IOException)
        {
            return SetReturn(ctx, OrbisSaveDataErrorInternal);
        }
        catch (UnauthorizedAccessException unauthorized)
        {
            SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(unauthorized);
            return SetReturn(ctx, OrbisSaveDataErrorInternal);
        }
    }

    [SysAbiExport(
        Nid = "dyIhnXq-0SM",
        ExportName = "sceSaveDataDirNameSearch",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    [SysAbiExport(
        Nid = "X4MYzukPc3g",
        ExportName = "sceSaveDataDirNameSearchPs4",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    [SysAbiExport(
        Nid = "PHnuI4LhuRk",
        ExportName = "sceSaveDataDirNameSearch2",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataDirNameSearch(CpuContext ctx)
    {
        var condAddress = ctx[CpuRegister.Rdi];
        var resultAddress = ctx[CpuRegister.Rsi];
        if (condAddress == 0 || resultAddress == 0)
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        if (!TryReadSearchCond(ctx, condAddress, out var cond) ||
            !TryReadSearchResult(ctx, resultAddress, out var result))
        {
            return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        if (cond.UserId < 0 || cond.SortKey > SortKeyFreeBlocks || cond.SortOrder > SortOrderDescent)
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        try
        {
            string titleId;
            if (cond.TitleIdAddress == 0)
            {
                titleId = ResolveConfiguredTitleId();
            }
            else if (!TryReadFixedAscii(ctx, cond.TitleIdAddress, SaveDataTitleIdSize, out titleId))
            {
                return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }

            var root = ResolveTitleSaveRoot(cond.UserId, titleId);
            var entries = Directory.Exists(root)
                ? EnumerateSaveDirectories(root, cond.Pattern)
                : [];

            entries = SortEntries(entries, cond.SortKey, cond.SortOrder);
            var setNum = result.DirNamesNum == 0
                ? 0
                : Math.Min(result.DirNamesNum, entries.Count);
            if (!TryWriteUInt32(ctx, resultAddress + ResultHitNumOffset, checked((uint)entries.Count)) ||
                !TryWriteUInt32(ctx, resultAddress + ResultSetNumOffset, checked((uint)setNum)))
            {
                return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }

            if (setNum == 0)
            {
                TraceSaveData($"dir_name_search user={cond.UserId} title={titleId} hits={entries.Count} set=0 root='{root}'");
                return SetReturn(ctx, 0);
            }

            if (result.DirNamesAddress == 0)
            {
                return SetReturn(ctx, OrbisSaveDataErrorParameter);
            }

            for (var i = 0; i < setNum; i++)
            {
                var entry = entries[i];
                if (!TryWriteFixedAscii(
                        ctx,
                        result.DirNamesAddress + ((ulong)i * SaveDataDirNameSize),
                        SaveDataDirNameSize,
                        entry.Name) ||
                    (result.ParamsAddress != 0 &&
                     !TryWriteParam(ctx, result.ParamsAddress + ((ulong)i * SaveDataParamSize), entry)) ||
                    (result.InfosAddress != 0 &&
                     !TryWriteSearchInfo(ctx, result.InfosAddress + ((ulong)i * SaveDataSearchInfoSize), entry)))
                {
                    return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
                }
            }

            TraceSaveData($"dir_name_search user={cond.UserId} title={titleId} hits={entries.Count} set={setNum} root='{root}'");
            return SetReturn(ctx, 0);
        }
        catch (IOException)
        {
            return SetReturn(ctx, OrbisSaveDataErrorInternal);
        }
        catch (UnauthorizedAccessException unauthorized)
        {
            SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(unauthorized);
            return SetReturn(ctx, OrbisSaveDataErrorInternal);
        }
    }

    [SysAbiExport(
        Nid = "ZP4e7rlzOUk",
        ExportName = "sceSaveDataMount3",
        Target = Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataMount3(CpuContext ctx)
    {
        var mountAddress = ctx[CpuRegister.Rdi];
        var resultAddress = ctx[CpuRegister.Rsi];
        if (mountAddress == 0 || resultAddress == 0)
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        if (!TryReadInt32(ctx, mountAddress, out var userId) ||
            !ctx.TryReadUInt64(mountAddress + 0x08, out var dirNameAddress) ||
            !ctx.TryReadUInt64(mountAddress + 0x10, out var blocks) ||
            !ctx.TryReadUInt64(mountAddress + 0x18, out var systemBlocks) ||
            !TryReadUInt32(ctx, mountAddress + 0x20, out var mountMode) ||
            !TryReadInt32(ctx, mountAddress + 0x28, out var resource) ||
            dirNameAddress == 0 ||
            !TryReadFixedAscii(ctx, dirNameAddress, SaveDataDirNameSize, out var dirName))
        {
            return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        return MountSaveData(
            ctx,
            "mount3",
            userId,
            ResolveConfiguredTitleId(),
            dirName,
            blocks,
            systemBlocks,
            mountMode,
            resource,
            resultAddress);
    }

    private static int MountSaveData(
        CpuContext ctx,
        string operation,
        int userId,
        string titleId,
        string dirName,
        ulong blocks,
        ulong systemBlocks,
        uint mountMode,
        int resource,
        ulong resultAddress)
    {
        if (userId < 0 || string.IsNullOrWhiteSpace(titleId) || string.IsNullOrWhiteSpace(dirName))
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        try
        {
            var sanitizedTitleId = SanitizePathSegment(titleId.Trim());
            using var slotOperation = BeginSlotOperation(
                SaveDataStorage.SlotDir(ResolveTitleSaveRoot(userId, sanitizedTitleId), dirName));
            var savePath = slotOperation.SlotDir;
            var create = (mountMode & MountModeCreate) != 0;
            var createIfMissing = (mountMode & MountModeCreate2) != 0;
            var existed = Directory.Exists(savePath);
            if (existed && create)
            {
                return SetReturn(ctx, OrbisSaveDataErrorExists);
            }

            bool mounted;
            lock (_mountGate) mounted = IsSlotMountedLocked(savePath);
            if (mounted)
            {
                TraceSaveData($"{operation}.busy user={userId} title={titleId} dir={dirName} mount_mode=0x{mountMode:X}");
                return SetReturn(ctx, OrbisSaveDataErrorMountBusy);
            }

            if (!existed && !create && !createIfMissing)
            {
                TraceSaveData($"{operation}.not_found user={userId} title={titleId} dir={dirName} mount_mode=0x{mountMode:X} root='{savePath}'");
                return SetReturn(ctx, OrbisSaveDataErrorNotFound);
            }

            string? mountPoint;
            lock (_mountGate)
            {
                // The guest directory name is exclusive across title roots, even before publication.
                if (_mounts.Values.Any(entry => entry.DirName == dirName) ||
                    _slotOperations.Values.Any(pending => pending.DirName == dirName))
                {
                    return SetReturn(ctx, OrbisSaveDataErrorMountBusy);
                }

                mountPoint = Enumerable.Range(0, SaveDataMountMaxCount)
                    .Select(index => $"/savedata{index}")
                    .FirstOrDefault(point => !_mounts.ContainsKey(point) &&
                        !_slotOperations.Values.Any(pending => pending.MountPoint == point));
                if (mountPoint == null) return SetReturn(ctx, OrbisSaveDataErrorMountFull);
                _slotOperations[savePath] = (mountPoint, dirName);
            }

            if (!existed) Directory.CreateDirectory(savePath);
            var slotBlocks = ResolveSlotBlocks(savePath, blocks);
            Span<byte> result = stackalloc byte[MountResultSize];
            result.Clear();
            WriteAscii(result[..16], mountPoint);
            BinaryPrimitives.WriteUInt32LittleEndian(result[0x1C..], createIfMissing && !existed ? 1u : 0u);
            if (!ctx.Memory.TryWrite(resultAddress, result))
            {
                return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }

            KernelMemoryCompatExports.RegisterGuestPathMount(mountPoint, savePath);
            lock (_mountGate)
            {
                _mounts[mountPoint] = new MountEntry(savePath, dirName, userId, slotBlocks, (mountMode & MountModeReadOnly) != 0);
            }

            TraceSaveData(
                $"{operation} user={userId} title={sanitizedTitleId} dir={dirName} blocks={blocks} " +
                $"system_blocks={systemBlocks} mount_mode=0x{mountMode:X} resource={resource} " +
                $"mount_point={mountPoint} created={!existed} root='{savePath}'");
            return SetReturn(ctx, 0);
        }
        catch (IOException)
        {
            return SetReturn(ctx, OrbisSaveDataErrorInternal);
        }
        catch (UnauthorizedAccessException unauthorized)
        {
            SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(unauthorized);
            return SetReturn(ctx, OrbisSaveDataErrorInternal);
        }
        catch (ArgumentException)
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }
    }

    [SysAbiExport(
        Nid = "WAzWTZm1H+I",
        ExportName = "sceSaveDataTransferringMount",
        Target = Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataTransferringMount(CpuContext ctx)
    {
        var mountAddress = ctx[CpuRegister.Rdi];
        var resultAddress = ctx[CpuRegister.Rsi];
        if (mountAddress == 0 || resultAddress == 0)
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        if (!TryReadInt32(ctx, mountAddress, out var userId) ||
            !ctx.TryReadUInt64(mountAddress + 0x08, out var titleIdAddress) ||
            !ctx.TryReadUInt64(mountAddress + 0x10, out var dirNameAddress) ||
            titleIdAddress == 0 ||
            dirNameAddress == 0 ||
            !TryReadFixedAscii(ctx, titleIdAddress, SaveDataTitleIdSize, out var titleId) ||
            !TryReadFixedAscii(ctx, dirNameAddress, SaveDataDirNameSize, out var dirName))
        {
            return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        return MountSaveData(
            ctx,
            "transferring_mount",
            userId,
            titleId,
            dirName,
            0,
            0,
            MountModeReadOnly,
            0,
            resultAddress);
    }

    [SysAbiExport(
        Nid = "RjMlsR8EXrw",
        ExportName = "sceSaveDataTransferringMountPs4",
        Target = Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataTransferringMountPs4(CpuContext ctx) => SaveDataTransferringMount(ctx);

    [SysAbiExport(
        Nid = "gjRZNnw0JPE",
        ExportName = "sceSaveDataCreateTransactionResource",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataCreateTransactionResource(CpuContext ctx)
    {
        var size = unchecked((uint)ctx[CpuRegister.Rdi]);
        int resource;
        lock (_stateGate)
        {
            if (_transactionResources.Count >= TransactionResourceMaxCount)
            {
                return SetReturn(ctx, OrbisSaveDataErrorResourceFull);
            }

            resource = _nextTransactionResource++;
            _transactionResources.Add(resource);
        }

        TraceSaveData($"create_transaction_resource size=0x{size:X} resource={resource}");
        return SetReturn(ctx, resource);
    }

    [SysAbiExport(
        Nid = "lJUQuaKqoKY",
        ExportName = "sceSaveDataDeleteTransactionResource",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataDeleteTransactionResource(CpuContext ctx)
    {
        var resource = unchecked((int)ctx[CpuRegister.Rdi]);
        lock (_stateGate)
        {
            if (!_transactionResources.Contains(resource))
            {
                return SetReturn(ctx, OrbisSaveDataErrorResourceInvalid);
            }

            if (_preparedTransactionResources.ContainsKey(resource))
            {
                return SetReturn(ctx, OrbisSaveDataErrorResourceBusy);
            }

            _transactionResources.Remove(resource);
        }

        TraceSaveData($"delete_transaction_resource resource={resource}");
        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "uW4vfTwMQVo",
        ExportName = "sceSaveDataUmount2",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataUmount2(CpuContext ctx)
    {
        var mode = unchecked((uint)ctx[CpuRegister.Rdi]);
        return UmountSaveData(ctx, ctx[CpuRegister.Rsi], mode);
    }

    private static string? CopySlot(string? slotDir, bool mayCancel)
    {
        string? before = null;
        try
        {
            // Without cancellation support only an empty slot needs a snapshot.
            if (slotDir is not null && (mayCancel || Directory.EnumerateFileSystemEntries(slotDir).All(entry => Path.GetFileName(entry) == "sce_sys")))
            {
                before = Path.Combine(Path.GetDirectoryName(slotDir)!, $"{CopyPrefix}{Guid.NewGuid():N}");
                SaveDataStorage.MergeDirectory(slotDir, before);
                Directory.SetLastWriteTimeUtc(before, Directory.GetLastWriteTimeUtc(slotDir));
            }
            return before;
        }
        catch
        {
            DropCopy(before);
            throw;
        }
    }

    private const string CopyPrefix = "sce_update_";

    // The title knows nothing of the copy, nor of the space it takes.
    private static bool IsCopy(string path) => Path.GetFileName(path) is var name &&
        (name.StartsWith(CopyPrefix, StringComparison.Ordinal) || string.Equals(name, BackupFolder, StringComparison.Ordinal));

    // What cannot be deleted stays behind: it costs space, and must not hold up the update.
    private static void DropCopy(string? copy)
    {
        try
        {
            if (!Directory.Exists(copy)) return;
            // Windows does not delete a file that the guest has made read-only.
            foreach (var file in Directory.EnumerateFiles(copy, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(copy, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (exception is UnauthorizedAccessException unauthorized) SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(unauthorized);
            TraceSaveData($"copy of a save left at '{copy}': {exception.Message}");
        }
    }

    // The save that the open updates of the slot began from is no longer the one to go back to.
    private static void ForgetCopies(string slot)
    {
        lock (_mountGate)
        lock (_stateGate)
        {
            foreach (var update in _preparedTransactionResources.Values)
            {
                if (!SlotPathComparer.Equals(update.Mount?.SlotDir, slot)) continue;
                DropCopy(update.Before);
                update.Before = null;
            }
        }
    }

    private static int EndUpdates(Func<KeyValuePair<int, PreparedUpdate>, bool> which, bool cancel)
    {
        lock (_mountGate)
        lock (_stateGate)
        {
            // All of one mount. The first copy holds the slot from before all of them.
            var updates = _preparedTransactionResources.Where(which).ToArray();
            if (updates.Length == 0) return 0;
            var slot = updates[0].Value.Mount?.SlotDir;
            var first = cancel ? Array.Find(updates, static update => update.Value.Before is not null).Value : null;
            if (slot is not null && first is not null)
            {
                var aside = first.Before + "_cancelled";
                if (_slotOperations.ContainsKey(slot) || _mounts.Values.Any(entry =>
                    !ReferenceEquals(entry, first.Mount) && SlotPathComparer.Equals(entry.SlotDir, slot)))
                    return OrbisSaveDataErrorMountBusy;
                try
                {
                    // Nothing is deleted before the copy has its place, so a complete save is on the disk at every moment.
                    if (Directory.Exists(slot)) Directory.Move(slot, aside);
                    try
                    {
                        Directory.Move(first.Before!, slot);
                    }
                    catch when (Directory.Exists(aside))
                    {
                        Directory.Move(aside, slot);
                        throw;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (exception is UnauthorizedAccessException unauthorized) SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(unauthorized);
                    return OrbisSaveDataErrorInternal;
                }

                DropCopy(aside);
            }

            // Later copies of the slot hold what a cancel has taken back, and earlier ones lack what a commit keeps.
            var prepared = _preparedTransactionResources.Values.ToArray();
            foreach (var update in cancel ? prepared.SkipWhile(update => update != first) : prepared.Take(Array.IndexOf(prepared, updates[^1].Value) + 1))
            {
                if (!SlotPathComparer.Equals(update.Mount?.SlotDir, slot)) continue;
                DropCopy(update.Before);
                update.Before = null;
            }

            foreach (var (resource, _) in updates) _preparedTransactionResources.Remove(resource);
            return 0;
        }
    }

    private static int UmountSaveData(CpuContext ctx, ulong mountPointAddress, uint mode)
    {
        if (mountPointAddress == 0)
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        if (TryReadFixedAscii(ctx, mountPointAddress, 16, out var mountPoint) &&
            !string.IsNullOrEmpty(mountPoint))
        {
            lock (_mountGate)
            {
                if (!_mounts.TryGetValue(mountPoint, out var mount))
                {
                    return SetReturn(ctx, OrbisSaveDataErrorNotFound);
                }

                if ((mode & (UmountModeCommit | UmountModeCancel)) != 0)
                {
                    var result = EndUpdates(update => ReferenceEquals(update.Value.Mount, mount), cancel: (mode & UmountModeCancel) != 0);
                    if (result != 0) return SetReturn(ctx, result);
                }

                // What a mount leaves without an update of its own is a later save, and no cancel of an earlier update may take it away.
                lock (_stateGate)
                {
                    if (!mount.ReadOnly && (mode & UmountModeCancel) == 0 &&
                        !_preparedTransactionResources.Values.Any(update => ReferenceEquals(update.Mount, mount))) ForgetCopies(mount.SlotDir);
                }

                _mounts.Remove(mountPoint);
                KernelMemoryCompatExports.UnregisterGuestPathMount(mountPoint);
            }

            TraceSaveData($"umount mount='{mountPoint}' mode=0x{mode:X}");
            return SetReturn(ctx, 0);
        }

        return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
    }

    private static bool TryReadSearchCond(CpuContext ctx, ulong address, out SearchCond cond)
    {
        cond = default;
        if (!TryReadInt32(ctx, address, out var userId) ||
            !ctx.TryReadUInt64(address + 0x08, out var titleIdAddress) ||
            !ctx.TryReadUInt64(address + 0x10, out var dirNameAddress) ||
            !TryReadUInt32(ctx, address + 0x18, out var sortKey) ||
            !TryReadUInt32(ctx, address + 0x1C, out var sortOrder))
        {
            return false;
        }

        string pattern;
        if (dirNameAddress == 0)
        {
            pattern = string.Empty;
        }
        else if (!TryReadFixedAscii(ctx, dirNameAddress, SaveDataDirNameSize, out pattern))
        {
            return false;
        }

        cond = new SearchCond(userId, titleIdAddress, pattern, sortKey, sortOrder);
        return true;
    }

    private static bool TryReadSearchResult(CpuContext ctx, ulong address, out SearchResult result)
    {
        result = default;
        if (!ctx.TryReadUInt64(address + ResultDirNamesOffset, out var dirNamesAddress) ||
            !TryReadUInt32(ctx, address + ResultDirNamesNumOffset, out var dirNamesNum) ||
            !ctx.TryReadUInt64(address + ResultParamsOffset, out var paramsAddress) ||
            !ctx.TryReadUInt64(address + ResultInfosOffset, out var infosAddress))
        {
            return false;
        }

        result = new SearchResult(dirNamesAddress, dirNamesNum, paramsAddress, infosAddress);
        return true;
    }

    private static List<SaveEntry> EnumerateSaveDirectories(string root, string pattern)
    {
        var entries = new List<SaveEntry>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(directory);
            if (string.IsNullOrWhiteSpace(name) ||
                name.StartsWith("sce_", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(pattern) && !MatchPattern(name, pattern)))
            {
                continue;
            }

            var info = new DirectoryInfo(directory);
            entries.Add(new SaveEntry(name, directory, info.LastWriteTimeUtc));
        }

        return entries;
    }

    private static List<SaveEntry> SortEntries(List<SaveEntry> entries, uint sortKey, uint sortOrder)
    {
        IOrderedEnumerable<SaveEntry> sorted = sortKey switch
        {
            3 => entries.OrderBy(entry => entry.LastWriteUtc),
            _ => entries.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase),
        };

        var list = sorted.ToList();
        if (sortOrder == SortOrderDescent)
        {
            list.Reverse();
        }

        return list;
    }

    private static bool TryWriteParam(CpuContext ctx, ulong address, SaveEntry entry)
    {
        var metadata = SaveDataStorage.ReadMetadata(entry.Path);
        var param = new byte[SaveDataParamSize];
        WriteAscii(param.AsSpan(0x00, 128), metadata.Title);
        WriteAscii(param.AsSpan(0x80, 128), metadata.SubTitle);
        WriteAscii(param.AsSpan(0x100, 1024), string.IsNullOrEmpty(metadata.Detail) ? entry.Name : metadata.Detail);
        BinaryPrimitives.WriteUInt32LittleEndian(param.AsSpan(0x500), metadata.UserParam);
        BinaryPrimitives.WriteInt64LittleEndian(
            param.AsSpan(0x508, sizeof(long)),
            new DateTimeOffset(entry.LastWriteUtc).ToUnixTimeSeconds());
        return ctx.Memory.TryWrite(address, param);
    }

    private static bool TryWriteSearchInfo(CpuContext ctx, ulong address, SaveEntry entry)
    {
        var usedBlocks = GetUsedBlocks(GetDirectorySize(entry.Path));
        var blocks = SlotBlocks(entry.Path, usedBlocks);
        Span<byte> info = stackalloc byte[SaveDataSearchInfoSize];
        info.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(info[0x00..], blocks);
        BinaryPrimitives.WriteUInt64LittleEndian(info[0x08..], GetFreeBlocks(blocks, usedBlocks));
        return ctx.Memory.TryWrite(address, info);
    }

    private static ulong ClampBlocks(ulong blocks) => Math.Clamp(blocks, SaveDataBlocksMin, SaveDataBlocksMax);

    private static ulong SlotBlocks(string slotDir, ulong usedBlocks)
    {
        var blocks = SaveDataStorage.ReadMetadata(slotDir).Blocks;
        return blocks != 0 ? blocks : ClampBlocks(usedBlocks);
    }

    private static ulong ResolveSlotBlocks(string slotDir, ulong requestedBlocks)
    {
        var metadata = SaveDataStorage.ReadMetadata(slotDir);
        if (metadata.Blocks != 0)
        {
            return metadata.Blocks;
        }

        var blocks = ClampBlocks(Math.Max(requestedBlocks, GetUsedBlocks(SafeDirectorySize(slotDir))));
        SaveDataStorage.WriteMetadata(slotDir, metadata with { Blocks = blocks });
        return blocks;
    }

    private static ulong GetUsedBlocks(long byteCount)
    {
        if (byteCount <= 0)
        {
            return 0;
        }

        return checked(((ulong)byteCount + SaveDataBlockSize - 1) / SaveDataBlockSize);
    }

    private static ulong GetFreeBlocks(ulong blocks, ulong usedBlocks) =>
        usedBlocks >= blocks ? 0 : blocks - usedBlocks;

    private static long GetDirectorySize(string root)
    {
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            total += new FileInfo(file).Length;
        }

        return total;
    }

    // A title id or save directory name that names one folder: letters, digits and "_-.@", and not "." or "..".
    private static bool IsPathComponent(string name) =>
        name.Length != 0 && name is not ("." or "..") &&
        name.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.' or '@');

    private static bool MatchPattern(string value, string pattern) =>
        MatchPattern(value.AsSpan(), pattern.AsSpan());

    private static bool MatchPattern(ReadOnlySpan<char> value, ReadOnlySpan<char> pattern)
    {
        if (pattern.IsEmpty)
        {
            return value.IsEmpty;
        }

        if (pattern[0] == '%')
        {
            for (var i = 0; i <= value.Length; i++)
            {
                if (MatchPattern(value[i..], pattern[1..]))
                {
                    return true;
                }
            }

            return false;
        }

        if (value.IsEmpty)
        {
            return false;
        }

        if (pattern[0] == '_' ||
            char.ToUpperInvariant(pattern[0]) == char.ToUpperInvariant(value[0]))
        {
            return MatchPattern(value[1..], pattern[1..]);
        }

        return false;
    }

    // Saves are keyed by title id only (single-user emulation) under
    // user/savedata/<titleId>/; userId is accepted for API fidelity but not
    // part of the host path.
    private static string ResolveTitleSaveRoot(int userId, string titleId) =>
        SaveDataStorage.TitleRoot(ResolveSaveDataRoot(), titleId);

    private static string ResolveSaveDataMemoryPath(int userId) =>
        SaveDataStorage.MemoryPath(ResolveTitleSaveRoot(userId, ResolveConfiguredTitleId()));

    private static bool TryReadMemoryData(
        CpuContext ctx, ulong address, out ulong buffer, out ulong size, out ulong offset)
    {
        size = 0;
        offset = 0;
        return ctx.TryReadUInt64(address, out buffer) &&
            ctx.TryReadUInt64(address + 0x08, out size) &&
            ctx.TryReadUInt64(address + 0x10, out offset);
    }

    private static string ResolveSaveDataRoot()
    {
        var root = SaveDataStorage.Root();
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SHARPEMU_SAVEDATA_DIR")) &&
            Interlocked.Exchange(ref _legacySaveMigrationChecked, 1) == 0)
        {
            try
            {
                SaveDataStorage.MigrateLegacyLayout(root);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (exception is UnauthorizedAccessException)
                {
                    SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)exception);
                }

                TraceSaveData($"migration_failed root='{root}' error='{exception.Message}'");
            }
        }

        return root;
    }

    private static string ResolveConfiguredTitleId()
    {
        lock (_stateGate)
        {
            if (!string.IsNullOrWhiteSpace(_titleId))
            {
                return _titleId;
            }
        }

        var app0Root = Environment.GetEnvironmentVariable("SHARPEMU_APP0_DIR");
        var app0Name = string.IsNullOrWhiteSpace(app0Root)
            ? null
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(app0Root));
        if (!string.IsNullOrWhiteSpace(app0Name))
        {
            var candidate = app0Name.Split('-', StringSplitOptions.RemoveEmptyEntries)[0];
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return SanitizePathSegment(candidate);
            }
        }

        return "default";
    }

    private static string SanitizePathSegment(string value) => SaveDataStorage.Sanitize(value);

    private static bool TryReadFixedAscii(CpuContext ctx, ulong address, int length, out string value)
    {
        value = string.Empty;
        Span<byte> buffer = stackalloc byte[length];
        if (!ctx.Memory.TryRead(address, buffer))
        {
            return false;
        }

        var stringLength = buffer.IndexOf((byte)0);
        if (stringLength < 0)
        {
            stringLength = buffer.Length;
        }

        value = Encoding.ASCII.GetString(buffer[..stringLength]);
        return true;
    }

    private static bool TryWriteFixedAscii(CpuContext ctx, ulong address, int length, string value)
    {
        Span<byte> buffer = stackalloc byte[length];
        buffer.Clear();
        WriteAscii(buffer, value);
        return ctx.Memory.TryWrite(address, buffer);
    }

    private static void WriteAscii(Span<byte> destination, string value)
    {
        var count = Math.Min(value.Length, Math.Max(0, destination.Length - 1));
        for (var i = 0; i < count; i++)
        {
            var ch = value[i];
            destination[i] = ch <= 0x7F ? (byte)ch : (byte)'?';
        }
    }

    private static void WriteFixedAscii(
        Span<byte> destination,
        string value,
        int maxContentLength)
    {
        var count = Math.Min(value.Length, Math.Min(destination.Length, maxContentLength));
        for (var i = 0; i < count; i++)
        {
            var ch = value[i];
            destination[i] = ch <= 0x7F ? (byte)ch : (byte)'?';
        }
    }

    private static bool TryReadInt32(CpuContext ctx, ulong address, out int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        if (!ctx.Memory.TryRead(address, bytes))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        return true;
    }

    private static bool TryReadUInt32(CpuContext ctx, ulong address, out uint value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        if (!ctx.Memory.TryRead(address, bytes))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        return true;
    }

    private static bool TryWriteUInt32(CpuContext ctx, ulong address, uint value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return ctx.Memory.TryWrite(address, bytes);
    }

    private static int SetReturn(CpuContext ctx, int result)
    {
        ctx[CpuRegister.Rax] = unchecked((ulong)result);
        return result;
    }

    private static void TraceSaveData(string message)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_SAVEDATA"), "1", StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"[LOADER][TRACE] savedata.{message}");
        }
    }

    private readonly record struct SearchCond(
        int UserId,
        ulong TitleIdAddress,
        string Pattern,
        uint SortKey,
        uint SortOrder);

    private readonly record struct SearchResult(
        ulong DirNamesAddress,
        uint DirNamesNum,
        ulong ParamsAddress,
        ulong InfosAddress);

    private readonly record struct SaveEntry(string Name, string Path, DateTime LastWriteUtc);

    internal static SaveDataDialogSlot? DescribeDialogSlot(int userId, string? titleId, string dirName)
    {
        try
        {
            var resolvedTitleId = string.IsNullOrWhiteSpace(titleId)
                ? ResolveConfiguredTitleId()
                : SanitizePathSegment(titleId);
            var slotDir = SaveDataStorage.SlotDir(ResolveTitleSaveRoot(userId, resolvedTitleId), dirName);
            if (!Directory.Exists(slotDir))
            {
                return null;
            }

            var lastWriteUtc = Directory.GetLastWriteTimeUtc(slotDir);
            long sizeBytes = 0;
            foreach (var file in new DirectoryInfo(slotDir).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                sizeBytes += file.Length;
                if (file.LastWriteTimeUtc > lastWriteUtc)
                {
                    lastWriteUtc = file.LastWriteTimeUtc;
                }
            }

            var iconPath = SaveDataStorage.IconPath(slotDir);
            return new SaveDataDialogSlot(
                dirName,
                slotDir,
                SaveDataStorage.ReadMetadata(slotDir),
                lastWriteUtc,
                sizeBytes,
                File.Exists(iconPath) ? iconPath : null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (exception is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)exception);
            }

            return null;
        }
    }

    // GetFullPath applies the host's normal path rules, including Win32 trailing dots and spaces.
    private static string SlotIdentity(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static SlotOperation BeginSlotOperation(string path, string? destination = null)
    {
        var slotDir = SlotIdentity(path);
        var destDir = destination == null ? null : SlotIdentity(destination);
        lock (_mountGate)
        {
            while (_slotOperations.ContainsKey(slotDir) || (destDir != null && _slotOperations.ContainsKey(destDir)))
                Monitor.Wait(_mountGate);

            _slotOperations[slotDir] = default;
            if (destDir != null) _slotOperations[destDir] = default;
        }
        return new SlotOperation(slotDir, destDir);
    }

    private readonly record struct SlotOperation(string SlotDir, string? Destination) : IDisposable
    {
        public void Dispose()
        {
            lock (_mountGate)
            {
                _slotOperations.Remove(SlotDir);
                if (Destination != null) _slotOperations.Remove(Destination);
                Monitor.PulseAll(_mountGate);
            }
        }
    }

    private static void WaitForSlotOperationsLocked()
    {
        while (_slotOperations.Count != 0) Monitor.Wait(_mountGate);
    }

    private static bool IsSlotMountedLocked(string slotDir) =>
        _mounts.Values.Any(mount => SlotPathComparer.Equals(mount.SlotDir, slotDir));

    private static bool IsSlotOwnedLocked(string slotDir) =>
        _memorySlots.Contains(slotDir) || IsSlotMountedLocked(slotDir);

    internal static bool IsDialogSlotMounted(SaveDataDialogSlot slot)
    {
        var slotDir = SlotIdentity(slot.SlotDir);
        lock (_mountGate) return IsSlotOwnedLocked(slotDir);
    }

    private static int DeleteSlot(string slotDir, int missingResult)
    {
        using var operation = BeginSlotOperation(slotDir);
        lock (_mountGate)
        {
            if (IsSlotOwnedLocked(operation.SlotDir)) return OrbisSaveDataErrorMountBusy;
        }

        try
        {
            if ((File.GetAttributes(slotDir) & FileAttributes.Directory) == 0) return missingResult;

            Directory.Delete(slotDir, recursive: true);
            ForgetCopies(operation.SlotDir);
            DropCopy(BackupDir(operation.SlotDir));
            return 0;
        }
        catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return missingResult;
        }
    }

    internal static bool TryDeleteDialogSlot(SaveDataDialogSlot slot)
    {
        try
        {
            if (DeleteSlot(slot.SlotDir, missingResult: 0) != 0) return false;

            TraceSaveData($"dialog_delete dir='{slot.DirName}' path='{slot.SlotDir}'");
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (exception is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)exception);
            }

            return false;
        }
    }

    internal static bool TryWriteDialogParam(CpuContext ctx, ulong address, SaveDataDialogSlot slot) =>
        TryWriteParam(ctx, address, new SaveEntry(slot.DirName, slot.SlotDir, slot.LastWriteUtc));

    [SysAbiExport(
        Nid = "sDCBrmc61XU",
        ExportName = "sceSaveDataPrepare",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataPrepare(CpuContext ctx)
    {
        var mountPointAddress = ctx[CpuRegister.Rdi];
        var paramAddress = ctx[CpuRegister.Rsi];
        if (mountPointAddress == 0 || paramAddress == 0)
        {
            return ctx.SetReturn(OrbisSaveDataErrorParameter);
        }

        if (!TryReadFixedAscii(ctx, mountPointAddress, 16, out var mountPoint) ||
            !TryReadInt32(ctx, paramAddress, out var resource) ||
            !TryReadUInt32(ctx, paramAddress + 0x04, out var prepareMode))
        {
            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        if (string.IsNullOrWhiteSpace(mountPoint))
        {
            return ctx.SetReturn(OrbisSaveDataErrorParameter);
        }

        PreparedUpdate? update;
        lock (_mountGate)
        lock (_stateGate)
        {
            var mount = _mounts.GetValueOrDefault(mountPoint);
            if (!_transactionResources.Contains(resource))
            {
                return ctx.SetReturn(OrbisSaveDataErrorResourceInvalid);
            }

            // Prepared again, an update still began where its first copy was made. A mount point that is gone names no other update.
            if (!_preparedTransactionResources.TryGetValue(resource, out update) || update.Before is null ||
                (mount is not null && !ReferenceEquals(update.Mount, mount)))
            {
                var previous = update?.Before;
                try
                {
                    update = new PreparedUpdate(mount, CopySlot(mount?.SlotDir, (prepareMode & PrepareModeEnableCancel) != 0));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (exception is UnauthorizedAccessException unauthorized) SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(unauthorized);
                    return ctx.SetReturn(OrbisSaveDataErrorInternal);
                }

                DropCopy(previous);
                _preparedTransactionResources.Remove(resource);
                _preparedTransactionResources.Add(resource, update);
            }
        }

        TraceSaveData($"prepare mount_point={mountPoint} resource={resource} mode=0x{prepareMode:X} before='{update.Before}'");
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "ie7qhZ4X0Cc",
        ExportName = "sceSaveDataCommit",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataCommit(CpuContext ctx)
    {
        var commitAddress = ctx[CpuRegister.Rdi];
        if (commitAddress == 0)
        {
            return ctx.SetReturn(OrbisSaveDataErrorParameter);
        }

        if (!TryReadInt32(ctx, commitAddress, out var resource) ||
            !TryReadUInt32(ctx, commitAddress + 0x04, out var commitMode))
        {
            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        lock (_stateGate)
        {
            if (!_transactionResources.Contains(resource))
            {
                return ctx.SetReturn(OrbisSaveDataErrorResourceInvalid);
            }
        }

        TraceSaveData($"commit resource={resource} mode=0x{commitMode:X}");
        return ctx.SetReturn(EndUpdates(update => update.Key == resource, cancel: false));
    }

    // Save data memory: a small per-user blob titles read and write without
    // mounting anything, backed by one zero-filled file per user and title.
    [SysAbiExport(
        Nid = "oQySEUfgXRA",
        ExportName = "sceSaveDataSetupSaveDataMemory2",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataSetupSaveDataMemory2(CpuContext ctx)
    {
        var paramAddress = ctx[CpuRegister.Rdi];
        var resultAddress = ctx[CpuRegister.Rsi];
        if (paramAddress == 0)
        {
            return ctx.SetReturn(OrbisSaveDataErrorParameter);
        }

        if (!TryReadInt32(ctx, paramAddress + 0x04, out var userId) ||
            !ctx.TryReadUInt64(paramAddress + 0x08, out var memorySize))
        {
            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        return SetupSaveDataMemoryCore(ctx, userId, memorySize, resultAddress, "memory-setup2");
    }

    private static int SetupSaveDataMemoryCore(
        CpuContext ctx,
        int userId,
        ulong memorySize,
        ulong resultAddress,
        string traceOp,
        ulong paramAddress = 0)
    {
        if (userId < 0 || memorySize == 0 || memorySize > SaveDataMemoryMaxSize)
        {
            return ctx.SetReturn(OrbisSaveDataErrorParameter);
        }

        // Read the optional param before any setup side effect so a faulted
        // pointer cannot leave created or grown state behind.
        var rawParam = paramAddress != 0 ? new byte[SaveDataParamSize] : null;
        if (rawParam is not null && !ctx.Memory.TryRead(paramAddress, rawParam))
        {
            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        try
        {
            var path = ResolveSaveDataMemoryPath(userId);
            using (var operation = BeginSlotOperation(Path.GetDirectoryName(path)!))
            {
                var backing = new FileInfo(path);
                var existedSize = backing.Exists ? (ulong)backing.Length : 0;

                // The result write comes first so a faulted result pointer
                // cannot leave created or grown setup state behind.
                if (resultAddress != 0 && !ctx.TryWriteUInt64(resultAddress, existedSize))
                {
                    return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
                }

                if (existedSize < memorySize)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite);
                    stream.SetLength((long)memorySize);
                }

                if (rawParam is not null)
                {
                    WriteParamMetadata(operation.SlotDir, rawParam);
                }

                lock (_mountGate) _memorySlots.Add(operation.SlotDir);
                TraceSaveData($"{traceOp} user={userId} size=0x{memorySize:X} existed=0x{existedSize:X}");
            }

            return ctx.SetReturn(0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ex is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)ex);
            }

            return ctx.SetReturn(OrbisSaveDataErrorInternal);
        }
    }

    [SysAbiExport(
        Nid = "QwOO7vegnV8",
        ExportName = "sceSaveDataGetSaveDataMemory2",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataGetSaveDataMemory2(CpuContext ctx) =>
        TransferSaveDataMemory(ctx, write: false);

    [SysAbiExport(
        Nid = "cduy9v4YmT4",
        ExportName = "sceSaveDataSetSaveDataMemory2",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataSetSaveDataMemory2(CpuContext ctx) =>
        TransferSaveDataMemory(ctx, write: true);

    // Writes go straight through to the backing file, so a ready state is
    // all sync has to confirm.
    [SysAbiExport(
        Nid = "wiT9jeC7xPw",
        ExportName = "sceSaveDataSyncSaveDataMemory",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataSyncSaveDataMemory(CpuContext ctx)
    {
        var syncAddress = ctx[CpuRegister.Rdi];
        if (syncAddress == 0)
        {
            return ctx.SetReturn(OrbisSaveDataErrorParameter);
        }

        if (!TryReadInt32(ctx, syncAddress, out var userId))
        {
            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        if (userId < 0)
        {
            return ctx.SetReturn(OrbisSaveDataErrorParameter);
        }

        if (!File.Exists(ResolveSaveDataMemoryPath(userId)))
        {
            return ctx.SetReturn(OrbisSaveDataErrorMemoryNotReady);
        }

        // The write already reached disk synchronously, but the guest treats
        // sync as asynchronous and blocks a worker on sceSaveDataGetEventResult
        // until the SAVE_DATA_MEMORY_SYNC_END event arrives. Post it so that
        // poll completes (this is what wedged Dead Cells at FLIP 0 in-level).
        EnqueueEvent(
            EventTypeSaveDataMemorySyncEnd,
            userId,
            ResolveConfiguredTitleId(),
            "sce_sdmemory");
        return ctx.SetReturn(0);
    }

    private static int TransferSaveDataMemoryDirect(CpuContext ctx, bool write)
    {
        var userId = unchecked((int)ctx[CpuRegister.Rdi]);
        var bufAddress = ctx[CpuRegister.Rsi];
        var bufSize = ctx[CpuRegister.Rdx];
        var offset = ctx[CpuRegister.Rcx];
        return TransferSaveDataMemoryCore(
            ctx, userId, hasData: true, bufAddress, bufSize, offset, write, write ? "memory-set" : "memory-get");
    }

    private static int TransferSaveDataMemory(CpuContext ctx, bool write)
    {
        var requestAddress = ctx[CpuRegister.Rdi];
        if (requestAddress == 0)
        {
            return ctx.SetReturn(OrbisSaveDataErrorParameter);
        }

        if (!TryReadInt32(ctx, requestAddress, out var userId) ||
            !ctx.TryReadUInt64(requestAddress + 0x08, out var dataAddress))
        {
            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        ulong bufAddress = 0;
        ulong bufSize = 0;
        ulong offset = 0;
        if (dataAddress != 0 &&
            !TryReadMemoryData(ctx, dataAddress, out bufAddress, out bufSize, out offset))
        {
            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        return TransferSaveDataMemoryCore(
            ctx, userId, hasData: dataAddress != 0, bufAddress, bufSize, offset, write, write ? "memory-set2" : "memory-get2");
    }

    private static int TransferSaveDataMemoryCore(
        CpuContext ctx,
        int userId,
        bool hasData,
        ulong bufAddress,
        ulong bufSize,
        ulong offset,
        bool write,
        string traceOp)
    {
        if (userId < 0)
        {
            return ctx.SetReturn(OrbisSaveDataErrorParameter);
        }

        try
        {
            var path = ResolveSaveDataMemoryPath(userId);
            using (BeginSlotOperation(Path.GetDirectoryName(path)!))
            {
                if (!File.Exists(path))
                {
                    return ctx.SetReturn(OrbisSaveDataErrorMemoryNotReady);
                }

                if (!hasData)
                {
                    return ctx.SetReturn(0);
                }

                using var stream = new FileStream(
                    path, FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read);
                var length = (ulong)stream.Length;
                if (bufAddress == 0 || bufSize > length || offset > length - bufSize)
                {
                    return ctx.SetReturn(OrbisSaveDataErrorParameter);
                }

                // The guarded file length bounds bufSize, so one rented buffer
                // covers the transfer and a guest fault never partially writes.
                var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Max(bufSize, 1));
                try
                {
                    var span = buffer.AsSpan(0, (int)bufSize);
                    stream.Seek((long)offset, SeekOrigin.Begin);
                    if (write)
                    {
                        if (!ctx.Memory.TryRead(bufAddress, span))
                        {
                            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
                        }

                        stream.Write(span);
                    }
                    else
                    {
                        stream.ReadExactly(span);
                        if (!ctx.Memory.TryWrite(bufAddress, span))
                        {
                            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                TraceSaveData($"{traceOp} user={userId} offset=0x{offset:X} size=0x{bufSize:X}");
                return ctx.SetReturn(0);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ex is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked((UnauthorizedAccessException)ex);
            }

            return ctx.SetReturn(OrbisSaveDataErrorInternal);
        }
    }
}
