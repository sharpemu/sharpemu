// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.FileSystem;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Kernel;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace SharpEmu.Libs.Ampr;

public static partial class AmprExports
{
    private const int CommandBufferHeaderSize = 0x18;
    private const ulong CommandBufferTypeOffset = 0x00;
    private const ulong CommandBufferOffsetOffset = 0x04;
    private const ulong CommandBufferNumOffset = 0x08;
    private const ulong CommandBufferSizeOffset = 0x0C;
    private const ulong CommandBufferDataOffset = 0x10;
    private const ulong CommandBufferAux0Offset = 0x18;
    private const ulong CommandBufferAux1Offset = 0x20;
    private const ulong ReadFileRecordSize = 0x14;
    private const ulong ReadFileRecordSizeExtended = 0x18;
    private const ulong ReadGatherRecordSize = 0x08;
    private const ulong ReadGatherRecordSizeExtended = 0x0C;
    private const ulong ReadScatterRecordSize = 0x0C;
    private const ulong ReadGatherScatterRecordSize = 0x10;
    private const ulong ReadGatherScatterRecordSizeExtended = 0x14;
    private const ulong ResetGatherScatterRecordSize = 0x04;
    private const uint AprTypeGatherScatterValid = 0x00010000;
    private const ulong AprMaxReadLength = 0x0000000100000000;
    private const ulong AprMaxFileOffset = 0x0000010000000000;
    private const ulong AprMaxAppAddress = 0x0000f00000000000;
    private const ulong KernelEventQueueRecordSize = 20;
    private const ulong MarkerRecordSize = 0x40;
    private const ulong WaitAddressRecordSizeWithoutReference = 0x08;
    private const ulong WaitAddressRecordSizeWith32BitReference = 0x0C;
    private const ulong WaitAddressRecordSizeWith64BitReference = 0x10;
    private const uint ReadFileRecordType = 0x17;
    private const uint WriteAddressRecordType = 3;
    private static readonly ConcurrentDictionary<ulong, CommandBufferState> _commandBuffers = new();
    private static readonly ConcurrentDictionary<ulong, ulong> _commandBufferAliases = new();
    private static readonly ConcurrentDictionary<ulong, ulong> _aliasedBuffers = new();
    private static readonly bool _traceAmpr =
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_AMPR"), "1", StringComparison.Ordinal);
    private static readonly bool _traceAmprReads =
        _traceAmpr ||
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_AMPR_READS"), "1", StringComparison.Ordinal);

    private sealed class CommandBufferState
    {
        public ulong Buffer;
        public ulong Size;
        public ulong WriteOffset;
        public ulong CommandCount;
        public readonly List<ReadFileCommand> ReadFileCommands = [];
        public readonly List<KernelEventCommand> KernelEventCommands = [];
        public readonly List<WriteAddressCommand> WriteAddressCommands = [];
        public readonly List<WaitAddressCommand> WaitAddressCommands = [];
        public readonly List<CounterCommand> CounterCommands = [];
        public readonly List<AmmCommand> AmmCommands = [];
        public bool GatherScatterValid;
        public uint GatherScatterFileId;
        public ulong GatherScatterDestination;
        public ulong GatherScatterFileOffset;
        // A header the guest copied with records written through another header: their commands are unknown.
        public bool Copied;
    }

    private sealed class ReadFileCommand
    {
        public ulong RecordOffset;
        public ulong RecordSize;
        public uint FileId;
        public ulong Destination;
        public ulong Size;
        public ulong FileOffset;
    }

    private sealed class KernelEventCommand
    {
        public ulong RecordOffset;
        public ulong Equeue;
        public int Id;
        public ulong Data;
    }

    private sealed class WriteAddressCommand
    {
        public ulong RecordOffset;
        public ulong Address;
        public ulong Value;
    }

    private sealed class WaitAddressCommand
    {
        public ulong RecordOffset;
        public ulong Address;
        public ulong Reference;
        public uint Compare;
        public uint Flush;
    }

    // A host file, or a file of an archive-mounted app0 that is not on disk.
    private sealed class CachedHostFile : IDisposable
    {
        private int _references = 1;
        private readonly SafeFileHandle? _handle;
        private readonly SafeFileHandle?[]? _readers;
        public bool Cached;
        public int HandleCount = 1;
        private readonly ZArchiveFileStream? _archived;

        public CachedHostFile(string path)
        {
            path = GameFileOverlay.ResolveFile(path);
            if (!File.Exists(path) && App0Archive.OpenRead(path) is { } archived)
            {
                _archived = archived;
                return;
            }

            _handle = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.RandomAccess);
            if (OperatingSystem.IsWindows()) _readers = new SafeFileHandle?[MaxReadWorkers];
        }

        public int Read(int worker, Span<byte> buffer, long offset)
        {
            if (_archived != null) return _archived.ReadAt(buffer, offset);
            if (_readers == null || worker == 0) return RandomAccess.Read(_handle!, buffer, offset);
            // Each worker alone accesses its slot. Reopen the captured file object even if its name changes.
            var reader = _readers[worker] ??= OpenWorkerHandle();
            return RandomAccess.Read(reader, buffer, offset);
        }

        private SafeFileHandle OpenWorkerHandle()
        {
            var reader = ReOpenFile(_handle!, 0x80000000, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
            if (reader.IsInvalid)
            {
                reader.Dispose();
                return _handle!;
            }
            lock (_hostFileCacheGate)
            {
                HandleCount++;
                if (Cached)
                {
                    _cachedHandleCount++;
                    while (_cachedHandleCount > MaxCachedHostFiles) EvictLeastRecentlyUsedHostFileLocked();
                }
            }
            return reader;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern SafeFileHandle ReOpenFile(SafeFileHandle original, uint access, FileShare share, FileOptions flags);

        public CachedHostFile Retain()
        {
            Interlocked.Increment(ref _references);
            return this;
        }

        public void Dispose()
        {
            if (Interlocked.Decrement(ref _references) != 0) return;
            if (_readers != null)
                foreach (var reader in _readers)
                    if (!ReferenceEquals(reader, _handle)) reader?.Dispose();
            _handle?.Dispose();
            _archived?.Dispose();
        }
    }

    private sealed class CachedHostFileEntry
    {
        public required string Path { get; init; }
        public required CachedHostFile File { get; init; }
    }

    // Keep a bounded LRU of open host files. An unbounded cache exhausts the
    // process FD limit during large asset storms, after
    // which every new open throws IOException and surfaces as NOT_FOUND — the
    // guest then reports InvalidFileFourCC on empty buffers.
    private const int MaxCachedHostFiles = 1536;
    private static int _cachedHandleCount;
    private static readonly object _hostFileCacheGate = new();
    private static readonly Dictionary<string, LinkedListNode<CachedHostFileEntry>> _hostFileByPath =
        new(HostFsPath.Comparer);
    private static readonly LinkedList<CachedHostFileEntry> _hostFileLru = new();

    [SysAbiExport(
        Nid = "8aI7R7WaOlc",
        ExportName = "sceAmprCommandBufferConstructor",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferConstructor(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];

        if (commandBuffer == 0)
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        Span<byte> header = stackalloc byte[CommandBufferHeaderSize];
        header.Clear();
        if (!ctx.Memory.TryWrite(commandBuffer, header))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        RemoveCommandBufferState(commandBuffer);
        TraceAmpr(ctx, "ctor", commandBuffer, 0, 0);
        TryPreindexApp0();
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "a8uLzYY--tM",
        ExportName = "sceAmprAprCommandBufferConstructor",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int AprCommandBufferConstructor(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        var aux0 = ctx[CpuRegister.Rsi];
        var aux1 = ctx[CpuRegister.Rdx];

        if (commandBuffer == 0)
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        var reserved0 = aux0 != 0 ? aux0 : commandBuffer + CommandBufferAux0Offset;
        var reserved1 = aux1 != 0 ? aux1 : commandBuffer + CommandBufferAux1Offset;
        Span<byte> zero = stackalloc byte[sizeof(ulong)];
        zero.Clear();
        if (!ctx.Memory.TryWrite(reserved0, zero) ||
            (reserved1 != reserved0 && !ctx.Memory.TryWrite(reserved1, zero)))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        TraceAmpr(ctx, "apr_ctor", commandBuffer, aux0, aux1);
        TryPreindexApp0();
        ctx[CpuRegister.Rax] = commandBuffer;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "Qs1xtplKo0U",
        ExportName = "sceAmprAprCommandBufferDestructor",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int AprCommandBufferDestructor(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        if (commandBuffer == 0)
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        TraceAmpr(ctx, "apr_dtor", commandBuffer, 0, 0);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "GuchCTefuZw",
        ExportName = "sceAmprCommandBufferDestructor",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferDestructor(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        if (commandBuffer == 0)
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        RemoveCommandBufferState(commandBuffer);
        TraceAmpr(ctx, "dtor", commandBuffer, 0, 0);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "N-FSPA4S3nI",
        ExportName = "sceAmprCommandBufferSetBuffer",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferSetBuffer(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        var buffer = ctx[CpuRegister.Rsi];
        var size = ctx[CpuRegister.Rdx];

        if (commandBuffer == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        // A buffer stays attached until ClearBuffer: setting it again is refused and keeps the
        // queued commands. Death Stranding calls SetBuffer before every read it appends.
        // Only a buffer this module attached counts: leftover bytes in an object no
        // constructor cleared (the APR and AMM ones keep the header) must not read as busy.
        if (!ctx.TryReadUInt64(commandBuffer + CommandBufferDataOffset, out var attached))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (attached != 0 && IsAttachedHere(commandBuffer, attached))
        {
            TraceAmpr(ctx, "set_buffer_busy", commandBuffer, buffer, size);
            ctx[CpuRegister.Rax] = unchecked((ulong)(long)KernelEbusy);
            return KernelEbusy;
        }

        if (!WriteCommandBufferPointers(ctx, commandBuffer, buffer, size))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        TraceAmpr(ctx, "set_buffer", commandBuffer, buffer, size);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "baQO9ez2gL4",
        ExportName = "sceAmprCommandBufferReset",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferReset(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        if (commandBuffer == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!ctx.TryReadUInt64(commandBuffer + CommandBufferDataOffset, out var buffer) ||
            !TryReadUInt32(ctx, commandBuffer + CommandBufferSizeOffset, out var size32))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (!WriteCommandBufferPointers(ctx, commandBuffer, buffer, size32, writeOffset: 0))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        TraceAmpr(ctx, "reset", commandBuffer, buffer, size32);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "ULvXMDz56po",
        ExportName = "sceAmprCommandBufferClearBuffer",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferClearBuffer(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        if (commandBuffer == 0)
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryGetCommandBufferState(ctx, commandBuffer, out var buffer, out var size, out _) ||
            !WriteVisibleCommandBufferPointers(ctx, commandBuffer, buffer: 0, size: 0))
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        RemoveCommandBufferState(commandBuffer);
        TraceAmpr(ctx, "clear_buffer", commandBuffer, buffer, size);
        ctx[CpuRegister.Rax] = buffer;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "mQ16-QdKv7k",
        ExportName = "sceAmprAprCommandBufferReadFile",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int AprCommandBufferReadFile(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        var fileId = unchecked((uint)ctx[CpuRegister.Rcx]);
        var destination = ctx[CpuRegister.R8];
        var size = ctx[CpuRegister.R9];

        if (commandBuffer == 0 || !IsValidAprReadRange(destination, size))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!ctx.TryGetImportStackArgument(0, out var fileOffset) &&
            !ctx.TryReadUInt64(ctx[CpuRegister.Rsp] + sizeof(ulong), out fileOffset))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        // APR records the read here and performs the I/O only when the command
        // buffer is submitted. Keep the sequential-offset sentinel as a SharpEmu
        // compatibility extension and resolve it during execution so
        // queued reads observe command order.
        if (fileOffset != ulong.MaxValue && !IsValidAprFileOffset(fileOffset))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        return AppendReadFileRecord(ctx, commandBuffer, fileId, destination, size, fileOffset)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    [SysAbiExport(
        Nid = "vWU-odnS+fU",
        ExportName = "sceAmprMeasureCommandSizeReadFile",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int MeasureCommandSizeReadFile(CpuContext ctx)
    {
        var fileOffset = ctx[CpuRegister.Rcx];
        var recordSize = GetReadFileRecordSize(fileOffset);
        TraceAmpr(ctx, "measure_read_file", 0, recordSize, fileOffset);
        ctx[CpuRegister.Rax] = recordSize;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "qesF88X4DRg",
        ExportName = "sceAmprMeasureCommandSizeReadFileGather",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int MeasureCommandSizeReadFileGather(CpuContext ctx)
    {
        var size = ctx[CpuRegister.Rdi];
        var fileOffset = ctx[CpuRegister.Rsi];
        ctx[CpuRegister.Rax] = IsValidAprReadSize(size) && IsValidAprFileOffset(fileOffset)
            ? GetReadGatherRecordSize(fileOffset)
            : unchecked((uint)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "7nXGDGMXSqo",
        ExportName = "sceAmprMeasureCommandSizeReadFileScatter",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int MeasureCommandSizeReadFileScatter(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var size = ctx[CpuRegister.Rsi];
        ctx[CpuRegister.Rax] = IsValidAprReadRange(destination, size)
            ? ReadScatterRecordSize
            : unchecked((uint)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "DXmgc5op8Yw",
        ExportName = "sceAmprMeasureCommandSizeReadFileGatherScatter",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int MeasureCommandSizeReadFileGatherScatter(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var size = ctx[CpuRegister.Rsi];
        var fileOffset = ctx[CpuRegister.Rdx];
        ctx[CpuRegister.Rax] = IsValidAprReadRange(destination, size) && IsValidAprFileOffset(fileOffset)
            ? GetReadGatherScatterRecordSize(fileOffset)
            : unchecked((uint)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "mZSbNJVJpV8",
        ExportName = "sceAmprAprCommandBufferReadFileGather",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int AprCommandBufferReadFileGather(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        var size = ctx[CpuRegister.Rcx];
        var fileOffset = ctx[CpuRegister.R8];
        if (commandBuffer == 0 || !IsValidAprReadSize(size) || !IsValidAprFileOffset(fileOffset) ||
            !TryGetCommandBufferState(ctx, commandBuffer, out _, out _, out var state) || state is null)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        uint fileId;
        ulong destination;
        lock (state)
        {
            if (!state.GatherScatterValid || !IsValidAprReadRange(state.GatherScatterDestination, size))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
            }
            fileId = state.GatherScatterFileId;
            destination = state.GatherScatterDestination;
        }

        return AppendReadFileRecord(ctx, commandBuffer, 0x18, fileId, destination, size, fileOffset,
            GetReadGatherRecordSize(fileOffset))
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    [SysAbiExport(
        Nid = "Jg-AgkdJHkk",
        ExportName = "sceAmprAprCommandBufferReadFileScatter",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int AprCommandBufferReadFileScatter(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        var destination = ctx[CpuRegister.Rcx];
        var size = ctx[CpuRegister.R8];
        if (commandBuffer == 0 || !IsValidAprReadRange(destination, size) ||
            !TryGetCommandBufferState(ctx, commandBuffer, out _, out _, out var state) || state is null)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        uint fileId;
        ulong fileOffset;
        lock (state)
        {
            if (!state.GatherScatterValid || !IsValidAprFileOffset(state.GatherScatterFileOffset))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
            }
            fileId = state.GatherScatterFileId;
            fileOffset = state.GatherScatterFileOffset;
        }

        return AppendReadFileRecord(ctx, commandBuffer, 0x19, fileId, destination, size, fileOffset,
            ReadScatterRecordSize)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    [SysAbiExport(
        Nid = "BVmR1H8l+XI",
        ExportName = "sceAmprAprCommandBufferReadFileGatherScatter",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int AprCommandBufferReadFileGatherScatter(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        var destination = ctx[CpuRegister.Rcx];
        var size = ctx[CpuRegister.R8];
        var fileOffset = ctx[CpuRegister.R9];
        if (commandBuffer == 0 || !IsValidAprReadRange(destination, size) || !IsValidAprFileOffset(fileOffset) ||
            !TryGetCommandBufferState(ctx, commandBuffer, out _, out _, out var state) || state is null)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        uint fileId;
        lock (state)
        {
            if (!state.GatherScatterValid)
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
            }
            fileId = state.GatherScatterFileId;
        }

        return AppendReadFileRecord(ctx, commandBuffer, 0x1A, fileId, destination, size, fileOffset,
            GetReadGatherScatterRecordSize(fileOffset))
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    [SysAbiExport(
        Nid = "YPxkUDhgoNI",
        ExportName = "sceAmprAprCommandBufferResetGatherScatterState",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int AprCommandBufferResetGatherScatterState(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        if (commandBuffer == 0 || !AppendNoOpRecord(ctx, commandBuffer, ResetGatherScatterRecordSize) ||
            !TryGetCommandBufferState(ctx, commandBuffer, out _, out _, out var state) || state is null)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        lock (state)
        {
            state.GatherScatterValid = false;
            state.GatherScatterFileId = 0;
            state.GatherScatterDestination = 0;
            state.GatherScatterFileOffset = 0;
        }
        if (ctx.TryReadUInt32(commandBuffer + CommandBufferTypeOffset, out var type))
        {
            _ = ctx.TryWriteUInt32(commandBuffer + CommandBufferTypeOffset, type & ~AprTypeGatherScatterValid);
        }
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "sSAUCCU1dv4",
        ExportName = "sceAmprMeasureCommandSizeWriteKernelEventQueue_04_00",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int MeasureCommandSizeWriteKernelEventQueue0400(CpuContext ctx)
    {
        TraceAmpr(ctx, "measure_write_equeue", 0, KernelEventQueueRecordSize, 0);
        ctx[CpuRegister.Rax] = KernelEventQueueRecordSize;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "Zi3dBUjgyXI",
        ExportName = "sceAmprMeasureCommandSizeWriteKernelEventQueueOnCompletion",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int MeasureCommandSizeWriteKernelEventQueueOnCompletion(CpuContext ctx)
    {
        TraceAmpr(ctx, "measure_write_equeue_complete", 0, KernelEventQueueRecordSize, 0);
        ctx[CpuRegister.Rax] = KernelEventQueueRecordSize;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "C+IEj+BsAFM",
        ExportName = "sceAmprMeasureCommandSizeWriteAddressOnCompletion",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int MeasureCommandSizeWriteAddressOnCompletion(CpuContext ctx)
    {
        var recordSize = WriteAddressRecordSize(ctx[CpuRegister.Rsi]);
        TraceAmpr(ctx, "measure_write_address_complete", 0, recordSize, 0);
        ctx[CpuRegister.Rax] = recordSize;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "4fgtGfXDrFc",
        ExportName = "sceAmprMeasureCommandSizeWriteAddress_04_00",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int MeasureCommandSizeWriteAddress0400(CpuContext ctx)
    {
        var recordSize = WriteAddressRecordSize(ctx[CpuRegister.Rsi]);
        TraceAmpr(ctx, "measure_write_address", 0, recordSize, 0);
        ctx[CpuRegister.Rax] = recordSize;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "jIlc4p5dSD0",
        ExportName = "sceAmprMeasureCommandSizeWaitOnAddress",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int MeasureCommandSizeWaitOnAddress(CpuContext ctx) => MeasureCommandSizeWaitOnAddress(ctx, legacy: false);

    [SysAbiExport(
        Nid = "0BMj1hgG+kE",
        ExportName = "sceAmprMeasureCommandSizeWaitOnAddress_04_00",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int MeasureCommandSizeWaitOnAddress0400(CpuContext ctx) => MeasureCommandSizeWaitOnAddress(ctx, legacy: true);

    private static int MeasureCommandSizeWaitOnAddress(CpuContext ctx, bool legacy)
    {
        var address = ctx[CpuRegister.Rdi];
        var reference = ctx[CpuRegister.Rsi];
        var compare = ctx[CpuRegister.Rdx];
        var flush = ctx[CpuRegister.Rcx];
        if (!IsValidWaitAddressParameters(address, compare, flush, legacy))
        {
            return SetAmprResult(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        var recordSize = GetWaitAddressRecordSize(reference);
        TraceAmpr(ctx, legacy ? "measure_wait_address_04_00" : "measure_wait_address", address, recordSize, reference);
        ctx[CpuRegister.Rax] = recordSize;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "tZDDEo2tE5k",
        ExportName = "sceAmprCommandBufferGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferGetSize(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        if (commandBuffer == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryGetCommandBufferState(ctx, commandBuffer, out _, out var size, out _))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        TraceAmpr(ctx, "get_size", commandBuffer, size, 0);
        ctx[CpuRegister.Rax] = size;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "GnxKOHEawhk",
        ExportName = "sceAmprCommandBufferGetCurrentOffset",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferGetCurrentOffset(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        if (commandBuffer == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryGetCommandBufferOffset(ctx, commandBuffer, out var offset))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        TraceAmpr(ctx, "get_offset", commandBuffer, offset, 0);
        ctx[CpuRegister.Rax] = offset;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "RPCAhx-aabE",
        ExportName = "sceAmprCommandBufferGetBufferBaseAddress",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferGetBufferBaseAddress(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        if (commandBuffer == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryGetCommandBufferState(ctx, commandBuffer, out var buffer, out _, out _))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        TraceAmpr(ctx, "get_buffer_base", commandBuffer, buffer, 0);
        ctx[CpuRegister.Rax] = buffer;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // A marker only feeds the trace: it takes the place of one no-op record and does nothing when it runs.
    [SysAbiExport(
        Nid = "4quckD2y7Pg",
        ExportName = "sceAmprCommandBufferSetMarker",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferSetMarker(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        if (commandBuffer == 0)
        {
            return SetAmprResult(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        Span<byte> record = stackalloc byte[(int)MarkerRecordSize];
        record.Clear();
        if (!AppendCommandBufferRecord(ctx, commandBuffer, record))
        {
            return SetAmprResult(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY);
        }

        TraceAmpr(ctx, "set_marker", commandBuffer, ctx[CpuRegister.Rsi], 0);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // A no-op record is the zeroed record a marker also writes; the command processor skips it.
    [SysAbiExport(
        Nid = "tNn5WBkta60",
        ExportName = "sceAmprCommandBufferNop",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferNop(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        if (commandBuffer == 0)
        {
            return SetAmprResult(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        Span<byte> record = stackalloc byte[(int)MarkerRecordSize];
        record.Clear();
        if (!AppendCommandBufferRecord(ctx, commandBuffer, record))
        {
            return SetAmprResult(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY);
        }

        TraceAmpr(ctx, "nop", commandBuffer, ctx[CpuRegister.Rsi], 0);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "gzndltBEzWc",
        ExportName = "sceAmprCommandBufferGetNumCommands",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferGetNumCommands(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        if (commandBuffer == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryGetCommandBufferState(ctx, commandBuffer, out _, out _, out var state) || state is null)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ulong commandCount;
        lock (state)
        {
            commandCount = state.CommandCount;
        }

        TraceAmpr(ctx, "get_num_commands", commandBuffer, commandCount, 0);
        ctx[CpuRegister.Rax] = commandCount;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "H896Pt-yB4I",
        ExportName = "sceAmprCommandBufferWriteKernelEventQueue_04_00",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferWriteKernelEventQueue0400(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        var equeue = ctx[CpuRegister.Rsi];
        var ident = ctx[CpuRegister.Rdx];
        var data = ctx[CpuRegister.Rcx];

        if (commandBuffer == 0)
            return SetAmprResult(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);

        var status = AppendKernelEventQueueRecord(ctx, commandBuffer, equeue, ident, data, (byte)ctx[CpuRegister.R8] != 0);
        if (status != OrbisGen2Result.ORBIS_GEN2_OK)
            return SetAmprResult(ctx, status);

        TraceAmpr(ctx, "write_equeue", commandBuffer, ident, data);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "o67gODLFpls",
        ExportName = "sceAmprCommandBufferWriteKernelEventQueueOnCompletion",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferWriteKernelEventQueueOnCompletion(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        var equeue = ctx[CpuRegister.Rsi];
        var ident = ctx[CpuRegister.Rdx];
        var data = ctx[CpuRegister.Rcx];

        if (commandBuffer == 0)
            return SetAmprResult(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);

        var status = AppendKernelEventQueueRecord(ctx, commandBuffer, equeue, ident, data, false);
        if (status != OrbisGen2Result.ORBIS_GEN2_OK)
            return SetAmprResult(ctx, status);

        TraceAmpr(ctx, "write_equeue_complete", commandBuffer, ident, data);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "sJXyWHjP-F8",
        ExportName = "sceAmprCommandBufferWriteAddressOnCompletion",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferWriteAddressOnCompletion(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        var address = ctx[CpuRegister.Rsi];
        var value = ctx[CpuRegister.Rdx];

        if (commandBuffer == 0 || address == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!AppendWriteAddressRecord(ctx, commandBuffer, address, value))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        TraceAmpr(ctx, "write_address_complete", commandBuffer, address, value);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "j0+3uJMxYJY",
        ExportName = "sceAmprCommandBufferWriteAddress_04_00",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferWriteAddress0400(CpuContext ctx)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        var address = ctx[CpuRegister.Rsi];
        var value = ctx[CpuRegister.Rdx];

        if (commandBuffer == 0 || address == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!AppendWriteAddressRecord(ctx, commandBuffer, address, value))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        TraceAmpr(ctx, "write_address", commandBuffer, address, value);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "V7GQTEeUfhw",
        ExportName = "sceAmprCommandBufferWaitOnAddress",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferWaitOnAddress(CpuContext ctx) => CommandBufferWaitOnAddress(ctx, legacy: false);

    [SysAbiExport(
        Nid = "DLfoNxTFNVk",
        ExportName = "sceAmprCommandBufferWaitOnAddress_04_00",
        Target = Generation.Gen5,
        LibraryName = "libSceAmpr")]
    public static int CommandBufferWaitOnAddress0400(CpuContext ctx) => CommandBufferWaitOnAddress(ctx, legacy: true);

    private static int CommandBufferWaitOnAddress(CpuContext ctx, bool legacy)
    {
        var commandBuffer = ctx[CpuRegister.Rdi];
        var address = ctx[CpuRegister.Rsi];
        var reference = ctx[CpuRegister.Rdx];
        var compare = ctx[CpuRegister.Rcx];
        var flush = ctx[CpuRegister.R8];
        if (commandBuffer == 0 || !IsValidWaitAddressParameters(address, compare, flush, legacy))
        {
            return SetAmprResult(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        if (!AppendWaitAddressRecord(ctx, commandBuffer, address, reference, (uint)compare, (uint)flush))
        {
            return SetAmprResult(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        TraceAmpr(ctx, legacy ? "wait_address_04_00" : "wait_address", commandBuffer, address, reference);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    public static int CompleteCommandBuffer(CpuContext ctx, ulong commandBuffer)
    {
        return CompleteCommandBuffer(ctx, commandBuffer, out _, out _);
    }

    public static int CompleteCommandBuffer(
        CpuContext ctx,
        ulong commandBuffer,
        out int executionResult,
        out uint errorOffset)
    {
        executionResult = (int)OrbisGen2Result.ORBIS_GEN2_OK;
        errorOffset = 0;
        var status = TryCaptureCommands(ctx, commandBuffer, out var captured);
        if (status != (int)OrbisGen2Result.ORBIS_GEN2_OK)
        {
            return status;
        }

        var next = 0;
        RunCommands(ctx, captured!, ref next, stopAtUnmetWait: false, out executionResult, out errorOffset);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // The commands of a buffer as they were when it was submitted, in record order.
    private sealed class CapturedCommands
    {
        public required ulong CommandBuffer { get; init; }
        public required ulong Buffer { get; init; }
        public required ulong WriteOffset { get; init; }
        public required ReadFileCommand[] ReadCommands { get; init; }
        public required KernelEventCommand[] KernelEventCommands { get; init; }
        public required WriteAddressCommand[] WriteAddressCommands { get; init; }
        public required WaitAddressCommand[] WaitAddressCommands { get; init; }
        public required CounterCommand[] CounterCommands { get; init; }
        public required AmmCommand[] AmmCommands { get; init; }
        public required (ulong Offset, int Kind, int Index)[] Order { get; init; }

        // The buffer's place in submission order, given when it is submitted.
        public OrderedWork? Ordered { get; set; }
        public uint Priority { get; set; }
    }

    private static int TryCaptureCommands(CpuContext ctx, ulong commandBuffer, out CapturedCommands? captured)
    {
        captured = null;
        if (commandBuffer == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryGetCommandBufferState(ctx, commandBuffer, out var buffer, out _, out var state) || state is null)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        // Running a copy without its commands would drop them silently, and its records alone do not tell every command.
        // A populated header copied over one that has a state names records other than those recorded through it.
        bool copied;
        lock (state)
        {
            copied = state.Copied || _commandBuffers.TryGetValue(commandBuffer, out var own) && ReferenceEquals(own, state) &&
                !ShowsState(ctx, commandBuffer, state);
        }

        if (copied)
        {
            if (Interlocked.Increment(ref _copiedBufferWarnings) <= 16)
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARN] ampr.copied_command_buffer cmd=0x{commandBuffer:X16}: its commands were written through " +
                    "another header and cannot be rebuilt from its records");
            }

            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_IMPLEMENTED;
        }

        ulong writeOffset;
        ReadFileCommand[] readCommands;
        KernelEventCommand[] kernelEventCommands;
        WriteAddressCommand[] writeAddressCommands;
        WaitAddressCommand[] waitAddressCommands;
        CounterCommand[] counterCommands;
        AmmCommand[] ammCommands;
        lock (state)
        {
            writeOffset = state.WriteOffset;
            readCommands = state.ReadFileCommands.ToArray();
            kernelEventCommands = state.KernelEventCommands.ToArray();
            writeAddressCommands = state.WriteAddressCommands.ToArray();
            waitAddressCommands = state.WaitAddressCommands.ToArray();
            counterCommands = state.CounterCommands.ToArray();
            ammCommands = state.AmmCommands.ToArray();
        }

        var commands = new List<(ulong Offset, int Kind, int Index)>(
            readCommands.Length + kernelEventCommands.Length + writeAddressCommands.Length + waitAddressCommands.Length +
            ammCommands.Length + counterCommands.Length);
        for (var i = 0; i < readCommands.Length; i++)
        {
            commands.Add((readCommands[i].RecordOffset, 0, i));
        }
        for (var i = 0; i < kernelEventCommands.Length; i++)
        {
            commands.Add((kernelEventCommands[i].RecordOffset, 1, i));
        }
        for (var i = 0; i < writeAddressCommands.Length; i++)
        {
            commands.Add((writeAddressCommands[i].RecordOffset, 2, i));
        }
        for (var i = 0; i < waitAddressCommands.Length; i++)
        {
            commands.Add((waitAddressCommands[i].RecordOffset, 3, i));
        }
        for (var i = 0; i < ammCommands.Length; i++)
        {
            commands.Add((ammCommands[i].RecordOffset, 4, i));
        }
        for (var i = 0; i < counterCommands.Length; i++)
        {
            commands.Add((counterCommands[i].RecordOffset, 5, i));
        }
        commands.Sort(static (left, right) => left.Offset.CompareTo(right.Offset));
        captured = new CapturedCommands
        {
            CommandBuffer = commandBuffer,
            Buffer = buffer,
            WriteOffset = writeOffset,
            ReadCommands = readCommands,
            KernelEventCommands = kernelEventCommands,
            WriteAddressCommands = writeAddressCommands,
            WaitAddressCommands = waitAddressCommands,
            CounterCommands = counterCommands,
            AmmCommands = ammCommands,
            Order = commands.ToArray(),
        };
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // Runs the captured commands from next on. A failed command stops the buffer, and executionResult and
    // errorOffset report it. With stopAtUnmetWait, a wait whose condition does not hold yet stops the run there
    // and returns false, so the rest can run where waiting holds up no guest thread.
    private static bool RunCommands(
        CpuContext ctx,
        CapturedCommands captured,
        ref int next,
        bool stopAtUnmetWait,
        out int executionResult,
        out uint errorOffset)
    {
        executionResult = (int)OrbisGen2Result.ORBIS_GEN2_OK;
        errorOffset = 0;
        for (; next < captured.Order.Length; next++)
        {
            var commandEntry = captured.Order[next];
            switch (commandEntry.Kind)
            {
                case 0:
                    {
                        var readCommand = captured.ReadCommands[commandEntry.Index];
                        if (!WaitForEarlierWork(captured, next, readCommand.Destination, readCommand.Size, unmap: false, stopAtUnmetWait))
                        {
                            return false;
                        }

                        var readResult = RunReadPieces(ctx, captured, ref next);
                        if (readResult != (int)OrbisGen2Result.ORBIS_GEN2_OK)
                        {
                            executionResult = readResult;
                            errorOffset = checked((uint)captured.Order[next].Offset);
                            return true;
                        }
                        break;
                    }

                case 1:
                    var eventCommand = captured.KernelEventCommands[commandEntry.Index];
                    if (!KernelEventQueueCompatExports.TriggerAmprEvent(
                            eventCommand.Equeue,
                            unchecked((uint)eventCommand.Id),
                            eventCommand.Data))
                    {
                        executionResult = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
                        errorOffset = checked((uint)commandEntry.Offset);
                        return true;
                    }
                    break;

                case 2:
                    var writeCommand = captured.WriteAddressCommands[commandEntry.Index];
                    if (!ctx.TryWriteUInt64(writeCommand.Address, writeCommand.Value))
                    {
                        executionResult = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                        errorOffset = checked((uint)commandEntry.Offset);
                        return true;
                    }

                    SubmissionOrder.Ran(captured.Ordered, next);
                    break;

                case 3:
                    // One reading decides on the submitting thread: met, a fault, or unmet, which stops an inline run at once.
                    // A queue's thread is parked while it waits, so commands held behind its work can tell whether waiting
                    // would ever end.
                    var waitCommand = captured.WaitAddressCommands[commandEntry.Index];
                    var waitResult = ObserveWait(ctx, waitCommand);
                    if (waitResult is null)
                    {
                        if (stopAtUnmetWait)
                        {
                            return false;
                        }

                        using (SubmissionOrder.Park(captured.Ordered, SubmissionOrder.WaitOn(ctx.Memory, waitCommand)))
                            waitResult = WaitForAddress(ctx, waitCommand);
                    }

                    if (waitResult != (int)OrbisGen2Result.ORBIS_GEN2_OK)
                    {
                        executionResult = waitResult.Value;
                        errorOffset = checked((uint)commandEntry.Offset);
                        return true;
                    }
                    break;

                case 5 when captured.AmmCommands.Length == 0 || captured.CounterCommands[commandEntry.Index].IsWait:
                    var counterCommand = captured.CounterCommands[commandEntry.Index];
                    if (counterCommand.IsWait)
                    {
                        if (!IsCounterWaitMet(counterCommand))
                        {
                            if (stopAtUnmetWait)
                            {
                                return false;
                            }

                            using (SubmissionOrder.Park(captured.Ordered, SubmissionOrder.WaitOn(counterCommand)))
                                WaitForCounter(counterCommand);
                        }
                    }
                    else
                    {
                        ExecuteWriteCounter(counterCommand);
                        SubmissionOrder.Ran(captured.Ordered, next);
                    }
                    break;

                case 4:
                case 5: // A counter write in a buffer with mapping commands.
                    if (!RunAmmCommands(ctx, captured, ref next, stopAtUnmetWait, out executionResult, out errorOffset))
                        return false;
                    if (executionResult != 0) return true;
                    break;
            }
        }

        TraceAmpr(ctx, "complete", captured.CommandBuffer, captured.Buffer, captured.WriteOffset);
        return true;
    }

    // One reading of a wait's address: null while it is unmet, else the wait's result (an address that cannot be read
    // faults).
    private static int? ObserveWait(CpuContext ctx, WaitAddressCommand command)
    {
        if (command.Flush != 0)
        {
            Thread.MemoryBarrier();
        }

        if (!ctx.TryReadUInt64(command.Address, out var value))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        return IsWaitConditionSatisfied(value, command.Reference, command.Compare) ? (int)OrbisGen2Result.ORBIS_GEN2_OK : null;
    }

    // Earlier unfinished work that holds the range (SubmissionOrder) runs first. On the submitting thread that stops the
    // run, and the rest waits on the queue's thread.
    private static bool WaitForEarlierWork(
        CapturedCommands captured, int record, ulong address, ulong size, bool unmap, bool stopAtUnmetWait)
    {
        if (SubmissionOrder.IsClear(captured.Ordered, record, address, size, unmap, waive: true))
        {
            return true;
        }

        if (stopAtUnmetWait)
        {
            if (_traceAmpr)
            {
                AmprActivity.Held(0);
            }

            return false;
        }

        var started = _traceAmpr ? Stopwatch.GetTimestamp() : 0;
        SubmissionOrder.WaitUntilClear(captured.Ordered, record, address, size, unmap);
        if (_traceAmpr)
        {
            AmprActivity.Held(Stopwatch.GetTimestamp() - started);
        }

        return true;
    }

    private static int _unknownReadFileIdWarnings;
    private static int _copiedBufferWarnings;

    private static bool WriteCommandBufferPointers(CpuContext ctx, ulong commandBuffer, ulong buffer, ulong size)
    {
        return WriteCommandBufferPointers(ctx, commandBuffer, buffer, size, writeOffset: 0);
    }

    private static bool WriteCommandBufferPointers(CpuContext ctx, ulong commandBuffer, ulong buffer, ulong size, ulong writeOffset)
    {
        if (size > uint.MaxValue || writeOffset > uint.MaxValue ||
            !WriteVisibleCommandBufferPointers(ctx, commandBuffer, buffer, size) ||
            !ctx.TryWriteUInt32(commandBuffer + CommandBufferOffsetOffset, (uint)writeOffset) ||
            !ctx.TryWriteUInt32(commandBuffer + CommandBufferNumOffset, 0))
        {
            return false;
        }

        UpdateCommandBufferState(commandBuffer, buffer, size, writeOffset);

        return true;
    }

    private static bool WriteVisibleCommandBufferPointers(CpuContext ctx, ulong commandBuffer, ulong buffer, ulong size)
    {
        if (size > uint.MaxValue)
        {
            return false;
        }

        return ctx.TryWriteUInt32(commandBuffer + CommandBufferSizeOffset, (uint)size) &&
               ctx.TryWriteUInt64(commandBuffer + CommandBufferDataOffset, buffer);
    }

    private static void UpdateCommandBufferState(
        ulong commandBuffer,
        ulong buffer,
        ulong size,
        ulong writeOffset)
    {
        var state = _commandBuffers.GetOrAdd(commandBuffer, static _ => new CommandBufferState());
        lock (state)
        {
            state.Buffer = buffer;
            state.Size = size;
            state.WriteOffset = writeOffset;
            state.CommandCount = 0;
            state.ReadFileCommands.Clear();
            state.KernelEventCommands.Clear();
            state.WriteAddressCommands.Clear();
            state.WaitAddressCommands.Clear();
            state.CounterCommands.Clear();
            state.AmmCommands.Clear();
            state.GatherScatterValid = false;
            state.GatherScatterFileId = 0;
            state.GatherScatterDestination = 0;
            state.GatherScatterFileOffset = 0;
            state.Copied = false;
        }

        RegisterCommandBufferAlias(commandBuffer, buffer);
    }

    private static bool TryGetCommandBufferState(
        CpuContext ctx,
        ulong commandBuffer,
        out ulong buffer,
        out ulong size,
        out CommandBufferState? state)
    {
        if (_commandBuffers.TryGetValue(commandBuffer, out state) && HasQueuedCommands(state))
        {
            lock (state)
            {
                buffer = state.Buffer;
                size = state.Size;
            }

            return true;
        }

        if (_commandBufferAliases.TryGetValue(commandBuffer, out var owner) &&
            _commandBuffers.TryGetValue(owner, out state))
        {
            lock (state)
            {
                buffer = state.Buffer;
                size = state.Size;
            }

            return true;
        }

        if (state is not null)
        {
            lock (state)
            {
                buffer = state.Buffer;
                size = state.Size;
            }

            return true;
        }

        if (ctx.TryReadUInt64(commandBuffer + CommandBufferDataOffset, out buffer) &&
            TryReadUInt32(ctx, commandBuffer + CommandBufferSizeOffset, out var size32) &&
            TryReadUInt32(ctx, commandBuffer + CommandBufferOffsetOffset, out var offset32) &&
            TryReadUInt32(ctx, commandBuffer + CommandBufferNumOffset, out var count32) &&
            offset32 <= size32)
        {
            size = size32;
            state = _commandBuffers.GetOrAdd(commandBuffer, static _ => new CommandBufferState());
            lock (state)
            {
                state.Buffer = buffer;
                state.Size = size;
                state.WriteOffset = offset32;
                state.CommandCount = count32;
                state.ReadFileCommands.Clear();
                state.KernelEventCommands.Clear();
                state.WriteAddressCommands.Clear();
                state.WaitAddressCommands.Clear();
                state.CounterCommands.Clear();
                state.AmmCommands.Clear();
                state.GatherScatterValid = false;
                state.GatherScatterFileId = 0;
                state.GatherScatterDestination = 0;
                state.GatherScatterFileOffset = 0;
                state.Copied = count32 != 0;
            }

            return true;
        }

        buffer = 0;
        size = 0;
        state = null;
        return false;
    }

    // Whether the header in memory is empty or names the buffer, offset and count recorded through it.
    private static bool ShowsState(CpuContext ctx, ulong commandBuffer, CommandBufferState state) =>
        !TryReadUInt32(ctx, commandBuffer + CommandBufferNumOffset, out var count) || count == 0 ||
        count == state.CommandCount && ctx.TryReadUInt64(commandBuffer + CommandBufferDataOffset, out var buffer) &&
        buffer == state.Buffer && TryReadUInt32(ctx, commandBuffer + CommandBufferOffsetOffset, out var offset) &&
        offset == state.WriteOffset;

    private static bool HasQueuedCommands(CommandBufferState state)
    {
        lock (state)
        {
            return state.ReadFileCommands.Count != 0 ||
                   state.KernelEventCommands.Count != 0 ||
                   state.WriteAddressCommands.Count != 0 ||
                   state.WaitAddressCommands.Count != 0 ||
                   state.CounterCommands.Count != 0 ||
                   state.AmmCommands.Count != 0;
        }
    }

    private static void RegisterCommandBufferAlias(ulong commandBuffer, ulong buffer)
    {
        RemoveAliasOf(commandBuffer);
        if (buffer != 0 && buffer != commandBuffer)
        {
            _commandBufferAliases[buffer] = commandBuffer;
            _aliasedBuffers[commandBuffer] = buffer;
        }
    }

    private static void RemoveAliasOf(ulong commandBuffer)
    {
        if (_aliasedBuffers.TryRemove(commandBuffer, out var buffer))
        {
            _commandBufferAliases.TryRemove(new KeyValuePair<ulong, ulong>(buffer, commandBuffer));
        }
    }

    private static bool IsAttachedHere(ulong commandBuffer, ulong buffer)
    {
        if (!_commandBuffers.TryGetValue(commandBuffer, out var state))
        {
            return false;
        }

        lock (state)
        {
            return state.Buffer == buffer;
        }
    }

    private static void RemoveCommandBufferState(ulong commandBuffer)
    {
        _commandBuffers.TryRemove(commandBuffer, out _);
        RemoveAliasOf(commandBuffer);
        if (_commandBufferAliases.TryRemove(commandBuffer, out var owner))
        {
            _aliasedBuffers.TryRemove(new KeyValuePair<ulong, ulong>(owner, commandBuffer));
        }
    }

    private static bool TryGetCommandBufferOffset(CpuContext ctx, ulong commandBuffer, out ulong offset)
    {
        if (!TryGetCommandBufferState(ctx, commandBuffer, out _, out _, out var state) || state is null)
        {
            offset = 0;
            return false;
        }

        lock (state)
        {
            offset = state.WriteOffset;
        }

        return true;
    }

    private static bool TryGetCachedHostFile(string hostPath, out CachedHostFile file, out int result)
    {
        file = null!;
        result = (int)OrbisGen2Result.ORBIS_GEN2_OK;

        string cachePath;
        try
        {
            cachePath = Path.GetFullPath(hostPath);
        }
        catch
        {
            cachePath = hostPath;
        }

        lock (_hostFileCacheGate)
        {
            if (_hostFileByPath.TryGetValue(cachePath, out var existing))
            {
                _hostFileLru.Remove(existing);
                _hostFileLru.AddFirst(existing);
                file = existing.Value.File.Retain();
                return true;
            }
        }

        CachedHostFile opened;
        try
        {
            opened = new CachedHostFile(cachePath);
        }
        catch (UnauthorizedAccessException)
        {
            SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(cachePath);
            result = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED;
            return false;
        }
        catch (IOException)
        {
            // Likely EMFILE from a prior unbounded cache, or a transient miss.
            // Evict everything we hold and retry once so a full FD table can
            // recover without restarting the process.
            EvictAllCachedHostFiles();
            try
            {
                opened = new CachedHostFile(cachePath);
            }
            catch (UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(cachePath);
                result = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED;
                return false;
            }
            catch (IOException)
            {
                result = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
                return false;
            }
        }

        lock (_hostFileCacheGate)
        {
            if (_hostFileByPath.TryGetValue(cachePath, out var raced))
            {
                opened.Dispose();
                _hostFileLru.Remove(raced);
                _hostFileLru.AddFirst(raced);
                file = raced.Value.File.Retain();
                return true;
            }

            while (_cachedHandleCount >= MaxCachedHostFiles)
            {
                EvictLeastRecentlyUsedHostFileLocked();
            }

            var entry = new CachedHostFileEntry { Path = cachePath, File = opened };
            var node = _hostFileLru.AddFirst(entry);
            _hostFileByPath[cachePath] = node;
            opened.Cached = true;
            _cachedHandleCount++;
            file = opened.Retain();
            return true;
        }
    }

    private static void EvictAllCachedHostFiles()
    {
        List<CachedHostFile> doomed;
        lock (_hostFileCacheGate)
        {
            doomed = _hostFileLru.Select(entry => entry.File).ToList();
            foreach (var cached in doomed) cached.Cached = false;
            _cachedHandleCount = 0;
            _hostFileLru.Clear();
            _hostFileByPath.Clear();
        }

        foreach (var cached in doomed)
        {
            cached.Dispose();
        }
    }

    private static void EvictLeastRecentlyUsedHostFileLocked()
    {
        var last = _hostFileLru.Last;
        if (last is null)
        {
            return;
        }

        _hostFileLru.RemoveLast();
        _hostFileByPath.Remove(last.Value.Path);
        last.Value.File.Cached = false;
        _cachedHandleCount -= last.Value.File.HandleCount;
        last.Value.File.Dispose();
    }

    private static bool AppendReadFileRecord(
        CpuContext ctx,
        ulong commandBuffer,
        uint fileId,
        ulong destination,
        ulong size,
        ulong fileOffset)
    {
        return AppendReadFileRecord(
            ctx,
            commandBuffer,
            opcode: 0x17,
            fileId,
            destination,
            size,
            fileOffset,
            GetReadFileRecordSize(fileOffset));
    }

    private static bool AppendReadFileRecord(
        CpuContext ctx,
        ulong commandBuffer,
        byte opcode,
        uint fileId,
        ulong destination,
        ulong size,
        ulong fileOffset,
        ulong recordSize)
    {
        if (!TryGetCommandBufferState(ctx, commandBuffer, out _, out _, out var state) || state is null)
        {
            return false;
        }

        Span<byte> record = stackalloc byte[(int)recordSize];
        record.Clear();
        record[0] = opcode;

        lock (state)
        {
            if (state.Buffer == 0 ||
                state.WriteOffset > state.Size ||
                recordSize > state.Size - state.WriteOffset)
            {
                ReportRefusedCommandBufferRecord(commandBuffer, state, recordSize);
                return false;
            }

            var recordOffset = state.WriteOffset;
            if (!ctx.Memory.TryWrite(state.Buffer + recordOffset, record))
            {
                return false;
            }

            state.ReadFileCommands.Add(new ReadFileCommand
            {
                RecordOffset = recordOffset,
                RecordSize = recordSize,
                FileId = fileId,
                Destination = destination,
                Size = size,
                FileOffset = fileOffset,
            });
            state.WriteOffset += recordSize;
            state.CommandCount++;
            if (!WriteCommandBufferProgress(ctx, commandBuffer, state))
            {
                state.ReadFileCommands.RemoveAt(state.ReadFileCommands.Count - 1);
                state.WriteOffset -= recordSize;
                state.CommandCount--;
                return false;
            }

            state.GatherScatterFileId = fileId;
            if (destination > ulong.MaxValue - size)
            {
                state.GatherScatterValid = false;
                return false;
            }

            state.GatherScatterDestination = destination + size;
            if (fileOffset == ulong.MaxValue)
            {
                // -1 means continue after the previous read of this file id.
                // Its concrete file offset is not known until command execution,
                // so it cannot seed a gather/scatter continuation here.
                state.GatherScatterValid = false;
                state.GatherScatterFileOffset = 0;
            }
            else
            {
                if (fileOffset > ulong.MaxValue - size)
                {
                    state.GatherScatterValid = false;
                    return false;
                }

                state.GatherScatterValid = true;
                state.GatherScatterFileOffset = fileOffset + size;
            }
        }

        if (ctx.TryReadUInt32(commandBuffer + CommandBufferTypeOffset, out var type))
        {
            var updatedType = state.GatherScatterValid
                ? type | AprTypeGatherScatterValid
                : type & ~AprTypeGatherScatterValid;
            _ = ctx.TryWriteUInt32(commandBuffer + CommandBufferTypeOffset, updatedType);
        }

        return true;
    }

    private static ulong GetReadFileRecordSize(ulong fileOffset)
    {
        return (fileOffset >> 32) != 0 ? ReadFileRecordSizeExtended : ReadFileRecordSize;
    }

    private static ulong GetReadGatherRecordSize(ulong fileOffset)
    {
        return fileOffset > 0x3FFFF ? ReadGatherRecordSizeExtended : ReadGatherRecordSize;
    }

    private static ulong GetReadGatherScatterRecordSize(ulong fileOffset)
    {
        return (fileOffset >> 32) != 0 ? ReadGatherScatterRecordSizeExtended : ReadGatherScatterRecordSize;
    }

    private static bool IsValidAprFileOffset(ulong fileOffset) => fileOffset < AprMaxFileOffset;

    private static bool IsValidAprReadSize(ulong size) => size != 0 && size <= AprMaxReadLength;

    private static bool IsValidAprReadRange(ulong destination, ulong size)
    {
        return IsValidAprReadSize(size) &&
               destination <= AprMaxAppAddress &&
               AprMaxAppAddress - destination >= size;
    }

    private static bool AppendNoOpRecord(CpuContext ctx, ulong commandBuffer, ulong recordSize)
    {
        if (recordSize == 0 || recordSize > int.MaxValue)
        {
            return false;
        }

        Span<byte> record = stackalloc byte[(int)recordSize];
        record.Clear();
        return AppendCommandBufferRecord(ctx, commandBuffer, record);
    }

    private static OrbisGen2Result AppendKernelEventQueueRecord(
        CpuContext ctx, ulong commandBuffer, ulong equeue, ulong ident, ulong data, bool mode)
    {
        if (!TryGetCommandBufferState(ctx, commandBuffer, out _, out _, out var state) || state is null)
            return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;

        Span<byte> record = stackalloc byte[(int)KernelEventQueueRecordSize];
        var header = (uint)(equeue >> 32) << 16 | (mode ? 0x478u : 0x408u);
        BinaryPrimitives.WriteUInt32LittleEndian(record, header);
        BinaryPrimitives.WriteUInt32LittleEndian(record[4..], (uint)equeue);
        BinaryPrimitives.WriteUInt32LittleEndian(record[8..], (uint)ident);
        BinaryPrimitives.WriteUInt64LittleEndian(record[12..], data);

        lock (state)
        {
            var offset = state.WriteOffset;
            var result = AppendRecordLocked(ctx, commandBuffer, state, record);
            if (result == OrbisGen2Result.ORBIS_GEN2_OK)
                state.KernelEventCommands.Add(new KernelEventCommand
                {
                    RecordOffset = offset, Equeue = equeue, Id = unchecked((int)ident), Data = data,
                });
            return result;
        }
    }

    private static ulong WriteAddressRecordSize(ulong value) =>
        value <= 3 ? 8UL : value < 1UL << 34 ? 12UL : 16UL;

    private static bool AppendWriteAddressRecord(CpuContext ctx, ulong commandBuffer, ulong address, ulong value)
    {
        Span<byte> record = stackalloc byte[(int)WriteAddressRecordSize(value)];
        record.Clear();
        switch (record.Length)
        {
            case sizeof(ulong):
                BinaryPrimitives.WriteUInt64LittleEndian(record, address | value);
                break;
            case sizeof(ulong) + sizeof(uint):
                BinaryPrimitives.WriteUInt64LittleEndian(record, address | (value >> 32));
                BinaryPrimitives.WriteUInt32LittleEndian(record[sizeof(ulong)..], unchecked((uint)value));
                break;
            default:
                BinaryPrimitives.WriteUInt64LittleEndian(record, address);
                BinaryPrimitives.WriteUInt64LittleEndian(record[sizeof(ulong)..], value);
                break;
        }

        if (!TryGetCommandBufferState(ctx, commandBuffer, out _, out _, out var state) || state is null)
        {
            return false;
        }

        ulong recordOffset;
        lock (state)
        {
            recordOffset = state.WriteOffset;
        }

        if (!AppendCommandBufferRecord(ctx, commandBuffer, record))
        {
            return false;
        }

        lock (state)
        {
            state.WriteAddressCommands.Add(new WriteAddressCommand
            {
                RecordOffset = recordOffset,
                Address = address,
                Value = value,
            });
        }

        return true;
    }

    private static bool AppendWaitAddressRecord(
        CpuContext ctx,
        ulong commandBuffer,
        ulong address,
        ulong reference,
        uint compare,
        uint flush)
    {
        var recordSize = GetWaitAddressRecordSize(reference);
        Span<byte> record = stackalloc byte[(int)recordSize];
        record.Clear();

        var dwordCount = (uint)(recordSize / sizeof(uint));
        var header = (uint)((address >> 16) & 0xFFFF0000UL);
        header |= (((dwordCount << 8) + 0xF00u) & 0xEF00u) |
                  ((compare & 7u) << 13) |
                  ((flush & 1u) << 12) |
                  1u;
        BinaryPrimitives.WriteUInt32LittleEndian(record, header);
        BinaryPrimitives.WriteUInt32LittleEndian(record[sizeof(uint)..], (uint)address);
        if (reference != 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(record[(2 * sizeof(uint))..], (uint)reference);
            if (dwordCount == 4)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(record[(3 * sizeof(uint))..], (uint)(reference >> 32));
            }
        }

        if (!TryGetCommandBufferState(ctx, commandBuffer, out _, out _, out var state) || state is null)
        {
            return false;
        }

        lock (state)
        {
            if (state.Buffer == 0 ||
                state.WriteOffset > state.Size ||
                recordSize > state.Size - state.WriteOffset ||
                !ctx.Memory.TryWrite(state.Buffer + state.WriteOffset, record))
            {
                return false;
            }

            var recordOffset = state.WriteOffset;
            state.WaitAddressCommands.Add(new WaitAddressCommand
            {
                RecordOffset = recordOffset,
                Address = address,
                Reference = reference,
                Compare = compare,
                Flush = flush,
            });
            state.WriteOffset += recordSize;
            state.CommandCount++;
            if (!WriteCommandBufferProgress(ctx, commandBuffer, state))
            {
                state.WaitAddressCommands.RemoveAt(state.WaitAddressCommands.Count - 1);
                state.WriteOffset -= recordSize;
                state.CommandCount--;
                return false;
            }
        }

        return true;
    }

    private static int WaitForAddress(CpuContext ctx, WaitAddressCommand command)
    {
        var spinWait = new SpinWait();
        while (true)
        {
            if (command.Flush != 0)
            {
                Thread.MemoryBarrier();
            }

            if (!ctx.TryReadUInt64(command.Address, out var value))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (IsWaitConditionSatisfied(value, command.Reference, command.Compare))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }

            spinWait.SpinOnce();
        }
    }

    private static bool IsWaitConditionSatisfied(ulong value, ulong reference, uint compare) => compare switch
    {
        0 => value == reference,
        // Strictly greater: a title resets a counter to n and waits for it to pass n, which another buffer signals with n + 1.
        // A wait for a counter to reach a value uses 4.
        1 => value > reference,
        2 => value < reference,
        3 => value != reference,
        4 => unchecked((long)(value - reference)) >= 0,
        5 => unchecked((long)value) > unchecked((long)reference),
        6 => unchecked((long)value) < unchecked((long)reference),
        _ => false,
    };

    private static bool IsValidWaitAddressParameters(ulong address, ulong compare, ulong flush, bool legacy)
    {
        var maxCompare = legacy ? 6UL : 3UL;
        return (address & 7UL) == 0 &&
               address <= AprMaxAppAddress &&
               AprMaxAppAddress - address >= sizeof(ulong) &&
               (!legacy || address != 0) &&
               compare <= maxCompare &&
               flush <= 1;
    }

    private static ulong GetWaitAddressRecordSize(ulong reference)
    {
        if (reference == 0)
        {
            return WaitAddressRecordSizeWithoutReference;
        }

        return (reference >> 32) == 0
            ? WaitAddressRecordSizeWith32BitReference
            : WaitAddressRecordSizeWith64BitReference;
    }

    private static int SetAmprResult(CpuContext ctx, OrbisGen2Result result)
    {
        var value = (int)result;
        ctx[CpuRegister.Rax] = unchecked((ulong)(long)value);
        return value;
    }

    private static bool AppendCommandBufferRecord(CpuContext ctx, ulong commandBuffer, ReadOnlySpan<byte> record)
    {
        if (!TryGetCommandBufferState(ctx, commandBuffer, out _, out _, out var state) || state is null)
        {
            return false;
        }

        lock (state)
            return AppendRecordLocked(ctx, commandBuffer, state, record) == OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static OrbisGen2Result AppendRecordLocked(CpuContext ctx, ulong commandBuffer, CommandBufferState state, ReadOnlySpan<byte> record)
    {
        var length = (ulong)record.Length;
        if (state.Buffer == 0)
            return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        if (state.WriteOffset > state.Size || length > state.Size - state.WriteOffset)
        {
            ReportRefusedCommandBufferRecord(commandBuffer, state, length);
            return OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY;
        }
        if (!ctx.Memory.TryWrite(state.Buffer + state.WriteOffset, record))
            return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;

        state.WriteOffset += length;
        state.CommandCount++;
        if (WriteCommandBufferProgress(ctx, commandBuffer, state))
            return OrbisGen2Result.ORBIS_GEN2_OK;
        state.WriteOffset -= length;
        state.CommandCount--;
        return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    private static int _refusedCommandBufferRecordReports;

    private static void ReportRefusedCommandBufferRecord(ulong commandBuffer, CommandBufferState state, ulong recordSize)
    {
        if (Interlocked.Increment(ref _refusedCommandBufferRecordReports) > 8)
        {
            return;
        }

        var counterWaits = state.CounterCommands.Count(command => command.IsWait);
        var extendedReads = state.ReadFileCommands.Count(command => command.RecordSize == ReadFileRecordSizeExtended);
        var amm = string.Join(',', state.AmmCommands.GroupBy(command => command.Kind).Select(group => $"{group.Key}:{group.Count()}"));
        Console.Error.WriteLine(
            $"[LOADER][WARN] ampr.record_refused cmd=0x{commandBuffer:X16} buffer=0x{state.Buffer:X16} size=0x{state.Size:X} " +
            $"offset=0x{state.WriteOffset:X} record=0x{recordSize:X} commands={state.CommandCount} reads={state.ReadFileCommands.Count} " +
            $"reads_extended={extendedReads} counter_writes={state.CounterCommands.Count - counterWaits} counter_waits={counterWaits} " +
            $"write_address={state.WriteAddressCommands.Count} wait_address={state.WaitAddressCommands.Count} " +
            $"kernel_events={state.KernelEventCommands.Count} amm=[{amm}]");
    }

    private static bool WriteCommandBufferProgress(CpuContext ctx, ulong commandBuffer, CommandBufferState state)
    {
        return state.WriteOffset <= uint.MaxValue &&
               state.CommandCount <= uint.MaxValue &&
               ctx.TryWriteUInt32(commandBuffer + CommandBufferOffsetOffset, (uint)state.WriteOffset) &&
               ctx.TryWriteUInt32(commandBuffer + CommandBufferNumOffset, (uint)state.CommandCount);
    }

    private static bool TryReadUInt32(CpuContext ctx, ulong address, out uint value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(uint)];
        if (!ctx.Memory.TryRead(address, buffer))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        return true;
    }

    private static void TryPreindexApp0()
    {
        if (AmprFileRegistry.IsApp0Indexed)
        {
            return;
        }

        var app0Root = KernelMemoryCompatExports.ResolveGuestPath("$/");
        if (!string.IsNullOrEmpty(app0Root))
        {
            AmprFileRegistry.EnsureApp0Indexed(app0Root);
        }
    }

    private static void TraceAmpr(CpuContext ctx, string operation, ulong commandBuffer, ulong arg0, ulong arg1)
    {
        if (!_traceAmpr)
        {
            return;
        }

        var returnRip = 0UL;
        _ = ctx.TryReadUInt64(ctx[CpuRegister.Rsp], out returnRip);
        Console.Error.WriteLine(
            $"[LOADER][TRACE] ampr.{operation}: cmd=0x{commandBuffer:X16} arg0=0x{arg0:X16} arg1=0x{arg1:X16} ret=0x{returnRip:X16}");
    }

    private static void TraceAmprRead(
        CpuContext ctx,
        ulong commandBuffer,
        uint fileId,
        ulong destination,
        ulong size,
        ulong fileOffset,
        ulong bytesRead,
        string? hostPath,
        int result,
        long ticks = 0)
    {
        if (!_traceAmprReads)
        {
            return;
        }

        var returnRip = 0UL;
        _ = ctx.TryReadUInt64(ctx[CpuRegister.Rsp], out returnRip);
        Console.Error.WriteLine(
            $"[LOADER][TRACE] ampr.read_file: cmd=0x{commandBuffer:X16} id=0x{fileId:X8} dst=0x{destination:X16} size=0x{size:X16} offset=0x{fileOffset:X16} read=0x{bytesRead:X16} result=0x{result:X8} path='{hostPath ?? string.Empty}' ret=0x{returnRip:X16} us={ticks * 1_000_000 / Stopwatch.Frequency}");
    }
}
