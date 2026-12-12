// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;

namespace SharpEmu.Libs.SystemService;

public static class SystemServiceLoadExecExports
{
    private const int SystemServiceErrorParameter = unchecked((int)0x80A10003);

    [SysAbiExport(Nid = "JoBqSQt1yyA", ExportName = "sceSystemServiceLoadExec", Target = Generation.Gen5, LibraryName = "libSceSystemService")]
    public static int LoadExec(CpuContext ctx)
    {
        var pathAddress = ctx[CpuRegister.Rdi];
        if (pathAddress == 0 || !KernelMemoryCompatExports.TryReadNullTerminatedUtf8(ctx, pathAddress, 1024, out var path) || path.Length == 0)
        {
            return ctx.SetReturn(SystemServiceErrorParameter);
        }

        if (path == "exit")
        {
            Console.Error.WriteLine("[LOADER][INFO] sceSystemServiceLoadExec(\"exit\") ends the application without running exit handlers.");
            GuestThreadExecution.RequestCurrentEntryExit("sceSystemServiceLoadExec", 0);
            return ctx.SetReturn(0);
        }

        Console.Error.WriteLine($"[LOADER][WARN] sceSystemServiceLoadExec(\"{path}\"): launching another executable is not supported on the PS5 path.");
        return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_IMPLEMENTED);
    }
}
