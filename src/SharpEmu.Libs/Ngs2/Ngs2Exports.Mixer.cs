// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;

namespace SharpEmu.Libs.Ngs2;

public static partial class Ngs2Exports
{
    private sealed record RenderTarget(ulong Address, uint Type, int Channels, float[] Samples);
    private sealed record VoiceCallback(ulong Handler, ulong Data, ulong Voice, uint Flag, WaveBlock Block);

    private const int PcmCacheFrameLimit = 1025;
    private const int MaximumChannels = 8;
    private static readonly float[] SurroundToMono = [.70710677f, .70710677f, 1f, 0f, .5f, .5f, .5f, .5f];
    private static readonly float[] Gen5WideSurroundToMono = [.70710677f, .70710677f, 1f, 0f, .70710677f, .70710677f, .70710677f, .70710677f];
    private static readonly List<VoiceState> ActiveBuses = [];
    private static readonly List<VoiceState> BusOrder = [];

    private static int PcmSampleBytes(uint type) => type switch
    {
        0x10 or 0x11 => 1,
        0x12 or 0x13 => 2,
        0x14 or 0x15 => 3,
        0x16 or 0x17 or 0x18 or 0x19 => 4,
        0x1a or 0x1b => 8,
        _ => 0,
    };

    private static float ReadPcm(ReadOnlySpan<byte> data, uint type)
    {
        var sample = type switch
        {
            0x10 => unchecked((sbyte)data[0]) / 128f,
            0x11 => (data[0] - 128) / 128f,
            0x12 => BinaryPrimitives.ReadInt16LittleEndian(data) / 32768f,
            0x13 => BinaryPrimitives.ReadInt16BigEndian(data) / 32768f,
            0x14 => ((data[0] | data[1] << 8 | data[2] << 16) << 8 >> 8) / 8388608f,
            0x15 => ((data[2] | data[1] << 8 | data[0] << 16) << 8 >> 8) / 8388608f,
            0x16 => (float)(BinaryPrimitives.ReadInt32LittleEndian(data) / 2147483648.0),
            0x17 => (float)(BinaryPrimitives.ReadInt32BigEndian(data) / 2147483648.0),
            0x18 => BinaryPrimitives.ReadSingleLittleEndian(data),
            0x19 => BinaryPrimitives.ReadSingleBigEndian(data),
            0x1a => (float)BinaryPrimitives.ReadDoubleLittleEndian(data),
            0x1b => (float)BinaryPrimitives.ReadDoubleBigEndian(data),
            _ => 0f,
        };
        return float.IsFinite(sample) ? sample : 0f;
    }

    private static int RenderSystem(CpuContext ctx, ulong systemHandle, ulong infoAddress, uint count)
    {
        if (count > 32 || count != 0 && infoAddress == 0) return InvalidControlAddress;
        var targets = new List<RenderTarget>((int)count);
        SystemState system;
        try
        {
            lock (StateGate)
            {
                var started = RenderStatisticsEnabled ? Stopwatch.GetTimestamp() : 0;
                var mixedVoices = 0;
                if (!Systems.TryGetValue(systemHandle, out system!)) return OrbisNgs2ErrorInvalidSystemHandle;
                Span<byte> info = stackalloc byte[RenderBufferInfoSize];
                for (uint index = 0; index < count; index++)
                {
                    if (infoAddress > ulong.MaxValue - RenderBufferInfoSize || !ctx.Memory.TryRead(infoAddress, info))
                        return InvalidControlAddress;
                    var address = BinaryPrimitives.ReadUInt64LittleEndian(info);
                    var size = BinaryPrimitives.ReadUInt64LittleEndian(info[8..]);
                    var type = BinaryPrimitives.ReadUInt32LittleEndian(info[16..]);
                    var channels = BinaryPrimitives.ReadUInt32LittleEndian(info[20..]);
                    if (type is not (0x12 or 0x13 or 0x18 or 0x19) || channels is < 1 or > 8) return InvalidWaveformFormat;
                    var required = (ulong)(system.GrainSamples * channels * PcmSampleBytes(type));
                    if (size < required || size > MaximumRenderBufferSize || address == 0 || address > ulong.MaxValue - required)
                        return InvalidControlSize;
                    var samples = ArrayPool<float>.Shared.Rent(system.GrainSamples * (int)channels);
                    samples.AsSpan(0, system.GrainSamples * (int)channels).Clear();
                    targets.Add(new RenderTarget(address, type, (int)channels, samples));
                    infoAddress += RenderBufferInfoSize;
                }

                try
                {
                    foreach (var (handle, voice) in Voices)
                    {
                        if (!voice.Playing || voice.Paused && voice.PauseFade != PauseFade.Out || PcmSampleBytes(voice.WaveformType) == 0 && !IsCompressed(voice.WaveformType) ||
                            !Racks.TryGetValue(voice.RackHandle, out var rack) || rack.SystemHandle != systemHandle) continue;
                        var samples = ArrayPool<float>.Shared.Rent(system.GrainSamples * voice.Channels);
                        try
                        {
                            samples.AsSpan(0, system.GrainSamples * voice.Channels).Clear();
                            var result = MixVoice(ctx, handle, voice, system, samples);
                            if (result != 0)
                            {
                                voice.ErrorCode = result;
                                voice.Playing = false;
                                voice.Stopped = true;
                                continue;
                            }
                            voice.Envelope.Apply(samples.AsSpan(0, system.GrainSamples * voice.Channels), voice.Channels);
                            ApplyPauseFade(voice, samples.AsSpan(0, system.GrainSamples * voice.Channels));
                            if (voice.Playing && voice.Envelope.Released) EndVoice(voice, voice.Envelope.KillWhenReleased);
                            mixedVoices++;
                            RouteVoice(systemHandle, system, voice, samples, targets);
                        }
                        finally { ArrayPool<float>.Shared.Return(samples); }
                    }
                    RouteBuses(systemHandle, system, targets);
                }
                finally { ReleaseBuses(); }

                foreach (var target in targets)
                {
                    var result = WriteOutput(ctx, target, system.GrainSamples);
                    if (result != 0) return result;
                }
                if (RenderStatisticsEnabled) RecordRender(started, mixedVoices);
            }
            // Guest callbacks may enqueue more blocks or query voices. Never run them under StateGate.
            DeliverCallbacks(ctx, system);
            return 0;
        }
        finally
        {
            foreach (var target in targets) ArrayPool<float>.Shared.Return(target.Samples);
        }
    }

    private static int MixVoice(CpuContext ctx, ulong handle, VoiceState voice, SystemState system, float[] output)
    {
        var compressed = IsCompressed(voice.WaveformType);
        var sampleBytes = compressed ? 2 : PcmSampleBytes(voice.WaveformType);
        var frameBytes = sampleBytes * voice.Channels;
        // Guest streaming rings reuse buffers while their prefetched tail is still being rendered.
        if (voice.PcmCache.Length < PcmCacheFrameLimit * voice.Channels)
        {
            voice.PcmCache = new float[PcmCacheFrameLimit * voice.Channels];
            voice.PcmCacheBlock = null;
        }
        var cache = voice.PcmCache;
        var cachedBlock = voice.PcmCacheBlock;
        var cacheFirst = voice.PcmCacheFirst;
        var cacheFrames = voice.PcmCacheFrames;
        var step = voice.SourceRate / (double)system.SampleRate * voice.Pitch;
        Span<byte> joinFrame = stackalloc byte[8 * sizeof(double)];
        try
        {
            for (var frame = 0; frame < system.GrainSamples; frame++)
            {
                AdvanceBlocks(voice, handle, system);
                if (voice.Blocks.Count == 0) break;
                var block = voice.Blocks.Peek();
                var sourceFrame = (long)voice.Position;
                if (compressed && !DecodeSamples(ctx, voice, block, (uint)Math.Min(sourceFrame + 1, block.Frames - 1) + block.Skip))
                {
                    voice.Playing = false;
                    voice.Stopped = true;
                    return InvalidWaveformFormat;
                }
                if (!ReferenceEquals(block, cachedBlock) || sourceFrame < cacheFirst ||
                    Math.Min(sourceFrame + 1, block.Frames - 1) >= cacheFirst + cacheFrames)
                {
                    cacheFirst = sourceFrame;
                    cacheFrames = (int)Math.Min((long)PcmCacheFrameLimit, block.Frames - sourceFrame);
                    if (block.Decoded is null && !TryReadPcm(ctx, block.Address + (block.Skip + (ulong)sourceFrame) * (uint)frameBytes,
                        voice.WaveformType, sampleBytes, cache.AsSpan(0, cacheFrames * voice.Channels)))
                    {
                        cachedBlock = null;
                        voice.Playing = false;
                        voice.Stopped = true;
                        break;
                    }
                    cachedBlock = block;
                }
                var run = block.Decoded is { } decoded
                    ? MixRun<short>(voice, block, decoded.AsSpan(0, block.DecodedFrames * voice.Channels),
                        (long)block.DecodedOffset - block.Skip, step, output, frame, system.GrainSamples)
                    : MixRun<float>(voice, block, cache.AsSpan(0, cacheFrames * voice.Channels), cacheFirst, step, output, frame, system.GrainSamples);
                if (run > 0)
                {
                    CountConsumed(voice, sourceFrame, frameBytes);
                    frame += run - 1;
                    continue;
                }
                var relative = (int)(sourceFrame - cacheFirst);
                var next = Math.Min(relative + 1, cacheFrames - 1);
                var fraction = (float)(voice.Position - sourceFrame);
                WaveBlock? join = null;
                // A streaming block boundary must not clamp interpolation to the previous sample.
                if (fraction > 0 && sourceFrame + 1 == block.Frames)
                {
                    join = block.Repeats != 0 ? block : voice.Blocks.ElementAtOrDefault(1);
                    if (join is not null && (join.Frames == 0 || !ReferenceEquals(join, block) && !join.JoinPrevious))
                        join = null;
                    if (join is not null && compressed && !ReferenceEquals(join, block) && !DecodeSamples(ctx, voice, join, join.Skip))
                        return InvalidWaveformFormat;
                    if (join is not null && join.Decoded is null &&
                        !ctx.Memory.TryRead(join.Address + (ulong)join.Skip * (uint)frameBytes, joinFrame[..frameBytes]))
                        join = null;
                }
                for (var channel = 0; channel < voice.Channels; channel++)
                {
                    var a = block.Decoded is { } pcm
                        ? pcm[((long)block.Skip + sourceFrame - block.DecodedOffset) * voice.Channels + channel] / 32768f
                        : cache[relative * voice.Channels + channel];
                    var b = block.Decoded is { } nextPcm
                        ? nextPcm[((long)block.Skip + Math.Min(sourceFrame + 1, block.Frames - 1) - block.DecodedOffset) * voice.Channels + channel] / 32768f
                        : cache[next * voice.Channels + channel];
                    if (join is not null)
                        b = ReferenceEquals(join, block) && block.LoopFirstSample is { } firstSample
                            ? firstSample[channel] / 32768f
                            : join.Decoded is { } joinPcm
                            ? joinPcm[((long)join.Skip - join.DecodedOffset) * voice.Channels + channel] / 32768f
                            : ReadPcm(joinFrame.Slice(channel * sampleBytes, sampleBytes), voice.WaveformType);
                    output[frame * voice.Channels + channel] = a + (b - a) * fraction;
                }
                voice.Position += step;
                CountConsumed(voice, sourceFrame, frameBytes);
            }
            AdvanceBlocks(voice, handle, system);
            return 0;
        }
        finally
        {
            voice.PcmCacheBlock = voice.Blocks.Count == 0 ? null : cachedBlock;
            voice.PcmCacheFirst = cacheFirst;
            voice.PcmCacheFrames = cacheFrames;
        }
    }

    private static void CountConsumed(VoiceState voice, long firstFrame, int frameBytes)
    {
        var advanced = (ulong)((long)voice.Position - firstFrame);
        voice.DecodedSamples += advanced;
        if (!IsCompressed(voice.WaveformType)) voice.DecodedBytes += advanced * (uint)frameBytes;
    }

    private static bool DecodeSamples(CpuContext ctx, VoiceState voice, WaveBlock block, uint sample) =>
        voice.Atrac9?.Config is { } config
            ? DecodeAtrac9Samples(voice, block, config, sample)
            : DecodeVagSamples(ctx, voice, block, sample);

    private static int MixRun<T>(VoiceState voice, WaveBlock block, ReadOnlySpan<T> pcm, long pcmFirst, double step,
        float[] output, int firstFrame, int grainFrames) where T : unmanaged
    {
        var channels = voice.Channels;
        var limit = Math.Min((long)block.Frames, pcmFirst + pcm.Length / channels) - 1;
        var position = voice.Position;
        var frame = firstFrame;
        for (; frame < grainFrames; frame++)
        {
            var source = (long)position;
            if (source >= limit || source < pcmFirst) break;
            var fraction = (float)(position - source);
            var samples = pcm.Slice((int)(source - pcmFirst) * channels, 2 * channels);
            var mixed = output.AsSpan(frame * channels, channels);
            for (var channel = 0; channel < mixed.Length; channel++)
            {
                var a = ToFloat(samples[channel]);
                mixed[channel] = a + (ToFloat(samples[channels + channel]) - a) * fraction;
            }
            position += step;
        }
        voice.Position = position;
        return frame - firstFrame;
    }

    private static float ToFloat<T>(T sample) where T : unmanaged =>
        typeof(T) == typeof(short) ? (short)(object)sample / 32768f : (float)(object)sample;

    private static bool TryReadPcm(CpuContext ctx, ulong address, uint type, int sampleBytes, Span<float> samples)
    {
        var length = samples.Length * sampleBytes;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var data = buffer.AsSpan(0, length);
            if (!ctx.Memory.TryRead(address, data)) return false;
            if (type == 0x12 && BitConverter.IsLittleEndian)
            {
                var source = MemoryMarshal.Cast<byte, short>(data);
                for (var i = 0; i < samples.Length; i++) samples[i] = source[i] / 32768f;
            }
            else
            {
                for (var i = 0; i < samples.Length; i++) samples[i] = ReadPcm(data.Slice(i * sampleBytes, sampleBytes), type);
            }
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void AdvanceBlocks(VoiceState voice, ulong handle, SystemState system)
    {
        while (voice.Blocks.TryPeek(out var block) && (block.Frames == 0 || voice.Position >= block.Frames))
        {
            if (block.Frames > 0 && block.Repeats != 0)
            {
                voice.Position -= block.Frames;
                if (block.Repeats != uint.MaxValue) block.Repeats--;
                block.Repeated++;
                if (IsCompressed(voice.WaveformType))
                {
                    block.EncodedCursor = 0;
                    block.DecodedOffset = 0;
                    block.DecodedFrames = 0;
                    block.LoopFirstSample = null;
                }
                if ((voice.CallbackFlags & 2) != 0 && voice.Callback != 0)
                    system.Callbacks.Enqueue(new VoiceCallback(voice.Callback, voice.CallbackData, handle, 2, Snapshot(block)));
            }
            else
            {
                voice.Position = Math.Max(0, voice.Position - block.Frames);
                voice.Blocks.Dequeue();
                if ((voice.CallbackFlags & 1) != 0 && voice.Callback != 0)
                    system.Callbacks.Enqueue(new VoiceCallback(voice.Callback, voice.CallbackData, handle, 1, Snapshot(block)));
            }
        }
        if (voice.Blocks.Count == 0 && !voice.AwaitsBlocks && (voice.Callback == 0 || (voice.CallbackFlags & 0x10000) != 0))
        {
            voice.Playing = voice.InUse = voice.Paused = voice.Stopped = false;
        }
    }

    private static WaveBlock Snapshot(WaveBlock block) => new()
    {
        Address = block.Address,
        ByteLength = block.ByteLength,
        UserData = block.UserData,
        Repeated = block.Repeated,
    };

    private static float[]? FoldDown(SystemState system, int sourceChannels, int outputChannels)
    {
        if (outputChannels != 1 || sourceChannels < 6) return null;
        return sourceChannels == MaximumChannels && system.Generation == Generation.Gen5 ? Gen5WideSurroundToMono : SurroundToMono;
    }

    private static void RouteVoice(ulong systemHandle, SystemState system, VoiceState voice, float[] samples, List<RenderTarget> targets)
    {
        var frames = system.GrainSamples;
        if (Racks[voice.RackHandle].RackId is 0x3000 or 0x4003)
        {
            if (voice.Playing && !voice.Paused && voice.OutputId < targets.Count)
            {
                var output = targets[(int)voice.OutputId];
                AddChannels(samples, voice.Channels, output.Samples, output.Channels, frames, voice.Gain,
                    FoldDown(system, voice.Channels, output.Channels), false, voice.OutputGains);
                if (RenderStatisticsEnabled) CountOutput(voice.OutputId);
            }
            return;
        }
        foreach (var port in voice.Ports.Values)
        {
            if (IsSilent(port)) continue;
            voice.Matrices.TryGetValue(port.MatrixId, out var levels);
            if (port.PatchType == 2 && port.BufferId < targets.Count)
            {
                var target = targets[(int)port.BufferId];
                AddChannels(samples, voice.Channels, target.Samples, target.Channels, frames, port.Volume, levels, voice.MatrixRowsAreOutputs, port.Gains);
            }
            else if (FindDestination(systemHandle, port) is { BusRouted: false } destination)
            {
                AddChannels(samples, voice.Channels, BusOf(destination, frames), destination.Channels, frames, port.Volume, levels,
                    voice.MatrixRowsAreOutputs, port.Gains);
            }
        }
    }

    private static VoiceState? FindDestination(ulong systemHandle, VoicePort port)
    {
        if (port.PatchType != 1) return null;
        if (!Voices.TryGetValue(port.Destination, out var destination) && Racks.ContainsKey(port.Destination))
            destination = Voices.Values.FirstOrDefault(v => v.RackHandle == port.Destination && v.VoiceIndex == 0);
        return destination is { Playing: true, Paused: false } &&
            Racks.TryGetValue(destination.RackHandle, out var rack) && rack.SystemHandle == systemHandle ? destination : null;
    }

    private static float[] BusOf(VoiceState voice, int frames)
    {
        if (voice.Bus is { } bus) return bus;
        bus = ArrayPool<float>.Shared.Rent(frames * voice.Channels);
        bus.AsSpan(0, frames * voice.Channels).Clear();
        voice.Bus = bus;
        ActiveBuses.Add(voice);
        return bus;
    }

    private static void RouteBuses(ulong systemHandle, SystemState system, List<RenderTarget> targets)
    {
        var sources = ActiveBuses.Count;
        for (var i = 0; i < sources; i++) OrderBus(systemHandle, ActiveBuses[i]);
        for (var i = BusOrder.Count - 1; i >= 0; i--)
        {
            var voice = BusOrder[i];
            voice.BusRouted = true;
            if (voice.Bus is { } bus) RouteVoice(systemHandle, system, voice, bus, targets);
        }
    }

    private static void OrderBus(ulong systemHandle, VoiceState voice)
    {
        if (voice.BusOrdered) return;
        voice.BusOrdered = true;
        if (Racks[voice.RackHandle].RackId is not (0x3000 or 0x4003))
        {
            foreach (var port in voice.Ports.Values)
            {
                if (!IsSilent(port) && FindDestination(systemHandle, port) is { } destination) OrderBus(systemHandle, destination);
            }
        }
        BusOrder.Add(voice);
    }

    private static void ReleaseBuses()
    {
        foreach (var voice in BusOrder) voice.BusOrdered = voice.BusRouted = false;
        foreach (var voice in ActiveBuses)
        {
            if (voice.Bus is { } bus) ArrayPool<float>.Shared.Return(bus);
            voice.Bus = null;
        }
        BusOrder.Clear();
        ActiveBuses.Clear();
    }

    private static bool IsSilent(VoicePort port)
    {
        if (port.Volume != 0 || port.Gains.Audible) return false;
        port.Gains.Known = true;
        return true;
    }

    private static void AddChannels(float[] source, int sourceChannels, float[] dest, int destChannels,
        int frames, float gain, float[]? levels, bool rowsAreOutputs, RouteGains route)
    {
        Span<float> gains = stackalloc float[MaximumChannels * MaximumChannels];
        gains.Clear();
        for (var input = 0; input < sourceChannels; input++)
        {
            for (var output = 0; output < destChannels; output++)
            {
                float level;
                if (levels is not null && levels.Length >= sourceChannels * destChannels)
                    level = levels[rowsAreOutputs ? output * sourceChannels + input : input * destChannels + output];
                else if (destChannels == 1)
                    level = 1f / sourceChannels;
                else
                    level = sourceChannels == 1 && output < 2 || input == output ? 1f : 0f;
                gains[input * MaximumChannels + output] = level * gain;
            }
        }

        ReadOnlySpan<float> starts = route.Known ? route.Last : gains;
        for (var input = 0; input < sourceChannels; input++)
        {
            var row = gains.Slice(input * MaximumChannels, MaximumChannels);
            var start = starts.Slice(input * MaximumChannels, MaximumChannels);
            if (!row.ContainsAnyExcept(0f) && !start.ContainsAnyExcept(0f)) continue;
            if (destChannels == MaximumChannels && Vector256.IsHardwareAccelerated)
            {
                var rowGains = Vector256.Create(start);
                var step = (Vector256.Create<float>(row) - rowGains) / frames;
                for (var frame = 0; frame < frames; frame++)
                {
                    var mixed = dest.AsSpan(frame * MaximumChannels, MaximumChannels);
                    (Vector256.Create<float>(mixed) + rowGains * source[frame * sourceChannels + input]).CopyTo(mixed);
                    rowGains += step;
                }
                continue;
            }
            for (var output = 0; output < destChannels; output++)
            {
                var level = start[output];
                var step = (row[output] - level) / frames;
                if (level == 0 && step == 0) continue;
                for (var frame = 0; frame < frames; frame++)
                {
                    dest[frame * destChannels + output] += source[frame * sourceChannels + input] * level;
                    level += step;
                }
            }
        }
        route.Remember(gains);
    }

    private sealed class RouteGains
    {
        public readonly float[] Last = new float[MaximumChannels * MaximumChannels];
        public bool Known;
        public bool Audible;

        public void Remember(ReadOnlySpan<float> gains)
        {
            gains.CopyTo(Last);
            Known = true;
            Audible = gains.ContainsAnyExcept(0f);
        }

        public void Forget()
        {
            Last.AsSpan().Clear();
            Known = Audible = false;
        }
    }

    private static int WriteOutput(CpuContext ctx, RenderTarget target, int frames)
    {
        var sampleBytes = PcmSampleBytes(target.Type);
        var count = frames * target.Channels;
        var buffer = ArrayPool<byte>.Shared.Rent(count * sampleBytes);
        var peak = 0f;
        try
        {
            var data = buffer.AsSpan(0, count * sampleBytes);
            for (var i = 0; i < count; i++)
            {
                var sample = Math.Clamp(target.Samples[i], -1f, 1f);
                peak = Math.Max(peak, Math.Abs(sample));
                var value = data[(i * sampleBytes)..];
                if (target.Type == 0x18) BinaryPrimitives.WriteSingleLittleEndian(value, sample);
                else if (target.Type == 0x19) BinaryPrimitives.WriteSingleBigEndian(value, sample);
                else
                {
                    var pcm = (short)Math.Clamp((int)MathF.Round(sample * 32768f), short.MinValue, short.MaxValue);
                    if (target.Type == 0x12) BinaryPrimitives.WriteInt16LittleEndian(value, pcm);
                    else BinaryPrimitives.WriteInt16BigEndian(value, pcm);
                }
            }
            if (ShouldTrace() && _renderCount % 200 == 0) Trace($"mix frames={frames} channels={target.Channels} type=0x{target.Type:X} peak={peak:F4}");
            return ctx.Memory.TryWrite(target.Address, data) ? 0 : InvalidControlAddress;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void DeliverCallbacks(CpuContext ctx, SystemState system)
    {
        Span<byte> info = stackalloc byte[64];
        while (true)
        {
            VoiceCallback callback;
            lock (StateGate)
            {
                if (!system.Callbacks.TryDequeue(out callback!)) return;
            }
            var scheduler = GuestThreadExecution.Scheduler;
            if (scheduler is null) continue;
            if (system.CallbackBuffer == 0)
            {
                if (!(ctx.Memory is IGuestMemoryAllocator allocator && allocator.TryAllocateGuestMemory(64, 16, out var allocated)) &&
                    !KernelMemoryCompatExports.TryAllocateHleData(ctx, 64, 16, out allocated)) return;
                system.CallbackBuffer = allocated;
            }
            info.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(info, callback.Data);
            BinaryPrimitives.WriteUInt64LittleEndian(info[8..], callback.Voice);
            BinaryPrimitives.WriteUInt32LittleEndian(info[16..], callback.Flag);
            BinaryPrimitives.WriteUInt64LittleEndian(info[24..], callback.Block.UserData);
            BinaryPrimitives.WriteUInt64LittleEndian(info[32..], callback.Block.Address);
            BinaryPrimitives.WriteUInt64LittleEndian(info[40..], callback.Block.ByteLength);
            BinaryPrimitives.WriteUInt32LittleEndian(info[48..], callback.Block.Repeated);
            if (!ctx.Memory.TryWrite(system.CallbackBuffer, info)) return;
            if (!scheduler.TryCallGuestFunction(ctx, callback.Handler, system.CallbackBuffer, 0, 0, 0, 0, 0,
                "ngs2_waveform_block", out _, out var error)) Trace($"callback failed: {error}");
        }
    }
}
