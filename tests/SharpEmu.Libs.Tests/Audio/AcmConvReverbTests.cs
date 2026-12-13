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

    private readonly FakeCpuMemory _memory = new(MemoryBase, 0x40000);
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

    private void WriteUInt64(ulong address, ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        Write(address, bytes);
    }
}
