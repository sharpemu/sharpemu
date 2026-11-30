// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Loader;

namespace SharpEmu.Core.Cpu.Native;

// RDTSC and RDTSCP reads the red-zone patcher could not relocate are overwritten in place by UD2. The
// faulting address identifies them, so any other UD2 keeps its usual handling. The POSIX signal bridge
// presents the same context layout, so this serves both hosts.
public sealed partial class DirectExecutionBackend
{
    private unsafe bool TryRecoverTscTrap(void* contextRecord, ulong rip)
    {
        if (!TscTrapRegistry.TryEmulate(rip, out var rax, out var rcx, out var rdx, out var writesRcx, out var nextRip))
        {
            return false;
        }

        WriteCtxU64(contextRecord, CTX_RAX, rax);
        WriteCtxU64(contextRecord, CTX_RDX, rdx);
        if (writesRcx)
        {
            WriteCtxU64(contextRecord, CTX_RCX, rcx);
        }

        WriteCtxU64(contextRecord, CTX_RIP, nextRip);
        return true;
    }
}
