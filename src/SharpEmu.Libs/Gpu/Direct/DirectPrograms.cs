// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;

namespace SharpEmu.Libs.Gpu.Direct;

internal sealed class DirectPrograms(ShaderPipelineCache pipelines)
{
    private const int MaximumPrograms = 16384;
    private const int PageShift = 12;
    private const int MaximumRetryShift = 12;

    private sealed class Program
    {
        internal (ulong Address, uint SizeBytes)[] Ranges = [];
        internal ulong Hash;
        internal long Order;
        internal int Stamp;
        internal int Failures;
        internal long Retry;
    }

    private readonly Dictionary<(ulong Code, ulong Continuation, bool Pixel), Program> _programs = new();
    private Program? _vertex;
    private Program? _pixel;
    private ulong _vertexCode;
    private ulong _pixelCode;
    private ulong _continuation;
    private bool _takesContinuation;
    private long _order = long.MinValue;

    internal ulong VertexHash => _vertex?.Hash ?? 0;
    internal ulong PixelHash => _pixel?.Hash ?? 0;

    internal bool TryIdentify(ShaderProgramRegisters shader, long order, out bool changed)
    {
        changed = false;
        var vertex = shader.Vertex;
        var pixel = shader.Pixel;
        var settled = order == _order && vertex.ExportAddress == _vertexCode && IsUnwritten(_vertex);
        if (!settled) _takesContinuation = pipelines.TakesContinuationFromUserData(vertex.ExportAddress);
        var continuation = _takesContinuation ? ContinuationOf(vertex) : 0;
        if (settled && continuation == _continuation && pixel.Address == _pixelCode && IsUnwritten(_pixel)) return _vertex is { Hash: not 0 };

        var vertexHash = VertexHash;
        var pixelHash = PixelHash;
        if (_programs.Count >= MaximumPrograms) _programs.Clear();
        _vertex = Find(vertex.ExportAddress, continuation, vertex.GeometryUserScalars, vertex.GeometryResource2.UserScalarCount, pixel: false, order);
        _pixel = Find(pixel.Address, 0, pixel.UserScalars, pixel.Resource2.UserScalarCount, pixel: true, order);
        _vertexCode = vertex.ExportAddress;
        _pixelCode = pixel.Address;
        _continuation = continuation;
        _order = order;
        changed = vertexHash != VertexHash || pixelHash != PixelHash;
        return _vertex is { Hash: not 0 };
    }

    private static ulong ContinuationOf(VertexStageRegisters vertex)
    {
        var words = UserData(vertex.GeometryUserScalars, vertex.GeometryResource2.UserScalarCount);
        return words.Length < 2 ? 0 : words[0] | ((ulong)words[1] << 32);
    }

    private static ReadOnlySpan<uint> UserData(UserScalarRegisters registers, uint declared)
    {
        var count = declared == 0 ? registers.Count : declared;
        return registers.ValueSpan((int)Math.Min(count, UserScalarRegisters.Capacity));
    }

    private static bool IsUnwritten(Program? program) => program is null || program.Stamp == StampOf(program.Ranges);

    internal static int StampOf((ulong Address, uint SizeBytes)[] ranges)
    {
        var stamp = 0;
        foreach (var (address, size) in ranges)
        {
            var last = (address + size - 1) >> PageShift;
            for (var page = address >> PageShift; page <= last; page++) stamp = unchecked(stamp + GuestChangeStamps.OfPage(page));
        }

        return stamp;
    }

    private Program? Find(ulong code, ulong continuation, UserScalarRegisters registers, uint declared, bool pixel, long order)
    {
        if (code == 0) return null;
        ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_programs, (code, continuation, pixel), out _);
        var program = slot ??= new Program { Order = long.MinValue };
        var stamp = StampOf(program.Ranges);
        if (program.Order == order && program.Stamp == stamp) return program;
        if (program.Hash == 0 && order < program.Retry) return program;
        if (program.Hash == 0 || !pipelines.TryHashFrontendCode(program.Ranges, out var hash) || hash != program.Hash)
        {
            program.Hash = Identify(code, pixel, UserData(registers, declared), out program.Ranges, out stamp);
            program.Retry = order + (1L << Math.Min(program.Failures, MaximumRetryShift));
            program.Failures = program.Hash == 0 ? program.Failures + 1 : 0;
        }

        program.Order = order;
        program.Stamp = stamp;
        return program;
    }

    private ulong Identify(ulong code, bool pixel, ReadOnlySpan<uint> userData, out (ulong Address, uint SizeBytes)[] ranges, out int stamp)
    {
        if (pipelines.TryIdentifyFrontendShader(code, pixel ? "pixel" : "vertex", userData, out var found, out var hash))
        {
            stamp = StampOf(found);
            if (pipelines.TryHashFrontendCode(found, out var confirmed) && confirmed == hash)
            {
                ranges = found;
                return hash;
            }
        }

        ranges = [];
        stamp = 0;
        return 0;
    }
}
