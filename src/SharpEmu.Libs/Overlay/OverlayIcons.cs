// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SkiaSharp;

namespace SharpEmu.Libs.Overlay;

public enum OverlayIcon
{
    Resume,
    Screenshot,
    Fullscreen,
    Windowed,
    Performance,
    Controls,
    Exit,
}

public sealed partial class OverlayPainter
{
    public void IconTile(SKRect tile, OverlayIcon icon, string label, string? status, bool focused, bool active)
    {
        Card(tile, focused);
        var iconSize = tile.Height * 0.42f;
        Icon(icon, SKRect.Create(tile.MidX - iconSize / 2, tile.MidY - iconSize / 2, iconSize, iconSize),
            focused ? Palette.Text : Palette.Secondary);
        if (active)
        {
            var dot = U(7);
            RoundRect(SKRect.Create(tile.Right - U(14) - dot, tile.Top + U(14), dot, dot), dot / 2, Palette.Accent);
        }

        var labelWidth = tile.Width + U(OverlayStyle.Gap) * 2;
        var baseline = tile.Bottom + U(30);
        foreach (var line in Wrap(label, OverlayStyle.Body, labelWidth, 2))
        {
            Text(line, tile.MidX, baseline, OverlayStyle.Body, focused ? Palette.Text : Palette.Muted, labelWidth,
                SKTextAlign.Center);
            baseline += U(23);
        }

        if (!string.IsNullOrEmpty(status))
        {
            Text(status, tile.MidX, baseline, OverlayStyle.Caption, active ? Palette.Secondary : Palette.Faint,
                labelWidth, SKTextAlign.Center);
        }
    }

    public void Icon(OverlayIcon icon, SKRect box, SKColor color)
    {
        _paint.Style = SKPaintStyle.Stroke;
        _paint.StrokeWidth = Math.Max(1.5f, box.Width * 0.075f);
        _paint.StrokeCap = SKStrokeCap.Round;
        _paint.StrokeJoin = SKStrokeJoin.Round;
        _paint.Color = color;
        var size = box.Width;
        var cx = box.MidX;
        var cy = box.MidY;
        using var path = new SKPath();
        switch (icon)
        {
            case OverlayIcon.Resume:
                path.MoveTo(cx - size * 0.28f, cy - size * 0.38f);
                path.LineTo(cx + size * 0.38f, cy);
                path.LineTo(cx - size * 0.28f, cy + size * 0.38f);
                path.Close();
                _paint.Style = SKPaintStyle.StrokeAndFill;
                Canvas.DrawPath(path, _paint);
                break;
            case OverlayIcon.Screenshot:
                var body = new SKRect(box.Left + size * 0.04f, cy - size * 0.26f, box.Right - size * 0.04f,
                    cy + size * 0.36f);
                path.MoveTo(cx - size * 0.2f, body.Top);
                path.LineTo(cx - size * 0.13f, body.Top - size * 0.13f);
                path.LineTo(cx + size * 0.13f, body.Top - size * 0.13f);
                path.LineTo(cx + size * 0.2f, body.Top);
                Canvas.DrawPath(path, _paint);
                Canvas.DrawRoundRect(body, size * 0.1f, size * 0.1f, _paint);
                Canvas.DrawCircle(cx, body.MidY, size * 0.17f, _paint);
                break;
            case OverlayIcon.Fullscreen:
            case OverlayIcon.Windowed:
                var outward = icon == OverlayIcon.Fullscreen;
                var reach = size * 0.44f;
                var arm = size * 0.24f;
                for (var corner = 0; corner < 4; corner++)
                {
                    var sx = corner % 2 == 0 ? -1 : 1;
                    var sy = corner < 2 ? -1 : 1;
                    var tipX = cx + sx * (outward ? reach : reach - arm);
                    var tipY = cy + sy * (outward ? reach : reach - arm);
                    var direction = outward ? -1 : 1;
                    path.MoveTo(tipX + sx * direction * arm, tipY);
                    path.LineTo(tipX, tipY);
                    path.LineTo(tipX, tipY + sy * direction * arm);
                }

                Canvas.DrawPath(path, _paint);
                break;
            case OverlayIcon.Performance:
                var dial = SKRect.Create(cx - size * 0.44f, cy - size * 0.36f, size * 0.88f, size * 0.88f);
                Canvas.DrawArc(dial, 150, 240, false, _paint);
                var needle = -MathF.PI / 4;
                Canvas.DrawLine(cx, dial.MidY, cx + MathF.Cos(needle) * size * 0.3f,
                    dial.MidY + MathF.Sin(needle) * size * 0.3f, _paint);
                _paint.Style = SKPaintStyle.Fill;
                Canvas.DrawCircle(cx, dial.MidY, size * 0.06f, _paint);
                break;
            case OverlayIcon.Controls:
                var gamepad = new SKRect(box.Left + size * 0.04f, cy - size * 0.24f, box.Right - size * 0.04f,
                    cy + size * 0.26f);
                Canvas.DrawRoundRect(gamepad, size * 0.2f, size * 0.2f, _paint);
                Canvas.DrawLine(cx - size * 0.3f, cy, cx - size * 0.12f, cy, _paint);
                Canvas.DrawLine(cx - size * 0.21f, cy - size * 0.09f, cx - size * 0.21f, cy + size * 0.09f, _paint);
                _paint.Style = SKPaintStyle.Fill;
                Canvas.DrawCircle(cx + size * 0.17f, cy - size * 0.05f, size * 0.045f, _paint);
                Canvas.DrawCircle(cx + size * 0.27f, cy + size * 0.05f, size * 0.045f, _paint);
                break;
            case OverlayIcon.Exit:
                var ring = SKRect.Create(cx - size * 0.4f, cy - size * 0.36f, size * 0.8f, size * 0.8f);
                Canvas.DrawArc(ring, -60, 300, false, _paint);
                Canvas.DrawLine(cx, cy - size * 0.46f, cx, cy - size * 0.02f, _paint);
                break;
        }

        _paint.Style = SKPaintStyle.Fill;
    }
}
