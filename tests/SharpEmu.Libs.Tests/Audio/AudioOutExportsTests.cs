// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Diagnostics;
using SharpEmu.HLE;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Audio;
using Xunit;

namespace SharpEmu.Libs.Tests.Audio;

[CollectionDefinition("AudioOutState", DisableParallelization = true)]
public sealed class AudioOutStateCollection
{
    public const string Name = "AudioOutState";
}

[Collection(AudioOutStateCollection.Name)]
public sealed class AudioOutExportsTests : IDisposable
{
    private const ulong MemoryBase = 0x1_0000_0000;
    private const int MemorySize = 0x4000;
    private const ulong ParameterAddress = MemoryBase + 0x100;
    private const ulong FirstSourceAddress = MemoryBase + 0x1000;
    private const ulong SecondSourceAddress = MemoryBase + 0x2000;

    private readonly FakeCpuMemory _memory = new(MemoryBase, MemorySize);
    private readonly CpuContext _ctx;
    private readonly List<RecordingAudioStream> _streams = [];

    public AudioOutExportsTests()
    {
        AudioOutExports.ResetForTests();
        AudioOutExports.SetStreamFactoryForTests(_ =>
        {
            var stream = new RecordingAudioStream();
            _streams.Add(stream);
            return stream;
        });
        _ctx = new CpuContext(_memory, Generation.Gen5);
    }

    [Fact]
    public void Outputs_StagesAndSubmitsSingleStereoPort()
    {
        var handle = OpenPort(bufferLength: 2);
        Span<byte> source = stackalloc byte[8];
        BinaryPrimitives.WriteInt16LittleEndian(source, -32768);
        BinaryPrimitives.WriteInt16LittleEndian(source[2..], 32767);
        BinaryPrimitives.WriteInt16LittleEndian(source[4..], -1234);
        BinaryPrimitives.WriteInt16LittleEndian(source[6..], 5678);
        Assert.True(_memory.TryWrite(FirstSourceAddress, source));
        WriteDescriptor(0, handle, FirstSourceAddress);

        var result = Submit(outputCount: 1);

        Assert.Equal(2, result);
        Assert.Equal(2UL, _ctx[CpuRegister.Rax]);
        Assert.Equal(source.ToArray(), Assert.Single(_streams[0].Submissions));
    }

    [Fact]
    public void Output_PacesAfterShutdownWithoutUsingDisposedStream()
    {
        var handle = OpenPort(bufferLength: 4800);
        var stream = Assert.Single(_streams);
        AudioOutExports.ShutdownAllPorts();

        Assert.Equal(0, SubmitSingle(handle, sourceAddress: 0));
        var timer = Stopwatch.StartNew();
        var result = SubmitSingle(handle, sourceAddress: 0);

        Assert.Equal(0, result);
        Assert.True(timer.Elapsed >= TimeSpan.FromMilliseconds(50));
        Assert.True(stream.IsDisposed);
        Assert.Empty(stream.Submissions);
    }

    [Fact]
    public void Outputs_SubmitsEveryPortInTheBatch()
    {
        var firstHandle = OpenPort(bufferLength: 2);
        var secondHandle = OpenPort(bufferLength: 2);
        byte[] firstSource = [1, 0, 2, 0, 3, 0, 4, 0];
        byte[] secondSource = [5, 0, 6, 0, 7, 0, 8, 0];
        Assert.True(_memory.TryWrite(FirstSourceAddress, firstSource));
        Assert.True(_memory.TryWrite(SecondSourceAddress, secondSource));

        // Reverse handle order to exercise canonical lock ordering without
        // changing which guest buffer belongs to each port.
        WriteDescriptor(0, secondHandle, FirstSourceAddress);
        WriteDescriptor(1, firstHandle, SecondSourceAddress);

        var result = Submit(outputCount: 2);

        Assert.Equal(2, result);
        Assert.Equal(secondSource, Assert.Single(_streams[0].Submissions));
        Assert.Equal(firstSource, Assert.Single(_streams[1].Submissions));
    }

    [Fact]
    public void Outputs_AcceptsNullBufferAsSynchronizationOnly()
    {
        var handle = OpenPort(bufferLength: 2);
        WriteDescriptor(0, handle, sourceAddress: 0);

        var result = Submit(outputCount: 1);

        Assert.Equal(2, result);
        Assert.Empty(_streams[0].Submissions);
    }

    [Fact]
    public void Outputs_FaultInLaterBufferDoesNotPartiallySubmit()
    {
        var firstHandle = OpenPort(bufferLength: 2);
        var secondHandle = OpenPort(bufferLength: 2);
        Assert.True(_memory.TryWrite(FirstSourceAddress, new byte[8]));
        WriteDescriptor(0, firstHandle, FirstSourceAddress);
        WriteDescriptor(1, secondHandle, MemoryBase + MemorySize);

        var result = Submit(outputCount: 2);

        Assert.Equal(AudioOutExports.AudioOutErrorInvalidPointer, result);
        Assert.All(_streams, stream => Assert.Empty(stream.Submissions));
    }

    [Fact]
    public void Outputs_RejectsDuplicateHandlesBeforeSubmission()
    {
        var handle = OpenPort(bufferLength: 2);
        Assert.True(_memory.TryWrite(FirstSourceAddress, new byte[8]));
        Assert.True(_memory.TryWrite(SecondSourceAddress, new byte[8]));
        WriteDescriptor(0, handle, FirstSourceAddress);
        WriteDescriptor(1, handle, SecondSourceAddress);

        var result = Submit(outputCount: 2);

        Assert.Equal(AudioOutExports.AudioOutErrorInvalidPort, result);
        Assert.Empty(_streams[0].Submissions);
    }

    [Fact]
    public void Outputs_RejectsPortsWithDifferentBufferLengths()
    {
        var firstHandle = OpenPort(bufferLength: 2);
        var secondHandle = OpenPort(bufferLength: 4);
        WriteDescriptor(0, firstHandle, FirstSourceAddress);
        WriteDescriptor(1, secondHandle, SecondSourceAddress);

        var result = Submit(outputCount: 2);

        Assert.Equal(AudioOutExports.AudioOutErrorInvalidSize, result);
        Assert.All(_streams, stream => Assert.Empty(stream.Submissions));
    }

    [Fact]
    public void Outputs_RejectsUnknownHandle()
    {
        WriteDescriptor(0, 99, FirstSourceAddress);

        Assert.Equal(
            AudioOutExports.AudioOutErrorInvalidPort,
            Submit(outputCount: 1));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(26u)]
    public void Outputs_RejectsInvalidOutputCount(uint outputCount)
    {
        Assert.Equal(
            AudioOutExports.AudioOutErrorPortFull,
            Submit(outputCount));
    }

    [Fact]
    public void Outputs_RejectsNullOrUnreadableParameterArray()
    {
        Assert.Equal(
            AudioOutExports.AudioOutErrorInvalidPointer,
            Submit(outputCount: 1, parameterAddress: 0));
        Assert.Equal(
            AudioOutExports.AudioOutErrorInvalidPointer,
            Submit(outputCount: 1, parameterAddress: MemoryBase + MemorySize));
    }

    [Fact]
    public void OutputsExportRegistersForBothGenerations()
    {
        foreach (var generation in new[] { Generation.Gen4, Generation.Gen5 })
        {
            var manager = new ModuleManager();
            manager.RegisterExports(
                SharpEmu.Generated.SysAbiExportRegistry.CreateExports(generation));

            Assert.True(manager.TryGetExport("w3PdaSTSwGE", out var export));
            Assert.Equal("sceAudioOutOutputs", export.Name);
            Assert.Equal("libSceAudioOut", export.LibraryName);
            Assert.True(manager.TryGetExport("QOQtbeDqsT4", out var singleExport));
            Assert.Equal("sceAudioOutOutput", singleExport.Name);
            Assert.Equal("libSceAudioOut", singleExport.LibraryName);
        }
    }

    [Theory]
    [InlineData(Generation.Gen4)]
    [InlineData(Generation.Gen5)]
    public void OutputExportSubmitsThroughTheSharedHostAudioPath(Generation generation)
    {
        var handle = OpenPort(bufferLength: 2);
        byte[] samples = [1, 0, 2, 0, 3, 0, 4, 0];
        Assert.True(_memory.TryWrite(FirstSourceAddress, samples));
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(generation));
        var context = new CpuContext(_memory, generation);
        context[CpuRegister.Rdi] = (ulong)handle;
        context[CpuRegister.Rsi] = FirstSourceAddress;

        Assert.True(manager.TryDispatch("QOQtbeDqsT4", context, out var result));
        Assert.Equal(OrbisGen2Result.ORBIS_GEN2_OK, result);
        Assert.Equal(samples, Assert.Single(Assert.Single(_streams).Submissions));
    }

    [Theory]
    [InlineData(4, 0)]
    [InlineData(10, 2)]
    public void ControllerPortsPlayOnTheirControllerPairAndNotOnTheSpeakers(int portType, int pair)
    {
        var controller = new RecordingAudioStream();
        AudioOutExports.SetControllerFactoryForTests(_ => controller);
        var handle = OpenPort(bufferLength: 2, portType);
        Span<byte> source = stackalloc byte[8];
        BinaryPrimitives.WriteInt16LittleEndian(source, 16384);
        BinaryPrimitives.WriteInt16LittleEndian(source[2..], -16384);
        BinaryPrimitives.WriteInt16LittleEndian(source[4..], 8192);
        BinaryPrimitives.WriteInt16LittleEndian(source[6..], -8192);
        Assert.True(_memory.TryWrite(FirstSourceAddress, source));

        Assert.Equal(0, SubmitSingle(handle, FirstSourceAddress));

        Assert.Empty(_streams);
        var expected = new float[8];
        expected[pair] = 0.5f;
        expected[pair + 1] = -0.5f;
        expected[4 + pair] = 0.25f;
        expected[4 + pair + 1] = -0.25f;
        var submitted = Assert.Single(controller.Submissions);
        Assert.Equal(expected, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(submitted.AsSpan()).ToArray());
    }

    [Fact]
    public void AControllerPortDoesNotPaceABatchThatASpeakerStreamAccepted()
    {
        AudioOutExports.SetControllerFactoryForTests(_ => new RecordingAudioStream());
        var speaker = OpenPort(bufferLength: 2400);
        var pad = OpenPort(bufferLength: 2400, portType: 4);
        WriteDescriptor(0, speaker, FirstSourceAddress);
        WriteDescriptor(1, pad, FirstSourceAddress);

        var timer = Stopwatch.StartNew();
        for (var i = 0; i < 9; i++)
            Assert.Equal(2400, Submit(outputCount: 2));

        Assert.True(timer.Elapsed < TimeSpan.FromMilliseconds(200));
        Assert.Equal(9, Assert.Single(_streams).Submissions.Count);
    }

    [Fact]
    public void TheHeadsetMixLevelLeavesTheControllerSpeakerAtFullLevel()
    {
        var controller = new RecordingAudioStream();
        AudioOutExports.SetControllerFactoryForTests(_ => controller);
        var handle = OpenPort(1, 4);
        _ctx[CpuRegister.Rdi] = (ulong)handle;
        _ctx[CpuRegister.Rsi] = 16384;
        Assert.Equal(0, AudioOutExports.AudioOutSetMixLevelPadSpk(_ctx));
        Assert.True(_memory.TryWrite(FirstSourceAddress, new byte[] { 0, 64, 0, 192 }));
        Assert.Equal(0, SubmitSingle(handle, FirstSourceAddress));
        var submitted = Assert.Single(controller.Submissions);
        Assert.Equal(new float[] { 0.5f, -0.5f, 0, 0 },
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(submitted.AsSpan()).ToArray());
    }

    [Theory]
    [InlineData(0, 1, -1)]
    [InlineData(4, 4, 127)]
    public void PortStateNamesTheOutputAndVolumeOfThePort(int portType, int output, int volume)
    {
        AudioOutExports.SetControllerFactoryForTests(_ => new RecordingAudioStream());
        _ctx[CpuRegister.Rdi] = (ulong)OpenPort(bufferLength: 2, portType);
        _ctx[CpuRegister.Rsi] = FirstSourceAddress;
        Assert.Equal(0, AudioOutExports.AudioOutGetPortState(_ctx));

        var state = new byte[6];
        Assert.True(_memory.TryRead(FirstSourceAddress, state));
        Assert.Equal(output, BinaryPrimitives.ReadUInt16LittleEndian(state));
        Assert.Equal(volume, BinaryPrimitives.ReadInt16LittleEndian(state.AsSpan(4)));
    }

    [Fact]
    public void ControllerPortsWithoutAControllerStaySilent()
    {
        AudioOutExports.SetControllerFactoryForTests(_ => null);
        var handle = OpenPort(bufferLength: 2, portType: 10);
        Assert.True(handle > 0);
        Assert.True(_memory.TryWrite(FirstSourceAddress, new byte[] { 1, 0, 2, 0, 3, 0, 4, 0 }));

        Assert.Equal(0, SubmitSingle(handle, FirstSourceAddress));

        Assert.Empty(_streams);
    }

    public void Dispose() => AudioOutExports.ResetForTests();

    private int OpenPort(uint bufferLength, int portType = 0)
    {
        _ctx[CpuRegister.Rdi] = 1;
        _ctx[CpuRegister.Rsi] = (ulong)portType;
        _ctx[CpuRegister.Rdx] = 0;
        _ctx[CpuRegister.Rcx] = bufferLength;
        _ctx[CpuRegister.R8] = 48000;
        _ctx[CpuRegister.R9] = 1;
        return AudioOutExports.AudioOutOpen(_ctx);
    }

    private int Submit(uint outputCount, ulong parameterAddress = ParameterAddress)
    {
        _ctx[CpuRegister.Rdi] = parameterAddress;
        _ctx[CpuRegister.Rsi] = outputCount;
        return AudioOutExports.AudioOutOutputs(_ctx);
    }

    private int SubmitSingle(int handle, ulong sourceAddress)
    {
        _ctx[CpuRegister.Rdi] = unchecked((ulong)handle);
        _ctx[CpuRegister.Rsi] = sourceAddress;
        return AudioOutExports.AudioOutOutput(_ctx);
    }

    private void WriteDescriptor(int index, int handle, ulong sourceAddress)
    {
        Span<byte> descriptor = stackalloc byte[16];
        descriptor.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(descriptor, handle);
        BinaryPrimitives.WriteUInt64LittleEndian(descriptor[8..], sourceAddress);
        Assert.True(_memory.TryWrite(
            ParameterAddress + unchecked((ulong)(index * descriptor.Length)),
            descriptor));
    }

    private sealed class RecordingAudioStream : IHostAudioStream
    {
        public List<byte[]> Submissions { get; } = [];
        public bool IsDisposed { get; private set; }

        public bool Submit(ReadOnlySpan<byte> stereoPcm16)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            Submissions.Add(stereoPcm16.ToArray());
            return true;
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }
}
