// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;

namespace SharpEmu.Libs.Pad;

public static class LiveInputSettings
{
    private static readonly long ChannelCheckTicks = Stopwatch.Frequency / 20;
    private static InputSettings? _current;
    private static int _version;
    private static InputSettingsChannel? _channel;
    private static bool _channelOpened;
    private static long _nextChannelCheck;
    private static ActiveController? _activeController;

    public sealed record ActiveController(string Guid, string Name);

    public static InputSettings Current => Volatile.Read(ref _current) ?? InitializeFromEnvironment();

    public static int Version => Volatile.Read(ref _version);

    public static ActiveController? Controller => Volatile.Read(ref _activeController);

    public static void Apply(InputSettings settings, bool sendToLauncher)
    {
        Volatile.Write(ref _current, settings);
        KeyboardLayout.Configure(settings);
        MouseLook.Configure(settings);
        Interlocked.Increment(ref _version);
        if (sendToLauncher && OperatingSystem.IsWindows() && _channel is InputSettingsChannel channel)
        {
            channel.SendToLauncher(settings);
        }
    }

    internal static void Poll(long now)
    {
        if (now < _nextChannelCheck)
        {
            return;
        }

        _nextChannelCheck = now + ChannelCheckTicks;
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (!_channelOpened)
        {
            _channelOpened = true;
            _channel = InputSettingsChannel.OpenFromEnvironment();
        }

        if (_channel is { } channel && channel.TryReceiveFromLauncher(out var settings) && settings is not null)
        {
            Apply(settings, sendToLauncher: false);
        }
    }

    internal static void Attach(InputSettingsChannel? channel)
    {
        _channel = channel;
        _channelOpened = true;
    }

    internal static void SetActiveController(string? guid, string? name)
    {
        var current = Volatile.Read(ref _activeController);
        if (guid is null)
        {
            Volatile.Write(ref _activeController, null);
        }
        else if (current is null || !string.Equals(current.Guid, guid, StringComparison.OrdinalIgnoreCase) || current.Name != name)
        {
            Volatile.Write(ref _activeController, new ActiveController(guid, name ?? string.Empty));
        }
    }

    private static InputSettings InitializeFromEnvironment()
    {
        var settings = InputSettings.FromEnvironment();
        return Interlocked.CompareExchange(ref _current, settings, null) ?? settings;
    }
}
