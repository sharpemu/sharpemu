// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.Libs.Overlay;
using SkiaSharp;

namespace SharpEmu.Libs.SystemUi;

internal sealed class ScreenshotNotificationLayer : OverlayLayer
{
    internal static readonly ScreenshotNotificationLayer Instance =
        OverlayLayers.Register(new ScreenshotNotificationLayer());

    private const float Width = 470;
    private const float Height = 112;
    private const float Margin = 28;
    private const float Pad = 16;

    private static readonly long VisibleTicks = Stopwatch.Frequency * 4;

    private static readonly Dictionary<string, string> English = new(StringComparer.Ordinal)
    {
        ["Saved"] = "Screenshot saved",
        ["Failed"] = "Couldn't save the screenshot",
        ["Shortcut"] = "Take a screenshot",
        ["HoldShortcut"] = "Hold to take a screenshot",
    };

    private Notice? _notice;

    private ScreenshotNotificationLayer()
    {
    }

    private sealed record Notice(ScreenshotResult Result, OverlayInputScheme Scheme, long ExpiresAt);

    public override int Order => SystemOrder + 10;

    public override bool IsVisible =>
        Volatile.Read(ref _notice) is { } notice && Stopwatch.GetTimestamp() < notice.ExpiresAt;

    internal static string Text(string key) =>
        OverlayText.Get(OverlayText.KeyPrefix + "Screenshot." + key, English.TryGetValue(key, out var value) ? value : key);

    internal void Show(ScreenshotResult result, OverlayInputScheme scheme)
    {
        var previous = Volatile.Read(ref _notice);
        Volatile.Write(ref _notice, new Notice(result, scheme, Stopwatch.GetTimestamp() + VisibleTicks));
        Invalidate();
        if (previous?.Result.Thumbnail is { } thumbnail && !ReferenceEquals(thumbnail, result.Thumbnail))
        {
            thumbnail.Dispose();
        }
    }

    public override SKRectI Bounds(int surfaceWidth, int surfaceHeight)
    {
        var unit = OverlayStyle.UnitFor(surfaceHeight);
        var margin = (int)(Margin * unit);
        var width = Math.Min(surfaceWidth - margin * 2, (int)(Width * unit));
        var height = (int)(Height * unit);
        if (width < 160 || height + margin * 2 > surfaceHeight)
        {
            return SKRectI.Empty;
        }

        return SKRectI.Create(surfaceWidth - margin - width, margin, width, height);
    }

    public override int Render(SKCanvas canvas, int width, int height, float unit)
    {
        using var p = new OverlayPainter(canvas, OverlayPalette.Current, unit);
        p.Surface(width, height);
        if (Volatile.Read(ref _notice) is not { } notice)
        {
            return height;
        }

        var palette = p.Palette;
        var pad = p.U(Pad);
        var thumbHeight = height - pad * 2;
        var thumb = SKRect.Create(pad, pad, thumbHeight * 16 / 9, thumbHeight);
        if (notice.Result.Thumbnail is { } image)
        {
            p.Image(image, thumb, p.U(OverlayStyle.ImageRadius));
        }
        else
        {
            p.RoundRect(thumb, p.U(OverlayStyle.ImageRadius), palette.Raised);
            var iconSize = thumb.Height * 0.5f;
            p.Icon(OverlayIcon.Screenshot,
                SKRect.Create(thumb.MidX - iconSize / 2, thumb.MidY - iconSize / 2, iconSize, iconSize), palette.Muted);
        }

        var textLeft = thumb.Right + p.U(16);
        var textWidth = width - pad - textLeft;
        var title = Text(notice.Result.Saved ? "Saved" : "Failed");
        p.Text(title, textLeft, pad + p.U(19), OverlayStyle.Title, palette.Text, textWidth);
        p.Text(notice.Result.FileName, textLeft, pad + p.U(42), OverlayStyle.Detail, palette.Muted, textWidth);

        var prompt = new OverlayPrompt(OverlayButton.Share,
            Text(notice.Scheme == OverlayInputScheme.Keyboard ? "Shortcut" : "HoldShortcut"), "F5");
        var middle = height - pad - p.U(11);
        var glyphWidth = p.PromptGlyph(prompt, notice.Scheme, textLeft, middle, 0.9f);
        var labelLeft = textLeft + glyphWidth + p.U(8);
        p.Text(prompt.Label, labelLeft, middle + p.U(5), OverlayStyle.Caption, palette.Secondary,
            textLeft + textWidth - labelLeft);
        return height;
    }
}
