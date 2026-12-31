// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SDL;
using static SDL.SDL3;

namespace SharpEmu.HLE.Host.Sdl;

internal sealed unsafe class SdlAudioCapture : IHostAudioCapture
{
    private const string EnabledVariable = "SHARPEMU_MICROPHONE";
    private const string DeviceVariable = "SHARPEMU_MICROPHONE_DEVICE";
    private const string SystemDefaultValue = "default";
    private const int BacklogLimitMilliseconds = 80;
    private const int BacklogTargetMilliseconds = 20;
    private const int ReadTimeoutMilliseconds = 40;

    private readonly object _gate = new();
    private readonly int _frameBytes;
    private readonly int _bytesPerMillisecond;
    private SDL_AudioStream* _stream;

    private SdlAudioCapture(SDL_AudioStream* stream, int sampleRate, int frameBytes)
    {
        _stream = stream;
        _frameBytes = frameBytes;
        _bytesPerMillisecond = sampleRate / 1000 * frameBytes;
    }

    public static SdlAudioCapture? TryOpen(int sampleRate, int channels, HostPcmFormat format)
    {
        var requested = Environment.GetEnvironmentVariable(DeviceVariable)?.Trim();
        if (Environment.GetEnvironmentVariable(EnabledVariable) is { Length: > 0 } enabled &&
            !HostAudioSettings.IsEnabled(enabled))
        {
            Console.Error.WriteLine("[LOADER][INFO] Microphone: turned off; the game hears silence");
            return null;
        }

        SdlHostAudio.EnsureInitialized();
        if (!TryFindDevice(requested, out var device, out var name))
        {
            Console.Error.WriteLine($"[LOADER][WARN] Microphone \"{requested}\" was not found; the game hears silence");
            return null;
        }

        var spec = new SDL_AudioSpec
        {
            format = format == HostPcmFormat.Float32 ? SDL_AudioFormat.SDL_AUDIO_F32LE : SDL_AudioFormat.SDL_AUDIO_S16LE,
            channels = channels,
            freq = sampleRate,
        };
        var stream = SDL_OpenAudioDeviceStream(device, &spec, null, IntPtr.Zero);
        if (stream is null || !SDL_ResumeAudioStreamDevice(stream))
        {
            Console.Error.WriteLine($"[LOADER][WARN] Microphone unavailable; the game hears silence: {SDL_GetError()}");
            if (stream is not null)
            {
                SDL_DestroyAudioStream(stream);
            }

            return null;
        }

        Console.Error.WriteLine($"[LOADER][INFO] Microphone: {name}, {sampleRate} Hz, {channels} ch");
        var frameBytes = channels * (format == HostPcmFormat.Float32 ? sizeof(float) : sizeof(short));
        return new SdlAudioCapture(stream, sampleRate, frameBytes);
    }

    public int Read(Span<byte> destination)
    {
        lock (_gate)
        {
            if (_stream is null)
            {
                return 0;
            }

            var deadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * ReadTimeoutMilliseconds / 1000);
            int available;
            while ((available = SDL_GetAudioStreamAvailable(_stream)) < destination.Length)
            {
                if (available < 0 || Stopwatch.GetTimestamp() >= deadline)
                {
                    return 0;
                }

                Thread.Sleep(1);
            }

            if (available > destination.Length + (BacklogLimitMilliseconds * _bytesPerMillisecond))
            {
                Discard(available - destination.Length - (BacklogTargetMilliseconds * _bytesPerMillisecond));
            }

            fixed (byte* data = destination)
            {
                return Math.Max(0, SDL_GetAudioStreamData(_stream, (nint)data, destination.Length));
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stream is not null)
            {
                SDL_DestroyAudioStream(_stream);
                _stream = null;
            }
        }
    }

    public static IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        SdlHostAudio.EnsureInitialized();
        var result = new List<AudioDeviceInfo>();
        using var devices = SDL_GetAudioRecordingDevices();
        for (var index = 0; devices is not null && index < devices.Count; index++)
        {
            if (SDL_GetAudioDeviceName(devices[index]) is { Length: > 0 } name)
            {
                result.Add(new AudioDeviceInfo(name, name));
            }
        }

        return result;
    }

    private void Discard(int bytes)
    {
        Span<byte> scratch = stackalloc byte[4096];
        bytes = bytes / _frameBytes * _frameBytes;
        fixed (byte* buffer = scratch)
        {
            while (bytes > 0)
            {
                var read = SDL_GetAudioStreamData(_stream, (nint)buffer, Math.Min(bytes, scratch.Length));
                if (read <= 0)
                {
                    return;
                }

                bytes -= read;
            }
        }
    }

    private static bool TryFindDevice(string? requested, out SDL_AudioDeviceID device, out string name)
    {
        device = SDL_AUDIO_DEVICE_DEFAULT_RECORDING;
        name = "system default";
        if (string.Equals(requested, SystemDefaultValue, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var ids = new List<SDL_AudioDeviceID>();
        var names = new List<string>();
        using (var devices = SDL_GetAudioRecordingDevices())
        {
            for (var index = 0; devices is not null && index < devices.Count; index++)
            {
                if (SDL_GetAudioDeviceName(devices[index]) is { } deviceName)
                {
                    ids.Add(devices[index]);
                    names.Add(deviceName);
                }
            }
        }

        var automatic = string.IsNullOrEmpty(requested) ||
            string.Equals(requested, HostAudioSettings.AutoValue, StringComparison.OrdinalIgnoreCase);
        var matched = automatic ? ChooseControllerMicrophone(names) : HostAudioSettings.MatchDevice(names, requested);
        if (matched is null)
        {
            return automatic;
        }

        device = ids[names.IndexOf(matched)];
        name = $"\"{matched}\"";
        return true;
    }

    internal static string? ChooseControllerMicrophone(IReadOnlyList<string> names)
    {
        string? found = null;
        foreach (var name in names)
        {
            if (!SdlHostAudio.IsControllerDeviceName(name))
            {
                continue;
            }

            if (found is not null)
            {
                return null;
            }

            found = name;
        }

        return found;
    }
}
