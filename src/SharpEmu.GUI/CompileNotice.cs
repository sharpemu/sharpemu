// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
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
    private const float Unit = 0.9f;
    private const float Drop = 14;
    private const float BannerHeight = 46;
    private const float Pad = 18;
    private const float SpinnerSize = 18;
    private const double FadeSeconds = 0.2;
    private const double LingerSeconds = 0.4;
    private const double PlaceSeconds = 0.5;

    private static CompileNotice? _current;

    private readonly Func<int> _processId;
    private readonly string _text = Localization.Instance.Get("CompileNotice.Text");
    private readonly OverlayPalette _palette = LauncherThemes.CurrentOverlayPalette();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly OverlaySurface _surface = new() { IsHitTestVisible = false };
    private double _time;
    private double _opacity;
    private double _placedAt = double.NegativeInfinity;
    private double? _releasedAt;
    private bool _closed;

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
        notice.Show();
        notice.Place();
        notice.MakeClickThrough();
        notice.RequestAnimationFrame(notice.OnFrame);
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
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        base.OnClosed(e);
    }

    private void Release() => _releasedAt ??= _time;

    private void OnFrame(TimeSpan _)
    {
        if (_closed)
        {
            return;
        }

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

        if (now - _placedAt >= PlaceSeconds)
        {
            Place();
        }

        _surface.InvalidateVisual();
        this.RequestAnimationFrame(OnFrame);
    }

    private void Paint(SKCanvas canvas, Size size) => Draw(canvas, (float)size.Width, _palette, _text, _opacity, _time);

    // Draws the banner across the top of a surface width wide, faded in to opacity, its spinner turned for time.
    internal static void Draw(SKCanvas canvas, float surfaceWidth, OverlayPalette palette, string text, double opacity, double time)
    {
        if (opacity <= 0)
        {
            return;
        }

        using var painter = new OverlayPainter(canvas, palette, Unit);
        var pad = painter.U(Pad);
        var spinner = painter.U(SpinnerSize);
        var height = painter.U(BannerHeight);
        var font = OverlayStyle.Label;
        var available = surfaceWidth - pad * 2;
        // A pixel of slack: text fitted to exactly its measured width loses its last glyph to rounding.
        var textWidth = MathF.Ceiling(painter.Measure(text, font)) + 1;
        var width = Math.Min(available, pad + spinner + pad * 0.7f + textWidth + pad);
        var banner = SKRect.Create((surfaceWidth - width) / 2, painter.U(Drop), width, height);
        var radius = height / 2;

        var eased = (float)(1 - Math.Pow(1 - opacity, 3));
        using var layer = new SKPaint { Color = SKColors.White.WithAlpha((byte)(eased * 255)) };
        canvas.SaveLayer(layer);
        canvas.Translate(0, (1 - eased) * -painter.U(10));
        painter.Shadow(banner, radius, 16, 6, 0x90);
        painter.RoundRect(banner, radius, palette.Background);
        painter.Outline(banner, radius, palette.Raised);

        var ring = SKRect.Create(banner.Left + pad, banner.MidY - spinner / 2, spinner, spinner);
        using (var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = painter.U(2.5f), StrokeCap = SKStrokeCap.Round })
        {
            ring.Inflate(-stroke.StrokeWidth / 2, -stroke.StrokeWidth / 2);
            stroke.Color = palette.Raised;
            canvas.DrawOval(ring, stroke);
            stroke.Color = palette.Accent;
            canvas.DrawArc(ring, (float)(time * 360 % 360), 100, false, stroke);
        }

        var textLeft = banner.Left + pad + spinner + pad * 0.7f;
        painter.Text(text, textLeft, banner.MidY + painter.U(font.Size) * 0.35f, font, palette.Text,
            Math.Min(textWidth, banner.Right - pad - textLeft));
        canvas.Restore();
    }

    // Centres the window on the top edge of the game's window, or of the screen when that window is not found.
    private void Place()
    {
        _placedAt = _time;
        var width = (int)(Width * RenderScaling);
        if (GameClientArea(_processId()) is { } client)
        {
            Position = new PixelPoint(client.X + (client.Width - width) / 2, client.Y);
            return;
        }

        if (Screens.Primary is { } screen)
        {
            var area = screen.WorkingArea;
            Position = new PixelPoint(area.X + (area.Width - width) / 2, area.Y);
        }
    }

    // The screen rectangle of the client area of the largest visible top-level window processId owns.
    private static PixelRect? GameClientArea(int processId)
    {
        if (!OperatingSystem.IsWindows() || processId == 0)
        {
            return null;
        }

        nint best = 0;
        var bestArea = 0L;
        EnumWindows((window, _) =>
        {
            if (IsWindowVisible(window) && GetWindow(window, GwOwner) == 0 &&
                GetWindowThreadProcessId(window, out var owner) != 0 && owner == processId &&
                GetClientRect(window, out var rect))
            {
                var area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
                if (area > bestArea)
                {
                    best = window;
                    bestArea = area;
                }
            }

            return true;
        }, 0);

        if (best == 0 || !GetClientRect(best, out var client))
        {
            return null;
        }

        var origin = new NativePoint();
        return ClientToScreen(best, ref origin)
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

    private const uint GwOwner = 4;

    private delegate bool EnumWindowsProc(nint window, nint parameter);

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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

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
