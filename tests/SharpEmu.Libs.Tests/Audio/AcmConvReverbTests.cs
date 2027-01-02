// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Acm;
using Xunit;

namespace SharpEmu.Libs.Tests.Audio;

[Collection(AcmStateCollection.Name)]
public sealed class AcmConvReverbTests
{
    private const ulong MemoryBase = 0x1_2000_0000;
    private const int BlockSize = 256;
    private const int Partitions = 3;

    private readonly FakeCpuMemory _memory = new(MemoryBase, 0x200000);
    private ulong _next = MemoryBase + 0x1000;

    [Theory]
    [InlineData(AcmConvolution.FormatFloat, 2e-4, 1, false)]
    [InlineData(AcmConvolution.FormatHalf, 2e-2, 1, false)]
    [InlineData(AcmConvolution.FormatFloat, 2e-4, 4, false)]
    [InlineData(AcmConvolution.FormatHalf, 2e-2, 1, true)]
    public void SharedInput_ConvolvesTheInputWithTheImpulseResponseAcrossBlocks(
        uint format, double tolerance, int outputChannels, bool invalidFilterTail)
    {
        const int blocks = 6;
        const float gain = 0.2f;
        var impulse = new float[(Partitions * BlockSize) - 40];
        for (var i = 0; i < impulse.Length; i++)
        {
            impulse[i] = (float)(Math.Exp(-i / 180.0) * Math.Cos(2 * Math.PI * i / 90.0));
        }

        var signal = new float[blocks * BlockSize];
        for (var i = 0; i < signal.Length; i++)
        {
            signal[i] = (float)(0.5 * Math.Sin(2 * Math.PI * i / 70.0) + (i == 5 ? 1.0 : 0.0));
        }

        var binBytes = format == AcmConvolution.FormatFloat ? 8 : 4;
        var spectrumBytes = BlockSize * binBytes;

        // Impulse response as the title hands it in: each partition zero-padded to 2N and transformed with e^(-i).
        var impulseSpectra = Allocate(Partitions * spectrumBytes);
        var real = new float[BlockSize];
        var imaginary = new float[BlockSize];
        var bytes = new byte[spectrumBytes];
        for (var partition = 0; partition < Partitions; partition++)
        {
            var piece = new float[BlockSize];
            var count = Math.Min(BlockSize, impulse.Length - (partition * BlockSize));
            impulse.AsSpan(partition * BlockSize, count).CopyTo(piece);
            AcmConvolution.ForwardBlock(piece, real, imaginary);

            AcmConvolution.WriteBins(real, imaginary, format, bytes);
            Write(impulseSpectra + (ulong)(partition * spectrumBytes), bytes);
        }

        if (invalidFilterTail)
        {
            Write(impulseSpectra + (ulong)spectrumBytes, BitConverter.GetBytes(BitConverter.HalfToUInt16Bits(Half.NaN)));
        }

        var impulseEntry = Allocate(16);
        WriteUInt64(impulseEntry, impulseSpectra);
        var impulseChannels = Allocate(outputChannels * sizeof(ulong));
        for (var channel = 0; channel < outputChannels; channel++)
        {
            WriteUInt64(impulseChannels + (ulong)(channel * sizeof(ulong)), impulseEntry);
        }

        var impulseDescriptor = Allocate(0x20);
        WriteDescriptorHeader(impulseDescriptor, format);
        WriteUInt32(impulseDescriptor + 8, (uint)outputChannels);
        WriteUInt64(impulseDescriptor + 0x18, impulseChannels);

        // The history spectra start out as stale memory: the job must not read them before it wrote them.
        var history = Allocate(Partitions * spectrumBytes);
        Write(history, Enumerable.Repeat((byte)0x7B, Partitions * spectrumBytes).ToArray());
        var historyEntry = Allocate(16);
        WriteUInt64(historyEntry, history);
        var historyChannels = Allocate(8);
        WriteUInt64(historyChannels, historyEntry);
        var inputBlock = Allocate(BlockSize * 4);
        var inputBlocks = Allocate(8);
        WriteUInt64(inputBlocks, inputBlock);
        var inputDescriptor = Allocate(0x28);
        WriteDescriptorHeader(inputDescriptor, format);
        WriteUInt64(inputDescriptor + 0x18, historyChannels);
        WriteUInt64(inputDescriptor + 0x20, inputBlocks);

        var tails = Allocate(outputChannels * sizeof(ulong));
        var outputs = Allocate(outputChannels * sizeof(ulong));
        var outputBlocks = new ulong[outputChannels];
        for (var channel = 0; channel < outputChannels; channel++)
        {
            outputBlocks[channel] = Allocate(BlockSize * sizeof(float));
            WriteUInt64(outputs + (ulong)(channel * sizeof(ulong)), outputBlocks[channel]);
            WriteUInt64(tails + (ulong)(channel * sizeof(ulong)), Allocate(BlockSize * sizeof(float)));
        }

        var outputDescriptor = Allocate(0x18);
        WriteUInt32(outputDescriptor, BlockSize);
        WriteUInt32(outputDescriptor + 4, (uint)outputChannels);
        WriteUInt64(outputDescriptor + 8, tails);
        WriteUInt64(outputDescriptor + 0x10, outputs);

        var impulseDescriptors = Allocate(8);
        WriteUInt64(impulseDescriptors, impulseDescriptor);
        var outputDescriptors = Allocate(8);
        WriteUInt64(outputDescriptors, outputDescriptor);
        var gains = Allocate(4);
        Write(gains, BitConverter.GetBytes(gain));
        var stack = Allocate(0x40);
        WriteUInt64(stack + 8, outputDescriptors);

        var produced = new float[signal.Length];
        var ctx = new CpuContext(_memory, Generation.Gen5);
        Span<byte> historyState = stackalloc byte[8];
        var block = new byte[BlockSize * sizeof(float)];
        var otherOutput = new byte[block.Length];
        for (var index = 0; index < blocks; index++)
        {
            Write(inputBlock, MemoryMarshal.AsBytes(signal.AsSpan(index * BlockSize, BlockSize)).ToArray());
            ctx[CpuRegister.Rdi] = 0;
            ctx[CpuRegister.Rsi] = 1;
            ctx[CpuRegister.Rdx] = inputDescriptor;
            ctx[CpuRegister.Rcx] = 1;
            ctx[CpuRegister.R8] = impulseDescriptors;
            ctx[CpuRegister.R9] = gains;
            ctx[CpuRegister.Rsp] = stack;
            Assert.Equal(0, AcmExports.AcmConvReverbSharedInput(ctx));

            Assert.True(_memory.TryRead(inputDescriptor + 0x10, historyState));
            Assert.Equal((uint)(Partitions - 1 - (index % Partitions)), BinaryPrimitives.ReadUInt32LittleEndian(historyState));
            Assert.Equal((uint)Math.Min(index + 1, Partitions), BinaryPrimitives.ReadUInt32LittleEndian(historyState[4..]));
            Assert.True(_memory.TryRead(historyEntry + 8, historyState));
            Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(historyState));

            Assert.True(_memory.TryRead(outputBlocks[0], block));
            for (var channel = 1; channel < outputChannels; channel++)
            {
                Assert.True(_memory.TryRead(outputBlocks[channel], otherOutput));
                Assert.Equal(block, otherOutput);
            }

            MemoryMarshal.Cast<byte, float>(block).CopyTo(produced.AsSpan(index * BlockSize));
        }

        var filterSamples = invalidFilterTail ? BlockSize : impulse.Length;
        for (var n = 0; n < signal.Length; n++)
        {
            var expected = 0.0;
            for (var k = 0; k < filterSamples && k <= n; k++)
            {
                expected += signal[n - k] * impulse[k];
            }

            Assert.True(
                Math.Abs((gain * expected) - produced[n]) <= tolerance * 10,
                $"sample {n}: expected {gain * expected}, produced {produced[n]}");
        }
    }

    [Fact]
    public void SharedInput_ReadsPackedFilterPartitionsAtTheirSizesAndScalesThemByTheirGains()
    {
        var binCounts = new[] { BlockSize, 100, 37 };
        var partitionGains = new[] { 0.75f, 0f, 0.25f };
        var random = new System.Random(7);
        var fullSpectra = new float[Partitions * BlockSize * 2];
        var packedSpectra = new List<float>();
        var sizeRecords = new byte[Partitions * sizeof(uint)];
        for (var partition = 0; partition < Partitions; partition++)
        {
            for (var bin = 0; bin < binCounts[partition]; bin++)
            {
                var real = (float)((random.NextDouble() * 2) - 1);
                var imaginary = bin == 0 ? 0f : (float)((random.NextDouble() * 2) - 1);
                fullSpectra[((partition * BlockSize) + bin) * 2] = partitionGains[partition] * real;
                fullSpectra[(((partition * BlockSize) + bin) * 2) + 1] = partitionGains[partition] * imaginary;
                packedSpectra.Add(real);
                packedSpectra.Add(imaginary);
            }

            var partitionBytes = (ushort)(binCounts[partition] * 8);
            BinaryPrimitives.WriteUInt16LittleEndian(sizeRecords.AsSpan(partition * sizeof(uint)), partitionBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(sizeRecords.AsSpan((partition * sizeof(uint)) + 2), partitionBytes);
        }

        var signal = new float[6 * BlockSize];
        for (var i = 0; i < signal.Length; i++)
        {
            signal[i] = (float)((random.NextDouble() * 2) - 1);
        }

        var (fullResult, expected) = RunFloatFilter(
            MemoryMarshal.AsBytes(fullSpectra.AsSpan()).ToArray(), null, null, signal);
        var (packedResult, produced) = RunFloatFilter(
            MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(packedSpectra)).ToArray(),
            sizeRecords,
            partitionGains,
            signal);

        Assert.Equal(0, fullResult);
        Assert.Equal(0, packedResult);
        for (var i = 0; i < signal.Length; i++)
        {
            Assert.True(
                Math.Abs(expected[i] - produced[i]) <= 1e-4 * (1 + Math.Abs(expected[i])),
                $"sample {i}: expected {expected[i]}, produced {produced[i]}");
        }
    }

    [Fact]
    public void SharedInput_RejectsAFilterPartitionSizeThatSplitsABin()
    {
        var sizeRecords = new byte[Partitions * sizeof(uint)];
        BinaryPrimitives.WriteUInt16LittleEndian(sizeRecords, BlockSize * 8);
        BinaryPrimitives.WriteUInt16LittleEndian(sizeRecords.AsSpan(sizeof(uint)), 12);

        var (result, _) = RunFloatFilter(
            new byte[Partitions * BlockSize * 8], sizeRecords, null, new float[Partitions * BlockSize]);

        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT, result);
    }

    [Fact]
    public void SharedInput_RunsInItsBatchWithTheDescriptorsAndGainsItWasRecordedWith()
    {
        var random = new System.Random(11);
        var spectra = new float[Partitions * BlockSize * 2];
        for (var i = 0; i < spectra.Length; i++)
        {
            spectra[i] = i % (BlockSize * 2) == 1 ? 0f : (float)((random.NextDouble() * 2) - 1);
        }

        var signal = new float[6 * BlockSize];
        for (var i = 0; i < signal.Length; i++)
        {
            signal[i] = (float)((random.NextDouble() * 2) - 1);
        }

        var filter = MemoryMarshal.AsBytes(spectra.AsSpan()).ToArray();
        var (immediateResult, expected) = RunFloatFilter(filter, null, null, signal);
        var (batchedResult, produced) = RunFloatFilter(filter, null, null, signal, batched: true);

        Assert.Equal(0, immediateResult);
        Assert.Equal(0, batchedResult);
        Assert.Equal(expected, produced);
    }

    [Fact]
    public void SharedInput_UsesAFilterTheTitleRewritesBetweenBlocks()
    {
        var random = new System.Random(5);
        var spectra = new float[Partitions * BlockSize * 2];
        for (var i = 0; i < spectra.Length; i++)
        {
            spectra[i] = i % (BlockSize * 2) == 1 ? 0f : (float)((random.NextDouble() * 2) - 1);
        }

        var signal = new float[6 * BlockSize];
        for (var i = 0; i < signal.Length; i++)
        {
            signal[i] = (float)((random.NextDouble() * 2) - 1);
        }

        var filter = MemoryMarshal.AsBytes(spectra.AsSpan()).ToArray();
        var (referenceResult, expected) = RunFloatFilter(filter, null, null, signal);
        var (rewrittenResult, produced) = RunFloatFilter(
            new byte[filter.Length],
            null,
            null,
            signal,
            beforeBlock: (index, spectraAddress) =>
            {
                if (index == 2)
                {
                    Write(spectraAddress, filter);
                }
            });

        Assert.Equal(0, referenceResult);
        Assert.Equal(0, rewrittenResult);
        Assert.All(produced.AsSpan(0, 2 * BlockSize).ToArray(), sample => Assert.Equal(0f, sample));
        Assert.Equal(expected.AsSpan(3 * BlockSize).ToArray(), produced.AsSpan(3 * BlockSize).ToArray());
    }

    // Spectra stay in their storage format until they are multiplied: the result has to be the one of widened copies, bit by bit.
    [Theory]
    [InlineData(AcmConvolution.FormatHalf, AcmConvolution.FormatHalf)]
    [InlineData(AcmConvolution.FormatHalf, AcmConvolution.FormatFloat)]
    [InlineData(AcmConvolution.FormatFloat, AcmConvolution.FormatHalf)]
    public void MultiplyAccumulate_GivesTheBitsOfWidenedSpectra(uint inputFormat, uint filterFormat)
    {
        var random = new System.Random(7);
        foreach (var values in new[] { 2, 6, 8, 14, 256, 1022 })
        {
            var (input, wideInput) = Spectrum(inputFormat);
            var (filter, wideFilter) = Spectrum(filterFormat);
            var expected = new float[values];
            Array.Fill(expected, 0.25f);
            var actual = (float[])expected.Clone();
            AcmConvolution.MultiplyAccumulate(
                wideInput, AcmConvolution.FormatFloat, wideFilter, AcmConvolution.FormatFloat, 0.7f, expected);
            AcmConvolution.MultiplyAccumulate(input, inputFormat, filter, filterFormat, 0.7f, actual);
            Assert.Equal(expected.Select(BitConverter.SingleToUInt32Bits), actual.Select(BitConverter.SingleToUInt32Bits));

            (byte[] Stored, byte[] Wide) Spectrum(uint format)
            {
                var halves = new Half[values];
                for (var i = 0; i < values; i++)
                {
                    // Every finite half: signed zeros, subnormals and normal values.
                    do
                    {
                        halves[i] = BitConverter.UInt16BitsToHalf((ushort)random.Next(0x10000));
                    }
                    while (!Half.IsFinite(halves[i]));
                }

                var wide = MemoryMarshal.AsBytes<float>(halves.Select(half => (float)half).ToArray()).ToArray();
                return (format == AcmConvolution.FormatFloat ? wide : MemoryMarshal.AsBytes<Half>(halves).ToArray(), wide);
            }
        }
    }

    private (int Result, float[] Output) RunFloatFilter(
        byte[] filterSpectra,
        byte[]? sizeRecords,
        float[]? partitionGains,
        float[] signal,
        bool batched = false,
        Action<int, ulong>? beforeBlock = null)
    {
        const uint format = AcmConvolution.FormatFloat;
        var spectra = Allocate(filterSpectra.Length);
        Write(spectra, filterSpectra);
        var impulseEntry = Allocate(16);
        WriteUInt64(impulseEntry, spectra);
        if (sizeRecords is not null)
        {
            var sizes = Allocate(sizeRecords.Length);
            Write(sizes, sizeRecords);
            WriteUInt64(impulseEntry + 8, sizes);
        }

        var impulseChannels = Allocate(8);
        WriteUInt64(impulseChannels, impulseEntry);
        var impulseDescriptor = Allocate(0x20);
        WriteDescriptorHeader(impulseDescriptor, format);
        if (partitionGains is not null)
        {
            var gainTable = Allocate(partitionGains.Length * sizeof(float));
            Write(gainTable, MemoryMarshal.AsBytes(partitionGains.AsSpan()).ToArray());
            WriteUInt64(impulseDescriptor + 0x10, gainTable);
        }

        WriteUInt64(impulseDescriptor + 0x18, impulseChannels);

        var historyEntry = Allocate(16);
        WriteUInt64(historyEntry, Allocate(Partitions * BlockSize * 8));
        var historyChannels = Allocate(8);
        WriteUInt64(historyChannels, historyEntry);
        var inputBlock = Allocate(BlockSize * sizeof(float));
        var inputBlocks = Allocate(8);
        WriteUInt64(inputBlocks, inputBlock);
        var inputDescriptor = Allocate(0x28);
        WriteDescriptorHeader(inputDescriptor, format);
        WriteUInt64(inputDescriptor + 0x18, historyChannels);
        WriteUInt64(inputDescriptor + 0x20, inputBlocks);

        var outputBlock = Allocate(BlockSize * sizeof(float));
        var tails = Allocate(8);
        WriteUInt64(tails, Allocate(BlockSize * sizeof(float)));
        var outputs = Allocate(8);
        WriteUInt64(outputs, outputBlock);
        var outputDescriptor = Allocate(0x18);
        WriteUInt32(outputDescriptor, BlockSize);
        WriteUInt32(outputDescriptor + 4, 1);
        WriteUInt64(outputDescriptor + 8, tails);
        WriteUInt64(outputDescriptor + 0x10, outputs);

        var impulseDescriptors = Allocate(8);
        WriteUInt64(impulseDescriptors, impulseDescriptor);
        var outputDescriptors = Allocate(8);
        WriteUInt64(outputDescriptors, outputDescriptor);
        var outputGains = Allocate(sizeof(float));
        Write(outputGains, BitConverter.GetBytes(1f));
        var stack = Allocate(0x40);
        WriteUInt64(stack + 8, outputDescriptors);

        var produced = new float[signal.Length];
        var ctx = new CpuContext(new ComparingMemory(_memory), Generation.Gen5);
        var block = new byte[BlockSize * sizeof(float)];
        (ulong Address, int Size)[] callMemory =
        [
            (impulseDescriptors, 8), (outputDescriptors, 8), (outputGains, sizeof(float)), (stack, 0x40),
            (inputDescriptor, 0x28), (historyChannels, 8), (historyEntry, 16), (inputBlocks, 8),
            (impulseDescriptor, 0x20), (impulseChannels, 8), (impulseEntry, 16),
            (outputDescriptor, 0x18), (tails, 8), (outputs, 8),
        ];
        var contextHandle = Allocate(8);
        var batchInfo = Allocate(24);
        var batchInfos = Allocate(8);
        var batchHandle = Allocate(8);
        if (batched)
        {
            ctx[CpuRegister.Rdi] = contextHandle;
            Assert.Equal(0, AcmExports.AcmContextCreate(ctx));
            WriteUInt64(batchInfo, Allocate(0x4800));
            WriteUInt64(batchInfo + 16, 0x4800);
            WriteUInt64(batchInfos, batchInfo);
        }

        for (var index = 0; index < signal.Length / BlockSize; index++)
        {
            beforeBlock?.Invoke(index, spectra);
            Write(inputBlock, MemoryMarshal.AsBytes(signal.AsSpan(index * BlockSize, BlockSize)).ToArray());
            WriteUInt64(batchInfo + 8, 0);
            ctx[CpuRegister.Rdi] = batched ? batchInfo : 0;
            ctx[CpuRegister.Rsi] = 1;
            ctx[CpuRegister.Rdx] = inputDescriptor;
            ctx[CpuRegister.Rcx] = 1;
            ctx[CpuRegister.R8] = impulseDescriptors;
            ctx[CpuRegister.R9] = outputGains;
            ctx[CpuRegister.Rsp] = stack;
            var result = AcmExports.AcmConvReverbSharedInput(ctx);
            if (result != 0)
            {
                return (result, produced);
            }

            if (batched)
            {
                var recorded = Array.ConvertAll(callMemory, area => ReadBytes(area.Address, area.Size));
                foreach (var (address, size) in callMemory)
                {
                    Write(address, Enumerable.Repeat((byte)0xDD, size).ToArray());
                }

                ctx[CpuRegister.Rdi] = ReadUInt32(contextHandle);
                ctx[CpuRegister.Rsi] = 1;
                ctx[CpuRegister.Rdx] = batchInfos;
                ctx[CpuRegister.Rcx] = 0;
                ctx[CpuRegister.R8] = batchHandle;
                Assert.Equal(0, AcmExports.AcmBatchStartBuffers(ctx));
                ctx[CpuRegister.Rdi] = ReadUInt32(contextHandle);
                ctx[CpuRegister.Rsi] = ReadUInt32(batchHandle);
                ctx[CpuRegister.Rdx] = 0;
                Assert.Equal(0, AcmExports.AcmBatchWait(ctx));
                for (var area = 0; area < callMemory.Length; area++)
                {
                    Write(callMemory[area].Address, recorded[area]);
                }
            }

            Assert.True(_memory.TryRead(outputBlock, block));
            MemoryMarshal.Cast<byte, float>(block).CopyTo(produced.AsSpan(index * BlockSize));
        }

        return (0, produced);
    }

    private void WriteDescriptorHeader(ulong address, uint format)
    {
        WriteUInt32(address, BlockSize);
        WriteUInt32(address + 4, Partitions);
        WriteUInt32(address + 8, 1);
        WriteUInt32(address + 12, format);
    }

    private ulong Allocate(int size)
    {
        var address = _next;
        _next += (ulong)((size + 0xFF) & ~0xFF);
        return address;
    }

    private void Write(ulong address, byte[] bytes) => Assert.True(_memory.TryWrite(address, bytes));

    private void WriteUInt32(ulong address, uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        Write(address, bytes);
    }

    private sealed class ComparingMemory(FakeCpuMemory memory) : ICpuMemory
    {
        public bool TryRead(ulong virtualAddress, Span<byte> destination) => memory.TryRead(virtualAddress, destination);

        public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source) => memory.TryWrite(virtualAddress, source);

        public bool TryCompare(ulong virtualAddress, ReadOnlySpan<byte> expected, out bool equal)
        {
            var actual = new byte[expected.Length];
            equal = memory.TryRead(virtualAddress, actual) && expected.SequenceEqual(actual);
            return true;
        }
    }

    private byte[] ReadBytes(ulong address, int size)
    {
        var bytes = new byte[size];
        Assert.True(_memory.TryRead(address, bytes));
        return bytes;
    }

    private uint ReadUInt32(ulong address)
    {
        var bytes = new byte[4];
        Assert.True(_memory.TryRead(address, bytes));
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    private void WriteUInt64(ulong address, ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        Write(address, bytes);
    }
}
