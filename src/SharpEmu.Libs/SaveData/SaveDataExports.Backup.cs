// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.Host.Windows;

namespace SharpEmu.Libs.SaveData;

public static partial class SaveDataExports
{
    private const string BackupFolder = "sce_backup";

    [SysAbiExport(
        Nid = "VwadwBBBJ80",
        ExportName = "sceSaveDataUmountWithBackup",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataUmountWithBackup(CpuContext ctx)
    {
        var mountPointAddress = ctx[CpuRegister.Rdi];
        if (mountPointAddress == 0 || !TryReadFixedAscii(ctx, mountPointAddress, 16, out var mountPoint))
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        MountEntry? mount;
        lock (_mountGate)
        {
            _mounts.TryGetValue(mountPoint, out mount);
        }

        if (mount is null)
        {
            return SetReturn(ctx, OrbisSaveDataErrorNotFound);
        }

        var operation = BeginSlotOperation(mount.SlotDir);
        var result = UmountSaveData(ctx, mountPointAddress, 0);
        if (result != 0)
        {
            operation.Dispose();
            return result;
        }

        StartBackup(operation, EventTypeUmountBackupEnd, mount.UserId, ResolveConfiguredTitleId(), mount.DirName);
        return result;
    }

    [SysAbiExport(
        Nid = "RQOqDbk3bSU",
        ExportName = "sceSaveDataCheckBackupData",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataCheckBackupData(CpuContext ctx)
    {
        var address = ctx[CpuRegister.Rdi];
        if (!TryReadSlotRequest(ctx, address, out var userId, out var titleId, out var dirName) ||
            !ctx.TryReadUInt64(address + 0x18, out var paramAddress) ||
            !ctx.TryReadUInt64(address + 0x20, out var iconAddress))
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        return UseBackup(ctx, userId, titleId, dirName, (_, backup) =>
        {
            if (paramAddress != 0 && !TryWriteParam(ctx, paramAddress, new SaveEntry(dirName, backup, SafeLastWriteUtc(backup))))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (iconAddress == 0)
            {
                return 0;
            }

            if (!ctx.TryReadUInt64(iconAddress, out var bufferAddress) || !ctx.TryReadUInt64(iconAddress + 0x08, out var bufferSize))
            {
                return OrbisSaveDataErrorParameter;
            }

            var loaded = LoadIcon(ctx, SaveDataStorage.IconPath(backup), iconAddress, bufferAddress, bufferSize);
            return loaded == OrbisSaveDataErrorNotFound ? 0 : loaded;
        });
    }

    [SysAbiExport(
        Nid = "lU9YRFsgwSU",
        ExportName = "sceSaveDataRestoreBackupData",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceSaveData")]
    public static int SaveDataRestoreBackupData(CpuContext ctx)
    {
        if (!TryReadSlotRequest(ctx, ctx[CpuRegister.Rdi], out var userId, out var titleId, out var dirName))
        {
            return SetReturn(ctx, OrbisSaveDataErrorParameter);
        }

        return UseBackup(ctx, userId, titleId, dirName, static (slotDir, backup) =>
        {
            ReplaceWithCopy(backup, slotDir, backup);
            ForgetCopies(slotDir);
            return 0;
        });
    }

    private static string BackupDir(string slotDir) =>
        Path.Combine(Path.GetDirectoryName(slotDir)!, BackupFolder, Path.GetFileName(slotDir));

    private static int UseBackup(CpuContext ctx, int userId, string titleId, string dirName, Func<string, string, int> use)
    {
        using var operation = BeginSlotOperation(SaveDataStorage.SlotDir(ResolveTitleSaveRoot(userId, titleId), dirName));
        lock (_mountGate)
        {
            if (IsSlotOwnedLocked(operation.SlotDir))
            {
                return SetReturn(ctx, OrbisSaveDataErrorMountBusy);
            }
        }

        var backup = BackupDir(operation.SlotDir);
        if (!Directory.Exists(backup))
        {
            return SetReturn(ctx, OrbisSaveDataErrorNotFound);
        }

        try
        {
            return SetReturn(ctx, use(operation.SlotDir, backup));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return SetReturn(ctx, ReportBackupFailure(dirName, exception));
        }
    }

    private static int BackUpSlot(int userId, string titleId, string dirName)
    {
        var slotDir = SaveDataStorage.SlotDir(ResolveTitleSaveRoot(userId, titleId), dirName);
        if (!Directory.Exists(slotDir))
        {
            EnqueueEvent(EventTypeBackupEnd, userId, titleId, dirName);
            return 0;
        }

        var operation = BeginSlotOperation(slotDir);
        bool mounted;
        lock (_mountGate)
        {
            mounted = IsSlotMountedLocked(operation.SlotDir);
        }

        if (mounted)
        {
            operation.Dispose();
            return OrbisSaveDataErrorMountBusy;
        }

        StartBackup(operation, EventTypeBackupEnd, userId, titleId, dirName);
        return 0;
    }

    private static void StartBackup(SlotOperation operation, uint eventType, int userId, string titleId, string dirName) =>
        _ = Task.Run(() =>
        {
            using (operation)
            {
                var result = 0;
                try
                {
                    var backup = BackupDir(operation.SlotDir);
                    ReplaceWithCopy(operation.SlotDir, backup, backup);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    result = ReportBackupFailure(dirName, exception);
                }

                EnqueueEvent(eventType, userId, titleId, dirName, result);
            }
        });

    private static void ReplaceWithCopy(string source, string destination, string scratch)
    {
        var copy = scratch + "~new";
        var replaced = scratch + "~old";
        DropCopy(copy);
        DropCopy(replaced);
        if (Directory.Exists(copy) || Directory.Exists(replaced))
        {
            throw new IOException($"An unfinished copy could not be removed next to '{scratch}'.");
        }

        SaveDataStorage.MergeDirectory(source, copy);
        Directory.SetLastWriteTimeUtc(copy, Directory.GetLastWriteTimeUtc(source));
        if (Directory.Exists(destination))
        {
            Directory.Move(destination, replaced);
        }

        try
        {
            Directory.Move(copy, destination);
        }
        catch when (Directory.Exists(replaced))
        {
            Directory.Move(replaced, destination);
            throw;
        }

        DropCopy(replaced);
    }

    private static int ReportBackupFailure(string dirName, Exception exception)
    {
        if (exception is UnauthorizedAccessException unauthorized)
        {
            SandboxAccessLog.ReportBlocked(unauthorized);
        }

        Console.Error.WriteLine($"[LOADER][WARN] The backup of save '{dirName}' failed: {exception.Message}");
        return OrbisSaveDataErrorInternal;
    }
}
