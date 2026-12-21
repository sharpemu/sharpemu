// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.Audio;
using Xunit;

namespace SharpEmu.Libs.Tests.Audio;

[CollectionDefinition("AjmState", DisableParallelization = true)]
public sealed class AjmStateCollection
{
    public const string Name = "AjmState";
}

[Collection(AjmStateCollection.Name)]
public sealed class AjmExportsTests : IDisposable
{
    private const int InvalidContext = unchecked((int)0x80930002);
    private const int InvalidInstance = unchecked((int)0x80930003);
    private const int InvalidParameter = unchecked((int)0x80930005);
    private const int CodecAlreadyRegistered = unchecked((int)0x80930009);
    private const int CodecNotRegistered = unchecked((int)0x8093000A);
    private const ulong MemoryBase = 0x1_0000_0000;
    private const ulong ContextAddress = MemoryBase + 0x100;
    private const ulong InstanceAddress = MemoryBase + 0x200;
    private const ulong BatchInfoAddress = MemoryBase + 0x300;
    private const ulong StatisticsAddress = MemoryBase + 0x400;
    private const ulong BatchBufferAddress = MemoryBase + 0x500;

    private readonly FakeCpuMemory _memory = new(MemoryBase, 0x1000);
    private readonly CpuContext _ctx;

    public AjmExportsTests()
    {
        AjmExports.ResetForTests();
        _ctx = new CpuContext(_memory, Generation.Gen5);
    }

    [Fact]
    public void InstanceLifecycle_RegisteredCodecCreatesAndDestroysInstance()
    {
        var contextId = Initialize();

        Assert.Equal(0, RegisterCodec(contextId, 1));
        Assert.Equal(0, CreateInstance(contextId, 1, 0x401, InstanceAddress));
        Assert.Equal(0x4001u, ReadUInt32(InstanceAddress));

        Assert.Equal(0, DestroyInstance(contextId, 0x4001));
        Assert.Equal(InvalidInstance, DestroyInstance(contextId, 0x4001));
    }

    [Fact]
    public void Initialize_Gen5AcceptsOpaqueInitializationValueAndWritesContext()
    {
        _ctx[CpuRegister.Rdi] = 0x0000000300000000;
        _ctx[CpuRegister.Rsi] = ContextAddress;

        Assert.Equal(0, AjmExports.AjmInitialize(_ctx));
        var contextId = ReadUInt32(ContextAddress);
        Assert.NotEqual(0u, contextId);
        Assert.Equal(0, RegisterCodec(contextId, 1));
    }

    [Fact]
    public void Initialize_Gen4StillRejectsNonzeroReservedValue()
    {
        var context = new CpuContext(_memory, Generation.Gen4);
        const uint sentinel = 0xCCCCCCCC;
        WriteUInt32(ContextAddress, sentinel);
        context[CpuRegister.Rdi] = 0x0000000300000000;
        context[CpuRegister.Rsi] = ContextAddress;

        Assert.Equal(unchecked((int)0x806A0001), AjmExports.AjmInitialize(context));
        Assert.Equal(sentinel, ReadUInt32(ContextAddress));
    }

    [Fact]
    public void InstanceCreate_UnregisteredCodecDoesNotWriteOutput()
    {
        var contextId = Initialize();
        WriteUInt32(InstanceAddress, 0xCCCCCCCC);

        Assert.Equal(CodecNotRegistered, CreateInstance(contextId, 1, 0x401, InstanceAddress));
        Assert.Equal(0xCCCCCCCCu, ReadUInt32(InstanceAddress));
    }

    [Fact]
    public void InstanceCreate_FaultingOutputDoesNotAdvanceInstanceId()
    {
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 1));

        Assert.Equal(InvalidParameter, CreateInstance(contextId, 1, 0x401, MemoryBase + 0x1000));
        Assert.Equal(0, CreateInstance(contextId, 1, 0x401, InstanceAddress));
        Assert.Equal(0x4001u, ReadUInt32(InstanceAddress));
        Assert.Equal(0, DestroyInstance(contextId, 0x4001));
    }

    [Fact]
    public void ModuleRegister_RejectsDuplicateAndUnknownContext()
    {
        var contextId = Initialize();

        Assert.Equal(0, RegisterCodec(contextId, 1));
        Assert.Equal(CodecAlreadyRegistered, RegisterCodec(contextId, 1));
        Assert.Equal(InvalidContext, RegisterCodec(contextId + 1, 1));
    }

    [Fact]
    public void ModuleUnregister_RemovesRegisteredCodecAndRejectsUnknownContext()
    {
        var contextId = Initialize();

        Assert.Equal(0, RegisterCodec(contextId, 1));
        Assert.Equal(0, UnregisterCodec(contextId, 1));
        // The codec is actually gone, not just a no-op stub: it's unusable
        // for a new instance, and re-registering no longer hits
        // CodecAlreadyRegistered.
        Assert.Equal(CodecNotRegistered, CreateInstance(contextId, 1, 0x401, InstanceAddress));
        Assert.Equal(0, RegisterCodec(contextId, 1));

        Assert.Equal(InvalidContext, UnregisterCodec(contextId + 1, 1));
    }

    [Fact]
    public void ModuleUnregister_UnknownCodecIsToleratedAsANoOp()
    {
        var contextId = Initialize();

        Assert.Equal(0, UnregisterCodec(contextId, 1));
    }

    [Fact]
    public void MemoryRegistration_TracksValidContextAndToleratesRepeatedUnregister()
    {
        var contextId = Initialize();
        const ulong address = 0x4_D4E0_0000;

        Assert.Equal(0, RegisterMemory(contextId, address, 4));
        Assert.Equal(0, UnregisterMemory(contextId, address));
        Assert.Equal(0, UnregisterMemory(contextId, address));
        Assert.Equal(InvalidContext, RegisterMemory(contextId + 1, address, 4));
        Assert.Equal(InvalidContext, UnregisterMemory(contextId + 1, address));
        Assert.Equal(InvalidParameter, RegisterMemory(contextId, 0, 4));
        Assert.Equal(InvalidParameter, RegisterMemory(contextId, address, 0));
        Assert.Equal(InvalidParameter, UnregisterMemory(contextId, 0));
    }

    [Fact]
    public void BatchInitializeAndStatistics_WriteExpectedAbiStructures()
    {
        Span<byte> sentinel = stackalloc byte[48];
        sentinel.Fill(0xCC);
        Assert.True(_memory.TryWrite(StatisticsAddress, sentinel));

        _ctx[CpuRegister.Rdi] = BatchBufferAddress;
        _ctx[CpuRegister.Rsi] = 0x200;
        _ctx[CpuRegister.Rdx] = BatchInfoAddress;
        Assert.Equal(0, AjmExports.AjmBatchInitialize(_ctx));

        Assert.Equal(BatchBufferAddress, ReadUInt64(BatchInfoAddress));
        Assert.Equal(0ul, ReadUInt64(BatchInfoAddress + 8));
        Assert.Equal(0x200ul, ReadUInt64(BatchInfoAddress + 16));
        Assert.Equal(0ul, ReadUInt64(BatchInfoAddress + 24));
        Assert.Equal(0ul, ReadUInt64(BatchInfoAddress + 32));

        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = StatisticsAddress;
        _ctx.SetXmmRegister(0, BitConverter.SingleToUInt32Bits(0.25f), 0);
        Assert.Equal(0, AjmExports.AjmBatchJobGetStatistics(_ctx));

        Assert.Equal(88ul, ReadUInt64(BatchInfoAddress + 8));
        Assert.Equal(BatchBufferAddress, ReadUInt64(BatchInfoAddress + 24));
        Assert.Equal(0ul, ReadUInt64(BatchInfoAddress + 32));
        Assert.All(ReadBytes(StatisticsAddress, 48), value => Assert.Equal(0, value));
        Assert.All(ReadBytes(BatchBufferAddress, 88), value => Assert.Equal(0, value));
    }

    /// <summary>
    /// Demon's Souls creates ATRAC9 voices with low flag words 1, 2, 4 and 8 —
    /// the channel counts of the streams they carry. Rejecting any of them left
    /// the title holding SCE_AJM_INSTANCE_INVALID for that voice, so its 4- and
    /// 8-channel movie stems played silence.
    /// </summary>
    [Theory]
    [InlineData(0x1_0000_0001ul)]
    [InlineData(0x1_0000_0002ul)]
    [InlineData(0x1_0000_0004ul)]
    [InlineData(0x1_0000_0008ul)]
    public void InstanceCreate_AcceptsEveryChannelCountFlagWord(ulong flags)
    {
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 1));

        Assert.Equal(0, CreateInstance(contextId, 1, flags, InstanceAddress));
        Assert.Equal(0x4001u, ReadUInt32(InstanceAddress));
    }

    /// <summary>
    /// sceAjmBatchJobRunSplit gathers arrays of AjmBuffer descriptors rather than
    /// a single pointer/size pair, and its sideband layout is positional: result,
    /// then only the blocks the job flags asked for.
    /// </summary>
    [Fact]
    public void BatchJobRunSplit_GathersDescriptorsAndWritesFlaggedSideband()
    {
        const ulong inputDescriptors = MemoryBase + 0x600;
        const ulong outputDescriptors = MemoryBase + 0x640;
        const ulong inputData = MemoryBase + 0x700;
        const ulong outputData = MemoryBase + 0x800;
        const ulong sideband = MemoryBase + 0x900;
        const ulong streamSideband = 1ul << 47;
        const ulong multipleFrames = 1ul << 12;

        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 2));
        Assert.Equal(0, CreateInstance(contextId, 2, 0x2_0000_0002, InstanceAddress));
        var instanceId = ReadUInt32(InstanceAddress);

        InitializeBatch(BatchBufferAddress, 0x200, BatchInfoAddress);

        // Two input descriptors totalling 0x30 bytes, one output of 0x40.
        WriteUInt64(inputDescriptors, inputData);
        WriteUInt64(inputDescriptors + 8, 0x20);
        WriteUInt64(inputDescriptors + 16, inputData + 0x20);
        WriteUInt64(inputDescriptors + 24, 0x10);
        WriteUInt64(outputDescriptors, outputData);
        WriteUInt64(outputDescriptors + 8, 0x40);

        Span<byte> dirty = stackalloc byte[0x40];
        dirty.Fill(0xAB);
        Assert.True(_memory.TryWrite(outputData, dirty));

        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = instanceId;
        _ctx[CpuRegister.Rdx] = streamSideband | multipleFrames;
        _ctx[CpuRegister.Rcx] = inputDescriptors;
        _ctx[CpuRegister.R8] = 2;
        _ctx[CpuRegister.R9] = outputDescriptors;
        WriteStackArgs(outputCount: 1, sidebandAddress: sideband, sidebandSize: 0x20);

        Assert.Equal(0, AjmExports.AjmBatchJobRunSplit(_ctx));

        // A non-ATRAC9 instance stays a silence stub: the output is cleared and
        // the whole gathered input is reported consumed.
        Assert.All(ReadBytes(outputData, 0x40), value => Assert.Equal(0, value));

        var result = ReadBytes(sideband, 0x20);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(result));            // AjmSidebandResult
        Assert.Equal(0x30, BinaryPrimitives.ReadInt32LittleEndian(result.AsSpan(8)));  // stream.input_consumed
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(result.AsSpan(12)));    // stream.output_written
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(24)));  // mframe.num_frames

        // SCE_AJM_JOB_RUN_SPLIT_SIZE(3) = 32 + (16 * 3).
        Assert.Equal(80ul, ReadUInt64(BatchInfoAddress + 8));
    }

    /// <summary>
    /// With asynchronous batches a job runs after sceAjmBatchStart, on the AJM thread, and sceAjmBatchWait collects it, as with
    /// the decoder hardware. The job's buffer descriptors are read when it is added, so a title that reuses that memory before
    /// the batch starts still gets the buffers it named.
    /// </summary>
    [Fact]
    public void AnAsyncBatchRunsAfterStartWithTheDescriptorsItWasGiven()
    {
        const ulong inputDescriptors = MemoryBase + 0x600;
        const ulong outputDescriptors = MemoryBase + 0x640;
        const ulong inputData = MemoryBase + 0x700;
        const ulong outputData = MemoryBase + 0x800;
        const ulong sideband = MemoryBase + 0x900;
        const ulong errorAddress = MemoryBase + 0x980;
        const ulong batchOut = MemoryBase + 0x9C0;
        const ulong streamSideband = 1ul << 47;
        const ulong multipleFrames = 1ul << 12;

        AjmExports.AsyncBatches = true;
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 2));
        Assert.Equal(0, CreateInstance(contextId, 2, 0x2_0000_0002, InstanceAddress));
        var instanceId = ReadUInt32(InstanceAddress);
        InitializeBatch(BatchBufferAddress, 0x200, BatchInfoAddress);

        WriteUInt64(inputDescriptors, inputData);
        WriteUInt64(inputDescriptors + 8, 0x20);
        WriteUInt64(inputDescriptors + 16, inputData + 0x20);
        WriteUInt64(inputDescriptors + 24, 0x10);
        WriteUInt64(outputDescriptors, outputData);
        WriteUInt64(outputDescriptors + 8, 0x40);
        Span<byte> dirty = stackalloc byte[0x40];
        dirty.Fill(0xAB);
        Assert.True(_memory.TryWrite(outputData, dirty));
        Assert.True(_memory.TryWrite(sideband, dirty[..0x20]));

        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = instanceId;
        _ctx[CpuRegister.Rdx] = streamSideband | multipleFrames;
        _ctx[CpuRegister.Rcx] = inputDescriptors;
        _ctx[CpuRegister.R8] = 2;
        _ctx[CpuRegister.R9] = outputDescriptors;
        WriteStackArgs(outputCount: 1, sidebandAddress: sideband, sidebandSize: 0x20);
        Assert.Equal(0, AjmExports.AjmBatchJobRunSplit(_ctx));

        // Nothing ran yet, and the job size is accounted for as before.
        Assert.All(ReadBytes(outputData, 0x40), value => Assert.Equal(0xAB, value));
        Assert.Equal(80ul, ReadUInt64(BatchInfoAddress + 8));

        // The title reuses the descriptor memory before starting the batch.
        WriteUInt64(inputDescriptors, 0);
        WriteUInt64(inputDescriptors + 8, 0);
        WriteUInt64(outputDescriptors, MemoryBase + 0xF00);
        WriteUInt64(outputDescriptors + 8, 0x10);

        _ctx[CpuRegister.Rdi] = contextId;
        _ctx[CpuRegister.Rsi] = BatchInfoAddress;
        _ctx[CpuRegister.Rdx] = 0;
        _ctx[CpuRegister.Rcx] = errorAddress;
        _ctx[CpuRegister.R8] = batchOut;
        Assert.Equal(0, AjmExports.AjmBatchStart(_ctx));

        _ctx[CpuRegister.Rdi] = contextId;
        _ctx[CpuRegister.Rsi] = ReadUInt32(batchOut);
        _ctx[CpuRegister.Rdx] = uint.MaxValue;
        _ctx[CpuRegister.Rcx] = errorAddress;
        Assert.Equal(0, AjmExports.AjmBatchWait(_ctx));

        Assert.All(ReadBytes(outputData, 0x40), value => Assert.Equal(0, value));
        var result = ReadBytes(sideband, 0x20);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(result));
        Assert.Equal(0x30, BinaryPrimitives.ReadInt32LittleEndian(result.AsSpan(8)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(24)));
    }

    /// <summary>Jobs of an asynchronous batch run in the order they were added, and a second wait on it succeeds.</summary>
    [Fact]
    public void AnAsyncBatchRunsItsJobsInOrder()
    {
        const ulong first = MemoryBase + 0x600;
        const ulong second = MemoryBase + 0x700;
        const ulong errorAddress = MemoryBase + 0x980;
        const ulong batchOut = MemoryBase + 0x9C0;

        AjmExports.AsyncBatches = true;
        var contextId = Initialize();
        InitializeBatch(BatchBufferAddress, 0x200, BatchInfoAddress);
        Span<byte> sentinel = stackalloc byte[48];
        sentinel.Fill(0xCC);
        Assert.True(_memory.TryWrite(first, sentinel));
        Assert.True(_memory.TryWrite(second, sentinel));

        foreach (var address in new[] { first, second })
        {
            _ctx[CpuRegister.Rdi] = BatchInfoAddress;
            _ctx[CpuRegister.Rsi] = address;
            Assert.Equal(0, AjmExports.AjmBatchJobGetStatistics(_ctx));
        }

        Assert.All(ReadBytes(first, 48), value => Assert.Equal(0xCC, value));

        _ctx[CpuRegister.Rdi] = contextId;
        _ctx[CpuRegister.Rsi] = BatchInfoAddress;
        _ctx[CpuRegister.Rdx] = 0;
        _ctx[CpuRegister.Rcx] = errorAddress;
        _ctx[CpuRegister.R8] = batchOut;
        Assert.Equal(0, AjmExports.AjmBatchStart(_ctx));

        for (var wait = 0; wait < 2; wait++)
        {
            _ctx[CpuRegister.Rdi] = contextId;
            _ctx[CpuRegister.Rsi] = ReadUInt32(batchOut);
            _ctx[CpuRegister.Rdx] = uint.MaxValue;
            _ctx[CpuRegister.Rcx] = errorAddress;
            Assert.Equal(0, AjmExports.AjmBatchWait(_ctx));
        }

        Assert.All(ReadBytes(first, 48), value => Assert.Equal(0, value));
        Assert.All(ReadBytes(second, 48), value => Assert.Equal(0, value));
    }

    [Fact]
    public void BatchJobSetGaplessDecode_UsesFifthArgumentForResult()
    {
        const ulong gaplessAddress = MemoryBase + 0x600;
        const ulong resultAddress = MemoryBase + 0x680;

        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 1));
        Assert.Equal(0, CreateInstance(contextId, 1, 0x401, InstanceAddress));
        var instanceId = ReadUInt32(InstanceAddress);

        InitializeBatch(BatchBufferAddress, 48, BatchInfoAddress);
        Span<byte> sentinel = stackalloc byte[8];
        sentinel.Fill(0xCC);
        Assert.True(_memory.TryWrite(resultAddress, sentinel));

        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = instanceId;
        _ctx[CpuRegister.Rdx] = gaplessAddress;
        _ctx[CpuRegister.Rcx] = 1; // iReset, not a result pointer.
        _ctx[CpuRegister.R8] = resultAddress;

        Assert.Equal(0, AjmExports.AjmBatchJobSetGaplessDecode(_ctx));
        Assert.Equal(48ul, ReadUInt64(BatchInfoAddress + 8));
        Assert.All(ReadBytes(resultAddress, 8), value => Assert.Equal(0, value));
    }

    /// <summary>
    /// sceAjmBatchJobDecodeSplit takes the descriptor arrays RunSplit does but reports through a
    /// SceAjmDecodeResult at its seventh argument instead of a flagged sideband.
    /// </summary>
    [Fact]
    public void BatchJobDecodeSplit_GathersDescriptorsAndWritesTheDecodeResult()
    {
        const ulong inputDescriptors = MemoryBase + 0x600;
        const ulong outputDescriptors = MemoryBase + 0x640;
        const ulong inputData = MemoryBase + 0x700;
        const ulong outputData = MemoryBase + 0x800;
        const ulong resultAddress = MemoryBase + 0x900;

        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 2));
        Assert.Equal(0, CreateInstance(contextId, 2, 0x2_0000_0002, InstanceAddress));
        var instanceId = ReadUInt32(InstanceAddress);

        InitializeBatch(BatchBufferAddress, 0x200, BatchInfoAddress);

        // Two input descriptors totalling 0x30 bytes, one output of 0x40.
        WriteUInt64(inputDescriptors, inputData);
        WriteUInt64(inputDescriptors + 8, 0x20);
        WriteUInt64(inputDescriptors + 16, inputData + 0x20);
        WriteUInt64(inputDescriptors + 24, 0x10);
        WriteUInt64(outputDescriptors, outputData);
        WriteUInt64(outputDescriptors + 8, 0x40);

        Span<byte> dirty = stackalloc byte[0x40];
        dirty.Fill(0xAB);
        Assert.True(_memory.TryWrite(outputData, dirty));
        Span<byte> sentinel = stackalloc byte[0x20];
        sentinel.Fill(0x5A);
        Assert.True(_memory.TryWrite(resultAddress, sentinel));

        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = instanceId;
        _ctx[CpuRegister.Rdx] = inputDescriptors;
        _ctx[CpuRegister.Rcx] = 2;
        _ctx[CpuRegister.R8] = outputDescriptors;
        _ctx[CpuRegister.R9] = 1;
        WriteStackArg(resultAddress);

        Assert.Equal(0, AjmExports.AjmBatchJobDecodeSplit(_ctx));

        // A non-ATRAC9 instance stays a silence stub: the output is cleared and the whole gathered input is
        // reported consumed.
        Assert.All(ReadBytes(outputData, 0x40), value => Assert.Equal(0, value));

        var result = ReadBytes(resultAddress, 0x20);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(result));                // result
        Assert.Equal(0x30, BinaryPrimitives.ReadInt32LittleEndian(result.AsSpan(8)));   // stream.input_consumed
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(result.AsSpan(12)));     // stream.output_written
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(24)));   // mframe.num_frames

        // SCE_AJM_JOB_DECODE_SPLIT_SIZE(3) = 32 + (16 * 3).
        Assert.Equal(80ul, ReadUInt64(BatchInfoAddress + 8));
    }

    [Fact]
    public void BatchJobDecodeSplit_RejectsAJobThatDoesNotFitTheBatch()
    {
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 2));
        Assert.Equal(0, CreateInstance(contextId, 2, 0x2_0000_0002, InstanceAddress));
        InitializeBatch(BatchBufferAddress, 0x20, BatchInfoAddress);

        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = ReadUInt32(InstanceAddress);
        _ctx[CpuRegister.Rdx] = MemoryBase + 0x600;
        _ctx[CpuRegister.Rcx] = 1;
        _ctx[CpuRegister.R8] = MemoryBase + 0x640;
        _ctx[CpuRegister.R9] = 1;
        WriteStackArg(MemoryBase + 0x900);

        Assert.Equal(unchecked((int)0x80930012), AjmExports.AjmBatchJobDecodeSplit(_ctx));
        Assert.Equal(0ul, ReadUInt64(BatchInfoAddress + 8));
    }

    [Fact]
    public void BatchJobSetResampleParametersEx_AppendsAControlJobAndAcknowledgesIt()
    {
        const ulong resultAddress = MemoryBase + 0x680;

        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 1));
        Assert.Equal(0, CreateInstance(contextId, 1, 0x401, InstanceAddress));
        var instanceId = ReadUInt32(InstanceAddress);
        InitializeBatch(BatchBufferAddress, 0x200, BatchInfoAddress);
        Span<byte> sentinel = stackalloc byte[8];
        sentinel.Fill(0xCC);
        Assert.True(_memory.TryWrite(resultAddress, sentinel));

        Assert.Equal(0, SetResampleParametersEx(instanceId, 0.5f, 0.001f, flags: 0, resultAddress));

        // SCE_AJM_JOB_SET_RESAMPLE_PARAMETERS_SIZE = 12 (the parameters) + 12 + 48 (a control job).
        Assert.Equal(72ul, ReadUInt64(BatchInfoAddress + 8));
        Assert.All(ReadBytes(resultAddress, 8), value => Assert.Equal(0, value));
    }

    [Fact]
    public void BatchJobSetResampleParametersEx_ReportsAnUnknownInstanceInTheResult()
    {
        const ulong resultAddress = MemoryBase + 0x680;
        InitializeBatch(BatchBufferAddress, 0x200, BatchInfoAddress);

        Assert.Equal(0, SetResampleParametersEx(0x4001, 1.0f, 0.0f, flags: 0, resultAddress));

        Assert.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(ReadBytes(resultAddress, 8)));
        Assert.Equal(72ul, ReadUInt64(BatchInfoAddress + 8));
    }

    // The Ex form sets the ratio sceAjmBatchJobGetResampleInfo reports, through the resampler of an Opus instance.
    [Fact]
    public void BatchJobSetResampleParametersEx_SetsTheRatioGetResampleInfoReports()
    {
        const ulong parametersResult = MemoryBase + 0x680;
        const ulong infoAddress = MemoryBase + 0x700;
        const uint ignoreRatio = 1u << 3;

        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 24));
        Assert.Equal(0, CreateInstance(contextId, 24, 0x1402, InstanceAddress));
        var instanceId = ReadUInt32(InstanceAddress);
        InitializeBatch(BatchBufferAddress, 0x400, BatchInfoAddress);
        Span<byte> sentinel = stackalloc byte[48];
        sentinel.Fill(0xCC);

        // Nothing set yet: the instance resamples at the identity ratio.
        Assert.True(_memory.TryWrite(infoAddress, sentinel));
        Assert.Equal(0, GetResampleInfo(instanceId, infoAddress));
        var info = ReadBytes(infoAddress, 48);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(info));
        Assert.Equal(1.0f, BinaryPrimitives.ReadSingleLittleEndian(info.AsSpan(8)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(info.AsSpan(12)));
        Assert.All(info.AsSpan(16).ToArray(), value => Assert.Equal(0, value));
        // SCE_AJM_JOB_GET_RESAMPLE_INFO_SIZE.
        Assert.Equal(64ul, ReadUInt64(BatchInfoAddress + 8));

        Assert.Equal(0, SetResampleParametersEx(instanceId, 0.5f, 0.0f, flags: 0, parametersResult));
        Assert.Equal(0, GetResampleInfo(instanceId, infoAddress));
        Assert.Equal(0.5f, BinaryPrimitives.ReadSingleLittleEndian(ReadBytes(infoAddress, 48).AsSpan(8)));

        // A request that only sets flags keeps the ratio.
        Assert.Equal(0, SetResampleParametersEx(instanceId, 3.0f, 0.0f, ignoreRatio, parametersResult));
        Assert.Equal(0, GetResampleInfo(instanceId, infoAddress));
        Assert.Equal(0.5f, BinaryPrimitives.ReadSingleLittleEndian(ReadBytes(infoAddress, 48).AsSpan(8)));
    }

    [Fact]
    public void SplitDecodeAndResampleJobs_RegisterForBothGenerations()
    {
        foreach (var generation in new[] { Generation.Gen4, Generation.Gen5 })
        {
            var manager = new ModuleManager();
            manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(generation));

            Assert.True(manager.TryGetExport("SJ3i0DXP8vg", out var decodeSplit));
            Assert.Equal("sceAjmBatchJobDecodeSplit", decodeSplit.Name);
            Assert.True(manager.TryGetExport("5ldnD16rYZw", out var setResample));
            Assert.Equal("sceAjmBatchJobSetResampleParametersEx", setResample.Name);
            Assert.True(manager.TryGetExport("JkdNCocpu1M", out var getResample));
            Assert.Equal("sceAjmBatchJobGetResampleInfo", getResample.Name);
        }
    }

    [Fact]
    public void OpusInitializeRejectsMissingParametersInsteadOfReportingSuccess()
    {
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 24));
        Assert.Equal(0, CreateInstance(contextId, 24, 0x1402, InstanceAddress));
        var id = ReadUInt32(InstanceAddress);
        InitializeBatch(BatchBufferAddress, 48, BatchInfoAddress);
        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = id;
        _ctx[CpuRegister.Rdx] = 0;
        _ctx[CpuRegister.Rcx] = 12;
        _ctx[CpuRegister.R8] = MemoryBase + 0x700;
        Assert.Equal(0, AjmExports.AjmBatchJobInitialize(_ctx));
        Assert.Equal(0x80000004u, ReadUInt32(MemoryBase + 0x700));
    }

    private uint RunBatchJobControl(uint id, ulong flags, byte[] sideband)
    {
        const ulong sidebandAddress = MemoryBase + 0x740;
        const ulong resultAddress = MemoryBase + 0x780;
        const ulong stack = MemoryBase + 0x7C0;
        Assert.True(_memory.TryWrite(sidebandAddress, sideband));
        Assert.True(_memory.TryWrite(resultAddress, Enumerable.Repeat((byte)0xCC, 16).ToArray()));
        WriteUInt64(stack + 8, 0x10);
        _ctx[CpuRegister.Rsp] = stack;
        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = id;
        _ctx[CpuRegister.Rdx] = flags;
        _ctx[CpuRegister.Rcx] = sidebandAddress;
        _ctx[CpuRegister.R8] = (ulong)sideband.Length;
        _ctx[CpuRegister.R9] = resultAddress;
        Assert.Equal(0, AjmExports.AjmBatchJobControl(_ctx));
        return ReadUInt32(resultAddress);
    }

    private uint CreateAtrac9InstanceForControl()
    {
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 1));
        Assert.Equal(0, CreateInstance(contextId, 1, 0x1402, InstanceAddress));
        InitializeBatch(BatchBufferAddress, 0x100, BatchInfoAddress);
        return ReadUInt32(InstanceAddress);
    }

    [Fact]
    public void BatchJobControl_ResetAndInitializeAcceptsBareConfig()
    {
        var id = CreateAtrac9InstanceForControl();
        var status = RunBatchJobControl(id, 0x6000, [0xFE, 0x70, 0x17, 0xE0]);
        Assert.Equal(0u, status);
    }

    [Fact]
    public void BatchJobControl_AcceptsConfigAfterChunkHeader()
    {
        var id = CreateAtrac9InstanceForControl();
        // Ghost of Yotei 2.002: eight-byte chunk header, then the config.
        var status = RunBatchJobControl(id, 0x6000, [0x80, 0xA9, 0x03, 0x00, 0x00, 0x01, 0x00, 0x00, 0xFE, 0x74, 0x0F, 0xF0, 0, 0, 0, 0]);
        Assert.Equal(0u, status);
    }

    [Fact]
    public void BatchJobControl_IgnoresSyncByteInChunkHeader()
    {
        var id = CreateAtrac9InstanceForControl();
        // The header's size word can start with 0xFE; the config still sits
        // at offset 8, and here it is invalid.
        var status = RunBatchJobControl(id, 0x6000, [0xFE, 0x58, 0x03, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0, 0, 0, 0]);
        Assert.Equal(unchecked((uint)Atrac9DecodeState.ResultInvalidParameter), status);
    }

    [Fact]
    public void BatchJobControl_RejectsSidebandWithoutSyncByte()
    {
        var id = CreateAtrac9InstanceForControl();
        var status = RunBatchJobControl(id, 0x6000, [0x30, 0x4E, 0x00, 0x40, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        Assert.Equal(unchecked((uint)Atrac9DecodeState.ResultInvalidParameter), status);
    }

    [Fact]
    public void BatchJobControl_UnknownInstanceIsInvalidParameter()
    {
        CreateAtrac9InstanceForControl();
        var status = RunBatchJobControl(0x7FFF, 0x6000, [0xFE, 0x70, 0x17, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        Assert.Equal(unchecked((uint)Atrac9DecodeState.ResultInvalidParameter), status);
    }

    [NativeOpusFact]
    public void OpusDecodeExportProducesGuestPcmAndWritesStreamResult()
    {
        const ulong parameters = MemoryBase + 0x700;
        const ulong result = MemoryBase + 0xA00;
        const ulong input = MemoryBase + 0xB00;
        const ulong output = MemoryBase + 0xC00;
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 24));
        Assert.Equal(0, CreateInstance(contextId, 24, 0x1402, InstanceAddress));
        var id = ReadUInt32(InstanceAddress);
        InitializeBatch(BatchBufferAddress, 0x200, BatchInfoAddress);
        Assert.True(_memory.TryWrite(parameters, AjmOpusDecoderTests.Parameters()));
        var packet = AjmOpusDecoderTests.TonePacket();
        Assert.True(_memory.TryWrite(input, packet));
        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = id;
        _ctx[CpuRegister.Rdx] = parameters;
        _ctx[CpuRegister.Rcx] = 12;
        _ctx[CpuRegister.R8] = result;
        Assert.Equal(0, AjmExports.AjmBatchJobInitialize(_ctx));
        Assert.Equal(0u, ReadUInt32(result));

        _ctx[CpuRegister.Rdx] = input;
        _ctx[CpuRegister.Rcx] = (ulong)packet.Length;
        _ctx[CpuRegister.R8] = output;
        _ctx[CpuRegister.R9] = 0x400;
        const ulong stack = MemoryBase + 0x980;
        _ctx[CpuRegister.Rsp] = stack;
        WriteUInt64(stack + 8, result);
        Assert.Equal(0, AjmExports.AjmBatchJobDecodeSingle(_ctx));
        Assert.Equal(0u, ReadUInt32(result));
        Assert.Equal((uint)packet.Length, ReadUInt32(result + 8));
        Assert.Equal(0x400u, ReadUInt32(result + 12));
        Assert.Contains(ReadBytes(output, 0x400), value => value != 0);
    }

    /// <summary>
    /// A decode job reads its input when it is added: FMOD refills the same buffer for its next job before it waits on
    /// the batch that holds this one.
    /// </summary>
    [NativeOpusFact]
    public void AnAsyncDecodeJobReadsItsInputWhenTheBatchStarts()
    {
        const ulong parameters = MemoryBase + 0x700;
        const ulong result = MemoryBase + 0xA00;
        const ulong input = MemoryBase + 0xB00;
        const ulong output = MemoryBase + 0xC00;
        const ulong errorAddress = MemoryBase + 0x940;
        const ulong batchOut = MemoryBase + 0x960;
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 24));
        Assert.Equal(0, CreateInstance(contextId, 24, 0x1402, InstanceAddress));
        var id = ReadUInt32(InstanceAddress);
        Assert.True(_memory.TryWrite(parameters, AjmOpusDecoderTests.Parameters()));
        InitializeBatch(BatchBufferAddress, 0x200, BatchInfoAddress);
        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = id;
        _ctx[CpuRegister.Rdx] = parameters;
        _ctx[CpuRegister.Rcx] = 12;
        _ctx[CpuRegister.R8] = result;
        Assert.Equal(0, AjmExports.AjmBatchJobInitialize(_ctx));

        AjmExports.AsyncBatches = true;
        InitializeBatch(BatchBufferAddress, 0x200, BatchInfoAddress);
        var packet = AjmOpusDecoderTests.TonePacket();
        Assert.True(_memory.TryWrite(input, new byte[packet.Length]));
        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = id;
        _ctx[CpuRegister.Rdx] = input;
        _ctx[CpuRegister.Rcx] = (ulong)packet.Length;
        _ctx[CpuRegister.R8] = output;
        _ctx[CpuRegister.R9] = 0x400;
        const ulong stack = MemoryBase + 0x980;
        _ctx[CpuRegister.Rsp] = stack;
        WriteUInt64(stack + 8, result);
        Assert.Equal(0, AjmExports.AjmBatchJobDecodeSingle(_ctx));

        // Adding a job only records it in the batch: the input may be filled in before the batch starts.
        Assert.True(_memory.TryWrite(input, packet));

        _ctx[CpuRegister.Rdi] = contextId;
        _ctx[CpuRegister.Rsi] = BatchInfoAddress;
        _ctx[CpuRegister.Rdx] = 0;
        _ctx[CpuRegister.Rcx] = errorAddress;
        _ctx[CpuRegister.R8] = batchOut;
        Assert.Equal(0, AjmExports.AjmBatchStart(_ctx));

        // Once the batch is started, the title moves on to its next job in the same buffer before it waits.
        Assert.True(_memory.TryWrite(input, new byte[packet.Length]));
        _ctx[CpuRegister.Rdi] = contextId;
        _ctx[CpuRegister.Rsi] = ReadUInt32(batchOut);
        _ctx[CpuRegister.Rdx] = uint.MaxValue;
        _ctx[CpuRegister.Rcx] = errorAddress;
        Assert.Equal(0, AjmExports.AjmBatchWait(_ctx));

        Assert.Equal(0u, ReadUInt32(result));
        Assert.Equal((uint)packet.Length, ReadUInt32(result + 8));
        Assert.Equal(0x400u, ReadUInt32(result + 12));
        Assert.Contains(ReadBytes(output, 0x400), value => value != 0);
    }

    [Fact]
    public void GetResampleInfoReportsTheRequestedRatioAndOnlyWritesItsResult()
    {
        const ulong resultAddress = MemoryBase + 0x800;
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 24));
        Assert.Equal(0, CreateInstance(contextId, 24, 0x1402, InstanceAddress));
        var id = ReadUInt32(InstanceAddress);
        InitializeBatch(BatchBufferAddress, 0x100, BatchInfoAddress);
        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = id;
        _ctx[CpuRegister.Rdx] = 1;
        _ctx[CpuRegister.Rcx] = 0;
        _ctx.SetXmmRegister(0, BitConverter.SingleToUInt32Bits(0.5f), 0);
        Assert.Equal(0, AjmExports.AjmBatchJobSetResampleParameters(_ctx));
        Assert.True(_memory.TryWrite(resultAddress, Enumerable.Repeat((byte)0xCC, 49).ToArray()));
        _ctx[CpuRegister.Rdx] = resultAddress;
        Assert.Equal(0, AjmExports.AjmBatchJobGetResampleInfo(_ctx));
        Assert.Equal(136ul, ReadUInt64(BatchInfoAddress + 8));
        var result = ReadBytes(resultAddress, 49);
        Assert.Equal(0.5f, BinaryPrimitives.ReadSingleLittleEndian(result.AsSpan(8)));
        Assert.All(result[..8], value => Assert.Equal(0, value));
        Assert.All(result[12..48], value => Assert.Equal(0, value));
        Assert.Equal(0xCC, result[48]);
    }

    [Fact]
    public void BatchJobSetResampleParameters_UsesMixedFloatAndIntegerAbi()
    {
        const ulong resultAddress = MemoryBase + 0x700;
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 1));
        Assert.Equal(0, CreateInstance(contextId, 1, 0x401, InstanceAddress));
        InitializeBatch(BatchBufferAddress, 72, BatchInfoAddress);
        Assert.True(_memory.TryWrite(resultAddress, Enumerable.Repeat((byte)0xCC, 16).ToArray()));

        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = ReadUInt32(InstanceAddress);
        _ctx[CpuRegister.Rdx] = 1; // RESET, not the float ratio.
        _ctx[CpuRegister.Rcx] = resultAddress;
        _ctx[CpuRegister.R8] = MemoryBase + 0x1000; // Not the result pointer.
        _ctx.SetXmmRegister(0, BitConverter.SingleToUInt32Bits(1f), 0);

        Assert.Equal(0, AjmExports.AjmBatchJobSetResampleParameters(_ctx));
        Assert.Equal(0ul, _ctx[CpuRegister.Rax]);
        Assert.Equal(72ul, ReadUInt64(BatchInfoAddress + 8));
        Assert.Equal(BatchBufferAddress, ReadUInt64(BatchInfoAddress + 24));
        Assert.All(ReadBytes(resultAddress, 8), value => Assert.Equal(0, value));
        Assert.All(ReadBytes(resultAddress + 8, 8), value => Assert.Equal(0xCC, value));
    }

    [Theory]
    [InlineData(0f, 0u, true)]
    [InlineData(4f, 0u, true)]
    [InlineData(-1f, 0u, false)]
    [InlineData(4.1f, 0u, false)]
    [InlineData(float.NaN, 0u, false)]
    [InlineData(float.PositiveInfinity, 0u, false)]
    [InlineData(float.NaN, 8u, true)]
    public void BatchJobSetResampleParameters_ValidatesRatioUnlessIgnored(float ratio, uint flags, bool valid)
    {
        const ulong resultAddress = MemoryBase + 0x700;
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 1));
        Assert.Equal(0, CreateInstance(contextId, 1, 0x401, InstanceAddress));
        InitializeBatch(BatchBufferAddress, 72, BatchInfoAddress);
        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = ReadUInt32(InstanceAddress);
        _ctx[CpuRegister.Rdx] = flags;
        _ctx[CpuRegister.Rcx] = resultAddress;
        _ctx.SetXmmRegister(0, BitConverter.SingleToUInt32Bits(ratio), 0);

        Assert.Equal(0, AjmExports.AjmBatchJobSetResampleParameters(_ctx));
        Assert.Equal(valid ? 0u : unchecked((uint)Atrac9DecodeState.ResultInvalidParameter), ReadUInt32(resultAddress));
        Assert.Equal(0u, ReadUInt32(resultAddress + 4));
    }

    [Fact]
    public void BatchJobSetResampleParameters_ReportsInvalidInstanceInSideband()
    {
        const ulong resultAddress = MemoryBase + 0x700;
        InitializeBatch(BatchBufferAddress, 72, BatchInfoAddress);
        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = 0x60001;
        _ctx[CpuRegister.Rcx] = resultAddress;
        _ctx.SetXmmRegister(0, BitConverter.SingleToUInt32Bits(1f), 0);

        Assert.Equal(0, AjmExports.AjmBatchJobSetResampleParameters(_ctx));
        Assert.Equal(unchecked((uint)Atrac9DecodeState.ResultInvalidParameter), ReadUInt32(resultAddress));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BatchJobSetResampleParameters_RejectsMissingOrFullBatchWithoutWritingResult(bool missing)
    {
        const ulong resultAddress = MemoryBase + 0x700;
        InitializeBatch(BatchBufferAddress, 71, BatchInfoAddress);
        WriteUInt64(resultAddress, 0xCCCCCCCCCCCCCCCC);
        _ctx[CpuRegister.Rdi] = missing ? 0 : BatchInfoAddress;
        _ctx[CpuRegister.Rcx] = resultAddress;

        Assert.Equal(missing ? InvalidParameter : unchecked((int)0x80930012),
            AjmExports.AjmBatchJobSetResampleParameters(_ctx));
        Assert.Equal(0ul, ReadUInt64(BatchInfoAddress + 8));
        Assert.Equal(0xCCCCCCCCCCCCCCCCul, ReadUInt64(resultAddress));
    }

    [Fact]
    public void BatchJobRunSplit_OmitsSidebandBlocksTheJobFlagsDidNotRequest()
    {
        const ulong inputDescriptors = MemoryBase + 0x600;
        const ulong outputDescriptors = MemoryBase + 0x640;
        const ulong inputData = MemoryBase + 0x700;
        const ulong outputData = MemoryBase + 0x800;
        const ulong sideband = MemoryBase + 0x900;

        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 2));
        Assert.Equal(0, CreateInstance(contextId, 2, 0x2_0000_0002, InstanceAddress));
        var instanceId = ReadUInt32(InstanceAddress);

        InitializeBatch(BatchBufferAddress, 0x200, BatchInfoAddress);
        WriteUInt64(inputDescriptors, inputData);
        WriteUInt64(inputDescriptors + 8, 0x20);
        WriteUInt64(outputDescriptors, outputData);
        WriteUInt64(outputDescriptors + 8, 0x40);

        Span<byte> sentinel = stackalloc byte[0x20];
        sentinel.Fill(0x5A);
        Assert.True(_memory.TryWrite(sideband, sentinel));

        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = instanceId;
        _ctx[CpuRegister.Rdx] = 0; // No stream sideband, no multiple-frames.
        _ctx[CpuRegister.Rcx] = inputDescriptors;
        _ctx[CpuRegister.R8] = 1;
        _ctx[CpuRegister.R9] = outputDescriptors;
        WriteStackArgs(outputCount: 1, sidebandAddress: sideband, sidebandSize: 0x20);

        Assert.Equal(0, AjmExports.AjmBatchJobRunSplit(_ctx));

        // Only the 8-byte result block is written; the rest keeps its sentinel.
        var written = ReadBytes(sideband, 0x20);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(written));
        Assert.All(written.AsSpan(8).ToArray(), value => Assert.Equal(0x5A, value));
    }

    [Theory]
    [InlineData(23u)]
    [InlineData(24u)]
    public void Gen5CodecTypesCanRegisterAndCreateInstances(uint codecType)
    {
        var contextId = Initialize();

        Assert.Equal(0, RegisterCodec(contextId, codecType));
        Assert.Equal(
            0,
            CreateInstance(contextId, codecType, 0x401, InstanceAddress));
    }

    [Fact]
    public void InstanceDestroy_RejectsUnknownContextAndSlot()
    {
        var contextId = Initialize();

        Assert.Equal(InvalidContext, DestroyInstance(contextId + 1, 1));
        Assert.Equal(InvalidInstance, DestroyInstance(contextId, 0));
        Assert.Equal(InvalidInstance, DestroyInstance(contextId, 1));
    }

    [Fact]
    public void InstanceDestroy_ResolvesInstanceByMaskedSlot()
    {
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 1));
        Assert.Equal(0, CreateInstance(contextId, 1, 0x401, InstanceAddress));

        Assert.Equal(0, DestroyInstance(contextId, 0x8001));
        Assert.Equal(InvalidInstance, DestroyInstance(contextId, 0x4001));
    }

    [Fact]
    public void ConcurrentInstanceCreates_ProduceUniqueLiveIds()
    {
        const int count = 32;
        var contextId = Initialize();
        Assert.Equal(0, RegisterCodec(contextId, 1));

        var results = Enumerable.Range(0, count)
            .AsParallel()
            .Select(index =>
            {
                var outputAddress = MemoryBase + 0x300 + unchecked((ulong)(index * sizeof(uint)));
                var context = new CpuContext(_memory, Generation.Gen5)
                {
                    [CpuRegister.Rdi] = contextId,
                    [CpuRegister.Rsi] = 1,
                    [CpuRegister.Rdx] = 0x401,
                    [CpuRegister.Rcx] = outputAddress,
                };
                var result = AjmExports.AjmInstanceCreate(context);
                return (result, instanceId: ReadUInt32(outputAddress));
            })
            .ToArray();

        Assert.All(results, result => Assert.Equal(0, result.result));
        Assert.Equal(count, results.Select(result => result.instanceId).Distinct().Count());
        Assert.All(results, result => Assert.Equal(0, DestroyInstance(contextId, result.instanceId)));
    }

    [Fact]
    public void InstanceLifecycleExports_RegisterForBothGenerations()
    {
        foreach (var generation in new[] { Generation.Gen4, Generation.Gen5 })
        {
            var manager = new ModuleManager();
            manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(generation));

            Assert.True(manager.TryGetExport("AxoDrINp4J8", out var create));
            Assert.Equal("sceAjmInstanceCreate", create.Name);
            Assert.True(manager.TryGetExport("RbLbuKv8zho", out var destroy));
            Assert.Equal("sceAjmInstanceDestroy", destroy.Name);
            Assert.True(manager.TryGetExport("bkRHEYG6lEM", out var memoryRegister));
            Assert.Equal("sceAjmMemoryRegister", memoryRegister.Name);
            Assert.True(manager.TryGetExport("pIpGiaYkHkM", out var memoryUnregister));
            Assert.Equal("sceAjmMemoryUnregister", memoryUnregister.Name);
            Assert.True(manager.TryGetExport("3cAg7xN995U", out var statistics));
            Assert.Equal("sceAjmBatchJobGetStatistics", statistics.Name);
            Assert.True(manager.TryGetExport("81HsnXFbWS4", out var resample));
            Assert.Equal("sceAjmBatchJobSetResampleParameters", resample.Name);
            Assert.True(manager.TryGetExport("JkdNCocpu1M", out var resampleInfo));
            Assert.Equal("sceAjmBatchJobGetResampleInfo", resampleInfo.Name);
        }
    }

    public void Dispose()
    {
        AjmExports.ResetForTests();
    }

    private uint Initialize()
    {
        _ctx[CpuRegister.Rdi] = 0;
        _ctx[CpuRegister.Rsi] = ContextAddress;
        Assert.Equal(0, AjmExports.AjmInitialize(_ctx));
        return ReadUInt32(ContextAddress);
    }

    private int RegisterCodec(uint contextId, uint codecType)
    {
        _ctx[CpuRegister.Rdi] = contextId;
        _ctx[CpuRegister.Rsi] = codecType;
        _ctx[CpuRegister.Rdx] = 0;
        return AjmExports.AjmModuleRegister(_ctx);
    }

    private int UnregisterCodec(uint contextId, uint codecType)
    {
        _ctx[CpuRegister.Rdi] = contextId;
        _ctx[CpuRegister.Rsi] = codecType;
        return AjmExports.AjmModuleUnregister(_ctx);
    }

    private int RegisterMemory(uint contextId, ulong address, ulong pages)
    {
        _ctx[CpuRegister.Rdi] = contextId;
        _ctx[CpuRegister.Rsi] = address;
        _ctx[CpuRegister.Rdx] = pages;
        return AjmExports.AjmMemoryRegister(_ctx);
    }

    private int UnregisterMemory(uint contextId, ulong address)
    {
        _ctx[CpuRegister.Rdi] = contextId;
        _ctx[CpuRegister.Rsi] = address;
        return AjmExports.AjmMemoryUnregister(_ctx);
    }

    private int CreateInstance(uint contextId, uint codecType, ulong flags, ulong outputAddress)
    {
        _ctx[CpuRegister.Rdi] = contextId;
        _ctx[CpuRegister.Rsi] = codecType;
        _ctx[CpuRegister.Rdx] = flags;
        _ctx[CpuRegister.Rcx] = outputAddress;
        return AjmExports.AjmInstanceCreate(_ctx);
    }

    private int DestroyInstance(uint contextId, uint instanceId)
    {
        _ctx[CpuRegister.Rdi] = contextId;
        _ctx[CpuRegister.Rsi] = instanceId;
        return AjmExports.AjmInstanceDestroy(_ctx);
    }

    private uint ReadUInt32(ulong address)
    {
        Span<byte> value = stackalloc byte[sizeof(uint)];
        Assert.True(_memory.TryRead(address, value));
        return BinaryPrimitives.ReadUInt32LittleEndian(value);
    }

    private void InitializeBatch(ulong bufferAddress, ulong bufferSize, ulong infoAddress)
    {
        _ctx[CpuRegister.Rdi] = bufferAddress;
        _ctx[CpuRegister.Rsi] = bufferSize;
        _ctx[CpuRegister.Rdx] = infoAddress;
        Assert.Equal(0, AjmExports.AjmBatchInitialize(_ctx));
    }

    private int SetResampleParametersEx(uint instanceId, float ratioStart, float ratioChangePerSample, uint flags, ulong resultAddress)
    {
        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = instanceId;
        _ctx[CpuRegister.Rdx] = flags;
        _ctx[CpuRegister.Rcx] = resultAddress;
        _ctx.SetXmmRegister(0, BitConverter.SingleToUInt32Bits(ratioStart), 0);
        _ctx.SetXmmRegister(1, BitConverter.SingleToUInt32Bits(ratioChangePerSample), 0);
        return AjmExports.AjmBatchJobSetResampleParametersEx(_ctx);
    }

    private int GetResampleInfo(uint instanceId, ulong resultAddress)
    {
        _ctx[CpuRegister.Rdi] = BatchInfoAddress;
        _ctx[CpuRegister.Rsi] = instanceId;
        _ctx[CpuRegister.Rdx] = resultAddress;
        return AjmExports.AjmBatchJobGetResampleInfo(_ctx);
    }

    /// <summary>The seventh SysV argument, just past the return address slot at [rsp].</summary>
    private void WriteStackArg(ulong value)
    {
        const ulong stackAddress = MemoryBase + 0xA00;
        _ctx[CpuRegister.Rsp] = stackAddress;
        WriteUInt64(stackAddress + 8, value);
    }

    /// <summary>
    /// Places the seventh, eighth and ninth SysV arguments where the export reads
    /// them: just past the return address slot at [rsp].
    /// </summary>
    private void WriteStackArgs(ulong outputCount, ulong sidebandAddress, ulong sidebandSize)
    {
        const ulong stackAddress = MemoryBase + 0xA00;
        _ctx[CpuRegister.Rsp] = stackAddress;
        WriteUInt64(stackAddress + 8, outputCount);
        WriteUInt64(stackAddress + 16, sidebandAddress);
        WriteUInt64(stackAddress + 24, sidebandSize);
    }

    private void WriteUInt64(ulong address, ulong value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        Assert.True(_memory.TryWrite(address, bytes));
    }

    private ulong ReadUInt64(ulong address)
    {
        Span<byte> value = stackalloc byte[sizeof(ulong)];
        Assert.True(_memory.TryRead(address, value));
        return BinaryPrimitives.ReadUInt64LittleEndian(value);
    }

    private byte[] ReadBytes(ulong address, int length)
    {
        var value = new byte[length];
        Assert.True(_memory.TryRead(address, value));
        return value;
    }

    private void WriteUInt32(ulong address, uint value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        Assert.True(_memory.TryWrite(address, bytes));
    }
}
