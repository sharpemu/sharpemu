// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using Xunit;

namespace SharpEmu.Libs.Tests.Agc;

// What a submission takes with it at the submit, and what the command stream reads as it runs.
[Collection(AgcCommandBufferChainCollection.Name)]
public sealed class AgcSubmissionCaptureTests
{
    private const ulong BaseAddress = 0x1_0000_0000;
    private const ulong SubmissionAddress = BaseAddress + 0x40;
    private const ulong LengthAddress = SubmissionAddress + 8;
    private const ulong CommandAddress = BaseAddress + 0x1000;
    private const ulong IndexAddress = BaseAddress + 0x9000;
    private const ulong PatchedIndexAddress = BaseAddress + 0xA000;
    private const uint IndexCount = 6;

    private readonly ReadRecordingMemory _memory = new(new FakeCpuMemory(BaseAddress, 0x1_0000));
    private readonly CpuContext _context;

    public AgcSubmissionCaptureTests() => _context = new CpuContext(_memory, Generation.Gen5);

    private AgcExports.HeadlessCommandStream Stream => AgcExports.GetHeadlessCommandStreamForTests(_memory);

    private static uint[] SetShaderRegister(uint offset, uint value) => StreamRunner.Packet(PacketOpcode.SetShaderRegister, offset, value);

    private static uint[] SetShaderRegisters(ulong table, uint count) =>
        StreamRunner.Packet(PacketOpcode.SetShaderRegisterIndirect, StreamRunner.Low(table), StreamRunner.High(table), 0x8000_0000u, count);

    private static uint[] DrawIndex2(ulong indexAddress) =>
        StreamRunner.Packet(PacketOpcode.DrawIndex2, IndexCount, StreamRunner.Low(indexAddress), StreamRunner.High(indexAddress), IndexCount, 0);

    private void Write(ulong address, params uint[] words) => Assert.True(_memory.TryWrite(address, MemoryMarshal.AsBytes(words.AsSpan())));

    private uint WriteCommands(params uint[][] packets)
    {
        var words = StreamRunner.Concat(packets);
        Write(CommandAddress, words);
        Assert.True(_context.TryWriteUInt64(SubmissionAddress, CommandAddress));
        Write(LengthAddress, (uint)words.Length);
        return (uint)words.Length;
    }

    private void Submit(params uint[][] packets)
    {
        WriteCommands(packets);
        _context[CpuRegister.Rdi] = SubmissionAddress;
        Assert.Equal(0, AgcExports.DriverSubmitDcb(_context));
    }

    private static void AssertShaderRegisters(CommandStreamQueue queue, params (uint Offset, uint Value)[] expected) =>
        Assert.Equal(expected, queue.GetInterpreter(0).Registers.Shader.Select(static entry => (entry.Key, entry.Value)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShaderRegistersLastUntilTheFrameBoundary(bool endFrame)
    {
        Submit(SetShaderRegister(0x48, 1), SetShaderRegister(0x49, 2), SetShaderRegister(0x4A, 3), SetShaderRegister(0x4B, 4));
        if (endFrame) Assert.Equal(0, AgcExports.SuspendPoint(_context));
        Submit(SetShaderRegister(0xC8, 5));

        AssertShaderRegisters(Stream.Queue, endFrame ? [(0xC8, 5)] : [(0x48, 1), (0x49, 2), (0x4A, 3), (0x4B, 4), (0xC8, 5)]);
    }

    // The stream runs the submitted buffer and its tables as they were at the submit, and a chained buffer as it is by then.
    // The fillers are one-dword NOPs with a custom code that a longer packet uses for a table.
    [Theory]
    [InlineData(1)]
    [InlineData(200)]
    public void ACapturedSubmissionRunsAsItWasAtTheSubmit(int fillers)
    {
        const ulong commands = StreamRunner.CommandAddress;
        const ulong table = StreamRunner.TableAddress;
        const ulong chain = StreamRunner.DataAddress;
        const ulong chainedTable = StreamRunner.DataAddress + 0x100;
        var host = new RecordingCommandStreamHost();
        var queue = new CommandStreamQueue(host);
        host.WriteWords(table, [0x4C, 5]);
        var chained = StreamRunner.Concat(SetShaderRegister(0x49, 2), SetShaderRegisters(chainedTable, 1));
        uint[] words =
        [
            .. SetShaderRegister(0x48, 1),
            .. StreamRunner.Packet(PacketOpcode.IndirectBuffer, StreamRunner.Low(chain), StreamRunner.High(chain), (uint)chained.Length),
            .. Enumerable.Repeat(0xFFFF_1044u, fillers),
            .. SetShaderRegisters(table, 1),
        ];
        var bytes = MemoryMarshal.AsBytes(words.AsSpan()).ToArray();
        var block = bytes.Length >= 512 ? new SubmittedTableBlock(commands, bytes.Length) : null;
        var tables = AgcExports.CaptureSubmittedTables(new CpuContext(host.Memory, Generation.Gen5), commands, bytes, block);
        queue.EnqueueGraphics(commands, (uint)words.Length, 1, new SubmittedCommandBuffer(bytes, tables) { TableBlock = block });

        host.WriteWords(table, [0x4C, 9]);
        host.WriteWords(chain, chained);
        host.WriteWords(chainedTable, [0x4A, 3]);

        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        AssertShaderRegisters(queue, (0x48, 1), (0x49, 2), (0x4A, 3), (0x4C, 5));
    }

    // The draw reads its indices when it runs. Its submission only reads the packets.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SubmittingAnIndexedDrawDoesNotReadItsIndices(bool multiple)
    {
        var submit = AgcExports.DriverSubmitDcb;
        WriteCommands(SetShaderRegister(0x8C, 1), StreamRunner.Packet(PacketOpcode.IndexType, 0), DrawIndex2(IndexAddress));
        _context[CpuRegister.Rdi] = SubmissionAddress;
        if (multiple)
        {
            submit = AgcExports.DriverSubmitMultiDcbs;
            _context[CpuRegister.Rsi] = LengthAddress;
            _context[CpuRegister.Rdx] = 1;
        }

        Assert.Equal(0, submit(_context));

        Assert.True(AgcExports.TryGetGraphicsIndexStateForTests(_context, out var address, out var count, out _));
        Assert.Equal((IndexAddress, IndexCount), (address, count));
        Assert.DoesNotContain(_memory.Reads, static read => read.Address < IndexAddress + IndexCount * sizeof(ushort) && read.Address + (ulong)read.Length > IndexAddress);
    }

    [Fact]
    public void AnIndexAddressPatchedByTheStreamReachesTheDraw()
    {
        uint[][] before = [SetShaderRegister(0x8C, 1), StreamRunner.Packet(PacketOpcode.IndexType, 0)];
        const uint writeDwords = 5;
        var drawnAddress = CommandAddress + ((ulong)StreamRunner.Concat(before).Length + writeDwords + 2) * sizeof(uint);
        var dwords = WriteCommands([.. before,
            StreamRunner.Packet(PacketOpcode.WriteData, 2u << 8, StreamRunner.Low(drawnAddress), StreamRunner.High(drawnAddress), StreamRunner.Low(PatchedIndexAddress)),
            DrawIndex2(IndexAddress)]);

        Stream.Submit(0, CommandAddress, dwords, 1, null);

        Assert.True(AgcExports.TryGetGraphicsIndexStateForTests(_context, out var address, out _, out _));
        Assert.Equal(PatchedIndexAddress, address);
    }

    private sealed class ReadRecordingMemory(FakeCpuMemory inner) : ICpuMemory
    {
        public List<(ulong Address, int Length)> Reads { get; } = [];

        public bool TryRead(ulong virtualAddress, Span<byte> destination)
        {
            Reads.Add((virtualAddress, destination.Length));
            return inner.TryRead(virtualAddress, destination);
        }

        public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source) => inner.TryWrite(virtualAddress, source);
    }
}
