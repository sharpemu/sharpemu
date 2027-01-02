// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.Host;
using SharpEmu.HLE.Host.Sdl;
using SharpEmu.Libs.Kernel;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SharpEmu.Libs.Audio;

public static class AudioOutExports
{
    // ABI: SceAudioOutOutputParam { int32_t handle; int32_t : 32; void *ptr; }.
    private const int AudioOutOutputParamSize = 16;
    private const int AudioOutMaximumOutputCount = 25;
    // ABI: SceAudioOutPortState { u16 output; u8 channel; u8 reserved8_1[1];
    // s16 volume; u16 rerouteCounter; u64 flag; u64 reserved64[2]; }.
    private const int AudioOutPortStateSize = 0x20;
    private const ushort AudioOutStateOutputConnectedPrimary = 1 << 0;
    private const ushort AudioOutStateOutputConnectedController = 1 << 2;
    private const short AudioOutStateVolumeInvalid = -1;
    private const short AudioOutStateVolumeMaximum = 127;

    internal const int AudioOutErrorInvalidPort = unchecked((int)0x80260003);
    internal const int AudioOutErrorInvalidPointer = unchecked((int)0x80260004);
    internal const int AudioOutErrorPortFull = unchecked((int)0x80260005);
    internal const int AudioOutErrorInvalidSize = unchecked((int)0x80260006);

    // The pad speaker and vibration ports play on the controller's own four channels: the speaker pair, then the
    // actuators.
    private const int PortTypePadSpeaker = 4;
    private const int PortTypeVibration = 10;
    private const int ControllerChannels = 4;
    private const int ControllerQueueMilliseconds = 80;

    private static readonly ConcurrentDictionary<int, PortState> Ports = new();
    private static readonly ConcurrentDictionary<int, PortState> ShutdownPorts = new();
    private static int _nextPortHandle;
    private static Func<uint, IHostAudioStream?>? _streamFactoryForTests;
    private static Func<uint, IHostAudioStream?>? _controllerFactoryForTests;

    // Diagnostic: confirm sceAudioOutOutput is actually called and whether the
    // guest submits real samples or silence. Gated so it costs nothing when off.
    private static readonly bool _traceOutput = string.Equals(
        Environment.GetEnvironmentVariable("SHARPEMU_LOG_AUDIO_OUT"), "1", StringComparison.Ordinal);

    private sealed class PortState : IDisposable
    {
        private readonly object _paceGate = new();
        private long _nextSilentOutput;

        public PortState(
            int userId,
            int type,
            uint bufferLength,
            uint frequency,
            int format,
            int channels,
            int bytesPerSample,
            bool isFloat,
            bool preservesGuestFormat,
            IHostAudioStream? backend,
            string backendName)
        {
            UserId = userId;
            Type = type;
            BufferLength = bufferLength;
            Frequency = frequency;
            Format = format;
            Channels = channels;
            BytesPerSample = bytesPerSample;
            IsFloat = isFloat;
            PreservesGuestFormat = preservesGuestFormat;
            Backend = backend;
            BackendName = backendName;
        }

        public int UserId { get; }
        public int Type { get; }
        public uint BufferLength { get; }
        public uint Frequency { get; }
        public int Format { get; }
        public int Channels { get; }
        public int BytesPerSample { get; }
        public bool IsFloat { get; }
        public bool PreservesGuestFormat { get; }
        public IHostAudioStream? Backend { get; }
        public string BackendName { get; }
        // The first of the two controller channels this port plays on, or -1 for the speakers.
        public int ControllerPair { get; init; } = -1;
        public object SubmissionGate { get; } = new();
        public volatile float Volume = 1.0f;
        public long TraceCount;
        public float TracePeak;
        public int BufferByteLength =>
            checked((int)BufferLength * Channels * BytesPerSample);

        public void PaceSilence()
        {
            long delay;
            lock (_paceGate)
            {
                var now = Stopwatch.GetTimestamp();
                if (_nextSilentOutput < now)
                {
                    _nextSilentOutput = now;
                }

                delay = _nextSilentOutput - now;
                _nextSilentOutput += checked(
                    (long)Math.Ceiling(
                        Stopwatch.Frequency * (double)BufferLength / Frequency));
            }

            if (delay > 0)
            {
                Thread.Sleep(TimeSpan.FromSeconds((double)delay / Stopwatch.Frequency));
            }
        }

        public void Dispose()
        {
            lock (SubmissionGate)
            {
                Backend?.Dispose();
            }
        }
    }

    private readonly record struct OutputDescriptor(int Handle, ulong SourceAddress);

    private struct ResolvedOutput
    {
        public int Handle;
        public ulong SourceAddress;
        public PortState Port;
        public byte[]? HostBuffer;
        public int HostBufferLength;
    }

    [SysAbiExport(
        Nid = "JfEPXVxhFqA",
        ExportName = "sceAudioOutInit",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAudioOut")]
    public static int AudioOutInit(CpuContext ctx) => ctx.SetReturn(0);

    [SysAbiExport(
        Nid = "ekNvsT22rsY",
        ExportName = "sceAudioOutOpen",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAudioOut")]
    public static int AudioOutOpen(CpuContext ctx)
    {
        var userId = unchecked((int)ctx[CpuRegister.Rdi]);
        var type = unchecked((int)ctx[CpuRegister.Rsi]);
        var bufferLength = unchecked((uint)ctx[CpuRegister.Rcx]);
        var frequency = unchecked((uint)ctx[CpuRegister.R8]);
        var format = unchecked((int)ctx[CpuRegister.R9]);
        if (bufferLength == 0 || frequency == 0 ||
            !TryGetFormat(format, out var channels, out var bytesPerSample, out var isFloat))
        {
            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        IHostAudioStream? backend = null;
        var preservesGuestFormat = false;
        var controllerPair = type switch
        {
            PortTypePadSpeaker => 0,
            PortTypeVibration => 2,
            _ => -1,
        };
        string backendName;
        try
        {
            var streamFactory = Volatile.Read(ref _streamFactoryForTests);
            if (controllerPair >= 0)
            {
                // A controller port plays on the controller or stays silent, never on the speakers.
                backend = OpenControllerBackend(frequency, speaker: controllerPair == 0);
                backendName = backend is null ? "silent" : "controller";
            }
            else if (streamFactory is not null)
            {
                backend = streamFactory(frequency);
                backendName = "test";
            }
            else
            {
                var audio = HostPlatform.Current.Audio;
                if (audio is IHostPcmAudioOutput pcmAudio)
                {
                    backend = pcmAudio.OpenPcmStream(
                        frequency,
                        channels,
                        isFloat ? HostPcmFormat.Float32 : HostPcmFormat.Signed16);
                    preservesGuestFormat = true;
                }
                else
                {
                    backend = audio.OpenStereoPcm16Stream(frequency);
                }
                backendName = audio.BackendName;
            }
        }
        catch (Exception exception)
        {
            backendName = "silent";
            Console.Error.WriteLine(
                $"[LOADER][WARN] AudioOut host backend unavailable: {exception.Message}");
        }

        var handle = Interlocked.Increment(ref _nextPortHandle);
        Ports[handle] = new PortState(
            userId,
            type,
            bufferLength,
            frequency,
            format,
            channels,
            bytesPerSample,
            isFloat,
            preservesGuestFormat,
            backend,
            backendName)
        {
            ControllerPair = controllerPair,
        };
        Console.Error.WriteLine(
            $"[LOADER][INFO] AudioOut port {handle}: {frequency} Hz, " +
            $"{channels} ch, {(isFloat ? "float32" : "s16")}, " +
            $"{bufferLength} frames, backend={backendName}");
        return ctx.SetReturn(handle);
    }

    [SysAbiExport(
        Nid = "s1--uE9mBFw",
        ExportName = "sceAudioOutClose",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAudioOut")]
    public static int AudioOutClose(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        if (!Ports.TryRemove(handle, out var port))
        {
            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        if (port.Type == PortTypeVibration && port.Backend is null)
        {
            HapticRumble.Stop();
        }

        port.Dispose();
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "GrQ9s4IrNaQ",
        ExportName = "sceAudioOutGetPortState",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAudioOut")]
    public static int AudioOutGetPortState(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var stateAddress = ctx[CpuRegister.Rsi];
        if (stateAddress == 0 || !Ports.TryGetValue(handle, out var port))
        {
            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        // ABI: int32_t sceAudioOutGetPortState(int32_t handle,
        // SceAudioOutPortState *state) — rsi is the only out pointer and the write
        // is exactly sizeof(SceAudioOutPortState):
        //   +0x00 u16 output          = STATE_OUTPUT_CONNECTED_PRIMARY (TERTIARY for the controller speaker)
        //   +0x02 u8  channel         = SceAudioOutStateChannel
        //   +0x03 u8  reserved8_1[1]
        //   +0x04 s16 volume          = -1 (invalid outside PADSPK)
        //   +0x06 u16 rerouteCounter  = 0 (the host mixer never reroutes)
        //   +0x08 u64 flag            = SCE_AUDIO_OUT_STATE_FLAG_NONE
        //   +0x10 u64 reserved64[2]
        Span<byte> state = stackalloc byte[AudioOutPortStateSize];
        state.Clear();
        var playsOnController = port.Type == PortTypePadSpeaker && port.Backend is not null;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(
            state, playsOnController ? AudioOutStateOutputConnectedController : AudioOutStateOutputConnectedPrimary);
        state[2] = (byte)Math.Clamp(port.Channels, 0, 8);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(
            state[4..], playsOnController ? AudioOutStateVolumeMaximum : AudioOutStateVolumeInvalid);
        if (!ctx.Memory.TryWrite(stateAddress, state))
        {
            return ctx.SetReturn(AudioOutErrorInvalidPointer);
        }

        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "w3PdaSTSwGE",
        ExportName = "sceAudioOutOutputs",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAudioOut")]
    public static int AudioOutOutputs(CpuContext ctx)
    {
        var parameterAddress = ctx[CpuRegister.Rdi];
        var outputCount = unchecked((uint)ctx[CpuRegister.Rsi]);
        if (outputCount == 0 || outputCount > AudioOutMaximumOutputCount)
        {
            return ctx.SetReturn(AudioOutErrorPortFull);
        }

        if (parameterAddress == 0)
        {
            return ctx.SetReturn(AudioOutErrorInvalidPointer);
        }

        // Outputs block on the device: they wait while the guest clock stands still (GuestClockHold).
        GuestClockHold.WaitWhilePaused();
        var count = checked((int)outputCount);
        Span<byte> parameterBytes =
            stackalloc byte[AudioOutMaximumOutputCount * AudioOutOutputParamSize];
        parameterBytes = parameterBytes[..checked(count * AudioOutOutputParamSize)];
        if (!KernelMemoryCompatExports.TryReadCompat(ctx, parameterAddress, parameterBytes))
        {
            return ctx.SetReturn(AudioOutErrorInvalidPointer);
        }

        Span<OutputDescriptor> descriptors = stackalloc OutputDescriptor[count];
        for (var i = 0; i < count; i++)
        {
            var entry = parameterBytes.Slice(i * AudioOutOutputParamSize, AudioOutOutputParamSize);
            descriptors[i] = new OutputDescriptor(
                BinaryPrimitives.ReadInt32LittleEndian(entry),
                BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]));
        }

        return ctx.SetReturn(SubmitOutputs(ctx, descriptors));
    }

    [SysAbiExport(
        Nid = "QOQtbeDqsT4",
        ExportName = "sceAudioOutOutput",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAudioOut")]
    public static int AudioOutOutput(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var sourceAddress = ctx[CpuRegister.Rsi];
        if (Volatile.Read(ref _shutdown))
        {
            return ctx.SetReturn(PaceShutdownPort(handle));
        }

        if (!Ports.TryGetValue(handle, out var port))
        {
            // Host shutdown disposes the ports while guest audio threads are
            // still draining their last buffers; report success so the guest
            // winds down without a per-buffer error (and its WARN log flood).
            return ctx.SetReturn(_shutdown
                ? 0
                : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        if (sourceAddress == 0)
        {
            return ctx.SetReturn(0);
        }

        // An output blocks on the device: it waits while the guest clock stands still (GuestClockHold).
        GuestClockHold.WaitWhilePaused();
        var buffer = ArrayPool<byte>.Shared.Rent(port.BufferByteLength);
        try
        {
            var source = buffer.AsSpan(0, port.BufferByteLength);
            if (!KernelMemoryCompatExports.TryReadCompat(ctx, sourceAddress, source))
            {
                return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }

            TraceOutput(handle, port, source);

            if (port.Backend is null)
            {
                FeedHapticRumble(port, source);
                port.PaceSilence();
                return ctx.SetReturn(0);
            }

            var outputLength = HostBufferLength(port);
            var output = ArrayPool<byte>.Shared.Rent(outputLength);
            try
            {
                ConvertForHost(port, source, output.AsSpan(0, outputLength));
                // The controller's stream drops its oldest audio instead of blocking, so a controller port keeps the
                // real-time pace here.
                if (!port.Backend.Submit(output.AsSpan(0, outputLength)) || port.ControllerPair >= 0)
                {
                    port.PaceSilence();
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(output);
            }

            return ctx.SetReturn(0);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int SubmitOutputs(CpuContext ctx, ReadOnlySpan<OutputDescriptor> descriptors)
    {
        if (Volatile.Read(ref _shutdown))
        {
            return PaceShutdownPorts(descriptors);
        }

        var resolvedArray = ArrayPool<ResolvedOutput>.Shared.Rent(descriptors.Length);
        var resolved = resolvedArray.AsSpan(0, descriptors.Length);
        resolved.Clear();

        Span<int> lockOrder = stackalloc int[descriptors.Length];
        var acquiredLocks = 0;
        try
        {
            uint bufferLength = 0;
            for (var i = 0; i < descriptors.Length; i++)
            {
                var descriptor = descriptors[i];
                for (var previous = 0; previous < i; previous++)
                {
                    if (resolved[previous].Handle == descriptor.Handle)
                    {
                        return AudioOutErrorInvalidPort;
                    }
                }

                if (!Ports.TryGetValue(descriptor.Handle, out var port))
                {
                    return _shutdown ? 0 : AudioOutErrorInvalidPort;
                }

                if (i == 0)
                {
                    bufferLength = port.BufferLength;
                }
                else if (port.BufferLength != bufferLength)
                {
                    return AudioOutErrorInvalidSize;
                }

                resolved[i].Handle = descriptor.Handle;
                resolved[i].SourceAddress = descriptor.SourceAddress;
                resolved[i].Port = port;
                lockOrder[i] = i;
            }

            // Every batch takes port locks in handle order. Two guest threads can
            // submit overlapping batches in a different descriptor order without
            // deadlocking each other.
            for (var i = 1; i < lockOrder.Length; i++)
            {
                var index = lockOrder[i];
                var position = i;
                while (position > 0 &&
                       resolved[lockOrder[position - 1]].Handle > resolved[index].Handle)
                {
                    lockOrder[position] = lockOrder[position - 1];
                    position--;
                }

                lockOrder[position] = index;
            }

            for (; acquiredLocks < lockOrder.Length; acquiredLocks++)
            {
                Monitor.Enter(resolved[lockOrder[acquiredLocks]].Port.SubmissionGate);
            }

            // AudioOutClose removes the handle before waiting for SubmissionGate.
            // Recheck after acquiring all gates so a close racing this batch cannot
            // turn a validated submission into a write to a disposed backend.
            for (var i = 0; i < resolved.Length; i++)
            {
                if (!Ports.TryGetValue(resolved[i].Handle, out var current) ||
                    !ReferenceEquals(current, resolved[i].Port))
                {
                    return _shutdown ? 0 : AudioOutErrorInvalidPort;
                }
            }

            // Stage every guest buffer before the first host submission. A bad
            // pointer in a later descriptor therefore cannot partially enqueue the
            // earlier ports.
            for (var i = 0; i < resolved.Length; i++)
            {
                ref var output = ref resolved[i];
                if (output.SourceAddress == 0)
                {
                    continue;
                }

                var sourceBuffer = ArrayPool<byte>.Shared.Rent(output.Port.BufferByteLength);
                try
                {
                    var source = sourceBuffer.AsSpan(0, output.Port.BufferByteLength);
                    if (!KernelMemoryCompatExports.TryReadCompat(ctx, output.SourceAddress, source))
                    {
                        return AudioOutErrorInvalidPointer;
                    }

                    TraceOutput(output.Handle, output.Port, source);
                    if (output.Port.Backend is null)
                    {
                        FeedHapticRumble(output.Port, source);
                    }

                    output.HostBufferLength = HostBufferLength(output.Port);
                    output.HostBuffer = ArrayPool<byte>.Shared.Rent(output.HostBufferLength);
                    ConvertForHost(output.Port, source, output.HostBuffer.AsSpan(0, output.HostBufferLength));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(sourceBuffer);
                }
            }

            PortState? pacingPort = null;
            var pacedByHostDevice = false;
            for (var i = 0; i < resolved.Length; i++)
            {
                ref var output = ref resolved[i];
                if (output.HostBuffer is null ||
                    output.Port.Backend is null ||
                    !output.Port.Backend.Submit(
                        output.HostBuffer.AsSpan(0, output.HostBufferLength)) ||
                    output.Port.ControllerPair >= 0)
                {
                    if (pacingPort is null ||
                        HasLongerBufferDuration(output.Port, pacingPort))
                    {
                        pacingPort = output.Port;
                    }
                }
                else
                {
                    pacedByHostDevice = true;
                }
            }

            // A batch is one guest scheduling point. When one or more ports have
            // no usable backend, pace once using the longest affected buffer rather
            // than sleeping once per port.
            if (!pacedByHostDevice)
            {
                pacingPort?.PaceSilence();
            }

            return checked((int)resolved[0].Port.BufferLength);
        }
        finally
        {
            for (var i = acquiredLocks - 1; i >= 0; i--)
            {
                Monitor.Exit(resolved[lockOrder[i]].Port.SubmissionGate);
            }

            for (var i = 0; i < resolved.Length; i++)
            {
                if (resolved[i].HostBuffer is { } hostBuffer)
                {
                    ArrayPool<byte>.Shared.Return(hostBuffer);
                }
            }

            ArrayPool<ResolvedOutput>.Shared.Return(resolvedArray, clearArray: true);
        }
    }

    private static bool HasLongerBufferDuration(PortState candidate, PortState current) =>
        (ulong)candidate.BufferLength * current.Frequency >
        (ulong)current.BufferLength * candidate.Frequency;

    private static int PaceShutdownPort(int handle)
    {
        if (ShutdownPorts.TryGetValue(handle, out var port))
        {
            port.PaceSilence();
        }
        else
        {
            Thread.Sleep(1);
        }

        return 0;
    }

    private static int PaceShutdownPorts(ReadOnlySpan<OutputDescriptor> descriptors)
    {
        PortState? pacingPort = null;
        for (var index = 0; index < descriptors.Length; index++)
        {
            if (ShutdownPorts.TryGetValue(descriptors[index].Handle, out var port) &&
                (pacingPort is null || HasLongerBufferDuration(port, pacingPort)))
            {
                pacingPort = port;
            }
        }

        if (pacingPort is null)
        {
            Thread.Sleep(1);
        }
        else
        {
            pacingPort.PaceSilence();
        }

        return 0;
    }

    private static void FeedHapticRumble(PortState port, ReadOnlySpan<byte> source)
    {
        if (port.Type != PortTypeVibration || !HapticRumble.Enabled)
        {
            return;
        }

        var left = 0f;
        var right = 0f;
        HapticRumble.MeasurePeaks(
            source,
            checked((int)port.BufferLength),
            port.Channels,
            port.BytesPerSample,
            port.IsFloat,
            port.Volume,
            ref left,
            ref right);
        HapticRumble.Update(left, right, port.BufferLength / (double)port.Frequency);
    }

    private static int HostBufferLength(PortState port) =>
        port.ControllerPair >= 0 ? checked((int)port.BufferLength * ControllerChannels * sizeof(float))
        : port.PreservesGuestFormat ? port.BufferByteLength
        : checked((int)port.BufferLength * AudioPcmConversion.OutputFrameSize);

    private static IHostAudioStream? OpenControllerBackend(uint frequency, bool speaker)
    {
        if (Volatile.Read(ref _streamFactoryForTests) is not null)
        {
            // Tests choose the controller; without one there is none.
            return Volatile.Read(ref _controllerFactoryForTests)?.Invoke(frequency);
        }

        var maxQueuedBytes = (int)(frequency * ControllerChannels * sizeof(float) * (long)ControllerQueueMilliseconds / 1000);
        var stream = SdlHostAudio.TryOpenControllerStream(
            HostPlatform.Current.Audio,
            frequency,
            maxQueuedBytes,
            out var channels,
            speaker);
        if (stream is not null && channels != ControllerChannels)
        {
            stream.Dispose();
            return null;
        }

        return stream;
    }

    private static void ConvertForHost(PortState port, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (port.ControllerPair >= 0)
        {
            var mix = MemoryMarshal.Cast<byte, float>(destination);
            mix.Clear();
            AudioOut2Exports.MixPortIntoController(
                source,
                mix,
                checked((int)port.BufferLength),
                port.Channels,
                port.BytesPerSample,
                port.IsFloat,
                port.Volume,
                port.ControllerPair);
            return;
        }

        if (port.PreservesGuestFormat)
        {
            AudioPcmConversion.CopyWithVolume(source, destination, port.IsFloat, port.Volume);
            return;
        }

        AudioPcmConversion.ConvertToStereoPcm16(
            source,
            destination,
            checked((int)port.BufferLength),
            port.Channels,
            port.BytesPerSample,
            port.IsFloat,
            port.Volume);
    }

    private static void TraceOutput(int handle, PortState port, ReadOnlySpan<byte> source)
    {
        if (!_traceOutput)
        {
            return;
        }

        // A global sampling interval can repeatedly select the same port of a batch.
        // Keep the peak across every grain of each port, including short sounds.
        var peak = PeakAmplitude(source, port.IsFloat, port.BytesPerSample);
        lock (port)
        {
            var n = ++port.TraceCount;
            port.TracePeak = Math.Max(port.TracePeak, peak);
            if (n > 8 && n % 200 != 0)
                return;

            Console.Error.WriteLine(
                $"[LOADER][TRACE] audioout.output#{n} handle={handle} type={port.Type} bytes={source.Length} ch={port.Channels} float={port.IsFloat} vol={port.Volume:F2} peak={port.TracePeak:F6} backend={port.BackendName}");
            port.TracePeak = 0;
        }
    }

    [SysAbiExport(Nid = "wVwPU50pS1c", ExportName = "sceAudioOutSetMixLevelPadSpk",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceAudioOut")]
    public static int AudioOutSetMixLevelPadSpk(CpuContext ctx)
    {
        if (!Ports.TryGetValue((int)ctx[CpuRegister.Rdi], out var port) || port.Type != PortTypePadSpeaker)
            return ctx.SetReturn(AudioOutErrorInvalidPort);
        return ctx.SetReturn((uint)ctx[CpuRegister.Rsi] > 32768
            ? (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT
            : 0);
    }

    [SysAbiExport(
        Nid = "b+uAV89IlxE",
        ExportName = "sceAudioOutSetVolume",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAudioOut")]
    public static int AudioOutSetVolume(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var channelFlags = unchecked((uint)ctx[CpuRegister.Rsi]);
        var volumeArrayAddress = ctx[CpuRegister.Rdx];
        if (!Ports.TryGetValue(handle, out var port))
        {
            return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        const int unityVolume = 32768;
        var maxVolume = 0;
        var found = false;
        if (volumeArrayAddress != 0)
        {
            Span<byte> raw = stackalloc byte[sizeof(int)];
            for (var channel = 0; channel < 8; channel++)
            {
                if ((channelFlags & (1u << channel)) == 0)
                {
                    continue;
                }

                if (!ctx.Memory.TryRead(volumeArrayAddress + (ulong)(channel * sizeof(int)), raw))
                {
                    return ctx.SetReturn((int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
                }

                var value = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(raw);
                maxVolume = Math.Max(maxVolume, value);
                found = true;
            }
        }

        if (found)
        {
            port.Volume = Math.Clamp(maxVolume / (float)unityVolume, 0f, 1f);
        }

        return ctx.SetReturn(0);
    }

    // Peak normalized amplitude [0,1] of an interleaved PCM buffer, used only by
    // the SHARPEMU_LOG_AUDIO_OUT diagnostic to distinguish real audio from silence.
    private static float PeakAmplitude(ReadOnlySpan<byte> source, bool isFloat, int bytesPerSample)
    {
        var peak = 0f;
        if (isFloat && bytesPerSample == 4)
        {
            for (var i = 0; i + 4 <= source.Length; i += 4)
            {
                var v = Math.Abs(System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(source.Slice(i, 4)));
                if (v > peak)
                {
                    peak = v;
                }
            }
        }
        else if (bytesPerSample == 2)
        {
            for (var i = 0; i + 2 <= source.Length; i += 2)
            {
                var v = Math.Abs(System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(source.Slice(i, 2)) / 32768f);
                if (v > peak)
                {
                    peak = v;
                }
            }
        }

        return peak;
    }

    public static void ShutdownAllPorts()
    {
        ShutdownPorts.Clear();
        Volatile.Write(ref _shutdown, true);
        foreach (var handle in Ports.Keys)
        {
            if (Ports.TryRemove(handle, out var port))
            {
                ShutdownPorts[handle] = port;
                port.Dispose();
            }
        }
    }

    internal static void SetStreamFactoryForTests(Func<uint, IHostAudioStream?>? streamFactory) =>
        Volatile.Write(ref _streamFactoryForTests, streamFactory);

    internal static void SetControllerFactoryForTests(Func<uint, IHostAudioStream?>? controllerFactory) =>
        Volatile.Write(ref _controllerFactoryForTests, controllerFactory);

    internal static void ResetForTests()
    {
        foreach (var handle in Ports.Keys)
        {
            if (Ports.TryRemove(handle, out var port))
            {
                port.Dispose();
            }
        }

        ShutdownPorts.Clear();
        _nextPortHandle = 0;
        Volatile.Write(ref _shutdown, false);
        Volatile.Write(ref _streamFactoryForTests, null);
        Volatile.Write(ref _controllerFactoryForTests, null);
    }

    private static bool _shutdown;

    private static bool TryGetFormat(
        int rawFormat,
        out int channels,
        out int bytesPerSample,
        out bool isFloat)
    {
        var format = rawFormat & 0xFF;
        channels = format switch
        {
            0 or 3 => 1,
            1 or 4 => 2,
            2 or 5 or 6 or 7 => 8,
            _ => 0,
        };
        bytesPerSample = format is >= 3 and <= 5 or 7 ? 4 : 2;
        isFloat = bytesPerSample == 4;
        return channels != 0;
    }
}
