// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using LibAtrac9;
using SharpEmu.HLE;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading;

namespace SharpEmu.Libs.Audio;

public static class AjmExports
{
    private const int OrbisAjmErrorInvalidContext = unchecked((int)0x80930002);
    private const int OrbisAjmErrorInvalidInstance = unchecked((int)0x80930003);
    private const int OrbisAjmErrorInvalidParameter = unchecked((int)0x80930005);
    private const int OrbisAjmErrorOutOfResources = unchecked((int)0x80930007);
    private const int OrbisAjmErrorCodecAlreadyRegistered = unchecked((int)0x80930009);
    private const int OrbisAjmErrorCodecNotRegistered = unchecked((int)0x8093000A);
    private const int OrbisAjmErrorJobCreation = unchecked((int)0x80930012);
    public const uint Atrac9CodecType = 1;
    private const uint OpusCodecType = 24;
    // instanceId packs codecType into the high bits and the instance slot
    // into the low InstanceIdSlotBits bits (see AjmInstanceCreate's
    // `(codecType << InstanceIdSlotBits) | instanceSlot` and the
    // `& InstanceIdSlotMask` unpacks in AjmInstanceDestroy/GetError).
    private const int InstanceIdSlotBits = 14;
    private const uint InstanceIdSlotMask = (1u << InstanceIdSlotBits) - 1;
    // Registration is pure bookkeeping (a HashSet.Add), so the only real
    // constraint is that codecType must not overflow the 32-bit instanceId
    // once shifted left by InstanceIdSlotBits -- not any hardcoded list of
    // known Sony codec ids, which a retail title's Gen5 codec type (e.g. 24)
    // can legitimately fall outside of.
    private const uint MaxCodecType = 1u << (32 - InstanceIdSlotBits);
    private const int MaxInstanceIndex = 0x2FFF;
    private const int MaxDecodeBufferBytes = 64 * 1024 * 1024;

    // AjmJobFlags: version:3, codec:8, run_flags:2, control_flags:3,
    // reserved:29, sideband_flags:3.
    public const ulong AjmJobRunFlagGetCodecInfo = 1UL << 11;
    public const ulong AjmJobRunFlagMultipleFrames = 1UL << 12;
    public const ulong AjmJobSidebandFlagGaplessDecode = 1UL << 45;
    public const ulong AjmJobSidebandFlagFormat = 1UL << 46;
    public const ulong AjmJobSidebandFlagStream = 1UL << 47;

    // AjmBuffer { u8* p_address; u64 size; }
    private const int AjmBufferDescriptorBytes = 16;
    private const int MaxBufferDescriptors = 64;
    private static readonly ConcurrentDictionary<uint, AjmContextState> Contexts = new();
    private static int _nextContextId;
    private static int _nextBatchId;

    // A batch runs its jobs in order on one host thread after sceAjmBatchStart, and sceAjmBatchWait collects it, as with the
    // decoder hardware: a title that starts a batch and waits for it later no longer decodes on the thread that queued it.
    // What a job may read from memory the title reuses after adding it (buffer descriptors, parameters) is read when the job
    // is added; its input bytes are read when the batch starts. Tests that read a job's result as soon as it is added turn this off; the job then runs when it is added.
    internal static bool AsyncBatches = true;
    private const int OrbisAjmErrorInProgress = unchecked((int)0x8093000F);
    private static readonly bool TraceEnabled =
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_AJM"), "1", StringComparison.Ordinal);

    private sealed class RunningBatch(List<Action<CpuContext>> jobs, ICpuMemory memory, Generation generation)
    {
        public List<Action<CpuContext>> Jobs { get; } = jobs;
        public ICpuMemory Memory { get; } = memory;
        public Generation Generation { get; } = generation;
        public ManualResetEventSlim Done { get; } = new(false);
    }

    // A job of a batch being built: what it reads from guest memory when the batch starts, and the work it then runs.
    private delegate Action<CpuContext> StagedJob(CpuContext start);

    private static readonly ConcurrentDictionary<ulong, List<StagedJob>> BuildingBatches = new();
    private static readonly ConcurrentDictionary<uint, RunningBatch> RunningBatches = new();
    private static readonly BlockingCollection<RunningBatch> BatchQueue = new(new ConcurrentQueue<RunningBatch>());
    private static readonly Lazy<Thread> BatchThread = new(() =>
    {
        var thread = new Thread(RunBatches) { IsBackground = true, Name = "SharpEmu AJM", Priority = ThreadPriority.AboveNormal };
        thread.Start();
        return thread;
    });
    private static int _asyncJobFaults;

    // Runs a job's work now, or adds it to the batch being built when that batch runs on the AJM thread.
    private static void RunOrDefer(CpuContext ctx, ulong infoAddress, Action<CpuContext> work) =>
        RunOrDefer(ctx, infoAddress, _ => work);

    // As above, for a job that reads its input from guest memory. The decoder reads a job's input once the batch is
    // started, not when the job is added (adding only writes the batch in the title's memory), and the title may reuse
    // the input buffer once the batch is started: the stage runs on the starting thread, the work on the AJM thread.
    private static void RunOrDefer(CpuContext ctx, ulong infoAddress, StagedJob job)
    {
        if (BuildingBatches.TryGetValue(infoAddress, out var jobs))
        {
            lock (jobs)
            {
                jobs.Add(job);
            }

            return;
        }

        job(ctx)(ctx);
    }

    private static void RunBatches()
    {
        SharpEmu.HLE.Host.HostLaneReservation.ApplyToGuestThread();
        foreach (var batch in BatchQueue.GetConsumingEnumerable())
        {
            var context = new CpuContext(batch.Memory, batch.Generation);
            foreach (var job in batch.Jobs)
            {
                try
                {
                    job(context);
                }
                catch (Exception exception)
                {
                    if (Interlocked.Increment(ref _asyncJobFaults) <= 8)
                    {
                        Console.Error.WriteLine(
                            $"[AJM][WARN] a batch job failed on the AJM thread: {exception.GetType().Name}: {exception.Message}");
                    }
                }
            }

            batch.Done.Set();
        }
    }

    // Instance, codec and memory teardown first waits for the started batches, which may still use them.
    private static void WaitForStartedBatches()
    {
        foreach (var batch in RunningBatches.Values)
        {
            batch.Done.Wait();
        }
    }

    private const uint AjmCodecMp3 = 0;

    private sealed class AjmInstanceState
    {
        public required uint Id { get; init; }

        public required uint Codec { get; init; }

        public required ulong Flags { get; init; }

        /// <summary>Channel ceiling from the instance flags; the decoded stream's
        /// own config decides the actual PCM layout.</summary>
        public required int MaxChannels { get; init; }

        public required Atrac9PcmEncoding Encoding { get; init; }

        public Atrac9DecodeState? Atrac9 { get; init; }

        public AjmMp3Decoder? Mp3 { get; init; }

        public AjmOpusDecoder? Opus { get; init; }

        public bool PreferPcm16
        {
            get
            {
                // AjmInstanceFlags: version:3, channels:4, format:3
                var encoding = (Flags >> 7) & 0x7;
                return encoding is 0 or 1; // S16 / S32 — we emit S16 for both
            }
        }
    }

    private sealed class AjmContextState
    {
        public object Gate { get; } = new();

        public HashSet<uint> RegisteredCodecs { get; } = new();

        public Dictionary<uint, AjmInstanceState> InstancesBySlot { get; } = new();

        public Dictionary<ulong, ulong> RegisteredMemoryPages { get; } = new();

        public int NextInstanceIndex { get; set; }
    }

    public static int AjmInitialize(CpuContext ctx)
    {
        var reservedOrOptions = ctx[CpuRegister.Rdi];
        var outputAddress = ctx[CpuRegister.Rsi];
        // The Gen4 AJM ABI requires a zero reserved argument. Gen5 callers
        // also use this slot for an opaque initialization value (observed as
        // 0x0000000300000000 in a retail title), which the software backend
        // does not need to interpret. Keep the output pointer validation for
        // both generations; only relax the legacy reserved-field check on
        // Gen5.
        if ((ctx.TargetGeneration == Generation.Gen4 && reservedOrOptions != 0) || outputAddress == 0)
        {
            return unchecked((int)0x806A0001);
        }

        var contextId = unchecked((uint)Interlocked.Increment(ref _nextContextId));
        Span<byte> value = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(value, contextId);
        if (!ctx.Memory.TryWrite(outputAddress, value))
        {
            return unchecked((int)0x806A0001);
        }

        Contexts[contextId] = new AjmContextState();
        if (string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_AJM"), "1", StringComparison.Ordinal))
        {
            Console.Error.WriteLine(
                $"[LOADER][TRACE] ajm.initialize reserved_or_options=0x{reservedOrOptions:X16} " +
                $"generation={ctx.TargetGeneration} out=0x{outputAddress:X16} context={contextId}");
        }

        ctx[CpuRegister.Rax] = 0;
        return 0;
    }

    [SysAbiExport(
        Nid = "MHur6qCsUus",
        ExportName = "sceAjmFinalize",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmFinalize(CpuContext ctx)
    {
        WaitForStartedBatches();
        if (!Contexts.TryRemove(unchecked((uint)ctx[CpuRegister.Rdi]), out var state))
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidContext);
        }

        lock (state.Gate)
        {
            foreach (var instance in state.InstancesBySlot.Values)
                instance.Opus?.Dispose();
        }
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "bkRHEYG6lEM",
        ExportName = "sceAjmMemoryRegister",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmMemoryRegister(CpuContext ctx)
    {
        var contextId = unchecked((uint)ctx[CpuRegister.Rdi]);
        var address = ctx[CpuRegister.Rsi];
        var pages = ctx[CpuRegister.Rdx];
        if (!Contexts.TryGetValue(contextId, out var state))
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidContext);
        }

        if (address == 0 || pages == 0)
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }

        // AJM hardware requires explicit registration. SharpEmu decodes from
        // the shared guest address space, so retaining the range is enough.
        lock (state.Gate)
        {
            state.RegisteredMemoryPages[address] = pages;
        }

        Trace($"memory_register context={contextId} address=0x{address:X16} pages={pages}");
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "pIpGiaYkHkM",
        ExportName = "sceAjmMemoryUnregister",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmMemoryUnregister(CpuContext ctx)
    {
        WaitForStartedBatches();
        var contextId = unchecked((uint)ctx[CpuRegister.Rdi]);
        var address = ctx[CpuRegister.Rsi];
        if (!Contexts.TryGetValue(contextId, out var state))
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidContext);
        }

        if (address == 0)
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }

        lock (state.Gate)
        {
            state.RegisteredMemoryPages.Remove(address);
        }

        Trace($"memory_unregister context={contextId} address=0x{address:X16}");
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "Q3dyFuwGn64",
        ExportName = "sceAjmModuleRegister",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmModuleRegister(CpuContext ctx)
    {
        var contextId = unchecked((uint)ctx[CpuRegister.Rdi]);
        var codecType = unchecked((uint)ctx[CpuRegister.Rsi]);
        var reserved = ctx[CpuRegister.Rdx];
        if (codecType >= MaxCodecType || reserved != 0)
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }

        if (!Contexts.TryGetValue(contextId, out var state))
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidContext);
        }

        lock (state.Gate)
        {
            if (!state.RegisteredCodecs.Add(codecType))
            {
                return ctx.SetReturn(OrbisAjmErrorCodecAlreadyRegistered);
            }
        }

        if (string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_AJM"), "1", StringComparison.Ordinal))
        {
            Console.Error.WriteLine(
                $"[LOADER][TRACE] ajm.module_register context={contextId} codec={codecType} reserved={reserved}");
        }

        ctx[CpuRegister.Rax] = 0;
        return 0;
    }

    [SysAbiExport(
        Nid = "AxoDrINp4J8",
        ExportName = "sceAjmInstanceCreate",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmInstanceCreate(CpuContext ctx)
    {
        var contextId = unchecked((uint)ctx[CpuRegister.Rdi]);
        var codecType = unchecked((uint)ctx[CpuRegister.Rsi]);
        var flags = ctx[CpuRegister.Rdx];
        var outputAddress = ctx[CpuRegister.Rcx];
        if (!Contexts.TryGetValue(contextId, out var state))
        {
            return TraceInstanceCreateFailure(ctx, contextId, codecType, flags, OrbisAjmErrorInvalidContext);
        }

        if (codecType >= MaxCodecType || outputAddress == 0)
        {
            return TraceInstanceCreateFailure(ctx, contextId, codecType, flags, OrbisAjmErrorInvalidParameter);
        }

        // AjmInstanceFlags carries a codec id in the high bits plus a low
        // channel/revision word whose exact split is not settled: Demon's Souls
        // creates ATRAC9 voices with low words 1, 2, 4 and 8. Rejecting any of
        // them leaves the title holding SCE_AJM_INSTANCE_INVALID for that voice
        // and it plays silence forever, so nothing here is fatal — the decoded
        // stream's own config is what actually describes the PCM anyway.
        var maxChannels = unchecked((int)(flags & 0xF));
        var encoding = GetPcmEncoding(flags);

        uint instanceId;
        lock (state.Gate)
        {
            if (!state.RegisteredCodecs.Contains(codecType))
            {
                return TraceInstanceCreateFailure(ctx, contextId, codecType, flags, OrbisAjmErrorCodecNotRegistered);
            }

            if (state.InstancesBySlot.Count >= MaxInstanceIndex)
            {
                return TraceInstanceCreateFailure(ctx, contextId, codecType, flags, OrbisAjmErrorOutOfResources);
            }

            var nextInstanceIndex = state.NextInstanceIndex;
            uint instanceSlot;
            do
            {
                nextInstanceIndex = nextInstanceIndex % MaxInstanceIndex + 1;
                instanceSlot = unchecked((uint)nextInstanceIndex);
            }
            while (state.InstancesBySlot.ContainsKey(instanceSlot));

            instanceId = (codecType << InstanceIdSlotBits) | instanceSlot;
            Span<byte> value = stackalloc byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(value, instanceId);
            if (!ctx.Memory.TryWrite(outputAddress, value))
            {
                return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
            }

            state.NextInstanceIndex = nextInstanceIndex;
            state.InstancesBySlot.Add(
                instanceSlot,
                new AjmInstanceState
                {
                    Id = instanceId,
                    Codec = codecType,
                    Flags = flags,
                    MaxChannels = maxChannels,
                    Encoding = encoding,
                    Atrac9 = codecType == Atrac9CodecType ? new Atrac9DecodeState { ConcealsUndecodableSuperframes = true } : null,
                    Mp3 = codecType == AjmCodecMp3 ? new AjmMp3Decoder() : null,
                    Opus = codecType == OpusCodecType ? new AjmOpusDecoder(maxChannels, encoding) : null,
                });
        }

        Trace($"instance_create context={contextId} codec={codecType} flags=0x{flags:X} instance=0x{instanceId:X8}");
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "RbLbuKv8zho",
        ExportName = "sceAjmInstanceDestroy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmInstanceDestroy(CpuContext ctx)
    {
        WaitForStartedBatches();
        var contextId = unchecked((uint)ctx[CpuRegister.Rdi]);
        var instanceId = unchecked((uint)ctx[CpuRegister.Rsi]);
        if (!Contexts.TryGetValue(contextId, out var state))
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidContext);
        }

        var instanceSlot = instanceId & InstanceIdSlotMask;
        lock (state.Gate)
        {
            if (instanceSlot == 0 || !state.InstancesBySlot.Remove(instanceSlot, out var instance))
            {
                return ctx.SetReturn(OrbisAjmErrorInvalidInstance);
            }
            instance.Opus?.Dispose();
        }

        Trace($"instance_destroy context={contextId} instance=0x{instanceId:X8}");
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "Wi7DtlLV+KI",
        ExportName = "sceAjmModuleUnregister",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmModuleUnregister(CpuContext ctx)
    {
        WaitForStartedBatches();
        var contextId = unchecked((uint)ctx[CpuRegister.Rdi]);
        var codecType = unchecked((uint)ctx[CpuRegister.Rsi]);
        if (!Contexts.TryGetValue(contextId, out var state))
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidContext);
        }

        bool removed;
        lock (state.Gate)
        {
            removed = state.RegisteredCodecs.Remove(codecType);
        }

        Trace($"module_unregister context={contextId} codec={codecType} was_registered={removed}");
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "MmpF1XsQiHw",
        ExportName = "sceAjmBatchInitialize",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchInitialize(CpuContext ctx)
    {
        var bufferAddress = ctx[CpuRegister.Rdi];
        var bufferSize = ctx[CpuRegister.Rsi];
        var infoAddress = ctx[CpuRegister.Rdx];
        if (bufferAddress == 0 || infoAddress == 0)
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }

        Span<byte> info = stackalloc byte[AjmBatchInfoBytes];
        info.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(info, bufferAddress);
        BinaryPrimitives.WriteUInt64LittleEndian(info[16..], bufferSize);
        if (!ctx.Memory.TryWrite(infoAddress, info))
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }

        if (AsyncBatches)
        {
            BuildingBatches[infoAddress] = new List<StagedJob>();
        }
        else
        {
            BuildingBatches.TryRemove(infoAddress, out _);
        }

        if (TraceEnabled)
        {
            Trace($"batch_initialize buffer=0x{bufferAddress:X16} size=0x{bufferSize:X} info=0x{infoAddress:X16}");
        }

        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "1t3ixYNXyuc",
        ExportName = "sceAjmDecAt9ParseConfigData",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmDecAt9ParseConfigData(CpuContext ctx)
    {
        var configAddress = ctx[CpuRegister.Rdi];
        var outputAddress = ctx[CpuRegister.Rsi];
        if (configAddress == 0 || outputAddress == 0)
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }

        Span<byte> configData = stackalloc byte[4];
        if (!ctx.Memory.TryRead(configAddress, configData))
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }

        try
        {
            var config = new LibAtrac9.Atrac9Config(configData.ToArray());
            Span<byte> info = stackalloc byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(info[0..], unchecked((uint)config.ChannelCount));
            BinaryPrimitives.WriteUInt32LittleEndian(info[4..], unchecked((uint)config.SampleRate));
            BinaryPrimitives.WriteUInt32LittleEndian(info[8..], unchecked((uint)config.FrameSamples));
            BinaryPrimitives.WriteUInt32LittleEndian(info[12..], unchecked((uint)config.SuperframeSamples));
            BinaryPrimitives.WriteUInt32LittleEndian(info[16..], unchecked((uint)config.SuperframeBytes));
            return ctx.SetReturn(
                ctx.Memory.TryWrite(outputAddress, info)
                    ? 0
                    : OrbisAjmErrorInvalidParameter);
        }
        catch (InvalidDataException)
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }
    }

    private static readonly int[] Mp3BitratesV1L3 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mp3BitratesV1L2 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384];
    private static readonly int[] Mp3BitratesV1L1 = [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448];
    private static readonly int[] Mp3BitratesV2L1 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256];
    private static readonly int[] Mp3BitratesV2L23 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private static readonly int[] Mp3SampleRatesV1 = [44100, 48000, 32000];

    // sceAjmDecMp3ParseFrame(const u8* frame, u32 size, int parseOfl, SceAjmDecMp3ParseFrame* out)
    // out (40 bytes, Horizon Zero Dawn Remastered puts its stack canary right after it):
    //   u64 frameSize, u32 channels, u32 samplesPerChannel, u32 bitrate, u32 sampleRate,
    //   u32 encoderDelay, u32 frameCount, u32 totalSamples, u32 oflType.
    [SysAbiExport(
        Nid = "eDFeTyi+G3Y",
        ExportName = "sceAjmDecMp3ParseFrame",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmDecMp3ParseFrame(CpuContext ctx)
    {
        var frameAddress = ctx[CpuRegister.Rdi];
        var streamSize = (uint)ctx[CpuRegister.Rsi];
        var parseOfl = (int)ctx[CpuRegister.Rdx] != 0;
        var outputAddress = ctx[CpuRegister.Rcx];
        if (frameAddress == 0 || outputAddress == 0 || streamSize < 4)
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }

        var readSize = (int)Math.Min(streamSize, 256u);
        Span<byte> data = stackalloc byte[256];
        data = data[..readSize];
        if (!ctx.Memory.TryRead(frameAddress, data) ||
            !TryParseMp3Frame(data, parseOfl, out var info))
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }

        Span<byte> output = stackalloc byte[40];
        output.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(output[0..], info.FrameSize);
        BinaryPrimitives.WriteUInt32LittleEndian(output[8..], info.Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(output[12..], info.SamplesPerChannel);
        BinaryPrimitives.WriteUInt32LittleEndian(output[16..], info.Bitrate);
        BinaryPrimitives.WriteUInt32LittleEndian(output[20..], info.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(output[24..], info.EncoderDelay);
        BinaryPrimitives.WriteUInt32LittleEndian(output[28..], info.FrameCount);
        BinaryPrimitives.WriteUInt32LittleEndian(output[32..], info.TotalSamples);
        BinaryPrimitives.WriteUInt32LittleEndian(output[36..], info.OflType);
        return ctx.SetReturn(ctx.Memory.TryWrite(outputAddress, output) ? 0 : OrbisAjmErrorInvalidParameter);
    }

    internal readonly record struct Mp3FrameInfo(
        uint FrameSize, uint Channels, uint SamplesPerChannel, uint Bitrate, uint SampleRate,
        uint EncoderDelay, uint FrameCount, uint TotalSamples, uint OflType);

    internal static bool TryParseMp3Frame(ReadOnlySpan<byte> data, bool parseOfl, out Mp3FrameInfo info)
    {
        info = default;
        if (data.Length < 4)
            return false;
        var header = BinaryPrimitives.ReadUInt32BigEndian(data);
        if ((header & 0xFFE00000u) != 0xFFE00000u)
            return false;
        var version = (int)((header >> 19) & 3); // 3 = MPEG1, 2 = MPEG2, 0 = MPEG2.5
        var layer = (int)((header >> 17) & 3);   // 3 = I, 2 = II, 1 = III
        var bitrateIndex = (int)((header >> 12) & 0xF);
        var rateIndex = (int)((header >> 10) & 3);
        var padding = (int)((header >> 9) & 1);
        var mono = ((header >> 6) & 3) == 3;
        if (version == 1 || layer == 0 || bitrateIndex is 0 or 15 || rateIndex == 3)
            return false;

        var mpeg1 = version == 3;
        var sampleRate = Mp3SampleRatesV1[rateIndex] >> (mpeg1 ? 0 : version == 2 ? 1 : 2);
        var bitrateTable = layer switch
        {
            3 => mpeg1 ? Mp3BitratesV1L1 : Mp3BitratesV2L1,
            2 => mpeg1 ? Mp3BitratesV1L2 : Mp3BitratesV2L23,
            _ => mpeg1 ? Mp3BitratesV1L3 : Mp3BitratesV2L23,
        };
        var bitrate = bitrateTable[bitrateIndex] * 1000;
        var samples = layer == 3 ? 384 : layer == 2 || mpeg1 ? 1152 : 576;
        var frameSize = layer == 3
            ? (12 * bitrate / sampleRate + padding) * 4
            : samples / 8 * bitrate / sampleRate + padding;

        uint encoderDelay = 0, encoderPadding = 0, frameCount = 0, oflType = 0;
        if (parseOfl && layer == 1)
        {
            var sideInfo = mpeg1 ? (mono ? 17 : 32) : (mono ? 9 : 17);
            var xing = 4 + sideInfo;
            if (data.Length >= xing + 8 &&
                (data.Slice(xing, 4).SequenceEqual("Xing"u8) || data.Slice(xing, 4).SequenceEqual("Info"u8)))
            {
                oflType = 1;
                var flags = BinaryPrimitives.ReadUInt32BigEndian(data[(xing + 4)..]);
                var cursor = xing + 8;
                if ((flags & 1) != 0 && data.Length >= cursor + 4)
                {
                    frameCount = BinaryPrimitives.ReadUInt32BigEndian(data[cursor..]);
                    cursor += 4;
                }
                if ((flags & 2) != 0) cursor += 4;
                if ((flags & 4) != 0) cursor += 100;
                if ((flags & 8) != 0) cursor += 4;
                // LAME extension: 9-byte encoder string, then delay/padding 12+12 bits at +21.
                if (data.Length >= cursor + 24 && data.Slice(cursor, 4).SequenceEqual("LAME"u8))
                {
                    encoderDelay = (uint)((data[cursor + 21] << 4) | (data[cursor + 22] >> 4));
                    encoderPadding = (uint)(((data[cursor + 22] & 0xF) << 8) | data[cursor + 23]);
                }
            }
            else if (data.Length >= 4 + 32 + 18 && data.Slice(4 + 32, 4).SequenceEqual("VBRI"u8))
            {
                oflType = 2;
                encoderDelay = BinaryPrimitives.ReadUInt16BigEndian(data[(4 + 32 + 6)..]);
                frameCount = BinaryPrimitives.ReadUInt32BigEndian(data[(4 + 32 + 14)..]);
            }
        }

        var totalSamples = (ulong)frameCount * (uint)samples;
        totalSamples = totalSamples > encoderDelay + encoderPadding ? totalSamples - encoderDelay - encoderPadding : 0;
        info = new Mp3FrameInfo((uint)frameSize, mono ? 1u : 2u, (uint)samples, (uint)bitrate,
            (uint)sampleRate, encoderDelay, frameCount, (uint)Math.Min(totalSamples, uint.MaxValue), oflType);
        return true;
    }

    [SysAbiExport(
        Nid = "ezM2OhNxzck",
        ExportName = "sceAjmBatchJobInitialize",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobInitialize(CpuContext ctx)
    {
        var infoAddress = ctx[CpuRegister.Rdi];
        var instanceId = unchecked((uint)ctx[CpuRegister.Rsi]);
        var parametersAddress = ctx[CpuRegister.Rdx];
        var parametersSize = ctx[CpuRegister.Rcx];
        var resultAddress = ctx[CpuRegister.R8];

        if (!TryAppendBatchJob(ctx, infoAddress, AjmJobControlSize))
        {
            return ctx.SetReturn(OrbisAjmErrorJobCreation);
        }

        byte[]? parameters = null;
        if (parametersAddress != 0 && parametersSize >= 4)
        {
            var read = new byte[parametersSize >= 12 ? 12 : 4];
            if (ctx.Memory.TryRead(parametersAddress, read))
            {
                parameters = read;
            }
        }

        RunOrDefer(ctx, infoAddress, c =>
        {
            var status = Atrac9DecodeState.ResultInvalidParameter;
            if (TryGetInstance(instanceId, out var instance))
            {
                if (instance.Opus is not null)
                {
                    status = instance.Opus.Initialize(parameters);
                }
                else if (instance.Codec != Atrac9CodecType)
                {
                    status = 0;
                }
                else if (instance.Atrac9 is not null &&
                         parameters is { Length: >= 4 } &&
                         instance.Atrac9.TryInitialize(parameters.AsSpan(0, 4)))
                {
                    status = 0;
                }
            }

            WriteBasicResult(c, resultAddress, status);
            if (TraceEnabled)
            {
                Trace(
                    $"batch_job_initialize instance=0x{instanceId:X8} params=0x{parametersAddress:X16}+0x{parametersSize:X} status=0x{status:X8}");
            }
        });
        return ctx.SetReturn(0);
    }

    /// <summary>
    /// Enqueues a control job on an instance. Flag bits 13-15 select Reset (bit 13)
    /// and Initialize (bit 14); the sideband input carries the codec configuration
    /// and the sideband output starts with the basic result the guest polls.
    /// </summary>
    [SysAbiExport(
        Nid = "7FZsbyVRM4U",
        ExportName = "sceAjmBatchJobControl",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobControl(CpuContext ctx)
    {
        var infoAddress = ctx[CpuRegister.Rdi];
        var instanceId = unchecked((uint)ctx[CpuRegister.Rsi]);
        var flags = ctx[CpuRegister.Rdx];
        var inputAddress = ctx[CpuRegister.Rcx];
        var inputSize = ctx[CpuRegister.R8];
        var outputAddress = ctx[CpuRegister.R9];
        var outputSize = ReadStackArg64(ctx, 0);

        if (!TryAppendBatchJob(ctx, infoAddress, AjmJobControlSize))
        {
            return ctx.SetReturn(OrbisAjmErrorJobCreation);
        }

        byte[]? sideband = null;
        if (inputAddress != 0 && inputSize != 0)
        {
            var read = new byte[(int)Math.Min(inputSize, 16UL)];
            if (ctx.Memory.TryRead(inputAddress, read))
            {
                sideband = read;
            }
        }

        var reset = (flags & (1UL << 13)) != 0;
        var initialize = (flags & (1UL << 14)) != 0;

        RunOrDefer(ctx, infoAddress, c =>
        {
            var status = Atrac9DecodeState.ResultInvalidParameter;
            if (TryGetInstance(instanceId, out var instance))
            {
                status = 0;
                if (reset)
                {
                    instance.Atrac9?.Reset();
                    instance.Opus?.Reset();
                }

                if (initialize)
                {
                    status = Atrac9DecodeState.ResultInvalidParameter;
                    if (instance.Opus is not null)
                    {
                        status = instance.Opus.Initialize(sideband);
                    }
                    else if (instance.Codec != Atrac9CodecType)
                    {
                        status = 0;
                    }
                    else if (instance.Atrac9 is not null && sideband is not null)
                    {
                        // A sideband of 12 bytes or more opens with an eight-byte
                        // chunk header and the config follows it. The header's
                        // first word is a size that can start with 0xFE, so the
                        // offset must not be guessed from the sync byte.
                        var configOffset = sideband.Length >= 12 ? 8 : 0;
                        if (sideband.Length >= configOffset + 4 &&
                            instance.Atrac9.TryInitialize(sideband.AsSpan(configOffset, 4)))
                            status = 0;
                    }
                }
            }

            if (outputSize >= 8)
            {
                WriteBasicResult(c, outputAddress, status);
            }

            if (TraceEnabled)
            {
                Trace(
                    $"batch_job_control instance=0x{instanceId:X8} flags=0x{flags:X16} " +
                    $"in=0x{inputAddress:X16}+0x{inputSize:X} out=0x{outputAddress:X16}+0x{outputSize:X} status=0x{status:X8}");
            }
        });
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "uJ3m8INuikg",
        ExportName = "sceAjmBatchJobClearContext",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobClearContext(CpuContext ctx)
    {
        var infoAddress = ctx[CpuRegister.Rdi];
        var instanceId = unchecked((uint)ctx[CpuRegister.Rsi]);
        var resultAddress = ctx[CpuRegister.Rdx];

        if (!TryAppendBatchJob(ctx, infoAddress, AjmJobControlSize))
        {
            return ctx.SetReturn(OrbisAjmErrorJobCreation);
        }

        RunOrDefer(ctx, infoAddress, c =>
        {
            var status = Atrac9DecodeState.ResultInvalidParameter;
            if (TryGetInstance(instanceId, out var instance))
            {
                instance.Atrac9?.Reset();
                instance.Opus?.Reset();
                status = 0;
            }

            WriteBasicResult(c, resultAddress, status);
        });
        return ctx.SetReturn(0);
    }

    /// <summary>
    /// Enqueues a decode job on a batch. GTA V Enhanced streams menu music
    /// through AJM MP3 (codec 0); we decode eagerly here so BatchStart/Wait
    /// stay synchronous no-ops.
    /// </summary>
    [SysAbiExport(
        Nid = "39WxhR-ePew",
        ExportName = "sceAjmBatchJobDecode",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobDecode(CpuContext ctx) =>
        AjmBatchJobDecodeCore(ctx, multipleFrames: true);

    [SysAbiExport(
        Nid = "5LLWbpP5xi8",
        ExportName = "sceAjmBatchJobDecodeSingle",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobDecodeSingle(CpuContext ctx) =>
        AjmBatchJobDecodeCore(ctx, multipleFrames: false);

    /// <summary>
    /// The flag-driven decode entry point. Titles built on the modern AJM API
    /// drive ATRAC9 playback exclusively through Run/RunSplit —
    /// <see cref="AjmBatchJobDecode"/> is never called — so leaving these
    /// unresolved silences every streamed voice.
    /// </summary>
    [SysAbiExport(
        Nid = "jVCWcthifr8",
        ExportName = "sceAjmBatchJobRun",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobRun(CpuContext ctx) => AjmBatchJobRunCore(ctx, split: false);

    [SysAbiExport(
        Nid = "Z9NVCesiP0Q",
        ExportName = "sceAjmBatchJobRunSplit",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobRunSplit(CpuContext ctx) => AjmBatchJobRunCore(ctx, split: true);

    // The BufferRa variants only append a guest return address after the nine
    // shared arguments, so they decode identically.
    [SysAbiExport(
        Nid = "ElslOCpOIns",
        ExportName = "sceAjmBatchJobRunBufferRa",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobRunBufferRa(CpuContext ctx) => AjmBatchJobRunCore(ctx, split: false);

    [SysAbiExport(
        Nid = "7jdAXK+2fMo",
        ExportName = "sceAjmBatchJobRunSplitBufferRa",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobRunSplitBufferRa(CpuContext ctx) => AjmBatchJobRunCore(ctx, split: true);

    /// <summary>
    /// The split-buffer form of <see cref="AjmBatchJobDecode"/>: arrays of input and output AjmBuffer
    /// descriptors, decoding as many frames as fit, with the SceAjmDecodeResult at the seventh argument.
    /// </summary>
    [SysAbiExport(
        Nid = "SJ3i0DXP8vg",
        ExportName = "sceAjmBatchJobDecodeSplit",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobDecodeSplit(CpuContext ctx)
    {
        var infoAddress = ctx[CpuRegister.Rdi];
        var instanceId = unchecked((uint)ctx[CpuRegister.Rsi]);
        var inputAddress = ctx[CpuRegister.Rdx];
        var inputCount = ctx[CpuRegister.Rcx];
        var outputAddress = ctx[CpuRegister.R8];
        var outputCount = ctx[CpuRegister.R9];
        var resultAddress = ReadStackArg64(ctx, 0);

        if (!TryAppendBatchJob(ctx, infoAddress, SplitJobSize(inputCount, outputCount)))
        {
            return ctx.SetReturn(OrbisAjmErrorJobCreation);
        }

        var plan = PrepareDecode(ctx, instanceId, split: true, inputAddress, inputCount, outputAddress, outputCount);
        RunOrDefer(ctx, infoAddress, start =>
        {
            var input = GatherInput(start, plan);
            return c =>
            {
                var result = ExecuteDecode(c, plan, input, multipleFrames: true, out _, out _);
                WriteDecodeStreamResult(c, resultAddress, result, multipleFrames: true);
                if (TraceEnabled)
                {
                    Trace(
                        $"batch_job_decode_split instance=0x{instanceId:X8} in=0x{inputAddress:X16}#{inputCount} " +
                        $"out=0x{outputAddress:X16}#{outputCount} consumed={result.InputConsumed} " +
                        $"produced={result.OutputWritten} frames={result.Frames} status=0x{result.Status:X8}");
                }
            };
        });
        return ctx.SetReturn(0);
    }

    /// <summary>
    /// The Ex form adds the ratio's change per sample in xmm1. Its integer arguments and its job are those of
    /// sceAjmBatchJobSetResampleParameters, and the change per sample is not modelled, so it shares that body.
    /// </summary>
    [SysAbiExport(
        Nid = "5ldnD16rYZw",
        ExportName = "sceAjmBatchJobSetResampleParametersEx",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobSetResampleParametersEx(CpuContext ctx) => AjmBatchJobSetResampleParameters(ctx);

    /// <summary>
    /// Records the gapless-decode window for a looping voice. SharpEmu decodes
    /// whole superframes and does not trim lead-in/lead-out samples yet, so this
    /// only has to acknowledge the job instead of failing the batch.
    /// </summary>
    [SysAbiExport(
        Nid = "SkEwpiu3tZg",
        ExportName = "sceAjmBatchJobSetGaplessDecode",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobSetGaplessDecode(CpuContext ctx)
    {
        var infoAddress = ctx[CpuRegister.Rdi];
        var instanceId = unchecked((uint)ctx[CpuRegister.Rsi]);
        var gaplessAddress = ctx[CpuRegister.Rdx];
        var reset = unchecked((int)ctx[CpuRegister.Rcx]);
        var resultAddress = ctx[CpuRegister.R8];

        if (!TryAppendBatchJob(ctx, infoAddress, AjmJobControlSize))
        {
            return ctx.SetReturn(OrbisAjmErrorJobCreation);
        }

        Span<byte> gapless = stackalloc byte[AjmSidebandGaplessDecodeBytes];
        var haveWindow = gaplessAddress != 0 && ctx.Memory.TryRead(gaplessAddress, gapless);
        var totalSamples = haveWindow ? BinaryPrimitives.ReadUInt32LittleEndian(gapless) : 0u;
        var skipSamples = haveWindow ? BinaryPrimitives.ReadUInt16LittleEndian(gapless[4..]) : (ushort)0;
        RunOrDefer(ctx, infoAddress, c =>
        {
            var status = TryGetInstance(instanceId, out var instance) ? 0 : Atrac9DecodeState.ResultInvalidParameter;
            if (status == 0 && haveWindow)
            {
                instance!.Atrac9?.SetGapless(totalSamples, skipSamples, reset != 0);
                instance.Opus?.SetGapless(totalSamples, skipSamples, reset != 0);
            }

            WriteBasicResult(c, resultAddress, status);
            if (TraceEnabled)
            {
                Trace(
                    $"batch_job_set_gapless_decode instance=0x{instanceId:X8} " +
                    $"gapless=0x{gaplessAddress:X16} reset={reset} status=0x{status:X8}");
            }
        });
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "81HsnXFbWS4",
        ExportName = "sceAjmBatchJobSetResampleParameters",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobSetResampleParameters(CpuContext ctx)
    {
        var infoAddress = ctx[CpuRegister.Rdi];
        var instanceId = unchecked((uint)ctx[CpuRegister.Rsi]);
        var flags = unchecked((uint)ctx[CpuRegister.Rdx]);
        var resultAddress = ctx[CpuRegister.Rcx];
        ctx.GetXmmRegister(0, out var ratioBits, out _);
        var ratio = BitConverter.Int32BitsToSingle(unchecked((int)(uint)ratioBits));

        if (infoAddress == 0)
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }

        if (!TryAppendBatchJob(ctx, infoAddress, AjmJobSetResampleParametersSize))
        {
            return ctx.SetReturn(OrbisAjmErrorJobCreation);
        }

        const uint ignoreRatio = 1u << 3;
        var validRatio = (flags & ignoreRatio) != 0 || (float.IsFinite(ratio) && ratio is >= 0 and <= 4);
        RunOrDefer(ctx, infoAddress, c =>
        {
            var status = TryGetInstance(instanceId, out var instance) && validRatio
                ? 0
                : Atrac9DecodeState.ResultInvalidParameter;
            if (status == 0)
                instance!.Opus?.SetResampleParameters(ratio, flags);
            WriteBasicResult(c, resultAddress, status);
            if (TraceEnabled)
                Trace($"batch_job_set_resample_parameters instance=0x{instanceId:X8} ratio={ratio:R} flags=0x{flags:X8} status=0x{status:X8}");
        });
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "JkdNCocpu1M",
        ExportName = "sceAjmBatchJobGetResampleInfo",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobGetResampleInfo(CpuContext ctx)
    {
        if (ctx[CpuRegister.Rdi] == 0)
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        if (!TryAppendBatchJob(ctx, ctx[CpuRegister.Rdi], AjmJobRunSize))
            return ctx.SetReturn(OrbisAjmErrorJobCreation);

        var instanceId = unchecked((uint)ctx[CpuRegister.Rsi]);
        var address = ctx[CpuRegister.Rdx];
        RunOrDefer(ctx, ctx[CpuRegister.Rdi], c =>
        {
            Span<byte> result = stackalloc byte[48];
            result.Clear();
            if (TryGetInstance(instanceId, out var instance))
            {
                var info = instance.Opus?.ResampleInfo ?? (Ratio: 1f, RemainingSamples: 0);
                BinaryPrimitives.WriteSingleLittleEndian(result[8..], info.Ratio);
                BinaryPrimitives.WriteInt32LittleEndian(result[12..], info.RemainingSamples);
            }
            else
            {
                BinaryPrimitives.WriteInt32LittleEndian(result, Atrac9DecodeState.ResultInvalidParameter);
            }

            if (address != 0)
            {
                c.Memory.TryWrite(address, result);
            }
        });
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "3cAg7xN995U",
        ExportName = "sceAjmBatchJobGetStatistics",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchJobGetStatistics(CpuContext ctx)
    {
        var infoAddress = ctx[CpuRegister.Rdi];
        var resultAddress = ctx[CpuRegister.Rsi];

        if (!TryAppendBatchJob(ctx, infoAddress, AjmJobGetStatisticsSize))
        {
            return ctx.SetReturn(OrbisAjmErrorJobCreation);
        }

        if (resultAddress != 0)
        {
            RunOrDefer(ctx, infoAddress, c =>
            {
                Span<byte> result = stackalloc byte[AjmStatisticsResultBytes];
                result.Clear();
                c.Memory.TryWrite(resultAddress, result);
            });
        }

        ctx.GetXmmRegister(0, out var intervalBits, out _);
        var interval = BitConverter.Int32BitsToSingle(unchecked((int)(uint)intervalBits));
        Trace($"batch_job_get_statistics interval={interval:R} result=0x{resultAddress:X16}");
        return ctx.SetReturn(0);
    }


    /// <summary>
    /// Decodes one MP3 job into the guest's output buffer. Reported through the
    /// same result shape as ATRAC9 so the sideband writer stays codec-agnostic.
    /// </summary>
    private static Atrac9DecodeResult DecodeMp3(
        CpuContext ctx,
        AjmInstanceState instance,
        ulong inputSize,
        byte[]? input,
        ulong outputAddress,
        ulong outputSize)
    {
        var mp3 = instance.Mp3!;
        if (input is { Length: > 0 } &&
            outputAddress != 0 &&
            outputSize is > 0 and <= MaxDecodeBufferBytes)
        {
            var output = new byte[outputSize];
            var decoded = mp3.Decode(input, output, pcm16: instance.PreferPcm16);
            if (decoded.OutputWritten > 0 &&
                ctx.Memory.TryWrite(outputAddress, output.AsSpan(0, decoded.OutputWritten)))
            {
                // Zero any remainder so stale PCM does not leak into FMOD.
                if ((ulong)decoded.OutputWritten < outputSize)
                {
                    ClearGuestMemory(
                        ctx,
                        outputAddress + (ulong)decoded.OutputWritten,
                        outputSize - (ulong)decoded.OutputWritten);
                }

                return new Atrac9DecodeResult(
                    0,
                    decoded.InputConsumed,
                    decoded.OutputWritten,
                    mp3.TotalDecodedSamples,
                    decoded.Frames);
            }

            if (decoded.InputConsumed > 0)
            {
                ClearGuestMemory(ctx, outputAddress, outputSize);
                return new Atrac9DecodeResult(
                    0,
                    decoded.InputConsumed,
                    0,
                    mp3.TotalDecodedSamples,
                    0);
            }
        }

        // Fallback: silence and consume the input so the guest does not spin.
        if (outputAddress != 0 && outputSize is > 0 and <= MaxDecodeBufferBytes)
        {
            ClearGuestMemory(ctx, outputAddress, outputSize);
        }

        return new Atrac9DecodeResult(
            0,
            unchecked((int)Math.Min(inputSize, int.MaxValue)),
            0,
            mp3.TotalDecodedSamples,
            inputSize != 0 || outputSize != 0 ? 1u : 0u);
    }

    private static bool TryGetInstance(uint instanceId, out AjmInstanceState instance)
    {
        instance = null!;
        var codec = instanceId >> InstanceIdSlotBits;
        var slot = instanceId & InstanceIdSlotMask;
        if (slot == 0)
        {
            return false;
        }

        foreach (var context in Contexts.Values)
        {
            lock (context.Gate)
            {
                if (context.InstancesBySlot.TryGetValue(slot, out var found) &&
                    found.Codec == codec)
                {
                    instance = found;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Submits a built batch. Hot path after BatchJobDecode; unresolved WARNs
    /// dominate the log. Instant-complete: publish a batch id and clear any
    /// error out. Decode sidebands were already filled at job-enqueue time.
    /// </summary>
    [SysAbiExport(
        Nid = "5tOfnaClcqM",
        ExportName = "sceAjmBatchStart",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchStart(CpuContext ctx)
    {
        var contextId = unchecked((uint)ctx[CpuRegister.Rdi]);
        var infoAddress = ctx[CpuRegister.Rsi];
        var priority = unchecked((int)ctx[CpuRegister.Rdx]);
        var errorAddress = ctx[CpuRegister.Rcx];
        var batchOutAddress = ctx[CpuRegister.R8];

        if (infoAddress == 0 || batchOutAddress == 0)
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }

        ClearAjmBatchError(ctx, errorAddress);

        var batchId = unchecked((uint)Interlocked.Increment(ref _nextBatchId));
        if (BuildingBatches.TryRemove(infoAddress, out var jobs))
        {
            if (RunningBatches.Count > 256)
            {
                foreach (var (id, finished) in RunningBatches)
                {
                    if (finished.Done.IsSet)
                    {
                        RunningBatches.TryRemove(id, out _);
                    }
                }
            }

            List<Action<CpuContext>> work;
            lock (jobs)
            {
                work = jobs.ConvertAll(job => job(ctx));
            }

            var running = new RunningBatch(work, ctx.Memory, ctx.TargetGeneration);
            RunningBatches[batchId] = running;
            _ = BatchThread.Value;
            BatchQueue.Add(running);
        }

        Span<byte> batchValue = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(batchValue, batchId);
        if (!ctx.Memory.TryWrite(batchOutAddress, batchValue))
        {
            return ctx.SetReturn(OrbisAjmErrorInvalidParameter);
        }

        if (TraceEnabled)
        {
            Trace(
                $"batch_start context={contextId} info=0x{infoAddress:X16} " +
                $"priority={priority} batch={batchId} error=0x{errorAddress:X16}");
        }

        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "-qLsfDAywIY",
        ExportName = "sceAjmBatchWait",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchWait(CpuContext ctx)
    {
        // A batch that ran on the AJM thread is collected here (timeout in milliseconds, all ones waits forever); the others
        // completed in Start.
        var errorAddress = ctx[CpuRegister.Rcx];
        var batchId = unchecked((uint)ctx[CpuRegister.Rsi]);
        var timeout = unchecked((uint)ctx[CpuRegister.Rdx]);
        if (RunningBatches.TryGetValue(batchId, out var running))
        {
            if (!running.Done.IsSet)
            {
                var finished = timeout == uint.MaxValue
                    ? running.Done.Wait(Timeout.Infinite)
                    : running.Done.Wait((int)Math.Min(timeout, (uint)int.MaxValue));
                if (!finished)
                {
                    return ctx.SetReturn(OrbisAjmErrorInProgress);
                }
            }

            RunningBatches.TryRemove(batchId, out _);
        }

        ClearAjmBatchError(ctx, errorAddress);
        if (TraceEnabled)
        {
            Trace(
                $"batch_wait context={unchecked((uint)ctx[CpuRegister.Rdi])} " +
                $"batch={batchId} timeout={timeout}");
        }

        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "NVDXiUesSbA",
        ExportName = "sceAjmBatchCancel",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAjm")]
    public static int AjmBatchCancel(CpuContext ctx)
    {
        Trace(
            $"batch_cancel context={unchecked((uint)ctx[CpuRegister.Rdi])} " +
            $"batch={unchecked((uint)ctx[CpuRegister.Rsi])}");
        return ctx.SetReturn(0);
    }

    private static int AjmBatchJobDecodeCore(CpuContext ctx, bool multipleFrames)
    {
        var infoAddress = ctx[CpuRegister.Rdi];
        var instanceId = unchecked((uint)ctx[CpuRegister.Rsi]);
        var inputAddress = ctx[CpuRegister.Rdx];
        var inputSize = ctx[CpuRegister.Rcx];
        var outputAddress = ctx[CpuRegister.R8];
        var outputSize = ctx[CpuRegister.R9];
        var resultAddress = ReadStackArg64(ctx, 0);

        if (!TryAppendBatchJob(ctx, infoAddress, AjmJobRunSize))
        {
            return ctx.SetReturn(OrbisAjmErrorJobCreation);
        }

        RunOrDefer(ctx, infoAddress, start =>
        {
            var input = CaptureInput(start, inputAddress, inputSize);
            return c =>
            {
                Atrac9DecodeResult result;
                if (!TryGetInstance(instanceId, out var instance))
                {
                    result = new Atrac9DecodeResult(
                        Atrac9DecodeState.ResultInvalidParameter,
                        0,
                        0,
                        0,
                        0);
                }
                else if (instance.Mp3 is not null)
                {
                    // GTA V Enhanced streams menu music through AJM MP3 (codec 0).
                    result = DecodeMp3(
                        c,
                        instance,
                        inputSize,
                        input,
                        outputAddress,
                        outputSize);
                }
                else if (instance.Opus is null && (instance.Codec != Atrac9CodecType || instance.Atrac9 is null))
                {
                    if (outputAddress != 0 &&
                        outputSize is > 0 and <= MaxDecodeBufferBytes)
                    {
                        ClearGuestMemory(c, outputAddress, outputSize);
                    }

                    result = new Atrac9DecodeResult(
                        0,
                        unchecked((int)Math.Min(inputSize, int.MaxValue)),
                        0,
                        0,
                        inputSize != 0 || outputSize != 0 ? 1u : 0u);
                }
                else
                {
                    result = DecodeAudio(
                        c,
                        instance,
                        inputAddress,
                        inputSize,
                        input,
                        outputAddress,
                        outputSize,
                        multipleFrames);
                }

                WriteDecodeStreamResult(c, resultAddress, result, multipleFrames);
                if (TraceEnabled)
                {
                    Trace(
                        $"batch_job_decode instance=0x{instanceId:X8} in=0x{inputAddress:X16}+0x{inputSize:X} " +
                        $"out=0x{outputAddress:X16}+0x{outputSize:X} consumed={result.InputConsumed} " +
                        $"produced={result.OutputWritten} frames={result.Frames} status=0x{result.Status:X8}");
                }
            };
        });
        return ctx.SetReturn(0);
    }

    private static int TraceInstanceCreateFailure(
        CpuContext ctx,
        uint contextId,
        uint codecType,
        ulong flags,
        int error)
    {
        Trace($"instance_create_failed context={contextId} codec={codecType} flags=0x{flags:X} error=0x{unchecked((uint)error):X8}");
        return ctx.SetReturn(error);
    }

    private readonly record struct AjmGuestBuffer(ulong Address, int Length);

    /// <summary>
    /// Shared body of sceAjmBatchJobRun / sceAjmBatchJobRunSplit. The split form
    /// passes arrays of AjmBuffer descriptors instead of one pointer/size pair;
    /// the descriptors are a single logical stream, so they are gathered on the
    /// way in and scattered on the way out.
    /// </summary>
    private static int AjmBatchJobRunCore(CpuContext ctx, bool split)
    {
        var infoAddress = ctx[CpuRegister.Rdi];
        var instanceId = unchecked((uint)ctx[CpuRegister.Rsi]);
        var flags = ctx[CpuRegister.Rdx];
        var inputAddress = ctx[CpuRegister.Rcx];
        var inputCountOrSize = ctx[CpuRegister.R8];
        var outputAddress = ctx[CpuRegister.R9];
        var outputCountOrSize = ReadStackArg64(ctx, 0);
        var sidebandAddress = ReadStackArg64(ctx, 1);
        var sidebandSize = ReadStackArg64(ctx, 2);

        var jobSize = split ? SplitJobSize(inputCountOrSize, outputCountOrSize) : AjmJobRunSize;
        if (!TryAppendBatchJob(ctx, infoAddress, jobSize))
        {
            return ctx.SetReturn(OrbisAjmErrorJobCreation);
        }

        var multipleFrames = (flags & AjmJobRunFlagMultipleFrames) != 0;
        var plan = PrepareDecode(ctx, instanceId, split, inputAddress, inputCountOrSize, outputAddress, outputCountOrSize);
        RunOrDefer(ctx, infoAddress, start =>
        {
            var input = GatherInput(start, plan);
            return c =>
            {
                var result = ExecuteDecode(c, plan, input, multipleFrames, out var instance, out var config);
                WriteRunSideband(c, sidebandAddress, sidebandSize, flags, result, instance, config);
                if (TraceEnabled)
                {
                    Trace(
                        $"batch_job_run{(split ? "_split" : string.Empty)} instance=0x{instanceId:X8} flags=0x{flags:X} " +
                        $"in=0x{inputAddress:X16}#{inputCountOrSize} out=0x{outputAddress:X16}#{outputCountOrSize} " +
                        $"sideband=0x{sidebandAddress:X16}+0x{sidebandSize:X} consumed={result.InputConsumed} " +
                        $"produced={result.OutputWritten} frames={result.Frames} status=0x{result.Status:X8}");
                }
            };
        });

        if (TraceEnabled)
        {
            TraceBufferDescriptors(ctx, split, "in", inputAddress, inputCountOrSize);
            TraceBufferDescriptors(ctx, split, "out", outputAddress, outputCountOrSize);
        }

        return ctx.SetReturn(0);
    }

    // SCE_AJM_JOB_RUN_SPLIT_SIZE(N) for the descriptors of one job.
    private static ulong SplitJobSize(ulong inputCount, ulong outputCount) =>
        AjmJobRunSplitBaseSize +
        ((Math.Min(inputCount, MaxBufferDescriptors) + Math.Min(outputCount, MaxBufferDescriptors)) * AjmBufferDescriptorBytes);

    /// <summary>
    /// The decode body of the flag-driven jobs and of sceAjmBatchJobDecodeSplit: ATRAC9 and Opus instances decode,
    /// any other codec stays a silence stub that reports the input consumed.
    /// </summary>
    private sealed record DecodePlan(
        uint InstanceId,
        bool BuffersValid,
        List<AjmGuestBuffer> Inputs,
        int InputLength,
        List<AjmGuestBuffer> Outputs,
        int OutputLength);

    // Reads the job's buffer descriptors when the job is added: the title may build them in memory it reuses afterwards.
    private static DecodePlan PrepareDecode(
        CpuContext ctx,
        uint instanceId,
        bool split,
        ulong inputAddress,
        ulong inputCountOrSize,
        ulong outputAddress,
        ulong outputCountOrSize)
    {
        if (TryCollectBuffers(ctx, split, inputAddress, inputCountOrSize, out var inputs, out var inputLength) &&
            TryCollectBuffers(ctx, split, outputAddress, outputCountOrSize, out var outputs, out var outputLength))
        {
            return new DecodePlan(instanceId, true, inputs, inputLength, outputs, outputLength);
        }

        return new DecodePlan(instanceId, false, [], 0, [], 0);
    }

    private static Atrac9DecodeResult ExecuteDecode(
        CpuContext ctx,
        DecodePlan plan,
        byte[]? input,
        bool multipleFrames,
        out AjmInstanceState? instance,
        out Atrac9Config? config)
    {
        config = null;
        if (!TryGetInstance(plan.InstanceId, out var found))
        {
            instance = null;
            return new Atrac9DecodeResult(Atrac9DecodeState.ResultInvalidParameter, 0, 0, 0, 0);
        }

        instance = found;
        if (!plan.BuffersValid)
        {
            return new Atrac9DecodeResult(Atrac9DecodeState.ResultInvalidParameter, 0, 0, 0, 0);
        }

        var inputLength = plan.InputLength;
        var outputs = plan.Outputs;
        var outputLength = plan.OutputLength;

        if (found.Opus is null && (found.Codec != Atrac9CodecType || found.Atrac9 is null))
        {
            foreach (var buffer in outputs)
            {
                ClearGuestMemory(ctx, buffer.Address, (ulong)buffer.Length);
            }

            return new Atrac9DecodeResult(
                0,
                inputLength,
                0,
                0,
                inputLength != 0 || outputLength != 0 ? 1u : 0u);
        }

        config = found.Atrac9?.Config;
        var result = DecodeScattered(ctx, found, input, inputLength, outputs, outputLength, multipleFrames);
        config ??= found.Atrac9?.Config;
        return result;
    }

    private static void TraceBufferDescriptors(
        CpuContext ctx,
        bool split,
        string label,
        ulong address,
        ulong countOrSize)
    {
        if (!split ||
            address == 0 ||
            countOrSize == 0 ||
            countOrSize > MaxBufferDescriptors ||
            !TraceEnabled)
        {
            return;
        }

        Span<byte> descriptor = stackalloc byte[AjmBufferDescriptorBytes];
        // Hoisted out of the loop: a stackalloc per iteration accumulates across
        // up to MaxBufferDescriptors passes and never unwinds until the method
        // returns.
        Span<byte> head = stackalloc byte[16];
        for (var index = 0UL; index < countOrSize; index++)
        {
            if (!ctx.Memory.TryRead(address + (index * AjmBufferDescriptorBytes), descriptor))
            {
                return;
            }

            var bufferAddress = BinaryPrimitives.ReadUInt64LittleEndian(descriptor);
            var bufferSize = BinaryPrimitives.ReadUInt64LittleEndian(descriptor[8..]);
            var readable = bufferAddress != 0 && bufferSize != 0 && ctx.Memory.TryRead(bufferAddress, head);
            Trace(
                $"buffer[{label}][{index}] address=0x{bufferAddress:X16} size=0x{bufferSize:X} " +
                $"head={(readable ? Convert.ToHexString(head) : "<unreadable>")}");
        }
    }

    private static bool TryCollectBuffers(
        CpuContext ctx,
        bool split,
        ulong address,
        ulong countOrSize,
        out List<AjmGuestBuffer> buffers,
        out int totalLength)
    {
        buffers = new List<AjmGuestBuffer>(split ? (int)Math.Min(countOrSize, MaxBufferDescriptors) : 1);
        totalLength = 0;

        if (!split)
        {
            if (countOrSize > MaxDecodeBufferBytes || (countOrSize != 0 && address == 0))
            {
                return false;
            }

            if (countOrSize != 0)
            {
                buffers.Add(new AjmGuestBuffer(address, unchecked((int)countOrSize)));
                totalLength = unchecked((int)countOrSize);
            }

            return true;
        }

        if (countOrSize > MaxBufferDescriptors || (countOrSize != 0 && address == 0))
        {
            return false;
        }

        Span<byte> descriptor = stackalloc byte[AjmBufferDescriptorBytes];
        for (var index = 0UL; index < countOrSize; index++)
        {
            if (!ctx.Memory.TryRead(address + (index * AjmBufferDescriptorBytes), descriptor))
            {
                return false;
            }

            var bufferAddress = BinaryPrimitives.ReadUInt64LittleEndian(descriptor);
            var bufferSize = BinaryPrimitives.ReadUInt64LittleEndian(descriptor[8..]);
            if (bufferSize == 0)
            {
                continue;
            }

            if (bufferAddress == 0 ||
                bufferSize > MaxDecodeBufferBytes ||
                (ulong)totalLength + bufferSize > MaxDecodeBufferBytes)
            {
                return false;
            }

            buffers.Add(new AjmGuestBuffer(bufferAddress, unchecked((int)bufferSize)));
            totalLength += unchecked((int)bufferSize);
        }

        return true;
    }

    // The input bytes of a single-buffer job, or null when the guest range cannot be read. They are taken when the batch
    // starts: titles refill the same buffer for their next job before they wait on this one's batch.
    private static byte[]? CaptureInput(CpuContext ctx, ulong inputAddress, ulong inputSize)
    {
        if (inputSize == 0 || inputAddress == 0 || inputSize > MaxDecodeBufferBytes)
        {
            return inputSize == 0 ? [] : null;
        }

        var input = new byte[inputSize];
        return ctx.Memory.TryRead(inputAddress, input) ? input : null;
    }

    private static byte[]? GatherInput(CpuContext ctx, DecodePlan plan) =>
        plan.BuffersValid ? GatherInput(ctx, plan.Inputs, plan.InputLength) : null;

    private static byte[]? GatherInput(CpuContext ctx, List<AjmGuestBuffer> inputs, int inputLength)
    {
        var input = new byte[inputLength];
        var gathered = 0;
        foreach (var buffer in inputs)
        {
            if (!ctx.Memory.TryRead(buffer.Address, input.AsSpan(gathered, buffer.Length)))
            {
                return null;
            }

            gathered += buffer.Length;
        }

        return input;
    }

    private static Atrac9DecodeResult DecodeScattered(
        CpuContext ctx,
        AjmInstanceState instance,
        byte[]? input,
        int inputLength,
        List<AjmGuestBuffer> outputs,
        int outputLength,
        bool multipleFrames)
    {
        if (input is null)
        {
            return new Atrac9DecodeResult(Atrac9DecodeState.ResultInvalidParameter, 0, 0, 0, 0);
        }

        var output = ArrayPool<byte>.Shared.Rent(Math.Max(outputLength, 1));
        try
        {

            var result = instance.Opus is not null
                ? instance.Opus.Decode(input.AsSpan(0, inputLength), output.AsSpan(0, outputLength), multipleFrames)
                : instance.Atrac9!.Decode(
                input.AsSpan(0, inputLength),
                output.AsSpan(0, outputLength),
                instance.Encoding,
                requestedChannels: 0,
                multipleFrames);

            var scattered = 0;
            foreach (var buffer in outputs)
            {
                if (scattered >= result.OutputWritten)
                {
                    break;
                }

                var chunk = Math.Min(buffer.Length, result.OutputWritten - scattered);
                if (!ctx.Memory.TryWrite(buffer.Address, output.AsSpan(scattered, chunk)))
                {
                    return result with
                    {
                        Status = result.Status | Atrac9DecodeState.ResultInvalidParameter,
                        OutputWritten = scattered,
                    };
                }

                scattered += chunk;
            }

            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output);
        }
    }

    private static void WriteRunSideband(
        CpuContext ctx,
        ulong address,
        ulong size,
        ulong flags,
        Atrac9DecodeResult result,
        AjmInstanceState? instance,
        Atrac9Config? config)
    {
        if (address == 0 || size < AjmSidebandResultBytes)
        {
            return;
        }

        var layout = GetRunSidebandLayout(flags, size);
        Span<byte> sideband = stackalloc byte[
            AjmSidebandResultBytes +
            AjmSidebandStreamBytes +
            AjmSidebandFormatBytes +
            AjmSidebandGaplessDecodeBytes +
            AjmSidebandMFrameBytes];
        sideband.Clear();

        BinaryPrimitives.WriteInt32LittleEndian(sideband, result.Status);

        if (layout.Stream >= 0)
        {
            var stream = sideband[layout.Stream..];
            BinaryPrimitives.WriteInt32LittleEndian(stream, result.InputConsumed);
            BinaryPrimitives.WriteInt32LittleEndian(stream[4..], result.OutputWritten);
            BinaryPrimitives.WriteUInt64LittleEndian(stream[8..], result.TotalDecodedSamples);
        }

        if (layout.Format >= 0)
        {
            var format = sideband[layout.Format..];
            var channels = config?.ChannelCount ?? instance?.Opus?.Channels ?? instance?.MaxChannels ?? 0;
            BinaryPrimitives.WriteUInt32LittleEndian(format, unchecked((uint)channels));
            BinaryPrimitives.WriteUInt32LittleEndian(format[4..], ChannelMaskFor(channels));
            BinaryPrimitives.WriteUInt32LittleEndian(format[8..], unchecked((uint)(config?.SampleRate ?? instance?.Opus?.SampleRate ?? 0)));
            BinaryPrimitives.WriteUInt32LittleEndian(
                format[12..],
                unchecked((uint)(instance?.Encoding ?? Atrac9PcmEncoding.Signed16)));
        }

        if (layout.Gapless >= 0)
        {
            var section = sideband[layout.Gapless..];
            var gapless = instance?.Atrac9?.Gapless ?? instance?.Opus?.Gapless ?? default;
            BinaryPrimitives.WriteUInt32LittleEndian(section, gapless.TotalSamples);
            BinaryPrimitives.WriteUInt16LittleEndian(section[4..], gapless.SkipSamples);
            BinaryPrimitives.WriteUInt16LittleEndian(section[6..], gapless.SkippedSamples);
        }

        if (layout.MultipleFrames >= 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(sideband[layout.MultipleFrames..], result.Frames);
        }

        _ = ctx.Memory.TryWrite(address, sideband[..layout.End]);

        if ((flags & AjmJobRunFlagGetCodecInfo) != 0 && (ulong)layout.End < size)
        {
            // No codec-info block is produced yet; zero it so the caller reads
            // defined values instead of whatever the buffer held before.
            ClearGuestMemory(
                ctx,
                address + (ulong)layout.End,
                Math.Min(size - (ulong)layout.End, AjmSidebandCodecInfoBytes));
            if (instance?.Opus is not null && size - (ulong)layout.End >= sizeof(uint))
            {
                Span<byte> codecInfo = stackalloc byte[sizeof(uint)];
                BinaryPrimitives.WriteUInt32LittleEndian(codecInfo, instance.Opus.FramesPerPacket);
                _ = ctx.Memory.TryWrite(address + (ulong)layout.End, codecInfo);
            }
        }
    }

    public readonly record struct RunSidebandLayout(int Stream, int Format, int Gapless, int MultipleFrames, int End);

    public static RunSidebandLayout GetRunSidebandLayout(ulong flags, ulong size)
    {
        // Layout is positional and driven purely by the job flags:
        // Result, then Stream, Format, GaplessDecode, MFrame, CodecInfo — each
        // only present when its flag is set and there is still room.
        var offset = AjmSidebandResultBytes;
        var stream = TakeSidebandSection(flags, AjmJobSidebandFlagStream, AjmSidebandStreamBytes, size, ref offset);
        var format = TakeSidebandSection(flags, AjmJobSidebandFlagFormat, AjmSidebandFormatBytes, size, ref offset);
        var gapless = TakeSidebandSection(flags, AjmJobSidebandFlagGaplessDecode, AjmSidebandGaplessDecodeBytes, size, ref offset);
        var multipleFrames = TakeSidebandSection(flags, AjmJobRunFlagMultipleFrames, AjmSidebandMFrameBytes, size, ref offset);
        return new RunSidebandLayout(stream, format, gapless, multipleFrames, offset);
    }

    private static int TakeSidebandSection(ulong flags, ulong flag, int bytes, ulong size, ref int offset)
    {
        if ((flags & flag) == 0 || (ulong)(offset + bytes) > size)
        {
            return -1;
        }

        var section = offset;
        offset += bytes;
        return section;
    }

    private static uint ChannelMaskFor(int channels) =>
        channels switch
        {
            1 => 0x4,
            2 => 0x3,
            6 => 0x3F,
            8 => 0x63F,
            _ => 0,
        };

    private static Atrac9DecodeResult DecodeAudio(
        CpuContext ctx,
        AjmInstanceState instance,
        ulong inputAddress,
        ulong inputSize,
        byte[]? input,
        ulong outputAddress,
        ulong outputSize,
        bool multipleFrames)
    {
        if ((inputSize != 0 && inputAddress == 0) ||
            (outputSize != 0 && outputAddress == 0) ||
            inputSize > MaxDecodeBufferBytes ||
            outputSize > MaxDecodeBufferBytes)
        {
            return new Atrac9DecodeResult(
                Atrac9DecodeState.ResultInvalidParameter,
                0,
                0,
                0,
                0);
        }

        var inputLength = unchecked((int)inputSize);
        var outputLength = unchecked((int)outputSize);
        var output = ArrayPool<byte>.Shared.Rent(Math.Max(outputLength, 1));
        try
        {
            if (inputLength != 0 && input is null)
            {
                return new Atrac9DecodeResult(
                    Atrac9DecodeState.ResultInvalidParameter,
                    0,
                    0,
                    0,
                    0);
            }

            var result = instance.Opus is not null
                ? instance.Opus.Decode((input ?? []).AsSpan(0, inputLength), output.AsSpan(0, outputLength), multipleFrames)
                : instance.Atrac9!.Decode(
                (input ?? []).AsSpan(0, inputLength),
                output.AsSpan(0, outputLength),
                instance.Encoding,
                requestedChannels: 0,
                multipleFrames);

            if (result.OutputWritten != 0 &&
                !ctx.Memory.TryWrite(outputAddress, output.AsSpan(0, result.OutputWritten)))
            {
                return result with
                {
                    Status = result.Status | Atrac9DecodeState.ResultInvalidParameter,
                    OutputWritten = 0,
                };
            }

            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output);
        }
    }

    private static Atrac9PcmEncoding GetPcmEncoding(ulong flags) =>
        ((flags >> 7) & 0x7) switch
        {
            1 => Atrac9PcmEncoding.Signed32,
            2 => Atrac9PcmEncoding.Float,
            _ => Atrac9PcmEncoding.Signed16,
        };

    internal static void ResetForTests()
    {
        WaitForStartedBatches();
        BuildingBatches.Clear();
        RunningBatches.Clear();
        AsyncBatches = false;
        foreach (var context in Contexts.Values)
        {
            lock (context.Gate)
            {
                foreach (var instance in context.InstancesBySlot.Values)
                    instance.Opus?.Dispose();
            }
        }
        Contexts.Clear();
        Interlocked.Exchange(ref _nextContextId, 0);
        Interlocked.Exchange(ref _nextBatchId, 0);
    }

    // AjmBatchInfo: buffer, offset, size, last_good_job, last_good_job_ra (5× u64).
    private const int AjmBatchInfoBytes = 40;
    private const ulong AjmBatchInfoOffsetField = 8;
    private const ulong AjmBatchInfoSizeField = 16;
    private const ulong AjmBatchInfoLastGoodJobField = 24;
    private const ulong AjmBatchInfoLastGoodJobRaField = 32;
    private const ulong AjmJobControlSize = 48;
    // SceAjmSidebandResampleParametersEx (12) + command overhead (12) + control job.
    private const ulong AjmJobSetResampleParametersSize = AjmJobControlSize + 24;
    private const ulong AjmJobRunSize = 64;
    // SCE_AJM_JOB_RUN_SPLIT_SIZE(N) is 32 + 16 bytes per descriptor.
    private const ulong AjmJobRunSplitBaseSize = 32;
    private const ulong AjmJobGetStatisticsSize = 88;
    private const int AjmStatisticsResultBytes = 48;
    public const int AjmSidebandResultBytes = 8;
    public const int AjmSidebandStreamBytes = 16;
    public const int AjmSidebandFormatBytes = 24;
    public const int AjmSidebandGaplessDecodeBytes = 8;
    public const int AjmSidebandMFrameBytes = 8;
    private const int AjmSidebandCodecInfoBytes = 64;
    // AjmSidebandResult (8) + AjmSidebandStream (16) + AjmSidebandMFrame (8).
    private const int DecodeSidebandBytes =
        AjmSidebandResultBytes + AjmSidebandStreamBytes + AjmSidebandMFrameBytes;

    private static bool TryAppendBatchJob(CpuContext ctx, ulong infoAddress, ulong jobSize)
    {
        if (!TryReadUInt64(ctx, infoAddress, out var buffer) ||
            !TryReadUInt64(ctx, infoAddress + AjmBatchInfoOffsetField, out var offset) ||
            !TryReadUInt64(ctx, infoAddress + AjmBatchInfoSizeField, out var size))
        {
            return false;
        }

        if (buffer == 0 || jobSize == 0 || offset > size || size - offset < jobSize)
        {
            return false;
        }

        var jobAddress = buffer + offset;
        ClearGuestMemory(ctx, jobAddress, jobSize);
        return TryWriteUInt64(ctx, infoAddress + AjmBatchInfoLastGoodJobField, jobAddress) &&
               TryWriteUInt64(ctx, infoAddress + AjmBatchInfoLastGoodJobRaField, 0) &&
               TryWriteUInt64(ctx, infoAddress + AjmBatchInfoOffsetField, offset + jobSize);
    }

    // SceAjmBatchError { int iErrorCode; const void *pJobAddress;
    // unsigned int uiCommandOffset; const void *pJobOriginRa; }. The two pointers
    // force 8-byte alignment, so the struct is 0x20 bytes (4+4 pad, 8, 4+4 pad, 8)
    // rather than the 24-byte naive field sum — pJobOriginRa lives at +0x18 and was
    // left holding stale guest bytes.
    private const int AjmBatchErrorBytes = 0x20;

    private static void ClearAjmBatchError(CpuContext ctx, ulong errorAddress)
    {
        if (errorAddress == 0)
        {
            return;
        }

        Span<byte> error = stackalloc byte[AjmBatchErrorBytes];
        error.Clear();
        _ = ctx.Memory.TryWrite(errorAddress, error);
    }

    private static void WriteDecodeStreamResult(
        CpuContext ctx,
        ulong resultAddress,
        Atrac9DecodeResult result,
        bool multipleFrames)
    {
        if (resultAddress == 0)
        {
            return;
        }

        Span<byte> sideband = stackalloc byte[DecodeSidebandBytes];
        sideband.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(sideband, result.Status);
        BinaryPrimitives.WriteInt32LittleEndian(sideband[8..], result.InputConsumed);
        BinaryPrimitives.WriteInt32LittleEndian(sideband[12..], result.OutputWritten);
        BinaryPrimitives.WriteUInt64LittleEndian(sideband[16..], result.TotalDecodedSamples);
        if (multipleFrames)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(sideband[24..], result.Frames);
        }

        _ = ctx.Memory.TryWrite(
            resultAddress,
            multipleFrames ? sideband : sideband[..24]);
    }

    private static void WriteBasicResult(CpuContext ctx, ulong resultAddress, int status)
    {
        if (resultAddress == 0)
        {
            return;
        }

        Span<byte> result = stackalloc byte[8];
        result.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(result, status);
        _ = ctx.Memory.TryWrite(resultAddress, result);
    }

    private static void ClearGuestMemory(CpuContext ctx, ulong address, ulong byteCount)
    {
        if (address == 0 || byteCount == 0)
        {
            return;
        }

        var remaining = byteCount;
        var cursor = address;
        Span<byte> zero = stackalloc byte[256];
        while (remaining > 0)
        {
            var chunk = (int)Math.Min(remaining, (ulong)zero.Length);
            if (!ctx.Memory.TryWrite(cursor, zero[..chunk]))
            {
                return;
            }

            cursor += (ulong)chunk;
            remaining -= (ulong)chunk;
        }
    }

    private static ulong ReadStackArg64(CpuContext ctx, int index)
    {
        var address = ctx[CpuRegister.Rsp] + sizeof(ulong) + ((ulong)index * sizeof(ulong));
        return TryReadUInt64(ctx, address, out var value) ? value : 0;
    }

    private static bool TryReadUInt64(CpuContext ctx, ulong address, out ulong value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(ulong)];
        if (!ctx.Memory.TryRead(address, buffer))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt64LittleEndian(buffer);
        return true;
    }

    private static bool TryWriteUInt64(CpuContext ctx, ulong address, ulong value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        return ctx.Memory.TryWrite(address, buffer);
    }

    private static void Trace(string message)
    {
        if (TraceEnabled)
        {
            Console.Error.WriteLine($"[LOADER][TRACE] ajm.{message}");
        }
    }
}
