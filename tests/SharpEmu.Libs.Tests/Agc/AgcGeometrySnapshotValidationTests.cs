// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using Xunit;

namespace SharpEmu.Libs.Tests.Agc;

// A retained snapshot is a candidate: the draw uses it only when the state it was captured
// under is the state the interpreter reached, which the prepass cannot know in advance.
[Collection(AgcCommandBufferChainCollection.Name)]
public sealed class AgcGeometrySnapshotValidationTests
{
    private const ulong BaseAddress = 0x1_0000_0000;
    private const int MemorySize = 0x1_0000;
    private const ulong CommandAddress = BaseAddress + 0x1000;
    private const ulong PredicateAddress = BaseAddress + 0x8000;
    private const ulong IndexAddress = BaseAddress + 0x9000;
    private const ulong PatchedIndexAddress = BaseAddress + 0xA000;

    private const uint ItConditionalExecute = 0x22;
    private const uint ItDrawIndex2 = 0x27;
    private const uint ItIndexType = 0x2A;
    private const uint ItWriteData = 0x37;
    private const uint ItSetShaderRegister = 0x76;
    private const uint UserDataRegister = 0x8C;
    private const uint UserDataValue = 0x1234;
    private const uint IndexCount = 6;

    private static uint[] SetShaderRegister(uint offset, uint value) => [Pm4Header(3, ItSetShaderRegister), offset, value];

    private static uint[] IndexType(uint type) => [Pm4Header(2, ItIndexType), type];

    private static uint[] DrawIndex2(ulong indexAddress) =>
        [Pm4Header(6, ItDrawIndex2), IndexCount, unchecked((uint)indexAddress), (uint)(indexAddress >> 32), IndexCount, 0];

    private static uint[] ConditionalExecute(ulong predicateAddress, uint skippedDwords) =>
        [Pm4Header(5, ItConditionalExecute), unchecked((uint)predicateAddress), (uint)(predicateAddress >> 32), 0, skippedDwords];

    private static uint[] WriteData(ulong destination, uint value) =>
        [Pm4Header(5, ItWriteData), 2u << 8, unchecked((uint)destination), (uint)(destination >> 32), value];

    private static uint Pm4Header(uint dwords, uint opcode) =>
        0xC000_0000u | ((dwords - 2) << 16) | (opcode << 8);

    private static (FakeCpuMemory Memory, uint Dwords, ulong DrawPacketAddress) WriteStream(params uint[][] packets)
    {
        var memory = new FakeCpuMemory(BaseAddress, MemorySize);
        var words = packets.SelectMany(static packet => packet).ToArray();
        var drawOffset = 0u;
        foreach (var packet in packets)
        {
            if (packet[0] == Pm4Header(6, ItDrawIndex2))
            {
                break;
            }

            drawOffset += (uint)packet.Length;
        }

        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, words[index]);
            Assert.True(memory.TryWrite(CommandAddress + ((ulong)index * sizeof(uint)), bytes));
        }

        return (memory, (uint)words.Length, CommandAddress + ((ulong)drawOffset * sizeof(uint)));
    }

    private static object CapturedAsThePrepassWould(ulong drawPacketAddress, ulong indexAddress) =>
        AgcExports.CreateGeometrySnapshotsForTests(
            drawPacketAddress,
            indexSize: 0,
            indexAddress,
            IndexCount,
            instanceCount: 1,
            [(UserDataRegister, UserDataValue)]);

    [Fact]
    public void MatchingState_UsesTheSnapshot()
    {
        var (memory, dwords, drawPacket) = WriteStream(
            SetShaderRegister(UserDataRegister, UserDataValue),
            IndexType(0),
            DrawIndex2(IndexAddress));

        AgcExports.GetHeadlessCommandStreamForTests(memory).Submit(0, CommandAddress, dwords, 1, CapturedAsThePrepassWould(drawPacket, IndexAddress));

        Assert.Equal(AgcExports.GeometrySnapshotDecision.Accepted, AgcExports.LastGeometrySnapshotDecisionForTests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CaptureRegisters_MatchInterpreterAcrossFrameBoundary(bool endFrame)
    {
        var (memory, dwords, _) = WriteStream(
            SetShaderRegister(0x48, 1), SetShaderRegister(0x49, 2),
            SetShaderRegister(0x4A, 3), SetShaderRegister(0x4B, 4));
        var context = new CpuContext(memory, Generation.Gen5);
        const ulong submissionAddress = BaseAddress + 0x40;
        context[CpuRegister.Rdi] = submissionAddress;
        Assert.True(context.TryWriteUInt64(submissionAddress, CommandAddress));
        Span<byte> lengthBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lengthBytes, dwords);
        Assert.True(memory.TryWrite(submissionAddress + 8, lengthBytes));
        Assert.Equal(0, AgcExports.DriverSubmitDcb(context));
        if (endFrame)
        {
            Assert.Equal(0, AgcExports.SuspendPoint(context));
        }

        var nextPacket = SetShaderRegister(0xC8, 5);
        for (var index = 0; index < nextPacket.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(lengthBytes, nextPacket[index]);
            Assert.True(memory.TryWrite(CommandAddress + (ulong)(index * 4), lengthBytes));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(lengthBytes, (uint)nextPacket.Length);
        Assert.True(memory.TryWrite(submissionAddress + 8, lengthBytes));
        Assert.Equal(0, AgcExports.DriverSubmitDcb(context));
        var interpreterRegisters = AgcExports.GetHeadlessCommandStreamForTests(memory).Queue.GetInterpreter(0).Registers.Shader;
        var capturedRegisters = AgcExports.GetGeometryCaptureRegistersForTests(memory);
        Assert.Equal(endFrame ? 1 : 5, interpreterRegisters.Count);
        Assert.Equal(interpreterRegisters.OrderBy(static entry => entry.Key), capturedRegisters.OrderBy(static entry => entry.Key));
    }

    // The fillers are one-dword NOPs with a custom code that a longer packet uses for a table.
    [Theory]
    [InlineData(1)]
    [InlineData(200)]
    public void ADeferredPrepassReadsTheChainsAndTablesAsTheyWereAtTheSubmit(int fillers)
    {
        const ulong ChainAddress = BaseAddress + 0x2000;
        const ulong TableAddress = BaseAddress + 0x3000;
        const ulong OuterTableAddress = BaseAddress + 0x3100;
        const ulong SubmissionAddress = BaseAddress + 0x40;
        const uint ItIndirectBuffer = 0x3F;
        const uint ItSetShaderRegisterIndirect = 0x63;
        var memory = new FakeCpuMemory(BaseAddress, MemorySize);
        void Write(ulong address, params uint[] words)
        {
            Span<byte> bytes = stackalloc byte[sizeof(uint)];
            for (var index = 0; index < words.Length; index++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes, words[index]);
                Assert.True(memory.TryWrite(address + ((ulong)index * sizeof(uint)), bytes));
            }
        }

        Write(TableAddress, 0x4A, 3, 0x4B, 4);
        Write(OuterTableAddress, 0x4C, 5);
        uint[] chain =
        [
            .. SetShaderRegister(0x49, 2),
            Pm4Header(5, ItSetShaderRegisterIndirect), unchecked((uint)TableAddress), (uint)(TableAddress >> 32), 0x8000_0000u, 2,
        ];
        Write(ChainAddress, chain);
        uint[] top =
        [
            .. SetShaderRegister(0x48, 1),
            Pm4Header(4, ItIndirectBuffer), unchecked((uint)ChainAddress), (uint)(ChainAddress >> 32), (uint)chain.Length,
            .. Enumerable.Repeat(0xFFFF_1044u, fillers),
            Pm4Header(5, ItSetShaderRegisterIndirect), unchecked((uint)OuterTableAddress), (uint)(OuterTableAddress >> 32), 0x8000_0000u, 1,
        ];
        Write(CommandAddress, top);
        var context = new CpuContext(memory, Generation.Gen5);
        context[CpuRegister.Rdi] = SubmissionAddress;
        Assert.True(context.TryWriteUInt64(SubmissionAddress, CommandAddress));
        Write(SubmissionAddress + 8, (uint)top.Length);
        var deferredBefore = AgcExports.DeferredPrepassWalksForTests;
        Assert.Equal(0, AgcExports.DriverSubmitDcb(context));
        Write(ChainAddress, SetShaderRegister(0x49, 9));
        Write(TableAddress, 0x4A, 7, 0x4B, 8);
        Write(OuterTableAddress, 0x4C, 9);

        var capturedRegisters = AgcExports.GetGeometryCaptureRegistersForTests(memory);
        Assert.True(AgcExports.DeferredPrepassWalksForTests > deferredBefore);
        Assert.Equal(
            new Dictionary<uint, uint> { [0x48] = 1, [0x49] = 2, [0x4A] = 3, [0x4B] = 4, [0x4C] = 5 }.OrderBy(static entry => entry.Key),
            capturedRegisters.OrderBy(static entry => entry.Key));
    }

    [Fact]
    public void ACaptureLastsUntilTheLastOfItsReadersIsDone()
    {
        var capture = new SharpEmu.Libs.Gpu.GpuCommands.SubmittedTableBlock(CommandAddress, 512);
        capture.Reserve(8).Fill(7);
        capture.Commit(3, 8);
        capture.AddUser();
        capture.Dispose();
        Assert.Equal(8, capture.Find(CommandAddress + 12).Length);
        capture.Dispose();
        Assert.True(capture.Find(CommandAddress + 12).IsEmpty);
    }

    [Fact]
    public void ADeferredPrepassHandsItsCaptureToTheNextSubmission()
    {
        const ulong SubmissionAddress = BaseAddress + 0x40;
        var memory = new FakeCpuMemory(BaseAddress, MemorySize);
        var top = SetShaderRegister(0x48, 1);
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        for (var index = 0; index < top.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, top[index]);
            Assert.True(memory.TryWrite(CommandAddress + ((ulong)index * sizeof(uint)), bytes));
        }

        var context = new CpuContext(memory, Generation.Gen5);
        Assert.True(context.TryWriteUInt64(SubmissionAddress, CommandAddress));
        Assert.True(context.TryWriteUInt32(SubmissionAddress + 8, (uint)top.Length));
        void Submit()
        {
            context[CpuRegister.Rdi] = SubmissionAddress;
            Assert.Equal(0, AgcExports.DriverSubmitDcb(context));
            _ = AgcExports.GetGeometryCaptureRegistersForTests(memory);
        }

        Submit();
        var created = AgcExports.CreatedPrepassCapturesForTests;
        Submit();
        Submit();

        Assert.Equal(created, AgcExports.CreatedPrepassCapturesForTests);
    }

    [Fact]
    public void ADeferredPrepassWithThousandsOfTablesHandsItsCaptureToTheNextSubmission()
    {
        const int TableCount = 5000;
        const uint ItNop = 0x10;
        const uint ShaderRegistersIndirect = 0x11;
        const ulong TableBase = BaseAddress + 0x2_0000;
        var memory = new FakeCpuMemory(BaseAddress, 0x4_0000);
        var bytes = new byte[sizeof(uint)];
        void Write(ulong address, uint value)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            Assert.True(memory.TryWrite(address, bytes));
        }

        for (var table = 0; table < TableCount; table++)
        {
            var tableAddress = TableBase + ((ulong)table * 8);
            Write(tableAddress, 0x48);
            Write(tableAddress + 4, (uint)table);
            var packetAddress = CommandAddress + ((ulong)table * 16);
            Write(packetAddress, Pm4Header(4, ItNop) | (ShaderRegistersIndirect << 2));
            Write(packetAddress + 4, 1);
            Write(packetAddress + 8, unchecked((uint)tableAddress));
            Write(packetAddress + 12, (uint)(tableAddress >> 32));
        }

        var context = SubmissionContext(memory, TableCount * 4);
        void Submit()
        {
            context[CpuRegister.Rdi] = BaseAddress + 0x40;
            Assert.Equal(0, AgcExports.DriverSubmitDcb(context));
            Assert.Equal((uint)(TableCount - 1), AgcExports.GetGeometryCaptureRegistersForTests(memory)[0x48]);
        }

        Submit();
        var created = AgcExports.CreatedPrepassCapturesForTests;
        Submit();
        Submit();

        Assert.Equal(created, AgcExports.CreatedPrepassCapturesForTests);
    }

    private static CpuContext SubmissionContext(FakeCpuMemory memory, uint dwords)
    {
        const ulong SubmissionAddress = BaseAddress + 0x40;
        var context = new CpuContext(memory, Generation.Gen5);
        context[CpuRegister.Rdi] = SubmissionAddress;
        Assert.True(context.TryWriteUInt64(SubmissionAddress, CommandAddress));
        Assert.True(context.TryWriteUInt32(SubmissionAddress + 8, dwords));
        return context;
    }

    [Fact]
    public async Task ASuspendPointDoesNotWaitForTheGeometryWalksQueuedBeforeIt()
    {
        var (memory, dwords, _) = WriteStream(SetShaderRegister(0x48, 1));
        var context = SubmissionContext(memory, dwords);
        using var hold = new ManualResetEventSlim(false);
        AgcExports.HoldPrepassWalksForTests(memory, hold);
        try
        {
            Assert.Equal(0, AgcExports.DriverSubmitDcb(context));
            var suspend = Task.Run(() => AgcExports.SuspendPoint(context));
            Assert.Equal(0, await suspend.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        finally
        {
            AgcExports.HoldPrepassWalksForTests(memory, null);
            hold.Set();
        }

        Assert.Empty(AgcExports.GetGeometryCaptureRegistersForTests(memory));
    }

    // The prepass applied the register write; the interpreter skipped it through the predicate.
    [Fact]
    public void RegisterWriteSkippedByConditionalExecute_RejectsTheSnapshot()
    {
        var (memory, dwords, drawPacket) = WriteStream(
            ConditionalExecute(PredicateAddress, 3),
            SetShaderRegister(UserDataRegister, UserDataValue),
            IndexType(0),
            DrawIndex2(IndexAddress));
        Span<byte> zero = stackalloc byte[sizeof(uint)];
        Assert.True(memory.TryWrite(PredicateAddress, zero));

        AgcExports.GetHeadlessCommandStreamForTests(memory).Submit(0, CommandAddress, dwords, 1, CapturedAsThePrepassWould(drawPacket, IndexAddress));

        Assert.Equal(AgcExports.GeometrySnapshotDecision.Rejected, AgcExports.LastGeometrySnapshotDecisionForTests);
    }

    // The stream patches the draw's index address before the draw executes.
    [Fact]
    public void IndexAddressPatchedAfterCapture_RejectsTheSnapshot()
    {
        var (memory, dwords, drawPacket) = WriteStream(
            SetShaderRegister(UserDataRegister, UserDataValue),
            IndexType(0),
            WriteData(CommandAddress + ((3 + 2 + 5 + 2) * sizeof(uint)), unchecked((uint)PatchedIndexAddress)),
            DrawIndex2(IndexAddress));

        AgcExports.GetHeadlessCommandStreamForTests(memory).Submit(0, CommandAddress, dwords, 1, CapturedAsThePrepassWould(drawPacket, IndexAddress));

        Assert.Equal(AgcExports.GeometrySnapshotDecision.Rejected, AgcExports.LastGeometrySnapshotDecisionForTests);
        Assert.True(AgcExports.TryGetGraphicsIndexStateForTests(new CpuContext(memory, Generation.Gen5), out var address, out _, out _));
        Assert.Equal(PatchedIndexAddress, address);
    }
}
