// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.Libs.Overlay;
using SharpEmu.Libs.Pad;
using SkiaSharp;

namespace SharpEmu.Libs.SystemUi;

internal sealed class SystemMenuHintLayer : OverlayLayer
{
    internal static readonly SystemMenuHintLayer Instance = OverlayLayers.Register(new SystemMenuHintLayer());

    private const float Width = 470;
    private const float Height = 92;
    private const float Margin = 28;
    private const long Pending = long.MaxValue;
    private static readonly long VisibleTicks = Stopwatch.Frequency * 4;
    private static readonly OverlayPrompt KeyboardPrompt = new(OverlayButton.Confirm, string.Empty, "F3");
    private static readonly OverlayPrompt[] ControllerPrompts =
    [
        new(OverlayButton.L1, string.Empty, string.Empty),
        new(OverlayButton.R1, string.Empty, string.Empty),
        new(OverlayButton.R3, string.Empty, string.Empty),
    ];

    private long _expiresAt;

    private SystemMenuHintLayer()
    {
    }

    public override int Order => SystemOrder;
    public override bool IsVisible => Stopwatch.GetTimestamp() < _expiresAt;

    internal void Show()
    {
        _expiresAt = Pending;
        Invalidate();
    }

    internal void Hide() => _expiresAt = 0;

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
        if (_expiresAt == Pending)
        {
            // A slow game startup can leave the window open before it presents its first frame.
            _expiresAt = Stopwatch.GetTimestamp() + VisibleTicks;
        }

        using var painter = new OverlayPainter(canvas, OverlayPalette.Current, unit);
        painter.Surface(width, height);
        var scheme = SystemDialogInput.CurrentScheme();
        var pad = painter.U(16);
        var title = OverlayText.Get("Overlay.SystemMenu.OpenHint", "Open the in-game menu");
        painter.Text(title, pad, pad + painter.U(21), OverlayStyle.Title, painter.Palette.Text, width - pad * 2);

        var middle = height - pad - painter.U(12);
        if (scheme == OverlayInputScheme.Keyboard)
        {
            painter.PromptGlyph(KeyboardPrompt, scheme, pad, middle);
            return height;
        }

        var x = pad;
        var gap = painter.U(18);
        for (var i = 0; i < ControllerPrompts.Length; i++)
        {
            if (i > 0)
            {
                painter.Text("+", x + gap / 2, middle + painter.U(5), OverlayStyle.Caption,
                    painter.Palette.Secondary, gap, SKTextAlign.Center);
                x += gap;
            }

            x += painter.PromptGlyph(ControllerPrompts[i], scheme, x, middle);
        }

        x += painter.U(12);
        var hold = OverlayText.Get("Overlay.SystemMenu.HoldHint", "Hold");
        painter.Text(hold, x, middle + painter.U(5), OverlayStyle.Caption, painter.Palette.Secondary, width - pad - x);
        return height;
    }
}
