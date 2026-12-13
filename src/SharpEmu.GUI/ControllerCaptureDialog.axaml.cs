// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SharpEmu.Libs.Pad;

namespace SharpEmu.GUI;

public sealed record ControllerCaptureResult(string? Source, int? Key = null);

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

    public ControllerCaptureDialog()
    {
        InitializeComponent();
        ShowCountdown(TimeoutMilliseconds);
        ClearButton.Click += (_, _) => Close(new ControllerCaptureResult(null));
        CancelButton.Click += (_, _) => Close();
    }

    public ControllerCaptureDialog(ControllerInput input, string deviceName, IEnumerable<int> heldKeys) : this()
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
        if (_kind == ControllerInputKind.Key)
        {
            _heldKeys.UnionWith(heldKeys);
            AddHandler(KeyDownEvent, OnCaptureKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
            AddHandler(KeyUpEvent, OnCaptureKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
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
        if (!IsOpen || _kind == ControllerInputKind.Key)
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
        if (IsOpen && ControllerMapping.VirtualKey(e.Key, e.PhysicalKey) is { } key &&
            !_heldKeys.Contains(key) && !KeyboardLayout.ReservedKeys.Contains(key))
        {
            Close(new ControllerCaptureResult(null, key));
        }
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
