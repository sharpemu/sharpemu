// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.Host;

public sealed class HostBackingObject : IDisposable
{
    private readonly Action<HostBackingObject> _release;

    internal readonly object Gate = new();
    // The sections behind the backing, each PartBytes long but the last. A view lies within one of them.
    internal nint[] Sections = [];
    internal ulong PartBytes { get; init; } = ulong.MaxValue;
    internal bool DemandCommitted { get; init; }
    internal int Descriptor = -1;
    // The committed ranges of a demand-committed backing, and the native commit calls made for them.
    internal readonly GpuMemory.SpanSet Committed = new();
    internal long NativeCommits;

    internal HostBackingObject(ulong aliasBase, ulong size, Action<HostBackingObject> release)
    {
        AliasBase = aliasBase;
        Size = size;
        _release = release;
    }

    public ulong AliasBase { get; }

    public ulong Size { get; }

    internal bool IsDisposed { get; private set; }

    // How many of the bytes from the offset on lie in the part of the first.
    internal ulong BytesInPart(ulong offset, ulong size) => Math.Min(size, PartBytes - offset % PartBytes);

    // Wait for an active mapping operation. The owner must remove guest views before disposal.
    public void Dispose()
    {
        lock (Gate)
        {
            if (IsDisposed)
            {
                return;
            }

            IsDisposed = true;
            _release(this);
        }
    }
}
