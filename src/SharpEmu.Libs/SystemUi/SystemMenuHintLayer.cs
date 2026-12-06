// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Overlay;
using SharpEmu.Libs.Pad;
using SkiaSharp;

namespace SharpEmu.Libs.SystemUi;

internal sealed class SystemMenuHintLayer : OverlayBannerLayer
{
    internal static readonly SystemMenuHintLayer Instance = OverlayLayers.Register(new SystemMenuHintLayer());

    private const float GlyphScale = 0.9f;
    private const float Gap = 12;
    private static readonly OverlayPrompt KeyboardPrompt = new(OverlayButton.Confirm, string.Empty, "F3");
    private static readonly OverlayPrompt[] ControllerPrompts =
    [
        new(OverlayButton.L1, string.Empty, string.Empty),
        new(OverlayButton.R1, string.Empty, string.Empty),
        new(OverlayButton.R3, string.Empty, string.Empty),
    ];

    private SystemMenuHintLayer()
    {
    }

    protected override double VisibleSeconds => 7;

    protected override float Height => OverlayStyle.BannerHeight + 20;

    internal void Show() => Begin();

    private static string Title => OverlayText.Get("Overlay.SystemMenu.OpenHint", "Open the in-game menu");

    private static string Hold(OverlayInputScheme scheme) =>
        scheme == OverlayInputScheme.Keyboard ? string.Empty : OverlayText.Get("Overlay.SystemMenu.HoldHint", "Hold");

    private static float PromptsWidth(OverlayPainter p, OverlayInputScheme scheme)
    {
        if (scheme == OverlayInputScheme.Keyboard)
        {
            return p.PromptGlyphWidth(KeyboardPrompt, scheme, GlyphScale);
        }

        var gap = p.U(Gap);
        return ControllerPrompts.Sum(prompt => p.PromptGlyphWidth(prompt, scheme, GlyphScale)) +
               gap * (ControllerPrompts.Length - 1) + gap + MathF.Ceiling(p.Measure(Hold(scheme), OverlayStyle.Caption)) + 1;
    }

    protected override float MeasureContent(OverlayPainter p) =>
        Math.Max(p.Measure(Title, OverlayStyle.Label), PromptsWidth(p, SystemDialogInput.CurrentScheme()));

    protected override void DrawContent(OverlayPainter p, SKRect content)
    {
        var scheme = SystemDialogInput.CurrentScheme();
        var gap = p.U(Gap);
        p.Text(Title, content.Left, content.Top + p.U(23), OverlayStyle.Label, p.Palette.Text, content.Width);

        var middle = content.Top + p.U(45);
        var x = content.Left;
        if (scheme == OverlayInputScheme.Keyboard)
        {
            p.PromptGlyph(KeyboardPrompt, scheme, x, middle, GlyphScale);
            return;
        }

        for (var i = 0; i < ControllerPrompts.Length; i++)
        {
            if (i > 0)
            {
                p.Text("+", x + gap / 2, middle + p.U(5), OverlayStyle.Caption, p.Palette.Secondary, gap,
                    SKTextAlign.Center);
                x += gap;
            }

            x += p.PromptGlyph(ControllerPrompts[i], scheme, x, middle, GlyphScale);
        }

        x += gap;
        p.Text(Hold(scheme), x, middle + p.U(5), OverlayStyle.Caption, p.Palette.Secondary, content.Right - x);
    }
}
