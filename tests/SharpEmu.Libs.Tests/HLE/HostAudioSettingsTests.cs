// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE.Host;
using Xunit;

namespace SharpEmu.Libs.Tests.HLE;

public sealed class HostAudioSettingsTests
{
    [Theory]
    [InlineData(null, null, 1f)]
    [InlineData("100", null, 1f)]
    [InlineData("0", null, 0f)]
    [InlineData("40", null, 0.4f)]
    [InlineData("150", null, 1f)]
    [InlineData("-20", null, 0f)]
    [InlineData("not-a-number", null, 1f)]
    [InlineData("75", "1", 0f)]
    [InlineData("75", "true", 0f)]
    [InlineData("75", "0", 0.75f)]
    [InlineData("75", "off", 0.75f)]
    public void GainCombinesVolumeAndMute(string? volume, string? mute, float expected)
    {
        Assert.Equal(expected, HostAudioSettings.ParseGain(volume, mute), precision: 4);
    }

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("  ", "auto")]
    [InlineData(" SDL3 ", "sdl")]
    [InlineData("WINMM", "winmm")]
    [InlineData("alsa", "alsa")]
    public void BackendNameIsNormalized(string? value, string expected)
    {
        Assert.Equal(expected, HostAudioSettings.NormalizeBackendName(value));
    }

    [Fact]
    public void CatalogReturnsNoAlsaDevicesOnNonLinux()
    {
        if (OperatingSystem.IsLinux())
        {
            return;
        }

        Assert.Empty(AudioDeviceCatalog.GetPlaybackDevices("alsa"));
    }

    [Fact]
    public void CatalogEnumeratesWinMmDevicesWithoutThrowingOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var devices = AudioDeviceCatalog.GetPlaybackDevices("winmm");
        Assert.All(devices, device =>
        {
            Assert.False(string.IsNullOrWhiteSpace(device.Value));
            Assert.False(string.IsNullOrWhiteSpace(device.Label));
        });
    }

    [Fact]
    public void DeviceMatchesExactNameBeforePartialName()
    {
        var names = new[] { "Speakers (USB Audio)", "Speakers (Built-in)" };

        Assert.Equal("Speakers (Built-in)", HostAudioSettings.MatchDevice(names, "speakers (built-in)"));
        Assert.Equal("Speakers (USB Audio)", HostAudioSettings.MatchDevice(names, "Speakers"));
        Assert.Null(HostAudioSettings.MatchDevice(names, "HDMI"));
        Assert.Null(HostAudioSettings.MatchDevice(names, null));
    }

    [Fact]
    public void DeviceMatchingHandlesTruncatedWinMmNames()
    {
        var names = new[] { "Speakers (Realtek(R) Aud", "Headphones (USB Audio Dev" };

        Assert.Equal("Speakers (Realtek(R) Aud", HostAudioSettings.MatchDevice(names, "Speakers (Realtek(R) Aud"));
        Assert.Null(HostAudioSettings.MatchDevice(names, "Speakers (Realtek(R) Audio)"));
    }

    [Fact]
    public void GainStreamScalesSigned16Samples()
    {
        var source = new byte[8];
        var destination = new byte[8];
        BinaryPrimitives.WriteInt16LittleEndian(source.AsSpan(0), 10_000);
        BinaryPrimitives.WriteInt16LittleEndian(source.AsSpan(2), -10_000);
        BinaryPrimitives.WriteInt16LittleEndian(source.AsSpan(4), short.MaxValue);
        BinaryPrimitives.WriteInt16LittleEndian(source.AsSpan(6), short.MinValue);

        GainHostAudioStream.ScaleInt16(source, destination, 0.5f);

        Assert.Equal(5_000, BinaryPrimitives.ReadInt16LittleEndian(destination.AsSpan(0)));
        Assert.Equal(-5_000, BinaryPrimitives.ReadInt16LittleEndian(destination.AsSpan(2)));
        Assert.Equal(16_384, BinaryPrimitives.ReadInt16LittleEndian(destination.AsSpan(4)));
        Assert.Equal(-16_384, BinaryPrimitives.ReadInt16LittleEndian(destination.AsSpan(6)));
    }

    [Fact]
    public void GainStreamScalesFloatSamplesAndClearsInvalidValues()
    {
        var source = new byte[16];
        var destination = new byte[16];
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(0), 0.8f);
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(4), -0.4f);
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(8), float.NaN);
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(12), float.PositiveInfinity);

        GainHostAudioStream.ScaleFloat32(source, destination, 0.5f);

        Assert.Equal(0.4f, BinaryPrimitives.ReadSingleLittleEndian(destination.AsSpan(0)), precision: 5);
        Assert.Equal(-0.2f, BinaryPrimitives.ReadSingleLittleEndian(destination.AsSpan(4)), precision: 5);
        Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(destination.AsSpan(8)));
        Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(destination.AsSpan(12)));
    }

    [Theory]
    [InlineData(null, null, 1f)]
    [InlineData("1", "50", 0.5f)]
    [InlineData("0", "50", 0f)]
    [InlineData("off", "25", 0f)]
    [InlineData("1", "0", 0f)]
    [InlineData("1", "150", 1f)]
    [InlineData("1", "-10", 0f)]
    [InlineData("1", "bogus", 1f)]
    public void ControllerSpeakerGainCombinesSwitchAndVolume(string? enabled, string? volume, float expected)
    {
        Assert.Equal(expected, HostAudioSettings.ParseControllerSpeakerGain(enabled, volume), precision: 4);
    }

    [Theory]
    [InlineData(null, 1f)]
    [InlineData("40", 0.4f)]
    [InlineData("150", 1f)]
    [InlineData("-5", 0f)]
    [InlineData("bogus", 1f)]
    public void ControllerHapticGainIsAPercentage(string? volume, float expected)
    {
        Assert.Equal(expected, HostAudioSettings.ParsePercentGain(volume, 1f), precision: 4);
    }

    [Fact]
    public void ControllerGainStreamScalesSpeakerAndHapticPairsSeparately()
    {
        var source = new byte[32];
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(0), 0.8f);
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(4), -0.4f);
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(8), 0.8f);
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(12), -0.4f);
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(16), 0.6f);
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(20), float.NaN);
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(24), 0.2f);
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(28), 1f);
        var destination = new byte[32];

        ControllerAudioGainStream.ScaleControllerFloat32(source, destination, 0.5f, 0.25f);

        Assert.Equal(0.4f, BinaryPrimitives.ReadSingleLittleEndian(destination.AsSpan(0)), precision: 5);
        Assert.Equal(-0.2f, BinaryPrimitives.ReadSingleLittleEndian(destination.AsSpan(4)), precision: 5);
        Assert.Equal(0.2f, BinaryPrimitives.ReadSingleLittleEndian(destination.AsSpan(8)), precision: 5);
        Assert.Equal(-0.1f, BinaryPrimitives.ReadSingleLittleEndian(destination.AsSpan(12)), precision: 5);
        Assert.Equal(0.3f, BinaryPrimitives.ReadSingleLittleEndian(destination.AsSpan(16)), precision: 5);
        Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(destination.AsSpan(20)));
        Assert.Equal(0.05f, BinaryPrimitives.ReadSingleLittleEndian(destination.AsSpan(24)), precision: 5);
        Assert.Equal(0.25f, BinaryPrimitives.ReadSingleLittleEndian(destination.AsSpan(28)), precision: 5);
    }

    [Fact]
    public void ControllerGainStreamPreservesQueuePacingAndSilencesDisabledPair()
    {
        var inner = new RecordingStream();
        using var stream = new ControllerAudioGainStream(inner, speakerGain: 0f, hapticGain: 0.5f);
        var input = new byte[16];
        BinaryPrimitives.WriteSingleLittleEndian(input.AsSpan(0), 0.8f);
        BinaryPrimitives.WriteSingleLittleEndian(input.AsSpan(4), -0.8f);
        BinaryPrimitives.WriteSingleLittleEndian(input.AsSpan(8), 0.8f);
        BinaryPrimitives.WriteSingleLittleEndian(input.AsSpan(12), -0.8f);

        Assert.True(stream.Submit(input));
        Assert.Equal(42, stream.QueuedMilliseconds);
        Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(inner.LastSubmission.AsSpan(0)));
        Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(inner.LastSubmission.AsSpan(4)));
        Assert.Equal(0.4f, BinaryPrimitives.ReadSingleLittleEndian(inner.LastSubmission.AsSpan(8)), precision: 5);
        Assert.Equal(-0.4f, BinaryPrimitives.ReadSingleLittleEndian(inner.LastSubmission.AsSpan(12)), precision: 5);
    }

    [Fact]
    public void ControllerGainStreamAtFullVolumePassesAudioThroughUnchanged()
    {
        var inner = new RecordingStream();
        using var stream = new ControllerAudioGainStream(inner, speakerGain: 1f, hapticGain: 1f);
        var input = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };

        Assert.True(stream.Submit(input));
        Assert.Equal(input, inner.LastSubmission);
    }

    [Fact]
    public void MutedStreamSubmitsSilenceWithoutChangingPadding()
    {
        var inner = new RecordingStream();
        using var stream = new GainHostAudioStream(inner, HostPcmFormat.Signed16, 0f);
        var input = new byte[] { 1, 2, 3, 4, 5, 6 };

        Assert.True(stream.Submit(input));
        Assert.Equal(input.Length, inner.LastSubmission!.Length);
        Assert.All(inner.LastSubmission, value => Assert.Equal(0, value));
        Assert.Equal(42, stream.QueuedMilliseconds);
    }

    [Fact]
    public void FullVolumePassesAudioThroughUnchanged()
    {
        var inner = new RecordingStream();
        using var stream = new GainHostAudioStream(inner, HostPcmFormat.Signed16, 1f);
        var input = new byte[] { 0x34, 0x12, 0xFE, 0xFF };

        Assert.True(stream.Submit(input));

        Assert.Equal(input, inner.LastSubmission);
    }

    private sealed class RecordingStream : IHostAudioStream
    {
        public byte[]? LastSubmission { get; private set; }

        public int QueuedMilliseconds => 42;

        public bool Submit(ReadOnlySpan<byte> pcm)
        {
            LastSubmission = pcm.ToArray();
            return true;
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public void CatalogHandlesUnknownBackendWithoutThrowing()
    {
        var devices = AudioDeviceCatalog.GetPlaybackDevices("definitely-not-a-backend");

        Assert.NotNull(devices);
        Assert.All(devices, device =>
        {
            Assert.False(string.IsNullOrWhiteSpace(device.Value));
            Assert.False(string.IsNullOrWhiteSpace(device.Label));
        });
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("auto", null)]
    [InlineData("AUTO", null)]
    [InlineData("default", null)]
    [InlineData(" Speakers (USB) ", "Speakers (USB)")]
    public void ReadDeviceNameNormalizesAutoAndWhitespace(string? value, string? expected)
    {
        var previous = Environment.GetEnvironmentVariable("SHARPEMU_AUDIO_DEVICE");
        try
        {
            Environment.SetEnvironmentVariable("SHARPEMU_AUDIO_DEVICE", value);
            Assert.Equal(expected, HostAudioSettings.ReadDeviceName());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHARPEMU_AUDIO_DEVICE", previous);
        }
    }

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("", "auto")]
    [InlineData("  sdl3  ", "sdl")]
    [InlineData("WINMM", "winmm")]
    [InlineData("unknown-backend", "unknown-backend")]
    public void ReadBackendNormalizesEnvironmentValue(string? value, string expected)
    {
        var previous = Environment.GetEnvironmentVariable("SHARPEMU_AUDIO_BACKEND");
        try
        {
            Environment.SetEnvironmentVariable("SHARPEMU_AUDIO_BACKEND", value);
            Assert.Equal(expected, HostAudioSettings.ReadBackend());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHARPEMU_AUDIO_BACKEND", previous);
        }
    }
}
