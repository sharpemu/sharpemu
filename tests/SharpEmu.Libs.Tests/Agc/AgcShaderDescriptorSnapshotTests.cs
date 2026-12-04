// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.ShaderCompiler;
using Xunit;

namespace SharpEmu.Libs.Tests.Agc;

// sceAgcCreateShader captures everything the emulator reads from a descriptor; the guest may reuse that memory.
public sealed class AgcShaderDescriptorSnapshotTests
{
    // Above the tracked GPU space, where the guest stacks live.
    private const ulong StackBase = 0x7FFF_1000_0000;
    // Inside the tracked GPU space: ordinary memory.
    private const ulong TrackedBase = 0x3_1000_0000;
    private const int Size = 0x4000;
    private const ulong Code = 0xAB_7000_0000;
    private const ulong Header = 0x100;
    private const ulong ShTable = 0x200;
    private const ulong CxTable = 0x240;
    private const ulong Specials = 0x280;
    private const ulong InputSemantics = 0x300;
    private const ulong OutputSemantics = 0x340;
    private const ulong UserData = 0x380;
    private const ulong DirectOffsets = 0x3C0;

    [Theory]
    [InlineData(TrackedBase)]
    [InlineData(StackBase)]
    public void CreateShader_ReportsTheDescriptorValues(ulong baseAddress)
    {
        var (memory, context) = Build(baseAddress, Code + 0x100);

        Assert.Equal(0, AgcExports.CreateShader(context));

        AssertValues(AgcExports.CreateShaderHeaderRegistry(context).Require(Code + 0x100, "test"));
    }

    [Theory]
    [InlineData(TrackedBase, 0x00)]
    [InlineData(StackBase, 0x00)]
    [InlineData(StackBase, 0xCC)]
    public void CreateShader_SurvivesTheGuestReusingTheDescriptorMemory(ulong baseAddress, byte fill)
    {
        var code = Code + 0x200;
        var (memory, context) = Build(baseAddress, code);
        Assert.Equal(0, AgcExports.CreateShader(context));

        var garbage = new byte[Size];
        Array.Fill(garbage, fill);
        Assert.True(memory.TryWrite(baseAddress, garbage));

        var shader = AgcExports.CreateShaderHeaderRegistry(context).Require(code, "test");
        AssertValues(shader);
        Assert.Equal(baseAddress + Header, shader.HeaderAddress);
    }

    [Fact]
    public void CreateShader_LeavesAnUnreadableTableToTheDrawThatNeedsIt()
    {
        var code = Code + 0x300;
        var (memory, context) = Build(TrackedBase, code);
        // The semantics table runs past the end of the guest memory.
        WriteUInt32(memory, TrackedBase + Header + 0x50, 0x10);
        WriteUInt64(memory, TrackedBase + Header + 0x30, TrackedBase + Size - 8 - (TrackedBase + Header + 0x30));
        // As before the capture, creation succeeds; the draw that reads the semantics reports them unreadable.
        Assert.Equal(0, AgcExports.CreateShader(context));
        var shader = AgcExports.CreateShaderHeaderRegistry(context).Require(code, "test");
        Assert.Equal(0x10u, shader.InputSemanticsCount);
        Assert.Empty(shader.InputSemantics);
    }

    [Fact]
    public void FusedProgramDecodesAfterItsDescriptorsAreOverwritten()
    {
        const ulong program = TrackedBase + 0x1000;
        const ulong continuation = program + 0x100;
        const ulong entryHeader = TrackedBase + 0x1400;
        const ulong continuationHeader = TrackedBase + 0x1500;
        var memory = new FakeCpuMemory(TrackedBase, Size);
        WriteWords(memory, program, 0xBF800000u, 0xBE802000u);
        WriteWords(memory, continuation, 0xBF800000u, 0xBF810000u);
        WriteUInt32(memory, entryHeader + 0x44, 8);
        WriteUInt32(memory, continuationHeader + 0x44, 8);
        Assert.True(memory.TryWrite(continuationHeader + 0x54, [9, 0]));
        var context = new CpuContext(memory, Generation.Gen5);
        Gen5ShaderTranslator.RegisterFusedProgram(context, program, entryHeader, continuation, continuationHeader);

        Assert.True(memory.TryWrite(entryHeader, new byte[0x100]));
        Assert.True(memory.TryWrite(continuationHeader, Enumerable.Repeat((byte)0xCC, 0x100).ToArray()));

        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(context, program, out var decoded, out var error), error);
        Assert.Equal(["SNop", "SNop", "SNop", "SEndpgm"], decoded.Instructions.Select(static instruction => instruction.Opcode));
        Assert.True(Gen5ShaderTranslator.TryGetFusedProgramDescriptor(context, program, out var descriptor));
        Assert.Equal(8u, descriptor.EntrySizeBytes);
        Assert.Equal(8u, descriptor.ContinuationSizeBytes);
        Assert.Equal(9u, descriptor.ContinuationScratchDwords);
    }

    private static void AssertValues(SharpEmu.Libs.Gpu.Pipelines.RegisteredShader shader)
    {
        Assert.Equal(0x40u, shader.CodeSizeBytes);
        Assert.Equal(7u, shader.ScratchDwords);
        Assert.Equal(2u, shader.InputSemanticsCount);
        Assert.Equal([0xA1u, 0xA2u], shader.InputSemantics);
        Assert.True(shader.HasUserData);
        Assert.Equal(2u, shader.DirectResourceCount);
        Assert.Equal(new ushort[] { 0x0101, 0x0202 }, shader.DirectResourceOffsets);
    }

    private static (FakeCpuMemory Memory, CpuContext Context) Build(ulong baseAddress, ulong code)
    {
        var memory = new FakeCpuMemory(baseAddress, Size);
        var header = baseAddress + Header;
        WriteUInt32(memory, header, 0x34333231);
        WriteUInt32(memory, header + 4, 0x18);
        WriteRelative(memory, header + 0x08, baseAddress + UserData);
        WriteRelative(memory, header + 0x18, baseAddress + CxTable);
        WriteRelative(memory, header + 0x20, baseAddress + ShTable);
        WriteRelative(memory, header + 0x28, baseAddress + Specials);
        WriteRelative(memory, header + 0x30, baseAddress + InputSemantics);
        WriteRelative(memory, header + 0x38, baseAddress + OutputSemantics);
        WriteUInt32(memory, header + 0x44, 0x40);
        WriteUInt32(memory, header + 0x50, 2);
        Assert.True(memory.TryWrite(header + 0x54, [7, 0]));
        Assert.True(memory.TryWrite(header + 0x56, [1, 0]));
        Assert.True(memory.TryWrite(header + 0x5A, [1]));
        Assert.True(memory.TryWrite(header + 0x5B, [1]));
        Assert.True(memory.TryWrite(header + 0x5C, [2]));
        WriteUInt32(memory, baseAddress + ShTable, 0x8);
        WriteUInt32(memory, baseAddress + ShTable + 8, 0x9);
        WriteUInt32(memory, baseAddress + CxTable, 0x1234);
        WriteUInt32(memory, baseAddress + CxTable + 4, 0x5678);
        WriteUInt32(memory, baseAddress + Specials + 12, 0x20);
        WriteUInt32(memory, baseAddress + InputSemantics, 0xA1);
        WriteUInt32(memory, baseAddress + InputSemantics + 4, 0xA2);
        WriteUInt32(memory, baseAddress + OutputSemantics, 0xB1);
        WriteRelative(memory, baseAddress + UserData, baseAddress + DirectOffsets);
        Assert.True(memory.TryWrite(baseAddress + UserData + 0x2C, [2, 0]));
        Assert.True(memory.TryWrite(baseAddress + DirectOffsets, [0x01, 0x01, 0x02, 0x02]));
        return (memory, new CpuContext(memory, Generation.Gen5)
        {
            [CpuRegister.Rdi] = 0,
            [CpuRegister.Rsi] = header,
            [CpuRegister.Rdx] = code,
        });
    }

    private static void WriteRelative(FakeCpuMemory memory, ulong field, ulong target) =>
        WriteUInt64(memory, field, target - field);

    private static void WriteWords(FakeCpuMemory memory, ulong address, params uint[] words)
    {
        for (var index = 0; index < words.Length; index++) WriteUInt32(memory, address + (ulong)index * 4, words[index]);
    }

    private static void WriteUInt32(FakeCpuMemory memory, ulong address, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        Assert.True(memory.TryWrite(address, bytes));
    }

    private static void WriteUInt64(FakeCpuMemory memory, ulong address, ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        Assert.True(memory.TryWrite(address, bytes));
    }
}
