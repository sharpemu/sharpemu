// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SharpEmu.Libs.Pad;

namespace SharpEmu.GUI;

public sealed record ControllerCaptureResult(string? Source, int? Key = null, int? SecondKey = null);

public partial class ControllerCaptureDialog : SheetView
{
    private const long TimeoutMilliseconds = 6000;
    private const long TriggerAxisWaitMilliseconds = 200;

    private readonly ControllerInputKind _kind;
    private readonly RawControllerInputs _rest = new();
    private readonly HashSet<int> _heldKeys = new();
    private bool _started;
    private bool _restTaken;
    private long _deadline;
    private string? _pendingSource;
    private long _pendingUntil;
    private int? _firstKey;

    public ControllerCaptureDialog()
    {
        InitializeComponent();
        ShowCountdown(TimeoutMilliseconds);
        ClearButton.Click += (_, _) => Close(new ControllerCaptureResult(null));
        CancelButton.Click += (_, _) => Close();
    }

    public ControllerCaptureDialog(ControllerInput input, string deviceName, IEnumerable<int> heldKeys, bool acceptsKeys, bool acceptsMouse = false) : this()
    {
        _kind = input.Kind;
        var localization = Localization.Instance;
        TitleText.Text = localization.Format("Options.Controllers.Capture.Title", input.Label);
        PromptText.Text = localization.Format(
            input.Kind switch
            {
                ControllerInputKind.StickX => "Options.Controllers.Capture.StickX",
                ControllerInputKind.StickY => "Options.Controllers.Capture.StickY",
                ControllerInputKind.Key => "Options.Controllers.Capture.Key",
                _ => "Options.Controllers.Capture.Press",
            },
            deviceName);
        if (acceptsKeys && _kind != ControllerInputKind.Key)
        {
            KeyPromptText.IsVisible = true;
            KeyPromptText.Text = localization.Get(_kind switch
            {
                ControllerInputKind.StickX => "Options.Controllers.Capture.OrKeysX",
                ControllerInputKind.StickY => "Options.Controllers.Capture.OrKeysY",
                _ => "Options.Controllers.Capture.OrKey",
            });
        }

        if (acceptsKeys)
        {
            _heldKeys.UnionWith(heldKeys);
            AddHandler(KeyDownEvent, OnCaptureKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
            AddHandler(KeyUpEvent, OnCaptureKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
        }

        if (acceptsMouse)
        {
            MousePromptText.IsVisible = true;
            MousePromptText.Text = localization.Get("Options.Controllers.Capture.Mouse");
            AddHandler(PointerPressedEvent, OnCapturePointer, RoutingStrategies.Tunnel, handledEventsToo: true);
            AddHandler(PointerReleasedEvent, OnCapturePointer, RoutingStrategies.Tunnel, handledEventsToo: true);
        }
    }

    public override Control? InitialFocus => CancelButton;

    public void Tick(long now)
    {
        if (!IsOpen)
        {
            return;
        }

        if (!_started)
        {
            _started = true;
            _deadline = now + TimeoutMilliseconds;
        }

        if (now >= _deadline)
        {
            Close();
            return;
        }

        ShowCountdown(_deadline - now);
    }

    public void Observe(RawControllerInputs inputs, long now)
    {
        if (!IsOpen || _kind == ControllerInputKind.Key || _firstKey is not null)
        {
            return;
        }

        if (!_restTaken)
        {
            _restTaken = true;
            inputs.CopyTo(_rest);
            return;
        }

        ControllerMapping.ForgetReleased(_rest, inputs);
        var source = ControllerMapping.DetectSource(_rest, inputs, _kind);
        if (source is not null && (_kind != ControllerInputKind.Trigger || IsAxis(source)))
        {
            Close(new ControllerCaptureResult(source));
            return;
        }

        if (source is not null && _pendingSource is null)
        {
            _pendingSource = source;
            _pendingUntil = now + TriggerAxisWaitMilliseconds;
        }

        if (_pendingSource is not null && now >= _pendingUntil)
        {
            Close(new ControllerCaptureResult(_pendingSource));
        }
    }

    private void OnCaptureKeyDown(object? sender, KeyEventArgs e)
    {
        e.Handled = true;
        if (ControllerMapping.VirtualKey(e.Key, e.PhysicalKey) is { } key)
        {
            CaptureKey(key);
        }
    }

    private void OnCapturePointer(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Mouse ||
            ControllerMapping.MouseButtonKey(e.GetCurrentPoint(this).Properties.PointerUpdateKind) is not { } change)
        {
            return;
        }

        if (!change.Down)
        {
            _heldKeys.Remove(change.Key);
            return;
        }

        if (change.Key == KeyboardLayout.LeftMouseButton &&
            (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null)
        {
            return;
        }

        e.Handled = true;
        CaptureKey(change.Key);
    }

    private void CaptureKey(int key)
    {
        if (!IsOpen || _heldKeys.Contains(key) || KeyboardLayout.ReservedKeys.Contains(key) || key == _firstKey)
        {
            return;
        }

        if (_kind is not (ControllerInputKind.StickX or ControllerInputKind.StickY))
        {
            Close(new ControllerCaptureResult(null, key));
            return;
        }

        if (_firstKey is { } first)
        {
            Close(new ControllerCaptureResult(null, first, key));
            return;
        }

        _firstKey = key;
        _deadline = Environment.TickCount64 + TimeoutMilliseconds;
        KeyPromptText.Text = Localization.Instance.Get(
            _kind == ControllerInputKind.StickX ? "Options.Controllers.Capture.SecondKeyX" : "Options.Controllers.Capture.SecondKeyY");
    }

    private void OnCaptureKeyUp(object? sender, KeyEventArgs e)
    {
        if (ControllerMapping.VirtualKey(e.Key, e.PhysicalKey) is { } key)
        {
            _heldKeys.Remove(key);
        }
    }

    private static bool IsAxis(string source) => source.TrimStart('+', '-').StartsWith('a');

    private void ShowCountdown(long remainingMilliseconds) =>
        CountdownText.Text = Localization.Instance.Format(
            "Options.Controllers.Capture.Countdown",
            (remainingMilliseconds + 999) / 1000);
}
