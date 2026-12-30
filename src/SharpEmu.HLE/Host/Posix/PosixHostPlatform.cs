// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host.Sdl;

namespace SharpEmu.HLE.Host.Posix;

internal sealed class PosixHostPlatform : IHostPlatform
{
    public IHostMemory Memory { get; } = new PosixHostMemory();

    public IHostThreading Threading { get; } = new PosixHostThreading();

    public IHostSymbolResolver Symbols { get; } = new PosixHostSymbolResolver();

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
            case "alsa":
                return new PosixHostAudio();
            default:
                Console.Error.WriteLine(
                    $"[LOADER][WARN] Audio backend \"{backend}\" is not available on Linux; using SDL3.");
                return new SdlHostAudio();
        }
    }
}
