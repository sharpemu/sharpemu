// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Libs.Stubs;

/// <summary>
/// Success stubs for trophy, character-encoding and telemetry ABI calls that
/// Void Terrarium (and other titles) invoke during startup. They were
/// previously unresolved and returned NOT_FOUND, and a title that gates its
/// UI/text initialization on these succeeding then skips ahead and never draws
/// its content (a black screen with only a clear pass). These return success
/// (and a non-zero handle where an out pointer is expected) so init proceeds.
/// </summary>
public static class GameServiceStubs
{
    private static int Ok(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = 0;
        return 0;
    }

    // Writes a small non-zero handle to the pointer in the given register so
    // the caller treats the object as created; returns success.
    private static int OkWithHandle(CpuContext ctx, CpuRegister outPointerRegister)
    {
        var outAddress = ctx[outPointerRegister];
        if (outAddress != 0)
        {
            Span<byte> handle = stackalloc byte[sizeof(int)];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(handle, 1);
            _ = ctx.Memory.TryWrite(outAddress, handle);
        }

        return Ok(ctx);
    }

    // Writes an optional output structure; a null pointer means it was not requested.
    private static bool WriteOutput(CpuContext ctx, ulong address, ReadOnlySpan<byte> value) =>
        address == 0 || ctx.Memory.TryWrite(address, value);

    private static void Increment(Span<byte> counter) =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(
            counter, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(counter) + 1);

    // ---- NpTrophy2: trophy context/handle registration at boot ----
    public static int NpTrophy2CreateContext(CpuContext ctx) => OkWithHandle(ctx, CpuRegister.Rdi);
    public static int NpTrophy2CreateHandle(CpuContext ctx) => OkWithHandle(ctx, CpuRegister.Rdi);
    public static int NpTrophy2RegisterContext(CpuContext ctx) => Ok(ctx);

    // SceNpTrophy2GameDetails is six uint32 counters and a 128 byte title,
    // SceNpTrophy2GameData six uint32 counters.
    private const int NpTrophy2GameDetailsSize = 6 * sizeof(uint) + 128;
    private const int NpTrophy2GameDataSize = 6 * sizeof(uint);

    // Titles size their trophy arrays from the returned counts, so a success has to
    // write them: left alone, they hold whatever the caller's heap held (an Unreal
    // title resizes a TArray to it and aborts). The counts are those of the set
    // sceNpTrophy2GetTrophyInfoArray returns, empty when the title ships none.
    [SysAbiExport(Nid = "4IzqhhUQ3nk", ExportName = "sceNpTrophy2GetGameInfo",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceNpTrophy2")]
    public static int NpTrophy2GetGameInfo(CpuContext ctx)
    {
        Span<byte> details = stackalloc byte[NpTrophy2GameDetailsSize];
        Span<byte> data = stackalloc byte[NpTrophy2GameDataSize];
        FillTrophy2GameInfo(details, data, SharpEmu.Libs.Np.TrophyService.Trophies);
        return WriteOutput(ctx, ctx[CpuRegister.Rdx], details) &&
            WriteOutput(ctx, ctx[CpuRegister.Rcx], data)
                ? Ok(ctx)
                : ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
    }

    // The counts of SceNpTrophy2GameDetails and SceNpTrophy2GameData. The groups, the title and the
    // progress stay zero.
    internal static void FillTrophy2GameInfo(
        Span<byte> details,
        Span<byte> data,
        IReadOnlyList<SharpEmu.Libs.Np.TrophyService.Trophy> trophies)
    {
        details.Clear();
        data.Clear();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(details[4..], (uint)trophies.Count);
        foreach (var trophy in trophies)
        {
            // Grades 1 to 4 (platinum, gold, silver, bronze) follow numTrophies in the details
            // and unlockedTrophies in the data.
            var hasGrade = trophy.Grade is >= 1 and <= 4;
            if (hasGrade)
            {
                Increment(details[(4 + (trophy.Grade * 4))..]);
            }

            if (trophy.Unlocked)
            {
                Increment(data);
                if (hasGrade)
                {
                    Increment(data[(trophy.Grade * 4)..]);
                }
            }
        }
    }

    // ---- CES: Shift-JIS <-> Unicode conversion setup (Japanese text) ----

    [SysAbiExport(Nid = "ZiDCxUUGbec", ExportName = "sceCesUcsProfileInitSJis1997Cp932",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceLibcInternal")]
    public static int CesUcsProfileInitSJis1997Cp932(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "538bRGc6Zo8", ExportName = "sceCesMbcsUcsContextInit",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceLibcInternal")]
    public static int CesMbcsUcsContextInit(CpuContext ctx) => Ok(ctx);

    // ---- NpUniversalDataSystem: gameplay telemetry events ----
    public static int NpUniversalDataSystemCreateEvent(CpuContext ctx) => OkWithHandle(ctx, CpuRegister.Rdi);
    public static int NpUniversalDataSystemPostEvent(CpuContext ctx) => Ok(ctx);
    public static int NpUniversalDataSystemDestroyEvent(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "0HBYxYAjmf0", ExportName = "sceNpGameIntentTerminate",
        Target = Generation.Gen5, LibraryName = "libSceNpGameIntent")]
    public static int NpGameIntentTerminate(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "mlYGfmqE3fQ", ExportName = "sceSigninDialogInitialize",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSigninDialog")]
    public static int SigninDialogInitialize(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "JlpJVoRWv7U", ExportName = "sceSigninDialogOpen",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSigninDialog")]
    public static int SigninDialogOpen(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "Bw31liTFT3A", ExportName = "sceSigninDialogUpdateStatus",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSigninDialog")]
    public static int SigninDialogUpdateStatus(CpuContext ctx) => ctx.SetReturn(3);

    [SysAbiExport(Nid = "nqG7rqnYw1U", ExportName = "sceSigninDialogGetResult",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSigninDialog")]
    public static int SigninDialogGetResult(CpuContext ctx)
    {
        var address = ctx[CpuRegister.Rdi];
        if (address == 0)
        {
            return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        Span<byte> result = stackalloc byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(result, 1); // User canceled.
        return ctx.Memory.TryWrite(address, result)
            ? Ok(ctx)
            : ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
    }

    [SysAbiExport(Nid = "LXlmS6PvJdU", ExportName = "sceSigninDialogTerminate",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSigninDialog")]
    public static int SigninDialogTerminate(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "UOjiprYwVNw", ExportName = "sceTextToSpeech2Initialize",
        Target = Generation.Gen5, LibraryName = "libSceTextToSpeech2")]
    public static int TextToSpeech2Initialize(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "SoWHuVW0gpU", ExportName = "sceTextToSpeech2Terminate",
        Target = Generation.Gen5, LibraryName = "libSceTextToSpeech2")]
    public static int TextToSpeech2Terminate(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "X0HZNbSiqyg", ExportName = "sceTextToSpeech2Open",
        Target = Generation.Gen5, LibraryName = "libSceTextToSpeech2")]
    public static int TextToSpeech2Open(CpuContext ctx) =>
        ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_IMPLEMENTED);

    [SysAbiExport(Nid = "2jiIxUmcsGo", ExportName = "sceTextToSpeech2Cancel",
        Target = Generation.Gen5, LibraryName = "libSceTextToSpeech2")]
    public static int TextToSpeech2Cancel(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "08JSg9p6bgQ", ExportName = "sceTextToSpeech2GetSpeechStatus",
        Target = Generation.Gen5, LibraryName = "libSceTextToSpeech2")]
    public static int TextToSpeech2GetSpeechStatus(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "kvYEw2lBndk", ExportName = "sceGameLiveStreamingInitialize",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceGameLiveStreaming")]
    public static int GameLiveStreamingInitialize(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "9yK6Fk8mKOQ", ExportName = "sceGameLiveStreamingTerminate",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceGameLiveStreaming")]
    public static int GameLiveStreamingTerminate(CpuContext ctx) => ctx.SetReturn(0);

    [SysAbiExport(Nid = "dWM80AX39o4", ExportName = "sceGameLiveStreamingEnableLiveStreaming",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceGameLiveStreaming")]
    public static int GameLiveStreamingEnableLiveStreaming(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "2xxUtuC-RzE", ExportName = "sceScreenShotEnable",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceScreenShot")]
    public static int ScreenShotEnable(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "tIYf0W5VTi8", ExportName = "sceScreenShotDisable",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceScreenShot")]
    public static int ScreenShotDisable(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "isruqthpYcw", ExportName = "sceSharePlayInitialize",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceSharePlay")]
    public static int SharePlayInitialize(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "0IL1keINExQ", ExportName = "sceShareTerminate",
        Target = Generation.Gen5, LibraryName = "libSceShareUtility")]
    public static int ShareTerminate(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "YBiIdcDPrxs", ExportName = "sceShareFeaturePermit",
        Target = Generation.Gen5, LibraryName = "libSceShareUtility")]
    public static int ShareFeaturePermit(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "amuBfI-AQc4", ExportName = "sceRudpInit",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceRudp")]
    public static int RudpInit(CpuContext ctx) => Ok(ctx);

        [SysAbiExport(Nid = "6PBNpsgyaxw", ExportName = "sceRudpEnableInternalIOThread",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceRudp")]
    public static int RudpEnableInternalIOThread(CpuContext ctx) => Ok(ctx);

        [SysAbiExport(Nid = "SUEVes8gvmw", ExportName = "sceRudpSetEventHandler",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceRudp")]
    public static int RudpSetEventHandler(CpuContext ctx) => Ok(ctx);


    [SysAbiExport(Nid = "84fDxStrG44", ExportName = "sceDeviceServiceInitialize",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceDeviceService")]
    public static int DeviceServiceInitialize(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "9ddRUOV8Q5A", ExportName = "sceDeviceServiceGetEventState",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceDeviceService")]
    public static int DeviceServiceGetEventState(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "UNMEa+5lrUA", ExportName = "sceDeviceServiceQueryDeviceInfo_",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceDeviceService")]
    public static int DeviceServiceQueryDeviceInfo(CpuContext ctx)
    {
        // No host device-service backend yet. Report the device as unavailable
        // so callers can take their normal gamepad/non-special-device fallback.
        const int notFound = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        ctx[CpuRegister.Rax] = unchecked((ulong)notFound);
        return notFound;
    }

    [SysAbiExport(Nid = "c812oYs7Vsc", ExportName = "sceHmd2Initialize",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceHmd2")]
    public static int Hmd2Initialize(CpuContext ctx)
    {
        // HMD2 is optional for this title; keep VR unavailable rather than
        // advertising an initialized headset that SharpEmu cannot service.
        const int notFound = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        ctx[CpuRegister.Rax] = unchecked((ulong)notFound);
        return notFound;
    }

    [SysAbiExport(Nid = "dPj4ZtRcIWk", ExportName = "sceContentSearchInit",
        Target = Generation.Gen5, LibraryName = "libSceContentSearch")]
    public static int ContentSearchInit(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "1xSZodB2geA", ExportName = "sceContentSearchTerm",
        Target = Generation.Gen5, LibraryName = "libSceContentSearch")]
    public static int ContentSearchTerm(CpuContext ctx) => ctx.SetReturn(0);

    [SysAbiExport(Nid = "zoxb0wEChEM", ExportName = "sceContentDeleteInitialize",
        Target = Generation.Gen5, LibraryName = "libSceContentDelete")]
    public static int ContentDeleteInitialize(CpuContext ctx) => Ok(ctx);

    [SysAbiExport(Nid = "5XLSih32qHA", ExportName = "sceContentDeleteTerminate",
        Target = Generation.Gen5, LibraryName = "libSceContentDelete")]
    public static int ContentDeleteTerminate(CpuContext ctx) => ctx.SetReturn(0);

    [SysAbiExport(Nid = "Fc8qxlKINYQ", ExportName = "sceVideoRecordingSetInfo",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVideoRecording")]
    public static int VideoRecordingSetInfo(CpuContext ctx) => Ok(ctx);

}
