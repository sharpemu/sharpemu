// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Ngs2;

public static partial class Ngs2Exports
{
    private const int InvalidEnvelopePointCount = unchecked((int)0x804A8070);
    private const int InvalidEnvelopePointAddress = unchecked((int)0x804A8072);
    private const int InvalidEnvelopeCurve = unchecked((int)0x804A8074);
    private const int EnvelopePointBytes = 12;
    private const uint MaximumEnvelopePoints = 32;
    private const uint ShortestStopSamples = 64;

    private static readonly EnvelopePoint[] ShortestStop = [new(EnvelopeCurve.Linear, ShortestStopSamples, 0f)];

    private enum EnvelopeCurve : uint
    {
        Linear,
        SlowFast,
        FastSlow,
        Smooth,
        Sharp,
        Sine,
    }

    private enum PauseFade
    {
        None,
        Out,
        In,
    }

    private readonly record struct EnvelopePoint(EnvelopeCurve Curve, uint Samples, float Height);

    private sealed class VoiceEnvelope
    {
        private EnvelopePoint[] _stage = [];
        private int _point;
        private uint _elapsed;
        private float _from = 1f;

        public EnvelopePoint[] Forward { get; private set; } = [];
        public EnvelopePoint[] Release { get; private set; } = [];
        public float Height { get; private set; } = 1f;
        public bool Begun { get; private set; }
        public bool Releasing { get; private set; }
        public bool KillWhenReleased { get; private set; }
        public bool Released => Releasing && _point >= _stage.Length;

        public void SetPoints(EnvelopePoint[] forward, EnvelopePoint[] release)
        {
            Forward = forward;
            Release = release;
            if (!Begun) Start();
            else if (!Releasing)
            {
                _stage = forward;
                SkipReachedPoints();
            }
        }

        public void Start()
        {
            Releasing = Begun = false;
            Enter(Forward, Forward.Length == 0 ? 1f : 0f);
        }

        public void Clear()
        {
            Forward = Release = [];
            Start();
        }

        public void BeginRelease(EnvelopePoint[] points, bool kill)
        {
            Releasing = true;
            KillWhenReleased = kill;
            Enter(points, Height);
        }

        public void Apply(Span<float> samples, int channels)
        {
            Begun = true;
            while (!samples.IsEmpty)
            {
                if (_point >= _stage.Length)
                {
                    Scale(samples, Releasing ? 0f : Height);
                    return;
                }
                var point = _stage[_point];
                var frames = (int)Math.Min((uint)(samples.Length / channels), point.Samples - _elapsed);
                if (_from == point.Height) Scale(samples[..(frames * channels)], _from);
                else
                {
                    for (var frame = 0; frame < frames; frame++)
                        Scale(samples.Slice(frame * channels, channels), HeightAt(point, _elapsed + (uint)frame + 1));
                }
                samples = samples[(frames * channels)..];
                _elapsed += (uint)frames;
                Height = HeightAt(point, _elapsed);
                SkipReachedPoints();
            }
        }

        private void Enter(EnvelopePoint[] stage, float height)
        {
            _stage = stage;
            _point = 0;
            _elapsed = 0;
            _from = Height = height;
            SkipReachedPoints();
        }

        private void SkipReachedPoints()
        {
            while (_point < _stage.Length && _elapsed >= _stage[_point].Samples)
            {
                _from = Height = _stage[_point++].Height;
                _elapsed = 0;
            }
        }

        private float HeightAt(EnvelopePoint point, uint elapsed) =>
            elapsed >= point.Samples ? point.Height : _from + (point.Height - _from) * Progress(point.Curve, elapsed / (float)point.Samples);

        private static float Progress(EnvelopeCurve curve, float time) => curve switch
        {
            EnvelopeCurve.SlowFast => time * time,
            EnvelopeCurve.FastSlow => time * (2f - time),
            EnvelopeCurve.Smooth => time * time * (3f - 2f * time),
            EnvelopeCurve.Sharp => time < .5f ? 2f * time * (1f - time) : 1f - 2f * time * (1f - time),
            EnvelopeCurve.Sine => MathF.Sin(time * MathF.PI / 2f),
            _ => time,
        };
    }

    private static void Scale(Span<float> samples, float height)
    {
        if (height == 1f) return;
        foreach (ref var sample in samples) sample *= height;
    }

    private static int SetEnvelope(CpuContext ctx, VoiceState voice, ReadOnlySpan<byte> data)
    {
        var forwardCount = U32(data, 8);
        var releaseCount = U32(data, 12);
        if (forwardCount > MaximumEnvelopePoints || releaseCount > MaximumEnvelopePoints - forwardCount) return InvalidEnvelopePointCount;
        var count = (int)(forwardCount + releaseCount);
        Span<byte> pointData = stackalloc byte[count * EnvelopePointBytes];
        if (count != 0 && !ctx.Memory.TryRead(BinaryPrimitives.ReadUInt64LittleEndian(data[16..]), pointData)) return InvalidEnvelopePointAddress;
        var points = new EnvelopePoint[count];
        for (var i = 0; i < count; i++)
        {
            var point = pointData.Slice(i * EnvelopePointBytes, EnvelopePointBytes);
            var curve = (EnvelopeCurve)U32(point, 0);
            var height = BinaryPrimitives.ReadSingleLittleEndian(point[8..]);
            if (curve > EnvelopeCurve.Sine) return InvalidEnvelopeCurve;
            if (!float.IsFinite(height) || Math.Abs(height) > 4) return InvalidControlSize;
            points[i] = new EnvelopePoint(curve, U32(point, 4), height);
        }
        voice.Envelope.SetPoints(points[..(int)forwardCount], points[(int)forwardCount..]);
        return 0;
    }

    private static void ReleaseVoice(VoiceState voice, bool kill, bool immediately)
    {
        if (voice.PauseFade == PauseFade.Out)
        {
            voice.Paused = false;
            voice.PauseFade = PauseFade.None;
            immediately = true;
        }
        if (!voice.Playing || voice.Paused || voice.Blocks.Count == 0 || !voice.Envelope.Begun)
        {
            EndVoice(voice, kill);
            return;
        }
        if (voice.Envelope.Releasing && !immediately) return;
        var release = voice.Envelope.Release;
        if (immediately || release.Sum(point => (long)point.Samples) < ShortestStopSamples) release = ShortestStop;
        voice.Envelope.BeginRelease(release, kill);
    }

    private static void EndVoice(VoiceState voice, bool kill)
    {
        voice.Playing = voice.Paused = false;
        voice.PauseFade = PauseFade.None;
        voice.Stopped = !kill;
        if (!kill) return;
        ClearBlocks(voice);
        voice.ErrorCode = 0;
        voice.InUse = voice.AwaitsBlocks = false;
    }

    private static void PauseVoice(VoiceState voice, bool paused)
    {
        if (voice.Paused == paused) return;
        voice.Paused = paused;
        var fades = voice.Playing && voice.Envelope.Begun && voice.PauseFade == PauseFade.None;
        voice.PauseFade = !fades ? PauseFade.None : paused ? PauseFade.Out : PauseFade.In;
    }

    private static void ApplyPauseFade(VoiceState voice, Span<float> samples)
    {
        if (voice.PauseFade == PauseFade.None) return;
        var frames = samples.Length / voice.Channels;
        var length = Math.Min((int)ShortestStopSamples, frames);
        if (voice.PauseFade == PauseFade.Out) samples = samples[((frames - length) * voice.Channels)..];
        for (var frame = 0; frame < length; frame++)
        {
            var height = (frame + 1) / (float)length;
            Scale(samples.Slice(frame * voice.Channels, voice.Channels), voice.PauseFade == PauseFade.Out ? 1f - height : height);
        }
        voice.PauseFade = PauseFade.None;
    }
}
