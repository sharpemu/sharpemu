// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;

namespace SharpEmu.HLE.Host.Posix;

/// <summary>
/// POSIX audio output through ALSA. The stream accepts the seam's interleaved
/// stereo PCM16 and paces the guest via device-queue backpressure.
/// </summary>
internal sealed class PosixHostAudio : IHostAudioOutput
{
    public string BackendName => "alsa";

    public IHostAudioStream OpenStereoPcm16Stream(uint sampleRate, int maxQueuedPcmBytes = 32 * 1024)
    {
        return HostAudioSettings.Wrap(
            new PosixAlsaAudioStream(sampleRate, maxQueuedPcmBytes),
            HostPcmFormat.Signed16);
    }

    internal static IReadOnlyList<string> GetPlaybackDeviceNames()
    {
        if (!OperatingSystem.IsLinux())
        {
            return [];
        }

        try
        {
            var names = new List<string>();
            foreach (var name in EnumeratePlaybackDeviceNames())
            {
                if (!string.IsNullOrWhiteSpace(name) &&
                    !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(name);
                }
            }

            return names;
        }
        catch (DllNotFoundException)
        {
            return [];
        }
        catch (EntryPointNotFoundException)
        {
            return [];
        }
    }

    private static List<string> EnumeratePlaybackDeviceNames()
    {
        var names = new List<string>();
        if (snd_device_name_hint(-1, "pcm", out var hints) != 0 || hints == nint.Zero)
        {
            return names;
        }

        try
        {
            for (var current = hints; true; current += nint.Size)
            {
                var hint = Marshal.ReadIntPtr(current);
                if (hint == nint.Zero)
                {
                    break;
                }

                var ioId = GetHintString(hint, "IOID");
                if (ioId is not null && !string.Equals(ioId, "Output", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                names.Add(GetHintString(hint, "NAME") ?? string.Empty);
            }

            return names;
        }
        finally
        {
            _ = snd_device_name_free_hint(hints);
        }
    }

    private static string? GetHintString(nint hint, string id)
    {
        var valuePtr = snd_device_name_get_hint(hint, id);
        if (valuePtr == nint.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(valuePtr);
        }
        finally
        {
            free(valuePtr);
        }
    }

    private const string Alsa = "libasound.so.2";

    [DllImport(Alsa)]
    private static extern int snd_device_name_hint(int card, [MarshalAs(UnmanagedType.LPUTF8Str)] string iface, out nint hints);

    [DllImport(Alsa)]
    private static extern nint snd_device_name_get_hint(nint hint, [MarshalAs(UnmanagedType.LPUTF8Str)] string id);

    [DllImport(Alsa)]
    private static extern int snd_device_name_free_hint(nint hints);

    [DllImport("libc")]
    private static extern void free(nint ptr);
}
