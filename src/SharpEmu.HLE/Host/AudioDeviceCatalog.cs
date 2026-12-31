// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host.Posix;
using SharpEmu.HLE.Host.Sdl;
using SharpEmu.HLE.Host.Windows;

namespace SharpEmu.HLE.Host;

/// <summary>
/// Playback device names the host audio backends can open, for the launcher's output
/// device picker. Enumeration failures leave the picker with only the system default.
/// </summary>
public static class AudioDeviceCatalog
{
    public static string NormalizeBackendName(string? backend) => HostAudioSettings.NormalizeBackendName(backend);

    public static IReadOnlyList<AudioDeviceInfo> GetPlaybackDevices(string? backend = null)
    {
        try
        {
            var normalized = HostAudioSettings.NormalizeBackendName(backend);
            if (normalized == "winmm")
            {
                return WindowsWaveOutAudio.GetPlaybackDevices();
            }

            if (normalized == "alsa")
            {
                return PosixHostAudio.GetPlaybackDevices();
            }

            return SdlHostAudio.GetPlaybackDevices();
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"[LOADER][WARN] Could not enumerate audio playback devices: {exception.Message}");
            return [];
        }
    }

    public static IReadOnlyList<AudioDeviceInfo> GetRecordingDevices()
    {
        try
        {
            return SdlAudioCapture.GetDevices();
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"[LOADER][WARN] Could not enumerate audio recording devices: {exception.Message}");
            return [];
        }
    }
}
