// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.Host;
using SharpEmu.HLE.Host.Sdl;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;

namespace SharpEmu.Libs.Audio;

public static class AudioOut2Exports
{
    // Every size below is the x86-64 sizeof() of the matching libSceAudioOut2
    // struct. Out-parameter sizes are never inferred from scratch registers or
    // from the host address range of the pointer: the ABI names exactly one out
    // pointer per argument slot, and a title is free to place it on its stack
    // right next to a canary or another local.

    // SceAudioOut2ContextParam: 6 x uint32 + uint32 reserved[10].
    private const int AudioOut2ContextParamSize = 0x40;
    private const int AudioOut2ContextMemorySize = 0x4000;
    // Exact object body size. Do not page-align to 64K — the RAGE Main Thread
    // stack-allocates this and a 64K VLA is what planted 0x10000 on the canary.
    private const int SpeakerArrayHeaderSize = 0x40;
    private const int SpeakerArrayEntrySize = 0x100;
    // Extra scratch the title writes after the per-channel entries (coefficients).
    private const int SpeakerArrayScratchBytes = 0x400;
    private const uint SpeakerArrayDefaultChannels = 8;
    // The ABI caps a speaker array at 32 speakers.
    private const uint SpeakerArrayMaxChannels = 32;
    // Field read by GTA at object+0x34 (see AV at eboot+0xB07D: mov eax,[rbx+0x34]).
    private const int SpeakerArrayDivisorFieldOffset = 0x34;
    private const int SpeakerArrayResultFieldOffset = 0x3C;
    private const uint SpeakerArrayDefaultDivisor = 1;
    private const int SpeakerArrayCoefficientBytes = 0x400;

    private static readonly string _stackOutBufferModes =
        Environment.GetEnvironmentVariable("SHARPEMU_AUDIO_OUT2_STACK_WRITES") ?? "1";

    private static bool AllowStackOut(string which) =>
        string.Equals(_stackOutBufferModes, "1", StringComparison.Ordinal) ||
        _stackOutBufferModes
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(which, StringComparer.OrdinalIgnoreCase);

    // SceAudioOut2SpeakerArrayParam: Position* (0x00), uint uiNumSpeakers (0x08),
    // uint8 ucIs3d (0x0C), void* pBuffer (0x10), size_t szSize (0x18),
    // SceAudioOut2VbapCorrectionParam sVbapCorrection (0x20, 0x20 bytes).
    private const int SpeakerArrayParamSize = 0x40;
    private const int SpeakerArrayParamNumSpeakersOffset = 0x08;
    private const int SpeakerArrayParamBufferOffset = 0x10;
    private const int SpeakerArrayParamSizeOffset = 0x18;
    // SceAudioOut2PortState: u16 output, u8 numChannels, u8 pad1, s16 volume,
    // u16 rerouteCounter, u32 flags, u32 pad2, u64 reserved[6].
    private const int PortStateSize = 0x40;
    // SceAudioOut2SystemState: float loudness, u32 pad, u64 reserved[7].
    private const int SystemStateSize = 0x40;
    // SceAudioOut2SpeakerInfo: u8 type + 3 pad, u32 availableBits, u32 flags,
    // u32 pad, SceAudioOut2SpeakerAngle aSpeakerAngle[SCE_AUDIO_OUT2_SPEAKER_MAX].
    private const int SpeakerInfoSize = 0x50;
    private const int SpeakerInfoAngleOffset = 0x10;
    private const int SpeakerMax = 16;
    // SceAudioOut2PortParam: u16 portType, u16 pad, u32 dataFormat,
    // u32 samplingFreq, u32 flags, SceAudioOut2UserHandle userHandle (0x10),
    // u32 reserved[10].
    private const int PortParamSize = 0x40;
    // SceAudioOut2Attribute: u32 attributeId, 4 pad, const void* value, size_t valueSize.
    private const int AttributeEntrySize = 0x18;
    private const uint PortAttributeIdPcm = 0;
    private const ushort AudioOut2PortTypeVibration = 6;
    private const uint PortAttributeIdGain = 1;
    private const uint PortAttributeIdPassthrough = 5;
    private const uint PortAttributeIdAmbisonics = 8;
    internal const uint AmbisonicsNone = uint.MaxValue;
    internal const uint AmbisonicsAcnBase = 64;
    internal const uint PassthroughLeft = 1;
    internal const uint PassthroughRight = 2;
    private const float HalfPower = 0.70710677f;
    // A first-order scene is decoded for stereo by two virtual microphones facing about 74 degrees
    // left and right (ACN channels are SN3D; FuMa channels are MaxN, W at sqrt(0.5)): a source ahead
    // plays at full level on both sides (W + X = 1), one behind at -3 dB, one at the side with the
    // power it has ahead. Microphones facing 90 degrees (W and Y alone) played sources ahead 3 dB
    // below those at the sides, and the room's diffuse sound louder than the direct sound.
    private const float AmbisonicsW = 0.85355339f;
    private const float AmbisonicsX = 0.14644661f;
    private const float AmbisonicsY = 0.52100538f;
    private const float FumaW = AmbisonicsW * 1.41421356f;
    private const ushort PortStateOutputConnectedPrimary = 0x01;
    // The output a port reaches when it plays on the controller's speaker.
    private const ushort PortStateOutputConnectedController = 0x04;
    private const ushort AudioOut2PortTypePadSpeaker = 3;
    // The controller stream holds at most this much audio (its oldest audio goes past it): the guest is paced by its
    // main output, and the controller's device runs on a clock of its own.
    private const int ControllerQueueLimitMilliseconds = 80;
    private const int ControllerChannelCount = 4;

    // A host device that already holds this much audio is pacing the context; anything beyond the
    // cushion counts as queued grains. The cushion stays below the emulated queue so host
    // scheduling jitter does not turn into a dropout.
    private const int DeviceCushionMilliseconds = 40;
    private const byte SpeakerTypeTv = 0;

    // libSceAudioOut2 has its own error space (0x80268xxx);
    // the generic ORBIS_GEN2_* codes are not what a title compares against.
    private const int AudioOut2ErrorInvalidParam = unchecked((int)0x8026_8001);
    private const int AudioOut2ErrorOutOfMemory = unchecked((int)0x8026_8003);
    private const int AudioOut2ErrorInvalidPointer = unchecked((int)0x8026_800C);
    private const int AudioOut2ErrorInvalidUser = unchecked((int)0x8026_8010);
    private static long _nextContextHandle = 1;
    private static long _nextUserHandle = 1;
    private static int _nextPortId;
    private static long _pushTraceCount;
    private static long _submitTraceCount;
    private static long _submitSkipTraceCount;
    private static long _bedWriteTraceCount;
    private static long _portCreateTraceCount;
    private static long _portDestroyTraceCount;
    private static long _portStateTraceCount;
    private static long _attributeCallTraceCount;
    private static long _attributePcmTraceCount;

    private static readonly ConcurrentDictionary<ulong, byte> SpeakerArrays = new();
    private static readonly ConcurrentDictionary<ulong, ContextState> Contexts = new();
    private static readonly ConcurrentDictionary<ulong, PortState> Ports = new();

    // Guest thread -> the context it last pushed audio into (see ProducerSleepMicroseconds).
    private static readonly ConcurrentDictionary<ulong, ContextState> Producers = new();

    private sealed class ContextState
    {
        private readonly object _paceGate = new();
        private long _nextAdvanceTimestamp;

        public ContextState(ulong handle, uint frequency, uint grainSamples, uint queueDepth, IHostAudioStream? backend)
        {
            Handle = handle;
            Frequency = frequency == 0 ? 48000 : frequency;
            GrainSamples = grainSamples == 0 ? 256 : grainSamples;
            QueueDepth = queueDepth == 0 ? 4 : queueDepth;
            Backend = backend;
        }

        public ulong Handle { get; }
        public uint Frequency { get; }
        public uint GrainSamples { get; }
        public uint QueueDepth { get; }
        public IHostAudioStream? Backend { get; }

        public long GrainTicks => (long)Math.Ceiling(Stopwatch.Frequency * (double)GrainSamples / Frequency);

        // Set once a grain reaches a host device: the device queue, not the grain clock, is then
        // what holds the context's queued audio.
        public volatile bool DevicePaced;

        // Set by the first Push: the title pushes its grains itself, so the Push is where a grain is
        // submitted and waited for.
        public volatile bool PushSeen;

        // The host stream the context's grains were last submitted to, read without the backend lock.
        public volatile IHostAudioStream? DeviceBackend;

        // The output holds QueueDepth grains: a grain can be queued as soon as the grain
        // QueueDepth-1 ahead of it starts playing, so a title may render that far ahead of real
        // time before a push blocks. Blocking every push for a whole grain instead holds a title's
        // audio lock across each grain it renders in a burst (Wwise renders several under one lock).
        public long QueueSlotFree(long grainStart) =>
            grainStart - (GrainTicks * Math.Max((long)QueueDepth - 1, 0));

        // Grains reserved on the clock that have not started playing, at most QueueDepth.
        public uint ClockQueuedGrains()
        {
            long ahead;
            lock (_paceGate)
            {
                ahead = _nextAdvanceTimestamp - Stopwatch.GetTimestamp();
            }

            return ahead <= 0 ? 0 : (uint)Math.Min((ahead + GrainTicks - 1) / GrainTicks, QueueDepth);
        }

        public double DeviceSlotFreeMilliseconds =>
            DeviceSlotFreeThreshold(GrainSamples, Frequency, QueueDepth, CushionMilliseconds);

        public long ReserveMicroseconds;

        public int CushionMilliseconds =>
            (int)Math.Max(DeviceCushionMilliseconds, Volatile.Read(ref ReserveMicroseconds) / 1000);

        public long CalmSince;
        public long LastOutputTimestamp;
        public float[] Recent = [];
        public int RecentFrames;
        public long StatsWindowStart;
        public long StatsGrains;
        public long StatsDropouts;
        public long StatsStretches;
        public long StatsStretchedFrames;
        public long StatsSilentFills;
        public long StatsTrims;

        // Grains the device holds beyond the cushion, at most QueueDepth.
        public uint DeviceQueuedGrains(int queuedMilliseconds)
        {
            var grainMilliseconds = GrainSamples * 1000.0 / Frequency;
            var beyondCushion = queuedMilliseconds - CushionMilliseconds;
            return beyondCushion <= 0
                ? 0
                : (uint)Math.Min(Math.Ceiling(beyondCushion / grainMilliseconds), QueueDepth);
        }

        // Claims the next grain on the context's clock and returns the timestamp it starts playing.
        public long ReserveGrain()
        {
            lock (_paceGate)
            {
                var now = Stopwatch.GetTimestamp();
                if (_nextAdvanceTimestamp < now)
                {
                    _nextAdvanceTimestamp = now;
                }

                var start = _nextAdvanceTimestamp;
                _nextAdvanceTimestamp = checked(_nextAdvanceTimestamp + GrainTicks);
                return start;
            }
        }

        public static void SleepUntil(long timestamp)
        {
            var delay = timestamp - Stopwatch.GetTimestamp();
            if (delay > 0)
            {
                Thread.Sleep(TimeSpan.FromSeconds((double)delay / Stopwatch.Frequency));
            }
        }

        // The start of the grain an Advance reserved and no Push has waited for yet; 0 when none.
        public long AdvancedGrainStart;
    }

    private sealed class PortState
    {
        public PortState(
            ulong handle,
            ulong contextHandle,
            ushort portType,
            uint dataFormat,
            uint samplingFrequency,
            uint grainSamples)
        {
            Handle = handle;
            ContextHandle = contextHandle;
            PortType = portType;
            DataFormat = dataFormat;
            SamplingFrequency = samplingFrequency == 0 ? 48000 : samplingFrequency;
            GrainSamples = grainSamples == 0 ? 256 : grainSamples;
        }

        public ulong Handle { get; }
        public ulong ContextHandle { get; }
        /// <summary>Full Prospero port type (low byte = MAIN/BGM/…, 0x0100 = object).</summary>
        public ushort PortType { get; }
        public uint DataFormat { get; }
        public uint SamplingFrequency { get; }
        public uint GrainSamples { get; }
        public ulong PcmAddress;
        public float Gain = 1f;
        public uint Ambisonics = AmbisonicsNone;
        public uint Passthrough;

        public byte[]? PcmData;
        public byte[]? SparePcm;

    }

    // Two host streams: primary FMOD context (menus) and everything else
    // (Bink/intro). Mixing those into one waveOut re-crunched audio; the OS
    // mixer keeps separate devices clean.
    private static readonly object HostBackendGate = new();
    private static IHostAudioStream? PrimaryBackend;
    private static IHostAudioStream? SecondaryBackend;
    private static string PrimaryBackendName = "none";
    private static string SecondaryBackendName = "none";
    private static bool PrimaryBackendFloat;
    private static bool SecondaryBackendFloat;
    // A runaway gain cannot reach the device: float output is bounded far above full scale (+12 dBFS).
    private const float FloatOutputBound = 4f;
    private static ulong PrimaryContextHandle;
    private static readonly object HostSubmitGate = new();
    private static Func<uint, IHostAudioStream?>? _streamFactoryForTests;

    // The controller's own output device, opened once per context on first need: the pad speaker port plays on its first
    // two channels and the vibration port on its actuators, the last two (when the device has them). Without it both
    // ports stay silent, as before.
    private static readonly Dictionary<ulong, IHostAudioStream?> ControllerBackends = [];
    private static Func<uint, IHostAudioStream?>? _controllerFactoryForTests;

    [SysAbiExport(
        Nid = "g2tViFIohHE",
        ExportName = "sceAudioOut2Initialize",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2Initialize(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // Ghost of Yotei calls this with flags=0 during Scream startup and never
    // checks the result before continuing into its mastering path; the actual
    // mastering chain lives in the host mixer, so accepting the request is
    // sufficient.
    [SysAbiExport(
        Nid = "XHl38ZNknbs",
        ExportName = "sceAudioOut2MasteringInit",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2MasteringInit(CpuContext ctx)
    {
        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "v8iOE+j8a5o",
        ExportName = "sceAudioOut2MasteringSetParam",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2MasteringSetParam(CpuContext ctx)
    {
        return SetReturn(ctx, 0);
    }

    // 3D-audio object latency hint; the host mixer has no object pipeline to
    // tune, but failure here makes Yotei tear down its whole ACM context and
    // abort audio arena bring-up.
    [SysAbiExport(
        Nid = "TViD1EZXkNI",
        ExportName = "sceAudioOut2Set3DLatency",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2Set3DLatency(CpuContext ctx)
    {
        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "t5YrizufpQc",
        ExportName = "sceAudioOut2ContextResetParam",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2ContextResetParam(CpuContext ctx)
    {
        // ABI: int32_t sceAudioOut2ContextResetParam(SceAudioOut2ContextParam *pParams).
        var paramAddress = ctx[CpuRegister.Rdi];
        if (paramAddress == 0)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        // SceAudioOut2ContextParam: maxPorts, maxObjectPorts, guaranteeObjectPorts,
        // queueDepth, numGrains, flags, uint32_t reserved[10].
        Span<byte> param = stackalloc byte[AudioOut2ContextParamSize];
        param.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(param[0x00..], 256);
        BinaryPrimitives.WriteUInt32LittleEndian(param[0x04..], 256);
        BinaryPrimitives.WriteUInt32LittleEndian(param[0x08..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(param[0x0C..], 4);
        BinaryPrimitives.WriteUInt32LittleEndian(param[0x10..], 512);
        BinaryPrimitives.WriteUInt32LittleEndian(param[0x14..], 1);

        return ctx.Memory.TryWrite(paramAddress, param)
            ? SetReturn(ctx, 0)
            : SetReturn(ctx, AudioOut2ErrorInvalidPointer);
    }

    [SysAbiExport(
        Nid = "pDmme7Bgm6E",
        ExportName = "sceAudioOut2ContextQueryMemory",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2ContextQueryMemory(CpuContext ctx)
    {
        // ABI: int32_t sceAudioOut2ContextQueryMemory(const SceAudioOut2ContextParam *pParams,
        // size_t *pMemorySize) — rdi is the param block, rsi is the one and only out pointer.
        var paramAddress = ctx[CpuRegister.Rdi];
        var memorySizeAddress = ctx[CpuRegister.Rsi];
        if (paramAddress == 0 || memorySizeAddress == 0)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        var contextMemorySize = (ulong)AudioOut2ContextMemorySize;
        Span<byte> param = stackalloc byte[AudioOut2ContextParamSize];
        if (ctx.Memory.TryRead(paramAddress, param))
        {
            var queueDepth = BinaryPrimitives.ReadUInt32LittleEndian(param[0x0C..]);
            if (queueDepth == 0)
            {
                queueDepth = 4;
            }

            contextMemorySize = checked(0x10000UL + (queueDepth * 0x590UL));
        }

        Span<byte> memorySize = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(memorySize, contextMemorySize);
        Console.Error.WriteLine(
            $"[LOADER][TRACE] audio_out2.context-query-memory " +
            $"out=0x{memorySizeAddress:X} size=0x{contextMemorySize:X}");
        return ctx.Memory.TryWrite(memorySizeAddress, memorySize)
            ? SetReturn(ctx, 0)
            : SetReturn(ctx, AudioOut2ErrorInvalidPointer);
    }

    [SysAbiExport(
        Nid = "0x6o1VVAYSY",
        ExportName = "sceAudioOut2ContextCreate",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2ContextCreate(CpuContext ctx)
    {
        var paramAddress = ctx[CpuRegister.Rdi];
        var memoryAddress = ctx[CpuRegister.Rsi];
        var memorySize = ctx[CpuRegister.Rdx];
        // ABI: sceAudioOut2ContextCreate(const SceAudioOut2ContextParam *pParams,
        // void *pBuffer, size_t szBufferSize, SceAudioOut2ContextHandle *phCtx).
        var outContextAddress = ctx[CpuRegister.Rcx];
        if (paramAddress == 0 || memoryAddress == 0 || outContextAddress == 0)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        if (memorySize == 0)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidParam);
        }

        // Prospero AudioOut2 context params are port/queue config, not an AudioOut
        // open-style frequency/channel block. Sample rate is fixed at 48 kHz.
        uint frequency = 48000;
        uint grain = 256;
        uint queueDepth = 4;
        Span<byte> param = stackalloc byte[AudioOut2ContextParamSize];
        if (ctx.Memory.TryRead(paramAddress, param))
        {
            var qd = BinaryPrimitives.ReadUInt32LittleEndian(param[0x0C..]);
            var ng = BinaryPrimitives.ReadUInt32LittleEndian(param[0x10..]);
            if (qd is >= 1 and <= 32) queueDepth = qd;
            if (ng is >= 64 and <= 0x4000) grain = ng;
            TraceAudioOut2($"context-param address=0x{paramAddress:X} bytes={Convert.ToHexString(param)}");
        }

        var handle = (ulong)Interlocked.Increment(ref _nextContextHandle);
        // Backend is bound lazily on first real Push (primary vs secondary device).
        Contexts[handle] = new ContextState(handle, frequency, grain, queueDepth, backend: null);
        TraceAudioOut2(
            $"context-create handle=0x{handle:X} frequency={frequency} grain={grain} " +
            $"queue={queueDepth} memory=0x{memoryAddress:X} size=0x{memorySize:X} backend=pending");
        return TryWriteUInt64(ctx, outContextAddress, handle)
            ? SetReturn(ctx, 0)
            : SetReturn(ctx, AudioOut2ErrorInvalidPointer);
    }

    [SysAbiExport(
        Nid = "on6ZH7Abo10",
        ExportName = "sceAudioOut2ContextDestroy",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2ContextDestroy(CpuContext ctx)
    {
        var contextHandle = ctx[CpuRegister.Rdi];
        Contexts.TryRemove(contextHandle, out _);
        foreach (var (producer, context) in Producers)
        {
            if (context.Handle == contextHandle)
                Producers.TryRemove(new KeyValuePair<ulong, ContextState>(producer, context));
        }

        foreach (var (portHandle, port) in Ports)
        {
            if (port.ContextHandle != contextHandle ||
                !Ports.TryRemove(portHandle, out var removedPort))
            {
                continue;
            }

            Interlocked.Exchange(ref removedPort.PcmData, null);
            removedPort.PcmAddress = 0;
        }

        lock (HostBackendGate)
        {
            if (ControllerBackends.Remove(contextHandle, out var controller))
            {
                controller?.Dispose();
            }
        }

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "DxGyV8dtOR8",
        ExportName = "sceAudioOut2ContextBedWrite",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2ContextBedWrite(CpuContext ctx)
    {
        var n = Interlocked.Increment(ref _bedWriteTraceCount);
        if (n <= 8 || n % 500 == 0)
        {
            TraceAudioOut2(
                $"context-bed-write#{n} context=0x{ctx[CpuRegister.Rdi]:X} " +
                $"rsi=0x{ctx[CpuRegister.Rsi]:X} rdx=0x{ctx[CpuRegister.Rdx]:X} " +
                $"rcx=0x{ctx[CpuRegister.Rcx]:X} r8=0x{ctx[CpuRegister.R8]:X} " +
                $"r9=0x{ctx[CpuRegister.R9]:X}");

            Span<byte> probe = stackalloc byte[0x40];
            foreach (var (name, address) in new[]
            {
                ("rsi", ctx[CpuRegister.Rsi]),
                ("rdx", ctx[CpuRegister.Rdx]),
                ("rcx", ctx[CpuRegister.Rcx]),
                ("r8", ctx[CpuRegister.R8]),
                ("r9", ctx[CpuRegister.R9]),
            })
            {
                if (address != 0 && ctx.Memory.TryRead(address, probe))
                {
                    TraceAudioOut2(
                        $"context-bed-write-probe#{n} {name}=0x{address:X} " +
                        $"bytes={Convert.ToHexString(probe)}");
                }
            }
        }

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "aII9h5nli9U",
        ExportName = "sceAudioOut2ContextPush",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2ContextPush(CpuContext ctx)
    {
        // ABI: sceAudioOut2ContextPush(ctx, blocking). RSI is a blocking flag
        // (observed 1), not a PCM pointer. PCM is attached earlier via
        // PortSetAttributes(attribute_id=PCM) and flushed here.
        var handle = ctx[CpuRegister.Rdi];
        var blocking = unchecked((uint)ctx[CpuRegister.Rsi]);
        if (Interlocked.Increment(ref _pushTraceCount) <= 8)
        {
            TraceAudioOut2($"context-push handle=0x{handle:X} blocking={blocking}");
        }

        if (!Contexts.TryGetValue(handle, out var context))
        {
            return SetReturn(ctx, 0);
        }

        context.PushSeen = true;
        if (GuestThreadExecution.CurrentGuestThreadHandle is var producer and not 0 &&
            (!Producers.TryGetValue(producer, out var lastContext) || !ReferenceEquals(lastContext, context)))
        {
            Producers[producer] = context;
        }

        // A blocking push waits while the guest clock stands still (GuestClockHold): the device would otherwise take the
        // game's audio through a hold in which no guest time passes.
        if (blocking != 0)
        {
            GuestClockHold.WaitWhilePaused();
        }

        _lastPushTimestamp = Stopwatch.GetTimestamp();

        // Host Submit already blocks on the output queue; software pacing covers grains with nothing
        // queued, once per grain whichever of Advance and Push comes first.
        var submitted = TrySubmitContextAudio(ctx, context);
        var advancedGrain = Interlocked.Exchange(ref context.AdvancedGrainStart, 0);
        if (submitted)
        {
            context.DevicePaced = true;
        }

        if (submitted || advancedGrain == 1)
        {
            if (blocking != 0)
            {
                WaitForDeviceSlot(context);
            }
        }
        else
        {
            // Push is the blocking point of a grain: it waits for the grain an Advance claimed, or
            // claims one itself when the title does not advance separately.
            ContextState.SleepUntil(context.QueueSlotFree(advancedGrain != 0 ? advancedGrain : context.ReserveGrain()));
        }

        return SetReturn(ctx, 0);
    }

    // SHARPEMU_AUDIOOUT2_ADVANCE_SLEEP=1 keeps the clock sleep in Advance even when the device paces
    // a context its title also pushes.
    private static readonly bool AdvanceSleepsWhenDevicePaced =
        Environment.GetEnvironmentVariable("SHARPEMU_AUDIOOUT2_ADVANCE_SLEEP") == "1";

    [SysAbiExport(
        Nid = "PE2zHMqLSHs",
        ExportName = "sceAudioOut2ContextAdvance",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2ContextAdvance(CpuContext ctx)
    {
        if (Contexts.TryGetValue(ctx[CpuRegister.Rdi], out var state))
        {
            var submitted = TrySubmitContextAudio(ctx, state);
            if (submitted)
            {
                state.DevicePaced = true;
                // The host backend already blocked for this grain; the Push that follows must not.
                Volatile.Write(ref state.AdvancedGrainStart, 1);
            }
            else
            {
                // Advance moves the context one grain on without blocking; the Push that follows waits.
                var previous = Interlocked.Exchange(ref state.AdvancedGrainStart, state.ReserveGrain());
                if (previous != 0 && (!state.DevicePaced || !state.PushSeen || AdvanceSleepsWhenDevicePaced))
                {
                    // Two Advances without a Push: the earlier grain is waited for here. Not once the
                    // device paces a context its title pushes: the Push already waits for the device,
                    // and Wwise advances from a render job its audio thread waits for while holding
                    // its global lock, so a sleep here held that lock ~42 ms of every 43 and starved
                    // Black Myth: Wukong's bank loading (its world load crawled for over ten minutes).
                    ContextState.SleepUntil(state.QueueSlotFree(previous));
                }
            }
        }

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "R7d0F1g2qsU",
        ExportName = "sceAudioOut2ContextGetQueueLevel",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2ContextGetQueueLevel(CpuContext ctx)
    {
        // ABI out is a 32-bit queue depth (GTA compares dword [out] to 4). A
        // uint64 write into a stack slot at [rbp-0x14] next to the canary at
        // [rbp-0x10] zeroed the canary low half and killed Bink Snd @ eboot+0xAE36.
        var outLevelAddress = ctx[CpuRegister.Rsi];
        var outAvailableAddress = ctx[CpuRegister.Rdx];

        // Titles size their rendering by these: Wwise renders exactly puiAvailableQueues grains per
        // update and pushes them non-blocking, so a queue always reported empty made it render a
        // full queue every update and block in Push while holding its audio lock.
        var hasContext = Contexts.TryGetValue(ctx[CpuRegister.Rdi], out var context);
        var queued = hasContext ? QueuedGrains(context!) : 0u;
        Span<byte> level = stackalloc byte[sizeof(uint)];
        if (outLevelAddress != 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(level, queued);
            if (!ctx.Memory.TryWrite(outLevelAddress, level))
            {
                return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }
        }

        if (outAvailableAddress != 0 &&
            outAvailableAddress != outLevelAddress &&
            IsWritableOutBuffer(outAvailableAddress))
        {
            var available = hasContext ? context!.QueueDepth - queued : 4u;
            BinaryPrimitives.WriteUInt32LittleEndian(level, available);
            if (!ctx.Memory.TryWrite(outAvailableAddress, level))
            {
                return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }
        }

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "Q8DZkKQ-SYc",
        ExportName = "sceAudioOut2LoContextGetQueueLevel",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2LoContextGetQueueLevel(CpuContext ctx) =>
        AudioOut2ContextGetQueueLevel(ctx);

    [SysAbiExport(
        Nid = "8XTArSPyWHk",
        ExportName = "sceAudioOut2PortSetAttributes",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2PortSetAttributes(CpuContext ctx)
    {
        // sceAudioOut2PortSetAttributes(port, attributes*, num).
        // Attribute id 0 = PCM; value points at { const void* data }.
        var portHandle = ctx[CpuRegister.Rdi];
        var attributesAddress = ctx[CpuRegister.Rsi];
        var attributeCount = unchecked((uint)ctx[CpuRegister.Rdx]);
        var attributeStride = unchecked((uint)ctx[CpuRegister.Rcx]);
        var traceCall = Interlocked.Increment(ref _attributeCallTraceCount);
        if (traceCall <= 8 && attributesAddress != 0)
        {
            Span<byte> descriptorProbe = stackalloc byte[0x40];
            if (ctx.Memory.TryRead(attributesAddress, descriptorProbe))
            {
                TraceAudioOut2(
                    $"port-set-attributes-raw#{traceCall} port=0x{portHandle:X} " +
                    $"count={attributeCount} stride={attributeStride} address=0x{attributesAddress:X} " +
                    $"bytes={Convert.ToHexString(descriptorProbe)}");

                Span<byte> targetProbe = stackalloc byte[0x20];
                for (var offset = 0; offset <= descriptorProbe.Length - sizeof(ulong); offset += sizeof(ulong))
                {
                    var candidate = BinaryPrimitives.ReadUInt64LittleEndian(descriptorProbe[offset..]);
                    if (!IsWritableOutBuffer(candidate) ||
                        !ctx.Memory.TryRead(candidate, targetProbe))
                    {
                        continue;
                    }

                    TraceAudioOut2(
                        $"port-set-attributes-target#{traceCall} offset=0x{offset:X} " +
                        $"address=0x{candidate:X} bytes={Convert.ToHexString(targetProbe)}");
                }
            }
            else
            {
                TraceAudioOut2(
                    $"port-set-attributes-raw#{traceCall} read-failed address=0x{attributesAddress:X} " +
                    $"count={attributeCount} stride={attributeStride}");
            }
        }

        if (!Ports.TryGetValue(portHandle, out var port))
        {
            return SetReturn(ctx, 0);
        }

        if (attributeCount == 0 || attributesAddress == 0)
        {
            return SetReturn(ctx, 0);
        }

        if (attributeCount > 32)
        {
            attributeCount = 32;
        }

        Span<byte> entry = stackalloc byte[AttributeEntrySize];
        Span<byte> pcm = stackalloc byte[8];
        Span<byte> word = stackalloc byte[sizeof(uint)];
        for (uint i = 0; i < attributeCount; i++)
        {
            if (!ctx.Memory.TryRead(attributesAddress + (i * AttributeEntrySize), entry))
            {
                break;
            }

            var attributeId = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            var valueAddress = BinaryPrimitives.ReadUInt64LittleEndian(entry[0x08..]);
            var valueSize = BinaryPrimitives.ReadUInt64LittleEndian(entry[0x10..]);
            if (valueAddress == 0)
            {
                continue;
            }

            if (attributeId is PortAttributeIdGain or PortAttributeIdPassthrough or PortAttributeIdAmbisonics)
            {
                if (valueSize < sizeof(uint) || !ctx.Memory.TryRead(valueAddress, word))
                {
                    continue;
                }

                var value = BinaryPrimitives.ReadUInt32LittleEndian(word);
                switch (attributeId)
                {
                    case PortAttributeIdGain:
                        var gain = BitConverter.UInt32BitsToSingle(value);
                        if (float.IsFinite(gain))
                        {
                            port.Gain = gain;
                        }

                        break;
                    case PortAttributeIdPassthrough:
                        port.Passthrough = value;
                        break;
                    default:
                        port.Ambisonics = value;
                        break;
                }

                continue;
            }

            if (attributeId != PortAttributeIdPcm || valueSize < 8)
            {
                continue;
            }

            if (!ctx.Memory.TryRead(valueAddress, pcm))
            {
                continue;
            }

            var pcmAddress = BinaryPrimitives.ReadUInt64LittleEndian(pcm);
            byte[]? pcmData = null;
            if (pcmAddress != 0 &&
                TryDecodeDataFormat(port.DataFormat, out var channels, out var bytesPerSample, out _) &&
                IsSnapshotPcmPort(port, channels))
            {
                int byteLength;
                try
                {
                    byteLength = checked((int)port.GrainSamples * channels * bytesPerSample);
                }
                catch (OverflowException)
                {
                    return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
                }

                pcmData = RentPortPcmSnapshot(port, byteLength);
                if (!ctx.Memory.TryRead(pcmAddress, pcmData))
                {
                    RecyclePortPcmSnapshot(port, pcmData);
                    return SetReturn(ctx, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
                }
            }

            port.PcmAddress = pcmAddress;
            if (Interlocked.Exchange(ref port.PcmData, pcmData) is { } replaced)
            {
                RecyclePortPcmSnapshot(port, replaced);
            }
            var n = Interlocked.Increment(ref _attributePcmTraceCount);
            if (n <= 8 || n % 500 == 0)
            {
                TraceAudioOut2(
                    $"port-set-pcm#{n} port=0x{portHandle:X} pcm=0x{port.PcmAddress:X} " +
                    $"bytes={pcmData?.Length ?? 0} format=0x{port.DataFormat:X} " +
                    $"grains={port.GrainSamples}");
            }
        }

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "JK2wamZPzwM",
        ExportName = "sceAudioOut2PortCreate",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2PortCreate(CpuContext ctx)
    {
        // ABI: sceAudioOut2PortCreate(SceAudioOut2ContextHandle hCtx,
        // const SceAudioOut2PortParam *pParams, SceAudioOut2PortHandle *phVPort) —
        var contextHandle = ctx[CpuRegister.Rdi];
        var paramAddress = ctx[CpuRegister.Rsi];
        var outPortAddress = ResolveGuestOutBuffer(ctx[CpuRegister.Rdx], ctx[CpuRegister.Rcx]);
        var traceCreate = Interlocked.Increment(ref _portCreateTraceCount);
        if (outPortAddress == 0)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        ushort portType = 0;
        uint dataFormat = 0x0000_0200; // float stereo default
        uint samplingFrequency = 48000;
        uint grainSamples = 256;
        if (Contexts.TryGetValue(contextHandle, out var context))
        {
            grainSamples = context.GrainSamples;
            samplingFrequency = context.Frequency;
        }

        if (paramAddress != 0)
        {
            Span<byte> param = stackalloc byte[PortParamSize];
            if (ctx.Memory.TryRead(paramAddress, param))
            {
                if (traceCreate <= 8 || traceCreate % 500 == 0)
                {
                    TraceAudioOut2(
                        $"port-create-param#{traceCreate} context=0x{contextHandle:X} " +
                        $"address=0x{paramAddress:X} out=0x{outPortAddress:X} " +
                        $"bytes={Convert.ToHexString(param)}");
                }

                portType = BinaryPrimitives.ReadUInt16LittleEndian(param);
                dataFormat = BinaryPrimitives.ReadUInt32LittleEndian(param[0x04..]);
                var freq = BinaryPrimitives.ReadUInt32LittleEndian(param[0x08..]);
                if (freq is >= 8000 and <= 192000)
                {
                    samplingFrequency = freq;
                }
            }
        }

        var portId = (uint)Interlocked.Increment(ref _nextPortId);
        // Handle encodes only the low type byte; PortState keeps the full type
        // so object ports (0x01xx) can still be filtered at submit time.
        var handle = 0x2000_0000UL | ((ulong)(portType & 0xFF) << 16) | portId;
        var portState = new PortState(
            handle,
            contextHandle,
            portType,
            dataFormat,
            samplingFrequency,
            grainSamples);
        Ports[handle] = portState;
        if (!TryWriteUInt64(ctx, outPortAddress, handle))
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        TraceAudioOut2(
            $"port-create handle=0x{handle:X} ctx=0x{contextHandle:X} type=0x{portType:X} " +
            $"format=0x{dataFormat:X} freq={samplingFrequency} out=0x{outPortAddress:X}");
        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "gatEUKG+Ea4",
        ExportName = "sceAudioOut2PortGetState",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2PortGetState(CpuContext ctx)
    {
        // ABI: sceAudioOut2PortGetState(SceAudioOut2PortHandle hVPort,
        // SceAudioOut2PortState *pOutState) — rsi is the only out pointer and the
        // write is exactly sizeof(SceAudioOut2PortState) == 0x40, stack or heap.
        var portHandle = ctx[CpuRegister.Rdi];
        var stateAddress = ctx[CpuRegister.Rsi];
        if (stateAddress == 0)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        if (IsGuestStackAddress(stateAddress) &&
            !(AllowStackOut("portstate") && Ports.ContainsKey(portHandle)))
        {
            TraceAudioOut2(
                $"port-get-state skip-stack handle=0x{portHandle:X} state=0x{stateAddress:X}");
            return SetReturn(ctx, 0);
        }

        Span<byte> state = stackalloc byte[PortStateSize];
        state.Clear();
        byte channels = 2;
        if (Ports.TryGetValue(portHandle, out var port) &&
            TryDecodeDataFormat(port.DataFormat, out var decodedChannels, out _, out _))
        {
            channels = (byte)Math.Clamp(decodedChannels, 1, SpeakerMax);
        }

        // A pad speaker port that plays on the controller's speaker reports that output.
        BinaryPrimitives.WriteUInt16LittleEndian(
            state[0x00..],
            port is not null && (port.PortType & 0xFF) == AudioOut2PortTypePadSpeaker && ControllerTakes(port)
                ? PortStateOutputConnectedController
                : PortStateOutputConnectedPrimary);
        state[0x02] = channels;
        BinaryPrimitives.WriteInt16LittleEndian(state[0x04..], 127);

        if (!ctx.Memory.TryWrite(stateAddress, state))
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        var traceState = Interlocked.Increment(ref _portStateTraceCount);
        if (traceState <= 8 || traceState % 500 == 0)
        {
            TraceAudioOut2(
                $"port-get-state#{traceState} handle=0x{portHandle:X} state=0x{stateAddress:X} " +
                $"bytes={Convert.ToHexString(state)}");
        }

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "4dq2rblWlg0",
        ExportName = "sceAudioOut2ContextSetAttributes",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2ContextSetAttributes(CpuContext ctx)
    {
        // ABI: sceAudioOut2ContextSetAttributes(SceAudioOut2ContextHandle hCtx,
        // const SceAudioOut2Attribute *pAttribute, uint32_t uiNumAttributes).
        var attributeAddress = ctx[CpuRegister.Rsi];
        var count = unchecked((uint)ctx[CpuRegister.Rdx]);
        return SetReturn(
            ctx,
            count != 0 && attributeAddress == 0 ? AudioOut2ErrorInvalidPointer : 0);
    }

    [SysAbiExport(
        Nid = "bkBN+CMLwRc",
        ExportName = "sceAudioOut2GetSystemState",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2GetSystemState(CpuContext ctx)
    {
        // ABI: sceAudioOut2GetSystemState(SceAudioOut2SystemState *outStates) —
        // one out pointer, exactly sizeof(SceAudioOut2SystemState) == 0x40. loudness
        // stays 0.0f because the host mixer runs no loudness meter.
        var stateAddress = ctx[CpuRegister.Rdi];
        if (stateAddress == 0)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        Span<byte> state = stackalloc byte[SystemStateSize];
        state.Clear();
        return ctx.Memory.TryWrite(stateAddress, state)
            ? SetReturn(ctx, 0)
            : SetReturn(ctx, AudioOut2ErrorInvalidPointer);
    }

    [SysAbiExport(
        Nid = "DImz2Ft9E2g",
        ExportName = "sceAudioOut2GetSpeakerInfo",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2GetSpeakerInfo(CpuContext ctx)
    {
        // ABI: sceAudioOut2GetSpeakerInfo(SceAudioOut2SpeakerInfo *outInfo,
        // uint32_t flags) — rdi is the out struct, esi is a flag word (never a
        // pointer). The write is exactly sizeof(SceAudioOut2SpeakerInfo) == 0x50.
        var infoAddress = ctx[CpuRegister.Rdi];
        if (infoAddress == 0)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        Span<byte> info = stackalloc byte[SpeakerInfoSize];
        info.Clear();
        //   +0x00 u8  type          = SPEAKER_TYPE_TV
        //   +0x04 u32 availableBits = FRONT_LEFT | FRONT_RIGHT
        //   +0x08 u32 flags         = 0 (no 3D, not mono-forced)
        //   +0x10 SceAudioOut2SpeakerAngle aSpeakerAngle[16] { s16 azimuth, s16 elevation }
        info[0x00] = SpeakerTypeTv;
        const uint stereoBits =
            (1u << 0 /* SCE_AUDIO_OUT2_SPEAKER_FRONT_LEFT */) |
            (1u << 1 /* SCE_AUDIO_OUT2_SPEAKER_FRONT_RIGHT */);
        BinaryPrimitives.WriteUInt32LittleEndian(info[0x04..], stereoBits);
        BinaryPrimitives.WriteInt16LittleEndian(info[SpeakerInfoAngleOffset..], -30);
        BinaryPrimitives.WriteInt16LittleEndian(info[(SpeakerInfoAngleOffset + 4)..], 30);

        if (!ctx.Memory.TryWrite(infoAddress, info))
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        TraceAudioOut2(
            $"get-speaker-info out=0x{infoAddress:X} flags=0x{ctx[CpuRegister.Rsi]:X} " +
            $"bytes=0x{SpeakerInfoSize:X}");
        return SetReturn(ctx, 0);
    }

    // ABI: size_t sceAudioOut2GetSpeakerArrayMemorySize(uint32_t uiNumSpeakers,
    // uint8_t ucIs3d, uint8_t uiIsAmbisonics) — the size is the return value in rax.
    // The header does not document the object body, so the exact channel-scaled
    // size below is ours; never page-align it to a 64K slab.
    [SysAbiExport(
        Nid = "G1YOKDJYX2Y",
        ExportName = "sceAudioOut2GetSpeakerArrayMemorySize",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2GetSpeakerArrayMemorySize(CpuContext ctx)
    {
        var numChannels = (uint)ctx[CpuRegister.Rdi];
        if (numChannels == 0 || numChannels > SpeakerArrayMaxChannels)
        {
            numChannels = SpeakerArrayDefaultChannels;
        }

        var size = ComputeSpeakerArrayBytes(numChannels);
        TraceAudioOut2(
            $"speaker-array-get-size numSpeakers={numChannels} is3d={ctx[CpuRegister.Rsi] & 0xFF} " +
            $"isAmbisonics={ctx[CpuRegister.Rdx] & 0xFF} -> 0x{size:X}");
        ctx[CpuRegister.Rax] = unchecked((ulong)size);
        return size;
    }

    // ABI: sceAudioOut2GetSpeakerArrayCoefficients(handle,
    // SceAudioOut2Position pos, float fSpread, float *pCoefficients,
    // uint32_t uiNumCoefficients, uint8_t bHeightAware, float fDownmixSpreadRadius).
    // pos/fSpread/fDownmixSpreadRadius are SSE-class, so the integer slots are
    // rdi=handle, rsi=pCoefficients, edx=uiNumCoefficients, cl=bHeightAware.
    [SysAbiExport(
        Nid = "4BlZurolOAo",
        ExportName = "sceAudioOut2GetSpeakerArrayCoefficients",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2GetSpeakerArrayCoefficients(CpuContext ctx) =>
        WriteZeroSpeakerArrayCoefficients(
            ctx,
            ctx[CpuRegister.Rsi],
            unchecked((uint)ctx[CpuRegister.Rdx]),
            "coefficients");

    // ABI: sceAudioOut2GetSpeakerArrayAmbisonicsCoefficients(handle,
    // SceAudioOut2Ambisonics eAmbiChannel, float *pCoefficients,
    // uint32_t uiNumCoefficients) — all integer-class, so the buffer is rdx.
    [SysAbiExport(
        Nid = "28QqMnuuJ9Y",
        ExportName = "sceAudioOut2GetSpeakerArrayAmbisonicsCoefficients",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2GetSpeakerArrayAmbisonicsCoefficients(CpuContext ctx) =>
        WriteZeroSpeakerArrayCoefficients(
            ctx,
            ctx[CpuRegister.Rdx],
            unchecked((uint)ctx[CpuRegister.Rcx]),
            "ambisonics-coefficients");

    [SysAbiExport(
        Nid = "+k91hoTuoA8",
        ExportName = "sceAudioOut2SpeakerArrayCreate",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2SpeakerArrayCreate(CpuContext ctx)
    {
        // ABI: sceAudioOut2SpeakerArrayCreate(SceAudioOut2SpeakerArrayHandle *pHandle,
        // const SceAudioOut2SpeakerArrayParam *pVbapParams,
        // const SceAudioOut2AmbisonicsDecodeParam *pAmbiParams). rdi is the OUT handle
        // and rsi carries the speaker count plus the caller-owned pBuffer/szSize the
        // handle is meant to live in; there is no fourth "channels" argument.
        var outHandleAddress = ctx[CpuRegister.Rdi];
        var vbapParamAddress = ctx[CpuRegister.Rsi];
        var ambiParamAddress = ctx[CpuRegister.Rdx];
        if (outHandleAddress == 0)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        var channels = SpeakerArrayDefaultChannels;
        ulong guestBuffer = 0;
        ulong guestBufferSize = 0;
        if (vbapParamAddress != 0)
        {
            Span<byte> param = stackalloc byte[SpeakerArrayParamSize];
            if (ctx.Memory.TryRead(vbapParamAddress, param))
            {
                var numSpeakers =
                    BinaryPrimitives.ReadUInt32LittleEndian(param[SpeakerArrayParamNumSpeakersOffset..]);
                if (numSpeakers is >= 1 and <= SpeakerArrayMaxChannels)
                {
                    channels = numSpeakers;
                }

                guestBuffer = BinaryPrimitives.ReadUInt64LittleEndian(param[SpeakerArrayParamBufferOffset..]);
                guestBufferSize = BinaryPrimitives.ReadUInt64LittleEndian(param[SpeakerArrayParamSizeOffset..]);
            }
        }

        // The real library builds the array inside the caller's pBuffer and hands
        // that back as the handle. Fall back to an HLE allocation only when the
        // title did not provide (or under-sized) the buffer.
        var bytes = (ulong)ComputeSpeakerArrayBytes(channels);
        var memory = guestBuffer != 0 && guestBufferSize >= bytes ? guestBuffer : 0;
        if (memory == 0 && !TryAllocateSpeakerArrayMemory(ctx, bytes, out memory))
        {
            TraceAudioOut2($"speaker-array-create alloc-failed bytes=0x{bytes:X} channels={channels}");
            return SetReturn(ctx, AudioOut2ErrorOutOfMemory);
        }

        if (!InitializeSpeakerArrayObject(ctx, memory, channels))
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        SpeakerArrays[memory] = 0;
        if (!TryWriteUInt64(ctx, outHandleAddress, memory))
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        TraceAudioOut2(
            $"speaker-array-create handle=0x{memory:X} bytes=0x{bytes:X} channels={channels} " +
            $"vbap=0x{vbapParamAddress:X} ambi=0x{ambiParamAddress:X} out=0x{outHandleAddress:X} " +
            $"guestBuffer=0x{guestBuffer:X}");

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "erCWQR5eKiQ",
        ExportName = "sceAudioOut2SpeakerArrayDestroy",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2SpeakerArrayDestroy(CpuContext ctx)
    {
        SpeakerArrays.TryRemove(ctx[CpuRegister.Rdi], out _);
        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "cd+Rtw+D1x8",
        ExportName = "sceAudioOut2PortDestroy",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2PortDestroy(CpuContext ctx)
    {
        var portHandle = ctx[CpuRegister.Rdi];
        var removed = Ports.TryRemove(portHandle, out var port);
        if (port is not null && IsVibrationPort(port.PortType) && !ControllerTakes(port))
        {
            HapticRumble.Stop();
        }

        var n = Interlocked.Increment(ref _portDestroyTraceCount);
        if (n <= 8 || n % 500 == 0)
        {
            TraceAudioOut2(
                $"port-destroy#{n} handle=0x{portHandle:X} removed={removed} " +
                $"context=0x{port?.ContextHandle ?? 0:X} pcm=0x{port?.PcmAddress ?? 0:X} " +
                $"remaining={Ports.Count}");
        }

        return SetReturn(ctx, 0);
    }

    [SysAbiExport(
        Nid = "IaZXJ9M79uo",
        ExportName = "sceAudioOut2UserDestroy",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2UserDestroy(CpuContext ctx) => SetReturn(ctx, 0);

    [SysAbiExport(
        Nid = "xywYcRB7nbQ",
        ExportName = "sceAudioOut2UserCreate",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2UserCreate(CpuContext ctx)
    {
        // ABI: sceAudioOut2UserCreate(uint32_t userId,
        // SceAudioOut2UserHandle *pHandle) — pHandle is a uintptr_t out slot (8 bytes).
        var userId = unchecked((int)ctx[CpuRegister.Rdi]);
        var outUserAddress = ctx[CpuRegister.Rsi];
        if (outUserAddress == 0)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        // SCE_USER_SERVICE_USER_ID_INVALID is the only value the library rejects;
        // every other id maps onto the single local user this emulator exposes.
        if (userId == -1)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidUser);
        }

        var handle = (ulong)Interlocked.Increment(ref _nextUserHandle);
        return TryWriteUInt64(ctx, outUserAddress, handle)
            ? SetReturn(ctx, 0)
            : SetReturn(ctx, AudioOut2ErrorInvalidPointer);
    }

    // ABI: sceAudioOut2UserGetSupportedAttributes(SceAudioOut2UserHandle handle,
    // uint32_t *contextSupportedAttributes, uint32_t *portSupportedAttributes) — two
    // independent uint32 outs.
    [SysAbiExport(
        Nid = "iE8trxPKnAg",
        ExportName = "sceAudioOut2UserGetSupportedAttributes",
        Target = Generation.Gen5,
        LibraryName = "libSceAudioOut2")]
    public static int AudioOut2UserGetSupportedAttributes(CpuContext ctx)
    {
        var contextAttributesAddress = ctx[CpuRegister.Rsi];
        var portAttributesAddress = ctx[CpuRegister.Rdx];
        Span<byte> mask = stackalloc byte[sizeof(uint)];

        // Context attribute ids 0..4 and port attribute ids 0..13 exist in the
        // header; report them all as supported since nothing here rejects one.
        if (contextAttributesAddress != 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(mask, (1u << 5) - 1u);
            if (!ctx.Memory.TryWrite(contextAttributesAddress, mask))
            {
                return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
            }
        }

        if (portAttributesAddress != 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(mask, (1u << 14) - 1u);
            if (!ctx.Memory.TryWrite(portAttributesAddress, mask))
            {
                return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
            }
        }

        return SetReturn(ctx, 0);
    }

    // A float stream keeps the mix's headroom: the 16-bit stream clipped every peak above full scale before the host
    // applied its volume, which the host's float mixer does not. The queue cap is the same duration as the 16-bit one.
    private static IHostAudioStream OpenContextStream(uint frequency, out bool isFloat)
    {
        var audio = HostPlatform.Current.Audio;
        if (audio is IHostPcmAudioOutput pcm)
        {
            isFloat = true;
            return pcm.OpenPcmStream(frequency, channels: 2, HostPcmFormat.Float32, maxQueuedBytes: 256 * 1024);
        }

        isFloat = false;
        return audio.OpenStereoPcm16Stream(frequency, maxQueuedPcmBytes: 128 * 1024);
    }

    private static bool IsFloatBackend(IHostAudioStream backend)
    {
        lock (HostBackendGate)
        {
            return ReferenceEquals(backend, PrimaryBackend)
                ? PrimaryBackendFloat
                : ReferenceEquals(backend, SecondaryBackend) && SecondaryBackendFloat;
        }
    }

    private static IHostAudioStream? ResolveContextBackend(ContextState context, out string backendName)
    {
        lock (HostBackendGate)
        {
            if (PrimaryContextHandle == 0)
            {
                PrimaryContextHandle = context.Handle;
            }

            if (context.Handle == PrimaryContextHandle)
            {
                if (PrimaryBackend is null)
                {
                    try
                    {
                        var streamFactory = Volatile.Read(ref _streamFactoryForTests);
                        if (streamFactory is not null)
                        {
                            PrimaryBackend = streamFactory(context.Frequency);
                            PrimaryBackendName = PrimaryBackend is null ? "silent" : "test-primary";
                        }
                        else
                        {
                            PrimaryBackend = OpenContextStream(context.Frequency, out PrimaryBackendFloat);
                            PrimaryBackendName = HostPlatform.Current.Audio.BackendName + (PrimaryBackendFloat ? "-primary-f32" : "-primary");
                        }
                    }
                    catch (Exception exception)
                    {
                        PrimaryBackendName = "silent";
                        Console.Error.WriteLine(
                            $"[LOADER][WARN] AudioOut2 primary backend unavailable: {exception.Message}");
                    }
                }

                backendName = PrimaryBackendName;
                return PrimaryBackend;
            }

            if (SecondaryBackend is null)
            {
                try
                {
                    var streamFactory = Volatile.Read(ref _streamFactoryForTests);
                    if (streamFactory is not null)
                    {
                        SecondaryBackend = streamFactory(context.Frequency);
                        SecondaryBackendName = SecondaryBackend is null ? "silent" : "test-secondary";
                    }
                    else
                    {
                        SecondaryBackend = OpenContextStream(context.Frequency, out SecondaryBackendFloat);
                        SecondaryBackendName = HostPlatform.Current.Audio.BackendName + (SecondaryBackendFloat ? "-secondary-f32" : "-secondary");
                    }
                }
                catch (Exception exception)
                {
                    SecondaryBackendName = "silent";
                    Console.Error.WriteLine(
                        $"[LOADER][WARN] AudioOut2 secondary backend unavailable: {exception.Message}");
                }
            }

            backendName = SecondaryBackendName;
            return SecondaryBackend;
        }
    }

    internal static double DeviceSlotFreeThreshold(uint grainSamples, uint frequency, uint queueDepth) =>
        DeviceSlotFreeThreshold(grainSamples, frequency, queueDepth, DeviceCushionMilliseconds);

    internal static double DeviceSlotFreeThreshold(uint grainSamples, uint frequency, uint queueDepth, int cushionMilliseconds) =>
        cushionMilliseconds + (grainSamples * 1000.0 / frequency * Math.Max((long)queueDepth - 1, 0));

    // The guest thread's last push: a thread that pushed within the last ActiveProducerMilliseconds feeds a context now.
    [ThreadStatic]
    private static long _lastPushTimestamp;

    private const double ActiveProducerMilliseconds = 20;

    // A nap at most this long is the one an idle job worker takes between jobs.
    internal const ulong PreciseNapLimitMicroseconds = 1000;

    /// <summary>
    /// True when a short usleep on this thread must take only the time it asks for: the thread pushed into an AudioOut2
    /// context within the last 20 ms and the device holds less than its cushion. A host timer wait rounds a nap of
    /// 51 us up to about 0.5 ms, so a producer that naps between the jobs of each grain falls behind the device.
    /// </summary>
    public static bool ProducerNeedsPreciseNap(ulong microseconds)
    {
        if (microseconds > PreciseNapLimitMicroseconds ||
            _lastPushTimestamp == 0 ||
            !Producers.TryGetValue(GuestThreadExecution.CurrentGuestThreadHandle, out var context) ||
            !context.DevicePaced ||
            context.DeviceBackend is not { } backend)
        {
            return false;
        }

        var sincePush = (Stopwatch.GetTimestamp() - _lastPushTimestamp) * 1000.0 / Stopwatch.Frequency;
        return PreciseProducerNap(
            microseconds,
            sincePush,
            backend.QueuedMilliseconds,
            context.GrainSamples,
            context.Frequency);
    }

    private static int _preciseNappers;

    internal const int MaxPreciseNappers = 1;

    public static bool TryBeginPreciseNap(ulong microseconds)
    {
        if (!ProducerNeedsPreciseNap(microseconds))
        {
            return false;
        }

        if (Interlocked.Increment(ref _preciseNappers) <= MaxPreciseNappers)
        {
            return true;
        }

        Interlocked.Decrement(ref _preciseNappers);
        return false;
    }

    public static void EndPreciseNap() => Interlocked.Decrement(ref _preciseNappers);

    // A nap of at most PreciseNapLimitMicroseconds by a thread that pushed within the last ActiveProducerMilliseconds, while
    // the device reports less than its cushion less one grain (-1: it cannot report).
    internal static bool PreciseProducerNap(ulong microseconds, double millisecondsSincePush, int queuedMilliseconds,
        uint grainSamples, uint frequency) =>
        PreciseProducerNap(microseconds, millisecondsSincePush, queuedMilliseconds, grainSamples, frequency, DeviceCushionMilliseconds);

    internal static bool PreciseProducerNap(ulong microseconds, double millisecondsSincePush, int queuedMilliseconds,
        uint grainSamples, uint frequency, int cushionMilliseconds) =>
        microseconds <= PreciseNapLimitMicroseconds &&
        millisecondsSincePush >= 0 &&
        millisecondsSincePush < ActiveProducerMilliseconds &&
        queuedMilliseconds >= 0 &&
        queuedMilliseconds < cushionMilliseconds - (grainSamples * 1000.0 / frequency);

    /// <summary>
    /// Halves a usleep taken by a thread that feeds an AudioOut2 context while the device runs short,
    /// so a producer paced by fixed sleeps (CRI's mixer: 5 ms per 5.33 ms grain) can catch up.
    /// </summary>
    public static ulong ProducerSleepMicroseconds(ulong microseconds)
    {
        if (!Producers.TryGetValue(GuestThreadExecution.CurrentGuestThreadHandle, out var context) ||
            !context.DevicePaced ||
            context.DeviceBackend is not { } backend ||
            !Contexts.TryGetValue(context.Handle, out var live) ||
            !ReferenceEquals(live, context))
        {
            return microseconds;
        }

        return ShortenedProducerSleep(microseconds, context.GrainSamples, context.Frequency, backend.QueuedMilliseconds);
    }

    // Only the sleep between grains is shortened (at most two grains long),
    // and only while the device reports less than its cushion;
    // -1 means it cannot report, and the sleep is kept.
    internal static ulong ShortenedProducerSleep(ulong microseconds, uint grainSamples, uint frequency,
        int queuedMilliseconds)
    {
        var grainMilliseconds = grainSamples * 1000.0 / frequency;
        return queuedMilliseconds >= 0 &&
            queuedMilliseconds < DeviceCushionMilliseconds - grainMilliseconds &&
            microseconds <= grainMilliseconds * 2000.0
            ? microseconds / 2
            : microseconds;
    }

    private static void WaitForDeviceSlot(ContextState context)
    {
        var backend = ResolveContextBackend(context, out _);
        if (backend is null)
        {
            return;
        }

        var limit = context.DeviceSlotFreeMilliseconds;
        var deadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 4);
        int queued;
        while ((queued = backend.QueuedMilliseconds) > limit &&
               Stopwatch.GetTimestamp() < deadline &&
               !HostSessionControl.IsShutdownRequested)
        {
            Thread.Sleep((int)Math.Clamp(Math.Ceiling(queued - limit), 1, 50));
        }
    }

    private static uint QueuedGrains(ContextState context)
    {
        if (context.DevicePaced)
        {
            var backend = ResolveContextBackend(context, out _);
            var queuedMilliseconds = backend?.QueuedMilliseconds ?? -1;
            if (queuedMilliseconds >= 0)
            {
                return context.DeviceQueuedGrains(queuedMilliseconds);
            }
        }

        return context.ClockQueuedGrains();
    }

    private static bool TrySubmitContextAudio(CpuContext ctx, ContextState context)
    {
        var frames = checked((int)context.GrainSamples);
        if (frames <= 0)
        {
            return false;
        }

        lock (HostSubmitGate)
        {
            var mix = ArrayPool<float>.Shared.Rent(frames * 2);
            var output = ArrayPool<byte>.Shared.Rent(frames * 2 * sizeof(float));
            try
            {
                mix.AsSpan(0, frames * 2).Clear();
                var mixedPorts = 0;
                var hapticPorts = 0;
                var hapticLeft = 0f;
                var hapticRight = 0f;
                float[]? controllerMix = null;
                foreach (var port in Ports.Values)
                {
                    if (port.ContextHandle != context.Handle ||
                        !TryDecodeDataFormat(port.DataFormat, out var ch, out var bps, out var isFloat))
                    {
                        continue;
                    }

                    if (ControllerTakes(port))
                    {
                        var padBytes = frames * ch * bps;
                        if (TakePortPcmSnapshot(port) is { } padPcm)
                        {
                            if (padPcm.Length >= padBytes)
                            {
                                if (controllerMix is null)
                                {
                                    controllerMix = ArrayPool<float>.Shared.Rent(frames * ControllerChannelCount);
                                    controllerMix.AsSpan(0, frames * ControllerChannelCount).Clear();
                                }

                                MixPortIntoController(
                                    padPcm.AsSpan(0, padBytes),
                                    controllerMix,
                                    frames,
                                    ch,
                                    bps,
                                    isFloat,
                                    port.Gain,
                                    (port.PortType & 0xFF) == AudioOut2PortTypePadSpeaker ? 0 : 2);
                            }

                            RecyclePortPcmSnapshot(port, padPcm);
                        }

                        continue;
                    }

                    if (IsVibrationPort(port.PortType))
                    {
                        hapticPorts++;
                        var hapticBytes = frames * ch * bps;
                        if (TakePortPcmSnapshot(port) is { } hapticPcm)
                        {
                            if (hapticPcm.Length >= hapticBytes)
                            {
                                HapticRumble.MeasurePeaks(
                                    hapticPcm.AsSpan(0, hapticBytes),
                                    frames,
                                    ch,
                                    bps,
                                    isFloat,
                                    port.Gain,
                                    ref hapticLeft,
                                    ref hapticRight);
                            }

                            RecyclePortPcmSnapshot(port, hapticPcm);
                        }

                        continue;
                    }

                    var pcmData = TakePortPcmSnapshot(port);
                    if (pcmData is null)
                    {
                        continue;
                    }

                    try
                    {
                        if (!TryGetStereoGains(
                                port.PortType,
                                ch,
                                port.Gain,
                                port.Ambisonics,
                                port.Passthrough,
                                out var leftGain,
                                out var rightGain))
                        {
                            continue;
                        }

                        var byteLength = checked(frames * ch * bps);
                        if (byteLength <= 0 || byteLength > checked(frames * 16 * sizeof(float)))
                        {
                            continue;
                        }

                        if (pcmData.Length < byteLength)
                        {
                            continue;
                        }

                        MixPortIntoStereo(
                            pcmData.AsSpan(0, byteLength),
                            mix.AsSpan(0, frames * 2),
                            frames,
                            ch,
                            bps,
                            isFloat,
                            leftGain,
                            rightGain);
                        mixedPorts++;
                    }
                    finally
                    {
                        RecyclePortPcmSnapshot(port, pcmData);
                    }
                }

                if (controllerMix is not null && EnsureControllerBackend(context.Handle, context.Frequency) is { } controller)
                {
                    var controllerOutput = ArrayPool<byte>.Shared.Rent(frames * ControllerChannelCount * sizeof(float));
                    try
                    {
                        controller.Submit(WriteFloatOutput(controllerMix.AsSpan(0, frames * ControllerChannelCount), controllerOutput, out _));
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(controllerOutput);
                        ArrayPool<float>.Shared.Return(controllerMix);
                    }
                }

                if (hapticPorts > 0)
                {
                    HapticRumble.Update(hapticLeft, hapticRight, frames / (double)context.Frequency);
                }

                if (mixedPorts == 0)
                {
                    TraceSubmitSkipped(context, frames, "no-ports");
                    return false;
                }

                var backend = ResolveContextBackend(context, out var backendName);
                if (backend is null)
                {
                    TraceSubmitSkipped(context, frames, "no-backend");
                    return false;
                }

                float peak;
                var isFloatBackend = IsFloatBackend(backend);
                var outputSpan = isFloatBackend
                    ? WriteFloatOutput(mix.AsSpan(0, frames * 2), output, out peak)
                    : WritePcm16Output(mix.AsSpan(0, frames * 2), output, out peak);
                context.DeviceBackend = backend;

                var n = Interlocked.Increment(ref _submitTraceCount);
                if (n <= 8 || n % 500 == 0)
                {
                    TraceAudioOut2(
                        $"context-submit#{n} handle=0x{context.Handle:X} frames={frames} " +
                        $"ports={mixedPorts} peak={peak:F4} backend={backendName}");
                }

                return SubmitWithReserve(context, backend, outputSpan, mix.AsSpan(0, frames * 2), frames, isFloatBackend);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(mix);
                ArrayPool<byte>.Shared.Return(output);
            }
        }
    }

    private static readonly long ReserveBaseMicroseconds =
        int.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_AUDIO_RESERVE_MS"), out var reserveMilliseconds)
            ? Math.Clamp(reserveMilliseconds, 0, 200) * 1000L
            : 20_000L;

    private static readonly bool GrainStretchEnabled =
        Environment.GetEnvironmentVariable("SHARPEMU_AUDIO_STRETCH") != "0";

    private static readonly bool LogReserveStats = string.Equals(
        Environment.GetEnvironmentVariable("SHARPEMU_LOG_AUDIO_OUT2"),
        "1",
        StringComparison.Ordinal);

    private const long ReserveStepMicroseconds = 20_000;
    private const long ReserveLimitMicroseconds = 200_000;
    private const long ReserveRelaxMicroseconds = 10_000;
    private const long ReserveRelaxAfterMicroseconds = 60_000_000;
    private const long DropoutWindowMicroseconds = 300_000;
    private const float QuietSampleLimit = 0.001f;
    private const int MixChannels = 2;

    private static byte[] _silence = [];
    private static byte[] _stretchedOutput = [];
    private static float[] _stretchedMix = [];
    private static float[] _stretchMono = [];

    private static long TicksToMicroseconds(long ticks) => ticks * 1_000_000L / Stopwatch.Frequency;

    private static bool SubmitWithReserve(
        ContextState context,
        IHostAudioStream backend,
        ReadOnlySpan<byte> output,
        ReadOnlySpan<float> grain,
        int frames,
        bool isFloat)
    {
        var queuedMilliseconds = ReserveBaseMicroseconds == 0 ? -1 : backend.QueuedMilliseconds;
        if (queuedMilliseconds < 0)
        {
            return backend.Submit(output);
        }

        var now = Stopwatch.GetTimestamp();
        var grainMicroseconds = Math.Max(1L, frames * 1_000_000L / context.Frequency);
        var first = context.LastOutputTimestamp == 0;
        var ranDry = !first && queuedMilliseconds == 0;
        var reserve = Volatile.Read(ref context.ReserveMicroseconds);
        if (reserve == 0)
        {
            reserve = ReserveBaseMicroseconds;
            context.CalmSince = now;
        }

        if (ranDry && TicksToMicroseconds(now - context.LastOutputTimestamp) < DropoutWindowMicroseconds)
        {
            reserve = Math.Min(reserve + ReserveStepMicroseconds, ReserveLimitMicroseconds);
            context.CalmSince = now;
            context.StatsDropouts++;
        }
        else if (TicksToMicroseconds(now - context.CalmSince) >= ReserveRelaxAfterMicroseconds &&
                 reserve > ReserveBaseMicroseconds)
        {
            reserve = Math.Max(ReserveBaseMicroseconds, reserve - ReserveRelaxMicroseconds);
            context.CalmSince = now;
        }

        Volatile.Write(ref context.ReserveMicroseconds, reserve);
        context.LastOutputTimestamp = now;

        var payload = output;
        if (first || ranDry)
        {
            var silentGrains = (reserve + grainMicroseconds - 1) / grainMicroseconds;
            SubmitSilence(backend, checked((int)(output.Length * silentGrains)));
            context.RecentFrames = 0;
        }
        else
        {
            var queuedMicroseconds = queuedMilliseconds * 1000L;
            var quiet = IsQuietMix(grain);
            var high = (context.CushionMilliseconds * 1000L) + (context.QueueDepth * grainMicroseconds) + 10_000;
            if ((queuedMicroseconds > high && quiet) || queuedMicroseconds > high + 90_000)
            {
                context.StatsTrims++;
                RecordReserveStats(context, queuedMilliseconds);
                return true;
            }

            if (queuedMicroseconds * 2 < reserve)
            {
                if (quiet)
                {
                    SubmitSilence(backend, output.Length);
                    context.StatsSilentFills++;
                }
                else if (GrainStretchEnabled)
                {
                    var added = StretchMixGrain(
                        context.Recent.AsSpan(0, context.RecentFrames * MixChannels),
                        grain,
                        (int)context.Frequency,
                        ref _stretchedMix);
                    if (added > 0)
                    {
                        var stretchedSamples = (frames + added) * MixChannels;
                        var bytesPerSample = isFloat ? sizeof(float) : sizeof(short);
                        if (_stretchedOutput.Length < stretchedSamples * bytesPerSample)
                        {
                            _stretchedOutput = new byte[stretchedSamples * bytesPerSample];
                        }

                        payload = isFloat
                            ? WriteFloatOutput(_stretchedMix.AsSpan(0, stretchedSamples), _stretchedOutput, out _)
                            : WritePcm16Output(_stretchedMix.AsSpan(0, stretchedSamples), _stretchedOutput, out _);
                        context.StatsStretches++;
                        context.StatsStretchedFrames += added;
                    }
                }
            }
        }

        RememberRecentGrain(context, grain);
        RecordReserveStats(context, queuedMilliseconds);
        return backend.Submit(payload);
    }

    private static void SubmitSilence(IHostAudioStream backend, int bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        if (_silence.Length < bytes)
        {
            _silence = new byte[bytes];
        }

        _ = backend.Submit(_silence.AsSpan(0, bytes));
    }

    private static bool IsQuietMix(ReadOnlySpan<float> grain)
    {
        foreach (var sample in grain)
        {
            if (sample > QuietSampleLimit || sample < -QuietSampleLimit)
            {
                return false;
            }
        }

        return true;
    }

    private static void RememberRecentGrain(ContextState context, ReadOnlySpan<float> grain)
    {
        var keepFrames = (int)(context.Frequency / 50);
        var keep = keepFrames * MixChannels;
        if (context.Recent.Length < keep)
        {
            var grown = new float[keep];
            context.Recent.AsSpan(0, context.RecentFrames * MixChannels).CopyTo(grown);
            context.Recent = grown;
        }

        if (grain.Length >= keep)
        {
            grain[^keep..].CopyTo(context.Recent);
            context.RecentFrames = keepFrames;
            return;
        }

        var held = context.RecentFrames * MixChannels;
        var overflow = held + grain.Length - keep;
        if (overflow > 0)
        {
            context.Recent.AsSpan(overflow, held - overflow).CopyTo(context.Recent);
            held -= overflow;
        }

        grain.CopyTo(context.Recent.AsSpan(held));
        context.RecentFrames = (held + grain.Length) / MixChannels;
    }

    internal static int StretchMixGrain(ReadOnlySpan<float> history, ReadOnlySpan<float> grain, int frequency, ref float[] output)
    {
        var historyFrames = history.Length / MixChannels;
        var grainFrames = grain.Length / MixChannels;
        var total = historyFrames + grainFrames;
        var window = Math.Min(grainFrames, frequency / 200);
        var fade = Math.Min(grainFrames, frequency * 3 / 1000);
        var shortest = frequency / 400;
        var longest = Math.Min(frequency * 15 / 1000, total > window ? total - window : 0);
        if (window == 0 || fade == 0 || shortest == 0 || longest < shortest)
        {
            return 0;
        }

        if (_stretchMono.Length < total)
        {
            _stretchMono = new float[total];
        }

        var mono = _stretchMono;
        for (var frame = 0; frame < total; frame++)
        {
            mono[frame] = MixSample(history, grain, historyFrames, frame, 0) +
                          MixSample(history, grain, historyFrames, frame, 1);
        }

        var end = total - window;
        var endEnergy = 0f;
        for (var k = 0; k < window; k++)
        {
            endEnergy += mono[end + k] * mono[end + k];
        }

        var lag = shortest;
        var best = -2f;
        for (var period = shortest; period <= longest; period++)
        {
            var earlier = end - period;
            var dot = 0f;
            var energy = 0f;
            for (var k = 0; k < window; k++)
            {
                dot += mono[end + k] * mono[earlier + k];
                energy += mono[earlier + k] * mono[earlier + k];
            }

            var score = dot / MathF.Sqrt((energy * endEnergy) + 1e-20f);
            if (score > best)
            {
                best = score;
                lag = period;
            }
        }

        var outputSamples = (grainFrames + lag) * MixChannels;
        if (output.Length < outputSamples)
        {
            output = new float[outputSamples];
        }

        grain[..((grainFrames - fade) * MixChannels)].CopyTo(output);
        for (var frame = grainFrames - fade; frame < grainFrames; frame++)
        {
            var x = (frame - (grainFrames - fade) + 0.5f) / fade;
            var weight = 0.5f - (0.5f * MathF.Cos(MathF.PI * x));
            for (var channel = 0; channel < MixChannels; channel++)
            {
                output[(frame * MixChannels) + channel] =
                    ((1f - weight) * MixSample(history, grain, historyFrames, historyFrames + frame, channel)) +
                    (weight * MixSample(history, grain, historyFrames, historyFrames + frame - lag, channel));
            }
        }

        for (var frame = grainFrames; frame < grainFrames + lag; frame++)
        {
            for (var channel = 0; channel < MixChannels; channel++)
            {
                output[(frame * MixChannels) + channel] =
                    MixSample(history, grain, historyFrames, historyFrames + frame - lag, channel);
            }
        }

        return lag;
    }

    private static float MixSample(ReadOnlySpan<float> history, ReadOnlySpan<float> grain, int historyFrames, int frame, int channel) =>
        frame < historyFrames
            ? history[(frame * MixChannels) + channel]
            : grain[((frame - historyFrames) * MixChannels) + channel];

    private static void RecordReserveStats(ContextState context, int queuedMilliseconds)
    {
        if (!LogReserveStats)
        {
            return;
        }

        context.StatsGrains++;
        var now = Stopwatch.GetTimestamp();
        if (context.StatsWindowStart == 0)
        {
            context.StatsWindowStart = now;
            return;
        }

        var elapsed = now - context.StatsWindowStart;
        if (elapsed < Stopwatch.Frequency)
        {
            return;
        }

        var seconds = elapsed / (double)Stopwatch.Frequency;
        Console.Error.WriteLine(
            $"[PERF][AUDIO_MIX] ctx=0x{context.Handle:X} {seconds:F1}s " +
            $"grains/s={context.StatsGrains / seconds:F0} " +
            $"expected/s={context.Frequency / (double)context.GrainSamples:F0} " +
            $"queued_ms={queuedMilliseconds} " +
            $"reserve_ms={Volatile.Read(ref context.ReserveMicroseconds) / 1000} dropouts={context.StatsDropouts} " +
            $"stretches={context.StatsStretches} stretched_ms={context.StatsStretchedFrames * 1000.0 / context.Frequency:F0} " +
            $"silent_fills={context.StatsSilentFills} trims={context.StatsTrims}");

        context.StatsWindowStart = now;
        context.StatsGrains = 0;
        context.StatsDropouts = 0;
        context.StatsStretches = 0;
        context.StatsStretchedFrames = 0;
        context.StatsSilentFills = 0;
        context.StatsTrims = 0;
    }

    internal static byte[]? GetPortPcmSnapshotForTests(ulong portHandle)
    {
        if (!Ports.TryGetValue(portHandle, out var port))
        {
            return null;
        }

        var snapshot = Volatile.Read(ref port.PcmData);
        return snapshot?.ToArray();
    }

    internal static bool HasPortForTests(ulong portHandle) => Ports.ContainsKey(portHandle);

    internal static byte[]? TakePortPcmSnapshotForTests(ulong portHandle)
    {
        return Ports.TryGetValue(portHandle, out var port)
            ? TakePortPcmSnapshot(port)
            : null;
    }

    private static byte[]? TakePortPcmSnapshot(PortState port) =>
        Interlocked.Exchange(ref port.PcmData, null);

    private static void RecyclePortPcmSnapshot(PortState port, byte[] snapshot) =>
        Interlocked.CompareExchange(ref port.SparePcm, snapshot, null);

    private static byte[] RentPortPcmSnapshot(PortState port, int byteLength) =>
        Interlocked.Exchange(ref port.SparePcm, null) is { } spare && spare.Length == byteLength ? spare : new byte[byteLength];

    internal static void SetStreamFactoryForTests(Func<uint, IHostAudioStream?>? streamFactory) =>
        Volatile.Write(ref _streamFactoryForTests, streamFactory);

    internal static void ResetForTests()
    {
        Contexts.Clear();
        Ports.Clear();
        SpeakerArrays.Clear();
        Interlocked.Exchange(ref _nextContextHandle, 1);
        Interlocked.Exchange(ref _nextUserHandle, 1);
        Interlocked.Exchange(ref _nextPortId, 0);
        Interlocked.Exchange(ref _pushTraceCount, 0);
        Interlocked.Exchange(ref _submitTraceCount, 0);
        Interlocked.Exchange(ref _submitSkipTraceCount, 0);
        Interlocked.Exchange(ref _attributePcmTraceCount, 0);

        lock (HostBackendGate)
        {
            PrimaryBackend?.Dispose();
            SecondaryBackend?.Dispose();
            PrimaryBackend = null;
            SecondaryBackend = null;
            PrimaryBackendName = "none";
            SecondaryBackendName = "none";
            PrimaryBackendFloat = false;
            SecondaryBackendFloat = false;
            PrimaryContextHandle = 0;
            foreach (var controller in ControllerBackends.Values)
            {
                controller?.Dispose();
            }

            ControllerBackends.Clear();
        }

        Volatile.Write(ref _streamFactoryForTests, null);
        Volatile.Write(ref _controllerFactoryForTests, null);
    }

    private static bool IsMainOrBgmPort(ushort portType)
    {
        var kind = portType & 0xFF;
        return kind is 0 or 1;
    }

    internal static bool RoutesToSpeakers(ushort portType) => (portType & 0xFF) is 0 or 1 or 2;

    internal static (float Gain, uint Ambisonics, uint Passthrough)? PortMixAttributes(ulong portHandle) =>
        Ports.TryGetValue(portHandle, out var port) ? (port.Gain, port.Ambisonics, port.Passthrough) : null;

    internal static bool TryGetStereoGains(
        ushort portType,
        int channels,
        float gain,
        uint ambisonics,
        uint passthrough,
        out float left,
        out float right)
    {
        left = 0f;
        right = 0f;
        if (!RoutesToSpeakers(portType) || gain == 0f)
        {
            return false;
        }

        if (!IsObjectPort(portType) || channels != 1)
        {
            left = gain;
            right = gain;
            return true;
        }

        if (ambisonics == AmbisonicsNone)
        {
            left = passthrough == PassthroughRight ? 0f : passthrough == PassthroughLeft ? gain : gain * HalfPower;
            right = passthrough == PassthroughLeft ? 0f : passthrough == PassthroughRight ? gain : gain * HalfPower;
            return true;
        }

        // ACN orders the first order W, Y, Z, X; FuMa orders it W, X, Y, Z. Z and the higher orders
        // add nothing to a horizontal pair.
        var acn = ambisonics >= AmbisonicsAcnBase;
        var component = acn ? ambisonics - AmbisonicsAcnBase : ambisonics;
        if (component == 0)
        {
            left = gain * (acn ? AmbisonicsW : FumaW);
            right = left;
            return true;
        }

        if (component == (acn ? 1u : 2u))
        {
            left = gain * AmbisonicsY;
            right = -left;
            return true;
        }

        if (component == (acn ? 3u : 1u))
        {
            left = gain * AmbisonicsX;
            right = left;
            return true;
        }

        return false;
    }

    private static bool IsSnapshotPcmPort(PortState port, int channels) =>
        (RoutesToSpeakers(port.PortType) &&
         (port.PortType & 0xFF) != AudioOut2PortTypeVibration &&
         (!IsObjectPort(port.PortType) || channels == 1)) ||
        ControllerTakes(port) ||
        (HapticRumble.Enabled && IsVibrationPort(port.PortType));

    private static bool IsControllerPort(ushort portType) =>
        !IsObjectPort(portType) && (portType & 0xFF) is AudioOut2PortTypePadSpeaker or AudioOut2PortTypeVibration;

    private static bool IsVibrationPort(ushort portType) =>
        !IsObjectPort(portType) && (portType & 0xFF) == AudioOut2PortTypeVibration;

    // A pad speaker or vibration port plays on the controller's own output device, when the host has one.
    private static bool ControllerTakes(PortState port) =>
        IsControllerPort(port.PortType) && EnsureControllerBackend(port.ContextHandle, port.SamplingFrequency) is not null;

    private static IHostAudioStream? EnsureControllerBackend(ulong contextHandle, uint frequency)
    {
        lock (HostBackendGate)
        {
            if (ControllerBackends.TryGetValue(contextHandle, out var backend))
            {
                return backend;
            }

            var maxQueuedBytes = (int)(frequency * ControllerChannelCount * sizeof(float) * (long)ControllerQueueLimitMilliseconds / 1000);
            try
            {
                if (Volatile.Read(ref _streamFactoryForTests) is not null)
                {
                    // Tests choose the controller; without one there is none.
                    backend = Volatile.Read(ref _controllerFactoryForTests)?.Invoke(frequency);
                }
                else if (SdlHostAudio.TryOpenControllerStream(
                             HostPlatform.Current.Audio,
                             frequency,
                             maxQueuedBytes,
                             out var channels) is { } stream)
                {
                    if (channels == ControllerChannelCount)
                    {
                        backend = stream;
                    }
                    else
                    {
                        stream.Dispose();
                    }
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"[LOADER][WARN] AudioOut2 controller output unavailable: {exception.Message}");
            }

            ControllerBackends[contextHandle] = backend;
            return backend;
        }
    }

    // A port's first two channels onto a pair of the controller's four: the speaker pair at 0, the actuators at 2. A mono
    // port plays on both channels of its pair.
    internal static void MixPortIntoController(
        ReadOnlySpan<byte> source,
        Span<float> mix,
        int frames,
        int channels,
        int bytesPerSample,
        bool isFloat,
        float gain,
        int firstChannel)
    {
        var frameSize = channels * bytesPerSample;
        for (var frame = 0; frame < frames; frame++)
        {
            var frameBytes = source.Slice(frame * frameSize, frameSize);
            var first = ReadNormalizedSample(frameBytes, 0, bytesPerSample, isFloat);
            var second = channels == 1 ? first : ReadNormalizedSample(frameBytes, 1, bytesPerSample, isFloat);
            mix[(frame * ControllerChannelCount) + firstChannel] += first * gain;
            mix[(frame * ControllerChannelCount) + firstChannel + 1] += second * gain;
        }
    }

    internal static void SetControllerFactoryForTests(Func<uint, IHostAudioStream?>? controllerFactory) =>
        Volatile.Write(ref _controllerFactoryForTests, controllerFactory);

    internal static void MixPortIntoStereo(
        ReadOnlySpan<byte> source,
        Span<float> mix,
        int frames,
        int channels,
        int bytesPerSample,
        bool isFloat,
        float leftGain,
        float rightGain)
    {
        var frameSize = channels * bytesPerSample;
        for (var frame = 0; frame < frames; frame++)
        {
            var frameBytes = source.Slice(frame * frameSize, frameSize);
            float left;
            float right;
            if (channels >= 8)
            {
                var fl = ReadNormalizedSample(frameBytes, 0, bytesPerSample, isFloat);
                var fr = ReadNormalizedSample(frameBytes, 1, bytesPerSample, isFloat);
                var c = ReadNormalizedSample(frameBytes, 2, bytesPerSample, isFloat);
                var bl = ReadNormalizedSample(frameBytes, 4, bytesPerSample, isFloat);
                var br = ReadNormalizedSample(frameBytes, 5, bytesPerSample, isFloat);
                var sl = ReadNormalizedSample(frameBytes, 6, bytesPerSample, isFloat);
                var sr = ReadNormalizedSample(frameBytes, 7, bytesPerSample, isFloat);
                const float side = 0.70710678f;
                left = fl + (c * side) + (bl * side) + (sl * side);
                right = fr + (c * side) + (br * side) + (sr * side);
            }
            else
            {
                left = ReadNormalizedSample(frameBytes, 0, bytesPerSample, isFloat);
                right = channels == 1
                    ? left
                    : ReadNormalizedSample(frameBytes, 1, bytesPerSample, isFloat);
            }

            mix[frame * 2] += left * leftGain;
            mix[(frame * 2) + 1] += right * rightGain;
        }
    }

    internal static float ReadNormalizedSample(
        ReadOnlySpan<byte> frame,
        int channel,
        int bytesPerSample,
        bool isFloat)
    {
        var sample = frame.Slice(channel * bytesPerSample, bytesPerSample);
        if (isFloat)
        {
            var bits = BinaryPrimitives.ReadInt32LittleEndian(sample);
            var value = BitConverter.Int32BitsToSingle(bits);
            return float.IsFinite(value) ? value : 0f;
        }

        return BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f;
    }

    // The mix as interleaved float samples, bounded far above full scale only.
    internal static Span<byte> WriteFloatOutput(ReadOnlySpan<float> mix, Span<byte> output, out float peak)
    {
        peak = 0f;
        var span = output[..(mix.Length * sizeof(float))];
        for (var i = 0; i < mix.Length; i++)
        {
            var value = Math.Clamp(mix[i], -FloatOutputBound, FloatOutputBound);
            peak = Math.Max(peak, Math.Abs(value));
            BinaryPrimitives.WriteSingleLittleEndian(span[(i * sizeof(float))..], value);
        }

        return span;
    }

    // The mix as interleaved 16-bit samples, clipped at full scale.
    internal static Span<byte> WritePcm16Output(ReadOnlySpan<float> mix, Span<byte> output, out float peak)
    {
        peak = 0f;
        var span = output[..(mix.Length * sizeof(short))];
        for (var i = 0; i < mix.Length; i++)
        {
            var value = Math.Clamp(mix[i], -1f, 1f);
            peak = Math.Max(peak, Math.Abs(value));
            BinaryPrimitives.WriteInt16LittleEndian(span[(i * sizeof(short))..], FloatToPcm16(value));
        }

        return span;
    }

    private static short FloatToPcm16(float value)
    {
        var scale = value < 0f ? 32768f : short.MaxValue;
        return (short)Math.Clamp(MathF.Round(value * scale), short.MinValue, short.MaxValue);
    }

    private static bool IsObjectPort(ushort portType) => (portType & 0xFF00) == 0x0100;

    private static bool TryDecodeDataFormat(
        uint dataFormat,
        out int channels,
        out int bytesPerSample,
        out bool isFloat)
    {
        channels = (int)((dataFormat >> 8) & 0xFF);
        if (channels == 0)
        {
            channels = 2;
        }

        if (channels is < 1 or > 16)
        {
            bytesPerSample = 0;
            isFloat = false;
            return false;
        }

        var dataType = dataFormat & 0x7Fu;
        isFloat = dataType == 0;
        bytesPerSample = isFloat ? 4 : dataType == 1 ? 2 : 0;
        return bytesPerSample != 0;
    }

    private static int ComputeSpeakerArrayBytes(uint channels) =>
        SpeakerArrayHeaderSize + (int)(channels * SpeakerArrayEntrySize) + SpeakerArrayScratchBytes;

    private static bool InitializeSpeakerArrayObject(CpuContext ctx, ulong memory, uint channels)
    {
        // Header only — never wipe the full GetSize slab (and never touch stack).
        Span<byte> body = stackalloc byte[SpeakerArrayHeaderSize];
        body.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(body[0x00..], (uint)SpeakerArrayHeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(body[0x04..], channels);
        BinaryPrimitives.WriteUInt32LittleEndian(body[SpeakerArrayDivisorFieldOffset..], SpeakerArrayDefaultDivisor);
        BinaryPrimitives.WriteUInt32LittleEndian(body[SpeakerArrayResultFieldOffset..], 0);
        return ctx.Memory.TryWrite(memory, body);
    }

    // Prefer the high guest arena (0x6000_xxxx). TryAllocateHleData advances
    // _nextVirtualAddress into the title's direct-memory window (~0x1559_xxxx);
    // publishing an object there made sceKernelBatchMap(fixed, 0x1559C80000,
    // 0x20000) return NOT_FOUND and abort RenderThread with int 0x41.
    // Never mint the old 0x1559C0xxxx "cookie" pointers — they are unmapped and
    // collide with dmem VAs.
    private static bool TryAllocateSpeakerArrayMemory(CpuContext ctx, ulong bytes, out ulong memory)
    {
        memory = 0;
        var length = Math.Max(bytes, 0x1000UL);

        if (TryAllocateViaGuestAllocator(ctx, length, 0x1000, out memory) &&
            IsSafeSpeakerArrayAddress(memory))
        {
            return true;
        }

        if (Kernel.KernelMemoryCompatExports.TryAllocateHleData(ctx, length, 0x1000, out memory) &&
            IsSafeSpeakerArrayAddress(memory))
        {
            return true;
        }

        memory = 0;
        return false;
    }

    private static bool TryAllocateViaGuestAllocator(CpuContext ctx, ulong length, ulong alignment, out ulong memory)
    {
        memory = 0;
        var allocator = ctx.Memory as IGuestMemoryAllocator;
        if (allocator is null && ctx.Memory is ICpuMemoryWrapper { Inner: IGuestMemoryAllocator inner })
        {
            allocator = inner;
        }

        return allocator is not null && allocator.TryAllocateGuestMemory(length, alignment, out memory);
    }

    private static bool IsSafeSpeakerArrayAddress(ulong value) =>
        IsPlausibleGuestObjectPointer(value) &&
        !IsDirectMemoryWindowAddress(value);

    // GTA V Enhanced BatchMap fixed dmem VAs observed around 0x1559_xxxx_xxxx.
    // Keep HLE speaker-array objects out of that window.
    private static bool IsDirectMemoryWindowAddress(ulong value) =>
        value >= 0x0000_1400_0000_0000UL && value < 0x0000_1800_0000_0000UL;

    private static bool IsGuestStackAddress(ulong value) =>
        value >= 0x0000_7FF0_0000_0000UL && value <= 0x0000_7FFF_FFFF_FFFFUL;

    private static ulong ResolveGuestOutBuffer(ulong primary, ulong secondary)
    {
        if (IsWritableOutBuffer(primary))
        {
            return primary;
        }

        return IsWritableOutBuffer(secondary) ? secondary : 0;
    }

    private static bool IsWritableOutBuffer(ulong value) =>
        value != 0 &&
        value != 0x10000UL &&
        value >= 0x1000UL &&
        (IsPlausibleGuestObjectPointer(value) || IsGuestStackAddress(value));

    private static bool IsPlausibleGuestObjectPointer(ulong value) =>
        value >= 0x1000_0000UL &&
        value != 0x10000UL &&
        value < 0x0000_8000_0000_0000UL;

    // The caller states how many coefficients its buffer holds, so write exactly
    // uiNumCoefficients floats and never a fixed slab: the buffer is routinely a
    // small stack array with other locals behind it.
    private static int WriteZeroSpeakerArrayCoefficients(
        CpuContext ctx,
        ulong destination,
        uint numCoefficients,
        string label)
    {
        if (destination == 0)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        if (numCoefficients == 0 || numCoefficients > SpeakerArrayMaxChannels)
        {
            return SetReturn(ctx, AudioOut2ErrorInvalidParam);
        }

        Span<byte> zeros = stackalloc byte[(int)(SpeakerArrayMaxChannels * sizeof(float))];
        zeros = zeros[..(int)(numCoefficients * sizeof(float))];
        zeros.Clear();
        if (!ctx.Memory.TryWrite(destination, zeros))
        {
            TraceAudioOut2($"{label} write-failed dest=0x{destination:X}");
            return SetReturn(ctx, AudioOut2ErrorInvalidPointer);
        }

        TraceAudioOut2($"{label} ok dest=0x{destination:X} count={numCoefficients}");
        return SetReturn(ctx, 0);
    }

    private static bool TryWriteUInt64(CpuContext ctx, ulong address, ulong value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        return ctx.Memory.TryWrite(address, buffer);
    }

    private static int SetReturn(CpuContext ctx, int result)
    {
        ctx[CpuRegister.Rax] = unchecked((ulong)result);
        return result;
    }

    private static void TraceAudioOut2(string message)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_AUDIO_OUT2"), "1", StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"[LOADER][TRACE] audio_out2.{message}");
        }
    }

    private static void TraceSubmitSkipped(ContextState context, int frames, string reason)
    {
        var n = Interlocked.Increment(ref _submitSkipTraceCount);
        if (n <= 8 || n % 500 == 0)
        {
            TraceAudioOut2(
                $"context-submit-skip#{n} handle=0x{context.Handle:X} frames={frames} reason={reason}");
        }
    }
}
