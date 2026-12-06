// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SkiaSharp;

namespace SharpEmu.Libs.Overlay;

public abstract class OverlayLayer
{
    public const int SystemOrder = 100;

    private long _revision;

    public virtual long Revision => Interlocked.Read(ref _revision);

    public virtual int Order => 0;

    internal virtual int HorizontalOffset => 0;

    public abstract bool IsVisible { get; }

    public abstract SKRectI Bounds(int surfaceWidth, int surfaceHeight);

    public abstract int Render(SKCanvas canvas, int width, int height, float unit);

    protected void Invalidate() => Interlocked.Increment(ref _revision);

    protected static SKRectI Centered(int surfaceWidth, int surfaceHeight, int width, int height) =>
        SKRectI.Create((surfaceWidth - width) / 2, (surfaceHeight - height) / 2, width, height);
}

public static class OverlayLayers
{
    private static readonly object Gate = new();
    private static OverlayLayer[] _layers = [];

    public static T Register<T>(T layer) where T : OverlayLayer
    {
        lock (Gate)
        {
            var index = Array.FindIndex(_layers, existing => existing.Order > layer.Order);
            _layers = index < 0 ? [.. _layers, layer] : [.. _layers[..index], layer, .. _layers[index..]];
        }

        return layer;
    }

    public static OverlayLayer[] Snapshot() => Volatile.Read(ref _layers);
}
