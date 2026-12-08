// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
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
}

// Resolves the header the guest registered for a code address; a missing header stops the draw.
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
            throw new InvalidDataException("The shader header is not readable.");
        ReadRange(codeAddress, snapshot.CodeSizeBytes);
        if (_fusedPartsOf(codeAddress) is { } parts)
            ReadRange(parts.ContinuationAddress, parts.ContinuationSizeBytes);
        return ranges.ToArray();
    }

    public static void NoteRegistration() => Interlocked.Increment(ref _registrations);

    public static long Registrations => Interlocked.Read(ref _registrations) + Gen5ShaderTranslator.FusedProgramRegistrations;

    public RegisteredShader Require(ulong codeAddress, string label, ReadOnlySpan<uint> userData = default) => RequireEntry(codeAddress, label, userData).Shader;

    internal ShaderHeaderEntry RequireEntry(ulong codeAddress, string label, ReadOnlySpan<uint> userData = default)
    {
        var registrations = Registrations;
        if (_frontend is not null && _snapshotOf(codeAddress) is null)
            return new ShaderHeaderEntry(Read(codeAddress, label, userData), registrations);

        var slot = (int)(((codeAddress >> 8) ^ (codeAddress >> 16)) & 31);
        if (Volatile.Read(ref _recent) is { } recent && Volatile.Read(ref recent[slot]) is { } hit &&
            hit.Shader.CodeAddress == codeAddress && hit.Registrations == registrations)
        {
            return hit;
        }
        lock (_entries)
        {
            if (!_entries.TryGetValue(codeAddress, out var entry) || entry.Registrations != registrations)
            {
                entry = new ShaderHeaderEntry(Read(codeAddress, label), registrations);
                _entries[codeAddress] = entry;
            }
            if (entry.Shader.CodeAddress == codeAddress)
            {
                _recent ??= new ShaderHeaderEntry?[32];
                Volatile.Write(ref _recent[slot], entry);
            }
            return entry;
        }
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
