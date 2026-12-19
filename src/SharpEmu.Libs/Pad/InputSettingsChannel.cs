// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text;
using SharpEmu.Logging;

namespace SharpEmu.Libs.Pad;

[SupportedOSPlatform("windows")]
public sealed unsafe class InputSettingsChannel : IDisposable
{
    public const string EnvironmentVariable = "SHARPEMU_INPUT_CHANNEL";
    public const int SlotCapacity = 64 * 1024;

    private const uint Magic = 0x43495053;
    private const int HeaderSize = 64;
    private const int SlotHeaderSize = 8;
    private const int SlotSize = SlotHeaderSize + SlotCapacity;
    private const int LauncherSlotOffset = HeaderSize;
    private const int GameSlotOffset = HeaderSize + SlotSize;
    private const int Size = HeaderSize + (2 * SlotSize);
    private const int ReadAttempts = 64;

    private static readonly SharpEmuLogger Log = SharpEmuLog.For("Pad");

    private byte* _view;
    private nint _ownedHandle;
    private int _launcherSequenceSeen;
    private int _gameSequenceSeen;

    private InputSettingsChannel(byte* view, nint handle, bool ownsHandle)
    {
        _view = view;
        Handle = handle;
        _ownedHandle = ownsHandle ? handle : 0;
    }

    public nint Handle { get; }

    public KeyValuePair<string, string> ChildEnvironment =>
        new(EnvironmentVariable, ((long)Handle).ToString(CultureInfo.InvariantCulture));

    public static InputSettingsChannel Create()
    {
        var view = GamepadBridgeSection.CreateView(Size, "the input settings channel", out var handle);
        Volatile.Write(ref *(uint*)view, Magic);
        return new InputSettingsChannel(view, handle, ownsHandle: true);
    }

    public static InputSettingsChannel? OpenFromEnvironment()
    {
        var text = Environment.GetEnvironmentVariable(EnvironmentVariable);
        return string.IsNullOrWhiteSpace(text) ||
               !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var handle)
            ? null
            : Open((nint)handle);
    }

    public static InputSettingsChannel? Open(nint handle)
    {
        var view = GamepadBridgeSection.OpenView(handle, Size);
        if (view is null)
        {
            return null;
        }

        if (Volatile.Read(ref *(uint*)view) != Magic)
        {
            GamepadBridgeSection.Release(view, 0);
            return null;
        }

        return new InputSettingsChannel(view, handle, ownsHandle: false);
    }

    public void SendToGame(InputSettings settings) => Write(LauncherSlotOffset, settings);

    public bool TryReceiveFromGame(out InputSettings? settings) =>
        TryRead(GameSlotOffset, ref _gameSequenceSeen, out settings);

    public void SendToLauncher(InputSettings settings) => Write(GameSlotOffset, settings);

    public bool TryReceiveFromLauncher(out InputSettings? settings) =>
        TryRead(LauncherSlotOffset, ref _launcherSequenceSeen, out settings);

    public void Dispose()
    {
        GamepadBridgeSection.Release(_view, _ownedHandle);
        _view = null;
        _ownedHandle = 0;
    }

    private void Write(int offset, InputSettings settings)
    {
        var json = Encoding.UTF8.GetBytes(settings.Serialize());
        if (json.Length > SlotCapacity)
        {
            Log.Warn($"The input settings ({json.Length} bytes) do not fit the {SlotCapacity}-byte channel to the other process and were not sent.");
            return;
        }

        var slot = _view + offset;
        Interlocked.Increment(ref *(int*)slot);
        Unsafe.WriteUnaligned(slot + 4, json.Length);
        json.CopyTo(new Span<byte>(slot + SlotHeaderSize, json.Length));
        Interlocked.Increment(ref *(int*)slot);
    }

    private bool TryRead(int offset, ref int sequenceSeen, out InputSettings? settings)
    {
        settings = null;
        var slot = _view + offset;
        for (var attempt = 0; attempt < ReadAttempts; attempt++)
        {
            var before = Volatile.Read(ref *(int*)slot);
            if (before == sequenceSeen)
            {
                return false;
            }

            if ((before & 1) != 0)
            {
                Thread.SpinWait(16);
                continue;
            }

            var length = Unsafe.ReadUnaligned<int>(slot + 4);
            if (length is < 0 or > SlotCapacity)
            {
                return false;
            }

            var json = new ReadOnlySpan<byte>(slot + SlotHeaderSize, length).ToArray();
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref *(int*)slot) != before)
            {
                continue;
            }

            sequenceSeen = before;
            settings = InputSettings.Parse(Encoding.UTF8.GetString(json));
            return true;
        }

        return false;
    }
}
