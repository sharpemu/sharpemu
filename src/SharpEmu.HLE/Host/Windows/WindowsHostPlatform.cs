// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host.Sdl;

namespace SharpEmu.HLE.Host.Windows;

internal sealed class WindowsHostPlatform : IHostPlatform
{
    public IHostMemory Memory { get; } = new WindowsHostMemory();

    public IHostThreading Threading { get; } = new WindowsHostThreading();

    public IHostSymbolResolver Symbols { get; } = new WindowsHostSymbolResolver();

    public IHostAudioOutput Audio { get; } = CreateAudio();

    public IHostInput Input { get; } = new WindowHostInput();

    private static IHostAudioOutput CreateAudio()
    {
        var backend = HostAudioSettings.ReadBackend();
        switch (backend)
        {
            case HostAudioSettings.AutoValue:
            case "sdl":
                return new SdlHostAudio();
            case "winmm":
                return new WindowsWaveOutAudio();
            default:
                Console.Error.WriteLine(
                    $"[LOADER][WARN] Audio backend \"{backend}\" is not available on Windows; using SDL3.");
                return new SdlHostAudio();
        }
    }
}
