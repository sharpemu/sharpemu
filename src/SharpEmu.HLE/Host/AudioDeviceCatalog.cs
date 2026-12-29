// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host.Sdl;
using SharpEmu.HLE.Host.Windows;

namespace SharpEmu.HLE.Host;

/// <summary>
/// Playback device names the host audio backends can open, for the launcher's output
/// device picker. Enumeration failures leave the picker with only the system default.
/// </summary>
public static class AudioDeviceCatalog
{
    public static IReadOnlyList<string> GetPlaybackDeviceNames(string? backend = null)
    {
        try
        {
            var normalized = HostAudioSettings.NormalizeBackendName(backend);
            if (normalized == "winmm" && OperatingSystem.IsWindows())
            {
                return WindowsWaveOutAudio.GetPlaybackDeviceNames();
            }

            if (normalized == "alsa")
            {
                // ALSA device names are not enumerated here; keep the manual/default choice.
                return [];
            }

            return SdlHostAudio.GetPlaybackDeviceNames();
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"[LOADER][WARN] Could not enumerate audio playback devices: {exception.Message}");
            return [];
        }
    }
}
