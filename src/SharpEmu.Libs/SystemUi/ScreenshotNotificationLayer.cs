// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Overlay;
using SkiaSharp;

namespace SharpEmu.Libs.SystemUi;

internal sealed class ScreenshotNotificationLayer : OverlayBannerLayer
{
    internal static readonly ScreenshotNotificationLayer Instance =
        OverlayLayers.Register(new ScreenshotNotificationLayer());

    private const float GlyphScale = 0.75f;
    private const float Gap = 12;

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

    private sealed record Notice(ScreenshotResult Result, OverlayInputScheme Scheme);

    protected override float Height => OverlayStyle.BannerHeight + 32;

    internal static string Text(string key) =>
        OverlayText.Get(OverlayText.KeyPrefix + "Screenshot." + key, English.TryGetValue(key, out var value) ? value : key);

    internal void Show(ScreenshotResult result, OverlayInputScheme scheme)
    {
        var previous = Volatile.Read(ref _notice);
        Volatile.Write(ref _notice, new Notice(result, scheme));
        Begin();
        if (previous?.Result.Thumbnail is { } thumbnail && !ReferenceEquals(thumbnail, result.Thumbnail))
        {
            thumbnail.Dispose();
        }
    }

    private static OverlayPrompt Prompt(Notice notice) => new(OverlayButton.Share,
        Text(notice.Scheme == OverlayInputScheme.Keyboard ? "Shortcut" : "HoldShortcut"), "F5");

    private float ThumbHeight(OverlayPainter p) => p.U(Height - 22);

    private static string Title(Notice notice) => Text(notice.Result.Saved ? "Saved" : "Failed");

    protected override float MeasureContent(OverlayPainter p)
    {
        if (Volatile.Read(ref _notice) is not { } notice)
        {
            return 0;
        }

        var prompt = Prompt(notice);
        var labelOffset = p.PromptGlyphWidth(prompt, notice.Scheme, GlyphScale) + p.U(8);
        var textWidth = Math.Max(p.Measure(Title(notice), OverlayStyle.Label),
            p.Measure(notice.Result.FileName ?? string.Empty, OverlayStyle.Caption));
        textWidth = Math.Max(textWidth, labelOffset + p.Measure(prompt.Label, OverlayStyle.Caption));
        return ThumbHeight(p) * 16 / 9 + p.U(Gap) + textWidth;
    }

    protected override void DrawContent(OverlayPainter p, SKRect content)
    {
        if (Volatile.Read(ref _notice) is not { } notice)
        {
            return;
        }

        var palette = p.Palette;
        var thumbHeight = ThumbHeight(p);
        var thumb = SKRect.Create(content.Left, content.MidY - thumbHeight / 2, thumbHeight * 16 / 9, thumbHeight);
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

        var fileName = notice.Result.FileName ?? string.Empty;
        var prompt = Prompt(notice);
        var labelOffset = p.PromptGlyphWidth(prompt, notice.Scheme, GlyphScale) + p.U(8);
        var textLeft = thumb.Right + p.U(Gap);
        var textWidth = content.Right - textLeft;
        p.Text(Title(notice), textLeft, content.Top + p.U(fileName.Length == 0 ? 28 : 21), OverlayStyle.Label,
            palette.Text, textWidth);
        p.Text(fileName, textLeft, content.Top + p.U(41), OverlayStyle.Caption, palette.Secondary, textWidth);

        var shortcutMiddle = content.Top + p.U(fileName.Length == 0 ? 52 : 58);
        p.PromptGlyph(prompt, notice.Scheme, textLeft, shortcutMiddle, GlyphScale);
        p.Text(prompt.Label, textLeft + labelOffset, shortcutMiddle + p.U(5), OverlayStyle.Caption, palette.Secondary,
            textWidth - labelOffset);
    }
}
