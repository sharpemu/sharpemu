// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;

namespace SharpEmu.HLE.Host;

/// <summary>
/// Host-side audio settings selected by the launcher's Audio group: master volume,
/// mute, output device and backend. Every value is read once per stream/clip.
/// </summary>
internal static class HostAudioSettings
{
    private const string VolumeVariable = "SHARPEMU_AUDIO_VOLUME";
    private const string MuteVariable = "SHARPEMU_AUDIO_MUTE";
    private const string DeviceVariable = "SHARPEMU_AUDIO_DEVICE";
    private const string BackendVariable = "SHARPEMU_AUDIO_BACKEND";
    private const string ControllerSpeakerVariable = "SHARPEMU_CONTROLLER_SPEAKER";
    private const string ControllerSpeakerVolumeVariable = "SHARPEMU_CONTROLLER_SPEAKER_VOLUME";
    private const string ControllerHapticVolumeVariable = "SHARPEMU_CONTROLLER_HAPTIC_VOLUME";
    internal const string AutoValue = "auto";

    private static readonly string[] OffValues = ["0", "off", "false", "no", "disabled"];

    public static float ReadGain() =>
        ParseGain(
            Environment.GetEnvironmentVariable(VolumeVariable),
            Environment.GetEnvironmentVariable(MuteVariable));

    internal static float ParseGain(string? volume, string? mute) =>
        IsEnabled(mute) ? 0f : ParsePercentGain(volume, 1f);

    internal static bool IsEnabled(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        return !OffValues.Contains(trimmed, StringComparer.OrdinalIgnoreCase);
    }

    internal static string NormalizeBackendName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return AutoValue;
        }

        var backend = value.Trim().ToLowerInvariant();
        return backend == "sdl3" ? "sdl" : backend;
    }

    public static string ReadBackend() =>
        NormalizeBackendName(Environment.GetEnvironmentVariable(BackendVariable));

    public static string? ReadDeviceName()
    {
        var configured = Environment.GetEnvironmentVariable(DeviceVariable);
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        var trimmed = configured.Trim();
        return string.Equals(trimmed, AutoValue, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "default", StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
    }

    /// <summary>The configured device name from <paramref name="names"/>, or null when none matches.</summary>
    internal static string? MatchDevice(IReadOnlyList<string> names, string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            return null;
        }

        foreach (var name in names)
        {
            if (string.Equals(name, requested, StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        foreach (var name in names)
        {
            if (!string.IsNullOrWhiteSpace(name) &&
                name.Contains(requested, StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return null;
    }

    public static float ReadControllerSpeakerGain() =>
        ParseControllerSpeakerGain(
            Environment.GetEnvironmentVariable(ControllerSpeakerVariable),
            Environment.GetEnvironmentVariable(ControllerSpeakerVolumeVariable));

    public static float ReadControllerHapticGain() =>
        ParsePercentGain(Environment.GetEnvironmentVariable(ControllerHapticVolumeVariable), 1f);

    internal static float ParseControllerSpeakerGain(string? enabled, string? volume)
    {
        if (!string.IsNullOrWhiteSpace(enabled) &&
            OffValues.Contains(enabled.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            return 0f;
        }

        return ParsePercentGain(volume, 1f);
    }

    internal static float ParsePercentGain(string? value, float fallback)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent))
        {
            return Math.Clamp(percent, 0, 100) / 100f;
        }

        return fallback;
    }

    public static IHostAudioStream Wrap(IHostAudioStream stream, HostPcmFormat format) =>
        new GainHostAudioStream(stream, format, ReadGain());

    /// <summary>
    /// Applies the launcher's controller speaker and haptic volumes to a four-channel controller stream.
    /// The front pair is the speaker (or a headset on the controller) and the back pair drives the actuators.
    /// Master volume/mute is folded in so the stream is scaled in one pass.
    /// </summary>
    public static IHostAudioStream WrapController(IHostAudioStream stream)
    {
        var master = ReadGain();
        var speaker = Math.Clamp(master * ReadControllerSpeakerGain(), 0f, 1f);
        var haptic = Math.Clamp(master * ReadControllerHapticGain(), 0f, 1f);
        return speaker >= 1f && haptic >= 1f
            ? stream
            : new ControllerAudioGainStream(stream, speaker, haptic);
    }
}

/// <summary>
/// Scales the speaker and haptic pairs of a four-channel float controller stream independently,
/// preserving queue pacing. Full volume passes the collected audio through unchanged.
/// </summary>
internal sealed class ControllerAudioGainStream(
    IHostAudioStream inner,
    float speakerGain,
    float hapticGain) : IHostAudioStream
{
    private const int FrameBytes = 4 * sizeof(float);
    private readonly float _speakerGain = Math.Clamp(speakerGain, 0f, 1f);
    private readonly float _hapticGain = Math.Clamp(hapticGain, 0f, 1f);

    public int QueuedMilliseconds => inner.QueuedMilliseconds;

    public bool Submit(ReadOnlySpan<byte> pcm)
    {
        if (pcm.IsEmpty || (_speakerGain >= 1f && _hapticGain >= 1f))
        {
            return inner.Submit(pcm);
        }

        var rented = ArrayPool<byte>.Shared.Rent(pcm.Length);
        try
        {
            var destination = rented.AsSpan(0, pcm.Length);
            ScaleControllerFloat32(pcm, destination, _speakerGain, _hapticGain);
            return inner.Submit(destination);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static void ScaleControllerFloat32(
        ReadOnlySpan<byte> source,
        Span<byte> destination,
        float speakerGain,
        float hapticGain)
    {
        var length = Math.Min(source.Length, destination.Length);
        var frames = length / FrameBytes;
        for (var frame = 0; frame < frames; frame++)
        {
            var frameOffset = frame * FrameBytes;
            for (var channel = 0; channel < 4; channel++)
            {
                var offset = frameOffset + (channel * sizeof(float));
                var sample = BinaryPrimitives.ReadSingleLittleEndian(source[offset..]) *
                             (channel < 2 ? speakerGain : hapticGain);
                BinaryPrimitives.WriteSingleLittleEndian(
                    destination[offset..],
                    float.IsFinite(sample) ? sample : 0f);
            }
        }

        var processed = frames * FrameBytes;
        if (destination.Length > processed)
        {
            destination[processed..].Clear();
        }
    }

    public void Dispose() => inner.Dispose();
}

/// <summary>
/// Applies the launcher's master volume and mute to any host stream, preserving its
/// queue pacing. At full volume the buffer passes straight through without a copy.
/// </summary>
internal sealed class GainHostAudioStream(IHostAudioStream inner, HostPcmFormat format, float gain) : IHostAudioStream
{
    private readonly IHostAudioStream _inner = inner;
    private readonly bool _isFloat = format == HostPcmFormat.Float32;
    private readonly float _gain = Math.Clamp(gain, 0f, 1f);

    public int QueuedMilliseconds => _inner.QueuedMilliseconds;

    public bool Submit(ReadOnlySpan<byte> pcm)
    {
        if (_gain >= 1f || pcm.IsEmpty)
        {
            return _inner.Submit(pcm);
        }

        var rented = ArrayPool<byte>.Shared.Rent(pcm.Length);
        try
        {
            var destination = rented.AsSpan(0, pcm.Length);
            if (_gain <= 0f)
            {
                destination.Clear();
            }
            else if (_isFloat)
            {
                ScaleFloat32(pcm, destination, _gain);
            }
            else
            {
                ScaleInt16(pcm, destination, _gain);
            }

            return _inner.Submit(destination);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static void ScaleInt16(ReadOnlySpan<byte> source, Span<byte> destination, float gain)
    {
        var samples = Math.Min(source.Length, destination.Length) / sizeof(short);
        for (var index = 0; index < samples; index++)
        {
            var offset = index * sizeof(short);
            var sample = BinaryPrimitives.ReadInt16LittleEndian(source[offset..]);
            var scaled = (short)Math.Clamp(MathF.Round(sample * gain), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(destination[offset..], scaled);
        }

        var processed = samples * sizeof(short);
        if (destination.Length > processed)
        {
            destination[processed..].Clear();
        }
    }

    internal static void ScaleFloat32(ReadOnlySpan<byte> source, Span<byte> destination, float gain)
    {
        var samples = Math.Min(source.Length, destination.Length) / sizeof(float);
        for (var index = 0; index < samples; index++)
        {
            var offset = index * sizeof(float);
            var sample = BinaryPrimitives.ReadSingleLittleEndian(source[offset..]) * gain;
            BinaryPrimitives.WriteSingleLittleEndian(
                destination[offset..],
                float.IsFinite(sample) ? sample : 0f);
        }

        var processed = samples * sizeof(float);
        if (destination.Length > processed)
        {
            destination[processed..].Clear();
        }
    }

    public void Dispose() => _inner.Dispose();
}
