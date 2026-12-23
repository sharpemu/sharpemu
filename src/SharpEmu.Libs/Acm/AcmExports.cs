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
    private static int _reverbBatchFaults;
    private static readonly ConcurrentDictionary<ulong, List<ReverbJob>> StagedReverbJobs = new();
    private static readonly ConcurrentDictionary<uint, ReverbBatch> StartedReverbBatches = new();
    private static readonly BlockingCollection<ReverbBatch> ReverbBatchQueue = new(new ConcurrentQueue<ReverbBatch>());
    private static readonly Lazy<Thread> ReverbBatchThread = new(() =>
    {
        var thread = new Thread(RunReverbBatches)
        {
            IsBackground = true,
            Name = "SharpEmu ACM",
            Priority = ThreadPriority.AboveNormal,
        };
        thread.Start();
        return thread;
    });

    private sealed record ReverbJob(ulong InputAddress, ulong[] ImpulseAddresses, ulong[] OutputAddresses, float[] Gains);

    private sealed class ReverbBatch(List<ReverbJob> jobs, ICpuMemory memory, Generation generation)
    {
        public List<ReverbJob> Jobs { get; } = jobs;
        public ICpuMemory Memory { get; } = memory;
        public Generation Generation { get; } = generation;
        public ManualResetEventSlim Done { get; } = new(false);
        public OrbisGen2Result Result = OrbisGen2Result.ORBIS_GEN2_OK;
        public int Claimed;
    }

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

        return CompleteBatchStart(ctx, context, 1, errorAddress, batchAddress, TakeStagedReverbJobs([commandsAddress]));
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

        var buffers = new List<ulong>();
        for (var index = 0u; infoArrayAddress != 0 && index < Math.Clamp(infoCount, 1u, 64u); index++)
        {
            if (ctx.TryReadUInt64(infoArrayAddress + (index * sizeof(ulong)), out var infoAddress) &&
                TryGetBatchBuffer(ctx, infoAddress, out var buffer))
            {
                buffers.Add(buffer);
            }
        }

        return CompleteBatchStart(ctx, context, infoCount, errorAddress, batchAddress, TakeStagedReverbJobs(buffers));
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

        if (StartedReverbBatches.TryGetValue(batch, out var started))
        {
            foreach (var (_, earlier) in StartedReverbBatches
                         .Where(entry => entry.Key < batch && !entry.Value.Done.IsSet)
                         .OrderBy(entry => entry.Key)
                         .ToArray())
            {
                if (!TryRunReverbBatch(earlier))
                {
                    earlier.Done.Wait();
                }
            }

            if (!TryRunReverbBatch(started))
            {
                started.Done.Wait();
            }

            StartedReverbBatches.TryRemove(batch, out _);
            if (started.Result != OrbisGen2Result.ORBIS_GEN2_OK)
            {
                return ctx.SetReturn(started.Result);
            }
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
        var result = TryReadReverbJob(
            ctx,
            ctx[CpuRegister.Rdx],
            unchecked((uint)ctx[CpuRegister.Rcx]),
            ctx[CpuRegister.R8],
            ctx[CpuRegister.R9],
            ReadStackArg64(ctx, 0),
            out var job);
        if (result != OrbisGen2Result.ORBIS_GEN2_OK)
        {
            return ctx.SetReturn(result);
        }

        if (TryGetBatchBuffer(ctx, ctx[CpuRegister.Rdi], out var buffer))
        {
            result = CheckConvReverbSharedInput(ctx, job);
            if (result == OrbisGen2Result.ORBIS_GEN2_OK)
            {
                var jobs = StagedReverbJobs.GetOrAdd(buffer, static _ => []);
                lock (jobs)
                {
                    jobs.Add(job);
                }
            }
        }
        else
        {
            result = RunConvReverbSharedInput(ctx, job);
        }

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
    private static OrbisGen2Result RunConvReverbSharedInput(CpuContext ctx, ReverbJob job)
    {
        Span<byte> input = stackalloc byte[0x28];
        var inputAddress = job.InputAddress;

        if (!ctx.Memory.TryRead(inputAddress, input))
        {
            return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (!IsValidReverbInput(input))
        {
            return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var blockSize = BinaryPrimitives.ReadUInt32LittleEndian(input);
        var partitions = BinaryPrimitives.ReadUInt32LittleEndian(input[4..]);
        var channels = BinaryPrimitives.ReadUInt32LittleEndian(input[8..]);
        var format = BinaryPrimitives.ReadUInt32LittleEndian(input[12..]);
        var currentBlock = BinaryPrimitives.ReadUInt32LittleEndian(input[0x10..]);
        var availableBlocks = BinaryPrimitives.ReadUInt32LittleEndian(input[0x14..]);
        var historyEntries = BinaryPrimitives.ReadUInt64LittleEndian(input[0x18..]);
        var inputBlocks = BinaryPrimitives.ReadUInt64LittleEndian(input[0x20..]);
        var n = (int)blockSize;
        var newestBlock = (availableBlocks == 0 || currentBlock == 0 ? partitions : currentBlock) - 1;
        var validBlocks = Math.Min(availableBlocks + 1, partitions);
        // A long impulse response moves megabytes per block, so the job reuses its working buffers on each thread.
        var scratch = t_convScratch ??= new ConvolutionScratch();
        var block = ConvolutionScratch.Fit(ref scratch.Block, n).AsSpan(0, n);
        var real = ConvolutionScratch.Fit(ref scratch.Real, n).AsSpan(0, n);
        var imaginary = ConvolutionScratch.Fit(ref scratch.Imaginary, n).AsSpan(0, n);
        Span<ulong> historyBases = stackalloc ulong[(int)channels];
        Span<ulong> blockAddresses = stackalloc ulong[(int)channels];
        for (var channel = 0u; channel < channels; channel++)
        {
            if (!ctx.TryReadUInt64(historyEntries + (channel * sizeof(ulong)), out var entryAddress) ||
                !ctx.TryReadUInt64(inputBlocks + (channel * sizeof(ulong)), out blockAddresses[(int)channel]) ||
                entryAddress == 0 || blockAddresses[(int)channel] == 0 ||
                !ctx.TryReadUInt64(entryAddress, out historyBases[(int)channel]) || historyBases[(int)channel] == 0)
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        var shadow = GetHistoryShadow(ctx, inputAddress, blockSize, partitions, format, historyBases, scratch);
        if (shadow is null)
        {
            return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        lock (shadow)
        {
            return RunConvReverbWithShadow(
                ctx, job, input, shadow, blockAddresses, newestBlock, validBlocks, scratch, block, real, imaginary);
        }
    }

    private static OrbisGen2Result RunConvReverbWithShadow(
        CpuContext ctx,
        ReverbJob job,
        Span<byte> input,
        HistoryShadow shadow,
        ReadOnlySpan<ulong> blockAddresses,
        uint newestBlock,
        uint validBlocks,
        ConvolutionScratch scratch,
        Span<float> block,
        Span<float> real,
        Span<float> imaginary)
    {
        var blockSize = shadow.BlockSize;
        var partitions = shadow.Partitions;
        var channels = shadow.Channels;
        var format = shadow.Format;
        var n = (int)blockSize;
        var spectrumBytes = n * AcmConvolution.BinBytes(format);
        var newestSpectrum = ConvolutionScratch.Fit(ref scratch.Histories, spectrumBytes).AsSpan(0, spectrumBytes);
        for (var channel = 0; channel < (int)channels; channel++)
        {
            if (!ctx.Memory.TryRead(blockAddresses[channel], System.Runtime.InteropServices.MemoryMarshal.AsBytes(block)))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            AcmConvolution.ForwardBlock(block, real, imaginary);
            AcmConvolution.WriteBins(real, imaginary, format, newestSpectrum);
            if (!ctx.Memory.TryWrite(shadow.Bases[channel] + (newestBlock * (ulong)spectrumBytes), newestSpectrum))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            AcmConvolution.ConvertBins(newestSpectrum, format, shadow.Slot(channel, (int)newestBlock));
        }

        Span<byte> impulse = stackalloc byte[0x20];
        Span<byte> output = stackalloc byte[0x18];
        Span<byte> impulseEntry = stackalloc byte[0x10];
        FilterSpectra? lastFilter = null;
        var accumulator = ConvolutionScratch.Fit(ref scratch.Accumulator, n * 2).AsSpan(0, n * 2);
        var accReal = ConvolutionScratch.Fit(ref scratch.AccumulatorReal, n).AsSpan(0, n);
        var accImaginary = ConvolutionScratch.Fit(ref scratch.AccumulatorImaginary, n).AsSpan(0, n);
        var samples = ConvolutionScratch.Fit(ref scratch.Samples, n * 2).AsSpan(0, n * 2);
        var tail = ConvolutionScratch.Fit(ref scratch.Tail, n).AsSpan(0, n);
        for (var index = 0; index < job.ImpulseAddresses.Length; index++)
        {
            var impulseAddress = job.ImpulseAddresses[index];
            if (!ctx.Memory.TryRead(impulseAddress, impulse) ||
                !ctx.Memory.TryRead(job.OutputAddresses[index], output))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            var gain = job.Gains[index];

            var impulsePartitions = BinaryPrimitives.ReadUInt32LittleEndian(impulse[4..]);
            var impulseChannels = BinaryPrimitives.ReadUInt32LittleEndian(impulse[8..]);
            var impulseFormat = BinaryPrimitives.ReadUInt32LittleEndian(impulse[12..]);
            var impulseGains = BinaryPrimitives.ReadUInt64LittleEndian(impulse[0x10..]);
            var impulseEntries = BinaryPrimitives.ReadUInt64LittleEndian(impulse[0x18..]);
            var outputChannels = BinaryPrimitives.ReadUInt32LittleEndian(output[4..]);
            var tails = BinaryPrimitives.ReadUInt64LittleEndian(output[8..]);
            var outputs = BinaryPrimitives.ReadUInt64LittleEndian(output[0x10..]);
            if (!IsValidReverbOutput(impulse, output, blockSize, channels))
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

            var filterPartitions = (int)impulsePartitions;
            var partitionBytes = ConvolutionScratch.Fit(ref scratch.PartitionBytes, filterPartitions)
                .AsSpan(0, filterPartitions);
            var sizeRecords = ConvolutionScratch.Fit(ref scratch.PartitionSizeRecords, filterPartitions * sizeof(uint))
                .AsSpan(0, filterPartitions * sizeof(uint));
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
                for (var partition = 0; partition < filterPartitions; partition++)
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

                var filter = lastFilter is { } previous && previous.Address == impulseBase &&
                    previous.Matches(impulseFormat, partitionBytes)
                    ? previous
                    : GetFilterSpectra(ctx, impulseBase, impulseFormat, partitionBytes, (int)filterByteCount);
                if (filter is null)
                {
                    return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                lastFilter = filter;
                accumulator.Clear();
                for (var partition = 0; partition < partitionsToMix; partition++)
                {
                    var partitionGain = partitionGains[partition];
                    if (!float.IsFinite(partitionGain) || (partitionGain != 0 && filter.NonFinite[partition]))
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

                    var values = partitionBytes[partition] * 2 / impulseBinBytes;
                    if (partitionGain == 0 || values == 0)
                    {
                        continue;
                    }

                    var slot = (int)((newestBlock + (uint)partition) % partitions);
                    AcmConvolution.MultiplyAccumulate(
                        shadow.Slot((int)inputChannel, slot)[..values],
                        filter.Spectra.AsSpan(filter.Offsets[partition], values),
                        partitionGain,
                        accumulator[..values]);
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
        return ctx.Memory.TryWrite(job.InputAddress + 0x10, input[0x10..0x18])
            ? OrbisGen2Result.ORBIS_GEN2_OK
            : OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    private sealed class HistoryShadow(uint blockSize, uint partitions, uint format, ulong[] bases)
    {
        public uint BlockSize { get; } = blockSize;
        public uint Partitions { get; } = partitions;
        public uint Channels { get; } = (uint)bases.Length;
        public uint Format { get; } = format;
        public ulong[] Bases { get; } = bases;
        public float[] Spectra { get; } = new float[bases.Length * (long)partitions * blockSize * 2];

        public Span<float> Slot(int channel, int slot) =>
            Spectra.AsSpan((int)((((long)channel * Partitions) + slot) * BlockSize * 2), (int)BlockSize * 2);

        public bool Matches(uint blockSize, uint partitions, uint format, ReadOnlySpan<ulong> bases) =>
            BlockSize == blockSize && Partitions == partitions && Format == format && Bases.AsSpan().SequenceEqual(bases);
    }

    private sealed class FilterSpectra(ulong address, uint format, int[] partitionBytes, byte[] raw)
    {
        public ulong Address { get; } = address;
        public uint Format { get; } = format;
        public int[] PartitionBytes { get; } = partitionBytes;
        public byte[] Raw { get; } = raw;
        public float[] Spectra { get; } = new float[raw.Length * 2 / AcmConvolution.BinBytes(format)];
        public int[] Offsets { get; } = new int[partitionBytes.Length];
        public bool[] NonFinite { get; } = new bool[partitionBytes.Length];
        public long Bytes => Raw.Length + ((long)Spectra.Length * sizeof(float)) + (PartitionBytes.Length * 9L);

        public bool Matches(uint format, ReadOnlySpan<int> partitionBytes) =>
            Format == format && PartitionBytes.AsSpan().SequenceEqual(partitionBytes);
    }

    private static readonly ConcurrentDictionary<ulong, HistoryShadow> HistoryShadows = new();
    // Bounded by size: a title can run more filters in a block than any small entry count, and a cache emptied within a
    // block misses on every filter of the next one.
    private const long MaxFilterCacheBytes = 128L << 20;
    private static readonly ConcurrentDictionary<ulong, FilterSpectra> FilterCaches = new();
    private static long _filterCacheBytes;
    internal static int CachedFilterCount => FilterCaches.Count;

    private static HistoryShadow? GetHistoryShadow(
        CpuContext ctx,
        ulong inputAddress,
        uint blockSize,
        uint partitions,
        uint format,
        ReadOnlySpan<ulong> historyBases,
        ConvolutionScratch scratch)
    {
        if (HistoryShadows.TryGetValue(inputAddress, out var shadow) &&
            shadow.Matches(blockSize, partitions, format, historyBases))
        {
            return shadow;
        }

        shadow = new HistoryShadow(blockSize, partitions, format, historyBases.ToArray());
        var historyBytes = (int)(partitions * blockSize * (uint)AcmConvolution.BinBytes(format));
        var history = ConvolutionScratch.Fit(ref scratch.Histories, historyBytes).AsSpan(0, historyBytes);
        for (var channel = 0; channel < historyBases.Length; channel++)
        {
            if (!ctx.Memory.TryRead(historyBases[channel], history))
            {
                return null;
            }

            AcmConvolution.ConvertBins(
                history,
                format,
                shadow.Spectra.AsSpan(channel * (int)(partitions * blockSize * 2), (int)(partitions * blockSize * 2)));
        }

        if (HistoryShadows.Count >= 32)
        {
            HistoryShadows.Clear();
        }

        HistoryShadows[inputAddress] = shadow;
        return shadow;
    }

    private static FilterSpectra? GetFilterSpectra(
        CpuContext ctx,
        ulong address,
        uint format,
        ReadOnlySpan<int> partitionBytes,
        int byteCount)
    {
        if (FilterCaches.TryGetValue(address, out var cached) && cached.Matches(format, partitionBytes) &&
            ctx.Memory.TryCompare(address, cached.Raw, out var equal) && equal)
        {
            return cached;
        }

        var raw = new byte[byteCount];
        if (!ctx.Memory.TryRead(address, raw))
        {
            return null;
        }

        var filter = new FilterSpectra(address, format, partitionBytes.ToArray(), raw);
        AcmConvolution.ConvertBins(raw, format, filter.Spectra);
        var binBytes = AcmConvolution.BinBytes(format);
        var byteOffset = 0;
        for (var partition = 0; partition < partitionBytes.Length; partition++)
        {
            filter.Offsets[partition] = byteOffset * 2 / binBytes;
            filter.NonFinite[partition] = !AcmConvolution.IsFiniteSpectrum(
                raw.AsSpan(byteOffset, partitionBytes[partition]), format);
            byteOffset += partitionBytes[partition];
        }

        if (filter.Bytes > MaxFilterCacheBytes)
        {
            return filter;
        }

        lock (FilterCaches)
        {
            if (FilterCaches.TryRemove(address, out var replaced))
            {
                _filterCacheBytes -= replaced.Bytes;
            }

            if (_filterCacheBytes + filter.Bytes > MaxFilterCacheBytes)
            {
                FilterCaches.Clear();
                _filterCacheBytes = 0;
            }

            FilterCaches[address] = filter;
            _filterCacheBytes += filter.Bytes;
        }

        return filter;
    }

    private static bool IsValidReverbInput(ReadOnlySpan<byte> input)
    {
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
            return false;
        }

        var historyBytes = (ulong)partitions * blockSize * (uint)AcmConvolution.BinBytes(format);
        return historyBytes * channels <= (ulong)Array.MaxLength;
    }

    private static bool IsValidReverbOutput(ReadOnlySpan<byte> impulse, ReadOnlySpan<byte> output, uint blockSize, uint channels)
    {
        var impulsePartitions = BinaryPrimitives.ReadUInt32LittleEndian(impulse[4..]);
        var impulseChannels = BinaryPrimitives.ReadUInt32LittleEndian(impulse[8..]);
        var impulseFormat = BinaryPrimitives.ReadUInt32LittleEndian(impulse[12..]);
        var impulseEntries = BinaryPrimitives.ReadUInt64LittleEndian(impulse[0x18..]);
        var outputChannels = BinaryPrimitives.ReadUInt32LittleEndian(output[4..]);
        var tails = BinaryPrimitives.ReadUInt64LittleEndian(output[8..]);
        var outputs = BinaryPrimitives.ReadUInt64LittleEndian(output[0x10..]);
        return BinaryPrimitives.ReadUInt32LittleEndian(impulse) == blockSize &&
            BinaryPrimitives.ReadUInt32LittleEndian(output) == blockSize &&
            impulsePartitions is not (0 or > 65536) && impulseChannels is not (0 or > 64) &&
            (impulseChannels == channels || impulseChannels == 1 || channels == 1) &&
            AcmConvolution.IsSupportedFormat(impulseFormat) && impulseEntries != 0 &&
            outputChannels == Math.Max(channels, impulseChannels) && tails != 0 && outputs != 0;
    }

    private static OrbisGen2Result TryReadReverbJob(
        CpuContext ctx,
        ulong inputAddress,
        uint outputCount,
        ulong impulseDescriptors,
        ulong gains,
        ulong outputDescriptors,
        out ReverbJob job)
    {
        job = new ReverbJob(inputAddress, [], [], []);
        if (inputAddress == 0 || outputCount == 0 || impulseDescriptors == 0 || outputDescriptors == 0)
        {
            return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var count = (int)Math.Min(outputCount, 64u);
        var impulseAddresses = new ulong[count];
        var outputAddresses = new ulong[count];
        var outputGains = new float[count];
        Span<byte> gainBytes = stackalloc byte[sizeof(float)];
        for (var index = 0; index < count; index++)
        {
            if (!ctx.TryReadUInt64(impulseDescriptors + ((ulong)index * sizeof(ulong)), out impulseAddresses[index]) ||
                !ctx.TryReadUInt64(outputDescriptors + ((ulong)index * sizeof(ulong)), out outputAddresses[index]) ||
                impulseAddresses[index] == 0 || outputAddresses[index] == 0)
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            outputGains[index] = 1f;
            if (gains != 0)
            {
                if (!ctx.Memory.TryRead(gains + ((ulong)index * sizeof(float)), gainBytes))
                {
                    return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
                }

                outputGains[index] = BinaryPrimitives.ReadSingleLittleEndian(gainBytes);
            }
        }

        job = new ReverbJob(inputAddress, impulseAddresses, outputAddresses, outputGains);
        return OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static OrbisGen2Result CheckConvReverbSharedInput(CpuContext ctx, ReverbJob job)
    {
        Span<byte> input = stackalloc byte[0x28];
        Span<byte> impulse = stackalloc byte[0x20];
        Span<byte> output = stackalloc byte[0x18];
        if (!ctx.Memory.TryRead(job.InputAddress, input))
        {
            return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (!IsValidReverbInput(input))
        {
            return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var blockSize = BinaryPrimitives.ReadUInt32LittleEndian(input);
        var channels = BinaryPrimitives.ReadUInt32LittleEndian(input[8..]);
        for (var index = 0; index < job.ImpulseAddresses.Length; index++)
        {
            if (!ctx.Memory.TryRead(job.ImpulseAddresses[index], impulse) ||
                !ctx.Memory.TryRead(job.OutputAddresses[index], output))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (!IsValidReverbOutput(impulse, output, blockSize, channels))
            {
                return OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
            }
        }

        return OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static bool TryGetBatchBuffer(CpuContext ctx, ulong infoAddress, out ulong buffer)
    {
        buffer = 0;
        return infoAddress != 0 && ctx.TryReadUInt64(infoAddress, out buffer) && buffer != 0;
    }

    private static List<ReverbJob>? TakeStagedReverbJobs(IEnumerable<ulong> buffers)
    {
        List<ReverbJob>? taken = null;
        foreach (var buffer in buffers)
        {
            if (!StagedReverbJobs.TryRemove(buffer, out var jobs))
            {
                continue;
            }

            lock (jobs)
            {
                (taken ??= []).AddRange(jobs);
            }
        }

        return taken;
    }

    private static void RunReverbBatches()
    {
        SharpEmu.HLE.Host.HostLaneReservation.ApplyToGuestThread();
        foreach (var batch in ReverbBatchQueue.GetConsumingEnumerable())
        {
            TryRunReverbBatch(batch);
        }
    }

    private static bool TryRunReverbBatch(ReverbBatch batch)
    {
        if (Interlocked.Exchange(ref batch.Claimed, 1) != 0)
        {
            return false;
        }

        try
        {
            var context = new CpuContext(batch.Memory, batch.Generation);
            foreach (var job in batch.Jobs)
            {
                var result = RunConvReverbSharedInput(context, job);
                if (result != OrbisGen2Result.ORBIS_GEN2_OK && batch.Result == OrbisGen2Result.ORBIS_GEN2_OK)
                {
                    batch.Result = result;
                }
            }
        }
        catch (Exception exception)
        {
            batch.Result = OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            if (Interlocked.Increment(ref _reverbBatchFaults) <= 8)
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARN] ACM reverb batch failed: {exception.GetType().Name}: {exception.Message}");
            }
        }
        finally
        {
            batch.Done.Set();
        }

        return true;
    }

    [ThreadStatic]
    private static ConvolutionScratch? t_convScratch;

    private sealed class ConvolutionScratch
    {
        public byte[] Histories = [];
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
        StagedReverbJobs.Clear();
        StartedReverbBatches.Clear();
        HistoryShadows.Clear();
        lock (FilterCaches)
        {
            FilterCaches.Clear();
            _filterCacheBytes = 0;
        }

        Interlocked.Exchange(ref _nextContextHandle, 0);
        Interlocked.Exchange(ref _nextBatchHandle, 0);
    }

    private static int CompleteBatchStart(
        CpuContext ctx,
        uint context,
        uint infoCount,
        ulong errorAddress,
        ulong batchAddress,
        List<ReverbJob>? reverbJobs)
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
        if (reverbJobs is not null)
        {
            if (StartedReverbBatches.Count > 256)
            {
                foreach (var (id, finished) in StartedReverbBatches)
                {
                    if (finished.Done.IsSet)
                    {
                        StartedReverbBatches.TryRemove(id, out _);
                    }
                }
            }

            var started = new ReverbBatch(reverbJobs, ctx.Memory, ctx.TargetGeneration);
            StartedReverbBatches[batch] = started;
            _ = ReverbBatchThread.Value;
            ReverbBatchQueue.Add(started);
        }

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
