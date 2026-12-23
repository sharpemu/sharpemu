// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.GnmMode.Shaders;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Tests.Gpu.Pipelines;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Direct;

[Collection(SchedulingStateCollection.Name)]
public sealed class DirectProgramsTests
{
    private const ulong Vertex = PipelineTestGuest.MemoryBase + 0x1_0000;
    private const ulong Pixel = PipelineTestGuest.MemoryBase + 0x2_0000;
    private const ulong FirstFetch = PipelineTestGuest.MemoryBase + 0x3_0000;
    private const ulong SecondFetch = PipelineTestGuest.MemoryBase + 0x4_0000;
    private const uint CallFetch = 0xBE802100;
    private const uint Return = 0xBE802000;
    private const uint EndProgram = 0xBF810000;

    private readonly PipelineTestGuest _guest = new();
    private readonly GcnShaderFrontend _frontend = new();
    private readonly ShaderHeaderRegistry _registry;
    private readonly DirectPrograms _programs;
    private readonly ShaderProgramRegisters _shader = new();

    public DirectProgramsTests()
    {
        _registry = new ShaderHeaderRegistry(_guest.Context, _ => null, _ => null, _frontend);
        _programs = new DirectPrograms(new ShaderPipelineCache(_guest.Context, _guest.Host, _guest.Compiler, _registry));
        WriteBinary(Vertex, CallFetch, EndProgram);
        WriteBinary(Pixel, 0x7E000280, EndProgram);
        _guest.WriteWords(FirstFetch, 0x7E0802F2, Return);
        _guest.WriteWords(SecondFetch, 0x7E0802F2, 0x7E1002F2, Return);
        _shader.Vertex.ExportAddress = Vertex;
        _shader.Vertex.GeometryResource2 = GeometryResource2.Decode(2u << 1);
        _shader.Pixel.Address = Pixel;
        SelectFetch(FirstFetch);
    }

    [Fact]
    public void IdentityMatchesTheHashThePipelineCacheUses()
    {
        Assert.True(_programs.TryIdentify(_shader, 1, out var changed));
        Assert.True(changed);
        Assert.Equal(Expected(Vertex, "vertex", FirstFetch), _programs.VertexHash);
        Assert.Equal(Expected(Pixel, "pixel", 0), _programs.PixelHash);
        Assert.True(_programs.TryIdentify(_shader, 1, out changed));
        Assert.False(changed);
    }

    [Fact]
    public void TheFetchFunctionOfEachDrawIsPartOfItsIdentity()
    {
        Assert.True(_programs.TryIdentify(_shader, 1, out _));
        var first = _programs.VertexHash;
        SelectFetch(SecondFetch);
        Assert.True(_programs.TryIdentify(_shader, 1, out var changed));
        Assert.True(changed);
        Assert.Equal(Expected(Vertex, "vertex", SecondFetch), _programs.VertexHash);
        SelectFetch(FirstFetch);
        Assert.True(_programs.TryIdentify(_shader, 1, out changed));
        Assert.True(changed);
        Assert.Equal(first, _programs.VertexHash);
    }

    [Fact]
    public void UserDataIsNoIdentityOfAProgramThatCallsNoFetchFunction()
    {
        WriteBinary(Vertex, 0x7E000280, EndProgram);
        Assert.True(_programs.TryIdentify(_shader, 1, out _));
        SelectFetch(SecondFetch);
        Assert.True(_programs.TryIdentify(_shader, 1, out var changed));
        Assert.False(changed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacedCodeChangesTheIdentity(bool noted)
    {
        Assert.True(_programs.TryIdentify(_shader, 1, out _));
        var first = _programs.VertexHash;
        _guest.WriteWords(FirstFetch, 0x7E080280);
        if (noted) GuestChangeStamps.Note(FirstFetch, sizeof(uint));
        Assert.True(_programs.TryIdentify(_shader, noted ? 1 : 2, out var changed));
        Assert.True(changed);
        Assert.NotEqual(first, _programs.VertexHash);
        Assert.Equal(Expected(Vertex, "vertex", FirstFetch), _programs.VertexHash);
    }

    [Fact]
    public void UnreadableVertexCodeLeavesTheDrawToTheOtherPathUntilItIsReadable()
    {
        _shader.Vertex.ExportAddress = Vertex + 0x800;
        Assert.False(_programs.TryIdentify(_shader, 1, out _));
        Assert.False(_programs.TryIdentify(_shader, 1, out _));
        WriteBinary(Vertex + 0x800, 0x7E000280, EndProgram);
        Assert.True(_programs.TryIdentify(_shader, 2, out var changed));
        Assert.True(changed);
    }

    private void SelectFetch(ulong address) => _shader.Vertex.GeometryUserScalars.SetRange(0, [(uint)address, (uint)(address >> 32)], default);

    private ulong Expected(ulong code, string label, ulong fetch) =>
        ShaderIdentity.ComputeContent(_guest.Memory, _registry.Require(code, label, [(uint)fetch, (uint)(fetch >> 32)]).CodeRanges, label) ^ _frontend.CacheDomain;

    private void WriteBinary(ulong address, params uint[] code)
    {
        var size = 8 + code.Length * sizeof(uint);
        var info = (size + 16 + 7) & ~7;
        _guest.WriteWords(address, [0xBEEB03FF, (uint)info / 8 - 1, .. code]);
        _guest.Write(address + (ulong)info, [.. "OrbShdr"u8, 7]);
        _guest.WriteWords(address + (ulong)info + 8, ((uint)size << 8) | 0x11, 0, 0, 0, 0);
    }
}
