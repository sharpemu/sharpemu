// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Collections.Concurrent;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Acm;

public static class AcmExports
{
    private const int AcmBatchErrorBytes = 32;
    private static readonly ConcurrentDictionary<uint, byte> Contexts = new();
    private static int _nextContextHandle;
    private static int _nextBatchHandle;
    private static int _invalidReverbSpectrumReported;

    [SysAbiExport(
        Nid = "ZIXln2K3XMk",
        ExportName = "sceAcmContextCreate",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmContextCreate(CpuContext ctx)
    {
        var outContextAddress = ctx[CpuRegister.Rdi];
        if (outContextAddress == 0)
        {
            return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        var handle = unchecked((uint)Interlocked.Increment(ref _nextContextHandle));
        Span<byte> handleBytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(handleBytes, handle);
        if (!ctx.Memory.TryWrite(outContextAddress, handleBytes))
        {
            return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        Contexts[handle] = 0;
        Trace($"context_create context={handle}");
        return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);
    }

    [SysAbiExport(
        Nid = "jBgBjAj02R8",
        ExportName = "sceAcmContextDestroy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmContextDestroy(CpuContext ctx)
    {
        var context = unchecked((uint)ctx[CpuRegister.Rdi]);
        Contexts.TryRemove(context, out _);
        Trace($"context_destroy context={context}");
        return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);
    }

    [SysAbiExport(
        Nid = "tW9W+CAG4FE",
        ExportName = "sceAcmBatchStartBuffer",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmBatchStartBuffer(CpuContext ctx)
    {
        var context = unchecked((uint)ctx[CpuRegister.Rdi]);
        var commandsAddress = ctx[CpuRegister.Rsi];
        var commandsSize = ctx[CpuRegister.Rdx];
        var errorAddress = ctx[CpuRegister.Rcx];
        var batchAddress = ctx[CpuRegister.R8];

        if (!Contexts.ContainsKey(context) ||
            batchAddress == 0 ||
            (commandsSize != 0 && commandsAddress == 0))
        {
            return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        return CompleteBatchStart(ctx, context, 1, errorAddress, batchAddress);
    }

    [SysAbiExport(
        Nid = "8fe55ktlNVo",
        ExportName = "sceAcmBatchStartBuffers",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmBatchStartBuffers(CpuContext ctx)
    {
        var context = unchecked((uint)ctx[CpuRegister.Rdi]);
        var infoCount = unchecked((uint)ctx[CpuRegister.Rsi]);
        var infoArrayAddress = ctx[CpuRegister.Rdx];
        var errorAddress = ctx[CpuRegister.Rcx];
        var batchAddress = ctx[CpuRegister.R8];

        if (!Contexts.ContainsKey(context) ||
            batchAddress == 0 ||
            (infoCount != 0 && infoArrayAddress == 0))
        {
            return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        return CompleteBatchStart(ctx, context, infoCount, errorAddress, batchAddress);
    }

    // DSP batch submission and synchronization. The emulator runs no ACM DSP
    // jobs (FFT/panner/reverb output stays silent), but Scream's workers trap
    // with int 0x41/0x42 asserts whenever a submission call reports failure,
    // so the whole batch surface must report success.
    [SysAbiExport(
        Nid = "WeZOIm8+8WI",
        ExportName = "sceAcmBatchInitialize",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmBatchInitialize(CpuContext ctx) =>
        ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);

    [SysAbiExport(
        Nid = "Mk1xvQXIdkk",
        ExportName = "sceAcmBatchInitializeLite",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmBatchInitializeLite(CpuContext ctx) =>
        ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);

    [SysAbiExport(
        Nid = "A5NXCXK5Gfc",
        ExportName = "sceAcmBatchStart",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmBatchStart(CpuContext ctx) =>
        ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);

    [SysAbiExport(
        Nid = "S3BPrjCfZ90",
        ExportName = "sceAcmBatchStartMultiple",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmBatchStartMultiple(CpuContext ctx) =>
        ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);

    [SysAbiExport(
        Nid = "uqDIauipRbo",
        ExportName = "sceAcmBatchProcess",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmBatchProcess(CpuContext ctx) =>
        ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);

    [SysAbiExport(
        Nid = "RLN3gRlXJLE",
        ExportName = "sceAcmBatchWait",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmBatchWait(CpuContext ctx)
    {
        // Only a started batch completes a wait. A title may wait on a batch it never started (FMOD's convolution
        // reverb waits on its "no batch" value before its first one) and reads the batch's outputs only when the
        // wait succeeds, so a success here would hand it output memory no job has written. Batches run when they
        // start and handles count up from 1, so every handle given out so far names a completed batch, and it stays
        // completed for a later wait or poll on it.
        var context = unchecked((uint)ctx[CpuRegister.Rdi]);
        var batch = unchecked((uint)ctx[CpuRegister.Rsi]);
        if (!Contexts.ContainsKey(context) || batch == 0 || batch > unchecked((uint)Volatile.Read(ref _nextBatchHandle)))
        {
            Trace($"batch_wait context={context} batch={batch} not-started");
            return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);
    }

    [SysAbiExport(
        Nid = "r7z5YQFZo+U",
        ExportName = "sceAcmBatchJobNotification",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmBatchJobNotification(CpuContext ctx) =>
        AdvanceBatchInfo(ctx, 32);

    // Sets the priority of the batch being built. No ACM DSP job runs here, so
    // there is no queue to order: the request succeeds and the batch is left
    // as built.
    [SysAbiExport(
        Nid = "GTfJ64qFCPw",
        ExportName = "sceAcmBatchJobPriority",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmBatchJobPriority(CpuContext ctx)
    {
        Trace($"batch_job_priority info=0x{ctx[CpuRegister.Rdi]:X16} priority={unchecked((uint)ctx[CpuRegister.Rsi])}");
        return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);
    }

    [SysAbiExport(
        Nid = "u70oWo92SYQ",
        ExportName = "sceAcm_ConvReverb_SharedInput",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmConvReverbSharedInput(CpuContext ctx)
    {
        // rdi: batch info, rdx: input descriptor shared by every output, ecx: output count,
        // r8: impulse response descriptors, r9: output gains, stack arg 0: output descriptors.
        var result = RunConvReverbSharedInput(
            ctx,
            ctx[CpuRegister.Rdx],
            unchecked((uint)ctx[CpuRegister.Rcx]),
            ctx[CpuRegister.R8],
            ctx[CpuRegister.R9],
            ReadStackArg64(ctx, 0));
        return result != OrbisGen2Result.ORBIS_GEN2_OK
            ? ctx.SetReturn(result)
            : AdvanceBatchInfo(ctx, 1024);
    }

    [SysAbiExport(
        Nid = "9nLbWmRDpa8",
        ExportName = "sceAcm_ConvReverb_SharedIr",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmConvReverbSharedIr(CpuContext ctx) =>
        AdvanceBatchInfo(ctx, 1024);

    [SysAbiExport(
        Nid = "KovqaFbmtsM",
        ExportName = "sceAcm_FFT",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmFft(CpuContext ctx) =>
        AdvanceBatchInfo(ctx, 256);

    [SysAbiExport(
        Nid = "DR-ZCmvVR9Q",
        ExportName = "sceAcm_IFFT",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmIfft(CpuContext ctx) =>
        AdvanceBatchInfo(ctx, 256);

    [SysAbiExport(
        Nid = "LA4RCNKnFjg",
        ExportName = "sceAcm_Panner",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAcm")]
    public static int AcmPanner(CpuContext ctx) =>
        AdvanceBatchInfo(ctx, 512);

    // The input descriptor owns the ring position and the number of valid history partitions for all its channels.
    // Each history entry points to its spectra and block metadata. Callers can rebuild that entry for every batch.
    private static OrbisGen2Result RunConvReverbSharedInput(
        CpuContext ctx,
        ulong inputAddress,
        uint outputCount,
        ulong impulseDescriptors,
        ulong gains,
        ulong outputDescriptors)
    {
        Span<byte> input = stackalloc byte[0x28];
        if (inputAddress == 0 || outputCount == 0 || impulseDescriptors == 0 || outputDescriptors == 0)
        {
            return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!ctx.Memory.TryRead(inputAddress, input))
        {
            return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var blockSize = BinaryPrimitives.ReadUInt32LittleEndian(input);
        var partitions = BinaryPrimitives.ReadUInt32LittleEndian(input[4..]);
        var channels = BinaryPrimitives.ReadUInt32LittleEndian(input[8..]);
        var format = BinaryPrimitives.ReadUInt32LittleEndian(input[12..]);
        var currentBlock = BinaryPrimitives.ReadUInt32LittleEndian(input[0x10..]);
        var availableBlocks = BinaryPrimitives.ReadUInt32LittleEndian(input[0x14..]);
        var historyEntries = BinaryPrimitives.ReadUInt64LittleEndian(input[0x18..]);
        var inputBlocks = BinaryPrimitives.ReadUInt64LittleEndian(input[0x20..]);
        if (blockSize is < 16 or > 4096 || (blockSize & (blockSize - 1)) != 0 ||
            partitions is 0 or > 65536 || channels is 0 or > 64 ||
            (availableBlocks != 0 && currentBlock > partitions) || availableBlocks > partitions ||
            !AcmConvolution.IsSupportedFormat(format) || historyEntries == 0 || inputBlocks == 0)
        {
            return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var n = (int)blockSize;
        var spectrumBytes = n * AcmConvolution.BinBytes(format);
        var historyBytes = (ulong)partitions * (uint)spectrumBytes;
        if (historyBytes * channels > (ulong)Array.MaxLength)
        {
            return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var channelHistoryBytes = (int)historyBytes;
        var newestBlock = (availableBlocks == 0 || currentBlock == 0 ? partitions : currentBlock) - 1;
        var validBlocks = Math.Min(availableBlocks + 1, partitions);
        // A long impulse response moves megabytes per block, so the job reuses its working buffers on each thread.
        var scratch = t_convScratch ??= new ConvolutionScratch();
        var histories = ConvolutionScratch.Fit(ref scratch.Histories, (int)channels * channelHistoryBytes);
        var block = ConvolutionScratch.Fit(ref scratch.Block, n).AsSpan(0, n);
        var real = ConvolutionScratch.Fit(ref scratch.Real, n).AsSpan(0, n);
        var imaginary = ConvolutionScratch.Fit(ref scratch.Imaginary, n).AsSpan(0, n);

        // Record this block's spectrum as the newest history partition of each input channel.
        for (var channel = 0u; channel < channels; channel++)
        {
            if (!ctx.TryReadUInt64(historyEntries + (channel * sizeof(ulong)), out var entryAddress) ||
                !ctx.TryReadUInt64(inputBlocks + (channel * sizeof(ulong)), out var blockAddress) ||
                entryAddress == 0 || blockAddress == 0 ||
                !ctx.TryReadUInt64(entryAddress, out var historyBase))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (historyBase == 0 ||
                !ctx.Memory.TryRead(blockAddress, System.Runtime.InteropServices.MemoryMarshal.AsBytes(block)))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            AcmConvolution.ForwardBlock(block, real, imaginary);
            var history = histories.AsSpan((int)channel * channelHistoryBytes, channelHistoryBytes);
            if (!ctx.Memory.TryRead(historyBase, history))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var newestSpectrum = history.Slice((int)newestBlock * spectrumBytes, spectrumBytes);
            AcmConvolution.WriteBins(real, imaginary, format, newestSpectrum);
            if (!ctx.Memory.TryWrite(historyBase + (newestBlock * (ulong)spectrumBytes), newestSpectrum))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        Span<byte> impulse = stackalloc byte[0x20];
        Span<byte> output = stackalloc byte[0x18];
        Span<byte> impulseEntry = stackalloc byte[0x10];
        Span<byte> gainBytes = stackalloc byte[sizeof(float)];
        var inputBinBytes = AcmConvolution.BinBytes(format);
        var accumulator = ConvolutionScratch.Fit(ref scratch.Accumulator, n * 2).AsSpan(0, n * 2);
        var accReal = ConvolutionScratch.Fit(ref scratch.AccumulatorReal, n).AsSpan(0, n);
        var accImaginary = ConvolutionScratch.Fit(ref scratch.AccumulatorImaginary, n).AsSpan(0, n);
        var samples = ConvolutionScratch.Fit(ref scratch.Samples, n * 2).AsSpan(0, n * 2);
        var tail = ConvolutionScratch.Fit(ref scratch.Tail, n).AsSpan(0, n);
        for (var index = 0u; index < Math.Min(outputCount, 64u); index++)
        {
            if (!ctx.TryReadUInt64(impulseDescriptors + (index * sizeof(ulong)), out var impulseAddress) ||
                !ctx.TryReadUInt64(outputDescriptors + (index * sizeof(ulong)), out var outputAddress) ||
                impulseAddress == 0 || outputAddress == 0 ||
                !ctx.Memory.TryRead(impulseAddress, impulse) ||
                !ctx.Memory.TryRead(outputAddress, output))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var gain = 1f;
            if (gains != 0)
            {
                if (!ctx.Memory.TryRead(gains + (index * sizeof(float)), gainBytes))
                {
                    return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                gain = BinaryPrimitives.ReadSingleLittleEndian(gainBytes);
            }

            var impulsePartitions = BinaryPrimitives.ReadUInt32LittleEndian(impulse[4..]);
            var impulseChannels = BinaryPrimitives.ReadUInt32LittleEndian(impulse[8..]);
            var impulseFormat = BinaryPrimitives.ReadUInt32LittleEndian(impulse[12..]);
            var impulseGains = BinaryPrimitives.ReadUInt64LittleEndian(impulse[0x10..]);
            var impulseEntries = BinaryPrimitives.ReadUInt64LittleEndian(impulse[0x18..]);
            var outputChannels = BinaryPrimitives.ReadUInt32LittleEndian(output[4..]);
            var tails = BinaryPrimitives.ReadUInt64LittleEndian(output[8..]);
            var outputs = BinaryPrimitives.ReadUInt64LittleEndian(output[0x10..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(impulse) != blockSize ||
                BinaryPrimitives.ReadUInt32LittleEndian(output) != blockSize ||
                impulsePartitions == 0 || impulseChannels is 0 or > 64 ||
                (impulseChannels != channels && impulseChannels != 1 && channels != 1) ||
                !AcmConvolution.IsSupportedFormat(impulseFormat) || impulseEntries == 0 ||
                outputChannels != Math.Max(channels, impulseChannels) || tails == 0 || outputs == 0)
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
            }

            var impulseBinBytes = AcmConvolution.BinBytes(impulseFormat);
            var partitionsToMix = (int)Math.Min(impulsePartitions, validBlocks);
            var partitionGains = ConvolutionScratch.Fit(ref scratch.PartitionGains, partitionsToMix)
                .AsSpan(0, partitionsToMix);
            if (impulseGains == 0)
            {
                partitionGains.Fill(1f);
            }
            else if (!ctx.Memory.TryRead(
                         impulseGains, System.Runtime.InteropServices.MemoryMarshal.AsBytes(partitionGains)))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var partitionBytes = ConvolutionScratch.Fit(ref scratch.PartitionBytes, partitionsToMix)
                .AsSpan(0, partitionsToMix);
            var sizeRecords = ConvolutionScratch.Fit(ref scratch.PartitionSizeRecords, partitionsToMix * sizeof(uint))
                .AsSpan(0, partitionsToMix * sizeof(uint));
            for (var channel = 0u; channel < outputChannels; channel++)
            {
                // A mono input or filter is shared across the other side's channels.
                var inputChannel = channels == 1 ? 0u : channel;
                var impulseChannel = impulseChannels == 1 ? 0u : channel;
                if (!ctx.TryReadUInt64(impulseEntries + (impulseChannel * sizeof(ulong)), out var impulseEntryAddress) ||
                    impulseEntryAddress == 0 ||
                    !ctx.Memory.TryRead(impulseEntryAddress, impulseEntry) ||
                    !ctx.TryReadUInt64(tails + (channel * sizeof(ulong)), out var tailAddress) ||
                    !ctx.TryReadUInt64(outputs + (channel * sizeof(ulong)), out var outputBlock) ||
                    tailAddress == 0 || outputBlock == 0 ||
                    !ctx.Memory.TryRead(tailAddress, System.Runtime.InteropServices.MemoryMarshal.AsBytes(tail)))
                {
                    return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                var impulseBase = BinaryPrimitives.ReadUInt64LittleEndian(impulseEntry);
                var partitionSizes = BinaryPrimitives.ReadUInt64LittleEndian(impulseEntry[8..]);
                if (impulseBase == 0 || (partitionSizes != 0 && !ctx.Memory.TryRead(partitionSizes, sizeRecords)))
                {
                    return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                var filterByteCount = 0L;
                for (var partition = 0; partition < partitionsToMix; partition++)
                {
                    partitionBytes[partition] = partitionSizes == 0
                        ? n * impulseBinBytes
                        : BinaryPrimitives.ReadUInt16LittleEndian(sizeRecords[(partition * sizeof(uint))..]);
                    if (partitionBytes[partition] % impulseBinBytes != 0 ||
                        partitionBytes[partition] > n * impulseBinBytes)
                    {
                        return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
                    }

                    filterByteCount += partitionBytes[partition];
                }

                if (filterByteCount > Array.MaxLength)
                {
                    return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
                }

                var filterBytes = ConvolutionScratch.Fit(ref scratch.Impulse, (int)filterByteCount)
                    .AsSpan(0, (int)filterByteCount);
                if (!ctx.Memory.TryRead(impulseBase, filterBytes))
                {
                    return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                accumulator.Clear();
                var history = histories.AsSpan((int)inputChannel * channelHistoryBytes, channelHistoryBytes);
                var filterOffset = 0;
                for (var partition = 0; partition < partitionsToMix; partition++)
                {
                    var filter = filterBytes.Slice(filterOffset, partitionBytes[partition]);
                    filterOffset += filter.Length;
                    var partitionGain = partitionGains[partition];
                    if (!float.IsFinite(partitionGain) ||
                        (partitionGain != 0 && !AcmConvolution.IsFiniteSpectrum(filter, impulseFormat)))
                    {
                        // Keep the valid prefix of the filter. Data beyond a malformed partition cannot be
                        // trusted, and a NaN in the accumulator would also persist in the next block's tail.
                        if (Interlocked.Exchange(ref _invalidReverbSpectrumReported, 1) == 0)
                        {
                            Console.Error.WriteLine(
                                $"[LOADER][WARN] ACM reverb filter 0x{impulseAddress:X16}, channel {impulseChannel}, " +
                                $"partition {partition + 1}/{impulsePartitions} has a non-finite gain or coefficients. " +
                                "Using the preceding partitions.");
                        }

                        break;
                    }

                    if (partitionGain == 0 || filter.IsEmpty)
                    {
                        continue;
                    }

                    var bins = filter.Length / impulseBinBytes;
                    var slot = (int)((newestBlock + (uint)partition) % partitions);
                    AcmConvolution.MultiplyAccumulate(
                        history.Slice(slot * spectrumBytes, bins * inputBinBytes),
                        format,
                        filter,
                        impulseFormat,
                        partitionGain,
                        accumulator[..(bins * 2)]);
                }

                for (var bin = 0; bin < n; bin++)
                {
                    accReal[bin] = accumulator[bin * 2];
                    accImaginary[bin] = accumulator[(bin * 2) + 1];
                }

                AcmConvolution.InverseBlock(accReal, accImaginary, samples);
                for (var i = 0; i < n; i++)
                {
                    block[i] = (gain * samples[i]) + tail[i];
                    tail[i] = gain * samples[n + i];
                }

                if (!ctx.Memory.TryWrite(outputBlock, System.Runtime.InteropServices.MemoryMarshal.AsBytes(block)) ||
                    !ctx.Memory.TryWrite(tailAddress, System.Runtime.InteropServices.MemoryMarshal.AsBytes(tail)))
                {
                    return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }
            }
        }

        BinaryPrimitives.WriteUInt32LittleEndian(input[0x10..], newestBlock);
        BinaryPrimitives.WriteUInt32LittleEndian(input[0x14..], validBlocks);
        return ctx.Memory.TryWrite(inputAddress + 0x10, input[0x10..0x18])
            ? OrbisGen2Result.ORBIS_GEN2_OK
            : OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    [ThreadStatic]
    private static ConvolutionScratch? t_convScratch;

    private sealed class ConvolutionScratch
    {
        public byte[] Histories = [];
        public byte[] Impulse = [];
        public float[] Block = [];
        public float[] Real = [];
        public float[] Imaginary = [];
        public float[] Accumulator = [];
        public float[] AccumulatorReal = [];
        public float[] AccumulatorImaginary = [];
        public float[] PartitionGains = [];
        public int[] PartitionBytes = [];
        public byte[] PartitionSizeRecords = [];
        public float[] Samples = [];
        public float[] Tail = [];

        public static T[] Fit<T>(ref T[] buffer, int length)
        {
            if (buffer.Length < length)
            {
                buffer = new T[length];
            }

            return buffer;
        }
    }

    internal static void ResetForTests()
    {
        Contexts.Clear();
        Interlocked.Exchange(ref _nextContextHandle, 0);
        Interlocked.Exchange(ref _nextBatchHandle, 0);
    }

    private static int CompleteBatchStart(
        CpuContext ctx,
        uint context,
        uint infoCount,
        ulong errorAddress,
        ulong batchAddress)
    {
        if (errorAddress != 0)
        {
            Span<byte> error = stackalloc byte[AcmBatchErrorBytes];
            error.Clear();
            if (!ctx.Memory.TryWrite(errorAddress, error))
            {
                return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }
        }

        var batch = unchecked((uint)Interlocked.Increment(ref _nextBatchHandle));
        Span<byte> batchBytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(batchBytes, batch);
        if (!ctx.Memory.TryWrite(batchAddress, batchBytes))
        {
            return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        Trace($"batch_start context={context} count={infoCount} batch={batch}");
        return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);
    }

    private static int AdvanceBatchInfo(CpuContext ctx, ulong byteCount)
    {
        var infoAddress = ctx[CpuRegister.Rdi];
        if (infoAddress == 0)
        {
            return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);
        }

        Span<byte> info = stackalloc byte[24];
        if (!ctx.Memory.TryRead(infoAddress, info))
        {
            return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        var buffer = BinaryPrimitives.ReadUInt64LittleEndian(info);
        var offset = BinaryPrimitives.ReadUInt64LittleEndian(info[8..]);
        var size = BinaryPrimitives.ReadUInt64LittleEndian(info[16..]);
        if (buffer != 0 && size != 0)
        {
            var nextOffset = offset > ulong.MaxValue - byteCount
                ? ulong.MaxValue
                : offset + byteCount;
            BinaryPrimitives.WriteUInt64LittleEndian(info[8..], Math.Min(size, nextOffset));
            if (!ctx.Memory.TryWrite(infoAddress, info))
            {
                return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }
        }

        return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);
    }

    private static ulong ReadStackArg64(CpuContext ctx, int index)
    {
        var address = ctx[CpuRegister.Rsp] + sizeof(ulong) + ((ulong)index * sizeof(ulong));
        return ctx.TryReadUInt64(address, out var value) ? value : 0;
    }

    private static void Trace(string message)
    {
        if (string.Equals(
                Environment.GetEnvironmentVariable("SHARPEMU_LOG_ACM"),
                "1",
                StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"[LOADER][TRACE] acm.{message}");
        }
    }
}
