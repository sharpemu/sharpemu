// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Pad;

namespace SharpEmu.GUI;

public partial class MainWindow
{
    private const double ControllerMeterWidth = 72;
    private const long ControllerListRefreshMilliseconds = 500;
    private const long InputTestHoldMilliseconds = 1000;
    private const int EscapeKey = 0x1B;
    private const double TestStickRadius = 41;

    private readonly List<ConnectedController> _connectedControllers = new();
    private readonly List<ConnectedController> _controllerScan = new();
    private readonly List<InputDeviceChoice> _inputDeviceChoices = new();
    private readonly List<ControllerBindingRow> _controllerRows = new();
    private readonly RawControllerInputs _controllerInputs = new();
    private readonly HashSet<int> _pressedKeys = new();
    private ConnectedController? _editedController;
    private GamepadProfile? _controllerDefaultMapping;
    private ControllerCaptureDialog? _controllerCapture;
    private uint? _controllerCaptureId;
    private long _controllerListRefreshAt;
    private bool _controllerListAvailable = true;
    private bool _controllerControlsUpdating;
    private bool _controllerInspecting;
    private HoldToStop? _inputTest;
    private bool _inputTestKeyboard;
    private IInputElement? _focusBeforeInputTest;
    private string? _inputTestPressedText;

    private InputSettings Input => _settings.Input;

    private sealed record InputDeviceChoice(string? Device, string? Path, string? Name, uint? ControllerId);

    private sealed class ControllerBindingRow(ControllerInput input, SettingRow row, Button button, TextBlock text, Border fill)
    {
        public ControllerInput Input { get; } = input;

        public SettingRow Row { get; } = row;

        public Button Button { get; } = button;

        public TextBlock Text { get; } = text;

        public Border Fill { get; } = fill;

        public double Level { get; set; } = -1;
    }

    private void InitializeControllerMapping()
    {
        foreach (var input in ControllerMapping.ControllerInputs.Concat(ControllerMapping.KeyboardInputs))
        {
            var host = input.Group switch
            {
                ControllerInputGroup.DPad => ControllerDPadHost,
                ControllerInputGroup.Sticks => ControllerSticksHost,
                _ => ControllerButtonsHost,
            };
            host.Children.Add(CreateControllerBindingRow(input));
        }

        ControllerDeviceBox.SelectionChanged += (_, _) =>
        {
            if (!_controllerControlsUpdating)
            {
                ChooseInputDevice();
            }
        };
        ControllerResetButton.Click += (_, _) => ResetEditedMapping();
        ControllerLeftDeadZoneSlider.ValueChanged += (_, _) => SetDeadZone(left: true, ControllerLeftDeadZoneSlider.Value);
        ControllerRightDeadZoneSlider.ValueChanged += (_, _) => SetDeadZone(left: false, ControllerRightDeadZoneSlider.Value);
        ControllerMouseSensitivitySlider.Minimum = InputSettings.MinimumMouseSensitivity;
        ControllerMouseSensitivitySlider.Maximum = InputSettings.MaximumMouseSensitivity;
        ControllerImmersiveMouseToggle.IsCheckedChanged += (_, _) => SetImmersiveMouse(ControllerImmersiveMouseToggle.IsChecked == true);
        ControllerMouseSensitivitySlider.ValueChanged += (_, _) => SetMouseSensitivity(ControllerMouseSensitivitySlider.Value);
        ControllerInvertMouseToggle.IsCheckedChanged += (_, _) => SetInvertMouse(ControllerInvertMouseToggle.IsChecked == true);
        AddHandler(KeyDownEvent, (_, e) => TrackPressedKey(e, down: true), RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, e) => TrackPressedKey(e, down: false), RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, (_, e) => TrackPressedMouseButton(e), RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, (_, e) => TrackPressedMouseButton(e), RoutingStrategies.Tunnel, handledEventsToo: true);
        ControllerTestButton.Click += (_, _) => ToggleInputTest();
        AddHandler(KeyDownEvent, OnInputTestKey, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnInputTestKey, RoutingStrategies.Tunnel);
        Deactivated += (_, _) =>
        {
            _pressedKeys.Clear();
            StopInputTest();
        };
        SdlLauncherGamepad.SetMappings(Input);
        RebuildInputDeviceChoices();
    }

    private SettingRow CreateControllerBindingRow(ControllerInput input)
    {
        var fill = new Border
        {
            Height = 6,
            Width = 0,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = LauncherThemes.Brush("AccentBrush"),
        };
        var meter = new Border
        {
            Width = ControllerMeterWidth,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            VerticalAlignment = VerticalAlignment.Center,
            Background = LauncherThemes.Brush("FieldBrush"),
            Child = fill,
        };
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var button = new Button
        {
            Classes = { "optionAction" },
            MinWidth = 200,
            Content = text,
        };
        var row = new SettingRow
        {
            Classes = { "optionRow" },
            Label = input.Label,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 16,
                Children = { meter, button },
            },
        };
        var binding = new ControllerBindingRow(input, row, button, text, fill);
        button.Click += async (_, _) => await CaptureBindingAsync(binding.Input);
        button.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Delete or Key.Back)
            {
                e.Handled = true;
                ClearBinding(binding.Input);
            }
        };
        _controllerRows.Add(binding);
        return row;
    }

    private void TrackPressedKey(KeyEventArgs e, bool down)
    {
        if (ControllerMapping.VirtualKey(e.Key, e.PhysicalKey) is not { } key)
        {
            return;
        }

        if (down)
        {
            _pressedKeys.Add(key);
        }
        else
        {
            _pressedKeys.Remove(key);
        }
    }

    private void TrackPressedMouseButton(PointerEventArgs e)
    {
        if (!Input.ImmersiveMouse || e.Pointer.Type != PointerType.Mouse ||
            ControllerMapping.MouseButtonKey(e.GetCurrentPoint(this).Properties.PointerUpdateKind) is not { } change)
        {
            return;
        }

        if (change.Down)
        {
            _pressedKeys.Add(change.Key);
        }
        else
        {
            _pressedKeys.Remove(change.Key);
        }
    }

    private bool IsControllerPageVisible() =>
        _activePageIndex == 1 && OptionsControllersPanel.Classes.Contains("active");

    private void PollControllerMappingPage(bool padConnected, in HostGamepadState pad)
    {
        var now = Environment.TickCount64;
        _controllerCapture?.Tick(now);
        if (_inputTest is not null && !IsControllerPageVisible())
        {
            StopInputTest();
        }

        if (_controllerCapture is null && !IsControllerPageVisible())
        {
            if (_controllerInspecting)
            {
                _controllerInspecting = false;
                SdlLauncherGamepad.ReleaseController();
            }

            return;
        }

        if (now >= _controllerListRefreshAt)
        {
            _controllerListRefreshAt = now + ControllerListRefreshMilliseconds;
            RefreshControllerList();
        }

        if (Input.KeyboardOnly)
        {
            UpdateKeyboardMeters();
            if (_inputTest is not null)
            {
                UpdateInputTest(padConnected, pad, ControllerMapping.KeyboardState(Input, _pressedKeys), default, now);
            }

            return;
        }

        if (_editedController is not { } controller)
        {
            _controllerCapture?.RequestCancel();
            StopInputTest();
            return;
        }

        _controllerInspecting = true;
        if (!SdlLauncherGamepad.TryReadController(controller.Id, _controllerInputs, Input.Find(controller.Guid), out var state))
        {
            _controllerCapture?.RequestCancel();
            StopInputTest();
            return;
        }

        _controllerCapture?.Observe(_controllerInputs, now);
        var profile = Input.Find(controller.Guid);
        if (profile?.Keys is not null)
        {
            state = ControllerMapping.WithKeys(state, ControllerMapping.ProfileKeyState(profile, _pressedKeys));
        }

        UpdateControllerMeters(state);
        UpdateInputTest(padConnected, pad, state, profile?.DeadZones ?? default, now);
    }

    private void RefreshControllerList()
    {
        var available = SdlLauncherGamepad.ListControllers(_controllerScan);
        if (available == _controllerListAvailable && _controllerScan.SequenceEqual(_connectedControllers))
        {
            return;
        }

        _controllerListAvailable = available;
        _connectedControllers.Clear();
        _connectedControllers.AddRange(_controllerScan);
        RebuildInputDeviceChoices();
    }

    private void RebuildInputDeviceChoices()
    {
        _inputDeviceChoices.Clear();
        _inputDeviceChoices.Add(new InputDeviceChoice(null, null, null, null));
        _inputDeviceChoices.Add(new InputDeviceChoice(InputSettings.KeyboardDevice, null, null, null));
        foreach (var controller in _connectedControllers)
        {
            _inputDeviceChoices.Add(new InputDeviceChoice(controller.Guid, controller.Path, controller.Name, controller.Id));
        }

        var selected = ChosenDeviceIndex();
        if (selected < 0 && Input.Device is { } device)
        {
            _inputDeviceChoices.Add(new InputDeviceChoice(device, Input.DevicePath, Input.DeviceName, null));
            selected = _inputDeviceChoices.Count - 1;
        }

        _controllerControlsUpdating = true;
        ControllerDeviceBox.ItemsSource = _inputDeviceChoices.Select(InputDeviceLabel).ToArray();
        ControllerDeviceBox.SelectedIndex = Math.Max(0, selected);
        _controllerControlsUpdating = false;
        LoadEditedDevice();
    }

    private int ChosenDeviceIndex()
    {
        if (Input.Device is null)
        {
            return 0;
        }

        if (Input.KeyboardOnly)
        {
            return 1;
        }

        var best = -1;
        for (var index = 2; index < _inputDeviceChoices.Count; index++)
        {
            var choice = _inputDeviceChoices[index];
            if (!string.Equals(choice.Device, Input.Device, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Input.DevicePath is not null && string.Equals(choice.Path, Input.DevicePath, StringComparison.Ordinal))
            {
                return index;
            }

            best = best < 0 ? index : best;
        }

        return best;
    }

    private string InputDeviceLabel(InputDeviceChoice choice, int index)
    {
        var localization = Localization.Instance;
        if (choice.Device is null)
        {
            return localization.Get("Options.Controllers.Device.Automatic");
        }

        if (string.Equals(choice.Device, InputSettings.KeyboardDevice, StringComparison.Ordinal))
        {
            return localization.Get("Options.Controllers.Device.Keyboard");
        }

        var name = choice.Name ?? choice.Device;
        if (choice.ControllerId is null)
        {
            return _controllerListAvailable ? localization.Format("Options.Controllers.Device.Absent", name) : name;
        }

        var twin = _inputDeviceChoices.Take(index).Count(earlier => earlier.ControllerId is not null && earlier.Name == choice.Name);
        return twin == 0 ? name : $"{name} ({twin + 1})";
    }

    private void ChooseInputDevice()
    {
        var index = ControllerDeviceBox.SelectedIndex;
        if (index < 0 || index >= _inputDeviceChoices.Count)
        {
            return;
        }

        StopInputTest();
        var choice = _inputDeviceChoices[index];
        Input.Device = choice.Device;
        Input.DevicePath = choice.Path;
        Input.DeviceName = choice.Name;
        SaveInputSettings();
        RebuildInputDeviceChoices();
    }

    private void LoadEditedDevice()
    {
        var previous = _editedController?.Id;
        var index = ControllerDeviceBox.SelectedIndex;
        var choice = index >= 0 && index < _inputDeviceChoices.Count ? _inputDeviceChoices[index] : null;
        _editedController = Input.KeyboardOnly ? null
            : _connectedControllers.Select(controller => (ConnectedController?)controller).FirstOrDefault(controller =>
                choice?.ControllerId is { } id ? controller!.Value.Id == id : Input.Device is null && controller!.Value.IsGamepad);
        if (_inputTest is not null && (_inputTestKeyboard != Input.KeyboardOnly || (!_inputTestKeyboard && _editedController?.Id != previous)))
        {
            StopInputTest();
        }

        _controllerDefaultMapping = _editedController is { } edited && Input.Find(edited.Guid)?.Bindings is null
            ? ControllerMapping.FromSdl(edited.Guid, edited.Name, SdlLauncherGamepad.GetMapping(edited.Id))
            : null;
        foreach (var row in _controllerRows)
        {
            row.Level = -1;
        }

        RefreshControllerMappingTexts();
    }

    private void RefreshControllerMappingTexts()
    {
        var localization = Localization.Instance;
        var keyboard = Input.KeyboardOnly;
        var controller = _editedController;
        var absent = !keyboard && Input.Device is not null && controller is null;
        var editing = keyboard || controller is not null;
        var profile = controller is { } edited ? Input.Find(edited.Guid) : absent ? Input.Find(Input.Device!) : null;

        ControllerDeviceRow.Description = localization.Get(
            keyboard ? "Options.Controllers.Keyboard.Desc"
            : absent && _controllerListAvailable ? "Options.Controllers.Absent.Desc"
            : "Options.Controllers.Device.Desc");
        if (Input.Device is null && controller is { } automatic)
        {
            ControllerDeviceRow.Description = localization.Format("Options.Controllers.Automatic.Desc", automatic.Name);
        }

        ControllerBindingsHost.IsVisible = editing;
        ControllerEmptyText.IsVisible = !editing && !(absent && _controllerListAvailable);
        ControllerEmptyText.Text = localization.Get(_controllerListAvailable ? "Options.Controllers.None" : "Options.Controllers.InUse");
        ControllerMappingRow.IsVisible = editing || profile is not null;
        ControllerMappingRow.Description = localization.Get(
            keyboard ? Input.Keyboard is null ? "Options.Controllers.Mapping.Default" : "Options.Controllers.Mapping.Custom"
            : profile is not null ? "Options.Controllers.Mapping.Custom"
            : controller is { IsGamepad: true } ? "Options.Controllers.Mapping.Default"
            : "Options.Controllers.Mapping.Unmapped");
        var testing = _inputTest is not null;
        ControllerResetButton.IsEnabled = !testing && (keyboard ? Input.Keyboard is not null : profile is not null);
        ControllerDeviceBox.IsEnabled = !testing;
        ControllerImmersiveMouseToggle.IsEnabled = !testing;
        ControllerMouseSensitivityRow.IsVisible = Input.ImmersiveMouse;
        ControllerMouseSensitivitySlider.IsEnabled = !testing;
        ControllerInvertMouseRow.IsVisible = Input.ImmersiveMouse;
        ControllerInvertMouseToggle.IsEnabled = !testing;
        ControllerMouseSensitivityText.Text = $"{Input.MouseSensitivity}%";
        ControllerTestRow.IsVisible = editing;
        ControllerTestButtonLabel.Text = localization.Get(testing ? "Options.Controllers.Test.Stop" : "Options.Controllers.Test.Start");
        ControllerTestPanel.IsVisible = testing;
        ControllerTestHowTo.Text = localization.Get(
            testing && (_inputTestKeyboard || IsTestedProfileKey(EscapeKey)) ? "Options.Controllers.Test.HowToStopKeyboard" : "Options.Controllers.Test.HowToStop");

        var deadZones = !keyboard && controller is not null;
        ControllerLeftDeadZoneRow.IsVisible = deadZones;
        ControllerRightDeadZoneRow.IsVisible = deadZones;
        _controllerControlsUpdating = true;
        ControllerLeftDeadZoneSlider.Value = profile?.LeftDeadZone ?? 0;
        ControllerRightDeadZoneSlider.Value = profile?.RightDeadZone ?? 0;
        ControllerImmersiveMouseToggle.IsChecked = Input.ImmersiveMouse;
        ControllerMouseSensitivitySlider.Value = Input.MouseSensitivity;
        ControllerInvertMouseToggle.IsChecked = Input.InvertMouseY;
        _controllerControlsUpdating = false;
        ControllerLeftDeadZoneText.Text = $"{profile?.LeftDeadZone ?? 0}%";
        ControllerRightDeadZoneText.Text = $"{profile?.RightDeadZone ?? 0}%";

        foreach (var row in _controllerRows)
        {
            var keyboardRow = row.Input.Kind == ControllerInputKind.Key;
            row.Row.IsVisible = keyboardRow == keyboard;
            row.Row.Label = row.Input.Label;
            row.Text.Text = keyboardRow
                ? ControllerMapping.DescribeKeys(ControllerMapping.KeysOf(Input, row.Input.Element))
                : ControllerMapping.DescribeController(profile, _controllerDefaultMapping?.Bindings, row.Input.Element);
        }
    }

    private void UpdateControllerMeters(in HostGamepadState state)
    {
        foreach (var row in _controllerRows)
        {
            if (row.Input.Kind == ControllerInputKind.Key)
            {
                continue;
            }

            var centered = row.Input.Kind is ControllerInputKind.StickX or ControllerInputKind.StickY;
            SetMeter(row, state.Connected ? row.Input.Level(state) : centered ? 0.5 : 0, centered);
        }
    }

    private void UpdateKeyboardMeters()
    {
        foreach (var row in _controllerRows)
        {
            if (row.Input.Kind == ControllerInputKind.Key)
            {
                var pressed = ControllerMapping.KeysOf(Input, row.Input.Element).Any(_pressedKeys.Contains);
                SetMeter(row, pressed ? 1 : 0, centered: false);
            }
        }
    }

    private static void SetMeter(ControllerBindingRow row, double level, bool centered)
    {
        if (Math.Abs(level - row.Level) < 0.004)
        {
            return;
        }

        row.Level = level;
        var position = level * ControllerMeterWidth;
        var start = centered ? Math.Min(position, ControllerMeterWidth / 2) : 0;
        row.Fill.Margin = new Thickness(start, 0, 0, 0);
        row.Fill.Width = centered ? Math.Abs(position - ControllerMeterWidth / 2) : position;
    }

    private async Task CaptureBindingAsync(ControllerInput input)
    {
        var keyboard = input.Kind == ControllerInputKind.Key;
        if (_inputTest is not null || _controllerCapture is not null || Sheets.Top is not null || (!keyboard && _editedController is null))
        {
            return;
        }

        var acceptsKeys = keyboard || ControllerMapping.KeyElements(input.Element).Count > 0;
        var controller = _editedController;
        var dialog = new ControllerCaptureDialog(
            input,
            keyboard ? Localization.Instance.Get("Options.Controllers.Device.Keyboard") : controller!.Value.Name,
            _pressedKeys.ToArray(),
            acceptsKeys,
            acceptsMouse: acceptsKeys && Input.ImmersiveMouse);
        _controllerCapture = dialog;
        _controllerCaptureId = keyboard ? null : controller!.Value.Id;
        try
        {
            if (await Sheets.ShowAsync(dialog) is not ControllerCaptureResult result)
            {
                return;
            }

            if (keyboard)
            {
                SetKeyboardKey(input, result.Key);
            }
            else if (_editedController is { } current && current.Id == controller!.Value.Id)
            {
                SetControllerBinding(input, result);
            }
        }
        finally
        {
            _controllerCapture = null;
            _controllerCaptureId = null;
        }
    }

    private bool IsCapturingFromNavigationPad() =>
        _controllerCaptureId is { } id && SdlLauncherGamepad.IsNavigating(id);

    private void ClearFocusedControllerBinding()
    {
        var focused = FocusManager?.GetFocusedElement();
        if (_controllerRows.FirstOrDefault(row => ReferenceEquals(row.Button, focused)) is { } row)
        {
            ClearBinding(row.Input);
        }
    }

    private bool IsControllerBindingFocused(Control? focused) =>
        focused is Button && _controllerRows.Any(row => ReferenceEquals(row.Button, focused));

    private void ClearBinding(ControllerInput input)
    {
        if (_inputTest is not null)
        {
            return;
        }

        if (input.Kind == ControllerInputKind.Key)
        {
            SetKeyboardKey(input, null);
        }
        else
        {
            SetControllerBinding(input, new ControllerCaptureResult(null));
        }
    }

    private void SetControllerBinding(ControllerInput input, ControllerCaptureResult result)
    {
        if (_editedController is not { } controller)
        {
            return;
        }

        var profile = Input.Find(controller.Guid);
        if (profile is null)
        {
            profile = new GamepadProfile { Guid = controller.Guid };
            Input.Gamepads.Add(profile);
        }

        profile.Name = controller.Name;
        var defaultBindings = profile.Bindings is null
            ? ControllerMapping.FromSdl(controller.Guid, controller.Name, SdlLauncherGamepad.GetMapping(controller.Id)).Bindings
            : null;
        if (result.Key is null || result.Source is not null)
        {
            ControllerMapping.SetControllerBinding(profile, defaultBindings, input.Element, result.Source);
        }

        if (result.Key is not null || result.Source is null)
        {
            ControllerMapping.SetControllerKeys(profile, input.Element, result.Key, result.SecondKey);
        }

        RemoveIfDefault(profile);
        OnInputMappingsChanged(controllerMappings: true);
    }

    private void SetKeyboardKey(ControllerInput input, int? key)
    {
        if (!Input.KeyboardOnly)
        {
            return;
        }

        ControllerMapping.SetKeys(Input, input.Element, key is { } bound ? [bound] : []);
        var defaults = KeyboardLayout.DefaultKeysFor(Input.ImmersiveMouse);
        if (Input.Keyboard!.All(entry => defaults[entry.Key].SequenceEqual(entry.Value)))
        {
            Input.Keyboard = null;
        }

        OnInputMappingsChanged(controllerMappings: false);
    }

    private void SetImmersiveMouse(bool enabled)
    {
        if (_controllerControlsUpdating || Input.ImmersiveMouse == enabled)
        {
            return;
        }

        Input.ImmersiveMouse = enabled;
        if (enabled && Input.Keyboard is { } keyboard &&
            !keyboard.Values.Any(keys => keys.Any(KeyboardLayout.MouseButtons.Contains)))
        {
            foreach (var (element, mouseButtons) in KeyboardLayout.ImmersiveMouseKeys)
            {
                keyboard[element] = [.. ControllerMapping.KeysOf(Input, element), .. mouseButtons];
            }
        }

        if (!enabled)
        {
            _pressedKeys.ExceptWith(KeyboardLayout.MouseButtons);
        }

        SaveInputSettings();
        RefreshControllerMappingTexts();
    }

    private void SetMouseSensitivity(double value)
    {
        var percent = (int)Math.Round(value);
        if (_controllerControlsUpdating || percent == Input.MouseSensitivity)
        {
            return;
        }

        Input.MouseSensitivity = percent;
        ControllerMouseSensitivityText.Text = $"{percent}%";
        SaveInputSettings();
    }

    private void SetInvertMouse(bool inverted)
    {
        if (_controllerControlsUpdating || Input.InvertMouseY == inverted)
        {
            return;
        }

        Input.InvertMouseY = inverted;
        SaveInputSettings();
    }

    private void SetDeadZone(bool left, double value)
    {
        if (_controllerControlsUpdating || _editedController is not { } controller)
        {
            return;
        }

        var percent = (int)Math.Round(value);
        var profile = Input.Find(controller.Guid);
        if (profile is null)
        {
            if (percent == 0)
            {
                return;
            }

            profile = new GamepadProfile { Guid = controller.Guid };
            Input.Gamepads.Add(profile);
        }

        profile.Name = controller.Name;
        if (left)
        {
            profile.LeftDeadZone = percent;
        }
        else
        {
            profile.RightDeadZone = percent;
        }

        RemoveIfDefault(profile);
        SaveInputSettings();
        RefreshControllerMappingTexts();
    }

    private void RemoveIfDefault(GamepadProfile profile)
    {
        if (ControllerMapping.IsDefault(profile))
        {
            Input.Gamepads.Remove(profile);
        }
    }

    private void ResetEditedMapping()
    {
        if (Input.KeyboardOnly)
        {
            Input.Keyboard = null;
            OnInputMappingsChanged(controllerMappings: false);
            return;
        }

        var guid = _editedController?.Guid ?? Input.Device;
        if (guid is not null)
        {
            Input.Gamepads.RemoveAll(profile => string.Equals(profile.Guid, guid, StringComparison.OrdinalIgnoreCase));
            OnInputMappingsChanged(controllerMappings: true);
        }
    }

    private void OnInputMappingsChanged(bool controllerMappings)
    {
        if (controllerMappings)
        {
            SdlLauncherGamepad.SetMappings(Input);
            _controllerListRefreshAt = 0;
        }

        SaveInputSettings();
        LoadEditedDevice();
    }

    private void SaveInputSettings()
    {
        ScheduleSettingsSave();
        _emulator?.UpdateInputSettings(Input, sendToGame: true);
    }

    private void TakeInputSettingsFromGame()
    {
        if (_emulator is not { } emulator || !emulator.TryTakeInputSettingsFromGame(out var settings) || settings is null)
        {
            return;
        }

        _settings.Input = settings;
        emulator.UpdateInputSettings(settings, sendToGame: false);
        ScheduleSettingsSave();
        RebuildInputDeviceChoices();
    }

    private bool IsNavigationPaused() => _inputTest is not null || IsCapturingFromNavigationPad();

    private void ToggleInputTest()
    {
        if (_inputTest is null)
        {
            StartInputTest();
        }
        else
        {
            StopInputTest();
        }
    }

    private void StartInputTest()
    {
        if (_inputTest is not null || _controllerCapture is not null || (!Input.KeyboardOnly && _editedController is null))
        {
            return;
        }

        _focusBeforeInputTest = FocusManager?.GetFocusedElement();
        _inputTestKeyboard = Input.KeyboardOnly;
        _inputTest = new HoldToStop(InputTestHoldMilliseconds);
        _inputTestPressedText = null;
        _hintKey = null;
        RefreshControllerMappingTexts();
    }

    private void StopInputTest()
    {
        if (_inputTest is null)
        {
            return;
        }

        _inputTest = null;
        _hintKey = null;
        RefreshControllerMappingTexts();
        if (_focusBeforeInputTest is InputElement { IsEffectivelyVisible: true } focus)
        {
            focus.Focus(NavigationMethod.Directional);
        }

        _focusBeforeInputTest = null;
    }

    private void OnInputTestKey(object? sender, KeyEventArgs e)
    {
        if (_inputTest is null)
        {
            return;
        }

        if (_inputTestKeyboard || (ControllerMapping.VirtualKey(e.Key, e.PhysicalKey) is { } key && IsTestedProfileKey(key)))
        {
            e.Handled = true;
        }
        else if (e.RoutedEvent == KeyDownEvent && e.Key == Key.Escape)
        {
            e.Handled = true;
            StopInputTest();
        }
    }

    private bool IsTestedProfileKey(int key) =>
        !_inputTestKeyboard && _editedController is { } controller &&
        Input.Find(controller.Guid)?.Keys is { } keys && keys.Values.Any(bound => bound.Contains(key));

    private void UpdateInputTest(bool padConnected, in HostGamepadState pad, in HostGamepadState state, StickDeadZones deadZones, long now)
    {
        if (_inputTest is not { } test)
        {
            return;
        }

        var held = (padConnected && (pad.Buttons & HostGamepadButtons.Circle) != 0) ||
                   ((_inputTestKeyboard || IsTestedProfileKey(EscapeKey)) && _pressedKeys.Contains(EscapeKey));
        if (test.Update(held, now))
        {
            StopInputTest();
            return;
        }

        ControllerTestHoldBar.Value = test.Progress;
        PlaceTestStick(ControllerTestLeftDot, ControllerTestLeftDeadZone, state.LeftX, state.LeftY, deadZones.Left);
        PlaceTestStick(ControllerTestRightDot, ControllerTestRightDeadZone, state.RightX, state.RightY, deadZones.Right);
        ControllerTestL2.Value = state.LeftTrigger;
        ControllerTestR2.Value = state.RightTrigger;
        var buttons = state.Buttons;
        var pressed = string.Join(", ", ControllerMapping.ControllerInputs
            .Where(input => input.Button != HostGamepadButtons.None && (buttons & input.Button) != 0)
            .Select(input => input.Label));
        var text = Localization.Instance.Format("Options.Controllers.Test.Pressed", pressed.Length == 0 ? "—" : pressed);
        if (text != _inputTestPressedText)
        {
            _inputTestPressedText = text;
            ControllerTestPressed.Text = text;
        }
    }

    private static void PlaceTestStick(Ellipse dot, Ellipse deadZoneRing, byte x, byte y, float deadZone)
    {
        var center = (TestStickRadius + 7) - (dot.Width / 2);
        Canvas.SetLeft(dot, center + ((x / 255.0 * 2) - 1) * TestStickRadius);
        Canvas.SetTop(dot, center + ((y / 255.0 * 2) - 1) * TestStickRadius);
        deadZoneRing.IsVisible = deadZone > 0;
        deadZoneRing.Width = deadZone * TestStickRadius * 2;
        deadZoneRing.Height = deadZoneRing.Width;
    }
}
