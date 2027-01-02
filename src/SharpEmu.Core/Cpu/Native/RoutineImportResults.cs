// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Core.Cpu.Native;

internal static class RoutineImportResults
{
    private const int PosixFailure = -1;
    private const int NotFound = unchecked((int)0x80020002);
    private const int NoFurtherMapping = unchecked((int)0x8002000D);
    private const int SemaphoreFull = unchecked((int)0x80020016);
    private const int FileExists = unchecked((int)0x80020011);
    private const int ReadOnlyFileSystem = unchecked((int)0x8002001E);
    private const int NetWouldBlock = unchecked((int)0x80410123);
    private const int NetInProgress = unchecked((int)0x80410124);
    private const int NetConnectionRefused = unchecked((int)0x8041013D);
    private const int NetResolverNoDns = unchecked((int)0x804101E1);
    private const int HttpProhibited = unchecked((int)0x817B5224);
    private const int NpSignedOut = unchecked((int)0x80550006);
    private const int NpNoEntitlement = unchecked((int)0x817D0007);
    private const int AjmInProgress = unchecked((int)0x8093000F);
    private const int SaveDataNotFound = unchecked((int)0x809F0008);
    private const int DialogNotInitialized = unchecked((int)0x80B80003);
    private const int PadInvalidHandle = unchecked((int)0x80920003);
    private const int PadNotConnected = unchecked((int)0x80920007);
    private const int OutputModeUnsupported = unchecked((int)0x80290016);
    private const int GnmRetailUnavailable = unchecked((int)0x8EEE00FF);

    internal static bool Contains(string function, int result) => function switch
    {
        "open" or "_open" or "stat" or "sceKernelAprResolveFilepathsToIdsAndFileSizes" => result == PosixFailure,
        "sceKernelMkdir" => result is FileExists or ReadOnlyFileSystem,
        "sceKernelRmdir" => result == ReadOnlyFileSystem,
        "sceKernelUnlink" or "sceHmd2Initialize" or "sceDeviceServiceQueryDeviceInfo_" => result == NotFound,
        "sceKernelDeleteHRTimerEvent" => result == NotFound,
        "sceKernelSignalSema" => result == SemaphoreFull,
        "sceKernelVirtualQuery" or "sceKernelDirectMemoryQuery" => result == NoFurtherMapping,
        "sceNetRecv" or "sceNetRecvfrom" => result == NetWouldBlock,
        "sceNetConnect" => result is NetConnectionRefused or NetInProgress,
        "sceNetResolverStartNtoa" => result == NetResolverNoDns,
        "sceHttp2SendRequestAsync" => result == HttpProhibited,
        "sceNpGetAccountAge" or "sceNpGetAccountLanguage2" or "sceNpSessionSignalingRequestPrepare" => result == NpSignedOut,
        "sceNpEntitlementAccessGetAddcontEntitlementInfo" or "sceNpEntitlementAccessGetEntitlementKey" => result == NpNoEntitlement,
        "sceAjmBatchWait" => result == AjmInProgress,
        "sceSaveDataMount3" or "sceSaveDataGetEventResult" or "sceSaveDataCheckBackupData" => result == SaveDataNotFound,
        "sceSaveDataDialogTerminate" => result == DialogNotInitialized,
        "scePadResetLightBar" or "scePadSetTriggerEffect" => result == PadNotConnected,
        "scePadGetControllerInformation" => result == PadInvalidHandle,
        "sceVideoOutIsOutputSupported" => result == OutputModeUnsupported,
        "sceGnmRegisterOwner" or "sceGnmRegisterResource" => result == GnmRetailUnavailable,
        _ => false,
    };
}
