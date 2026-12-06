// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using SharpEmu.GUI.Controls;
using SharpEmu.Libs.Overlay;
using SkiaSharp;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SharpEmu.GUI;

// While the emulator holds the game's long sleeps for a shader compile (HostCompileStallLog), a banner hangs just below
// the top edge of the game's window. The game's own window cannot draw it: the thread that presents its frames is the
// one waiting for the compile. The banner stays a moment after the hold ends, so a run of short compiles does not flicker.
internal sealed class CompileNotice : Window
{
    private const double WindowWidth = 720;
    private const double WindowHeight = 96;
    private const float SpinnerSize = 18;
    private const double FadeSeconds = 0.2;
    private const double LingerSeconds = 0.4;

    private static CompileNotice? _current;

    private readonly Func<int> _processId;
    private readonly Banner _banner = new(LauncherThemes.CurrentOverlayPalette(), Localization.Instance.Get("CompileNotice.Text"));
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly OverlaySurface _surface = new() { IsHitTestVisible = false };
    private double _time;
    private double _opacity;
    private double? _releasedAt;

    // Shows the banner while held, and lets it go once the hold ends; processId names the emulator whose window it marks.
    public static void Set(bool held, Func<int> processId)
    {
        if (!held)
        {
            _current?.Release();
            return;
        }

        if (_current is { } shown)
        {
            shown._releasedAt = null;
            return;
        }

        var notice = new CompileNotice(processId);
        _current = notice;
        notice.Closed += (_, _) =>
        {
            if (ReferenceEquals(_current, notice))
            {
                _current = null;
            }
        };
        notice._timer.Start();
        notice.Update();
    }

    // Removes the banner at once, as when the emulator exits.
    public static void Dismiss() => _current?.Close();

    private CompileNotice(Func<int> processId)
    {
        _processId = processId;
        Width = WindowWidth;
        Height = WindowHeight;
        CanResize = false;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        WindowDecorations = WindowDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        _surface.Paint = Paint;
        Content = _surface;
        _timer.Tick += (_, _) => Update();
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }

    private void Release() => _releasedAt ??= _time;

    private void Update()
    {
        var now = _clock.Elapsed.TotalSeconds;
        var step = (now - _time) / FadeSeconds;
        _time = now;
        var leaving = _releasedAt is { } released && now - released >= LingerSeconds;
        _opacity = Math.Clamp(_opacity + (leaving ? -step : step), 0, 1);
        if (leaving && _opacity == 0)
        {
            Close();
            return;
        }

        // Keep ticking while hidden so a game restored during a compile gets its banner back.
        var target = OperatingSystem.IsWindows()
            ? ForegroundGameClientArea(_processId())
            : Screens.Primary?.WorkingArea;
        if (target is not { } client)
        {
            if (IsVisible) Hide();
            return;
        }

        var width = Math.Min(WindowWidth, client.Width / RenderScaling);
        Width = width;
        var position = new PixelPoint(client.X + (client.Width - (int)(width * RenderScaling)) / 2, client.Y);
        if (Position != position) Position = position;
        if (!IsVisible)
        {
            Show();
            MakeClickThrough();
        }
        _surface.InvalidateVisual();
    }

    private void Paint(SKCanvas canvas, Size size)
    {
        if (_opacity <= 0)
        {
            return;
        }

        var eased = (float)(1 - Math.Pow(1 - _opacity, 3));
        using var layer = new SKPaint { Color = SKColors.White.WithAlpha((byte)(eased * 255)) };
        canvas.SaveLayer(layer);
        canvas.Translate(0, (1 - eased) * -OverlayStyle.BannerUnit * 10);
        _banner.Time = _time;
        _banner.Render(canvas, (int)size.Width, (int)size.Height, OverlayStyle.BannerUnit);
        canvas.Restore();
    }

    private sealed class Banner(OverlayPalette palette, string text) : OverlayBannerLayer
    {
        public double Time { get; set; }

        public override OverlayBannerAlignment Alignment => OverlayBannerAlignment.Center;

        protected override OverlayPalette Palette => palette;

        protected override float BannerUnit => OverlayStyle.BannerUnit;

        protected override float MeasureContent(OverlayPainter p) =>
            p.U(SpinnerSize) + p.U(OverlayStyle.BannerPadding) * 0.7f + p.Measure(text, OverlayStyle.Label);

        protected override void DrawContent(OverlayPainter p, SKRect content)
        {
            var spinner = p.U(SpinnerSize);
            var ring = SKRect.Create(content.Left, content.MidY - spinner / 2, spinner, spinner);
            using (var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = p.U(2.5f), StrokeCap = SKStrokeCap.Round })
            {
                ring.Inflate(-stroke.StrokeWidth / 2, -stroke.StrokeWidth / 2);
                stroke.Color = p.Palette.Raised;
                p.Canvas.DrawOval(ring, stroke);
                stroke.Color = p.Palette.Accent;
                p.Canvas.DrawArc(ring, (float)(Time * 360 % 360), 100, false, stroke);
            }

            var textLeft = content.Left + spinner + p.U(OverlayStyle.BannerPadding) * 0.7f;
            p.Text(text, textLeft, content.MidY + p.U(OverlayStyle.Label.Size) * 0.35f, OverlayStyle.Label,
                p.Palette.Text, content.Right - textLeft);
        }
    }

    private static PixelRect? ForegroundGameClientArea(int processId)
    {
        var window = GetForegroundWindow();
        if (processId == 0 || window == 0 || GetWindowThreadProcessId(window, out var owner) == 0 ||
            owner != processId || IsIconic(window) || !IsWindowVisible(window) ||
            !GetClientRect(window, out var client) || client.Right <= client.Left || client.Bottom <= client.Top)
        {
            return null;
        }

        var origin = new NativePoint();
        return ClientToScreen(window, ref origin)
            ? new PixelRect(origin.X, origin.Y, client.Right - client.Left, client.Bottom - client.Top)
            : null;
    }

    private void MakeClickThrough()
    {
        if (!OperatingSystem.IsWindows() || TryGetPlatformHandle() is not { } handle)
        {
            return;
        }

        const int gwlExStyle = -20;
        const long wsExTransparent = 0x20;
        const long wsExNoActivate = 0x08000000;
        const long wsExToolWindow = 0x80;
        var style = GetWindowLongPtr(handle.Handle, gwlExStyle).ToInt64();
        SetWindowLongPtr(handle.Handle, gwlExStyle, new IntPtr(style | wsExTransparent | wsExNoActivate | wsExToolWindow));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out int processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint window, ref NativePoint point);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
