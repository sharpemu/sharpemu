// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Overlay;
using SkiaSharp;

namespace SharpEmu.Libs.SystemUi;

internal readonly record struct SystemMenuTile(OverlayIcon Icon, string Label, string? Status, bool Active);

internal sealed record SystemMenuView(
    string Title,
    string? IconPath,
    IReadOnlyList<SystemMenuTile> Tiles,
    int Focus,
    OverlayInputScheme Scheme,
    bool ConfirmingQuit,
    bool Quitting);

internal sealed class SystemMenuLayer : OverlayLayer
{
    internal static readonly SystemMenuLayer Instance = OverlayLayers.Register(new SystemMenuLayer());

    private const float TileSize = 140;
    private const float TileGap = 32;
    private const float HeaderHeight = 128;
    private const float LabelHeight = 88;
    private const float GameIconSize = 76;

    private static readonly Dictionary<string, string> English = new(StringComparer.Ordinal)
    {
        ["Paused"] = "Paused",
        ["Resume"] = "Resume",
        ["Screenshot"] = "Screenshot",
        ["FullScreen"] = "Full Screen",
        ["Windowed"] = "Windowed",
        ["Performance"] = "Performance",
        ["On"] = "On",
        ["Off"] = "Off",
        ["Quit"] = "Quit Game",
        ["Select"] = "Select",
        ["Move"] = "Move",
        ["ConfirmQuit"] = "Quit the game?",
        ["ConfirmQuitNote"] = "Progress that hasn't been saved will be lost.",
        ["Cancel"] = "Cancel",
        ["Closing"] = "Closing the game...",
    };

    private static readonly OverlayFont ConfirmFont = new(26, OverlayWeight.Bold);

    private readonly OverlayImages _images = new();
    private SystemMenuView? _view;

    private SystemMenuLayer()
    {
    }

    public override int Order => SystemOrder;

    public override bool IsVisible => Volatile.Read(ref _view) is not null;

    internal static string Text(string key) =>
        OverlayText.Get(OverlayText.KeyPrefix + "SystemMenu." + key, English.TryGetValue(key, out var value) ? value : key);

    internal void Show(SystemMenuView view)
    {
        Volatile.Write(ref _view, view);
        Invalidate();
    }

    internal void Hide()
    {
        Volatile.Write(ref _view, null);
        Invalidate();
    }

    public override SKRectI Bounds(int surfaceWidth, int surfaceHeight)
    {
        var unit = OverlayStyle.UnitFor(surfaceHeight);
        var tiles = 5;
        var width = (int)((OverlayStyle.Padding * 2 + tiles * TileSize + (tiles - 1) * TileGap) * unit);
        var height = (int)((HeaderHeight + TileSize + LabelHeight + OverlayStyle.Gap * 2 + OverlayStyle.FooterHeight) * unit);
        if (width > surfaceWidth - 16 || height > surfaceHeight - 16)
        {
            return SKRectI.Empty;
        }

        return Centered(surfaceWidth, surfaceHeight, width, height);
    }

    public override int Render(SKCanvas canvas, int width, int height, float unit)
    {
        using var p = new OverlayPainter(canvas, OverlayPalette.Current, unit);
        p.Surface(width, height);
        if (Volatile.Read(ref _view) is not { } view)
        {
            return height;
        }

        var palette = p.Palette;
        var pad = p.U(OverlayStyle.Padding);
        var icon = SKRect.Create(pad, p.U(28), p.U(GameIconSize), p.U(GameIconSize));
        p.Image(_images.FromFile(view.IconPath), icon, p.U(OverlayStyle.ImageRadius), view.Title);
        var textLeft = icon.Right + p.U(20);
        var textWidth = width - pad - textLeft;
        p.Text(Text("Paused").ToUpper(OverlayText.Culture), textLeft, p.U(58), OverlayStyle.Overline, palette.Muted,
            textWidth);
        p.Text(view.Title, textLeft, p.U(92), OverlayStyle.Headline, palette.Text, textWidth);

        var tileSize = p.U(TileSize);
        var tileGap = p.U(TileGap);
        var rowWidth = view.Tiles.Count * tileSize + Math.Max(0, view.Tiles.Count - 1) * tileGap;
        var x = (width - rowWidth) / 2;
        var top = p.U(HeaderHeight + OverlayStyle.Gap);
        for (var index = 0; index < view.Tiles.Count; index++)
        {
            var tile = view.Tiles[index];
            p.IconTile(SKRect.Create(x, top, tileSize, tileSize), tile.Icon, tile.Label, tile.Status,
                index == view.Focus && !view.ConfirmingQuit && !view.Quitting, tile.Active);
            x += tileSize + tileGap;
        }

        var footerTop = height - p.U(OverlayStyle.FooterHeight);
        p.Divider(pad, footerTop, width - pad * 2);
        var middle = footerTop + p.U(OverlayStyle.FooterHeight) / 2;
        if (view.Quitting)
        {
            p.Text(Text("Closing"), pad, middle + p.U(6), OverlayStyle.Detail, palette.Muted, width - pad * 2);
            return height;
        }

        var prompts = new List<OverlayPrompt>
        {
            new(OverlayButton.Confirm, Text("Select"), "Enter"),
            new(OverlayButton.Cancel, Text("Resume"), "Esc"),
            new(OverlayButton.DirectionalPadHorizontal, Text("Move"), "← →"),
        };
        var promptsWidth = p.PromptsWidth(prompts, view.Scheme);
        p.Prompts(prompts, view.Scheme, width - pad - promptsWidth, middle);

        if (view.ConfirmingQuit)
        {
            DrawConfirm(p, view, width, height);
        }

        return height;
    }

    private static void DrawConfirm(OverlayPainter p, SystemMenuView view, int width, int height)
    {
        var palette = p.Palette;
        p.Dim(new SKRect(0, 0, width, height));
        var boxWidth = Math.Min(width - p.U(40), p.U(600));
        var boxHeight = Math.Min(height - p.U(24), p.U(220));
        var box = SKRect.Create((width - boxWidth) / 2, (height - boxHeight) / 2, boxWidth, boxHeight);
        p.Modal(box);
        var inner = box.Width - p.U(56);
        p.Text(Text("ConfirmQuit"), box.MidX, box.Top + p.U(60), ConfirmFont, palette.Text, inner, SKTextAlign.Center);
        p.Text(Text("ConfirmQuitNote"), box.MidX, box.Top + p.U(96), OverlayStyle.Body, palette.Secondary, inner,
            SKTextAlign.Center);
        var prompts = new List<OverlayPrompt>
        {
            new(OverlayButton.Confirm, Text("Quit"), "Enter"),
            new(OverlayButton.Cancel, Text("Cancel"), "Esc"),
        };
        var promptsWidth = p.PromptsWidth(prompts, view.Scheme);
        p.Prompts(prompts, view.Scheme, box.MidX - promptsWidth / 2, box.Bottom - p.U(44));
    }
}
