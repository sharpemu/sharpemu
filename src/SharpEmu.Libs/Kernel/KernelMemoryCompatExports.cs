// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.FileSystem;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Ampr;
using SharpEmu.Libs.Media;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;
using System.Linq;
using System.Globalization;
using System.Security.Cryptography;
using SharpEmu.HLE.GuestMemory;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelMemoryCompatExports
{
    private const int MaxGuestStringLength = 4096;
    internal const FileShare GuestFileShare = FileShare.ReadWrite | FileShare.Delete;
    private const int WideCharSize = sizeof(ushort);
    private const int MemsetChunkSize = 16 * 1024;
    private static readonly byte[] _zeroChunk = new byte[MemsetChunkSize];
    private const int O_WRONLY = 0x1;
    private const int O_RDWR = 0x2;
    private const int O_APPEND = 0x8;
    private const int O_CREAT = 0x0200;
    private const int O_EXCL = 0x0800;
    private const int KernelReadOnlyFileSystem = unchecked((int)0x8002001E);
    private const int KernelFileAlreadyExists = unchecked((int)0x80020011);
    private const int KernelIsDirectory = unchecked((int)0x80020015);
    private const int O_TRUNC = 0x0400;
    private const int O_DIRECTORY = 0x00020000;
    private const int OrbisKernelMapFixed = 0x0010;
    private const int OrbisKernelMapOpMapDirect = 0;
    private const int OrbisKernelMapOpUnmap = 1;
    private const int OrbisKernelMapOpProtect = 2;
    private const int OrbisKernelMapOpMapFlexible = 3;
    private const int OrbisKernelMapOpTypeProtect = 4;
    private const int OrbisKernelBatchMapEntrySize = 32;
    private const int OrbisKernelBatchMapEntryStartOffset = 0;
    private const int OrbisKernelBatchMapEntryOffsetOffset = 8;
    private const int OrbisKernelBatchMapEntryLengthOffset = 16;
    private const int OrbisKernelBatchMapEntryProtectionOffset = 24;
    private const int OrbisKernelBatchMapEntryTypeOffset = 25;
    private const int OrbisKernelBatchMapEntryOperationOffset = 28;
    private const ulong OrbisPageSize = 0x4000;
    private const int OrbisProtCpuRead = 0x01;
    private const int OrbisProtCpuWrite = 0x02;
    private const int OrbisProtCpuExec = 0x04;
    private const int OrbisProtGpuRead = 0x10;
    private const int OrbisProtGpuWrite = 0x20;
    private const int OrbisProtCpuReadWrite = OrbisProtCpuRead | OrbisProtCpuWrite;
    private const int SeekSet = 0;
    private const int SeekCur = 1;
    private const int SeekEnd = 2;
    private const int OrbisVirtualQueryInfoSize = 72;
    private const int OrbisKernelMaximumNameLength = 32;
    private const uint MemCommit = 0x1000;
    private const uint HostPageNoAccess = 0x01;
    private const uint HostPageReadOnly = 0x02;
    private const uint HostPageReadWrite = 0x04;
    private const uint HostPageWriteCopy = 0x08;
    private const uint HostPageExecute = 0x10;
    private const uint HostPageExecuteRead = 0x20;
    private const uint HostPageExecuteReadWrite = 0x40;
    private const uint HostPageExecuteWriteCopy = 0x80;
    private const uint HostPageGuard = 0x100;
    private const int Enoent = 2;
    private const int Ebadf = 9;
    private const int Eagain = 11;
    private const int Enomem = 12;
    private const int Eacces = 13;
    private const int Efault = 14;
    private const int Einval = 22;
    private const int Erange = 34;
    private const int Struncate = 80;
    private const nuint DefaultLibcHeapAlignment = 16;
    private const ushort KernelStatModeDirectory = 0x41FF;
    private const ushort KernelStatModeRegular = 0x81FF;
    private const int KernelStatSize = 120;
    private const int KernelStatStDevOffset = 0;
    private const int KernelStatStInoOffset = 4;
    private const int KernelStatStModeOffset = 8;
    private const int KernelStatStNlinkOffset = 10;
    private const int KernelStatStUidOffset = 12;
    private const int KernelStatStGidOffset = 16;
    private const int KernelStatStRdevOffset = 20;
    private const int KernelStatStAtimOffset = 24;
    private const int KernelStatStMtimOffset = 40;
    private const int KernelStatStCtimOffset = 56;
    private const int KernelStatStSizeOffset = 72;
    private const int KernelStatStBlocksOffset = 80;
    private const int KernelStatStBlksizeOffset = 88;
    private const int KernelStatStFlagsOffset = 92;
    private const int KernelStatStGenOffset = 96;
    private const int KernelStatStLspareOffset = 100;
    private const int KernelStatStBirthtimOffset = 104;

    private static readonly object _fdGate = new();
    private static readonly Dictionary<int, Stream> _openFiles = new();
    private static readonly Dictionary<int, int> _fileLocks = new();
    private static readonly Dictionary<int, (GuestPipeBuffer Buffer, bool Readable)> _guestPipes = new();
    private static readonly HashSet<int> _randomDeviceDescriptors = new();
    private static readonly Dictionary<int, HostMovieBridge.BinkGuestCompletionShim>
        _binkGuestCompletionShims = new();
    private static readonly Dictionary<int, string> _observedBinkGuestFiles = new();
    private static readonly Dictionary<int, OpenDirectory> _openDirectories = new();
    private static readonly object _libcAllocGate = new();
    private static readonly object _memoryGate = new();
    private static readonly object _ioTraceGate = new();
    private static readonly object _statCacheGate = new();
    private static readonly object _guestMountGate = new();
    private static DirectMemoryAllocationMap _directAllocations = new(GuestMemoryLayout.DirectBytes);
    private static readonly Dictionary<ulong, LibcHeapAllocation> _libcAllocations = new();
    // Keep mappings in address order for range and virtual-memory queries.
    private static readonly MappedRegionTable _mappedRegions = new();
    private static readonly Dictionary<ulong, string> _mappedRegionNames = new();
    private static readonly Dictionary<string, (string Root, bool ReadOnly)> _guestMounts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> _tracedStatResults = new(StringComparer.Ordinal);
    // Both caches memoize host filesystem probe outcomes, so their key
    // equivalence must match the host filesystem's — see HostFsPath. On a
    // case-sensitive host an ignore-case cache aliases distinct paths: a
    // cached miss for "/app0/DATA.BIN" keeps answering NOT_FOUND for
    // "/app0/Data.bin" even though that file exists.
    private static readonly HashSet<string> _negativeStatCache = new(HostFsPath.Comparer);
    private static readonly ConcurrentDictionary<string, ulong> _aprFileSizeCache = new(HostFsPath.Comparer);
    // Mount components already found to exist without being reparse points. Titles resolve
    // every asset path at startup; re-reading each directory's attributes costs seconds.
    private static readonly ConcurrentDictionary<string, byte> _verifiedMountComponents = new(HostFsPath.Comparer);
    private static readonly ConcurrentDictionary<string, string> _fullMountRoots = new(StringComparer.Ordinal);
    private static long _nextFileDescriptor = 2;
    private static string _applicationTitleId = "UNKNOWN";

    internal static string ApplicationTitleId => Volatile.Read(ref _applicationTitleId);

    public static void ConfigureApplicationInfo(string? titleId)
    {
        var value = string.IsNullOrWhiteSpace(titleId) ? "UNKNOWN" : titleId.Trim();
        Span<char> sanitized = value.Length <= 128
            ? stackalloc char[value.Length]
            : new char[value.Length];
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            sanitized[index] = char.IsAsciiLetterOrDigit(character) || character is '-' or '_'
                ? char.ToUpperInvariant(character)
                : '_';
        }

        Volatile.Write(ref _applicationTitleId, new string(sanitized));
    }

    internal static int AllocateGuestFileDescriptor()
    {
        lock (_fdGate)
        {
            return (int)Interlocked.Increment(ref _nextFileDescriptor);
        }
    }

    private static ulong _nextVirtualAddress;
    // Start the address search outside the host memory regions.
    private static readonly ulong DefaultMapSearchBase =
        OperatingSystem.IsWindows() ? 0x1_0000_0000UL : 0x20_0000_0000UL;
    private static ulong _threadAtexitCountCallback;
    private static ulong _threadAtexitReportCallback;
    private static ulong _threadDtorsCallback;
    private static int _nullMemsetRecoveryCount;
    private static int _nonCanonicalMemsetRecoveryCount;
    private static int _inaccessibleMemsetRecoveryCount;
    private static int _hostMemoryWriteFallbackCount;
    private static int _hostMemoryReadFallbackCount;
    private static int _nullWcscpyRecoveryCount;
    private static int _nullStrcasecmpRecoveryCount;
    private static string? _cachedApp0Root;
    private static string? _cachedDownload0Root;
    private static string? _cachedGuestDataRoot;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    private static int _mapFailureReports;

    private static void ReportMapFailure(string reason, ulong address, ulong length, ulong directMemoryStart, ulong flags)
    {
        if (Interlocked.Increment(ref _mapFailureReports) > 16 && !ShouldTraceDirectMemory())
        {
            return;
        }

        var region = VirtualQuery((nint)address, out var info, 0) == 0
            ? "unknown"
            : $"base=0x{info.BaseAddress:X} allocation_base=0x{info.AllocationBase:X} size=0x{info.RegionSize:X} state=0x{info.State:X} type=0x{info.Type:X} protect=0x{info.Protect:X}";
        Console.Error.WriteLine($"[LOADER][WARN] map_direct failed={reason} address=0x{address:X} size=0x{length:X} offset=0x{directMemoryStart:X} " +
            $"flags=0x{flags:X} host_region: {region}");
    }

    private static unsafe nuint VirtualQuery(nint lpAddress, out MemoryBasicInformation lpBuffer, nuint dwLength)
    {
        _ = dwLength;
        var result = HostMemory.Query((void*)lpAddress, out var info);
        lpBuffer = default;
        lpBuffer.BaseAddress = (nint)info.BaseAddress;
        lpBuffer.AllocationBase = (nint)info.AllocationBase;
        lpBuffer.AllocationProtect = info.AllocationProtect;
        lpBuffer.RegionSize = (nuint)info.RegionSize;
        lpBuffer.State = info.State;
        lpBuffer.Protect = info.Protect;
        lpBuffer.Type = info.Type;
        return result;
    }

    private static unsafe bool VirtualProtect(nint lpAddress, nuint dwSize, uint flNewProtect, out uint lpflOldProtect) =>
        HostMemory.Protect((void*)lpAddress, dwSize, flNewProtect, out lpflOldProtect);

    private sealed class OpenDirectory
    {
        public required string Path { get; init; }
        public required string[] Entries { get; init; }
        public int NextIndex { get; set; }
    }

    // An anonymous in-process pipe. The read end waits for bytes until the write
    // end closes; poll() exposes the queued byte count so a guest selector only
    // issues a read when data is there.
    private sealed class GuestPipeBuffer
    {
        private readonly object _gate = new();
        private readonly Queue<byte> _bytes = new();
        private bool _writerClosed;
        private bool _readerClosed;

        public int Available
        {
            get
            {
                lock (_gate)
                {
                    return _bytes.Count;
                }
            }
        }

        public bool WriterClosed
        {
            get
            {
                lock (_gate)
                {
                    return _writerClosed;
                }
            }
        }

        public bool ReaderClosed
        {
            get
            {
                lock (_gate)
                {
                    return _readerClosed;
                }
            }
        }

        public int Read(Span<byte> destination)
        {
            if (destination.IsEmpty)
            {
                return 0;
            }

            lock (_gate)
            {
                while (_bytes.Count == 0 && !_writerClosed)
                {
                    Monitor.Wait(_gate);
                }

                if (_bytes.Count == 0)
                {
                    return 0;
                }

                var count = Math.Min(destination.Length, _bytes.Count);
                for (var i = 0; i < count; i++)
                {
                    destination[i] = _bytes.Dequeue();
                }

                return count;
            }
        }

        public void Write(ReadOnlySpan<byte> source)
        {
            lock (_gate)
            {
                if (_readerClosed)
                {
                    return;
                }

                foreach (var value in source)
                {
                    _bytes.Enqueue(value);
                }

                Monitor.PulseAll(_gate);
            }
        }

        public void CloseWriter()
        {
            lock (_gate)
            {
                _writerClosed = true;
                Monitor.PulseAll(_gate);
            }
        }

        public void CloseReader()
        {
            lock (_gate)
            {
                _readerClosed = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private sealed class GuestPipeStream : Stream
    {
        private readonly GuestPipeBuffer _buffer;
        private readonly bool _readable;

        public GuestPipeStream(GuestPipeBuffer buffer, bool readable)
        {
            _buffer = buffer;
            _readable = readable;
        }

        public override bool CanRead => _readable;

        public override bool CanSeek => false;

        public override bool CanWrite => !_readable;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(Span<byte> buffer) =>
            _readable ? _buffer.Read(buffer) : throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_readable)
            {
                throw new NotSupportedException();
            }

            _buffer.Write(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_readable)
                {
                    _buffer.CloseReader();
                }
                else
                {
                    _buffer.CloseWriter();
                }
            }

            base.Dispose(disposing);
        }
    }

    private enum LibcHeapKind : byte { HostHGlobal, GuestSmall, GuestLarge }

    private readonly record struct LibcHeapAllocation(
        nint BaseAddress,
        nuint Size,
        nuint Alignment,
        nuint Capacity = 0,
        LibcHeapKind Kind = LibcHeapKind.HostHGlobal,
        LibcGuestHeap? Heap = null);
    private readonly record struct MappedRegion(ulong Address, ulong Length, int Protection, bool IsFlexible,
        bool IsDirect, ulong DirectStart, ulong BackingOffset = 0, bool IsReserved = false);
    private readonly record struct BatchMapEntry(ulong Start, ulong Offset, ulong Length, byte Protection, byte Type, int Operation);

    public static void RegisterGuestPathMount(string guestMountPoint, string hostRoot) =>
        RegisterGuestPathMount(guestMountPoint, hostRoot, false);

    public static void RegisterGuestPathMount(string guestMountPoint, string hostRoot, bool readOnly)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(guestMountPoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostRoot);

        var normalizedMountPoint = NormalizeGuestStatCachePath(guestMountPoint);
        if (normalizedMountPoint is null || normalizedMountPoint == "/")
        {
            throw new ArgumentException("Guest mount point must name a directory.", nameof(guestMountPoint));
        }

        var normalizedHostRoot = Path.GetFullPath(hostRoot);
        Directory.CreateDirectory(normalizedHostRoot);
        lock (_guestMountGate)
        {
            _guestMounts[normalizedMountPoint] = (normalizedHostRoot, readOnly ||
                (!_writableApp0 && normalizedMountPoint.Equals("/app0", StringComparison.OrdinalIgnoreCase)));
        }

        InvalidateResolvedGuestPaths();

        lock (_statCacheGate)
        {
            _negativeStatCache.RemoveWhere(path =>
                string.Equals(path, normalizedMountPoint, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(normalizedMountPoint + "/", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Removes a guest mount registered by <see cref="RegisterGuestPathMount"/>.</summary>
    public static bool UnregisterGuestPathMount(string guestMountPoint)
    {
        var normalizedMountPoint = NormalizeGuestStatCachePath(guestMountPoint);
        if (normalizedMountPoint is null)
        {
            return false;
        }

        bool removed;
        lock (_guestMountGate)
        {
            removed = _guestMounts.Remove(normalizedMountPoint);
        }

        if (removed)
        {
            InvalidateResolvedGuestPaths();
        }

        return removed;
    }

    internal static bool TryAllocateHleData(
        CpuContext ctx,
        ulong length,
        ulong alignment,
        out ulong address)
    {
        address = 0;
        if (length == 0 || length > int.MaxValue)
        {
            return false;
        }

        var mappedLength = AlignUp(length, 0x1000UL);
        var effectiveAlignment = Math.Max(alignment, 0x1000UL);
        lock (_memoryGate)
        {
            var desiredAddress = AlignUp(
                _nextVirtualAddress == 0 ? DefaultMapSearchBase : _nextVirtualAddress,
                effectiveAlignment);
            if (!TryReserveGuestVirtualRange(ctx, desiredAddress, mappedLength, OrbisProtCpuReadWrite, effectiveAlignment, out address) ||
                address == 0)
            {
                return false;
            }

            _nextVirtualAddress = Math.Max(_nextVirtualAddress, address + mappedLength);
            ReplaceMappedRegionRangeLocked(new MappedRegion(
                address,
                mappedLength,
                OrbisProtCpuReadWrite,
                IsFlexible: false,
                IsDirect: false,
                DirectStart: 0));
        }

        for (ulong offset = 0; offset < mappedLength;)
        {
            var chunkLength = (int)Math.Min((ulong)_zeroChunk.Length, mappedLength - offset);
            if (!ctx.Memory.TryWrite(address + offset, _zeroChunk.AsSpan(0, chunkLength)))
            {
                return false;
            }

            offset += (ulong)chunkLength;
        }

        return true;
    }

    [SysAbiExport(
        Nid = "8zTFvBIAIN8",
        ExportName = "memset",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Memset(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var value = (byte)(ctx[CpuRegister.Rsi] & 0xFF);
        var length = ctx[CpuRegister.Rdx];
        if (length == 0)
        {
            ctx[CpuRegister.Rax] = destination;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (destination == 0)
        {
            if (length <= 0x20)
            {
                var recoveryIndex = Interlocked.Increment(ref _nullMemsetRecoveryCount);
                if (recoveryIndex <= 8)
                {
                    Console.Error.WriteLine(
                        $"[LOADER][WARNING] memset null-dst recovery#{recoveryIndex}: rip=0x{ctx.Rip:X16} len=0x{length:X} val=0x{value:X2}");
                }

                ctx[CpuRegister.Rax] = 0;
                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }

            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        const ulong CanonicalUserUpper = 0x0000800000000000UL;
        if (destination >= CanonicalUserUpper && length <= 0x40)
        {
            var recoveryIndex = Interlocked.Increment(ref _nonCanonicalMemsetRecoveryCount);
            if (recoveryIndex <= 8)
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARNING] memset non-canonical-dst recovery#{recoveryIndex}: rip=0x{ctx.Rip:X16} dst=0x{destination:X16} len=0x{length:X} val=0x{value:X2}");
            }

            ctx[CpuRegister.Rax] = destination;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        // Only obviously-bogus destinations or absurd sizes are rejected. Large
        // but plausible clears (engines zero multi-hundred-MB resource pools in
        // one call) are allowed; the write loop below clamps to the mapped range
        // if the request runs off the end of a region instead of hard-faulting.
        const ulong MaxSane = 2UL * 1024 * 1024 * 1024;
        if (destination < 0x1000 || destination >= CanonicalUserUpper || length > MaxSane)
        {
            Console.WriteLine("!!! CRITICAL: Bad Memset Call !!!");
            Console.WriteLine($"Called from RIP: 0x{ctx.Rip:X}");
            Console.WriteLine($"dst=0x{destination:X} val=0x{value:X2} len=0x{length:X}");
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        // Rent may hand back a larger array than requested; only the first chunkLength
        // bytes are filled, so the loop must cap at chunkLength rather than chunk.Length.
        var chunkLength = (int)Math.Min(length, (ulong)MemsetChunkSize);
        var chunk = value == 0 ? _zeroChunk : ArrayPool<byte>.Shared.Rent(chunkLength);
        if (value != 0)
        {
            chunk.AsSpan(0, chunkLength).Fill(value);
        }

        try
        {
            var remaining = length;
            var cursor = destination;
            while (remaining > 0)
            {
                var take = (int)Math.Min((ulong)chunkLength, remaining);
                if (!TryWriteCompat(ctx, cursor, chunk.AsSpan(0, take)))
                {
                    // Clamp oversized clears to the valid mapped prefix. Small
                    // inaccessible writes are tolerated for compatibility with
                    // titles that probe optional state during startup.
                    if (length <= 0x40)
                    {
                        var recoveryIndex = Interlocked.Increment(ref _inaccessibleMemsetRecoveryCount);
                        if (recoveryIndex <= 8)
                        {
                            Console.Error.WriteLine(
                                $"[LOADER][WARNING] memset inaccessible-dst recovery#{recoveryIndex}: rip=0x{ctx.Rip:X16} dst=0x{destination:X16} len=0x{length:X} val=0x{value:X2}");
                        }

                        ctx[CpuRegister.Rax] = destination;
                        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
                    }

                    var clampIndex = Interlocked.Increment(ref _inaccessibleMemsetRecoveryCount);
                    if (clampIndex <= 8)
                    {
                        Console.Error.WriteLine(
                            $"[LOADER][WARNING] memset clamped to mapped range#{clampIndex}: rip=0x{ctx.Rip:X16} " +
                            $"dst=0x{destination:X16} len=0x{length:X} written=0x{cursor - destination:X} val=0x{value:X2}");
                    }

                    ctx[CpuRegister.Rax] = destination;
                    return (int)OrbisGen2Result.ORBIS_GEN2_OK;
                }

                cursor += (ulong)take;
                remaining -= (ulong)take;
            }
        }
        finally
        {
            if (value != 0)
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
        }

        ctx[CpuRegister.Rax] = destination;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "j4ViWNHEgww",
        ExportName = "strlen",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strlen(CpuContext ctx)
    {
        if (!TryReadCString(ctx, ctx[CpuRegister.Rdi], 1_048_576, out var bytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)bytes.Length);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "5jNubw4vlAA",
        ExportName = "strnlen",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strnlen(CpuContext ctx)
    {
        var maxLength = ctx[CpuRegister.Rsi];
        if (!TryReadCString(ctx, ctx[CpuRegister.Rdi], maxLength, out var bytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)bytes.Length);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "6eU9xX9oEdQ",
        ExportName = "mbtowc",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Mbtowc(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var source = ctx[CpuRegister.Rsi];
        var available = ctx[CpuRegister.Rdx];

        if (source == 0)
        {
            // UTF-8 has no shift state.
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (available == 0)
        {
            ctx[CpuRegister.Rax] = unchecked((ulong)-1);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        Span<byte> encoded = stackalloc byte[4];
        Span<byte> next = stackalloc byte[1];
        var limit = (int)Math.Min(available, 4UL);
        var read = 0;
        while (read < limit)
        {
            if (!TryReadCompat(ctx, source + (ulong)read, next))
            {
                break;
            }

            encoded[read++] = next[0];
        }

        if (read == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (Rune.DecodeFromUtf8(encoded[..read], out var rune, out var consumed) != OperationStatus.Done ||
            rune.Value > char.MaxValue)
        {
            ctx[CpuRegister.Rax] = unchecked((ulong)-1);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (destination != 0)
        {
            Span<byte> wide = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(wide, (ushort)rune.Value);
            if (!TryWriteCompat(ctx, destination, wide))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        // A NUL character reports zero consumed bytes by definition.
        ctx[CpuRegister.Rax] = rune.Value == 0 ? 0UL : unchecked((ulong)consumed);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "7Psx1DlAyE4",
        ExportName = "getprogname",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Getprogname(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = HleDataSymbols.ProcessNameAddress;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "thsdReD7DNc",
        ExportName = "setprogname",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Setprogname(CpuContext ctx)
    {
        HleDataSymbols.SetProcessNameAddress(ctx[CpuRegister.Rdi]);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "mkawd0NA9ts",
        ExportName = "sysconf",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Sysconf(CpuContext ctx)
    {
        var name = (int)ctx[CpuRegister.Rdi];
        var pageSize = Environment.SystemPageSize;
        long result = name switch
        {
            3 => 100,                                  // _SC_CLK_TCK
            5 => 1024,                                 // _SC_OPEN_MAX
            47 => pageSize,                            // _SC_PAGESIZE
            57 or 58 => Environment.ProcessorCount,    // _SC_NPROCESSORS_CONF/ONLN
            121 => 16L * 1024 * 1024 * 1024 / pageSize, // _SC_PHYS_PAGES
            _ => -1,
        };
        ctx[CpuRegister.Rax] = unchecked((ulong)result);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "kg4x8Prhfxw",
        ExportName = "getuid",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Getuid(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = 1;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "tvpHe5kBO4E",
        ExportName = "geteuid",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Geteuid(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = 1;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "hHlZQUnlxSM",
        ExportName = "getrusage",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Getrusage(CpuContext ctx)
    {
        var usage = ctx[CpuRegister.Rsi];
        if (usage != 0)
        {
            // FreeBSD struct rusage: two timevals followed by fourteen longs.
            Span<byte> empty = stackalloc byte[144];
            empty.Clear();
            if (!TryWriteCompat(ctx, usage, empty))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "oxMp8uPqa+U",
        ExportName = "pthread_set_name_np",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int PthreadSetNameNp(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "LHMrG7e8G78",
        ExportName = "wcsmisc",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Wcslen(CpuContext ctx)
    {
        return WcslenCore(ctx, ctx[CpuRegister.Rdi]);
    }

    [SysAbiExport(
        Nid = "WkkeywLJcgU",
        ExportName = "wcslen",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int WcslenWkkey(CpuContext ctx)
    {
        return WcslenCore(ctx, ctx[CpuRegister.Rdi]);
    }

    private static int WcslenCore(CpuContext ctx, ulong address)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_WIDE"), "1", StringComparison.Ordinal))
        {
            Span<byte> probe = stackalloc byte[32];
            if (TryReadCompat(ctx, address, probe))
            {
                Console.Error.WriteLine(
                    $"[LOADER][TRACE] wcslen probe @0x{address:X16}: {Convert.ToHexString(probe).ToLowerInvariant()}");
            }
            else
            {
                Console.Error.WriteLine($"[LOADER][TRACE] wcslen probe @0x{address:X16}: <unreadable>");
            }
        }

        if (!TryReadWideCString(ctx, address, 1_048_576, out var units))
        {
            Console.Error.WriteLine($"[LOADER][WARN] wcslen: unreadable string at 0x{address:X16}");
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)units.Length);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "Ovb2dSJOAuE",
        ExportName = "strcmp",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strcmp(CpuContext ctx)
    {
        var left = ctx[CpuRegister.Rdi];
        var right = ctx[CpuRegister.Rsi];
        if (!TryCompareStrings(ctx, left, right, limit: ulong.MaxValue, out var compare))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)compare);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "fV2xHER+bKE",
        ExportName = "wcscoll",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Wcscoll(CpuContext ctx)
    {
        return WcscollCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi]);
    }

    [SysAbiExport(
        Nid = "pNtJdE3x49E",
        ExportName = "wcscmp",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Wcscmp(CpuContext ctx)
    {
        return WcscmpCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi]);
    }

    private static int WcscollCore(CpuContext ctx, ulong left, ulong right)
    {
        return WcscmpCore(ctx, left, right);
    }

    private static int WcscmpCore(CpuContext ctx, ulong left, ulong right)
    {
        if (!TryCompareWideStrings(ctx, left, right, limit: ulong.MaxValue, out var compare))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)compare);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "FM5NPnLqBc8",
        ExportName = "wcscpy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int WcscpyFm5(CpuContext ctx)
    {
        return WcscpyCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi]);
    }

    private static int WcscpyCore(CpuContext ctx, ulong destination, ulong source)
    {
        if (source == 0)
        {
            var recoveryIndex = Interlocked.Increment(ref _nullWcscpyRecoveryCount);
            if (recoveryIndex <= 8)
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARNING] wcscpy null-src recovery#{recoveryIndex}: rip=0x{ctx.Rip:X16} dst=0x{destination:X16}");
            }

            if (!TryWriteWideTerminator(ctx, destination))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            ctx[CpuRegister.Rax] = destination;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (!TryReadWideCString(ctx, source, 1_048_576, out var units))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (!TryWriteCompat(ctx, destination, EncodeWideUnitsWithTerminator(units)))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = destination;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "aesyjrHVWy4",
        ExportName = "strncmp",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strncmp(CpuContext ctx)
    {
        var left = ctx[CpuRegister.Rdi];
        var right = ctx[CpuRegister.Rsi];
        var limit = ctx[CpuRegister.Rdx];
        if (!TryCompareStrings(ctx, left, right, limit, out var compare))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)compare);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "0nV21JjYCH8",
        ExportName = "wcsncpy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Wcsncpy(CpuContext ctx)
    {
        return WcsncpyCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi], ctx[CpuRegister.Rdx]);
    }

    [SysAbiExport(
        Nid = "E8wCoUEbfzk",
        ExportName = "wcsncmp",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Wcsncmp(CpuContext ctx)
    {
        return WcsncmpCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi], ctx[CpuRegister.Rdx]);
    }

    private static int WcsncmpCore(CpuContext ctx, ulong left, ulong right, ulong limit)
    {
        if (!TryCompareWideStrings(ctx, left, right, limit, out var compare))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)compare);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "eLdDw6l0-bU",
        ExportName = "snprintf",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Snprintf(CpuContext ctx)
    {
        return SnprintfCore(ctx);
    }

    [SysAbiExport(
        Nid = "Q2V+iqvjgC0",
        ExportName = "vsnprintf",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Vsnprintf(CpuContext ctx)
    {
        return VsnprintfCore(ctx);
    }

    [SysAbiExport(
        Nid = "nJz16JE1txM",
        ExportName = "swprintf",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Swprintf(CpuContext ctx)
    {
        return SwprintfCore(ctx);
    }

    [SysAbiExport(
        Nid = "u0XOsuOmOzc",
        ExportName = "vswprintf",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Vswprintf(CpuContext ctx)
    {
        return VswprintfCore(ctx);
    }

    [SysAbiExport(
        Nid = "Im55VJ-Bekc",
        ExportName = "swprintf_s",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int SwprintfS(CpuContext ctx)
    {
        return SwprintfCore(ctx);
    }

    [SysAbiExport(
        Nid = "oDoV9tyHTbA",
        ExportName = "vswprintf_s",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int VswprintfS(CpuContext ctx)
    {
        return VswprintfCore(ctx);
    }

    [SysAbiExport(
        Nid = "GMpvxPFW924",
        ExportName = "vprintf",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Vprintf(CpuContext ctx)
    {
        var formatAddress = ctx[CpuRegister.Rdi];
        var vaListAddress = ctx[CpuRegister.Rsi];
        if (!TryReadCString(ctx, formatAddress, 1_048_576, out var formatBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var format = Encoding.UTF8.GetString(formatBytes);
        string rendered;
        if (!TryCreateVaListCursor(ctx, vaListAddress, out var vaCursor))
        {
            rendered = format;
        }
        else
        {
            rendered = FormatString(ctx, format, ref vaCursor);
        }

        Console.Write(rendered);
        ctx[CpuRegister.Rax] = unchecked((ulong)Encoding.UTF8.GetByteCount(rendered));
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "kiZSXIWd9vg",
        ExportName = "strcpy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strcpy(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var source = ctx[CpuRegister.Rsi];
        if (!TryReadCString(ctx, source, 1_048_576, out var bytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var payload = new byte[bytes.Length + 1];
        bytes.CopyTo(payload.AsSpan());
        if (!TryWriteCompat(ctx, destination, payload))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = destination;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "6f5f-qx4ucA",
        ExportName = "wcscpy_s",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int WcscpyS(CpuContext ctx)
    {
        return WcscpySCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi], ctx[CpuRegister.Rdx]);
    }

    [SysAbiExport(
        Nid = "6sJWiWSRuqk",
        ExportName = "strncpy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strncpy(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var source = ctx[CpuRegister.Rsi];
        var count = (int)Math.Min(ctx[CpuRegister.Rdx], int.MaxValue);
        if (count < 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var payload = new byte[count];
        Span<byte> one = stackalloc byte[1];
        var copied = 0;
        while (copied < count)
        {
            if (!TryReadCompat(ctx, source + (ulong)copied, one))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            payload[copied] = one[0];
            copied++;
            if (one[0] == 0)
            {
                break;
            }
        }

        if (!TryWriteCompat(ctx, destination, payload))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = destination;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "Slmz4HMpNGs",
        ExportName = "wcsncpy_s",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int WcsncpyS(CpuContext ctx)
    {
        return WcsncpySCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi], ctx[CpuRegister.Rdx], ctx[CpuRegister.Rcx]);
    }

    private static int WcsncpyCore(CpuContext ctx, ulong destination, ulong source, ulong countValue)
    {
        var count = (int)Math.Min(countValue, int.MaxValue);
        if (count < 0 || count > (int.MaxValue / WideCharSize))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var payload = new byte[count * WideCharSize];
        if (count == 0)
        {
            ctx[CpuRegister.Rax] = destination;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        // Keep host-pointer reads page-bounded and copy several UTF-16 code
        // units per validation. Large scratch strings otherwise pay the host
        // address-validation and temporary-buffer cost once per character.
        const int maxReadBytes = 4096;
        var readBuffer = GC.AllocateUninitializedArray<byte>(
            Math.Min(maxReadBytes, payload.Length));
        var copied = 0;
        while (copied < count)
        {
            var sourceAddress = source + ((ulong)copied * WideCharSize);
            if (sourceAddress < source)
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var pageBytesRemaining = maxReadBytes -
                (int)(sourceAddress & (maxReadBytes - 1));
            var remainingBytes = (count - copied) * WideCharSize;
            var readBytes = Math.Min(
                readBuffer.Length,
                Math.Min(pageBytesRemaining, remainingBytes));
            readBytes &= ~(WideCharSize - 1);
            if (readBytes == 0 ||
                !TryReadCompat(ctx, sourceAddress, readBuffer.AsSpan(0, readBytes)))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            for (var offset = 0; offset < readBytes; offset += WideCharSize)
            {
                var unit = BinaryPrimitives.ReadUInt16LittleEndian(
                    readBuffer.AsSpan(offset, WideCharSize));
                if (unit == 0)
                {
                    // payload is zero-initialized, supplying wcsncpy padding.
                    copied = count;
                    break;
                }

                BinaryPrimitives.WriteUInt16LittleEndian(
                    payload.AsSpan((copied * WideCharSize) + offset, WideCharSize),
                    unit);
            }

            if (copied != count)
            {
                copied += readBytes / WideCharSize;
            }
        }

        if (!TryWriteCompat(ctx, destination, payload))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = destination;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "Ezzq78ZgHPs",
        ExportName = "wcschr",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Wcschr(CpuContext ctx)
    {
        return WcschrCore(ctx, ctx[CpuRegister.Rdi], unchecked((ushort)ctx[CpuRegister.Rsi]));
    }

    private static int WcschrCore(CpuContext ctx, ulong address, ushort needle)
    {
        const int maxReadBytes = 4096;
        Span<byte> readBuffer = stackalloc byte[maxReadBytes];
        const ulong maxUnits = 1_048_576;
        for (ulong index = 0; index < maxUnits;)
        {
            var unitAddress = address + (index * WideCharSize);
            if (unitAddress < address)
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var remainingBytes = (maxUnits - index) * WideCharSize;
            var pageBytesRemaining = maxReadBytes -
                (int)(unitAddress & (maxReadBytes - 1));
            var readBytes = (int)Math.Min(
                (ulong)Math.Min(readBuffer.Length, pageBytesRemaining),
                remainingBytes);
            readBytes &= ~(WideCharSize - 1);
            if (readBytes == 0 ||
                !TryReadCompat(ctx, unitAddress, readBuffer[..readBytes]))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            for (var offset = 0; offset < readBytes; offset += WideCharSize)
            {
                var unit = BinaryPrimitives.ReadUInt16LittleEndian(
                    readBuffer.Slice(offset, WideCharSize));
                if (unit == needle)
                {
                    ctx[CpuRegister.Rax] = unitAddress + (ulong)offset;
                    return (int)OrbisGen2Result.ORBIS_GEN2_OK;
                }

                if (unit == 0)
                {
                    ctx[CpuRegister.Rax] = 0;
                    return (int)OrbisGen2Result.ORBIS_GEN2_OK;
                }
            }

            index += (ulong)(readBytes / WideCharSize);
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int WcscpySCore(CpuContext ctx, ulong destination, ulong destinationCount, ulong source)
    {
        if (destination == 0 || destinationCount == 0)
        {
            ctx[CpuRegister.Rax] = Einval;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (source == 0)
        {
            if (!TryZeroWideDestination(ctx, destination, destinationCount))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            ctx[CpuRegister.Rax] = Einval;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        var probeLimit = Math.Min(destinationCount, 1_048_576UL);
        if (!TryReadWideCStringBounded(ctx, source, probeLimit, out var units, out var terminated))
        {
            _ = TryZeroWideDestination(ctx, destination, destinationCount);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (!terminated || (ulong)units.Length + 1 > destinationCount)
        {
            if (!TryZeroWideDestination(ctx, destination, destinationCount))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            ctx[CpuRegister.Rax] = Erange;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (!TryWriteCompat(ctx, destination, EncodeWideUnitsWithTerminator(units)))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int WcsncpySCore(CpuContext ctx, ulong destination, ulong destinationCount, ulong source, ulong count)
    {
        if (destination == 0 || destinationCount == 0)
        {
            ctx[CpuRegister.Rax] = Einval;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (source == 0)
        {
            if (!TryZeroWideDestination(ctx, destination, destinationCount))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            ctx[CpuRegister.Rax] = Einval;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (count == 0)
        {
            if (!TryWriteWideTerminator(ctx, destination))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (count == ulong.MaxValue)
        {
            var copyLimit = Math.Min(destinationCount - 1, 1_048_576UL);
            if (!TryReadWideCStringBounded(ctx, source, copyLimit, out var truncatedUnits, out var terminated))
            {
                _ = TryZeroWideDestination(ctx, destination, destinationCount);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (!TryWriteCompat(ctx, destination, EncodeWideUnitsWithTerminator(truncatedUnits)))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            ctx[CpuRegister.Rax] = terminated ? 0UL : Struncate;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        var boundedCount = Math.Min(count, 1_048_576UL);
        if (!TryReadWideCStringBounded(ctx, source, boundedCount, out var units, out var sourceTerminated))
        {
            _ = TryZeroWideDestination(ctx, destination, destinationCount);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var requiredUnits = sourceTerminated ? (ulong)units.Length + 1 : boundedCount + 1;
        if (requiredUnits > destinationCount)
        {
            if (!TryZeroWideDestination(ctx, destination, destinationCount))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            ctx[CpuRegister.Rax] = Erange;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (!TryWriteCompat(ctx, destination, EncodeWideUnitsWithTerminator(units)))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "Q3VBxCXhUHs",
        ExportName = "memcpy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Memcpy(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var source = ctx[CpuRegister.Rsi];
        var count = (int)Math.Min(ctx[CpuRegister.Rdx], int.MaxValue);
        if (count < 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (count > 0 && !ctx.Memory.TryCopy(destination, source, (ulong)count))
        {
            var payload = GC.AllocateUninitializedArray<byte>(count);
            if (!TryReadCompat(ctx, source, payload) || !TryWriteCompat(ctx, destination, payload))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        ctx[CpuRegister.Rax] = destination;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "+P6FRGH4LfA",
        ExportName = "memmove",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Memmove(CpuContext ctx)
    {
        return Memcpy(ctx);
    }

    [SysAbiExport(
        Nid = "gQX+4GDQjpM",
        ExportName = "malloc",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Malloc(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] =
            TryAllocateLibcHeap(ctx, ctx[CpuRegister.Rdi], DefaultLibcHeapAlignment, zeroFill: false, out var address)
                ? address
                : 0;
        TraceLibcAllocation(
            ctx,
            "malloc",
            size: ctx[CpuRegister.Rdi],
            alignment: DefaultLibcHeapAlignment,
            resultAddress: ctx[CpuRegister.Rax]);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "tIhsqj0qsFE",
        ExportName = "free",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Free(CpuContext ctx)
    {
        FreeLibcHeap(ctx[CpuRegister.Rdi]);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // Values the console puts in a title's environment. A name the layer does
    // not set is reported as unset, as a console without it would. The user adds
    // values with SHARPEMU_GUEST_ENV ("NAME=VALUE;NAME2=VALUE2").
    private static readonly Lazy<Dictionary<string, string>> GuestEnvironment = new(
        () => ParseGuestEnvironment(Environment.GetEnvironmentVariable("SHARPEMU_GUEST_ENV")),
        LazyThreadSafetyMode.ExecutionAndPublication);

    // Guest copies of the values getenv handed out, one per name: a title keeps
    // the pointer, and some ask again every frame.
    private static readonly ConcurrentDictionary<string, ulong> GuestEnvironmentPointers = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> GuestEnvironmentMisses = new(StringComparer.Ordinal);
    private static readonly object GuestEnvironmentLock = new();

    internal static Dictionary<string, string> ParseGuestEnvironment(string? listed)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(listed))
        {
            return values;
        }

        foreach (var entry in listed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = entry.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var name = entry[..separator].Trim();
            if (name.Length != 0)
            {
                values[name] = entry[(separator + 1)..];
            }
        }

        return values;
    }

    [SysAbiExport(
        Nid = "smbQukfxYJM",
        ExportName = "getenv",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Getenv(CpuContext ctx)
    {
        if (!TryReadNullTerminatedUtf8(ctx, ctx[CpuRegister.Rdi], MaxGuestStringLength, out var name))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = name.Length == 0 ? 0 : ResolveGuestEnvironment(ctx, name);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static ulong ResolveGuestEnvironment(CpuContext ctx, string name)
    {
        if (GuestEnvironmentPointers.TryGetValue(name, out var cached))
        {
            return cached;
        }

        string? value;
        lock (GuestEnvironmentLock)
        {
            GuestEnvironment.Value.TryGetValue(name, out value);
        }

        if (value is null)
        {
            if (GuestEnvironmentMisses.TryAdd(name, 0))
            {
                Console.Error.WriteLine($"[LOADER][INFO] getenv: no value for '{name}'");
            }

            return 0;
        }

        if (GuestEnvironmentMisses.TryAdd(name, 0))
        {
            Console.Error.WriteLine($"[LOADER][INFO] getenv: '{name}' is set");
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        var payload = new byte[bytes.Length + 1];
        bytes.CopyTo(payload, 0);
        if (!TryAllocateLibcHeap(ctx, (ulong)payload.Length, DefaultLibcHeapAlignment, zeroFill: false, out var address) ||
            !TryWriteCompat(ctx, address, payload))
        {
            return 0;
        }

        GuestEnvironmentPointers[name] = address;
        return address;
    }

    // POSIX setenv(3): titles seed their environment before the first getenv
    // (Qt reads QT_* names), so the HLE store getenv serves is also writable.
    [SysAbiExport(
        Nid = "M4YYbSFfJ8g",
        ExportName = "setenv",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "LibcInternal")]
    public static int Setenv(CpuContext ctx)
    {
        if (!TryReadNullTerminatedUtf8(ctx, ctx[CpuRegister.Rdi], MaxGuestStringLength, out var name) ||
            !TryReadNullTerminatedUtf8(ctx, ctx[CpuRegister.Rsi], MaxGuestStringLength, out var value))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (!IsValidEnvironmentName(name))
        {
            return SetEnvironmentError(ctx, Einval);
        }

        var overwrite = ctx[CpuRegister.Rdx] != 0;
        var updated = false;
        lock (GuestEnvironmentLock)
        {
            var environment = GuestEnvironment.Value;
            if (overwrite || !environment.ContainsKey(name))
            {
                environment[name] = value;
                updated = true;
            }
        }

        if (updated)
        {
            InvalidateGuestEnvironmentCache(name);
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "CRJcH8CnPSI",
        ExportName = "unsetenv",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "LibcInternal")]
    public static int Unsetenv(CpuContext ctx)
    {
        if (!TryReadNullTerminatedUtf8(ctx, ctx[CpuRegister.Rdi], MaxGuestStringLength, out var name))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (!IsValidEnvironmentName(name))
        {
            return SetEnvironmentError(ctx, Einval);
        }

        lock (GuestEnvironmentLock)
        {
            GuestEnvironment.Value.Remove(name);
        }

        InvalidateGuestEnvironmentCache(name);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // putenv("NAME=VALUE") replaces the value; the byte-for-byte variant without
    // '=' removes the name, as POSIX specifies.
    [SysAbiExport(
        Nid = "t1ytXodWUH0",
        ExportName = "putenv",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "LibcInternal")]
    public static int Putenv(CpuContext ctx)
    {
        if (!TryReadNullTerminatedUtf8(ctx, ctx[CpuRegister.Rdi], MaxGuestStringLength, out var entry))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var separator = entry.IndexOf('=');
        if (separator == 0 || entry.Length == 0)
        {
            return SetEnvironmentError(ctx, Einval);
        }

        var name = separator < 0 ? entry : entry[..separator];
        lock (GuestEnvironmentLock)
        {
            if (separator < 0)
            {
                GuestEnvironment.Value.Remove(name);
            }
            else
            {
                GuestEnvironment.Value[name] = entry[(separator + 1)..];
            }
        }

        InvalidateGuestEnvironmentCache(name);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static bool IsValidEnvironmentName(string name) =>
        name.Length != 0 && name.IndexOf('=') < 0;

    private static int SetEnvironmentError(CpuContext ctx, int errno)
    {
        KernelRuntimeCompatExports.TrySetErrno(ctx, errno);
        ctx[CpuRegister.Rax] = ulong.MaxValue;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static void InvalidateGuestEnvironmentCache(string name)
    {
        GuestEnvironmentPointers.TryRemove(name, out _);
        GuestEnvironmentMisses.TryRemove(name, out _);
    }

    // POSIX strdup(3)/strndup(3): copy a guest C string into the libc heap so a
    // later free() releases it. An unreadable string or a full heap is NULL,
    // which is the contract callers branch on (RADV's config parser aborts when
    // a duplication fails).
    [SysAbiExport(
        Nid = "g7zzzLDYGw0",
        ExportName = "strdup",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strdup(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = TryReadCString(ctx, ctx[CpuRegister.Rdi], 1_048_576, out var bytes)
            ? AllocateGuestStringCopy(ctx, bytes)
            : 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "XGnuIBmEmyk",
        ExportName = "strndup",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strndup(CpuContext ctx)
    {
        var limit = Math.Min(ctx[CpuRegister.Rsi], 1_048_576UL);
        ctx[CpuRegister.Rax] = TryReadCString(ctx, ctx[CpuRegister.Rdi], limit, out var bytes)
            ? AllocateGuestStringCopy(ctx, bytes)
            : 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static ulong AllocateGuestStringCopy(CpuContext ctx, byte[] bytes)
    {
        var payload = new byte[bytes.Length + 1];
        bytes.CopyTo(payload, 0);
        return TryAllocateLibcHeap(
                   ctx,
                   (ulong)payload.Length,
                   DefaultLibcHeapAlignment,
                   zeroFill: false,
                   out var address) &&
               TryWriteCompat(ctx, address, payload)
            ? address
            : 0;
    }

    [SysAbiExport(
        Nid = "2X5agFjKxMc",
        ExportName = "calloc",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Calloc(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] =
            TryMultiplyAllocationSize(ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi], out var totalSize) &&
            TryAllocateLibcHeapCore(ctx, totalSize, DefaultLibcHeapAlignment, zeroFill: true, out var address)
                ? address
                : 0;
        TraceLibcAllocation(
            ctx,
            "calloc",
            size: ctx[CpuRegister.Rdi],
            count: ctx[CpuRegister.Rsi],
            alignment: DefaultLibcHeapAlignment,
            resultAddress: ctx[CpuRegister.Rax]);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "Y7aJ1uydPMo",
        ExportName = "realloc",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Realloc(CpuContext ctx)
    {
        var existingAddress = ctx[CpuRegister.Rdi];
        var requestedSize = ctx[CpuRegister.Rsi];

        if (existingAddress == 0)
        {
            ctx[CpuRegister.Rax] =
                TryAllocateLibcHeap(ctx, requestedSize, DefaultLibcHeapAlignment, zeroFill: false, out var freshAddress)
                    ? freshAddress
                    : 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (requestedSize == 0)
        {
            FreeLibcHeap(existingAddress);
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        ctx[CpuRegister.Rax] =
            TryReallocateLibcHeap(ctx, existingAddress, requestedSize, out var resizedAddress)
                ? resizedAddress
                : 0;
        TraceLibcAllocation(
            ctx,
            "realloc",
            size: requestedSize,
            existingAddress: existingAddress,
            resultAddress: ctx[CpuRegister.Rax]);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "Ujf3KzMvRmI",
        ExportName = "memalign",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Memalign(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] =
            TryAllocateAlignedLibcHeap(
                ctx,
                alignmentValue: ctx[CpuRegister.Rdi],
                requestedSize: ctx[CpuRegister.Rsi],
                requireSizeMultiple: false,
                out var address)
                ? address
                : 0;
        TraceLibcAllocation(
            ctx,
            "memalign",
            size: ctx[CpuRegister.Rsi],
            alignment: ctx[CpuRegister.Rdi],
            resultAddress: ctx[CpuRegister.Rax]);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "2Btkg8k24Zg",
        ExportName = "aligned_alloc",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int AlignedAlloc(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] =
            TryAllocateAlignedLibcHeap(
                ctx,
                alignmentValue: ctx[CpuRegister.Rdi],
                requestedSize: ctx[CpuRegister.Rsi],
                requireSizeMultiple: true,
                out var address)
                ? address
                : 0;
        TraceLibcAllocation(
            ctx,
            "aligned_alloc",
            size: ctx[CpuRegister.Rsi],
            alignment: ctx[CpuRegister.Rdi],
            resultAddress: ctx[CpuRegister.Rax]);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "cVSk9y8URbc",
        ExportName = "posix_memalign",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int PosixMemalign(CpuContext ctx)
    {
        var outPointerAddress = ctx[CpuRegister.Rdi];
        if (outPointerAddress == 0)
        {
            ctx[CpuRegister.Rax] = Einval;
            TraceLibcAllocation(
                ctx,
                "posix_memalign",
                size: ctx[CpuRegister.Rdx],
                alignment: ctx[CpuRegister.Rsi],
                existingAddress: outPointerAddress,
                resultAddress: 0,
                errorCode: Einval);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (!TryValidateAlignedAllocation(
                ctx[CpuRegister.Rsi],
                ctx[CpuRegister.Rdx],
                requireSizeMultiple: false,
                requirePointerSizedAlignment: true,
                out var alignment,
                out var requestedSize))
        {
            _ = TryWriteUInt64Compat(ctx, outPointerAddress, 0);
            ctx[CpuRegister.Rax] = Einval;
            TraceLibcAllocation(
                ctx,
                "posix_memalign",
                size: ctx[CpuRegister.Rdx],
                alignment: ctx[CpuRegister.Rsi],
                existingAddress: outPointerAddress,
                resultAddress: 0,
                errorCode: Einval);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (!TryAllocateLibcHeapCore(ctx, requestedSize, alignment, zeroFill: false, out var address))
        {
            _ = TryWriteUInt64Compat(ctx, outPointerAddress, 0);
            ctx[CpuRegister.Rax] = Enomem;
            TraceLibcAllocation(
                ctx,
                "posix_memalign",
                size: requestedSize,
                alignment: alignment,
                existingAddress: outPointerAddress,
                resultAddress: 0,
                errorCode: Enomem);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (!TryWriteUInt64Compat(ctx, outPointerAddress, address))
        {
            FreeLibcHeap(address);
            ctx[CpuRegister.Rax] = Einval;
            TraceLibcAllocation(
                ctx,
                "posix_memalign",
                size: requestedSize,
                alignment: alignment,
                existingAddress: outPointerAddress,
                resultAddress: 0,
                errorCode: Einval);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        ctx[CpuRegister.Rax] = 0;
        TraceLibcAllocation(
            ctx,
            "posix_memalign",
            size: requestedSize,
            alignment: alignment,
            existingAddress: outPointerAddress,
            resultAddress: address);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "DfivPArhucg",
        ExportName = "memcmp",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Memcmp(CpuContext ctx)
    {
        var left = ctx[CpuRegister.Rdi];
        var right = ctx[CpuRegister.Rsi];
        var count = (int)Math.Min(ctx[CpuRegister.Rdx], int.MaxValue);
        if (count < 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        Span<byte> leftByte = stackalloc byte[1];
        Span<byte> rightByte = stackalloc byte[1];
        for (var i = 0; i < count; i++)
        {
            if (!TryReadCompat(ctx, left + (ulong)i, leftByte) ||
                !TryReadCompat(ctx, right + (ulong)i, rightByte))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var diff = leftByte[0] - rightByte[0];
            if (diff != 0)
            {
                ctx[CpuRegister.Rax] = unchecked((ulong)diff);
                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "QrZZdJ8XsX0",
        ExportName = "fputs",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Fputs(CpuContext ctx)
    {
        var textAddress = ctx[CpuRegister.Rdi];
        var stream = ctx[CpuRegister.Rsi];
        if (textAddress == 0)
        {
            ctx[CpuRegister.Rax] = unchecked((ulong)(-1L));
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryReadNullTerminatedUtf8(ctx, textAddress, MaxGuestStringLength, out var text))
        {
            ctx[CpuRegister.Rax] = unchecked((ulong)(-1L));
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (stream == 0)
        {
            Console.Error.Write(text);
            Console.Error.Flush();
        }
        else
        {
            Console.Out.Write(text);
            Console.Out.Flush();
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)text.Length);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "6c3rCVE-fTU",
        ExportName = "_open",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelOpenUnderscore(CpuContext ctx) => PosixOpen(ctx);

    internal static int KernelOpenCore(CpuContext ctx)
    {
        var pathAddress = ctx[CpuRegister.Rdi];
        var flags = unchecked((int)ctx[CpuRegister.Rsi]);
        // Not migratable to [GuestCString]: the local reader's TryReadCompat host-memory
        // fallback recovers paths in loader-mapped regions that ctx.Memory cannot see.
        if (!TryReadNullTerminatedUtf8(ctx, pathAddress, MaxGuestStringLength, out var guestPath))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (IsRandomDevicePath(guestPath) && (flags & O_DIRECTORY) == 0)
        {
            var randomFd = (int)Interlocked.Increment(ref _nextFileDescriptor);
            lock (_fdGate)
            {
                _randomDeviceDescriptors.Add(randomFd);
            }

            LogOpenTrace($"_open random-device path='{guestPath}' flags=0x{flags:X8} fd={randomFd}");
            ctx[CpuRegister.Rax] = unchecked((ulong)randomFd);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        var hostPath = ResolveGuestPath(guestPath, out var readOnly);
        var access = ResolveOpenAccess(flags);
        var mode = ResolveOpenMode(flags, access);
        // A denied path (empty host path) must not reach FileStream, which would
        // throw an ArgumentException the catch below does not cover.
        if (string.IsNullOrEmpty(hostPath))
        {
            LogOpenTrace($"_open denied path='{guestPath}' flags=0x{flags:X8}");
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }
        try
        {
            if (readOnly && IsMutatingOpen(flags))
            {
                var exists = HostDirectoryExists(hostPath) || HostFileExists(hostPath);
                if (!exists && (flags & O_CREAT) == 0)
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
                if (exists && (flags & (O_CREAT | O_EXCL)) == (O_CREAT | O_EXCL))
                    return KernelFileAlreadyExists;
                if (!exists || access != FileAccess.Read || (flags & O_TRUNC) != 0)
                    return KernelReadOnlyFileSystem;

                flags &= ~(O_CREAT | O_APPEND);
                mode = FileMode.Open;
            }

            if (access == FileAccess.Read && HostMovieBridge.IsSelfDecodedMovie(hostPath))
            {
                App0Archive.Extract(hostPath);
            }

            if (HostMovieBridge.ShouldSkipGuestMovie(hostPath))
            {
                LogOpenTrace(
                    "_open bink-skip path='" + guestPath + "' host='" + hostPath +
                    "' flags=0x" + flags.ToString("X8"));
                Console.Error.WriteLine(
                    "[LOADER][INFO] Skipping Bink movie without a decoder: " +
                    Path.GetFileName(hostPath));
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
            }

            HostMovieBridge.BinkGuestCompletionShim binkCompletionShim = default;
            var observedBinkMovie = false;
            var useBinkCompletionShim = access == FileAccess.Read &&
                HostMovieBridge.TryTakeOverGuestMovie(
                    hostPath,
                    out binkCompletionShim,
                    out observedBinkMovie);

            var wantsDirectory = (flags & O_DIRECTORY) != 0;
            if (wantsDirectory || HostDirectoryExists(hostPath))
            {
                if (!HostDirectoryExists(hostPath))
                {
                    LogOpenTrace($"_open miss path='{guestPath}' host='{hostPath}' flags=0x{flags:X8} directory=1");
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
                }

                if (access != FileAccess.Read || (flags & (O_CREAT | O_TRUNC | O_APPEND)) != 0)
                {
                    LogOpenTrace($"_open invalid-dir path='{guestPath}' host='{hostPath}' flags=0x{flags:X8}");
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
                }

                var directoryFd = (int)Interlocked.Increment(ref _nextFileDescriptor);
                lock (_fdGate)
                {
                    _openDirectories[directoryFd] = new OpenDirectory
                    {
                        Path = hostPath,
                        Entries = EnumerateDirectoryEntries(hostPath),
                        NextIndex = 0
                    };
                }

                LogOpenTrace($"_open dir path='{guestPath}' host='{hostPath}' flags=0x{flags:X8} fd={directoryFd}");
                ctx[CpuRegister.Rax] = unchecked((ulong)directoryFd);
                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }

            Stream stream;
            if (access == FileAccess.Read && !IsMutatingOpen(flags) && !File.Exists(hostPath) &&
                App0Archive.OpenRead(hostPath) is { } archived)
            {
                stream = archived;
            }
            else
            {
                EnsureOpenParentDirectoryExists(guestPath, hostPath, flags);
                stream = new FileStream(hostPath, mode, access, GuestFileShare);
            }

            if ((flags & O_APPEND) != 0)
            {
                stream.Seek(0, SeekOrigin.End);
            }

            var fd = (int)Interlocked.Increment(ref _nextFileDescriptor);
            lock (_fdGate)
            {
                _openFiles[fd] = stream;
                if (useBinkCompletionShim)
                {
                    _binkGuestCompletionShims[fd] = binkCompletionShim;
                }
                if (observedBinkMovie)
                {
                    _observedBinkGuestFiles[fd] = hostPath;
                }
            }

            if (useBinkCompletionShim)
            {
                LogOpenTrace(
                    "_open bink-host-shim path='" + guestPath + "' host='" + hostPath +
                    "' flags=0x" + flags.ToString("X8") + " fd=" + fd);
            }

            if (IsMutatingOpen(flags))
            {
                InvalidateNegativeStatCacheForPathAndAncestors(guestPath);
                InvalidateAprFileSizeCache(hostPath);
            }

            LogOpenTrace($"_open file path='{guestPath}' host='{hostPath}' flags=0x{flags:X8} fd={fd}");
            ctx[CpuRegister.Rax] = unchecked((ulong)fd);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ex is UnauthorizedAccessException)
            {
                SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(hostPath);
            }

            LogOpenTrace($"_open fail path='{guestPath}' host='{hostPath}' flags=0x{flags:X8} ex={ex.GetType().Name}: {ex.Message}");
            return ex is UnauthorizedAccessException
                ? (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT
                : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }
    }

    [SysAbiExport(
        Nid = "NNtFaKJbPt0",
        ExportName = "_close",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelCloseUnderscore(CpuContext ctx) => KernelCloseCore(ctx, unchecked((int)ctx[CpuRegister.Rdi]));

    [SysAbiExport(
        Nid = "bY-PO6JhzhQ",
        ExportName = "close",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixClose(CpuContext ctx)
    {
        var result = KernelCloseCore(ctx, unchecked((int)ctx[CpuRegister.Rdi]));
        return result == (int)OrbisGen2Result.ORBIS_GEN2_OK
            ? 0
            : PosixFailure(ctx, result, notFoundErrno: Ebadf);
    }

    [SysAbiExport(
        Nid = "UK2Tl2DWUns",
        ExportName = "sceKernelClose",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelClose(CpuContext ctx) => KernelCloseCore(ctx, unchecked((int)ctx[CpuRegister.Rdi]));

    [SysAbiExport(
        Nid = "eV9wAD2riIA",
        ExportName = "sceKernelStat",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelStat(CpuContext ctx)
    {
        var pathAddress = ctx[CpuRegister.Rdi];
        var statAddress = ctx[CpuRegister.Rsi];
        if (pathAddress == 0 || statAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryReadNullTerminatedUtf8(ctx, pathAddress, MaxGuestStringLength, out var guestPath))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var hostPath = ResolveGuestPath(guestPath);
        var statCacheKey = GetNegativeStatCacheKey(guestPath);
        if (statCacheKey is not null && IsNegativeStatCached(statCacheKey))
        {
            LogUniqueStatTrace(guestPath, hostPath, found: false);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        if (!TryWriteHostPathStat(ctx, statAddress, hostPath))
        {
            if (statCacheKey is not null)
            {
                AddNegativeStatCache(statCacheKey);
            }

            LogUniqueStatTrace(guestPath, hostPath, found: false);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        if (statCacheKey is not null)
        {
            RemoveNegativeStatCache(statCacheKey);
        }

        LogUniqueStatTrace(guestPath, hostPath, found: true);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // Translates a failed raw Orbis kernel result into the libc/POSIX ABI:
    // return -1 with errno set. The raw sceKernel* implementations report the
    // 0x8002xxxx sentinel through the return value, but the POSIX-named exports
    // (open/fstat/close/read/write/stat) are called by libc code that expects a
    // negative result on failure. Leaking the raw sentinel makes callers store
    // it as a "valid" fd or handle and later dereference it - the null-pointer
    // access violation seen when Unity's IL2CPP file layer probes an absent
    // il2cpp.usym. fd-based calls pass notFoundErrno=Ebadf; path-based calls
    // leave the Enoent default.
    private static int PosixFailure(CpuContext ctx, int orbisResult, int notFoundErrno = Enoent)
    {
        var errno = orbisResult switch
        {
            (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT => Einval,
            (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT => Efault,
            (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED => Eacces,
            KernelReadOnlyFileSystem => 30,
            KernelFileAlreadyExists => 17,
            KernelIsDirectory => 21,
            _ => notFoundErrno,
        };
        KernelRuntimeCompatExports.TrySetErrno(ctx, errno);
        ctx[CpuRegister.Rax] = ulong.MaxValue;
        return -1;
    }

    [SysAbiExport(
        Nid = "E6ao34wPw+U",
        ExportName = "stat",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int PosixStat(CpuContext ctx)
    {
        var result = KernelStat(ctx);
        return result == (int)OrbisGen2Result.ORBIS_GEN2_OK
            ? 0
            : PosixFailure(ctx, result);
    }

    // POSIX open(2): translates a failed raw open into -1/errno. On success
    // KernelOpenCore already writes the fd into RAX (the import bridge
    // prefers a written RAX over the return value), so returning 0 is correct.
    public static int PosixOpen(CpuContext ctx)
    {
        var result = KernelOpenCore(ctx);
        return result == (int)OrbisGen2Result.ORBIS_GEN2_OK
            ? 0
            : PosixFailure(ctx, result);
    }

    // POSIX fstat(2): a bad fd maps to EBADF rather than the path-oriented ENOENT.
    public static int PosixFstat(CpuContext ctx)
    {
        var result = KernelFstat(ctx);
        return result == (int)OrbisGen2Result.ORBIS_GEN2_OK
            ? 0
            : PosixFailure(ctx, result, notFoundErrno: Ebadf);
    }

    [SysAbiExport(
        Nid = "gEpBkcwxUjw",
        ExportName = "sceKernelAprResolveFilepathsToIdsAndFileSizes",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelAprResolveFilepathsToIdsAndFileSizes(CpuContext ctx)
    {
        var pathListAddress = ctx[CpuRegister.Rdi];
        var count = ctx[CpuRegister.Rsi];
        var idsAddress = ctx[CpuRegister.Rdx];
        var sizesAddress = ctx[CpuRegister.Rcx];
        var errorIndexAddress = ctx[CpuRegister.R8];
        if (pathListAddress == 0 || count == 0 || sizesAddress == 0 || count > 1024)
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, Einval);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        for (ulong i = 0; i < count; i++)
        {
            if (idsAddress != 0 &&
                !TryWriteUInt32Compat(ctx, idsAddress + (i * sizeof(uint)), uint.MaxValue))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (!TryResolveAprFilepath(ctx, pathListAddress, i, out var guestPath))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var hostPath = ResolveGuestPath(guestPath);
            if (!TryGetAprFileSize(hostPath, out var fileSize))
            {
                // Stop at the first miss and report its index.
                // The caller can then use its normal file-open fallback.
                Console.Error.WriteLine(
                    $"[LOADER][WARN] sceKernelAprResolveFilepathsToIdsAndFileSizes: '{guestPath}' -> '{hostPath}' not found (index {i} of {count})");
                if (sizesAddress != 0 &&
                    !TryWriteUInt64Compat(ctx, sizesAddress + (i * sizeof(ulong)), 0))
                {
                    KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                if (errorIndexAddress != 0 &&
                    !TryWriteUInt32Compat(ctx, errorIndexAddress, (uint)i))
                {
                    KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                KernelRuntimeCompatExports.TrySetErrno(ctx, 2); // ENOENT
                ctx[CpuRegister.Rax] = ulong.MaxValue;
                return -1;
            }

            var fileId = AmprFileRegistry.RegisterAprResolvedPath(guestPath, hostPath);
            if (_logIo)
            {
                LogIoTrace("apr_resolve", guestPath, $"host='{hostPath}' index={i} count={count} id=0x{fileId:X8} size={fileSize}");
            }

            if (idsAddress != 0 &&
                !TryWriteUInt32Compat(ctx, idsAddress + (i * sizeof(uint)), fileId))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (!TryWriteUInt64Compat(ctx, sizesAddress + (i * sizeof(ulong)), fileSize))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }


    // WithPrefix sibling of sceKernelAprResolveFilepathsToIdsAndFileSizes.
    // Resource streamers resolve relative asset paths against a shared directory
    // prefix. Without HLE, every call returned the generic NOT_FOUND sentinel
    // and no asset received a real file id/size. Signature inferred from
    // observed guest registers (rdi=prefix, rsi=path list, rdx=count, rcx=ids,
    // r8=sizes, r9=error index): the no-prefix sibling's args shifted right by
    // one with a leading `const char* prefix`.
    [SysAbiExport(
        Nid = "w5fcCG+t31g",
        ExportName = "sceKernelAprResolveFilepathsWithPrefixToIdsAndFileSizes",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelAprResolveFilepathsWithPrefixToIdsAndFileSizes(CpuContext ctx)
    {
        var prefixAddress = ctx[CpuRegister.Rdi];
        var pathListAddress = ctx[CpuRegister.Rsi];
        var count = ctx[CpuRegister.Rdx];
        var idsAddress = ctx[CpuRegister.Rcx];
        var sizesAddress = ctx[CpuRegister.R8];
        var errorIndexAddress = ctx[CpuRegister.R9];
        if (pathListAddress == 0 || count == 0 || sizesAddress == 0 || count > 1024)
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, Einval);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var prefix = string.Empty;
        if (prefixAddress != 0)
        {
            _ = TryReadNullTerminatedUtf8(ctx, prefixAddress, MaxGuestStringLength, out prefix);
        }

        for (ulong i = 0; i < count; i++)
        {
            if (idsAddress != 0 &&
                !TryWriteUInt32Compat(ctx, idsAddress + (i * sizeof(uint)), uint.MaxValue))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (!TryResolveAprFilepath(ctx, pathListAddress, i, out var relativePath))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var guestPath = CombineAprPrefixedPath(prefix, relativePath);
            var hostPath = ResolveGuestPath(guestPath);
            if (!TryGetAprFileSize(hostPath, out var fileSize))
            {
                LogIoTrace("apr_resolve_with_prefix", guestPath, $"host='{hostPath}' index={i} count={count} result=not_found");
                if (sizesAddress != 0 &&
                    !TryWriteUInt64Compat(ctx, sizesAddress + (i * sizeof(ulong)), 0))
                {
                    KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                if (errorIndexAddress != 0 &&
                    !TryWriteUInt32Compat(ctx, errorIndexAddress, (uint)i))
                {
                    KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                KernelRuntimeCompatExports.TrySetErrno(ctx, 2); // ENOENT
                ctx[CpuRegister.Rax] = ulong.MaxValue;
                return -1;
            }

            var fileId = AmprFileRegistry.RegisterAprResolvedPath(guestPath, hostPath);
            LogIoTrace("apr_resolve_with_prefix", guestPath, $"host='{hostPath}' index={i} count={count} id=0x{fileId:X8} size={fileSize}");

            if (idsAddress != 0 &&
                !TryWriteUInt32Compat(ctx, idsAddress + (i * sizeof(uint)), fileId))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (!TryWriteUInt64Compat(ctx, sizesAddress + (i * sizeof(ulong)), fileSize))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // ForEach variant of the with-prefix resolver: (prefix, paths, count, ids,
    // sizes, results). Unlike the with-prefix resolver it does not stop at the
    // first miss: r9 is a per-path int32 results[] array that receives 0 or the
    // kernel error for each path, and the return value is the number of paths
    // that resolved.
    [SysAbiExport(
        Nid = "C+Khtbbx2g8",
        ExportName = "sceKernelAprResolveFilepathsWithPrefixToIdsAndFileSizesForEach",
        Target = Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelAprResolveFilepathsWithPrefixToIdsAndFileSizesForEach(CpuContext ctx)
    {
        var prefixAddress = ctx[CpuRegister.Rdi];
        var pathListAddress = ctx[CpuRegister.Rsi];
        // A 32-bit argument: the upper half of RDX is not part of the count.
        var count = (uint)ctx[CpuRegister.Rdx];
        var idsAddress = ctx[CpuRegister.Rcx];
        var sizesAddress = ctx[CpuRegister.R8];
        var resultsAddress = ctx[CpuRegister.R9];
        if (pathListAddress == 0 || count == 0 || sizesAddress == 0 || count > 1024)
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, Einval);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var prefix = string.Empty;
        if (prefixAddress != 0 && !TryReadNullTerminatedUtf8(ctx, prefixAddress, MaxGuestStringLength, out prefix))
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var resolvedCount = 0;
        for (ulong i = 0; i < count; i++)
        {
            if (!TryResolveAprFilepath(ctx, pathListAddress, i, out var relativePath))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var guestPath = CombineAprPrefixedPath(prefix, relativePath);
            var hostPath = ResolveGuestPath(guestPath);
            uint fileId;
            ulong fileSize;
            int result;
            if (TryGetAprFileSize(hostPath, out fileSize))
            {
                fileId = AmprFileRegistry.RegisterAprResolvedPath(guestPath, hostPath);
                result = (int)OrbisGen2Result.ORBIS_GEN2_OK;
                resolvedCount++;
                LogIoTrace("apr_resolve_with_prefix_foreach", guestPath, $"host='{hostPath}' index={i} count={count} id=0x{fileId:X8} size={fileSize}");
            }
            else
            {
                fileId = uint.MaxValue;
                fileSize = 0;
                result = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
                LogIoTrace("apr_resolve_with_prefix_foreach", guestPath, $"host='{hostPath}' index={i} count={count} result=not_found");
            }

            if ((idsAddress != 0 &&
                 !TryWriteUInt32Compat(ctx, idsAddress + (i * sizeof(uint)), fileId)) ||
                !TryWriteUInt64Compat(ctx, sizesAddress + (i * sizeof(ulong)), fileSize) ||
                (resultsAddress != 0 &&
                 !TryWriteUInt32Compat(ctx, resultsAddress + (i * sizeof(int)), unchecked((uint)result))))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        ctx[CpuRegister.Rax] = (ulong)resolvedCount;
        return resolvedCount;
    }

    private static string CombineAprPrefixedPath(string prefix, string relative)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return relative;
        }

        if (string.IsNullOrEmpty(relative))
        {
            return prefix;
        }

        return $"{prefix.TrimEnd('/')}/{relative.TrimStart('/')}";
    }

    // The IDs-only sibling of sceKernelAprResolveFilepathsToIdsAndFileSizes.
    // Games that stream via AMPR APR call this to turn asset paths into file
    // IDs, then hand those IDs to sceAmprAprCommandBufferReadFile. Without it
    // the paths never register in AmprFileRegistry, so every subsequent
    // ReadFile fails with NOT_FOUND and the streaming pipeline stalls forever.
    // Signature: (const char* const* paths, uint32_t count, uint32_t* ids,
    // uint32_t* errorIndex).
    [SysAbiExport(
        Nid = "WT-5NKy42fw",
        ExportName = "sceKernelAprResolveFilepathsToIds",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelAprResolveFilepathsToIds(CpuContext ctx)
    {
        var pathListAddress = ctx[CpuRegister.Rdi];
        var count = ctx[CpuRegister.Rsi];
        var idsAddress = ctx[CpuRegister.Rdx];
        var errorIndexAddress = ctx[CpuRegister.Rcx];
        if (pathListAddress == 0 || count == 0 || idsAddress == 0 || count > 1024)
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, Einval);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        for (ulong i = 0; i < count; i++)
        {
            if (!TryWriteUInt32Compat(ctx, idsAddress + (i * sizeof(uint)), uint.MaxValue))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (!TryResolveAprFilepath(ctx, pathListAddress, i, out var guestPath))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var hostPath = ResolveGuestPath(guestPath);
            if (!TryGetAprFileSize(hostPath, out _))
            {
                LogIoTrace("apr_resolve_ids", guestPath, $"host='{hostPath}' index={i} count={count} result=not_found");
                if (errorIndexAddress != 0 &&
                    !TryWriteUInt32Compat(ctx, errorIndexAddress, (uint)i))
                {
                    KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                KernelRuntimeCompatExports.TrySetErrno(ctx, 2);
                ctx[CpuRegister.Rax] = ulong.MaxValue;
                return -1;
            }

            var fileId = AmprFileRegistry.RegisterAprResolvedPath(guestPath, hostPath);
            LogIoTrace("apr_resolve_ids", guestPath, $"host='{hostPath}' index={i} count={count} id=0x{fileId:X8}");

            if (!TryWriteUInt32Compat(ctx, idsAddress + (i * sizeof(uint)), fileId))
            {
                KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // Stat an AMPR APR file by the id returned from sceKernelAprResolveFilepathsToIds.
    // Games call this after resolving ids to learn each asset's size before
    // issuing the streaming read. When it is missing the guest gets no size back
    // and dereferences a null result pointer (observed SIGSEGV write to 0x0 in
    // Void Terrarium). Signature: (SceKernelAprFileId id, SceKernelStat* stat).
    [SysAbiExport(
        Nid = "ApkYaHb8Sek",
        ExportName = "sceKernelAprGetFileStat",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelAprGetFileStat(CpuContext ctx)
    {
        var fileId = unchecked((uint)ctx[CpuRegister.Rdi]);
        var statAddress = ctx[CpuRegister.Rsi];
        if (statAddress == 0)
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, Einval);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!AmprFileRegistry.TryGetHostPath(fileId, out var hostPath))
        {
            LogIoTrace("apr_get_file_stat", $"id=0x{fileId:X8}", "result=id_not_registered");
            KernelRuntimeCompatExports.TrySetErrno(ctx, 2);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        if (!TryWriteHostPathStat(ctx, statAddress, hostPath))
        {
            LogIoTrace("apr_get_file_stat", hostPath, $"id=0x{fileId:X8} result=not_found");
            KernelRuntimeCompatExports.TrySetErrno(ctx, 2);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        LogIoTrace("apr_get_file_stat", hostPath, $"id=0x{fileId:X8}");
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // Signature: (SceKernelAprFileId id, uint64_t* size). Callers size their read buffer from the
    // answer and may pass an uninitialized slot, so the size must always be written on success.
    [SysAbiExport(
        Nid = "WvEu7yl3Ivg",
        ExportName = "sceKernelAprGetFileSize",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelAprGetFileSize(CpuContext ctx)
    {
        var fileId = unchecked((uint)ctx[CpuRegister.Rdi]);
        var sizeAddress = ctx[CpuRegister.Rsi];
        if (sizeAddress == 0)
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, Einval);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!AmprFileRegistry.TryGetHostPath(fileId, out var hostPath))
        {
            LogIoTrace("apr_get_file_size", $"id=0x{fileId:X8}", "result=id_not_registered");
            KernelRuntimeCompatExports.TrySetErrno(ctx, 2);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        if (!TryGetAprFileSize(hostPath, out var size))
        {
            LogIoTrace("apr_get_file_size", hostPath, $"id=0x{fileId:X8} result=not_found");
            KernelRuntimeCompatExports.TrySetErrno(ctx, 2);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        if (!TryWriteUInt64Compat(ctx, sizeAddress, size))
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        LogIoTrace("apr_get_file_size", hostPath, $"id=0x{fileId:X8} size={size}");
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "kBwCPsYX-m4",
        ExportName = "sceKernelFstat",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelFstat(CpuContext ctx)
    {
        var fd = unchecked((int)ctx[CpuRegister.Rdi]);
        var statAddress = ctx[CpuRegister.Rsi];
        if (statAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryWriteOpenDescriptorStat(ctx, fd, statAddress))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "AUXVxWeJU-A",
        ExportName = "sceKernelUnlink",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelUnlink(CpuContext ctx)
    {
        var pathAddress = ctx[CpuRegister.Rdi];
        if (pathAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryReadNullTerminatedUtf8(ctx, pathAddress, MaxGuestStringLength, out var guestPath))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var hostPath = ResolveGuestPath(guestPath, out var readOnly);
        if (readOnly && hostPath.Length != 0)
        {
            LogOpenTrace($"unlink readonly path='{guestPath}' host='{hostPath}'");
            return KernelReadOnlyFileSystem;
        }

        try
        {
            if (Directory.Exists(hostPath))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED;
            }

            if (!File.Exists(hostPath))
            {
                AddNegativeStatCacheForGuestPath(guestPath);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
            }

            File.Delete(hostPath);
            InvalidateNegativeStatCacheForPathAndAncestors(guestPath);
            InvalidateAprFileSizeCache(hostPath);
            AddNegativeStatCacheForGuestPath(guestPath);
            LogOpenTrace($"unlink path='{guestPath}' host='{hostPath}'");
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }
        catch (UnauthorizedAccessException)
        {
            SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(hostPath);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED;
        }
        catch (IOException)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY;
        }
    }

    [SysAbiExport(
        Nid = "VAzswvTOCzI",
        ExportName = "unlink",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixUnlink(CpuContext ctx) => PosixPathResult(ctx, KernelUnlink(ctx));

    private static int PosixPathResult(CpuContext ctx, int result) =>
        result == 0 ? 0 : PosixFailure(ctx, result);

    [SysAbiExport(
        Nid = "1-LFLmRFxxM",
        ExportName = "sceKernelMkdir",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelMkdir(CpuContext ctx)
    {
        const int kernelEexist = unchecked((int)0x80020011);
        var pathAddress = ctx[CpuRegister.Rdi];
        if (pathAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryReadNullTerminatedUtf8(ctx, pathAddress, MaxGuestStringLength, out var guestPath))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (string.Equals(guestPath, "/", StringComparison.Ordinal))
        {
            return ctx.SetReturn(kernelEexist);
        }

        var hostPath = ResolveGuestPath(guestPath, out var readOnly);
        if (readOnly && hostPath.Length != 0)
        {
            return HostFileExists(hostPath) || HostDirectoryExists(hostPath) ? KernelFileAlreadyExists : KernelReadOnlyFileSystem;
        }

        try
        {
            if (File.Exists(hostPath) || Directory.Exists(hostPath))
            {
                return ctx.SetReturn(kernelEexist);
            }

            var parentDirectory = Path.GetDirectoryName(hostPath);
            if (string.IsNullOrWhiteSpace(parentDirectory) || !Directory.Exists(parentDirectory))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
            }

            Directory.CreateDirectory(hostPath);
            if (!Directory.Exists(hostPath))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
            }

            InvalidateNegativeStatCacheForPathAndAncestors(guestPath);
            LogOpenTrace($"mkdir path='{guestPath}' host='{hostPath}'");
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }
        catch (UnauthorizedAccessException)
        {
            SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(hostPath);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED;
        }
        catch (IOException)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }
    }

    // POSIX mkdir(2): the raw kernel entry returns ORBIS status codes while
    // libScePosix callers expect -1/errno, so route the result through the
    // same translator used by the other POSIX path exports.
    [SysAbiExport(
        Nid = "JGMio+21L4c",
        ExportName = "mkdir",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libScePosix")]
    public static int PosixMkdir(CpuContext ctx) => PosixPathResult(ctx, KernelMkdir(ctx));

    // POSIX flock(2): advisory locks are guest-visible state, so conflicts are
    // tracked per descriptor and reported with EWOULDBLOCK instead of being
    // silently granted. Host processes are excluded by the emulator's own
    // single-instance guard, which is the only contention a guest can meet.
    [SysAbiExport(
        Nid = "9eMlfusH4sU",
        ExportName = "flock",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libScePosix")]
    public static int Flock(CpuContext ctx)
    {
        var fd = unchecked((int)ctx[CpuRegister.Rdi]);
        var operation = unchecked((int)ctx[CpuRegister.Rsi]);
        var lockType = operation & 0x3; // LOCK_SH=1, LOCK_EX=2
        var unlock = (operation & 0x8) != 0; // LOCK_UN

        lock (_fdGate)
        {
            if (!_openFiles.ContainsKey(fd) && !_openDirectories.ContainsKey(fd))
            {
                return SetPosixFailure(ctx, Ebadf);
            }

            if (unlock)
            {
                _fileLocks.Remove(fd);
            }
            else if (lockType != 0)
            {
                foreach (var (otherFd, otherType) in _fileLocks)
                {
                    if (otherFd != fd && (lockType == 2 || otherType == 2))
                    {
                        return SetPosixFailure(ctx, Eagain);
                    }
                }

                _fileLocks[fd] = lockType;
            }
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int SetPosixFailure(CpuContext ctx, int errno)
    {
        KernelRuntimeCompatExports.TrySetErrno(ctx, errno);
        ctx[CpuRegister.Rax] = ulong.MaxValue;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // POSIX realpath(3) returns a pointer, so a failure is NULL plus errno.
    // The caller compares the result against zero to detect a missing target.
    [SysAbiExport(
        Nid = "vhtcIgZG-Lk",
        ExportName = "realpath",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libScePosix")]
    public static int Realpath(CpuContext ctx)
    {
        var pathAddress = ctx[CpuRegister.Rdi];
        if (pathAddress == 0)
        {
            return SetRealpathFailure(ctx, Einval);
        }

        if (!TryReadNullTerminatedUtf8(ctx, pathAddress, MaxGuestStringLength, out var guestPath))
        {
            return SetRealpathFailure(ctx, Efault);
        }

        var hostPath = ResolveGuestPath(guestPath, out _);
        if (string.IsNullOrEmpty(hostPath) || (!HostFileExists(hostPath) && !HostDirectoryExists(hostPath)))
        {
            return SetRealpathFailure(ctx, Enoent);
        }

        var canonicalPath = NormalizeAbsoluteGuestPath(guestPath);
        var bytes = Encoding.UTF8.GetBytes(canonicalPath);
        var outputAddress = ctx[CpuRegister.Rsi];
        if (outputAddress == 0)
        {
            if (!TryAllocateLibcHeap(
                    ctx,
                    (ulong)bytes.Length + 1,
                    DefaultLibcHeapAlignment,
                    zeroFill: false,
                    out outputAddress))
            {
                return SetRealpathFailure(ctx, Enomem);
            }
        }

        var payload = new byte[bytes.Length + 1];
        bytes.CopyTo(payload, 0);
        if (!TryWriteCompat(ctx, outputAddress, payload))
        {
            return SetRealpathFailure(ctx, Efault);
        }

        ctx[CpuRegister.Rax] = outputAddress;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int SetRealpathFailure(CpuContext ctx, int errno)
    {
        KernelRuntimeCompatExports.TrySetErrno(ctx, errno);
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static string NormalizeAbsoluteGuestPath(string path)
    {
        var segments = new List<string>();
        foreach (var segment in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(segment, ".", StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(segment, "..", StringComparison.Ordinal))
            {
                if (segments.Count != 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }

                continue;
            }

            segments.Add(segment);
        }

        return "/" + string.Join('/', segments);
    }

    // sceKernelUtimes(path, const SceKernelTimeval times[2]): access time, then
    // modification time, each { int64 sec; int64 usec }. A null array means "now".
    [SysAbiExport(
        Nid = "0Cq8ipKr9n0",
        ExportName = "sceKernelUtimes",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelUtimes(CpuContext ctx)
    {
        var pathAddress = ctx[CpuRegister.Rdi];
        if (pathAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryReadNullTerminatedUtf8(ctx, pathAddress, MaxGuestStringLength, out var guestPath))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        // One resolution through the mounts: an entry that only the mounted archive holds exists as a loose file does.
        // A path no mount resolves names nothing; a blank one must not reach the mod overlay, whose lookups reject it.
        var hostPath = ResolveGuestPath(guestPath, out var readOnly);
        if (string.IsNullOrWhiteSpace(hostPath) || (!HostFileExists(hostPath) && !HostDirectoryExists(hostPath)))
        {
            AddNegativeStatCacheForGuestPath(guestPath);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        if (readOnly)
        {
            // The read-only mounts are the game's own files: their times stay as shipped.
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        var access = DateTime.UtcNow;
        var modified = access;
        var timesAddress = ctx[CpuRegister.Rsi];
        if (timesAddress != 0)
        {
            // Field by field: the two timevals can lie in two separately mapped regions.
            if (!ctx.TryReadUInt64(timesAddress, out var accessSeconds) ||
                !ctx.TryReadUInt64(timesAddress + 8, out var accessMicroseconds) ||
                !ctx.TryReadUInt64(timesAddress + 16, out var modifiedSeconds) ||
                !ctx.TryReadUInt64(timesAddress + 24, out var modifiedMicroseconds))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            // Both are checked before either is set: a time the host cannot record changes neither.
            if (!TryConvertUtimesTimeval(unchecked((long)accessSeconds), unchecked((long)accessMicroseconds), out access) ||
                !TryConvertUtimesTimeval(unchecked((long)modifiedSeconds), unchecked((long)modifiedMicroseconds), out modified))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
            }
        }

        // A directory a mod supplies takes its times where stat reads them: in the mod's own folder.
        var isFile = File.Exists(hostPath);
        var target = isFile ? hostPath : GameFileOverlay.DirectorySource(hostPath) ?? hostPath;
        try
        {
            if (!isFile && Directory.Exists(target))
            {
                Directory.SetLastAccessTimeUtc(target, access);
                Directory.SetLastWriteTimeUtc(target, modified);
            }
            else
            {
                File.SetLastAccessTimeUtc(target, access);
                File.SetLastWriteTimeUtc(target, modified);
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // Both times were checked against the host's range above; a host that still refuses one is reported so.
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }
        catch (UnauthorizedAccessException)
        {
            SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(target);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED;
        }
        catch (IOException exception)
        {
            Console.Error.WriteLine(
                $"[LOADER][WARN] utimes failed path='{guestPath}' host='{target}': {exception.GetType().Name}: {exception.Message}");
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED;
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // Windows file times start in 1601; other hosts record any time a timeval converts to.
    private static readonly DateTime EarliestHostFileTime =
        OperatingSystem.IsWindows() ? DateTime.FromFileTimeUtc(0) : DateTime.MinValue;

    // A utimes timeval holds microseconds in 0..999999 and seconds a DateTimeOffset can represent, the last second of
    // year 9999 included, at a time the host can record.
    internal static bool TryConvertUtimesTimeval(long seconds, long microseconds, out DateTime time)
    {
        time = default;
        if (microseconds is < 0 or >= 1_000_000 ||
            seconds < DateTimeOffset.MinValue.ToUnixTimeSeconds() ||
            seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return false;
        }

        time = DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(microseconds * 10).UtcDateTime;
        return time >= EarliestHostFileTime;
    }

    [SysAbiExport(
        Nid = "naInUjYt3so",
        ExportName = "sceKernelRmdir",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelRmdir(CpuContext ctx)
    {
        var pathAddress = ctx[CpuRegister.Rdi];
        if (pathAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryReadNullTerminatedUtf8(ctx, pathAddress, MaxGuestStringLength, out var guestPath))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var hostPath = ResolveGuestPath(guestPath, out var readOnly);
        if (readOnly && hostPath.Length != 0)
        {
            LogOpenTrace($"rmdir readonly path='{guestPath}' host='{hostPath}'");
            return KernelReadOnlyFileSystem;
        }

        try
        {
            if (!Directory.Exists(hostPath))
            {
                AddNegativeStatCacheForGuestPath(guestPath);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
            }

            Directory.Delete(hostPath, recursive: false);
            InvalidateNegativeStatCacheForPathAndAncestors(guestPath);
            AddNegativeStatCacheForGuestPath(guestPath);
            LogOpenTrace($"rmdir path='{guestPath}' host='{hostPath}'");
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }
        catch (UnauthorizedAccessException)
        {
            SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(hostPath);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED;
        }
        catch (IOException)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY;
        }
    }

    private static int KernelCloseCore(CpuContext ctx, int fd)
    {
        if (fd is 0 or 1 or 2)
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (KernelSocketCompatExports.TryCloseSocketFd(fd))
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        Stream? stream;
        var notifyBinkClose = false;
        string? observedBinkPath = null;
        lock (_fdGate)
        {
            _fileLocks.Remove(fd);
            _guestPipes.Remove(fd);
            if (_randomDeviceDescriptors.Remove(fd))
            {
                ctx[CpuRegister.Rax] = 0;
                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }
            else if (_openFiles.Remove(fd, out stream))
            {
                _binkGuestCompletionShims.Remove(fd);
                if (_observedBinkGuestFiles.Remove(fd, out observedBinkPath))
                {
                    notifyBinkClose = !_observedBinkGuestFiles.Values.Any(path =>
                        string.Equals(
                            path,
                            observedBinkPath,
                            StringComparison.OrdinalIgnoreCase));
                }
            }
            else if (_openDirectories.Remove(fd))
            {
                ctx[CpuRegister.Rax] = 0;
                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }
            else
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
            }
        }

        if (notifyBinkClose)
        {
            HostMovieBridge.NotifyGuestMovieClosed(observedBinkPath!);
        }
        stream.Dispose();
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "DRuBt2pvICk",
        ExportName = "_read",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelReadUnderscore(CpuContext ctx)
    {
        var fd = unchecked((int)ctx[CpuRegister.Rdi]);
        var bufferAddress = ctx[CpuRegister.Rsi];
        var requested = (int)Math.Min(ctx[CpuRegister.Rdx], int.MaxValue);
        if (requested < 0 || (requested > 0 && bufferAddress == 0))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (requested == 0 || fd == 0)
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        bool isRandomDevice;
        lock (_fdGate)
        {
            isRandomDevice = _randomDeviceDescriptors.Contains(fd);
        }

        if (isRandomDevice)
        {
            var randomBytes = GC.AllocateUninitializedArray<byte>(requested);
            RandomNumberGenerator.Fill(randomBytes);
            if (!ctx.Memory.TryWrite(bufferAddress, randomBytes))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            ctx[CpuRegister.Rax] = unchecked((ulong)requested);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (KernelSocketCompatExports.TryReadSocketFd(
                ctx,
                fd,
                bufferAddress,
                requested,
                out var socketBytesRead,
                out var socketReadError))
        {
            if (socketReadError != OrbisGen2Result.ORBIS_GEN2_OK)
            {
                return (int)socketReadError;
            }

            ctx[CpuRegister.Rax] = socketBytesRead;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        Stream? stream;
        HostMovieBridge.BinkGuestCompletionShim completionShim = default;
        var useBinkCompletionShim = false;
        lock (_fdGate)
        {
            _openFiles.TryGetValue(fd, out stream);
            useBinkCompletionShim = _binkGuestCompletionShims.TryGetValue(fd, out completionShim);
        }

        if (stream is null)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        // A host movie watchdog may have closed the decoder while the guest
        // still owns its Bink file descriptor. Return EOF so the guest closes
        // that descriptor and proceeds to the next movie instead of waiting
        // forever on a stale native decoder.
        if (HostMovieBridge.ShouldForceGuestMovieEof(OpenFileName(stream)))
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        long positionBefore;
        try
        {
            positionBefore = stream.Position;
        }
        catch (IOException)
        {
            positionBefore = -1;
        }

        var buffer = GC.AllocateUninitializedArray<byte>(requested);
        var read = stream.Read(buffer, 0, requested);
        if (read > 0 && useBinkCompletionShim)
        {
            // The patched NumFrames field is what tells the guest "this
            // movie is fully consumed" - hold that specific read until the
            // host has actually finished showing it, so guest-side game
            // logic can't race ahead of what's still on screen.
            if (completionShim.Patch(positionBefore, buffer.AsSpan(0, read)))
            {
                HostMovieBridge.WaitForHostPlaybackToFinish(OpenFileName(stream));
            }
        }
        if (read > 0 && !ctx.Memory.TryWrite(bufferAddress, buffer.AsSpan(0, read)))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        long positionAfter;
        try
        {
            positionAfter = stream.Position;
        }
        catch (IOException)
        {
            positionAfter = -1;
        }

        LogIoTrace(
            "read",
            OpenFileName(stream),
            $"fd={fd} req={requested} read={read} pos={positionBefore}->{positionAfter} preview='{PreviewIoBytes(buffer, read, 64)}' hex={PreviewIoHex(buffer, read, 32)} guest_tail={PreviewGuestHex(ctx, bufferAddress + (ulong)Math.Max(read, 0), 32)}");

        ctx[CpuRegister.Rax] = unchecked((ulong)read);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "AqBioC2vF3I",
        ExportName = "read",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixRead(CpuContext ctx)
    {
        // On success KernelReadUnderscore writes the byte count into RAX, which
        // the import bridge prefers over this return value.
        var result = KernelReadUnderscore(ctx);
        return result == (int)OrbisGen2Result.ORBIS_GEN2_OK
            ? 0
            : PosixFailure(ctx, result, notFoundErrno: Ebadf);
    }

    [SysAbiExport(
        Nid = "Cg4srZ6TKbU",
        ExportName = "sceKernelRead",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelRead(CpuContext ctx) => KernelReadUnderscore(ctx);

    [SysAbiExport(
        Nid = "Oy6IpwgtYOk",
        ExportName = "lseek",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixLseek(CpuContext ctx)
    {
        var result = KernelLseekCore(
            unchecked((int)ctx[CpuRegister.Rdi]),
            unchecked((long)ctx[CpuRegister.Rsi]),
            unchecked((int)ctx[CpuRegister.Rdx]),
            out var position);

        if (result != OrbisGen2Result.ORBIS_GEN2_OK)
        {
            ctx[CpuRegister.Rax] = ulong.MaxValue;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)position);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "oib76F-12fk",
        ExportName = "sceKernelLseek",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelLseek(CpuContext ctx)
    {
        var result = KernelLseekCore(
            unchecked((int)ctx[CpuRegister.Rdi]),
            unchecked((long)ctx[CpuRegister.Rsi]),
            unchecked((int)ctx[CpuRegister.Rdx]),
            out var position);

        if (result != OrbisGen2Result.ORBIS_GEN2_OK)
        {
            return (int)result;
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)position);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "taRWhTJFTgE",
        ExportName = "sceKernelGetdirentries",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelGetdirentries(CpuContext ctx)
    {
        return KernelGetdirentriesCore(
            ctx,
            unchecked((int)ctx[CpuRegister.Rdi]),
            ctx[CpuRegister.Rsi],
            unchecked((int)Math.Min(ctx[CpuRegister.Rdx], int.MaxValue)),
            ctx[CpuRegister.Rcx]);
    }

    [SysAbiExport(
        Nid = "j2AIqSqJP0w",
        ExportName = "sceKernelGetdents",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelGetdents(CpuContext ctx)
    {
        return KernelGetdirentriesCore(
            ctx,
            unchecked((int)ctx[CpuRegister.Rdi]),
            ctx[CpuRegister.Rsi],
            unchecked((int)Math.Min(ctx[CpuRegister.Rdx], int.MaxValue)),
            0);
    }

    // libScePosix getdents(2): the PS5 libc's readdir parses the same
    // SceKernelDirent records as sceKernelGetdents, so both entries share the
    // writer and only the error convention differs.
    [SysAbiExport(
        Nid = "2G6i6hMIUUY",
        ExportName = "getdents",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libScePosix")]
    public static int PosixGetdents(CpuContext ctx)
    {
        var result = KernelGetdirentriesCore(
            ctx,
            unchecked((int)ctx[CpuRegister.Rdi]),
            ctx[CpuRegister.Rsi],
            unchecked((int)Math.Min(ctx[CpuRegister.Rdx], int.MaxValue)),
            0);
        return result == (int)OrbisGen2Result.ORBIS_GEN2_OK ? 0 : PosixFailure(ctx, result);
    }

    [SysAbiExport(
        Nid = "-Jp7F+pXxNg",
        ExportName = "pipe",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libScePosix")]
    public static int PosixPipe(CpuContext ctx)
    {
        var fdsAddress = ctx[CpuRegister.Rdi];
        if (fdsAddress == 0)
        {
            return SetPosixFailure(ctx, Efault);
        }

        var buffer = new GuestPipeBuffer();
        var reader = new GuestPipeStream(buffer, readable: true);
        var writer = new GuestPipeStream(buffer, readable: false);
        var readFd = (int)Interlocked.Increment(ref _nextFileDescriptor);
        var writeFd = (int)Interlocked.Increment(ref _nextFileDescriptor);
        lock (_fdGate)
        {
            _openFiles[readFd] = reader;
            _openFiles[writeFd] = writer;
            _guestPipes[readFd] = (buffer, true);
            _guestPipes[writeFd] = (buffer, false);
        }

        Span<byte> fds = stackalloc byte[sizeof(int) * 2];
        BinaryPrimitives.WriteInt32LittleEndian(fds, readFd);
        BinaryPrimitives.WriteInt32LittleEndian(fds[sizeof(int)..], writeFd);
        if (!TryWriteCompat(ctx, fdsAddress, fds))
        {
            lock (_fdGate)
            {
                _openFiles.Remove(readFd);
                _openFiles.Remove(writeFd);
                _guestPipes.Remove(readFd);
                _guestPipes.Remove(writeFd);
            }

            reader.Dispose();
            writer.Dispose();
            return SetPosixFailure(ctx, Efault);
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static bool TryGetGuestPipe(int fd, out GuestPipeBuffer buffer, out bool readable)
    {
        lock (_fdGate)
        {
            if (_guestPipes.TryGetValue(fd, out var entry))
            {
                buffer = entry.Buffer;
                readable = entry.Readable;
                return true;
            }
        }

        buffer = null!;
        readable = false;
        return false;
    }

    private static OrbisGen2Result KernelLseekCore(int fd, long offset, int whence, out long position)
    {
        position = -1;

        Stream? stream;
        lock (_fdGate)
        {
            _openFiles.TryGetValue(fd, out stream);
        }

        if (stream is null)
        {
            LogIoTrace("lseek", $"fd:{fd}", $"offset={offset} whence={whence} result=badfd");
            return OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        SeekOrigin origin;
        switch (whence)
        {
            case SeekSet:
                origin = SeekOrigin.Begin;
                break;
            case SeekCur:
                origin = SeekOrigin.Current;
                break;
            case SeekEnd:
                origin = SeekOrigin.End;
                break;
            default:
                LogIoTrace("lseek", OpenFileName(stream), $"fd={fd} offset={offset} whence={whence} result=invalid_whence");
                return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        try
        {
            position = stream.Seek(offset, origin);
        }
        catch (IOException ex)
        {
            LogIoTrace("lseek", OpenFileName(stream), $"fd={fd} offset={offset} whence={whence} result=io_error ex={ex.Message}");
            return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }
        catch (ArgumentException ex)
        {
            LogIoTrace("lseek", OpenFileName(stream), $"fd={fd} offset={offset} whence={whence} result=invalid ex={ex.Message}");
            return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        LogIoTrace("lseek", OpenFileName(stream), $"fd={fd} offset={offset} whence={whence} pos={position}");
        return OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "FxVZqBAA7ks",
        ExportName = "_write",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelWriteUnderscore(CpuContext ctx)
    {
        var fd = unchecked((int)ctx[CpuRegister.Rdi]);
        var bufferAddress = ctx[CpuRegister.Rsi];
        var requested = (int)Math.Min(ctx[CpuRegister.Rdx], int.MaxValue);
        if (requested < 0 || (requested > 0 && bufferAddress == 0))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var payload = requested == 0
            ? Array.Empty<byte>()
            : GC.AllocateUninitializedArray<byte>(requested);
        if (requested > 0 && !ctx.Memory.TryRead(bufferAddress, payload))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (fd == 1 || fd == 2)
        {
            var text = Encoding.UTF8.GetString(payload);
            if (fd == 1)
            {
                Console.Out.Write(text);
                Console.Out.Flush();
            }
            else
            {
                Console.Error.Write(text);
                Console.Error.Flush();
            }

            ctx[CpuRegister.Rax] = unchecked((ulong)requested);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (KernelSocketCompatExports.TryWriteSocketFd(
                ctx,
                fd,
                payload,
                out var socketWriteError))
        {
            if (socketWriteError != OrbisGen2Result.ORBIS_GEN2_OK)
            {
                return (int)socketWriteError;
            }

            ctx[CpuRegister.Rax] = unchecked((ulong)requested);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        Stream? stream;
        lock (_fdGate)
        {
            _openFiles.TryGetValue(fd, out stream);
        }

        if (stream is null)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        stream.Write(payload, 0, requested);
        stream.Flush();
        ctx[CpuRegister.Rax] = unchecked((ulong)requested);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "FN4gaPmuFV8",
        ExportName = "write",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixWrite(CpuContext ctx)
    {
        // On success KernelWriteUnderscore writes the byte count into RAX, which
        // the import bridge prefers over this return value.
        var result = KernelWriteUnderscore(ctx);
        return result == (int)OrbisGen2Result.ORBIS_GEN2_OK
            ? 0
            : PosixFailure(ctx, result, notFoundErrno: Ebadf);
    }

    [SysAbiExport(
        Nid = "4wSze92BhLI",
        ExportName = "sceKernelWrite",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelWrite(CpuContext ctx) => KernelWriteUnderscore(ctx);

    [SysAbiExport(
        Nid = "lLMT9vJAck0",
        ExportName = "clock_gettime",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int ClockGettime(CpuContext ctx)
    {
        var clockId = unchecked((int)ctx[CpuRegister.Rdi]);
        var timespecAddress = ctx[CpuRegister.Rsi];
        if (timespecAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        KernelRuntimeCompatExports.GetClockTime(clockId, out var seconds, out var nanoseconds);
        if (!ctx.TryWriteUInt64(timespecAddress, unchecked((ulong)seconds)) ||
            !ctx.TryWriteUInt64(timespecAddress + sizeof(long), unchecked((ulong)nanoseconds)))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "smIj7eqzZE8",
        ExportName = "clock_getres",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int ClockGetres(CpuContext ctx)
    {
        var timespecAddress = ctx[CpuRegister.Rsi];

        // POSIX allows a null resolution pointer: the call then only validates
        // the clock id, which every id a title passes here does.
        if (timespecAddress == 0)
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        // The realtime clock has a 100 ns tick. Report that conservative value
        // for every supported clock.
        const ulong ResolutionNanoseconds = 100;
        if (!ctx.TryWriteUInt64(timespecAddress, 0) ||
            !ctx.TryWriteUInt64(timespecAddress + sizeof(long), ResolutionNanoseconds))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "vNe1w4diLCs",
        ExportName = "__tls_get_addr",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int TlsGetAddr(CpuContext ctx)
    {
        var tlsInfoAddress = ctx[CpuRegister.Rdi];
        if (tlsInfoAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!ctx.TryReadUInt64(tlsInfoAddress, out var moduleId) ||
            !ctx.TryReadUInt64(tlsInfoAddress + sizeof(ulong), out var offset))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = ResolveTlsAddress(ctx, moduleId, offset);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static ulong ResolveTlsAddress(CpuContext ctx, ulong moduleId, ulong offset)
    {
        return SharpEmu.HLE.GuestTlsTemplate.ResolveAddress(ctx, moduleId, offset);
    }

    [SysAbiExport(
        Nid = "pB-yGZ2nQ9o",
        ExportName = "_sceKernelSetThreadAtexitCount",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelSetThreadAtexitCount(CpuContext ctx)
    {
        _threadAtexitCountCallback = ctx[CpuRegister.Rdi];
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "WhCc1w3EhSI",
        ExportName = "_sceKernelSetThreadAtexitReport",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelSetThreadAtexitReport(CpuContext ctx)
    {
        _threadAtexitReportCallback = ctx[CpuRegister.Rdi];
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "rNhWz+lvOMU",
        ExportName = "_sceKernelSetThreadDtors",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelSetThreadDtors(CpuContext ctx)
    {
        _threadDtorsCallback = ctx[CpuRegister.Rdi];
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    /// <summary>
    /// Invokes the registered runtime thread-destructor callback (set via
    /// <c>_sceKernelSetThreadDtors</c>) on the exiting guest thread. C++
    /// runtimes register this to flush per-thread cleanup that would
    /// otherwise leak.
    /// </summary>
    public static void RunThreadDtors(CpuContext ctx)
    {
        var callback = _threadDtorsCallback;
        if (callback == 0)
        {
            return;
        }

        _ = GuestThreadExecution.Scheduler?.TryCallGuestFunction(
            ctx,
            callback,
            0,
            0,
            0,
            0,
            "kernel_thread_dtors",
            out _);
    }

    [SysAbiExport(
        Nid = "Tz4RNUCBbGI",
        ExportName = "_sceKernelRtldThreadAtexitIncrement",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelRtldThreadAtexitIncrement(CpuContext ctx)
    {
        return KernelRtldThreadAtexitAdjust(ctx, delta: +1);
    }

    [SysAbiExport(
        Nid = "8OnWXlgQlvo",
        ExportName = "_sceKernelRtldThreadAtexitDecrement",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelRtldThreadAtexitDecrement(CpuContext ctx)
    {
        return KernelRtldThreadAtexitAdjust(ctx, delta: -1);
    }

    [SysAbiExport(
        Nid = "pO96TwzOm5E",
        ExportName = "sceKernelGetDirectMemorySize",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelGetDirectMemorySize(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = _directAllocations.Capacity;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "C0f7TJcbfac",
        ExportName = "sceKernelAvailableDirectMemorySize",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelAvailableDirectMemorySize(CpuContext ctx)
    {
        var arg0 = ctx[CpuRegister.Rdi];
        var arg1 = ctx[CpuRegister.Rsi];
        var arg2 = ctx[CpuRegister.Rdx];
        var arg3 = ctx[CpuRegister.Rcx];
        var arg4 = ctx[CpuRegister.R8];

        ulong totalAvailable;
        lock (_memoryGate)
        {
            totalAvailable = _directAllocations.AvailableBytes;
        }

        if (arg1 != 0 || arg2 != 0 || arg3 != 0 || arg4 != 0)
        {
            var searchStartRaw = unchecked((long)arg0);
            var searchEndRaw = unchecked((long)arg1);
            var alignment = arg2 == 0 ? 0x1000UL : arg2;
            var outAddress = arg3;
            var outSize = arg4;
            if (outAddress == 0 || outSize == 0)
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
            }

            if (!ctx.TryWriteUInt64(outAddress, 0) || !ctx.TryWriteUInt64(outSize, 0))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (searchStartRaw < 0 || searchEndRaw < 0)
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
            }

            var searchStart = (ulong)searchStartRaw;
            var searchEnd = Math.Min((ulong)searchEndRaw, _directAllocations.Capacity);
            if (searchStart >= searchEnd)
            {
                return MemoryNoSpace;
            }

            bool foundSpan;
            ulong candidate;
            ulong rangeAvailable;
            lock (_memoryGate)
            {
                foundSpan = TryFindAvailableDirectMemorySpanLocked(
                    searchStart,
                    searchEnd,
                    alignment,
                    out candidate,
                    out rangeAvailable);
            }

            if (!foundSpan)
            {
                return MemoryNoSpace;
            }

            if (!ctx.TryWriteUInt64(outAddress, candidate) || !ctx.TryWriteUInt64(outSize, rangeAvailable))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        var outSizeAddress = arg0;
        if (outSizeAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!ctx.TryWriteUInt64(outSizeAddress, totalAvailable))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "aNz11fnnzi4",
        ExportName = "sceKernelAvailableFlexibleMemorySize",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelAvailableFlexibleMemorySize(CpuContext ctx)
    {
        var outSizeAddress = ctx[CpuRegister.Rdi];
        if (outSizeAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        ulong available;
        lock (_memoryGate)
        {
            available = _flexibleBacking.Available;
        }

        if (!ctx.TryWriteUInt64(outSizeAddress, available))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "n1-v6FgU7MQ",
        ExportName = "sceKernelConfiguredFlexibleMemorySize",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelConfiguredFlexibleMemorySize(CpuContext ctx)
    {
        var outSizeAddress = ctx[CpuRegister.Rdi];
        if (outSizeAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        Span<byte> sizeBytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(sizeBytes, _flexibleBacking.Capacity);
        return ctx.Memory.TryWrite(outSizeAddress, sizeBytes)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    [SysAbiExport(
        Nid = "rTXw65xmLIA",
        ExportName = "sceKernelAllocateDirectMemory",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelAllocateDirectMemory(CpuContext ctx)
    {
        var searchStartRaw = unchecked((long)ctx[CpuRegister.Rdi]);
        var searchEndRaw = unchecked((long)ctx[CpuRegister.Rsi]);
        var length = ctx[CpuRegister.Rdx];
        var alignment = ctx[CpuRegister.Rcx];
        var memoryType = unchecked((int)ctx[CpuRegister.R8]);
        var outAddress = ctx[CpuRegister.R9];

        if (length == 0 || outAddress == 0)
        {
            TraceDirectMemoryCall(
                ctx,
                "allocate_direct",
                length,
                alignment,
                memoryType,
                outAddress,
                result: OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var limit = _directAllocations.Capacity;
        ulong searchStart;
        ulong searchEnd;

        if (searchEndRaw <= 0)
        {
            searchEnd = limit;
        }
        else
        {
            searchEnd = (ulong)searchEndRaw;
            if (searchEnd > limit)
            {
                searchEnd = limit;
            }
        }

        if (searchStartRaw < 0)
        {
            searchStart = 0;
        }
        else
        {
            searchStart = (ulong)searchStartRaw;
        }

        if (searchStart >= searchEnd)
        {
            searchStart = 0;
        }

        // PS5 direct memory is allocated in 16 KiB pages; when the guest does
        // not care about alignment, default to that granularity rather than the
        // host 4 KiB page so physical offsets stay on true page boundaries.
        var align = alignment == 0 ? OrbisPageSize : alignment;
        ulong selectedAddress;
        lock (_memoryGate)
        {
            _ = ResolveBackingSpace(ctx);
            if (!TryAllocateDirectMemoryLocked(searchStart, searchEnd, length, align, memoryType, _directAllocations.Capacity, out selectedAddress))
            {
                TraceDirectMemoryCall(
                    ctx,
                    "allocate_direct",
                    length,
                    align,
                    memoryType,
                    outAddress,
                    result: (OrbisGen2Result)MemoryNoSpace);
                return MemoryNoSpace;
            }
        }

        if (!ctx.TryWriteUInt64(outAddress, selectedAddress))
        {
            TraceDirectMemoryCall(
                ctx,
                "allocate_direct",
                length,
                align,
                memoryType,
                outAddress,
                selectedAddress,
                OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        TraceDirectMemoryCall(
            ctx,
            "allocate_direct",
            length,
            align,
            memoryType,
            outAddress,
            selectedAddress,
            OrbisGen2Result.ORBIS_GEN2_OK);

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "B+vc2AO2Zrc",
        ExportName = "sceKernelAllocateMainDirectMemory",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelAllocateMainDirectMemory(CpuContext ctx)
    {
        var length = ctx[CpuRegister.Rdi];
        var alignment = ctx[CpuRegister.Rsi];
        var memoryType = unchecked((int)ctx[CpuRegister.Rdx]);
        var outAddress = ctx[CpuRegister.Rcx];
        if (outAddress == 0 || length == 0)
        {
            TraceDirectMemoryCall(
                ctx,
                "allocate_main_direct",
                length,
                alignment,
                memoryType,
                outAddress,
                result: OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var effectiveAlignment = alignment == 0 ? OrbisPageSize : alignment;
        ulong aligned;
        lock (_memoryGate)
        {
            _ = ResolveBackingSpace(ctx);
            if (!TryAllocateDirectMemoryLocked(0, _directAllocations.Capacity, length,
                    effectiveAlignment, memoryType, _directAllocations.Capacity, out aligned))
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TRY_AGAIN;
        }

        if (!ctx.TryWriteUInt64(outAddress, aligned))
        {
            TraceDirectMemoryCall(
                ctx,
                "allocate_main_direct",
                length,
                effectiveAlignment,
                memoryType,
                outAddress,
                aligned,
                OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        TraceDirectMemoryCall(
            ctx,
            "allocate_main_direct",
            length,
            effectiveAlignment,
            memoryType,
            outAddress,
            aligned,
            OrbisGen2Result.ORBIS_GEN2_OK);

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "MBuItvba6z8",
        ExportName = "sceKernelReleaseDirectMemory",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelReleaseDirectMemory(CpuContext ctx)
        => RunMappingTransaction(() => ReleaseDirectMemoryCore(ctx));

    private static int ReleaseDirectMemoryCore(CpuContext ctx)
    {
        var start = ctx[CpuRegister.Rdi];
        var length = ctx[CpuRegister.Rsi];
        if (ShouldTraceDirectMemory())
            Console.Error.WriteLine($"[LOADER][TRACE] release_direct offset=0x{start:X} size=0x{length:X}");
        if ((long)start < 0 || !IsAligned(start, OrbisPageSize) || !IsAligned(length, OrbisPageSize))
            return MemoryInvalidArgument;
        lock (_memoryGate)
        {
            if (length != 0)
                _ = TryReleaseDirectMemoryRangeLocked(ctx, start, length);
        }
        return 0;
    }

    [SysAbiExport(
    Nid = "hwVSPCmp5tM",
    ExportName = "sceKernelCheckedReleaseDirectMemory",
    Target = Generation.Gen4 | Generation.Gen5,
    LibraryName = "libKernel")]
    public static int KernelCheckedReleaseDirectMemory(CpuContext ctx)
        => RunMappingTransaction(() => CheckedReleaseDirectMemoryCore(ctx));

    private static int CheckedReleaseDirectMemoryCore(CpuContext ctx)
    {
        var start = ctx[CpuRegister.Rdi];
        var length = ctx[CpuRegister.Rsi];
        if (ShouldTraceDirectMemory())
            Console.Error.WriteLine($"[LOADER][TRACE] release_direct_checked offset=0x{start:X} size=0x{length:X}");
        if ((long)start < 0 || !IsAligned(start, OrbisPageSize) || !IsAligned(length, OrbisPageSize))
            return MemoryInvalidArgument;
        lock (_memoryGate)
        {
            return length == 0 || TryReleaseDirectMemoryRangeLocked(ctx, start, length)
                ? 0 : unchecked((int)0x80020002);
        }
    }

    [SysAbiExport(
        Nid = "L-Q3LEjIbgA",
        ExportName = "sceKernelMapDirectMemory",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelMapDirectMemory(CpuContext ctx)
    {
        return MapDirectMemoryCore(
            ctx,
            inOutAddressPointer: ctx[CpuRegister.Rdi],
            length: ctx[CpuRegister.Rsi],
            protection: unchecked((int)ctx[CpuRegister.Rdx]),
            flags: ctx[CpuRegister.Rcx],
            directMemoryStart: ctx[CpuRegister.R8],
            alignment: ctx[CpuRegister.R9]);
    }

    [SysAbiExport(
        Nid = "BQQniolj9tQ",
        ExportName = "sceKernelMapDirectMemory2",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelMapDirectMemory2(CpuContext ctx)
    {
        // The "2" variant inserts a memoryType argument (rdx) ahead of v1's
        // protection, shifting protection/flags/directMemoryStart down one
        // register each and pushing alignment onto the stack (the 7th argument,
        // at [rsp + 8], above the return address). The memoryType only selects
        // cache/GPU access attributes, which this HLE does not model per
        // mapping, so it is accepted but does not affect placement.
        ulong alignment = 0;
        _ = ctx.TryReadUInt64(ctx[CpuRegister.Rsp] + sizeof(ulong), out alignment);

        return MapDirectMemoryCore(
            ctx,
            inOutAddressPointer: ctx[CpuRegister.Rdi],
            length: ctx[CpuRegister.Rsi],
            protection: unchecked((int)ctx[CpuRegister.Rcx]),
            flags: ctx[CpuRegister.R8],
            directMemoryStart: ctx[CpuRegister.R9],
            alignment: alignment);
    }

    private static int MapDirectMemoryCore(CpuContext ctx, ulong inOutAddressPointer, ulong length,
        int protection, ulong flags, ulong directMemoryStart, ulong alignment)
        => RunMappingTransaction(
            () => MapDirectMemoryTransaction(ctx, inOutAddressPointer, length, protection, flags, directMemoryStart, alignment),
            () => IsNewMappingOutsideGpuMemory(ctx, inOutAddressPointer, length, flags));

    // A kernel-placed mapping lands in free space; a fixed one must target untouched space.
    private static bool IsNewMappingOutsideGpuMemory(CpuContext ctx, ulong inOutAddressPointer, ulong length, ulong flags) =>
        (flags & OrbisKernelMapFixed) == 0 ||
        (ctx.TryReadUInt64(inOutAddressPointer, out var requested) && IsUntouchedByGpu(requested, length));

    private static int MapDirectMemoryTransaction(CpuContext ctx, ulong inOutAddressPointer, ulong length,
        int protection, ulong flags, ulong directMemoryStart, ulong alignment)
    {
        using var mapProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.KernelDirectMap);
        if (inOutAddressPointer == 0)
            return MemoryFault;
        if (!IsValidMapRange(length, alignment) || (long)directMemoryStart < 0 ||
            !IsAligned(directMemoryStart, OrbisPageSize))
            return MemoryInvalidArgument;
        if ((protection & OrbisProtCpuExec) != 0)
            return MemoryAccessDenied;
        if (!TryDecodeMappedProtection(protection, out var mode))
            return MemoryInvalidArgument;
        if (!ctx.TryReadUInt64(inOutAddressPointer, out var requested))
            return MemoryFault;
        alignment = alignment == 0 ? OrbisPageSize : alignment;
        if ((flags & OrbisKernelMapFixed) != 0 &&
            (requested == 0 || !IsAligned(requested, OrbisPageSize) || requested > ulong.MaxValue - length))
            return MemoryInvalidArgument;

        lock (_memoryGate)
        {
            bool physicalSpanValid;
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.KernelMapPhysicalValidation))
                physicalSpanValid = HasPhysicalSpan(directMemoryStart, length);
            if (!physicalSpanValid)
            {
                ReportMapFailure("physical-span", requested, length, directMemoryStart, flags);
                return MemoryNoSpace;
            }
            var space = ResolveBackingSpace(ctx);
            if (space is null || !TrySelectBackingAddress(space, requested, length, alignment, flags, out var address))
            {
                ReportMapFailure(space is null ? "no-backing" : "address-selection", requested, length, directMemoryStart, flags);
                return MemoryNoSpace;
            }
            if (!space.TryMapBacked(address, length, directMemoryStart, mode, out var failure))
            {
                ReportMapFailure($"host-view:{failure}", address, length, directMemoryStart, flags);
                return MemoryNoSpace;
            }
            ReplaceMappedRegionRangeLocked(new MappedRegion(address, length, protection,
                false, true, directMemoryStart, directMemoryStart));
            GuestGpuMemoryHook.NoteMapped(address, length, mode);
            // Direct memory the GPU may write gets its buffer owners when mapped, as AMM memory does
            // (AmprExports.MapAmmRunsLocked): a device-address store into a fresh page before any binding names it would
            // otherwise be dropped until the fault pass gives the page an owner.
            // AMM maps are covered by their caller (AmprExports.MapAmmRunsLocked).
            if ((protection & OrbisProtGpuWrite) != 0 && !AmprExports.ContainsAmmRange(address, length))
                GuestGpuMemoryHook.Current?.EnsureGpuCoverage(address, length);
            if (!ctx.TryWriteUInt64(inOutAddressPointer, address))
                return MemoryFault;
            GuestWriteWatch.OnDirectMapping(address, length, protection);
            if (ShouldTraceDirectMemory())
                Console.Error.WriteLine($"[LOADER][TRACE] map_direct applied address=0x{address:X} requested=0x{requested:X} size=0x{length:X} offset=0x{directMemoryStart:X} flags=0x{flags:X}");
            return 0;
        }
    }

    [SysAbiExport(
        Nid = "NcaWUxfMNIQ",
        ExportName = "sceKernelMapNamedDirectMemory",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelMapNamedDirectMemory(CpuContext ctx)
    {
        return KernelMapDirectMemory(ctx);
    }

    [SysAbiExport(
        Nid = "mL8NDH86iQI",
        ExportName = "sceKernelMapNamedFlexibleMemory",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelMapNamedFlexibleMemory(CpuContext ctx)
        => RunMappingTransaction(() => MapFlexibleMemoryCore(ctx));

    private static int MapFlexibleMemoryCore(CpuContext ctx)
    {
        var pointer = ctx[CpuRegister.Rdi];
        var length = ctx[CpuRegister.Rsi];
        var protection = unchecked((int)ctx[CpuRegister.Rdx]);
        var flags = ctx[CpuRegister.Rcx];
        var shift = (flags >> 24) & 0xFF;
        if (pointer == 0 || !IsValidMapRange(length, 0) ||
            (flags & ~0xFF408490UL) != 0 || (shift != 0 && (shift < 14 || shift > 31)) ||
            !TryDecodeMappedProtection(protection, out var mode))
            return MemoryInvalidArgument;
        if (!ctx.TryReadUInt64(pointer, out var requested))
            return MemoryFault;
        var alignment = shift == 0 ? OrbisPageSize : 1UL << (int)shift;
        if ((flags & OrbisKernelMapFixed) != 0 &&
            (requested == 0 || !IsAligned(requested, alignment) || requested > ulong.MaxValue - length))
            return MemoryInvalidArgument;
        lock (_memoryGate)
        {
            var result = MapFlexibleRangeLocked(ctx, requested, length, protection, flags, alignment, mode, out var address);
            return result != 0 ? result : ctx.TryWriteUInt64(pointer, address) ? 0 : MemoryFault;
        }
    }

    private static int MapFlexibleRangeLocked(CpuContext ctx, ulong requested, ulong length, int protection,
        ulong flags, ulong alignment, GuestPageProtection mode, out ulong address)
    {
        address = 0;
        if (length > _flexibleBacking.Available)
            return MemoryNoSpace;
        var space = ResolveBackingSpace(ctx);
        if (space is null || !TrySelectBackingAddress(space, requested, length, alignment, flags, out address))
            return MemoryNoSpace;
        if (!_flexibleBacking.TryMap(space, address, length, mode, out var blocks))
            return MemoryNoSpace;
        foreach (var block in blocks)
            ReplaceMappedRegionRangeLocked(new MappedRegion(block.Address, block.Size, protection,
                true, false, 0, block.Offset));
        GuestGpuMemoryHook.NoteMapped(address, length, mode);
        // Flexible memory the GPU may write gets its owners when mapped, as direct memory does.
        if ((protection & OrbisProtGpuWrite) != 0)
            GuestGpuMemoryHook.Current?.EnsureGpuCoverage(address, length);
        return 0;
    }

    [SysAbiExport(
        Nid = "IWIBBdTHit4",
        ExportName = "sceKernelMapFlexibleMemory",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelMapFlexibleMemory(CpuContext ctx)
    {
        return KernelMapNamedFlexibleMemory(ctx);
    }

    [SysAbiExport(
        Nid = "4h6F1LLbTiw",
        ExportName = "sceKernelMapNamedFlexibleMemoryInternal",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelMapFlexibleMemoryInternal(CpuContext ctx)
    {
        return KernelMapNamedFlexibleMemory(ctx);
    }

    [SysAbiExport(
        Nid = "2SKEx6bSq-4",
        ExportName = "sceKernelBatchMap",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelBatchMap(CpuContext ctx)
    {
        return KernelBatchMapCore(ctx, OrbisKernelMapFixed);
    }

    [SysAbiExport(
        Nid = "kBJzF8x4SyE",
        ExportName = "sceKernelBatchMap2",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelBatchMap2(CpuContext ctx)
    {
        return KernelBatchMapCore(ctx, unchecked((int)ctx[CpuRegister.Rcx]));
    }

    [SysAbiExport(
        Nid = "yDBwVAolDgg",
        ExportName = "sceKernelIsStack",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelIsStack(CpuContext ctx)
    {
        _ = ctx[CpuRegister.Rdi];
        var startAddress = ctx[CpuRegister.Rsi];
        var endAddress = ctx[CpuRegister.Rdx];

        // The queried ranges used by libc's VM allocator are ordinary heap
        // mappings. The kernel still initializes both outputs when a mapping
        // is not a pthread stack; leaving them untouched makes libc consume
        // stale stack values and issue invalid fixed-range reservations.
        if ((startAddress != 0 && !ctx.TryWriteUInt64(startAddress, 0)) ||
            (endAddress != 0 && !ctx.TryWriteUInt64(endAddress, 0)))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "cQke9UuBQOk",
        ExportName = "sceKernelMunmap",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelMunmap(CpuContext ctx)
        => RunMappingTransaction(() => UnmapMemoryCore(ctx));

    private static int UnmapMemoryCore(CpuContext ctx)
    {
        using var unmapProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.KernelMemoryUnmap);
        var address = ctx[CpuRegister.Rdi];
        var length = ctx[CpuRegister.Rsi];
        if (length == 0 || address > ulong.MaxValue - length)
            return MemoryInvalidArgument;
        lock (_memoryGate)
        {
            MappedRegion[] regions;
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.KernelUnmapRangeLookup))
                regions = GetMappingSlices(address, length);
            if (!MappingsCoverRange(regions, address, length))
                return MemoryAccessDenied;
            var space = ResolveBackingSpace(ctx);
            if (space is null && regions.Any(region => region.IsDirect || region.IsFlexible || region.IsReserved))
                return MemoryAccessDenied;
            foreach (var region in regions)
            {
                if (region.IsDirect || region.IsFlexible || region.IsReserved)
                {
                    if (!TryUnmapViews(space!, [region]))
                        return MemoryAccessDenied;
                }
                else
                {
                    GuestGpuMemoryHook.NoteUnmapped(region.Address, region.Length);
                }
                if (region.IsFlexible)
                    _flexibleBacking.Release(region.Address, region.Length);
                RemoveMappingLocked(region.Address, region.Length);
            }
            return 0;
        }
    }

    [SysAbiExport(
        Nid = "DGMG3JshrZU",
        ExportName = "sceKernelSetVirtualRangeName",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelSetVirtualRangeName(CpuContext ctx)
    {
        var address = ctx[CpuRegister.Rdi];
        var length = ctx[CpuRegister.Rsi];
        var nameAddress = ctx[CpuRegister.Rdx];
        if (nameAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (!TryReadCString(ctx, nameAddress, OrbisKernelMaximumNameLength, out var nameBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var name = Encoding.UTF8.GetString(nameBytes);
        lock (_memoryGate)
        {
            if (!TryFindVirtualQueryRegionLocked(address, findNext: false, out var region) ||
                length > region.Length ||
                address < region.Address ||
                length > region.Address + region.Length - address)
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
            }

            _mappedRegionNames[region.Address] = name;
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "mkgXxsoxWHg",
        ExportName = "sceKernelClearVirtualRangeName",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelClearVirtualRangeName(CpuContext ctx)
    {
        var address = ctx[CpuRegister.Rdi];
        var length = ctx[CpuRegister.Rsi];

        lock (_memoryGate)
        {
            if (!TryFindVirtualQueryRegionLocked(address, findNext: false, out var region) ||
                length > region.Length ||
                address < region.Address ||
                length > region.Address + region.Length - address)
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
            }

            _mappedRegionNames.Remove(region.Address);
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "rVjRvHJ0X6c",
        ExportName = "sceKernelVirtualQuery",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelVirtualQuery(CpuContext ctx)
    {
        var queryAddress = ctx[CpuRegister.Rdi];
        var flags = unchecked((int)ctx[CpuRegister.Rsi]);
        var infoAddress = ctx[CpuRegister.Rdx];
        var infoSize = ctx[CpuRegister.Rcx];
        var gen5 = ctx.TargetGeneration == Generation.Gen5;
        if (infoAddress == 0 || infoSize < OrbisVirtualQueryInfoSize ||
            (gen5 && (infoSize != OrbisVirtualQueryInfoSize || flags is not (0 or 1))))
        {
            return gen5 ? MemoryInvalidArgument : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        MappedRegion region;
        var memoryType = 0;
        lock (_memoryGate)
        {
            if (!TryFindVirtualQueryRegionLocked(queryAddress, findNext: (flags & 0x1) != 0, out region))
            {
                return gen5 ? MemoryAccessDenied : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
            }

            if (region.IsDirect && TryFindDirectAllocationLocked(region.DirectStart, out var allocation))
            {
                memoryType = allocation.MemoryType;
            }
        }

        Span<byte> payload = stackalloc byte[OrbisVirtualQueryInfoSize];
        payload.Clear();

        var regionEnd = TryAddU64(region.Address, region.Length, out var exclusiveEnd)
            ? exclusiveEnd
            : ulong.MaxValue;
        var stateFlags = 0u;
        if (region.IsFlexible)
        {
            stateFlags |= 0x01u;
        }

        if (region.IsDirect)
        {
            stateFlags |= 0x02u;
        }

        if (!region.IsReserved)
        {
            stateFlags |= 0x10u;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(payload[0..8], region.Address);
        BinaryPrimitives.WriteUInt64LittleEndian(payload[8..16], regionEnd);
        BinaryPrimitives.WriteUInt64LittleEndian(payload[16..24], region.DirectStart);
        BinaryPrimitives.WriteInt32LittleEndian(payload[24..28], region.Protection);
        BinaryPrimitives.WriteInt32LittleEndian(payload[28..32], memoryType);
        if (gen5 && KernelRuntimeCompatExports.ContainsConfiguredPrtRange(queryAddress, 1))
            stateFlags |= 0x20u;
        payload[32] = unchecked((byte)stateFlags);

        string name;
        lock (_memoryGate)
        {
            name = _mappedRegionNames.GetValueOrDefault(region.Address)
                ?? (region.IsDirect
                    ? "direct"
                    : region.IsFlexible
                        ? "flexible"
                        : string.Empty);
        }
        if (!string.IsNullOrEmpty(name))
        {
            var nameBytes = Encoding.ASCII.GetBytes(name);
            nameBytes.AsSpan(0, Math.Min(nameBytes.Length, OrbisKernelMaximumNameLength))
                .CopyTo(payload.Slice(33, OrbisKernelMaximumNameLength));
        }

        if (!TryWriteCompat(ctx, infoAddress, payload))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "WFcfL2lzido",
        ExportName = "sceKernelQueryMemoryProtection",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelQueryMemoryProtection(CpuContext ctx)
    {
        var queryAddress = ctx[CpuRegister.Rdi];
        var startOut = ctx[CpuRegister.Rsi];
        var endOut = ctx[CpuRegister.Rdx];
        var protectionOut = ctx[CpuRegister.Rcx];

        lock (_memoryGate)
        {
            foreach (var region in _mappedRegions.Values)
            {
                if (queryAddress < region.Address || queryAddress >= region.Address + region.Length)
                {
                    continue;
                }

                if (startOut != 0 && !ctx.TryWriteUInt64(startOut, region.Address))
                {
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                if (endOut != 0 && !ctx.TryWriteUInt64(endOut, region.Address + region.Length - 1))
                {
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                if (protectionOut != 0 && !TryWriteInt32(ctx, protectionOut, region.Protection))
                {
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }
        }

        // A loaded module's own segments (its code and data) are mapped by the loader, not by these calls.
        if (KernelModuleRegistry.TryGetModuleSegment(queryAddress, out var segment))
        {
            return (startOut != 0 && !ctx.TryWriteUInt64(startOut, segment.Start)) ||
                (endOut != 0 && !ctx.TryWriteUInt64(endOut, segment.End - 1)) ||
                (protectionOut != 0 && !TryWriteInt32(ctx, protectionOut, segment.Protection))
                ? (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT
                : (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
    }

    [SysAbiExport(
        Nid = "BHouLQzh0X0",
        ExportName = "sceKernelDirectMemoryQuery",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelDirectMemoryQuery(CpuContext ctx)
    {
        var offset = ctx[CpuRegister.Rdi];
        var flags = ctx[CpuRegister.Rsi];
        var infoAddress = ctx[CpuRegister.Rdx];
        var infoSize = ctx[CpuRegister.Rcx];
        if (infoAddress == 0 || infoSize < 24)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (offset >= _directAllocations.Capacity)
        {
            // Real hardware returns EACCES here (0x8002000D), not ENOENT.
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DELETED;
        }

        var findNext = (flags & 1) != 0;
        var found = false;
        var matchStart = 0UL;
        var matchEnd = 0UL;
        var matchMemoryType = 0;

        lock (_memoryGate)
        {
            if (_directAllocations.TryFindAllocation(offset, findNext, out var block))
            {
                found = true;
                matchStart = block.Start;
                matchEnd = block.Start + block.Length;
                matchMemoryType = block.MemoryType;
            }
        }

        if (!found)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DELETED;
        }

        if (ShouldTraceDirectMemory())
            Console.Error.WriteLine($"[LOADER][TRACE] query_direct offset=0x{offset:X} flags=0x{flags:X} start=0x{matchStart:X} end=0x{matchEnd:X}");
        if (!ctx.TryWriteUInt64(infoAddress, matchStart) ||
            !ctx.TryWriteUInt64(infoAddress + sizeof(ulong), matchEnd) ||
            !TryWriteInt32(ctx, infoAddress + (sizeof(ulong) * 2), matchMemoryType))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    /// <summary>
    /// POSIX alias of <see cref="KernelMprotect"/>; identical (addr, len, prot)
    /// argument order. Imported by libcohtml, whose embedded V8 changes page
    /// permissions through this name when moving JIT pages between writable and
    /// executable.
    /// </summary>
    [SysAbiExport(
        Nid = "YQOfxL4QfeU",
        ExportName = "mprotect",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixMprotect(CpuContext ctx) => KernelMprotect(ctx);

    /// <summary>
    /// POSIX alias of <see cref="KernelMunmap"/>; identical (addr, len) argument
    /// order.
    /// </summary>
    [SysAbiExport(
        Nid = "UqDGjXA5yUM",
        ExportName = "munmap",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixMunmap(CpuContext ctx) => KernelMunmap(ctx);

    /// <summary>
    /// Reports the 16 KiB page granularity this backend maps and aligns against
    /// (<see cref="OrbisPageSize"/>), not the host's 4 KiB. An allocator that
    /// rounded to the host value would hand back sub-page offsets that every
    /// mapping call here then rejects for misalignment.
    /// </summary>
    [SysAbiExport(
        Nid = "k+AXqu2-eBc",
        ExportName = "getpagesize",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixGetPageSize(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = OrbisPageSize;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "vSMAm3cxYTY",
        ExportName = "sceKernelMprotect",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelMprotect(CpuContext ctx) =>
        ProtectMappedRange(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi], unchecked((int)ctx[CpuRegister.Rdx]));

    [SysAbiExport(
        Nid = "9bfdLIyuwCY",
        ExportName = "sceKernelMtypeprotect",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelMtypeprotect(CpuContext ctx) =>
        ProtectMappedRange(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi],
            unchecked((int)ctx[CpuRegister.Rcx]), unchecked((int)ctx[CpuRegister.Rdx]));

    private static int KernelRtldThreadAtexitAdjust(CpuContext ctx, int delta)
    {
        var counterAddress = ctx[CpuRegister.Rdi];
        if (counterAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!ctx.TryReadUInt64(counterAddress, out var value))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var adjusted = delta >= 0
            ? unchecked(value + (ulong)delta)
            : value >= (ulong)(-delta)
                ? unchecked(value - (ulong)(-delta))
                : 0UL;
        if (!ctx.TryWriteUInt64(counterAddress, adjusted))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = adjusted;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int SnprintfCore(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var bufferSize = ctx[CpuRegister.Rsi];
        var formatAddress = ctx[CpuRegister.Rdx];

        if (!TryReadCString(ctx, formatAddress, 1_048_576, out var formatBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var format = Encoding.UTF8.GetString(formatBytes);
        var result = FormatString(ctx, format);

        return WriteSnprintfOutput(ctx, destination, bufferSize, result);
    }

    private static int VsnprintfCore(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var bufferSize = ctx[CpuRegister.Rsi];
        var formatAddress = ctx[CpuRegister.Rdx];
        var vaListAddress = ctx[CpuRegister.Rcx];

        if (!TryReadCString(ctx, formatAddress, 1_048_576, out var formatBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var format = Encoding.UTF8.GetString(formatBytes);
        if (!TryCreateVaListCursor(ctx, vaListAddress, out var vaCursor))
        {
            return WriteSnprintfOutput(ctx, destination, bufferSize, formatBytes);
        }

        var rendered = FormatString(ctx, format, ref vaCursor);
        return WriteSnprintfOutput(ctx, destination, bufferSize, rendered);
    }

    private static int SwprintfCore(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var bufferSize = ctx[CpuRegister.Rsi];
        var formatAddress = ctx[CpuRegister.Rdx];

        if (!TryReadWideCString(ctx, formatAddress, 1_048_576, out var formatUnits))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var format = DecodeWideUnits(formatUnits);
        var rendered = FormatString(ctx, format);
        TraceWidePrintf(ctx, "swprintf", destination, bufferSize, format, rendered);
        return WriteSwprintfOutput(ctx, destination, bufferSize, rendered);
    }

    private static int VswprintfCore(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var bufferSize = ctx[CpuRegister.Rsi];
        var formatAddress = ctx[CpuRegister.Rdx];
        var vaListAddress = ctx[CpuRegister.Rcx];

        if (!TryReadWideCString(ctx, formatAddress, 1_048_576, out var formatUnits))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var format = DecodeWideUnits(formatUnits);
        string rendered;
        if (!TryCreateVaListCursor(ctx, vaListAddress, out var vaCursor))
        {
            rendered = format;
        }
        else
        {
            TraceWidePrintfVaList(ctx, "vswprintf", format, vaListAddress, vaCursor);
            rendered = FormatString(ctx, format, ref vaCursor);
        }

        TraceWidePrintf(ctx, "vswprintf", destination, bufferSize, format, rendered);
        return WriteSwprintfOutput(ctx, destination, bufferSize, rendered);
    }

    private static bool TryCreateVaListCursor(CpuContext ctx, ulong vaListAddress, out SysVAmd64VaListCursor cursor)
    {
        cursor = default;
        if (vaListAddress == 0)
        {
            return false;
        }

        Span<byte> vaList = stackalloc byte[24];
        if (!TryReadCompat(ctx, vaListAddress, vaList))
        {
            return false;
        }

        cursor = new SysVAmd64VaListCursor(
            ctx,
            vaListAddress,
            BinaryPrimitives.ReadUInt32LittleEndian(vaList),
            BinaryPrimitives.ReadUInt32LittleEndian(vaList[4..]),
            BinaryPrimitives.ReadUInt64LittleEndian(vaList[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(vaList[16..]));
        return true;
    }

    internal static bool TryFormatStringFromVaList(
        CpuContext ctx,
        string format,
        ulong vaListAddress,
        out string rendered)
    {
        if (!TryCreateVaListCursor(ctx, vaListAddress, out var vaCursor))
        {
            rendered = format;
            return false;
        }

        rendered = FormatString(ctx, format, ref vaCursor);
        return true;
    }

    private static int WriteSnprintfOutput(
        CpuContext ctx,
        ulong destination,
        ulong bufferSize,
        ReadOnlySpan<byte> outputBytes)
    {
        if (bufferSize != 0 && destination != 0)
        {
            var maxWritable = (int)Math.Min((ulong)int.MaxValue, bufferSize - 1);
            var copyLength = Math.Min(maxWritable, outputBytes.Length);
            if (copyLength > 0 && !ctx.Memory.TryWrite(destination, outputBytes[..copyLength]))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            Span<byte> nullTerminator = stackalloc byte[1];
            if (!ctx.Memory.TryWrite(destination + (ulong)copyLength, nullTerminator))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)outputBytes.Length);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int WriteSnprintfOutput(
        CpuContext ctx,
        ulong destination,
        ulong bufferSize,
        string output)
    {
        if (bufferSize == 0 || destination == 0)
        {
            ctx[CpuRegister.Rax] = unchecked((ulong)Encoding.UTF8.GetByteCount(output));
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        return WriteSnprintfOutput(ctx, destination, bufferSize, Encoding.UTF8.GetBytes(output));
    }

    private static int WriteSwprintfOutput(
        CpuContext ctx,
        ulong destination,
        ulong bufferSize,
        string rendered)
    {
        if (bufferSize != 0 && destination != 0)
        {
            var maxWritableChars = (int)Math.Min((ulong)int.MaxValue, bufferSize - 1);
            var copyLength = Math.Min(maxWritableChars, rendered.Length);
            if (copyLength > 0)
            {
                var outputBytes = Encoding.Unicode.GetBytes(rendered[..copyLength]);
                if (!TryWriteCompat(ctx, destination, outputBytes))
                {
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }
            }

            Span<byte> nullTerminator = stackalloc byte[WideCharSize];
            if (!TryWriteCompat(ctx, destination + ((ulong)copyLength * WideCharSize), nullTerminator))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        // Unlike snprintf, swprintf and vswprintf answer -1 when the output does not fit in
        // bufferSize wide characters, terminator included. Callers rely on it: UE's string
        // formatting grows its stack buffer on -1, and a length instead tells it the
        // truncated text was complete.
        ctx[CpuRegister.Rax] = (ulong)rendered.Length >= bufferSize
            ? ulong.MaxValue
            : unchecked((ulong)rendered.Length);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static void TraceWidePrintf(CpuContext ctx, string exportName, ulong destination, ulong bufferSize, string format, string rendered)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_WIDE_PRINTF"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var formatPreview = format.Length > 160 ? format[..160] + "..." : format;
        var renderedPreview = rendered.Length > 160 ? rendered[..160] + "..." : rendered;
        Console.Error.WriteLine(
            $"[LOADER][TRACE] {exportName}: dst=0x{destination:X16} count=0x{bufferSize:X} len={rendered.Length} fmt='{formatPreview}' rendered='{renderedPreview}'");
    }

    private static void TraceWidePrintfVaList(
        CpuContext ctx,
        string exportName,
        string format,
        ulong vaListAddress,
        SysVAmd64VaListCursor cursor)
    {
        if (!ShouldTraceWidePrintfArgs(format))
        {
            return;
        }

        Console.Error.WriteLine(
            $"[LOADER][TRACE] {exportName}: va_list=0x{vaListAddress:X16} gp_offset={cursor.GpOffset} fp_offset={cursor.FpOffset} overflow=0x{cursor.OverflowArgArea:X16} reg_save=0x{cursor.RegSaveArea:X16}");

        if (cursor.RegSaveArea != 0)
        {
            for (var i = 0; i < 6; i++)
            {
                var slotAddress = cursor.RegSaveArea + ((ulong)i * 8);
                var valueText = TryReadUInt64Compat(ctx, slotAddress, out var value)
                    ? $"0x{value:X16}"
                    : "<unreadable>";
                Console.Error.WriteLine(
                    $"[LOADER][TRACE] {exportName}: reg_save.gp[{i}] @0x{slotAddress:X16} = {valueText}");
            }
        }

        if (cursor.OverflowArgArea != 0)
        {
            for (var i = 0; i < 4; i++)
            {
                var slotAddress = cursor.OverflowArgArea + ((ulong)i * 8);
                var valueText = TryReadUInt64Compat(ctx, slotAddress, out var value)
                    ? $"0x{value:X16}"
                    : "<unreadable>";
                Console.Error.WriteLine(
                    $"[LOADER][TRACE] {exportName}: overflow[{i}] @0x{slotAddress:X16} = {valueText}");
            }
        }
    }

    private static bool ShouldTraceWidePrintfArgs(string format)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_WIDE_PRINTF_ARGS"), "1", StringComparison.Ordinal))
        {
            return false;
        }

        var filter = Environment.GetEnvironmentVariable("SHARPEMU_LOG_WIDE_PRINTF_FILTER");
        return string.IsNullOrEmpty(filter) || format.Contains(filter, StringComparison.Ordinal);
    }

    private static void TracePrintfStringArgument(CpuContext ctx, string lengthMod, ulong address)
    {
        if (!ShouldTraceWidePrintfArgs(lengthMod == "l" ? "%ls" : "%s"))
        {
            return;
        }

        var widePreview = "<not-wide>";
        if (address != 0 && TryReadWideCString(ctx, address, 64, out var wideUnits))
        {
            widePreview = SanitizeTracePreview(DecodeWideUnits(wideUnits), 64);
        }
        else if (address == 0)
        {
            widePreview = "<null>";
        }
        else
        {
            widePreview = "<unreadable>";
        }

        var utf8Preview = "<null>";
        if (address != 0 && TryReadCString(ctx, address, 128, out var utf8Bytes))
        {
            utf8Preview = SanitizeTracePreview(Encoding.UTF8.GetString(utf8Bytes), 64);
        }
        else if (address != 0)
        {
            utf8Preview = "<unreadable>";
        }

        var rawPreview = "<null>";
        if (address != 0)
        {
            Span<byte> raw = stackalloc byte[32];
            rawPreview = TryReadCompat(ctx, address, raw)
                ? Convert.ToHexString(raw).ToLowerInvariant()
                : "<unreadable>";
        }

        Console.Error.WriteLine(
            $"[LOADER][TRACE] printf-arg %{lengthMod}s addr=0x{address:X16} wide='{widePreview}' utf8='{utf8Preview}' raw={rawPreview}");
    }

    private static string SanitizeTracePreview(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var sanitized = value
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);
        return sanitized.Length > maxLength
            ? sanitized[..maxLength] + "..."
            : sanitized;
    }

    private readonly record struct PosixTm(
        int Second,
        int Minute,
        int Hour,
        int Day,
        int Month,
        int Year,
        int WeekDay,
        int YearDay,
        int IsDst)
    {
        public DateTime ToDateTime()
        {
            var year = Math.Clamp(1900 + Year, 1, 9999);
            var month = Math.Clamp(Month + 1, 1, 12);
            var day = Math.Clamp(Day, 1, DateTime.DaysInMonth(year, month));
            var hour = Math.Clamp(Hour, 0, 23);
            var minute = Math.Clamp(Minute, 0, 59);
            var second = Math.Clamp(Second, 0, 60);
            if (second == 60)
            {
                second = 59;
            }

            return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
        }
    }

    private static bool TryReadPosixTm(CpuContext ctx, ulong address, out PosixTm tm)
    {
        tm = default;
        if (address == 0)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[9 * sizeof(int)];
        if (!TryReadCompat(ctx, address, bytes))
        {
            return false;
        }

        tm = new PosixTm(
            BinaryPrimitives.ReadInt32LittleEndian(bytes[0..4]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[4..8]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[8..12]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[12..16]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[16..20]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[20..24]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[24..28]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[28..32]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[32..36]));
        return true;
    }

    private static string FormatWcsftime(string format, PosixTm tm)
    {
        var timestamp = tm.ToDateTime();
        var culture = CultureInfo.InvariantCulture;
        var builder = new StringBuilder(format.Length + 16);
        for (var i = 0; i < format.Length; i++)
        {
            var ch = format[i];
            if (ch != '%' || i + 1 >= format.Length)
            {
                builder.Append(ch);
                continue;
            }

            i++;
            builder.Append(format[i] switch
            {
                '%' => "%",
                'a' => timestamp.ToString("ddd", culture),
                'A' => timestamp.ToString("dddd", culture),
                'b' or 'h' => timestamp.ToString("MMM", culture),
                'B' => timestamp.ToString("MMMM", culture),
                'c' => timestamp.ToString("ddd MMM dd HH:mm:ss yyyy", culture),
                'd' => timestamp.ToString("dd", culture),
                'e' => timestamp.Day.ToString().PadLeft(2, ' '),
                'F' => timestamp.ToString("yyyy-MM-dd", culture),
                'H' => timestamp.ToString("HH", culture),
                'I' => timestamp.ToString("hh", culture),
                'j' => timestamp.DayOfYear.ToString("D3", culture),
                'm' => timestamp.ToString("MM", culture),
                'M' => timestamp.ToString("mm", culture),
                'n' => "\n",
                'p' => timestamp.ToString("tt", culture),
                'R' => timestamp.ToString("HH:mm", culture),
                'S' => timestamp.ToString("ss", culture),
                't' => "\t",
                'T' => timestamp.ToString("HH:mm:ss", culture),
                'u' => (((int)timestamp.DayOfWeek + 6) % 7 + 1).ToString(culture),
                'w' => ((int)timestamp.DayOfWeek).ToString(culture),
                'x' => timestamp.ToString("MM/dd/yy", culture),
                'X' => timestamp.ToString("HH:mm:ss", culture),
                'y' => timestamp.ToString("yy", culture),
                'Y' => timestamp.ToString("yyyy", culture),
                'Z' => tm.IsDst == 0 ? "UTC" : "DST",
                'z' => "+0000",
                _ => "%" + format[i]
            });
        }

        return builder.ToString();
    }

    private static void TraceLibcAllocation(
        CpuContext ctx,
        string operation,
        ulong size,
        ulong alignment = 0,
        ulong count = 0,
        ulong existingAddress = 0,
        ulong resultAddress = 0,
        int? errorCode = null)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_LIBC_ALLOC"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var returnRip = 0UL;
        var stackPointer = ctx[CpuRegister.Rsp];
        if (stackPointer != 0)
        {
            _ = ctx.TryReadUInt64(stackPointer, out returnRip);
        }

        Console.Error.WriteLine(
            $"[LOADER][TRACE] {operation}: ret=0x{returnRip:X16} size=0x{size:X16} count=0x{count:X16} align=0x{alignment:X16} in=0x{existingAddress:X16} result=0x{resultAddress:X16} errno={(errorCode.HasValue ? errorCode.Value : 0)}");
    }

    internal static string FormatStringFromVarArgs(CpuContext ctx, string format, int firstGpArgIndex)
    {
        var argumentSource = new RegisterPrintfArgumentSource(ctx, Math.Max(0, firstGpArgIndex));
        return FormatString(ctx, format, ref argumentSource);
    }

    private static string FormatString(CpuContext ctx, string format)
    {
        return FormatStringFromVarArgs(ctx, format, firstGpArgIndex: 3);
    }

    [ThreadStatic]
    private static StringBuilder? _formatBuilder;

    // printf length modifier collapsed to the widths our conversions care about.
    // Kept as an enum rather than a per-argument substring so the hot format
    // loop avoids a string allocation and string comparisons on every spec.
    private enum PrintfLength
    {
        None,
        Char,   // hh
        Short,  // h
        Long,   // l / ll / j / z / t / L
    }

    private static string FormatString<TArgumentSource>(
        CpuContext ctx,
        string format,
        ref TArgumentSource argumentSource)
        where TArgumentSource : struct, IPrintfArgumentSource
    {
        // printf formatting is one of the hottest HLE paths during loading, so
        // reuse a per-thread builder and append literal runs as spans instead of
        // allocating a builder and appending char-by-char on every call.
        var sb = _formatBuilder ??= new StringBuilder(256);
        sb.Clear();
        if (sb.Capacity < format.Length + 32)
        {
            sb.EnsureCapacity(format.Length + 32);
        }

        for (var i = 0; i < format.Length; i++)
        {
            if (format[i] != '%')
            {
                var literalStart = i;
                while (i < format.Length && format[i] != '%')
                {
                    i++;
                }

                sb.Append(format.AsSpan(literalStart, i - literalStart));
                i--;
                continue;
            }

            i++;
            if (i >= format.Length)
            {
                sb.Append('%');
                break;
            }

            var leftAlign = false;
            var showSign = false;
            var spaceForSign = false;
            var padWithZero = false;
            var alternateForm = false;

            while (i < format.Length)
            {
                switch (format[i])
                {
                    case '-': leftAlign = true; i++; continue;
                    case '+': showSign = true; i++; continue;
                    case ' ': spaceForSign = true; i++; continue;
                    case '0': padWithZero = true; i++; continue;
                    case '#': alternateForm = true; i++; continue;
                }
                break;
            }

            var width = 0;
            if (i < format.Length && format[i] == '*')
            {
                width = unchecked((int)argumentSource.NextGpArg());
                i++;
                if (width < 0)
                {
                    leftAlign = true;
                    width = -width;
                }
            }
            else if (i < format.Length && char.IsDigit(format[i]))
            {
                while (i < format.Length && char.IsDigit(format[i]))
                {
                    width = width * 10 + (format[i] - '0');
                    i++;
                }
            }

            var precision = -1;
            if (i < format.Length && format[i] == '.')
            {
                i++;
                if (i < format.Length && format[i] == '*')
                {
                    precision = unchecked((int)argumentSource.NextGpArg());
                    i++;
                }
                else if (i < format.Length && char.IsDigit(format[i]))
                {
                    precision = 0;
                    while (i < format.Length && char.IsDigit(format[i]))
                    {
                        precision = precision * 10 + (format[i] - '0');
                        i++;
                    }
                }
                else
                {
                    precision = 0;
                }
            }

            var lengthMod = PrintfLength.None;
            if (i < format.Length)
            {
                if (i + 1 < format.Length && format[i] == 'h' && format[i + 1] == 'h')
                {
                    lengthMod = PrintfLength.Char;
                    i += 2;
                }
                else if (i + 1 < format.Length && format[i] == 'l' && format[i + 1] == 'l')
                {
                    lengthMod = PrintfLength.Long;
                    i += 2;
                }
                else if (format[i] == 'h')
                {
                    lengthMod = PrintfLength.Short;
                    i++;
                }
                else if (format[i] is 'l' or 'j' or 'z' or 't' or 'L')
                {
                    lengthMod = PrintfLength.Long;
                    i++;
                }
            }

            if (i >= format.Length)
            {
                sb.Append('%');
                break;
            }

            var specifier = format[i];

            switch (specifier)
            {
                case '%':
                    sb.Append('%');
                    break;

                case 'd':
                case 'i':
                    {
                        long value = lengthMod switch
                        {
                            PrintfLength.Char => unchecked((sbyte)argumentSource.NextGpArg()),
                            PrintfLength.Short => unchecked((short)argumentSource.NextGpArg()),
                            PrintfLength.Long => unchecked((long)argumentSource.NextGpArg()),
                            _ => unchecked((int)argumentSource.NextGpArg())
                        };

                        var formatted = value.ToString(CultureInfo.InvariantCulture);
                        if (showSign && value >= 0)
                            formatted = "+" + formatted;
                        else if (spaceForSign && value >= 0)
                            formatted = " " + formatted;

                        sb.Append(PadString(formatted, width, leftAlign, padWithZero && !leftAlign));
                    }
                    break;

                case 'u':
                    {
                        ulong value = lengthMod switch
                        {
                            PrintfLength.Char => (byte)argumentSource.NextGpArg(),
                            PrintfLength.Short => (ushort)argumentSource.NextGpArg(),
                            PrintfLength.Long => argumentSource.NextGpArg(),
                            _ => (uint)argumentSource.NextGpArg()
                        };

                        var formatted = value.ToString(CultureInfo.InvariantCulture);
                        sb.Append(PadString(formatted, width, leftAlign, padWithZero && !leftAlign));
                    }
                    break;

                case 'x':
                case 'X':
                    {
                        ulong value = lengthMod switch
                        {
                            PrintfLength.Char => (byte)argumentSource.NextGpArg(),
                            PrintfLength.Short => (ushort)argumentSource.NextGpArg(),
                            PrintfLength.Long => argumentSource.NextGpArg(),
                            _ => (uint)argumentSource.NextGpArg()
                        };

                        var formatted = specifier == 'x'
                            ? value.ToString("x", CultureInfo.InvariantCulture)
                            : value.ToString("X", CultureInfo.InvariantCulture);

                        if (alternateForm && value != 0)
                            formatted = specifier == 'x' ? "0x" + formatted : "0X" + formatted;

                        sb.Append(PadString(formatted, width, leftAlign, padWithZero && !leftAlign));
                    }
                    break;

                case 'o':
                    {
                        ulong value = lengthMod switch
                        {
                            PrintfLength.Char => (byte)argumentSource.NextGpArg(),
                            PrintfLength.Short => (ushort)argumentSource.NextGpArg(),
                            PrintfLength.Long => argumentSource.NextGpArg(),
                            _ => (uint)argumentSource.NextGpArg()
                        };

                        var formatted = Convert.ToString((long)value, 8);
                        if (alternateForm && value != 0)
                            formatted = "0" + formatted;

                        sb.Append(PadString(formatted, width, leftAlign, padWithZero && !leftAlign));
                    }
                    break;

                case 'p':
                    {
                        var value = argumentSource.NextGpArg();
                        var formatted = value == 0
                            ? "(nil)"
                            : $"0x{value:X}";
                        sb.Append(formatted);
                    }
                    break;

                case 'S':
                    // BSD printf's %S is %ls, including for the wide-output family.
                    lengthMod = PrintfLength.Long;
                    goto case 's';

                case 's':
                    {
                        var strAddr = argumentSource.NextGpArg();
                        TracePrintfStringArgument(ctx, lengthMod == PrintfLength.Long ? "l" : "", strAddr);
                        if (strAddr == 0)
                        {
                            sb.Append("(null)");
                        }
                        else if (lengthMod == PrintfLength.Long)
                        {
                            if (TryReadWideCString(ctx, strAddr, 1_048_576, out var wideUnits))
                            {
                                var str = DecodeWideUnits(wideUnits);
                                if (precision >= 0 && str.Length > precision)
                                    str = str.Substring(0, precision);
                                sb.Append(PadString(str, width, leftAlign, false));
                            }
                            else
                            {
                                sb.Append("(null)");
                            }
                        }
                        else if (TryReadCString(ctx, strAddr, 1_048_576, out var strBytes))
                        {
                            var str = Encoding.UTF8.GetString(strBytes);
                            if (precision >= 0 && str.Length > precision)
                                str = str.Substring(0, precision);
                            sb.Append(PadString(str, width, leftAlign, false));
                        }
                        else
                        {
                            sb.Append("(null)");
                        }
                    }
                    break;

                case 'c':
                    {
                        string renderedChar;
                        if (lengthMod == PrintfLength.Long)
                        {
                            var scalar = unchecked((ushort)argumentSource.NextGpArg());
                            renderedChar = TryConvertWideScalarToString(scalar, out var wideCharText)
                                ? wideCharText
                                : "?";
                        }
                        else
                        {
                            renderedChar = ((char)(byte)argumentSource.NextGpArg()).ToString();
                        }

                        sb.Append(PadString(renderedChar, width, leftAlign, false));
                    }
                    break;

                case 'f':
                case 'F':
                case 'e':
                case 'E':
                case 'g':
                case 'G':
                    {
                        var value = argumentSource.NextFloatArg();

                        var formatStr = precision >= 0
                            ? $"{{0:{specifier}{precision}}}"
                            : $"{{0:{specifier}}}";
                        var formatted = string.Format(
                            CultureInfo.InvariantCulture,
                            formatStr,
                            value);

                        if (showSign && value >= 0)
                            formatted = "+" + formatted;
                        else if (spaceForSign && value >= 0)
                            formatted = " " + formatted;

                        sb.Append(PadString(formatted, width, leftAlign, padWithZero && !leftAlign));
                    }
                    break;

                case 'n':
                    {
                        var addr = argumentSource.NextGpArg();
                        if (addr != 0)
                        {
                            _ = TryWriteInt32(ctx, addr, sb.Length);
                        }
                    }
                    break;

                default:
                    sb.Append('%');
                    sb.Append(specifier);
                    break;
            }
        }

        return sb.ToString();
    }

    private static ulong ReadStackArg(CpuContext ctx, ulong offset)
    {
        var rsp = ctx[CpuRegister.Rsp];
        if (!ctx.TryReadUInt64(rsp + offset + 8, out var value)) // +8 to skip return address
        {
            return 0;
        }
        return value;
    }

    private static string PadString(string str, int width, bool leftAlign, bool padWithZero)
    {
        if (width <= str.Length)
            return str;

        var padChar = padWithZero ? '0' : ' ';
        var padLength = width - str.Length;
        var padding = new string(padChar, padLength);

        return leftAlign ? str + padding : padding + str;
    }

    private interface IPrintfArgumentSource
    {
        ulong NextGpArg();

        double NextFloatArg();
    }

    private struct RegisterPrintfArgumentSource : IPrintfArgumentSource
    {
        private readonly CpuContext _ctx;
        private int _gpIndex;
        private int _fpIndex;
        private int _stackIndex;

        public RegisterPrintfArgumentSource(CpuContext ctx, int gpIndex)
        {
            _ctx = ctx;
            _gpIndex = gpIndex;
            _fpIndex = 0;
            _stackIndex = 0;
        }

        public ulong NextGpArg()
        {
            var index = _gpIndex;
            if (index < 6)
            {
                _gpIndex++;
                return index switch
                {
                    0 => _ctx[CpuRegister.Rdi],
                    1 => _ctx[CpuRegister.Rsi],
                    2 => _ctx[CpuRegister.Rdx],
                    3 => _ctx[CpuRegister.Rcx],
                    4 => _ctx[CpuRegister.R8],
                    _ => _ctx[CpuRegister.R9],
                };
            }

            return ReadStackArg(_ctx, (ulong)(_stackIndex++) * 8);
        }

        public double NextFloatArg()
        {
            ulong bits;
            if (_fpIndex < 8)
            {
                _ctx.GetXmmRegister(_fpIndex++, out bits, out _);
            }
            else
            {
                bits = ReadStackArg(_ctx, (ulong)(_stackIndex++) * 8);
            }

            return BitConverter.Int64BitsToDouble(unchecked((long)bits));
        }
    }

    private struct SysVAmd64VaListCursor : IPrintfArgumentSource
    {
        private const uint GpSaveAreaLimit = 48;
        private const uint FpSaveAreaLimit = 176;

        private readonly CpuContext _ctx;
        private readonly ulong _vaListAddress;
        private uint _gpOffset;
        private uint _fpOffset;
        private ulong _overflowArgArea;
        private readonly ulong _regSaveArea;

        public SysVAmd64VaListCursor(
            CpuContext ctx,
            ulong vaListAddress,
            uint gpOffset,
            uint fpOffset,
            ulong overflowArgArea,
            ulong regSaveArea)
        {
            _ctx = ctx;
            _vaListAddress = vaListAddress;
            _gpOffset = gpOffset;
            _fpOffset = fpOffset;
            _overflowArgArea = overflowArgArea;
            _regSaveArea = regSaveArea;
        }

        public ulong NextGpArg()
        {
            ulong readAddress;
            if (_regSaveArea != 0 && _gpOffset <= GpSaveAreaLimit - 8)
            {
                readAddress = _regSaveArea + _gpOffset;
                _gpOffset += 8;
            }
            else
            {
                readAddress = _overflowArgArea;
                _overflowArgArea += 8;
            }

            return TryReadUInt64Compat(_ctx, readAddress, out var value) ? value : 0;
        }

        public double NextFloatArg()
        {
            ulong readAddress;
            if (_regSaveArea != 0 && _fpOffset <= FpSaveAreaLimit - 16)
            {
                readAddress = _regSaveArea + _fpOffset;
                _fpOffset += 16;
            }
            else
            {
                readAddress = _overflowArgArea;
                _overflowArgArea += 8;
            }

            return TryReadUInt64Compat(_ctx, readAddress, out var rawBits)
                ? BitConverter.Int64BitsToDouble(unchecked((long)rawBits))
                : 0.0;
        }

        public uint GpOffset => _gpOffset;

        public uint FpOffset => _fpOffset;

        public ulong OverflowArgArea => _overflowArgArea;

        public ulong RegSaveArea => _regSaveArea;
    }



    private static bool TryReserveGuestVirtualRange(
        CpuContext ctx,
        ulong desiredAddress,
        ulong length,
        int protection,
        ulong alignment,
        out ulong mappedAddress)
    {
        var executable = (protection & OrbisProtCpuExec) != 0;
        return KernelVirtualRangeAllocator.TryReserve(
            ctx,
            desiredAddress,
            length,
            executable,
            alignment,
            allowSearch: true,
            allowAllocateAtAlternative: false,
            "reserve range",
            out mappedAddress);
    }



    private static FileAccess ResolveOpenAccess(int flags)
    {
        if ((flags & O_RDWR) == O_RDWR)
        {
            return FileAccess.ReadWrite;
        }

        if ((flags & O_WRONLY) == O_WRONLY)
        {
            return FileAccess.Write;
        }

        return FileAccess.Read;
    }

    private static FileMode ResolveOpenMode(int flags, FileAccess access)
    {
        var create = (flags & O_CREAT) != 0;
        var truncate = (flags & O_TRUNC) != 0;
        if (create && truncate)
        {
            return FileMode.Create;
        }

        if (create)
        {
            return FileMode.OpenOrCreate;
        }

        if (truncate)
        {
            return access == FileAccess.Read ? FileMode.Open : FileMode.Truncate;
        }

        return FileMode.Open;
    }

    // Resolution is pure text work plus a per-component reparse-point check, but a
    // resource streamer resolves the same paths hundreds of thousands of times through
    // sceKernelAprResolveFilepathsToIdsAndFileSizes. Memoize the mapping and drop it
    // whenever the mount table changes, which is the only input that can change an
    // already-computed answer.
    // Each entry records the mount-root configuration it was computed under, so a
    // host configuration change cannot serve a stale answer.
    private static readonly ConcurrentDictionary<string, (string Root, string Path, bool ReadOnly)> _resolvedGuestPaths =
        new(StringComparer.Ordinal);
    private const int ResolvedGuestPathCacheLimit = 1 << 20;
    // ConcurrentDictionary.Count takes every bucket lock, which on a path resolved by
    // a dozen guest threads at once costs far more than the resolution it guards.
    private static int _resolvedGuestPathCount;

    internal static void InvalidateResolvedGuestPaths()
    {
        _resolvedGuestPaths.Clear();
        Interlocked.Exchange(ref _resolvedGuestPathCount, 0);
    }

    // Every mount root a built-in branch can use. Resolution depends on nothing else
    // that changes at runtime (the mount table clears the cache itself), so a memoized
    // answer stays valid exactly as long as this token does.
    private static string RootConfigurationToken() =>
        string.Concat(
            Environment.GetEnvironmentVariable("SHARPEMU_APP0_DIR"), "|",
            Environment.GetEnvironmentVariable("SHARPEMU_HOSTAPP_DIR"), "|",
            Environment.GetEnvironmentVariable("SHARPEMU_HOST_DIR"), "|",
            Environment.GetEnvironmentVariable("SHARPEMU_DEVLOG_APP_DIR"), "|",
            Environment.GetEnvironmentVariable("SHARPEMU_TEMP0_DIR"), "|",
            Environment.GetEnvironmentVariable("SHARPEMU_DOWNLOAD0_DIR"), "|",
            Environment.GetEnvironmentVariable("SHARPEMU_SAVEDATA_DIR"));

    public static string ResolveGuestPath(string guestPath) => ResolveGuestPath(guestPath, out _);

    private static string ResolveGuestPath(string guestPath, out bool readOnly)
    {
        readOnly = false;
        if (string.IsNullOrWhiteSpace(guestPath))
        {
            return guestPath;
        }

        var roots = RootConfigurationToken();
        if (_resolvedGuestPaths.TryGetValue(guestPath, out var memoized) &&
            string.Equals(memoized.Root, roots, StringComparison.Ordinal))
        {
            readOnly = memoized.ReadOnly || IsOnArchiveMount(memoized.Path);
            return GameFileOverlay.ResolveFile(memoized.Path);
        }

        var resolved = ResolveGuestPathUncached(guestPath, out readOnly);
        // Only a successful resolution is memoized: a denial is a containment
        // decision about the host filesystem's current shape, so it stays live.
        if (!string.IsNullOrEmpty(resolved) &&
            Volatile.Read(ref _resolvedGuestPathCount) < ResolvedGuestPathCacheLimit &&
            _resolvedGuestPaths.TryAdd(guestPath, (roots, resolved, readOnly)))
        {
            Interlocked.Increment(ref _resolvedGuestPathCount);
        }

        readOnly |= IsOnArchiveMount(resolved);
        return GameFileOverlay.ResolveFile(resolved);
    }

    private static bool IsOnArchiveMount(string path) => App0Archive.IsUnderMount(path);

    private static string ResolveGuestPathUncached(string guestPath, out bool readOnly)
    {
        if (TryResolveRegisteredGuestMount(guestPath, out var mountedPath, out var mountPrefixMatched, out readOnly))
        {
            return mountedPath;
        }

        // A registered mount claimed this path by prefix but denied it (failed
        // containment or a reparse point inside the mount). That denial is
        // authoritative: do NOT fall through to the built-in branches below,
        // which could re-resolve an overlapping prefix (e.g. a registered
        // "/app0" vs the built-in SHARPEMU_APP0_DIR branch) against a different
        // root and turn the denial back into a resolution.
        if (mountPrefixMatched)
        {
            return string.Empty;
        }

        if (guestPath.StartsWith("/devlog/app/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = NormalizeMountRelativePath(guestPath["/devlog/app/".Length..]);
            return CombineWithinMount(ResolveDevlogAppRoot(), relative);
        }

        if (guestPath.StartsWith("devlog/app/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = NormalizeMountRelativePath(guestPath["devlog/app/".Length..]);
            return CombineWithinMount(ResolveDevlogAppRoot(), relative);
        }

        if (string.Equals(guestPath, "/devlog/app", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(guestPath, "devlog/app", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveDevlogAppRoot();
        }

        if (guestPath.StartsWith("/temp0/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = NormalizeMountRelativePath(guestPath["/temp0/".Length..]);
            return CombineWithinMount(ResolveTemp0Root(), relative);
        }

        if (string.Equals(guestPath, "/temp0", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveTemp0Root();
        }

        if (guestPath.StartsWith("/data/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = NormalizeMountRelativePath(guestPath["/data/".Length..]);
            return CombineWithinMount(ResolveGuestDataRoot(), relative);
        }

        if (guestPath.StartsWith("data/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = NormalizeMountRelativePath(guestPath["data/".Length..]);
            return CombineWithinMount(ResolveGuestDataRoot(), relative);
        }

        if (string.Equals(guestPath, "/data", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(guestPath, "data", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveGuestDataRoot();
        }

        if (guestPath.StartsWith("/download0/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = NormalizeMountRelativePath(guestPath["/download0/".Length..]);
            return CombineWithinMount(ResolveDownload0Root(), relative);
        }

        if (guestPath.StartsWith("download0/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = NormalizeMountRelativePath(guestPath["download0/".Length..]);
            return CombineWithinMount(ResolveDownload0Root(), relative);
        }

        if (string.Equals(guestPath, "/download0", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(guestPath, "download0", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveDownload0Root();
        }

        if (guestPath.StartsWith("/host/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = NormalizeMountRelativePath(guestPath["/host/".Length..]);
            return CombineWithinMount(ResolveHostRoot(), relative);
        }

        if (guestPath.StartsWith("host/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = NormalizeMountRelativePath(guestPath["host/".Length..]);
            return CombineWithinMount(ResolveHostRoot(), relative);
        }

        if (string.Equals(guestPath, "/host", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(guestPath, "host", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveHostRoot();
        }

        if (guestPath.StartsWith("/hostapp/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = NormalizeMountRelativePath(guestPath["/hostapp/".Length..]);
            return CombineWithinMount(ResolveHostappRoot(), relative);
        }

        if (guestPath.StartsWith("hostapp/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = NormalizeMountRelativePath(guestPath["hostapp/".Length..]);
            return CombineWithinMount(ResolveHostappRoot(), relative);
        }

        if (string.Equals(guestPath, "/hostapp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(guestPath, "hostapp", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveHostappRoot();
        }

        var app0Root = ResolveApp0Root();
        if (!string.IsNullOrWhiteSpace(app0Root))
        {
            readOnly = !_writableApp0;
            if (string.Equals(guestPath, "$", StringComparison.Ordinal) ||
                string.Equals(guestPath, "$/", StringComparison.Ordinal) ||
                string.Equals(guestPath, "$\\", StringComparison.Ordinal))
            {
                return app0Root;
            }

            if (guestPath.StartsWith("$/", StringComparison.Ordinal) ||
                guestPath.StartsWith("$\\", StringComparison.Ordinal))
            {
                var relative = NormalizeMountRelativePath(guestPath[2..]);
                return CombineWithinMount(app0Root, relative);
            }

            if (string.Equals(guestPath, "/app0", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(guestPath, "app0", StringComparison.OrdinalIgnoreCase))
            {
                return app0Root;
            }

            if (guestPath.StartsWith("/app0/", StringComparison.OrdinalIgnoreCase))
            {
                var relative = NormalizeMountRelativePath(guestPath["/app0/".Length..]);
                return CombineWithinMount(app0Root, relative);
            }

            if (guestPath.StartsWith("app0/", StringComparison.OrdinalIgnoreCase))
            {
                var relative = NormalizeMountRelativePath(guestPath["app0/".Length..]);
                return CombineWithinMount(app0Root, relative);
            }

            if (string.Equals(guestPath, "/contents", StringComparison.OrdinalIgnoreCase))
            {
                return CombineWithinMount(app0Root, "contents");
            }

            if (guestPath.StartsWith("/contents/", StringComparison.OrdinalIgnoreCase))
            {
                var relative = NormalizeMountRelativePath(guestPath[1..]);
                return CombineWithinMount(app0Root, relative);
            }

            if (!Path.IsPathFullyQualified(guestPath) &&
                !guestPath.StartsWith("/", StringComparison.Ordinal) &&
                !guestPath.StartsWith("\\", StringComparison.Ordinal))
            {
                var relative = NormalizeMountRelativePath(guestPath);
                return CombineWithinMount(app0Root, relative);
            }
        }

        // Default-deny: a guest path that matched no mount prefix must NOT be
        // handed back verbatim as a host path. Returning it raw let any absolute
        // guest path address the host filesystem directly ("/etc/passwd",
        // "C:\\Windows\\...") because it is already fully qualified and skips the
        // relative-path app0 fallback above. Callers treat an empty host path as
        // "resolves to nothing" and fail the syscall with NOT_FOUND.
        return string.Empty;
    }

    private static bool TryResolveRegisteredGuestMount(
        string guestPath,
        out string hostPath,
        out bool mountPrefixMatched,
        out bool readOnly)
    {
        readOnly = false;
        hostPath = string.Empty;
        mountPrefixMatched = false;
        var normalizedGuestPath = NormalizeGuestStatCachePath(guestPath);
        if (normalizedGuestPath is null)
        {
            return false;
        }

        string? matchedMountPoint = null;
        string? matchedHostRoot = null;
        lock (_guestMountGate)
        {
            foreach (var (mountPoint, hostRoot) in _guestMounts)
            {
                if ((string.Equals(normalizedGuestPath, mountPoint, StringComparison.OrdinalIgnoreCase) ||
                     normalizedGuestPath.StartsWith(mountPoint + "/", StringComparison.OrdinalIgnoreCase)) &&
                    (matchedMountPoint is null || mountPoint.Length > matchedMountPoint.Length))
                {
                    matchedMountPoint = mountPoint;
                    matchedHostRoot = hostRoot.Root;
                    readOnly = hostRoot.ReadOnly;
                }
            }
        }

        if (matchedMountPoint is null || matchedHostRoot is null)
        {
            return false;
        }

        // A registered mount owns this prefix. Whatever the outcome below
        // (containment or reparse denial), the caller must NOT fall through to a
        // built-in branch for the same prefix, or a denied path could be
        // re-resolved against a different root.
        mountPrefixMatched = true;

        var relativePath = normalizedGuestPath[matchedMountPoint.Length..].TrimStart('/');
        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(
                matchedHostRoot,
                NormalizeMountRelativePath(relativePath)));
        }
        catch (Exception ex) when (
            ex is IOException or ArgumentException or NotSupportedException)
        {
            // The relative part comes from an untrusted guest path; a crafted
            // over-long or invalid path can make GetFullPath throw. Fail closed
            // rather than propagate out of ResolveGuestPath (which callers invoke
            // outside their try blocks).
            return false;
        }

        var rootWithSeparator = Path.TrimEndingDirectorySeparator(matchedHostRoot) + Path.DirectorySeparatorChar;
        // Host-semantics comparison: an ignore-case check on a case-sensitive
        // host would let a relative path escape into a sibling directory that
        // differs from the mount root only by case (root ".../Save" vs
        // sibling ".../save").
        if (!string.Equals(candidate, matchedHostRoot, HostFsPath.Comparison) &&
            !candidate.StartsWith(rootWithSeparator, HostFsPath.Comparison))
        {
            return false;
        }

        // Textual containment does not follow symlinks/junctions; refuse a
        // reparse point planted inside the mount that would redirect onto the
        // host filesystem. See EscapesMountViaReparsePoint.
        if (EscapesMountViaReparsePoint(Path.GetFullPath(matchedHostRoot), candidate))
        {
            return false;
        }

        hostPath = candidate;
        return true;
    }

    private static string? ResolveApp0Root()
    {
        var cached = Volatile.Read(ref _cachedApp0Root);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        var configured = Environment.GetEnvironmentVariable("SHARPEMU_APP0_DIR");
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        Interlocked.CompareExchange(ref _cachedApp0Root, configured, null);
        return _cachedApp0Root;
    }

    // Resolves "." and ".." inside a mount-relative guest path and clamps the
    // result at the mount root, so a guest path can never escape into the host
    // filesystem. Unreal Engine titles depend on this: their base directory is
    // <app>/binaries/<platform>, so they address content with "../../../"
    // prefixes that land back inside /app0 on real hardware. Combining those
    // raw against the app0 root walked out of the game folder entirely, so the
    // title enumerated an unrelated host directory and never found its .pak files.
    private static string NormalizeMountRelativePath(string relativePath)
    {
        var segments = relativePath.Split(
            new[] { '/', '\\' },
            StringSplitOptions.RemoveEmptyEntries);
        var resolved = new List<string>(segments.Length);
        foreach (var segment in segments)
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (resolved.Count > 0)
                {
                    resolved.RemoveAt(resolved.Count - 1);
                }

                continue;
            }

            resolved.Add(segment);
        }

        return string.Join(Path.DirectorySeparatorChar, resolved);
    }

    // Combines a mount-relative guest path onto a built-in mount root and
    // re-verifies the result stays under that root. NormalizeMountRelativePath
    // strips "." / ".." but splits only on separators, so a drive-qualified
    // token like "C:" survives as a segment; Path.Combine then DISCARDS the
    // mount root because its second argument is drive-rooted, yielding a raw
    // host path such as "C:\Windows\...". Re-resolving with Path.GetFullPath and
    // checking containment (the same guard TryResolveRegisteredGuestMount uses)
    // rejects that escape. Returns string.Empty on denial, which callers treat
    // as an unresolved path.
    private static string CombineWithinMount(string mountRoot, string relative)
    {
        string fullRoot;
        string candidate;
        try
        {
            fullRoot = _fullMountRoots.GetOrAdd(mountRoot, static root => Path.GetFullPath(root));
            candidate = Path.GetFullPath(Path.Combine(fullRoot, relative));
        }
        catch (Exception ex) when (
            ex is IOException or ArgumentException or NotSupportedException)
        {
            // The relative part comes from an untrusted guest path; a crafted
            // over-long or invalid path can make GetFullPath throw. Fail closed
            // rather than propagate out of ResolveGuestPath (which callers invoke
            // outside their try blocks).
            return string.Empty;
        }

        var rootWithSeparator =
            Path.TrimEndingDirectorySeparator(fullRoot) + Path.DirectorySeparatorChar;
        if (!string.Equals(candidate, fullRoot, HostFsPath.Comparison) &&
            !candidate.StartsWith(rootWithSeparator, HostFsPath.Comparison))
        {
            return string.Empty;
        }

        if (EscapesMountViaReparsePoint(fullRoot, candidate))
        {
            return string.Empty;
        }

        return candidate;
    }

    // Lexical containment (Path.GetFullPath + StartsWith) proves the TEXTUAL
    // path stays under the mount root, but it does not follow symlinks or
    // Windows junctions. A malicious game dump can plant a reparse point inside
    // an otherwise-contained mount (e.g. "/app0/link" -> "/") so that
    // "/app0/link/etc/passwd" passes the textual check yet resolves onto the
    // host filesystem. Walk each already-existing component from the mount root
    // down to the candidate and refuse if any is a reparse point. Components
    // that do not yet exist (e.g. an O_CREAT target and its parents) carry no
    // link to follow and are simply skipped. Mirrors the reparse rejection in
    // AvPlayerExports.TryResolveSandboxedFile.
    private static bool EscapesMountViaReparsePoint(string mountRoot, string candidate)
    {
        var rootTrimmed = Path.TrimEndingDirectorySeparator(mountRoot);
        if (string.Equals(candidate, rootTrimmed, HostFsPath.Comparison))
        {
            return false;
        }

        // Callers pass full paths; one already under the root needs no renormalization.
        var relative = candidate.Length > rootTrimmed.Length + 1 &&
            candidate.StartsWith(rootTrimmed, HostFsPath.Comparison) &&
            candidate[rootTrimmed.Length] == Path.DirectorySeparatorChar
                ? candidate[(rootTrimmed.Length + 1)..]
                : Path.GetRelativePath(rootTrimmed, candidate);
        // A leading ".." segment means the candidate is not under the root. Match
        // the segment precisely: bare ".." or a "../" prefix, NOT a legitimate
        // file merely named "..foo". This branch is a defensive fallback (lexical
        // containment already passed before it runs), so it fails closed.
        if (relative == "." || relative == ".." || Path.IsPathRooted(relative) ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            // Not actually under the root (should have been caught lexically);
            // treat as an escape rather than walk outside it.
            return true;
        }

        var current = rootTrimmed;
        foreach (var segment in relative.Split(
                     Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            // Each component is checked once with its own lstat. Listing the parent instead
            // stats every entry of that directory (.NET fills attributes per entry), so a game
            // image with large directories paid for files it never opens: Demon's Souls spent
            // ~9 s of its load in those stats.
            if (_verifiedMountComponents.ContainsKey(current))
            {
                continue;
            }

            try
            {
                // One lstat answers both questions a resolved asset path asks: whether the
                // component is a link, and (for the file itself) its size for APR resolution.
                var component = new FileInfo(current);
                var attributes = component.Attributes;
                if ((int)attributes == -1)
                {
                    // Component does not exist yet (create path); nothing to follow.
                    break;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }

                if ((attributes & FileAttributes.Directory) == 0)
                {
                    _aprFileSizeCache.TryAdd(current, component.Length < 0 ? 0UL : unchecked((ulong)component.Length));
                }

                _verifiedMountComponents.TryAdd(current, 0);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Component does not exist yet (create path); nothing to follow.
                break;
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // The path comes from an untrusted dump, so a crafted over-long,
                // invalid-char, or unreadable intermediate component can make
                // GetAttributes throw. Fail closed: if containment cannot be
                // verified, treat it as an escape rather than let the exception
                // crash the syscall (ResolveGuestPath runs outside the callers'
                // try blocks).
                if (ex is UnauthorizedAccessException)
                {
                    SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(current);
                }

                return true;
            }
        }

        return false;
    }

    private static string ResolveDevlogAppRoot()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("SHARPEMU_DEVLOG_APP_DIR");
        string root;
        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            root = Path.GetFullPath(configuredRoot);
        }
        else
        {
            root = Path.Combine(ResolveGameLogRoot(), "devlog", "app");
        }

        Directory.CreateDirectory(root);
        return root;
    }

    internal static string ResolveTemp0Root()
    {
        const string temp0VariableName = "SHARPEMU_TEMP0_DIR";
        var configuredRoot = Environment.GetEnvironmentVariable(temp0VariableName);
        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            return Path.GetFullPath(configuredRoot);
        }

        var app0Root = Environment.GetEnvironmentVariable("SHARPEMU_APP0_DIR");
        var appName = string.IsNullOrWhiteSpace(app0Root)
            ? "default"
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(app0Root));
        if (string.IsNullOrWhiteSpace(appName))
        {
            appName = "default";
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        appName = new string(appName.Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray());
        var root = Path.Combine(Path.GetTempPath(), "SharpEmu", "temp0", appName, Path.GetRandomFileName());
        Environment.SetEnvironmentVariable(temp0VariableName, root);
        return root;
    }

    // The console's writable data partition. Titles keep settings, caches and
    // logs under /data, and some refuse to start when it is missing.
    private static string ResolveGuestDataRoot()
    {
        var cached = Volatile.Read(ref _cachedGuestDataRoot);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        const string dataVariableName = "SHARPEMU_GUEST_DATA_DIR";
        var configuredRoot = Environment.GetEnvironmentVariable(dataVariableName);
        string root;
        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            root = Path.GetFullPath(configuredRoot);
        }
        else
        {
            root = Path.Combine(GetPerAppWritableRoot(), "data");
            Environment.SetEnvironmentVariable(dataVariableName, root);
        }

        Directory.CreateDirectory(root);
        Interlocked.CompareExchange(ref _cachedGuestDataRoot, root, null);
        return _cachedGuestDataRoot;
    }

    private static string ResolveDownload0Root()
    {
        var cached = Volatile.Read(ref _cachedDownload0Root);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        const string download0VariableName = "SHARPEMU_DOWNLOAD0_DIR";
        var configuredRoot = Environment.GetEnvironmentVariable(download0VariableName);
        string root;
        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            root = Path.GetFullPath(configuredRoot);
        }
        else
        {
            root = Path.Combine(GetPerAppWritableRoot(), "download0");
            Environment.SetEnvironmentVariable(download0VariableName, root);
        }

        Directory.CreateDirectory(root);
        Interlocked.CompareExchange(ref _cachedDownload0Root, root, null);
        return _cachedDownload0Root;
    }

    private static string ResolveHostRoot()
    {
        const string hostVariableName = "SHARPEMU_HOST_DIR";
        var configuredRoot = Environment.GetEnvironmentVariable(hostVariableName);
        string root;
        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            root = Path.GetFullPath(configuredRoot);
        }
        else
        {
            root = Path.Combine(ResolveGameLogRoot(), "host");
        }

        Directory.CreateDirectory(root);
        return root;
    }

    private static string ResolveHostappRoot()
    {
        const string hostappVariableName = "SHARPEMU_HOSTAPP_DIR";
        var configuredRoot = Environment.GetEnvironmentVariable(hostappVariableName);
        string root;
        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            root = Path.GetFullPath(configuredRoot);
        }
        else
        {
            root = Path.Combine(ResolveGameLogRoot(), "hostapp");
        }

        Directory.CreateDirectory(root);
        return root;
    }

    private static string ResolveGameLogRoot() =>
        Path.GetFullPath(Path.Combine(
            SharpEmuPaths.DataRoot,
            "user",
            "game_logs",
            Volatile.Read(ref _applicationTitleId)));

    private static string GetPerAppWritableRoot()
    {
        var app0Root = Environment.GetEnvironmentVariable("SHARPEMU_APP0_DIR");
        var appName = string.IsNullOrWhiteSpace(app0Root)
            ? "default"
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(app0Root));
        if (string.IsNullOrWhiteSpace(appName))
        {
            appName = "default";
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        appName = new string(appName.Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray());
        return Path.Combine(SharpEmuPaths.DataRoot, "user", "temp", appName);
    }

    private static void EnsureOpenParentDirectoryExists(string guestPath, string hostPath, int flags)
    {
        if (string.IsNullOrWhiteSpace(hostPath))
        {
            return;
        }

        var shouldCreateParent =
            (flags & O_CREAT) != 0 ||
            guestPath.StartsWith("/devlog/app/", StringComparison.OrdinalIgnoreCase) ||
            guestPath.StartsWith("devlog/app/", StringComparison.OrdinalIgnoreCase);
        if (!shouldCreateParent)
        {
            return;
        }

        var parentDirectory = Path.GetDirectoryName(hostPath);
        if (!string.IsNullOrWhiteSpace(parentDirectory))
        {
            Directory.CreateDirectory(parentDirectory);
        }
    }

    private static bool IsMutatingOpen(int flags) =>
        (flags & (O_WRONLY | O_RDWR | O_CREAT | O_TRUNC | O_APPEND)) != 0;

    // Dev-build dumps (unpackaged UE titles, etc.) may write their Saved/ tree under
    // /app0, which is read-only on retail hardware. Opt in via SHARPEMU_WRITABLE_APP0=1
    // to allow those writes so such dumps can boot; defaults off to keep retail semantics.
    private static readonly bool _writableApp0 =
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_WRITABLE_APP0"), "1", StringComparison.Ordinal);

    public static bool IsReadOnlyGuestMutationPath(string guestPath)
    {
        return !string.IsNullOrEmpty(ResolveGuestPath(guestPath, out var readOnly)) && readOnly;
    }

    private static bool TryReadCString(CpuContext ctx, ulong address, ulong maxLength, out byte[] bytes)
    {
        return TryReadBytesUntilNull(ctx, address, maxLength, 1_048_576, out bytes);
    }

    private static bool TryReadBytesUntilNull(
        CpuContext ctx,
        ulong address,
        ulong maxLength,
        int hardLimit,
        out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (address == 0)
        {
            return false;
        }

        var limit = (int)Math.Min(maxLength, (ulong)Math.Max(0, hardLimit));
        if (limit == 0)
        {
            return true;
        }

        const int maxChunkSize = 4096;
        const int inlineChunkSize = 256;
        Span<byte> inlineChunk = stackalloc byte[inlineChunkSize];
        var firstPageRemaining = maxChunkSize - (int)(address & (maxChunkSize - 1));
        var firstReadLength = Math.Min(limit, Math.Min(inlineChunkSize, firstPageRemaining));
        var firstSpan = inlineChunk[..firstReadLength];
        ulong offset = 0;
        if (TryReadCompat(ctx, address, firstSpan))
        {
            var nulIndex = firstSpan.IndexOf((byte)0);
            if (nulIndex >= 0)
            {
                bytes = firstSpan[..nulIndex].ToArray();
                return true;
            }

            offset = unchecked((ulong)firstReadLength);
        }

        var chunk = GC.AllocateUninitializedArray<byte>(Math.Min(maxChunkSize, limit));
        var writer = new ArrayBufferWriter<byte>(Math.Min(limit, 256));
        if (offset != 0)
        {
            firstSpan.CopyTo(writer.GetSpan(firstReadLength));
            writer.Advance(firstReadLength);
        }

        Span<byte> one = stackalloc byte[1];
        while (offset < (ulong)limit)
        {
            var current = address + offset;
            if (current < address)
            {
                return false;
            }

            var pageRemaining = maxChunkSize - (int)(current & (maxChunkSize - 1));
            var remaining = (int)Math.Min((ulong)limit - offset, (ulong)Math.Min(chunk.Length, pageRemaining));
            var span = chunk.AsSpan(0, remaining);
            if (TryReadCompat(ctx, current, span))
            {
                var nulIndex = span.IndexOf((byte)0);
                var copyLength = nulIndex >= 0 ? nulIndex : remaining;
                if (copyLength > 0)
                {
                    span[..copyLength].CopyTo(writer.GetSpan(copyLength));
                    writer.Advance(copyLength);
                }

                if (nulIndex >= 0)
                {
                    bytes = writer.WrittenSpan.ToArray();
                    return true;
                }

                offset += (ulong)remaining;
                continue;
            }

            if (!TryReadCompat(ctx, current, one))
            {
                return false;
            }

            if (one[0] == 0)
            {
                bytes = writer.WrittenSpan.ToArray();
                return true;
            }

            one.CopyTo(writer.GetSpan(1));
            writer.Advance(1);
            offset++;
        }

        bytes = writer.WrittenSpan.ToArray();
        return true;
    }

    private static bool TryCompareStrings(CpuContext ctx, ulong left, ulong right, ulong limit, out int compare)
    {
        compare = 0;
        if (left == 0 || right == 0)
        {
            return false;
        }

        var max = limit == ulong.MaxValue ? 1_048_576UL : Math.Min(limit, 1_048_576UL);
        Span<byte> leftByte = stackalloc byte[1];
        Span<byte> rightByte = stackalloc byte[1];
        for (ulong i = 0; i < max; i++)
        {
            if (!TryReadCompat(ctx, left + i, leftByte) ||
                !TryReadCompat(ctx, right + i, rightByte))
            {
                return false;
            }

            compare = leftByte[0] - rightByte[0];
            if (compare != 0 || leftByte[0] == 0 || rightByte[0] == 0)
            {
                return true;
            }
        }

        compare = 0;
        return true;
    }

    private static bool TryReadWideCString(CpuContext ctx, ulong address, ulong maxLength, out ushort[] units)
    {
        return TryReadWideCStringCore(ctx, address, maxLength, out units, out _);
    }

    private static bool TryReadWideCStringBounded(CpuContext ctx, ulong address, ulong maxLength, out ushort[] units, out bool terminated)
    {
        return TryReadWideCStringCore(ctx, address, maxLength, out units, out terminated);
    }

    private static bool TryReadWideCStringCore(
        CpuContext ctx,
        ulong address,
        ulong maxLength,
        out ushort[] units,
        out bool terminated)
    {
        units = Array.Empty<ushort>();
        terminated = false;
        if (address == 0)
        {
            return false;
        }

        var limit = (int)Math.Min(maxLength, 1_048_576UL);
        var buffer = new List<ushort>(Math.Min(limit, 256));
        const int maxReadBytes = 4096;
        var readBuffer = GC.AllocateUninitializedArray<byte>(
            Math.Min(maxReadBytes, Math.Max(WideCharSize, limit * WideCharSize)));
        var index = 0;
        while (index < limit)
        {
            var unitAddress = address + ((ulong)index * WideCharSize);
            if (unitAddress < address)
            {
                return false;
            }

            var remainingBytes = (limit - index) * WideCharSize;
            var pageBytesRemaining = maxReadBytes -
                (int)(unitAddress & (maxReadBytes - 1));
            var readBytes = Math.Min(
                readBuffer.Length,
                Math.Min(pageBytesRemaining, remainingBytes));
            readBytes &= ~(WideCharSize - 1);
            if (readBytes == 0 ||
                !TryReadCompat(ctx, unitAddress, readBuffer.AsSpan(0, readBytes)))
            {
                return false;
            }

            for (var offset = 0; offset < readBytes; offset += WideCharSize)
            {
                var unit = BinaryPrimitives.ReadUInt16LittleEndian(
                    readBuffer.AsSpan(offset, WideCharSize));
                if (unit == 0)
                {
                    terminated = true;
                    units = buffer.ToArray();
                    return true;
                }

                buffer.Add(unit);
                index++;
            }
        }

        units = buffer.ToArray();
        return true;
    }

    private static bool TryCompareWideStrings(CpuContext ctx, ulong left, ulong right, ulong limit, out int compare)
    {
        compare = 0;
        if (left == 0 || right == 0)
        {
            return false;
        }

        var max = limit == ulong.MaxValue ? 1_048_576UL : Math.Min(limit, 1_048_576UL);
        for (ulong i = 0; i < max; i++)
        {
            if (!TryReadUInt16Compat(ctx, left + (i * WideCharSize), out var leftUnit) ||
                !TryReadUInt16Compat(ctx, right + (i * WideCharSize), out var rightUnit))
            {
                return false;
            }

            compare = leftUnit == rightUnit ? 0 : leftUnit < rightUnit ? -1 : 1;
            if (compare != 0 || leftUnit == 0 || rightUnit == 0)
            {
                return true;
            }
        }

        compare = 0;
        return true;
    }

    private static byte[] EncodeWideUnits(ReadOnlySpan<ushort> units)
    {
        var bytes = new byte[units.Length * WideCharSize];
        for (var i = 0; i < units.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(
                bytes.AsSpan(i * WideCharSize, WideCharSize),
                units[i]);
        }

        return bytes;
    }

    private static string DecodeWideUnits(ReadOnlySpan<ushort> units)
    {
        if (units.IsEmpty)
        {
            return string.Empty;
        }

        return new string(MemoryMarshal.Cast<ushort, char>(units));
    }

    private static bool TryConvertWideScalarToString(ushort scalar, out string text)
    {
        text = ((char)scalar).ToString();
        return true;
    }

    private static byte[] EncodeWideUnitsWithTerminator(ReadOnlySpan<ushort> units)
    {
        var bytes = new byte[(units.Length + 1) * WideCharSize];
        EncodeWideUnits(units).CopyTo(bytes, 0);
        return bytes;
    }

    private static bool TryWriteWideTerminator(CpuContext ctx, ulong address)
    {
        Span<byte> terminator = stackalloc byte[WideCharSize];
        terminator.Clear();
        return TryWriteCompat(ctx, address, terminator);
    }

    private static bool TryZeroWideDestination(CpuContext ctx, ulong destination, ulong destinationCount)
    {
        return destination == 0 || destinationCount == 0 || TryWriteWideTerminator(ctx, destination);
    }

    public static bool TryReadNullTerminatedUtf8(CpuContext ctx, ulong address, int maxLength, out string value)
    {
        value = string.Empty;
        if (address == 0 || maxLength <= 0)
        {
            return false;
        }

        if (!TryReadBytesUntilNull(ctx, address, (ulong)maxLength, maxLength, out var bytes))
        {
            return false;
        }

        value = Encoding.UTF8.GetString(bytes);
        return true;
    }

    private static bool TryResolveAprFilepath(CpuContext ctx, ulong pathListAddress, ulong index, out string guestPath)
    {
        guestPath = string.Empty;
        if (TryReadAprPathPointer(ctx, pathListAddress + (index * sizeof(ulong)), out guestPath))
        {
            return true;
        }

        if (index != 0)
        {
            return false;
        }

        if (TryReadAprPathText(ctx, pathListAddress, out guestPath))
        {
            return true;
        }

        const ulong scanLimit = 0x40;
        for (ulong offset = 0; offset < scanLimit; offset += sizeof(ulong))
        {
            if (TryReadAprPathPointer(ctx, pathListAddress + offset, out guestPath))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryReadAprPathPointer(CpuContext ctx, ulong pointerAddress, out string guestPath)
    {
        guestPath = string.Empty;
        if (!ctx.TryReadUInt64(pointerAddress, out var candidatePath) || candidatePath == 0)
        {
            return false;
        }

        return TryReadAprPathText(ctx, candidatePath, out guestPath);
    }

    private static bool TryReadAprPathText(CpuContext ctx, ulong address, out string guestPath)
    {
        guestPath = string.Empty;
        if (TryReadNullTerminatedUtf8(ctx, address, MaxGuestStringLength, out guestPath) &&
            !string.IsNullOrWhiteSpace(guestPath))
        {
            return true;
        }

        if (!TryReadWideCString(ctx, address, MaxGuestStringLength, out var wideUnits))
        {
            return false;
        }

        guestPath = DecodeWideUnits(wideUnits);
        return !string.IsNullOrWhiteSpace(guestPath);
    }

    internal static bool TryReadCompat(CpuContext ctx, ulong address, Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return true;
        }

        if (ctx.Memory.TryRead(address, destination))
        {
            return true;
        }

        // Libc heap allocations are checked from the allocation table first: the host
        // page query only knows emulator mappings on Linux and macOS.
        if (!TryReadTrackedLibcHeap(address, destination) &&
            !TryReadHostMemory(address, destination))
        {
            return false;
        }

        var recoveryIndex = Interlocked.Increment(ref _hostMemoryReadFallbackCount);
        if (recoveryIndex <= 8)
        {
            Console.Error.WriteLine(
                $"[LOADER][WARNING] host-read fallback#{recoveryIndex}: addr=0x{address:X16} len=0x{destination.Length:X}");
        }

        return true;
    }

    private static bool TryReadUInt32Compat(CpuContext ctx, ulong address, out uint value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        if (!TryReadCompat(ctx, address, bytes))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        return true;
    }

    private static bool TryReadUInt16Compat(CpuContext ctx, ulong address, out ushort value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ushort)];
        if (!TryReadCompat(ctx, address, bytes))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        return true;
    }

    internal static bool TryReadUInt64Compat(CpuContext ctx, ulong address, out ulong value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        if (!TryReadCompat(ctx, address, bytes))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        return true;
    }

    private static bool TryWriteCompat(CpuContext ctx, ulong address, ReadOnlySpan<byte> source)
    {
        if (source.IsEmpty)
        {
            return true;
        }

        if (ctx.Memory.TryWrite(address, source))
        {
            return true;
        }

        if (!TryWriteTrackedLibcHeap(address, source) &&
            !TryWriteHostMemory(address, source))
        {
            return false;
        }

        var recoveryIndex = Interlocked.Increment(ref _hostMemoryWriteFallbackCount);
        if (recoveryIndex <= 8)
        {
            Console.Error.WriteLine(
                $"[LOADER][WARNING] host-write fallback#{recoveryIndex}: addr=0x{address:X16} len=0x{source.Length:X}");
        }

        return true;
    }

    private static bool TryWriteUInt32Compat(CpuContext ctx, ulong address, uint value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return TryWriteCompat(ctx, address, bytes);
    }

    internal static bool TryWriteUInt64Compat(CpuContext ctx, ulong address, ulong value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return TryWriteCompat(ctx, address, bytes);
    }

    // One transaction for the whole batch: every entry would otherwise hand the GPU worker
    // its own mapping change and wait for the GPU to drain before it could run.
    private static int KernelBatchMapCore(CpuContext ctx, int flags)
        => RunMappingTransaction(() => KernelBatchMapTransaction(ctx, flags), () => BatchOnlyAddsOutsideGpuMemory(ctx, flags));

    // Only map operations, each placing memory where the GPU has never looked.
    private static bool BatchOnlyAddsOutsideGpuMemory(CpuContext ctx, int flags)
    {
        var entriesAddress = ctx[CpuRegister.Rdi];
        var entryCount = unchecked((int)ctx[CpuRegister.Rsi]);
        if (entryCount <= 0 || entryCount > 4096)
            return false;
        for (var index = 0; index < entryCount; index++)
        {
            var entryAddress = entriesAddress + (ulong)(index * OrbisKernelBatchMapEntrySize);
            if (!TryReadBatchMapEntry(ctx, entryAddress, out var entry) ||
                entry.Operation is not (OrbisKernelMapOpMapDirect or OrbisKernelMapOpMapFlexible) ||
                !IsNewMappingOutsideGpuMemory(ctx, entryAddress + OrbisKernelBatchMapEntryStartOffset, entry.Length, unchecked((uint)flags)))
                return false;
        }

        return true;
    }

    private static int KernelBatchMapTransaction(CpuContext ctx, int flags)
    {
        var entriesAddress = ctx[CpuRegister.Rdi];
        var entryCount = unchecked((int)ctx[CpuRegister.Rsi]);
        var processedOutAddress = ctx[CpuRegister.Rdx];
        var processedCount = 0;
        var result = (int)OrbisGen2Result.ORBIS_GEN2_OK;

        for (var index = 0; index < entryCount; index++)
        {
            var entryAddress = entriesAddress + (ulong)(index * OrbisKernelBatchMapEntrySize);
            if (!TryReadBatchMapEntry(ctx, entryAddress, out var entry) ||
                entry.Length == 0 ||
                entry.Operation < OrbisKernelMapOpMapDirect ||
                entry.Operation > OrbisKernelMapOpTypeProtect)
            {
                result = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
                break;
            }

            result = entry.Operation switch
            {
                OrbisKernelMapOpMapDirect => InvokeKernelMemoryOperation(
                    ctx,
                    KernelMapDirectMemory,
                    entryAddress + OrbisKernelBatchMapEntryStartOffset,
                    entry.Length,
                    entry.Protection,
                    unchecked((ulong)(uint)flags),
                    entry.Offset,
                    0),
                OrbisKernelMapOpUnmap => InvokeKernelMemoryOperation(
                    ctx,
                    KernelMunmap,
                    entry.Start,
                    entry.Length),
                OrbisKernelMapOpProtect => InvokeKernelMemoryOperation(
                    ctx,
                    KernelMprotect,
                    entry.Start,
                    entry.Length,
                    entry.Protection),
                OrbisKernelMapOpMapFlexible => InvokeKernelMemoryOperation(
                    ctx,
                    KernelMapNamedFlexibleMemory,
                    entryAddress + OrbisKernelBatchMapEntryStartOffset,
                    entry.Length,
                    entry.Protection,
                    unchecked((ulong)(uint)flags)),
                OrbisKernelMapOpTypeProtect => InvokeKernelMemoryOperation(
                    ctx,
                    KernelMtypeprotect,
                    entry.Start,
                    entry.Length,
                    entry.Type,
                    entry.Protection),
                _ => (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT,
            };

            if (result != (int)OrbisGen2Result.ORBIS_GEN2_OK)
            {
                break;
            }

            processedCount++;
        }

        if (processedOutAddress != 0 && !TryWriteInt32(ctx, processedOutAddress, processedCount))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        return result;
    }

    internal static int InvokeKernelMemoryOperation(
        CpuContext ctx,
        Func<CpuContext, int> operation,
        ulong rdi = 0,
        ulong rsi = 0,
        ulong rdx = 0,
        ulong rcx = 0,
        ulong r8 = 0,
        ulong r9 = 0)
    {
        var savedRdi = ctx[CpuRegister.Rdi];
        var savedRsi = ctx[CpuRegister.Rsi];
        var savedRdx = ctx[CpuRegister.Rdx];
        var savedRcx = ctx[CpuRegister.Rcx];
        var savedR8 = ctx[CpuRegister.R8];
        var savedR9 = ctx[CpuRegister.R9];

        ctx[CpuRegister.Rdi] = rdi;
        ctx[CpuRegister.Rsi] = rsi;
        ctx[CpuRegister.Rdx] = rdx;
        ctx[CpuRegister.Rcx] = rcx;
        ctx[CpuRegister.R8] = r8;
        ctx[CpuRegister.R9] = r9;

        try
        {
            return operation(ctx);
        }
        finally
        {
            ctx[CpuRegister.Rdi] = savedRdi;
            ctx[CpuRegister.Rsi] = savedRsi;
            ctx[CpuRegister.Rdx] = savedRdx;
            ctx[CpuRegister.Rcx] = savedRcx;
            ctx[CpuRegister.R8] = savedR8;
            ctx[CpuRegister.R9] = savedR9;
        }
    }

    private static bool TryReadBatchMapEntry(CpuContext ctx, ulong entryAddress, out BatchMapEntry entry)
    {
        entry = default;
        if (!ctx.TryReadUInt64(entryAddress + OrbisKernelBatchMapEntryStartOffset, out var start) ||
            !ctx.TryReadUInt64(entryAddress + OrbisKernelBatchMapEntryOffsetOffset, out var offset) ||
            !ctx.TryReadUInt64(entryAddress + OrbisKernelBatchMapEntryLengthOffset, out var length))
        {
            return false;
        }

        Span<byte> protection = stackalloc byte[1];
        Span<byte> memoryType = stackalloc byte[1];
        if (!TryReadCompat(ctx, entryAddress + OrbisKernelBatchMapEntryProtectionOffset, protection) ||
            !TryReadCompat(ctx, entryAddress + OrbisKernelBatchMapEntryTypeOffset, memoryType) ||
            !TryReadUInt32Compat(ctx, entryAddress + OrbisKernelBatchMapEntryOperationOffset, out var operation))
        {
            return false;
        }

        entry = new BatchMapEntry(start, offset, length, protection[0], memoryType[0], unchecked((int)operation));
        return true;
    }

    private static bool TryApplyMappedRegionProtectionLocked(
        ulong address,
        ulong length,
        int protection,
        int? memoryType = null)
    {
        if (length == 0 || !TryAddU64(address, length, out var endAddress))
        {
            return false;
        }

        var affected = new List<MappedRegion>();
        var cursor = address;
        // Visit mappings in address order to check for gaps before any change.
        foreach (var region in _mappedRegions.Values)
        {
            if (!TryAddU64(region.Address, region.Length, out var regionEnd) || regionEnd <= cursor)
            {
                continue;
            }

            if (region.Address > cursor)
            {
                return false;
            }

            affected.Add(region);
            cursor = regionEnd >= endAddress ? endAddress : regionEnd;
            if (cursor == endAddress)
            {
                break;
            }
        }

        if (cursor != endAddress)
        {
            return false;
        }

        foreach (var region in affected)
        {
            _mappedRegions.Remove(region.Address);
        }

        foreach (var region in affected)
        {
            var regionEnd = region.Address + region.Length;
            var protectStart = Math.Max(region.Address, address);
            var protectEnd = Math.Min(regionEnd, endAddress);

            if (region.Address < protectStart)
            {
                AddMappedRegionSliceLocked(region, region.Address, protectStart, region.Protection);
            }

            AddMappedRegionSliceLocked(region, protectStart, protectEnd, protection);

            if (protectEnd < regionEnd)
            {
                AddMappedRegionSliceLocked(region, protectEnd, regionEnd, region.Protection);
            }

            if (memoryType.HasValue && region.IsDirect && TryFindDirectAllocationLocked(region.DirectStart, out var allocation))
            {
                _directAllocations.SetMemoryType(allocation.Start, memoryType.Value);
            }
        }

        return true;
    }

    /// <summary>
    /// Inserts <paramref name="replacement"/> into the tracked-region table,
    /// carving it out of any regions it overlaps and preserving the parts of
    /// those regions that fall outside it.
    /// </summary>
    /// <remarks>
    /// The table is a SortedList keyed by start address, so assigning directly
    /// destroys any existing entry that happens to share a start address. That
    /// silently discarded enclosing reservations: a title reserves a large range
    /// and then commits a small mapping at the same base, and the record of
    /// everything past the small mapping disappears — leaving sceKernelVirtualQuery
    /// unable to find memory the guest legitimately owns.
    ///
    /// Carving also keeps the table non-overlapping. Previously a new region
    /// starting inside an existing one produced two overlapping entries, which
    /// the ordered scan in TryFindVirtualQueryRegionLocked is not written to
    /// expect.
    /// </remarks>
    private static void ReplaceMappedRegionRangeLocked(MappedRegion replacement)
    {
        using var publicationProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappingPublication);
        if (replacement.Length == 0 ||
            !TryAddU64(replacement.Address, replacement.Length, out var replacementEnd))
        {
            _mappedRegions[replacement.Address] = replacement;
            return;
        }

        var start = replacement.Address;
        if (_mappedRegions.TryGetValue(start, out var existing) && existing.Length == replacement.Length)
        {
            _mappedRegions[start] = replacement;
            return;
        }

        List<MappedRegion>? overlapping = null;
        foreach (var region in _mappedRegions.FromAddress(start))
        {
            if (region.Address >= replacementEnd)
                break;
            if (region.Length == 0 ||
                !TryAddU64(region.Address, region.Length, out var regionEnd))
            {
                continue;
            }

            if (region.Address < replacementEnd && regionEnd > start)
            {
                (overlapping ??= []).Add(region);
            }
        }

        if (overlapping is not null)
        {
            foreach (var region in overlapping)
            {
                _mappedRegions.Remove(region.Address);
            }

            foreach (var region in overlapping)
            {
                var regionEnd = region.Address + region.Length;
                if (region.Address < start)
                {
                    AddMappedRegionSliceLocked(region, region.Address, start, region.Protection);
                }

                if (regionEnd > replacementEnd)
                {
                    AddMappedRegionSliceLocked(region, replacementEnd, regionEnd, region.Protection);
                }
            }
        }

        _mappedRegions[start] = replacement;
    }

    private static void AddMappedRegionSliceLocked(
        MappedRegion source,
        ulong start,
        ulong end,
        int protection)
    {
        if (end <= start)
        {
            return;
        }

        var directStart = source.IsDirect
            ? unchecked(source.DirectStart + (start - source.Address))
            : 0UL;

        _mappedRegions[start] = source with
        {
            Address = start,
            Length = end - start,
            Protection = protection,
            DirectStart = directStart,
            BackingOffset = source.IsDirect || source.IsFlexible
                ? source.BackingOffset + start - source.Address : 0,
        };
    }

    private static bool TryFindDirectAllocationLocked(ulong directStart, out DirectMemoryAllocationMap.Allocation allocation)
        => _directAllocations.TryFindAllocation(directStart, findNext: false, out allocation);

    private static bool TryNormalizeProtectRange(
        ulong address,
        ulong length,
        out ulong alignedAddress,
        out ulong alignedLength)
    {
        alignedAddress = 0;
        alignedLength = 0;
        if (length == 0 || !TryAddU64(address, length, out var endAddress))
        {
            return false;
        }

        alignedAddress = AlignDown(address, OrbisPageSize);
        var alignedEnd = AlignUp(endAddress, OrbisPageSize);
        alignedLength = alignedEnd - alignedAddress;
        return alignedLength != 0;
    }

    private static bool TryProtectHostRange(ulong address, ulong length, int orbisProtection)
    {
        if (length == 0 ||
            length > nuint.MaxValue ||
            !TryAddU64(address, length, out var endAddress))
        {
            return false;
        }

        var hostProtection = ResolveHostProtection(orbisProtection);
        var changes = new List<(nint Address, nuint Length, uint OldProtection)>();
        var cursor = address;
        var infoSize = (nuint)Marshal.SizeOf<MemoryBasicInformation>();
        while (cursor < endAddress)
        {
            if (VirtualQuery((nint)cursor, out var info, infoSize) == 0 ||
                info.State != MemCommit ||
                info.RegionSize == 0)
            {
                RestoreHostProtections(changes);
                return false;
            }

            var regionAddress = unchecked((ulong)info.BaseAddress);
            var regionLength = unchecked((ulong)info.RegionSize);
            if (cursor < regionAddress ||
                !TryAddU64(regionAddress, regionLength, out var regionEnd) ||
                regionEnd <= cursor)
            {
                RestoreHostProtections(changes);
                return false;
            }

            var segmentEnd = Math.Min(endAddress, regionEnd);
            var segmentLength = segmentEnd - cursor;
            if (!VirtualProtect(
                    (nint)cursor,
                    (nuint)segmentLength,
                    hostProtection,
                    out var oldProtection))
            {
                RestoreHostProtections(changes);
                return false;
            }

            changes.Add(((nint)cursor, (nuint)segmentLength, oldProtection));
            cursor = segmentEnd;
        }

        return true;
    }

    private static void RestoreHostProtections(
        List<(nint Address, nuint Length, uint OldProtection)> changes)
    {
        for (var index = changes.Count - 1; index >= 0; index--)
        {
            var change = changes[index];
            _ = VirtualProtect(
                change.Address,
                change.Length,
                change.OldProtection,
                out _);
        }
    }

    private static uint ResolveHostProtection(int orbisProtection)
    {
        var read = (orbisProtection & (OrbisProtCpuRead | OrbisProtGpuRead)) != 0;
        var write = (orbisProtection & (OrbisProtCpuWrite | OrbisProtGpuWrite)) != 0;
        var execute = (orbisProtection & OrbisProtCpuExec) != 0;

        if (execute)
        {
            return write
                ? HostPageExecuteReadWrite
                : read
                    ? HostPageExecuteRead
                    : HostPageExecute;
        }

        return write
            ? HostPageReadWrite
            : read
                ? HostPageReadOnly
                : HostPageNoAccess;
    }

    private static bool TryFindVirtualQueryRegionLocked(ulong queryAddress, bool findNext, out MappedRegion region)
    {
        region = default;
        if (_mappedRegions.TryFindAtOrBelow(queryAddress, out var candidate))
        {
            if (TryAddU64(candidate.Address, candidate.Length, out var candidateEnd) &&
                queryAddress >= candidate.Address &&
                queryAddress < candidateEnd)
            {
                region = candidate;
                return true;
            }
        }

        return findNext && _mappedRegions.TryFindAtOrAbove(queryAddress, out region);
    }

    private static void TraceDirectMemoryCall(
        CpuContext ctx,
        string operation,
        ulong length,
        ulong alignment,
        int memoryType,
        ulong outAddress,
        ulong selectedAddress = 0,
        OrbisGen2Result? result = null)
    {
        if (!ShouldTraceDirectMemory())
        {
            return;
        }

        var returnRip = 0UL;
        var stackPointer = ctx[CpuRegister.Rsp];
        if (stackPointer != 0)
        {
            _ = ctx.TryReadUInt64(stackPointer, out returnRip);
        }

        Console.Error.WriteLine(
            $"[LOADER][TRACE] {operation}: ret=0x{returnRip:X16} len=0x{length:X16} align=0x{alignment:X16} type=0x{memoryType:X8} out=0x{outAddress:X16} selected=0x{selectedAddress:X16} result={result?.ToString() ?? "<pending>"}");
    }

    // Cached once so the ~8 direct-memory call sites don't each do a
    // GetEnvironmentVariable P/Invoke per operation.
    private static readonly bool _traceDirectMemory = string.Equals(
        Environment.GetEnvironmentVariable("SHARPEMU_LOG_DIRECT_MEMORY"), "1", StringComparison.Ordinal);

    private static bool ShouldTraceDirectMemory() => _traceDirectMemory;

    private static bool IsAligned(ulong value, ulong alignment) =>
        alignment != 0 && value % alignment == 0;

    private static bool TryAllocateDirectMemoryLocked(
        ulong searchStart,
        ulong searchEnd,
        ulong length,
        ulong alignment,
        int memoryType,
        ulong allocationLimit,
        out ulong selectedAddress)
        => _directAllocations.TryAllocate(searchStart, Math.Min(searchEnd, allocationLimit), length,
            alignment == 0 ? OrbisPageSize : alignment, memoryType, out selectedAddress);

    private static bool TryFindAvailableDirectMemorySpanLocked(
        ulong searchStart,
        ulong searchEnd,
        ulong alignment,
        out ulong spanStart,
        out ulong spanLength)
        => _directAllocations.TryFindAvailableRange(searchStart, searchEnd, alignment, out spanStart, out spanLength);

    private static unsafe bool TryReadHostMemory(ulong address, Span<byte> destination)
    {
        if (destination.IsEmpty || !IsHostRangeAccessible(address, (ulong)destination.Length, writeAccess: false))
        {
            return false;
        }

        try
        {
            new ReadOnlySpan<byte>((void*)address, destination.Length).CopyTo(destination);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryReadTrackedLibcHeap(
        ulong address,
        Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return true;
        }

        var length = (ulong)destination.Length;
        lock (_libcAllocGate)
        {
            foreach (var (allocationAddress, allocation) in _libcAllocations)
            {
                var allocationSize = (ulong)allocation.Size;
                var offset = address >= allocationAddress
                    ? address - allocationAddress
                    : ulong.MaxValue;
                if (offset > allocationSize ||
                    length > allocationSize - offset)
                {
                    continue;
                }

                // A live tracked allocation is valid host memory on every OS; the gate
                // keeps it from being freed during the copy.
                unsafe
                {
                    new ReadOnlySpan<byte>((void*)address, destination.Length).CopyTo(destination);
                }

                return true;
            }
        }

        return false;
    }

    internal static bool TryWriteTrackedLibcHeap(
        ulong address,
        ReadOnlySpan<byte> source)
    {
        if (source.IsEmpty)
        {
            return true;
        }

        var length = (ulong)source.Length;
        lock (_libcAllocGate)
        {
            foreach (var (allocationAddress, allocation) in _libcAllocations)
            {
                var allocationSize = (ulong)allocation.Size;
                var offset = address >= allocationAddress
                    ? address - allocationAddress
                    : ulong.MaxValue;
                if (offset > allocationSize ||
                    length > allocationSize - offset)
                {
                    continue;
                }

                unsafe
                {
                    source.CopyTo(new Span<byte>((void*)address, source.Length));
                }

                return true;
            }
        }

        return false;
    }

    public static bool TryReadGuestStructure(CpuContext ctx, ulong address, Span<byte> destination) =>
        ctx.Memory.TryRead(address, destination) || TryReadShaderGuestMemory(address, destination);

    internal static bool TryReadShaderGuestMemory(
        ulong address,
        Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return true;
        }

        if (TryReadTrackedLibcHeap(address, destination))
        {
            return true;
        }

        var length = (ulong)destination.Length;
        lock (_memoryGate)
        {
            if (TryFindVirtualQueryRegionLocked(
                    address,
                    findNext: false,
                    out var region) &&
                length <= region.Length &&
                address >= region.Address &&
                length <= region.Address + region.Length - address)
            {
                return TryReadHostMemory(address, destination);
            }
        }

        // Direct execution uses guest virtual addresses as host virtual addresses.
        // Some native mmap paths predate _mappedRegions tracking, so retain the same
        // committed/readable-page fallback used by the libc compatibility layer.
        return TryReadHostMemory(address, destination);
    }

    internal static bool TryReadTrackedLibcHeapGpuAlias(
        ulong packedAddress,
        Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return true;
        }

        // Gen5 texture descriptors retain 46 bits of the byte address.  Host
        // libc allocations can live at 0x7F... on Linux, so recover the full
        // tracked allocation address when the descriptor contains its packed
        // low-bit alias.
        const ulong textureAddressMask = (1UL << 46) - 1;
        var length = (ulong)destination.Length;
        ulong resolvedAddress = 0;
        lock (_libcAllocGate)
        {
            foreach (var (allocationAddress, allocation) in _libcAllocations)
            {
                var packedBase = allocationAddress & textureAddressMask;
                if (packedAddress < packedBase)
                {
                    continue;
                }

                var offset = packedAddress - packedBase;
                var allocationSize = (ulong)allocation.Size;
                if (offset > allocationSize || length > allocationSize - offset)
                {
                    continue;
                }

                var candidate = allocationAddress + offset;
                if (resolvedAddress != 0 && resolvedAddress != candidate)
                {
                    // Do not guess if two live host allocations collide after
                    // descriptor address packing.
                    return false;
                }

                resolvedAddress = candidate;
            }

            return resolvedAddress != 0 &&
                   TryReadHostMemory(resolvedAddress, destination);
        }
    }

    private static bool TryAllocateLibcHeap(CpuContext? ctx, ulong requestedSize, nuint alignment, bool zeroFill, out ulong address)
    {
        address = 0;
        return TryConvertAllocationSize(requestedSize, out var size) &&
               TryAllocateLibcHeapCore(ctx, size, alignment, zeroFill, out address);
    }

    private static unsafe bool TryAllocateLibcHeapCore(CpuContext? ctx, nuint requestedSize, nuint alignment, bool zeroFill, out ulong address)
    {
        address = 0;
        alignment = NormalizeLibcAlignment(alignment);
        var actualSize = requestedSize == 0 ? 1u : requestedSize;

        if (ResolveLibcGuestHeap(ctx) is { } guestHeap &&
            TryAllocateGuestLibcHeap(guestHeap, ctx!, actualSize, alignment, zeroFill, out address))
        {
            return true;
        }

        nuint totalSize;
        try
        {
            checked
            {
                totalSize = actualSize + alignment - 1 + (nuint)IntPtr.Size;
            }
        }
        catch (OverflowException)
        {
            return false;
        }

        nint baseAddress;
        try
        {
            baseAddress = Marshal.AllocHGlobal(checked((nint)totalSize));
        }
        catch (OutOfMemoryException)
        {
            return false;
        }
        catch (OverflowException)
        {
            return false;
        }

        if (baseAddress == 0)
        {
            return false;
        }

        var alignedAddress = AlignUp(unchecked((ulong)baseAddress) + (ulong)IntPtr.Size, (ulong)alignment);
        lock (_libcAllocGate)
        {
            _libcAllocations[alignedAddress] = new LibcHeapAllocation(baseAddress, actualSize, alignment);
        }

        try
        {
            if (zeroFill)
            {
                NativeMemory.Clear((void*)alignedAddress, actualSize);
            }
        }
        catch
        {
            FreeLibcHeap(alignedAddress);
            return false;
        }

        address = alignedAddress;
        return true;
    }

    private static unsafe bool TryReallocateLibcHeap(CpuContext? ctx, ulong existingAddress, ulong requestedSize, out ulong resizedAddress)
    {
        resizedAddress = 0;
        if (existingAddress == 0)
        {
            return TryAllocateLibcHeap(ctx, requestedSize, DefaultLibcHeapAlignment, zeroFill: false, out resizedAddress);
        }

        if (requestedSize == 0)
        {
            FreeLibcHeap(existingAddress);
            return true;
        }

        LibcHeapAllocation allocation;
        lock (_libcAllocGate)
        {
            if (!_libcAllocations.TryGetValue(existingAddress, out allocation))
            {
                return false;
            }

            if (allocation.Kind != LibcHeapKind.HostHGlobal &&
                requestedSize <= allocation.Capacity)
            {
                _libcAllocations[existingAddress] = allocation with { Size = (nuint)requestedSize };
                resizedAddress = existingAddress;
                return true;
            }
        }

        if (!TryAllocateLibcHeap(ctx, requestedSize, allocation.Alignment, zeroFill: false, out resizedAddress))
        {
            return false;
        }

        var bytesToCopy = Math.Min(allocation.Size, (nuint)requestedSize);
        Buffer.MemoryCopy(
            source: (void*)existingAddress,
            destination: (void*)resizedAddress,
            destinationSizeInBytes: checked((long)Math.Max(bytesToCopy, 1u)),
            sourceBytesToCopy: checked((long)bytesToCopy));
        FreeLibcHeap(existingAddress);
        return true;
    }

    private static bool TryAllocateAlignedLibcHeap(CpuContext? ctx, ulong alignmentValue, ulong requestedSize, bool requireSizeMultiple, out ulong address)
    {
        address = 0;
        return TryValidateAlignedAllocation(
                   alignmentValue,
                   requestedSize,
                   requireSizeMultiple,
                   requirePointerSizedAlignment: false,
                   out var alignment,
                   out var size) &&
               TryAllocateLibcHeapCore(ctx, size, alignment, zeroFill: false, out address);
    }

    private static bool TryValidateAlignedAllocation(
        ulong alignmentValue,
        ulong requestedSize,
        bool requireSizeMultiple,
        bool requirePointerSizedAlignment,
        out nuint alignment,
        out nuint size)
    {
        alignment = 0;
        size = 0;
        if (!TryConvertAllocationSize(requestedSize, out size) ||
            alignmentValue == 0 ||
            alignmentValue > (ulong)nint.MaxValue)
        {
            return false;
        }

        alignment = (nuint)alignmentValue;
        if (!IsPowerOfTwo(alignment))
        {
            return false;
        }

        if (requirePointerSizedAlignment && alignment % (nuint)IntPtr.Size != 0)
        {
            return false;
        }

        if (alignment < (nuint)IntPtr.Size)
        {
            alignment = (nuint)IntPtr.Size;
        }

        if (requireSizeMultiple && size % alignment != 0)
        {
            return false;
        }

        return true;
    }

    private static void FreeLibcHeap(ulong address)
    {
        if (address == 0)
        {
            return;
        }

        LibcHeapAllocation allocation;
        lock (_libcAllocGate)
        {
            if (!_libcAllocations.Remove(address, out allocation))
            {
                return;
            }
        }

        if (allocation.Kind != LibcHeapKind.HostHGlobal)
        {
            FreeGuestLibcHeap(address, allocation);
            return;
        }

        Marshal.FreeHGlobal(allocation.BaseAddress);
    }

    private static bool TryMultiplyAllocationSize(ulong left, ulong right, out nuint size)
    {
        size = 0;
        if (!TryConvertAllocationSize(left, out var leftSize) ||
            !TryConvertAllocationSize(right, out var rightSize))
        {
            return false;
        }

        try
        {
            checked
            {
                size = leftSize * rightSize;
            }
        }
        catch (OverflowException)
        {
            return false;
        }

        return true;
    }

    private static bool TryConvertAllocationSize(ulong requestedSize, out nuint size)
    {
        size = 0;
        if (requestedSize > (ulong)nint.MaxValue)
        {
            return false;
        }

        size = (nuint)requestedSize;
        return true;
    }

    private static nuint NormalizeLibcAlignment(nuint alignment)
    {
        if (alignment < DefaultLibcHeapAlignment)
        {
            return DefaultLibcHeapAlignment;
        }

        return alignment;
    }

    private static bool IsPowerOfTwo(nuint value)
    {
        return value != 0 && (value & (value - 1)) == 0;
    }

    private static unsafe bool TryWriteHostMemory(ulong address, ReadOnlySpan<byte> source)
    {
        if (source.IsEmpty || !IsHostRangeAccessible(address, (ulong)source.Length, writeAccess: true))
        {
            return false;
        }

        try
        {
            source.CopyTo(new Span<byte>((void*)address, source.Length));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsHostRangeAccessible(ulong address, ulong length, bool writeAccess)
    {
        if (address == 0 || length == 0)
        {
            return false;
        }

        const ulong canonicalUpper = 0x0000800000000000UL;
        if (address >= canonicalUpper)
        {
            return false;
        }

        if (ulong.MaxValue - address < length - 1)
        {
            return false;
        }

        var endAddress = address + length - 1;
        var currentAddress = address;
        while (currentAddress <= endAddress)
        {
            if (!TryQueryHostPage(currentAddress, out var info) ||
                !HasRequiredProtection(info.Protect, writeAccess))
            {
                return false;
            }

            var regionBase = unchecked((ulong)info.BaseAddress);
            var regionSize = (ulong)info.RegionSize;
            if (regionSize == 0 ||
                regionBase > currentAddress ||
                ulong.MaxValue - regionBase < regionSize)
            {
                return false;
            }

            var regionEnd = regionBase + regionSize;
            if (regionEnd <= currentAddress)
            {
                return false;
            }

            if (regionEnd > endAddress)
            {
                return true;
            }

            currentAddress = regionEnd;
        }

        return true;
    }

    private static bool TryQueryHostPage(ulong address, out MemoryBasicInformation info)
    {
        info = default;
        var size = (nuint)Marshal.SizeOf<MemoryBasicInformation>();
        if (VirtualQuery((nint)address, out info, size) == 0)
        {
            return false;
        }

        return info.State == MemCommit;
    }

    private static bool HasRequiredProtection(uint protect, bool writeAccess)
    {
        if ((protect & (HostPageNoAccess | HostPageGuard)) != 0)
        {
            return false;
        }

        const uint readableMask = HostPageReadOnly | HostPageReadWrite | HostPageWriteCopy | HostPageExecuteRead | HostPageExecuteReadWrite | HostPageExecuteWriteCopy;
        const uint writableMask = HostPageReadWrite | HostPageWriteCopy | HostPageExecuteReadWrite | HostPageExecuteWriteCopy;
        var expected = writeAccess ? writableMask : readableMask;
        return (protect & expected) != 0;
    }

    private static bool TryWriteInt32(CpuContext ctx, ulong address, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BitConverter.TryWriteBytes(bytes, value);
        return ctx.Memory.TryWrite(address, bytes);
    }

    private static bool TryWriteOpenDescriptorStat(CpuContext ctx, int fd, ulong statAddress)
    {
        if (fd is 0 or 1 or 2)
        {
            var now = DateTime.UtcNow;
            LogIoTrace("fstat", $"stdio:{fd}", $"fd={fd} size=0 dir=0");
            return TryWriteKernelStat(ctx, statAddress, isDirectory: false, size: 0, now, now, now, $"stdio:{fd}");
        }

        string? hostPath = null;
        bool isDirectory = false;
        bool isRandomDevice = false;
        lock (_fdGate)
        {
            if (_randomDeviceDescriptors.Contains(fd))
            {
                isRandomDevice = true;
            }
            else if (_openDirectories.TryGetValue(fd, out var directory))
            {
                hostPath = directory.Path;
                isDirectory = true;
            }
            else if (_openFiles.TryGetValue(fd, out var stream))
            {
                hostPath = OpenFileName(stream);
            }
        }

        if (isRandomDevice)
        {
            var now = DateTime.UtcNow;
            LogIoTrace("fstat", "/dev/urandom", $"fd={fd} size=0 device=random");
            return TryWriteKernelStat(ctx, statAddress, isDirectory: false, size: 0,
                now, now, now, "/dev/urandom");
        }

        if (!string.IsNullOrWhiteSpace(hostPath))
        {
            long size = 0;
            if (!isDirectory)
            {
                try
                {
                    size = !File.Exists(hostPath) && App0Archive.TryGetFile(hostPath!, out var archivedSize)
                        ? (long)archivedSize
                        : new FileInfo(hostPath!).Length;
                }
                catch (IOException)
                {
                    size = -1;
                }
                catch (UnauthorizedAccessException)
                {
                    SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(hostPath);
                    size = -1;
                }
            }

            LogIoTrace("fstat", hostPath!, $"fd={fd} size={size} dir={(isDirectory ? 1 : 0)}");
        }

        return !string.IsNullOrWhiteSpace(hostPath) && TryWriteHostPathStat(ctx, statAddress, hostPath!, isDirectory);
    }

    private static bool IsRandomDevicePath(string path) =>
        string.Equals(path, "/dev/random", StringComparison.Ordinal) ||
        string.Equals(path, "/dev/urandom", StringComparison.Ordinal);

    private static bool TryWriteHostPathStat(CpuContext ctx, ulong statAddress, string hostPath)
    {
        var isDirectory = HostDirectoryExists(hostPath);
        if (!isDirectory && !HostFileExists(hostPath))
        {
            return false;
        }

        return TryWriteHostPathStat(ctx, statAddress, hostPath, isDirectory);
    }

    // /app0 is the read-only game image, so a path that is not in it now will not
    // appear later. Remembering the absent ones turns a repeated pair of host stats
    // on the (slow, external) game volume into a dictionary probe; Demon's Souls
    // resolves tens of thousands of paths per boot and misses are the common case.
    private static readonly ConcurrentDictionary<string, byte> _aprMissingImagePaths = new(HostFsPath.Comparer);

    private static bool IsUnderApp0(string cachePath)
    {
        var app0Root = ResolveApp0Root();
        return !string.IsNullOrWhiteSpace(app0Root) &&
            cachePath.StartsWith(Path.TrimEndingDirectorySeparator(app0Root) + Path.DirectorySeparatorChar, HostFsPath.Comparison);
    }

    private static bool TryGetAprFileSize(string hostPath, out ulong size)
    {
        hostPath = GameFileOverlay.ResolveFile(hostPath);
        size = 0;

        string cachePath;
        try
        {
            cachePath = Path.GetFullPath(hostPath);
        }
        catch
        {
            cachePath = hostPath;
        }

        if (_aprFileSizeCache.TryGetValue(cachePath, out size))
        {
            return true;
        }

        if (_aprMissingImagePaths.ContainsKey(cachePath))
        {
            return false;
        }

        try
        {
            var fileInfo = new FileInfo(cachePath);
            if (fileInfo.Exists)
            {
                var length = fileInfo.Length;
                size = length < 0 ? 0UL : unchecked((ulong)length);
                _aprFileSizeCache.TryAdd(cachePath, size);
                return true;
            }

            if (App0Archive.TryGetFile(cachePath, out size))
            {
                _aprFileSizeCache.TryAdd(cachePath, size);
                return true;
            }

            if (!new DirectoryInfo(cachePath).Exists && !GameFileOverlay.IsDirectory(cachePath) && !App0Archive.IsDirectory(cachePath))
            {
                if (IsUnderApp0(cachePath))
                {
                    _aprMissingImagePaths.TryAdd(cachePath, 0);
                }

                return false;
            }

            size = 65536;
            _aprFileSizeCache.TryAdd(cachePath, size);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(cachePath);
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryWriteHostPathStat(CpuContext ctx, ulong statAddress, string hostPath, bool isDirectory)
    {
        hostPath = isDirectory ? GameFileOverlay.DirectorySource(hostPath) ?? hostPath : GameFileOverlay.ResolveFile(hostPath);
        if (isDirectory ? !Directory.Exists(hostPath) : !File.Exists(hostPath))
        {
            return TryWriteArchivePathStat(ctx, statAddress, hostPath, isDirectory);
        }

        try
        {
            var lastAccessUtc = File.GetLastAccessTimeUtc(hostPath);
            var lastWriteUtc = File.GetLastWriteTimeUtc(hostPath);
            var creationUtc = File.GetCreationTimeUtc(hostPath);
            var size = isDirectory ? 65536L : new FileInfo(hostPath).Length;
            return TryWriteKernelStat(ctx, statAddress, isDirectory, size, lastAccessUtc, lastWriteUtc, creationUtc, hostPath);
        }
        catch (UnauthorizedAccessException)
        {
            SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(hostPath);
            return false;
        }
        catch
        {
            return false;
        }
    }

    // A path under an app0 mounted from an archive that is not on disk takes its times from the archive.
    private static bool TryWriteArchivePathStat(CpuContext ctx, ulong statAddress, string hostPath, bool isDirectory)
    {
        if (!App0Archive.TryResolve(hostPath, out var archive, out var node) ||
            (isDirectory ? !archive.IsDirectory(node) : !archive.IsFile(node)))
        {
            return false;
        }

        var size = isDirectory ? 65536L : (long)archive.GetFileSize(node);
        var archiveTime = InheritedFiles.GetStamp(archive.Path).LastWriteTimeUtc;
        return TryWriteKernelStat(ctx, statAddress, isDirectory, size, archiveTime, archiveTime, archiveTime, hostPath);
    }

    private static bool HostFileExists(string hostPath) =>
        File.Exists(hostPath) || App0Archive.TryGetFile(hostPath, out _);

    private static bool HostDirectoryExists(string hostPath) =>
        Directory.Exists(hostPath) || GameFileOverlay.IsDirectory(hostPath) || App0Archive.IsDirectory(hostPath);

    private static string OpenFileName(Stream stream) => stream switch
    {
        FileStream file => file.Name,
        ZArchiveFileStream archived => archived.Name,
        _ => string.Empty,
    };

    private static bool TryWriteKernelStat(
        CpuContext ctx,
        ulong statAddress,
        bool isDirectory,
        long size,
        DateTime lastAccessUtc,
        DateTime lastWriteUtc,
        DateTime creationUtc,
        string inodeSeed)
    {
        Span<byte> payload = stackalloc byte[KernelStatSize];
        payload.Clear();

        var seedBytes = Encoding.UTF8.GetBytes(inodeSeed);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[KernelStatStDevOffset..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[KernelStatStInoOffset..], ComputeDirectoryEntryHash(seedBytes));
        BinaryPrimitives.WriteUInt16LittleEndian(payload[KernelStatStModeOffset..], isDirectory ? KernelStatModeDirectory : KernelStatModeRegular);
        BinaryPrimitives.WriteUInt16LittleEndian(payload[KernelStatStNlinkOffset..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[KernelStatStUidOffset..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[KernelStatStGidOffset..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[KernelStatStRdevOffset..], 0);
        WriteKernelTimespec(payload[KernelStatStAtimOffset..], lastAccessUtc);
        WriteKernelTimespec(payload[KernelStatStMtimOffset..], lastWriteUtc);
        WriteKernelTimespec(payload[KernelStatStCtimOffset..], lastWriteUtc);
        BinaryPrimitives.WriteInt64LittleEndian(payload[KernelStatStSizeOffset..], size);
        BinaryPrimitives.WriteInt64LittleEndian(payload[KernelStatStBlocksOffset..], isDirectory ? 128 : (size + 511) / 512);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[KernelStatStBlksizeOffset..], isDirectory ? 65536U : 512U);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[KernelStatStFlagsOffset..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[KernelStatStGenOffset..], 0);
        BinaryPrimitives.WriteInt32LittleEndian(payload[KernelStatStLspareOffset..], 0);
        WriteKernelTimespec(payload[KernelStatStBirthtimOffset..], creationUtc);
        return TryWriteCompat(ctx, statAddress, payload);
    }

    private static void WriteKernelTimespec(Span<byte> destination, DateTime utcTime)
    {
        var timestamp = utcTime.Kind == DateTimeKind.Utc ? utcTime : utcTime.ToUniversalTime();
        var dto = new DateTimeOffset(timestamp);
        BinaryPrimitives.WriteInt64LittleEndian(destination, dto.ToUnixTimeSeconds());
        var ticksWithinSecond = timestamp.Ticks % TimeSpan.TicksPerSecond;
        BinaryPrimitives.WriteInt64LittleEndian(destination[sizeof(long)..], ticksWithinSecond * 100);
    }

    private static int KernelGetdirentriesCore(CpuContext ctx, int fd, ulong bufferAddress, int requested, ulong basePointerAddress)
    {
        if (fd < 0 || bufferAddress == 0 || requested < 12)
        {
            ctx[CpuRegister.Rax] = unchecked((ulong)(int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        OpenDirectory? directory;
        bool isOpenFile;
        lock (_fdGate)
        {
            _openDirectories.TryGetValue(fd, out directory);
            isOpenFile = directory is null && _openFiles.ContainsKey(fd);
        }

        if (directory is null)
        {
            // A regular file fd used with getdents must not look like EOF (rax=0);
            // that path has caused GTA's fiWriteAsyncDataWorker to treat the fd
            // integer as a pointer and AV at address 0xB1.
            var error = isOpenFile
                ? OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT
                : OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
            LogIoTrace("getdents", $"fd:{fd}", $"result={(isOpenFile ? "not_directory" : "badfd")}");
            ctx[CpuRegister.Rax] = unchecked((ulong)(int)error);
            return (int)error;
        }

        var currentIndex = directory.NextIndex;
        if (basePointerAddress != 0 && !TryWriteUInt64Compat(ctx, basePointerAddress, (ulong)currentIndex))
        {
            ctx[CpuRegister.Rax] = unchecked((ulong)(int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (currentIndex >= directory.Entries.Length)
        {
            LogIoTrace("getdents", directory.Path, $"fd={fd} result=eof entries={directory.Entries.Length}");
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        var payload = new byte[Math.Min(requested, 65536)];
        var written = 0;
        while (currentIndex < directory.Entries.Length)
        {
            var entryName = directory.Entries[currentIndex];
            var entryBytes = Encoding.UTF8.GetBytes(entryName);
            var nameLength = Math.Min(entryBytes.Length, 255);
            var recordLength = (8 + nameLength + 1 + 3) & ~3;
            if (recordLength > payload.Length - written)
            {
                if (written == 0)
                {
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
                }

                break;
            }

            var record = payload.AsSpan(written, recordLength);
            BinaryPrimitives.WriteUInt32LittleEndian(record, ComputeDirectoryEntryHash(entryBytes.AsSpan(0, nameLength)));
            BinaryPrimitives.WriteUInt16LittleEndian(record[4..], unchecked((ushort)recordLength));
            record[6] = HostDirectoryExists(Path.Combine(directory.Path, entryName)) ? (byte)4 : (byte)8;
            record[7] = unchecked((byte)nameLength);
            entryBytes.AsSpan(0, nameLength).CopyTo(record[8..]);
            written += recordLength;
            currentIndex++;
        }

        if (!TryWriteCompat(ctx, bufferAddress, payload.AsSpan(0, written)))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        directory.NextIndex = currentIndex;
        ctx[CpuRegister.Rax] = unchecked((ulong)written);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static string[] EnumerateDirectoryEntries(string hostPath)
    {
        // Real getdents always yields "." / ".." before other names. An empty
        // host dir previously returned EOF on the first call (rax=0), which
        // sent GTA's fiWriteAsyncDataWorker down a path that treated the fd as
        // a pointer (AV at 0xB1 on /download0/cloudcache/).
        // Under an app0 mounted from an archive the listing is the union of the cache folder and the archive.
        IEnumerable<string?> onDisk = [];
        try
        {
            if (Directory.Exists(hostPath))
            {
                onDisk = Directory.EnumerateFileSystemEntries(hostPath).Select(Path.GetFileName).ToArray();
            }
        }
        catch (UnauthorizedAccessException)
        {
            SharpEmu.HLE.Host.Windows.SandboxAccessLog.ReportBlocked(hostPath);
        }

        var children = onDisk
            .Concat(GameFileOverlay.List(hostPath))
            .Concat(App0Archive.List(hostPath).Select(static entry => entry.Name))
            .Where(static name => !string.IsNullOrEmpty(name))
            .Distinct(HostFsPath.Comparer)
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase);

        return new[] { ".", ".." }.Concat(children).ToArray()!;
    }

    private static uint ComputeDirectoryEntryHash(ReadOnlySpan<byte> utf8Name)
    {
        const uint offsetBasis = 2166136261;
        const uint prime = 16777619;

        var hash = offsetBasis;
        for (var i = 0; i < utf8Name.Length; i++)
        {
            hash ^= utf8Name[i];
            hash *= prime;
        }

        return hash;
    }

    private static void LogOpenTrace(string message)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_OPEN"), "1", StringComparison.Ordinal))
        {
            return;
        }

        Console.Error.WriteLine($"[LOADER][TRACE] {message}");
    }

    // Read once: file-heavy titles call LogIoTrace for every resolved path.
    private static readonly bool _logIo =
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_IO"), "1", StringComparison.Ordinal);

    private static void LogIoTrace(string operation, string path, string detail)
    {
        if (!_logIo)
        {
            return;
        }

        var filter = Environment.GetEnvironmentVariable("SHARPEMU_LOG_IO_FILTER");
        if (!string.IsNullOrWhiteSpace(filter) &&
            path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return;
        }

        Console.Error.WriteLine($"[LOADER][TRACE] {operation} path='{path}' {detail}");
    }

    private static void LogUniqueStatTrace(string guestPath, string hostPath, bool found)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_IO"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var result = found ? "found" : "not_found";
        lock (_ioTraceGate)
        {
            if (!_tracedStatResults.Add($"{result}\0{guestPath}"))
            {
                return;
            }
        }

        LogIoTrace("stat", guestPath, $"host='{hostPath}' result={result}");
    }

    private static string? GetNegativeStatCacheKey(string guestPath)
    {
        var normalized = NormalizeGuestStatCachePath(guestPath);
        return IsReadOnlyGuestStatPath(normalized) ? normalized : null;
    }

    private static string? NormalizeGuestStatCachePath(string guestPath)
    {
        var normalized = guestPath.Replace('\\', '/').TrimEnd('/');
        if (normalized.Length == 0)
        {
            return null;
        }

        if (normalized[0] != '/')
        {
            normalized = "/" + normalized;
        }

        return normalized;
    }

    private static bool IsReadOnlyGuestStatPath(string? normalizedGuestPath) =>
        normalizedGuestPath is not null &&
        (string.Equals(normalizedGuestPath, "/app0", StringComparison.OrdinalIgnoreCase) ||
         normalizedGuestPath.StartsWith("/app0/", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(normalizedGuestPath, "/hostapp", StringComparison.OrdinalIgnoreCase) ||
         normalizedGuestPath.StartsWith("/hostapp/", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(normalizedGuestPath, "/devlog/app", StringComparison.OrdinalIgnoreCase) ||
         normalizedGuestPath.StartsWith("/devlog/app/", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(normalizedGuestPath, "/temp0", StringComparison.OrdinalIgnoreCase) ||
         normalizedGuestPath.StartsWith("/temp0/", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(normalizedGuestPath, "/download0", StringComparison.OrdinalIgnoreCase) ||
         normalizedGuestPath.StartsWith("/download0/", StringComparison.OrdinalIgnoreCase));

    private static bool IsNegativeStatCached(string cacheKey)
    {
        lock (_statCacheGate)
        {
            return _negativeStatCache.Contains(cacheKey);
        }
    }

    private static void AddNegativeStatCache(string cacheKey)
    {
        lock (_statCacheGate)
        {
            _negativeStatCache.Add(cacheKey);
        }
    }

    private static void RemoveNegativeStatCache(string cacheKey)
    {
        lock (_statCacheGate)
        {
            _negativeStatCache.Remove(cacheKey);
        }
    }

    private static void AddNegativeStatCacheForGuestPath(string guestPath)
    {
        var cacheKey = GetNegativeStatCacheKey(guestPath);
        if (cacheKey is not null)
        {
            AddNegativeStatCache(cacheKey);
        }
    }

    private static void InvalidateNegativeStatCacheForPathAndAncestors(string guestPath)
    {
        var normalized = NormalizeGuestStatCachePath(guestPath);
        if (normalized is null)
        {
            return;
        }

        lock (_statCacheGate)
        {
            var current = normalized;
            while (true)
            {
                _negativeStatCache.Remove(current);
                var slash = current.LastIndexOf('/');
                if (slash <= 0)
                {
                    break;
                }

                current = current[..slash];
            }

            _negativeStatCache.Remove("/");
        }
    }

    private static void InvalidateAprFileSizeCache(string hostPath)
    {
        try
        {
            hostPath = Path.GetFullPath(hostPath);
        }
        catch
        {
            // The cache key remains the original path when normalization fails.
        }

        _aprFileSizeCache.TryRemove(hostPath, out _);
    }

    private static string PreviewIoBytes(byte[] buffer, int count, int maxBytes)
    {
        if (count <= 0)
        {
            return string.Empty;
        }

        var previewLength = Math.Min(count, maxBytes);
        var text = Encoding.UTF8.GetString(buffer, 0, previewLength);
        return SanitizeTracePreview(text, maxBytes);
    }

    private static string PreviewIoHex(byte[] buffer, int count, int maxBytes)
    {
        if (count <= 0)
        {
            return string.Empty;
        }

        var previewLength = Math.Min(count, maxBytes);
        return Convert.ToHexString(buffer, 0, previewLength);
    }

    private static string PreviewGuestHex(CpuContext ctx, ulong address, int maxBytes)
    {
        if (address == 0 || maxBytes <= 0)
        {
            return string.Empty;
        }

        var bytes = GC.AllocateUninitializedArray<byte>(maxBytes);
        if (!ctx.Memory.TryRead(address, bytes))
        {
            return "<unreadable>";
        }

        return Convert.ToHexString(bytes);
    }

    private static ulong AlignUp(ulong value, ulong alignment)
    {
        if (alignment <= 1)
        {
            return value;
        }

        var mask = alignment - 1;
        return (value + mask) & ~mask;
    }

    private static ulong AlignDown(ulong value, ulong alignment)
    {
        if (alignment <= 1)
        {
            return value;
        }

        var mask = alignment - 1;
        return value & ~mask;
    }

    private static bool TryAddU64(ulong left, ulong right, out ulong sum)
    {
        sum = left + right;
        return sum >= left;
    }

    [SysAbiExport(
        Nid = "AV6ipCNa4Rw",
        ExportName = "strcasecmp",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strcasecmp(CpuContext ctx)
    {
        var left = ctx[CpuRegister.Rdi];
        var right = ctx[CpuRegister.Rsi];
        if (left == 0 || right == 0)
        {
            var recoveryIndex = Interlocked.Increment(ref _nullStrcasecmpRecoveryCount);
            if (recoveryIndex <= 16)
            {
                var otherAddress = left == 0 ? right : left;
                var otherText = otherAddress != 0 && TryReadNullTerminatedUtf8(ctx, otherAddress, 256, out var text)
                    ? text
                    : "<unreadable>";
                _ = ctx.TryReadUInt64(ctx[CpuRegister.Rsp], out var returnRip);
                Console.Error.WriteLine(
                    $"[LOADER][WARNING] strcasecmp null-arg recovery#{recoveryIndex}: ret=0x{returnRip:X16} left=0x{left:X16} right=0x{right:X16} other=\"{otherText}\"");
            }

            // Real strcasecmp(NULL, x) is undefined behaviour and previously crashed inside the
            // LLE-routed implementation. Treat it as "not equal" instead so callers doing
            // `if (strcasecmp(a, b) == 0)` degrade gracefully rather than taking down the guest.
            ctx[CpuRegister.Rax] = left == right ? 0uL : 1uL;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (!TryCompareStringsCaseInsensitive(ctx, left, right, limit: ulong.MaxValue, out var compare))
        {
            ctx[CpuRegister.Rax] = 1;
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = unchecked((ulong)compare);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // sprintf/vsprintf are served from the same HLE formatting engine as snprintf/vsnprintf
    // instead of falling through to the game's bundled libc.
    [SysAbiExport(
        Nid = "tcVi5SivF7Q",
        ExportName = "sprintf",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Sprintf(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var formatAddress = ctx[CpuRegister.Rsi];

        if (!TryReadCString(ctx, formatAddress, 1_048_576, out var formatBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var format = Encoding.UTF8.GetString(formatBytes);
        var rendered = FormatStringFromVarArgs(ctx, format, firstGpArgIndex: 2);
        return WriteSnprintfOutput(ctx, destination, ulong.MaxValue, rendered);
    }

    [SysAbiExport(
        Nid = "jbz9I9vkqkk",
        ExportName = "vsprintf",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Vsprintf(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var formatAddress = ctx[CpuRegister.Rsi];
        var vaListAddress = ctx[CpuRegister.Rdx];

        if (!TryReadCString(ctx, formatAddress, 1_048_576, out var formatBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var format = Encoding.UTF8.GetString(formatBytes);
        if (!TryCreateVaListCursor(ctx, vaListAddress, out var vaCursor))
        {
            return WriteSnprintfOutput(ctx, destination, ulong.MaxValue, formatBytes);
        }

        var rendered = FormatString(ctx, format, ref vaCursor);
        return WriteSnprintfOutput(ctx, destination, ulong.MaxValue, rendered);
    }

    // Was unresolved (returning the 0x80020002 sentinel, then crashing when the guest
    // dereferenced it) - the game's own heap instrumentation calls this hook when it
    // detects a corrupted/invalid block, not the emulator's allocator, so this is purely
    // a diagnostic sink: log what was reported and return success so the caller continues.
    [SysAbiExport(
        Nid = "al3JzFI9MQ0",
        ExportName = "sceLibcInternalHeapErrorReportForGame",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceLibcInternal")]
    public static int LibcInternalHeapErrorReportForGame(CpuContext ctx)
    {
        Console.Error.WriteLine(
            $"[LOADER][WARN] sceLibcInternalHeapErrorReportForGame: rdi=0x{ctx[CpuRegister.Rdi]:X16} " +
            $"rsi=0x{ctx[CpuRegister.Rsi]:X16} rdx=0x{ctx[CpuRegister.Rdx]:X16} rcx=0x{ctx[CpuRegister.Rcx]:X16}");
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "ob5xAW4ln-0",
        ExportName = "strchr",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strchr(CpuContext ctx)
    {
        var address = ctx[CpuRegister.Rdi];
        var needle = unchecked((byte)ctx[CpuRegister.Rsi]);
        if (address == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        // The terminator counts as part of the scanned range, so strchr(s, '\0')
        // returns a pointer to the string's null byte just like a native libc.
        if (!TryScanCString(ctx, address, needle, findLast: false, out var match))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = match;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [ThreadStatic]
    private static byte[]? _cStringScanChunk;

    // strchr/strrchr run hundreds of thousands of times per second in Astro
    // Bot's XML loader. Mapped guest memory is searched in place; otherwise
    // page-bounded chunks are copied out and searched with the vectorised span
    // helpers. A chunk that cannot be read whole is rescanned byte by byte, so
    // a string ending just before an unmapped byte behaves as before.
    private static bool TryScanCString(CpuContext ctx, ulong address, byte needle, bool findLast, out ulong match)
    {
        const int pageSize = 4096;
        const int firstChunkSize = 256;
        const ulong scanLimit = 1_048_576;
        if (ctx.Memory.TryScanCString(address, needle, findLast, scanLimit, out match))
        {
            return true;
        }

        match = 0;
        Span<byte> firstChunk = stackalloc byte[firstChunkSize];
        ulong offset = 0;
        while (offset < scanLimit)
        {
            var current = address + offset;
            var pageRemaining = pageSize - (int)(current & (pageSize - 1));
            var length = (int)Math.Min((ulong)Math.Min(pageRemaining, offset == 0 ? firstChunkSize : pageSize), scanLimit - offset);
            var chunk = offset == 0
                ? firstChunk[..length]
                : (_cStringScanChunk ??= new byte[pageSize]).AsSpan(0, length);
            if (!TryReadCompat(ctx, current, chunk))
            {
                return TryScanCStringBytewise(ctx, current, needle, findLast, scanLimit - offset, ref match);
            }

            if (!findLast)
            {
                var stop = chunk.IndexOfAny(needle, (byte)0);
                if (stop >= 0)
                {
                    match = chunk[stop] == needle ? current + (ulong)stop : 0;
                    return true;
                }

                offset += (ulong)length;
                continue;
            }

            var nulIndex = chunk.IndexOf((byte)0);
            var searched = nulIndex >= 0 ? chunk[..(nulIndex + 1)] : chunk;
            var found = findLast ? searched.LastIndexOf(needle) : searched.IndexOf(needle);
            if (found >= 0)
            {
                match = current + (ulong)found;
                if (!findLast)
                {
                    return true;
                }
            }

            if (nulIndex >= 0)
            {
                return true;
            }

            offset += (ulong)length;
        }

        return true;
    }

    private static bool TryScanCStringBytewise(
        CpuContext ctx,
        ulong address,
        byte needle,
        bool findLast,
        ulong remaining,
        ref ulong match)
    {
        Span<byte> current = stackalloc byte[1];
        for (ulong index = 0; index < remaining; index++)
        {
            if (!TryReadCompat(ctx, address + index, current))
            {
                return false;
            }

            if (current[0] == needle)
            {
                match = address + index;
                if (!findLast)
                {
                    return true;
                }
            }

            if (current[0] == 0)
            {
                break;
            }
        }

        return true;
    }

    [SysAbiExport(
        Nid = "9yDWMxEFdJU",
        ExportName = "strrchr",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strrchr(CpuContext ctx)
    {
        var address = ctx[CpuRegister.Rdi];
        var needle = unchecked((byte)ctx[CpuRegister.Rsi]);
        if (address == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (!TryScanCString(ctx, address, needle, findLast: true, out var match))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = match;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "8u8lPzUEq+U",
        ExportName = "memchr",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Memchr(CpuContext ctx)
    {
        var address = ctx[CpuRegister.Rdi];
        var needle = unchecked((byte)ctx[CpuRegister.Rsi]);
        var count = ctx[CpuRegister.Rdx];

        Span<byte> current = stackalloc byte[1];
        for (ulong index = 0; index < count; index++)
        {
            if (!TryReadCompat(ctx, address + index, current))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (current[0] == needle)
            {
                ctx[CpuRegister.Rax] = address + index;
                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }
        }

        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "Ls4tzzhimqQ",
        ExportName = "strcat",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strcat(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var source = ctx[CpuRegister.Rsi];
        if (!TryReadCString(ctx, source, 1_048_576, out var sourceBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (!TryReadCString(ctx, destination, 1_048_576, out var destinationBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        // Overwrite the destination terminator and re-terminate after the copied bytes.
        var appendAddress = destination + (ulong)destinationBytes.Length;
        var payload = new byte[sourceBytes.Length + 1];
        sourceBytes.CopyTo(payload.AsSpan());
        if (!TryWriteCompat(ctx, appendAddress, payload))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = destination;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "kHg45qPC6f0",
        ExportName = "strncat",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strncat(CpuContext ctx)
    {
        var destination = ctx[CpuRegister.Rdi];
        var source = ctx[CpuRegister.Rsi];
        var limit = ctx[CpuRegister.Rdx];

        // Bounding the source read by the count yields strncat's "at most n bytes"
        // semantics while still stopping early at the source terminator.
        if (!TryReadCString(ctx, source, limit, out var sourceBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (!TryReadCString(ctx, destination, 1_048_576, out var destinationBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var appendAddress = destination + (ulong)destinationBytes.Length;
        var payload = new byte[sourceBytes.Length + 1];
        sourceBytes.CopyTo(payload.AsSpan());
        if (!TryWriteCompat(ctx, appendAddress, payload))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        ctx[CpuRegister.Rax] = destination;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "viiwFMaNamA",
        ExportName = "strstr",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int Strstr(CpuContext ctx)
    {
        var haystack = ctx[CpuRegister.Rdi];
        var needle = ctx[CpuRegister.Rsi];
        if (!TryReadCString(ctx, haystack, 1_048_576, out var haystackBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (!TryReadCString(ctx, needle, 1_048_576, out var needleBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        // An empty needle matches at the start of the haystack.
        if (needleBytes.Length == 0)
        {
            ctx[CpuRegister.Rax] = haystack;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        var matchIndex = haystackBytes.AsSpan().IndexOf(needleBytes.AsSpan());
        ctx[CpuRegister.Rax] = matchIndex >= 0 ? haystack + (ulong)matchIndex : 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static long _checkReachabilityMissTraceCount;

    // POSIX access(2)-style path reachability probe used by RAGE EnumerationThread.
    [SysAbiExport(
        Nid = "uWyW3v98sU4",
        ExportName = "sceKernelCheckReachability",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelCheckReachability(CpuContext ctx)
    {
        var pathAddress = ctx[CpuRegister.Rdi];
        if (pathAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryReadNullTerminatedUtf8(ctx, pathAddress, MaxGuestStringLength, out var guestPath))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var hostPath = ResolveGuestPath(guestPath);
        if (HostFileExists(hostPath) || HostDirectoryExists(hostPath))
        {
            ctx[CpuRegister.Rax] = 0;
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        // EnumerationThread probes missing mounts during load; surface guest/host
        // paths so North Yankton stalls are diagnosable without SHARPEMU_LOG_IO.
        var miss = Interlocked.Increment(ref _checkReachabilityMissTraceCount);
        if (miss <= 16 || (miss & (miss - 1)) == 0)
        {
            Console.Error.WriteLine(
                $"[LOADER][TRACE] kernel.check_reachability_miss count={miss} " +
                $"guest='{guestPath}' host='{hostPath}'");
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
    }

    [SysAbiExport(
        Nid = "fgIsQ10xYVA",
        ExportName = "sceKernelChmod",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelChmod(CpuContext ctx)
    {
        var pathAddress = ctx[CpuRegister.Rdi];
        var mode = unchecked((uint)ctx[CpuRegister.Rsi]);
        if (pathAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryReadNullTerminatedUtf8(ctx, pathAddress, MaxGuestStringLength, out var guestPath))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var hostPath = ResolveGuestPath(guestPath, out var readOnly);
        if (readOnly && hostPath.Length != 0)
        {
            LogOpenTrace($"chmod readonly path='{guestPath}' host='{hostPath}' mode=0x{mode:X}");
            return KernelReadOnlyFileSystem;
        }

        if (!File.Exists(hostPath) && !Directory.Exists(hostPath))
        {
            AddNegativeStatCacheForGuestPath(guestPath);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        // POSIX permission bits have no host equivalent on Windows; accept the call
        // so guests that chmod their freshly created files/directories can proceed.
        LogOpenTrace($"chmod path='{guestPath}' host='{hostPath}' mode=0x{mode:X}");
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static bool TryCompareStringsCaseInsensitive(
        CpuContext ctx,
        ulong left,
        ulong right,
        ulong limit,
        out int compare)
    {
        compare = 0;
        Span<byte> leftBuffer = stackalloc byte[1];
        Span<byte> rightBuffer = stackalloc byte[1];
        for (ulong index = 0; index < limit; index++)
        {
            if (!TryReadCompat(ctx, left + index, leftBuffer) ||
                !TryReadCompat(ctx, right + index, rightBuffer))
            {
                return false;
            }

            var leftValue = leftBuffer[0];
            var rightValue = rightBuffer[0];
            var leftLower = ToAsciiLower(leftValue);
            var rightLower = ToAsciiLower(rightValue);
            if (leftLower != rightLower)
            {
                compare = leftLower - rightLower;
                return true;
            }

            if (leftValue == 0)
            {
                return true;
            }
        }

        return true;
    }

    private static byte ToAsciiLower(byte value) =>
        value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;
}
