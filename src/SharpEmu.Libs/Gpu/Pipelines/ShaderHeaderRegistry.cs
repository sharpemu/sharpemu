// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.IO.Hashing;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler;

namespace SharpEmu.Libs.Gpu.Pipelines;

// The header data of one registered shader, and its continuation when two objects were joined.
public sealed record RegisteredShader(
    ulong CodeAddress,
    ulong HeaderAddress,
    uint CodeSizeBytes,
    uint ScratchDwords,
    uint InputSemanticsCount,
    ulong ContinuationAddress,
    uint ContinuationSizeBytes)
{
    // The input semantic words captured when the shader was created (fewer than InputSemanticsCount when the
    // table is absent or longer than any stage reads).
    public uint[] InputSemantics { get; init; } = [];
    public bool HasUserData { get; init; }
    internal bool IsRawProgram { get; init; }
    public bool UserDataReadable { get; init; } = true;
    public uint DirectResourceCount { get; init; }
    // Null when the user data names no direct-resource offsets table.
    public ushort[]? DirectResourceOffsets { get; init; }
    public uint ContinuationScratchDwords { get; init; }
    public IShaderFrontend? Frontend { get; init; }
    public ReadOnlyMemory<uint> FrontendUserData { get; init; }
    public (ulong Address, uint SizeBytes)[] AdditionalRanges { get; init; } = [];

    public bool IsFused => ContinuationAddress != 0;

    // The code ranges the identity covers, in program order.
    public (ulong Address, uint SizeBytes)[] CodeRanges => IsFused
        ? [(CodeAddress, CodeSizeBytes), (ContinuationAddress, ContinuationSizeBytes), .. AdditionalRanges]
        : [(CodeAddress, CodeSizeBytes), .. AdditionalRanges];

    public uint TotalCodeSizeBytes => CodeSizeBytes + ContinuationSizeBytes + (uint)AdditionalRanges.Sum(range => range.SizeBytes);
}

// The two code objects the guest joined into one program; the entry ends in a jump to the continuation.
public readonly record struct FusedProgramParts(ulong ContinuationAddress, uint ContinuationSizeBytes, uint? ContinuationScratchDwords);

internal sealed class ShaderHeaderEntry
{
    internal ShaderSource? LastSource;

    public ShaderHeaderEntry(RegisteredShader shader, long registrations)
    {
        Shader = shader;
        Registrations = registrations;
        CodeRanges = shader.CodeRanges;
    }

    public RegisteredShader Shader { get; }

    public long Registrations { get; }

    public (ulong Address, uint SizeBytes)[] CodeRanges { get; }

    public VertexTableMetadata? VertexTables { get; set; }

    public bool InputSemanticsRead { get; set; }

    public uint[]? InputSemantics { get; set; }

    public ulong IdentityHash;

    public int IdentityUses;

    public byte[]? RawCode { get; init; }
}

// Resolves the metadata for the code address selected by the guest.
public sealed class ShaderHeaderRegistry
{
    private readonly CpuContext _context;
    private readonly Func<ulong, ShaderDescriptorSnapshot?> _snapshotOf;
    private readonly Func<ulong, FusedProgramParts?> _fusedPartsOf;
    private readonly IShaderFrontend? _frontend;
    private readonly Dictionary<ulong, ShaderHeaderEntry> _entries = new();
    private ShaderHeaderEntry?[]? _recent;
    private static long _registrations;

    public bool HasFrontend => _frontend is not null;
    internal IShaderFrontend? Frontend => _frontend;
    internal bool SupportsParallelResolution => _frontend?.SupportsParallelResolution ?? true;
    internal long? FrontendImageVersion => _frontend is null ? 0L : _frontend.ImageNormalizationVersion?.Invoke();

    public ShaderHeaderRegistry(CpuContext context, Func<ulong, ShaderDescriptorSnapshot?> snapshotOf, Func<ulong, FusedProgramParts?> fusedPartsOf,
        IShaderFrontend? frontend = null)
    {
        _context = context;
        _snapshotOf = snapshotOf;
        _fusedPartsOf = fusedPartsOf;
        _frontend = frontend;
    }

    internal (ulong Address, byte[] Code)[] ReadDiagnosticCode(ulong codeAddress)
    {
        if (_frontend is not null && _snapshotOf(codeAddress) is null)
        {
            var shader = _frontend.ReadShader(_context, codeAddress, "diagnostic");
            var bytes = new byte[shader.CodeSizeBytes];
            if (!_context.Memory.TryRead(codeAddress, bytes))
                throw new InvalidDataException("The shader code is not readable.");
            return [(codeAddress, bytes)];
        }
        var ranges = new List<(ulong Address, byte[] Code)>();
        void ReadRange(ulong address, uint size)
        {
            if (size == 0 || size > 16 * 1024 * 1024)
                throw new InvalidDataException("The diagnostic shader size is outside the supported range.");
            var code = new byte[size];
            if (!_context.Memory.TryRead(address, code))
                throw new InvalidDataException("The shader code is not readable.");
            ranges.Add((address, code));
        }
        if (_snapshotOf(codeAddress) is not { } snapshot)
            return [(codeAddress, DecodeRawCode(codeAddress))];
        ReadRange(codeAddress, snapshot.CodeSizeBytes);
        if (_fusedPartsOf(codeAddress) is { } parts)
            ReadRange(parts.ContinuationAddress, parts.ContinuationSizeBytes);
        return ranges.ToArray();
    }

    private static readonly ConcurrentDictionary<ulong, long> _addressVersions = new();
    private static readonly ConcurrentDictionary<ulong, byte> _continuationAddresses = new();
    private static long _continuationVersion;

    internal static ShaderDescriptorSnapshot? ReadHeader(ConcurrentDictionary<ulong, ShaderDescriptorSnapshot> headers, ulong codeAddress)
    {
        if (!_addressVersions.ContainsKey(codeAddress) && _addressVersions.TryAdd(codeAddress, 0)) Interlocked.MemoryBarrier();
        return headers.TryGetValue(codeAddress, out var snapshot) ? snapshot : null;
    }

    internal static void NoteContinuation(ulong codeAddress)
    {
        if (!_continuationAddresses.ContainsKey(codeAddress) && _continuationAddresses.TryAdd(codeAddress, 0)) Interlocked.MemoryBarrier();
    }

    internal static void WriteHeader(ConcurrentDictionary<ulong, ShaderDescriptorSnapshot> headers, ulong codeAddress, ShaderDescriptorSnapshot snapshot)
    {
        headers[codeAddress] = snapshot;
        Interlocked.MemoryBarrier();
        var continuation = _continuationAddresses.ContainsKey(codeAddress);
        if (!continuation && !_addressVersions.ContainsKey(codeAddress))
        {
            Direct.DirectDrawTally.NewShaders.Increment();
            return;
        }

        if (continuation) Interlocked.Increment(ref _continuationVersion);
        _addressVersions.AddOrUpdate(codeAddress, 1, static (_, version) => version + 1);

        Direct.DirectDrawTally.ReplacedShaders.Increment();
        NoteRegistration();
    }

    internal static long VersionOf(ShaderProgramRegisters shader)
    {
        var vertex = shader.Vertex;
        return Gen5ShaderTranslator.FusedProgramRegistrations + Interlocked.Read(ref _continuationVersion) + VersionOf(vertex.ExportAddress) +
            VersionOf(vertex.LocalAddress) + VersionOf(vertex.HullAddress) + VersionOf(vertex.GeometryAddress) + VersionOf(vertex.LegacyVertexAddress) +
            VersionOf(shader.Pixel.Address);
    }

    internal static long VersionOf(ulong codeAddress) => codeAddress != 0 && _addressVersions.TryGetValue(codeAddress, out var version) ? version : 0;

    public static void NoteRegistration() => Interlocked.Increment(ref _registrations);

    public static long Registrations => Interlocked.Read(ref _registrations) + Gen5ShaderTranslator.FusedProgramRegistrations;

    // Whether the guest registered a shader at this address: RequireEntry then needs no user data and reads no raw code.
    internal bool IsRegistered(ulong codeAddress) => _snapshotOf(codeAddress) is not null;

    public RegisteredShader Require(ulong codeAddress, string label, ReadOnlySpan<uint> userData = default) => RequireEntry(codeAddress, label, userData).Shader;

    internal ShaderHeaderEntry RequireEntry(ulong codeAddress, string label, ReadOnlySpan<uint> userData = default, bool allowRawCode = false,
        uint rawScratchDwords = 0)
    {
        var slot = (int)(((codeAddress >> 8) ^ (codeAddress >> 16)) & 31);
        while (true)
        {
            var registrations = Registrations;
            if (_frontend is not null && _snapshotOf(codeAddress) is null)
                return new ShaderHeaderEntry(Read(codeAddress, label, userData), registrations);

            var recent = Volatile.Read(ref _recent);
            var hit = recent is null ? null : Volatile.Read(ref recent[slot]);
            if (hit is not null && hit.Shader.CodeAddress == codeAddress &&
                CanReuseEntry(hit, codeAddress, registrations, allowRawCode, rawScratchDwords))
                return hit;

            ShaderHeaderEntry? cached;
            lock (_entries)
                _entries.TryGetValue(codeAddress, out cached);

            // Guest memory reads can wait for the render thread, which can be waiting for a shader lookup.
            var entry = cached;
            if (entry is null || ReferenceEquals(entry, hit) ||
                !CanReuseEntry(entry, codeAddress, registrations, allowRawCode, rawScratchDwords))
            {
                entry = allowRawCode && _context.TargetGeneration == Generation.Gen5 && _snapshotOf(codeAddress) is null
                    ? ReadRawCode(codeAddress, label, registrations, rawScratchDwords)
                    : new ShaderHeaderEntry(Read(codeAddress, label), registrations);
            }

            lock (_entries)
            {
                if (!ReferenceEquals(_entries.GetValueOrDefault(codeAddress), cached) || Registrations != registrations)
                    continue;

                if (!ReferenceEquals(entry, cached))
                    _entries[codeAddress] = entry;
                if (entry.Shader.CodeAddress == codeAddress)
                {
                    _recent ??= new ShaderHeaderEntry?[32];
                    Volatile.Write(ref _recent[slot], entry);
                }
                return entry;
            }
        }
    }

    internal bool TryReadFrontendShader(ulong codeAddress, string label, ReadOnlySpan<uint> userData, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RegisteredShader? shader)
    {
        shader = null;
        if (_frontend is null || _snapshotOf(codeAddress) is not null) return false;
        try
        {
            shader = _frontend.ReadShader(_context, codeAddress, label, userData) with { Frontend = _frontend };
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private bool CanReuseEntry(ShaderHeaderEntry entry, ulong codeAddress, long registrations, bool allowRawCode, uint rawScratchDwords) =>
        entry.Registrations == registrations &&
        (entry.RawCode is null || (allowRawCode && entry.Shader.ScratchDwords >= rawScratchDwords && MatchesRawCode(codeAddress, entry.RawCode)));

    private bool MatchesRawCode(ulong address, ReadOnlySpan<byte> code)
    {
        if (_context.Memory.TryCompare(address, code, out var equal))
            return equal;

        Span<byte> buffer = stackalloc byte[256];
        while (!code.IsEmpty)
        {
            var count = Math.Min(code.Length, buffer.Length);
            var chunk = buffer[..count];
            if (!_context.Memory.TryRead(address, chunk) || !chunk.SequenceEqual(code[..count]))
                return false;
            code = code[count..];
            address += (uint)count;
        }
        return true;
    }

    private ShaderHeaderEntry ReadRawCode(ulong address, string label, long registrations, uint scratchDwords)
    {
        byte[] code;
        try
        {
            code = DecodeRawCode(address);
        }
        catch (InvalidDataException exception)
        {
            throw SubmissionScheduler.Fatal($"The direct shader binary is invalid: label={label} shader=0x{address:X16} error={exception.Message}");
        }

        var shader = new RegisteredShader(address, 0, (uint)code.Length, scratchDwords, 0, 0, 0) { IsRawProgram = true };
        return new ShaderHeaderEntry(shader, registrations) { RawCode = code, IdentityHash = XxHash3.HashToUInt64(code) };
    }

    private byte[] DecodeRawCode(ulong address)
    {
        if (!Gen5ShaderTranslator.TryDecodeProgram(_context, address, out var program, out var error))
            throw new InvalidDataException(error);

        var lastInstruction = program.Instructions[^1];
        var size = lastInstruction.Pc + (uint)lastInstruction.Words.Count * sizeof(uint);
        var code = new byte[size];
        if (!_context.Memory.TryRead(address, code))
            throw new InvalidDataException($"The direct shader code is unreadable: size=0x{size:X8}.");
        return code;
    }

    private RegisteredShader Read(ulong codeAddress, string label, ReadOnlySpan<uint> userData = default)
    {
        var snapshot = _snapshotOf(codeAddress);
        if (_frontend is not null && snapshot is null)
        {
            try
            {
                return _frontend.ReadShader(_context, codeAddress, label, userData) with { Frontend = _frontend };
            }
            catch (InvalidDataException exception)
            {
                throw SubmissionScheduler.Fatal($"The shader binary is invalid: label={label} shader=0x{codeAddress:X16} error={exception.Message}");
            }
        }
        if (snapshot is null)
        {
            throw SubmissionScheduler.Fatal($"The shader has no registered header: label={label} shader=0x{codeAddress:X16}.");
        }

        var codeSize = RequireCodeSize(snapshot, codeAddress, label);
        var continuationAddress = 0ul;
        var continuationSize = 0u;
        uint continuationScratchDwords = 0;
        if (_fusedPartsOf(codeAddress) is { } parts)
        {
            continuationAddress = parts.ContinuationAddress;
            continuationSize = parts.ContinuationSizeBytes;
            if (continuationSize == 0 || continuationSize % sizeof(uint) != 0)
            {
                throw SubmissionScheduler.Fatal($"The shader header carries an invalid code size: label={label} shader=0x{parts.ContinuationAddress:X16} size=0x{continuationSize:X8}.");
            }
            if (parts.ContinuationScratchDwords is not { } scratch)
            {
                throw SubmissionScheduler.Fatal($"The continuation shader scratch size is unreadable: label={label} shader=0x{parts.ContinuationAddress:X16}.");
            }
            continuationScratchDwords = scratch;
        }

        return new RegisteredShader(
            codeAddress,
            snapshot.HeaderAddress,
            codeSize,
            snapshot.ScratchDwords,
            snapshot.InputSemanticsCount,
            continuationAddress,
            continuationSize)
        {
            ContinuationScratchDwords = continuationScratchDwords,
            InputSemantics = snapshot.InputSemantics,
            HasUserData = snapshot.HasUserData,
            UserDataReadable = snapshot.UserDataReadable,
            DirectResourceCount = snapshot.DirectResourceCount,
            DirectResourceOffsets = snapshot.DirectResourceOffsets,
        };
    }

    public RegisteredShader? RequireMergedHull(ulong localAddress, ulong hullAddress, ReadOnlySpan<uint> userData)
    {
        if (_frontend is null || _snapshotOf(localAddress) is not null)
            return null;
        try
        {
            return _frontend.ReadMergedHull(_context, localAddress, hullAddress, userData) is { } shader
                ? shader with { Frontend = _frontend }
                : null;
        }
        catch (InvalidDataException exception)
        {
            throw SubmissionScheduler.Fatal($"The shader binary is invalid: label=merged-hull shader=0x{localAddress:X16} hull=0x{hullAddress:X16} error={exception.Message}");
        }
    }

    private static uint RequireCodeSize(ShaderDescriptorSnapshot snapshot, ulong codeAddress, string label)
    {
        var codeSize = snapshot.CodeSizeBytes;
        if (codeSize == 0 || codeSize % sizeof(uint) != 0)
        {
            var dump = Convert.ToHexString(snapshot.HeaderBytes);
            throw SubmissionScheduler.Fatal($"The shader header carries an invalid code size: label={label} shader=0x{codeAddress:X16} size=0x{codeSize:X8} header=0x{snapshot.HeaderAddress:X16} bytes={dump}.");
        }

        return codeSize;
    }
}
