// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpEmu.HLE.Host;
using SharpEmu.Logging;
using SharpEmu.Libs.Overlay;
using SharpEmu.Libs.Pad;
using SharpEmu.Libs.SystemUi;
using SDL;
using Silk.NET.Vulkan;
using static SDL.SDL3;

namespace SharpEmu.Libs.VideoOut;

internal readonly record struct SdlHdrState(
    bool Enabled,
    float SdrWhiteLevel,
    float Headroom);

internal sealed unsafe class SdlHostWindow : IDisposable, IHostGamepadOutput
{
    // A sandboxed child opens no SDL gamepad: the launcher reads the pad and hands it over (GamepadBridgeClient).
    private static readonly SDL_InitFlags InitFlags = SDL_InitFlags.SDL_INIT_VIDEO |
        (GamepadBridgeClient.IsConfigured ? 0 : SDL_InitFlags.SDL_INIT_GAMEPAD);
    private static readonly long CursorHideDelayTicks = 2 * Stopwatch.Frequency;
    private static readonly long InputPollTicks = Stopwatch.Frequency / 250;
    private static readonly SharpEmuLogger Log = SharpEmuLog.For("VideoOut");

    private readonly HostVideoOptions _options;
    private InputSettings _input = LiveInputSettings.Current;
    private int _inputVersion = LiveInputSettings.Version;
    private BridgeControllerGuid _bridgeGuid;
    private readonly Action? _toggleBackendHud;
    private readonly Action? _requestPssrCapture;
    private readonly object _gamepadGate = new();
    private SDL_Window* _window;
    private bool _textInputActive;
    private SDL_Gamepad* _gamepad;
    private readonly Pad.TouchContactIds _touchIds = new();
    private StickDeadZones _deadZones;
    private TouchPadBindings _touchPad;
    private byte _inputProfile;
    private readonly SdlGamepadOutput _output;
    private readonly GamepadBridgeClient? _bridge;
    private readonly BridgeEvent[] _bridgeEvents = new BridgeEvent[64];
    private bool _bridgeConnected;
    private int _closeRequested;
    private bool _closedByUser;
    private bool _fullscreen;
    private bool _focused = true;
    private bool _cursorVisible = true;
    private bool _mouseCaptured;
    private ulong _eventClockNanoseconds;
    private long _eventClockTimestamp;
    private long _cursorHideDeadline;
    private bool _surfaceRestorePending;
    private bool _hdrStateChangePending;
    private bool _disposed;
    private string _baseTitle = string.Empty;
    private string _titleSummary = string.Empty;

    public SdlHostWindow(
        string title,
        HostVideoOptions options,
        Action? toggleBackendHud = null,
        Action? requestPssrCapture = null)
    {
        _options = options.Normalize();
        _toggleBackendHud = toggleBackendHud;
        _requestPssrCapture = requestPssrCapture;
        _output = new SdlGamepadOutput(_gamepadGate);
        if (GamepadBridgeClient.IsConfigured)
        {
            _bridge = GamepadBridgeClient.TryOpenFromEnvironment();
            Console.Error.WriteLine(_bridge is not null
                ? "[LOADER][INFO] gamepad bridge: on"
                : "[LOADER][WARN] gamepad bridge: the section could not be opened; no gamepad");
        }
        else
        {
            SdlGamepadStateReader.EnableSonyHidApi();
        }
        if (!SDL_InitSubSystem(InitFlags))
        {
            throw new InvalidOperationException($"SDL video initialization failed: {GetError()}");
        }

        var flags = SDL_WindowFlags.SDL_WINDOW_VULKAN |
                    SDL_WindowFlags.SDL_WINDOW_RESIZABLE |
                    SDL_WindowFlags.SDL_WINDOW_HIGH_PIXEL_DENSITY |
                    SDL_WindowFlags.SDL_WINDOW_HIDDEN;
        _window = CreateWindow(
            FormatWindowTitle(title, RenderDocCapture.IsAvailable), _options.Width, _options.Height, flags);
        if (_window is null)
        {
            SDL_QuitSubSystem(InitFlags);
            throw new InvalidOperationException($"SDL window creation failed: {GetError()}");
        }

        _baseTitle = title;
        PerfOverlay.Configure(_options);
        MoveToConfiguredDisplay();
        ApplyConfiguredMode(_options.WindowMode);
        SetIcon();
        SDL_ShowWindow(_window);
        SDL_RaiseWindow(_window);
        if (_fullscreen && !SDL_SyncWindow(_window))
        {
            Console.Error.WriteLine($"[LOADER][WARN] SDL initial fullscreen sync failed: {GetError()}");
        }
        PublishDisplayScale();
        HostWindowInput.Connect(_bridge is null ? this : _bridge.Output);
        HostControllerLink.Connect(_bridge?.ControllerLink);
        SystemMenu.AttachWindow(ToggleFullscreen, () => _fullscreen);
        KeyboardLayout.Configure(_input);
        MouseLook.Configure(_input);
        MouseLook.Announce(_input);
        if (!GamepadBridgeClient.IsConfigured)
        {
            SdlGamepadStateReader.AddMappings(_input);
            OpenFirstGamepad();
        }

        Console.Error.WriteLine(
            $"[LOADER][INFO] SDL3 window ready: mode={_options.WindowMode} " +
            $"size={_options.Width}x{_options.Height} display={_options.DisplayIndex} " +
            $"refresh={(_options.RefreshRate == 0 ? "auto" : _options.RefreshRate)}");
        PublishDisplayRefreshRate();
        var hdr = HdrState;
        Console.Error.WriteLine(
            $"[LOADER][INFO] SDL3 display HDR: enabled={hdr.Enabled} " +
            $"sdr_white={hdr.SdrWhiteLevel:F3} headroom={hdr.Headroom:F3}");
    }

    public (int Width, int Height) PixelSize
    {
        get
        {
            var width = 0;
            var height = 0;
            if (_window is not null)
            {
                SDL_GetWindowSizeInPixels(_window, &width, &height);
            }

            return (Math.Max(width, 1), Math.Max(height, 1));
        }
    }

    public bool IsMinimized =>
        _window is not null &&
        (SDL_GetWindowFlags(_window) & SDL_WindowFlags.SDL_WINDOW_MINIMIZED) != 0;

    public bool ClosedByUser => _closedByUser;

    public SdlHdrState HdrState
    {
        get
        {
            if (_window is null)
            {
                return default;
            }

            var properties = SDL_GetWindowProperties(_window);
            fixed (byte* hdrEnabledName = SDL_PROP_WINDOW_HDR_ENABLED_BOOLEAN)
            fixed (byte* sdrWhiteName = SDL_PROP_WINDOW_SDR_WHITE_LEVEL_FLOAT)
            fixed (byte* headroomName = SDL_PROP_WINDOW_HDR_HEADROOM_FLOAT)
            {
                return new SdlHdrState(
                    (bool)SDL_GetBooleanProperty(properties, hdrEnabledName, false),
                    SDL_GetFloatProperty(properties, sdrWhiteName, 1f),
                    SDL_GetFloatProperty(properties, headroomName, 1f));
            }
        }
    }

    private void PublishDisplayRefreshRate()
    {
        if (_window is null)
        {
            return;
        }

        var display = SDL_GetDisplayForWindow(_window);
        var mode = display == 0 ? null : SDL_GetCurrentDisplayMode(display);
        if (mode is null || mode->refresh_rate <= 0)
        {
            return;
        }

        HostVideoHost.PublishDisplayRefreshRate((int)Math.Round(mode->refresh_rate, MidpointRounding.AwayFromZero));
    }

    public bool ConsumeSurfaceRestore()
    {
        var pending = _surfaceRestorePending;
        _surfaceRestorePending = false;
        return pending;
    }

    public bool ConsumeHdrStateChange()
    {
        var pending = _hdrStateChangePending;
        _hdrStateChangePending = false;
        return pending;
    }

    public byte** GetRequiredVulkanInstanceExtensions(out uint count)
    {
        uint extensionCount = 0;
        var extensions = SDL_Vulkan_GetInstanceExtensions(&extensionCount);
        count = extensionCount;
        if (extensions is null || count == 0)
        {
            throw new InvalidOperationException($"SDL did not provide Vulkan instance extensions: {GetError()}");
        }

        return extensions;
    }

    public SurfaceKHR CreateVulkanSurface(Instance instance)
    {
        VkSurfaceKHR_T* surface = null;
        if (!SDL_Vulkan_CreateSurface(
                _window,
                (VkInstance_T*)instance.Handle,
                null,
                &surface) || surface is null)
        {
            throw new InvalidOperationException($"SDL Vulkan surface creation failed: {GetError()}");
        }

        return new SurfaceKHR(unchecked((ulong)surface));
    }

    public void SetTitle(string title)
    {
        _baseTitle = title;
        ApplyWindowTitle();
    }

    private void RefreshOverlayTitle()
    {
        var summary = PerfOverlay.GetTitleBarSummary();
        if (_titleSummary != summary)
        {
            _titleSummary = summary;
            ApplyWindowTitle();
        }
    }

    private void ApplyWindowTitle()
    {
        if (_window is null)
        {
            return;
        }

        var utf8 = Marshal.StringToCoTaskMemUTF8(FormatWindowTitle(_baseTitle, RenderDocCapture.IsAvailable, _titleSummary));
        try
        {
            SDL_SetWindowTitle(_window, (byte*)utf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    public void Close() => Volatile.Write(ref _closeRequested, 1);

    public void SetRumble(byte largeMotor, byte smallMotor) => _output.SetRumble(largeMotor, smallMotor);

    public void SetHapticRumble(byte largeMotor, byte smallMotor, uint durationMs) =>
        _output.SetHapticRumble(largeMotor, smallMotor, durationMs);

    public void SetTriggerRumble(byte? leftTrigger, byte? rightTrigger) =>
        _output.SetTriggerRumble(leftTrigger, rightTrigger);

    public void SetAdaptiveTriggerEffect(
        HostAdaptiveTriggerEffect? leftTrigger,
        HostAdaptiveTriggerEffect? rightTrigger) =>
        _output.SetAdaptiveTriggerEffect(leftTrigger, rightTrigger);

    public void SetLightbar(byte red, byte green, byte blue) => _output.SetLightbar(red, green, blue);

    public void ResetLightbar() => _output.ResetLightbar();

    public void Run(
        Action initialize,
        Action<double> render,
        Action closing,
        Action? idle = null)
    {
        // A draw this thread records may wait seconds for a host compile; the wait keeps reading the window's events.
        using var pump = HostWindowPump.Register(PumpEvents);
        initialize();
        var timer = Stopwatch.StartNew();
        var last = timer.Elapsed.TotalSeconds;
        var polledAt = Stopwatch.GetTimestamp() - InputPollTicks;
        try
        {
            while (Volatile.Read(ref _closeRequested) == 0)
            {
                using var windowScope = RenderPhaseProfile.Measure(RenderPhaseProfile.Phase.WindowLoop);
                var pollTimestamp = Stopwatch.GetTimestamp();
                if (pollTimestamp - polledAt >= InputPollTicks)
                {
                    polledAt = pollTimestamp;
                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.WindowEvents))
                    {
                        PumpEvents();
                        UpdateMouseCapture();
                        LiveInputSettings.Poll(pollTimestamp);
                        if (LiveInputSettings.Version != _inputVersion)
                        {
                            ApplyInputSettings();
                        }

                        RefreshOverlayTitle();
                    }
                    if (Volatile.Read(ref _closeRequested) != 0)
                    {
                        break;
                    }

                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CursorUpdate))
                    {
                        UpdateCursorAutoHide();
                    }
                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.GamepadPoll))
                    {
                        SampleGamepad(updateDevices: false);
                    }

                    SystemMenu.Poll(pollTimestamp);
                }

                var now = timer.Elapsed.TotalSeconds;
                render(now - last);
                last = now;
                bool minimized;
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.WindowState))
                {
                    minimized = IsMinimized;
                }
                if (minimized)
                {
                    using var delayScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.WindowDelay);
                    SDL_Delay(10);
                }
                else
                {
                    idle?.Invoke();
                }
            }
        }
        finally
        {
            closing();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemMenu.DetachWindow();
        PerfOverlay.Shutdown();
        ReleaseMouse();
        SDL_ShowCursor();
        HostWindowInput.Disconnect();
        CloseGamepad();
        HostControllerLink.Connect(null);
        _bridge?.Dispose();
        if (_window is not null)
        {
            SDL_DestroyWindow(_window);
            _window = null;
        }

        SDL_QuitSubSystem(InitFlags);
    }

    private long _lastEventPumpTimestamp;

    private void PumpEvents()
    {
        if (RenderPhaseProfile.Enabled)
        {
            var timestamp = Stopwatch.GetTimestamp();
            if (_lastEventPumpTimestamp != 0)
            {
                var gap = Stopwatch.GetElapsedTime(_lastEventPumpTimestamp, timestamp).TotalMilliseconds;
                if (gap >= 1000)
                    Console.Error.WriteLine($"[PERF][WINDOW_EVENT_GAP] gap_ms={gap:F3}");
            }
            _lastEventPumpTimestamp = timestamp;
        }
        SyncTextInput();
        _eventClockNanoseconds = SDL_GetTicksNS();
        _eventClockTimestamp = Stopwatch.GetTimestamp();
        SDL_Event windowEvent;
        while (PollWindowEvent(&windowEvent))
        {
            using var eventProfile = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.WindowEventHandling);
            switch (windowEvent.Type)
            {
                case SDL_EventType.SDL_EVENT_QUIT:
                case SDL_EventType.SDL_EVENT_WINDOW_CLOSE_REQUESTED:
                    _closedByUser = true;
                    Volatile.Write(ref _closeRequested, 1);
                    break;
                case SDL_EventType.SDL_EVENT_WINDOW_FOCUS_GAINED:
                    _focused = true;
                    UpdateCursorVisibility();
                    HostWindowInput.SetFocused(true);
                    break;
                case SDL_EventType.SDL_EVENT_WINDOW_FOCUS_LOST:
                    _focused = false;
                    UpdateCursorVisibility();
                    HostWindowInput.SetFocused(false);
                    break;
                case SDL_EventType.SDL_EVENT_WINDOW_MINIMIZED:
                    _focused = false;
                    UpdateCursorVisibility();
                    HostWindowInput.SetFocused(false);
                    break;
                case SDL_EventType.SDL_EVENT_WINDOW_RESTORED:
                case SDL_EventType.SDL_EVENT_WINDOW_RESIZED:
                case SDL_EventType.SDL_EVENT_WINDOW_PIXEL_SIZE_CHANGED:
                case SDL_EventType.SDL_EVENT_WINDOW_MAXIMIZED:
                case SDL_EventType.SDL_EVENT_WINDOW_ENTER_FULLSCREEN:
                case SDL_EventType.SDL_EVENT_WINDOW_LEAVE_FULLSCREEN:
                case SDL_EventType.SDL_EVENT_WINDOW_EXPOSED:
                case SDL_EventType.SDL_EVENT_WINDOW_DISPLAY_CHANGED:
                case SDL_EventType.SDL_EVENT_WINDOW_DISPLAY_SCALE_CHANGED:
                    _surfaceRestorePending = true;
                    if (windowEvent.Type is SDL_EventType.SDL_EVENT_WINDOW_DISPLAY_CHANGED or
                        SDL_EventType.SDL_EVENT_WINDOW_ENTER_FULLSCREEN or SDL_EventType.SDL_EVENT_WINDOW_LEAVE_FULLSCREEN)
                    {
                        PublishDisplayRefreshRate();
                    }

                    if (windowEvent.Type is SDL_EventType.SDL_EVENT_WINDOW_DISPLAY_CHANGED or
                        SDL_EventType.SDL_EVENT_WINDOW_DISPLAY_SCALE_CHANGED)
                    {
                        PublishDisplayScale();
                    }

                    break;
                case SDL_EventType.SDL_EVENT_WINDOW_HDR_STATE_CHANGED:
                    _hdrStateChangePending = true;
                    break;
                case SDL_EventType.SDL_EVENT_KEY_DOWN:
                case SDL_EventType.SDL_EVENT_KEY_UP:
                    HandleKey(windowEvent.key);
                    break;
                case SDL_EventType.SDL_EVENT_TEXT_INPUT:
                    SystemDialogInput.OnText(PtrToStringUTF8(windowEvent.text.text) ?? string.Empty);
                    break;
                case SDL_EventType.SDL_EVENT_MOUSE_MOTION:
                    if (_mouseCaptured)
                    {
                        MouseLook.AddMotion(windowEvent.motion.xrel, windowEvent.motion.yrel, EventTimestamp(windowEvent.motion.timestamp));
                    }
                    else
                    {
                        ShowCursorTemporarily();
                        PointAtSystemMenu(SystemMenuPointer.Move, windowEvent.motion.x, windowEvent.motion.y);
                    }
                    break;
                case SDL_EventType.SDL_EVENT_MOUSE_BUTTON_DOWN:
                case SDL_EventType.SDL_EVENT_MOUSE_BUTTON_UP:
                    HandleMouseButton(windowEvent.button);
                    break;
                case SDL_EventType.SDL_EVENT_MOUSE_WHEEL:
                    if (!_mouseCaptured && windowEvent.wheel.y != 0)
                    {
                        PointAtSystemMenu(
                            windowEvent.wheel.y > 0 ? SystemMenuPointer.WheelUp : SystemMenuPointer.WheelDown,
                            windowEvent.wheel.mouse_x,
                            windowEvent.wheel.mouse_y);
                    }
                    break;
                case SDL_EventType.SDL_EVENT_GAMEPAD_ADDED:
                    if (_gamepad is null)
                    {
                        OpenFirstGamepad();
                    }
                    else if (SdlGamepadStateReader.HasBetterGamepad(_gamepad, _input))
                    {
                        CloseGamepad();
                        OpenFirstGamepad();
                    }
                    break;
                case SDL_EventType.SDL_EVENT_GAMEPAD_REMOVED:
                    if (_gamepad is not null && !SDL_GamepadConnected(_gamepad))
                    {
                        CloseGamepad();
                        OpenFirstGamepad();
                    }
                    break;
                case SDL_EventType.SDL_EVENT_GAMEPAD_BUTTON_DOWN:
                case SDL_EventType.SDL_EVENT_GAMEPAD_BUTTON_UP:
                case SDL_EventType.SDL_EVENT_GAMEPAD_AXIS_MOTION:
                    ApplyGamepadEvent(in windowEvent);
                    break;
                case SDL_EventType.SDL_EVENT_GAMEPAD_SENSOR_UPDATE:
                    ApplySensorEvent(in windowEvent);
                    break;
            }
        }

        PumpBridgeEvents();
    }

    // The bridge's counterpart of the gamepad events above: the launcher queued each button change, trigger crossing
    // and sensor reading as it saw it, and they are applied here in that order, so a press and its release between two
    // polls still reach the pad and the motion orientation integrates every reading over its own interval.
    private void PumpBridgeEvents()
    {
        if (_bridge is null)
        {
            return;
        }

        int count;
        while ((count = _bridge.ReadEvents(_bridgeEvents)) > 0)
        {
            for (var index = 0; index < count; index++)
            {
                ref readonly var entry = ref _bridgeEvents[index];
                if (entry.Kind == BridgeEvent.KindButton)
                {
                    HostWindowInput.SetGamepadButton((HostGamepadButtons)entry.Button, entry.Down != 0);
                }
                else if (entry.Kind is BridgeEvent.KindGyro or BridgeEvent.KindAccel)
                {
                    HostWindowInput.ApplyGamepadMotion(
                        entry.Kind == BridgeEvent.KindGyro, entry.X, entry.Y, entry.Z, entry.TimestampNanoseconds);
                }
            }
        }
    }

    private void SampleBridgeGamepad()
    {
        if (_bridge is null || !_bridge.TryReadState(out var state, out var name, out var guid))
        {
            return;
        }

        if (!guid.Equals(_bridgeGuid))
        {
            _bridgeGuid = guid;
            LiveInputSettings.SetActiveController(guid.IsEmpty ? null : guid.ToString(), name);
        }

        if (!state.Connected)
        {
            if (_bridgeConnected)
            {
                _bridgeConnected = false;
                Console.Error.WriteLine("[LOADER][INFO] gamepad bridge: gamepad disconnected");
            }

            HostWindowInput.ClearGamepad();
            return;
        }

        if (!_bridgeConnected)
        {
            _bridgeConnected = true;
            Console.Error.WriteLine(
                $"[LOADER][INFO] gamepad bridge: gamepad connected: {name ?? "SDL gamepad"} " +
                $"type={state.Type} connection={state.Connection}");
        }

        HostWindowInput.SetGamepad(name, state);
    }

    private void PublishDisplayScale()
    {
        if (_window is not null)
        {
            OverlayStyle.HostDisplayScale = SDL_GetWindowDisplayScale(_window);
        }
    }

    private void SyncTextInput()
    {
        var wanted = SystemDialogInput.WantsText;
        if (wanted == _textInputActive || _window is null)
        {
            return;
        }

        _textInputActive = wanted;
        if (wanted)
        {
            SDL_StartTextInput(_window);
        }
        else
        {
            SDL_StopTextInput(_window);
        }
    }

    private void ApplySensorEvent(in SDL_Event windowEvent)
    {
        lock (_gamepadGate)
        {
            var sensor = (SDL_SensorType)windowEvent.gsensor.sensor;
            if (_gamepad is null || windowEvent.gsensor.which != SDL_GetGamepadID(_gamepad) ||
                sensor is not (SDL_SensorType.SDL_SENSOR_GYRO or SDL_SensorType.SDL_SENSOR_ACCEL))
            {
                return;
            }

            HostWindowInput.ApplyGamepadMotion(
                sensor == SDL_SensorType.SDL_SENSOR_GYRO,
                windowEvent.gsensor.data[0],
                windowEvent.gsensor.data[1],
                windowEvent.gsensor.data[2],
                windowEvent.gsensor.sensor_timestamp);
        }
    }

    // A button event of the open gamepad, or a trigger crossing its button threshold, applied in the order SDL queued
    // it: the poll after the events sees only where the buttons ended up, so a press and its release between two polls
    // would never reach the pad.
    private void ApplyGamepadEvent(in SDL_Event windowEvent)
    {
        lock (_gamepadGate)
        {
            if (_gamepad is null)
            {
                return;
            }

            var gamepad = SDL_GetGamepadID(_gamepad);
            if (windowEvent.Type != SDL_EventType.SDL_EVENT_GAMEPAD_AXIS_MOTION)
            {
                var button = SdlGamepadStateReader.MapButton(windowEvent.gbutton.button);
                if (windowEvent.gbutton.which == gamepad && button != HostGamepadButtons.None)
                {
                    HostWindowInput.SetGamepadButton(button, windowEvent.gbutton.down);
                }

                return;
            }

            var axis = (SDL_GamepadAxis)windowEvent.gaxis.axis;
            if (windowEvent.gaxis.which == gamepad &&
                axis is SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFT_TRIGGER or SDL_GamepadAxis.SDL_GAMEPAD_AXIS_RIGHT_TRIGGER)
            {
                HostWindowInput.SetGamepadButton(
                    axis == SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFT_TRIGGER ? HostGamepadButtons.L2 : HostGamepadButtons.R2,
                    SdlGamepadStateReader.IsTriggerPressed(HostWindowInput.ToTriggerByte(windowEvent.gaxis.value)));
            }
        }
    }

    private static bool PollWindowEvent(SDL_Event* windowEvent)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.WindowEventPolling);
        if (!WindowPollProfile.Enabled) return SDL_PollEvent(windowEvent);
        var startedAt = Stopwatch.GetTimestamp();
        var returnedEvent = SDL_PollEvent(windowEvent);
        var finishedAt = Stopwatch.GetTimestamp();
        WindowPollProfile.Record(startedAt, finishedAt, returnedEvent, returnedEvent ? (uint)windowEvent->type : 0);
        return returnedEvent;
    }

    private void HandleKey(SDL_KeyboardEvent keyEvent)
    {
        var down = keyEvent.type == SDL_EventType.SDL_EVENT_KEY_DOWN;
        if (down && !keyEvent.repeat)
        {
            if (keyEvent.key == SDL_Keycode.SDLK_F1 &&
                (keyEvent.mod & SDL_Keymod.SDL_KMOD_GUI) != 0 &&
                _toggleBackendHud is not null)
            {
                _toggleBackendHud();
            }
            else if (keyEvent.key == SDL_Keycode.SDLK_F1)
            {
                PerfOverlay.Toggle();
            }
            else if (keyEvent.key == SDL_Keycode.SDLK_F2)
            {
                PerfOverlay.CycleCorner();
            }
            else if (keyEvent.key == SDL_Keycode.SDLK_F3)
            {
                SystemMenu.Toggle();
            }
            else if (keyEvent.key == SDL_Keycode.SDLK_F5)
            {
                Screenshots.Take(ScreenshotTrigger.Keyboard);
            }
            else if (IsCaptureKey(keyEvent.key))
            {
                RenderDocCapture.RequestCapture();
            }
            else if (keyEvent.key == SDL_Keycode.SDLK_F10)
            {
                _requestPssrCapture?.Invoke();
            }
            else if (keyEvent.key == SDL_Keycode.SDLK_F11)
            {
                ToggleFullscreen();
            }
        }

        if (TryMapVirtualKey(keyEvent.key, keyEvent.scancode, out var virtualKey))
        {
            HostWindowInput.SetKey(virtualKey, down);
        }
    }

    private void HandleMouseButton(SDL_MouseButtonEvent buttonEvent)
    {
        if (_mouseCaptured)
        {
            if (MouseButtonKey(buttonEvent.button) is { } key)
            {
                HostWindowInput.SetKey(key, buttonEvent.down);
            }

            return;
        }

        if (buttonEvent.down)
        {
            ShowCursorTemporarily();
            if (SystemMenu.IsOpen)
            {
                if (buttonEvent.button == 1)
                {
                    PointAtSystemMenu(SystemMenuPointer.Click, buttonEvent.x, buttonEvent.y);
                }

                return;
            }

            if (buttonEvent.button == 1 && buttonEvent.clicks == 2)
            {
                ToggleFullscreen();
            }
        }
    }

    private void PointAtSystemMenu(SystemMenuPointer action, float x, float y)
    {
        if (!SystemMenu.IsOpen || _window is null)
        {
            return;
        }

        int width;
        int height;
        if (SDL_GetWindowSize(_window, &width, &height))
        {
            SystemMenu.Pointer(action, x, y, width, height);
        }
    }

    private static int? MouseButtonKey(byte button) => button switch
    {
        1 => KeyboardLayout.LeftMouseButton,
        2 => KeyboardLayout.MiddleMouseButton,
        3 => KeyboardLayout.RightMouseButton,
        4 => KeyboardLayout.BackMouseButton,
        5 => KeyboardLayout.ForwardMouseButton,
        _ => null,
    };

    private long EventTimestamp(ulong eventNanoseconds)
    {
        var age = _eventClockNanoseconds - Math.Min(eventNanoseconds, _eventClockNanoseconds);
        return _eventClockTimestamp - (long)(age * (double)Stopwatch.Frequency / 1_000_000_000);
    }

    private void UpdateMouseCapture()
    {
        var wanted = MouseLook.Enabled && _focused && !SystemDialogInput.MenuActive && !SystemDialogInput.Capturing;
        if (wanted == _mouseCaptured || _window is null)
        {
            return;
        }

        if (!wanted)
        {
            ReleaseMouse();
            return;
        }

        if (!SDL_SetWindowRelativeMouseMode(_window, true))
        {
            Log.Warn($"The cursor could not be held in the game window for immersive keyboard and mouse ({GetError()}); the mouse still moves the right stick.");
        }

        _mouseCaptured = true;
        MouseLook.SetCaptured(true);
    }

    private void ReleaseMouse()
    {
        if (!_mouseCaptured)
        {
            return;
        }

        _mouseCaptured = false;
        MouseLook.SetCaptured(false);
        if (_window is not null)
        {
            SDL_SetWindowRelativeMouseMode(_window, false);
        }

        foreach (var key in KeyboardLayout.MouseButtons)
        {
            HostWindowInput.SetKey(key, false);
        }

        UpdateCursorVisibility();
    }

    internal static bool IsCaptureKey(SDL_Keycode key) => key == SDL_Keycode.SDLK_F12;

    internal static string FormatWindowTitle(string title, bool captureAvailable, string summary = "")
    {
        var result = string.IsNullOrEmpty(summary) ? title : $"{title} · {summary}";
        return captureAvailable ? $"{result} · Press F12 for capture" : result;
    }

    private void ToggleFullscreen()
    {
        if (_fullscreen)
        {
            SDL_SetWindowFullscreen(_window, false);
            SDL_SetWindowFullscreenMode(_window, null);
            SDL_SetWindowResizable(_window, true);
            SDL_SetWindowSize(_window, _options.Width, _options.Height);
            MoveToConfiguredDisplay();
            _fullscreen = false;
            UpdateCursorVisibility();
            return;
        }

        ApplyConfiguredMode(
            _options.WindowMode == HostWindowMode.ExclusiveFullscreen
                ? HostWindowMode.ExclusiveFullscreen
                : HostWindowMode.Borderless);
    }

    private void ApplyConfiguredMode(HostWindowMode mode)
    {
        if (mode == HostWindowMode.Windowed)
        {
            _fullscreen = false;
            UpdateCursorVisibility();
            return;
        }

        if (mode == HostWindowMode.ExclusiveFullscreen)
        {
            var display = GetConfiguredDisplay();
            SDL_DisplayMode closest;
            if (SDL_GetClosestFullscreenDisplayMode(
                    display,
                    _options.Width,
                    _options.Height,
                    _options.RefreshRate,
                    true,
                    &closest))
            {
                SDL_SetWindowFullscreenMode(_window, &closest);
            }
            else
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARN] SDL exclusive mode unavailable; using borderless: {GetError()}");
                SDL_SetWindowFullscreenMode(_window, null);
            }
        }
        else
        {
            SDL_SetWindowFullscreenMode(_window, null);
        }

        SDL_SetWindowFullscreen(_window, true);
        _fullscreen = true;
        UpdateCursorVisibility();
    }

    private void UpdateCursorVisibility()
    {
        _cursorHideDeadline = 0;
        SetCursorVisible(!_fullscreen || !_focused);
    }

    private void ShowCursorTemporarily()
    {
        if (!_fullscreen || !_focused)
        {
            return;
        }

        SetCursorVisible(true);
        _cursorHideDeadline = Stopwatch.GetTimestamp() + CursorHideDelayTicks;
    }

    private void UpdateCursorAutoHide()
    {
        if (!_fullscreen || !_focused || !_cursorVisible || _cursorHideDeadline == 0 ||
            Stopwatch.GetTimestamp() < _cursorHideDeadline)
        {
            return;
        }

        _cursorHideDeadline = 0;
        SetCursorVisible(false);
    }

    private void SetCursorVisible(bool visible)
    {
        if (_cursorVisible == visible)
        {
            return;
        }

        if (visible)
        {
            SDL_ShowCursor();
        }
        else
        {
            SDL_HideCursor();
        }

        _cursorVisible = visible;
    }

    private void MoveToConfiguredDisplay()
    {
        var display = GetConfiguredDisplay();
        SDL_Rect bounds;
        if (SDL_GetDisplayBounds(display, &bounds))
        {
            var x = bounds.x + Math.Max(0, (bounds.w - _options.Width) / 2);
            var y = bounds.y + Math.Max(0, (bounds.h - _options.Height) / 2);
            SDL_SetWindowPosition(_window, x, y);
        }
    }

    private SDL_DisplayID GetConfiguredDisplay()
    {
        using var displays = SDL_GetDisplays();
        if (displays is null || displays.Count == 0)
        {
            return SDL_GetPrimaryDisplay();
        }

        return displays[Math.Clamp(_options.DisplayIndex, 0, displays.Count - 1)];
    }

    private void OpenFirstGamepad()
    {
        lock (_gamepadGate)
        {
            _gamepad = SdlGamepadStateReader.OpenPreferredGamepad(_input);
            if (_gamepad is null)
            {
                return;
            }

            var guid = SdlGamepadStateReader.GetGuid(SDL_GetGamepadID(_gamepad));
            ApplyProfile(guid);
            LiveInputSettings.SetActiveController(guid, SdlGamepadStateReader.GetName(_gamepad));
            _output.Gamepad = _gamepad;
            _output.Type = SdlGamepadStateReader.MapGamepadType(SDL_GetRealGamepadType(_gamepad));
            SdlGamepadStateReader.EnableSensors(_gamepad);
        }

        Console.Error.WriteLine(
            $"[LOADER][INFO] SDL gamepad connected: {DescribeGamepad()} " +
            $"type={_output.Type} connection={SdlGamepadStateReader.GetConnection(_gamepad)}");
        SampleGamepad();
    }

    private void ApplyInputSettings()
    {
        _inputVersion = LiveInputSettings.Version;
        var previous = _input;
        _input = LiveInputSettings.Current;
        if (GamepadBridgeClient.IsConfigured)
        {
            return;
        }

        SdlGamepadStateReader.ReplaceMappings(previous, _input);
        if (_gamepad is null || !SdlGamepadStateReader.SameDeviceChoice(previous, _input))
        {
            CloseGamepad();
            OpenFirstGamepad();
            return;
        }

        lock (_gamepadGate)
        {
            ApplyProfile(SdlGamepadStateReader.GetGuid(SDL_GetGamepadID(_gamepad)));
        }
    }

    private void ApplyProfile(string? guid)
    {
        _deadZones = _input.DeadZonesFor(guid);
        _touchPad = _input.TouchPadFor(guid);
        _inputProfile = _input.ProfileSlot(guid);
    }

    private void CloseGamepad()
    {
        lock (_gamepadGate)
        {
            if (_gamepad is not null)
            {
                SDL_CloseGamepad(_gamepad);
                _gamepad = null;
            }

            _output.Reset();
        }

        HostWindowInput.ClearGamepad();
        LiveInputSettings.SetActiveController(null, null);
    }

    private void SampleGamepad(bool updateDevices = true)
    {
        if (_bridge is not null)
        {
            SampleBridgeGamepad();
            return;
        }

        lock (_gamepadGate)
        {
            if (!IsGamepadConnected())
            {
                HostWindowInput.ClearGamepad();
                return;
            }

            if (updateDevices)
                SDL_UpdateGamepads();
            var state = SdlGamepadStateReader.ReadFull(_gamepad, _touchIds, _deadZones, _touchPad, _inputProfile);
            HostWindowInput.SetGamepad(
                DescribeGamepad(),
                state);
        }
    }

    private bool IsGamepadConnected() => _gamepad is not null && SDL_GamepadConnected(_gamepad);

    private string DescribeGamepad() => SdlGamepadStateReader.GetName(_gamepad);

    private static bool TryMapVirtualKey(SDL_Keycode key, SDL_Scancode scancode, out int virtualKey)
    {
        virtualKey = key is >= SDL_Keycode.SDLK_A and <= SDL_Keycode.SDLK_Z
            ? 0x41 + (int)(key - SDL_Keycode.SDLK_A)
            : scancode switch
            {
                >= SDL_Scancode.SDL_SCANCODE_1 and <= SDL_Scancode.SDL_SCANCODE_9 => 0x31 + (scancode - SDL_Scancode.SDL_SCANCODE_1),
                SDL_Scancode.SDL_SCANCODE_0 => 0x30,
                SDL_Scancode.SDL_SCANCODE_RETURN => 0x0D,
                SDL_Scancode.SDL_SCANCODE_ESCAPE => 0x1B,
                SDL_Scancode.SDL_SCANCODE_BACKSPACE => 0x08,
                SDL_Scancode.SDL_SCANCODE_TAB => 0x09,
                SDL_Scancode.SDL_SCANCODE_SPACE => 0x20,
                SDL_Scancode.SDL_SCANCODE_MINUS => 0xBD,
                SDL_Scancode.SDL_SCANCODE_EQUALS => 0xBB,
                SDL_Scancode.SDL_SCANCODE_LEFTBRACKET => 0xDB,
                SDL_Scancode.SDL_SCANCODE_RIGHTBRACKET => 0xDD,
                SDL_Scancode.SDL_SCANCODE_BACKSLASH or SDL_Scancode.SDL_SCANCODE_NONUSHASH => 0xDC,
                SDL_Scancode.SDL_SCANCODE_SEMICOLON => 0xBA,
                SDL_Scancode.SDL_SCANCODE_APOSTROPHE => 0xDE,
                SDL_Scancode.SDL_SCANCODE_GRAVE => 0xC0,
                SDL_Scancode.SDL_SCANCODE_COMMA => 0xBC,
                SDL_Scancode.SDL_SCANCODE_PERIOD => 0xBE,
                SDL_Scancode.SDL_SCANCODE_SLASH => 0xBF,
                SDL_Scancode.SDL_SCANCODE_NONUSBACKSLASH => 0xE2,
                SDL_Scancode.SDL_SCANCODE_CAPSLOCK => 0x14,
                >= SDL_Scancode.SDL_SCANCODE_F1 and <= SDL_Scancode.SDL_SCANCODE_F12 => 0x70 + (scancode - SDL_Scancode.SDL_SCANCODE_F1),
                >= SDL_Scancode.SDL_SCANCODE_F13 and <= SDL_Scancode.SDL_SCANCODE_F24 => 0x7C + (scancode - SDL_Scancode.SDL_SCANCODE_F13),
                SDL_Scancode.SDL_SCANCODE_PRINTSCREEN => 0x2C,
                SDL_Scancode.SDL_SCANCODE_SCROLLLOCK => 0x91,
                SDL_Scancode.SDL_SCANCODE_PAUSE => 0x13,
                SDL_Scancode.SDL_SCANCODE_INSERT => 0x2D,
                SDL_Scancode.SDL_SCANCODE_HOME => 0x24,
                SDL_Scancode.SDL_SCANCODE_PAGEUP => 0x21,
                SDL_Scancode.SDL_SCANCODE_DELETE => 0x2E,
                SDL_Scancode.SDL_SCANCODE_END => 0x23,
                SDL_Scancode.SDL_SCANCODE_PAGEDOWN => 0x22,
                SDL_Scancode.SDL_SCANCODE_RIGHT => 0x27,
                SDL_Scancode.SDL_SCANCODE_LEFT => 0x25,
                SDL_Scancode.SDL_SCANCODE_DOWN => 0x28,
                SDL_Scancode.SDL_SCANCODE_UP => 0x26,
                SDL_Scancode.SDL_SCANCODE_NUMLOCKCLEAR => 0x90,
                SDL_Scancode.SDL_SCANCODE_KP_DIVIDE => 0x6F,
                SDL_Scancode.SDL_SCANCODE_KP_MULTIPLY => 0x6A,
                SDL_Scancode.SDL_SCANCODE_KP_MINUS => 0x6D,
                SDL_Scancode.SDL_SCANCODE_KP_PLUS => 0x6B,
                SDL_Scancode.SDL_SCANCODE_KP_ENTER => KeyboardLayout.NumpadEnterKey,
                >= SDL_Scancode.SDL_SCANCODE_KP_1 and <= SDL_Scancode.SDL_SCANCODE_KP_9 => 0x61 + (scancode - SDL_Scancode.SDL_SCANCODE_KP_1),
                SDL_Scancode.SDL_SCANCODE_KP_0 => 0x60,
                SDL_Scancode.SDL_SCANCODE_KP_PERIOD => 0x6E,
                SDL_Scancode.SDL_SCANCODE_APPLICATION => 0x5D,
                SDL_Scancode.SDL_SCANCODE_LCTRL => 0xA2,
                SDL_Scancode.SDL_SCANCODE_LSHIFT => 0xA0,
                SDL_Scancode.SDL_SCANCODE_LALT => 0xA4,
                SDL_Scancode.SDL_SCANCODE_LGUI => 0x5B,
                SDL_Scancode.SDL_SCANCODE_RCTRL => 0xA3,
                SDL_Scancode.SDL_SCANCODE_RSHIFT => 0xA1,
                SDL_Scancode.SDL_SCANCODE_RALT => 0xA5,
                SDL_Scancode.SDL_SCANCODE_RGUI => 0x5C,
                _ => 0,
            };
        return virtualKey != 0;
    }

    private void SetIcon()
    {
        if (!PngSplashLoader.TryLoadIcon(out var pixels, out var width, out var height))
        {
            return;
        }

        fixed (byte* data = pixels)
        {
            var surface = SDL_CreateSurfaceFrom(
                (int)width,
                (int)height,
                SDL_PixelFormat.SDL_PIXELFORMAT_ABGR8888,
                (nint)data,
                checked((int)width * 4));
            if (surface is not null)
            {
                SDL_SetWindowIcon(_window, surface);
                SDL_DestroySurface(surface);
            }
        }
    }

    private static SDL_Window* CreateWindow(string title, int width, int height, SDL_WindowFlags flags)
    {
        var utf8 = Marshal.StringToCoTaskMemUTF8(title);
        try
        {
            return SDL_CreateWindow((byte*)utf8, width, height, flags);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    private static string GetError() =>
        Marshal.PtrToStringUTF8((nint)Unsafe_SDL_GetError()) ?? "unknown SDL error";
}
