// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelPosixCompatExports
{
    private const int LockShared = 1;
    private const int LockExclusive = 2;
    private const int LockNonBlocking = 4;
    private const int LockUnlock = 8;
    private const int Ebadf = 9;
    private const int Ewouldblock = 35;
    private const int Eopnotsupp = 45;

    private sealed class FileLockState
    {
        public int ExclusiveOwner = -1;
        public HashSet<int> SharedOwners { get; } = [];
    }

    private static readonly object _flockGate = new();
    private static readonly Dictionary<string, FileLockState> _fileLocks = new(StringComparer.OrdinalIgnoreCase);

    private static int PosixFailure(CpuContext ctx, int errno)
    {
        KernelRuntimeCompatExports.TrySetErrno(ctx, errno);
        ctx[CpuRegister.Rax] = unchecked((ulong)-1L);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static bool IsLockOwnerOpen(int descriptor, Stream stream) =>
        KernelMemoryCompatExports.TryGetOpenFileStream(descriptor, out var current) && ReferenceEquals(current, stream);

    private static void DropClosedLockOwners(FileLockState state, Dictionary<int, Stream> owners)
    {
        if (state.ExclusiveOwner >= 0 && !(owners.TryGetValue(state.ExclusiveOwner, out var exclusive) && IsLockOwnerOpen(state.ExclusiveOwner, exclusive)))
        {
            state.ExclusiveOwner = -1;
        }

        state.SharedOwners.RemoveWhere(owner => !(owners.TryGetValue(owner, out var shared) && IsLockOwnerOpen(owner, shared)));
    }

    private static readonly Dictionary<int, Stream> _lockOwnerStreams = [];

    [SysAbiExport(Nid = "9eMlfusH4sU", ExportName = "flock", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Flock(CpuContext ctx)
    {
        var descriptor = unchecked((int)ctx[CpuRegister.Rdi]);
        var operation = unchecked((int)ctx[CpuRegister.Rsi]);
        if (!KernelMemoryCompatExports.TryGetOpenFileStream(descriptor, out var stream))
        {
            return PosixFailure(ctx, Ebadf);
        }

        if (stream is not FileStream file)
        {
            return PosixFailure(ctx, Eopnotsupp);
        }

        var type = (operation & LockUnlock) != 0 ? LockUnlock
            : (operation & LockExclusive) != 0 ? LockExclusive
            : (operation & LockShared) != 0 ? LockShared
            : 0;
        if (type == 0)
        {
            return PosixFailure(ctx, Ebadf);
        }

        var key = Path.GetFullPath(file.Name);
        lock (_flockGate)
        {
            _lockOwnerStreams[descriptor] = stream;
            while (true)
            {
                if (!_fileLocks.TryGetValue(key, out var state))
                {
                    state = new FileLockState();
                    _fileLocks[key] = state;
                }

                DropClosedLockOwners(state, _lockOwnerStreams);
                if (type == LockUnlock)
                {
                    if (state.ExclusiveOwner == descriptor) state.ExclusiveOwner = -1;
                    state.SharedOwners.Remove(descriptor);
                    Monitor.PulseAll(_flockGate);
                    ctx[CpuRegister.Rax] = 0;
                    return (int)OrbisGen2Result.ORBIS_GEN2_OK;
                }

                var exclusiveFree = state.ExclusiveOwner < 0 || state.ExclusiveOwner == descriptor;
                var sharedFree = state.SharedOwners.Count == 0 || (state.SharedOwners.Count == 1 && state.SharedOwners.Contains(descriptor));
                if (type == LockShared && exclusiveFree)
                {
                    if (state.ExclusiveOwner == descriptor) state.ExclusiveOwner = -1;
                    state.SharedOwners.Add(descriptor);
                    Monitor.PulseAll(_flockGate);
                    ctx[CpuRegister.Rax] = 0;
                    return (int)OrbisGen2Result.ORBIS_GEN2_OK;
                }

                if (type == LockExclusive && exclusiveFree && sharedFree)
                {
                    state.SharedOwners.Remove(descriptor);
                    state.ExclusiveOwner = descriptor;
                    ctx[CpuRegister.Rax] = 0;
                    return (int)OrbisGen2Result.ORBIS_GEN2_OK;
                }

                if ((operation & LockNonBlocking) != 0)
                {
                    return PosixFailure(ctx, Ewouldblock);
                }

                Monitor.Wait(_flockGate, TimeSpan.FromMilliseconds(100));
            }
        }
    }
}
