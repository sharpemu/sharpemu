// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SkiaSharp;

namespace SharpEmu.Libs.Overlay;

public enum OverlayBannerAlignment
{
    Center,
    Right,
}

public abstract class OverlayBannerLayer : OverlayLayer
{
    private const long Pending = -1;
    private const double SlideSeconds = 0.3;
    private const double AnnounceDelaySeconds = 0.2;
    private const double AnnounceSeconds = 1.6;
    private const int AnnounceFrames = 48;
    private const float ShadowBlur = 16;
    private const float ShadowOffset = 6;
    private const float ShadowRoom = 40;
    private const float MinimumWidth = 160;

    private long _shownAt;
    private int _slideDistance;

    public override int Order => SystemOrder + 10;

    public override long Revision => (base.Revision << 8) | (uint)AnnounceFrame();

    public virtual OverlayBannerAlignment Alignment => OverlayBannerAlignment.Right;

    protected virtual OverlayPalette Palette => OverlayPalette.Current;

    protected virtual float BannerUnit => OverlayStyle.BannerUnit * OverlayStyle.HostDisplayScale;

    protected virtual double VisibleSeconds => 4;

    protected virtual float MaxWidth => 820;

    protected virtual float Height => OverlayStyle.BannerHeight;

    public override bool IsVisible
    {
        get
        {
            var shownAt = Volatile.Read(ref _shownAt);
            return shownAt == Pending ||
                   shownAt > 0 && Stopwatch.GetElapsedTime(shownAt).TotalSeconds < VisibleSeconds + SlideSeconds;
        }
    }

    internal override int HorizontalOffset
    {
        get
        {
            var shownAt = Volatile.Read(ref _shownAt);
            if (Alignment != OverlayBannerAlignment.Right || shownAt == 0)
            {
                return 0;
            }

            var distance = Volatile.Read(ref _slideDistance);
            if (shownAt == Pending)
            {
                return distance;
            }

            var elapsed = Stopwatch.GetElapsedTime(shownAt).TotalSeconds;
            var away = elapsed < SlideSeconds
                ? 1 - elapsed / SlideSeconds
                : (elapsed - VisibleSeconds) / SlideSeconds;
            away = Math.Clamp(away, 0, 1);
            return (int)Math.Ceiling(distance * away * away * away);
        }
    }

    public void Hide() => Volatile.Write(ref _shownAt, 0);

    protected void Begin()
    {
        Volatile.Write(ref _shownAt, Pending);
        Invalidate();
    }

    protected abstract float MeasureContent(OverlayPainter p);

    protected abstract void DrawContent(OverlayPainter p, SKRect content);

    public override SKRectI Bounds(int surfaceWidth, int surfaceHeight)
    {
        var unit = BannerUnit;
        var side = Alignment == OverlayBannerAlignment.Right ? OverlayStyle.BannerRightMargin : ShadowRoom;
        var width = Math.Min(surfaceWidth, (int)Math.Ceiling(unit * (ShadowRoom + MaxWidth + side)));
        var height = (int)Math.Ceiling(unit * (OverlayStyle.BannerMargin + Height + ShadowRoom));
        if (width < MinimumWidth * unit || height > surfaceHeight / 2)
        {
            return SKRectI.Empty;
        }

        var left = Alignment == OverlayBannerAlignment.Right ? surfaceWidth - width : (surfaceWidth - width) / 2;
        return SKRectI.Create(left, 0, width, height);
    }

    public override int Render(SKCanvas canvas, int width, int height, float unit)
    {
        using var p = new OverlayPainter(canvas, Palette, BannerUnit);
        var pad = p.U(OverlayStyle.BannerPadding);
        var room = p.U(ShadowRoom);
        var right = Alignment == OverlayBannerAlignment.Right;
        var side = right ? p.U(OverlayStyle.BannerRightMargin) : room;
        var available = width - room - side;
        if (available < pad * 2)
        {
            return height;
        }

        var bannerWidth = Math.Min(available, MathF.Ceiling(MeasureContent(p)) + 1 + pad * 2);
        var left = right ? width - side - bannerWidth : (width - bannerWidth) / 2;
        var banner = SKRect.Create(left, p.U(OverlayStyle.BannerMargin), bannerWidth, p.U(Height));
        var radius = Math.Min(banner.Height, p.U(OverlayStyle.BannerHeight)) / 2;
        var announce = AnnounceTime();
        p.Shadow(banner, radius, ShadowBlur, ShadowOffset, 0x90);
        if (announce is { } glowAge)
        {
            DrawGlow(p, banner, radius, glowAge);
        }

        p.Banner(banner, radius);
        canvas.Save();
        canvas.ClipRoundRect(new SKRoundRect(banner, radius, radius), antialias: true);
        DrawContent(p, new SKRect(banner.Left + pad, banner.Top, banner.Right - pad, banner.Bottom));
        if (announce is { } glintAge)
        {
            DrawGlint(p, banner, glintAge);
        }

        canvas.Restore();
        if (announce is { } ringAge)
        {
            DrawRing(p, banner, radius, ringAge);
        }

        Volatile.Write(ref _slideDistance, (int)Math.Ceiling(width - banner.Left + room));
        Interlocked.CompareExchange(ref _shownAt, Stopwatch.GetTimestamp(), Pending);
        return height;
    }

    private double? AnnounceTime()
    {
        var shownAt = Volatile.Read(ref _shownAt);
        if (Alignment != OverlayBannerAlignment.Right || shownAt <= 0)
        {
            return null;
        }

        var age = Stopwatch.GetElapsedTime(shownAt).TotalSeconds - AnnounceDelaySeconds;
        return age is >= 0 and < AnnounceSeconds ? age : null;
    }

    private int AnnounceFrame()
    {
        var shownAt = Volatile.Read(ref _shownAt);
        if (Alignment != OverlayBannerAlignment.Right || shownAt <= 0)
        {
            return 0;
        }

        var age = Stopwatch.GetElapsedTime(shownAt).TotalSeconds - AnnounceDelaySeconds;
        return age < 0 ? 0 : age >= AnnounceSeconds ? AnnounceFrames + 1 : 1 + (int)(age / AnnounceSeconds * AnnounceFrames);
    }

    private static void DrawGlow(OverlayPainter p, SKRect banner, float radius, double age)
    {
        var strength = (float)Math.Min(1, Pulse(age) + 0.75 * Pulse(age - 0.7));
        if (strength <= 0.02f)
        {
            return;
        }

        using var blur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, p.U(6 + 8 * strength));
        using var paint = new SKPaint
        {
            IsAntialias = true,
            MaskFilter = blur,
            Color = p.Palette.Accent.WithAlpha((byte)(strength * 235)),
        };
        var halo = banner;
        halo.Inflate(p.U(4), p.U(4));
        p.Canvas.DrawRoundRect(halo, radius + p.U(4), radius + p.U(4), paint);
    }

    private static double Pulse(double age) => age < 0 ? 0 : Math.Exp(-age * 3.2);

    private static void DrawGlint(OverlayPainter p, SKRect banner, double age)
    {
        var sweep = age / 0.8;
        if (sweep is <= 0 or >= 1)
        {
            return;
        }

        var eased = (float)(1 - Math.Pow(1 - sweep, 3));
        var band = Math.Max(banner.Height * 2, banner.Width * 0.3f);
        var center = banner.Left - band + eased * (banner.Width + band * 2);
        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(center - band / 2, banner.Top),
            new SKPoint(center + band / 2, banner.Bottom),
            [SKColors.White.WithAlpha(0), SKColors.White.WithAlpha(70), SKColors.White.WithAlpha(0)],
            [0f, 0.5f, 1f],
            SKShaderTileMode.Clamp);
        using var paint = new SKPaint { IsAntialias = true, Shader = shader };
        p.Canvas.DrawRect(banner, paint);
    }

    private static void DrawRing(OverlayPainter p, SKRect banner, float radius, double age)
    {
        var fade = 1 - age / AnnounceSeconds;
        if (fade <= 0)
        {
            return;
        }

        p.Outline(banner, radius, p.Palette.Accent.WithAlpha((byte)(fade * fade * 255)), 2f);
    }
}
