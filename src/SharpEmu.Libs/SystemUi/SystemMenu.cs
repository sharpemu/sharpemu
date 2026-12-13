// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Text.Json;
using SharpEmu.HLE.FileSystem;
using SharpEmu.HLE.FileSystem.Pkg;
using SharpEmu.Libs.Overlay;
using SharpEmu.Libs.Pad;
using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.SystemUi;

internal enum SystemMenuAction
{
    Resume,
    Screenshot,
    Fullscreen,
    Performance,
    Controls,
    Quit,
}

internal enum SystemMenuPointer
{
    Move,
    Click,
    WheelUp,
    WheelDown,
}

internal static class SystemMenu
{
    private const int KeyBackspace = 0x08;
    private const int KeyEnter = 0x0D;
    private const int KeyEscape = 0x1B;
    private const int KeySpace = 0x20;
    private const int KeyLeft = 0x25;
    private const int KeyUp = 0x26;
    private const int KeyRight = 0x27;
    private const int KeyDown = 0x28;
    private const int KeyX = 0x58;
    private const int KeyZ = 0x5A;

    private const uint MenuShortcutButtons = OrbisPadButton.L1 | OrbisPadButton.R1 | OrbisPadButton.R3;
    private const uint StickLeft = 0x10000000;
    private const uint StickRight = 0x20000000;
    private const uint StickUp = 0x40000000;
    private const uint StickDown = 0x08000000;
    private const byte StickLow = 64;
    private const byte StickHigh = 192;
    private const byte DimScale = 64;

    private static readonly long OpenTimeoutTicks = Stopwatch.Frequency * 3 / 10;
    private static readonly long MenuHoldTicks = Stopwatch.Frequency * 6 / 10;
    private static readonly long ScreenshotHoldTicks = Stopwatch.Frequency * 8 / 10;
    private static readonly long FirstRepeatTicks = Stopwatch.Frequency * 40 / 100;
    private static readonly long RepeatTicks = Stopwatch.Frequency * 12 / 100;

    private static readonly SystemMenuAction[] Actions =
    [
        SystemMenuAction.Resume,
        SystemMenuAction.Screenshot,
        SystemMenuAction.Fullscreen,
        SystemMenuAction.Performance,
        SystemMenuAction.Controls,
        SystemMenuAction.Quit,
    ];

    private static readonly Action<CapturedFrame?> CapturedCallback = OnCaptured;
    private static readonly Lazy<(string Title, string? IconPath)> Application = new(ReadApplication);
    private static readonly List<int> Keys = [];
    private static readonly List<uint> ControllerChanges = [];

    private static MenuState _state;
    private static long _openingSince;
    private static CapturedFrame? _frame;
    private static int _focus;
    private static bool _confirmQuit;
    private static bool _controlsOpen;
    private static int _controlFocus;
    private static int _shownVersion;
    private static LiveInputSettings.ActiveController? _shownController;
    private static long _sequence;
    private static uint _previousButtons;
    private static long? _menuHoldSince;
    private static bool _menuHoldUsed;
    private static long? _shareDownSince;
    private static bool _shareHoldUsed;
    private static int _repeatDirection;
    private static long _repeatAt;
    private static OverlayInputScheme _scheme;
    private static Action? _toggleFullscreen;
    private static Func<bool>? _isFullscreen;

    private enum MenuState
    {
        Closed,
        Opening,
        Open,
        Quitting,
    }

    internal static bool IsOpen => _state == MenuState.Open;

    internal static CapturedFrame? FrozenFrame => _state is MenuState.Open or MenuState.Quitting ? _frame : null;

    internal static void AttachWindow(Action toggleFullscreen, Func<bool> isFullscreen)
    {
        _toggleFullscreen = toggleFullscreen;
        _isFullscreen = isFullscreen;
        _menuHoldSince = null;
        _menuHoldUsed = false;
        _shareDownSince = null;
        _shareHoldUsed = false;
        SystemMenuHintLayer.Instance.Show();
    }

    internal static void DetachWindow()
    {
        Close();
        SystemMenuHintLayer.Instance.Hide();
        _toggleFullscreen = null;
        _isFullscreen = null;
    }

    internal static void Toggle()
    {
        if (_state == MenuState.Closed)
        {
            Open();
        }
        else if (_state != MenuState.Quitting)
        {
            Close();
        }
    }

    internal static void Poll(long now)
    {
        Screenshots.DeliverCompleted();
        var state = PadExports.ReadHostDialogState();
        WatchMenuShortcut(state.HostWindowFocused ? state.ControllerButtons : 0, now);
        WatchScreenshotShortcut(state.ControllerButtons, now);
        if (_state == MenuState.Opening && now - _openingSince >= OpenTimeoutTicks)
        {
            Enter(null);
        }
        else if (_state == MenuState.Open)
        {
            PollMenu(state, now);
        }
    }

    private static void Open()
    {
        SystemMenuHintLayer.Instance.Hide();
        SystemDialogInput.BeginMenu();
        _state = MenuState.Opening;
        _openingSince = Stopwatch.GetTimestamp();
        _focus = 0;
        _confirmQuit = false;
        _controlsOpen = false;
        VulkanVideoPresenter.RequestFrameCapture(CapturedCallback);
        Console.Error.WriteLine("[LOADER][INFO] system_menu.opening");
    }

    private static void OnCaptured(CapturedFrame? frame)
    {
        if (_state == MenuState.Opening)
        {
            Enter(frame);
        }
    }

    private static void Enter(CapturedFrame? frame)
    {
        VulkanVideoPresenter.CancelFrameCapture(CapturedCallback);
        GuestExecutionPause.Engage();
        _frame = frame;
        VulkanVideoPresenter.ShowPausedFrame(Backdrop(frame));
        _state = MenuState.Open;
        var current = PadExports.ReadHostDialogState();
        _sequence = PadExports.InputHistoryPosition;
        _previousButtons = current.ControllerButtons | StickMask(current);
        _repeatDirection = 0;
        _scheme = SystemDialogInput.CurrentScheme();
        Publish();
        Console.Error.WriteLine(
            $"[LOADER][INFO] system_menu.open frame={(frame is null ? "none" : $"{frame.Width}x{frame.Height}")}");
    }

    private static void Close()
    {
        if (_state is MenuState.Closed or MenuState.Quitting)
        {
            return;
        }

        VulkanVideoPresenter.CancelFrameCapture(CapturedCallback);
        SystemMenuLayer.Instance.Hide();
        VulkanVideoPresenter.ShowPausedFrame(null);
        GuestExecutionPause.Release();
        SystemDialogInput.EndMenu();
        _state = MenuState.Closed;
        _frame = null;
        _confirmQuit = false;
        Console.Error.WriteLine("[LOADER][INFO] system_menu.close");
    }

    private static void WatchMenuShortcut(uint buttons, long now)
    {
        if ((buttons & MenuShortcutButtons) != MenuShortcutButtons)
        {
            _menuHoldSince = null;
            _menuHoldUsed = false;
            return;
        }

        _menuHoldSince ??= now;
        if (!_menuHoldUsed && now - _menuHoldSince.Value >= MenuHoldTicks)
        {
            _menuHoldUsed = true;
            Toggle();
        }
    }

    private static void WatchScreenshotShortcut(uint buttons, long now)
    {
        if ((buttons & OrbisPadButton.Share) == 0)
        {
            _shareDownSince = null;
            _shareHoldUsed = false;
        }
        else if ((buttons & OrbisPadButton.Options) != 0)
        {
            _shareHoldUsed = true;
        }
        else if (!_shareHoldUsed)
        {
            _shareDownSince ??= now;
            if (now - _shareDownSince.Value >= ScreenshotHoldTicks)
            {
                _shareHoldUsed = true;
                Screenshots.Take(ScreenshotTrigger.Controller);
            }
        }
    }

    private static void PollMenu(PadState state, long now)
    {
        var changed = false;
        var scheme = SystemDialogInput.CurrentScheme();
        if (scheme != _scheme)
        {
            _scheme = scheme;
            changed = true;
        }

        Keys.Clear();
        SystemDialogInput.TakeMenuKeys(Keys);
        foreach (var key in Keys)
        {
            switch (key)
            {
                case KeyLeft:
                    changed |= _controlsOpen ? Adjust(-1) : Move(-1);
                    break;
                case KeyRight:
                    changed |= _controlsOpen ? Adjust(1) : Move(1);
                    break;
                case KeyUp:
                    changed |= _controlsOpen ? MoveControl(-1) : Move(-1);
                    break;
                case KeyDown:
                    changed |= _controlsOpen ? MoveControl(1) : Move(1);
                    break;
                case KeyEnter or KeySpace or KeyZ:
                    Activate();
                    changed = true;
                    break;
                case KeyEscape or KeyBackspace or KeyX:
                    Back();
                    changed = true;
                    break;
            }

            if (_state != MenuState.Open)
            {
                return;
            }
        }

        ControllerChanges.Clear();
        PadExports.TakeControllerHistory(ref _sequence, ControllerChanges);
        var current = state.ControllerButtons & ~SystemDialogInput.MenuResidualButtons | StickMask(state);
        ControllerChanges.Add(current);
        foreach (var buttons in ControllerChanges)
        {
            var pressed = buttons & ~_previousButtons;
            _previousButtons = buttons;
            if ((pressed & OrbisPadButton.Cross) != 0)
            {
                Activate();
                changed = true;
            }
            else if ((pressed & OrbisPadButton.Circle) != 0)
            {
                Back();
                changed = true;
            }
            else if ((pressed & (OrbisPadButton.Left | StickLeft)) != 0)
            {
                changed |= _controlsOpen ? Adjust(-1) : Move(-1);
                Arm(-1, now);
            }
            else if ((pressed & (OrbisPadButton.Right | StickRight)) != 0)
            {
                changed |= _controlsOpen ? Adjust(1) : Move(1);
                Arm(1, now);
            }
            else if (_controlsOpen && (pressed & (OrbisPadButton.Up | StickUp)) != 0)
            {
                changed |= MoveControl(-1);
            }
            else if (_controlsOpen && (pressed & (OrbisPadButton.Down | StickDown)) != 0)
            {
                changed |= MoveControl(1);
            }

            if (_state != MenuState.Open)
            {
                return;
            }
        }

        var held = (current & (OrbisPadButton.Left | StickLeft)) != 0 ? -1
            : (current & (OrbisPadButton.Right | StickRight)) != 0 ? 1
            : 0;
        if (held == 0 || held != _repeatDirection)
        {
            _repeatDirection = 0;
        }
        else if (now >= _repeatAt)
        {
            _repeatAt = now + RepeatTicks;
            changed |= _controlsOpen ? Adjust(held) : Move(held);
        }

        changed |= _controlsOpen && (LiveInputSettings.Version != _shownVersion || LiveInputSettings.Controller != _shownController);
        if (changed)
        {
            Publish();
        }
    }

    internal static void Pointer(SystemMenuPointer action, float x, float y, float windowWidth, float windowHeight)
    {
        if (_state != MenuState.Open || _confirmQuit ||
            SystemMenuLayer.Instance.HitTest(x, y, windowWidth, windowHeight) is not { } hit)
        {
            return;
        }

        var changed = false;
        if (hit.Kind == SystemMenuHitKind.Tile)
        {
            if (_controlsOpen || hit.Index >= Actions.Length)
            {
                return;
            }

            changed = _focus != hit.Index;
            _focus = hit.Index;
            if (action == SystemMenuPointer.Click)
            {
                Activate();
                changed = true;
            }
        }
        else if (_controlsOpen)
        {
            changed = _controlFocus != hit.Index;
            _controlFocus = hit.Index;
            changed |= (action, hit.Kind) switch
            {
                (SystemMenuPointer.Click, SystemMenuHitKind.Decrease) => Adjust(-1),
                (SystemMenuPointer.Click, SystemMenuHitKind.Increase) => Adjust(1),
                (SystemMenuPointer.Click, _) when SystemMenuControls.IsToggle(FocusedControl()) => Adjust(0),
                (SystemMenuPointer.WheelUp, _) => Adjust(1),
                (SystemMenuPointer.WheelDown, _) => Adjust(-1),
                _ => false,
            };
        }

        if (changed && _state == MenuState.Open)
        {
            Publish();
        }
    }

    private static bool MoveControl(int delta)
    {
        var count = SystemMenuControls.Available(LiveInputSettings.Controller).Count;
        var focus = Math.Clamp(_controlFocus + delta, 0, count - 1);
        if (focus == _controlFocus)
        {
            return false;
        }

        _controlFocus = focus;
        return true;
    }

    private static SystemMenuControl FocusedControl()
    {
        var controls = SystemMenuControls.Available(LiveInputSettings.Controller);
        _controlFocus = Math.Clamp(_controlFocus, 0, controls.Count - 1);
        return controls[_controlFocus];
    }

    private static bool Adjust(int delta)
    {
        if (SystemMenuControls.Adjust(LiveInputSettings.Current, FocusedControl(), delta, LiveInputSettings.Controller) is not { } next)
        {
            return false;
        }

        LiveInputSettings.Apply(next, sendToLauncher: true);
        return true;
    }

    private static SystemMenuControlRow[] ControlRows()
    {
        var settings = LiveInputSettings.Current;
        var controller = LiveInputSettings.Controller;
        var controls = SystemMenuControls.Available(controller);
        _controlFocus = Math.Clamp(_controlFocus, 0, controls.Count - 1);
        var rows = new SystemMenuControlRow[controls.Count];
        for (var index = 0; index < rows.Length; index++)
        {
            var control = controls[index];
            rows[index] = new SystemMenuControlRow(
                SystemMenuLayer.Text(control.ToString()),
                SystemMenuControls.Value(settings, control, controller),
                SystemMenuControls.IsToggle(control),
                SystemMenuControls.IsOn(settings, control));
        }

        return rows;
    }

    private static void Arm(int direction, long now)
    {
        _repeatDirection = direction;
        _repeatAt = now + FirstRepeatTicks;
    }

    private static bool Move(int delta)
    {
        if (_confirmQuit)
        {
            return false;
        }

        var focus = Math.Clamp(_focus + delta, 0, Actions.Length - 1);
        if (focus == _focus)
        {
            return false;
        }

        _focus = focus;
        return true;
    }

    private static void Activate()
    {
        if (_confirmQuit)
        {
            Quit();
            return;
        }

        if (_controlsOpen)
        {
            Adjust(0);
            return;
        }

        switch (Actions[_focus])
        {
            case SystemMenuAction.Resume:
                Close();
                break;
            case SystemMenuAction.Screenshot:
                Screenshots.Take(ScreenshotTrigger.Menu);
                break;
            case SystemMenuAction.Fullscreen:
                _toggleFullscreen?.Invoke();
                break;
            case SystemMenuAction.Performance:
                PerfOverlay.Toggle();
                break;
            case SystemMenuAction.Controls:
                _controlsOpen = true;
                _controlFocus = 0;
                break;
            case SystemMenuAction.Quit:
                _confirmQuit = true;
                break;
        }
    }

    private static void Back()
    {
        if (_confirmQuit)
        {
            _confirmQuit = false;
            return;
        }

        if (_controlsOpen)
        {
            _controlsOpen = false;
            return;
        }

        Close();
    }

    private static void Quit()
    {
        _state = MenuState.Quitting;
        _confirmQuit = false;
        Publish();
        Console.Error.WriteLine("[LOADER][INFO] system_menu.quit");
        VideoOutExports.RequestQuitFromSystemMenu();
    }

    private static void Publish()
    {
        _shownVersion = LiveInputSettings.Version;
        _shownController = LiveInputSettings.Controller;
        var fullscreen = _isFullscreen?.Invoke() ?? false;
        var performance = PerfOverlay.Enabled;
        var tiles = new SystemMenuTile[Actions.Length];
        for (var index = 0; index < Actions.Length; index++)
        {
            tiles[index] = Actions[index] switch
            {
                SystemMenuAction.Resume => new SystemMenuTile(OverlayIcon.Resume, SystemMenuLayer.Text("Resume"), null,
                    false),
                SystemMenuAction.Screenshot => new SystemMenuTile(OverlayIcon.Screenshot,
                    SystemMenuLayer.Text("Screenshot"), null, false),
                SystemMenuAction.Fullscreen => fullscreen
                    ? new SystemMenuTile(OverlayIcon.Windowed, SystemMenuLayer.Text("Windowed"), null, false)
                    : new SystemMenuTile(OverlayIcon.Fullscreen, SystemMenuLayer.Text("FullScreen"), null, false),
                SystemMenuAction.Performance => new SystemMenuTile(OverlayIcon.Performance,
                    SystemMenuLayer.Text("Performance"), SystemMenuLayer.Text(performance ? "On" : "Off"),
                    performance),
                SystemMenuAction.Controls => new SystemMenuTile(OverlayIcon.Controls, SystemMenuLayer.Text("Controls"), null,
                    false),
                _ => new SystemMenuTile(OverlayIcon.Exit, SystemMenuLayer.Text("Quit"), null, false),
            };
        }

        var (title, iconPath) = Application.Value;
        SystemMenuLayer.Instance.Show(new SystemMenuView(title, iconPath, tiles, _focus, _scheme, _confirmQuit,
            _state == MenuState.Quitting, _controlsOpen ? ControlRows() : null, _controlFocus));
    }

    private static PausedFrame Backdrop(CapturedFrame? frame)
    {
        if (frame is null)
        {
            var color = OverlayPalette.Current.Background;
            var solid = new byte[16 * 9 * 4];
            for (var offset = 0; offset < solid.Length; offset += 4)
            {
                solid[offset] = color.Blue;
                solid[offset + 1] = color.Green;
                solid[offset + 2] = color.Red;
                solid[offset + 3] = 0xFF;
            }

            return new PausedFrame(solid, 16, 9, false);
        }

        var source = frame.Pixels;
        var pixels = new byte[source.Length];
        for (var offset = 0; offset < source.Length; offset += 4)
        {
            pixels[offset] = (byte)(source[offset] * DimScale >> 8);
            pixels[offset + 1] = (byte)(source[offset + 1] * DimScale >> 8);
            pixels[offset + 2] = (byte)(source[offset + 2] * DimScale >> 8);
            pixels[offset + 3] = 0xFF;
        }

        return new PausedFrame(pixels, frame.Width, frame.Height, frame.IsHdr);
    }

    private static uint StickMask(PadState state)
    {
        var mask = 0u;
        if (state.ControllerLeftX < StickLow)
        {
            mask |= StickLeft;
        }

        if (state.ControllerLeftX > StickHigh)
        {
            mask |= StickRight;
        }

        if (state.ControllerLeftY < StickLow)
        {
            mask |= StickUp;
        }

        if (state.ControllerLeftY > StickHigh)
        {
            mask |= StickDown;
        }

        return mask;
    }

    private static (string Title, string? IconPath) ReadApplication()
    {
        var fallback = VideoOutExports.GetApplicationTitleId();
        var app0 = Environment.GetEnvironmentVariable("SHARPEMU_APP0_DIR");
        if (string.IsNullOrWhiteSpace(app0))
        {
            return (fallback, null);
        }

        try
        {
            var system = Path.Combine(app0, "sce_sys");
            var icon = GameFileOverlay.ResolveFile(Path.Combine(system, "icon0.png"));
            var title = TitleFromParamJson(GameFileOverlay.ResolveFile(Path.Combine(system, "param.json"))) ??
                        TitleFromParamSfo(GameFileOverlay.ResolveFile(Path.Combine(system, "param.sfo")));
            return (string.IsNullOrWhiteSpace(title) ? fallback : title.Trim(), File.Exists(icon) ? icon : null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return (fallback, null);
        }
    }

    private static string? TitleFromParamJson(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        if (!document.RootElement.TryGetProperty("localizedParameters", out var localized) ||
            localized.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var defaultLanguage = localized.TryGetProperty("defaultLanguage", out var language) &&
                              language.ValueKind == JsonValueKind.String
            ? language.GetString()
            : null;
        var culture = OverlayText.Culture;
        var sameLanguage = localized.EnumerateObject()
            .Select(static property => property.Name)
            .FirstOrDefault(name => name.StartsWith(culture.TwoLetterISOLanguageName + "-", StringComparison.OrdinalIgnoreCase));
        foreach (var key in new[] { culture.Name, sameLanguage, defaultLanguage, "en-US" })
        {
            if (!string.IsNullOrEmpty(key) &&
                localized.TryGetProperty(key, out var entry) &&
                entry.ValueKind == JsonValueKind.Object &&
                entry.TryGetProperty("titleName", out var name) &&
                name.ValueKind == JsonValueKind.String)
            {
                return name.GetString();
            }
        }

        return null;
    }

    private static string? TitleFromParamSfo(string path) =>
        File.Exists(path) ? PkgParamSfo.ReadString(File.ReadAllBytes(path), "TITLE") : null;
}
