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

    // Input descriptor: u32 block size, u32 partitions, u32 channels, u32 spectrum format, u64 reserved,
    // u64 per-channel history entries, u64 per-channel input blocks. A history entry is {u64 spectra, u64 state}; the
    // title zeroes the state when it sets the entry up, and the job keeps the newest partition in its low half and
    // the count of partitions written so far in its high half, so spectra older than the first block read as silence.
    // Impulse response descriptor: u32 block size, u32 partitions, u32 channels, u32 spectrum format, u64 reserved,
    // u64 per-channel entries ({u64 spectra, u64 reserved}). Output descriptor: u32 block size, u32 channels,
    // u64 per-channel tail blocks, u64 per-channel output blocks.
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
        var historyEntries = BinaryPrimitives.ReadUInt64LittleEndian(input[0x18..]);
        var inputBlocks = BinaryPrimitives.ReadUInt64LittleEndian(input[0x20..]);
        if (blockSize is < 16 or > 4096 || (blockSize & (blockSize - 1)) != 0 ||
            partitions is 0 or > 65536 || channels is 0 or > 64 ||
            !AcmConvolution.IsSupportedFormat(format) || historyEntries == 0 || inputBlocks == 0)
        {
            return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var n = (int)blockSize;
        var binBytes = AcmConvolution.BinBytes(format);
        var spectrumBytes = n * binBytes;
        // A long impulse response moves megabytes per block, so the job reuses its working buffers on each thread.
        var scratch = t_convScratch ??= new ConvolutionScratch();
        var historyBytes = (int)partitions * spectrumBytes;
        var histories = ConvolutionScratch.Fit(ref scratch.Histories, (int)channels * historyBytes);
        Span<uint> newest = stackalloc uint[(int)channels];
        Span<uint> written = stackalloc uint[(int)channels];
        var block = ConvolutionScratch.Fit(ref scratch.Block, n).AsSpan(0, n);
        var real = ConvolutionScratch.Fit(ref scratch.Real, n).AsSpan(0, n);
        var imaginary = ConvolutionScratch.Fit(ref scratch.Imaginary, n).AsSpan(0, n);
        Span<byte> entry = stackalloc byte[16];

        // Record this block's spectrum as the newest history partition of each input channel.
        for (var channel = 0u; channel < channels; channel++)
        {
            if (!ctx.TryReadUInt64(historyEntries + (channel * sizeof(ulong)), out var entryAddress) ||
                !ctx.TryReadUInt64(inputBlocks + (channel * sizeof(ulong)), out var blockAddress) ||
                entryAddress == 0 || blockAddress == 0 ||
                !ctx.Memory.TryRead(entryAddress, entry))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var historyBase = BinaryPrimitives.ReadUInt64LittleEndian(entry);
            var state = BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]);
            var filled = (uint)Math.Min(state >> 32, partitions);
            var slot = filled == 0 ? 0u : (uint)((uint)state + 1) % partitions;
            if (historyBase == 0 ||
                !ctx.Memory.TryRead(blockAddress, System.Runtime.InteropServices.MemoryMarshal.AsBytes(block)))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            AcmConvolution.ForwardBlock(block, real, imaginary);
            var history = histories.AsSpan((int)channel * historyBytes, historyBytes);
            if (!ctx.Memory.TryRead(historyBase, history))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var newestSpectrum = history.Slice((int)slot * spectrumBytes, spectrumBytes);
            AcmConvolution.WriteBins(real, imaginary, format, newestSpectrum);
            if (!ctx.Memory.TryWrite(historyBase + (slot * (ulong)spectrumBytes), newestSpectrum))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            filled = Math.Min(filled + 1, partitions);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[8..], ((ulong)filled << 32) | slot);
            if (!ctx.Memory.TryWrite(entryAddress, entry))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            newest[(int)channel] = slot;
            written[(int)channel] = filled;
        }

        Span<byte> impulse = stackalloc byte[0x20];
        Span<byte> output = stackalloc byte[0x18];
        Span<byte> gainBytes = stackalloc byte[sizeof(float)];
        var accReal = ConvolutionScratch.Fit(ref scratch.AccumulatorReal, n).AsSpan(0, n);
        var accImaginary = ConvolutionScratch.Fit(ref scratch.AccumulatorImaginary, n).AsSpan(0, n);
        var hReal = ConvolutionScratch.Fit(ref scratch.ImpulseReal, n).AsSpan(0, n);
        var hImaginary = ConvolutionScratch.Fit(ref scratch.ImpulseImaginary, n).AsSpan(0, n);
        var xReal = ConvolutionScratch.Fit(ref scratch.InputReal, n).AsSpan(0, n);
        var xImaginary = ConvolutionScratch.Fit(ref scratch.InputImaginary, n).AsSpan(0, n);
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
            var impulseEntries = BinaryPrimitives.ReadUInt64LittleEndian(impulse[0x18..]);
            var outputChannels = BinaryPrimitives.ReadUInt32LittleEndian(output[4..]);
            var tails = BinaryPrimitives.ReadUInt64LittleEndian(output[8..]);
            var outputs = BinaryPrimitives.ReadUInt64LittleEndian(output[0x10..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(impulse) != blockSize ||
                BinaryPrimitives.ReadUInt32LittleEndian(output) != blockSize ||
                impulsePartitions == 0 || impulsePartitions > partitions ||
                impulseChannels == 0 || impulseChannels > channels ||
                !AcmConvolution.IsSupportedFormat(impulseFormat) || impulseEntries == 0 ||
                outputChannels == 0 || outputChannels > channels || tails == 0 || outputs == 0)
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
            }

            var impulseSpectrumBytes = n * AcmConvolution.BinBytes(impulseFormat);
            var impulseBytes = ConvolutionScratch.Fit(
                ref scratch.Impulse, (int)impulsePartitions * impulseSpectrumBytes)
                .AsSpan(0, (int)impulsePartitions * impulseSpectrumBytes);
            for (var channel = 0u; channel < outputChannels; channel++)
            {
                // A mono impulse response serves every channel of the shared input.
                var impulseChannel = impulseChannels == 1 ? 0u : channel;
                if (impulseChannel >= impulseChannels ||
                    !ctx.TryReadUInt64(impulseEntries + (impulseChannel * sizeof(ulong)), out var impulseEntry) ||
                    impulseEntry == 0 ||
                    !ctx.TryReadUInt64(impulseEntry, out var impulseBase) || impulseBase == 0 ||
                    !ctx.Memory.TryRead(impulseBase, impulseBytes) ||
                    !ctx.TryReadUInt64(tails + (channel * sizeof(ulong)), out var tailAddress) ||
                    !ctx.TryReadUInt64(outputs + (channel * sizeof(ulong)), out var outputBlock) ||
                    tailAddress == 0 || outputBlock == 0 ||
                    !ctx.Memory.TryRead(tailAddress, System.Runtime.InteropServices.MemoryMarshal.AsBytes(tail)))
                {
                    return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                accReal.Clear();
                accImaginary.Clear();
                var history = histories.AsSpan((int)channel * historyBytes, historyBytes);
                for (var partition = 0u; partition < Math.Min(impulsePartitions, written[(int)channel]); partition++)
                {
                    var slot = (int)((newest[(int)channel] + partitions - partition) % partitions);
                    AcmConvolution.ReadBins(
                        history.Slice(slot * spectrumBytes, spectrumBytes), format, xReal, xImaginary);
                    AcmConvolution.ReadBins(
                        impulseBytes.Slice((int)partition * impulseSpectrumBytes, impulseSpectrumBytes),
                        impulseFormat,
                        hReal,
                        hImaginary);
                    if (!AcmConvolution.IsFiniteSpectrum(hReal, hImaginary))
                    {
                        // Keep the valid prefix of the filter. Data beyond a malformed partition cannot be
                        // trusted, and a NaN in the accumulator would also persist in the next block's tail.
                        if (Interlocked.Exchange(ref _invalidReverbSpectrumReported, 1) == 0)
                        {
                            Console.Error.WriteLine(
                                $"[LOADER][WARN] ACM reverb filter 0x{impulseAddress:X16}, channel {impulseChannel}, " +
                                $"partition {partition + 1}/{impulsePartitions} has non-finite coefficients. " +
                                "Using the preceding partitions.");
                        }

                        break;
                    }

                    AcmConvolution.MultiplyAccumulate(
                        xReal, xImaginary, hReal, hImaginary, accReal, accImaginary);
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

        return OrbisGen2Result.ORBIS_GEN2_OK;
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
        public float[] AccumulatorReal = [];
        public float[] AccumulatorImaginary = [];
        public float[] ImpulseReal = [];
        public float[] ImpulseImaginary = [];
        public float[] InputReal = [];
        public float[] InputImaginary = [];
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
