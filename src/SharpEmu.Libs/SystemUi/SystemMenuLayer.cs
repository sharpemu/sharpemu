// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Overlay;
using SkiaSharp;

namespace SharpEmu.Libs.SystemUi;

internal readonly record struct SystemMenuTile(OverlayIcon Icon, string Label, string? Status, bool Active);

internal readonly record struct SystemMenuControlRow(string Label, string Value, bool Toggle, bool On);

internal sealed record SystemMenuView(
    string Title,
    string? IconPath,
    IReadOnlyList<SystemMenuTile> Tiles,
    int Focus,
    OverlayInputScheme Scheme,
    bool ConfirmingQuit,
    bool Quitting,
    IReadOnlyList<SystemMenuControlRow>? Controls = null,
    int ControlFocus = 0);

internal enum SystemMenuHitKind
{
    Tile,
    Control,
    Decrease,
    Increase,
}

internal readonly record struct SystemMenuHit(SystemMenuHitKind Kind, int Index);

internal sealed class SystemMenuLayer : OverlayLayer
{
    internal static readonly SystemMenuLayer Instance = OverlayLayers.Register(new SystemMenuLayer());

    private const int MaximumTiles = 6;
    private const int MaximumControls = 5;
    private const float TileSize = 140;
    private const float TileGap = 32;
    private const float HeaderHeight = 128;
    private const float LabelHeight = 88;
    private const float GameIconSize = 76;
    private const float ControlHeight = 52;
    private const float ControlGap = 8;
    private const float ControlsNoteHeight = 58;
    private const float ArrowWidth = 44;
    private const float TilesHeight = HeaderHeight + OverlayStyle.Gap + TileSize + LabelHeight + OverlayStyle.Gap + OverlayStyle.FooterHeight;
    private const float ControlsHeight = HeaderHeight + OverlayStyle.Gap + (MaximumControls * (ControlHeight + ControlGap)) +
        ControlsNoteHeight + OverlayStyle.Gap + OverlayStyle.FooterHeight;

    private static readonly Dictionary<string, string> English = new(StringComparer.Ordinal)
    {
        ["Paused"] = "Paused",
        ["Resume"] = "Resume",
        ["Screenshot"] = "Screenshot",
        ["FullScreen"] = "Full Screen",
        ["Windowed"] = "Windowed",
        ["Performance"] = "Performance",
        ["Controls"] = "Controls",
        ["On"] = "On",
        ["Off"] = "Off",
        ["Quit"] = "Quit Game",
        ["Select"] = "Select",
        ["Move"] = "Move",
        ["Change"] = "Change",
        ["Adjust"] = "Adjust",
        ["Back"] = "Back",
        ["ImmersiveMouse"] = "Immersive keyboard and mouse",
        ["MouseSensitivity"] = "Mouse sensitivity",
        ["InvertMouse"] = "Invert mouse vertical axis",
        ["LeftDeadZone"] = "Left stick dead zone",
        ["RightDeadZone"] = "Right stick dead zone",
        ["ControlsNote"] = "To remap buttons and keys, open the Controllers page in the launcher; changes made there apply right away.",
        ["ConfirmQuit"] = "Quit the game?",
        ["ConfirmQuitNote"] = "Progress that hasn't been saved will be lost.",
        ["Cancel"] = "Cancel",
        ["Closing"] = "Closing the game...",
    };

    private static readonly OverlayFont ConfirmFont = new(26, OverlayWeight.Bold);

    private readonly OverlayImages _images = new();
    private SystemMenuView? _view;
    private HitMap? _hits;
    private int _surfaceWidth;
    private int _surfaceHeight;

    private SystemMenuLayer()
    {
    }

    private sealed record HitMap(SKRectI Bounds, int SurfaceWidth, int SurfaceHeight, int UsedHeight, (SKRect Rect, SystemMenuHit Hit)[] Hits);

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
        Volatile.Write(ref _hits, null);
        Invalidate();
    }

    internal SystemMenuHit? HitTest(float x, float y, float windowWidth, float windowHeight)
    {
        if (Volatile.Read(ref _hits) is not { } map || windowWidth <= 0 || windowHeight <= 0)
        {
            return null;
        }

        var localX = x / windowWidth * map.SurfaceWidth - map.Bounds.Left;
        var localY = y / windowHeight * map.SurfaceHeight - map.Bounds.Top - (map.Bounds.Height - map.UsedHeight) / 2f;
        for (var index = map.Hits.Length - 1; index >= 0; index--)
        {
            if (map.Hits[index].Rect.Contains(localX, localY))
            {
                return map.Hits[index].Hit;
            }
        }

        return null;
    }

    public override SKRectI Bounds(int surfaceWidth, int surfaceHeight)
    {
        var unit = OverlayStyle.UnitFor(surfaceHeight);
        var width = (int)((OverlayStyle.Padding * 2 + MaximumTiles * TileSize + (MaximumTiles - 1) * TileGap) * unit);
        var height = (int)(Math.Max(TilesHeight, ControlsHeight) * unit);
        if (width > surfaceWidth - 16 || height > surfaceHeight - 16)
        {
            return SKRectI.Empty;
        }

        Volatile.Write(ref _surfaceWidth, surfaceWidth);
        Volatile.Write(ref _surfaceHeight, surfaceHeight);
        return Centered(surfaceWidth, surfaceHeight, width, height);
    }

    public override int Render(SKCanvas canvas, int width, int height, float unit)
    {
        using var p = new OverlayPainter(canvas, OverlayPalette.Current, unit);
        if (Volatile.Read(ref _view) is not { } view)
        {
            p.Surface(width, height);
            return height;
        }

        var used = Math.Min(height, (int)p.U(view.Controls is null ? TilesHeight : ControlsHeight));
        p.Surface(width, used);
        var hits = new List<(SKRect Rect, SystemMenuHit Hit)>();
        var palette = p.Palette;
        var pad = p.U(OverlayStyle.Padding);
        var icon = SKRect.Create(pad, p.U(28), p.U(GameIconSize), p.U(GameIconSize));
        p.Image(_images.FromFile(view.IconPath), icon, p.U(OverlayStyle.ImageRadius), view.Title);
        var textLeft = icon.Right + p.U(20);
        var textWidth = width - pad - textLeft;
        p.Text(Text("Paused").ToUpper(OverlayText.Culture), textLeft, p.U(58), OverlayStyle.Overline, palette.Muted,
            textWidth);
        p.Text(view.Title, textLeft, p.U(92), OverlayStyle.Headline, palette.Text, textWidth);

        var top = p.U(HeaderHeight + OverlayStyle.Gap);
        if (view.Controls is { } controls)
        {
            DrawControls(p, view, controls, width, top, hits);
        }
        else
        {
            DrawTiles(p, view, width, top, hits);
        }

        var footerTop = used - p.U(OverlayStyle.FooterHeight);
        p.Divider(pad, footerTop, width - pad * 2);
        var middle = footerTop + p.U(OverlayStyle.FooterHeight) / 2;
        if (view.Quitting)
        {
            p.Text(Text("Closing"), pad, middle + p.U(6), OverlayStyle.Detail, palette.Muted, width - pad * 2);
            PublishHits(width, height, used, []);
            return used;
        }

        var prompts = view.Controls is null
            ? new List<OverlayPrompt>
            {
                new(OverlayButton.Confirm, Text("Select"), "Enter"),
                new(OverlayButton.Cancel, Text("Resume"), "Esc"),
                new(OverlayButton.DirectionalPadHorizontal, Text("Move"), "← →"),
            }
            : new List<OverlayPrompt>
            {
                new(OverlayButton.Confirm, Text("Change"), "Enter"),
                new(OverlayButton.Cancel, Text("Back"), "Esc"),
                new(OverlayButton.DirectionalPad, Text("Move"), "↑ ↓"),
                new(OverlayButton.DirectionalPadHorizontal, Text("Adjust"), "← →"),
            };
        var promptsWidth = p.PromptsWidth(prompts, view.Scheme);
        p.Prompts(prompts, view.Scheme, width - pad - promptsWidth, middle);

        if (view.ConfirmingQuit)
        {
            DrawConfirm(p, view, width, used);
            hits.Clear();
        }

        PublishHits(width, height, used, hits.ToArray());
        return used;
    }

    private void PublishHits(int width, int height, int used, (SKRect Rect, SystemMenuHit Hit)[] hits)
    {
        var surfaceWidth = Volatile.Read(ref _surfaceWidth);
        var surfaceHeight = Volatile.Read(ref _surfaceHeight);
        var bounds = Centered(surfaceWidth, surfaceHeight, width, height);
        Volatile.Write(ref _hits, new HitMap(bounds, surfaceWidth, surfaceHeight, used, hits));
    }

    private static void DrawTiles(OverlayPainter p, SystemMenuView view, int width, float top, List<(SKRect Rect, SystemMenuHit Hit)> hits)
    {
        var tileSize = p.U(TileSize);
        var tileGap = p.U(TileGap);
        var rowWidth = view.Tiles.Count * tileSize + Math.Max(0, view.Tiles.Count - 1) * tileGap;
        var x = (width - rowWidth) / 2;
        for (var index = 0; index < view.Tiles.Count; index++)
        {
            var tile = view.Tiles[index];
            var rect = SKRect.Create(x, top, tileSize, tileSize);
            p.IconTile(rect, tile.Icon, tile.Label, tile.Status,
                index == view.Focus && !view.ConfirmingQuit && !view.Quitting, tile.Active);
            hits.Add((SKRect.Create(x, top, tileSize, tileSize + p.U(LabelHeight)), new SystemMenuHit(SystemMenuHitKind.Tile, index)));
            x += tileSize + tileGap;
        }
    }

    private static void DrawControls(
        OverlayPainter p,
        SystemMenuView view,
        IReadOnlyList<SystemMenuControlRow> controls,
        int width,
        float top,
        List<(SKRect Rect, SystemMenuHit Hit)> hits)
    {
        var palette = p.Palette;
        var pad = p.U(OverlayStyle.Padding);
        var rowWidth = width - pad * 2;
        var rowHeight = p.U(ControlHeight);
        var arrow = p.U(ArrowWidth);
        var y = top;
        for (var index = 0; index < controls.Count; index++)
        {
            var control = controls[index];
            var focused = index == view.ControlFocus && !view.ConfirmingQuit;
            var row = SKRect.Create(pad, y, rowWidth, rowHeight);
            p.Card(row, focused);
            var baseline = row.MidY + p.U(6);
            p.Text(control.Label, row.Left + p.U(20), baseline, OverlayStyle.Body, focused ? palette.Text : palette.Secondary,
                rowWidth * 0.6f);
            var increase = SKRect.Create(row.Right - arrow, row.Top, arrow, rowHeight);
            var decrease = SKRect.Create(increase.Left - p.U(150), row.Top, arrow, rowHeight);
            var valueColor = control.Toggle && control.On ? palette.Accent : focused ? palette.Text : palette.Secondary;
            p.Text("‹", decrease.MidX, baseline, OverlayStyle.Title, palette.Muted, arrow, SKTextAlign.Center);
            p.Text(control.Value, (decrease.Right + increase.Left) / 2, baseline, OverlayStyle.Body, valueColor,
                increase.Left - decrease.Right, SKTextAlign.Center);
            p.Text("›", increase.MidX, baseline, OverlayStyle.Title, palette.Muted, arrow, SKTextAlign.Center);
            hits.Add((row, new SystemMenuHit(SystemMenuHitKind.Control, index)));
            hits.Add((decrease, new SystemMenuHit(SystemMenuHitKind.Decrease, index)));
            hits.Add((increase, new SystemMenuHit(SystemMenuHitKind.Increase, index)));
            y += rowHeight + p.U(ControlGap);
        }

        p.Paragraph(Text("ControlsNote"), pad, y + p.U(24), OverlayStyle.Detail, palette.Muted, rowWidth, 2, p.U(22));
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
